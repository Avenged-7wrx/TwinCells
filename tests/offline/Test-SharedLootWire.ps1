[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
$run=$assembly.GetType('TwinCells.Modes.SharedLoot.SharedLootRun',$true)
$workerType=$assembly.GetType('TwinCells.Pairs.PairWorker',$true)
$exchangeType=$assembly.GetType('TwinCells.Pairs.PairExchange',$true)
$mode=$assembly.GetType('TwinCells.Pairs.PairMode',$true)
$pairType=$assembly.GetType('TwinCells.Pairs.PairSession',$true)
$lootLink=$nodeType.GetProperty('LootLink',$instance)
$drain=$nodeType.GetMethod('RunOneReceive',$instance)
$flags=[Reflection.BindingFlags]'Public,NonPublic,Instance'
$probeAsm=& "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/SharedLootProbe.cs" -References "$RefDir/0Harmony.dll"
$probe=$probeAsm.GetType('SharedLootProbe',$true)
$helper=[Reflection.Assembly]::LoadFrom("$RefDir/HaxeProxy.dll").GetType('HaxeProxy.Runtime.Internals.HaxeProxyHelper',$true)
$probe::Install($helper,$run)
$probe::InstallLanguage($assembly.GetType('TwinCells.UI.GameLanguage',$true))

function Need([bool]$result,[string]$description) { if (!$result) { throw $description } }
function Blank([type]$t) { [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($t) }
function Put($object,[string]$field,$value) { $object.GetType().GetField($field,$flags).SetValue($object,$value) }
function Pair($node,$peer,[bool]$admitted,[bool]$shared) {
    $lt=$nodeType.GetNestedType('PairLink',$instance)
    $link=[Activator]::CreateInstance($lt,$instance,$null,@($peer),$null)
    $worker=Blank $workerType
    $exchange=Blank $exchangeType
    Put $exchange 'worldAdmitted' $admitted
    Put $exchange 'playing' $true
    Put $exchange '<PlaysSharedLoot>k__BackingField' $shared
    Put $worker 'current' $exchange
    Put $link 'Worker' $worker
    Put $node '_pairLink' $link
    return $link
}
function Framed($node,$peer,$stream,[int]$seat) {
    $current.SetValue($null,$node)
    $task=$tcpReader.Invoke($node,@($stream,$seat,$peer,[Threading.CancellationToken]::None))
    $task.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult() | Out-Null
}
function MemoryLine($node,[string]$line) {
    $stream=[IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($line+[char]10))
    try { Framed $node $null $stream 1 } finally { $stream.Dispose() }
}
function Drain($node) {
    $drained=[Collections.Generic.List[string]]::new()
    Need ($null -eq $drain.Invoke($node,@($true))) 'world lines entered the control lane'
    while ($null -ne ($line=$drain.Invoke($node,@($false)))) { $drained.Add($line) }
    return $drained.ToArray()
}
$client=New-Client $false
$coop='00000000000000000000000000000001'
$scope='00000000000000000000000000000002:'+ $coop +'.0.00000000000000000000000000000002.1.1.42'
$lines=@("LOOT_READY|$scope","LOOT_OPEN|$scope|1",'INTERDOOR|1|10|20|open|0|PrisonStart',"LOOT_SPAWN|${scope}:1|2|4|5|12|0|1|-|-","LOOT_END|$scope")
MemoryLine $client $lines[0]
Need (@(Drain $client).Count -eq 0) 'manual LOOT reached the inbox'
$null=$mode.GetMethod('Request',$static).Invoke($null,$null)
$null=Pair $client $null $false $true
MemoryLine $client $lines[0]
Need (@(Drain $client).Count -eq 0) 'pre-admission LOOT reached the inbox'
$null=Pair $client $null $true $false
MemoryLine $client $lines[0]
Need (@(Drain $client).Count -eq 0) 'Ordinary PAIR accepted LOOT'
$null=Pair $client $null $true $true
MemoryLine $client $lines[0]
$field=$nodeType.GetField('_pairAdmissionGeneration',$instance)
$field.SetValue($client,[long]($field.GetValue($client)+1))
$null=Drain $client
Need ($probe::Applied.Count -eq 0) 'stale physical generation delivered LOOT'
Write-Output 'PASS manual, pre-admission, Ordinary and stale physical cut: 0 applied'

$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$writer=[Net.Sockets.TcpClient]::new()
try {
    $listener.Start()
    $writer.Connect([Net.IPAddress]::Loopback,$listener.LocalEndpoint.Port)
    $reader=$listener.AcceptTcpClient()
    $outbound=$writer.GetStream()
    $inbound=$reader.GetStream()
    $bytes=[Text.Encoding]::UTF8.GetBytes(($lines -join [char]10)+[char]10)
    $outbound.Write($bytes);$writer.Client.Shutdown([Net.Sockets.SocketShutdown]::Send)
    Framed $client $null $inbound 1
    Need ($probe::Applied.Count -eq 0) 'transport applied loot'
    $delivered=@(Drain $client)
    Need (($delivered -join [char]10) -ceq ($lines -join [char]10)) "world/loot client FIFO: $($delivered -join ', ')"
    $echo=[Text.Encoding]::UTF8.GetBytes(($delivered -join [char]10)+[char]10)
    $inbound.Write($echo);$reader.Client.Shutdown([Net.Sockets.SocketShutdown]::Send)
    $server=New-TestServer
    Put $server '_useSteamTransport' $false
    $tcpPeerType=$nodeType.GetNestedType('ClientConnection',$instance)
    $peer=Blank $tcpPeerType
    Put $peer '<AssignedId>k__BackingField' 2
    Initialize-TestTcpReceive $peer
    $null=$peer.TryCompleteHandshake()
    $nodeType.GetField('_clients',$instance).GetValue($server).Add(2,$peer)
    $null=Pair $server $peer $true $true
    Framed $server $peer $outbound 2
    Need ($probe::Applied.Count -eq 4) 'echo transport applied loot'
    $returned=@(Drain $server)
    Need (($returned -join [char]10) -ceq ($lines -join [char]10)) "world/loot host FIFO: $($returned -join ', ')"
    $order=@(foreach($seat in 1,2){foreach($line in $lines){if($line.StartsWith('LOOT_')){"$seat $line"}}})
    Need (($probe::Applied -join [char]10) -ceq ($order -join [char]10)) 'main-thread seat/order'
    Write-Output 'PASS real loopback TCP echo: 5 ordered lines in both directions, 8 mode callbacks on drain thread, connection seats 1 and 2'
} finally { if ($reader){$reader.Dispose()};$writer.Dispose();$listener.Stop() }

$current.SetValue($null,$client)
$pair=Blank $pairType
Put $pair gate ([object]::new())
Put $pair coop $coop
$mode.GetField('current',$static).SetValue($null,$pair)
$moduleRun=$assembly.GetType('TwinCells.Platform.ModuleHost',$true).GetField('s_run',$static)
$switchTable=$assembly.GetType('TwinCells.Platform.SwitchTable',$true)
$read=$switchTable.GetMethods($static)|Where-Object {$_.Name -eq 'Read' -and $_.GetParameters().Length -eq 1}
# M2 BETA1 B4: Shared Loot is a player beta. The player table is this process's own environment without COOP_PROBE and
# TC_QA_SHARED_LOOT (the acceptance also runs this suite with both unset and in the 1.0.2 launcher's environment); the
# kill-switch table adds TC_SHARED_LOOT_DISABLE=1.
function Switches([hashtable]$over) {
    $source=[Func[string,string]]({param($n) if($over.ContainsKey($n)){$over[$n]}else{[Environment]::GetEnvironmentVariable($n)}}.GetNewClosure())
    return $read.Invoke($null,@($source))
}
function Use-Switches($switches) {
    if ($null -eq $switches) { $moduleRun.SetValue($null,$null); return }
    $state=Blank $moduleRun.FieldType
    Put $state Switches $switches
    $moduleRun.SetValue($null,$state)
}
$player=Switches @{COOP_PROBE=$null;TC_QA_SHARED_LOOT=$null}
$killed=Switches @{COOP_PROBE=$null;TC_QA_SHARED_LOOT=$null;TC_SHARED_LOOT_DISABLE='1'}
Need ((Read-Property $player 'SharedLootLobby') -and !(Read-Property $player 'Probe')) 'the player table does not offer Shared Loot without COOP_PROBE'
Need (!(Read-Property $killed 'SharedLootLobby') -and (Read-Property $killed 'SharedLootOffBy') -ceq 'TC_SHARED_LOOT_DISABLE') 'the kill switch left Shared Loot on'
$begin=$run.GetMethod('Begin',$static)
$frame=$run.GetMethod('Frame',$static)
$end=$assembly.GetType('TwinCells.Difficulty.CoopDifficultyHooks',$true).GetMethod('EndRun',$static)
$null=$begin.Invoke($null,@($client))
Need ($probe::Count -eq 0 -and $probe::Adds -eq 0) 'mode entered without a switch table'
Use-Switches $killed
$null=$begin.Invoke($null,@($client))
Need ($probe::Count -eq 0 -and $probe::Adds -eq 0) 'mode entered with TC_SHARED_LOOT_DISABLE=1'
Use-Switches $player
# A shipped run has a ModEntry instance. The claim microbenchmark alone cannot prove this default.
$entry=$assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
$singleton=$entry.GetProperty('Instance',$static)
$savedEntry=$singleton.GetValue($null)
try {
    $singleton.SetValue($null,(Blank $entry))
    foreach($qa in $false,$true) {
        if ($qa) { Use-Switches (Switches @{COOP_PROBE='1'}) }
        $sample=[Activator]::CreateInstance($run,$instance,$null,@($client,$coop),$null)
        $channel=$run.GetField('channel',$flags).GetValue($sample)
        Need ($channel.GetType().GetField('TracePickups',$flags).GetValue($channel) -eq $qa) "pickup trace with ModEntry and probe=$qa"
    }
    Write-Output 'PASS pickup trace with ModEntry off for players, on for QA'
} finally {
    $singleton.SetValue($null,$savedEntry)
    Use-Switches $player
}
$null=Pair $client $null $true $false
$null=$begin.Invoke($null,@($client))
Need ($probe::Count -eq 0 -and $probe::Adds -eq 0) 'ordinary entered with the player beta'
$null=Pair $client $null $true $true
$reasons=@('title','pair-title','stop-network','start-network','start-host','world-exit','continue-consent','pair-launch-consent-mismatch','cancelled-launch','pair-launch-aborted')
foreach($reason in $reasons) {
    $before=$probe::Adds
    $null=$begin.Invoke($null,@($client))
    $null=$begin.Invoke($null,@($client))
    Need ($probe::Count -eq 33 -and $probe::Adds -eq $before+33) "installation $reason"
    $null=$end.Invoke($null,@($reason))
    Need ($probe::Count -eq 33) "mutated native subscriptions inside $reason"
    $null=$frame.Invoke($null,$null)
    $null=$frame.Invoke($null,$null)
    Need ($probe::Count -eq 0 -and $probe::Removes -eq $probe::Adds) "teardown $reason"
    Write-Output "PASS hooks endpoint=$reason install=33 remove=33 final=0"
}
$moduleRun.SetValue($null,$null)
$null=$begin.Invoke($null,@($client))
Need ($probe::Adds -eq 330 -and $probe::Count -eq 0) 'Ordinary after a player run installed a hook'
Write-Output 'PASS native proxy registrations intercepted offline: player beta without COOP_PROBE=330/330 across 10 endpoints; no switch table, TC_SHARED_LOOT_DISABLE=1 and Ordinary before/after=0'
Use-Switches $player
foreach($failAt in 1,4,17,33) {
    $client=New-Client $false
    $link=Pair $client $null $true $true
    $probe::FailAt=$failAt
    $null=$begin.Invoke($null,@($client))
    $probe::FailAt=0
    Need ($probe::Count -eq $failAt-1 -and $link.GetType().GetField("LootOff",$instance).GetValue($link) -and !$run.GetProperty('Gate',$static).GetValue($null)) "partial install $failAt"
    if($failAt -eq 17) {
        $null=$end.Invoke($null,@('title'))
        $null=$end.Invoke($null,@('title'))
        Need ($probe::Count -eq 16) 'nested unsubscribe'
    }
    $null=$frame.Invoke($null,$null)
    Need (!$probe::Count -and !$run.GetField('current',$static).GetValue($null)) "partial rollback $failAt"
    for($i=1;$i -lt 60;$i++) { $null=$frame.Invoke($null,$null) }
    Need ($probe::Removes -eq $probe::Adds) 'partial install leak'
}
Write-Output 'PASS reverse removal on first safe frame and at 60 after failures at native hooks 1/4, choice hooks 17/33, duplicate End and OFF'
$gameProxy=[Reflection.Assembly]::LoadFrom("$RefDir/GameProxy.dll")
$tested=$probe::FactoryMatrix($assembly,$gameProxy)
Write-Output "PASS production Loot.create suppression matrix $tested/96: 12 native arms x shared client, host, off, personal, replay, unpaired, closed, missing host record"

# Verify the built equipment policy against the pinned members, independently of generated player saves.
$null=[Reflection.Assembly]::LoadFrom("$RefDir/Mono.Cecil.dll")
$meta=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($assembly.Location)
try {
    # Check actual call sites on the built assembly as well as running EndRun
    # with each reason. No network startup or native UI is invoked here.
    $lobby=$meta.MainModule.GetType('DeadCellsMultiplayerMod.LobbySession')
    $hooksType='TwinCells.Difficulty.CoopDifficultyHooks'
    foreach ($row in @(
        @('MainMenuHook','title',1),
        @('StartNetwork','start-network',2), @('StartHostServerOnly','start-host',1),
        @('OnMainLaunchGame','continue-consent',1),
        @('ReturnPairToLobby','pair-title',1), @('PairReturnToTitle','pair-title',1),
        @('ReceiveRunLaunchCancelPayload','cancelled-launch',1), @('CancelHostStructuredLaunch','cancelled-launch',1),
        @('AbortPairLaunch','aborted-launch',1), @('LeavePairSelection','leave-pair',1)
    )) {
        $site=($lobby.Methods | Where-Object Name -eq $row[0]).Body.Instructions
        $calls=@($site | Where-Object {$_.OpCode.Name -eq 'call' -and $_.Operand.Name -eq 'EndRun' -and
            $_.Operand.DeclaringType.FullName -eq $hooksType -and $_.Previous.Operand -ceq $row[1]})
        Need ($calls.Count -eq $row[2]) "missing built lifecycle exit $($row[0])"
    }
    foreach ($row in @(
        @('StopNetworkFromMenu','EndNetworkSession'), @('HandleWorldExit','EndNetworkSession'),
        @('ReceiveRunLaunchCommitPayload','ReturnPairToLobby'), @('TryLaunchContinue','AbortPairLaunch'),
        @('TryLaunchNewGame','AbortPairLaunch'), @('OnMainLaunchGame','AbortPairLaunch'),
        @('BuildHostRunLaunchDescriptor','BeginHostRun')
    )) {
        $site=($lobby.Methods | Where-Object Name -eq $row[0]).Body.Instructions
        Need ($row[1] -cin @($site | ForEach-Object {$_.Operand.Name})) "missing launch edge $($row[0])"
    }
    $teardown=($lobby.Methods | Where-Object Name -eq EndNetworkSession).Body.Instructions
    Need ('world-exit' -cin $teardown.Operand -and 'stop-network' -cin $teardown.Operand -and
        @($teardown | Where-Object {$_.Operand.Name -eq 'EndRun' -and $_.Operand.DeclaringType.FullName -eq $hooksType}).Count -eq 1) 'network teardown did not end both routes'
    $launch=@(($lobby.Methods | Where-Object Name -eq ContinueHostRun).Body.Instructions |
        Where-Object {$_.Operand.Name -in 'BeginHostRun','TryLaunchContinue'} | ForEach-Object {$_.Operand.Name})
    Need (($launch -join ',') -ceq 'BeginHostRun,TryLaunchContinue') 'host Continue installed after loader'
    Write-Output 'PASS built IL 12 end calls including shared network teardown, PAIR rejection, abort paths, host New and Continue before loader'
    $native=$meta.MainModule.GetType('TwinCells.Modes.SharedLoot.NativeLoot')
    $equipment=$meta.MainModule.GetType('TwinCells.Modes.SharedLoot.LootEquipment')
    $kind=($native.Methods | Where-Object Name -eq Kind).Body.Instructions
    $actors=@($kind | Where-Object {$_.OpCode.Name -eq 'isinst'} | ForEach-Object {$_.Operand.FullName})
    $expected=@('dc.en.inter.ItemDrop','dc.en.loot.GoldOre','dc.en.loot.Gem','dc.en.loot.GenericCell')
    Need (($actors -join ' ') -ceq ($expected -join ' ')) 'unexpected actor classification'
    $eligible=($equipment.Methods | Where-Object Name -eq Eligible).Body.Instructions
    $kinds=@($eligible | Where-Object {$_.OpCode.Name -eq 'isinst'} | ForEach-Object {$_.Operand.Name})
    Need (($kinds -join ' ') -ceq 'Weapon Active Talisman') 'unexpected world equipment families'
    Need ('StartItem' -cin @($eligible | Where-Object {$_.OpCode.Name -eq 'ldstr'} | ForEach-Object Operand)) 'starter filter'
    Need ('get_overridedMoneyValue' -cin @($eligible | ForEach-Object {$_.Operand.Name})) 'price filter'
    $stock=($native.Methods | Where-Object Name -eq Stock).Body.Instructions
    $reads=@($stock | Where-Object {$_.Operand -is [Mono.Cecil.MethodReference]} | ForEach-Object {$_.Operand.DeclaringType.FullName+'::'+$_.Operand.Name})
    foreach ($member in 'dc.en.inter.ItemDrop::get_inArmory','dc.en.inter.ShopBooth::get_item','dc.en.inter.UpgradeShrine::get_item','dc.tool.Inventory::get_items') {
        Need ($member -cin $reads) "missing stock exclusion $member"
    }
    Write-Output 'PASS shipped actor and item classifier: four actor kinds, three equipment kinds, starter/price and four native stock checks'
    # Only the run constructor (pickup trace) and the two audit actions may call QaProbe. No mode type
    # names COOP_PROBE or TC_QA_SHARED_LOOT or reads the environment. The mode's one gate is
    # LobbySession.SharedLootOptionsEnabled, the only reader of SwitchSnapshot.SharedLootLobby in the whole DLL.
    $edges=[Collections.Generic.List[string]]::new()
    foreach ($type in $meta.MainModule.GetTypes()) {
        foreach ($method in $type.Methods) {
            if (!$method.HasBody) { continue }
            foreach ($op in $method.Body.Instructions) {
                if ($op.Operand -is [Mono.Cecil.MethodReference]) { $edges.Add($type.FullName+'::'+$method.Name+' -> '+$op.Operand.DeclaringType.FullName+'::'+$op.Operand.Name) }
                elseif ($op.OpCode.Name -eq 'ldstr' -and [string]$op.Operand -cin 'COOP_PROBE','TC_QA_SHARED_LOOT') { $edges.Add($type.FullName+'::'+$method.Name+' -> ldstr '+$op.Operand) }
            }
        }
    }
    $modeEdges=@($edges | Where-Object { $_ -clike 'TwinCells.Modes.SharedLoot.*' })
    Need (@($modeEdges -clike 'TwinCells.Modes.SharedLoot.SharedLootRun::Begin -> *').Count -gt 0) "read the mode's IL ($($modeEdges.Count) edges)"
    $probeReads=@($modeEdges | Where-Object { $_ -clike '* -> TwinCells.Platform.SwitchSnapshot::get_Probe' })
    Need (($probeReads -join '|') -ceq 'TwinCells.Modes.SharedLoot.SharedLootRun::get_QaProbe -> TwinCells.Platform.SwitchSnapshot::get_Probe') "mode reads of COOP_PROBE: $($probeReads -join ', ')"
    $qaCallers=@($edges | Where-Object { $_ -clike '* -> TwinCells.Modes.SharedLoot.SharedLootRun::get_QaProbe' } | ForEach-Object { $_.Split(' ')[0] } | Sort-Object -Unique)
    Need (($qaCallers -join '|') -ceq 'TwinCells.Modes.SharedLoot.SharedLootRun::.ctor|TwinCells.Modes.SharedLoot.SharedLootRun::ProbeRun|TwinCells.Modes.SharedLoot.SharedLootRun::ReplayLateReady') "QA gate callers: $($qaCallers -join ', ')"
    $named=@($modeEdges | Where-Object { $_ -clike '* -> ldstr *' -or $_ -clike '* -> System.Environment::GetEnvironmentVariable' -or $_ -clike '* -> TwinCells.Platform.SwitchTable::*' })
    Need ($named.Count -eq 0) "mode reads a switch itself: $($named -join ', ')"
    $gateReads=@($edges | Where-Object { $_ -clike '* -> TwinCells.Platform.SwitchSnapshot::get_SharedLootLobby' } | ForEach-Object { $_.Split(' ')[0] } | Sort-Object -Unique)
    Need (($gateReads -join '|') -ceq 'DeadCellsMultiplayerMod.LobbySession::get_SharedLootOptionsEnabled') "Shared Loot gate readers: $($gateReads -join ', ')"
    $gate=@($edges | Where-Object { $_ -clike 'DeadCellsMultiplayerMod.LobbySession::get_SharedLootOptionsEnabled -> *' })
    Need (!($gate -clike '* -> TwinCells.Platform.SwitchSnapshot::get_Probe')) 'the Shared Loot gate reads COOP_PROBE'
    Write-Output "PASS COOP_PROBE independence (IL of $($modeEdges.Count) mode call edges): only pickup trace and audit actions use QaProbe; one gate LobbySession.SharedLootOptionsEnabled"
} finally { $meta.Dispose() }

# Deliver a genuine overflow record to the running receiver, then carry another world
# event and a reverse-direction byte over that same socket before either side shuts down.
$client=New-Client $false
$liveLink=Pair $client $null $true $true
Use-Switches $player
$null=$begin.Invoke($null,@($client))
Need ($probe::Count -eq 33) 'overflow test did not start an admitted player run'
$probe::UseModeReceiver=$true
$off=$probe::OverflowRecord($assembly,$coop)
$probe::DropNotices($assembly)
$english=$probe::Notices($assembly,$false)
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$sender=[Net.Sockets.TcpClient]::new()
$cancel=[Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(15))
try {
    $listener.Start()
    $sender.Connect([Net.IPAddress]::Loopback,$listener.LocalEndpoint.Port)
    $recipient=$listener.AcceptTcpClient()
    $sendStream=$sender.GetStream()
    $readStream=$recipient.GetStream()
    $readTask=$tcpReader.Invoke($client,@($readStream,1,$null,$cancel.Token))
    $inbox=$nodeType.GetProperty('ClientReceive',$instance).GetValue($client)
    foreach($line in $off,'INTERDOOR|1|10|20|open|0|PrisonStart') {
        $sendStream.Write([Text.Encoding]::UTF8.GetBytes($line+[char]10))
        while (!(Read-Property $inbox 'Count') -and !$cancel.IsCancellationRequested) { [Threading.Thread]::Sleep(2) }
        Need ($drain.Invoke($client,@($false)) -ceq $line) "fault or post-fault world record missing $line"
        if ($line -ceq $off) {
            $active=$run.GetField('current',$static).GetValue($null)
            $channel=$run.GetField('channel',$instance).GetValue($active)
            Need (Read-Property $channel 'Faulted') 'live receiver ignored remote OFF'
            $null=$frame.Invoke($null,$null)
            Need ($probe::Count -eq 0 -and [object]::ReferenceEquals($liveLink,$lootLink.GetValue($client))) 'OFF closed the link or retained hooks'
            # M2 BETA1 B4: the received OFF shows the LOOT_OFF notice once; closing the faulted link again adds none.
            Need ($probe::Notices($assembly,$false) -eq $english+1) 'the received OFF did not show one notice'
            Need ($probe::Notices($assembly,$false,'UnsavedNotice') -eq 1) 'the received OFF did not say that progress is no longer saved'
            $null=$run.GetMethod('CloseFaultedLink',$instance).Invoke($active,$null)
            Need ($probe::Notices($assembly,$false) -eq $english+1 -and $probe::Notices($assembly,$false,'UnsavedNotice') -eq 1) 'a second close of the faulted link showed another notice'
        }
    }
    $readStream.WriteByte(42)
    $sendStream.ReadTimeout=2000
    Need ($sendStream.ReadByte() -eq 42 -and !$readTask.IsCompleted) 'faulted link did not remain bidirectional'
    $sender.Client.Shutdown([Net.Sockets.SocketShutdown]::Send)
    $readTask.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    Write-Output 'PASS delta 257 faulted shipped host; actual client handled one OFF on core drain, removed all 33 hooks, showed one notice, then carried a world event and reverse byte on the same live TCP connection'
} finally {
    $cancel.Cancel();$cancel.Dispose()
    if ($recipient){$recipient.Dispose()}
    $sender.Dispose();$listener.Stop()
    $null=$end.Invoke($null,@('title'));$null=$frame.Invoke($null,$null)
    $probe::UseModeReceiver=$false
}
# M2 BETA1 B4: a local fault of a new run, in Russian: one notice in the game's language, once per run.
$client=New-Client $false
$null=Pair $client $null $true $true
$probe::Russian=$true
try {
    $null=$begin.Invoke($null,@($client))
    Need ($probe::Count -eq 33) 'the Russian run did not start'
    $active=$run.GetField('current',$static).GetValue($null)
    $channel=$run.GetField('channel',$instance).GetValue($active)
    $russian=$probe::Notices($assembly,$true)
    $fault=$channel.GetType().GetMethod('Fault',$instance)
    # notify=false: the fixture node has no transport for the OFF record; the notice comes from the fault itself.
    $null=$fault.Invoke($channel,@('fixture',$false))
    $null=$fault.Invoke($channel,@('fixture-again',$false))
    $null=$run.GetMethod('CloseFaultedLink',$instance).Invoke($active,$null)
    Need ((Read-Property $channel 'Faulted') -and $probe::Notices($assembly,$true) -eq $russian+1 -and $probe::Notices($assembly,$false) -eq $english+1) 'the local fault did not show one Russian notice'
    Need ($probe::Notices($assembly,$true,'UnsavedNotice') -eq 1) 'the local fault did not say in Russian that progress is no longer saved'
    Write-Output 'PASS LOOT_OFF notice: one per run on each fault path (received OFF in English, local fault in Russian), repeated closes silent'
} finally {
    $probe::Russian=$false
    $null=$end.Invoke($null,@('title'));$null=$frame.Invoke($null,$null);$null=$frame.Invoke($null,$null)
}

# Seed the same published CSF state on two physical nodes; exercise the actual adapter
# that reads the PT3R baseline and CSF under its lock, independently of native objects.
$csf=$assembly.GetType('CoopSyncFixes',$true)
$worldSource=$assembly.GetType('TwinCells.Modes.SharedLoot.PairLootWorld',$true)
$states=$csf.GetField('WireStates',$static).GetValue($null)
$ticketType=$csf.GetNestedType('WireTicket',$instance)
$authority=Blank ($csf.GetNestedType('WireAuthority',$instance))
$runId='00000000000000000000000000000002'
Put $authority 'RunNonce' $runId
Put $authority 'Epoch' ([long]9)
Put $authority 'Generation' 23
Put $authority 'Floor' 42
Put $authority 'Level' 'fixture'
Put $authority 'Seed' ([double]123)
function WorldOf($source) {
    $outWorld=[object[]]@($null)
    if($worldSource.GetMethod('TryRead',$instance).Invoke($source,$outWorld)){return $outWorld[0]}
}
$hostNode=New-TestServer
$clientNode=New-Client $false
$hostSource=[Activator]::CreateInstance($worldSource,$instance,$null,@($hostNode,$coop),$null)
$clientSource=[Activator]::CreateInstance($worldSource,$instance,$null,@($clientNode,$coop),$null)
Need ($null -eq (WorldOf $hostSource) -and $null -eq (WorldOf $clientSource)) 'unpublished CSF ticket accepted'
$hs=$states.GetOrCreateValue($hostNode)
$cs=$states.GetOrCreateValue($clientNode)
Put $hs 'Host' $authority
Put $cs 'Expected' $authority
function Set-MappedTicket([ulong]$index,[long]$transfer,[string]$nonce) {
    $mapped=[Activator]::CreateInstance($ticketType,@($runId,[long]9,23,42,$nonce))
    Put $mapped 'Index' $index
    Put $mapped 'Transfer' $transfer
    Put $mapped 'Restart' 7L
    Put $cs 'ClientTicket' $mapped
}
Set-MappedTicket 7 11 ('a'*32)
Need ($null -eq (WorldOf $clientSource)) 'unopened client CSF ticket accepted'
Put $cs 'ClientOpen' $true
Put $hostNode '_pairedPositionGeneration' ([long]7)
Put $clientNode '_pairedPositionGeneration' ([long]7)
Need (!(Read-Property (WorldOf $clientSource) 'Valid')) 'client used PT3R before its baseline'
Put $clientNode '_clientBaselineReceived' 1
Put $hostNode '_positionWorld' ([long]100)
Put $clientNode '_positionWorld' ([long]9876)
$expectedScope="${runId}:$coop.7.$runId.9.23.42"
$hostWorld=WorldOf $hostSource
$clientWorld=WorldOf $clientSource
Need ((Read-Property $hostWorld 'Scope') -ceq $expectedScope -and (Read-Property $clientWorld 'Scope') -ceq $expectedScope) 'host/client scope did not use the published shared ticket and PT3R'
Set-MappedTicket 8 12 ('b'*32)
Need ((Read-Property (WorldOf $clientSource) 'Scope') -ceq $expectedScope) 'physical nonce, transfer or short index changed occurrence scope'
Put $clientNode '_pairedPositionGeneration' ([long]8)
Need ((Read-Property (WorldOf $clientSource) 'Scope') -cne $expectedScope) 'PT3R cut reused the old scope'
Put $clientNode '_restartPending' 1
Need ($null -eq (WorldOf $clientSource)) 'pending restart exposed a world'
Write-Output 'PASS actual PAIR/CSF/PT3R adapter: published host/client keys equal, local epochs, physical nonce, transfer and short index ignored, PT3R cut changes scope, closed CSF and pending restart blocked'
# A new physical link can arrive before the inherited title callback. Exercise the
# extra mode-owned end point with real pair identities and the pending title cut at Begin.
$client=New-Client $false
$null=Pair $client $null $true $true
Put $pair coop $coop
$before=$probe::Adds
$null=$begin.Invoke($null,@($client))
$null=Pair $client $null $true $true
Put $pair coop '00000000000000000000000000000003'
$endingRun=$run.GetField('current',$static).GetValue($null)
$null=$frame.Invoke($null,$null)
Need ($null -eq $run.GetField('current',$static).GetValue($null)) 'new pair retained old run past outer frame'
Need ($run.GetField('ending',$instance).GetValue($endingRun) -ceq 'new-pair-world') 'replaced pair did not quiesce the old run'
$null=$frame.Invoke($null,$null)
Need ($probe::Count -eq 0 -and $probe::Adds -eq $before+33 -and $probe::Removes -eq $probe::Adds) 'replaced pair retained its hooks'
$null=$begin.Invoke($null,@($client))
$oldRun=$run.GetField('current',$static).GetValue($null)
$null=$end.Invoke($null,@('title'))
$null=$begin.Invoke($null,@($client))
Need ($probe::Count -eq 33 -and $probe::Adds -eq $before+66 -and [object]::ReferenceEquals($oldRun,$run.GetField('current',$static).GetValue($null))) 'title callback replaced native subscriptions before the outer frame'
$null=$frame.Invoke($null,$null)
Need ($probe::Count -eq 33 -and $probe::Adds -eq $before+99 -and ![object]::ReferenceEquals($oldRun,$run.GetField('current',$static).GetValue($null))) 'pending title cut reused the previous run'
$null=$end.Invoke($null,@('title'))
$null=$frame.Invoke($null,$null)
Need ($probe::Count -eq 0 -and $probe::Removes -eq $probe::Adds) 'pending title replacement leaked hooks'
Write-Output 'PASS mode-owned new-pair-world end and pending title reentry: 99 adds, 99 removes, final hooks=0'
$frameBytes=$probe::ClosedFrameBytes($frame.CreateDelegate([Action]))
Need ($frameBytes -eq 0 -and $probe::Count -eq 0) 'closed-mode frame allocated or installed a hook'
Write-Output "PASS compiled mode-off Frame after a run: 1000000 calls, allocated=$frameBytes B, hooks=0"
