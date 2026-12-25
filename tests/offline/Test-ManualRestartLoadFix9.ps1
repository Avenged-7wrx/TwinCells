[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$refs = 'GameProxy.dll','HaxeProxy.dll','HashlinkSharp.dll','ModCore.dll','ModCore.Common.dll' |
    ForEach-Object { Join-Path $RefDir $_ }
$fixture = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/ManualRestartLoad.cs') -References $refs
$fake = $fixture.GetType('ManualRestartLoad', $true)
$part = $assembly.GetType('CoopSyncFixes', $true)
$hub = $assembly.GetType('TwinCells.Platform.HookHub', $true)
$patcher = [HarmonyLib.Harmony]::new('TwinCells.Offline.ManualRestartLoad')
function Substitute($target, $method) {
    $null = $patcher.Patch($target, [HarmonyLib.HarmonyMethod]::new($fake.GetMethod($method)))
}
try {
    Substitute ($hub.GetMethod('Patch', $static)) SkipPatch
    Substitute ($hub.GetMethod('AddEvent', $static)) CaptureEvent
    Substitute ([dc.libs.Process].GetProperty('parent').GetMethod) Parent
    Substitute ([dc.libs.Process].GetProperty('destroyed').GetMethod) Live
    Substitute ([dc.pr.Game].GetProperty('curLevel').GetMethod) CurLevel
    Substitute ([HaxeProxy.Runtime.HaxeProxyBase].GetProperty('HashlinkPointer').GetMethod) NativePointer
    $part.GetMethod('InitializeJoinLease', $static).Invoke($null, @($patcher))
    $origType = $fake::Handler.GetType().GetMethod('Invoke').GetParameters()[0].ParameterType
    $load = $fake.GetMethod('Load').CreateDelegate($origType)
    $server = New-TestServer
    $server.GetType().GetField('_cts', $instance).SetValue($server, [Threading.CancellationTokenSource]::new())
    $assembly.GetType('DeadCellsMultiplayerMod.ModEntry').GetField('_net', $static).SetValue($null, $server)
    $peer = New-TestPeer 55 2
    $nodeType.GetField('_steamClients', $instance).GetValue($server).Add([uint64]55, $peer)
    $slot = [Activator]::CreateInstance($part.GetNestedType('WorldTransferSlot', 'NonPublic'), $true)
    $lease = $part.GetMethod('HostJoinLeasePending', $static)
    $queue = $part.GetField('NativeTransitionGates', $static).GetValue($null)
    $drain = $part.GetMethod('TickNativeTransitionGates', $static)
    $manual = $nodeType.GetField('ManualRestartDepartingWorld', $instance)
    $generation = $nodeType.GetField('HostLoadingGeneration', $instance)
    $pending = $nodeType.GetField('_restartPending', $instance)
    $begin = $part.GetMethod('BeginHostJoinLease', $static)
    $departing = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.pr.Game])
    function Invoke-Load { $fake::Handler.DynamicInvoke(@($load, $fake::Cine)) }

    # The host restarts while the join of its old world is still open. A restart after a death or at the guest's
    # request has a generation only. The host's own pause Restart also names the departing world. Native LevelTransition
    # calls loadNewLevel synchronously when the new Game has no level, and Game.update reads that level on the same tick.
    foreach ($restart in 'death', 'pause') {
        $begin.Invoke($null, @($server,$peer,$slot))
        Assert-Value ($lease.Invoke($null, @($server))) "$restart restart has no open join to end"
        $fake::Loads = 0
        $fake::Current = $fake::Level
        Invoke-Load
        $generation.SetValue($server, [long]1)
        $pending.SetValue($server, 1)
        if ($restart -eq 'pause') { $manual.SetValue($server, $departing) }

        # The old world may be in a transition itself. The restart destroys that cinematic. Its load must never run.
        $drain.Invoke($null, $null)
        Invoke-Load
        Assert-Value ($fake::Loads -eq 0 -and $queue.Count -eq 1) "$restart restart let the departing world load its next level"
        $queue.Clear()
        Invoke-Load
        Assert-Value ($fake::Loads -eq 0 -and $queue.Count -eq 1) "$restart restart let a late transition of the departing world load"
        $fake::Destroyed = $true
        $drain.Invoke($null, $null)
        $fake::Destroyed = $false
        Assert-Value ($fake::Loads -eq 0 -and $queue.Count -eq 0) "$restart restart kept a destroyed transition"

        $fake::Current = $null
        Invoke-Load
        $fake::FirstGameUpdate()
        $drain.Invoke($null, $null)
        Assert-Value ($fake::Loads -eq 1 -and $queue.Count -eq 0) "$restart restart queued its first load"
        Assert-Value (!$lease.Invoke($null, @($server)) -and $slot.LeaseUntil -eq 0) "$restart restart kept the old join deadline"
        # A control that the guest sent before it learned of the restart may still reach the host.
        $begin.Invoke($null, @($server,$peer,$slot))
        Assert-Value (!$lease.Invoke($null, @($server)) -and $slot.LeaseUntil -eq 0) "$restart restart renewed the old join"
        $manual.SetValue($server, $null)
        $pending.SetValue($server, 0)
        $generation.SetValue($server, [long]0)
        Write-Host "PASS $restart restart ends the old join and installs its first level before Game.update, exactly once"
    }

    # Outside a restart, a transition waits for the joining peer and replays exactly once after its ACK. The deadline is new.
    $begin.Invoke($null, @($server,$peer,$slot))
    Assert-Value ($slot.LeaseUntil - [Environment]::TickCount64 -gt 29000) 'the next join inherited the old deadline'
    Invoke-Load
    Assert-Value ($fake::Loads -eq 1 -and $queue.Count -eq 1) 'ordinary transition escaped the gate'
    $slot.FinishAcknowledged = $true
    $drain.Invoke($null, $null)
    $drain.Invoke($null, $null)
    Assert-Value ($queue.Count -eq 0 -and $fake::Loads -eq 2) 'ordinary load replay count'
    Write-Host 'PASS ordinary queued load replays once on ACK'

    # R5: the courtyard join is finalizing as the client claims the PrisonStart pair.
    $client = New-Client $false
    $nodeType.GetField('_client', $instance).SetValue($client, [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Net.Sockets.TcpClient]))
    $assembly.GetType('DeadCellsMultiplayerMod.ModEntry').GetField('_net', $static).SetValue($null, $client)
    $context = $part.GetField('ClientConnections', $static).GetValue($null).GetOrCreateValue($client)
    $context.LateJoin = $true
    $join = $part.GetField('WorldJoins', $static).GetValue($null).GetOrCreateValue($client)
    $join.Accepted = $join.Finalizing = $true
    $previous = $nodeType.GetField('RestartPreviousWorld', $instance)
    $machine = $restartField.GetValue($client)
    $fake::Loads = 0
    $fake::Current = $null
    function Assert-ClientHold([string]$phase) {
        Invoke-Load
        $drain.Invoke($null, $null)
        Assert-Value ($queue.Count -eq 1 -and $fake::Loads -eq 0) "client escaped join hold during $phase"
        $queue.Clear()
    }
    Receive-Wire $client $false 'RESTART|baseline|0|3|3'
    Receive-Wire $client $false 'RESTART|begin|1|99875|3|3'
    Receive-Wire $client $false 'LSEED|PrisonStart|4|17|1'
    Assert-Value (!(Try-Claim $client)) 'client claimed without graph'
    Assert-ClientHold 'collection'
    Receive-Wire $client $false 'LGRAPH|R|1|4|{"LevelId":"PrisonStart","Seq":4,"PostGraphRandSeed":23,"Nodes":[{"Uid":"root","RType":"start"}]}'
    Assert-Value (Try-Claim $client) 'client failed to claim matching seed and graph'
    $previous.SetValue($client, $departing)
    Assert-ClientHold 'claimed but not loading'
    Assert-Value ($machine.GetType().GetMethod('StartLoading', $instance).Invoke($machine, @([long]1,[Environment]::TickCount64))) 'client did not enter loading'
    $previous.SetValue($client, $fake::World)
    Assert-ClientHold 'departing world'
    $previous.SetValue($client, $departing)
    $fake::Current = $fake::Level
    Assert-ClientHold 'populated replacement'
    $fake::Current = $null
    Invoke-Load
    $fake::FirstGameUpdate()
    $drain.Invoke($null, $null)
    Assert-Value ($fake::Loads -eq 1 -and $queue.Count -eq 0 -and $join.Finalizing -and !$join.Complete) 'client first load consumed the hold or queued a replay'
    Write-Host 'PASS claimed client first load before Game.update, exactly once, with the old join still finalizing'

    Invoke-Load
    $drain.Invoke($null, $null)
    Assert-Value ($fake::Loads -eq 1 -and $queue.Count -eq 1) 'later client transition escaped finalization'
    $join.Complete = $true
    $drain.Invoke($null, $null)
    $drain.Invoke($null, $null)
    Assert-Value ($fake::Loads -eq 2 -and $queue.Count -eq 0) 'later client transition replay count'
    Write-Host 'PASS client holds during collection, before loading, on the departing world and after the first load'
} finally { $patcher.UnpatchSelf() }
