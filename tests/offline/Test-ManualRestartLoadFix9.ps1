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
    $part.GetMethod('BeginHostJoinLease', $static).Invoke($null, @($server,$peer,$slot))
    $lease = $part.GetMethod('HostJoinLeasePending', $static)
    Assert-Value ($lease.Invoke($null, @($server))) 'expected a live, unacknowledged transfer'
    $queue = $part.GetField('NativeTransitionGates', $static).GetValue($null)
    $drain = $part.GetMethod('TickNativeTransitionGates', $static)
    $manual = $nodeType.GetField('ManualRestartDepartingWorld', $instance)
    $generation = $nodeType.GetField('HostLoadingGeneration', $instance)
    $generation.SetValue($server, [long]1)
    function Invoke-Load { $fake::Handler.DynamicInvoke(@($load, $fake::Cine)) }

    # Death has a generation but no confirmed pause restart. A lease still owns its callback.
    Invoke-Load
    Assert-Value ($fake::Loads -eq 0 -and $queue.Count -eq 1) 'death restart bypassed its lease'
    $queue.Clear()
    $departing = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.pr.Game])
    $manual.SetValue($server, $departing)
    $fake::Current = $fake::Level
    Invoke-Load
    Assert-Value ($fake::Loads -eq 0 -and $queue.Count -eq 1) 'populated level bypassed its lease'
    $queue.Clear()

    # Native LevelTransition calls loadNewLevel synchronously when the replacement has no level.
    $fake::Current = $null
    Invoke-Load
    $fake::FirstGameUpdate()
    Assert-Value ($fake::Loads -eq 1 -and $queue.Count -eq 0) 'first load queued a second call'
    $drain.Invoke($null, $null)
    Assert-Value ($lease.Invoke($null, @($server)) -and $fake::Loads -eq 1) 'first load consumed the peer lease'
    Write-Host 'PASS manual first level is installed before Game.update, exactly once, with the peer lease still active'

    # Later ordinary transitions still wait for the same peer and replay exactly once after ACK.
    $manual.SetValue($server, $null)
    $generation.SetValue($server, [long]0)
    Invoke-Load
    Assert-Value ($fake::Loads -eq 1 -and $queue.Count -eq 1) 'ordinary transition escaped the gate'
    $slot.FinishAcknowledged = $true
    $drain.Invoke($null, $null)
    $drain.Invoke($null, $null)
    Assert-Value ($queue.Count -eq 0 -and $fake::Loads -eq 2) 'ordinary load replay count'
    Write-Host 'PASS death and populated-world holds preserved, ordinary queued load replays once on ACK'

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
