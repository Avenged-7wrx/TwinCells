[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

$wait = $nodeType.GetMethod('WaitForClientHandshake', $instance)
$handle = $nodeType.GetMethod('HandleLine', $instance)
$wake = $nodeType.GetField('_clientHandshakeWake', $instance)
$baseline = $nodeType.GetField('_clientBaselineReceived', $instance)
$none = [Threading.CancellationToken]::None
$limit = [TimeSpan]::FromSeconds(2)

function Assert-Cancelled($task, [string]$reason) {
    try { $null = $task.WaitAsync($limit).GetAwaiter().GetResult() }
    catch [OperationCanceledException] {}
    Assert-Value $task.IsCanceled $reason
}

$cancel = [Threading.CancellationTokenSource]::new()
try {
    # Constructors start the Steam worker before StartNetworkNode publishes the owner.
    $old = New-Client $true
    $current.SetValue($null, $null)
    $pending = $wait.Invoke($old, @(6000L, $cancel.Token))
    Assert-Value (!$pending.IsCompleted) 'unpublished client was treated as replaced'
    $current.SetValue($null, $old)
    Assert-Value ($null -ne $wake) 'no per-attempt ID wake'
    $first = $wake.GetValue($old)
    Assert-Value ($first.Task.CreationOptions -band [Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously) 'ID wake could run inline'
    $cancel.Cancel()
    Assert-Cancelled $pending 'cancellation leaked as a join timeout'
    Assert-Value ($null -eq $wake.GetValue($old)) 'cancelled attempt kept its wake'

    $pending = $wait.Invoke($old, @(6000L, $none))
    $second = $wake.GetValue($old)
    Assert-Value ($second -and ![object]::ReferenceEquals($first, $second)) 'retry reused the previous wake'
    $replacement = New-Client $true
    $joining = $wait.Invoke($replacement, @(6000L, $none))
    $live = $wake.GetValue($replacement)
    $baseline.SetValue($old, 1)
    $null = $handle.Invoke($old, @('ID|2', 1, $null))
    Assert-Cancelled $pending 'retired owner accepted an ID after replacement'
    $null = $handle.Invoke($replacement, @('ID|2', 1, $null))
    $baseline.SetValue($replacement, 1)
    $null = $handle.Invoke($replacement, @('ID|1', 1, $null))
    Assert-Value (!$live.Task.IsCompleted -and !$joining.IsCompleted) 'old, premature or invalid ID woke replacement'
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $null = $handle.Invoke($replacement, @('ID|2', 1, $null))
    Assert-Value $live.Task.IsCompletedSuccessfully 'accepted ID did not signal the waiter'
    Assert-Value ($joining.WaitAsync($limit).GetAwaiter().GetResult()) 'replacement did not join'
    Write-Host "PASS cancellation, retry and replacement. Accepted ID to wake in $($elapsed.ElapsedMilliseconds) ms"
    Assert-Value ($null -eq $wake.GetValue($replacement)) 'successful attempt kept its wake'
    $early = $wait.Invoke($replacement, @(6000L, $none))
    Assert-Value ($early.IsCompletedSuccessfully -and $early.Result) 'missed ID accepted before wait'

    # A baseline caps the long WELCOME extension. Its flag stays set on every poll.
    $silent = New-Client $true
    $baseline.SetValue($silent, 1)
    $pending = $wait.Invoke($silent, @(20L, $none))
    Assert-Value (!$pending.Wait(300)) 'baseline did not extend the initial deadline'
    Assert-Value (!$pending.WaitAsync([TimeSpan]::FromSeconds(12)).GetAwaiter().GetResult()) 'joined without ID'
    Assert-Value ($null -eq $wake.GetValue($silent)) 'expired attempt kept its wake'
    Write-Host 'PASS baseline granted one bounded ID window'
} finally {
    $cancel.Cancel()
    $cancel.Dispose()
    $current.SetValue($null, $null)
}

$client = New-Client $true
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$bridge = [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType)
$bridgeField.SetValue($client, $bridge)
$nodeType.GetField('_steamHostId', $instance).SetValue($client, [Steamworks.CSteamID]::new([uint64]101))
$nodeType.GetField('_firstWelcomeLine', $instance).SetValue($client, $null)
$cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(32))
try {
    $loop = $nodeType.GetMethod('ConnectWithRetrySteamBridgeAsync', $instance).Invoke($client, @($cancel.Token))
    while (@($bridge.Delivered -match '^101 HELLO\|').Count -lt 3 -and !$loop.IsCompleted -and !$cancel.IsCancellationRequested) {
        Start-Sleep -Milliseconds 20
    }
    Assert-Value (@($bridge.Delivered -match '^101 HELLO\|').Count -eq 3) 'did not reach the final discovery attempt'
    $third = [Environment]::TickCount64
    $welcome = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
    $nodeType.GetMethod('NoteIncomingHandshakeLine', $instance).Invoke($client, @($welcome))
    Start-Sleep -Milliseconds 6200
    Assert-Value (!$loop.IsCompleted) 'WELCOME did not extend discovery for a generating host'
    Receive-Wire $client $true 'RESTART|baseline|1|0|0'
    Assert-Value ($bridge.Delivered.Contains('101 RESTART|ack|1')) 'baseline ACK missing'
    $ack = [Environment]::TickCount64
    $expired = $loop.Wait(800)
    $delay = [Environment]::TickCount64 - $ack
    Write-Host "Steam final attempt: ACK at $($ack-$third) ms, ID=$($client.ID) after ${delay} ms, connect task completed=$expired"
    Assert-Value (!$expired -and $client.ID -eq 0) 'connection expired between valid baseline ACK and ID'
    $elapsed.Restart()
    $null = $handle.Invoke($client, @('ID|2', 1, $null))
    $loop.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult() | Out-Null
    $elapsed.Stop()
    Assert-Value ($client.ID -eq 2 -and !$cancel.IsCancellationRequested) 'join did not complete on the delayed ID'
    Write-Host "STEAM JOIN DEADLINE PASS: delayed ID=2 completed the final attempt in $($elapsed.ElapsedMilliseconds) ms"
} finally {
    $cancel.Cancel()
    $cancel.Dispose()
    $current.SetValue($null, $null)
}
