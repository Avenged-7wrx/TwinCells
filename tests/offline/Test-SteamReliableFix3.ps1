[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$fixture = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/ReliablePipeWriter.cs')
$bridgeType = $assembly.GetType('DeadCellsMultiplayerMod.SteamP2PWorkerBridge', $true)
$reliable = [Steamworks.EP2PSend]::k_EP2PSendReliable
$failures = @()
function Send-Record([uint64]$account, [string]$text) {
    $bridge.TrySend($account, $reliable, 1, [Text.Encoding]::UTF8.GetBytes($text), [ref]$null)
}
function Start-Replay($peer, [string]$text) {
    Assert-Value ($nodeType.GetMethod('StartReplayLocked',$instance).Invoke($server,@($peer,[long]0,$null))) 'start replay'
    $nodeType.GetMethod('PublishHostWorldLocked',$instance).Invoke($server,@($text,[bool]$true)).GetAwaiter().GetResult() | Out-Null
    $nodeType.GetMethod('FinishReplay',$instance).Invoke($server,@($peer))
}
function Wait-Completion($task) {
    $task.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
}
foreach ($case in 'saturation','failed replay','failed gameplay','event pipe EOF','patched replay ID') {
    $server = New-TestServer
    $bridge = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($bridgeType)
    $writer = [Activator]::CreateInstance($fixture.GetType('ReliablePipeWriter',$true))
    $warnings = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    $bridgeType.GetField('_commandWriter',$instance).SetValue($bridge,$writer)
    $bridgeType.GetField('_commandSync',$instance).SetValue($bridge,[object]::new())
    $bridgeType.GetField('_warnings',$instance).SetValue($bridge,$warnings)
    $nodeType.GetField('_steamBridge',$instance).SetValue($server,$bridge)
    $handler = $nodeType.GetMethod('OnReliableSteamWriteFailed',$instance)
    if ($handler) { $bridge.SetReliableFailureHandler($handler.CreateDelegate([Action[uint64]],$server)) }
    $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
    $addresses = $nodeType.GetField('_steamClientIdsBySteam',$instance).GetValue($server)
    $completed = $nodeType.GetField('_worldReplayed',$instance).GetValue($server)
    $used = $nodeType.GetField('_usedClientIds',$instance).GetValue($server)
    $a = New-TestPeer 101 2
    $b = New-TestPeer 202 3
    foreach ($peer in $a,$b) {
        $peers.Add($peer.AssignedId,$peer)
        $addresses.Add($peer.SteamId.m_SteamID,$peer.AssignedId)
        $null = $used.Add($peer.AssignedId)
    }
    $queue = $bridgeType.GetProperty('Outbound',$instance).GetValue($bridge)
    if ($case -in 'saturation','patched replay ID') {
        # This fixture isolates pipe writes. Its simulated worker acknowledges the FIFO boundary.
        $bridgeType.GetField('_eventReader',$instance).SetValue($bridge,$writer.Events)
        $null = $bridgeType.GetMethod('EventReaderLoop',$instance).Invoke($bridge,@([Threading.CancellationToken]::None))
    }
    try {
        if ($case -eq 'saturation') {
            Assert-Value (Send-Record 101 'hold') 'initial record refused'
            Assert-Value ($writer.Parked.Wait(3000)) 'writer failed to park'
            for ($i=0; $i -lt 512; $i++) { Assert-Value (Send-Record 101 "fill-$i") "refused reliable record $i" }
            $replay = Start-Replay $b 'LDESC|queued-replay-update'
            # Give the replay worker a chance to reach the parked transport.
            $markedBefore = $replay.Wait(150) -and $completed.Contains($b)
            Wait-Completion ($nodeType.GetMethod('BroadcastLineSafe',$instance).Invoke($server,@('MOBDIE|2|3|0|0|1|fixture')))
            $writer.Release.Set()
            Wait-Completion $replay
            Wait-Completion $queue.WhenDrained()
            $writes = $writer.Writes.ToArray()
            $updateCount = @($writes -eq '202 LDESC|queued-replay-update').Count
            $deathCount = @($writes -eq '202 MOBDIE|2|3|0|0|1|fixture').Count
            $limit = [Environment]::TickCount64 + 500
            while (!$a.Retired -and [Environment]::TickCount64 -lt $limit) { Start-Sleep -Milliseconds 2 }
            Write-Host "512 reliable records on 101; 202 replay marked while parked=$markedBefore; replay updates=$updateCount; MOBDIE=$deathCount; 101 retired=$($a.Retired); 202 retired=$($b.Retired)"
            Assert-Value (!$markedBefore -and $updateCount -eq 1 -and $deathCount -eq 1 -and $completed.Contains($b) -and $a.Retired -and !$b.Retired) 'shared overflow or premature replay completion'
        } elseif ($case -eq 'patched replay ID') {
            $part = $assembly.GetType('CoopSyncFixes',$true)
            $contextType = $part.GetNestedType('JoinContext',[Reflection.BindingFlags]'NonPublic')
            $context = [Activator]::CreateInstance($contextType,$true)
            $nonce = [Guid]::NewGuid().ToString('N')
            $contextType.GetField('Nonce',$instance).SetValue($context,$nonce)
            $contexts = $part.GetField('HostConnections',$static).GetValue($null)
            $contexts.Add($b,$context)
            $patcher = [HarmonyLib.Harmony]::new('TwinCells.Offline.ReliableReplayID')
            $stamp = [HarmonyLib.HarmonyMethod]::new($part.GetMethod('StampConnectionId',$static))
            # Install through the same target-specific entry that the production part binds.
            $hub = $assembly.GetType('TwinCells.Platform.HookHub',$true)
            $module = [Enum]::Parse($assembly.GetType('TwinCells.Platform.ModuleId',$true),'SyncFixes')
            $counters = $assembly.GetType('TwinCells.Platform.PatchCounters',$true)
            $reader = [IO.StreamReader]::new($assembly.GetManifestResourceStream('TwinCells.PatchMethods.tsv'))
            try { $lines = $reader.ReadToEnd().Replace("`r`n","`n").Split([char]10) } finally { $reader.Dispose() }
            $layout = [TwinCells.Platform.PatchCounterLayout]::Parse($lines)
            $null = $counters.GetMethod('Configure',$static).Invoke($null,@($layout,$false))
            $target = $nodeType.GetMethod('SendLineToSteamClientSafe',$instance)
            $null = $hub.GetMethod('Begin',$static).Invoke($null,@($module))
            try {
                $null = $hub.GetMethod('Patch',$static).Invoke($null,@($module,$patcher,$target,$stamp,$null,$null,$null))
                Wait-Completion (Start-Replay $b 'ID|3')
                Wait-Completion $queue.WhenDrained()
                $id = @($writer.Writes.ToArray() -like '202 ID|3|CSFJOIN1|*')
                Assert-Value ($id.Count -eq 1) 'tracked replay bypassed the connection ID prefix'
                $metadata = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($id[0].Split('|')[-1])) | ConvertFrom-Json
                Assert-Value ($metadata.nonce -eq $nonce) 'replayed ID carried a different peer nonce'
                Write-Host "Replay ID crossed the real CoopSyncFixes.StampConnectionId prefix and carried its peer nonce"
            } finally {
                $null = $hub.GetMethod('Rollback',$static).Invoke($null,@($module))
            }
        } elseif ($case -eq 'event pipe EOF') {
            $packetType = $assembly.GetType('DeadCellsMultiplayerMod.SteamP2PWorkerPacket',$true)
            $create = [Threading.Channels.Channel].GetMethods() | Where-Object { $_.Name -eq 'CreateUnbounded' -and $_.GetParameters().Length -eq 0 }
            $packets = $create.MakeGenericMethod($packetType).Invoke($null,$null)
            $bridgeType.GetField('_packets',$instance).SetValue($bridge,$packets)
            $bridgeType.GetField('_eventReader',$instance).SetValue($bridge,[IO.StreamReader]::new([IO.MemoryStream]::new()))
            Wait-Completion ($bridgeType.GetMethod('EventReaderLoop',$instance).Invoke($bridge,@([Threading.CancellationToken]::None)))
            $continued = Send-Record 202 'after-event-EOF'
            Write-Host "Worker EOF: 101 retired=$($a.Retired); 202 retired=$($b.Retired); reservations=$($used.Count); accepted later write=$continued"
            Assert-Value ($a.Retired -and $b.Retired -and !$continued -and $addresses.Count -eq 0 -and $used.Count -eq 0) 'lost SDK result channel left live sessions or reservations'
        } else {
            if ($case -eq 'failed replay') {
                $send = Start-Replay $b 'LDESC|fail-once'
            } else {
                $send = $nodeType.GetMethod('BroadcastLineSafe',$instance).Invoke($server,@('MOBDIE|fail-once'))
            }
            Assert-Value ($writer.Parked.Wait(3000)) 'failing write did not reach pipe'
            Assert-Value (Send-Record 202 'after-failure') 'following record was not admitted while writer parked'
            Assert-Value (Send-Record 101 'survivor') 'unrelated record was refused'
            $writer.Release.Set()
            Wait-Completion $send
            Wait-Completion $queue.WhenDrained()
            $limit = [Environment]::TickCount64 + 500
            while (!$b.Retired -and [Environment]::TickCount64 -lt $limit) { Start-Sleep -Milliseconds 2 }
            $writes = $writer.Writes.ToArray()
            $after = @($writes -eq '202 after-failure').Count
            $ok = @($writes -eq '101 survivor').Count
            $reported = @($warnings.ToArray() -like '*injected reliable pipe failure*').Count
            Write-Host "$case pipe exception: 202 retired=$($b.Retired); marked replayed=$($completed.Contains($b)); 202 following deliveries=$after; 101 deliveries=$ok; warnings=$reported"
            Assert-Value ($b.Retired -and !$completed.Contains($b) -and $after -eq 0 -and $ok -eq 1 -and $reported -eq 1 -and !$a.Retired) 'failed reliable write left peer or later data live'
        }
        Write-Host "PASS $case"
    } catch {
        Write-Host "FAIL $case - $($_.Exception.Message)"
        $failures += $case
    } finally {
        $writer.Release.Set()
        Wait-Completion $queue.WhenDrained()
    }
}
if ($failures.Count) { throw "Failed reliable transport cases: $($failures -join ', ')" }
