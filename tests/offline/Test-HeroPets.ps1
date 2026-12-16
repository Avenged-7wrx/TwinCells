[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# K1 regression (crash-risk engineering review): hero pets (PetMob: S_Cat, S_LilStaphy, S_ProtectorMushroom) and the
# hero's Decoy are never host-owned sync mobs, on the client (AI free, attacks reach the game, onDie runs) or on the
# host (no NetId, no MOBREG, no enemy HP scaling, no MOBDIE). Enemies and a pet on the mob team keep the replica path.
# Offline: the fixture runs the built TwinCells.dll against GameProxy with managed proxy fields; no game, no socket.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-hero-pets-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$failed = 1
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    Write-Output "HERO-PETS build=$dll sha256=$((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)"
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $compileProxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $compileProxy
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $compileProxy
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/HeroPetChecks.cs') -References ($refs + $dll)
    try { $failed = $checks.GetType('HeroPetChecks', $true)::Run() }
    catch { Write-Host $_.Exception.ToString(); throw }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $isolated = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($isolated.Parent.FullName -ne $tempRoot -or !$isolated.Name.StartsWith('tc-hero-pets-') -or
        $isolated.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $isolated.FullName -Force -Recurse
}
exit [int]($failed -ne 0)
