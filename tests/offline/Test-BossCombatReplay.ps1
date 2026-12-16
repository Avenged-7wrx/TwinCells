[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$StoryArchive)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-boss-replay-').FullName
$oldRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','0Harmony','Mono.Cecil','GameProxy') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $proxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
    $source = Join-Path $PSScriptRoot 'fixtures/BossCombatReplayChecks.cs'
    $fixture = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $source -References ($refs + $proxy + $dll)
    $eyeLife, $eyeHint = 1918, 20991.0
    if ($StoryArchive) {
        $eye = & (Join-Path $PSScriptRoot 'fixtures/StoryBossTrace.ps1') -Archive $StoryArchive
        $eyeLife, $eyeHint = [int]$eye.before, [double]$eye.scalar
    }
    $fixture.GetType('BossCombatReplayChecks', $true)::Run($dll, $eyeLife, $eyeHint)
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $oldRoot
    $dir = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($dir.Parent.FullName -ne $tempRoot -or !$dir.Name.StartsWith('tc-boss-replay-') -or
        $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
