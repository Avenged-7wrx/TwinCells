[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "tc-lobby-sequences-$PID"),
    [string]$TablePath = (Join-Path $WorkDir 'lobby-sequences.tsv'),
    [ValidateSet('All', 'Traces', 'Ordinary', 'Join', 'Pair', 'PairRecovery', 'PairDropTitle', 'ActiveJoin', 'SharedLoot', 'Control')][string]$Group = 'All',
    [switch]$FixtureOnly,
    [switch]$SeparateProfiles
)

$env:DCCM_OverridePath_CORE_ROOT = "$WorkDir/dccm/coremod"
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
$null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Newtonsoft.Json.dll'))
$null = New-Item -ItemType Directory -Force -Path "$WorkDir/MSave"
# An accepted New now writes a fresh host id at commit. Each independent lobby starts
# with the same three saved worlds that its simulated peers advertise over COOPID.
function Reset-FixtureSlots {
    foreach ($slot in 0..2) {
        $savedLevel = if ($slot -eq 2) { 1 } else { 3 }
        $path = "$WorkDir/MSave/user_$slot.coop.json"
        $metadata = '{{"Version":1,"CoopId":"fixture-slot-{0}","LastSeed":42,"CoopDifficulty":{1},"CoopMode":0}}' -f $slot, $savedLevel
        if (![IO.File]::Exists($path) -or [IO.File]::ReadAllText($path) -cne $metadata) {
            [IO.File]::WriteAllText($path, $metadata)
            # MUser caches by slot and mtime. A reset can share a clock tick with the commit.
            [IO.File]::SetLastWriteTimeUtc($path, [datetime]::UnixEpoch)
        }
    }
}
Reset-FixtureSlots
$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @(
    "$PSScriptRoot/fixtures/DifficultyLaunchProbe.cs", "$PSScriptRoot/fixtures/TcpFixtureStream.cs"
) -References "$RefDir/0Harmony.dll"
$probe = $helpers.GetType('DifficultyLaunchProbe', $true)
$streamType = $helpers.GetType('TcpFixtureStream', $true)
$hooks = $assembly.GetType('TwinCells.Difficulty.CoopDifficultyHooks', $true)
$cosmetics = $assembly.GetType('DeadCellsMultiplayerMod.MultiplayerModUI.Connection._ConnectionUI', $true)
$probe::Isolate($sessionType, $assembly.GetType('DeadCellsMultiplayerMod.MUser', $true), $hooks,
    $assembly.GetType('TwinCells.UI.GameLanguage', $true), $WorkDir)
$probe::IsolateMenus($sessionType, $cosmetics)
$profile = $hooks.GetField('Session', $static).GetValue($null)
$profileType = $profile.GetType()
$coord = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
$codec = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchWireCodec', $true)
$mode = $assembly.GetType('TwinCells.Pairs.PairMode', $true)
$requested = $mode.GetField('requested', $static)
$bound = $mode.GetField('current', $static)
$active = $sessionType.GetField('<NetRef>k__BackingField', $static)
$role = $sessionType.GetField('_role', $static)
$intent = $coord.GetField('_pendingLaunchIntent', $static)
$initialIntent = $intent.GetValue($null)
$ready = $sessionType.GetField('_localReady', $static)
$actualRun = $sessionType.GetField('_inActualRun', $static)
$onRoleChanged = $coord.GetMethod('OnRoleChanged', $static)
$localRole = @{}
foreach ($name in 'Host', 'Client', 'None') { $localRole[$name] = [Enum]::Parse($role.FieldType, $name) }
$publish = $sessionType.GetMethod('PublishLobbyDifficulty', $static)
$notify = $sessionType.GetMethod('NotifyRemoteConnected', $static)
$notifyPairOptions = $sessionType.GetMethod('NotifyPairLobbyChanged', $static)
$prepare = $sessionType.GetMethod('PrepareHostDifficultyLaunch', $static)
$draw = $sessionType.GetMethod('DrawClientDifficulty', $static)
$toggle = $sessionType.GetMethod('ToggleLocalReadyFromMenu', $static)
$hasConsent = $nodeType.GetMethod('HasDifficultyConsent', $instance)
$commit = $sessionType.GetMethod('CommitHostRunLaunchFromHook', $static)
$continue = $sessionType.GetMethod('ContinueHostRun', $static)
$continueCommit = $sessionType.GetMethod('CommitHostContinuedRun', $static)
$remoteOptions = $nodeType.GetProperty('RemoteDifficultyOptions', $instance)
$revision = $profileType.GetProperty('Revision', $instance)
$select = $profileType.GetMethod('TrySelect', $instance)
$end = $profileType.GetMethod('EndRun', $instance)
$drain = $nodeType.GetMethod('RunOneReceive', $instance)
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$linkField = $nodeType.GetField('_pairLink', $instance)
$linkType = $nodeType.GetNestedType('PairLink', $instance)
$linkConstructor = $linkType.GetConstructors($instance)[0]
$decline = $nodeType.GetMethod('DeclinePair', $instance)
$workerType = $assembly.GetType('TwinCells.Pairs.PairWorker', $true)
$exchangeType = $assembly.GetType('TwinCells.Pairs.PairExchange', $true)
$pairOptions = $nodeType.GetMethod('PairLaunchOptions', $instance)
$mailbox = $workerType.GetField('work', $instance)
$mainPump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump', $true)
$mainActions = $mainPump.GetField('_coalescedMainThreadActions', $static).GetValue($null)
$ui = $assembly.GetType('DeadCellsMultiplayerMod.MultiplayerModUI.Connection.ConnectionUI', $true)
$infos = $ui.GetField('PendingInfos', $static).GetValue($null)
$welcome = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
$controlOnly = $Group -eq 'Control'
if ($controlOnly) { $Group = 'All' }
$nonce = [Convert]::ToBase64String([byte[]]::new(32))
$clientPairId = "PAIR_ID|client|steam:$(0x0110000100000000 + 39734274)|$nonce|-"
$hostPairId = "PAIR_ID|host|steam:$(0x0110000100000000 + 39734273)|$nonce|-"
$levels = 'Easy', 'Normal', 'Hard'
$actions = 'Normal', 'Custom', 'Continue'
$script:currentSide = $null
$script:failed = $script:passed = 0

# Read and write through the real framing and send paths. Only the TCP socket objects
# and Steam API calls are doubles. A loopback socket supplies Connected for TCP clients.
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$tcpClient = [Net.Sockets.TcpClient]::new()
$tcpClient.Connect([Net.IPAddress]::Loopback, $listener.LocalEndpoint.Port)
$tcpOther = $listener.AcceptTcpClient()

function Set-Field($target, [string]$name, $value) {
    $target.GetType().GetField($name, $instance).SetValue($target, $value)
}

function New-Stream {
    $stream = $streamType::Create()
    $stream.Lines = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    return $stream
}

# The game has one readonly difficulty session per PC. Keep both sets of
# mutable fields when a fixture runs the two actual menus in one process.
if ($SeparateProfiles) {
    $peerProfiles = @{ Host = [Activator]::CreateInstance($profileType, $true)
        Client = [Activator]::CreateInstance($profileType, $true); Current = 'Client' }
    $profileFields = @($profileType.GetFields($instance) | Where-Object { !$_.IsInitOnly -and !$_.IsStatic })
}
function Select-SideProfile([string]$name) {
    if ($peerProfiles.Current -eq $name) { return }
    foreach ($field in $profileFields) {
        $field.SetValue($peerProfiles[$peerProfiles.Current], $field.GetValue($profile))
        $field.SetValue($profile, $field.GetValue($peerProfiles[$name]))
    }
    $peerProfiles.Current = $name
}
function Use-Side($side) {
    if ($SeparateProfiles) { Select-SideProfile $side.Role }
    if ($script:currentSide) {
        $script:currentSide.Intent = $intent.GetValue($null)
        $script:currentSide.Ready = $ready.GetValue($null)
        $script:currentSide.InRun = $actualRun.GetValue($null)
    }
    $script:currentSide = $side
    $active.SetValue($null, $side.Node)
    $role.SetValue($null, $localRole[$side.Role])
    $intent.SetValue($null, $side.Intent)
    $ready.SetValue($null, $side.Ready)
    $actualRun.SetValue($null, $side.InRun)
    $requested.SetValue($null, $side.Pair)
    $bound.SetValue($null, $side.Bound)
    $probe::SaveSlot = $side.Slot
}

function New-Side([bool]$server, [int]$id = 1) {
    $node = if ($server) { New-TestServer } else { New-Client $steam }
    Set-Field $node '_useSteamTransport' $steam
    Set-Field $node 'ID' $id
    Set-Field $node '_cts' ([Threading.CancellationTokenSource]::new())
    Set-Field $node '_hasRemote' $true
    $problem = $nodeType.GetField('_pairProblem', $instance)
    $problem.SetValue($node, [Activator]::CreateInstance($problem.FieldType, $true))
    if ($server) {
        Set-Field $node '_listener' $listener
    } elseif ($steam) {
        Set-Field $node '_steamHostId' ([Steamworks.CSteamID]::new(999))
        $bridgeField.SetValue($node, [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType))
    } else {
        Set-Field $node '_stream' (New-Stream)
        Set-Field $node '_client' $tcpClient
        Set-Field $node '_sendLock' ([Threading.SemaphoreSlim]::new(1, 1))
    }
    [pscustomobject]@{
        Node = $node; Role = $(if ($server) {'Host'} else {'Client'}); Intent = $initialIntent
        Ready = $server; InRun = $false; Pair = $false; Bound = $null; Slot = 0; Offset = 0; Sequence = 2
    }
}

function Add-Seat([int]$id, [uint64]$account) {
    if ($steam) {
        $physical = New-TestPeer $account $id
    } else {
        $type = $nodeType.GetNestedType('ClientConnection', $instance)
        $physical = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
        foreach ($name in 'TcpWrites', 'WorldWrites') {
            $field = $type.GetField($name, $instance)
            $field.SetValue($physical, [Activator]::CreateInstance($field.FieldType, $true))
        }
        Set-Field $physical '<AssignedId>k__BackingField' $id
        Set-Field $physical '<Stream>k__BackingField' (New-Stream)
        Set-Field $physical '<SendLock>k__BackingField' ([Threading.SemaphoreSlim]::new(1, 1))
        Initialize-TestTcpReceive $physical
        $null = $physical.TryCompleteHandshake()
    }
    $physical = $physical.PSObject.BaseObject
    $table.Add($id, $physical)
    Set-Field $hostSide.Node '_connectedClientCount' $table.Count
    $null = $world.Add($physical)
    [pscustomobject]@{ Id = $id; Account = $account; Physical = $physical; Client = (New-Side $false $id); Offset = 0 }
}

function Feed($side, [string[]]$records, $seat = $null) {
    if (!$records.Count) { return }
    Use-Side $side
    $wire = ($records -join [char]10) + [char]10
    $id = if ($seat) { $seat.Id } else { 1 }
    $physical = $null
    if ($seat) { $physical = $seat.Physical.PSObject.BaseObject }
    if ($steam) {
        $read = $steamReader.Invoke($side.Node, @($wire, $id, $physical, [Threading.CancellationToken]::None))
        $read.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    } else {
        $readStream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($wire))
        try {
            $read = $tcpReader.Invoke($side.Node, @($readStream, $id, $physical, [Threading.CancellationToken]::None))
            $read.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
        } finally { $readStream.Dispose() }
    }
    while ($drain.Invoke($side.Node, @($false))) {}
}

function Read-Writes($side, $seat = $null) {
    if ($steam) {
        if ($seat) { Wait-PeerWrites $seat.Physical }
        $lines = $bridgeField.GetValue($side.Node).Delivered
        $cursor = if ($seat) { $seat } else { $side }
        $address = if ($seat) { $seat.Account } else { 999 }
        for ($i = $cursor.Offset; $i -lt $lines.Count; $i++) {
            if ($lines[$i].StartsWith("$address ", [StringComparison]::Ordinal)) {
                $lines[$i].Substring($lines[$i].IndexOf(' ') + 1).Split([char]10)
            }
        }
        $cursor.Offset = $lines.Count
    } else {
        if ($seat) {
            Wait-PeerWrites $seat.Physical
            $q = $seat.Physical.GetType().GetField('TcpWrites', $instance).GetValue($seat.Physical)
            $stream = $seat.Physical.Stream
        } else {
            $q = $nodeType.GetField('_tcpClientWrites', $instance).GetValue($side.Node)
            $stream = $nodeType.GetField('_stream', $instance).GetValue($side.Node)
        }
        $q.GetType().GetField('Tail', $instance).GetValue($q).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        [string]$line = ''
        while ($stream.Lines.TryDequeue([ref]$line)) { $line.Split([char]10) }
    }
}

function Relay-Ready($seat) {
    $reply = @(Read-Writes $seat.Client | Where-Object { $_ -cmatch '^(COPTACK|READY)\|' })
    Feed $hostSide $reply $seat
    return $reply
}

function Setup-Lobby([string]$level, [int]$seatCount) {
    Reset-FixtureSlots
    $script:currentSide = $null
    $script:hostSide = New-Side $true
    $field = if ($steam) { '_steamClients' } else { '_clients' }
    $script:table = $nodeType.GetField($field, $instance).GetValue($hostSide.Node)
    $script:world = $nodeType.GetField('_worldReplayed', $instance).GetValue($hostSide.Node)
    Use-Side $hostSide
    $sessionType.GetMethod('ClearNetworkCaches', $static).Invoke($null, $null)
    $sessionType.GetField('_hostDifficultyLoaded', $static).SetValue($null, $true)
    $source = $sessionType.GetField('_offeredContinueSource', $static)
    if ($source) { $source.SetValue($null, $null) }
    $onRoleChanged.Invoke($null, @($localRole.Host, $localRole.None))
    $onRoleChanged.Invoke($null, @($localRole.None, $localRole.Host))
    $null = $end.Invoke($profile, @('fixture-reset'))
    $null = $select.Invoke($profile, @([Enum]::Parse($select.GetParameters()[0].ParameterType, $level), 0))
    $script:seats = @(foreach ($id in 2..($seatCount + 1)) { Add-Seat $id (100 + $id) })
    $mainActions.Clear()
    $probe::NativeCalls = 0
}

function Select-Action([string]$action) {
    Use-Side $hostSide
    $nativeAction = if ($action -eq 'Continue') { 'LoadSave' } else { 'NewGame' }
    $null = $prepare.Invoke($null, @([Enum]::Parse($prepare.GetParameters()[0].ParameterType, $nativeAction), ($action -eq 'Custom'), $false))
    $hostSide.Intent = $intent.GetValue($null)
}

# The guest leaves before the host acts alone.
function Remove-Seats {
    foreach ($seat in $seats) { if ($steam) { $seat.Physical.Retire() } }
    $table.Clear()
    $world.Clear()
    $nodeType.GetField('_remotes', $instance).GetValue($hostSide.Node).Clear()
    Set-Field $hostSide.Node '_connectedClientCount' 0
    $script:seats = @()
}

function Host-Offer([bool]$resend) {
    Use-Side $hostSide
    $publish.Invoke($null, @($resend))
}

function Check-Consent([bool]$expected, [string]$where) {
    Use-Side $hostSide
    $rev = $revision.GetValue($profile)
    Assert-Value ($hasConsent.Invoke($hostSide.Node, @($rev)) -eq $expected) "host consent $where expected=$expected rev=$rev"
}

function Check-View($seat, [string]$action, [string]$level, [bool]$pair = $false) {
    Use-Side $seat.Client
    $infos.Clear()
    $rev = $draw.Invoke($null, @($pair))
    $currentRev = $revision.GetValue($profile)
    Assert-Value ($rev -eq $currentRev) "Ready shows rev=$rev host=$currentRev"
    Assert-Value ($infos[0].Text -cmatch "(:| -) $level$") "Ready shows difficulty '$($infos[0].Text)' expected $level"
    if ($pair -and $action -eq 'Continue') {
        Assert-Value (@($infos | Where-Object Text -Like '*Continue*Hard*').Count -eq 1) 'PAIR Ready did not show the saved Hard level'
    }
    if (!$pair) {
        $pending = $intent.GetValue($null)
        Assert-Value (($pending.Action -eq 'LoadSave') -eq ($action -eq 'Continue') -and
                      $pending.Custom -eq ($action -eq 'Custom')) "Ready shows action $($pending.Action) custom=$($pending.Custom) expected $action"
    }
    return $rev
}

function Press-Ready($seat, [int]$rev, [bool]$expected) {
    Use-Side $seat.Client
    $toggle.Invoke($null, @($null, $rev))
    Assert-Value ($ready.GetValue($null) -eq $expected) "Ready button failed for seat=$($seat.Id) rev=$rev ready=$expected"
    $reply = @(Relay-Ready $seat)
    $wanted = if ($expected) { @("COPTACK|$rev", "READY|$($seat.Id)|1") } else { @("READY|$($seat.Id)|0") }
    Assert-Value (($reply -join ',') -ceq ($wanted -join ',')) "client wire $($reply -join ',') expected $($wanted -join ',')"
}

function Check-Commit([string]$action, [string]$level, [bool]$allowed, [string]$continueLevelId = 'PrisonStart', [switch]$CaptureClientWire) {
    Use-Side $hostSide
    $expectedLevel = [array]::IndexOf($levels, $level) + 1
    $committed = $null
    # A guest never writes a run file. Two players cannot continue a manual slot, even with matching ids and Ready.
    if ($action -eq 'Continue' -and $seats.Count -and !$hostSide.Pair) { $allowed = $false }
    if ($action -eq 'Continue') {
        foreach ($seat in $seats) { Feed $hostSide "COOPID|$($seat.Id)|fixture-slot-$($hostSide.Slot)|1" $seat }
        $before = $probe::NativeCalls
        $null = $continue.Invoke($null, @($null))
        Assert-Value (($probe::NativeCalls -gt $before) -eq $allowed) "Continue native boundary allowed=$allowed"
        if ($allowed) {
            Assert-Value ($continueCommit.Invoke($null, @($hostSide.Node, 42, $continueLevelId, 0, $hostSide.Slot))) 'Continue commit refused'
            $committed = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
        }
    } else {
        $kind = if ($action -eq 'BossRush') { 'dc.LaunchMode+BossRush' } else { 'dc.LaunchMode+NewGame' }
        try { $committed = $commit.Invoke($null, @(1234, $hostSide.Sequence, $kind, $null)) }
        catch {
            $reason = $_.Exception.InnerException
            if ($allowed -or $reason -isnot [InvalidOperationException] -or $reason.Message -notlike '*current launch difficulty*') { throw }
        }
        Assert-Value (($null -ne $committed) -eq $allowed) "$action commit allowed=$allowed"
    }
    foreach ($seat in $seats) {
        $writes = @(Read-Writes $hostSide $seat | Where-Object { $_ -cmatch '^RUN(COMMIT|EXEC)\|' })
        if ($allowed) {
            Assert-Value ($writes.Count -eq 2 -and $writes[0] -clike 'RUNCOMMIT|*' -and $writes[1] -clike 'RUNEXEC|*') "launch wire $($writes.Count) records"
        } else {
            Assert-Value (!$writes.Count) 'unacknowledged seat got launch wire'
        }
    }
    if ($allowed) { Assert-Value ($committed.CoopDifficulty -eq $expectedLevel) "committed difficulty=$($committed.CoopDifficulty) expected=$expectedLevel" }
    if ($CaptureClientWire) { return $writes }
}

function Run-Row([string]$family, [string]$dimensions, [scriptblock]$body) {
    try {
        $script:rowEvidence = ''
        & $body
        $script:passed++
        $writer.WriteLine((@($family, $dimensions, 'PASS', $script:rowEvidence) -join [char]9))
    } catch {
        $script:failed++
        $errorText = $_.Exception.GetBaseException().Message -replace '[\r\n\t]', ' '
        $writer.WriteLine((@($family, $dimensions, 'FAIL', $errorText) -join [char]9))
        if ($script:failed -le 15) { Write-Host "FAIL $family $dimensions $errorText $($_.ScriptStackTrace.Split([char]10)[0].TrimEnd())" }
    }
}

function Read-Offer($seat) {
    @(Read-Writes $hostSide $seat | Where-Object { $_ -cmatch '^(LAUNCHMODE|COPTS)\|' } | Select-Object -Last 2)
}

function Connect-Seat($seat, [string[]]$offer, [string]$order = 'WOG', [string[]]$replay = @()) {
    Set-Field $seat.Client.Node '_clientBaselineReceived' 1
    Set-Field $seat.Client.Node '_firstWelcomeLine' $null
    foreach ($event in $order.ToCharArray()) {
        switch ($event) {
            'W' { Feed $seat.Client $welcome }
            'O' {
                Feed $seat.Client $offer
                if ($order.IndexOf('O') -lt $order.IndexOf('W')) {
                    Assert-Value (!$remoteOptions.GetValue($seat.Client.Node)) 'offer visible before WELCOME'
                }
            }
            'G' { Feed $seat.Client $replay }
        }
    }
    $null = Relay-Ready $seat
}

function Cached-Gen {
    Use-Side $hostSide
    $buildGen = @($sessionType.GetMethods($static) | Where-Object { $_.Name -eq 'BuildGeneratePayloadJson' -and $_.GetParameters().Length -eq 3 })[0]
    'GEN|' + $buildGen.Invoke($null, @($null, "fixture-slot-$($hostSide.Slot)", $true))
}

function Ready-All([string]$action, [string]$level, [bool]$pair = $false) {
    foreach ($seat in $seats) {
        $rev = Check-View $seat $action $level $pair
        $null = Relay-Ready $seat
        Use-Side $seat.Client
        if (!$ready.GetValue($null)) { Press-Ready $seat $rev $true }
    }
    Check-Consent $true 'after every current Ready'
}

function Check-Each-Seat([string]$action, [string]$level) {
    # Every physical seat is the missing receipt once, with all other seats Ready.
    foreach ($seat in $seats) {
        $rev = Check-View $seat $action $level
        Press-Ready $seat $rev $false
        Check-Consent $false "after unready of seat $($seat.Id)"
        Check-Commit $action $level $false
        # A leftover READY alone cannot reissue an acknowledgement.
        Feed $hostSide "READY|$($seat.Id)|1" $seat
        Check-Consent $false "after bare Ready of seat $($seat.Id)"
        Press-Ready $seat $rev $true
        Check-Consent $true "after fresh Ready of seat $($seat.Id)"
    }
}

function Replay-Ordinary([string]$from, [string]$to, [string]$first, [string]$last, [int]$slot, [int]$seatCount) {
    Setup-Lobby $first $seatCount
    Select-Action $from
    Host-Offer $true
    foreach ($seat in $seats) { Connect-Seat $seat (Read-Offer $seat) }
    Ready-All $from $(if ($from -eq 'Continue') { 'Hard' } else { $first })
    $oldRevision = $revision.GetValue($profile)
    if ($slot -ne 0) {
        Use-Side $hostSide
        $hostSide.Slot = $probe::SaveSlot = $slot
        $sessionType.GetMethod('NotifyMultiplayerSaveSlotChanged', $static).Invoke($null, $null)
        Assert-Value ($revision.GetValue($profile) -gt $oldRevision) 'slot change retained old consent'
    }
    if ($select.Invoke($profile, @([Enum]::Parse($select.GetParameters()[0].ParameterType, $last), 0))) {
        Host-Offer $true
    }
    $destination = if ($to -eq 'BossRush') { 'Normal' } else { $to }
    Select-Action $destination
    $rev = $revision.GetValue($profile)
    $level = if ($to -eq 'Continue') { if ($slot -eq 2) { 'Easy' } else { 'Hard' } } else { $last }
    foreach ($seat in $seats) { Feed $seat.Client (Read-Offer $seat) }
    if ($oldRevision -ne $rev) {
        # Feed stale consent before applying the new offer on the client.
        foreach ($seat in $seats) { Feed $hostSide @("COPTACK|$oldRevision", "READY|$($seat.Id)|1") $seat }
        Check-Consent $false 'after stale Ready'
        Check-Commit $to $level $false
    }
    Ready-All $destination $level
    Check-Each-Seat $to $level
    Check-Commit $to $level $true
}

function Replay-BossRushDoor([string]$action) {
    Setup-Lobby Easy 1
    Use-Side $hostSide
    $sessionType.GetMethod('ResetRunLaunchCompatStateLocked', $static).Invoke($null, $null)
    Select-Action $action
    Host-Offer $true
    $seat = $seats[0]
    Connect-Seat $seat (Read-Offer $seat)
    $accepted = if ($action -eq 'Continue') { 'Hard' } else { 'Easy' }
    Ready-All $action $accepted
    if ($action -eq 'Continue') { Remove-Seats }
    Check-Commit $action $accepted $true
    $descriptor = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
    $coord.GetMethod('MarkLocalLoading', $static).Invoke($null, @($descriptor.Sequence, 'fixture'))
    $null = $coord.GetMethod('MarkLocalPlaying', $static).Invoke($null, @('PrisonStart'))
    $actualRun.SetValue($null, $true)
    $argsForDoor = @('fixture-route', 10, 20, 0, 0)
    Assert-Value ($sessionType.GetMethod('PrecommitHostBossRushRunSeed', $static).Invoke($null, $argsForDoor)) 'Boss Rush door did not commit'
    $boss = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
    Assert-Value ($boss.BossRush -and $boss.CoopDifficulty -eq $descriptor.CoopDifficulty -and $boss.RunId -gt $descriptor.RunId) 'Boss Rush door changed the accepted run difficulty'
}

function Replay-Join([string]$from, [string]$to, [string]$level, [string]$life, [string]$order) {
    Setup-Lobby $level 1
    Select-Action $from
    Host-Offer $true
    $first = $seats[0]
    $oldOffer = @(Read-Offer $first)
    $oldGen = Cached-Gen
    if ($life -ne 'Join') {
        Connect-Seat $first $oldOffer
        Ready-All $from $(if ($from -eq 'Continue') { 'Hard' } else { $level })
    }
    Select-Action $to
    if ($life -in 'Reconnect', 'Replacement', 'Title') {
        if ($steam) { $first.Physical.Retire() }
        $null = $table.Remove(2)
        $null = $world.Remove($first.Physical)
        if ($life -eq 'Title') {
            Use-Side $hostSide
            # An ordinary title return ends the node and the next lobby starts afresh.
            $actualRun.SetValue($null, $true)
            $sessionType.GetMethod('TryDisconnectWhenReturningToMainMenu', $static).Invoke($null, $null)
            Setup-Lobby $level 1
            Select-Action $to
        } else {
            $account = if ($life -eq 'Reconnect') { $first.Account } else { 202 }
            $script:seats = @((Add-Seat 2 $account))
        }
    } else {
        $null = Read-Writes $hostSide $first
    }
    $seat = $seats[0]
    if ($steam) { $seat.Offset = $bridgeField.GetValue($hostSide.Node).Delivered.Count }
    Use-Side $hostSide
    $notify.Invoke($null, @($localRole.Host))
    $offer = @(Read-Offer $seat)
    $replay = @($oldGen)
    if ($from -ne $to) {
        $oldMode = @($oldOffer | Where-Object { $_ -clike 'LAUNCHMODE|*' })[0]
        # Both the previous stamped record and the captured six-field form can lag.
        $replay += @($oldMode, ($oldMode -replace '\|rev=\d+$', ''))
    }
    Connect-Seat $seat $offer $order $replay
    $difficulty = if ($to -eq 'Continue') { 'Hard' } else { $level }
    Check-Consent $false 'on a fresh physical seat'
    Ready-All $to $difficulty
    # Replay again after consent, then repeat the exact same offer. Neither may
    # change the selected level or require a second Ready.
    Feed $seat.Client $replay
    Feed $seat.Client $offer
    $null = Relay-Ready $seat
    $null = Check-View $seat $to $difficulty
    Check-Consent $true 'after cached traffic and same-revision resend'
    Check-Each-Seat $to $difficulty
    Check-Commit $to $difficulty $true
}

function Replay-Custom-Trace {
    Setup-Lobby Normal 1
    Select-Action Custom
    Host-Offer $true
    $previous = $seats[0]
    Connect-Seat $previous (Read-Offer $previous)
    Ready-All Custom Normal
    Use-Side $hostSide
    $sessionType.GetMethod('OpenHostCustomMode', $static).Invoke($null, @($null))
    $cached = $nodeType.GetField('_cachedHostGeneratePayload', $instance).GetValue($hostSide.Node)
    Assert-Value (($cached | ConvertFrom-Json).launchCustom) 'the actual Custom path did not cache its GEN'
    $sessionType.GetMethod('StartHostRunNormalMode', $static).Invoke($null, @($null))
    $previous.Physical.Retire()
    $null = $table.Remove(2)
    $null = $world.Remove($previous.Physical)
    $seat = Add-Seat 2 202
    $script:seats = @($seat)
    $null = $world.Remove($seat.Physical)
    Use-Side $hostSide
    $bridge = $bridgeField.GetValue($hostSide.Node)
    $seat.Offset = $bridge.Delivered.Count
    $initial = $nodeType.GetMethod('SendInitialStateToSteamClient', $instance).Invoke($hostSide.Node, @($seat.Physical.PSObject.BaseObject, $true))
    $cutoff = [Environment]::TickCount64 + 3000
    while (!$bridge.Lines.Contains('202 RESTART|baseline|0|0|0') -and [Environment]::TickCount64 -lt $cutoff) {
        Start-Sleep -Milliseconds 5
    }
    Assert-Value ($bridge.Lines.Contains('202 RESTART|baseline|0|0|0')) 'initial-state worker did not pause for the baseline'
    $notify.Invoke($null, @($localRole.Host))
    $front = @(Read-Writes $hostSide $seat)
    Set-Field $seat.Client.Node '_firstWelcomeLine' $null
    Feed $seat.Client $front
    $offerRev = Check-View $seat Normal Normal
    $receipt = @(Read-Writes $seat.Client | Where-Object { $_ -ceq 'RESTART|ack|0' })
    Assert-Value ($receipt.Count -eq 1) 'client did not write the baseline receipt'
    Feed $hostSide $receipt $seat
    $initial.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    $late = @(Read-Writes $hostSide $seat)
    Assert-Value (@($late | Where-Object { $_ -ceq "GEN|$cached" }).Count -eq 1) 'initial replay missed the cached Custom GEN'
    Feed $seat.Client $late
    Write-Host "VERIFIED Custom trace current=$offerRev cached Custom GEN followed the replacement offer"
    Ready-All Normal Normal
    Check-Commit Normal Normal $true
}

function Replay-ActiveJoin([string]$transport, [string]$launch, [int]$slot, [bool]$repeatOffer) {
    # Capture the actual host snapshot worker once per row. Replay that wire through
    # both client framers independently of the TCP host accept-loop admission path.
    $steam = $true
    Setup-Lobby Normal 1
    $action = if ($launch -eq 'NewGame') { 'Normal' } else { 'Continue' }
    $level = if ($launch -eq 'NewGame') { 'PrisonStart' } else { 'Promenade' }
    $desc = [Activator]::CreateInstance($sessionType.GetNestedType('LevelDescSync', $instance))
    $desc.LevelId = $level
    $sessionType.GetMethod('CacheLevelDescSync', $static).Invoke($null, @($desc))
    Select-Action $action
    Host-Offer $true
    $previous = $seats[0]
    Connect-Seat $previous (Read-Offer $previous)
    Ready-All $action $(if ($action -eq 'Continue') { 'Hard' } else { 'Normal' })
    if ($action -eq 'Continue') { Remove-Seats }
    Check-Commit $action $(if ($action -eq 'Continue') { 'Hard' } else { 'Normal' }) $true $level
    Use-Side $hostSide
    $hostNode = $hostSide.Node
    $descriptor = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
    $mark = $coord.GetMethod('MarkLocalPlaying', $static)
    $null = $mark.Invoke($null, @($level))
    # The host is alone in a run from its slot save. It stands at the Boss Rush door, or already plays behind it.
    $solo = $launch -in 'Continue', 'RushDoor', 'RushRun'
    if ($launch -like 'Rush*') {
        $sessionType.GetMethod('ResetRunLaunchCompatStateLocked', $static).Invoke($null, $null)
        $actualRun.SetValue($null, $true)
        Assert-Value ($sessionType.GetMethod('PrecommitHostBossRushRunSeed', $static).Invoke($null, @('fixture-route', 10, 20, 0, 0))) 'Boss Rush door did not commit'
        Assert-Value ($coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null).BossRush) 'the door did not replace the run'
        if ($launch -eq 'RushRun') { $null = $mark.Invoke($null, @('BossRushZone')) }
    }
    $hostNode.SendBossRune(3)
    $sessionType.GetMethod('SendCachedGeneratePayload', $static).Invoke($null, $null)
    $cached = $nodeType.GetField('_cachedHostGeneratePayload', $instance)
    $previousGen = 'GEN|' + $cached.GetValue($hostNode)
    $generation = 0L
    $previous.Physical.Retire()
    $null = $table.Remove(2)
    $null = $world.Remove($previous.Physical)
    if ($launch -eq 'Restart') {
        $generation = $nodeType.GetMethod('BeginHostRestart', $instance).Invoke($hostNode, @($descriptor.RunSeed))
        Assert-Value ($generation -gt 0) 'host did not begin restart'
    }
    if (!$solo) {
        $hostNode.SendLevelSeed('PrisonStart', 37.0)
        $graph = '{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root","RType":"start"}]}'
        $sendGraph = $nodeType.GetMethod('SendLevelGraph', $instance, $null,
            [type[]]@([string], [string], [long], [Nullable[double]]), $null)
        $sendGraph.Invoke($hostNode, @('PrisonStart', $graph, 25L, 53.0))
    }

    $seat = Add-Seat 2 202
    $null = $world.Remove($seat.Physical)
    Use-Side $hostSide
    $initial = $nodeType.GetMethod('SendInitialStateToSteamClient', $instance).Invoke($hostNode, @($seat.Physical, $true))
    $notify.Invoke($null, @($localRole.Host))
    $front = @(Read-Writes $hostSide $seat | Where-Object { $_ })
    $offer = @($front | Where-Object { $_ -clike 'LAUNCHMODE|*' })
    $offeredAction = if ($action -eq 'Continue') { 'LoadSave' } else { 'NewGame' }
    Assert-Value ($offer.Count -eq 1 -and $offer[0].Split('|')[1] -eq [string][int][Enum]::Parse(
        $intent.FieldType.GetProperty('Action').PropertyType, $offeredAction)) "host did not announce $offeredAction before replay"
    if ($generation) {
        Assert-Value (!$initial.IsCompleted -and !($front -cmatch '^RESTART\|baseline|^GEN\|')) 'restart released an uncommitted snapshot'
        $coord.GetMethod('RearmLocalReadyAfterRestart', $static).Invoke($null, $null)
        $live = $mark.Invoke($null, @('PrisonStart'))
        $nodeType.GetMethod('PublishRestartJoinIntent', $instance).Invoke($hostNode, $null)
        Assert-Value ($live.RunId -eq $descriptor.RunId -and $nodeType.GetMethod('FinishHostRestart', $instance).Invoke(
            $hostNode, @($generation, $null, $live))) 'host did not commit PrisonStart on the same run'
    }
    $deadline = [Environment]::TickCount64 + 3000
    while (!($front -cmatch "^RESTART\|baseline\|$generation\|") -and [Environment]::TickCount64 -lt $deadline) {
        Start-Sleep -Milliseconds 5
        $front += @(Read-Writes $hostSide $seat | Where-Object { $_ })
    }
    Assert-Value (($front -cmatch "^RESTART\|baseline\|$generation\|") -and !($front -clike 'GEN|*')) 'snapshot must await a baseline receipt'
    Feed $hostSide "RESTART|ack|$generation" $seat
    $initial.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    $replay = @(Read-Writes $hostSide $seat | Where-Object { $_ })
    $gen = @($replay | Where-Object { $_ -clike 'GEN|*' })
    $expectedAction = if ($solo) { 'LoadSave' } else { 'NewGame' }
    $expectedLevel = if ($solo) { 'Promenade' } else { 'PrisonStart' }
    # A host in a run sends its cached GEN again when the peer connects. That copy may be written after this read.
    Assert-Value ($gen.Count -in 1..$(if ($launch -like 'Rush*') { 2 } else { 1 }) -and ($replay -clike 'RUNEXEC|*')) "host omitted committed launch records gen=$($gen.Count)"
    $payload = $gen[-1].Substring(4) | ConvertFrom-Json
    Assert-Value ($payload.launchAction -eq $expectedAction -and $payload.levelDesc.LevelId -eq $expectedLevel) 'host GEN does not describe the committed world'

    $steam = $transport -eq 'Steam'
    $client = New-Side $false 2
    $client.Slot = $slot
    Use-Side $client
    $sessionType.GetMethod('ClearNetworkCaches', $static).Invoke($null, $null)
    $syncType.GetMethod('ResetTransientNetworkState', $static).Invoke($null, $null)
    $onRoleChanged.Invoke($null, @($localRole.Host, $localRole.Client))
    Set-Field $client.Node '_firstWelcomeLine' $null
    Feed $client $front
    Assert-Value ($intent.GetValue($null).Action -eq $offeredAction) 'client missed the pre-replay launch mode'
    $receipts = @(Read-Writes $client | Where-Object { $_ -clike 'RESTART|ack|*' })
    Assert-Value ($receipts.Count -eq 1 -and $receipts[0] -ceq "RESTART|ack|$generation") 'client did not acknowledge the replay baseline'
    $options = $remoteOptions.GetValue($client.Node)
    # A slot save played by the host alone is known at RUNCOMMIT, not before. A restarted run is never one,
    # at any record of its replay and after a repeated old offer.
    $alone = $sessionType.GetMethod('HostContinuesAloneLocked', $static)
    Assert-Value ($null -ne $alone) 'the guest cannot recognize a slot save that the host plays alone'
    $aloneAt = @()
    foreach ($record in $replay) {
        Feed $client $record
        if ($alone.Invoke($null, $null)) { $aloneAt += $record.Split('|')[0] }
    }
    if ($repeatOffer) {
        Feed $client @($offer[0], ($offer[0] -replace '\|rev=\d+$', ''), $previousGen, $gen[0])
    }
    Assert-Value ($alone.Invoke($null, $null) -eq $solo -and [bool]$aloneAt.Count -eq $solo -and
        (!$aloneAt.Count -or $aloneAt[0] -ceq 'RUNCOMMIT')) "host alone recognized at [$($aloneAt -join ',')] for $launch"

    Assert-Value ($intent.GetValue($null).Action -eq $expectedAction) "pending action $($intent.GetValue($null).Action) expected $expectedAction"
    Assert-Value ($options -and $remoteOptions.GetValue($client.Node).Equals($options)) 'world replay changed the lobby offer'
    $probe::ClientNewGames = $probe::NativeCalls = 0
    $sessionType.GetMethod('ReevaluateClientLaunchArmLocked', $static).Invoke($null, $null)
    $claimed = $sessionType.GetMethod('TryClaimClientAutoStartLocked', $static).Invoke($null, $null)
    if ($claimed) { $sessionType.GetMethod('TryAutoStartPendingLaunch', $static).Invoke($null, @($null)) }
    if ($probe::NativeCalls -or $probe::ClientNewGames -ne [int]!$solo) {
        $phase = $sessionType.GetField('_clientLaunchPhase', $static).GetValue($null)
        $hasGraph = $syncType.GetMethod('HasPendingRemoteLevelGraph', $static).Invoke($null, @('PrisonStart'))
        $tags = ($replay | ForEach-Object { $_.Split('|')[0] }) -join ','
        throw "native boundary Continue=$($probe::NativeCalls) NewGame=$($probe::ClientNewGames) claimed=$claimed phase=$phase graph=$hasGraph wire=$tags"
    }
    if ($solo) {
        # Slot 0 holds a file with the host's co-op id. It is still not the host's run.
        $reason = @('')
        Assert-Value (!$claimed -and !$sessionType.GetMethod('CanClientAcceptContinueLaunchLocked', $static).Invoke($null, $reason) -and
            $reason[0] -like '*manual slot save') "the guest of slot $slot may load its own save: $($reason[0])"
    }
}

function Apply-PairDecline($side) {
    Use-Side $side
    $apply = $mainActions['pair:declined']
    Assert-Value ($null -ne $apply) 'PAIR_NO did not queue its real decline callback'
    $apply.Invoke()
    $side.Pair = $requested.GetValue($null)
    Assert-Value (!$side.Pair) 'PAIR_NO left the endpoint in PAIR'
}

function Replay-Manual-Trace([string]$first, [string]$last, [bool]$afterDecline) {
    Setup-Lobby $first 1
    Host-Offer $true
    $seat = $seats[0]
    Connect-Seat $seat (Read-Offer $seat)
    Ready-All Normal $first
    $oldRevision = $revision.GetValue($profile)
    Feed $hostSide $clientPairId $seat
    Assert-Value ((Read-Property $hostSide.Node 'HasPairOffer') -and !(Read-Property $hostSide.Node 'PairWorldOpen')) 'host did not close the PAIR filter'
    $seat.Client.Pair = $true
    Use-Side $seat.Client
    $sessionType.GetMethod('ClearNetworkCaches', $static).Invoke($null, $null)
    $linkField.SetValue($seat.Client.Node, $linkConstructor.Invoke(@($null)))
    $null = Read-Property $seat.Client.Node 'PairLock'
    $sessionType.GetMethod('SetLocalReady', $static).Invoke($null, @($false, $true, $false))
    $null = Relay-Ready $seat
    Use-Side $hostSide
    if ($first -eq 'Easy' -and $last -eq 'Normal') {
        $sessionType.GetMethod('CycleLobbyDifficulty', $static).Invoke($null, @($null))
    } elseif ($select.Invoke($profile, @([Enum]::Parse($select.GetParameters()[0].ParameterType, $last), 0))) {
        Host-Offer $true
    }
    $update = @(Read-Offer $seat)
    if (!$afterDecline) { Feed $seat.Client $update }
    Use-Side $hostSide
    $decline.Invoke($hostSide.Node, $null)
    $no = @(Read-Writes $hostSide $seat | Where-Object { $_ -clike 'PAIR_NO|*' })
    Assert-Value ($no.Count -eq 1 -and (Read-Property $hostSide.Node 'PairWorldOpen')) 'manual decline did not reopen the host door'
    Feed $seat.Client $no
    Apply-PairDecline $seat.Client
    if ($afterDecline) { Feed $seat.Client $update }
    Host-Offer $false
    Assert-Value (!(Read-Offer $seat)) 'routine redraw had to resend the manual offer'
    Write-Verbose "Manual trace prior=$oldRevision host=$($revision.GetValue($profile)) offers=$($update.Count)"
    Ready-All Normal $last
    Check-Each-Seat Normal $last
    Check-Commit Normal $last $true
}

function Replay-HostDeclined([string]$first, [string]$last) {
    Setup-Lobby $first 1
    Host-Offer $true
    $seat = $seats[0]
    Connect-Seat $seat (Read-Offer $seat)
    Ready-All Normal $first
    $hostSide.Pair = $true
    $linkField.SetValue($hostSide.Node, $linkConstructor.Invoke(@($seat.Physical.PSObject.BaseObject)))
    $null = Read-Property $hostSide.Node 'PairLock'
    Feed $seat.Client $hostPairId
    Assert-Value (Read-Property $seat.Client.Node 'HasPairOffer') 'client did not receive the host request'
    $null = $select.Invoke($profile, @([Enum]::Parse($select.GetParameters()[0].ParameterType, $last), 0))
    Host-Offer $true
    Feed $seat.Client (Read-Offer $seat)
    Use-Side $seat.Client
    $decline.Invoke($seat.Client.Node, $null)
    $no = @(Read-Writes $seat.Client | Where-Object { $_ -clike 'PAIR_NO|*' })
    Assert-Value ($no.Count -eq 1) 'manual client did not write PAIR_NO'
    Feed $hostSide $no $seat
    Apply-PairDecline $hostSide
    Feed $seat.Client (Read-Offer $seat)
    Ready-All Normal $last
    Check-Each-Seat Normal $last
    Check-Commit Normal $last $true
}

function New-PairEndpoint($side, $seat, [bool]$fromHost, [string]$saveRoot, [bool]$saved, $controls, $pairTrace, $launches,
    [int]$savedMode = 0, [int]$savedDifficulty = 3, [switch]$SwapPlayers, [Action[string,bool]]$OnLaunch,
    [string]$SavedWorld = '00000000000000000000000000000001') {
    $playerType = $assembly.GetType('TwinCells.Pairs.PlayerId', $true)
    $steamId = $playerType.GetMethod('Steam', $static)
    $clientAccount = if ($seat.Account -eq 202) { [uint64](0x0110000100000000 + 39734275) } else { [uint64](0x0110000100000000 + 39734274) }
    $local = $steamId.Invoke($null, @($(if ($fromHost) { [uint64](0x0110000100000000 + 39734273) } else { $clientAccount })))
    $remote = $steamId.Invoke($null, @($(if ($fromHost) { $clientAccount } else { [uint64](0x0110000100000000 + 39734273) })))
    if ($SwapPlayers) { $local, $remote = $remote, $local }
    $identity = [Activator]::CreateInstance($assembly.GetType('TwinCells.Pairs.PairIdentity', $true), $instance, $null, @($local, $remote), $null)
    $store = $assembly.GetType('TwinCells.Pairs.PairStore', $true).GetConstructors($instance)[0].Invoke(@($saveRoot, $identity, 'lobby-sequence-fixture'))
    if ($saved) {
        $summary = [Activator]::CreateInstance($assembly.GetType('TwinCells.Pairs.PairSummary', $true), $instance, $null,
            @('PrisonStart', 42, 1, 0, $false, [DateTimeOffset]::UnixEpoch.ToString('O'), $savedDifficulty, $savedMode), $null)
        $files = [Collections.Generic.Dictionary[string,byte[]]]::new()
        $files.Add('user_0.dat', [byte[]]@(1, 2, 3))
        if ($savedMode -eq 1) { $files.Add('mode-sharedloot.json', [Text.Encoding]::UTF8.GetBytes('{"mode":1,"rev":713,"bank":70}')) }
        foreach ($player in $local, $remote) {
            $fields = '{"Inventory":{"Roots":1,"Weapons":0,"Actives":0,"Hxbit":"AQ=="},"Blueprints":[],' +
                '"Cells":0,"Money":0,"Healings":0,"Life":1,"MaxLife":1,"TacticTier":0,"BrutalityTier":0,' +
                '"SurvivalTier":0,"CurseCounter":0,"HeroInfection":0,"GoldCombo":0,' +
                '"Counters":{"InfectionTier":0,"TrapHitCount":0,"KillCount":0,"MaxKillCount":0,' +
                '"CorruptedHealingKillCount":0,"Debt":0,"PerkResetCount":0},"Body":{"Hxbit":"AQ==","Anchors":[]}}'
            [byte[]]$bytes = [Text.Encoding]::UTF8.GetBytes('{"Format":1,"Player":"' + (Read-Property $player 'Value') + '","Fields":' + $fields + '}')
            $files.Add((Read-Property $player 'HeroFile'), $bytes)
        }
        $null = $store.GetType().GetMethod('Commit', $instance).Invoke($store, @($SavedWorld, $true, $summary, $files, $null, $null))
    }
    $session = $assembly.GetType('TwinCells.Pairs.PairSession', $true).GetConstructors($instance)[0].Invoke(@($store, $fromHost))
    $side.Bound = $session
    $side.Pair = $true
    $peer = $null
    if ($fromHost) { $peer = $seat.Physical.PSObject.BaseObject }
    $link = $linkConstructor.Invoke(@($peer))
    $linkField.SetValue($side.Node, $link)
    $null = Read-Property $side.Node 'PairLock'
    $worker = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($workerType)
    $mailbox.SetValue($worker, [Activator]::CreateInstance($mailbox.FieldType, @([int]48)))
    $finished = [Threading.Tasks.TaskCompletionSource]::new()
    Set-Field $worker '<Finished>k__BackingField' $finished.Task
    Set-Field $link 'Worker' $worker
    $proofType = $assembly.GetType('TwinCells.Pairs.PairProof', $true)
    $proofCtor = $proofType.GetConstructors($instance) | Where-Object { $_.GetParameters()[1].ParameterType -eq $playerType }
    $verify = [Management.Automation.LanguagePrimitives]::ConvertTo(({ param($claim)
        if (!$claim.Equals($remote)) { throw 'unexpected simulated partner' }
        $identity
    }.GetNewClosure()), $proofCtor.GetParameters()[2].ParameterType)
    $proof = $proofCtor.Invoke(@($fromHost, $local, $verify))
    $ctor = $exchangeType.GetConstructors($instance)[0]
    $types = $ctor.GetParameters()
    $bind = [Management.Automation.LanguagePrimitives]::ConvertTo(({ param($players) $session }.GetNewClosure()), $types[2].ParameterType)
    $send = [Action[string]]({ param($line)
        $controls.Enqueue([pscustomobject]@{ FromHost = $fromHost; Line = $line })
        $pairTrace.Add($line)
    }.GetNewClosure())
    $notifyOptions = $notifyPairOptions
    $node = $side.Node
    $notifyView = [Management.Automation.LanguagePrimitives]::ConvertTo(
        ({ param($view) $notifyOptions.Invoke($null, @($node)) }.GetNewClosure()), $types[4].ParameterType)
    $capture = [Management.Automation.LanguagePrimitives]::ConvertTo({ throw 'unexpected hero capture' }, $types[5].ParameterType)
    $launch = [Action[string,bool]]({ param($worldId, $resume)
        $launches.Add($resume)
        if ($OnLaunch) { $OnLaunch.Invoke($worldId,$resume) }
    }.GetNewClosure())
    $exchange = $ctor.Invoke(@($fromHost, $proof, $bind, $send, $notifyView, $capture, $launch, $null))
    $launchOptions = $exchangeType.GetField('LaunchOptions', $instance)
    $launchOptions.SetValue($exchange, $pairOptions.CreateDelegate($launchOptions.FieldType, $side.Node))
    $exchangeType.GetField('CanStartLoot', $instance).SetValue($exchange,
        $sessionType.GetMethod('CanStartLootMode', $static).CreateDelegate([Func[int,bool]]))
    Set-Field $worker 'current' $exchange
    [pscustomobject]@{ Side = $side; Exchange = $exchange; Worker = $worker; Session = $session; Finished = $finished }
}

function Drain-Exchange($endPoint) {
    Use-Side $endPoint.Side
    $queue = $mailbox.GetValue($endPoint.Worker)
    while ($queue.Count) { $null = $queue.Take().DynamicInvoke($endPoint.Exchange) }
}

function Relay-PairExchange {
    $budget = 128
    while ($controls.Count) {
        Assert-Value ($budget-- -gt 0) 'PAIR controls did not settle'
        $packet = $controls.Dequeue()
        if ($packet.FromHost) {
            Feed $seat.Client $packet.Line
            Drain-Exchange $right
        } else {
            Feed $hostSide $packet.Line $seat
            Drain-Exchange $left
        }
    }
}

function Retire-Endpoint($endPoint, $peer) {
    Use-Side $endPoint.Side
    $nodeType.GetMethod('RetirePair', $instance).Invoke($endPoint.Side.Node, @($peer, $false))
    $endPoint.Finished.SetResult()
    $mode.GetProperty('Retiring', $static).GetValue($null).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    $endPoint.Side.Bound = $null
}

function Replay-Pair([string]$first, [string]$last, [bool]$resume, [string]$titleOrder, [bool]$earlyOffer, [string]$life = 'Join',
    [string]$recovery = '', [bool]$afterHero = $false) {
    Setup-Lobby $first 1
    $seat = $seats[0]
    $controls = [Collections.Generic.Queue[object]]::new()
    $pairTrace = [Collections.Generic.List[string]]::new()
    $launches = [Collections.Generic.List[bool]]::new()
    $saves = Join-Path $WorkDir ('pair-' + [guid]::NewGuid().ToString('N'))
    $pairAction = if ($resume) { 'Continue' } else { 'Normal' }
    $left = $right = $null
    try {
        $connections = if ($life -eq 'Join') { 1 } else { 2 }
        foreach ($connection in 1..$connections) {
            $saved = $resume -or $recovery
            $left = New-PairEndpoint $hostSide $seat $true "$saves/$connection/host" $saved $controls $pairTrace $launches
            $right = New-PairEndpoint $seat.Client $seat $false "$saves/$connection/client" $saved $controls $pairTrace $launches
            # HEAD and the offer travel over the closed lobby door. The identity
            # exchange itself still needs WELCOME on the client.
            if ($earlyOffer) {
                Host-Offer $true
                $offer = @(Read-Offer $seat)
                Assert-Value ($offer.Count -eq 1) 'PAIR early offer did not use standalone COPTS'
                Connect-Seat $seat $offer 'OW'
            } else { Connect-Seat $seat @() 'W' }
            $start = $exchangeType.GetMethod('Start', $instance)
            $start.Invoke($left.Exchange, $null)
            $start.Invoke($right.Exchange, $null)
            Relay-PairExchange
            foreach ($endPoint in $left, $right) {
                Assert-Value ((Read-Property $endPoint.Exchange 'View').Status -eq 'Ready') 'PAIR HEAD did not converge'
            }
            if ($earlyOffer) {
                Use-Side $hostSide
                $refresh = $mainActions['ui:pair-options']
                Assert-Value ($null -ne $refresh) 'settled HEAD did not request an options refresh'
                $refresh.Invoke()
                $update = @(Read-Offer $seat)
                if ($resume) { Assert-Value ($update.Count -eq 1) 'saved HEAD did not publish its Continue level' }
                Feed $seat.Client $update
            } else {
                Host-Offer $true
                Feed $seat.Client (Read-Offer $seat)
            }
            if ($connection -lt $connections) {
                Ready-All $pairAction $first $true
                Retire-Endpoint $left $seat.Physical.PSObject.BaseObject
                Retire-Endpoint $right $null
                $left = $right = $null
                if ($steam) { $seat.Physical.Retire() }
                $null = $table.Remove(2)
                $null = $world.Remove($seat.Physical)
                $account = if ($life -eq 'Reconnect') { $seat.Account } else { 202 }
                $seat = Add-Seat 2 $account
                if ($steam) { $seat.Offset = $bridgeField.GetValue($hostSide.Node).Delivered.Count }
                $script:seats = @($seat)
                Check-Consent $false 'after reusing the PAIR seat'
            }
        }
        $play = $exchangeType.GetMethod('Play', $instance)
        $title = $sessionType.GetMethod('TryDisconnectWhenReturningToMainMenu', $static)
        $rounds = if ($titleOrder -eq 'None') { 1 } else { 2 }
        foreach ($round in 1..$rounds) {
            $picked = if ($round -eq 1 -and $rounds -eq 2) { $first } else { $last }
            if ($select.Invoke($profile, @([Enum]::Parse($select.GetParameters()[0].ParameterType, $picked), 0))) {
                Host-Offer $true
                Feed $seat.Client (Read-Offer $seat)
            }
            Check-Consent $false 'before PAIR Ready'
            Use-Side $hostSide
            $play.Invoke($left.Exchange, @($resume))
            Assert-Value (!$controls.Count -and !(Read-Property $hostSide.Node 'PairWorldOpen')) 'PAIR missing ACK emitted PLAY'
            Ready-All $pairAction $picked $true
            $rev = $revision.GetValue($profile)
            Host-Offer $true
            Feed $seat.Client (Read-Offer $seat)
            $null = Relay-Ready $seat
            Check-Consent $true 'after a duplicate PAIR offer'
            $null = Check-View $seat $pairAction $picked $true
            Press-Ready $seat $rev $false
            Use-Side $hostSide
            $play.Invoke($left.Exchange, @($resume))
            Assert-Value (!$controls.Count) 'PAIR unready emitted PLAY'
            Press-Ready $seat $rev $true
            if ($recovery -eq 'Ready') {
                Use-Side $seat.Client
                $oldReady = (Get-PairClientView).Buttons | Where-Object Label -CEQ 'Ready: On'
                Assert-Value ($oldReady -and $oldReady.Enabled) 'no enabled Ready callback before PLAY'
            }
            Use-Side $hostSide
            $play.Invoke($left.Exchange, @($resume))
            Relay-PairExchange
            $expectedAck = @($pairTrace | Where-Object { $_ -like "PAIR_PLAY_ACK|*|$rev" })
            Assert-Value ($launches.Count -eq $round -and $launches[$round - 1] -eq $resume -and $expectedAck.Count -eq 1) 'PAIR PLAY/ACK did not authorize the current action and revision'
            if ($recovery) {
                $wire = @(New-PairCommit $resume)
                if ($recovery -eq 'Ready') {
                    $onRoleChanged.Invoke($null, @($localRole.Host, $localRole.Client))
                    Use-Side $seat.Client
                    $lobbyUi.GetMethod('Click', $static).Invoke($null, @($oldReady.PSObject.BaseObject))
                    $withdrawal = @(Read-Writes $seat.Client | Where-Object { $_ -cmatch '^(COPTACK|READY)\|' })
                    $ack = Receive-PairCommit $wire
                    Assert-Value ($ack.Accepted -and $ready.GetValue($null) -and !$withdrawal.Count) "post-PLAY click: accepted=$($ack.Accepted) Ready=$($ready.GetValue($null)) wire=$withdrawal"
                    Feed $hostSide "READY|$($seat.Id)|0" $seat
                    Check-Consent $true 'after late Ordinary READY Off'
                    $script:rowEvidence = "PLAY_ACK rev=$rev, captured Ready ignored, RUNACK positive, RUNEXEC accepted"
                } else {
                    Check-ClientCommit $wire $resume 'difficulty' $recovery $afterHero
                }
                return
            }
            Check-Commit $pairAction $(if ($resume) { 'Hard' } else { $picked }) $true
            if ($round -lt $rounds) {
                $descriptor = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
                $coord.GetMethod('MarkLocalLoading', $static).Invoke($null, @($descriptor.Sequence, 'fixture'))
                $null = $coord.GetMethod('MarkLocalPlaying', $static).Invoke($null, @('PrisonStart'))
                $hostSide.Sequence = $descriptor.Sequence + 1
                $order = if ($titleOrder -eq 'HostFirst') { $left, $right } else { $right, $left }
                foreach ($endPoint in $order) {
                    Use-Side $endPoint.Side
                    $actualRun.SetValue($null, $true)
                    $title.Invoke($null, $null)
                    Drain-Exchange $endPoint
                    Relay-PairExchange
                    if ($endPoint -eq $left) {
                        $titleOffer = @(Read-Offer $seat)
                        Assert-Value ($titleOffer.Count -eq 1) 'PAIR title did not publish its new revision'
                        Feed $seat.Client $titleOffer
                    }
                }
                $null = Relay-Ready $seat
                Assert-Value ($revision.GetValue($profile) -gt $rev) 'PAIR title retained an earlier run receipt'
                Use-Side $hostSide
                Assert-Value (!$ready.GetValue($null)) 'the host still counts as Ready after the title'
                $ready.SetValue($null, $true) # he presses it for the next run
            }
        }
    } finally {
        $bound.SetValue($null, $null)
        foreach ($endPoint in $left, $right) {
            if ($endPoint) { $endPoint.Session.Dispose() }
        }
    }
}

function Read-LaunchRecord([string]$record) {
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($record.Split('|', 2)[1])) | ConvertFrom-Json
}

function New-PairCommit([bool]$resume) {
    Use-Side $hostSide
    $ready.SetValue($null, $true) # a launch before this one has taken his Ready back
    $options = Read-Property $profile 'Options'
    if ($resume) { Check-Commit Continue $options.ContinueLevel $true -CaptureClientWire }
    else {
        $hostSide.Sequence = $sessionType.GetMethod('RegisterHostRunSeed', $static).Invoke($null, @(1234, 'dc.LaunchMode+NewGame', 'user.newGame'))
        Check-Commit Normal $options.Level $true -CaptureClientWire
    }
}

# Each physical PC has its own coordinator and host timer. The two framed readers in this
# process share DLL statics, so preserve the host while the client handles its first commit.
function Save-Coordinator {
    $state = @{}
    foreach ($field in $coord.GetFields($static)) {
        if (!$field.IsInitOnly -and !$field.IsLiteral) { $state[$field] = $field.GetValue($null) }
    }
    return $state
}

function Restore-Coordinator($state) {
    foreach ($field in $state.Keys) { $field.SetValue($null, $state[$field]) }
}

function Receive-PairCommit([string[]]$records, [switch]$holdWriter) {
    $mainActions.Clear()
    # Keep the negative ACK queued until PairAtTitle has closed the old world.
    $gate = if ($holdWriter -and !$steam) { $nodeType.GetField('_sendLock', $instance).GetValue($seat.Client.Node) }
    if ($gate -and !$gate.Wait(5000)) { throw 'client writer did not become idle' }
    try { Feed $seat.Client $records }
    finally { if ($gate) { $null = $gate.Release() } }
    $acks = @(Read-Writes $seat.Client | Where-Object { $_ -clike 'RUNACK|*' })
    Assert-Value ($acks.Count -eq 1) "expected one RUNACK, got $($acks.Count)"
    $ack = Read-LaunchRecord $acks[0]
    $ack | Add-Member -NotePropertyName WireLine -NotePropertyValue $acks[0]
    $canExecute = $coord.GetMethod('HasExecutableRemoteLaunch', $static).Invoke($null, @([int]$ack.Sequence))
    Assert-Value ($ack.Accepted -eq $canExecute -and $ack.Accepted -eq $mainActions.ContainsKey('game:difficulty-client-run')) 'ACK, executable state and client run binding disagree'
    return $ack
}

function Check-ClientCommit([string[]]$wire, [bool]$resume, [string]$changed, [string]$retry = '', [bool]$afterHero = $false) {
    $descriptor = Read-LaunchRecord $wire[0]
    Use-Side $hostSide
    if ($afterHero) {
        $coord.GetMethod('MarkLocalLoading', $static).Invoke($null, @([int]$descriptor.Sequence, 'fixture'))
        $sessionType.GetMethod('MarkInRun', $static).Invoke($null, $null)
        Assert-Value ($actualRun.GetValue($null)) 'host hero did not reach Playing'
    }
    $hostCoordinator = Save-Coordinator
    $ctsSlot = $sessionType.GetField('_runLaunchBeaconCts', $static)
    $taskSlot = $sessionType.GetField('_runLaunchBeaconTask', $static)
    $cts = $ctsSlot.GetValue($null)
    $task = $taskSlot.GetValue($null)
    if ($retry) { Assert-Value ($cts -and $task -and !$task.IsCompleted) 'real host beacon not armed' }
    $ctsSlot.SetValue($null, $null)
    $taskSlot.SetValue($null, $null)
    switch ($changed) {
        'difficulty' { $descriptor.CoopDifficulty = ($descriptor.CoopDifficulty % 3) + 1 }
        'action' { $descriptor.LaunchKind = if ($resume) { 'dc.LaunchMode+NewGame' } else { 'dc.LaunchMode+LoadSave' } }
        'mode' { $descriptor.CoopMode = 1 - $descriptor.CoopMode }
        'revision' {
            # Same profile and a new Ready receipt cannot authorize the earlier PLAY.
            $profileType.GetMethod('ReviseOffer', $instance).Invoke($profile, $null)
            Host-Offer $true
            Feed $seat.Client (Read-Offer $seat)
            Assert-Value ($acknowledgeLoot.Invoke($seat.Client.Node, @($revision.GetValue($profile)))) 'client did not accept the newer options revision'
        }
    }
    $json = $descriptor | ConvertTo-Json -Compress
    $mismatch = 'RUNCOMMIT|' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
    $onRoleChanged.Invoke($null, @($localRole.Host, $localRole.Client))
    $ack = Receive-PairCommit @($mismatch, $wire[1]) -holdWriter
    Assert-Value (!$ack.Accepted -and $ack.Error -ceq 'run commit does not match the accepted pair launch') "client did not refuse first descriptor with changed $changed"
    $remoteCommit = $coord.GetMethod('GetCurrentRemoteDescriptor', $static)
    Assert-Value (!$remoteCommit.Invoke($null, $null)) 'refusal retained the descriptor'
    Assert-Value (!(Read-Property $seat.Client.Node 'PairWorldOpen') -and !$ready.GetValue($null)) 'client did not close the PAIR door and withdraw Ready'

    # Drive both real title transitions and another PLAY before accepting anything.
    $exitMethod = if ($afterHero) { 'TryDisconnectWhenReturningToMainMenu' } else { 'PairReturnToTitle' }
    $exit = $sessionType.GetMethod($exitMethod, $static).CreateDelegate([Action])
    $exchangeType.GetField('ExitRequested', $instance).SetValue($left.Exchange, $exit)
    Drain-Exchange $right
    Assert-Value (@($controls | Where-Object Line -CLike 'PAIR_EXIT|*').Count -eq 1) 'client did not ask the host to resync'
    $clientCoordinator = Save-Coordinator
    Restore-Coordinator $hostCoordinator
    $ctsSlot.SetValue($null, $cts)
    $taskSlot.SetValue($null, $task)
    Relay-PairExchange
    $offers = @(Read-Offer $seat)
    Assert-Value ($offers.Count -eq 1 -and !(Read-Property $hostSide.Node 'PairWorldOpen')) 'host did not reopen the lobby and publish a fresh offer'
    Feed $seat.Client $offers
    $null = Relay-Ready $seat
    Check-Consent $false 'after client launch refusal'
    if ($retry -eq 'Difficulty') {
        $buttons.Clear()
        $infos.Clear()
        $null = $drawPair.Invoke($null, @($null, $true))
        $button = $buttons | Where-Object Label -Like 'Difficulty*'
        $before = $revision.GetValue($profile)
        $phase = $coord.GetMethod('GetSessionSnapshot', $static).Invoke($null, $null).Phase
        Assert-Value ($button.Enabled) "host difficulty disabled after refusal, phase=$phase"
        $button.OnClick.Invoke()
        Assert-Value ($revision.GetValue($profile) -gt $before) 'enabled difficulty button failed to revise offer'
        Feed $seat.Client (Read-Offer $seat)
        $null = Relay-Ready $seat
    }
    Press-Ready $seat ($revision.GetValue($profile)) $true
    Use-Side $hostSide
    $nextResume = if ($retry -in 'New','Continue') { $retry -eq 'Continue' } else { $resume }
    $exchangeType.GetMethod('Play', $instance).Invoke($left.Exchange, @($nextResume))
    Relay-PairExchange
    Assert-Value ($launches.Count -eq 2 -and $launches[-1] -eq $nextResume) 'resynced PLAY did not match the action'
    $plays = @($pairTrace | Where-Object { $_ -clike 'PAIR_PLAY|*' })
    $currentPlay = $plays[-1].Split('|')
    $expectedRevision=[string]$revision.GetValue($profile)
    if (Read-Property $left.Exchange 'PlaysSharedLoot') { $expectedRevision += '.loot6' }
    $priorRevision=$plays[0].Split('|')[6].Split('.')[0]
    Assert-Value ($currentPlay[6] -ceq $expectedRevision -and $priorRevision -ne [string]$revision.GetValue($profile)) 'retry reused the previous revision or wrong loot grammar'
    if (!$nextResume) { Assert-Value ($currentPlay[4] -cne $plays[0].Split('|')[4]) 'retry reused the previous New world' }

    Use-Side $hostSide
    if ($retry) {
        Start-Sleep -Milliseconds 1350
        $leaked = @(Read-Writes $hostSide $seat | Where-Object { $_ -cmatch '^RUN(COMMIT|EXEC)\|' })
        Assert-Value (!$leaked.Count -and $cts.IsCancellationRequested -and $task.IsCompletedSuccessfully) "aborted timer: records=$($leaked.Count) cancelled=$($cts.IsCancellationRequested) finished=$($task.Status)"
        Assert-Value (!$coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null) -and
            !$nodeType.GetField('_cachedHostRunLaunchSequence', $instance).GetValue($hostSide.Node)) 'host retained the launch or its replay cache'
    }
    $hostCoordinator = Save-Coordinator
    Restore-Coordinator $clientCoordinator
    $oldAck = Receive-PairCommit $wire
    Assert-Value (!$oldAck.Accepted -and (Read-Property $seat.Client.Node 'PairWorldOpen')) 'delayed old commit executed or bounced the new PLAY'
    Restore-Coordinator $hostCoordinator
    $freshWire = @(New-PairCommit $nextResume)
    $fresh = Read-LaunchRecord $freshWire[0]
    Assert-Value ($fresh.SessionId -ceq $descriptor.SessionId -and $fresh.RunId -gt $descriptor.RunId -and $fresh.Sequence -gt $descriptor.Sequence) 'host reused the retired launch identity'
    Restore-Coordinator $clientCoordinator
    $freshAck = Receive-PairCommit $freshWire
    Assert-Value ($freshAck.Accepted) "refused the newly produced commit: $($freshAck.Error)"
    $script:rowEvidence = "RUNACK negative ($changed), RUNEXEC blocked, fresh Ready/PLAY, RUNACK positive, RUNEXEC accepted"
    if ($retry) { $script:rowEvidence += ", retired seq=$($descriptor.Sequence), fresh seq=$($fresh.Sequence) rev=$($currentPlay[6]), timer records=0, delayed commit refused without EXIT" }
}

function Open-PairLink([string]$root) {
    $script:pairEnds = @(
        (New-PairEndpoint $hostSide $seat $true "$root/host" $false $controls $pairTrace $launches),
        (New-PairEndpoint $seat.Client $seat $false "$root/client" $false $controls $pairTrace $launches))
    $sessions.AddRange([object[]]@($pairEnds.Session))
    Connect-Seat $seat @() 'W'
    $start = $exchangeType.GetMethod('Start', $instance)
    foreach ($endPoint in $pairEnds) { $start.Invoke($endPoint.Exchange, $null) }
}

# The departing seat retires the host link (RetirePair from the TCP/Steam reader) while the host
# hero stays in its world. That keeps the bound session, as production does inside a run.
function Drop-PairSeat([bool]$hostInRun) {
    $hostSession = $left.Session
    Retire-Endpoint $left $seat.Physical.PSObject.BaseObject
    Retire-Endpoint $right $null
    if ($hostInRun) { $hostSide.Bound = $hostSession }
    if ($steam) { $seat.Physical.Retire() }
    $null = $table.Remove(2)
    $null = $world.Remove($seat.Physical)
    Set-Field $hostSide.Node '_connectedClientCount' 0
    Set-Field $hostSide.Node '_hasRemote' $false
    Use-Side $hostSide
    $sessionType.GetMethod('NotifyRemoteDisconnected', $static).Invoke($null, @($localRole.Host))
}

# A PAIR partner leaves during an established run, before or after the host returns to title.
# A fresh Ready and PAIR New over the reconnected seat must commit a new run of the same host
# session. A launch kept from the old run would reach the native newGame as a same-run restart.
function Replay-PairDropTitle([bool]$dropFirst, [bool]$replacement) {
    Setup-Lobby Easy 1
    $seat = $seats[0]
    $controls = [Collections.Generic.Queue[object]]::new()
    $pairTrace = [Collections.Generic.List[string]]::new()
    $launches = [Collections.Generic.List[bool]]::new()
    $sessions = [Collections.Generic.List[object]]::new()
    $saves = Join-Path $WorkDir ('pair-drop-' + [guid]::NewGuid().ToString('N'))
    $play = $exchangeType.GetMethod('Play', $instance)
    $getSeed = $coord.GetMethod('TryGetActiveRunSeedForNativeRestart', $static)
    $left = $right = $null
    try {
        Open-PairLink "$saves/1"
        $left, $right = $pairEnds
        Relay-PairExchange
        Host-Offer $true
        Feed $seat.Client (Read-Offer $seat)
        Ready-All Normal Easy $true
        Use-Side $hostSide
        $play.Invoke($left.Exchange, @($false))
        Relay-PairExchange
        $wire = @(New-PairCommit $false)
        $old = Read-LaunchRecord $wire[0]

        # The client PC consumes the first run and reports its hero. Both coordinators share this
        # process's statics, so keep the host coordinator aside meanwhile.
        $hostCoordinator = Save-Coordinator
        $onRoleChanged.Invoke($null, @($localRole.Host, $localRole.Client))
        Feed $seat.Client $wire
        $ackLine = @(Read-Writes $seat.Client | Where-Object { $_ -clike 'RUNACK|*' })
        Assert-Value ($ackLine.Count -eq 1 -and (Read-LaunchRecord $ackLine[0]).Accepted) 'client did not accept the first PAIR run'
        $coord.GetMethod('MarkLocalLoading', $static).Invoke($null, @([int]$old.Sequence, 'client_first_level'))
        $hero = $coord.GetMethod('MarkLocalPlaying', $static).Invoke($null, @('PrisonStart'))
        Assert-Value ($null -ne $hero) 'client hero did not enter Playing'
        $heroLine = $codec.GetMethod('BuildReadyLine', $static).Invoke($null, @($hero)).Trim()
        Restore-Coordinator $hostCoordinator
        Feed $hostSide @($ackLine[0], "RESTART|ready|0|$($old.Sequence)", $heroLine) $seat
        Assert-Value ($coord.GetField('_remoteReadySequence', $static).GetValue($null) -eq $old.Sequence) 'host did not receive the client hero receipt'
        Use-Side $hostSide
        $coord.GetMethod('MarkLocalLoading', $static).Invoke($null, @([int]$old.Sequence, 'host_first_level'))
        $sessionType.GetMethod('MarkInRun', $static).Invoke($null, $null)
        Assert-Value ($actualRun.GetValue($null)) 'host hero did not reach the run'

        if ($dropFirst) { Drop-PairSeat $true }
        Use-Side $hostSide
        $sessionType.GetMethod('TryDisconnectWhenReturningToMainMenu', $static).Invoke($null, $null)
        if (!$dropFirst) {
            Drain-Exchange $left
            Relay-PairExchange
            Drop-PairSeat $false
        }
        Use-Side $hostSide
        $titlePhase = $coord.GetMethod('GetSessionSnapshot', $static).Invoke($null, $null).Phase
        $titleRun = $null
        if ($retained = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)) { $titleRun = $retained.RunId }
        $titleArgs = [object[]]@(0, $null)
        $titleSeed = $getSeed.Invoke($null, $titleArgs)

        $account = if ($replacement) { 202 } else { $seat.Account }
        $seat = Add-Seat 2 $account
        if ($steam) { $seat.Offset = $bridgeField.GetValue($hostSide.Node).Delivered.Count }
        $script:seats = @($seat)
        $controls.Clear()
        $pairTrace.Clear()
        $launches.Clear()
        Open-PairLink "$saves/2"
        $left, $right = $pairEnds
        Relay-PairExchange
        foreach ($endPoint in $left, $right) {
            Assert-Value ((Read-Property $endPoint.Exchange 'View').Status -eq 'Ready') 'reconnected PAIR HEAD did not converge'
        }
        Use-Side $hostSide
        $notify.Invoke($null, @($localRole.Host))
        Host-Offer $true
        Feed $seat.Client (Read-Offer $seat)
        Use-Side $hostSide
        if (!$ready.GetValue($null)) { $toggle.Invoke($null, @($null, 0)) }
        $hostReady = @(Read-Writes $hostSide $seat | Where-Object { $_ -ceq 'READY|1|1' })
        Assert-Value ($ready.GetValue($null) -and $hostReady.Count -eq 1) 'fresh host Ready did not reach the new seat'
        Feed $seat.Client $hostReady
        Ready-All Normal Easy $true
        Use-Side $hostSide
        $play.Invoke($left.Exchange, @($false))
        Relay-PairExchange
        Assert-Value ($launches.Count -eq 1 -and !$launches[0]) 'fresh PAIR PLAY/ACK did not authorize New'
        Use-Side $hostSide
        $allReady = $sessionType.GetMethod('AllPlayersReady', $static).Invoke($null, $null)
        $beforeLoader = $probe::ClientNewGames
        $sessionType.GetMethod('StartHostRunNormalMode', $static).Invoke($null, @($null))
        Assert-Value ($allReady -and $probe::ClientNewGames -gt $beforeLoader) 'fresh PAIR New did not reach the title loader'
        # The native newGame hook asks this before it selects a fresh seed.
        $newArgs = [object[]]@(0, $null)
        if ($getSeed.Invoke($null, $newArgs)) {
            $detail = "fresh PAIR New after reconnect is a native restart seed=$($newArgs[0]) previousSeed=$($old.RunSeed) phase=$($newArgs[1]); " +
                "at title phase=$titlePhase retainedRun=$titleRun activeSeed=$titleSeed"
            try {
                $restarted = $sessionType.GetMethod('BeginNativeHostRestart', $static).Invoke($null, @($hostSide.Node, $newArgs[0]))
                $detail += "; managed restart=$restarted seatStillConnected=$($table.ContainsKey(2))"
                $null = $left.Finished.TrySetResult()
                $mode.GetProperty('Retiring', $static).GetValue($null).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
            } catch { $detail += "; restart probe failed: $($_.Exception.GetBaseException().Message)" }
            throw $detail
        }
        Assert-Value ($titlePhase -eq 'Lobby' -and $null -eq $titleRun -and !$titleSeed) "title kept the run: phase=$titlePhase run=$titleRun seed=$titleSeed"
        $nextWire = @(New-PairCommit $false)
        $next = Read-LaunchRecord $nextWire[0]
        Assert-Value ($next.SessionId -ceq $old.SessionId -and $next.RunId -gt $old.RunId -and $next.Sequence -gt $old.Sequence) 'fresh PAIR New did not advance the host launch identity'
        $onRoleChanged.Invoke($null, @($localRole.Host, $localRole.Client))
        $ack = Receive-PairCommit $nextWire
        Assert-Value ($ack.Accepted -and $table.ContainsKey(2)) "reconnected seat refused the fresh run or left: $($ack.Error)"
        $script:rowEvidence = "old run=$($old.RunId) seq=$($old.Sequence) seed=$($old.RunSeed) client RUNACK+RUNREADY; title phase=$titlePhase retained=none; " +
            "fresh Ready/PLAY New not a native restart; fresh run=$($next.RunId) seq=$($next.Sequence) same session; RUNACK positive; seat connected"
    } finally {
        $bound.SetValue($null, $null)
        foreach ($session in $sessions) { try { $session.Dispose() } catch {} }
    }
}

function Replay-SharedLoot([int]$picked, [string]$level, [int]$seatCount, [bool]$pair, [string]$life, [bool]$cached, [bool]$modeLaunch = $false) {
    Setup-Lobby $level $seatCount
    $hostSide.Pair = $pair
    $controls = [Collections.Generic.Queue[object]]::new()
    $pairTrace = [Collections.Generic.List[string]]::new()
    $launches = [Collections.Generic.List[bool]]::new()
    $saves = Join-Path $WorkDir ('sl3-' + [guid]::NewGuid().ToString('N'))
    $seat = $seats[-1]
    $head = $pair -and $seatCount -eq 1
    $savedMode = if ($head) { 1 - $picked } else { 0 }
    $savedDifficulty = if (!$head) { 0 } elseif ($level -eq 'Hard') { 1 } else { 3 }
    $left = $right = $null
    $previous = @()
    $prevRev = 0
    try {
        $connections = if ($life -eq 'Join') { 1 } else { 2 }
        foreach ($connection in 1..$connections) {
            if ($head) {
                $left = New-PairEndpoint $hostSide $seat $true "$saves/$connection/host" $true $controls $pairTrace $launches $savedMode $savedDifficulty
                $right = New-PairEndpoint $seat.Client $seat $false "$saves/$connection/client" $true $controls $pairTrace $launches $savedMode $savedDifficulty
                Connect-Seat $seat @() 'W'
                $start = $exchangeType.GetMethod('Start', $instance)
                foreach ($endpoint in $left, $right) { $start.Invoke($endpoint.Exchange, $null) }
                Relay-PairExchange
                Assert-Value ((Read-Property $left.Exchange 'View').Status -eq 'Ready') 'SL3 PAIR HEAD did not converge'
            }
            foreach ($member in $seats) { $member.Client.Pair = $pair }
            Use-Side $hostSide
            if ($connection -eq 1 -and $picked -eq 1) {
                if ($pair) {
                    $before = $revision.GetValue($profile)
                    $cycleLoot.Invoke($null, @($null))
                    Assert-Value ($revision.GetValue($profile) -gt $before) 'PAIR mode toggle did not revise the offer'
                } else {
                    # A stale selection from the pair panel cannot become a manual-slot offer.
                    $null = $select.Invoke($profile, @([Enum]::Parse($select.GetParameters()[0].ParameterType, $level), 1))
                }
            }
            $notify.Invoke($null, @($localRole.Host))
            $rev = $revision.GetValue($profile)
            if ($connection -eq 2 -and ($picked -eq 1 -or $savedMode -eq 1) -and $pair) {
                Assert-Value ($rev -gt $prevRev) 'mode receipt survived a new physical seat'
                if ($cached) { Feed $hostSide @("COPTACK|$prevRev", "READY|$($seat.Id)|1") $seat }
            }
            Check-Consent $false 'before current SL3 Ready'
            foreach ($member in $seats) {
                $offer = @(Read-Offer $member)
                $diff = [int][Enum]::Parse($select.GetParameters()[0].ParameterType, $level)
                $newMode = if ($pair) { $picked } else { 0 }
                $saved = if ($pair) { $savedDifficulty } else { 3 }
                Assert-Value ($offer[-1] -ceq "COPTS|$rev|$newMode|$diff|$savedMode|$saved") "wrong SL3 offer: $($offer -join ',')"
                $early = $steam -and $cached -and !$head -and ($connection -eq 1 -or $member -eq $seat)
                Connect-Seat $member $offer $(if ($early) { 'OW' } else { 'WO' })
                if (!$pair -and $picked -eq 1 -and $cached) {
                    # A same-revision mode injection must leave the visible manual-slot offer intact.
                    Feed $member.Client "COPTS|$rev|1|$diff|0|$saved"
                }
                if ($cached) {
                    Feed $member.Client $previous
                    Feed $member.Client $offer
                }
                if ($member -eq $seat) { $nextPrevious = $offer }
            }
            Ready-All Normal $level $pair
            if ($connection -lt $connections) {
                $previous = $nextPrevious
                $prevRev = $rev
                if ($head) {
                    Retire-Endpoint $left $seat.Physical.PSObject.BaseObject
                    Retire-Endpoint $right $null
                    $left = $right = $null
                }
                if ($steam) { $seat.Physical.Retire() }
                $null = $table.Remove($seat.Id)
                $null = $world.Remove($seat.Physical)
                # The other seats stay connected. Their previous receipts cannot cover the replacement.
                $account = if ($life -eq 'Reconnect') { $seat.Account } else { 202 }
                $seat = Add-Seat $seat.Id $account
                if ($steam) { $seat.Offset = $bridgeField.GetValue($hostSide.Node).Delivered.Count }
                $script:seats[-1] = $seat
                Check-Consent $false "after $life"
            }
        }

        if (!$pair) { Check-Commit Normal $level $true; return }
        if (!$head) {
            Assert-Value (!(Read-Property $hostSide.Node 'PairWorldOpen') -and !$linkField.GetValue($hostSide.Node)) 'PAIR opened with more than one client'
            Check-Commit Normal $level $false
            return
        }

        Press-Ready $seat $rev $false
        Check-Consent $false 'after Shared Loot withdrawal'
        $next = $revision.GetValue($profile)
        Assert-Value ($next -eq $rev + 1) 'withdrawal did not replace the mode-bearing revision'
        Feed $seat.Client (Read-Offer $seat)
        $null = Relay-Ready $seat
        if ($cached) {
            Use-Side $seat.Client
            # M2 BETA1 B4: the replay control is QA-only: hidden in the player beta, shown with COOP_PROBE=1.
            $playerPanel = Get-PairClientView
            Assert-Value (!@($playerPanel.Buttons | Where-Object Label -CEQ 'Replay old ACK (QA)').Count) 'QA replay button shown without COOP_PROBE'
            $moduleRun.SetValue($null, $probeRun)
            try {
                $panel = Get-PairClientView
                $replayButton = @($panel.Buttons | Where-Object Label -CEQ 'Replay old ACK (QA)')
                Assert-Value ($replayButton.Count -eq 1 -and $replayButton[0].Enabled) 'QA replay button missing after Ready Off'
                $replayButton[0].OnClick.Invoke()
            } finally { $moduleRun.SetValue($null, $lootRun) }
            $replayed = @(Relay-Ready $seat)
            Assert-Value (($replayed -join ',') -ceq "COPTACK|$rev,READY|$($seat.Id)|1") 'QA replay did not use the exact withdrawn receipt'
            Check-Consent $false 'withdrawn offer cannot be replayed'
        }
        Press-Ready $seat $next $true
        Check-Consent $true 'after fresh Shared Loot consent'

        $play = $exchangeType.GetMethod('Play', $instance)
        $resume = $picked -eq 1
        $blocked = !$resume
        # M2 BETA1 B4: with TC_SHARED_LOOT_DISABLE=1 neither side may play mode 1 (the host emits no PLAY, the client
        # refuses one).
        $moduleRun.SetValue($null, $killRun)
        $play.Invoke($left.Exchange, @($blocked))
        Assert-Value (!$controls.Count -and !$launches.Count) 'mode 1 emitted PAIR_PLAY'
        $pairHead = (Read-Property $left.Exchange 'View').LocalHash
        $wireHead = ($pairTrace | Where-Object { $_ -clike 'PAIR_HEAD|*' } | Select-Object -Last 1).Split('|')
        $playFromClient = $exchangeType.GetMethod('Receive', $instance)
        Use-Side $seat.Client
        $playFromClient.Invoke($right.Exchange, @("PAIR_PLAY|$($wireHead[1])|$($wireHead[2])|$pairHead|00000000000000000000000000000001|$([int]$blocked)|$next"))
        # A fabricated launch must never admit a world. The authenticated PLAY and replay run below.
        Assert-Value (!(Read-Property $right.Exchange 'Playing') -and $controls.Count -eq 1 -and
            $controls.Peek().Line -clike 'PAIR_PLAY_NO|*') 'client did not refuse mode 1 PLAY'
        $moduleRun.SetValue($null, $lootRun)
        Relay-PairExchange
        if ($modeLaunch) {
            $resume = $blocked
            # A previous protocol-106 loot grammar must be refused even with Shared Loot offered on both PCs.
            $playFromClient.Invoke($right.Exchange, @("PAIR_PLAY|$($wireHead[1])|$($wireHead[2])|$pairHead|00000000000000000000000000000001|$([int]$resume)|$next"))
            Assert-Value (!(Read-Property $right.Exchange 'Playing') -and $controls.Count -eq 1 -and
                $controls.Peek().Line -clike 'PAIR_PLAY_NO|*') 'mode 1 accepted the old floor grammar'
            Relay-PairExchange
        }
        Use-Side $hostSide
        $play.Invoke($left.Exchange, @($resume))
        Relay-PairExchange
        Assert-Value ($launches.Count -eq 1 -and $launches[0] -eq $resume) 'agreed action in mode-bearing offer failed'
        Use-Side $seat.Client
        $toggle.Invoke($null, @($null, $next))
        Assert-Value ($ready.GetValue($null) -and !(Relay-Ready $seat)) 'frozen client withdrew consent'
        Feed $hostSide "READY|$($seat.Id)|0" $seat
        Check-Consent $true 'after a withdrawal that was in flight at PAIR commit'
        $effective = if ($resume) { $levels[$savedDifficulty - 1] } else { $level }
        $wire = @(New-PairCommit $resume)
        Assert-Value ((Read-LaunchRecord $wire[0]).CoopDifficulty -eq [int][Enum]::Parse($select.GetParameters()[0].ParameterType, $effective)) 'wrong effective pair difficulty'
        $frozen = $revision.GetValue($profile)
        $cycleLoot.Invoke($null, @($null))
        Assert-Value ($revision.GetValue($profile) -eq $frozen) 'frozen PAIR changed mode'
        $commitment = $coord.GetMethod('GetCurrentHostDescriptor', $static).Invoke($null, $null)
        Assert-Value ($commitment.CoopMode -eq [int]$modeLaunch) 'commit did not carry the acknowledged mode'
        $changed = if ($life -eq 'Join') { 'difficulty' } elseif ($cached) { 'revision' }
            elseif ($life -eq 'Reconnect') { 'action' } else { 'mode' }
        Check-ClientCommit $wire $resume $changed
        if ($cached) {
            Feed $seat.Client ($pairTrace | Where-Object { $_ -clike 'PAIR_PLAY|*' } | Select-Object -Last 1)
            Drain-Exchange $right
            Relay-PairExchange
            Assert-Value ($launches.Count -eq 2) 'cached PAIR_PLAY reopened a frozen run'
        }
    } finally {
        $bound.SetValue($null, $null)
        foreach ($endpoint in $left, $right) { if ($endpoint) { $endpoint.Session.Dispose() } }
    }
}

function Get-PairClientView {
    $buttons.Clear()
    $infos.Clear()
    Assert-Value ($drawPair.Invoke($null, @($null, $false))) 'client did not draw the PAIR panel'
    $capture.Invoke($null, $null)
    [pscustomobject]@{
        Buttons = @($lobbyUi.GetField('_buttons', $static).GetValue($null))
        New = $lobbyUi.GetField('_difficultyLabel', $static).GetValue($null)
        Continue = $lobbyUi.GetField('_continueDifficulty', $static).GetValue($null)
        Head = $lobbyUi.GetField('_pairHead', $static).GetValue($null)
        Notice = $lobbyUi.GetField('_difficultyNotice', $static).GetValue($null)
    }
}

function Check-SharedLootPanel([bool]$pair, [bool]$offered, [bool]$russian) {
    Setup-Lobby Easy 1
    $probe::Russian = $russian
    $buttons.Clear()
    $infos.Clear()
    $hostSide.Pair = $pair
    Use-Side $hostSide
    # M2 BETA1 B4: offered = the player beta table (no COOP_PROBE); otherwise this PC has TC_SHARED_LOOT_DISABLE=1.
    $moduleRun.SetValue($null, $(if ($offered) { $lootRun } else { $killRun }))
    $sessionType.GetField('_pairOptions', $static).SetValue($null, $false)
    $null = $drawPair.Invoke($null, @($null, $true))
    $label = if ($russian) { 'Режим (новый забег): Обычный' } else { 'Mode (new run): Ordinary' }
    $toggleButton = @($buttons | Where-Object Label -CEQ $label)
    Assert-Value ($toggleButton.Count -eq [int]($pair -and $offered)) 'Shared Loot toggle escaped its pair panel or the kill switch'
    $betaHelp = $lootLobby.GetMethod('Help', $static).Invoke($null, @($russian))
    Assert-Value (!$toggleButton.Count -or $toggleButton[0].Help -ceq $betaHelp) "mode button hint: $($toggleButton[0].Help)"
    $before = $revision.GetValue($profile)
    $cycleLoot.Invoke($null, @($null))
    Assert-Value (($revision.GetValue($profile) -gt $before) -eq ($pair -and $offered)) 'hidden toggle changed the offer'
    if (!$pair) { return }

    $seat = $seats[0]
    $controls = [Collections.Generic.Queue[object]]::new()
    $pairTrace = [Collections.Generic.List[string]]::new()
    $launches = [Collections.Generic.List[bool]]::new()
    $saves = Join-Path $WorkDir ('panel-' + [guid]::NewGuid().ToString('N'))
    $savedMode = [int]$steam
    $left = $right = $null
    try {
        $left = New-PairEndpoint $hostSide $seat $true "$saves/host" $true $controls $pairTrace $launches $savedMode
        $right = New-PairEndpoint $seat.Client $seat $false "$saves/client" $true $controls $pairTrace $launches $savedMode
        Connect-Seat $seat @() 'W'
        $start = $exchangeType.GetMethod('Start', $instance)
        foreach ($endpoint in $left, $right) { $start.Invoke($endpoint.Exchange, $null) }
        Relay-PairExchange
        # M2 BETA1 B4: the host's Continue of a Shared Loot save (Steam rows) is disabled with the kill switch, and its
        # hint names the switch; otherwise it has no hint.
        Use-Side $hostSide
        $buttons.Clear()
        $infos.Clear()
        $null = $drawPair.Invoke($null, @($null, $true))
        $continueLabel = if ($russian) { 'Продолжить' } else { 'Continue' }
        $hostContinue = @($buttons | Where-Object Label -CEQ $continueLabel)
        $continueBlocked = $savedMode -eq 1 -and !$offered
        $continueHelp = if ($continueBlocked) { $offText[$russian] } else { '' }
        Assert-Value ($hostContinue.Count -eq 1 -and [string]$hostContinue[0].Help -ceq $continueHelp -and
            (!$continueBlocked -or !$hostContinue[0].Enabled)) "host Continue of a mode $savedMode save offered=$offered enabled=$($hostContinue[0].Enabled) hint=$($hostContinue[0].Help)"
        $newMode = [int]($offered -and !$steam)
        $easy = [Enum]::Parse($select.GetParameters()[0].ParameterType, 'Easy')
        $null = $select.Invoke($profile, @($easy, $newMode))
        Host-Offer $true
        Feed $seat.Client (@(Read-Offer $seat)[-1])
        $null = Relay-Ready $seat

        $modeNames = if ($russian) { 'Обычный', 'Общая добыча' } else { 'Ordinary', 'Shared Loot' }
        $easyName, $hardName, $unavailable = if ($russian) { 'Лёгкая', 'Сложная', 'Недоступно' } else { 'Easy', 'Hard', 'Unavailable' }
        Use-Side $seat.Client
        $view = Get-PairClientView
        Assert-Value ($view.New -clike "*: $($modeNames[$newMode])*${easyName}") "overlay New profile: $($view.New)"
        $continue = if ($savedMode -eq 1 -and !$offered) { $unavailable } else { "$($modeNames[$savedMode])*${hardName}" }
        Assert-Value ($view.Continue -clike "*: $continue") "overlay Continue offer: $($view.Continue)"
        Assert-Value ($view.Head -clike "*: $($modeNames[$savedMode])*${hardName}*") "overlay saved HEAD: $($view.Head)"
        Assert-Value (!$view.Notice -and !($view.Buttons.Label -clike 'Mode (new run): *' -or
            $view.Buttons.Label -clike 'Режим (новый забег): *')) 'first offer showed a change notice or a client mode toggle'
        $readyLabel = if ($russian) { 'Готов: нет' } else { 'Ready: Off' }
        $readyButton = @($view.Buttons | Where-Object Label -CEQ $readyLabel)
        Assert-Value ($readyButton.Count -eq 1 -and $readyButton[0].Enabled) 'visible offer did not enable Ready'
        $readyButton[0].OnClick.Invoke()
        $rev = $revision.GetValue($profile)
        Assert-Value ((@(Relay-Ready $seat) -join ',') -ceq "COPTACK|$rev,READY|$($seat.Id)|1") 'client ACK did not match the displayed first offer'

        $hard = [Enum]::Parse($select.GetParameters()[0].ParameterType, 'Hard')
        Assert-Value ($select.Invoke($profile, @($hard, $newMode))) 'host did not revise the visible difficulty'
        Host-Offer $true
        Feed $seat.Client (Read-Offer $seat)
        $null = Relay-Ready $seat
        Use-Side $seat.Client
        $readyButton[0].OnClick.Invoke()
        Assert-Value (!$ready.GetValue($null) -and !(Relay-Ready $seat)) 'an old Ready button acknowledged an unseen revision'
        Use-Side $seat.Client
        $view = Get-PairClientView
        $notice = if ($russian) { 'Хост изменил параметры забега.*' } else { 'The host changed the run options.*' }
        Assert-Value ($view.Notice -clike $notice -and $view.New -clike "*: $($modeNames[$newMode])*${hardName}") 'overlay lost the change notice or the revised profile'
        # NET13 XFIXA X14. After a Shared Loot quit without a common save the guest keeps a save notice for the whole lobby. It has
        # its own line. Only after a refused load is Ready off for good, and "Press Ready again" would be wrong.
        $storage = $sessionType.GetField('_storageNotice', $static)
        $boundPair = $assembly.GetType('TwinCells.Pairs.PairMode', $true).GetProperty('Bound', $static).GetValue($null)
        Assert-Value ($null -ne $boundPair) 'no pair session on the guest'
        $refusedLoad = $boundPair.GetType().GetMember('NativeLoadFailed', $instance)[0]
        try {
            $storage.SetValue($null, 'fixture save notice')
            Assert-Value ((Get-PairClientView).Notice -clike $notice) 'a save notice hid the reason why Ready went off'
            $refusedLoad.SetValue($boundPair, $true)
            Assert-Value (!(Get-PairClientView).Notice) 'a refused load was told to press Ready again'
        } finally {
            $refusedLoad.SetValue($boundPair, $false)
            $storage.SetValue($null, $null)
        }
        $fresh = @($view.Buttons | Where-Object Label -CEQ $readyLabel)
        Assert-Value ($fresh.Count -eq 1 -and $fresh[0].Enabled) 'revised displayed offer did not enable Ready'
        $fresh[0].OnClick.Invoke()
        $rev = $revision.GetValue($profile)
        Assert-Value ((@(Relay-Ready $seat) -join ',') -ceq "COPTACK|$rev,READY|$($seat.Id)|1") 'client ACK did not match the revised visible offer'
        Use-Side $seat.Client
        Assert-Value (!(Get-PairClientView).Notice) 'overlay kept the change notice after acknowledgement'
        if ($offered) {
            # M2 BETA1 B4: the same offer carries Shared Loot (the new run on TCP, the saved Continue profile on Steam). A
            # client with TC_SHARED_LOOT_DISABLE=1 refuses it cleanly: no options, no ACK and no Ready line; Ready is disabled
            # and its hint names the switch; the panel shows which part is off. No switch table (fail closed): the same
            # refusal with the generic hint.
            Use-Side $hostSide
            Assert-Value ($select.Invoke($profile, @($easy, $newMode))) 'host did not revise the Shared Loot offer'
            Host-Offer $true
            $rev = $revision.GetValue($profile)
            $offerLines = @(Read-Offer $seat)
            # the overlay shows the glyph-safe line (LobbyUiPageRules.Plain turns the ' · ' separator into ' - ')
            $offName = $modeNames[1] + $(if ($russian) { ' ? выключена' } else { ' ? off' })
            foreach ($table in 'kill', 'none') {
                $moduleRun.SetValue($null, $(if ($table -eq 'kill') { $killRun }))
                Feed $seat.Client $offerLines
                Use-Side $seat.Client
                Assert-Value (!$remoteOptions.GetValue($seat.Client.Node) -and !$acknowledgeLoot.Invoke($seat.Client.Node, @($rev)) -and
                    (Read-Property $seat.Client.Node 'RefusedSharedLootOffer')) "$table client could consent to a Shared Loot offer"
                $view = Get-PairClientView
                $refusedReady = @($view.Buttons | Where-Object { $_.Label -ceq $readyLabel -or $_.Label -ceq $(if ($russian) { 'Готов: да' } else { 'Ready: On' }) })
                $readyHint = if ($table -eq 'kill') { $offText[$russian] } else { $offText["fail-$russian"] }
                Assert-Value ($refusedReady.Count -eq 1 -and !$refusedReady[0].Enabled -and $refusedReady[0].Help -ceq $readyHint) "$table client Ready enabled=$($refusedReady[0].Enabled) hint=$($refusedReady[0].Help)"
                $expectNew = if ($newMode -eq 1) { "*: $offName" } else { "*: $($modeNames[0])*${easyName}" }
                $expectContinue = if ($savedMode -eq 1) { "*: $offName" } else { "*: $($modeNames[0])*${hardName}" }
                Assert-Value ($view.New -clike $expectNew -and $view.Continue -clike $expectContinue) "$table client refused-offer lines: $($view.New) / $($view.Continue)"
                $consent = @(Relay-Ready $seat | Where-Object { $_ -clike 'COPTACK|*' -or $_ -clike 'READY|*|1' })
                Assert-Value (!$consent.Count) "$table client sent ACK or Ready for a refused offer: $($consent -join ',')"
            }
            $moduleRun.SetValue($null, $lootRun)
        }
        $script:rowEvidence = 'overlay New, Continue, saved HEAD and change notice; Ready ACK matches displayed revision; kill switch and no table refuse a Shared Loot offer'
    } finally {
        $bound.SetValue($null, $null)
        foreach ($endpoint in $left, $right) { if ($endpoint) { $endpoint.Session.Dispose() } }
    }
}

function Check-LootIdle([bool]$preview) {
    Setup-Lobby Normal 1
    $seat = $seats[0]
    $hostSide.Pair = $seat.Client.Pair = $preview
    # M2 BETA1 B4: the player table (Shared Loot offered) is the default of both idle lobbies.
    $moduleRun.SetValue($null, $lootRun)
    Use-Side $hostSide
    if ($preview) { $cycleLoot.Invoke($null, @($null)) }
    Host-Offer $true
    Connect-Seat $seat (Read-Offer $seat) 'WO'
    Ready-All Normal Normal $preview
    $null = Read-Writes $hostSide $seat
    $null = Read-Writes $seat.Client
    Start-Sleep -Seconds 15
    $idle = @(Read-Writes $hostSide $seat; Read-Writes $seat.Client) | Where-Object { $_ }
    $modeLines = @($idle | Where-Object { $_ -cmatch '^(LOOT|TCL1|TC_HELLO|COPTS\||COPTACK\|)' })
    Assert-Value (!$modeLines.Count) "idle lobby sent option or mode lines: $($modeLines -join ',')"
    Write-Host "VERIFIED $transport idle=15s mode=$([int]$preview) mode lines=0 other lines=$(@($idle).Count)"
}

if ($FixtureOnly) { return }
$probe::IsolateTitle([dc.pr.Game])
$writer = [IO.StreamWriter]::new($TablePath)
try {
    $writer.WriteLine((@('family', 'sequence', 'result', 'detail') -join [char]9))
    if ($Group -in 'All', 'Traces') {
        $steam = $true
        Run-Row Trace 'Steam Custom -> Normal -> replacement -> baseline -> cached GEN' { Replay-Custom-Trace }
        Run-Row Trace 'Steam Easy -> pending PAIR -> Normal -> PAIR_NO -> Ready' { Replay-Manual-Trace Easy Normal $false }
    }
    foreach ($transport in 'TCP', 'Steam') {
        $steam = $transport -eq 'Steam'
        if ($Group -in 'All', 'Ordinary') {
            foreach ($seatCount in 1..3) {
                foreach ($first in $levels) { foreach ($last in $levels) {
                    foreach ($from in $actions) { foreach ($to in $actions + 'BossRush') {
                        foreach ($slot in 0..2) {
                            Run-Row Ordinary "$transport seats=$seatCount $from/$first -> $to/$last slot=$slot" {
                                Replay-Ordinary $from $to $first $last $slot $seatCount
                            }
                        }
                    } }
                } }
            }
            foreach ($action in 'Normal', 'Continue') {
                Run-Row BossRushDoor "$transport acknowledged $action -> Boss Rush door" { Replay-BossRushDoor $action }
            }
        }
        if ($Group -in 'All', 'Join') {
            # TCP WELCOME is queued before accepting HELLO. Steam can publish the
            # offer before WELCOME. Cross both with a lagging replay on either side.
            $orders = if ($steam) { 'WOG', 'WGO', 'OWG', 'OGW' } else { 'WOG', 'WGO' }
            foreach ($from in $actions) { foreach ($to in $actions) { foreach ($level in $levels) {
                foreach ($life in 'Join', 'Reconnect', 'Replacement', 'Title') {
                    foreach ($order in $orders) {
                        Run-Row Join "$transport $life $from->$to $level order=$order" {
                            Replay-Join $from $to $level $life $order
                        }
                    }
                }
            } } }
        }
        if ($Group -in 'All', 'Pair') {
            foreach ($first in $levels) { foreach ($last in $levels) {
                foreach ($afterDecline in $false, $true) {
                    Run-Row PairDecline "$transport client request $first->$last updateAfterDecline=$afterDecline" {
                        Replay-Manual-Trace $first $last $afterDecline
                    }
                }
                Run-Row PairDecline "$transport host request $first->$last" { Replay-HostDeclined $first $last }
                foreach ($resume in $false, $true) {
                    foreach ($titleOrder in 'None', 'HostFirst', 'ClientFirst') {
                        $offers = if ($steam) { $false, $true } else { $false }
                        foreach ($earlyOffer in $offers) {
                            Run-Row Pair "$transport $first->$last resume=$resume title=$titleOrder early=$earlyOffer" {
                                Replay-Pair $first $last $resume $titleOrder $earlyOffer
                            }
                            if ($titleOrder -eq 'None' -and $first -eq $last) {
                                foreach ($life in 'Reconnect', 'Replacement') {
                                    Run-Row Pair "$transport $life $last resume=$resume early=$earlyOffer" {
                                        Replay-Pair $first $last $resume $titleOrder $earlyOffer $life
                                    }
                                }
                            }
                        }
                    }
                }
            } }
        }
    }
    if ($Group -in 'All', 'ActiveJoin') {
        $probe::IsolateClientLaunch($sessionType, $hooks)
        foreach ($transport in 'TCP', 'Steam') {
            foreach ($launch in 'Restart', 'Continue', 'NewGame', 'RushDoor', 'RushRun') {
                foreach ($slot in 0, 1) {
                    foreach ($repeat in $false, $true) {
                        Run-Row ActiveJoin "$transport host=$launch slot=$slot repeatOldOffer=$repeat" {
                            Replay-ActiveJoin $transport $launch $slot $repeat
                        }
                    }
                }
            }
        }
    }
    if (!$controlOnly -and $Group -in 'All', 'SharedLoot') {
        $cycleLoot = $sessionType.GetMethod('CycleSharedLootMode', $static)
        $drawPair = $sessionType.GetMethod('DrawPairPanel', $static)
        $acknowledgeLoot = $nodeType.GetMethod('AcknowledgeDifficultyOptions', $instance)
        $buttons = $ui.GetField('PendingButtons', $static).GetValue($null)
        $probe::IsolatePairPanel($sessionType)
        $lobbyUi = $assembly.GetType('LobbyUi', $true)
        $capture = $lobbyUi.GetMethod('Capture', $static)
        $assembly.GetType('LobbyUiNative', $true).GetMethod('Bind', $static).Invoke($null, $null)
        $switchTable = $assembly.GetType('TwinCells.Platform.SwitchTable', $true)
        $read = $switchTable.GetMethods($static) | Where-Object { $_.Name -eq 'Read' -and $_.GetParameters().Length -eq 1 }
        $moduleRun = $assembly.GetType('TwinCells.Platform.ModuleHost', $true).GetField('s_run', $static)
        # M2 BETA1 B4: Shared Loot is a player beta. $lootRun is a player table (this process's environment without
        # COOP_PROBE and TC_QA_SHARED_LOOT); $killRun adds TC_SHARED_LOOT_DISABLE=1; $probeRun adds COOP_PROBE=1, for the
        # QA replay control only. No table at all ($null) is the fail-closed case.
        function New-LootRun([hashtable]$over) {
            $source = [Func[string,string]]({ param($name) if ($over.ContainsKey($name)) { $over[$name] } else { [Environment]::GetEnvironmentVariable($name) } }.GetNewClosure())
            $runState = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($moduleRun.FieldType)
            Set-Field $runState 'Switches' ($read.Invoke($null, @($source)))
            return $runState
        }
        $lootRun = New-LootRun @{ COOP_PROBE = $null; TC_QA_SHARED_LOOT = $null }
        $killRun = New-LootRun @{ COOP_PROBE = $null; TC_QA_SHARED_LOOT = $null; TC_SHARED_LOOT_DISABLE = '1' }
        $probeRun = New-LootRun @{ COOP_PROBE = '1'; TC_QA_SHARED_LOOT = $null }
        # With a switch table the handshake also asks part 19 for its wire core (protocol 113). It is not installed here.
        $wireReady = $nodeType.GetField('WireOperational', $static)
        # Any static bool that is true. The readers call it on pool threads, where a script block cannot run.
        if ($wireReady) { $wireReady.SetValue($null, [Environment].GetProperty('Is64BitProcess').GetMethod.CreateDelegate([Func[bool]])) }
        try {
            $lootLobby = $assembly.GetType('TwinCells.Modes.SharedLoot.SharedLootLobby', $true)
            # The hints of a PC that cannot offer, continue or accept Shared Loot: the kill switch named, or the generic one.
            $offText = @{}
            foreach ($ru in $false, $true) {
                $offText[$ru] = $lootLobby.GetMethod('Unavailable', $static).Invoke($null, @($ru, 'TC_SHARED_LOOT_DISABLE'))
                $offText["fail-$ru"] = $lootLobby.GetMethod('Unavailable', $static).Invoke($null, @($ru, $null))
            }
            $enabled = $sessionType.GetProperty('SharedLootOptionsEnabled', $static).GetMethod.CreateDelegate([Func[bool]])
            $canStart = $sessionType.GetMethod('CanStartLootMode', $static).CreateDelegate([Func[int,bool]])
            $moduleRun.SetValue($null, $null)
            foreach ($pair in $false, $true) {
                $requested.SetValue($null, $pair)
                Run-Row SharedLootCost "mode=0 pair=$pair 100000 calls per guard" {
                    $bytes = $probe::MeasureOrdinaryModeGuards($enabled, $canStart)
                    Assert-Value ($bytes -eq 0) "Ordinary mode guards allocated $bytes bytes"
                    Write-Host "VERIFIED Ordinary mode guards pair=$pair allocated=$bytes B (100000 calls each)"
                }
            }
            foreach ($transport in 'TCP', 'Steam') {
                $steam = $transport -eq 'Steam'
                foreach ($preview in $false, $true) {
                    Run-Row SharedLootCost "$transport idle=15s mode=$([int]$preview)" { Check-LootIdle $preview }
                }
                foreach ($ru in $false, $true) { foreach ($pair in $false, $true) { foreach ($offered in $false, $true) {
                    Run-Row SharedLootPanel "$transport pair=$pair offered=$offered russian=$ru" { Check-SharedLootPanel $pair $offered $ru }
                } } }
                $probe::Russian = $false
                $moduleRun.SetValue($null, $lootRun)
                foreach ($choice in 0, 1) {
                    foreach ($life in 'Join','Reconnect','Replacement') {
                        Run-Row SharedLootLaunch "$transport PAIR picked=$choice life=$life" {
                            Replay-SharedLoot $choice 'Hard' 1 $true $life $false $true
                        }
                    }
                }
                foreach ($modeChoice in 0, 1) { foreach ($level in $levels) { foreach ($seatCount in 1..3) {
                    foreach ($pair in $false, $true) { foreach ($life in 'Join','Reconnect','Replacement') { foreach ($cached in $false, $true) {
                        $surface = if ($pair) { 'PAIR' } else { 'Ordinary' }
                        Run-Row SharedLoot "$transport $surface mode=$modeChoice $level seats=$seatCount $life cached=$cached" {
                            Replay-SharedLoot $modeChoice $level $seatCount $pair $life $cached
                        }
                    } } }
                } } }
            }
        } finally {
            $moduleRun.SetValue($null, $null)
            if ($wireReady) { $wireReady.SetValue($null, $null) }
        }
    }
    if (!$controlOnly -and $Group -in 'All', 'PairRecovery', 'PairDropTitle') {
        $drawPair = $sessionType.GetMethod('DrawPairPanel', $static)
        $buttons = $ui.GetField('PendingButtons', $static).GetValue($null)
        $lobbyUi = $assembly.GetType('LobbyUi', $true)
        $capture = $lobbyUi.GetMethod('Capture', $static)
        if ($Group -in 'PairRecovery', 'PairDropTitle') {
            $probe::IsolatePairPanel($sessionType)
            $probe::IsolateClientLaunch($sessionType, $hooks)
            $assembly.GetType('LobbyUiNative', $true).GetMethod('Bind', $static).Invoke($null, $null)
        }
        $probe::Russian = $false
        $fixturePatch = [HarmonyLib.Harmony]::new('twincells.offline.difficulty-launch')
        $fixturePatch.Unpatch($sessionType.GetMethod('StartHostRunLaunchBeacon', $static), [HarmonyLib.HarmonyPatchType]::Prefix, $fixturePatch.Id)
        $stop = $sessionType.GetMethod('StopHostRunLaunchBeacon', $static)
        $recoveryTransports = if ($Group -eq 'PairDropTitle') { @() } else { 'TCP','Steam' }
        foreach ($transport in $recoveryTransports) {
            $steam = $transport -eq 'Steam'
            foreach ($resume in $false,$true) {
                foreach ($case in 'Ready','Difficulty','New','Continue') {
                    $heroStates = if ($case -in 'New','Continue') { $false,$true } else { $false }
                    foreach ($afterHero in $heroStates) {
                        Run-Row PairRecovery "$transport resume=$resume $case afterHero=$afterHero" {
                            try { Replay-Pair Easy Easy $resume None $false Join $case $afterHero }
                            finally { $stop.Invoke($null, @('fixture-finished')) }
                        }
                    }
                }
            }
        }
        if ($Group -in 'All', 'PairDropTitle') {
            # The disconnect toast needs the native translation table.
            $probe::IsolateToasts($sessionType)
            foreach ($transport in 'TCP','Steam') {
                $steam = $transport -eq 'Steam'
                foreach ($dropFirst in $true, $false) { foreach ($replacement in $false, $true) {
                    $order = if ($dropFirst) { 'drop-then-title' } else { 'title-then-drop' }
                    Run-Row PairDropTitle "$transport $order replacement=$replacement" {
                        try { Replay-PairDropTitle $dropFirst $replacement }
                        finally { $stop.Invoke($null, @('fixture-finished')) }
                    }
                } }
            }
        }
    }
} finally {
    $writer.Dispose()
    $tcpOther.Dispose()
    $tcpClient.Dispose()
    $listener.Stop()
}
Write-Host "VERIFIED lobby sequences PASS=$passed FAIL=$failed total=$($passed + $failed) table=$TablePath"
if ($failed) { exit 1 }
