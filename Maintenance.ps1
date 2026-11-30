[CmdletBinding()]
param([ValidateSet('Status','Refresh','Doctor')][string]$Action = 'Status', [string]$SourceDir)

. (Join-Path $PSScriptRoot 'Installer.Common.ps1')
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
$privateHost = Join-Path $installDir 'host'
$work = Join-Path $installDir '.host-refresh'
$old = Join-Path $work 'previous'
$candidate = Join-Path $work 'candidate'
$originFile = Join-Path $installDir '.hakimi-origin.json'
$result = [ordered]@{
    ok = $false; state = 'error'; installedVersion = $null; sourceVersion = $null
    sourceDir = $null; message = ''; recoveryPending = $false
}

function Restore-InterruptedRefresh {
    if ($null -eq (Get-PathAttributes $work)) { return }
    Assert-Owned $work
    Assert-Closed -OnlyHost
    Assert-PlainPath $old
    if (![IO.Directory]::Exists($privateHost)) {
        if (![IO.Directory]::Exists($old)) { throw 'The private host is missing. Rerun the package installer.' }
        Assert-SignedDesktop $old
        [IO.Directory]::Move($old, $privateHost)
    }
    # Never discard a previous host unless the active copy is present and authentic.
    Assert-SignedDesktop $privateHost
    Remove-Owned $work
}

function Update-PrivateHost([string]$Source, [version]$Expected) {
    Assert-Closed -OnlyHost
    [void][IO.Directory]::CreateDirectory($work)
    [IO.File]::WriteAllText((Join-Path $work $ownerFile), $installId)
    $activated = $false
    try {
        Copy-DesktopHost $Source $candidate
        if ((Get-DesktopVersion $candidate) -ne $Expected) { throw 'Source version changed while staging.' }
        Assert-Closed -OnlyHost
        [IO.Directory]::Move($privateHost, $old)
        try {
            [IO.Directory]::Move($candidate, $privateHost)
            $activated = $true
        }
        catch {
            if (![IO.Directory]::Exists($privateHost)) { [IO.Directory]::Move($old, $privateHost) }
            throw
        }
        try { Write-DesktopOrigin $installDir $Source }
        catch {
            # Treat activation and its source metadata as one update.
            $activated = $false
            [IO.Directory]::Move($privateHost, $candidate)
            [IO.Directory]::Move($old, $privateHost)
            throw
        }
    } finally {
        # If rollback itself was interrupted leave the authentic previous copy for the next Refresh.
        if ($activated -or ![IO.Directory]::Exists($old)) { Remove-Owned $work }
    }
}

function Invoke-DesktopMaintenance {
    Assert-Owned $installDir
    Assert-PlainPath $privateHost
    Assert-PlainPath $work
    Assert-PlainPath $originFile
    $result.recoveryPending = $null -ne (Get-PathAttributes $work)
    if ($Action -eq 'Refresh') {
        Set-Location -LiteralPath $env:TEMP
        [Environment]::CurrentDirectory = $env:TEMP
        Restore-InterruptedRefresh
        $result.recoveryPending = $false
    }
    if ($Action -eq 'Doctor') {
        $homePath = [Environment]::GetFolderPath('UserProfile')
        $plugin = Join-Path $installDir 'plugin'
        $installedPlugin = Join-Path $homePath '.gemini\config\plugins\hakimi-usage\plugin.json'
        $result.doctor = [ordered]@{
            hostPath = (Join-Path $privateHost 'Antigravity.exe'); hostSigner = $null; sourceSigner = $null
            originFile = $originFile
            privateVendorUpdateManifestPresent = [IO.File]::Exists((Join-Path $privateHost 'resources\app-update.yml'))
            profilePath = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'HakimiDesktop\Profile')
            archives = @(foreach ($name in @('antigravity','antigravity-cli')) {
                $path = Join-Path $homePath ".gemini\$name\brain"
                @{ path = $path; exists = [IO.Directory]::Exists($path) }
            })
            bundledPluginPath = $plugin
            dashboardPresent = [IO.File]::Exists((Join-Path $plugin 'snapshot.cjs'))
            bundledPluginPresent = [IO.File]::Exists((Join-Path $plugin 'plugin.json'))
            installedPluginManifest = $installedPlugin
            installedPluginManifestPresent = [IO.File]::Exists($installedPlugin)
        }
    }
    if (![IO.Directory]::Exists($privateHost) -and $result.recoveryPending) {
        $result.state = 'recoveryPending'
        $result.message = 'Run Refresh to restore the interrupted host swap.'
        return
    }
    Assert-SignedDesktop $privateHost
    $installed = Get-DesktopVersion $privateHost
    $result.installedVersion = $installed.ToString()
    if ($Action -eq 'Doctor') { $result.doctor.hostSigner = 'Google LLC' }
    $source = $SourceDir
    if (!$source -and [IO.File]::Exists($originFile)) {
        $record = [IO.File]::ReadAllText($originFile) | ConvertFrom-Json
        if ($record.schema -ne 1) { throw 'Unsupported source record. Rerun the package installer.' }
        $source = [string]$record.sourceDir
    }
    if ($source) {
        Assert-LocalSource $source
        $result.sourceDir = $source
        Assert-PlainPath $source
    }
    if (!$source -or ![IO.Directory]::Exists($source)) {
        $result.state = 'sourceMissing'
        $result.message = 'Official source is missing. Reinstall the official desktop or provide its folder with -SourceDir.'
        return
    }
    if ($Action -eq 'Refresh') {
        $source = Get-LongExistingPath $source
        Assert-Disjoint $source (Get-LongExistingPath $installDir)
    } else {
        # Status and Doctor need no temporary Add-Type compiler output.
        $source = [IO.Path]::GetFullPath($source)
        Assert-Disjoint $source $installDir
    }
    Assert-PlainPath (Join-Path $source 'resources\app-update.yml')
    if (![IO.File]::Exists((Join-Path $source 'resources\app-update.yml'))) { throw 'Unsupported official updater layout.' }
    Assert-SignedDesktop $source
    if ($Action -eq 'Doctor') { $result.doctor.sourceSigner = 'Google LLC' }
    $new = Get-DesktopVersion $source
    $result.sourceVersion = $new.ToString()
    $result.sourceDir = $source
    if ($new -lt $installed) {
        $result.state = 'localAhead'
        $result.message = 'The private desktop is newer than the official source.'
    } elseif ($new -eq $installed) {
        if ($Action -eq 'Refresh' -and $SourceDir) { Write-DesktopOrigin $installDir $source }
        $result.state = 'upToDate'
        $result.message = 'The desktop versions match.'
    } elseif ($Action -eq 'Refresh') {
        Update-PrivateHost $source $new
        $result.state = 'updated'
        $result.installedVersion = $new.ToString()
        $result.message = 'The private host has been refreshed from the installed official desktop.'
    } else {
        $result.state = 'updateAvailable'
        $result.message = 'A newer desktop is available in the official installation.'
    }
    $result.ok = $true
    if ($result.recoveryPending) {
        $result.state = 'recoveryPending'
        $result.message = 'A previous refresh left staging files. Run Refresh to finish recovery.'
    }
}

$lock = $null
try {
    $lock = Enter-InstallerLock
    Invoke-DesktopMaintenance
} catch {
    $result.ok = $false
    $result.state = 'error'
    $result.message = $_.Exception.Message
} finally {
    if ($lock) { $lock.ReleaseMutex(); $lock.Dispose() }
}
$result | ConvertTo-Json -Depth 5 -Compress
if ($result.state -eq 'error') { exit 1 }
exit 0
