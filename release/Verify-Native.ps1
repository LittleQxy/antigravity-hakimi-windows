[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') { throw 'Run only on a clean GitHub-hosted Windows runner.' }
$checkout = Split-Path -Parent $PSScriptRoot
$work = Join-Path $env:RUNNER_TEMP ('hakimi-smoke-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$pkg = Join-Path $work 'release'
Expand-Archive -LiteralPath $Archive -DestinationPath $pkg
$setup = Join-Path $pkg 'HakimiSetup.exe'
$expected = ([IO.File]::ReadAllText((Join-Path $pkg 'VERSION'))).Trim()
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\HakimiDesktop'
$arp = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HakimiDesktop-Windows-30d5f05e-1a73-48d0-9e9d-aa8e400ec99e'
if ((Test-Path -LiteralPath $root) -or (Test-Path -LiteralPath $arp)) { throw 'Runner already has a Hakimi installation.' }

. (Join-Path $checkout 'tests/Verify-HostIntegration.ps1')
& (Join-Path $checkout 'tests/Verify-DesktopControls.ps1') -Launcher (Join-Path $pkg 'Hakimi.exe')
$harness = Join-Path $work 'checks.exe'
& (Join-Path $checkout 'Build-Launcher.ps1') -OutputPath $harness -VerificationHarness

function Invoke-Native([string]$Exe, [string[]]$Arguments, [int]$ExpectedExit=0) {
    $stdout = Join-Path $work (([guid]::NewGuid().ToString('N')) + '.out')
    $stderr = $stdout + '.err'
    $quoted = @($Arguments | ForEach-Object {
        if ($_.Contains('"')) { throw 'Unexpected quote in fixture input.' }
        '"' + $_ + '"'
    }) -join ' '
    $p = Start-Process -FilePath $Exe -ArgumentList $quoted -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -Wait
    $text = [IO.File]::ReadAllText($stdout)
    $err = [IO.File]::ReadAllText($stderr)
    if ($p.ExitCode -ne $ExpectedExit) { throw "$Exe $Arguments returned $($p.ExitCode). $text $err" }
    return $text
}

$previousPolicy = [Environment]::GetEnvironmentVariable('PSExecutionPolicyPreference','Process')
try {
    # The orchestration remains an already-loaded CI script. Every executable below inherits Restricted.
    $env:PSExecutionPolicyPreference = 'Restricted'
    $policy = & (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -NonInteractive -Command Get-ExecutionPolicy
    if ($LASTEXITCODE -ne 0 -or $policy -ne 'Restricted') { throw "Expected effective Restricted policy, got $policy" }
    Write-Host 'Verified effective Windows PowerShell policy: Restricted.'
    Invoke-Native $harness @('fresh',$pkg)
    Write-Host 'Installing real official Google desktop source through the published native setup.'
    Invoke-Native $setup @('--offline','--fetch-official','--quiet') 1
    Invoke-Native $setup @('--offline','--source-dir',$pkg,'--quiet') 1
    Invoke-Native $setup @('--fetch-official','--quiet')
    # Rehydrate from the authenticated installer cache, without consulting the release feed again.
    Invoke-Native $setup @('--offline','--quiet')
    $state = (Invoke-Native $setup @('--doctor','--quiet')) | ConvertFrom-Json
    if (!$state.ok -or $state.doctor.privateVendorUpdateManifestPresent -or !$state.doctor.bundledPluginPresent) {
        throw ('Native doctor failed: ' + ($state | ConvertTo-Json -Depth 4 -Compress))
    }
    $exe = Join-Path $root 'host\Antigravity.exe'
    $source = Join-Path $state.sourceDir 'Antigravity.exe'
    foreach ($item in @(@{prefix='host';image=$exe},@{prefix='source';image=$source})) {
        $prefix = $item.prefix
        $signature = Get-AuthenticodeSignature -LiteralPath $item.image
        $trust = $state.doctor.($prefix+'Trust')
        if ($trust -eq 'googleSignedExecutable') {
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Google LLC' -or
                $state.doctor.($prefix+'Signer') -ne 'Google LLC') { throw "Invalid embedded signature for $prefix." }
        } elseif ($trust -eq 'googleSignedInstallerPayload') {
            if ($signature.Status -ne 'NotSigned' -or $state.doctor.($prefix+'Signer') -or
                $state.doctor.($prefix+'CarrierSigner') -ne 'Google LLC') { throw "Unexpected unsigned payload status for $prefix." }
            $carrierSignature = Get-AuthenticodeSignature -LiteralPath $state.doctor.($prefix+'CarrierPath')
            if ($carrierSignature.Status -ne 'Valid' -or $carrierSignature.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Google LLC') {
                throw "Invalid independent Google carrier signature check for $prefix."
            }
        } else { throw "Missing native official trust evidence for $prefix." }
    }
    if ((Get-FileHash -LiteralPath $exe).Hash -ne (Get-FileHash -LiteralPath $source).Hash) { throw 'Official desktop image changed during installation.' }
    Test-HakimiHostIntegration -Launcher (Join-Path $root 'Hakimi.exe') -PrivateHost (Join-Path $root 'host') -SourceDir $state.sourceDir
    $reg = Get-ItemProperty -LiteralPath $arp
    if ($reg.DisplayVersion -ne $expected -or $reg.UninstallString -notmatch 'HakimiSetup\.exe" --uninstall$') { throw 'Native ARP registration incorrect.' }
    foreach ($run in @('upgrade','lifecycle','integrity')) { Invoke-Native $harness @($run,$pkg) }
    Invoke-Native $harness @('crash',$pkg) 73
    Invoke-Native $harness @('recover',$pkg)
    # Exercise the installed executable's self-removal relay, as used by Add/Remove Programs.
    $scratch = [IO.Path]::GetTempPath()
    $previousWorkers = @([IO.Directory]::GetDirectories($scratch,'Hakimi-remove-*'))
    Invoke-Native (Join-Path $root 'HakimiSetup.exe') @('--uninstall','--quiet')
    $deadline = [datetime]::UtcNow.AddSeconds(90)
    do {
        $newWorkers = @([IO.Directory]::GetDirectories($scratch,'Hakimi-remove-*') | Where-Object { $_ -notin $previousWorkers })
        $pending = (Test-Path -LiteralPath $root) -or (Test-Path -LiteralPath $arp) -or
            (Test-Path -LiteralPath ($root + '.setup-transaction')) -or $newWorkers.Count -ne 0
        if ($pending) { Start-Sleep -Milliseconds 300 }
    } while ($pending -and [datetime]::UtcNow -lt $deadline)
    if ($pending) { throw 'Uninstall left an installation, registration, pending transaction, or a temporary worker.' }
    foreach ($dir in @([Environment]::GetFolderPath('Programs'),[Environment]::GetFolderPath('DesktopDirectory'))) {
        foreach ($suffix in @('',(-join ([char[]]@(0x7528,0x91CF))),(-join ([char[]]@(0x7EF4,0x62A4))),(-join ([char[]]@(0x767B,0x5F55))))) {
            $name = (-join ([char[]]@(0x54C8,0x57FA,0x7C73))) + $suffix + '.lnk'
            if ([IO.File]::Exists((Join-Path $dir $name))) { throw "Uninstall left a shortcut at $dir." }
        }
    }
    if (![IO.File]::Exists($source)) { throw 'Uninstall removed official cached source.' }
    Write-Host "Native setup/doctor/real host refresh/transaction recovery/ARP uninstall passed ($expected; Google $($state.installedVersion))."
} finally {
    [Environment]::SetEnvironmentVariable('PSExecutionPolicyPreference',$previousPolicy,'Process')
}
