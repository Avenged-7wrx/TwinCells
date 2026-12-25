[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)

. "$PSScriptRoot/fixtures/RestartFixture.ps1"

# Compile under the exact existing friend identity to run the shipped worker.
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach ($refFile in @((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + $assembly.Location) {
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($refFile))
}
$native = @"
public static class PairNativeStub
{
    public static double Value;
    public static object Graph;
    public static int Starts;
    public static bool Launch(ref bool __result) { Starts++; __result = true; return false; }
    public static bool Seed(double __0) { Value = __0; return false; }
    public static bool Bind(object sync, ref bool __result) { Graph = sync; __result = true; return false; }
}
"@
$tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$PSScriptRoot/fixtures/LevelLoadPreparation.cs") + $native)
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts', [Microsoft.CodeAnalysis.SyntaxTree[]]@($tree), $refs, $options)
$image = [IO.MemoryStream]::new()
try {
    $emit = $compiler.Emit($image)
    if (!$emit.Success) { throw (($emit.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    $test = [Reflection.Assembly]::Load($image.ToArray())
} finally { $image.Dispose() }
$file = Join-Path ([IO.Path]::GetTempPath()) "tc-loadsync-$PID.pak"
try {
    $stream = [IO.File]::Open($file, [IO.FileMode]::CreateNew)
    try { $stream.SetLength(16MB) } finally { $stream.Dispose() }
    $hash = (Get-FileHash -LiteralPath $file).Hash
    $test.GetType('LevelLoadPreparationFixture', $true)::Run($file)
    Assert-Value ((Get-FileHash -LiteralPath $file).Hash -eq $hash) 'asset read-ahead changed the input PAK'

    $peer = New-Client $false
    $before = [Environment]::TickCount64
    $dispatch = $nodeType.GetMethod('HandleLine', $instance)
    Assert-Value ($dispatch.Invoke($peer, @('EXITCOMMIT|17|217|194|PrisonStart|T_SewerShort', 1, $null))) `
        'ordinary EXITCOMMIT did not reach the reliable control handler'
    $take = $nodeType.GetMethod('TryConsumeExitTransitionCommits', $instance)
    $consumed = [object[]]@($null)
    Assert-Value ($take.Invoke($peer, $consumed)) 'did not receive ordinary EXITCOMMIT'
    $commit = $consumed[0][0]
    $tick = $commit.GetType().GetProperty('ReceivedAtTick', $instance).GetValue($commit)
    Assert-Value ($commit.Sequence -eq 17 -and $commit.FromLevelId -ceq 'PrisonStart' -and
        $commit.DestinationLevelId -ceq 'T_SewerShort' -and $tick -ge $before -and $tick -le [Environment]::TickCount64) `
        'accepted EXITCOMMIT lost its target, sequence or receipt time'
    'PASS ordinary EXITCOMMIT wire shape, accepted destination and local receipt timestamp'

    $allow = $nodeType.GetField('LevelAssetReadAheadAllowed', $instance)
    $csf = $assembly.GetType('CoopSyncFixes', $true)
    $readContext = $csf.GetMethod('ReadConnectionId', $static)
    $entry = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
    $protected = $entry.GetMethod('IsProtectedLevelLoad', $static)
    Assert-Value ($protected.Invoke($null, @($peer))) 'unclassified connection could prepare level assets'
    foreach ($late in $false, $true) {
        $peer = New-Client $false
        $context = @{v=1; nonce='f02c70da-02ae-43f9-ae8f-05c6d6efc02c'; late=$late;
            session='2e832ea4-41bc-4e56-9b3b-b19f0e345cd3'; run=1; seq=1} | ConvertTo-Json -Compress
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($context))
        $line = [object[]]@($peer, "ID|2|CSFJOIN1|$encoded", $false, $null)
        Assert-Value ($readContext.Invoke($null, $line) -and $line[1] -ceq 'ID|2') 'valid join context was rejected'
        Assert-Value ($allow.GetValue($peer) -eq !$late -and $protected.Invoke($null, @($peer)) -eq $late) `
            'fresh and late client preparation gates disagree with the authoritative join context'
    }
    'PASS unknown and late-join clients hold preparation, fresh client opens preparation at admission'
} finally {
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
}

# Exercise the shipped transport, menu, pair barrier and successful consume.
# Substitute native launch, Rand.seed and binding rooms into LevelStruct.
$probe = $test.GetType('PairNativeStub', $true)
$patcher = [HarmonyLib.Harmony]::new('twincells.offline.load-pair')
$null = $patcher.Patch([dc.libs.Rand].GetProperty('seed').SetMethod, [HarmonyLib.HarmonyMethod]::new($probe.GetMethod('Seed')))
$import = $syncType.GetNestedType('GraphImport', $instance).GetMethod('TryApply', $static)
$null = $patcher.Patch($import, [HarmonyLib.HarmonyMethod]::new($probe.GetMethod('Bind')))
$null = $patcher.Patch($sessionType.GetMethod('TryAutoStartPendingLaunch', $static), [HarmonyLib.HarmonyMethod]::new($probe.GetMethod('Launch')))
$rng = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.Rand])
$map = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.level.LevelStruct])
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$active = $sessionType.GetField('<NetRef>k__BackingField', $static)
$poll = $sessionType.GetMethod('InitialLevelPairReady', $static)
$tickMenu = $sessionType.GetMethod('TickMenu', $static)
$descriptor = $assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor', $true)
$codec = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchWireCodec', $true)
$graphSend = $nodeType.GetMethod('SendLevelGraph', $instance, $null, [type[]]@([string], [string], [long], [Nullable[double]]), $null)
$claimSeed = $syncType.GetMethod('TryWaitApplyRemoteLevelPair', $static)
$applyGraph = $syncType.GetMethod('TryApplyRemoteLevelGraph', $static)
$receipt = $syncType.GetMethod('ClaimedLevelPairReceiptTick', $static)
$pending = $syncType.GetMethod('HasPendingRemoteLevelGraph', $static)
$graph = '{"LevelId":"PrisonStart","Seq":11,"Nodes":[{"Uid":"root"}]}'
$embedded = $graph.Replace('"Seq":11', '"Seq":11,"GenerationSeed":{"Seq":1,"Seed":37}')
$cases = $failures = 0

function Test-LoadCase([string]$name, [scriptblock]$body) {
    $script:cases++
    try {
        $syncType.GetMethod('ResetTransientNetworkState', $static).Invoke($null, $null)
        $server = New-TestServer
        $bridge = $bridgeField.GetValue($server)
        $peers = $nodeType.GetField('_steamClients', $instance).GetValue($server)
        $peer = New-TestPeer 101 2
        Connect-LoadPeer $peer
        $client = New-Client $true
        $nodeType.GetField('_cts', $instance).SetValue($client, [Threading.CancellationTokenSource]::new())
        $nodeType.GetField('_hasRemote', $instance).SetValue($client, $true)
        $nodeType.GetField('_steamHostId', $instance).SetValue($client, [Steamworks.CSteamID]::new(101))
        $sender = [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType)
        $bridgeField.SetValue($client, $sender)
        Receive-Wire $client $true 'RESTART|baseline|0|0|0'
        & $body
        Write-Host "PASS $name"
    } catch {
        $script:failures++
        Write-Host "FAIL $name - $($_.Exception.Message) $($_.ScriptStackTrace)"
    } finally { $current.SetValue($null, $null) }
}
function Connect-LoadPeer($connection) {
    $peers.Add($connection.AssignedId, $connection)
    Assert-Value ($nodeType.GetMethod('StartReplayLocked', $instance).Invoke($server, @($connection, 0L, $null))) 'start replay'
    $nodeType.GetMethod('FinishReplay', $instance).Invoke($server, @($connection)).GetAwaiter().GetResult() | Out-Null
}
function Send-LoadRequest([string]$line) {
    $active.SetValue($null, $server)
    $nodeType.GetMethod('DispatchTransportLine', $instance).Invoke($server, @($line, 2, $peer)).GetAwaiter().GetResult() | Out-Null
    Wait-PeerWrites $peer
    $active.SetValue($null, $client)
}
function Receive-LoadPair($lines) {
    foreach ($line in $lines) { Receive-Wire $client $true ($line -replace '^\d+ ', '') }
}
function Confirm-LoadPair([int]$seq = 11, [double]$seed = 37) {
    $probe::Value = [double]::NaN
    Assert-Value ($claimSeed.Invoke($null, @('PrisonStart', $rng, 0, 0)) -and $probe::Value -eq $seed) 'zero-budget seed claim'
    $tick = $receipt.Invoke($null, @('PrisonStart'))
    Assert-Value ($tick -gt 0) 'missing B07 pair receipt'
    Assert-Value ($applyGraph.Invoke($null, @('PrisonStart', $map, $rng, 0, $null, '')) -and
        $probe::Graph.Seq -eq $seq -and $probe::Graph.GenerationSeed.Seed -eq $seed) 'wrong graph generation'
    Assert-Value (!$pending.Invoke($null, @('PrisonStart'))) 'successful bind left the pair available'
}

function New-LoadDescriptor([guid]$id, [int]$seq) {
    return [Activator]::CreateInstance($descriptor, @($id, [long]$seq, $seq, 113, 42,
        'dc.LaunchMode+NewGame', 'PrisonStart', $null, 0, 0, $false, 0UL, 0, 0, 0, 0, '', '', 0UL, 'PrisonStart', 2, 0))
}
function Begin-MenuLoad([guid]$id) {
    $probe::Starts = 0
    $role = $sessionType.GetField('_role', $static)
    $role.SetValue($null, [Enum]::Parse($role.FieldType, 'Client'))
    $coord = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
    $coord.GetMethod('OnRoleChanged', $static).Invoke($null, @([Enum]::Parse($role.FieldType, 'None'), $role.GetValue($null)))
    $sessionType.GetMethod('ResetClientLaunchSessionLocked', $static).Invoke($null, $null)
    $sessionType.GetMethod('ResetRunLaunchCompatStateLocked', $static).Invoke($null, $null)
    $sessionType.GetField('_genArrived', $static).SetValue($null, $true)
    $syncType.GetField('_remoteBossRune', $static).SetValue($null, 0)
    $execute = [Activator]::CreateInstance($assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchExecute'), @($id, 7L, 7))
    $commit = $codec.GetMethod('EncodeCommitPayload', $static).Invoke($null, @((New-LoadDescriptor $id 7)))
    $sessionType.GetMethod('ReceiveRunLaunchCommitPayload', $static).Invoke($null, @($commit))
    $exec = $codec.GetMethod('EncodeExecutePayload', $static).Invoke($null, @($execute))
    $sessionType.GetMethod('ReceiveRunLaunchExecutePayload', $static).Invoke($null, @($exec))
    $tickMenu.Invoke($null, @(0.0))
}
Test-LoadCase 'first menu tick requests both components once, late graph releases before retry' {
    Begin-MenuLoad ([guid]::NewGuid())
    $tickMenu.Invoke($null, @(0.0))
    Assert-Value ($probe::Starts -eq 0 -and !$sessionType.GetField('_autoStartTriggered', $static).GetValue($null)) 'started without host pair'
    $requests = @($sender.Lines | Where-Object { $_ -match ' L(SEED|GRAPH)REQ\|' })
    Assert-Value (($requests -join ',') -ceq '101 LSEEDREQ|PrisonStart,101 LGRAPHREQ|PrisonStart') 'first tick request or coalescing'
    foreach ($request in $requests) { Send-LoadRequest $request.Substring(4) }
    $server.SendLevelSeed('PrisonStart', 37)
    $graphSend.Invoke($server, @('PrisonStart', $embedded, 11L, 53.0))
    Wait-PeerWrites $peer
    Receive-LoadPair $bridge.Delivered
    $tickMenu.Invoke($null, @(0.0))
    $tickMenu.Invoke($null, @(0.0))
    Assert-Value ($probe::Starts -eq 1) 'pair did not wake exactly one launch'
    Confirm-LoadPair
}
Test-LoadCase 'next RUNCOMMIT framed ahead of UI blocks the previous launch even on a cache hit' {
    $id = [guid]::NewGuid()
    Begin-MenuLoad $id
    $wire = $codec.GetMethod('BuildCommitLine', $static).Invoke($null, @((New-LoadDescriptor $id 8)))
    $nodeType.GetMethod('ObserveRunRoomBoundary', $instance).Invoke($client, @($wire.TrimEnd()))
    Receive-LoadPair @("LGRAPH|$embedded")
    $logDeadline = $sessionType.GetField('_nextClientLaunchBlockLogTicks', $static)
    $logDeadline.SetValue($null, 0L)
    $tickMenu.Invoke($null, @(0.0))
    Assert-Value ($probe::Starts -eq 0 -and $pending.Invoke($null, @('PrisonStart'))) 'launch 7 took the pair for 8'
    Assert-Value ($logDeadline.GetValue($null) -gt 0) 'newer framed RUNCOMMIT skipped the launch blocker log'
}
Test-LoadCase 'misses coalesce by physical peer and level, lost first seed repaired at graph publication' {
    $other = New-TestPeer 303 3
    Connect-LoadPeer $other
    $bridge.DropPrefixAccount = 101
    $bridge.DropFirstPrefix = 'LSEED|'
    Send-LoadRequest 'LSEEDREQ|PrisonStart'
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelSeed('Other', 85)
    $server.SendLevelGraph('Other', $graph.Replace('PrisonStart','Other'))
    $server.SendLevelGraph('PrisonStart', $graph)
    Wait-PeerWrites $peer
    Wait-PeerWrites $other
    $lines = @($bridge.Delivered | Where-Object { $_ -like '101 *' })
    Assert-Value ($bridge.DroppedPrefix -eq 1 -and $lines.Count -eq 4 -and
        $lines[-2] -ceq '101 LSEED|PrisonStart|1|37' -and $lines[-1] -ceq "101 LGRAPH|$graph") 'missing targeted seed/graph or duplicate push'
    Assert-Value (@($bridge.Delivered | Where-Object { $_ -like '303 *' }).Count -eq 4) 'repair leaked to another peer'
    Receive-LoadPair $lines
    Confirm-LoadPair
}
Test-LoadCase 'late pair eviction keeps insertion order across slot reuse, retries and first seed' {
    foreach ($n in 1..64) { Send-LoadRequest "LGRAPHREQ|Map$n" }
    Send-LoadRequest 'LGRAPHREQ|PrisonStart' # replaces Map1
    Send-LoadRequest 'LGRAPHREQ|Map2'
    $server.SendLevelSeed('Map2', 37)
    Send-LoadRequest 'LGRAPHREQ|Map66' # Map2 is still oldest
    $old = $embedded.Replace('PrisonStart','Map2')
    $graphSend.Invoke($server, @('Map2', $old, 11L, 53.0))
    $server.SendLevelSeed('PrisonStart', 94)
    $fresh = $embedded.Replace('11','12').Replace('1,"Seed":37','2,"Seed":94')
    $graphSend.Invoke($server, @('PrisonStart', $fresh, 12L, 53.0))
    Wait-PeerWrites $peer
    # Only the surviving request gets an extra targeted seed before its graph.
    $expected = @('101 LSEED|Map2|1|37', "101 LGRAPH|$old", '101 LSEED|PrisonStart|2|94',
        '101 LSEED|PrisonStart|2|94', "101 LGRAPH|$fresh")
    Assert-Value (($bridge.Delivered -join ',') -ceq ($expected -join ',')) "wrong late push: $($bridge.Delivered -join ',')"
}
Test-LoadCase 'push before request, repeated push and polled copy preserve first receipt and consume once' {
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelGraph('PrisonStart', $embedded)
    Wait-PeerWrites $peer
    Receive-LoadPair $bridge.Delivered
    Assert-Value ($poll.Invoke($null, @($client, 'PrisonStart', 1L, 1000L))) 'early pair unavailable'
    Assert-Value ($claimSeed.Invoke($null, @('PrisonStart', $rng, 0, 0))) 'first claim'
    $first = $receipt.Invoke($null, @('PrisonStart'))
    Send-LoadRequest 'LSEEDREQ|PrisonStart'
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    Assert-Value ($bridge.Delivered.Count -eq 4) 'poll did not return ordinary records'
    Receive-LoadPair $bridge.Delivered
    Assert-Value ($receipt.Invoke($null, @('PrisonStart')) -eq $first) 'retry moved pairMs'
    Confirm-LoadPair
    Receive-LoadPair $bridge.Delivered
    Assert-Value (!$claimSeed.Invoke($null, @('PrisonStart', $rng, 0, 0))) 'duplicate applied twice'
}
Test-LoadCase 'same-level revisit cannot answer a new seed with the previous graph' {
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelGraph('PrisonStart', $graph)
    $server.SendLevelSeed('PrisonStart', 94)
    Wait-PeerWrites $peer
    $count = $bridge.Lines.Count
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    Assert-Value ($bridge.Lines.Count -eq $count) 'previous graph answered between generation hooks'
    $server.SendLevelGraph('PrisonStart', $graph.Replace('11','12'))
    Wait-PeerWrites $peer
    Receive-LoadPair $bridge.Delivered[$count..($bridge.Delivered.Count-1)]
    Confirm-LoadPair 12 94
}
Test-LoadCase 'graph-first cache miss recovers an orphan as soon as the seed arrives' {
    $server.SendLevelGraph('PrisonStart', $graph)
    Send-LoadRequest 'LSEEDREQ|PrisonStart'
    $server.SendLevelSeed('PrisonStart', 37)
    Wait-PeerWrites $peer
    Receive-LoadPair $bridge.Delivered
    Confirm-LoadPair
}
Test-LoadCase 'graph-first revisit retires the previous seed before the next request' {
    $server.SendLevelSeed('PrisonStart', 16)
    $server.SendLevelGraph('PrisonStart', $graph)
    $server.SendLevelGraph('PrisonStart', $graph.Replace('11','12'))
    Wait-PeerWrites $peer
    $count = $bridge.Delivered.Count
    Send-LoadRequest 'LSEEDREQ|PrisonStart'
    Assert-Value ($bridge.Delivered.Count -eq $count) 'graph-first retry received previous seed'
    $server.SendLevelSeed('PrisonStart', 94)
    Wait-PeerWrites $peer
    Receive-LoadPair $bridge.Delivered[$count..($bridge.Delivered.Count-1)]
    Confirm-LoadPair 12 94
}
Test-LoadCase 'same-sequence graph refresh is not a new generation' {
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelGraph('PrisonStart', $graph)
    $server.SendLevelGraph('PrisonStart', $graph.Replace('root','refresh'))
    Send-LoadRequest 'LSEEDREQ|PrisonStart'
    Assert-Value ($bridge.Delivered[-1] -ceq '101 LSEED|PrisonStart|1|37') 'refresh orphaned current seed'
    $server.SendLevelSeed('PrisonStart', 94)
    Wait-PeerWrites $peer
    $count = $bridge.Delivered.Count
    $server.SendLevelGraph('PrisonStart', $graph)
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    Assert-Value ($bridge.Delivered.Count -eq $count) 'stale refreshed graph matched a later visit'
}
Test-LoadCase 'superseded seed cannot transfer an outstanding graph request to another generation' {
    $server.SendLevelSeed('PrisonStart', 16)
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelGraph('PrisonStart', $graph)
    Wait-PeerWrites $peer
    Assert-Value ($bridge.Delivered.Count -eq 3) 'a different generation inherited the directed push'
    Receive-LoadPair $bridge.Delivered
    Confirm-LoadPair
}
Test-LoadCase 'run cut retires both authority and outstanding requests' {
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    $next = New-LoadDescriptor ([guid]::NewGuid()) 2
    $active.SetValue($null, $server)
    $nodeType.GetMethod('SendRunLaunchCommit', $instance).Invoke($server, @($next, $false))
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelGraph('PrisonStart', $embedded)
    Wait-PeerWrites $peer
    Assert-Value ($bridge.Lines.Count -eq 3) 'old request survived new RUNCOMMIT'
    $active.SetValue($null, $client)
    Receive-LoadPair @("LGRAPH|$embedded")
    $nodeType.GetMethod('ObserveRunRoomBoundary', $instance).Invoke($client, @($bridge.Lines[0].Substring(4)))
    Assert-Value (!$claimSeed.Invoke($null, @('PrisonStart', $rng, 0, 0))) 'first-run graph survived new RUNCOMMIT'
}
Test-LoadCase 'old wait cannot cross run, PAIR admission or completed restart' {
    foreach ($field in '_framedRunSequence', '_pairAdmissionGeneration', '_pairedPositionGeneration') {
        $null = $poll.Invoke($null, @($client, 'PrisonStart', 7L, 1000L))
        $wait = $nodeType.GetField('InitialLevelWait', $instance).GetValue($client)
        $cut = $nodeType.GetField($field, $instance)
        $cut.SetValue($client, [Convert]::ChangeType(8, $cut.FieldType))
        Assert-Value ($wait.GetType().GetMethod('Poll', $instance).Invoke($wait, @(1001L)).ToString() -eq 'Cancelled') "wait crossed $field"
        $nodeType.GetField('InitialLevelWait', $instance).SetValue($client, $null)
        $cut.SetValue($client, [Convert]::ChangeType(0, $cut.FieldType))
    }
}
Test-LoadCase 'wrong level and stale generation cannot release or overwrite current pair' {
    Receive-LoadPair @("LGRAPH|$($embedded.Replace('PrisonStart','Other'))")
    Assert-Value (!$poll.Invoke($null, @($client, 'PrisonStart', 7L, 1000L))) 'different level released load'
    $fresh = $embedded.Replace('11','12').Replace('1,"Seed":37','2,"Seed":94')
    Receive-LoadPair @("LGRAPH|$fresh", 'LSEED|PrisonStart|1|37', "LGRAPH|$embedded", "LGRAPH|$($embedded.Replace('11','13'))")
    Confirm-LoadPair 12 94
}
Test-LoadCase 'same-slot reconnect between hooks takes snapshot then ordered catch-up' {
    Send-LoadRequest 'LGRAPHREQ|PrisonStart'
    $server.SendLevelSeed('PrisonStart', 37)
    Wait-PeerWrites $peer
    $active.SetValue($null, $server)
    $nodeType.GetMethod('RemoveRestartPeer', $instance).Invoke($server, @($peer))
    $new = New-TestPeer 202 2
    $peers[2] = $new
    $replay = $nodeType.GetMethod('SendInitialStateToSteamClient', $instance).Invoke($server, @($new, $true))
    $due = [Environment]::TickCount64 + 3000
    while (!$bridge.Lines.Contains('202 RESTART|baseline|0|0|0') -and [Environment]::TickCount64 -lt $due) { Start-Sleep -Milliseconds 5 }
    Assert-Value ($bridge.Lines.Contains('202 RESTART|baseline|0|0|0')) 'no reconnect baseline'
    $server.SendLevelGraph('PrisonStart', $graph)
    $null = $nodeType.GetMethod('ReceiveJoinReceipt', $instance).Invoke($server, @($new, 'RESTART|ack|0'))
    $replay.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    $received = @($bridge.Delivered | Where-Object { $_ -match '^202 L(SEED|GRAPH)\|' })
    Assert-Value (($received -join ',') -ceq "202 LSEED|PrisonStart|1|37,202 LGRAPH|$graph" -and
        @($bridge.Lines | Where-Object { $_ -like '101 *' }).Count -eq 1) 'wrong reconnect recipient or order'
    $replacement = New-Client $false
    Receive-Wire $replacement $false 'RESTART|baseline|0|0|0'
    $syncType.GetMethod('ReceiveLevelGraph', $static).Invoke($null, @($client, $embedded))
    Assert-Value (!$pending.Invoke($null, @('PrisonStart'))) 'retired reader published into replacement'
    foreach ($line in $received) { Receive-Wire $replacement $false $line.Substring(4) }
    Confirm-LoadPair
}
Test-LoadCase 'protocol 113 fallback when neither push reaches the peer' {
    $server.SendLevelSeed('PrisonStart', 37)
    $server.SendLevelGraph('PrisonStart', $graph)
    Wait-PeerWrites $peer
    foreach ($now in 1000L, 1999L, 2000L) {
        Assert-Value (!$poll.Invoke($null, @($client, 'PrisonStart', 1L, $now))) 'started without host'
        $count = @($sender.Lines | Where-Object { $_ -match ' L(SEED|GRAPH)REQ\|' }).Count
        Assert-Value ($count -eq $(if ($now -lt 2000) { 2 } else { 4 })) 'old-peer retry cadence'
    }
    foreach ($line in $sender.Lines[-2..-1]) { Send-LoadRequest $line.Substring(4) }
    Receive-LoadPair $bridge.Delivered[-2..-1]
    Assert-Value ($poll.Invoke($null, @($client, 'PrisonStart', 1L, 2001L))) 'ordinary response did not release load'
    Confirm-LoadPair
}
Test-LoadCase 'exit retries after an hour and Guillain/Collector still need partner completion' {
    $exitType = $assembly.GetType('DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync', $true)
    $exit = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($exitType)
    $exitType.GetField('_log', $instance).SetValue($exit, [Serilog.Log]::Logger)
    $timer = $exitType.GetField('_clientAwaitingCommitSinceTicks', $instance)
    $old = [Diagnostics.Stopwatch]::GetTimestamp() - 3600L * [Diagnostics.Stopwatch]::Frequency
    $timer.SetValue($exit, $old)
    Assert-Value (!$exitType.GetMethod('TryBeginCoordinatedTransition', $instance).Invoke($exit, @($client, $null, $null)) -and
        $timer.GetValue($exit) -gt $old) 'guest left without host commit'
    $gate = [CoopTransitionGateRules+Inputs]::new()
    $gate.WantOpen = $gate.Enabled = $gate.Session = $gate.Connected = $gate.SinglePartner = $gate.PartnerCapable = $true
    $why = ''
    Assert-Value ([CoopTransitionGateRules]::Decide($gate, [ref]$why) -eq 'Hold' -and $why -eq 'waiting') 'NPC released early'
    $gate.PartnerDone = $true
    Assert-Value ([CoopTransitionGateRules]::Decide($gate, [ref]$why) -eq 'Release') 'NPC held after partner completion'
}
Write-Host "Level pair cases $($cases - $failures)/$cases passed"
if ($failures) { throw "$failures level pair regression(s)" }
