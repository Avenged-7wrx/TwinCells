[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "tc-room-authority-$PID")
)

. "$PSScriptRoot/fixtures/RestartFixture.ps1"
$null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Newtonsoft.Json.dll'))
$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @(
    "$PSScriptRoot/fixtures/TcpFixtureStream.cs", "$PSScriptRoot/fixtures/RestartPairRand.cs"
)
$streamType = $helpers.GetType('TcpFixtureStream', $true)
$rngProbe = $helpers.GetType('RestartPairRand', $true)
$patcher = [HarmonyLib.Harmony]::new('twincells.offline.room-authority')
$null = $patcher.Patch([dc.libs.Rand].GetProperty('seed').SetMethod, [HarmonyLib.HarmonyMethod]::new($rngProbe.GetMethod('BeforeSet')))
$rng = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.Rand])
$mode = $assembly.GetType('TwinCells.Pairs.PairMode', $true)
$linkType = $nodeType.GetNestedType('PairLink', $instance)
$workerType = $assembly.GetType('TwinCells.Pairs.PairWorker', $true)
$exchangeType = $assembly.GetType('TwinCells.Pairs.PairExchange', $true)
$drain = $nodeType.GetMethod('RunOneReceive', $instance)
$mailbox = $workerType.GetField('work', $instance)
$activeNode = $sessionType.GetField('<NetRef>k__BackingField', $static)
$waitGraph = $syncType.GetMethod('TryWaitGetRemoteLevelGraph', $static)
$applySeed = $syncType.GetMethod('TryWaitApplyRemoteLevelSeed', $static)
$roomFields = '_stagedLevelSeeds', '_remoteLevelSeedsByLevelId', '_remoteLevelGraphs', '_claimedLevelGraphs'
$coordinator = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
$descriptorType = $assembly.GetType('DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor', $true)
$protocol = $assembly.GetType('TwinCells.Identity.Product', $true).GetField('Protocol').GetRawConstantValue()
$sendCommit = $nodeType.GetMethod('SendRunLaunchCommit', $instance)
$difficultyHooks = $assembly.GetType('TwinCells.Difficulty.CoopDifficultyHooks', $true)
$difficulty = $difficultyHooks.GetField('Session', $static).GetValue($null)
$launchOptions = $difficulty.GetType().GetProperty('Options', $instance).GetValue($difficulty)
$beginRun = $difficulty.GetType().GetMethod('BeginRun', $instance)
$endRun = $difficulty.GetType().GetMethod('EndRun', $instance)
$hard = [Enum]::Parse($beginRun.GetParameters()[0].ParameterType, 'Hard')
$mushroom = $difficultyHooks.GetMethod('MushroomFactor', $static)
$clientRole = [Enum]::Parse($assembly.GetType('NetRole'), 'Client')
$noneRole = [Enum]::Parse($assembly.GetType('NetRole'), 'None')
$failures = [Collections.Generic.List[string]]::new()

# Share the framed readers, peers and mailbox double with the existing PAIR admission tests.
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile("$PSScriptRoot/Test-PairAdmission.ps1", [ref]$tokens, [ref]$errors)
foreach ($name in 'PeerTable', 'Add-Peer', 'Feed', 'Set-Playing', 'Set-Pair', 'Get-Worker') {
    $definition = $ast.Find({ param($item)
        $item -is [Management.Automation.Language.FunctionDefinitionAst] -and $item.Name -eq $name
    }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}

function Set-ActiveNode($node) {
    # These synthetic PCs share a process and each retains its own physical link.
    $activeNode.SetValue($null, $node)
}

function Drain-Receiver($node) {
    while ($drain.Invoke($node, @($false))) {}
}

function Deliver-PairRecords {
    $remaining = 128
    while ($controls.Count -gt 0) {
        if ($remaining-- -eq 0) { throw 'PAIR exchange did not settle' }
        $record = $controls.Dequeue()
        $target = if ($record.FromHost) { $client } else { $server }
        $physical = if (!$record.FromHost) { $peer }
        $worker = Get-Worker $(if ($record.FromHost) { $clientLink } else { $serverLink })
        Set-ActiveNode $target
        Feed $target @($record.Line) $physical
        Drain-Receiver $target
        Drain-Worker $worker
    }
}

function Drain-Worker($worker) {
    $queue = $mailbox.GetValue($worker)
    while ($queue.Count) { $null = $queue.Take().DynamicInvoke((Read-Property $worker 'Current')) }
}

function New-Exchange([bool]$fromHost, $node, $link) {
    $playerType = $assembly.GetType('TwinCells.Pairs.PlayerId', $true)
    $steamId = $playerType.GetMethod('Steam', $static)
    $local = $steamId.Invoke($null, @($(if ($fromHost) { [uint64](0x0110000100000000 + 39734273) } else { [uint64](0x0110000100000000 + 39734274) })))
    $remote = $steamId.Invoke($null, @($(if ($fromHost) { [uint64](0x0110000100000000 + 39734274) } else { [uint64](0x0110000100000000 + 39734273) })))
    $identity = [Activator]::CreateInstance($assembly.GetType('TwinCells.Pairs.PairIdentity', $true),
        $instance, $null, @($local, $remote), $null)
    [string]$saveDir = Join-Path $WorkDir "$adapter-$fromHost"
    $storeCtor = $assembly.GetType('TwinCells.Pairs.PairStore', $true).GetConstructors($instance)[0]
    $store = $storeCtor.Invoke(@($saveDir, $identity, 'room-authority-fixture'))
    $sessionCtor = $assembly.GetType('TwinCells.Pairs.PairSession', $true).GetConstructors($instance)[0]
    $session = $sessionCtor.Invoke(@($store, $fromHost))
    $proofType = $assembly.GetType('TwinCells.Pairs.PairProof', $true)
    $proofCtor = $proofType.GetConstructors($instance) | Where-Object { $_.GetParameters()[1].ParameterType -eq $playerType }
    $verify = [Management.Automation.LanguagePrimitives]::ConvertTo(({ param($claim)
        if (!$claim.Equals($remote)) { throw 'unexpected synthetic partner' }
        $identity
    }.GetNewClosure()), $proofCtor.GetParameters()[2].ParameterType)
    $proof = $proofCtor.Invoke(@($fromHost, $local, $verify))
    $ctor = $exchangeType.GetConstructors($instance)[0]
    $types = $ctor.GetParameters()
    $bind = [Management.Automation.LanguagePrimitives]::ConvertTo(({ param($players) $session }.GetNewClosure()), $types[2].ParameterType)
    $send = [Action[string]]({ param($line)
        $controls.Enqueue([pscustomobject]@{ FromHost = $fromHost; Line = $line })
    }.GetNewClosure())
    $notify = [Management.Automation.LanguagePrimitives]::ConvertTo({ param($view) }, $types[4].ParameterType)
    $capture = [Management.Automation.LanguagePrimitives]::ConvertTo({ param($request, $callback) throw 'unexpected hero capture' }, $types[5].ParameterType)
    $launch = [Action[string,bool]]({ param($world, $resume) $launches.Add($world) }.GetNewClosure())
    $exchange = $ctor.Invoke(@($fromHost, $proof, $bind, $send, $notify, $capture, $launch, $null))
    $options = $exchangeType.GetField('LaunchOptions', $instance)
    $options.SetValue($exchange, [Management.Automation.LanguagePrimitives]::ConvertTo(
        ({ $launchOptions }.GetNewClosure()), $options.FieldType))
    $worldChanged = $exchangeType.GetField('WorldChanged', $instance)
    if ($worldChanged) {
        $onWorldChanged = $nodeType.GetMethod('OnPairWorldChanged', $instance)
        $playing = $exchangeType.GetProperty('Playing', $instance)
        $worldChanged.SetValue($exchange, [Action]({
            if ($playing.GetValue($exchange)) { throw 'room cut ran after Playing was published' }
            $onWorldChanged.Invoke($node, @($link))
        }.GetNewClosure()))
    }
    $workerType.GetField('current', $instance).SetValue((Get-Worker $link), $exchange)
    return $exchange
}

function Publish-Room([string]$room, [double]$seed, [long]$seq, [string]$uid) {
    Set-ActiveNode $server
    $server.SendLevelSeed($room, $seed)
    $server.SendLevelGraph($room, ('{"LevelId":"' + $room + '","Seq":' + $seq + ',"PostGraphRandSeed":53,"Nodes":[{"Uid":"' + $uid + '"}]}'))
}

function Collect-HostWire {
    Wait-PeerWrites $peer
    if ($steam) {
        $sent = $bridge.Delivered
        $sent | Select-Object -Skip $wireOffset.Value | ForEach-Object { $_.Substring($_.IndexOf(' ') + 1) }
        $wireOffset.Value = $sent.Count
    } else {
        [string]$line = ''
        while ($peer.Stream.Lines.TryDequeue([ref]$line)) { $line }
    }
}

function Deliver-HostWire([string[]]$lines) {
    if ($lines.Count -eq 0) { return }
    Set-ActiveNode $client
    Feed $client $lines
    Drain-Receiver $client
}

function Check-MobSyncOff([int]$run) {
    Set-ActiveNode $server
    $nodeType.GetMethod('SendDifficultyMobSync', $instance).Invoke($server, @($false))
    $sent = @(Collect-HostWire)
    Assert-Value ($sent.Count -eq 1 -and $sent[0] -ceq 'ENEMYSYNC|0') "run $run did not announce the override"
    $hostFactor = $mushroom.Invoke($null, $null)
    Deliver-HostWire $sent
    Assert-Value (!(Read-Property $client 'RemoteDifficultyMobSync')) "run $run did not apply the override to the client"
    $clientFactor = $mushroom.Invoke($null, $null)
    Assert-Value ($hostFactor -eq 1 -and $clientFactor -eq 1) "run $run produced unequal mushroom scaling"
    Write-Host "PASS $label Hard run=$run ENEMYSYNC updates=$($sent.Count) hostMushroom=$hostFactor clientMushroom=$clientFactor"
}

function Read-Graph([string]$room) {
    Set-ActiveNode $client
    $argsForGraph = @($room, 0, $null)
    if ($waitGraph.Invoke($null, $argsForGraph)) { return $argsForGraph[2] }
}

function Load-Room([string]$room) {
    Set-ActiveNode $client
    $rngProbe::Seed = [double]::NaN
    $found = $applySeed.Invoke($null, @($room, $rng, 0))
    $graph = Read-Graph $room
    if ($found -or $null -ne $graph) {
        [pscustomobject]@{ Seed = $rngProbe::Seed; Graph = $graph.Nodes[0].Uid }
    }
}

function Publish-Commit([int]$sequence) {
    $descriptor = [Activator]::CreateInstance($descriptorType, @(
        $launchSession, [long]$sequence, $sequence, $protocol, (10 + $sequence), 'dc.LaunchMode+NewGame',
        'PrisonStart', $null, 0, 0, $false, [ulong]0, 0, 0, 0, 0, '', '', [ulong]0, 'PrisonStart', 2, 0
    ))
    Set-ActiveNode $server
    $sendCommit.Invoke($server, @($descriptor, $false))
}

Write-Host "VERIFIED DLL=$((Get-FileHash -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Hash)"
foreach ($steam in $false, $true) {
    $adapter = if ($steam) { 'simulated-Steam' } else { 'TCP-memory' }
    foreach ($paired in $true, $false) {
        $state = if ($paired) { 'PAIR' } else { 'PAIR-off' }
        $label = "$adapter $state"
        $hostExchange = $clientExchange = $null
        try {
            $syncType.GetMethod('ResetTransientNetworkState', $static).Invoke($null, $null)
            $coordinator.GetMethod('OnRoleChanged', $static).Invoke($null, @($noneRole, $clientRole))
            $server = New-TestServer
            $nodeType.GetField('_nextHostLevelSeedSequence', $instance).SetValue($server, [long]100)
            $peer = Add-Peer $server 101
            if (!$steam) { $peer.Stream.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new() }
            $bridge = $nodeType.GetField('_steamBridge', $instance).GetValue($server)
            $offset = 0
            $wireOffset = [ref]$offset
            $client = New-Client $steam
            if ($steam) {
                foreach ($node in $server, $client) {
                    $nodeType.GetField('_cts', $instance).SetValue($node, [Threading.CancellationTokenSource]::new())
                }
            }
            $welcome = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
            Feed $client @($welcome)
            $null = $drain.Invoke($client, @($true))
            Receive-Wire $client $steam 'RESTART|baseline|5|100|650'

            if ($paired) {
                $controls = [Collections.Generic.Queue[object]]::new()
                $launches = [Collections.Generic.List[string]]::new()
                $serverLink = Set-Pair $server $peer $false
                $clientLink = Set-Pair $client $null $false
                $hostExchange = New-Exchange $true $server $serverLink
                $clientExchange = New-Exchange $false $client $clientLink
                $exchangeType.GetMethod('Start', $instance).Invoke($hostExchange, $null)
                $exchangeType.GetMethod('Start', $instance).Invoke($clientExchange, $null)
                Deliver-PairRecords
                $play = $exchangeType.GetMethod('Play', $instance)
                $play.Invoke($hostExchange, @($false))
                Deliver-PairRecords
                Assert-Value ($launches.Count -eq 1) 'first real PLAY/ACK'
                Assert-Value ($beginRun.Invoke($difficulty, @($hard, 0, 'room-authority'))) 'could not start first Hard run'
                Check-MobSyncOff 1
            } else {
                $launchSession = [guid]::NewGuid()
                Publish-Commit 1
                Deliver-HostWire @(Collect-HostWire)
                Assert-Value ($coordinator.GetMethod('GetCurrentRemoteDescriptor', $static).Invoke($null, $null).Sequence -eq 1) 'first real RUNCOMMIT'
            }

            Publish-Room 'Ossuary' 23 700 'buffered-first-run'
            Publish-Room 'Ramparts' 29 701 'claimed-first-run'
            $server.SendLevelSeed('StagedRoom', 27.0)
            Deliver-HostWire @(Collect-HostWire)
            Assert-Value ((Read-Graph 'Ossuary').GenerationSeed.Seed -eq 23 -and (Load-Room 'Ramparts').Seed -eq 29) 'first run prefetch and claim'
            foreach ($field in $roomFields) {
                Assert-Value ($syncType.GetField($field, $static).GetValue($null).Count -gt 0) "first run did not fill $field"
            }
            if ($paired) {
                $nodeType.GetMethod('PairAtTitle', $instance).Invoke($client, $null)
                $null = $endRun.Invoke($difficulty, @('pair-title'))
                Drain-Worker (Get-Worker $clientLink)
                Assert-Value (!(Read-Property $client 'PairWorldOpen')) 'title must close client'
            }
            Publish-Room 'PrisonStart' 17 702 'first-run'
            $oldWire = @(Collect-HostWire)
            Assert-Value ($oldWire.Count -eq 2) 'host did not publish the two old records'
            if ($paired) {
                Deliver-HostWire $oldWire
                Assert-Value ($null -eq (Load-Room 'PrisonStart')) 'title did not discard first-run authority'
                Set-ActiveNode $server
                $nodeType.GetMethod('PairAtTitle', $instance).Invoke($server, $null)
                Drain-Worker (Get-Worker $serverLink)
                Deliver-PairRecords
                $play.Invoke($hostExchange, @($false))
                Deliver-PairRecords
                Assert-Value ($launches.Count -eq 2 -and $launches[0] -cne $launches[1] -and
                    (Read-Property $server 'PairWorldOpen') -and (Read-Property $client 'PairWorldOpen')) 'second distinct real new-game PLAY'
                Assert-Value ($beginRun.Invoke($difficulty, @($hard, 0, 'room-authority'))) 'could not start second Hard run'
                Check-MobSyncOff 2
                $null = $endRun.Invoke($difficulty, @('pair-title'))
            } else {
                # With PAIR off, model a missed first-run publication on the same connection.
                Publish-Commit 2
                $secondCommit = @(Collect-HostWire)
                Deliver-HostWire $secondCommit
                Assert-Value ($coordinator.GetMethod('GetCurrentRemoteDescriptor', $static).Invoke($null, $null).Sequence -eq 2) 'second real RUNCOMMIT'
            }

            $entries = ($roomFields | ForEach-Object { $syncType.GetField($_, $static).GetValue($null).Count }) -join ','
            $prefetched = Load-Room 'Ossuary'
            if ($prefetched -or $entries -ne '0,0,0,0') { $failures.Add("$label retained client room authority") }
            Write-Host "VERIFIED $label before request caches staged,seed,graph,claim=$entries prefetchedSeed=$($prefetched.Seed) prefetchedGraph=$($prefetched.Graph)"
            Set-ActiveNode $server
            Feed $server @('LSEEDREQ|PrisonStart', 'LGRAPHREQ|PrisonStart') $peer
            $replies = @(Collect-HostWire)
            Deliver-HostWire $replies
            $retried = Load-Room 'PrisonStart'
            if ($retried -or $replies.Count) { $failures.Add("$label replayed first-run PrisonStart") }
            Write-Host "VERIFIED $label before host publishes replies=$($replies.Count) seed=$($retried.Seed) graph=$($retried.Graph)"

            Set-ActiveNode $client
            Feed $client @('LSEED|BelowFloor|100|99', 'LGRAPH|{"LevelId":"BelowFloor","Seq":650,"Nodes":[{"Uid":"stale"}]}')
            Assert-Value (($syncType.GetField('_restartSeedFloor', $static).GetValue($null) -eq 100) -and
                ($syncType.GetField('_restartGraphFloor', $static).GetValue($null) -eq 650) -and
                ((Read-Property ($restartField.GetValue($client)) 'Generation') -eq 5) -and
                ($null -eq (Load-Room 'BelowFloor'))) 'restart floors or generation changed'
            Publish-Room 'PrisonStart' 31 703 'second-run'
            Deliver-HostWire @(Collect-HostWire)
            $fresh = Load-Room 'PrisonStart'
            Assert-Value ($fresh.Seed -eq 31 -and $fresh.Graph -ceq 'second-run') 'fresh authority failed to load'
            Write-Host "VERIFIED $label fresh seed=$($fresh.Seed) graph=$($fresh.Graph) PT3R generation=5 seedFloor=100 graphFloor=650"

            if (!$paired) {
                Publish-Commit 3
                Publish-Room 'PrisonStart' 47 704 'third-run'
                $burst = @(Collect-HostWire)
                Assert-Value ($burst.Count -eq 3 -and $burst[0].StartsWith('RUNCOMMIT|')) 'expected commit followed by a fresh pair'
                Set-ActiveNode $client
                Feed $client $burst
                Assert-Value ((Read-Graph 'PrisonStart').GenerationSeed.Seed -eq 47) 'fresh pair did not take the authority fast path'
                Drain-Receiver $client
                Deliver-HostWire ($secondCommit + $burst[0])
                $fresh = Load-Room 'PrisonStart'
                Assert-Value ($fresh.Seed -eq 47 -and $fresh.Graph -ceq 'third-run') 'FIFO apply, stale commit or duplicate commit erased the fresh pair'
                Write-Host "VERIFIED $label commit and fresh room in one read, stale and duplicate commits preserved seed=47 graph=third-run"
            }
        } catch {
            $failures.Add("$label $($_.Exception.Message)")
        } finally {
            if ($hostExchange) { $hostExchange.Dispose() }
            if ($clientExchange) { $clientExchange.Dispose() }
            $mode.GetMethod('Leave', $static).Invoke($null, $null)
            $current.SetValue($null, $null)
        }
    }
}
foreach ($failure in $failures) { Write-Host "FAIL $failure" }
exit [int]($failures.Count -gt 0)
