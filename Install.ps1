[CmdletBinding()]
param([string]$SourceDir, [string]$ReleaseArchive, [string]$ExpectedSha256)

. (Join-Path $PSScriptRoot 'Installer.Common.ps1')
$files = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'Release.Files.psd1')
$packageVersion = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VERSION')).Trim()
if ($packageVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid package VERSION.' }
if ([bool]$ReleaseArchive -ne [bool]$ExpectedSha256 -or ($ExpectedSha256 -and $ExpectedSha256 -notmatch '^[0-9a-fA-F]{64}$')) {
    throw 'Prebuilt installation requires -ReleaseArchive and its independently obtained -ExpectedSha256.'
}
$appearanceDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'HakimiDesktop\Appearance'
$userIcon = Join-Path $appearanceDir 'launcher.ico'

function Assert-RepositoryFile([string]$Path) {
    Assert-PlainPath $Path
    $slug = [IO.File]::ReadAllText($Path).Trim()
    if ($slug -notmatch '^[a-zA-Z0-9][a-zA-Z0-9-]{0,38}/[a-zA-Z0-9._-]{1,100}$' -or $slug -match '/\.{1,2}$') {
        throw 'Invalid GitHub repository in release-repository.txt.'
    }
}

function Copy-VerifiedRelease([string]$Target) {
    Add-Type -AssemblyName System.IO.Compression
    $file = (Get-Item -LiteralPath $ReleaseArchive -Force).FullName
    Assert-PlainPath $file
    $stream = [IO.File]::Open($file, 'Open', 'Read', 'Read')
    try {
        if ($stream.Length -gt 64MB) { throw 'Unexpectedly large release archive.' }
        $hash = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
        finally { $hash.Dispose() }
        if ($actual -ine $ExpectedSha256) { throw 'Release ZIP SHA-256 does not match the trusted digest.' }
        # Extract only owned runtime files from the same open handle that was hashed.
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $required = @('Hakimi.exe','release-repository.txt') + $files.Runtime
            $seen = @{}
            [long]$total = 0
            foreach ($entry in $zip.Entries) {
                if ($entry.FullName -cnotin $required) { continue }
                if ($seen.ContainsKey($entry.FullName)) { throw "Duplicate release entry: $($entry.FullName)" }
                $seen[$entry.FullName] = $true
                $total += $entry.Length
                if ($total -gt 64MB) { throw 'Unexpectedly large release contents.' }
                $dest = Join-Path $Target $entry.FullName
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
                $inputStream = $entry.Open()
                try {
                    $outputStream = [IO.File]::Open($dest, 'CreateNew', 'Write', 'None')
                    try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
                } finally { $inputStream.Dispose() }
            }
            if ($seen.Count -ne $required.Count) { throw 'The CI release is missing required files.' }
            Assert-RepositoryFile (Join-Path $Target 'release-repository.txt')
            $launcher = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $Target 'Hakimi.exe'))
            if ($launcher.Name -ne 'Hakimi' -or $launcher.Version.ToString() -ne "$packageVersion.0") {
                throw 'CI launcher does not match this package version.'
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

function Ensure-UserIcon([string]$DefaultIcon) {
    Assert-PlainPath $userIcon
    if ($null -ne (Get-PathAttributes $appearanceDir)) { Assert-Owned $appearanceDir }
    else {
        [void][IO.Directory]::CreateDirectory($appearanceDir)
        [IO.File]::WriteAllText((Join-Path $appearanceDir $ownerFile), $installId)
    }
    if (![IO.File]::Exists($userIcon)) { [IO.File]::Copy($DefaultIcon, $userIcon, $false) }
}

function Find-DesktopSource {
    foreach ($base in @($programsDir, $env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if (!$base) { continue }
        foreach ($name in @('Antigravity', 'Google\Antigravity')) {
            $candidate = Join-Path $base $name
            if (Test-DesktopLayout $candidate) { return $candidate }
        }
    }
    $registryRoots = @('HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')
    foreach ($key in $registryRoots) {
        foreach ($entry in (Get-ItemProperty -Path "$key\*" -ErrorAction SilentlyContinue)) {
            if ($entry.PSObject.Properties['DisplayName'] -and
                $entry.DisplayName -in @('Antigravity', 'Google Antigravity', 'Antigravity Desktop') -and
                $entry.PSObject.Properties['InstallLocation'] -and $entry.InstallLocation) {
                try { Assert-LocalSource $entry.InstallLocation } catch { continue }
                if (Test-DesktopLayout $entry.InstallLocation) { return $entry.InstallLocation }
            }
        }
    }
    Add-Type -AssemblyName System.Windows.Forms
    $picker = New-Object Windows.Forms.FolderBrowserDialog
    try {
        $picker.Description = 'Choose the installed Google Antigravity Desktop folder containing Antigravity.exe.'
        $picker.ShowNewFolderButton = $false
        if ($picker.ShowDialog() -ne [Windows.Forms.DialogResult]::OK) { throw 'No source selected.' }
        return $picker.SelectedPath
    } finally { $picker.Dispose() }
}

$lock = Enter-InstallerLock
try {
    if (!$SourceDir) { $SourceDir = Find-DesktopSource }
    Assert-LocalSource ($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SourceDir))
    $srcItem = Get-Item -LiteralPath $SourceDir -Force
    if (!$srcItem.PSIsContainer) { throw '-SourceDir must be an installation directory.' }
    Assert-PlainPath $srcItem.FullName
    Assert-LocalSource $srcItem.FullName
    $source = Get-LongExistingPath $srcItem.FullName
    Assert-SignedDesktop $source
    if (![IO.File]::Exists((Join-Path $source 'resources\app-update.yml'))) {
        throw "Unsupported desktop updater layout: expected resources\app-update.yml in the official installation."
    }
    Assert-PlainPath $programsDir
    [void][IO.Directory]::CreateDirectory($programsDir)
    $base = Get-LongExistingPath $programsDir
    foreach ($dir in @($installDir, $stageDir, $previousDir)) {
        Assert-Disjoint $source (Join-Path $base ([IO.Path]::GetFileName($dir)))
        Assert-PlainPath $dir
        if ($null -ne (Get-PathAttributes $dir)) { Assert-Owned $dir }
    }
    Assert-Closed
    Assert-RegistrationOwned
    # Recover a previous run interrupted between the two same-volume renames.
    if (![IO.Directory]::Exists($installDir) -and [IO.Directory]::Exists($previousDir)) {
        [IO.Directory]::Move($previousDir, $installDir)
    }
    $sourceVersion = Get-DesktopVersion $source
    $existing = Join-Path $installDir 'host'
    Assert-PlainPath (Join-Path $existing 'Antigravity.exe')
    Assert-PlainPath (Join-Path $existing 'resources\app.asar')
    if (Test-DesktopLayout $existing) {
        try { $installedVersion = Get-DesktopVersion $existing }
        catch { $installedVersion = $null; Write-Warning 'The owned private host version is unreadable; repairing it.' }
        if ($installedVersion -and $sourceVersion -lt $installedVersion) {
            throw "The private host is newer ($installedVersion). Update the official source first."
        }
    }
    Assert-PlainPath $userIcon
    if ($null -ne (Get-PathAttributes $appearanceDir)) { Assert-Owned $appearanceDir }
    $shell = New-Object -ComObject WScript.Shell
    $links = @(Get-ShortcutSpecs)
    foreach ($spec in $links) {
        if (($null -ne (Get-PathAttributes $spec.Path)) -and !(Test-OwnedShortcut $shell $spec)) {
            throw "A different shortcut or file already exists at $($spec.Path)"
        }
    }
    Remove-Owned $stageDir
    Remove-Owned $previousDir
    [void][IO.Directory]::CreateDirectory($stageDir)
    [IO.File]::WriteAllText((Join-Path $stageDir $ownerFile), $installId)
    try {
        $hostDir = Join-Path $stageDir 'host'
        Write-Host "Copying and verifying Antigravity Desktop from $source"
        Copy-DesktopHost $source $hostDir
        if ((Get-DesktopVersion $hostDir) -ne $sourceVersion) { throw 'Source version changed while staging. Retry installation.' }
        Write-DesktopOrigin $stageDir $source
        if ($ReleaseArchive) {
            Copy-VerifiedRelease $stageDir
        } else {
            foreach ($file in $files.Runtime) {
                $destination = Join-Path $stageDir $file
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                [IO.File]::Copy((Join-Path $PSScriptRoot $file), $destination)
            }
            $sourceRepo = Join-Path $PSScriptRoot 'release-repository.txt'
            if ([IO.File]::Exists($sourceRepo)) {
                Assert-RepositoryFile $sourceRepo
                [IO.File]::Copy($sourceRepo, (Join-Path $stageDir 'release-repository.txt'))
            }
            & (Join-Path $PSScriptRoot 'Build-Launcher.ps1') -OutputPath (Join-Path $stageDir 'Hakimi.exe')
        }
        Ensure-UserIcon (Join-Path $stageDir 'hakimi.ico')
        Assert-Closed
        if ([IO.Directory]::Exists($installDir)) { [IO.Directory]::Move($installDir, $previousDir) }
        try { [IO.Directory]::Move($stageDir, $installDir) }
        catch {
            if ([IO.Directory]::Exists($previousDir) -and ![IO.Directory]::Exists($installDir)) {
                [IO.Directory]::Move($previousDir, $installDir)
            }
            throw
        }
    } finally { Remove-Owned $stageDir }
    foreach ($spec in $links) {
        if ($null -ne (Get-PathAttributes $spec.Path)) {
            if (!(Test-OwnedShortcut $shell $spec)) { throw "A different file appeared at $($spec.Path)" }
        }
        $shortcut = $shell.CreateShortcut($spec.Path)
        $shortcut.TargetPath = $launcherPath
        $shortcut.IconLocation = "$userIcon,0"
        $shortcut.Arguments = $spec.Arguments
        $shortcut.WorkingDirectory = $installDir
        $shortcut.Description = 'Hakimi Desktop launcher'
        $shortcut.Save()
    }
    Assert-RegistrationOwned
    if (!(Test-Path -LiteralPath $uninstallKey)) { [void](New-Item -Path $uninstallKey -Force) }
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $uninstallScript = Join-Path $installDir 'Uninstall.ps1'
    [void](New-ItemProperty -LiteralPath $uninstallKey -Name 'HakimiOwner' -Value $installId -PropertyType String -Force)
    $registration = @{
        DisplayName = 'Hakimi Desktop'
        DisplayVersion = $packageVersion
        DisplayIcon = $launcherPath
        InstallLocation = $installDir
        UninstallString = ('"{0}" -NoProfile -File "{1}"' -f $psExe, $uninstallScript)
    }
    foreach ($name in $registration.Keys) {
        [void](New-ItemProperty -LiteralPath $uninstallKey -Name $name -Value $registration[$name] -PropertyType String -Force)
    }
    Remove-Owned $previousDir
    Write-Host "Installed Hakimi Desktop. Start it from the desktop or Start menu: $launcherPath"
} finally { $lock.ReleaseMutex(); $lock.Dispose() }
