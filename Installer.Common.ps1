# Shared by the current-user installer and uninstaller (Windows PowerShell 5.1).
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$installId = 'HakimiDesktop-Windows-30d5f05e-1a73-48d0-9e9d-aa8e400ec99e'
$ownerFile = '.hakimi-desktop-owner'
$programsDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs'
$installDir = Join-Path $programsDir 'HakimiDesktop'
$stageDir = "$installDir.pending"
$previousDir = "$installDir.previous"
$launcherPath = Join-Path $installDir 'Hakimi.exe'
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$installId"

function Get-PathAttributes([string]$Path) {
    try { return [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException] { return $null }
    catch [IO.DirectoryNotFoundException] { return $null }
}

function Assert-PlainPath([string]$Path) {
    $part = [IO.Path]::GetFullPath($Path)
    while ($part) {
        $attrs = Get-PathAttributes $part
        if ($null -ne $attrs -and ($attrs -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing a link or junction at $part"
        }
        $part = [IO.Path]::GetDirectoryName($part)
    }
}

function Get-PlainChildren([string]$Dir) {
    foreach ($entry in (Get-ChildItem -LiteralPath $Dir -Force)) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing a link or junction at $($entry.FullName)"
        }
        $entry
        if ($entry.PSIsContainer) { Get-PlainChildren $entry.FullName }
    }
}

function Assert-Owned([string]$Dir) {
    Assert-PlainPath $Dir
    $marker = Join-Path $Dir $ownerFile
    Assert-PlainPath $marker
    if (![IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker) -cne $installId) {
        throw "This folder does not belong to Hakimi Desktop: $Dir"
    }
}

function Remove-Owned([string]$Dir) {
    if ($null -eq (Get-PathAttributes $Dir)) { return }
    Assert-Owned $Dir
    Get-PlainChildren $Dir | Out-Null
    # Keep the ownership marker until all other files are gone, including on retry.
    foreach ($entry in (Get-ChildItem -LiteralPath $Dir -Force)) {
        if ($entry.Name -ne $ownerFile) {
            Remove-Item -LiteralPath $entry.FullName -Recurse -Force
        }
    }
    $marker = Join-Path $Dir $ownerFile
    Remove-Item -LiteralPath $marker -Force
    try { [IO.Directory]::Delete($Dir) }
    catch {
        # Windows can still hold an empty directory as another process's working directory.
        # Leave ownership intact so retrying after that process exits can finish removal.
        if ([IO.Directory]::Exists($Dir)) {
            Assert-PlainPath $Dir
            [IO.File]::WriteAllText($marker, $installId)
        }
        throw
    }
}

function Enter-InstallerLock {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $mutex = New-Object Threading.Mutex($false, "Global\$installId-$sid")
    try {
        try { $held = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (!$held) { throw 'Another Hakimi installation or removal is running.' }
        return $mutex
    } catch { $mutex.Dispose(); throw }
}

function Assert-Closed([switch]$OnlyHost) {
    $prefixes = @("$installDir\", "$previousDir\")
    if ($OnlyHost) { $prefixes = @("$installDir\host\", "$installDir\.host-refresh\") }
    foreach ($process in (Get-Process)) {
        try { $exe = $process.Path } catch { continue }
        if (!$exe) { continue }
        foreach ($prefix in $prefixes) {
            if ($exe.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                if ($OnlyHost) { throw "Close the private Antigravity chat window and its host processes, then retry (PID $($process.Id))." }
                throw "Close Hakimi Desktop and its tray window, then retry (PID $($process.Id))."
            }
        }
    }
}

function Get-ShortcutSpecs([switch]$SkipMissingFolders) {
    # Unicode shell names, with an ASCII source compatible with Windows PowerShell 5.1.
    $name = -join ([char[]]@(0x54C8, 0x57FA, 0x7C73))
    $usageName = $name + (-join ([char[]]@(0x7528, 0x91CF)))
    $maintenanceName = $name + (-join ([char[]]@(0x7EF4, 0x62A4)))
    foreach ($id in @('Programs', 'DesktopDirectory')) {
        $folder = [Environment]::GetFolderPath($id)
        if (!$folder -or ![IO.Directory]::Exists($folder)) {
            if ($SkipMissingFolders) { continue }
            throw "Missing Windows folder: $id"
        }
        [pscustomobject]@{ Path = (Join-Path $folder "$name.lnk"); Arguments = '' }
        if ($id -eq 'Programs') {
            [pscustomobject]@{ Path = (Join-Path $folder "$usageName.lnk"); Arguments = '--dashboard' }
            [pscustomobject]@{ Path = (Join-Path $folder "$maintenanceName.lnk"); Arguments = '--maintenance' }
        }
    }
}

function Test-OwnedShortcut($Shell, $Spec) {
    $Path = $Spec.Path
    $attrs = Get-PathAttributes $Path
    if ($null -eq $attrs) { return $false }
    if (($attrs -band [IO.FileAttributes]::ReparsePoint) -or ($attrs -band [IO.FileAttributes]::Directory)) {
        return $false
    }
    $link = $Shell.CreateShortcut($Path)
    return $link.TargetPath -ieq $launcherPath -and $link.Description -ceq 'Hakimi Desktop launcher' -and [string]$link.Arguments -ceq $Spec.Arguments
}

function Assert-RegistrationOwned {
    if (Test-Path -LiteralPath $uninstallKey) {
        $owner = (Get-Item -LiteralPath $uninstallKey).GetValue('HakimiOwner')
        if ($owner -cne $installId) { throw "A different program owns the registry entry: $uninstallKey" }
    }
}

function Test-DesktopLayout([string]$Dir) {
    return ([IO.File]::Exists((Join-Path $Dir 'Antigravity.exe')) -and
        [IO.File]::Exists((Join-Path $Dir 'resources\app.asar')))
}

function Assert-SignedDesktop([string]$Dir) {
    $exe = Join-Path $Dir 'Antigravity.exe'
    Assert-PlainPath $exe
    Assert-PlainPath (Join-Path $Dir 'resources\app.asar')
    if (!(Test-DesktopLayout $Dir)) { throw "Missing Antigravity.exe or resources\app.asar in $Dir" }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    if ($version.ProductName -notmatch 'Antigravity' -or $version.ProductName -match '\bIDE\b') {
        throw "Expected Antigravity Desktop. File product name: $($version.ProductName)"
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $exe
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Google LLC') {
        throw "Expected Antigravity.exe with a valid Google LLC signature: $exe ($($signature.Status))"
    }
}

function Get-LongExistingPath([string]$Path) {
    if (!('HakimiSetupPath' -as [type])) {
        Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using System.Text;
public static class HakimiSetupPath {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern uint GetLongPathName(string path, StringBuilder buffer, uint length);
}
'@
    }
    $buffer = New-Object Text.StringBuilder 32768
    $n = [HakimiSetupPath]::GetLongPathName([IO.Path]::GetFullPath($Path), $buffer, $buffer.Capacity)
    if (!$n -or $n -ge $buffer.Capacity) { throw "Cannot verify canonical path: $Path" }
    return $buffer.ToString().TrimEnd('\')
}

function Assert-Disjoint([string]$Source, [string]$Target) {
    $a = "$Source\"
    $b = "$Target\"
    if ($a.StartsWith($b, [StringComparison]::OrdinalIgnoreCase) -or
        $b.StartsWith($a, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Source and destination overlap: $Source and $Target"
    }
}

function Copy-TreeVerified([string]$Source, [string]$Destination, [switch]$DesktopHost) {
    Assert-PlainPath $Source
    # Enumerate before writing. Reject reparse points instead of following them into other trees.
    $entries = @(Get-PlainChildren $Source)
    [void][IO.Directory]::CreateDirectory($Destination)
    foreach ($entry in $entries) {
        $relative = $entry.FullName.Substring($Source.Length).TrimStart('\')
        # The local installer/maintenance tools refresh this private desktop copy. Keep the
        # vendor update manifest and the vendor product's uninstallers at the official site.
        if ($DesktopHost -and !$entry.PSIsContainer -and
            ($relative -ieq 'resources\app-update.yml' -or
             $relative -match '^(?:Uninstall(?: (?:Google )?Antigravity(?: Desktop)?)?|unins\d+|uninst)\.exe$')) {
            continue
        }
        $out = Join-Path $Destination $relative
        if ($entry.PSIsContainer) { [void][IO.Directory]::CreateDirectory($out); continue }
        [IO.File]::Copy($entry.FullName, $out, $false)
        if ((Get-FileHash -LiteralPath $entry.FullName).Hash -ne (Get-FileHash -LiteralPath $out).Hash) {
            throw "Source changed or copy verification failed: $relative"
        }
    }
}

function Assert-LocalSource([string]$Directory) {
    if ($Directory -notmatch '^[A-Za-z]:\\') { throw 'Expected a local absolute Windows installation path.' }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Directory))
    if ($drive.DriveType -notin @('Fixed','Removable')) { throw 'The official application must be on a local drive.' }
}

function Get-DesktopVersion([string]$Dir) {
    $metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Dir 'Antigravity.exe'))
    $value = ([string]$metadata.ProductVersion).Trim()
    if ($value -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw "Unsupported desktop product version '$value'." }
    $parsed = [version]$value
    if ($parsed.Revision -lt 0) { return [version]($value + '.0') }
    return $parsed
}

function Copy-DesktopHost([string]$Source, [string]$OutDir) {
    $asar = Join-Path $Source 'resources\app.asar'
    $exe = Join-Path $Source 'Antigravity.exe'
    $before = (Get-FileHash -LiteralPath $asar).Hash
    $exeBefore = (Get-FileHash -LiteralPath $exe).Hash
    Copy-TreeVerified $Source $OutDir -DesktopHost
    if ($before -ne (Get-FileHash -LiteralPath $asar).Hash -or
        $exeBefore -ne (Get-FileHash -LiteralPath $exe).Hash) {
        throw 'The official installation changed during the copy. Wait for its update and retry.'
    }
    Assert-SignedDesktop $OutDir
}

function Write-DesktopOrigin([string]$Root, [string]$Source) {
    $path = Join-Path $Root '.hakimi-origin.json'
    Assert-PlainPath $path
    $temporary = Join-Path $Root ('.hakimi-origin-' + [guid]::NewGuid().ToString('N') + '.tmp')
    $value = @{ schema = 1; sourceDir = $Source } | ConvertTo-Json -Compress
    try {
        [IO.File]::WriteAllText($temporary, $value)
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($temporary, $path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $path) }
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}
