[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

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
    $null = $nodeType.GetMethod('HandleLine', $instance).Invoke($client, @('ID|2', 1, $null))
    $loop.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult() | Out-Null
    Assert-Value ($client.ID -eq 2 -and !$cancel.IsCancellationRequested) 'join did not complete on the delayed ID'
    Write-Host 'STEAM JOIN DEADLINE PASS: delayed ID=2 completed the final attempt'
} finally {
    $cancel.Cancel()
    $cancel.Dispose()
    $current.SetValue($null, $null)
}
