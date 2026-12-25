[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('All','Continue','LateJoin','TimedDoor','EndScreen','Restart','NewRun','Stalls','OldHost','Garbage','Cost')][string]$Case='All',
    [switch]$Steam)
# NET13-GAMEFIX D5. The run clock of two seats: after a Continue, a late join, a restart and a second run on one link, with shops, scenes,
# lag and stalls, at a timed door and on the end screen. The malaise of each seat keeps to its own time. Managed proxies, memory transports,
# virtual time. Fresh pwsh 7 per row.
$ErrorActionPreference='Stop'
if ($Case -eq 'All') {
    $failures = @()
    $rows = 'Continue','LateJoin','TimedDoor','EndScreen','Restart','NewRun','Stalls','OldHost','Garbage','Cost'
    foreach ($row in $rows) {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $row
        if ($LASTEXITCODE) { $failures += $row }
    }
    foreach ($row in 'Continue','LateJoin') {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $row -Steam
        if ($LASTEXITCODE) { $failures += "$row-Steam" }
    }
    Write-Output "run clock cases=$($rows.Count + 2) failures=$($failures.Count) $($failures -join ',')"
    exit [int]($failures.Count -ne 0)
}
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$private = [IO.Directory]::CreateTempSubdirectory('tc-clock-').FullName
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
    Write-Output "run clock $Case steam=$Steam SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$private/GameProxy.dll"
    $sources = 'ChallengeSeedJoin','NetHostLobby','TcpFixtureStream','RestartRecordingBridge','SeparatedRooms','RunClockSeats' |
        ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" }
    $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References ($refs + $dll + "$private/GameProxy.dll") -AsPartsFixture
    $failed = $checks.GetType('ChallengeSeedJoin',$true)::RunClockSeats([bool]$Steam,$Case)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
} finally {
    $folder = Get-Item -LiteralPath $private
    if ($folder.Name.StartsWith('tc-clock-') -and !$folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
exit [int]($failed -ne 0)
