[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Managed only. The transport fixture uses uninitialized nodes and a recording bridge.
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
$product = $assembly
$csf = $assembly.GetType('CoopSyncFixes',$true)
$script:passed113 = 0
function Check([bool]$ok,[string]$detail) {
    if (!$ok) { throw "Wire113: $detail" }
    $script:passed113++
}
function Test-Admission113 {
    $validate = $nodeType.GetMethod('TryValidateHandshakeLine',$static)
    foreach ($tag in 'HELLO','WELCOME') {
        $buildName = 'TwinCells-0.5.3-beta.1'
        foreach ($identity in "112|$buildName","112|$buildName+story1r5","112|$buildName+csf1.3a+csfcine1+csfelev1+csfelev2","112|$buildName+move2") {
            $fields = @("$tag|$identity",$tag,0,'','')
            Check (!$validate.Invoke($null,$fields) -and $fields[2] -eq 112 -and $fields[4] -match '112.*113') "$tag refuses $identity"
        }
        foreach ($other in "$buildName+story1r5",'Wrong') {
            Check (!$validate.Invoke($null,@("$tag|113|$other",$tag,0,'',''))) "$tag wrong build"
        }
        Check ($validate.Invoke($null,@("$tag|113|$buildName",$tag,0,'',''))) "$tag core after capability stripping"
    }
}
function Test-Core113 {
    # Exercise refusal when the loader never installed CSF, or rolled it back.
    $run = $assembly.GetType('TwinCells.Platform.ModuleHost',$true).GetField('s_run',$static)
    $state = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($run.FieldType)
    $table = $assembly.GetType('TwinCells.Platform.SwitchTable',$true).GetMethod('ReadProcess',$static).Invoke($null,$null)
    $run.FieldType.GetField('Switches',$instance).SetValue($state,$table)
    $health = $nodeType.GetField('WireOperational',$static)
    $original = $run.GetValue($null)
    $callback = $health.GetValue($null)
    $handle = $nodeType.GetMethod('HandleLine',$instance)
    $guest = New-Client $false
    $welcome = $nodeType.GetMethod('BuildWelcomeLine',$static).Invoke($null,$null).Trim()
    try {
        $run.SetValue($null,$state)
        $health.SetValue($null,$null)
        Check (!$handle.Invoke($guest,@($welcome,$null,$null))) 'missing CSF refuses WELCOME'
        $health.SetValue($null,$csf.GetMethod('WireOperational',$static).CreateDelegate([Func[bool]]))
        Check (!$handle.Invoke($guest,@($welcome,$null,$null))) 'incomplete CSF refuses WELCOME'
        $health.SetValue($null,$csf.GetProperty('WireCoreReady',$static).GetMethod.CreateDelegate([Func[bool]]))
        Check ($handle.Invoke($guest,@($welcome,$null,$null))) 'operational fixture admits WELCOME'
        Check (!$handle.Invoke($guest,@(('WELCOME|113|' + 'x'*500),$null,$null))) '512 bytes without LF exceeds frame'
        Test-CoreNotice
    } finally {
        $run.SetValue($null,$original)
        $health.SetValue($null,$callback)
        $current.SetValue($null,$null)
    }
}
# The refusal itself is covered above. Here both players have to learn the cause, once per connection.
function Test-CoreNotice {
    $pending = $sessionType.GetField('_pendingRefusal',$static)
    $shown = $nodeType.GetField('_peerRefusalShown',$instance)
    $hostText = $sessionType.GetField('_hostRefusalNotice',$static)
    $hostDetail = $sessionType.GetField('_hostRefusalDetail',$static)
    $failed = 'The co-op core of this game did not start. Restart the game.'
    $off = 'The co-op core of this game is switched off. Remove that setting and restart the game.'
    $remote = "The other player's co-op core is off or did not start. They need to restart the game and check the log."
    $hello = $nodeType.GetMethod('BuildHelloLine',$static).Invoke($null,$null).Trim()
    function Read-Notice { $n = $pending.GetValue($null); if ($n) { foreach ($f in 'Title','Detail','Body') { $n.GetType().GetField($f,$instance).GetValue($n) } } }
    # The part's own switch, its alias and the global one keep it from installing, as a failed start does.
    $disable = 'COOP_SYNC_DISABLE_TRANSFERS'
    $names = 'TC_SYNC_FIXES_DISABLE','COOP_PACK_SYNC_FIXES_DISABLE','TC_MODULES_DISABLE',$disable
    $before = @{}; foreach ($name in $names) { $before[$name] = [Environment]::GetEnvironmentVariable($name) }
    $read = $assembly.GetType('TwinCells.Platform.SwitchTable',$true).GetMethod('ReadProcess',$static)
    try {
        $health.SetValue($null,$csf.GetMethod('WireOperational',$static).CreateDelegate([Func[bool]]))
        foreach ($cause in @('the synchronization part did not start, see the log') + $names) {
            foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name,$(if ($name -eq $cause) { '1' } else { $null })) }
            $run.FieldType.GetField('Switches',$instance).SetValue($state,$read.Invoke($null,$null))
            $local,$reason = if ($cause -in $names) { $off,"Reason: $cause=1" } else { $failed,"Reason: $cause" }
            $guest = New-Client $false
            $pending.SetValue($null,$null)
            Check (!$handle.Invoke($guest,@($welcome,$null,$null)) -and $shown.GetValue($guest) -eq 1) 'guest refuses and marks the connection'
            $notice = @(Read-Notice)
            Check ($notice.Count -eq 3 -and $notice[0] -ceq 'Co-op is unavailable' -and $notice[1] -ceq $reason -and $notice[2] -ceq $local) "guest notice names '$cause' [$($notice -join ' / ')]"
            $pending.SetValue($null,$null)
            Check (!$handle.Invoke($guest,@($welcome,$null,$null)) -and !$pending.GetValue($null)) 'second WELCOME stays silent'
            $nodeType.GetMethod('ShowUnhandledWelcomeRefusal',$instance).Invoke($guest,$null)
            Check (!$pending.GetValue($null)) 'disconnect path adds no second notice'
        }

        # TCP host. The reject takes the place of WELCOME, the line a guest judges first. HELLO only
        # adds the local notice, and the refused socket keeps its existing linger.
        $send = $nodeType.GetMethod('SendJoinWelcome',$instance)
        $helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/TcpFixtureStream.cs"
        $server = New-TestServer
        $nodeType.GetField('_useSteamTransport',$instance).SetValue($server,$false)
        $wire = $helpers.GetType('TcpFixtureStream',$true)::Create()
        $peerType = $nodeType.GetNestedType('ClientConnection',$instance)
        $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($peerType)
        foreach ($name in 'TcpWrites','WorldWrites') { $field = $peerType.GetField($name,$instance); $field.SetValue($peer,[Activator]::CreateInstance($field.FieldType,$true)) }
        foreach ($pair in @('<AssignedId>k__BackingField',2),
            @('<Stream>k__BackingField',$wire),@('<SendLock>k__BackingField',[Threading.SemaphoreSlim]::new(1,1))) { $peerType.GetField($pair[0],$instance).SetValue($peer,$pair[1]) }
        $nodeType.GetField('_clients',$instance).GetValue($server).Add(2,$peer)
        $hostText.SetValue($null,$null)
        Check ($send.Invoke($server,@($peer,[Threading.CancellationToken]::None)).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()) 'TCP first line written'
        $reject = $wire.LastLine
        Check ($wire.Writes -eq 1 -and $reject.StartsWith('WELCOME|0|CO-OP CORE OFF ON HOST')) "TCP reject form [$reject]"
        Check (!$handle.Invoke($server,@($hello,2,$null)) -and !$peer.HandshakeComplete) 'host refuses HELLO without its core'
        Check ($hostText.GetValue($null) -ceq $off -and $hostDetail.GetValue($null) -like "*$disable=1") "host notice [$($hostText.GetValue($null)) / $($hostDetail.GetValue($null))]"
        $queue = $peerType.GetField('TcpWrites',$instance).GetValue($peer)
        $queue.GetType().GetField('Tail',$instance).GetValue($queue).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        Check ($wire.Writes -eq 1) 'HELLO adds no second TCP reject'

        # Steam host. Closing at once could drop the reject in flight, so the seat lingers and stays silent.
        $server = New-TestServer
        $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
        $peer = New-TestPeer 505 2
        $peer.GetType().GetField('_handshakeComplete',$instance).SetValue($peer,0)
        $peers.Add(2,$peer)
        $bridge = $nodeType.GetField('_steamBridge',$instance).GetValue($server)
        $hostText.SetValue($null,$null)
        Check ($send.Invoke($server,@($peer,[Threading.CancellationToken]::None)).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()) 'Steam first line written'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Check ($handle.Invoke($server,@($hello,2,$null)) -and !$peer.HandshakeComplete -and $hostText.GetValue($null) -ceq $off) 'Steam host consumes HELLO and shows its notice'
        $hostText.SetValue($null,$null)
        Check ($handle.Invoke($server,@($hello,2,$null)) -and !$hostText.GetValue($null)) 'HELLO retry stays silent'
        Check (@($bridge.Lines).Count -eq 1 -and $bridge.Lines[0] -ceq "505 $reject" -and $peers.Count -eq 1) "one Steam reject, seat still open [$($bridge.Lines -join ',')]"
        $queue = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump').GetField('_coalescedMainThreadActions',$static).GetValue($null)
        while (!$queue.ContainsKey('net:refused-steam-client:2') -and $clock.ElapsedMilliseconds -lt 5000) { Start-Sleep -Milliseconds 20 }
        Check ($clock.ElapsedMilliseconds -ge 1400 -and $queue.ContainsKey('net:refused-steam-client:2')) "seat released after the linger ($($clock.ElapsedMilliseconds) ms)"
        $queue['net:refused-steam-client:2'].Invoke()
        Check ($peers.Count -eq 0) 'refused Steam seat is free again'

        # A healthy guest reads that reject through its ordinary refusal, on either transport.
        # Test-PatchedJoin does the same through the real CSF validators and without part 19's tokens.
        [Environment]::SetEnvironmentVariable($disable,$null)
        $health.SetValue($null,$csf.GetProperty('WireCoreReady',$static).GetMethod.CreateDelegate([Func[bool]]))
        foreach ($steam in $false,$true) {
            $guest = New-Client $steam
            $pending.SetValue($null,$null)
            Check (!$handle.Invoke($guest,@($reject,$null,$null)) -and $shown.GetValue($guest) -eq 1) "healthy guest leaves on the reject steam=$steam"
            $notice = @(Read-Notice)
            Check ($notice.Count -eq 3 -and $notice[0] -ceq 'Co-op is unavailable' -and $notice[1] -like '*CO-OP CORE OFF ON HOST*' -and $notice[2] -ceq $remote) "guest learns the host's cause [$($notice -join ' / ')]"
        }
    } finally {
        foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name,$before[$name]) }
        $pending.SetValue($null,$null)
        $hostText.SetValue($null,$null)
    }
}
function Test-Index113 {
    $decode = $csf.GetMethod('DecodeWire',$static)
    $prefix = 'MOBEPOCH|0000000000000007|'
    $inner = 'MOBMOVE|42,100,-2,1,3,,10,0.5,-0.25'
    $wire = @(($prefix+$inner),$null,$null)
    Check ($decode.Invoke($null,$wire) -and $wire[1].Index -eq 7 -and $wire[2] -ceq $inner) 'short index'
    foreach ($bad in '0','0000000000000000','000000000000000A','000000000000007','00000000000000007','-','aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa,9,3,40,bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb') {
        Check (!$decode.Invoke($null,@("MOBEPOCH|$bad|$inner",$null,$null))) "index syntax $bad"
    }
    foreach ($bad in ($prefix+$inner),'ECHO|1',($inner+"`n"+$inner),($inner+"`0"),($inner+"`r")) {
        Check (!$decode.Invoke($null,@(($prefix+$bad),$null,$null))) 'no nesting, foreign or extra framing'
    }
    $next = $csf.GetMethod('AdvanceWireIndex',$static)
    $arg = @([uint64]::MaxValue - [uint64]1)
    Check ($next.Invoke($null,$arg) -and $arg[0] -eq [uint64]::MaxValue) 'final available index'
    Check (!$next.Invoke($null,$arg) -and $arg[0] -eq [uint64]::MaxValue) 'refuse wrap, remain exhausted'
}
function Test-Routing113 {
    $move = 'MOBMOVE|42,100,-2,1,3,,10,0.5,-0.25'
    $stamp = "MOBEPOCH|$('a'*32),9,3,40,-|$move"
    $classify = $csf.GetMethod('ClassifyWireInner',$static)
    $argument = [object[]]::new($classify.GetParameters().Length)
    $argument[0]=$stamp
    $classify.Invoke($null,$argument)
    Check ($argument[0] -ceq $move) 'budget recognizes multi-peer producer before fan-out'
    Check (!$csf.GetMethod('DecodeWire',$static).Invoke($null,@($stamp,$null,$null))) 'private producer is never valid input'
    foreach ($tag in 'ECHO','ECHOR') {
        foreach ($fn in 'IsRealtimeSteamLine','IsDroppableTcpRealtimeLine') {
            Check ($nodeType.GetMethod($fn,$static).Invoke($null,@("$tag|1000000"))) "$fn $tag"
        }
    }
}

function Test-StateCodec113 {
    $codec = $product.GetType('DeadCellsMultiplayerMod.MobWireBinary',$true)
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $raw = $codec.GetMethod('TryBuildMobStatesBinary',$flags)
    $line = $codec.GetMethod('TryBuildMobStatesLine',$flags)
    $parse = $codec.GetMethod('TryParseMobStatesBase64',$flags)
    $rows = [Collections.Generic.List[NetNode+MobStateSnapshot]]::new()
    function New-StateRow([double]$X=100,[double]$Y=-2,[double]$Time=10,[double]$Dx=0.5,[double]$Dy=-0.25,
        [int]$Dir=1,[int]$Life=75,[int]$MaxLife=100,[int]$Id=42,[int]$Gen=3,[string]$Anim='',[string]$Type='Mob',[string]$State='~') {
        [NetNode+MobStateSnapshot]::new($Id,$X,$Y,$Dir,$Life,$MaxLife,$Anim,$Type,$State,$Gen,$Time,$Dx,$Dy)
    }
    function Write-StateRaw([NetNode+MobStateSnapshot[]]$Batch) {
        $params = @($Batch,$null)
        if ($raw.Invoke($null,$params)) { return ,$params[1] }
    }
    function Read-StatePayload([string]$Payload) {
        $parse.Invoke($null,@($Payload,$rows))
    }
    function Assert-BadPayload([string]$Payload,[string]$Label) {
        Check (!(Read-StatePayload $Payload) -and $rows.Count -eq 0) "v4 atomic reject $Label"
    }
    $gold = 'BAEAKgAAAAMAAABABgAA4P///wFLAAAAZAAAAAAoAAAAAAAAAAIAAAD///8AAAMATW9iAQB+'
    $one = New-StateRow
    $argsLine = @([NetNode+MobStateSnapshot[]]@($one),$null)
    Check ($line.Invoke($null,$argsLine) -and $argsLine[1] -ceq "MOBSTATE2|$gold`n" -and
        [Convert]::ToBase64String((Write-StateRaw $one)) -ceq $gold) 'B53 golden bytes shared by raw and pooled line'
    Check ((Read-StatePayload $gold) -and $rows.Count -eq 1 -and $rows[0].Index -eq 42 -and
        $rows[0].Generation -eq 3 -and $rows[0].X -eq 100 -and $rows[0].Y -eq -2 -and $rows[0].Dir -eq 1 -and
        $rows[0].Life -eq 75 -and $rows[0].MaxLife -eq 100 -and $rows[0].Time -eq 10 -and
        $rows[0].Dx -eq 0.5 -and $rows[0].Dy -eq -0.25 -and $rows[0].AnimPayload -ceq '' -and
        $rows[0].Type -ceq 'Mob' -and $rows[0].StatePayload -ceq '~') 'B53 golden decode'
    $pair = Write-StateRaw @(
        (New-StateRow -X 0.03125 -Y -0.09375 -Time 0.00001 -Dx 1.50001 -Dy -1.50001 -Anim 'бег|0|1' -Type '兵' -State ''),
        (New-StateRow -X -1e7 -Y 1e7 -Time 1e7 -Dx (-2147483648.0/1024) -Dy (2147483647.0/1024))
    )
    Check ((Read-StatePayload ([Convert]::ToBase64String($pair))) -and $rows.Count -eq 2 -and
        $rows[0].AnimPayload -ceq 'бег|0|1' -and $rows[0].Type -ceq '兵' -and $rows[0].StatePayload -ceq '' -and
        $rows[0].X -eq 0 -and $rows[0].Y -eq -0.125 -and $rows[0].Time -eq (1/1024) -and
        $rows[0].Dx -eq (1537/1024) -and $rows[0].Dy -eq (-1537/1024)) 'ties to even, positive time, velocity branch and UTF-8'
    Check ($rows.Count -eq 2 -and $rows[1].X -eq -1e7 -and $rows[1].Y -eq 1e7 -and
        $rows[1].Time -eq 1e7 -and $rows[1].Dx -eq (-2147483648.0/1024) -and
        $rows[1].Dy -eq (2147483647.0/1024)) 'fixed point inclusive extremes'
    $edge = Write-StateRaw @(
        (New-StateRow -Time (2.5/1024) -Dx -1.5 -Dy 1.5),
        (New-StateRow -Life 0),
        (New-StateRow -Life 0 -MaxLife 0 -Dir 0 -Time 0 -Dx 0 -Dy 0 -State ''),
        (New-StateRow -Life 0 -MaxLife 0 -Dir 0 -Time 0 -Dx 0 -Dy 0 -State '1.4' -Type '' -X 0 -Y 0)
    )
    Check ((Read-StatePayload ([Convert]::ToBase64String($edge))) -and $rows.Count -eq 4 -and
        $rows[0].Time -eq (2/1024) -and $rows[0].Dx -eq -1.5 -and $rows[0].Dy -eq 1.5 -and
        $rows[1].MaxLife -eq 100 -and $rows[2].Type -ceq 'Mob' -and $rows[3].StatePayload -ceq '1.4') 'boundary, death, ghost, retired guest shape'
    foreach ($case in @(
        @{X=[double]::NaN}, @{Y=[double]::PositiveInfinity}, @{Y=-10000000.01}, @{Time=-1}, @{Time=10000001},
        @{Dx=2097152}, @{Dy=-2097152.001}, @{Dir=2}, @{Life=101}, @{Life=-1}, @{Id=0}, @{Gen=0},
        @{MaxLife=0; Life=0}, @{Anim=[string][char]0xd800}
    )) {
        $bad = New-StateRow @case
        $params = @([NetNode+MobStateSnapshot[]]@($one,$bad),$null)
        Check ($null -eq (Write-StateRaw @($one,$bad)) -and !$line.Invoke($null,$params) -and $null -eq $params[1]) "reject source $($case.Keys -join ',')=$($case.Values -join ',')"
    }
    foreach ($change in @(@(0,3),@(1,2),@(3,0),@(7,0),@(19,2),@(20,101),@(24,0),@(35,1),@(46,255))) {
        $bytes = [Convert]::FromBase64String($gold)
        $bytes[$change[0]] = $change[1]
        Assert-BadPayload ([Convert]::ToBase64String($bytes)) "byte $($change[0])"
    }
    $bytes = [Convert]::FromBase64String($gold)
    [BitConverter]::GetBytes([int]160000001).CopyTo($bytes,11)
    Assert-BadPayload ([Convert]::ToBase64String($bytes)) 'x out of range'
    Assert-BadPayload ([Convert]::ToBase64String([byte[]]($pair[0..($pair.Length-2)]))) 'truncated second row'
    Assert-BadPayload ([Convert]::ToBase64String([byte[]]($pair + 0))) 'trailing byte'
    Assert-BadPayload "$gold    " 'whitespace'
    $padded = [Convert]::ToBase64String((Write-StateRaw (New-StateRow -State '')))
    Assert-BadPayload ($padded.Substring(0,$padded.Length-2)+'B=') 'nonzero pad bits'
    Check ((Write-StateRaw (New-StateRow -Anim ('x'*6060))).Length -eq 6114 -and
        $null -eq (Write-StateRaw (New-StateRow -Anim ('x'*6061)))) 'single row cap 6114'
    Check ((Write-StateRaw @($one,(New-StateRow -Anim ('x'*2937)))).Length -eq 3042 -and
        $null -eq (Write-StateRaw @($one,(New-StateRow -Anim ('x'*2938))))) 'multi-row cap 3042'
}
function Test-Probes113 {
# Clock math uses the origin only. All readers and writers below are managed fixtures.
& {
    foreach ($tag in 'ECHO','ECHOR') {
        $wireLine = "$tag|9223372036854775807"
        foreach ($method in 'IsRealtimeSteamLine','IsDroppableTcpRealtimeLine') {
            Check ($nodeType.GetMethod($method,$static).Invoke($null,@($wireLine))) "$method $tag"
        }
        Check ($nodeType.GetMethod('ResolveSteamSendType',$static).Invoke($null,@($wireLine)).ToString() -ceq 'k_EP2PSendUnreliable') "$tag Steam U"
    }

    $echoType = $assembly.GetType('TwinCells.Network.EchoLink', $true)
    $probe = $echoType.GetMethod('TryProbe',$instance)
    $reply = $echoType.GetMethod('AcceptReply',$instance)
    $request = $echoType.GetMethod('AcceptRequest',$instance)
    $fresh = $echoType.GetMethod('ReadP95',$instance)
    $echo = [Activator]::CreateInstance($echoType,$true)
    $other = [Activator]::CreateInstance($echoType,$true)
    $perf = $assembly.GetType('TwinCells.Diagnostics.PerfCounters').GetMethod('TryFlush',$static)
    $lines = [Collections.Generic.List[string]]::new()
    $sink = $lines.GetType().GetMethod('Add').CreateDelegate([Action[string]],$lines)
    $hz = [Diagnostics.Stopwatch]::Frequency
    $t = [Diagnostics.Stopwatch]::GetTimestamp() + 10 * $hz
    $perf.Invoke($null,@($sink,'Client',$t))
    $lines.Clear()
    Check ($probe.Invoke($echo,@(1000000L))) 'ECHO origin'
    Check (!$probe.Invoke($echo,@(1000000L))) 'no timestamp reuse'
    Check (!$reply.Invoke($other,@(1000000L,1042000L))) 'foreign ECHOR'
    Check (!$reply.Invoke($echo,@(1000000L,999999L))) 'negative elapsed time'
    Check ($request.Invoke($other,@(1000000L,5900000000000L))) 'request accepted with remote clock offset'
    Check (!$request.Invoke($other,@(1000000L,5900000000001L))) 'duplicate request'
    Check (!$request.Invoke($other,@(999999L,5900000000002L))) 'reordered request'
    Check ($request.Invoke($other,@(1000001L,5900000000003L))) 'second request'
    Check (!$request.Invoke($other,@(1000002L,5900000999999L))) 'burst limit'
    Check ($request.Invoke($other,@(1000003L,5900001000000L))) 'rolling burst allowance'
    Check ($reply.Invoke($echo,@(1000000L,1042000L))) '42 ms fixture'
    Check (!$reply.Invoke($echo,@(1000000L,1050000L))) 'consume ECHOR once'
    foreach ($n in 2L,3L,4L,5L) { Check ($probe.Invoke($echo,@($n * 1000000L))) "ECHO $n" }
    Check ($reply.Invoke($echo,@(3000000L,3052125L))) 'reply before older one'
    Check ($reply.Invoke($echo,@(2000000L,3140000L))) 'reordered ECHOR'
    Check ($reply.Invoke($echo,@(4000000L,4220000L))) '220 ms ECHOR'
    Check (!$reply.Invoke($echo,@(5000000L,10000000L))) 'expiry at five seconds'
    Check ($null -eq $fresh.Invoke($echo,@([Diagnostics.Stopwatch]::GetTimestamp()))) 'no unfinished RTT window'
    $perf.Invoke($null,@($sink,'Client',($t + 5 * $hz)))
    $sample = $lines | Where-Object { $_ -like '* g=LINK *' }
    Check ($sample -like '* rttN=4 rttP50=52.125 rttP95=1140 rttMiss=1 echoRefused=0') "exact nearest rank [$sample]"
    Check ($fresh.Invoke($echo,@([Diagnostics.Stopwatch]::GetTimestamp())) -eq 1140) 'published link p95'
    Check ($null -eq $fresh.Invoke($other,@([Diagnostics.Stopwatch]::GetTimestamp()))) 'no shared p95 across peers'
    Check ($null -eq $fresh.Invoke($echo,@([Diagnostics.Stopwatch]::GetTimestamp()+6*$hz))) 'stale p95'
    $lines.Clear()

    $budget = $nodeType.GetField('_realtimePacketBudget',$instance)
    $dispatch = $nodeType.GetMethod('DispatchReceivedLine',$instance)
    $send = $nodeType.GetMethod('SendEcho',$instance)
    $server = New-TestServer
    $budget.SetValue($server, [Activator]::CreateInstance($budget.FieldType,$instance,$null,@(98304,16.0),$null))
    $bridge = $nodeType.GetField('_steamBridge',$instance).GetValue($server)
    $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
    $a = New-TestPeer 503 2
    $b = New-TestPeer 504 3
    $peers.Add(2,$a)
    $peers.Add(3,$b)
    foreach ($line in 'ECHO|','ECHO|-1','ECHO|+1','ECHO|01','ECHO| 1','ECHO|1|2','ECHO|9223372036854775808','ECHO|0','ECHO|1','ECHO|1','ECHO|2','ECHOR|1') {
        $read = $dispatch.Invoke($server,@($line,10L,2,$a))
        Check ($read.IsCompletedSuccessfully) "reader $line"
    }
    $inbox = $a.GetType().GetField('Receive',$instance).GetValue($a)
    Check ((Read-Property $inbox Count) -eq 0) 'no ECHO FIFO work'
    Check (($bridge.Lines -join ',') -ceq '503 ECHOR|0,503 ECHOR|1') 'canonical same-peer replies only'
    foreach ($peer in $a,$b) { $send.Invoke($server,@($peer,$null)).GetAwaiter().GetResult() | Out-Null }
    Check ($bridge.Lines[2] -cmatch '^503 ECHO\|[0-9]+$' -and $bridge.Lines[3] -cmatch '^504 ECHO\|[0-9]+$' -and
        $bridge.Lines[2].Substring(4) -cne $bridge.Lines[3].Substring(4)) 'per-link probes'
    $a.Retire()
    $peers[2] = New-TestPeer 505 2
    $null = $dispatch.Invoke($server,@('ECHO|9',(3*$hz),2,$a))
    $stale = $bridge.Lines[2].Replace('503 ECHO','ECHOR')
    $null = $dispatch.Invoke($server,@($stale,[Diagnostics.Stopwatch]::GetTimestamp(),2,$peers[2]))
    Check ($bridge.Lines.Count -eq 4) 'retired peer cannot address new seat'

    $helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/TcpFixtureStream.cs"
    $streamType = $helpers.GetType('TcpFixtureStream', $true)
    $guest = New-Client $false
    $stream = $streamType::Create()
    $gate = [Threading.SemaphoreSlim]::new(0,1)
    $nodeType.GetField('_stream',$instance).SetValue($guest,$stream)
    $nodeType.GetField('_sendLock',$instance).SetValue($guest,$gate)
    $budget.SetValue($guest, [Activator]::CreateInstance($budget.FieldType,$instance,$null,@(98304,16.0),$null))
    Receive-Wire $guest $false 'ECHO|500'
    $nodeType.GetField('_pairWelcome',$instance).SetValue($guest,$true)
    $nodeType.GetField('ID',$instance).SetValue($guest,2)
    $nodeType.GetField('_clientBaselineReceived',$instance).SetValue($guest,1)
    Receive-Wire $guest $false 'ECHO|501'
    $null = $gate.Release()
    Receive-Wire $guest $false 'ECHO|502'
    Check ($stream.Writes -eq 1 -and $stream.LastLine -ceq 'ECHOR|502') 'TCP handshake, busy gate and immediate reply'
    $perf.Invoke($null,@($sink,'Client',($t + 10 * $hz)))
    $sample = $lines | Where-Object { $_ -like '* g=LINK *' }
    Check ($sample -like '* rttN=0 rttMiss=0 echoRefused=1') "no sample, stale reply or network loss for local refusal [$sample]"
    # A guest presentation sees only completed samples on its live, admitted link.
    $guestInbox = $nodeType.GetProperty('ClientReceive',$instance).GetValue($guest)
    $guestEcho = $guestInbox.GetType().GetField('Echo',$instance).GetValue($guestInbox)
    $timeout = $assembly.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.GuestStrikes',$true).GetMethod('TimeoutMs',$static)
    Check ($timeout.Invoke($null,@($guest)) -eq 1000) 'verdict timeout before first sample'
    Check ($probe.Invoke($guestEcho,@(0L)) -and $reply.Invoke($guestEcho,@(0L,435000L))) '435 ms sample'
    $perf.Invoke($null,@($sink,'Client',($t + 15 * $hz)))
    Check ($timeout.Invoke($null,@($guest)) -eq 1305) 'verdict timeout samples completed guest p95'
    $nodeType.GetMethod('RetireClientReceive',$instance).Invoke($guest,$null)
    Check ($timeout.Invoke($null,@($guest)) -eq 1000) 'verdict timeout on retirement'
    $current.SetValue($null,$null)
}

}
function Test-Binding113 {
    $net = New-Client $false
    $nodeType.GetField('_clientBaselineReceived',$instance).SetValue($net,1)
    function Create-Inner($name) { [Activator]::CreateInstance($csf.GetNestedType($name,'NonPublic'),$true) }
    function Register-TestState($name,$entry) {
        $table = $csf.GetField($name,$static).GetValue($null)
        $table.GetType().GetMethod('Add').Invoke($table,@($net,$entry))
    }
    $run='a'*32
    $nonce='b'*32
    $context=Create-Inner JoinContext
    $context.Nonce=$nonce
    Register-TestState ClientConnections $context
    $header=Create-Inner WorldHeader
    $header.Generation=3
    $header.Floor=40
    $header.Epoch=9
    $header.Nonce=$nonce
    $header.HostRunNonce=$run
    $header.TransferId=5
    $header.SessionId=[guid]::NewGuid()
    $header.Sequence=11
    $header.RunId=20
    $authority=$assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator').GetField('_remoteDescriptor',$static)
    $launch=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($authority.FieldType)
    foreach($name in 'SessionId','Sequence','RunId') {
        $authority.FieldType.GetProperty($name,$instance).SetValue($launch,$header.$name)
    }
    $authority.SetValue($null,$launch)
    $join=Create-Inner WorldJoin
    $join.Header=$header
    $join.ManifestApplied=$true
    Register-TestState WorldJoins $join
    $wire=Create-Inner WireState
    Register-TestState WireStates $wire
    $adopt=$csf.GetMethod('AdoptWireManifest',$static)
    $open=$csf.GetMethod('OpenClientWire',$static)
    $bind=$csf.GetMethod('ReadWireTicket',$static)
    $parse=$csf.GetMethod('ParseWireAnnouncement',$static)
    $prefix='MOBEPOCH|0000000000000007|'
    $ticket="CSFTICKET|0000000000000007|$run|9|3|40|$nonce|5"
    $body='MOBSTATE2|BAEAKgAAAAMAAABABgAA4P///wFLAAAAZAAAAAAoAAAAAAAAAAIAAAD///8AAAMATW9iAQB+'
    $move='MOBMOVE2|AQEAACgAAAAAAAACAEAGAADg////AQACAP8AAAEHAwA='
    $text='MOBMOVE|42,100,-2,1,3,,10,0.5,-0.25'
    $receive=$csf.GetMethod('ValidateWireReceive',$static)
    $release=$csf.GetMethod('ReleaseWireReceive',$static)
    function Deliver-Row($line) {
        $argsRx=@($net,$line,1,$null,$false,$null)
        $accepted=$csf.GetField('WireAccepted',$static)
        $before=$accepted.GetValue($null)
        try { $null=$receive.Invoke($null,$argsRx) }
        finally { $null=$release.Invoke($null,@($null,$argsRx[5])) }
        return $accepted.GetValue($null) -gt $before
    }
    try {
        $adopt.Invoke($null,@($net,$join))
        $failedOpen=$false
        try { $failedOpen=!$open.Invoke($null,@($net,$join)) } catch { $failedOpen=$_.Exception.GetBaseException().Message -like '*CSFTICKET*' }
        Check ($failedOpen -and !$wire.ClientOpen) 'FINISH requires CSFTICKET'
        Check (!(Deliver-Row ($prefix+$move))) 'early U move dropped'
        foreach ($invalid in $ticket.Substring(0,$ticket.Length-2),$ticket.Replace('|9|','|09|'),$ticket.Replace('|40|','|+40|'),$ticket.Replace($run,$run.ToUpperInvariant()),($ticket+'|'),($ticket+' ')) {
            Check (!$parse.Invoke($null,@($invalid,$null))) 'strict announcement grammar'
        }
        foreach ($old in $ticket.Replace($nonce,('c'*32)),$ticket.Replace('|5','|4'),$ticket.Replace('|40|','|39|'),$ticket.Replace('|9|','|8|')) {
            $null=$bind.Invoke($null,@($net,$old))
            Check ($wire.ClientTicket.Index -eq 0) 'stale announcement cannot bind'
        }
        Check ($bind.Invoke($null,@($net,$ticket)) -and $wire.ClientTicket.Index -eq 7) 'bind adopted manifest'
        $first=$wire.ClientTicket
        Check ($bind.Invoke($null,@($net,$ticket)) -and [object]::ReferenceEquals($first,$wire.ClientTicket)) 'idempotent announcement'
        Check (!(Deliver-Row $body) -and !(Deliver-Row ($prefix.Replace('7','8')+$body))) 'raw and unknown index rejected'
        # MOBMOVE2 has neither an absolute id nor a generation. A state still names both.
        foreach ($bad in @(@(3,39,'id below floor'),@(7,4,'wrong generation'))) {
            $bytes=[Convert]::FromBase64String($body.Substring(10))
            $bytes[$bad[0]]=$bad[1]
            Check (!(Deliver-Row ($prefix+'MOBSTATE2|'+[Convert]::ToBase64String($bytes)))) $bad[2]
        }
        Check (!(Deliver-Row ($prefix+$text))) 'text MOVE is no live record'
        Check ((Deliver-Row ($prefix+$body)) -and !$wire.ClientOpen) 'ordered v4 before FINISH'
        Check (!$csf.GetMethod('ClientHitMaySend',$static).Invoke($null,@($net))) 'pre-FINISH hit blocked'
        Check ($open.Invoke($null,@($net,$join)) -and $wire.ClientOpen) 'mapped FINISH'
        $states=@($null)
        Check ($nodeType.GetMethod('TryConsumeMobStates',$instance).Invoke($net,$states) -and $states[0].Count -eq 1) 'only one state admitted'
        Check (Deliver-Row ($prefix+$move)) 'mapped U move'
        $queue=$nodeType.GetField('_pendingMobStates',$instance)
        $small=$queue.FieldType.GetConstructor($instance,$null,[type[]]@([int]),$null).Invoke(@(2))
        $queue.SetValue($net,$small)
        Check (Deliver-Row ($prefix+$body)) 'first chunk when two slots remain'
        $single=[Convert]::FromBase64String($body.Substring(10))
        $double=[byte[]](@(4,2,0)+$single[3..53]+$single[3..53])
        $queueFull=$false
        # The managed Harmony prefix normally unwinds via its finalizer. Use
        # the product apply call directly here so exceptions cannot hide a byref.
        $apply=$nodeType.GetMethod('ApplyMobTraffic',$instance)
        try { $null=$apply.Invoke($net,@(('MOBSTATE2|'+[Convert]::ToBase64String($double)),1,$false,$null,$null)) }
        catch { $queueFull=$_.Exception.GetBaseException().GetType().Name -eq 'PendingReceiveFull' }
        $states=@($null)
        Check ($queueFull -and $nodeType.GetMethod('TryConsumeMobStates',$instance).Invoke($net,$states) -and $states[0].Count -eq 1) 'whole overflow chunk refused'
        foreach ($field in '_pairedPositionGeneration','_pairAdmissionGeneration') {
            $cut=$nodeType.GetField($field,$instance)
            $cut.SetValue($net,1L)
            Check (!(Deliver-Row ($prefix+$body))) "admission recheck after $field"
            $cut.SetValue($net,0L)
        }
        $header.Epoch=10
        $header.TransferId=6
        $adopt.Invoke($null,@($net,$join))
        $next=$ticket.Replace('|9|','|10|').Replace('|5','|6')
        $null=$bind.Invoke($null,@($net,$next))
        Check ($wire.ClientTicket.Index -eq 0) 'retired index cannot bind new transfer'
        $next=$next.Replace('0007|','0008|')
        Check ($bind.Invoke($null,@($net,$next)) -and $wire.ClientTicket.Index -eq 8) 'fresh epoch gets new index'
        Check (!(Deliver-Row ($prefix+$body)) -and (Deliver-Row ($prefix.Replace('7','8')+$body))) 'same state rechecked on epoch cut'
        Check (!$bind.Invoke($null,@($net,$next.Replace('0008|','0009|'))) -and !$wire.ClientTicket -and !$wire.ClientOpen) 'conflicting remap closes admission'
    } finally { $authority.SetValue($null,$null); $current.SetValue($null,$null) }
}

# B56: every shape of the spec and every refusal, through both places that can decode a combat line.
function Test-Combat113 {
    $payloadCheck = $csf.GetMethod('ValidateWirePayload',$static)
    $decodedType = $csf.GetNestedType('WireDecoded','NonPublic')
    $ticket = [Activator]::CreateInstance($csf.GetNestedType('WireTicket','NonPublic'),@(('a'*32),9L,3,40,('b'*32)))
    $ticket.Index = 7
    function Read-Combat([string]$line,[bool]$toHost) {
        [Nullable[int]]$sender = if ($toHost) { 2 } else { $null }
        $results = foreach ($outside in $false,$true) {
            $scope = [Activator]::CreateInstance($csf.GetNestedType('WireReceiveScope','NonPublic'),$true)
            if ($outside) {
                $decoded = [Activator]::CreateInstance($decodedType)
                $decodedType.GetField('Inner',$instance).SetValue($decoded,$line)
                $decodedType.GetField('Ticket',$instance).SetValue($decoded,$ticket)
                $null = $decodedType.GetMethod('Decode',$instance).Invoke($decoded,@($sender,$toHost,$null))
                $kind = $decodedType.GetMethod('HandOff',$instance).Invoke($decoded,@($scope,$null))
                $ok = $kind -ne 0 -and $decodedType.GetMethod('Fits',$static).Invoke($null,@($kind,$line,$ticket,$scope))
            } else { $ok = $payloadCheck.Invoke($null,@($line,$ticket,$sender,$toHost,$scope)) }
            $payload = $scope.GetType().GetField('Payload',$instance).GetValue($scope)
            [pscustomobject]@{ Fits = $ok; Hits = $payload.GetType().GetField('Hits',$instance).GetValue($payload); Attacks = $payload.GetType().GetField('Attacks',$instance).GetValue($payload) }
        }
        if ($results[0].Fits -ne $results[1].Fits) { throw "the two decode paths disagree on $line" }
        $results[0]
    }
    function Field($row,[string]$name) { $p = $row.GetType().GetProperty($name,$instance); if ($p) { $p.GetValue($row) } else { $row.GetType().GetField($name,$instance).GetValue($row) } }
    $E = 'MOBEVENT|42,100,-2,1,3,Mob§'
    $zero = '|0|0|0|0|0|0'
    $strike = Read-Combat "${E}hit2|3|4|536884128|3|-1000|-$zero" $true
    $row = $strike.Hits[0]; $terms = Field $row Terms
    Check ($strike.Fits -and $strike.Hits.Count -eq 1 -and !$strike.Attacks -and (Field $row Seq) -eq 3 -and $row.UserId -eq 2 -and $row.MobIndex -eq 42 -and
        $row.Generation -eq 3 -and $row.X -eq 100 -and $row.Y -eq -2 -and $row.Type -ceq 'Mob' -and $row.DamageHint -eq 4 -and (Field $terms Tags) -eq 536884128 -and
        (Field $terms Kind) -eq 3 -and (Field $terms Breach) -eq -1000 -and (Field $terms Side) -eq 1 -and !(Field $terms Source)) 'poison tick'
    $verdict = (Read-Combat "${E}hitres|2|1|hit|15|0|60|10240" $false).Hits[0]
    Check ($verdict.UserId -eq 2 -and (Field $verdict Seq) -eq 1 -and (Field $verdict Outcome).ToString() -eq 'Hit' -and $verdict.DamageHint -eq 15 -and $verdict.Hp -eq 60 -and
        (Field $verdict Time) -eq 10240) 'verdict'
    $hostRows = 'hit2|1|15|0|0|0|-','hit2|2|50|0|0|0|-','hit2|1|20|1073758208|0|0|-','hit2|4294967295|100000000|3758126008|11|32767|W-2147483648','hit2|1|1|0|0|-32768|C','hit2|1|1|0|0|0|V',
        'hit2|1|1|0|0|0|F','hit2|1|1|0|0|0|T731'
    foreach ($ok in $hostRows) { Check (Read-Combat "$E$ok$zero" $true).Fits "accepts $ok" }
    foreach ($ok in '|1|0|0|0|0|0','|0|-1|0|0|0|0','|0|0|1|0|0|0','|0|0|0|1|0|0','|0|0|0|0|1|0','|0|0|0|0|0|1','|4096|-4096|10000|10000|10000|10000') {
        Check (Read-Combat "${E}hit2|1|0|0|0|0|-$ok" $true).Fits "an effect without damage $ok"
    }
    $guestRows = 'hitres|1|0|hit|10|0|50|10240','hitres|2|2|hit|50|0|0|11264','hitres|2|3|gone|0|0|-|11264','hitres|4|4294967295|none|0|0|-|0','hitres|3|1|hit|2147483647|11|2147483647|10240000000',
        'attack|jump|0|0|0|0|2|-1'
    foreach ($ok in $guestRows) { Check (Read-Combat "$E$ok" $false).Fits "accepts $ok" }
    foreach ($ok in $hostRows) { $cut = "$E$ok$zero"; Check (!(Read-Combat $cut.Substring(0,$cut.LastIndexOf('|')) $true).Fits) "truncated $ok" }
    foreach ($ok in $guestRows | Where-Object { $_ -like 'hitres*' }) { $cut = "$E$ok"; Check (!(Read-Combat $cut.Substring(0,$cut.LastIndexOf('|')) $false).Fits) "truncated $ok" }
    foreach ($bad in 'hit2|0|15|0|0|0|-','hit2|01|15|0|0|0|-','hit2|+1|15|0|0|0|-','hit2| 1|15|0|0|0|-','hit2|4294967296|15|0|0|0|-','hit2|1|100000001|0|0|0|-','hit2|1|0|0|0|0|-','hit2|1|-1|0|0|0|-',
        'hit2|1|015|0|0|0|-','hit2|1|1.5|0|0|0|-','hit2|1|1|1|0|0|-','hit2|1|1|4|0|0|-','hit2|1|1|64|0|0|-','hit2|1|1|262144|0|0|-','hit2|1|1|4294967296|0|0|-','hit2|1|1|0|12|0|-','hit2|1|1|0|-1|0|-',
        'hit2|1|1|0|0|32768|-','hit2|1|1|0|0|-32769|-','hit2|1|1|0|0|-0|-','hit2|1|1|0|0|0|','hit2|1|1|0|0|0|X','hit2|1|1|0|0|0|T','hit2|1|1|0|0|0|T01','hit2|1|1|0|0|0|T2147483648','hit2|1|1|0|0|0|C1',
        'HIT2|1|1|0|0|0|-') { Check (!(Read-Combat "$E$bad$zero" $true).Fits) "refuses $bad" }
    foreach ($bad in '|4097|0|0|0|0|0','|0|-4097|0|0|0|0','|0|0|10001|0|0|0','|0|0|0|-1|0|0','|0|0|0|10001|0|0','|0|0|0|0|0|-1','|0|0|0|0|10001|0','|0|0|0|0|0|10001','|0|0|0|0|0|0|0','|0|0|0|0|0|') {
        Check (!(Read-Combat "${E}hit2|1|1|0|0|0|-$bad" $true).Fits) "refuses effect $bad"
    }
    foreach ($bad in 'hitres|0|1|hit|1|0|1|0','hitres|5|1|hit|1|0|1|0','hitres|1|1|hit|1|0|1|0','hitres|2|0|hit|1|0|1|0','hitres|2|1|none|1|0|-|0','hitres|2|1|none|0|3|-|0','hitres|2|1|none|0|0|5|0',
        'hitres|2|1|gone|0|0|0|0','hitres|2|1|hit|1|0|-|0','hitres|2|1|hit|1|0|-1|0','hitres|2|1|hit|-1|0|1|0','hitres|2|1|hit|2147483648|0|1|0','hitres|2|1|hit|1|12|1|0','hitres|2|1|miss|1|0|1|0',
        'hitres|2|1|Hit|1|0|1|0','hitres|2|1|hit|1|0|1|10240000001','hitres|2|1|hit|1|0|1|-1','hitres|2|1|hit|1|0|1|0|0','hitres|2|01|hit|1|0|1|0') { Check (!(Read-Combat "$E$bad" $false).Fits) "refuses $bad" }
    # A throw (B57): one kind (bit 0 or 1), a value of ten bits and a power of two, spelled in one way. 75 against walls for 0.66 s
    # with the affect in front of the bump, the largest value, and 512 x 2 with every other tag.
    foreach ($ok in 2458689,(2 -bor 1023 -shl 15 -bor 15 -shl 25),(1 -bor 512 -shl 15 -bor 1 -shl 25 -bor 3221225472 -bor 3 -shl 10 -bor 536900536)) {
        Check (Read-Combat "${E}hit2|1|20|$ok|0|0|-|512|0|0|0|0|0" $true).Fits "accepts the throw $ok"
    }
    foreach ($bad in 1,2,3,(2458689+2),2458688,(1 -bor 75 -shl 15 -bor 1 -shl 25),(1 -bor 1 -shl 25),(2458689 -bor 4),1024,2048,32768,33554432,268435456) {
        Check (!(Read-Combat "${E}hit2|1|20|$bad|0|0|-|512|0|0|0|0|0" $true).Fits) "refuses the throw $bad"
    }
    # A push that follows its strike (bit 2) has no damage of its own. With damage the bit would be the native one that forces a critical.
    foreach ($ok in 'hit2|1|0|4|0|0|-|512|0|0|0|0|0',"hit2|1|0|$(2458689 -bor 4)|0|0|-|512|0|0|0|0|0",'hit2|1|0|2147483652|0|0|-|0|-410|0|0|0|0','hit2|1|0|4|0|0|-|0|0|0|10000|0|0') { Check (Read-Combat "$E$ok" $true).Fits "accepts the push $ok" }
    foreach ($bad in 'hit2|1|0|4|0|0|-|0|0|0|0|0|0','hit2|1|1|4|0|0|-|512|0|0|0|0|0',"hit2|1|1|$(2458689 -bor 4)|0|0|-|512|0|0|0|0|0",'hit2|1|0|5|0|0|-|512|0|0|0|0|0') { Check (!(Read-Combat "$E$bad" $true).Fits) "refuses the push $bad" }
    # The wrong role, records of protocol 112 and more than one event in an entry.
    foreach ($bad in 'hit2|1|15|0|0|0|-|0|0|0|0|0|0','hit|60','hit|60|15','die','','hitres|1|0|hit|10|0|50|10240§attack|jump|0|0|0|0|2|-1') { Check (!(Read-Combat "$E$bad" $false).Fits) "guest refuses $bad" }
    foreach ($bad in 'hitres|1|0|hit|10|0|50|10240','attack|jump|0|0|0|0|2|-1','hit|60|15','die','','hit2|1|15|0|0|0|-|0|0|0|0|0|0§die') { Check (!(Read-Combat "$E$bad" $true).Fits) "host refuses $bad" }
    Check (!(Read-Combat 'MOBHIT|1|42|75|100|-2|3|Mob' $true).Fits) 'MOBHIT is no live record'
    # The head: id, floor, place, side, generation and signature.
    $good = 'hit2|1|15|0|0|0|-|0|0|0|0|0|0'
    foreach ($ok in '42,100,-2,-1,3,Mob','42,1e2,-2.5,0,3,a,b|c','42,100,-2,1,3,Моб') { Check (Read-Combat "MOBEVENT|$ok§$good" $true).Fits "accepts head $ok" }
    foreach ($bad in '39,100,-2,1,3,Mob','0,100,-2,1,3,Mob','-42,100,-2,1,3,Mob','042,100,-2,1,3,Mob','42,100,-2,1,4,Mob','42,100,-2,1,0,Mob','42,NaN,-2,1,3,Mob','42,100,10000001,1,3,Mob','42,100,-2,2,3,Mob',
        '42,100,-2,-2,3,Mob','42, 100,-2,1,3,Mob','42,100 ,-2,1,3,Mob','42,+100,-2,1,3,Mob','42,100,+2,1,3,Mob','42,100, -2,1,3,Mob','42,,-2,1,3,Mob','42,100,-2,1,3','42,100,-2,1,3,','42,100,-2,1,3, ',"42,100,-2,1,3,M	b",('42,100,-2,1,3,' + 'Ж'*129),'') { Check (!(Read-Combat "MOBEVENT|$bad§$good" $true).Fits) "refuses head $bad" }
    # Nothing of a line survives one bad row, and the line itself is bounded.
    $rows = "42,100,-2,1,3,Mob§$good;43,100,-2,1,3,Mob§hit2|2|15|0|0|0|-|0|0|0|0|0|0"
    $two = Read-Combat "MOBEVENT|$rows" $true
    Check ($two.Fits -and $two.Hits.Count -eq 2 -and [object]::ReferenceEquals($two.Hits[0].Type,$two.Hits[1].Type)) 'two rows share one signature'
    foreach ($bad in ";$rows","$rows;",$rows.Replace(';',';;'),$rows.Replace('43,','39,'),$rows.Replace('|2|15','|2|x')) { Check (!(Read-Combat "MOBEVENT|$bad" $true).Fits) 'one bad row refuses the line' }
    $name = 'Ж'*120
    $row = "42,100,-2,1,3,$name§$good"
    $size = [Text.Encoding]::UTF8.GetByteCount($row) + 1
    $fit = [Math]::Floor((8192 - 36 + 1) / $size)
    Check ((Read-Combat ('MOBEVENT|' + ((@($row) * $fit) -join ';')) $true).Fits -and !(Read-Combat ('MOBEVENT|' + ((@($row) * ($fit+1)) -join ';')) $true).Fits) "8,192 framed bytes, $fit rows of $size"
    $inner = $csf.GetNestedType('CsfWire','NonPublic').GetMethod('InnerFits',$static)
    Check ($inner.Invoke($null,@(('MOBEVENT|' + 'x'*8157))) -and !$inner.Invoke($null,@(('MOBEVENT|' + 'x'*8158)))) 'the epoch gate stops a longer line before it is parsed'
}
function Test-Bytes113 {
    # One-way host output. Ten 48-row frames/s plus six single hits/s.
    # Both sides probe once/s, using 13 decimal digits on each clock.
    $run='a'*32
    $nonce='b'*32
    $before="MOBEPOCH|$run,9,3,40,$nonce|".Length
    $after='MOBEPOCH|0000000000000007|'.Length
    $old=0
    foreach ($n in 37,11) { $old+=$before+11+4*[Math]::Ceiling((3+$n*(66+14))/3) }
    $new=$after+11+4*[Math]::Ceiling((3+48*(47+14))/3)
    $hit="MOBHIT|1|42|75|100|-2|3`n".Length
    $verdict=[Text.Encoding]::UTF8.GetByteCount("MOBEVENT|42,100,-2,1,3,Mob§hitres|2|1|hit|15|0|60|10240`n")
    $link="ECHO|1000000000000`nECHOR|2000000000000`n".Length
    $setup="CSFTICKET|0000000000000007|$run|9|3|40|$nonce|5`n".Length
    $v112=10*$old+6*($before+$hit)
    $v113=10*$new+6*($after+$verdict)+$link
    Write-Host "MODEL host B/s 112=$v112 113=$v113 state=$old/$new per frame hit=$($before+$hit)/$($after+$verdict) link=0/$link setup=0/$setup"
    Check ($v113 -lt $v112 -and $new -eq 3945 -and $after -eq 26) 'framed host model'
}


$failed = 0
foreach ($test in 'Test-Admission113','Test-Core113','Test-Index113','Test-Routing113','Test-StateCodec113','Test-Probes113','Test-Binding113','Test-Combat113','Test-Bytes113') {
    try { & $test; Write-Host "PASS $test" }
    catch { $failed++; Write-Host "FAIL $test $_ $($_.ScriptStackTrace)" }
}
if ($failed) { throw "$failed groups failed, $script:passed113 passed" }
Write-Host "PASS Wire113 assertions=$script:passed113"
