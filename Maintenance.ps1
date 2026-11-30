[CmdletBinding()]
param([ValidateSet('Status','Refresh','Doctor')][string]$Action = 'Status', [string]$SourceDir)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'HakimiSetup.exe'
$nativeArgs = @(('--' + $Action.ToLowerInvariant()), '--quiet')
if ($SourceDir) { $nativeArgs += @('--source-dir', $SourceDir) }
& $exe @nativeArgs | Out-Default
exit $LASTEXITCODE
