[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat,
    [ValidatePattern('^(Tcp|Steam)(Mismatch|Matching|Checkpoint|WarmCheckpoint|MainMap|RiftCounter|MainMapMatching|MainMapOff)$')][string]$Case)
# Q2 #2 regression (crash-risk engineering review): a late joiner into a Challenge rift builds the rift's map inside the route
# root's load with native Game.genSecretLevel, whose seed is data.gameSeed + Game.getUniqId(). A joiner who skipped levels the
# host walked through holds another counter; the join must still build the host's Challenge and continue. The host walks its
# path, takes the rift and serves the joiner's world request over memory TCP or the simulated Steam bridge; the joiner reads it
# through its transport reader and loads the route root. Each case runs in its own pwsh process (fresh module statics).
# Offline: the fixture runs the built TwinCells.dll; the pinned hlboot.dat is decoded as data. No game, socket or Steam.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$config = Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json
if (!$RefDir) { $RefDir = $config.RefDir }
if (!$HlbootDat) { $HlbootDat = Join-Path (Split-Path $config.SteamApi64 -Parent) 'hlboot.dat' }
$private = [IO.Directory]::CreateTempSubdirectory('tc-challenge-seed-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$failed = 1
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    if (!$Case) { Write-Output "CHALLENGE-SEED build=$dll sha256=$((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)" }
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $compileProxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $compileProxy
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $compileProxy
    $fixtures = @('ChallengeSeedJoin.cs', 'TcpFixtureStream.cs', 'RestartRecordingBridge.cs') | ForEach-Object { Join-Path $PSScriptRoot "fixtures/$_" }
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $fixtures -References ($refs + $dll) -AsPartsFixture
    $type = $checks.GetType('ChallengeSeedJoin', $true)
    try {
        if ($Case) {
            # Mismatch: the host walked PrisonStart and PrisonCourtyard before the route root (2 ids); Matching: PrisonStart only.
            $scenario = $Case -replace '^(Tcp|Steam)', ''
            # MainMap and RiftCounter: the host walked two levels too. The joiner's level counter follows the host's from then on.
            $walked = if ($scenario -in 'Mismatch', 'MainMap', 'RiftCounter') { 2 } else { 1 }
            if ($scenario -eq 'MainMapMatching') { $scenario = 'MainMap' }
            if ($scenario -eq 'MainMapOff') { $walked = 2; $env:COOP_SYNC_DISABLE_ROUTE_GENERATED_GRAPH = '1' }
            $failed = $type::Run($Case.StartsWith('Steam'), $scenario, $walked)
        } else {
            $failed = $type::BytecodePin([IO.Path]::GetFullPath($HlbootDat))
            foreach ($child in 'TcpMismatch', 'SteamMismatch', 'TcpMatching', 'SteamMatching', 'TcpCheckpoint', 'SteamCheckpoint', 'TcpWarmCheckpoint', 'SteamWarmCheckpoint',
                'TcpMainMap', 'SteamMainMap', 'TcpMainMapMatching', 'TcpMainMapOff', 'TcpRiftCounter', 'SteamRiftCounter') {
                & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -HlbootDat $HlbootDat -Case $child
                Write-Output "CASE $child exit=$LASTEXITCODE"
                if ($LASTEXITCODE -ne 0) { $failed++ }
            }
        }
    }
    catch { Write-Host $_.Exception.ToString(); throw }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $isolated = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($isolated.Parent.FullName -ne $tempRoot -or !$isolated.Name.StartsWith('tc-challenge-seed-') -or
        $isolated.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $isolated.FullName -Force -Recurse
}
exit [int]($failed -ne 0)
