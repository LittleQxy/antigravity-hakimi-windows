[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'Installer.Common.ps1')

Set-Location -LiteralPath $env:TEMP
[Environment]::CurrentDirectory = $env:TEMP
$lock = Enter-InstallerLock
try {
    $dirs = @($stageDir, $previousDir, $installDir)
    foreach ($dir in $dirs) {
        Assert-PlainPath $dir
        if ($null -ne (Get-PathAttributes $dir)) { Assert-Owned $dir }
    }
    Assert-Closed
    Assert-RegistrationOwned
    $shell = New-Object -ComObject WScript.Shell
    $links = @(Get-ShortcutSpecs -SkipMissingFolders)
    foreach ($dir in $dirs) { Remove-Owned $dir }
    foreach ($spec in $links) {
        if (Test-OwnedShortcut $shell $spec) { Remove-Item -LiteralPath $spec.Path -Force }
    }
    if (Test-Path -LiteralPath $uninstallKey) {
        Assert-RegistrationOwned
        Remove-Item -LiteralPath $uninstallKey
    }
    Write-Host 'Removed Hakimi Desktop. Your local profile and history have been kept.'
    Write-Host 'If a sign-in link still opens the removed location, fully exit and reopen official Antigravity. If needed, repair the official installation.'
} finally { $lock.ReleaseMutex(); $lock.Dispose() }
