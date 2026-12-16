[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$ControlBuild, [switch]$Control,
    [switch]$Regressions, [switch]$Smooth2, [switch]$Cost, [string]$ShaderProbeDll, [switch]$ShaderBoot, [switch]$ShaderCases, [switch]$ShaderCadence, [switch]$ShaderCost,
    [switch]$FixedBaseline, [long]$FixedBaselineBytes, [ValidateSet('ordinary','GlowKey')][string]$ShaderFirstLink,
    [string]$ShaderPresentationProbe,
    [ValidateSet('Slow3','Slow12','Evict','Handle','Object','Zero','Solo','Cold','ColdJoin','ColdLimit','Priority','Keys','File','FileIds','Driver','Partial','Actors','Reuse','Transient','Links','ReportLinks','NoCache','FailGpu')][string]$ShaderFix4,
    [ValidateSet('Play','Fade','Uncover')][string]$ShaderVisibility,
    [ValidateSet('Reconnect','Priority','MenuBudget','MenuMissedSwap','MenuUnready','ColdMenuBudget','WarmVisit','CoverScene','MissedLoadingFrame','UnswappedLoadingFrame','ForcedSceneActor','FrameCost')][string]$ShaderOrder,
    [ValidateSet('ReconnectEvict','ReconnectHandle','ReconnectPartial','WarmSecondary','ColdNoSwap','ColdNoDraw','ColdUnready','InterruptedSwap')][string]$ShaderBoundary)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
if ($ControlBuild) {
    if ($Control) { throw 'Specify ControlBuild for a paired run, or Control for the control arm alone.' }
    $reference = @()
    foreach ($arm in 'control','candidate') {
        $options = if ($arm -eq 'control') { @('-Build', $ControlBuild, '-Control') } else { @('-Build', $Build) }
        $output = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $PSCommandPath -RefDir $RefDir @options)
        $code = $LASTEXITCODE
        $output | Write-Output
        if ($code -ne 0) { throw "Mob draw $arm arm exited $code" }
        $traces = @($output | Where-Object { $_ -cmatch '^TRACE ' })
        if ($traces.Count -ne 8) { throw "Incomplete mob draw $arm traces" }
        if ($arm -eq 'control') { $reference = $traces }
        elseif (Compare-Object $reference $traces -SyncWindow 0 -CaseSensitive) { throw 'Gameplay traces differ between builds' }
    }
    Write-Output 'MOB-DRAW PAIR PASS identical gameplay traces=8 frames per arm=384'
    return
}
$private = [IO.Directory]::CreateTempSubdirectory('tc-mob-draw-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$previousEntry = $env:TC_TEST_SHADER_ENTRY
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    Write-Output "MOB-DRAW build=$dll sha256=$((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash) control=$([bool]$Control)"
    $assembly = [Reflection.Assembly]::LoadFrom($dll)
    $cacheType = $assembly.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization+ClientMobDraw+MaterialCache')
    if ($cacheType -and $cacheType.GetMethod('LinkEntry',[Reflection.BindingFlags]'Static,NonPublic')) {
        $cc = Get-Command cl.exe -ErrorAction SilentlyContinue
        $bin = if ($cc) { Split-Path $cc.Source } else {
            $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
            $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
            (Get-ChildItem "$vs/VC/Tools/MSVC/*/bin/Hostx64/x64/cl.exe" | Sort-Object FullName -Descending | Select-Object -First 1).DirectoryName
        }
        $shim = Join-Path $private 'shader-fixture.dll'
        & "$bin/cl.exe" /nologo /c /Od /GS- "/Fo$private/shader.obj" "$PSScriptRoot/fixtures/MobShaderLink.c"
        if ($LASTEXITCODE) {throw 'Failed to compile the offline shader entry'}
        & "$bin/link.exe" /nologo /dll /noentry /nodefaultlib /machine:x64 "/out:$shim" "$private/shader.obj"
        if ($LASTEXITCODE) {throw 'Failed to link the offline shader entry'}
        $env:TC_TEST_SHADER_ENTRY = $shim
    }
    $compileProxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $compileProxy
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $compileProxy
    $source = 'MobVertexProgram.cs','MobDrawNative.cs','MobShaderAbi.cs','MobShaderCache.cs','MobShaderCases.cs','MobShaderRecovery.cs','MobShaderBoot.cs','MobShaderBoundary.cs','MobDrawChecks.cs','MobDrawSmooth2.cs','MobDrawCost.cs' |
        ForEach-Object { Join-Path $PSScriptRoot "fixtures/$_" }
    if ($ShaderOrder -or $ShaderPresentationProbe) { $source += Join-Path $PSScriptRoot 'fixtures/MobShaderOrders.cs' }
    if ($ShaderPresentationProbe) { $source += Join-Path $PSScriptRoot 'fixtures/MobShaderDisplayProbe.cs' }
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $source -References ($refs + $dll)
    $type = $checks.GetType('MobDrawChecks', $true)
    try {
        if ($ShaderProbeDll) { $checks.GetType('MobDrawNative',$true)::ProbeSamples($ShaderProbeDll,[IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderPresentationProbe) { $type::DisplayProbe($ShaderPresentationProbe,[IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderBoot) { $checks.GetType('MobDrawNative',$true)::BootTrial([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderBoundary) { $type::ShaderBoundary([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderBoundary) }
        elseif ($ShaderOrder) { $type::ShaderOrder([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderOrder) }
        elseif ($ShaderFix4) { $type::Recovery([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderFix4) }
        elseif ($ShaderVisibility) { $checks.GetType('MobDrawNative',$true)::Visibility([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderVisibility) }
        elseif ($ShaderCases) { $type::RunShaderCases([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderCadence) { $type::RunShaderCadence([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderFirstLink) { $checks.GetType('MobDrawNative',$true)::MeasureFirstRenderLink($ShaderFirstLink -eq 'GlowKey') }
        elseif ($ShaderCost) { $type::RunShaderCost() }
        elseif ($Smooth2) { $type::RunSmooth2($FixedBaselineBytes) }
        elseif ($Cost) { $type::RunCost() }
        elseif ($FixedBaseline) { $type::RunFixedBaseline() }
        else { $type::Run([bool]$Control, [bool]$Regressions) }
    }
    catch { Write-Host $_.Exception.ToString(); throw }
} finally {
    if ($shim) {
        $env:TC_TEST_SHADER_ENTRY = $previousEntry
        if ($type) { $nativeFixture=$type.Assembly.GetType('MobDrawNative'); $nativeFixture::CloseShaderEntry() }
    }
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $isolated = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($isolated.Parent.FullName -ne $tempRoot -or !$isolated.Name.StartsWith('tc-mob-draw-') -or
        $isolated.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $isolated.FullName -Force -Recurse
}
