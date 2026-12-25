[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    [int]$RemoteProtocol = 112,
    [string]$OrdinaryWirePath,
    [switch]$CompatOnly
)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

$drain = $nodeType.GetMethod('RunOneReceive', $instance)
$refused = $nodeType.GetField('_peerRefusalShown', $instance)
$localHello = $nodeType.GetMethod('BuildHelloLine', $static).Invoke($null, $null).Trim()
$localWelcome = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
$localProtocol = [int]$localHello.Split('|')[1]
$remoteBuild = switch ($RemoteProtocol) {
    19 { '0.8.91+TwinCells-Alpha2' }
    113 { 'TwinCells-0.5.3-beta.1' }
    112 { 'TwinCells-0.5.2-beta.1' }
    111 { 'TwinCells-0.5.1-beta.1' }
    110 { 'TwinCells-0.5.0-beta.1' }
    { $_ -in 107,108 } { 'TwinCells-0.4.0-alpha' }
    109 { 'TwinCells-0.5.0-beta.1' }
    default { "TwinCells-0.3.0-alpha.$($RemoteProtocol - 100)" }
}

function Feed-Steam($node, [string]$wire, $peer = $null) {
    $actor = if ($null -eq $peer) { 1 } else { $peer.AssignedId }
    $task = $steamReader.Invoke($node, @($wire, $actor, $peer, [Threading.CancellationToken]::None))
    $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
}

function Add-SteamPeer($server, [int]$slot, [bool]$complete) {
    $type = $nodeType.GetNestedType('SteamClientConnection', $instance)
    $peer = [Activator]::CreateInstance($type, @([Steamworks.CSteamID]::new([uint64](100 + $slot)), $slot))
    if ($complete) { $null = $peer.TryCompleteHandshake() }
    $nodeType.GetField('_steamClients', $instance).GetValue($server).Add($slot, $peer)
    return $peer
}

foreach ($role in 'Host','Client') {
    $tag = if ($role -eq 'Host') { 'HELLO' } else { 'WELCOME' }
    $line = "$tag|$RemoteProtocol|$remoteBuild"
    $steam = if ($role -eq 'Host') { New-TestServer } else { New-Client $true }
    $peer = if ($role -eq 'Host') { Add-SteamPeer $steam 2 $false } else { $null }
    Feed-Steam $steam $line $peer
    $null = $drain.Invoke($steam, @($false))
    Assert-Value ($refused.GetValue($steam) -eq 1) "Steam $role did not reject mismatched protocol"
    if ($peer) {
        # The inbox releases the last apply before the retirement continuation runs.
        # Keep this endpoint current until that continuation has closed the seat.
        $deadline = [Environment]::TickCount64 + 3000
        while (!$peer.Retired -and [Environment]::TickCount64 -lt $deadline) {
            Start-Sleep -Milliseconds 5
        }
        Assert-Value (!$peer.HandshakeComplete -and $peer.Retired) 'Steam reused the refused seat'
    }
    Write-Host "PASS simulated Steam $role protocol $localProtocol refused $RemoteProtocol ($tag)"

    # Send the mismatch through real loopback TCP streams and the production framed reader.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $writer = [Net.Sockets.TcpClient]::new()
    $receiver = $null
    try {
        $listener.Start()
        $writer.Connect([Net.IPAddress]::Loopback, $listener.LocalEndpoint.Port)
        $receiver = $listener.AcceptTcpClient()
        $tcp = if ($role -eq 'Host') { New-TestServer } else { New-Client $false }
        $nodeType.GetField('_useSteamTransport', $instance).SetValue($tcp, $false)
        $peer = $null
        if ($role -eq 'Host') {
            $type = $nodeType.GetNestedType('ClientConnection', $instance)
            $peer = [Activator]::CreateInstance($type, @($receiver, 2))
            $nodeType.GetField('_clients', $instance).GetValue($tcp).Add(2, $peer)
        }
        $actor = if ($peer) { 2 } else { 1 }
        $bytes = [Text.Encoding]::UTF8.GetBytes($line + [char]10)
        $writer.GetStream().Write($bytes)
        $writer.Client.Shutdown([Net.Sockets.SocketShutdown]::Send)
        $task = $tcpReader.Invoke($tcp, @($receiver.GetStream(), $actor, $peer, [Threading.CancellationToken]::None))
        $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
        $null = $drain.Invoke($tcp, @($false))
        Assert-Value ($refused.GetValue($tcp) -eq 1) "TCP $role did not reject mismatched protocol"
        if ($peer) { Assert-Value (!$peer.HandshakeComplete -and $peer.Refused) 'TCP admitted the refused seat' }
        Write-Host "PASS loopback TCP $role protocol $localProtocol refused $RemoteProtocol ($tag)"
    } finally {
        if ($receiver) { $receiver.Dispose() }
        $writer.Dispose()
        $listener.Stop()
    }
}
if ($CompatOnly) { return }

$seen = $nodeType.GetProperty('RemoteDifficultyOptions', $instance)
$acknowledge = $nodeType.GetMethod('AcknowledgeDifficultyOptions', $instance)
$canLaunch = $nodeType.GetMethod('HasDifficultyConsent', $instance)
$pairMode = $assembly.GetType('TwinCells.Pairs.PairMode', $true)
$hooks = $assembly.GetType('TwinCells.Difficulty.CoopDifficultyHooks', $true)
$session = $hooks.GetField('Session', $static).GetValue($null)
$revision = $session.GetType().GetProperty('Revision', $instance)
$rev = $revision.GetValue($session)

$hostNode = New-TestServer
$first = Add-SteamPeer $hostNode 2 $true
$hostBridge = $nodeType.GetField('_steamBridge', $instance).GetValue($hostNode)
$offer = $session.GetType().GetProperty('Options', $instance).GetValue($session)
$nodeType.GetMethod('SendDifficultyOptions', $instance).Invoke($hostNode, @($offer))
$welcomeSend = $nodeType.GetMethod('SendJoinWelcome', $instance).Invoke($hostNode, @($first, [Threading.CancellationToken]::None))
Assert-Value ($welcomeSend.GetAwaiter().GetResult()) 'WELCOME write failed'
$early, $welcome = $hostBridge.Delivered | ForEach-Object { $_.Substring($_.IndexOf(' ') + 1) }
Assert-Value ($early -like "COPTS|$rev|*" -and $welcome -ceq $localWelcome) 'fixture did not schedule COPTS before WELCOME'
$client = New-Client $true
$nodeType.GetField('_firstWelcomeLine', $instance).SetValue($client, $null)
$nodeType.GetField('_pairWelcome', $instance).SetValue($client, $false)
$null = $pairMode.GetMethod('Request', $static).Invoke($null, $null)
Feed-Steam $client $early
Assert-Value ($drain.Invoke($client, @($false)) -ceq $early) 'PAIR blocked options before admission'
Assert-Value ($null -eq $seen.GetValue($client) -and !$acknowledge.Invoke($client, @($rev))) 'offer accepted before WELCOME'
Feed-Steam $client $welcome
Assert-Value ($drain.Invoke($client, @($false)) -ceq $localWelcome) 'simulated Steam WELCOME lost'
Assert-Value ($seen.GetValue($client).Revision -eq $rev) 'WELCOME did not expose the early offer'
Assert-Value ($nodeType.GetProperty('DifficultyNoticeRevision', $instance).GetValue($client) -eq 0) 'first offer asked a new client to Ready again'
Write-Host "PASS Steam COPTS revision=$rev held before WELCOME and exposed afterward without resending or first-offer notice"
Assert-Value (!$acknowledge.Invoke($client, @($rev + 1))) 'unseen revision got accepted'
Assert-Value ($acknowledge.Invoke($client, @($rev))) 'displayed options were not acknowledged'

$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$bridge = [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType)
$bridgeField.SetValue($client, $bridge)
$nodeType.GetField('_hasRemote', $instance).SetValue($client, $true)
$nodeType.GetField('_steamHostId', $instance).SetValue($client, [Steamworks.CSteamID]::new(101))
$nodeType.GetField('ID', $instance).SetValue($client, 2)
$null = $nodeType.GetMethod('SendReady', $instance).Invoke($client, @($true))
$batch = "101 COPTACK|$rev" + [char]10 + 'READY|2|1'
Assert-Value ($bridge.Delivered.Count -eq 1 -and $bridge.Delivered[0] -ceq $batch) 'ACK is not wired before READY'
$next = $rev + 1
Feed-Steam $client ("COPTS|$next|0|1|0|2" + [char]10 + "COPTACK|$next")
$null = $drain.Invoke($client, @($false))
$null = $drain.Invoke($client, @($false))
Assert-Value (!$acknowledge.Invoke($client, @($rev))) 'stale Ready survived the next offer'
$null = $nodeType.GetMethod('SendReady', $instance).Invoke($client, @($true))
Assert-Value ($bridge.Delivered.Count -eq 1) 'client accepted a forged ACK or reused revoked consent'

$hostNode = New-TestServer
$first = Add-SteamPeer $hostNode 2 $true
$second = Add-SteamPeer $hostNode 3 $true
Assert-Value (!$canLaunch.Invoke($hostNode, @($rev))) 'host launch accepted missing consent'
Feed-Steam $hostNode ("COPTS|$next|0|3|0|0`nCOPTACK|$next`nCOPTACK|$rev`nREADY|2|1") $first
foreach ($i in 1..4) { $null = $drain.Invoke($hostNode, @($false)) }
Assert-Value (!$canLaunch.Invoke($hostNode, @($rev))) 'one Steam receipt covers two slots'
Assert-Value ($seen.GetValue($hostNode) -eq $null) 'host retained client options'
Feed-Steam $hostNode "COPTACK|$rev" $second
$null = $drain.Invoke($hostNode, @($false))
Assert-Value (!$canLaunch.Invoke($hostNode, @($rev))) 'second ACK alone inherited Ready'
Feed-Steam $hostNode 'READY|3|1' $second
$null = $drain.Invoke($hostNode, @($false))
Assert-Value ($canLaunch.Invoke($hostNode, @($rev))) 'host did not receive consent for both physical seats'
Feed-Steam $hostNode "READY|3|0`nREADY|3|1" $second
foreach ($i in 1..2) { $null = $drain.Invoke($hostNode, @($false)) }
Assert-Value (!$canLaunch.Invoke($hostNode, @($rev))) 'Ready Off failed to revoke physical-seat consent'
$nodeType.GetField('_steamClients', $instance).GetValue($hostNode).Remove(2) | Out-Null
$null = Add-SteamPeer $hostNode 2 $true
Assert-Value (!$canLaunch.Invoke($hostNode, @($rev))) 'reused seat inherited old consent'
Write-Host 'PASS pre-admission COPTS/COPTACK, ordered Ready, role gates, revision changes and physical-seat reuse'

if ($OrdinaryWirePath) {
    $descriptorType = $assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor', $true)
    $ctor = $descriptorType.GetConstructors($instance) | Where-Object { $_.GetParameters().Length -eq 22 }
    $descriptor = $ctor.Invoke(@([Guid]'4d350dad-00e4-4d38-8e4a-9cbbc208a27e', 1L, 3, $localProtocol, 42,
        'dc.LaunchMode+NewGame', 'PrisonStart', $null, 0, 0, $false, 0UL, 0, 0, 0, 0, '', '', 0UL, 'PrisonStart', 2, 0))
    $codec = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchWireCodec', $true)
    $commitLine = $codec.GetMethod('BuildCommitLine', $static).Invoke($null, @($descriptor))
    $ordinary = $localHello + "`n" + $early + "`n" + $welcome + "`n" + $bridge.Delivered[0] + "`n" + $commitLine.TrimEnd() + "`n"
    [IO.File]::WriteAllText($OrdinaryWirePath, $ordinary)
    Write-Host "VERIFIED Ordinary wire capture from protocol $localProtocol"
}
