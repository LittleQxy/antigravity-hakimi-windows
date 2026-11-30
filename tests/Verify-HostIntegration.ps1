# Load these functions before switching the CI shell to Restricted. They never start
# the vendor's sign-in code, register a URI handler, open a browser, or handle a callback.
function Assert-HakimiNoPeCertificate([string]$ImagePath) {
    $inputFile = [IO.File]::OpenRead($ImagePath)
    $reader = New-Object IO.BinaryReader($inputFile)
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'Expected a PE image.' }
        $inputFile.Position = 0x3c
        $pe = [long]$reader.ReadUInt32()
        if ($pe -lt 64 -or $pe + 24 -gt $inputFile.Length) { throw 'Invalid PE header offset.' }
        $inputFile.Position = $pe
        if ($reader.ReadUInt32() -ne 0x4550) { throw 'Invalid PE signature.' }
        $inputFile.Position = $pe + 20
        $optionalSize = $reader.ReadUInt16()
        $optional = $pe + 24
        $inputFile.Position = $optional
        $magic = $reader.ReadUInt16()
        if ($magic -eq 0x20b) { $directory = 112 } elseif ($magic -eq 0x10b) { $directory = 96 } else { throw 'Unknown PE format.' }
        if ($optionalSize -lt $directory + 40 -or $optional + $optionalSize -gt $inputFile.Length) {
            throw 'Truncated PE optional header.'
        }
        $inputFile.Position = $optional + $directory + 32
        $offset = $reader.ReadUInt32(); $size = $reader.ReadUInt32()
        if ($offset -ne 0 -or $size -ne 0) { throw 'Trust provider reported NotSigned but a PE certificate table is present.' }
    } finally { $reader.Dispose(); $inputFile.Dispose() }
}

function Assert-HakimiCarrierPayload([string]$PrivateHost, [string]$SourceDir) {
    $cache = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'HakimiDesktop\OfficialCache\current'
    if ([IO.Path]::GetFullPath($SourceDir).TrimEnd('\') -ine (Join-Path $cache 'host')) { throw 'Expected the official cache created by this clean runner.' }
    $outer = Join-Path $cache 'google-setup.exe'
    $cached = [IO.File]::ReadAllText((Join-Path $cache 'manifest.json')) | ConvertFrom-Json
    $signature = Get-AuthenticodeSignature -LiteralPath $outer
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Google LLC') {
        throw 'Cached outer installer does not have a valid Google LLC Authenticode signature.'
    }

    # Re-read the release digest from the publisher rather than trusting a local receipt.
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
    $feed = 'https://antigravity-hub-auto-updater-974169037036.us-central1.run.app/manifest/latest-' + $arch + '-win.yml'
    $reply = Invoke-WebRequest -UseBasicParsing -Uri $feed -MaximumRedirection 0 -TimeoutSec 30
    $yaml = if ($reply.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($reply.Content) } else { [string]$reply.Content }
    $v = [regex]::Match($yaml,'(?m)^version:\s*(\d+\.\d+\.\d+)\s*$')
    $file = [regex]::Match($yaml,'(?m)^\s*-\s+url:\s*(\S+)\s*\r?\n[ \t]+sha512:\s*(\S+)\s*\r?\n[ \t]+size:\s*(\d+)\s*$')
    if (!$v.Success -or !$file.Success -or $v.Groups[1].Value -cne $cached.version -or
        $file.Groups[1].Value -cne $cached.url -or $file.Groups[2].Value -cne $cached.sha512) {
        throw 'The currently published Google release no longer matches this CI acquisition; retry against the new release.'
    }
    $outerInfo = Get-Item -LiteralPath $outer
    if ($outerInfo.Length -ne [long]$file.Groups[3].Value -or $outerInfo.Length -ne [long]$cached.size) { throw 'Outer installer size mismatch.' }
    $publishedHash = [BitConverter]::ToString([Convert]::FromBase64String($file.Groups[2].Value)).Replace('-','')
    if ((Get-FileHash -LiteralPath $outer -Algorithm SHA512).Hash -ine $publishedHash) { throw 'Outer installer differs from the Google release SHA-512.' }

    # Independent NSIS reader (preinstalled on the hosted runner). Reopen the authenticated
    # envelope, so two identically altered trees or a forged receipt cannot make this check pass.
    $tool = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
    if (![IO.File]::Exists($tool)) { throw 'Expected the GitHub Windows runner 7-Zip installation.' }
    $work = Join-Path $env:RUNNER_TEMP ('hakimi-envelope-ci-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($work)
    try {
        $listing = & $tool l -ba -slt -- $outer
        if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the Google-signed NSIS installer.' }
        $entries = @($listing | ForEach-Object {
            if ($_ -match '^Path = (\$PLUGINSDIR[\\/]app-[\w-]+\.7z)$') { $Matches[1] }
        })
        if ($entries.Count -ne 1) { throw 'Could not identify a unique official desktop payload.' }
        & $tool e -y -bd "-o$work" -- $outer $entries[0] | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not extract the original nested archive.' }
        $inner = Join-Path $work ([IO.Path]::GetFileName($entries[0]))
        $payload = Join-Path $work 'payload'
        & $tool x -y -bd "-o$payload" -- $inner 'Antigravity.exe' 'resources\app.asar' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not extract original desktop files from signed envelope.' }
        foreach ($entry in @('Antigravity.exe','resources\app.asar')) {
            $expected = (Get-FileHash -LiteralPath (Join-Path $payload $entry) -Algorithm SHA256).Hash
            foreach ($tree in @($SourceDir,$PrivateHost)) {
                if ((Get-FileHash -LiteralPath (Join-Path $tree $entry) -Algorithm SHA256).Hash -cne $expected) {
                    throw "Desktop content differs from the independent Google package extraction: $entry"
                }
            }
        }
    } finally { Remove-Item -LiteralPath $work -Recurse -Force }
}

function Test-HakimiHostIntegration {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Launcher,
          [Parameter(Mandatory)][string]$PrivateHost,
          [Parameter(Mandatory)][string]$SourceDir)

    $ErrorActionPreference = 'Stop'
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') { throw 'CI runner required.' }
    $image = Join-Path $PrivateHost 'Antigravity.exe'
    $asar = Join-Path $PrivateHost 'resources\app.asar'
    Assert-HakimiCarrierPayload $PrivateHost $SourceDir
    $signed = Get-AuthenticodeSignature -LiteralPath $image
    if ($signed.Status -eq 'Valid') {
        if (!$signed.SignerCertificate -or $signed.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Google LLC') {
            throw 'Unexpected signer on the inner desktop executable.'
        }
    } elseif ($signed.Status -eq 'NotSigned') {
        Assert-HakimiNoPeCertificate $image
    } else {
        throw "Invalid existing signature on the inner desktop executable: $($signed.Status)"
    }
    # Read only package.json and the published app entry, never execute JavaScript from the ASAR.
    $metadata = @'
const fs = require('node:fs');
const assert = require('node:assert/strict');
const fd = fs.openSync(process.argv[2], 'r');
const fileSize = fs.fstatSync(fd).size;
function read(pos, size, maximum) {
  assert(Number.isSafeInteger(pos) && pos >= 0 && Number.isSafeInteger(size) && size > 0 && size <= maximum && pos + size <= fileSize);
  const result = Buffer.alloc(size);
  assert.equal(fs.readSync(fd,result,0,size,pos),size);
  return result;
}
try {
  const prefix = read(0,16,16);
  assert.equal(prefix.readUInt32LE(0),4);
  const base = 8 + prefix.readUInt32LE(4);
  const size = prefix.readUInt32LE(12);
  assert(base >= size + 16);
  const header = JSON.parse(read(16,size,16*1024*1024));
  function readEntry(name) {
    assert(/^[A-Za-z0-9_.-]+(?:\/[A-Za-z0-9_.-]+)*$/.test(name));
    let entry = header;
    for(const part of name.split('/')) {
      assert.notEqual(part,'..'); assert(Object.hasOwn(entry.files,part)); entry=entry.files[part];
    }
    assert(!entry.link && !entry.unpacked);
    return read(base+Number(entry.offset),entry.size,8*1024*1024).toString('utf8');
  }
  const info = JSON.parse(readEntry('package.json'));
  assert.equal(info.productName,'Antigravity'); assert.equal(info.name,'antigravity');
  assert(/^\d+\.\d+\.\d+$/.test(info.version));
  const entry = readEntry(info.main);
  if (info.version === '2.36.0') {
    assert(entry.includes('requestSingleInstanceLock()'));
    assert(/const\s+protocolClientArgs\s*=\s*process\.defaultApp[^;]+:\s*\[\];/.test(entry));
    assert(entry.includes('setAsDefaultProtocolClient(PROTOCOL, ...protocolClientArgs)'));
    assert(entry.includes("app.on('second-instance'"));
  }
  process.stdout.write(info.version);
} finally { fs.closeSync(fd); }
'@ | & node - $asar
    if ($LASTEXITCODE -ne 0) { throw 'Could not verify the metadata of the installed Google app.' }
    $imageVersion = [version]([Diagnostics.FileVersionInfo]::GetVersionInfo($image).ProductVersion.Trim())
    if ($imageVersion.ToString(3) -ne [string]$metadata) { throw "Official executable and ASAR versions disagree." }

    Add-Type -ReferencedAssemblies @('System.dll') -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

public static class HakimiHostRoutes {
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Startup {
        public int size; public string reserved, desktop, title;
        public int x,y,xSize,ySize,columns,rows,fill,flags;
        public short show,reservedCount; public IntPtr reservedData,input,output,error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Child { public IntPtr process,thread; public int pid,tid; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateProcessW(string app,StringBuilder command,IntPtr processAttributes,IntPtr threadAttributes,
        bool inherit,uint flags,IntPtr environment,string directory,ref Startup startup,out Child child);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool QueryFullProcessImageNameW(IntPtr process,uint flags,StringBuilder buffer,ref int length);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool TerminateProcess(IntPtr process,uint exitCode);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern IntPtr CommandLineToArgvW(string command,out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr handle);

    static void Check(bool yes,string error) { if (!yes) throw new InvalidOperationException(error); }
    static bool Same(string left,string right) { return String.Equals(Path.GetFullPath(left),Path.GetFullPath(right),StringComparison.OrdinalIgnoreCase); }
    static string FullCommand(ProcessStartInfo start) { return "\"" + start.FileName + "\"" + (start.Arguments.Length==0?"":" "+start.Arguments); }
    static void CheckArgs(ProcessStartInfo start,string dir,string profile) {
        Check(Same(start.FileName,Path.Combine(dir,"Antigravity.exe")) && Same(start.WorkingDirectory,dir) &&
            !start.UseShellExecute,"Wrong executable, working directory or shell launch mode.");
        int count;
        IntPtr argv=CommandLineToArgvW(FullCommand(start),out count);
        if (argv==IntPtr.Zero) throw new Win32Exception();
        try {
            Check(count==(profile==null?1:2),"Unexpected extra desktop argument.");
            Check(Same(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv)),start.FileName),"Executable quoting changed.");
            if(profile!=null) Check(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size))=="--user-data-dir="+profile,
                "Private profile was split or lost.");
        } finally { LocalFree(argv); }
    }
    static void WithImage(ProcessStartInfo start,Action<int> checkPid) {
        Startup si=new Startup(); si.size=Marshal.SizeOf(typeof(Startup)); Child child;
        // Launch suspended so the Windows image loader runs but *none* of the bundled program's
        // instructions execute. This is not a UI, message handoff, sign-in or OAuth test.
        if(!CreateProcessW(start.FileName,new StringBuilder(FullCommand(start)),IntPtr.Zero,IntPtr.Zero,
            false,4,IntPtr.Zero,start.WorkingDirectory,ref si,out child)) throw new Win32Exception();
        try {
            StringBuilder path=new StringBuilder(32768); int length=path.Capacity;
            if(!QueryFullProcessImageNameW(child.process,0,path,ref length)) throw new Win32Exception();
            Check(Same(path.ToString(),start.FileName),"Windows loaded a different executable.");
            checkPid(child.pid);
        } finally {
            try {
                if(!TerminateProcess(child.process,0)) throw new Win32Exception();
                Check(WaitForSingleObject(child.process,10000)==0,"Own suspended child did not exit.");
            } finally { CloseHandle(child.thread); CloseHandle(child.process); }
        }
    }
    public static void Verify(string launcher,string installed,string cached,string fixture,bool signedInner) {
        BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
        Type program=Assembly.LoadFrom(launcher).GetType("HakimiDesktop.Program",true);
        MethodInfo route=program.GetMethod("DesktopStartInfo",flags), source=program.GetMethod("SignInHost",flags),
            profilePids=program.GetMethod("PrivateProfilePids",flags);
        Check(route!=null && source!=null && profilePids!=null,"Missing host route methods.");
        string explicitOrigin=Path.Combine(fixture,"Existing App");
        string bad=Path.Combine(fixture,"Invalid App");
        string expected=signedInner ? explicitOrigin : installed;
        Check(Same((string)source.Invoke(null,new object[]{explicitOrigin}),expected),
            "Sign-in did not distinguish an individually signed host from an incomplete unsigned app tree.");
        foreach(string unavailable in new string[]{null,cached,bad,Path.Combine(fixture,"gone")})
            Check(Same((string)source.Invoke(null,new object[]{unavailable}),installed),"Cannot use the verified private host for default-profile login.");
        string profile=Path.Combine(fixture,"User "+(char)0x7c73+" Profile");
        ProcessStartInfo privateChat=(ProcessStartInfo)route.Invoke(null,new object[]{installed,profile});
        ProcessStartInfo login=(ProcessStartInfo)route.Invoke(null,new object[]{installed,null});
        CheckArgs(privateChat,installed,profile); CheckArgs(login,installed,null);
        string realProfile=(string)program.Assembly.GetType("HakimiDesktop.NativeHost",true).GetField("Profile",flags).GetValue(null);
        var actualChat=(ProcessStartInfo)route.Invoke(null,new object[]{installed,realProfile});
        CheckArgs(actualChat,installed,realProfile);
        WithImage(actualChat,delegate(int privatePid) {
            WithImage(login,delegate(int defaultPid) {
                for(int i=0;i<16;i++) {
                    int[] found=(int[])profilePids.Invoke(null,null);
                    Check(Array.IndexOf(found,defaultPid)<0,"The default-profile Google process incorrectly matched private chat.");
                    if(Array.IndexOf(found,privatePid)>=0) return;
                    System.Threading.Thread.Sleep(250);
                }
                throw new InvalidOperationException("The signed process with the exact private profile was not discoverable.");
            });
        });
    }
}
'@
    # Keep hard-link fixtures on the same volume as the verified source. Simulate
    # an intact prior install, a missing origin and an invalidated installation.
    $fixture = Join-Path (Split-Path -Parent (Split-Path -Parent $PrivateHost)) ('hakimi-route-ci-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($fixture)
    try {
        $good = Join-Path $fixture 'Existing App'; $bad = Join-Path $fixture 'Invalid App'
        foreach ($path in @($good,$bad)) { [void][IO.Directory]::CreateDirectory((Join-Path $path 'resources')) }
        foreach ($file in @('Antigravity.exe','resources\app.asar','resources\app-update.yml')) {
            [void](New-Item -ItemType HardLink -Path (Join-Path $good $file) -Target (Join-Path $SourceDir $file))
        }
        [IO.File]::WriteAllText((Join-Path $bad 'Antigravity.exe'),'invalidated source fixture')
        [IO.File]::WriteAllText((Join-Path $bad 'resources\app.asar'),'invalidated source fixture')
        [HakimiHostRoutes]::Verify($Launcher,$PrivateHost,$SourceDir,$fixture,($signed.Status -eq 'Valid'))
        Write-Host "Verified Google Desktop $metadata signed outer/official SHA-512, independent EXE and ASAR contents, inner signature status $($signed.Status), route argv and suspended image PID selection. Interactive login remains unverified."
    } finally { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
