[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('Cache','TcpActivation','SteamActivation','Custom','Pair','Health','Negotiation','LaunchTraffic','Ready','SteamReady')][string]$Case)
# B16A. No game process, socket, Steam client or player files. Each group owns its Harmony hooks.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$Case) {
    $failures = 0
    foreach ($group in 'Cache','TcpActivation','SteamActivation','Custom','Pair','Health','Negotiation','LaunchTraffic','Ready','SteamReady') {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $group
        Write-Output "CASE $group exit=$LASTEXITCODE"
        if ($LASTEXITCODE -ne 0) { $failures++ }
    }
    exit [int]($failures -ne 0)
}
$private = [IO.Directory]::CreateTempSubdirectory('tc-net-lobby-').FullName
$env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
try {
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $proxy = Join-Path $private 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $sources = 'ChallengeSeedJoin.cs','NetHostLobby.cs','LobbyReady.cs','TcpFixtureStream.cs','RestartRecordingBridge.cs' |
        ForEach-Object { Join-Path $PSScriptRoot "fixtures/$_" }
    $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References ($refs + $proxy + $dll) -AsPartsFixture
    $failed = $checks.GetType('ChallengeSeedJoin', $true)::RunHostLobby($Case, $private)
} finally {
    $folder = Get-Item -LiteralPath $private
    if ($folder.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$folder.Name.StartsWith('tc-net-lobby-') -or $folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected offline fixture path'
    }
    Remove-Item -LiteralPath $folder.FullName -Recurse -Force
}
exit [int]($failed -ne 0)
