[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

$hostNode = New-TestServer
$cts = [Threading.CancellationTokenSource]::new()
$nodeType.GetField('_cts', $instance).SetValue($hostNode, $cts)
$coordinator = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
$role = $assembly.GetType('NetRole', $true)
$hostRole = [Enum]::Parse($role, 'Host')
$clientRole = [Enum]::Parse($role, 'Client')
$roleChange = $coordinator.GetMethod('OnRoleChanged', $static)
$intent = $coordinator.GetMethod('SetPendingLaunchIntent', $static)
$load = [Enum]::Parse($assembly.GetType('DeadCellsMultiplayerMod.PendingLaunchAction'), 'LoadSave')
$bridge = $nodeType.GetField('_steamBridge', $instance).GetValue($hostNode)
$bridge.DropFirstPrefix = 'RUNEXEC|'
$bridge.DropPrefixAccount = 303
$peers = $nodeType.GetField('_steamClients', $instance).GetValue($hostNode)
$replayed = $nodeType.GetField('_worldReplayed', $instance).GetValue($hostNode)
foreach ($id in 2..4) {
    $peer = New-TestPeer ($id * 101) $id
    $peers.Add($id, $peer)
    $null = $replayed.Add($peer)
}
$dispatch = $nodeType.GetMethod('DispatchTransportLine', $instance)
$handle = $nodeType.GetMethod('HandleLine', $instance)
$codec = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchWireCodec', $true)
function Send-Receipt($peer, [string]$wire) {
    $wire = $wire.Trim()
    if (!$dispatch.Invoke($hostNode, @($wire, $peer.AssignedId, $peer))) {
        $null = $handle.Invoke($hostNode, @($wire, $peer.AssignedId, $null))
    }
}
function Queued-Line([int]$sequence, [bool]$queued) {
    $type = $assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchQueued', $true)
    $value = [Activator]::CreateInstance($type, @($descriptor.SessionId, $descriptor.RunId, $sequence, $queued, ''))
    return $codec.GetMethod('BuildQueuedLine', $static).Invoke($null, @($value))
}
try {
    $roleChange.Invoke($null, @([Enum]::Parse($role, 'None'), $hostRole))
    $sessionType.GetField('_role', $static).SetValue($null, $hostRole)
    $intent.Invoke($null, @($load, $false, $false))
    Accept-TestContinue $hostNode $peers.Values
    $committed = $sessionType.GetMethod('CommitHostContinuedRun', $static).Invoke($null, @($hostNode, -72, 'PrisonStart', 3, 2))
    Assert-Value ($committed -ne $false) 'fixture could not commit Continue'
    foreach ($peer in $peers.Values) { Wait-PeerWrites $peer }
    Assert-Value ($bridge.DroppedPrefix -eq 1 -and !($bridge.Delivered -match '^303 RUNEXEC\|')) 'first execute to 303 was not lost'
    $descriptor = $coordinator.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
    Send-Receipt $peers[3] (Queued-Line ($descriptor.Sequence + 1) $true)
    Send-Receipt $peers[3] (Queued-Line $descriptor.Sequence $false)
    Send-Receipt $peers[2] (Queued-Line $descriptor.Sequence $true)
    $nodeType.GetMethod('CleanupHostSteamClient', $instance).Invoke($hostNode, @($peers[4]))
    $beacon = $sessionType.GetField('_runLaunchBeaconTask', $static).GetValue($null)
    $due = [Environment]::TickCount64 + 3200
    while (!($bridge.Delivered -match '^303 RUNEXEC\|') -and !$beacon.IsCompleted -and [Environment]::TickCount64 -lt $due) {
        Start-Sleep -Milliseconds 10
    }
    $retried = @($bridge.Delivered -match '^303 RUNEXEC\|')
    $attempts = @($bridge.Lines -match '^303 RUNEXEC\|').Count
    Write-Host "Continue: 202 queued, 404 left, 303 execute attempts=$attempts delivered=$($retried.Count)"
    Assert-Value ($attempts -eq 2 -and $retried.Count -eq 1) 'unconfirmed peer 303 missed its Continue retry'
    foreach ($account in 202,404) {
        Assert-Value (@($bridge.Lines -match "^$account RUNEXEC\|").Count -eq 1) "unneeded retry for $account"
    }
    $ready = [Activator]::CreateInstance($assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLevelReady', $true),
        @($descriptor.SessionId, $descriptor.RunId, $descriptor.Sequence, 'PrisonStart'))
    Send-Receipt $peers[3] ($codec.GetMethod('BuildReadyLine', $static).Invoke($null, @($ready)))
    $beacon.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
    Assert-Value (@($bridge.Lines -match '^303 RUNEXEC\|').Count -eq $attempts) 'continued sending after RUNREADY'

    $client = New-Client $true
    $roleChange.Invoke($null, @($hostRole, $clientRole))
    $sessionType.GetField('_role', $static).SetValue($null, $clientRole)
    $intent.Invoke($null, @($load, $false, $false))
    $commit = @($bridge.Delivered -match '^303 RUNCOMMIT\|')[0]
    $gate = $sessionType.GetMethod('CanAutoStartStructuredClientLaunchLocked', $static)
    $sessionType.GetMethod('ReceiveRunLaunchCommitPayload', $static).Invoke($null, @($commit.Substring('303 RUNCOMMIT|'.Length)))
    Assert-Value (!$gate.Invoke($null, $null)) 'commit alone opened the missed peer launch gate'
    $sessionType.GetMethod('ReceiveRunLaunchExecutePayload', $static).Invoke($null, @($retried[0].Substring('303 RUNEXEC|'.Length)))
    Assert-Value ($gate.Invoke($null, $null)) 'delivered retry did not release Continue'
    Write-Host 'PASS multi-peer Continue: selective retry, departure, RUNREADY completion, client launch gate'
} finally {
    $sessionType.GetMethod('StopHostRunLaunchBeacon', $static).Invoke($null, @('fixture_exit'))
    $current.SetValue($null, $null)
    $cts.Dispose()
}
