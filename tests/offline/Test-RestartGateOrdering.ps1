[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)

. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/TcpFixtureStream.cs"
$streamType = $helpers.GetType('TcpFixtureStream', $true)

function New-TcpPeer($Node) {
    $type = $nodeType.GetNestedType('ClientConnection', $instance)
    $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    foreach ($name in 'TcpWrites', 'WorldWrites') {
        $field = $type.GetField($name, $instance)
        $field.SetValue($peer, [Activator]::CreateInstance($field.FieldType, $true))
    }
    $type.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, 2)
    $type.GetField('<Stream>k__BackingField', $instance).SetValue($peer, $streamType::Create())
    $type.GetField('<SendLock>k__BackingField', $instance).SetValue($peer, [Threading.SemaphoreSlim]::new(1, 1))
    Initialize-TestTcpReceive $peer
    Assert-Value ($peer.TryCompleteHandshake()) 'TCP fixture handshake'
    $nodeType.GetField('_clients', $instance).GetValue($Node).Add(2, $peer)
    return $peer
}

function Queue-Lines($Node, $Peer, [bool]$Steam, [string[]]$Lines) {
    $packet = ($Lines -join "`n") + "`n"
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(3))
    $stream = $null
    try {
        if ($Steam) {
            $task = $steamReader.Invoke($Node, @($packet, 2, $Peer, $cancel.Token))
        } else {
            $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($packet))
            $task = $tcpReader.Invoke($Node, @($stream, 2, $Peer, $cancel.Token))
        }
        $task.WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult() | Out-Null
        Assert-Value (!$cancel.IsCancellationRequested) 'fixture reader timeout'
    } finally {
        if ($stream) { $stream.Dispose() }
        $cancel.Dispose()
    }
}

$dll = Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$manifest = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
$hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
Assert-Value ($hash -eq $manifest.outputs.'mod/TwinCells/TwinCells.dll'.sha256) 'DLL hash differs from build.json'
"BUILD commit=$($manifest.commit) dirty=$($manifest.dirty) sha256=$hash"

$drain = $nodeType.GetMethod('RunOneReceive', $instance)
$begin = $nodeType.GetMethod('BeginHostRestart', $instance)
$finish = $nodeType.GetMethod('FinishHostRestart', $instance)
$graphSend = $nodeType.GetMethod('SendLevelGraph', $instance, $null, [type[]]@([string], [string], [long], [Nullable[double]]), $null)
$roomCut = $nodeType.GetMethod('CutPositionHistory', $instance)
$gate = $assembly.GetType('CoopTransitionGatePatch', $true)
$rules = $assembly.GetType('CoopTransitionGateRules', $true)
$observe = $gate.GetMethod('UpdatePartner', $static)
$inputsFor = $gate.GetMethod('InputsFor', $static)
$decide = $rules.GetMethod('Decide', $static)
$failures = 0

try {
    foreach ($steam in $false, $true) {
        $transport = if ($steam) { 'simulated Steam' } else { 'TCP MemoryStream' }
        foreach ($ordered in $false, $true) {
            $mode = if ($ordered) { 'ordered LEVEL pair' } else { 'legacy LEVEL' }
            $case = "$transport $mode"
            $node = New-TestServer
            $nodeType.GetField('ID', $instance).SetValue($node, 1)
            $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $steam)
            if ($steam) {
                $peer = New-TestPeer 101 2
                $nodeType.GetField('_steamClients', $instance).GetValue($node).Add(2, $peer)
            } else {
                $peer = New-TcpPeer $node
            }
            $nodeType.GetField('_connectedClientCount', $instance).SetValue($node, 1)
            $nodeType.GetField('_cachedHostRunLaunchSequence', $instance).SetValue($node, 0)
            $null = $nodeType.GetField('_worldReplayed', $instance).GetValue($node).Add($peer)
            $peer.GetType().GetField('ReadyGeneration', $instance).SetValue($peer, 0L)

            $oldPose = '2|41|0|1|LeavingWorld|40|1|0|0|00|0'
            Queue-Lines $node $peer $steam $oldPose
            Assert-Value ($drain.Invoke($node, @($false)) -ceq $oldPose) "$case initial POS drain"
            [string]$announced = ''
            Assert-Value ($node.TryGetRemoteLevelId([ref]$announced) -and $announced -ceq 'LeavingWorld') "$case initial announcement"

            $departing = @(
                if ($ordered) { 'LEVELEPOCH|2|0|1|LeavingWorld' }
                'LEVEL|2|LeavingWorld'
                'PDOWN|2|1|42|0|LeavingWorld'
            )
            Queue-Lines $node $peer $steam $departing
            $inbox = $peer.GetType().GetField('Receive', $instance).GetValue($peer)
            $framed = Read-Property $inbox 'Count'
            Assert-Value ($framed -eq $departing.Count) "$case departing records must be queued before BEGIN"

            $generation = $begin.Invoke($node, @(17))
            Assert-Value ((Read-Property $node 'RestartPending') -and $generation -eq 1) "$case BEGIN did not cut to world 1"
            $node.SendLevelSeed('PrisonStart', 31)
            $graph = '{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root"}]}'
            $null = $graphSend.Invoke($node, @('PrisonStart', $graph, 25L, 53.0))
            $ready = [Activator]::CreateInstance($finish.GetParameters()[2].ParameterType, @([Guid]::NewGuid(), 7L, 8, 'PrisonStart'))
            Assert-Value ($finish.Invoke($node, @($generation, $null, $ready)) -and !(Read-Property $node 'RestartPending')) "$case world must commit before the drain"
            Wait-PeerWrites $peer
            Assert-Value (!$node.TryGetRemoteLevelId([ref]$announced)) "$case restart did not clear the applied announcement"

            $newPose = '2|43|0|1|PrisonStart|41|2|0|1|01|0'
            Queue-Lines $node $peer $steam $newPose
            foreach ($line in ($departing + $newPose)) {
                $drained = $drain.Invoke($node, @($false))
                Assert-Value ($drained -ceq $line) "$case expected to drain '$line', drained '$drained'"
            }

            [double]$x = 0
            [double]$y = 0
            [string]$raw = ''
            $hasPose = $node.TryGetRemotePosition(2, [ref]$x, [ref]$y, [ref]$raw)
            $hasLevel = $node.TryGetRemoteLevelId([ref]$announced)
            $downed = $null
            $staleDown = $node.TryConsumePlayerDownStates([ref]$downed)
            "VERIFIED $case old framed=$framed generation=$generation raw=$raw announced=$announced stalePDOWN=$staleDown"
            Assert-Value ($hasPose -and $x -eq 43 -and $raw -ceq 'PrisonStart' -and !$staleDown) "$case current POS and old PDOWN controls"

            $null = $gate.GetMethod('EnsureSession', $static).Invoke($null, @($node))
            $null = $gate.GetMethod('EnsureLevel', $static).Invoke($null, @('PrisonStart'))
            $entry = [Activator]::CreateInstance($gate.GetNestedType('Entry', $instance), $true)
            $wire = [object[]]@('CPTG1|D|2|PrisonStart|0|PerkMaster|79:28|1', $null)
            Assert-Value ($rules.GetMethod('TryParse', $static).Invoke($null, $wire)) "$case gate key fixture"
            $entry.Key = $wire[1].Key
            $null = $observe.Invoke($null, @($node, 'PrisonStart', 1000L))
            $gate.GetField('PartnerSeenMs', $static).SetValue($null, [Environment]::TickCount64)
            $atStart = [object[]]@($inputsFor.Invoke($null, @($node, $entry, $true)), $null)
            $start = $decide.Invoke($null, $atStart)
            Assert-Value ($start.ToString() -ceq 'Hold' -and $atStart[1] -ceq 'waiting') "$case gate capability control"
            $null = $observe.Invoke($null, @($node, 'PrisonStart', 4000L))
            $atThreshold = [object[]]@($inputsFor.Invoke($null, @($node, $entry, $true)), $null)
            $threshold = $decide.Invoke($null, $atThreshold)
            "VERIFIED $case gate at 0ms=$start at 3000ms=$threshold reason=$($atThreshold[1])"
            if ($hasLevel -and $announced -ceq 'PrisonStart' -and $threshold.ToString() -ceq 'Hold' -and $atThreshold[1] -ceq 'waiting') {
                "PASS $case keeps the new-world announcement and holds the gate"
            } else {
                "FAIL $case keeps the new-world announcement and holds the gate"
                $failures++
            }

            $currentLevel = @(
                if ($ordered) { 'LEVELEPOCH|2|1|3|NextRoom' }
                'level|2|NextRoom'
            )
            Queue-Lines $node $peer $steam $currentLevel
            $roomCut.Invoke($node, $null)
            foreach ($line in $currentLevel) {
                Assert-Value ($drain.Invoke($node, @($false)) -ceq $line) "$case same-world drain for $line"
            }
            Assert-Value ($node.TryGetRemoteLevelId([ref]$announced) -and $announced -ceq 'NextRoom') "$case same-world LEVEL lost at a room-only cut"
            "PASS $case applies the same-world announcement across a room cut"
        }
    }
} finally {
    $current.SetValue($null, $null)
}
if ($failures -ne 0) { exit 1 }
'PASS Restart gate ordering on TCP and simulated Steam'
