# Load this function before switching the CI shell to Restricted. It never starts
# the vendor's sign-in code, registers a URI handler, opens a browser, or handles a callback.
function Test-HakimiHostIntegration {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Launcher,
          [Parameter(Mandatory)][string]$PrivateHost,
          [Parameter(Mandatory)][string]$SourceDir)

    $ErrorActionPreference = 'Stop'
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') { throw 'CI runner required.' }
    $image = Join-Path $PrivateHost 'Antigravity.exe'
    $asar = Join-Path $PrivateHost 'resources\app.asar'
    $signed = Get-AuthenticodeSignature -LiteralPath $image
    if ($signed.Status -ne 'Valid' -or $signed.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Google LLC') {
        throw 'Expected a valid Google-signed installed desktop.'
    }
    if ((Get-FileHash -LiteralPath $asar).Hash -ne (Get-FileHash -LiteralPath (Join-Path $SourceDir 'resources\app.asar')).Hash) {
        throw 'Copied app.asar differs from the approved source.'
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
    public static void Verify(string launcher,string installed,string cached,string fixture) {
        BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
        Type program=Assembly.LoadFrom(launcher).GetType("HakimiDesktop.Program",true);
        MethodInfo route=program.GetMethod("DesktopStartInfo",flags), source=program.GetMethod("SignInHost",flags),
            profilePids=program.GetMethod("PrivateProfilePids",flags);
        Check(route!=null && source!=null && profilePids!=null,"Missing host route methods.");
        string explicitOrigin=Path.Combine(fixture,"Existing App");
        string bad=Path.Combine(fixture,"Invalid App");
        Check(Same((string)source.Invoke(null,new object[]{explicitOrigin}),explicitOrigin),"Valid official installation was ignored.");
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
        [HakimiHostRoutes]::Verify($Launcher,$PrivateHost,$SourceDir,$fixture)
        Write-Host "Verified real Google Desktop $metadata ASAR, signature, cached/official routing, Windows argv and PID discrimination between two suspended signed images. Interactive login remains unverified."
    } finally { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
