[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)

. "$PSScriptRoot/fixtures/RestartFixture.ps1"
foreach ($name in 'Newtonsoft.Json', 'MonoMod.RuntimeDetour', 'MonoMod.Utils', 'Mono.Cecil') {
    $null = [Reflection.Assembly]::LoadFrom("$RefDir/$name.dll")
}
$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @(
    "$PSScriptRoot/fixtures/TcpFixtureStream.cs", "$PSScriptRoot/fixtures/ReceiveProbeSink.cs"
) -References @("$RefDir/Serilog.dll", "$RefDir/0Harmony.dll")
$tcpStream = $helpers.GetType('TcpFixtureStream', $true)
$probe = $helpers.GetType('ReceiveProbeSink', $true)
$sink = [Activator]::CreateInstance($probe)
[Serilog.Log]::Logger = ([Serilog.LoggerConfiguration]::new()).MinimumLevel.Debug().WriteTo.Sink($sink).CreateLogger()

$hub = $assembly.GetType('TwinCells.Platform.HookHub', $true)
$module = $assembly.GetType('TwinCells.Platform.ModuleId', $true)
$counterLayout = $assembly.GetType('TwinCells.Platform.PatchCounterLayout', $true)
$reader = [IO.StreamReader]::new($assembly.GetManifestResourceStream('TwinCells.PatchMethods.tsv'))
try { $layout = $counterLayout.GetMethod('Parse', $static).Invoke($null, @(, $reader.ReadToEnd().Split([char]10))) }
finally { $reader.Dispose() }
$assembly.GetType('TwinCells.Platform.PatchCounters', $true).GetMethod('Configure', $static).Invoke($null, @($layout, $false))
$fixes = $assembly.GetType('CoopSyncFixes', $true)
$csf = [HarmonyLib.Harmony]::new('local.deadcells.syncfixes.1')
$syncFixes = [Enum]::Parse($module, 'SyncFixes')
$hub.GetMethod('Begin', $static).Invoke($null, @($syncFixes))
foreach ($name in 'InitializeJoinProtocol', 'InitializeWireEpoch') {
    $fixes.GetMethod($name, $static).Invoke($null, @($csf))
}
# Install the cinematic handshake hooks in shipping order without the visual presentation hooks.
$advertise = $hub::Postfix($fixes, 'AdvertiseCinematicPresentation', [HarmonyLib.Priority]::Last)
foreach ($builder in 'BuildHelloLine', 'BuildWelcomeLine') {
    $hub::Patch($syncFixes, $csf, $nodeType.GetMethod($builder, $static), $null, $advertise)
}
$require = $hub::Prefix($fixes, 'RequireCinematicPresentation', [HarmonyLib.Priority]::First)
$hub::Patch($syncFixes, $csf, $nodeType.GetMethod('TryValidateHandshakeLine', $static), $require)
$fixes.GetField('CineModuleInitialized', $static).SetValue($null, $true)
$fixes.GetMethod('InitializeElevatorProtocol', $static).Invoke($null, @($csf))
$fixes.GetField('ElevatorModuleInitialized', $static).SetValue($null, $true)
$fixes.GetField('ElevatorRideInitialized', $static).SetValue($null, $true)
$read = $nodeType.GetMethod('HandleLine', $instance)
foreach ($name in 'ReadWorldLine', 'ReadCinematicAttackAnimation') {
    $null = $csf.Patch($read, [HarmonyLib.HarmonyMethod]::new($fixes.GetMethod($name, $static)))
}
$fixes.GetMethod('InitializeCinematicAttackExpiry', $static).Invoke($null, @($csf))
$null = $hub.GetMethod('Commit', $static).Invoke($null, @($syncFixes))
$lobby = [Enum]::Parse($module, 'Lobby')
$hub.GetMethod('Begin', $static).Invoke($null, @($lobby))
$cap = $assembly.GetType('LobbyCap', $true)
$cap.GetMethod('Install', $static).Invoke($null, $null)
$null = $hub.GetMethod('Commit', $static).Invoke($null, @($lobby))
Assert-Value ($cap.GetField('Installed', $static).GetValue($null)) 'the LobbyCap prefix did not install'

# Install the other parts' managed reader prefixes without starting their game/frame hooks.
foreach ($typeName in 'LobbyColor', 'ComboFixWire', 'CoopPartyHudWire', 'CoopTransitionGateWire') {
    $owner = if ($typeName -eq 'LobbyColor') { 'CoopLobby.Color.20261110' } else { "twincells.offline.$typeName" }
    $prefix = [HarmonyLib.HarmonyMethod]::new($assembly.GetType($typeName, $true).GetMethod('BeforeHandleLine', $static))
    $prefix.priority = [HarmonyLib.Priority]::First
    if ($typeName -eq 'ComboFixWire') { $prefix.after = [string[]]@('CoopLobby.Cap.20261110') }
    $null = [HarmonyLib.Harmony]::new($owner).Patch($read, $prefix)
}
foreach ($name in 'SendLineToClientSafe', 'SendLineToSteamClientSafe') {
    $prefixes = [HarmonyLib.Harmony]::GetPatchInfo($nodeType.GetMethod($name, $instance)).Prefixes.PatchMethod.Name
    Assert-Value (($prefixes -match 'StampConnectionId') -and ($prefixes -match 'AddressWireToPeer')) "$name is missing a CSF prefix"
}

# The real game has one NetRef per process. Swap the fixture's owner for each receive turn
# without retiring the other simulated endpoint's inbox through the production setter.
$active = $sessionType.GetField('<NetRef>k__BackingField', $static)
$coordinator = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
$descriptorType = $assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor', $true)
$executeType = $assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchExecute', $true)
$role = $assembly.GetType('NetRole', $true)
$protocol = $assembly.GetType('DeadCellsMultiplayerMod.BuildInfo', $true)
$version = $protocol.GetField('NetworkProtocolVersion', $static).GetValue($null)
$coopDifficulty = [int][Enum]::Parse($assembly.GetType('TwinCells.Difficulty.CoopDifficulty', $true), 'Hard')
$coopMode = 0
$tcpPeer = $nodeType.GetNestedType('ClientConnection', $instance)
$bridge = $nodeType.GetField('_steamBridge', $instance)

function Invoke-Node($node, [string]$name, [object[]]$arguments) {
    $nodeType.GetMethod($name, $instance).Invoke($node, $arguments)
}

function Wait-Write([Threading.Tasks.Task]$task) {
    $result = $task.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    if ($result -is [bool]) { return $result }
}

function New-TcpPeer($server, [int]$id, $stream) {
    $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tcpPeer)
    $tcpPeer.GetField('<Stream>k__BackingField', $instance).SetValue($peer, $stream)
    $tcpPeer.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, $id)
    $tcpPeer.GetField('<SendLock>k__BackingField', $instance).SetValue($peer, [Threading.SemaphoreSlim]::new(1, 1))
    foreach ($name in 'TcpWrites', 'WorldWrites') {
        $field = $tcpPeer.GetField($name, $instance)
        $field.SetValue($peer, [Activator]::CreateInstance($field.FieldType, $true))
    }
    Initialize-TestTcpReceive $peer
    $nodeType.GetField('_clients', $instance).GetValue($server).Add($id, $peer)
    return $peer
}

function Apply-Wire($node, [bool]$steam, [string[]]$lines, $peer, [int]$sender) {
    $active.SetValue($null, $node)
    $probe::Feed($node, $steam, (($lines -join "`n") + "`n"), $peer, $sender)
    while ($null -ne (Invoke-Node $node 'RunOneReceive' @( $false ))) {}
}

function Read-HostWire($transport, [bool]$steam) {
    if ($steam) { return @($transport.Delivered | ForEach-Object { $_.Substring($_.IndexOf(' ') + 1) }) }
    return $transport.Lines.ToArray()
}

function Await-HostWire($transport, [bool]$steam, [string]$prefix) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        $lines = @(Read-HostWire $transport $steam)
        if ($lines.Count -gt 0 -and $lines[-1].StartsWith($prefix, [StringComparison]::Ordinal)) { return $lines }
        Start-Sleep -Milliseconds 5
    } while ($elapsed.Elapsed.TotalSeconds -lt 5)
    throw "host did not send $prefix"
}

function Test-Join([bool]$steam, [bool]$deferHello = $false) {
    $sink.Lines.Clear()
    $coordinator.GetMethod('Initialize', $static).Invoke($null, @([Serilog.Log]::Logger))
    $client = New-Client $steam
    $nodeType.GetField('_firstWelcomeLine', $instance).SetValue($client, $null)
    $server = New-TestServer
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $steam)
    $nodeType.GetField('ID', $instance).SetValue($server, 1)
    $clientWire = $null
    $hostWire = $null
    if ($steam) {
        $clientWire = [Reflection.DispatchProxy]::Create($bridge.FieldType, $recordingBridgeType)
        $bridge.SetValue($client, $clientWire)
        $nodeType.GetField('_steamHostId', $instance).SetValue($client, [Steamworks.CSteamID]::new(101UL))
        $hostWire = $bridge.GetValue($server)
        $peer = [Activator]::CreateInstance($nodeType.GetNestedType('SteamClientConnection', $instance), @([Steamworks.CSteamID]::new(202UL), 2))
        $nodeType.GetField('_steamClients', $instance).GetValue($server).Add(2, $peer)
    } else {
        $clientWire = $tcpStream::Create()
        $nodeType.GetField('_stream', $instance).SetValue($client, $clientWire)
        $nodeType.GetField('_sendLock', $instance).SetValue($client, [Threading.SemaphoreSlim]::new(1, 1))
        $hostWire = $tcpStream::Create()
        $hostWire.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
        $peer = New-TcpPeer $server 2 $hostWire
        Assert-Value (Wait-Write (Invoke-Node $server 'SendJoinWelcome' @($peer, [Threading.CancellationToken]::None))) 'TCP WELCOME write failed'
    }

    $hello = $nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null).TrimEnd()
    if ($deferHello) {
        $probe::Feed($server, $false, "$hello`n", $peer, 2)
        Assert-Value (!$peer.HandshakeComplete) 'HELLO bypassed the host frame pump'
    } else {
        Apply-Wire $server $steam @($hello) $peer 2
        Assert-Value $peer.HandshakeComplete 'host did not accept the real HELLO'
    }
    # Steam starts its production snapshot in the HELLO handler. TCP uses the same
    # replay/receipt methods from AcceptLoop, with the connected socket replaced by memory.
    if (!$steam) {
        $replay = @($peer, 0L, $null)
        Assert-Value (Invoke-Node $server 'StartReplayLocked' $replay) 'TCP replay not registered'
        $baseline = Invoke-Node $server 'AwaitBaselineReceipt' @($peer, $replay[1], $replay[2], [Threading.CancellationToken]::None)
    }
    $beforeAck = @(Await-HostWire $hostWire $steam 'RESTART|baseline|')
    Assert-Value ($beforeAck.Count -eq 2 -and $beforeAck[0].StartsWith('WELCOME|')) 'expected only WELCOME and baseline before the receipt'

    # Publish a launch while the baseline is outstanding so it must follow ID through catch-up.
    $session = [Guid]'44444444-5555-4666-8777-888888888888'
    $descriptor = $descriptorType.GetConstructors()[0].Invoke(@($session, 1L, 1, $version, 17,
        'dc.LaunchMode+NewGame', 'PrisonStart', 23.0, 0, 0, $false, 0UL, 0, 0, 0, 0, '', '', 0UL, '',
        $coopDifficulty, $coopMode))
    $execute = [Activator]::CreateInstance($executeType, @($session, 1L, 1))
    Invoke-Node $server 'SendRunLaunchCommit' @($descriptor, $false)
    Invoke-Node $server 'SendDifficultyMobSync' @($false)
    Invoke-Node $server 'SendRunLaunchExecute' @($execute, $false)

    Apply-Wire $client $steam $beforeAck $null 1
    Assert-Value ($client.id -eq 0 -and $nodeType.GetField('_pairWelcome', $instance).GetValue($client)) 'client did not accept WELCOME before ID'
    if ($steam) { $ack = @(Read-HostWire $clientWire $true)[0] }
    else {
        $queue = $nodeType.GetField('_tcpClientWrites', $instance).GetValue($client)
        Wait-Write ($queue.GetType().GetField('Tail', $instance).GetValue($queue))
        $ack = $clientWire.LastLine
    }
    Assert-Value ($ack -ceq 'RESTART|ack|0') 'client did not write the baseline ACK'
    if ($deferHello) {
        $active.SetValue($null, $server)
        $probe::Feed($server, $false, "$ack`n$ack`n", $peer, 2)
        Assert-Value (!$baseline.IsCompleted -and !$peer.HandshakeComplete) 'early receipt admitted an unvalidated seat'
        $null = Invoke-Node $server 'RunOneReceive' @($false)
        $pending = $nodeType.GetField('_replayingWorld', $instance).GetValue($server)[$peer]
        $receipt = $pending.GetType().GetField('BaselineAck', $instance).GetValue($pending)
        Assert-Value ($peer.HandshakeComplete -and $receipt.Task.IsCompletedSuccessfully) 'lost early TCP receipt after HELLO'
        Write-Host 'PASS duplicate early TCP ACK held until compatible HELLO and consumed on first frame'
    } else { Apply-Wire $server $steam @($ack) $peer 2 }
    if (!$steam) {
        Assert-Value (Wait-Write $baseline) 'host did not accept the TCP baseline ACK'
        Wait-Write (Invoke-Node $server 'SendReplayLine' @($peer, $replay[1], "ID|2`n"))
        Wait-Write (Invoke-Node $server 'FinishReplay' @($peer))
    }
    $wire = @(Await-HostWire $hostWire $steam 'RUNEXEC|')
    $tail = @($wire | Select-Object -Skip $beforeAck.Count)
    Assert-Value ($tail.Count -eq 4 -and $tail[0].StartsWith('ID|2') -and $tail[1].StartsWith('RUNCOMMIT|') -and
        $tail[2] -ceq 'ENEMYSYNC|0') 'expected ID, RUNCOMMIT, ENEMYSYNC and RUNEXEC in order'

    Apply-Wire $client $steam @($tail[0]) $null 1
    if ($client.id -ne 2) {
        $reject = @($sink.Lines | Where-Object { $_ -like '*Rejecting connection*' }) -join ', '
        $closed = if ($steam) { $clientWire.Closed.Length -gt 0 } else { $clientWire.Closed -gt 0 }
        throw "Assigned ID=2 missing (id=$($client.id), ID has CSFJOIN1=$($tail[0].StartsWith('ID|2|CSFJOIN1|')), closed=$closed, $reject)"
    }
    Assert-Value ($tail[0].StartsWith('ID|2|CSFJOIN1|')) 'wire ID has no CSFJOIN1 envelope'
    $coordinator.GetMethod('OnRemoteConnected', $static).Invoke($null, @([Enum]::Parse($role, 'Client')))
    Apply-Wire $client $steam $tail[1..3] $null 1
    Assert-Value (!$nodeType.GetProperty('RemoteDifficultyMobSync', $instance).GetValue($client)) 'client did not apply ENEMYSYNC'
    $load = @(100, $null, $null)
    Assert-Value ($coordinator.GetMethod('TryConsumeRemoteLaunch', $static).Invoke($null, $load)) 'client did not accept RUNCOMMIT and RUNEXEC'
    Assert-Value ($load[1].SessionId -eq $session -and $load[1].Sequence -eq 1) 'client loaded a different run'
    Assert-Value ($load[1].CoopDifficulty -eq $coopDifficulty -and $load[1].CoopMode -eq $coopMode) 'client loaded different co-op difficulty settings'
    # Substitute only the native load and hero callbacks with their managed coordinator entry points.
    $coordinator.GetMethod('MarkLocalLoading', $static).Invoke($null, @($load[1].Sequence, 'offline_fixture_load'))
    $ready = $coordinator.GetMethod('MarkLocalPlaying', $static).Invoke($null, @($load[1].InitialLevelId))
    $phase = $coordinator.GetMethod('GetSessionSnapshot', $static).Invoke($null, $null).Phase
    Assert-Value ($ready.Sequence -eq 1 -and $phase.ToString() -ceq 'Playing') 'client did not reach Session phase=Playing'
    Assert-Value (($sink.Lines -like '*Assigned ID 2*') -and ($sink.Lines -like '*Session phase=Playing*')) 'expected the product join and Playing log records'
    Write-Host "  protocol $version WELCOME -> RESTART baseline -> ACK -> ID|2|CSFJOIN1 -> RUNCOMMIT -> ENEMYSYNC -> RUNEXEC"
    Write-Host '  Assigned ID 2; Session phase=Playing'
}

function Test-MixedBuildRefusal([bool]$steam) {
    # Protocol 19 has its own legacy notice for both the original mod and Alpha2.
    $shown = $nodeType.GetField('_peerRefusalShown', $instance)
    # Every earlier Twin Cells revision with the build it advertises: 100-106 the branch builds, 107 INT8 fix 2 and the
    # public Alpha 4 (f406116), 108 INT8 merge 5 (c76d48c), and the previous betas. The matrix includes story previews
    # and crossed version/protocol pairs. Each is refused by the host and by the guest.
    $rows = @('110|TwinCells-0.5.0-beta.1', '19|0.8.91', '19|0.8.91+TwinCells-Alpha2') + @(100..106 | ForEach-Object { "$_|TwinCells-0.3.0-alpha.$($_ - 100)" }) + @(
        '107|TwinCells-0.3.0-alpha.7', '107|TwinCells-0.4.0-alpha', '108|TwinCells-0.4.0-alpha',
        '108|TwinCells-0.4.0-alpha+story1r5', '109|TwinCells-0.5.0-beta.1', '109|TwinCells-0.5.0-beta.1+story1r5',
        '110|TwinCells-0.5.0-beta.1+story1r5',
        '110|TwinCells-0.5.1-beta.1', '111|TwinCells-0.5.0-beta.1',
        '111|TwinCells-0.3.0-alpha.7', '111|TwinCells-0.5.1-beta.1', '111|TwinCells-0.5.1-beta.1+story1r5',
        '111|TwinCells-0.5.2-beta.1', '112|TwinCells-0.5.1-beta.1', '112|TwinCells-0.5.2-beta.1+story1r5')
    Assert-Value ($rows.Count -eq 25 -and $version -eq 112) 'expected 25 mismatched identities against protocol 112'
    foreach ($row in $rows) {
        $protocol = $row.Substring(0, $row.IndexOf('|'))
        $notice = if ($protocol -eq '19') { 'Both players need Twin Cells 0.5.2-beta.1.' }
                  else { 'Both players need the same Twin Cells build.' }
        $identity = if ($row -eq '19|0.8.91') { $row } else { "$row+csf1.3a+csfcine1+csfelev1+csfelev2" }
        $server = New-TestServer
        $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $steam)
        if ($steam) {
            $peer = [Activator]::CreateInstance($nodeType.GetNestedType('SteamClientConnection', $instance), @([Steamworks.CSteamID]::new(202UL), 2))
            $nodeType.GetField('_steamClients', $instance).GetValue($server).Add(2, $peer)
        } else {
            $peer = New-TcpPeer $server 2 ($tcpStream::Create())
        }
        $sessionType.GetField('_hostRefusalNotice', $static).SetValue($null, $null)
        Apply-Wire $server $steam @("HELLO|$identity") $peer 2
        Assert-Value (!$peer.HandshakeComplete -and $shown.GetValue($server) -eq 1) "host admitted or missed HELLO $row"
        Assert-Value ($sessionType.GetField('_hostRefusalNotice', $static).GetValue($null) -like "*$notice") "missing host notice for $row"

        $client = New-Client $steam
        $nodeType.GetField('_firstWelcomeLine', $instance).SetValue($client, $null)
        Apply-Wire $client $steam @("WELCOME|$identity") $null 1
        Assert-Value ($shown.GetValue($client) -eq 1) "guest missed incompatible WELCOME $row"
        Write-Host "PASS framed refusal steam=$steam peerProtocol=$protocol peerBuild=$($row.Substring($protocol.Length + 1)) hostHandshake=False clientRefusal=True"
    }
}

function Test-ReceiptIsolation {
    $server = New-TestServer
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $false)
    $peers = $nodeType.GetField('_clients', $instance).GetValue($server)
    $replays = $nodeType.GetField('_replayingWorld', $instance).GetValue($server)
    $hello = $nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null)
    foreach ($attempt in 'refused','replacement') {
        $wire = $tcpStream::Create()
        $wire.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
        $peer = New-TcpPeer $server 2 $wire
        $replay = @($peer, 0L, $null)
        Assert-Value (Invoke-Node $server 'StartReplayLocked' $replay) 'receipt isolation setup'
        $pending = $replays[$peer]
        $receipt = $pending.GetType().GetField('BaselineAck', $instance).GetValue($pending)
        if ($attempt -eq 'refused') {
            Apply-Wire $server $false @('HELLO|109|wrong','RESTART|ack|0') $peer 2
            Assert-Value (!$receipt.Task.IsCompleted -and !$peer.HandshakeComplete) 'receipt bypassed refusal'
            $old = $peer
            $null = $peers.Remove(2)
            $null = $replays.Remove($old)
        } else {
            $baseline = Invoke-Node $server 'AwaitBaselineReceipt' @($peer, $replay[1], $replay[2], [Threading.CancellationToken]::None)
            $null = Await-HostWire $wire $false 'RESTART|baseline|'
            $null = Invoke-Node $server 'ReceiveJoinReceipt' @($old, 'RESTART|ack|0')
            Apply-Wire $server $false @($hello.TrimEnd(),'RESTART|ack|1') $peer 2
            Assert-Value ($peer.HandshakeComplete -and !$receipt.Task.IsCompleted) 'stale peer or generation completed replay'
            $deadline = [Environment]::TickCount64 + 4000
            while ($wire.Lines.Count -lt 2 -and [Environment]::TickCount64 -lt $deadline) { Start-Sleep -Milliseconds 10 }
            Assert-Value ($wire.Lines.Count -ge 2 -and !$receipt.Task.IsCompleted) 'no retry after lost receipt'
            Apply-Wire $server $false @('RESTART|ack|0') $peer 2
            Assert-Value (Wait-Write $baseline) 'late retry ACK did not release its own replay'
        }
    }
    Write-Host 'PASS TCP refusal, same-slot reconnect, stale generation, lost ACK and late receipt'
}

function Test-LobbyCap {
    $server = New-TestServer
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $false)
    $occupied = New-TcpPeer $server 2 ($tcpStream::Create())
    $null = $occupied.TryCompleteHandshake()
    $wire = $tcpStream::Create()
    $wire.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    $extra = New-TcpPeer $server 3 $wire
    Assert-Value (Wait-Write (Invoke-Node $server 'SendJoinWelcome' @($extra, [Threading.CancellationToken]::None))) 'TCP WELCOME write failed'
    Wait-Write (Invoke-Node $server 'QueuePeerWriteLocked' @($extra, "READY|1|1`n", 0L))
    $lines = $wire.Lines.ToArray()
    Assert-Value ($lines.Count -eq 1 -and $lines[0].StartsWith('WELCOME|0|')) 'LobbyCap did not rewrite queued WELCOME and suppress the following READY'
    Write-Host 'PASS memory TCP LobbyCap declined WELCOME and suppressed queued READY'
}

$failed = 0
foreach ($steam in $false, $true) {
    $adapter = if ($steam) { 'simulated Steam' } else { 'memory TCP' }
    try { Test-Join $steam; Test-MixedBuildRefusal $steam; Write-Host "PASS $adapter" }
    catch {
        $failed++
        Write-Host "FAIL $adapter $($_.Exception.Message)"
        $sink.Lines | Where-Object { $_ -match 'Rejected incompatible|HandleLine\(main-thread\) failed|Rejected host (commit|execute)' } | Write-Host
    }
    finally { $current.SetValue($null, $null) }
}
try { Test-Join $false $true; Test-ReceiptIsolation }
catch { $failed++; Write-Host "FAIL TCP early receipt $($_.Exception.Message)" }
finally { $current.SetValue($null, $null) }
try { Test-LobbyCap }
catch { $failed++; Write-Host "FAIL memory TCP LobbyCap $($_.Exception.Message)" }
finally { $current.SetValue($null, $null); [Serilog.Log]::CloseAndFlush() }
Write-Host "patched join: $(4 - $failed)/4 passed"
exit [int]($failed -ne 0)
