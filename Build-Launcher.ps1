[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputPath, [switch]$VerificationHarness)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$files = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'Release.Files.psd1')
$sourceFiles = @(foreach ($name in $files.Sources) { Join-Path $PSScriptRoot $name })
$outFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$setupFile = Join-Path ([IO.Path]::GetDirectoryName($outFile)) 'HakimiSetup.exe'
if ([IO.File]::Exists($outFile) -or (!$VerificationHarness -and [IO.File]::Exists($setupFile))) { throw "Refusing to overwrite $outFile" }
$iconFile = Join-Path $PSScriptRoot 'hakimi.ico'
$csc = @('Framework64', 'Framework') | ForEach-Object {
    Join-Path $env:WINDIR "Microsoft.NET\$_\v4.0.30319\csc.exe"
} | Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
if (!$csc) { throw 'Missing the .NET Framework 4.x C# compiler.' }
$wpf = Join-Path ([IO.Path]::GetDirectoryName($csc)) 'WPF'
$references = @(foreach ($name in @('UIAutomationClient.dll','UIAutomationTypes.dll','WindowsBase.dll')) {
    $assembly = Join-Path $wpf $name
    $shortName = [IO.Path]::GetFileNameWithoutExtension($name)
    $identity = "$shortName, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"
    if (![IO.File]::Exists($assembly)) {
        # Windows also services these assemblies in the Framework global assembly cache.
        try { $cached = [Reflection.Assembly]::ReflectionOnlyLoad($identity) }
        catch { throw "Missing Microsoft .NET Framework desktop assembly: $identity" }
        if (!$cached.GlobalAssemblyCache) { throw "Expected a Framework GAC assembly: $identity" }
        $assembly = $cached.Location
    }
    if ([Reflection.AssemblyName]::GetAssemblyName($assembly).FullName -ine $identity) {
        throw "Unexpected .NET Framework assembly identity at $assembly"
    }
    "/reference:$assembly"
})
$target = '/target:winexe'
$entry = @()
if ($VerificationHarness) {
    $target = '/target:exe'
    $entry = @('/main:HakimiDesktop.NativeSetupChecks')
    $sourceFiles += (Join-Path $PSScriptRoot 'tests/NativeSetupChecks.cs')
}
& $csc /nologo $target @entry /platform:anycpu /optimize+ /codepage:65001 "/win32manifest:$(Join-Path $PSScriptRoot 'desktop.manifest')" /reference:System.dll /reference:System.Core.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.Management.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll /reference:System.Runtime.Serialization.dll /reference:System.Xml.dll @references "/win32icon:$iconFile" "/out:$outFile" @sourceFiles
if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists($outFile)) { throw 'Hakimi launcher compilation failed.' }
$expected = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VERSION')).Trim()
if ([Reflection.AssemblyName]::GetAssemblyName($outFile).Version.ToString() -ne "$expected.0") {
    throw "Launcher assembly version does not match VERSION ($expected)."
}
if (!$VerificationHarness) { [IO.File]::Copy($outFile,$setupFile,$false) }
