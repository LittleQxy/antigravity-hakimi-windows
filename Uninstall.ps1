[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Start-Process -FilePath (Join-Path $PSScriptRoot 'HakimiSetup.exe') -ArgumentList '--uninstall'
