[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-guardian-').FullName
$env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch 'coremod'
try {
    $refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Newtonsoft.Json','GameProxy') {
        $path = (Resolve-Path -LiteralPath (Join-Path $RefDir "$name.dll")).Path
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    Write-Output "guardian replay sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$scratch/GameProxy.dll"
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + "$scratch/GameProxy.dll" + $dll
    $sources = 'GuardianChecks.cs','GuardianFix1Checks.cs','MobDrawNative.cs','MobVertexProgram.cs','MobShaderAbi.cs','MobShaderCache.cs','MobShaderCases.cs','MobShaderRecovery.cs','MobShaderBoot.cs','MobShaderBoundary.cs','MobDrawChecks.cs','MobDrawSmooth2.cs','MobDrawCost.cs' | ForEach-Object { "$PSScriptRoot/fixtures/$_" }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References $refs -AsPartsFixture
    try { $fixture.GetType('GuardianChecks', $true)::Run(); $fixture.GetType('GuardianFix1Checks', $true)::Run() } catch { throw $_.Exception.ToString() }
} finally {
    $dir = Get-Item -LiteralPath $scratch
    if ($dir.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$dir.Name.StartsWith('tc-guardian-') -or $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected scratch $scratch" }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
