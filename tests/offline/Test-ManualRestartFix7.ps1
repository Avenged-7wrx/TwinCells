[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$privateRoot = [IO.Directory]::CreateTempSubdirectory('tc-manual-restart-').FullName
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $privateRoot 'coremod'
    . (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
    $refs = 'GameProxy.dll','HaxeProxy.dll','HashlinkSharp.dll','ModCore.dll','ModCore.Common.dll' | ForEach-Object { Join-Path $RefDir $_ }
    $helper = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/ManualRestartWorld.cs') -References $refs
    $fake = $helper.GetType('ManualRestartWorld',$true)
    $entry = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
    $coord = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator',$true)
    $role = $assembly.GetType('NetRole',$true)
    $hook = $sessionType.GetMethod('OnMainLaunchGame',$static)
    $prepare = $sessionType.GetMethod('PrepareCurrentWorldForRestartTransition',$static)
    $factory = $entry.GetField('_ghost',$static)
    $patcher = [HarmonyLib.Harmony]::new('TwinCells.Offline.ManualRestart')
    function Replace-Native($method, [string]$replacement) {
        $null = $patcher.Patch($method, [HarmonyLib.HarmonyMethod]::new($fake.GetMethod($replacement)))
    }
    Replace-Native $prepare Prepare
    Replace-Native ($entry.GetMethod('IsPreviousWorldLive',$static)) OldLive
    Replace-Native ($sessionType.GetMethod('HasPrecommittedHostBossRushLaunch',$static)) Boss
    if ($hook) { Replace-Native ($sessionType.GetMethod('IsConfirmedPauseRestart',$static)) Pause }
    Replace-Native ($entry.GetMethod('TryGetRestartHero',$static)) ReadyHero
    Replace-Native ($entry.GetMethod('TryGetReadyLocalHero',$instance)) Bootstrap
    Replace-Native ([dc.Entity].GetProperty('_level').GetMethod) GetLevel
    Replace-Native ([dc.pr.Level].GetProperty('game').GetMethod) GetWorld
    Replace-Native ($factory.FieldType.GetMethod('CreateGhostKing',$instance)) Create

    $server = New-TestServer
    $nodeType.GetField('_cts',$instance).SetValue($server,[Threading.CancellationTokenSource]::new())
    $entry.GetField('_net',$static).SetValue($null,$server)
    $entry.GetField('me',$static).SetValue($null,$fake::Hero)
    $factory.SetValue($null,[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($factory.FieldType))
    $mod = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($entry)
    $entry.GetField('_netRole',$instance).SetValue($mod,[Enum]::Parse($role,'Host'))
    $slot = $entry.GetMethod('EnsureClientKingSlot',$instance)
    $newGame = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.LaunchMode+NewGame])
    $loadSave = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.LaunchMode+LoadSave])
    $lastWorld = $nodeType.GetField('LastLiveWorld',$instance)
    $lastWorld.SetValue($server,$fake::Old)
    $coord.GetMethod('OnRoleChanged',$static).Invoke($null,@([Enum]::Parse($role,'None'),[Enum]::Parse($role,'Host')))
    $setIntent = $coord.GetMethod('SetPendingLaunchIntent',$static)
    $actionType = $setIntent.GetParameters()[0].ParameterType
    $continue = [Enum]::Parse($actionType, 'LoadSave')
    $setIntent.Invoke($null,@($continue,$false,$false))
    Accept-TestContinue $server
    $committed = $sessionType.GetMethod('CommitHostContinuedRun',$static).Invoke($null,@($server,44,'PrisonCourtyard',0,0))
    Assert-Value ($committed -ne $false) 'fixture could not commit the active run'
    $null = $coord.GetMethod('MarkLocalPlaying',$static).Invoke($null,@('PrisonCourtyard'))
    $inRun = $sessionType.GetField('_inActualRun',$static)
    $inRun.SetValue($null,$true)
    $graphSend = $nodeType.GetMethods($instance) | Where-Object { $_.Name -eq 'SendLevelGraph' -and $_.GetParameters().Length -eq 4 }
    $complete = $sessionType.GetMethod('TryCompleteRestart',$static)
    $restartPending = $nodeType.GetProperty('RestartPending',$instance)

    function Invoke-Launch($mode, [scriptblock]$native, $fast = $null) {
        $original = [dc.Hook_Main+orig_launchGame]$native
        if ($hook) { $hook.Invoke($null,@($original,$null,$mode,$fast,$null)) }
        else { $original.Invoke($null,$mode,$fast,$null) } # 72120d8 has no pre-disposal hook.
    }
    function Refresh-Slot {
        $before = $fake::Creations
        try { $null = $slot.Invoke($mod,@(0)) }
        catch { if ($fake::Creations -eq $before) { throw } } # Offline factory stops before native allocation.
    }
    $calls = 0
    $control = { $script:calls++ }
    $fake::Confirmed = $true
    $inRun.SetValue($null,$false)
    $setIntent.Invoke($null,@([Enum]::Parse($actionType,'NewGame'),$false,$false))
    Invoke-Launch $newGame $control                   # ordinary title start
    $inRun.SetValue($null,$true)
    $setIntent.Invoke($null,@($continue,$false,$false))
    Invoke-Launch $loadSave $control                  # Continue
    $fake::Confirmed = $false
    Invoke-Launch $newGame $control                   # nested native launch
    $fake::Confirmed = $true
    $fake::BossRush = $true
    Invoke-Launch $newGame $control                   # precommitted Boss Rush
    $fake::BossRush = $false
    $pending = $nodeType.GetField('_restartPending',$instance)
    $pending.SetValue($server,1)
    Invoke-Launch $newGame $control $true             # RestartCurrentWorldWithLoading passes the native default
    $pending.SetValue($server,0)
    Assert-Value ($calls -eq 5 -and $fake::Preparations -eq 0) 'unrelated launch was intercepted'
    Write-Host 'PASS title, Continue, nested, Boss Rush and queued death each launch once'

    $oldRefreshes = 0
    Invoke-Launch $newGame {
        $script:calls++
        $atDisposal = $fake::Preparations
        $entry.GetMethod('FinishRemoteKingLevelTransition',$static).Invoke($null,$null)
        $entry.GetMethod('EnsureCoopRuntimeBootstrap',$instance).Invoke($mod,$null)
        Refresh-Slot                                  # saved slot is empty, pose is already queued
        $script:oldRefreshes = $fake::Creations
        Assert-Value ($atDisposal -eq 1 -and $oldRefreshes -eq 0) "before native disposal prepares=$atDisposal old-world factory calls=$oldRefreshes"
        Assert-Value ($fake::BootstrapReads -eq 0) 'bootstrap read the departing hero'
        Assert-Value (!$restartPending.GetValue($server)) 'preparation published a generation'
        Assert-Value ($sessionType.GetMethod('BeginNativeHostRestart',$static).Invoke($null,@($server,44))) 'User.newGame owner could not begin'
    }
    Assert-Value ($calls -eq 6 -and $nodeType.GetField('HostLoadingGeneration',$instance).GetValue($server) -eq 1) 'expected one launch and generation 1'
    $server.SendLevelSeed('PrisonStart',37.0)
    $graph = '{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root","RType":"start"}]}'
    $graphSend.Invoke($server,@('PrisonStart',$graph,[long]25,[double]53))
    $fake::Ready = $true
    Assert-Value (!$complete.Invoke($null,@($server))) 'old hero committed'
    $fake::BoundWorld = $fake::Replacement
    $fake::Ready = $false
    Assert-Value (!$complete.Invoke($null,@($server))) 'unbound replacement committed'
    Refresh-Slot
    Assert-Value ($fake::Creations -eq 0) 'pose recreated the slot during loading'
    $fake::Ready = $true
    Assert-Value ($complete.Invoke($null,@($server))) 'ready replacement failed to commit'
    Assert-Value ([object]::ReferenceEquals($lastWorld.GetValue($server),$fake::Replacement) -and !$restartPending.GetValue($server)) 'replacement world did not bind'
    Refresh-Slot
    Assert-Value ($fake::Creations -eq 1) 'slot did not reopen on the replacement'
    Write-Host 'PASS prepare before disposal, zero old-world creations, one launch/begin/commit, replacement slot reopened'

    $fake::BoundWorld = $fake::Old
    $lastWorld.SetValue($server,$fake::Old)
    $threw = $false
    try { Invoke-Launch $newGame { throw 'cancelled native launch' } }
    catch { if ($_.Exception.ToString() -notlike '*cancelled native launch*') { throw }; $threw = $true }
    Refresh-Slot
    Assert-Value ($threw -and $fake::Preparations -eq 2 -and $fake::Creations -eq 2 -and !$restartPending.GetValue($server)) 'cancel leaked the fence or published a generation'
    Invoke-Launch $newGame { $nodeType.GetMethod('CloseRestartConnection',$instance).Invoke($server,$null) }
    Refresh-Slot
    Assert-Value ($fake::Preparations -eq 3 -and $fake::Creations -eq 3) 'disconnect leaked the departing world'
    Write-Host 'PASS cancelled launch and closed session release the fence'

    $null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Mono.Cecil.dll'))
    $pe = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($assembly.Location)
    try {
        $init = $pe.MainModule.GetType($entry.FullName).Methods | Where-Object Name -CLike '*.OnAdvancedModuleInitializing'
        $callsInInit = @($init.Body.Instructions.Operand | Where-Object { $_ -is [Mono.Cecil.MethodReference] })
        Assert-Value (@($callsInInit | Where-Object FullName -CLike '*dc.Hook_Main::add_launchGame(*').Count -eq 1 -and
            @($callsInInit | Where-Object FullName -CLike '*LobbySession::OnMainLaunchGame(*').Count -eq 1) 'native launch hook is not wired once'
        Write-Host 'PASS game initialization registers the tested Main.launchGame hook once'
    } finally { $pe.Dispose() }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ([IO.Path]::GetDirectoryName($privateRoot) -ine $temp -or [IO.Path]::GetFileName($privateRoot) -notlike 'tc-manual-restart-*') { throw 'Unexpected fixture root' }
    Remove-Item -LiteralPath $privateRoot -Recurse -Force
}
