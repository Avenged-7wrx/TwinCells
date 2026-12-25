[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$helper = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/TcpFixtureStream.cs')
$streamType = $helper.GetType('TcpFixtureStream', $true)
$tcpType = $nodeType.GetNestedType('ClientConnection', [Reflection.BindingFlags]::NonPublic)
$hostNode = New-TestServer
$nodeType.GetField('_useSteamTransport', $instance).SetValue($hostNode, $false)
$peers = $nodeType.GetField('_clients', $instance).GetValue($hostNode)
$world = $nodeType.GetField('_worldReplayed', $instance).GetValue($hostNode)
$send = $nodeType.GetMethod('SendLineToClientSafe', $instance)
$failures = [Collections.Generic.List[string]]::new()
function Add-TcpPeer([int]$id) {
    $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tcpType)
    Initialize-TestTcpReceive $peer
    foreach ($name in 'WorldWrites','TcpWrites') {
        if ($field = $tcpType.GetField($name, $instance)) {
            $field.SetValue($peer, [Activator]::CreateInstance($field.FieldType, $true))
        }
    }
    $tcpType.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, $id)
    $tcpType.GetField('<Stream>k__BackingField', $instance).SetValue($peer, $streamType::Create())
    $tcpType.GetField('<SendLock>k__BackingField', $instance).SetValue($peer, [Threading.SemaphoreSlim]::new(1,1))
    $peers.Add($id, $peer)
    return $peer
}
function Wait-Write($task) { $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null }
try {
    $healthy = Add-TcpPeer 2
    $faulty = Add-TcpPeer 3
    $faulty.Stream.Fail = $true
    $argsForReplay = @($faulty, [long]0, '')
    Assert-Value ($nodeType.GetMethod('StartReplayLocked', $instance).Invoke($hostNode, $argsForReplay)) 'TCP peer failed to start a replay'
    $replay = $nodeType.GetField('_replayingWorld', $instance).GetValue($hostNode)[$faulty]
    $replay.GetType().GetField('Updates', $instance).GetValue($replay).Enqueue('LGRAPH|fixture')
    Wait-Write ($nodeType.GetMethod('FinishReplay', $instance).Invoke($hostNode, @($faulty)))
    Wait-Write ($send.Invoke($hostNode, @($healthy, 'MOBDIE|healthy')))
    $aliveAfterFailure = $peers.ContainsKey(3)
    $completeAfterFailure = $world.Contains($faulty)
    Write-Host "TCP replay fault: peer registered=$aliveAfterFailure replay complete=$completeAfterFailure healthy=$($healthy.Stream.LastLine)"
    if ($aliveAfterFailure -or $completeAfterFailure -or $healthy.Stream.LastLine -cne 'MOBDIE|healthy') {
        $failures.Add('failed TCP replay accepted or healthy peer affected')
    }

    $faultyDirect = Add-TcpPeer 4
    $faultyDirect.Stream.Fail = $true
    Wait-Write ($send.Invoke($hostNode, @($faultyDirect, 'MOBDIE|fault')))
    Write-Host "TCP direct fault: peer registered=$($peers.ContainsKey(4)), writer on caller=$($faultyDirect.Stream.WriterThread -eq [Environment]::CurrentManagedThreadId)"
    if ($peers.ContainsKey(4)) { $failures.Add('failed direct write retained peer') }
    $peers.Remove(4) | Out-Null

    $congested = Add-TcpPeer 4
    $congested.Stream.Park = [Threading.Tasks.TaskCompletionSource]::new([Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously)
    $pending = [Collections.Generic.List[Threading.Tasks.Task]]::new()
    # A fight sends up to about 400 lines a second. A stall of 20 s must not cost the partner.
    $stalled = [Diagnostics.Stopwatch]::StartNew()
    foreach ($n in 1..8000) {
        $pending.Add($send.Invoke($hostNode, @($congested, "MOBDIE|$n")))
    }
    Start-Sleep -Milliseconds 100
    $survived = !$congested.Stream.Closed -and $peers.ContainsKey(4)
    Write-Host "TCP stall: 8000 lines (20 s of a fight) offered in $($stalled.ElapsedMilliseconds) ms, peer kept=$survived"
    if (!$survived) { $failures.Add('a 20 s stall in a fight retired the partner') }
    foreach ($n in 8001..8193) {
        $pending.Add($send.Invoke($hostNode, @($congested, "MOBDIE|$n")))
    }
    try {
        Wait-Write ($send.Invoke($hostNode, @($healthy, 'MOBDIE|survived')))
        $deadline = [Environment]::TickCount64 + 1000
        while (!$congested.Stream.Closed -and [Environment]::TickCount64 -lt $deadline) { Start-Sleep -Milliseconds 10 }
        Write-Host "TCP direct pressure: issued=8193 retired=$($congested.Stream.Closed -gt 0) healthy=$($healthy.Stream.LastLine)"
        if (!$congested.Stream.Closed -or $healthy.Stream.LastLine -cne 'MOBDIE|survived') {
            $failures.Add('TCP direct backlog unbounded or crossed peer connections')
        }
    } finally {
        $null = $congested.Stream.Park.TrySetResult()
        Wait-Write ([Threading.Tasks.Task]::WhenAll($pending))
    }
    # Park the second write while awaiting the first. A shared drain-completion task
    # would block the first caller and cannot serve as this write's completion fence.
    $healthy.Stream.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    $healthy.Stream.Park = [Threading.Tasks.TaskCompletionSource]::new([Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously)
    $healthy.Stream.ParkLine = 'MOBDIE|second'
    $healthy.SendLock.Wait()
    try {
        $first = $send.Invoke($hostNode, @($healthy, 'MOBDIE|first'))
        $second = $send.Invoke($hostNode, @($healthy, 'MOBDIE|second'))
    } finally { $null = $healthy.SendLock.Release() }
    try {
        Wait-Write $first
        Assert-Value (!$second.IsCompleted) 'earlier write completed the parked second write'
    } finally { $null = $healthy.Stream.Park.TrySetResult() }
    Wait-Write $second
    Assert-Value (($healthy.Stream.Lines.ToArray() -join ',') -ceq 'MOBDIE|first,MOBDIE|second') 'TCP FIFO order'
    $healthy.Stream.Park = $null
    Write-Host 'PASS independent per-write completion and FIFO with a parked successor'
    # A parked reliable writer must hand off a busy movement batch even with no later send.
    $healthy.Stream.Lines.Clear()
    $healthy.Stream.Park = [Threading.Tasks.TaskCompletionSource]::new([Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously)
    $healthy.Stream.ParkLine = 'MOBSTATE2|park'
    $parked = $send.Invoke($hostNode, @($healthy, $healthy.Stream.ParkLine))
    try {
        $deadline = [Environment]::TickCount64 + 5000
        while (!$healthy.Stream.Lines.Count -and [Environment]::TickCount64 -lt $deadline) { Start-Sleep -Milliseconds 5 }
        Assert-Value ($healthy.Stream.Lines.Count -eq 1) 'reliable writer did not enter stream'
        $move = $send.Invoke($hostNode, @($healthy, 'MOBMOVE|tail'))
        Assert-Value $move.IsCompletedSuccessfully 'busy movement waited behind reliable write'
    } finally { $null = $healthy.Stream.Park.TrySetResult() }
    Wait-Write $parked
    $deadline = [Environment]::TickCount64 + 5000
    while ($healthy.Stream.Lines.Count -lt 2 -and [Environment]::TickCount64 -lt $deadline) { Start-Sleep -Milliseconds 5 }
    Assert-Value (($healthy.Stream.Lines.ToArray() -join ',') -ceq 'MOBSTATE2|park,MOBMOVE|tail') 'reliable release lost realtime tail'
    $healthy.Stream.Park = $null
    Write-Host 'PASS reliable release drains buffered realtime without a later offer'
    $worst = $healthy.Stream.MeasureReliableSends($send, $hostNode, $healthy)
    $onCaller = $healthy.Stream.WriterThread -eq [Environment]::CurrentManagedThreadId
    $milliseconds = $worst.ToString('F3', [Globalization.CultureInfo]::InvariantCulture)
    Write-Host "TCP direct gameplay: five 80 ms writes; worst caller=$milliseconds ms; writer on caller=$onCaller"
    if ($onCaller) { $failures.Add('blocking reliable socket write ran on gameplay caller') }
    if ($failures.Count) { throw ($failures -join ', ') }
    Write-Host 'PASS TCP reliable replay, direct failure, isolated bounded admission'
} finally {
    $current.SetValue($null, $null)
}
