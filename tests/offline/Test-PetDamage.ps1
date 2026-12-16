[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat)
# Crash fix 2 PETDMG regression (follow-up of crash fix 1 K1): a guest's hero item actor (PetMob pets, Decoy) hitting a host-owned
# enemy without killing it is reported to the host once, and the host applies it exactly once; hits the host already simulates
# (a host-owned replica, an actor owned by the host's avatar) are not reported, and the host's own pet keeps its native path.
# Host and guest run in one process in the game's order through the built TwinCells.dll; the pinned hlboot.dat is decoded as
# data to check the native attack facts the fixture follows. Offline: no game, socket or Steam.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$config = Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json
if (!$RefDir) { $RefDir = $config.RefDir }
if (!$HlbootDat) { $HlbootDat = Join-Path (Split-Path $config.SteamApi64 -Parent) 'hlboot.dat' }
$private = [IO.Directory]::CreateTempSubdirectory('tc-pet-damage-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$failed = 1
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    Write-Output "PET-DAMAGE build=$dll sha256=$((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)"
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $compileProxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $compileProxy
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $compileProxy
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs') -References ($refs + $dll)
    $type = $checks.GetType('PetDamageChecks', $true)
    try {
        $null = $type::BytecodePin([IO.Path]::GetFullPath($HlbootDat))
        $failed = $type::Run()
    }
    catch { Write-Host $_.Exception.ToString(); throw }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $isolated = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($isolated.Parent.FullName -ne $tempRoot -or !$isolated.Name.StartsWith('tc-pet-damage-') -or
        $isolated.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $isolated.FullName -Force -Recurse
}
exit [int]($failed -ne 0)
