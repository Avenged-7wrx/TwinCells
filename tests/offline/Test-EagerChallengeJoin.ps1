[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Q1 regression (crash-risk engineering review): during a mid-run join into a Challenge rift, a failed check of the eagerly
# generated Challenge child (rejected host graph, a host restart racing the load, a different native child seed) never
# leaves the native Game.genSecretLevel hook. The join is retired through the ordinary queued world exit with the existing
# message, or left to the pending restart; a verified child still applies. Offline: the fixture runs the built
# TwinCells.dll's real loadMainLevel and genSecretLevel adapters and client graph hook; no game, no socket, no Steam.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-eager-challenge-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$failed = 1
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','Newtonsoft.Json') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    Write-Output "EAGER-CHALLENGE build=$dll sha256=$((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)"
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $compileProxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $compileProxy
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $compileProxy
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/EagerChallengeJoin.cs') -References ($refs + $dll)
    try { $failed = $checks.GetType('EagerChallengeJoin', $true)::Run() }
    catch { Write-Host $_.Exception.ToString(); throw }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $isolated = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($isolated.Parent.FullName -ne $tempRoot -or !$isolated.Name.StartsWith('tc-eager-challenge-') -or
        $isolated.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $isolated.FullName -Force -Recurse
}
exit [int]($failed -ne 0)
