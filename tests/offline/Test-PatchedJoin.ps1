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
$sessionType.GetField('_log', $static).SetValue($null, [Serilog.Log]::Logger)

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
foreach ($typeName in 'LobbyColor', 'CoopPartyHudWire', 'CoopTransitionGateWire') {
    $owner = if ($typeName -eq 'LobbyColor') { 'CoopLobby.Color.20261110' } else { "twincells.offline.$typeName" }
    $prefix = [HarmonyLib.HarmonyMethod]::new($assembly.GetType($typeName, $true).GetMethod('BeforeHandleLine', $static))
    $prefix.priority = [HarmonyLib.Priority]::First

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

function Assert-RefusalLog($side, $kind, $protocol, $stage) {
    # Native V-A2 matches this prefix through the space after remoteProtocol on both sides.
    $prefix = "[TwinCells.Compat] Refused peer: side=$side kind=$kind remoteProtocol=$protocol "
    $lines = @($sink.Lines | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
    Assert-Value ($lines.Count -eq 1 -and $lines[0] -clike "* remoteBuild=* localProtocol=113 localBuild=TwinCells-0.5.3-beta.1 stage=$stage") "expected $prefix... stage=$stage"
    if ($kind -eq 'alpha2' -and $stage -eq 'tcp') { Write-Host $lines[0] }
}

function Test-MixedBuildRefusal([bool]$steam) {
    # Protocol 19 has its own legacy notice for both the original mod and Alpha2.
    $shown = $nodeType.GetField('_peerRefusalShown', $instance)
    # Every earlier Twin Cells revision with the build it advertises: 100-106 the branch builds, 107 INT8 fix 2 and the
    # public Alpha 4 (f406116), 108 INT8 merge 5 (c76d48c), and the previous betas. The matrix includes story previews
    # and crossed version/protocol pairs. Each is refused by the host and by the guest.
    $rows = @('19|0.8.91+TwinCells-Alpha2', '19|0.8.91', '110|TwinCells-0.5.0-beta.1') + @(100..106 | ForEach-Object { "$_|TwinCells-0.3.0-alpha.$($_ - 100)" }) + @(
        '107|TwinCells-0.3.0-alpha.7', '107|TwinCells-0.4.0-alpha', '108|TwinCells-0.4.0-alpha',
        '108|TwinCells-0.4.0-alpha+story1r5', '109|TwinCells-0.5.0-beta.1', '109|TwinCells-0.5.0-beta.1+story1r5',
        '110|TwinCells-0.5.0-beta.1+story1r5',
        '110|TwinCells-0.5.1-beta.1', '111|TwinCells-0.5.0-beta.1',
        '111|TwinCells-0.3.0-alpha.7', '111|TwinCells-0.5.1-beta.1', '111|TwinCells-0.5.1-beta.1+story1r5',
        '111|TwinCells-0.5.2-beta.1', '112|TwinCells-0.5.1-beta.1', '112|TwinCells-0.5.2-beta.1+story1r5',
        '112|TwinCells-0.5.2-beta.1', '113|TwinCells-0.5.1-beta.1', '113|TwinCells-0.5.3-beta.1+story1r5')
    Assert-Value ($rows.Count -eq 28 -and $version -eq 113) 'expected 28 mismatched identities against protocol 113'
    $hostStage = if ($steam) { 'steam-hello-host' } else { 'tcp' }
    $guestStage = if ($steam) { 'steam-welcome-guest' } else { 'tcp' }
    foreach ($row in $rows) {
        $protocol = $row.Substring(0, $row.IndexOf('|'))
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
        $sink.Lines.Clear()
        Apply-Wire $server $steam @("HELLO|$identity") $peer 2
        Assert-Value (!$peer.HandshakeComplete -and $shown.GetValue($server) -eq 1) "host admitted or missed HELLO $row"
        $kind = if ($row -like '*Alpha2') { 'alpha2' } elseif ($protocol -eq '19') { 'original-mod' } else { 'other-twincells-build' }
        Assert-RefusalLog host $kind $protocol $hostStage
        $hostText = $sessionType.GetField('_hostRefusalNotice', $static).GetValue($null)
        $expected = if ($protocol -eq '19') { '*Alpha2 or the original mod*0.5.3-beta.1.' } else { '*Both players need the same version*' }
        Assert-Value ($hostText -clike $expected) "wrong host notice for $row"
        $detail = $sessionType.GetField('_hostRefusalDetail', $static).GetValue($null)
        Assert-Value ($detail -clike "Refused: * (p$protocol)   You: TwinCells-0.5.3-beta.1 (p113)") "host identities for $row"

        $client = New-Client $steam
        $nodeType.GetField('_firstWelcomeLine', $instance).SetValue($client, $null)
        Apply-Wire $client $steam @("WELCOME|$identity") $null 1
        Assert-Value ($shown.GetValue($client) -eq 1) "guest missed incompatible WELCOME $row"
        Assert-RefusalLog client $kind $protocol $guestStage
        $notice = $sessionType.GetField('_pendingRefusal', $static).GetValue($null)
        Assert-Value ($notice.GetType().GetField('Body', $instance).GetValue($notice) -ceq $hostText) "different WELCOME body for $row"
        $nodeType.GetMethod('ShowUnhandledWelcomeRefusal', $instance).Invoke($client, $null)
        Assert-Value (@($sink.Lines -like '*Refused peer:*').Count -eq 2) 'duplicate disconnect refusal'
        Write-Host "PASS framed refusal steam=$steam peerProtocol=$protocol peerBuild=$($row.Substring($protocol.Length + 1)) hostHandshake=False clientRefusal=True"
    }
}

# One game runs without its co-op core, the other is healthy and judges the first line it gets with
# its real CSF validators. Without part 19 that line has no capability tokens, so an ordinary one
# would be refused as another version of the same build.
function Test-OneSidedCore([bool]$steam) {
    $run = $assembly.GetType('TwinCells.Platform.ModuleHost', $true).GetField('s_run', $static)
    $live = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($run.FieldType)
    $switches = $assembly.GetType('TwinCells.Platform.SwitchTable', $true).GetMethod('ReadProcess', $static).Invoke($null, $null)
    $run.FieldType.GetField('Switches', $instance).SetValue($live, $switches)
    $unavailable = $nodeType.GetField('WireCoreUnavailable', $static)
    $operational = $nodeType.GetField('WireOperational', $static)
    $callback = $operational.GetValue($null)
    $shown = $nodeType.GetField('_peerRefusalShown', $instance)
    $hostText = $sessionType.GetField('_hostRefusalNotice', $static)
    $hostStage, $guestStage = if ($steam) { 'steam-hello-host', 'steam-welcome-guest' } else { 'tcp', 'tcp' }
    $other = "The other player's co-op core is off or did not start. They need to restart the game and check the log."
    $hello = $nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null).TrimEnd()
    $builders = @('BuildWelcomeLine', 'BuildHelloLine' | ForEach-Object { $nodeType.GetMethod($_, $static) })
    $tokens = @(foreach ($builder in $builders) { foreach ($p in [HarmonyLib.Harmony]::GetPatchInfo($builder).Postfixes) { , @($builder, $p.PatchMethod, $p.priority) } })
    function New-Seat {
        $server = New-TestServer
        $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $steam)
        if ($steam) {
            $wire = $bridge.GetValue($server)
            $peer = [Activator]::CreateInstance($nodeType.GetNestedType('SteamClientConnection', $instance), @([Steamworks.CSteamID]::new(202UL), 2))
            $nodeType.GetField('_steamClients', $instance).GetValue($server).Add(2, $peer)
        } else {
            $wire = $tcpStream::Create()
            $wire.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
            $peer = New-TcpPeer $server 2 $wire
        }
        $hostText.SetValue($null, $null)
        $sink.Lines.Clear()
        return $server, $peer, $wire
    }
    foreach ($installed in $false, $true) {
        try {
            if ($installed) { $unavailable.SetValue($null, $true) } # an inner switch, the tokens stay
            else {
                foreach ($builder in $builders) { $csf.Unpatch($builder, [HarmonyLib.HarmonyPatchType]::Postfix, $csf.Id) }
                $run.SetValue($null, $live)
                $operational.SetValue($null, $null)
                $bare = $nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null).TrimEnd()
                Assert-Value ($bare -ceq "HELLO|$version|TwinCells-0.5.3-beta.1") "a game without part 19 still advertises tokens: $bare"
            }
            $server, $peer, $wire = New-Seat
            Assert-Value (Wait-Write (Invoke-Node $server 'SendJoinWelcome' @($peer, [Threading.CancellationToken]::None))) 'WELCOME write failed'
            $first = @(Read-HostWire $wire $steam)
            Apply-Wire $server $steam @($hello) $peer 2
            Assert-Value (!$peer.HandshakeComplete -and $hostText.GetValue($null) -like 'The co-op core of this game *') "host without its core hides the cause: $($hostText.GetValue($null))"
            if (!$steam) {
                $queue = $tcpPeer.GetField('TcpWrites', $instance).GetValue($peer)
                Wait-Write ($queue.GetType().GetField('Tail', $instance).GetValue($queue))
            }
            $answers = @(Read-HostWire $wire $steam)
        } finally {
            $unavailable.SetValue($null, $false)
            $operational.SetValue($null, $callback)
            $run.SetValue($null, $null)
            if (!$installed) {
                foreach ($row in $tokens) {
                    $postfix = [HarmonyLib.HarmonyMethod]::new($row[1])
                    $postfix.priority = $row[2]
                    $null = $csf.Patch($row[0], $null, $postfix)
                }
            }
        }
        Assert-Value ($nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null).TrimEnd() -ceq $hello) 'fixture did not restore the tokens'

        $client = New-Client $steam
        $nodeType.GetField('_firstWelcomeLine', $instance).SetValue($client, $null)
        $sink.Lines.Clear()
        Apply-Wire $client $steam @($first[0].TrimEnd()) $null 1
        $notice = $sessionType.GetField('_pendingRefusal', $static).GetValue($null)
        $texts = @('Title', 'Detail', 'Body' | ForEach-Object { $notice.GetType().GetField($_, $instance).GetValue($notice) })
        Assert-Value ($shown.GetValue($client) -eq 1 -and $texts[0] -ceq 'Co-op is unavailable' -and $texts[2] -ceq $other) "healthy guest reads another cause for '$($first[0].TrimEnd())': $($texts -join ' / ')"
        Assert-RefusalLog client 'core-unavailable' 0 $guestStage
        Assert-Value ($first.Count -eq 1 -and $answers.Count -eq 1) "expected one answer per connection: $($answers -join ', ')"
        Write-Host "PASS host core off, part19=$installed steam=$steam, first line $($first[0].TrimEnd())"
    }

    # The guest runs without part 19. Its HELLO names our own protocol and build.
    $server, $peer, $wire = New-Seat
    Apply-Wire $server $steam @($bare) $peer 2
    Assert-Value (!$peer.HandshakeComplete -and $hostText.GetValue($null) -ceq $other) "healthy host reads another cause: $($hostText.GetValue($null))"
    Assert-RefusalLog host 'core-unavailable' $version $hostStage
    Write-Host "PASS guest without part 19 steam=$steam"
}

function Test-RefusalMenu {
    # Keep the actual popup, pending model, button callbacks and coalesced retry.
    # Simulate the native panel and skip Steam friend discovery on return to Join.
    Add-Type -TypeDefinition @'
public static class RefusalPanel {
    public static bool Visible, Russian;
    public static int Commits;
    public static void CountCommit() { Commits++; }
    public static bool Skip() => false;
    public static bool Language(ref bool __result) { __result = Russian; return false; }
    public static bool Shown(ref bool __result) { __result = Visible; return false; }
    public static bool Text(string __0, ref string __result) { __result = __0; return false; }
}
'@
    $ui = $assembly.GetType('DeadCellsMultiplayerMod.MultiplayerModUI.Connection.ConnectionUI', $true)
    $title = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.pr.TitleScreen])
    $hooks = [HarmonyLib.Harmony]::new('twincells.offline.refusal')
    $skip = [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'Skip')
    foreach ($method in 'SetIsMainMenu','GetIsMainMenu','RemoveMenuItems','PublishLobbyDifficulty','RequestSteamFriendLobbyRefresh',
            'SendRunReadyFromHero','SendUsernameToRemote','SendLocalReadyState','SendCoopStateToRemote','SendLocalCosmeticsToRemote') {
        $null = $hooks.Patch($sessionType.GetMethod($method, $static), $skip)
    }
    $null = $hooks.Patch([dc.pr.TitleScreen].GetMethod('clearMenu', $instance), $skip)
    $getText = [ModCore.Modules.GetText]
    [ModCore.Module[ModCore.Modules.GetText]].GetField('instance', $static).SetValue($null,
        [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($getText))
    $null = $hooks.Patch($getText.GetMethod('GetString', $instance, $null, [type[]]@([string]), $null),
        [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'Text'))
    $null = $hooks.Patch($sessionType.GetMethod('Localize', $static), [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'Text'))
    $null = $hooks.Patch($assembly.GetType('TwinCells.UI.GameLanguage').GetMethod('IsRussian', $static),
        [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'Language'))
    $null = $hooks.Patch($ui.GetProperty('set_visible', $static).GetMethod, [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'Shown'))
    $null = $hooks.Patch($ui.GetMethod('CommitMenu', $static), [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'CountCommit'))
    # Stop at the pair-panel handoff and commit the pending host rows explicitly.
    $null = $hooks.Patch($sessionType.GetMethod('DrawPairPanel', $static), [HarmonyLib.HarmonyMethod]::new([RefusalPanel], 'Shown'))
    $sessionType.GetMethod('StoreTitleScreen', $static).Invoke($null, @($title))
    $infos = $ui.GetField('PendingInfos', $static).GetValue($null)
    $buttons = $ui.GetField('PendingButtons', $static).GetValue($null)
    $pending = $sessionType.GetField('_pendingRefusal', $static)
    $depth = $sessionType.GetField('_menuRebuildDepth', $static)
    $pump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump')
    $queue = $pump.GetField('_coalescedMainThreadActions', $static).GetValue($null)
    $compat = $assembly.GetType('TwinCells.Compat.PeerCompat')
    $resultType = $assembly.GetType('DeadCellsMultiplayerMod.SteamConnect+JoinLobbyResult')
    $mismatch = $sessionType.GetMethod('NotifyProtocolMismatch', $static)
    $chooser = $sessionType.GetField('_multiplayerSaveMenuKind', $static)
    $hostMenu = $sessionType.GetField('_inHostStatusMenu', $static)
    $hostRole = [Enum]::Parse($role, 'Host')
    $hostBody = $sessionType.GetField('_hostRefusalNotice', $static)
    $hostDetail = $sessionType.GetField('_hostRefusalDetail', $static)
    $commit = $sessionType.GetMethod('UiCommit', $static)
    $problems = [Collections.Generic.List[string]]::new()
    function Check-Notice($ok, $label) {
        if (!$ok) { $problems.Add($label); Write-Host "FAIL $label" }
        else { Write-Host "PASS $label" }
    }
    $server = New-TestServer
    [RefusalPanel]::Visible = $true
    $hostMenu.SetValue($null, $true)
    $chooser.SetValue($null, [Enum]::Parse($chooser.FieldType, 'MultiplayerSlots'))
    $mismatch.Invoke($null, @('TwinCells-old', 111, 'TwinCells-local', 113, $hostRole))
    $queue['ui:protocol-mismatch'].Invoke()
    $sessionType.GetMethod('UiBegin', $static).Invoke($null, $null)
    $commit.Invoke($null, @($false, $false))
    Assert-Value ($pending.GetValue($null) -and !$infos.Count) 'save overlay or unrelated commit consumed HELLO'
    $chooser.SetValue($null, [Enum]::Parse($chooser.FieldType, 'None'))
    $queue['ui:protocol-mismatch'].Invoke()
    Assert-Value ($infos[0].LobbyStatus -and $infos[0].Color -eq 0xFF9090 -and $infos[0].Text -like '*same version*') 'missing red host instruction'
    Assert-Value ($infos[1].LobbyStatus -and $infos[1].Text -like '*old*111*local*113*') 'missing host details'
    $commit.Invoke($null, @($true, $false))
    Assert-Value (!$pending.GetValue($null)) 'visible host menu did not consume HELLO'
    Write-Host 'PASS host HELLO survives the save chooser and an unrelated rebuild'

    # Accept C while B's refusal is hidden. Even the first rebuild must be clean.
    $chooser.SetValue($null, [Enum]::Parse($chooser.FieldType, 'MultiplayerSlots'))
    $mismatch.Invoke($null, @('TwinCells-B', 111, 'TwinCells-local', 113, $hostRole))
    $queue['ui:protocol-mismatch'].Invoke()
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $false)
    $peer = New-TcpPeer $server 2 ($tcpStream::Create())
    $hello = $nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null).TrimEnd()
    Apply-Wire $server $false @($hello) $peer 2
    Assert-Value $peer.HandshakeComplete 'compatible guest did not connect'
    $chooser.SetValue($null, [Enum]::Parse($chooser.FieldType, 'None'))
    $sessionType.GetMethod('ShowHostStatusMenu', $static).Invoke($null, @($title))
    Check-Notice (!$pending.GetValue($null) -and !$hostBody.GetValue($null) -and !$hostDetail.GetValue($null) -and !$infos.Count) 'accepted guest retired hidden refusal on first rebuild'
    $commit.Invoke($null, @($true, $false))

    # A refusal after acceptance must survive the deferred connected callback and a
    # short run in which the host toast was rate-limited.
    $mismatch.Invoke($null, @('TwinCells-later', 111, 'TwinCells-local', 113, $hostRole))
    $sessionType.GetMethod('NotifyRemoteConnected', $static).Invoke($null, @($hostRole))
    Assert-Value ($null -ne $pending.GetValue($null)) 'late connected callback discarded newer refusal'
    $sessionType.GetField('_lastHostRefusalToastUtc', $static).SetValue($null, [DateTime]::UtcNow)
    $sessionType.GetMethod('MarkInRun', $static).Invoke($null, $null)
    $queue['ui:protocol-mismatch'].Invoke()
    Assert-Value ($pending.GetValue($null) -and !$hostBody.GetValue($null)) 'expected rate-limited pending refusal in run'
    $sessionType.GetField('_inActualRun', $static).SetValue($null, $false)
    $hostMenu.SetValue($null, $true)
    $queue['ui:protocol-mismatch'].Invoke()
    Check-Notice ($infos.Count -eq 2 -and $infos[0].Text -ceq $hostBody.GetValue($null) -and $infos[1].Text -clike 'Refused: TwinCells-later (p111)*') 'pending host rows restored after MarkInRun'
    $commit.Invoke($null, @($true, $false))
    $pump.GetMethod('ResetMainThreadQueuesLocked', $static).Invoke($null, $null)
    $notice = $pending.GetValue($null)
    if ($notice) { $notice.GetType().GetField('RetryAt', $instance).SetValue($notice, 0L) }
    $sessionType.GetMethod('UpdateHostDisconnectCountdown', $static).Invoke($null, $null)
    Check-Notice (!$pending.GetValue($null) -and !$queue.ContainsKey('ui:protocol-mismatch')) 'no 250 ms retry after visible host commit'
    $hostMenu.SetValue($null, $false)
    foreach ($ru in $false,$true) {
        [RefusalPanel]::Russian = $ru
        $same = if ($ru) { 'Обоим игрокам нужна одна и та же версия Twin Cells.' } else { 'Both players need the same version of Twin Cells.' }
        foreach ($case in @(
            @('Alpha2','0.8.91+TwinCells-Alpha2',19,'legacy'),
            @('OriginalMod','0.8.91',19,'legacy'),
            @('Unknown','unrecognised',0,'foreign'),
            @('OtherTwinCellsBuild','TwinCells-older',111,'other-build')
        )) {
            $kind,$remote,$number,$tag = $case
            $peerKind = [Enum]::Parse($assembly.GetType('TwinCells.Compat.PeerKind'), $kind)
            $body = if ($tag -eq 'other-build') { $same } else { $compat.GetMethod('Body', $static).Invoke($null, @($peerKind, $ru)) }
            $label = if ($ru) { 'Отказано' } else { 'Refused' }
            $mismatch.Invoke($null, @($remote, $number, 'TwinCells-local', 113, $hostRole))
            Check-Notice ($hostBody.GetValue($null) -ceq $body -and $hostDetail.GetValue($null).StartsWith("${label}: $remote (p$number)")) "host label and body $kind ru=$ru"
            $mismatch.Invoke($null, @($remote, $number, 'TwinCells-local', 113, $guestRole))
            $queue['ui:protocol-mismatch'].Invoke()
            Check-Notice ($infos[2].Text -ceq $body) "guest body $kind ru=$ru"
            $current.SetValue($null, $null)
            [RefusalPanel]::Visible = $false
            $result = [Activator]::CreateInstance($resultType)
            $resultType.GetProperty('Error').SetValue($result, "[TwinCells.Compat] lobby refused: kind=$tag")
            $sessionType.GetMethod('FinishSteamJoin', $static).Invoke($null, @($title, $false, $result, $false))
            Check-Notice ($infos.Count -eq 3 -and $infos[2].Text -ceq $body) "Steam metadata first draw $kind ru=$ru"
            [RefusalPanel]::Visible = $true
            $queue['ui:protocol-mismatch'].Invoke()
            Check-Notice ($infos.Count -eq 3 -and $infos[2].Text -ceq $body -and !$pending.GetValue($null)) "Steam metadata retry $kind ru=$ru"
        }
        [RefusalPanel]::Visible = $ru
        if ($ru) { $depth.SetValue($null, 1) }
        $current.SetValue($null, $null)
        $argsLobby = @('TwinCells','112','TwinCells-0.5.2-beta.1','112','TwinCells-0.5.2-beta.1','1',$null)
        $verdict = $compat.GetMethod('DecideLobby', $static).Invoke($null, $argsLobby)
        Assert-Value ($verdict.ToString() -eq 'RefuseOtherBuild') 'Steam preflight did not refuse'
        $result = [Activator]::CreateInstance($resultType)
        $resultType.GetProperty('Error').SetValue($result, $argsLobby[6])
        $sink.Lines.Clear()
        $sessionType.GetMethod('FinishSteamJoin', $static).Invoke($null, @($title, $false, $result, $false))
        Assert-Value (@($sink.Lines -like '*Refused Steam lobby:*').Count -eq 1) 'missing pre-P2P refusal log'
        $why = if ($ru) { '*хоста уведомить нельзя*' } else { '*host cannot be notified*' }
        Assert-Value (@($infos.Text -like $why).Count -eq 1) "no guest-only metadata explanation (ru=$ru)"
        Assert-Value ($null -ne $pending.GetValue($null)) 'invisible panel consumed notice'
        $ui.GetMethod('BeginMenu', $static).Invoke($null, $null)
        $depth.SetValue($null, 1)
        $queue['ui:protocol-mismatch'].Invoke()
        Assert-Value ($infos.Count -eq 0 -and $pending.GetValue($null)) 'recursive rebuild consumed notice'
        $pump.GetMethod('ResetMainThreadQueuesLocked', $static).Invoke($null, $null)
        $notice = $pending.GetValue($null)
        $notice.GetType().GetField('RetryAt', $instance).SetValue($notice, 0L)
        $depth.SetValue($null, 0)
        [RefusalPanel]::Visible = $true
        $sessionType.GetMethod('UpdateHostDisconnectCountdown', $static).Invoke($null, $null)
        $queue['ui:protocol-mismatch'].Invoke()
        Assert-Value (@($infos.Text -like $why).Count -eq 1 -and !$pending.GetValue($null)) 'metadata retry did not settle'

        $guest = New-Client $true
        $ui.GetMethod('BeginMenu', $static).Invoke($null, $null)
        $mismatch.Invoke($null, @('TwinCells-older', 111, 'TwinCells-local', 113, $guestRole))
        $depth.SetValue($null, 1)
        $queue['ui:protocol-mismatch'].Invoke()
        Assert-Value ($pending.GetValue($null) -and !$infos.Count) 'skipped WELCOME notice lost'
        $depth.SetValue($null, 0)
        $queue['ui:protocol-mismatch'].Invoke()
        Assert-Value (!$pending.GetValue($null) -and ($infos.Text -like '*older*111*local*113*') -and !($infos.Text -like $why)) 'wrong WELCOME popup'
        $mismatch.Invoke($null, @('retired', 111, 'local', 113, $guestRole))
        $other = New-Client $true
        $queue['ui:protocol-mismatch'].Invoke()
        Assert-Value (!$pending.GetValue($null) -and !($infos.Text -like '*retired*')) 'old notice reached replacement'
        Write-Host "PASS Steam metadata pre-P2P, skipped rebuild, visible WELCOME and retirement ru=$ru"

        # A solo hero leaves the flag set at the title. Reuse the real DecideLobby refusal.
        # Both immediate and previously queued invites reach FinishSteamJoin with fromOverlay=true.
        $current.SetValue($null, $null)
        $inRun = $sessionType.GetField('_inActualRun', $static)
        $reset = $pump.GetMethod('ResetMainThreadQueuesLocked', $static)
        $tick = $sessionType.GetMethod('UpdateHostDisconnectCountdown', $static)
        foreach ($source in 'code','overlay','overlay-retry') {
            $reset.Invoke($null, $null)
            $inRun.SetValue($null, $true)
            $defer = $source -eq 'overlay-retry'
            $depth.SetValue($null, [int]$defer)
            [RefusalPanel]::Commits = 0
            $sessionType.GetMethod('FinishSteamJoin', $static).Invoke($null, @($title, $false, $result, ($source -ne 'code')))
            if ($defer) {
                Assert-Value ($pending.GetValue($null) -and ![RefusalPanel]::Commits) 'recursive solo popup committed early'
                $depth.SetValue($null, 0)
                $queue['ui:protocol-mismatch'].Invoke()
            }
            $shown = [RefusalPanel]::Commits -eq 1 -and ($infos.Text -like $why) -and
                $buttons.Count -eq 1 -and $buttons[0].Label -ceq 'OK' -and $buttons[0].Enabled -and
                !$pending.GetValue($null) -and $inRun.GetValue($null) -and !$current.GetValue($null)
            Check-Notice $shown "after solo $source ru=$ru committed refusal with OK"
            if ($shown) {
                $buttons[0].OnClick.Invoke()
                Check-Notice ([RefusalPanel]::Commits -eq 2 -and $infos[0].Text -ceq 'Join a session' -and
                    $buttons.Label -contains 'Back' -and $buttons.Label -notcontains 'OK') "after solo $source ru=$ru OK returned to Join"
            }
            # Drain the initial callback and force the next 250 ms tick without sleeping.
            if (!$defer) { $queue['ui:protocol-mismatch'].Invoke() }
            $reset.Invoke($null, $null)
            $notice = $pending.GetValue($null)
            if ($notice) { $notice.GetType().GetField('RetryAt', $instance).SetValue($notice, 0L) }
            $tick.Invoke($null, $null)
            Check-Notice (!$pending.GetValue($null) -and !$queue.ContainsKey('ui:protocol-mismatch') -and
                [RefusalPanel]::Commits -eq 2) "after solo $source ru=$ru no 250 ms retry"
        }
        $inRun.SetValue($null, $false)
    }
    Assert-Value (!$problems.Count) "$($problems.Count) refusal notice checks failed"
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
    try { Test-Join $steam; Test-MixedBuildRefusal $steam; Test-OneSidedCore $steam; Write-Host "PASS $adapter" }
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
try { $guestRole = [Enum]::Parse($role, 'Client'); Test-RefusalMenu }
catch { $failed++; Write-Host "FAIL refusal menu $($_.Exception.GetBaseException()) $($_.ScriptStackTrace)" }
finally { $current.SetValue($null, $null); [Serilog.Log]::CloseAndFlush() }
Write-Host "patched join: $(5 - $failed)/5 passed"
exit [int]($failed -ne 0)
