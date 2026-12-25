[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('All','Identity','Tcp','Steam','TcpChange','SteamChange','TcpLoss','SteamLoss','LateJoin','TcpCutQueued','TcpCutBound',
        'TcpCutRepeat','SteamCutQueued','SteamCutBound','SteamCutRepeat','TcpCutLive')][string]$Case='All',
    [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-b16-world-$PID"))
# Managed two-seat probes, memory transports only. Keep each Harmony configuration in its own process.
$ErrorActionPreference='Stop'
if ($Case -eq 'All') {
    $failures = 0
    $rows = 'Identity','Tcp','Steam','TcpChange','SteamChange','TcpLoss','SteamLoss','LateJoin',
            'TcpCutQueued','TcpCutBound','TcpCutRepeat','SteamCutQueued','SteamCutBound','SteamCutRepeat','TcpCutLive',
            'BossHits','BossClaim','BossExpiry','BossMixed'
    foreach ($row in $rows) {
        $script = if ($row.StartsWith('Boss')) { "$PSScriptRoot/Test-SharedLootFix4.ps1" } else { $PSCommandPath }
        & "$PSHOME/pwsh.exe" -NoProfile -File $script -Build $Build -RefDir $RefDir -Case $row -WorkDir "$WorkDir/$row"
        if ($LASTEXITCODE) { $failures++ }
    }
    Write-Output "B16 world cases=$($rows.Count) failures=$failures"
    exit [int]($failures -ne 0)
}
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$private = [IO.Directory]::CreateDirectory($WorkDir).FullName
$env:DCCM_OverridePath_CORE_ROOT = "$private/coremod"
try {
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
        '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    Write-Output "B16 $Case SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$private/GameProxy.dll"
    $files = if ($Case -eq 'Identity') {
        'TestKit.cs','hookhub/NativeMobIdentityScanTests.cs','hookhub/NativeMobIdentityCacheTests.cs','fixtures/B16WorldIdentity.cs'
    } else {
        'fixtures/ChallengeSeedJoin.cs','fixtures/TcpFixtureStream.cs','fixtures/RestartRecordingBridge.cs','fixtures/NetHostLobby.cs','fixtures/B16WorldJoin.cs'
    }
    $sources = $files | ForEach-Object {Join-Path $PSScriptRoot $_}
    $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References ($refs + $dll + "$private/GameProxy.dll") -AsPartsFixture
    if ($Case -eq 'Identity') {
        $failed = $checks.GetType('TwinCells.Tests.Offline.NativeMobIdentityScanTests',$true)::RunB16Identity()
    } else {
        $cut = if ($Case -match 'Cut(.+)$') { $Matches[1] } else { '' }
        $failed = $checks.GetType('ChallengeSeedJoin',$true)::RunB16Join($Case.StartsWith('Steam'),$Case.EndsWith('Loss'),$Case.EndsWith('Change'),$Case -eq 'LateJoin',$cut)
    }
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    $failed = 1
}
exit [int]($failed -ne 0)
