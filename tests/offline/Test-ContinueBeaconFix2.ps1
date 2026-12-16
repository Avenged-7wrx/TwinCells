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
$peer = New-TestPeer 202 2
$nodeType.GetField('_steamClients', $instance).GetValue($hostNode).Add(2, $peer)
$null = $nodeType.GetField('_worldReplayed', $instance).GetValue($hostNode).Add($peer)
try {
    $roleChange.Invoke($null, @([Enum]::Parse($role, 'None'), $hostRole))
    $intent.Invoke($null, @($load, $false, $false))
    Accept-TestContinue $hostNode @($peer)
    $committed = $sessionType.GetMethod('CommitHostContinuedRun', $static).Invoke($null, @($hostNode, -72, 'PrisonStart', 3, 2))
    Assert-Value ($committed -ne $false) 'fixture could not commit Continue'
    Wait-PeerWrites $peer
    $due = [Environment]::TickCount64 + 3200
    while (!($bridge.Delivered -match '^202 RUNEXEC\|') -and [Environment]::TickCount64 -lt $due) {
        Start-Sleep -Milliseconds 10
    }
    $sent = @($bridge.Lines -match '^202 RUNEXEC\|')
    $delivered = @($bridge.Delivered -match '^202 RUNEXEC\|')
    Write-Host "Continue: RUNEXEC attempted=$($sent.Count) dropped=$($bridge.DroppedPrefix) delivered=$($delivered.Count)"
    Assert-Value ($bridge.DroppedPrefix -eq 1 -and $delivered.Count -ge 1 -and $delivered[0] -ceq $sent[0]) 'missing retry of the same Continue execute'
    $sessionType.GetMethod('StopHostRunLaunchBeacon', $static).Invoke($null, @('fixture_host_done'))
    $client = New-Client $true
    $sessionType.GetField('_role', $static).SetValue($null, $clientRole)
    $roleChange.Invoke($null, @($hostRole, $clientRole))
    $intent.Invoke($null, @($load, $false, $false))
    $commit = @($bridge.Delivered -match '^202 RUNCOMMIT\|')[0]
    $gate = $sessionType.GetMethod('CanAutoStartStructuredClientLaunchLocked', $static)
    $sessionType.GetMethod('ReceiveRunLaunchCommitPayload', $static).Invoke($null, @($commit.Substring('202 RUNCOMMIT|'.Length)))
    Assert-Value (!$gate.Invoke($null, $null)) 'Continue gate opened on commit alone'
    $sessionType.GetMethod('ReceiveRunLaunchExecutePayload', $static).Invoke($null, @($delivered[0].Substring('202 RUNEXEC|'.Length)))
    Assert-Value ($gate.Invoke($null, $null)) 'retried execute did not release ordinary Continue'
    Write-Host 'CONTINUE BEACON PASS: delivered retry opened the structured launch gate'
} finally {
    $sessionType.GetMethod('StopHostRunLaunchBeacon', $static).Invoke($null, @('fixture_exit'))
    $current.SetValue($null, $null)
    $cts.Dispose()
}
