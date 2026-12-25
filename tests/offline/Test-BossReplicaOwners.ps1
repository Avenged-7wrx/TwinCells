[CmdletBinding(DefaultParameterSetName='Measure')]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [Parameter(ParameterSetName='Measure')][switch]$Measure,
    [Parameter(ParameterSetName='Model')][switch]$Model,
    [Parameter(ParameterSetName='Activation')][switch]$Activation,
    [Parameter(ParameterSetName='TentFix')][switch]$TentFix,
    [Parameter(ParameterSetName='FactoryOrdering')][switch]$FactoryOrdering)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-boss-replicas-').FullName
$oldRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch 'coremod'
    $refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Newtonsoft.Json','GameProxy') {
        $path = (Resolve-Path -LiteralPath (Join-Path $RefDir "$name.dll")).Path
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    Write-Output "boss replica DLL SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    $proxy = Join-Path $scratch 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $files = 'BossReplicaOwnerChecks.cs','BossOwnerDeliveryChecks.cs','BossPartFactoryChecks.cs','MobDrawNative.cs','MobVertexProgram.cs','MobShaderAbi.cs','MobShaderCache.cs','MobShaderCases.cs','MobShaderRecovery.cs','MobShaderBoot.cs','MobShaderBoundary.cs','MobDrawChecks.cs','MobDrawSmooth2.cs','MobDrawCost.cs' | ForEach-Object { "$PSScriptRoot/fixtures/$_" }
    if ($Model -or $Activation -or $FactoryOrdering -or $TentFix) {
        $files += "$PSScriptRoot/fixtures/BossPartModelReceiver.cs", "$PSScriptRoot/fixtures/BossPartModel.cs"
    }
    if ($Activation -or $FactoryOrdering) { $files += "$PSScriptRoot/fixtures/BossPartActivationChecks.cs" }
    if ($FactoryOrdering) { $files += "$PSScriptRoot/fixtures/BossPartFactoryOrderingChecks.cs" }
    if ($TentFix) { $files += "$PSScriptRoot/fixtures/TentFix.cs" }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $proxy + $dll) -AsPartsFixture
    $suite = $fixture.GetType('BossReplicaOwnerChecks', $true)
    try {
        if ($TentFix) { $suite::TentFix() }
        elseif ($FactoryOrdering) { $suite::CheckFactoryOrdering() }
        elseif ($Activation) { $suite::ActivationChecks() }
        elseif ($Model) { $suite::Model() }
        else { $suite::Run($Measure.IsPresent) }
    } catch { throw $_.Exception.ToString() }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $oldRoot
    $dir = Get-Item -LiteralPath $scratch
    if ($dir.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$dir.Name.StartsWith('tc-boss-replicas-') -or $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected scratch $scratch"
    }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
