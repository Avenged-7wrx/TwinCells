[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('All','Rejected','Absent','HostExit','ClientExit','TitleHost','TitleClient','TitleCancel')][string]$Case = 'All')
$ErrorActionPreference = 'Stop'
if ($Case -eq 'All') {
    # Each first exit needs a fresh CLR and each SDK double has process-wide ownership.
    foreach ($scenario in 'Rejected','Absent','HostExit','ClientExit','TitleHost','TitleClient','TitleCancel') {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $scenario
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
    }
    Write-Host 'PASS Steam handoff and menu, all 7 cases'
    exit 0
}
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = 'SteamLifecycleProbe.cs','SteamTeardownFix4Probe.cs','SteamWorkerReplayFix4Probe.cs','SteamConvergenceFix5Probe.cs','SteamMenuFix6Probe.cs' |
    ForEach-Object { Join-Path "$PSScriptRoot/fixtures" $_ }
$refs = '0Harmony.dll','Steamworks.NET.dll' | ForEach-Object { Join-Path $RefDir $_ }
$probe = (& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References $refs).GetType('SteamLifecycleProbe', $true)
Write-Host "candidate=$((Get-FileHash -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Hash) case=$Case"
switch -Wildcard ($Case) {
    'Rejected' { $probe::RejectedHandoff((New-TestServer), (New-TestServer), $false) }
    'Absent' { $probe::RejectedHandoff((New-TestServer), (New-TestServer), $true) }
    '*Exit' {
        $probe::StartupPreparation((New-TestServer), (New-TestPeer 202 2), $Case -eq 'HostExit')
        $control = if ($Case -eq 'HostExit') { 'KICK' } else { 'BYE' }
        if (!$probe::Menu4((New-TestServer), (New-TestPeer 202 2), $control, 650, $false, $false)) {
            throw "First $control exit exceeded 1 ms or failed to deliver before leave"
        }
    }
    'Title*' { $probe::TitleHandoff((New-TestServer), $Case -eq 'TitleHost', $Case -eq 'TitleCancel') }
}
Write-Host "PASS $Case"
