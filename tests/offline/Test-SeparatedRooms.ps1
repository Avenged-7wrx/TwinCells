[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('All','GuestLeaves','HostLeaves','Rift','Restored','RestoredInRoom','RoomChanges','HeaderThenGone','AcceptThenGone','SilentHost','SeedMismatch',
        'LevelMismatch','RoomMismatch','LateJoin','HostBusy','HostScene','GuestScene','AcceptThenBusy','AcceptThenLoad','SaveSlots','PairLobby','Restart','SilentApart','Disconnect','NoMobSync','RoomMarker','Cost')][string]$Case='All',
    [switch]$Steam)
# NET13-HOT1. Two players in different rooms of one floor for more than the 120 s join limit, in both directions, and the
# joins that must still end there. Restored covers both players in one room after a Continue, RestoredInRoom a save made inside the room. NET13-LIFTA adds the guest's own lift press to every case. NET13-GAMEFIX D1 adds the waits that are allowed: HostBusy, HostScene, GuestScene, AcceptThenBusy, SaveSlots and PairLobby, and with AcceptThenLoad one that is not. Managed proxies, memory transports and a fixture clock. Fresh pwsh 7 per row.
$ErrorActionPreference='Stop'
if ($Case -eq 'All') {
    $failures = @()
    $rows = 'GuestLeaves','HostLeaves','Rift','Restored','RestoredInRoom','RoomChanges','HeaderThenGone','AcceptThenGone','SilentHost','SeedMismatch',
        'LevelMismatch','RoomMismatch','LateJoin','HostBusy','HostScene','GuestScene','AcceptThenBusy','AcceptThenLoad','SaveSlots','PairLobby','Restart','SilentApart','Disconnect','NoMobSync','RoomMarker','Cost'
    foreach ($row in $rows) {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $row
        if ($LASTEXITCODE) { $failures += $row }
    }
    foreach ($row in 'GuestLeaves','HostLeaves','Restored','RestoredInRoom','HostBusy','PairLobby') {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $row -Steam
        if ($LASTEXITCODE) { $failures += "$row-Steam" }
    }
    Write-Output "separated rooms cases=$($rows.Count + 6) failures=$($failures.Count) $($failures -join ',')"
    exit [int]($failures.Count -ne 0)
}
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$private = [IO.Directory]::CreateTempSubdirectory('tc-separated-').FullName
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
    Write-Output "separated rooms $Case steam=$Steam SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$private/GameProxy.dll"
    $sources = 'ChallengeSeedJoin','NetHostLobby','TcpFixtureStream','RestartRecordingBridge','SeparatedRooms' |
        ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" }
    $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References ($refs + $dll + "$private/GameProxy.dll") -AsPartsFixture
    $failed = $checks.GetType('ChallengeSeedJoin',$true)::RunSeparated([bool]$Steam,$Case)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
} finally {
    $folder = Get-Item -LiteralPath $private
    if ($folder.Name.StartsWith('tc-separated-') -and !$folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
exit [int]($failed -ne 0)
