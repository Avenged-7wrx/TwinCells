[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [switch]$Preview, [switch]$NoElevators)
# The 113 extension tail of HELLO and WELCOME, over the real framed readers, HandleLine and the patched CSF validators.
# TCP uses loopback sockets where the raw bytes matter. Steam is the recording bridge. No game, no Steam client.
# The story preview and the elevator switch are read once per process, so the driver runs itself again for each.
if ($Preview) { $env:TC_STORY_PREVIEW = '1' } else { Remove-Item Env:TC_STORY_PREVIEW -ErrorAction SilentlyContinue }
if ($NoElevators) { $env:COOP_SYNC_DISABLE_ELEVATORS = '1' } else { Remove-Item Env:COOP_SYNC_DISABLE_ELEVATORS -ErrorAction SilentlyContinue }
# The extensions this build ships. A batch that turns its token on adds its name here.
$shipped = @('Move2', 'LiftReq1', 'HitRes1', 'Recoil1', 'Cc1', 'Rooms1', 'JoinWait1', 'RunClock1')
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
foreach ($name in 'Newtonsoft.Json', 'MonoMod.RuntimeDetour', 'MonoMod.Utils', 'Mono.Cecil') {
    $null = [Reflection.Assembly]::LoadFrom("$RefDir/$name.dll")
}
$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @(
    "$PSScriptRoot/fixtures/TcpFixtureStream.cs", "$PSScriptRoot/fixtures/ReceiveProbeSink.cs"
) -References @("$RefDir/Serilog.dll", "$RefDir/0Harmony.dll")
$tcpStream = $helpers.GetType('TcpFixtureStream', $true)
$probe = $helpers.GetType('ReceiveProbeSink', $true)
$sink = [Activator]::CreateInstance($probe)
[Serilog.Log]::Logger = ([Serilog.LoggerConfiguration]::new()).MinimumLevel.Debug().WriteTo.Sink($sink).CreateLogger()
$sessionType.GetField('_log', $static).SetValue($null, [Serilog.Log]::Logger)

# Install every handshake hook in shipping order, without the presentation hooks that need a running game.
$hub = $assembly.GetType('TwinCells.Platform.HookHub', $true)
$module = $assembly.GetType('TwinCells.Platform.ModuleId', $true)
$reader = [IO.StreamReader]::new($assembly.GetManifestResourceStream('TwinCells.PatchMethods.tsv'))
try { $layout = $assembly.GetType('TwinCells.Platform.PatchCounterLayout', $true).GetMethod('Parse', $static).Invoke($null, @(, $reader.ReadToEnd().Split([char]10))) }
finally { $reader.Dispose() }
$assembly.GetType('TwinCells.Platform.PatchCounters', $true).GetMethod('Configure', $static).Invoke($null, @($layout, $false))
$fixes = $assembly.GetType('CoopSyncFixes', $true)
$csf = [HarmonyLib.Harmony]::new('local.deadcells.syncfixes.1')
$syncFixes = [Enum]::Parse($module, 'SyncFixes')
$first = [HarmonyLib.Priority]::First
$last = [HarmonyLib.Priority]::Last
$hub.GetMethod('Begin', $static).Invoke($null, @($syncFixes))
foreach ($name in 'InitializeJoinProtocol', 'InitializeWireEpoch') { $fixes.GetMethod($name, $static).Invoke($null, @($csf)) }
$hub::Patch($syncFixes, $csf, $nodeType.GetMethod('TryValidateHandshakeLine', $static), $hub::Prefix($fixes, 'RequireCinematicPresentation', $first))
foreach ($builder in 'BuildHelloLine', 'BuildWelcomeLine') {
    $hub::Patch($syncFixes, $csf, $nodeType.GetMethod($builder, $static), $null, $hub::Postfix($fixes, 'AdvertiseCinematicPresentation', $last))
}
$fixes.GetField('CineModuleInitialized', $static).SetValue($null, $true)
# With the switch the shipping entry point returns before it installs or advertises anything.
if ($NoElevators) { $fixes.GetMethod('InitializeExperimentalElevators', $static).Invoke($null, @($csf)) }
else {
    $fixes.GetMethod('InitializeElevatorProtocol', $static).Invoke($null, @($csf))
    $reject = $nodeType.GetMethod('RejectIncompatiblePeer', $instance)
    $hub::Patch($syncFixes, $csf, $reject, $null, $hub::Postfix($fixes, 'ObserveElevatorRideHandshake'))
    foreach ($builder in 'BuildHelloLine', 'BuildWelcomeLine') {
        $hub::Patch($syncFixes, $csf, $nodeType.GetMethod($builder, $static), $null, $hub::Postfix($fixes, 'AdvertiseElevatorRide', $last))
    }
    foreach ($name in 'ElevatorModuleInitialized', 'ElevatorRideInitialized') { $fixes.GetField($name, $static).SetValue($null, $true) }
}
$null = $hub.GetMethod('Commit', $static).Invoke($null, @($syncFixes))
$lobby = [Enum]::Parse($module, 'Lobby')
$hub.GetMethod('Begin', $static).Invoke($null, @($lobby))
$cap = $assembly.GetType('LobbyCap', $true)
$cap.GetMethod('Install', $static).Invoke($null, $null)
$null = $hub.GetMethod('Commit', $static).Invoke($null, @($lobby))
Assert-Value ($cap.GetField('Installed', $static).GetValue($null)) 'the LobbyCap prefix did not install'

$active = $sessionType.GetField('<NetRef>k__BackingField', $static)
$tcpPeer = $nodeType.GetNestedType('ClientConnection', $instance)
$steamPeer = $nodeType.GetNestedType('SteamClientConnection', $instance)
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$sessions = $fixes.GetField('ElevatorSessions', $static).GetValue($null)
$none = [Threading.CancellationToken]::None
$limit = [TimeSpan]::FromSeconds(5)
$ours = if ($Preview) { 'TwinCells-0.5.3-beta.1+story1r5' } else { 'TwinCells-0.5.3-beta.1' }
$other = if ($Preview) { 'TwinCells-0.5.3-beta.1' } else { 'TwinCells-0.5.3-beta.1+story1r5' }
$suffix = if ($NoElevators) { '+csf1.3a+csfcine1' } else { '+csf1.3a+csfcine1+csfelev1+csfelev2' }
$core = "113|$ours$suffix"

# The mechanism under test. Every name is looked up softly, so the base build reports each case instead of stopping here.
$rules = $assembly.GetType('TwinCells.Network.Extensions113')
$flag = $assembly.GetType('TwinCells.Network.Extension113')
$offerField = $nodeType.GetField('_extensionOffer', $instance)
$all ='Move2', 'HitRes1', 'Recoil1', 'Cc1', 'LiftReq1', 'Cue1', 'Vel1', 'Pose60', 'Rooms1', 'JoinWait1', 'RunClock1'
$tokens = '+move2', '+hitres1', '+recoil1', '+cc1', '+liftreq1', '+cue1', '+vel1', '+pose60', '+rooms1', '+joinwait1', '+runclock1'

function Set-Ready([string[]]$names) {
    if (!$rules) { if ($names.Count) { throw 'this build has no extension table' } else { return } }
    $rules.GetField('s_ready', $static).SetValue($null, 0)
    foreach ($name in $names) { $rules.GetMethod('MarkReady', $static).Invoke($null, @([Enum]::Parse($flag, $name))) }
}
$ownWelcome = $nodeType.GetMethod('BuildWelcomeLine', $static).CreateDelegate([Func[string]])
# The fixture allocates nodes without their constructor. Give each the offer the constructor would freeze.
function Set-Offer($node) {
    if ($rules) { $offerField.SetValue($node, $rules.GetMethod('Offer', $static).Invoke($null, @($ownWelcome))) }
    return $node
}
function Add-Peer($server, [bool]$steam, [int]$id, $socket = $null) {
    if ($steam) {
        $peer = [Activator]::CreateInstance($steamPeer, @([Steamworks.CSteamID]::new([uint64](200 + $id)), $id))
        $nodeType.GetField('_steamClients', $instance).GetValue($server).Add($id, $peer)
        return $peer
    }
    if ($socket) { $peer = [Activator]::CreateInstance($tcpPeer, @($socket, $id)) }
    else {
        $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tcpPeer)
        $wire = $tcpStream::Create()
        $wire.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
        $tcpPeer.GetField('<Stream>k__BackingField', $instance).SetValue($peer, $wire)
        $tcpPeer.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, $id)
        $tcpPeer.GetField('<SendLock>k__BackingField', $instance).SetValue($peer, [Threading.SemaphoreSlim]::new(1, 1))
        # Disposing the seat closes its socket object.
        $tcpPeer.GetField('<Client>k__BackingField', $instance).SetValue($peer, [Net.Sockets.TcpClient]::new())
        foreach ($name in 'TcpWrites', 'WorldWrites') {
            $field = $tcpPeer.GetField($name, $instance)
            $field.SetValue($peer, [Activator]::CreateInstance($field.FieldType, $true))
        }
        Initialize-TestTcpReceive $peer
    }
    $nodeType.GetField('_clients', $instance).GetValue($server).Add($id, $peer)
    return $peer
}
function New-Host([bool]$steam) {
    $server = Set-Offer (New-TestServer)
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($server, $steam)
    return $server
}
function New-Guest([bool]$steam) {
    $guest = Set-Offer (New-Client $steam)
    $nodeType.GetField('_firstWelcomeLine', $instance).SetValue($guest, $null)
    if ($steam) {
        $bridgeField.SetValue($guest, [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType))
        $nodeType.GetField('_steamHostId', $instance).SetValue($guest, [Steamworks.CSteamID]::new(101UL))
    } else {
        $nodeType.GetField('_stream', $instance).SetValue($guest, $tcpStream::Create())
        $nodeType.GetField('_sendLock', $instance).SetValue($guest, [Threading.SemaphoreSlim]::new(1, 1))
    }
    return $guest
}
function Apply-Wire($node, [bool]$steam, [string[]]$lines, $peer, [int]$sender) {
    $active.SetValue($null, $node)
    $probe::Feed($node, $steam, (($lines -join "`n") + "`n"), $peer, $sender)
    while ($null -ne $nodeType.GetMethod('RunOneReceive', $instance).Invoke($node, @($false))) {}
}
function Test-Supports($node, [int]$id, [string]$name) {
    $nodeType.GetMethod('PeerSupports', $instance).Invoke($node, @($id, [Enum]::Parse($flag, $name)))
}
function Test-AllSupport($node, [string]$name, [int]$except = 0) {
    $nodeType.GetMethod('AllPeersSupport', $instance).Invoke($node, @([Enum]::Parse($flag, $name), $except))
}
function Read-Set($node, [int]$id) { @($all | Where-Object { Test-Supports $node $id $_ }) -join ',' }

# One handshake line into one seat. Accepted means exactly what gameplay sees: a completed host seat or a guest WELCOME.
function Invoke-Handshake([bool]$steam, [string]$seat, [string]$identity) {
    $sink.Lines.Clear()
    $peer = $null
    if ($seat -eq 'host') {
        $node = New-Host $steam
        $peer = Add-Peer $node $steam 2
        Apply-Wire $node $steam @("HELLO|$identity") $peer 2
        $accepted = $peer.HandshakeComplete
    } else {
        $node = New-Guest $steam
        Apply-Wire $node $steam @("WELCOME|$identity") $null 1
        $accepted = $nodeType.GetField('_pairWelcome', $instance).GetValue($node)
    }
    [pscustomobject]@{ Node = $node; Peer = $peer; Id = $(if ($peer) { 2 } else { 1 }); Accepted = $accepted
        Shown = $nodeType.GetField('_peerRefusalShown', $instance).GetValue($node); Log = $sink.Lines.ToArray() }
}
function Test-EachSeat([scriptblock]$body) {
    foreach ($steam in $false, $true) { foreach ($seat in 'host', 'guest') { & $body $steam $seat "steam=$steam seat=$seat" } }
}
function Assert-Accepted([string]$identity, [string]$label, [string]$agreed) {
    Test-EachSeat {
        param($steam, $seat, $where)
        $result = Invoke-Handshake $steam $seat $identity
        Assert-Value ($result.Accepted -and !$result.Shown) "$label refused, $where"
        if ($rules) { Assert-Value ((Read-Set $result.Node $result.Id) -ceq $agreed) "$label agreed '$(Read-Set $result.Node $result.Id)' instead of '$agreed', $where" }
        # The capability observers after the validator still see the line as received.
        if ($seat -eq 'guest' -and !$NoElevators) {
            $elevator = $null
            Assert-Value ($sessions.TryGetValue($result.Node, [ref]$elevator)) "$label lost the elevator session"
            Assert-Value ($elevator.RemoteRide -eq $identity.Contains('+csfelev2')) "$label changed the optional +csfelev2 capture, $where"
        }
    }
}
# `shown` is what the refused player reads beside the product build, when the case is about one extension.
function Assert-Refused([string]$identity, [string]$label, [string]$protocol = '113', [string]$kind = 'other-twincells-build', [string]$shown) {
    Test-EachSeat {
        param($steam, $seat, $where)
        $result = Invoke-Handshake $steam $seat $identity
        Assert-Value (!$result.Accepted -and $result.Shown -eq 1) "$label admitted or silent, $where"
        $stage = if (!$steam) { 'tcp' } elseif ($seat -eq 'host') { 'steam-hello-host' } else { 'steam-welcome-guest' }
        $side = if ($seat -eq 'host') { 'host' } else { 'client' }
        $notice = @($result.Log | Where-Object { $_ -clike "?TwinCells.Compat? Refused peer: side=$side kind=$kind remoteProtocol=$protocol *stage=$stage" })
        Assert-Value ($notice.Count -eq 1) "$label did not use the incompatible-build notice, $where"
        if ($rules) { Assert-Value ((Read-Set $result.Node $result.Id) -ceq '') "$label stored a set, $where" }
        if ($shown) {
            $notice = $sessionType.GetField('_pendingRefusal', $static).GetValue($null)
            $text = $notice.GetType().GetField('Detail', $instance).GetValue($notice)
            $expected = if ($seat -eq 'host') { "Refused: $ours$shown (p113)   You: $ours (p113)" }
                else { "Other player: $ours$shown (protocol 113). You: $ours (protocol 113)." }
            Assert-Value ($text -ceq $expected) "$label told the player '$text', $where"
        }
    }
}

function Open-Loopback([scriptblock]$body) {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $far = [Net.Sockets.TcpClient]::new()
    $near = $null
    try {
        $listener.Start()
        $far.Connect([Net.IPAddress]::Loopback, $listener.LocalEndpoint.Port)
        $near = $listener.AcceptTcpClient()
        & $body $near $far
    } finally {
        if ($near) { $near.Dispose() }
        $far.Dispose()
        $listener.Stop()
    }
}
# Raw frame including the line feed.
function Read-Frame([Net.Sockets.TcpClient]$socket) {
    $socket.ReceiveTimeout = 5000
    $bytes = [Collections.Generic.List[byte]]::new()
    do {
        $value = $socket.GetStream().ReadByte()
        if ($value -lt 0) { throw 'connection closed before a line feed' }
        $bytes.Add([byte]$value)
    } while ($value -ne 10)
    return [Text.Encoding]::UTF8.GetString($bytes.ToArray())
}
function Wait-Until([scriptblock]$condition, [string]$reason, [int]$ms = 5000) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    while (!(& $condition)) {
        if ($elapsed.ElapsedMilliseconds -gt $ms) { throw "restart ingress: $reason" }
        Start-Sleep -Milliseconds 5
    }
}
# What each seat really writes on each transport. The guest HELLO goes through both connect loops.
function Read-Offers {
    $offers = [ordered]@{}
    Open-Loopback {
        param($near, $far)
        $server = New-Host $false
        $active.SetValue($null, $server)
        $peer = Add-Peer $server $false 2 $near
        $send = $nodeType.GetMethod('SendJoinWelcome', $instance).Invoke($server, @($peer, $none))
        $offers['tcp WELCOME'] = Read-Frame $far
        Assert-Value ($send.WaitAsync($limit).GetAwaiter().GetResult()) 'TCP WELCOME write failed'
    }
    $server = New-Host $true
    $active.SetValue($null, $server)
    $peer = Add-Peer $server $true 2
    $send = $nodeType.GetMethod('SendJoinWelcome', $instance).Invoke($server, @($peer, $none))
    Assert-Value ($send.WaitAsync($limit).GetAwaiter().GetResult()) 'Steam WELCOME write failed'
    $offers['steam WELCOME'] = $bridgeField.GetValue($server).Delivered[0].Substring(4) + "`n"

    # The real constructor runs the real connect loop against a loopback listener.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $active.SetValue($null, $null)
    $guest = $nodeType.GetMethod('CreateClient', $static).Invoke($null, @([Serilog.Log]::Logger, $listener.LocalEndpoint))
    try {
        $accept = $listener.AcceptTcpClientAsync()
        $socket = $accept.WaitAsync($limit).GetAwaiter().GetResult()
        try {
            # On a busy PC the keep-alive loop can write its PING first.
            do { $offers['tcp HELLO'] = Read-Frame $socket } while ($offers['tcp HELLO'] -like 'PING*')
        } finally { $socket.Dispose() }
    } finally { $guest.Dispose(); $listener.Stop() }

    $guest = New-Guest $true
    $cancel = [Threading.CancellationTokenSource]::new()
    $loop = $nodeType.GetMethod('ConnectWithRetrySteamBridgeAsync', $instance).Invoke($guest, @($cancel.Token))
    try {
        $wire = $bridgeField.GetValue($guest)
        Wait-Until { $wire.Delivered.Count -gt 0 } 'no Steam HELLO'
        $offers['steam HELLO'] = $wire.Delivered[0].Substring(4) + "`n"
    } finally { $cancel.Cancel(); $current.SetValue($null, $null) }
    return $offers
}

function Test-Table {
    $table = $rules.GetField('Table', $static).GetValue($null)
    $needs = 'None', 'Move2', 'HitRes1', 'Recoil1', 'None', 'Cc1', 'None', 'Vel1', 'None', 'None', 'None'
    Assert-Value ($table.Count -eq 11) 'expected the eleven extensions of the spec table'
    for ($i = 0; $i -lt $table.Count; $i++) {
        $row = $table[$i]
        Assert-Value ("$($row.Item1)" -ceq $all[$i] -and $row.Item2 -ceq $tokens[$i] -and $row.Item3 -eq ($i -lt 4) -and "$($row.Item4)" -ceq $needs[$i]) "table row $i"
        Assert-Value ($row.Item5 -ceq $(if ($all[$i] -eq 'LiftReq1') { '+csfelev1' } else { '' })) "table row $i base token"
        Assert-Value ([int]$row.Item1 -eq (1 -shl $i) -and [int]$row.Item4 -lt (1 -shl $i)) "row $i needs a later row"
    }
    # Every token together with the longest identity still fits. This is what keeps the writer's cap unreachable.
    Set-Ready $all
    $longest = $rules.GetMethod('Append', $static).Invoke($null, @("WELCOME|113|TwinCells-0.5.3-beta.1+story1r5$suffix`n", [Enum]::Parse($flag, ($all -join ','))))
    Assert-Value ([Text.Encoding]::UTF8.GetByteCount($longest) -lt 256) 'the full tail is close to the frame cap'
}

function Test-Shipped {
    # This driver installs only the handshake hooks, so it reads the MarkReady calls of every module from the DLL itself.
    if ($rules) {
        $calls = $probe113::ReadyCalls($assembly.Location)
        $found = @($calls | ForEach-Object { "$([Enum]::ToObject($flag, [int]$_.Split(' ')[0]))" -split ', ' } | Sort-Object -Unique) -join ','
        Assert-Value ($found -ceq (@($shipped | Sort-Object) -join ',')) "this build turns on '$found', expected '$($shipped -join ',')': $($calls -join '; ')"
    }
    Set-Ready $shipped
    $tail = @($all | Where-Object { $_ -in $shipped -and !($NoElevators -and $_ -eq 'LiftReq1') } | ForEach-Object { $tokens[$all.IndexOf($_)] }) -join ''
    $offers = Read-Offers
    foreach ($name in 'tcp HELLO', 'steam HELLO', 'tcp WELCOME', 'steam WELCOME') {
        Assert-Value ($offers[$name] -ceq "$($name.Substring($name.IndexOf(' ') + 1))|$core$tail`n") "$name bytes changed: $($offers[$name])"
    }
    Set-Ready @()
    Assert-Accepted $core 'a line without extensions' ''
    if (!$NoElevators) { Assert-Accepted "113|$ours+csf1.3a+csfcine1+csfelev1" 'a line without the optional ride token' '' }
}

function Test-NoElevators {
    # Two players with the elevator module off do connect, without +csfelev1. +liftreq1 has nothing to build on there.
    Set-Ready 'LiftReq1', 'Vel1'
    $offers = Read-Offers
    foreach ($name in $offers.Keys) { Assert-Value ($offers[$name].EndsWith("+csfcine1+vel1`n")) "$name offered $($offers[$name])" }
    Assert-Accepted "$core+vel1" 'an extension that needs no elevators' 'Vel1'
    foreach ($ready in @(), @('LiftReq1', 'Vel1')) {
        Set-Ready $ready
        Assert-Refused "$core+liftreq1" "a lift request without the elevator protocol (ready=$($ready.Count))" -shown '+liftreq1'
    }
    Assert-Refused "113|$ours+csf1.3a+csfcine1+csfelev1+liftreq1" 'a peer with the elevator module on'
}

function Test-Writer {
    # Ready order does not matter. The wire order is the table order, after every existing suffix.
    Set-Ready 'Pose60', 'LiftReq1', 'Vel1', 'HitRes1', 'Move2'
    $offers = Read-Offers
    foreach ($name in $offers.Keys) {
        Assert-Value ($offers[$name] -ceq "$($name.Substring($name.IndexOf(' ') + 1))|$core+move2+hitres1+liftreq1+vel1+pose60`n") "$name tail: $($offers[$name])"
    }
    Assert-Accepted "$core+move2+hitres1+liftreq1+vel1+pose60" 'an identical offer' 'Move2,HitRes1,LiftReq1,Vel1,Pose60'
    # An extension without its prerequisite is not offered at all.
    foreach ($case in @(@('HitRes1'), ''), @(@('Recoil1', 'Move2'), '+move2'), @(@('Pose60'), ''), @(@('Cue1', 'Vel1'), '+vel1'), @(@('Cc1', 'Recoil1', 'HitRes1', 'Move2', 'Cue1'), '+move2+hitres1+recoil1+cc1+cue1')) {
        Set-Ready $case[0]
        $line = $nodeType.GetMethod('HelloOffer', $instance).Invoke((New-Guest $false), $null)
        Assert-Value ($line -ceq "HELLO|$core$($case[1])`n") "ready $($case[0]) offered $line"
    }
}

function Test-Withdraw {
    # A handler that switched itself off is gone from the next session, with everything built on it. A running session
    # keeps the offer its peer has already seen.
    $withdraw = $rules.GetMethod('Withdraw', $static)
    Assert-Value ($withdraw) 'a tripped handler has no way to take its token back'
    $offer = $nodeType.GetMethod('HelloOffer', $instance)
    Set-Ready 'Move2', 'LiftReq1', 'Vel1', 'Pose60'
    $running = New-Guest $false
    $withdraw.Invoke($null, @([Enum]::Parse($flag, 'LiftReq1')))
    Assert-Value ($offer.Invoke((New-Guest $false), $null) -ceq "HELLO|$core+move2+vel1+pose60`n") 'a withdrawn token is still offered'
    $withdraw.Invoke($null, @([Enum]::Parse($flag, 'Vel1')))
    Assert-Value ($offer.Invoke((New-Guest $false), $null) -ceq "HELLO|$core+move2`n") 'a token outlived its withdrawn prerequisite'
    Assert-Value ($offer.Invoke($running, $null) -ceq "HELLO|$core+move2+liftreq1+vel1+pose60`n") 'the running session changed its offer'
}

function Test-Optional {
    # A recognized optional token needs no local receiver. The intersection is what the connection may use.
    Set-Ready @()
    Assert-Accepted "$core+vel1" 'an optional token with the local receiver off' ''
    Assert-Accepted "$core+liftreq1+vel1+pose60" 'three optional tokens with the local receivers off' ''
    Set-Ready 'LiftReq1', 'Vel1'
    Assert-Accepted $core 'a peer without optional extensions' ''
    Assert-Accepted "$core+vel1+pose60" 'overlapping optional sets' 'Vel1'
    Assert-Accepted "113|$ours+csf1.3a+csfcine1+csfelev1+liftreq1" 'a tail without the optional ride token' 'LiftReq1'
}

function Test-Malformed {
    foreach ($ready in @(), $all) {
        Set-Ready $ready
        $valid = if ($ready.Count) { $tokens -join '' } else { '' }
        $tail = if ($ready.Count) { '+move2+hitres1+recoil1+cc1' } else { '' }
        $cases = [ordered]@{
            'partial token' = "$core$tail+vel"; 'partial first token' = "$core+mov$valid"; 'bare plus' = "$core$valid+"
            'longer token' = "$core${valid}0"; 'repeated token' = "$core$tail+vel1+vel1"
            'repeated tail' = "$core$tail+vel1+pose60+vel1+pose60"; 'misordered tail' = "$core$tail+pose60+vel1"
            'unknown token' = "$core$valid+ext9"; 'unknown before the tail' = "$core+ext9$tail+vel1"; 'unknown inside the tail' = "$core$tail+vel1+ext9+pose60"
            'other case' = "$core$tail+VEL1"; 'tail before the suffix' = "113|$ours$tail+vel1$suffix"
            'token inside the suffix' = "113|$ours+csf1.3a+vel1+csfcine1+csfelev1+csfelev2"
            'space before the tail' = "$core $tail+vel1"
            'missing cinematic capability' = "113|$ours+csf1.3a+csfelev1+csfelev2$tail+vel1"
            'missing elevator capability' = "113|$ours+csf1.3a+csfcine1+csfelev2$tail+vel1"; 'other build' = "113|TwinCells-0.5.1-beta.1$suffix$tail+vel1"
            'other preview choice' = "113|$other$suffix$tail+vel1"
        }
        foreach ($name in $cases.Keys) { Assert-Refused $cases[$name] "$name (ready=$($ready.Count))" }
        # The bare product build of our own protocol means that part 19 does not run on the other side (FIX52).
        Assert-Refused "113|$ours+csfcine1+csfelev1+csfelev2$tail+vel1" 'missing base capability' '113' 'core-unavailable'
        # These two lose the three-field shape or the number, so the notice cannot name the build.
        Assert-Refused "$core$valid|+vel1" 'fourth field' '0' 'unknown'
        Assert-Refused "113$tail+vel1|$ours$suffix" 'tail in the protocol field' '0' 'unknown'
    }
}

function Test-Required {
    # Both directions must name the same mandatory set, whichever side has the extra one.
    # The notice names the one that differs. Every other capability is the same on both sides.
    foreach ($case in @(@('Move2'), '', ' (-move2)'), @(@(), '+move2', '+move2'), @(@('Move2', 'HitRes1'), '+move2', ' (-hitres1)'),
            @(@('Move2'), '+move2+hitres1', '+hitres1'), @(@('Move2', 'Vel1'), '+vel1', ' (-move2)')) {
        Set-Ready $case[0]
        Assert-Refused "$core$($case[1])" "local [$($case[0])] against $($case[1])" -shown $case[2]
    }
    # Prerequisites hold on their own, also when both sides name the same incomplete set or the token is optional.
    Set-Ready 'Move2', 'HitRes1', 'Recoil1', 'Cc1', 'Vel1', 'Pose60'
    foreach ($bad in '+move2+hitres1+recoil1+cc1+pose60', '+hitres1+recoil1+cc1', '+move2+recoil1+cc1', '+cc1') { Assert-Refused "$core$bad" "missing prerequisite in $bad" }
    Set-Ready @()
    Assert-Refused "$core+pose60" 'optional token without its prerequisite' -shown '+pose60'
    Assert-Refused "$core+cue1" 'cue without the combat profile' -shown '+cue1'
    Set-Ready 'Move2', 'HitRes1', 'Recoil1', 'Cc1', 'Cue1'
    Assert-Accepted "$core+move2+hitres1+recoil1+cc1" 'the full combat profile without the cue' 'Move2,HitRes1,Recoil1,Cc1'
}

function Test-Old112 {
    foreach ($ready in @(), $all) {
        Set-Ready $ready
        foreach ($tail in '', '+move2', '+vel1', ($tokens -join ''), '+vel1+move2') {
            Assert-Refused "112|$ours$suffix$tail" "112 with '$tail' (ready=$($ready.Count))" '112'
        }
    }
}

function Test-Cap {
    # The frame limit counts the line feed. 512 bytes are still read, one more is refused before any parsing.
    Set-Ready 'Vel1'
    $strip = $rules.GetMethod('Strip', $static)
    foreach ($size in 511, 512) {
        foreach ($steam in $false, $true) { foreach ($tag in 'HELLO', 'WELCOME') {
            $field = ("$tag|$core".PadRight($size - 5, 'x') + '+vel1').Substring($tag.Length + 1)
            $result = Invoke-Handshake $steam $(if ($tag -eq 'HELLO') { 'host' } else { 'guest' }) $field
            Assert-Value (!$result.Accepted) "$tag of $($size + 1) framed bytes, steam=$steam"
            if ($size -eq 511) { Assert-Value ($result.Shown -eq 1) "$tag at the limit was not read, steam=$steam" }
        } }
        $line = "HELLO|$core".PadRight($size - 5, 'x') + '+vel1'
        $argument = @($line)
        $set = $strip.Invoke($null, $argument)
        Assert-Value (("$set" -ceq 'Vel1') -eq ($size -eq 511) -and ($argument[0] -ceq $line) -eq ($size -eq 512)) "reader cap at $($size + 1) framed bytes"
    }
    # An offer that would not fit is not made, and then the line and the frozen set agree on that.
    $offer = $rules.GetMethod('Offer', $static)
    $fits = 'WELCOME|113|'.PadRight(506, 'x') + "`n"
    Assert-Value ("$($offer.Invoke($null, @([Func[string]]{ $fits })))" -ceq 'Vel1') '512 framed bytes with the tail were not offered'
    Assert-Value ("$($offer.Invoke($null, @([Func[string]]{ "x$fits" })))" -ceq 'None') 'an offer beyond 512 framed bytes'
}

function Test-FramedWelcome {
    # Two reader-side checks validate the kept WELCOME before the game thread sees it.
    Set-Ready 'Move2'
    foreach ($steam in $false, $true) { foreach ($tail in '+move2', '') {
        $guest = New-Guest $steam
        $probe::Feed($guest, $steam, "WELCOME|$core$tail`nRESTART|baseline|0|0|0`n", $null, 1)
        $framed = $nodeType.GetField('_pairWelcomeFramed', $instance).GetValue($guest)
        $received = $nodeType.GetField('_clientBaselineReceived', $instance).GetValue($guest)
        $label = "steam=$steam tail='$tail'"
        Assert-Value ($framed -eq [bool]$tail) "PAIR admission on the reader, $label"
        Assert-Value ($received -eq [int][bool]$tail) "baseline admission on the reader, $label"
        Assert-Value (!$nodeType.GetField('_pairWelcome', $instance).GetValue($guest)) 'the reader ran the game-thread step'
        # The host may close before the queued WELCOME runs. The kept line still gives the refusal, once.
        $nodeType.GetMethod('ShowUnhandledWelcomeRefusal', $instance).Invoke($guest, $null)
        Assert-Value ($nodeType.GetField('_peerRefusalShown', $instance).GetValue($guest) -eq [int](!$tail)) "kept WELCOME refusal, $label"
    } }
}

function Test-FullLobby {
    # LobbyCap answers a surplus guest from the host's own WELCOME. It must stay "lobby full", not "other version".
    Set-Ready 'Move2', 'LiftReq1'
    $server = New-Host $false
    $seated = Add-Peer $server $false 2
    $null = $seated.TryCompleteHandshake()
    $extra = Add-Peer $server $false 3
    $active.SetValue($null, $server)
    $send = $nodeType.GetMethod('SendJoinWelcome', $instance).Invoke($server, @($extra, $none))
    Assert-Value ($send.WaitAsync($limit).GetAwaiter().GetResult()) 'full-lobby write failed'
    $line = $extra.Stream.Lines.ToArray()[0]
    Assert-Value ($line -clike 'WELCOME|0|LOBBY FULL*' -and $line.EndsWith('+csfelev2+move2+liftreq1')) "full-lobby line $line"
    foreach ($ready in @(), @('Move2', 'LiftReq1')) {
        Set-Ready $ready
        $sink.Lines.Clear()
        $guest = New-Guest $false
        Apply-Wire $guest $false @($line) $null 1
        Assert-Value (!$nodeType.GetField('_pairWelcome', $instance).GetValue($guest)) 'full lobby admitted the guest'
        Assert-Value (@($sink.Lines -clike '*protocol 0 is incompatible with 113*LOBBY FULL*').Count -eq 1 -and
            !@($sink.Lines -clike '*Refused peer:*').Count) "full lobby became a version refusal (ready=$($ready.Count))"
    }
}

function Test-Unavailable {
    # How a required batch refuses everyone when its handler did not install, also when the partner failed the same way:
    # CoopSyncFixes.WireOperational, which a running game asks for every HELLO and WELCOME.
    $run = $assembly.GetType('TwinCells.Platform.ModuleHost', $true).GetField('s_run', $static)
    $health = $nodeType.GetField('WireOperational', $static)
    $state = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($run.FieldType)
    $run.FieldType.GetField('Switches', $instance).SetValue($state,
        $assembly.GetType('TwinCells.Platform.SwitchTable', $true).GetMethod('ReadProcess', $static).Invoke($null, $null))
    $before = $run.GetValue($null), $health.GetValue($null)
    try {
        $run.SetValue($null, $state)
        foreach ($ready in $true, $false) {
            $health.SetValue($null, $(if ($ready) { [Func[bool]]{ $true } } else { [Func[bool]]{ $false } }))
            Test-EachSeat {
                param($steam, $seat, $where)
                Assert-Value ((Invoke-Handshake $steam $seat $core).Accepted -eq $ready) "two equal offers with operational=$ready, $where"
            }
        }
    } finally { $run.SetValue($null, $before[0]); $health.SetValue($null, $before[1]) }
}

function Test-Log {
    # One line per handshake names what both sides offered and what is in effect. A repeated handshake is silent.
    Set-Ready 'Move2', 'LiftReq1', 'Vel1'
    foreach ($steam in $false, $true) { foreach ($seat in 'host', 'guest') {
        $label = "steam=$steam seat=$seat"
        $tag = if ($seat -eq 'host') { 'HELLO' } else { 'WELCOME' }
        $node = if ($seat -eq 'host') { New-Host $steam } else { New-Guest $steam }
        $peer = if ($seat -eq 'host') { Add-Peer $node $steam 2 } else { $null }
        $id = if ($seat -eq 'host') { 2 } else { 1 }
        $sink.Lines.Clear()
        foreach ($tail in '+move2+vel1+pose60', '+move2+vel1+pose60', '+move2') { Apply-Wire $node $steam @("$tag|$core$tail") $peer $id }
        $told = @($sink.Lines.ToArray() | Where-Object { $_ -clike '*NetNode* Extensions with seat*' })
        $want = @("Extensions with seat ${id}: own=+move2+liftreq1+vel1 peer=+move2+vel1+pose60 active=+move2+vel1",
            "Extensions with seat ${id}: own=+move2+liftreq1+vel1 peer=+move2 active=+move2")
        Assert-Value ($told.Count -eq 2 -and $told[0].EndsWith($want[0]) -and $told[1].EndsWith($want[1])) "$label logged: $($told -join ' / ')"
    } }
    Set-Ready @()
    $quiet = @((Invoke-Handshake $false 'host' $core).Log | Where-Object { $_ -clike '*Extensions with seat 2: own=- peer=- active=-' })
    Assert-Value ($quiet.Count -eq 1) 'a handshake without extensions left no line'
    $refused = @((Invoke-Handshake $false 'host' "$core+move2").Log | Where-Object { $_ -clike '*Extensions with seat*' })
    Assert-Value (!$refused.Count) 'a refused handshake logged an agreement'
    # The startup line prints the stamp of its own DLL. A -NoCommitStamp build has only the version there, which every
    # candidate shares, so stamp a copy with a commit and let it write the line.
    $built = (Get-Content -Raw "$Build/build.json" | ConvertFrom-Json).informationalVersion
    $with = [Mono.Cecil.ReaderParameters]::new()
    $with.AssemblyResolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
    $with.AssemblyResolver.AddSearchDirectory($RefDir)
    foreach ($stamp in $built, '9.8.7-rc.6+0123abc') {
        $copy = Join-Path ([IO.Directory]::CreateTempSubdirectory('tc-stamp-')) 'TwinCells.dll'
        $file = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $Build 'mod/TwinCells/TwinCells.dll'), $with)
        try {
            $row = $file.Assembly.CustomAttributes | Where-Object { $_.AttributeType.Name -eq 'AssemblyInformationalVersionAttribute' }
            Assert-Value ($row.ConstructorArguments[0].Value -ceq $built) "the DLL is stamped $($row.ConstructorArguments[0].Value), the build is $built"
            $row.ConstructorArguments[0] = [Mono.Cecil.CustomAttributeArgument]::new($row.ConstructorArguments[0].Type, $stamp)
            $file.Write($copy)
        } finally { $file.Dispose() }
        $gate = [Runtime.Loader.AssemblyLoadContext]::new('stamped').LoadFromAssemblyPath($copy).GetType('TwinCells.Startup.StartupGate', $true)
        $first = [Activator]::CreateInstance($probe)
        $first.Stop = $true
        try { $null = $gate.GetMethod('Run', $static).Invoke($null, @([Serilog.LoggerConfiguration]::new().AuditTo.Sink($first).CreateLogger())) } catch { }
        $told = @($first.Lines.ToArray())
        Assert-Value ($told.Count -eq 1 -and $told[0] -clike "*TwinCells $stamp protocol=113 build=*") "the startup line of $stamp is: $($told -join ' / ')"
    }
}

function Test-HostState {
    foreach ($steam in $false, $true) {
        $label = "steam=$steam"
        Set-Ready 'Move2', 'LiftReq1', 'Vel1'
        $server = New-Host $steam
        $peer = Add-Peer $server $steam 2
        Assert-Value ((Read-Set $server 2) -ceq '' -and !(Test-AllSupport $server 'Move2')) "a seat before HELLO, $label"
        Apply-Wire $server $steam @("HELLO|$core+move2+liftreq1+vel1") $peer 2
        Assert-Value ((Read-Set $server 2) -ceq 'Move2,LiftReq1,Vel1' -and (Test-AllSupport $server 'Vel1')) "accepted set, $label"
        Assert-Value ((Read-Set $server 1) -ceq '' -and (Read-Set $server 3) -ceq '' -and (Read-Set $server 0) -ceq '') "a set for an empty seat, $label"
        # The Steam account can come back on the same record. Its newest HELLO describes the process that runs now.
        Apply-Wire $server $steam @("HELLO|$core+move2+vel1") $peer 2
        Assert-Value ((Read-Set $server 2) -ceq 'Move2,Vel1') "a repeated HELLO kept the old set, $label"
        # A handler that becomes ready later cannot change what this session offered.
        Set-Ready 'Move2', 'LiftReq1', 'Cue1', 'Vel1', 'Pose60', 'HitRes1', 'Recoil1', 'Cc1'
        Assert-Value ($nodeType.GetMethod('WelcomeOffer', $instance).Invoke($server, $null) -ceq "WELCOME|$core+move2+liftreq1+vel1`n") "the session offer moved, $label"
        Set-Ready 'Move2', 'LiftReq1', 'Vel1'

        # Disconnect, then a replacement in the same seat.
        $active.SetValue($null, $server)
        $nodeType.GetField('_usedClientIds', $instance).GetValue($server).Add(2) | Out-Null
        $cleanup = $nodeType.GetMethod($(if ($steam) { 'CleanupHostSteamClient' } else { 'CleanupHostClient' }), $instance)
        $cleanup.Invoke($server, @($peer))
        Wait-Until { !$nodeType.GetField($(if ($steam) { '_steamClients' } else { '_clients' }), $instance).GetValue($server).ContainsKey(2) } "seat was not released, $label"
        Assert-Value ((Read-Set $server 2) -ceq '' -and !(Test-AllSupport $server 'Move2')) "a departed seat kept its set, $label"
        Assert-Value (!$peer.GetType().GetMethod('Supports', $instance).Invoke($peer, @([Enum]::Parse($flag, 'Move2')))) "the retired connection still answers, $label"
        $next = Add-Peer $server $steam 2
        Assert-Value ((Read-Set $server 2) -ceq '') "the replacement inherited a set, $label"
        Apply-Wire $server $steam @("HELLO|$core+move2") $next 2
        Assert-Value ($next.HandshakeComplete -and (Read-Set $server 2) -ceq 'Move2') "the replacement's own set, $label"
        # A refused HELLO never leaves a set behind.
        $server = New-Host $steam
        $peer = Add-Peer $server $steam 2
        Apply-Wire $server $steam @("HELLO|$core+vel1") $peer 2
        Assert-Value (!$peer.HandshakeComplete -and [int]$peer.GetType().GetField('Extensions', $instance).GetValue($peer) -eq 0) "refused HELLO stored a set, $label"
        # A new session starts from nothing, also after it was a guest.
        $current.SetValue($null, $null)
        Assert-Value ((Read-Set (New-Host $steam) 2) -ceq '') "a new host session, $label"
    }
}

function Test-GuestState {
    foreach ($steam in $false, $true) {
        $label = "steam=$steam"
        Set-Ready 'Move2', 'LiftReq1', 'Vel1'
        foreach ($end in 'CleanupClient', 'Dispose') {
            $guest = New-Guest $steam
            Assert-Value ((Read-Set $guest 1) -ceq '' -and !(Test-AllSupport $guest 'Move2')) "a guest before WELCOME, $label"
            Apply-Wire $guest $steam @("WELCOME|$core+move2+liftreq1") $null 1
            Assert-Value ((Read-Set $guest 1) -ceq 'Move2,LiftReq1' -and (Test-AllSupport $guest 'LiftReq1') -and !(Test-AllSupport $guest 'Vel1')) "the host's set, $label"
            Assert-Value ((Read-Set $guest 2) -ceq '' -and (Read-Set $guest 3) -ceq '') "a guest asked about another guest, $label"
            # Steam answers every HELLO retry with a WELCOME. A replaced host process on the link is a new handshake.
            Apply-Wire $guest $steam @("WELCOME|$core+move2") $null 1
            Assert-Value ((Read-Set $guest 1) -ceq 'Move2') "a repeated WELCOME kept the old set, $label"
            if ($end -eq 'Dispose') {
                foreach ($name in '_hostCacheSync', '_clientsLock', '_clients', '_steamClients', '_steamClientIdsBySteam', '_usedClientIds', '_lifecycle',
                        '_cachedHostLevelSeedsByLevelId', '_cachedHostLevelGraphsByLevelId') {
                    $field = $nodeType.GetField($name, $instance)
                    $field.SetValue($guest, $(if ($name -eq '_lifecycle') { $field.FieldType.GetConstructors($instance)[0].Invoke(@('fixture')) } else { [Activator]::CreateInstance($field.FieldType, $true) }))
                }
                $bridgeField.SetValue($guest, $null)
                $guest.Dispose()
            } else { $nodeType.GetMethod($end, $instance).Invoke($guest, $null) }
            Assert-Value ((Read-Set $guest 1) -ceq '' -and !(Test-AllSupport $guest 'Move2')) "$end kept the set, $label"
        }
        $current.SetValue($null, $null)
        Assert-Value ((Read-Set (New-Guest $steam) 1) -ceq '') "a reconnected guest inherited a set, $label"
    }
}

function Test-Queries {
    foreach ($steam in $false, $true) {
        $label = "steam=$steam"
        Set-Ready 'LiftReq1', 'Vel1', 'Pose60'
        $server = New-Host $steam
        $active.SetValue($null, $server)
        Assert-Value (!(Test-AllSupport $server 'Vel1')) "no recipients, $label"
        # LobbyCap admits one guest. Fill the table directly, the queries must hold for the three seats it has.
        $peers = foreach ($id in 2, 3, 4) { Add-Peer $server $steam $id }
        $remember = $nodeType.GetMethod('RememberExtensions', $instance)
        $remember.Invoke($server, @("HELLO|$core+vel1+pose60", 2))
        $remember.Invoke($server, @("HELLO|$core+vel1", 3))
        $null = $peers[0].TryCompleteHandshake(); $null = $peers[1].TryCompleteHandshake()
        Assert-Value (!(Test-AllSupport $server 'Vel1')) "a joining seat counted as capable, $label"
        $remember.Invoke($server, @("HELLO|$core+liftreq1+vel1", 4))
        Assert-Value ((Read-Set $server 4) -ceq '') "a set before the seat completed, $label"
        $null = $peers[2].TryCompleteHandshake()
        Assert-Value ((Read-Set $server 2) -ceq 'Vel1,Pose60' -and (Read-Set $server 3) -ceq 'Vel1' -and (Read-Set $server 4) -ceq 'LiftReq1,Vel1') "per-seat sets, $label"
        Assert-Value ((Test-AllSupport $server 'Vel1') -and !(Test-AllSupport $server 'Pose60') -and !(Test-AllSupport $server 'LiftReq1')) "broadcast intersection, $label"
        # A relay asks for its source and leaves it out of the recipients.
        $nodeType.GetField($(if ($steam) { '_steamClients' } else { '_clients' }), $instance).GetValue($server).Remove(4) | Out-Null
        Assert-Value ((Test-Supports $server 2 'Pose60') -and !(Test-AllSupport $server 'Pose60' 2) -and (Test-AllSupport $server 'Pose60' 3) -and !(Test-Supports $server 3 'Pose60')) "relay sides, $label"
        if ($steam) { $peers[1].Retire() } else { $null = $peers[1].TryMarkRefused() }
        Assert-Value ((Read-Set $server 3) -ceq '' -and (Test-AllSupport $server 'Pose60') -and !(Test-AllSupport $server 'Pose60' 2)) "a leaving seat, $label"
        $guest = New-Guest $steam
        $remember.Invoke($guest, @("WELCOME|$core+vel1", $null))
        $cost = $probe113::Bytes($server) + $probe113::Bytes($guest)
        Assert-Value ($cost -eq 0) "the queries allocated $cost B, $label"
    }
}

# The real constructor, accept loop, socket reader and frame drain of a host, with a raw peer on the other end.
function Test-LiveHost {
    Set-Ready 'Move2', 'Vel1'
    $active.SetValue($null, $null)
    $server = $nodeType.GetMethod('CreateHost', $static).Invoke($null, @([Serilog.Log]::Logger, [Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0)))
    $current.SetValue($null, $server)
    $sockets = [Collections.Generic.List[Net.Sockets.TcpClient]]::new()
    $run = $nodeType.GetMethod('RunOneReceive', $instance)
    try {
        Set-Ready @()
        foreach ($tail in '+move2+vel1', '+move2') {
            $socket = [Net.Sockets.TcpClient]::new()
            $sockets.Add($socket)
            $socket.Connect($server.ListenerEndpoint)
            Assert-Value ((Read-Frame $socket) -ceq "WELCOME|$core+move2+vel1`n") 'the constructor did not freeze the offer'
            $socket.GetStream().Write([Text.Encoding]::UTF8.GetBytes("HELLO|$core$tail`n"))
            Wait-Until { $null = $run.Invoke($server, @($false)); Test-Supports $server 2 'Move2' } "live HELLO $tail"
            Assert-Value ((Test-Supports $server 2 'Vel1') -eq $tail.EndsWith('+vel1')) "live set after $tail"
            $socket.Dispose()
            Wait-Until { $null = $run.Invoke($server, @($false)); !(Test-Supports $server 2 'Move2') } 'a closed socket kept its set'
            Wait-Until { !$nodeType.GetField('_usedClientIds', $instance).GetValue($server).Contains(2) } 'the seat was not released'
        }
    } finally {
        foreach ($socket in $sockets) { $socket.Dispose() }
        $server.Dispose()
        $current.SetValue($null, $null)
    }
}

if ($rules) {
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Mono.Cecil') { "$RefDir/$name.dll" }
    $probes = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/Extensions113Probe.cs" -References ($refs + $assembly.Location) -AsPartsFixture
    $probe113 = $probes.GetType('Extensions113Probe', $true)
}
$mode = if ($Preview) { 'preview' } elseif ($NoElevators) { 'no-elevators' } else { 'default' }
$groups = switch ($mode) {
    'preview' { 'Shipped', 'Writer', 'Optional', 'Malformed', 'Required', 'Old112' }
    'no-elevators' { 'Shipped', 'NoElevators' }
    default { 'Table', 'Shipped', 'Writer', 'Withdraw', 'Optional', 'Malformed', 'Required', 'Old112', 'Cap', 'FramedWelcome', 'FullLobby', 'Unavailable',
        'Log', 'HostState', 'GuestState', 'Queries', 'LiveHost' }
}
$failed = 0
foreach ($group in $groups) {
    try { $null = & "Test-$group"; Write-Host "PASS $group mode=$mode" }
    catch { $failed++; Write-Host "FAIL $group mode=$mode $($_.Exception.GetBaseException().Message)"; Write-Verbose $_.ScriptStackTrace }
    finally { try { Set-Ready @() } catch {}; $active.SetValue($null, $null) }
}
if ($mode -eq 'default') {
    foreach ($other in '-Preview', '-NoElevators') {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir $other
        if ($LASTEXITCODE -ne 0) { $failed++ }
    }
}
[Serilog.Log]::CloseAndFlush()
Write-Host "extensions 113: $failed failed groups mode=$mode"
exit [int]($failed -ne 0)
