[CmdletBinding()]
param([Parameter(Mandatory)][string]$Tag, [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$Repository)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = [IO.File]::ReadAllText((Join-Path $root 'VERSION')).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $Tag -cne "v$version") { throw 'Tag does not match VERSION.' }
if ($Repository -notmatch '^[a-zA-Z0-9][a-zA-Z0-9-]{0,38}/[a-zA-Z0-9._-]{1,100}$' -or $Repository -match '/\.{1,2}$') {
    throw 'Invalid GitHub repository.'
}
$plugin = [IO.File]::ReadAllText((Join-Path $root 'plugin\plugin.json')) | ConvertFrom-Json
if ($plugin.version -cne $version) { throw 'Plugin version does not match VERSION.' }
$files = Import-PowerShellDataFile -LiteralPath (Join-Path $root 'Release.Files.psd1')
$runtime = @([IO.File]::ReadAllLines((Join-Path $root 'runtime-files.txt')) | Where-Object { $_.Trim() })
$names = @($files.Installer + $files.Sources + $runtime)
$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$archiveName = "Hakimi-Windows-$version.zip"
$archive = Join-Path $dest $archiveName
$checks = Join-Path $dest 'SHA256SUMS'
if ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath $checks)) { throw "Release outputs already exist: $dest" }
[void][IO.Directory]::CreateDirectory($dest)
$stage = Join-Path ([IO.Path]::GetTempPath()) ('hakimi-release-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
try {
    foreach ($name in $names) {
        if ($name -notmatch '^[\w.-]+(/[\w.-]+)*$' -or $name -match '(^|/)\.{1,2}(/|$)') { throw "Invalid manifest path: $name" }
        $from = Join-Path $root $name
        $to = Join-Path $stage $name
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
        [IO.File]::Copy($from, $to)
    }
    & (Join-Path $root 'Build-Launcher.ps1') -OutputPath (Join-Path $stage 'Hakimi.exe')
    [IO.File]::WriteAllText((Join-Path $stage 'release-repository.txt'), $Repository + [char]10)
    $names = @($names + 'Hakimi.exe' + 'HakimiSetup.exe' + 'release-repository.txt' | Sort-Object)
    $hashes = @(foreach ($name in $names) {
        '{0}  {1}' -f (Get-FileHash -LiteralPath (Join-Path $stage $name)).Hash.ToLowerInvariant(), $name
    })
    [IO.File]::WriteAllText((Join-Path $stage 'FILES.sha256'), ($hashes -join [char]10) + [char]10)
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stream = [IO.File]::Open($archive, 'CreateNew', 'Write', 'None')
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($name in @($names + 'FILES.sha256')) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $stage $name), $name)
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    $digest = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($checks, "$digest  $archiveName" + [char]10)
} finally { Remove-Item -LiteralPath $stage -Recurse -Force }
