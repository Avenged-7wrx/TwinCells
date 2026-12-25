[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [string]$Case='All', [switch]$Steam, [int]$OneWayMs)
# NET13-XFIXB. Who owns the enemies while the players stand in different rooms of one floor: both seats, their registries, ids,
# manifests and the hooks around a strike and a death. Managed proxies, memory transports and a fixture clock. Fresh pwsh 7 per row.
$ErrorActionPreference='Stop'
if ($Case -eq 'All') {
    $rows = @(foreach ($name in 'GuestGoesFirst','HostGoesAndReturns','TenTrips','HostWasThere','BothApart','MidFight','LastBlow','HostKillsFirst','DownedPlayers',
        'LateArrival','LateJoiner','SleepingCorpse','FreshGuest','FloorGone','RestartApart','SpecialEnemies','SummonSeenTwice','SummonTogether','HostSummonDied','LateBirths','BornAtTheDoor','HeldBirth','OldPlaces','Twins',
        'HeldPlayed','MimicGuestWalks','PlannedBeside','PlannedAlone','PlannedElsewhere','PlannedGuestWalks','PlannedGuestWalksFirst','PlannedReturnsAlone','PlannedForgotten','PlannedThenSummon','TwinAtTheDoor','OldSummon','OldDeathMimic','OldDeathCrow','FeetOnTheGround','AmbushHasFallen','AmbushFellFarAway','RolledCell','LeftTheWorld','LeftWhileAway','LeftBornWhileAway','LeftBeforeHeCame','LeftDuringTheJoin','LeftNotSure','StruckGhost','OutForAMoment','CrowHasLeft','FollowedInside','MeetWorm','MeetCrow','MeetMimic','MeetBoss',
        'HostForgets','OtherRift','UnheardStrikes','RestoredFloor','RestoredInside','RestoredOneCell','RestoredCellEdge','SharedLootDrops','Silence','SessionOver','Hostile','OwnerCost',
        'DeathWaitsForGuest','DeathWaitsSharedLoot','MaskedKillLeft','HealthGuestFirst','HealthHostWasThere','HealthSecondVisit','HealthRestored','HealthLateAnswer','HealthLongAnswer','HealthOtherRift','HealthUnscaled') { ,@($name) })
    $rows += @(foreach ($name in 'GuestGoesFirst','HostGoesAndReturns','BothApart') { ,@($name,'-Steam') })
    # Round trips of 30, 150 and 300 ms, and one of 600 ms: there the host's answer comes after the guest has taken over (500 ms).
    foreach ($ms in 15,75,150,300) {
        $slow = if ($ms -eq 15) { 'HostGoesAndReturns','SlowReturn' } elseif ($ms -eq 300) { 'GuestGoesFirst','HostWasThere','SlowReturn' }
            else { 'GuestGoesFirst','HostGoesAndReturns','HostWasThere','LastBlow','SlowReturn','TwinAtTheDoor','PlannedGuestWalks','FeetOnTheGround','LeftTheWorld','LeftBornWhileAway' }
        $rows += @(foreach ($name in $slow) { ,@($name,'-OneWayMs',$ms) })
    }
    $rows += @(foreach ($ms in 15,60,125) { ,@('FollowedInside','-OneWayMs',$ms) })
    $failures = @()
    foreach ($row in $rows) {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case @row
        if ($LASTEXITCODE) { $failures += $row -join ' ' }
    }
    Write-Output "room owners cases=$($rows.Count) failures=$($failures.Count) $($failures -join ', ')"
    exit [int]($failures.Count -ne 0)
}
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$private = [IO.Directory]::CreateTempSubdirectory('tc-room-owners-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$private/coremod"
$failed = 1
try {
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
        '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    Write-Output "room owners $Case steam=$Steam one way $OneWayMs ms SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$private/GameProxy.dll"
    $sources = 'ChallengeSeedJoin','NetHostLobby','TcpFixtureStream','RestartRecordingBridge','SeparatedRooms','RoomOwners' |
        ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" }
    $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References ($refs + $dll + "$private/GameProxy.dll") -AsPartsFixture
    $failed = $checks.GetType('ChallengeSeedJoin',$true)::RunRoomOwners([bool]$Steam,$Case,$OneWayMs)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
} finally {
    $folder = Get-Item -LiteralPath $private
    if ($folder.Name.StartsWith('tc-room-owners-') -and !$folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
exit [int]($failed -ne 0)
