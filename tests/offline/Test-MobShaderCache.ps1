[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
if (!$RefDir) {$RefDir=(Get-Content -Raw (Join-Path $PSScriptRoot '../../build/local.json')|ConvertFrom-Json).RefDir}
& (Join-Path $PSScriptRoot 'Test-MobDraw.ps1') -Build $Build -RefDir $RefDir -ShaderCases
$scriptPath = Join-Path $PSScriptRoot 'Test-MobDraw.ps1'
$shell = Join-Path $PSHOME 'pwsh.exe'
foreach ($mode in 'Solo','Cold','ColdJoin','ColdLimit','Priority','Slow3','Slow12','Evict','Handle','Object','Zero','File','FileIds','Driver','Keys','Partial','Actors','Reuse','Transient','Links','ReportLinks','NoCache','FailGpu') {
    # Both linked render replays require zero managed bytes, even on fresh sprites.
    # Stabilize the JIT in those children without warming the cold sprites.
    $previous = $env:DOTNET_TieredCompilation
    try {
        if ($mode -in 'Links','ReportLinks') { $env:DOTNET_TieredCompilation = '0' }
        & $shell -NoProfile -File $scriptPath -Build $Build -RefDir $RefDir -ShaderFix4 $mode
    } finally { $env:DOTNET_TieredCompilation = $previous }
    if ($LASTEXITCODE) { throw "Shader recovery failed for $mode" }
}
foreach ($mode in 'Play','Fade','Uncover') {
    & $shell -NoProfile -File $scriptPath -Build $Build -RefDir $RefDir -ShaderVisibility $mode
    if ($LASTEXITCODE) {throw "Shader visibility failed for $mode"}
}
foreach ($mode in 'ReconnectEvict','ReconnectHandle','ReconnectPartial','WarmSecondary','ColdNoSwap','ColdNoDraw','ColdUnready','InterruptedSwap') {
    & $shell -NoProfile -File $scriptPath -Build $Build -RefDir $RefDir -ShaderBoundary $mode
    if ($LASTEXITCODE) {throw "Shader boundary failed for $mode"}
}
foreach ($mode in 'Reconnect','Priority','MenuBudget','MenuMissedSwap','MenuUnready','ColdMenuBudget','WarmVisit','CoverScene','MissedLoadingFrame','UnswappedLoadingFrame','ForcedSceneActor','FrameCost','LoadingScreen') {
    & $shell -NoProfile -File $scriptPath -Build $Build -RefDir $RefDir -ShaderOrder $mode
    if ($LASTEXITCODE) {throw "Shader session order failed for $mode"}
}
Add-Type -Path (Join-Path $RefDir 'Mono.Cecil.dll')
$dll=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $Build 'mod/TwinCells/TwinCells.dll'))
try {
    $sync=$dll.MainModule.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization')
    $subscriptions=@($sync.Methods|Where-Object HasBody|ForEach-Object {$_.Body.Instructions}|ForEach-Object Operand|
        Where-Object {$_ -is [Mono.Cecil.MethodReference] -and $_.Name -clike 'add_*'}|ForEach-Object {$_.DeclaringType.FullName+'::'+$_.Name})
    foreach($required in 'dc.Hook_Main::add_transition'){
        if(@($subscriptions|Where-Object {$_ -ceq $required}).Count -ne 1){throw "Missing lifecycle hook $required"}
    }
    foreach($unused in 'dc.Hook_Boot::add_forceRender','dc.Hook_Boot::add_endInit','dc.Hook_Main::add_hideLoading','dc.Hook_Main::add_refreshLoadingText'){
        if ($subscriptions -ccontains $unused){throw "Unexpected shader lifecycle hook $unused"}
    }
    # Both waits of a guest's door hand their frames to the shader preparation.
    $tick=$dll.MainModule.GetType('CoopSyncFixes').Methods|Where-Object Name -ceq 'TickNativeTransitionGates'
    $held=@($tick.Body.Instructions|Where-Object {$_.OpCode.Name -ceq 'stsfld' -and $_.Operand.Name -ceq 'HeldTransitionFrames'})
    if($held.Count -ne 2 -or @($held|Where-Object {$_.Next.Operand -isnot [Mono.Cecil.MethodReference] -or $_.Next.Operand.Name -cne 'PrepareWhileWaiting'}).Count){throw 'A held door prepares no shaders'}
    'IL PASS client transition factory, zero first-UI, hide or forced-render shader subscriptions, both held doors prepare'
} finally {$dll.Dispose()}
