# Run in a fresh pwsh 7 process. The managed DLLs are existing build artifacts.
# The fixture invokes the branch postfix and the corpse/revive predicates directly.
# It creates neither a game hero nor a transport and installs no Harmony patches.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$env:DCCM_OverridePath_CORE_ROOT = Join-Path ([IO.Path]::GetTempPath()) "twincells-offline-$PID"
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$level = 'PrisonStart'
$branch = 1784732746
$remoteId = 1

function Require([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Receive-Line([string]$Line) {
    $payload = [object[]]@($Line, $remoteId, $null)
    Require ($handleLine.Invoke($net, $payload)) "Wire line was not handled: $Line"
}

function Release-List($List) {
    $method = $nodeType.GetMethod('ReleaseConsumedList', $static)
    $null = $method.MakeGenericMethod($List.GetType().GenericTypeArguments).Invoke($null, (,$List))
}

function Read-DisplayBranch {
    $snapshots = $null
    $hasSnapshot = $net.TryConsumeRemoteSnapshot([ref]$snapshots)
    try {
        foreach ($snapshot in $snapshots) {
            # Same map id, so the base should-keep-visible predicate admits the snapshot to U9.
            $arguments = [object[]]@($mod, $snapshot, $level, $true)
            $null = $afterVisibility.Invoke($null, $arguments)
        }
        return $hasSnapshot
    }
    finally {
        Release-List $snapshots
    }
}

function Read-DownedScope([switch]$ReviveFirst) {
    $arguments = @($true, $downed)
    if ($ReviveFirst) { $revive = $reviveSameBranch.Invoke($null, $arguments) }
    $corpse = $corpseSameBranch.Invoke($null, $arguments)
    if (!$ReviveFirst) { $revive = $reviveSameBranch.Invoke($null, $arguments) }
    [pscustomobject]@{
        Corpse = $corpse
        Revive = $revive
        Hidden = $visibilityType.GetMethod('IsHidden', $static).Invoke($null, @($remoteId))
        Relation = $track.Last
    }
}

function Assert-Predicates($Body, [bool]$Base, [bool]$Expected, [string]$Case) {
    $argsForFilter = @($Base, $Body)
    $corpse = $corpseSameBranch.Invoke($null, $argsForFilter)
    $revive = $reviveSameBranch.Invoke($null, $argsForFilter)
    Require ($corpse -eq $Expected -and $revive -eq $Expected) "$Case base=$Base corpse=$corpse revive=$revive expected=$Expected"
}

function Queue-ClientLine([string]$Line) {
    $offer = $dispatch.Invoke($net, @($Line, [Diagnostics.Stopwatch]::GetTimestamp(), $remoteId, $null))
    $offer.GetAwaiter().GetResult()
    Require ((Read-Property $inbox 'Count') -eq 1) "Expected one framed record for $Line"
}

function New-HostPeer([bool]$Steam, [int]$Id) {
    if ($Steam) {
        $type = $nodeType.GetNestedType('SteamClientConnection', $instance)
        return [Activator]::CreateInstance($type, @([Steamworks.CSteamID]::new([uint64](100 + $Id)), $Id))
    }
    $type = $nodeType.GetNestedType('ClientConnection', $instance)
    $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    $type.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, $Id)
    return $peer
}

try {
    $dll = Join-Path $Build 'mod/TwinCells/TwinCells.dll'
    $manifest = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
    $hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
    $expectedHash = $manifest.outputs.'mod/TwinCells/TwinCells.dll'.sha256
    Require ($hash -eq $expectedHash) 'DLL hash differs from build.json'
    "BUILD commit=$($manifest.commit) dirty=$($manifest.dirty) sha256=$hash"

    $modType = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
    $visibilityType = $assembly.GetType('CoopBranchVisibilityPatch', $true)

    $net = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($net, 2)
    $pending = $nodeType.GetField('_pendingPlayerDownStates', $instance)
    $queue = $pending.FieldType.GetConstructor($instance, $null, [type[]]@([int]), $null).Invoke(@(16))
    $pending.SetValue($net, $queue)
    $handleLine = $nodeType.GetMethod('HandleLine', $instance)

    $mod = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($modType)
    $modType.GetField('_net', $static).SetValue($null, $net)
    $modType.GetProperty('Instance', $static).SetValue($null, $mod)
    $downedType = $modType.GetNestedType('RemoteDownedState', [Reflection.BindingFlags]::NonPublic)
    foreach ($binding in @(
        @('MarkerLevel', $modType.GetField('_localLastDoorMarkerLevelId', $instance)),
        @('MarkerToken', $modType.GetField('_localLastDoorMarkerToken', $instance)),
        @('DownedUserId', $downedType.GetField('UserId', $instance))
    )) {
        # Older DLLs bind these fields at install. The fixture never installs game hooks.
        $pin = $visibilityType.GetField($binding[0], $static)
        if ($pin) { $pin.SetValue($null, $binding[1]) }
    }
    $visibilityType.GetField('Published', $static).SetValue($null, $true)
    $visibilityType.GetField('Session', $static).SetValue($null, $net)
    $visibilityType.GetProperty('MarkerDisabled', $static).SetValue($null, $true)
    $afterVisibility = $visibilityType.GetMethod('AfterVisibility', $static)
    $corpseSameBranch = $visibilityType.GetMethod('CorpseSameBranch', $static)
    $reviveSameBranch = $visibilityType.GetMethod('ReviveSameBranch', $static)
    $registerRoom = $modType.GetMethod('RegisterLocalDoorMarker', $instance)

    $null = $registerRoom.Invoke($mod, @($level, 0))
    Receive-Line "ZROOM|1|$level|$branch"
    Receive-Line "1|537|550|1|$level|1"
    Require (Read-DisplayBranch) 'Initial pose and branch were not published'

    # Advance the existing mismatch past production hysteresis without waiting on the wall clock.
    $track = $visibilityType.GetMethod('TrackOf', $static).Invoke($null, @($remoteId))
    Require ($track.Last.ToString() -eq 'Different') 'Initial branch mismatch was not recorded'
    $track.DifferentSince = [Diagnostics.Stopwatch]::GetTimestamp() - [Diagnostics.Stopwatch]::Frequency
    Require (Read-DisplayBranch) 'Initial pose disappeared'
    Require $track.Hidden 'The split-room mismatch did not hide the peer'

    Receive-Line "PDOWN|1|1|539|552|$level"
    $received = $null
    Require ($net.TryConsumePlayerDownStates([ref]$received)) 'PDOWN was not received'
    try {
        Require ($received.Count -eq 1 -and $received[0].IsDowned -and $received[0].UserId -eq $remoteId) 'Unexpected PDOWN state'
        $downed = [Activator]::CreateInstance($downedType, $true)
        $downed.UserId = $received[0].UserId
        $downed.LevelId = $received[0].LevelId
        $downed.X = $received[0].X
        $downed.Y = $received[0].Y
        $receipt = $downedType.GetField('ReceivedAtTicks', $instance)
        if ($receipt) {
            $receipt.SetValue($downed, $received[0].GetType().GetField('ReceivedAtTicks', $instance).GetValue($received[0]))
        }
    }
    finally {
        Release-List $received
    }
    $downedField = $modType.GetField('_remoteDowned', $instance)
    $downedStates = [Activator]::CreateInstance($downedField.FieldType)
    $downedStates.Add($remoteId, $downed)
    $downedField.SetValue($mod, $downedStates)
    $bodiesField = $modType.GetField('_remoteDownedCines', $instance)
    $bodies = [Activator]::CreateInstance($bodiesField.FieldType)
    $bodiesField.SetValue($mod, $bodies)
    $outside = Read-DownedScope
    "OUTSIDE relation=$($outside.Relation) hidden=$($outside.Hidden) corpse=$($outside.Corpse) revive=$($outside.Revive)"
    Require (!$outside.Corpse -and !$outside.Revive) 'Cross-branch negative control failed'

    $null = $registerRoom.Invoke($mod, @($level, $branch))
    $localRoom = $modType.GetField('_localLastDoorMarkerToken', $instance).GetValue($mod)
    $remoteRoom = $nodeType.GetField('_remotes', $instance).GetValue($net)[$remoteId].RoomId
    Require ($localRoom -eq $branch -and $remoteRoom -eq $branch) 'Room markers did not converge'
    $snapshotAfterEntry = Read-DisplayBranch
    [double]$rawX = 0
    [double]$rawY = 0
    [string]$rawLevel = ''
    $rawPose = $net.TryGetRemotePosition($remoteId, [ref]$rawX, [ref]$rawY, [ref]$rawLevel)
    Require (!$snapshotAfterEntry -and $rawPose -and $rawX -eq 537 -and $rawY -eq 550 -and $rawLevel -ceq $level) 'Room entry must cut only the display pose'
    Require ($downed.X -eq 539 -and $downed.Y -eq 552) 'PDOWN anchor changed on local room entry'
    $inside = Read-DownedScope -ReviveFirst
    "INSIDE localRoom=$localRoom remoteRoom=$remoteRoom authoritativePose=$rawPose posSnapshot=$snapshotAfterEntry relation=$($inside.Relation) hidden=$($inside.Hidden) corpse=$($inside.Corpse) revive=$($inside.Revive)"

    Receive-Line "1|539|552|1|$level|2"
    Require (Read-DisplayBranch) 'Fresh pose positive control was not published'
    $fresh = Read-DownedScope
    "FRESH_POS relation=$($fresh.Relation) hidden=$($fresh.Hidden) corpse=$($fresh.Corpse) revive=$($fresh.Revive)"
    Require ($fresh.Corpse -and $fresh.Revive) 'Fresh pose positive control failed'
    Require ($visibilityType.GetProperty('Faults', $static).GetValue($null) -eq 0) 'Branch patch faulted'

    Require (!$corpseSameBranch.Invoke($null, @($false, $downed)) -and !$reviveSameBranch.Invoke($null, @($false, $downed))) 'Cross-level filters must stay closed'

    # The partner can change its own ZROOM while the local marker and PDOWN anchor stay put.
    Receive-Line "ZROOM|1|$level|0"
    Require (!(Read-DisplayBranch)) 'ZROOM republished a cut pose'
    # The body is on the screen: it stays for the hold time, so that a short mismatch cannot flicker.
    $bodies.Add($remoteId, $null)
    $remoteSplit = Read-DownedScope
    # No body yet, as on arrival in the next room before the downed player has followed: none is put up.
    $bodies.Clear()
    $unshown = Read-DownedScope
    $bodies.Add($remoteId, $null)
    $track.DifferentSince = [Diagnostics.Stopwatch]::GetTimestamp() - [Diagnostics.Stopwatch]::Frequency
    $afterHold = Read-DownedScope
    $bodies.Clear()
    Receive-Line "ZROOM|1|$level|$branch"
    $rejoined = Read-DownedScope -ReviveFirst
    "REMOTE_ZROOM first=$($remoteSplit.Relation) heldHidden=$($afterHold.Hidden) rejoined=$($rejoined.Relation)"
    if (!$inside.Corpse -or !$inside.Revive -or $inside.Relation.ToString() -cne 'Same' -or
        $remoteSplit.Hidden -or $remoteSplit.Relation.ToString() -cne 'Different' -or
        $afterHold.Corpse -or $afterHold.Revive -or !$rejoined.Corpse -or !$rejoined.Revive) {
        'FAIL A known downed peer in the same branch requires a new POS to become eligible'
        exit 1
    }
    'PASS Corpse and revive scope follow room entry while the downed peer sends no POS'
    "SPLIT shown=$($remoteSplit.Corpse) unshown=$($unshown.Corpse) hidden=$($unshown.Hidden)"
    if (!$remoteSplit.Corpse -or $unshown.Corpse -or $unshown.Hidden) {
        'FAIL A new body flashes in the wrong room for the hold time'
        exit 1
    }
    'PASS A shown body keeps its hold time and a new one waits for the right room'

    $dispatch = $nodeType.GetMethod('DispatchReceivedLine', $instance)
    $drain = $nodeType.GetMethod('RunOneReceive', $instance)
    $clientInbox = $nodeType.GetProperty('ClientReceive', $instance)
    $inbox = $clientInbox.GetValue($net)
    $down = "PDOWN|1|1|539|552|$level"
    Queue-ClientLine $down
    $null = $nodeType.GetMethod('CleanupClient', $instance).Invoke($net, $null)
    $drop = Read-DownedScope
    Require (!$net.HasRemote -and $downedStates.Count -eq 1) 'Disconnect window was not reached'
    if ($drop.Corpse -or $drop.Revive) {
        "FAIL Disconnected slot before ghost cleanup corpse=$($drop.Corpse) revive=$($drop.Revive)"
        exit 1
    }
    Require ((Read-Property $inbox 'Count') -eq 0 -and $null -eq $drain.Invoke($net, @($false))) 'Retired inbox retained a PDOWN'
    foreach ($name in 'CorpseDisabled','Disabled') {
        $switch = $visibilityType.GetProperty($name, $static)
        $switch.SetValue($null, $true)
        try {
            Assert-Predicates $downed $true $true $name
            Assert-Predicates $downed $false $false $name
        } finally { $switch.SetValue($null, $false) }
    }
    'PASS Corpse and module kill switches return both base verdicts for the disconnected body'

    $net = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($net, 2)
    $modType.GetField('_net', $static).SetValue($null, $net)
    $inbox = $clientInbox.GetValue($net)
    Receive-Line "ZROOM|1|$level|$branch"
    $reused = Read-DownedScope
    Require (!$reused.Corpse -and !$reused.Revive) 'A queued PDOWN reclaimed the old slot'
    Queue-ClientLine $down
    Require ($drain.Invoke($net, @($false)) -ceq $down) 'Rejoined PDOWN was not drained'
    $reused = Read-DownedScope
    Require (!$reused.Corpse -and !$reused.Revive) 'A fresh down of the reused ID admitted the old body'

    foreach ($name in '_remoteReviveVisibilityGraceUntilTicks','_downedAnnouncements') {
        $field = $modType.GetField($name, $instance)
        $field.SetValue($mod, [Activator]::CreateInstance($field.FieldType))
    }
    $null = $modType.GetField('_downedAnnouncements',$instance).GetValue($mod).Add($remoteId)
    $null = $modType.GetMethod('ConsumeRemoteDownedStates',$instance).Invoke($mod,@($net))
    $fresh = Read-DownedScope
    Require ($fresh.Corpse -and $fresh.Revive) 'Freshly consumed body of the rejoined peer was filtered'
    Queue-ClientLine $down
    $net.ClearRemoteRoomMarkers()
    Require ($drain.Invoke($net, @($false)) -ceq $down) 'Queued PDOWN did not cross the world cut'
    Require (!$net.TryConsumePlayerDownStates([ref]$received)) 'Pre-cut PDOWN reached the new world'
    $reset = Read-DownedScope
    Require (!$reset.Corpse -and !$reset.Revive) 'Last-world PDOWN survived a same-map reset'
    'PASS Disconnect, ID reuse and same-map restart fence the body until a current PDOWN is consumed'

    $remoteId = 2
    foreach ($steam in $false, $true) {
        $net = New-TestServer
        $nodeType.GetField('ID', $instance).SetValue($net, 1)
        $nodeType.GetField('_useSteamTransport', $instance).SetValue($net, $steam)
        $modType.GetField('_net', $static).SetValue($null, $net)
        $peers = if ($steam) { '_steamClients' } else { '_clients' }
        $peers = $nodeType.GetField($peers, $instance).GetValue($net)
        $peer = New-HostPeer $steam $remoteId
        $other = New-HostPeer $steam 3
        $null = $other.TryCompleteHandshake()
        $peers.Add(3, $other)
        $peers.Add($remoteId, $peer)
        $null = $peer.TryCompleteHandshake()
        Receive-Line "ZROOM|2|$level|$branch"
        Receive-Line "PDOWN|2|1|539|552|$level"
        $body = [Activator]::CreateInstance($downedType, $true)
        $body.UserId = $remoteId
        $downedStates[$remoteId] = $body
        $null = $modType.GetField('_downedAnnouncements', $instance).GetValue($mod).Add($remoteId)
        $null = $modType.GetMethod('ConsumeRemoteDownedStates', $instance).Invoke($mod, @($net))
        Require ($body.X -eq 539 -and $body.Y -eq 552 -and $body.LevelId -ceq $level) 'Host did not consume the PDOWN body'
        Assert-Predicates $body $true $true 'Host with live peer'
        if ($steam) { $peer.Retire() } else { $null = $peer.TryMarkRefused() }
        Assert-Predicates $body $true $false 'Host with retired/refused peer'
        $null = $peers.Remove($remoteId)
        Require ($net.HasRemote -and $peers.ContainsKey(3)) 'Host lost the other live peer'
        Assert-Predicates $body $true $false 'Host with absent peer'
        $peers.Add($remoteId, (New-HostPeer $steam $remoteId))
        Assert-Predicates $body $true $false 'Host with incomplete handshake'
        "PASS host steam=$steam live, retired/refused, missing and handshaking slot with another connected peer"
    }
    $faults = $visibilityType.GetProperty('Faults', $static)
    $before = $faults.GetValue($null)
    Require ($before -eq 0) 'A downed predicate faulted before the injected error'
    Assert-Predicates ([object]::new()) $true $true 'Fault fallback'
    Require ($faults.GetValue($null) -eq ($before + 2)) 'Fault fallback was not exercised by both predicates'
    'PASS Both predicates return the base verdict when their check faults'
    exit 0
}
catch {
    "ERROR Fixture setup or control failed: $($_.Exception.GetBaseException().Message)"
    $_.ScriptStackTrace
    exit 2
}
