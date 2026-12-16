[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/RestartSendProbe.cs') -References (Join-Path $RefDir '0Harmony.dll')
$streamType = $probe.GetType('RecordingNetworkStream', $true)
$sendReady = $nodeType.GetMethod('SendRunLevelReady', $instance)
$begin = $nodeType.GetMethod('BeginHostRestart', $instance)
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$dispatch = $nodeType.GetMethod('DispatchTransportLine', $instance)
# Host and client represent different processes. Switching the fixture's view must keep both connections alive.
$published = $sessionType.GetField('<NetRef>k__BackingField', $static)

function Receive-HostLine([string]$line) {
    # The fixture hosts both processes in one CLR. Supply the host's published
    # session for this synchronous reader call, without retiring the client fixture.
    $previous = $published.GetValue($null)
    try {
        $published.SetValue($null,$server)
        $dispatch.Invoke($server,@($line,2,$peer)).GetAwaiter().GetResult() | Out-Null
    } finally { $published.SetValue($null,$previous) }
}

function New-OutputStream {
    $stream = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($streamType)
    $stream.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    [GC]::SuppressFinalize($stream)
    return $stream
}
function New-ConnectedTcpFixture {
    # Only TcpClient.Connected is read. All protocol bytes go to the recording NetworkStream.
    $socket = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Net.Sockets.Socket])
    [GC]::SuppressFinalize($socket)
    [Net.Sockets.Socket].GetField('_isConnected',$instance).SetValue($socket,$true)
    $client = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Net.Sockets.TcpClient])
    [GC]::SuppressFinalize($client)
    $client.Client = $socket
    return $client
}
function Get-Delivered($output, [string]$prefix) {
    $lines = if ($steam) { $output.Delivered -replace '^\d+ ','' } else { $output.Lines.ToArray() }
    $lines | Where-Object { $_.StartsWith($prefix,[StringComparison]::Ordinal) }
}
function Wait-Delivered($output, [string]$prefix, [int]$count) {
    $deadline = [Environment]::TickCount64 + 2400
    do {
        $matches = @(Get-Delivered $output $prefix)
        if ($matches.Count -ge $count) { return }
        Start-Sleep -Milliseconds 8
    } while ([Environment]::TickCount64 -lt $deadline)
    throw "delivered $($matches.Count)/$count '$prefix'; lost=$($output.DroppedPrefix)"
}

$failures = 0
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'Steam' } else { 'TCP' }
    try {
        $server = New-TestServer
        $client = New-Client $steam
        if ($steam) {
            $peer = New-TestPeer 202 2
            $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
            $hostOutput = $bridgeField.GetValue($server)
            $clientOutput = [Reflection.DispatchProxy]::Create($bridgeField.FieldType,$recordingBridgeType)
            $bridgeField.SetValue($client,$clientOutput)
            $nodeType.GetField('_hasRemote',$instance).SetValue($client,$true)
            $nodeType.GetField('_steamHostId',$instance).SetValue($client,[Steamworks.CSteamID]::new([uint64]101))
        } else {
            $hostOutput = New-OutputStream
            $clientOutput = New-OutputStream
            $nodeType.GetField('_useSteamTransport',$instance).SetValue($server,$false)
            $peers = $nodeType.GetField('_clients',$instance).GetValue($server)
            $tcp = $nodeType.GetNestedType('ClientConnection',[Reflection.BindingFlags]'NonPublic')
            $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tcp)
            Initialize-TestTcpReceive $peer
            $tcp.GetField('<Stream>k__BackingField',$instance).SetValue($peer,$hostOutput)
            $tcp.GetField('<SendLock>k__BackingField',$instance).SetValue($peer,[Threading.SemaphoreSlim]::new(1,1))
            $tcp.GetField('<AssignedId>k__BackingField',$instance).SetValue($peer,2)
            foreach ($field in 'WorldWrites','TcpWrites') {
                if ($writes = $tcp.GetField($field,$instance)) {
                    $writes.SetValue($peer,[Activator]::CreateInstance($writes.FieldType,$true))
                }
            }
            $null = $peer.TryCompleteHandshake()
            $nodeType.GetField('_stream',$instance).SetValue($client,$clientOutput)
            $nodeType.GetField('_sendLock',$instance).SetValue($client,[Threading.SemaphoreSlim]::new(1,1))
            $nodeType.GetField('_client',$instance).SetValue($client,(New-ConnectedTcpFixture))
        }
        $peers.Add(2,$peer)
        $nodeType.GetField('_cachedHostRunLaunchSequence',$instance).SetValue($server,8)
        $null = $nodeType.GetMethod('StartReplayLocked',$instance).Invoke($server,@($peer,[long]0,$null))
        Receive-Wire $client $steam 'RESTART|baseline|0|0|0'
        Receive-HostLine 'RESTART|ack|0'
        $nodeType.GetMethod('FinishReplay',$instance).Invoke($server,@($peer)).GetAwaiter().GetResult() | Out-Null

        $clientOutput.DropFirstPrefix = 'RESTART|ready|'
        $hostOutput.DropFirstPrefix = 'RESTART|readyack|'
        $ready = [Activator]::CreateInstance($sendReady.GetParameters()[0].ParameterType,@([Guid]::NewGuid(),[long]41,8,'PrisonStart'))
        $null = $sendReady.Invoke($client,@($ready))
        $readyLine = 'RESTART|ready|0|8'
        $ackLine = 'RESTART|readyack|0|8'
        # Wait for a real second write. On the old DLL also record the reviewer's actual
        # outcome at the boundary when only the ordinary launch message has survived.
        try { Wait-Delivered $clientOutput $readyLine 1 }
        catch {
            $ordinary = @(Get-Delivered $clientOutput 'RUNREADY|').Count
            $published.SetValue($null,$server)
            $null = $begin.Invoke($server,@(43))
            throw "$($_.Exception.Message); ordinary RUNREADY=$ordinary, restart retained peer=$($peers.ContainsKey(2))"
        }
        Assert-Value ($clientOutput.DroppedPrefix -eq 1) 'first ready write was not lost'
        Receive-HostLine $readyLine
        Wait-PeerWrites $peer
        Assert-Value ($hostOutput.DroppedPrefix -eq 1) 'first host ACK was not lost'
        Receive-Wire $client $steam 'RESTART|readyack|1|8'
        Receive-Wire $client $steam 'RESTART|readyack|0|7'
        Wait-Delivered $clientOutput $readyLine 2
        Assert-Value (@(Get-Delivered $clientOutput 'RUNREADY|').Count -eq 0) 'ordinary readiness announced before matching ACK'
        Receive-HostLine $readyLine
        Wait-Delivered $hostOutput $ackLine 1
        Receive-Wire $client $steam $ackLine
        Wait-Delivered $clientOutput 'RUNREADY|' 1
        $readyCount = @(Get-Delivered $clientOutput $readyLine).Count
        Start-Sleep -Milliseconds 850
        Assert-Value (@(Get-Delivered $clientOutput $readyLine).Count -eq $readyCount) 'matching ACK did not stop retry'
        Assert-Value (@(Get-Delivered $clientOutput 'RUNREADY|').Count -eq 1) 'duplicate ordinary ready'
        $published.SetValue($null,$server)
        $null = $begin.Invoke($server,@(43))
        Wait-Delivered $hostOutput 'RESTART|begin|1|' 1
        Assert-Value ($peers.ContainsKey(2)) 'acknowledged peer dropped at restart'

        # A tagged participant uses the same launch sequence again after its next world commits.
        $published.SetValue($null,$client)
        $beginLine = @(Get-Delivered $hostOutput 'RESTART|begin|1|')[0]
        Receive-Wire $client $steam $beginLine
        $machine = $restartField.GetValue($client)
        $seedSeq = [long](Read-Property $machine 'SeedFloor') + 1
        $graphSeq = [long](Read-Property $machine 'GraphFloor') + 1
        Receive-Wire $client $steam "LSEED|PrisonStart|$seedSeq|31|1"
        Receive-Wire $client $steam ('LGRAPH|R|1|{0}|{{"LevelId":"PrisonStart","Seq":{0},"PostGraphRandSeed":53,"Nodes":[{{"Uid":"root"}}]}}' -f $graphSeq)
        $now = [Environment]::TickCount64
        foreach ($call in @(
            @{ Method='TryClaim'; Args=@($now,[long]0,[long]0,$true) }
            @{ Method='StartLoading'; Args=@([long]1,$now) }
            @{ Method='RecordSeed'; Args=@([long]1,$seedSeq,$now) }
            @{ Method='RecordGraph'; Args=@([long]1,$graphSeq,$now) }
            @{ Method='TryCommit'; Args=@([long]1,$true,$now) }
        )) {
            Assert-Value ($machine.GetType().GetMethod($call.Method,$instance).Invoke($machine,$call.Args)) $call.Method
        }
        $nodeType.GetMethod('ClearRestartPending',$instance).Invoke($client,$null)
        $null = $sendReady.Invoke($client,@($ready))
        Wait-Delivered $clientOutput 'RESTART|ready|1|8' 1
        Receive-Wire $client $steam $ackLine
        Wait-Delivered $clientOutput 'RESTART|ready|1|8' 2
        Assert-Value (@(Get-Delivered $clientOutput 'RUNREADY|').Count -eq 1) 'old generation ACK released the second run'
        Receive-HostLine 'RESTART|ready|1|8'
        Wait-Delivered $hostOutput 'RESTART|readyack|1|8' 1
        Receive-Wire $client $steam 'RESTART|readyack|1|8'
        Wait-Delivered $clientOutput 'RUNREADY|' 2
        Write-Host "PASS $adapter first READY and first ACK lost, wrong generation and run ACK ignored, retries stopped, RUNREADY once per generation, peer received restart and acknowledged next generation"
    } catch {
        $failures++
        Write-Host "FAIL $adapter $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
    }
}
$current.SetValue($null,$null)
if ($failures) { throw "$failures ready receipt regression(s)" }
