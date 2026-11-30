[CmdletBinding()]
param([string]$SourceDir, [string]$ReleaseArchive, [string]$ExpectedSha256)
$ErrorActionPreference = 'Stop'
$setup = Join-Path $PSScriptRoot 'HakimiSetup.exe'
if ([bool]$ReleaseArchive -ne [bool]$ExpectedSha256) { throw 'Specify both -ReleaseArchive and -ExpectedSha256.' }
$tmp = $null
try {
    if ($ReleaseArchive) {
        if ($ExpectedSha256 -notmatch '^[0-9a-fA-F]{64}$') { throw 'Invalid SHA-256 digest.' }
        $archive = (Get-Item -LiteralPath $ReleaseArchive).FullName
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ('hakimi-install-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($tmp)
        $copy = Join-Path $tmp 'release.zip'
        [IO.File]::Copy($archive,$copy)
        if ((Get-FileHash -LiteralPath $copy).Hash -ine $ExpectedSha256) { throw 'Release ZIP digest mismatch.' }
        $expanded = Join-Path $tmp 'package'
        Expand-Archive -LiteralPath $copy -DestinationPath $expanded
        $setup = Join-Path $expanded 'HakimiSetup.exe'
    } elseif (![IO.File]::Exists($setup)) {
        & (Join-Path $PSScriptRoot 'Build-Launcher.ps1') -OutputPath (Join-Path $PSScriptRoot 'Hakimi.exe')
    }
    $nativeArgs = @()
    if ($SourceDir) { $nativeArgs += @('--source-dir', $SourceDir) }
    & $setup @nativeArgs | Out-Default
    $rc = $LASTEXITCODE
} finally { if ($tmp -and [IO.Directory]::Exists($tmp)) { Remove-Item -LiteralPath $tmp -Recurse -Force } }
exit $rc
