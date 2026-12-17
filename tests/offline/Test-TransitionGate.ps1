# Run in a fresh pwsh 7 process. Loads existing DLLs and creates managed fixtures.
# No sockets or native hooks. Local level changes and frame times are fixture inputs.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$env:DCCM_OverridePath_CORE_ROOT = Join-Path ([IO.Path]::GetTempPath()) "twincells-offline-$PID"
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$fromLevel = 'PrisonStart'
$gateLevel = 'T_Courtyard'
$peer = 2

function Require([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Receive-Line([string]$Line) {
    $arguments = [object[]]@($Line, $peer, $null)
    Require ($handleLine.Invoke($net, $arguments)) "Wire line was not handled: $Line"
}

function Receive-FramedLine([string]$Line) {
    $arrival = [Diagnostics.Stopwatch]::GetTimestamp()
    $dispatch.Invoke($net, @($Line, $arrival, $peer, $connection)).GetAwaiter().GetResult()
    Require ($drain.Invoke($net, @($false)) -ceq $Line) "Line did not drain from the host peer inbox: $Line"
}

function Step-Level([long]$Time) {
    [int]$id = 0
    [double]$x = 0
    [double]$y = 0
    [string]$poseLevel = $null
    [string]$announcedLevel = $null
    $null = $net.TryGetRemotePosition($peer, [ref]$x, [ref]$y, [ref]$poseLevel)
    if ($observe) {
        # The managed observation used by the built gate, with fixture map and time.
        $null = $observe.Invoke($null, @($net, $gateLevel, $Time))
    } else {
        # The review's replay of the inline observation on pre-fix DLLs.
        if (!$net.HasRemote -or !$net.TryGetRemote([ref]$id, [ref]$x, [ref]$y)) { $id = 0 }
        if ($id -ne [int]$partnerId.GetValue($null)) {
            $left.Reset()
            $partnerId.SetValue($null, $id)
        }
        if ($id -gt 0) {
            $known = ![string]::IsNullOrWhiteSpace($poseLevel)
            $null = $left.Step($known, ($known -and $poseLevel -ceq $gateLevel), $Time)
        }
    }
    $null = $net.TryGetRemoteLevelId([ref]$announcedLevel)
    [pscustomobject]@{
        Time = $Time - $start
        PoseLevel = if ($poseLevel) { $poseLevel } else { '-' }
        Announced = if ($announcedLevel) { $announcedLevel } else { '-' }
        Left = $left.Latched
    }
}

function Write-Level([string]$Stage, $s) {
    "$Stage t=$($s.Time)ms rawPoseLevel=$($s.PoseLevel) announcedLevel=$($s.Announced) left=$($s.Left)"
}

function Read-Verdict($Entry) {
    $inputs = $inputsFor.Invoke($null, @($net, $Entry, $true))
    $arguments = [object[]]@($inputs, $null)
    $verdict = $decide.Invoke($null, $arguments)
    [pscustomobject]@{ Verdict = $verdict; Reason = [string]$arguments[1] }
}

function Test-Release([string]$Row, [string]$Expected, [scriptblock]$ApplyEvent) {
    $entry.Held = $first.Verdict.ToString() -ceq 'Hold'
    $entry.Released = $false
    $entry.Reason = $null
    if ($first.Verdict.ToString() -ceq 'Release') {
        $null = $release.Invoke($null, @($entry, $first.Reason, $net, ($start + 6000)))
    }

    & $ApplyEvent
    $afterEvent = Read-Verdict $entry
    if ($openNow.Invoke($null, @($entry.Held, $entry.Released, $entry.LastWantOpen, $afterEvent.Verdict))) {
        $null = $release.Invoke($null, @($entry, $afterEvent.Reason, $net, ($start + 10000)))
    }
    "$Row held=$($entry.Held) release=$($entry.Reason) expected=$Expected"
    $reason = if ($entry.Held) { $Expected } else { $first.Reason }
    Require ($entry.Released -and $entry.Reason -ceq $reason) "$Row release control failed"
}

try {
    $dll = Join-Path $Build 'mod/TwinCells/TwinCells.dll'
    $manifest = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
    $hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
    Require ($hash -eq $manifest.outputs.'mod/TwinCells/TwinCells.dll'.sha256) 'DLL hash differs from build.json'
    "BUILD commit=$($manifest.commit) dirty=$($manifest.dirty) sha256=$hash"
    $modType = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
    $gate = $assembly.GetType('CoopTransitionGatePatch', $true)
    $rules = $assembly.GetType('CoopTransitionGateRules', $true)

    $net = New-TestServer
    $nodeType.GetField('ID', $instance).SetValue($net, 1)
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($net, $false)
    $clients = $nodeType.GetField('_clients', $instance).GetValue($net)
    $connectionType = $nodeType.GetNestedType('ClientConnection', $instance)
    $connection = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($connectionType)
    $clients.Add($peer, $connection)
    $handleLine = $nodeType.GetMethod('HandleLine', $instance)
    $mod = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($modType)
    $modType.GetField('_net', $static).SetValue($null, $net)
    $modType.GetProperty('Instance', $static).SetValue($null, $mod)
    $modType.GetField('levelId', $instance).SetValue($mod, $gateLevel)
    $registerRoom = $modType.GetMethod('RegisterLocalDoorMarker', $instance)
    $downedField = $modType.GetField('_remoteDowned', $instance)
    $downedStates = [Activator]::CreateInstance($downedField.FieldType)
    $downedField.SetValue($mod, $downedStates)
    $isDowned = $modType.GetMethod('IsRemotePlayerDowned', $static).CreateDelegate([Func[int,bool]])
    $gate.GetField('RemoteDowned', $static).SetValue($null, $isDowned)

    $left = $gate.GetField('Left', $static).GetValue($null)
    $observe = $gate.GetMethod('UpdatePartner', $static)
    $calls = [HarmonyLib.PatchProcessor]::GetOriginalInstructions($gate.GetMethod('AfterFrame', $static)) |
        ForEach-Object { if ($_.operand -is [Reflection.MethodBase]) { $_.operand } }
    if ($observe) {
        Require ($calls -contains $observe) 'Gate frame does not call the tested partner observation'
    } else {
        Require ($calls -contains $nodeType.GetMethod('TryGetRemotePosition', $instance)) 'Unknown gate frame on this DLL'
    }
    $partnerId = $gate.GetField('PartnerId', $static)
    $inputsFor = $gate.GetMethod('InputsFor', $static)
    $decide = $rules.GetMethod('Decide', $static)
    $openNow = $rules.GetMethod('OpenNow', $static)
    $release = $gate.GetMethod('Release', $static)
    $entryType = $gate.GetNestedType('Entry', $instance)
    $null = $gate.GetMethod('EnsureSession', $static).Invoke($null, @($net))
    $seen = $gate.GetField('PartnerSeenMs', $static)
    $done = $gate.GetField('PartnerDone', $static).GetValue($null)
    $entry = [Activator]::CreateInstance($entryType, $true)
    $wireDone = [object[]]@("CPTG1|D|$peer|$gateLevel|0|PerkMaster|79:28|1", $null)
    Require ($rules.GetMethod('TryParse', $static).Invoke($null, $wireDone)) 'Invalid gate-done control packet'
    $noBV = $rules.GetMethod('Branch', $static).Invoke($null, @($false, -1, $false, $false))
    Require ($noBV -ceq $wireDone[1].Key.Branch) 'The noBV main-map key must match the DONE key'
    $entry.Key = $wireDone[1].Key
    $entry.LocalDone = $entry.LastWantOpen = $true
    $entry.Noted = $true  # The release records its reason without calling game UI.

    $null = $registerRoom.Invoke($mod, @($fromLevel, 0))
    Receive-Line "LEVEL|$peer|$fromLevel"
    Receive-Line "ZROOM|$peer|$fromLevel|0"
    Receive-Line "$peer|539|552|1|$fromLevel|1"

    # Host enters first. The client announces the new level during generation,
    # then publishes the new room/pose after the 3 s leave threshold.
    $start = 10000L
    $null = $registerRoom.Invoke($mod, @($gateLevel, 0))
    $null = $gate.GetMethod('EnsureLevel', $static).Invoke($null, @($gateLevel))
    $entered = Step-Level $start
    Write-Level 'HOST_ENTERED' $entered
    $threshold = [long]$rules.GetField('LeftLevelMs', $static).GetRawConstantValue()
    $loading = Step-Level ($start + $threshold + 1)
    Write-Level 'B11 PLAYER P03 LOADING' $loading
    Require (!$loading.Left -and $loading.Announced -ceq $fromLevel) 'PLAYER P03 loading partner counted as departed'
    $start += $threshold + 1
    Receive-Line "$peer|539|552|1|$fromLevel|2"
    $null = Step-Level ($start + 500)
    Receive-Line "LEVEL|$peer|$gateLevel"
    $announced = Step-Level ($start + 1800)
    Write-Level 'PEER_ANNOUNCED' $announced
    Require ($announced.Announced -ceq $gateLevel -and !$announced.Left) 'Announcement control failed'

    $elapsed = Step-Level ($start + $threshold + 500)
    Write-Level 'BEFORE_FRESH_POSE' $elapsed
    Receive-Line "ZROOM|$peer|$gateLevel|0"
    Receive-Line "$peer|539|552|1|$gateLevel|3"
    $arrived = Step-Level ($start + $threshold + 2200)
    Write-Level 'BOTH_AT_GATE' $arrived
    Require ($arrived.PoseLevel -ceq $gateLevel) 'Fresh pose control failed'
    $seen.SetValue($null, [Environment]::TickCount64)
    $first = Read-Verdict $entry
    "FIRST_DONE verdict=$($first.Verdict) reason=$($first.Reason)"
    Require ($first.Reason -cin 'waiting','partner-left-level') 'Unexpected initial gate decision'

    # U10-tg-noBV reverses the order. The host already has the client's done key.
    $done.Add($wireDone[1].Key)
    $hostSecond = Read-Verdict $entry
    "U10-tg-noBV HOST_DONE_SECOND verdict=$($hostSecond.Verdict) reason=$($hostSecond.Reason)"
    $secondReason = if ($first.Reason -ceq 'waiting') { 'partner-done' } else { 'partner-left-level' }
    Require ($hostSecond.Reason -ceq $secondReason) 'Host-second control failed'
    $done.Clear()

    # Apply each later event to the same initial gate decision.
    Test-Release 'U10-tg-pair' 'partner-done' { $done.Add($wireDone[1].Key) }
    $done.Clear()
    Test-Release 'U10-tg-downed' 'partner-downed' {
        $state = [Activator]::CreateInstance($downedField.FieldType.GenericTypeArguments[1], $true)
        $state.LevelId = $gateLevel
        $state.UserId = $peer
        $downedStates.Add($peer, $state)
        Require ($isDowned.Invoke($peer)) 'Downed predicate control failed'
    }
    $downedStates.Clear()
    Test-Release 'U10-tg-disconnect' 'partner-disconnected' {
        Require ($clients.Remove($peer)) 'Peer was missing from the fixture'
        $null = Step-Level ($start + 10000)
    }
    $clients.Add($peer, $connection)

    # A true departure after both occupied the gate level must still release.
    $entry.Released = $false
    $left.Reset()
    $null = Step-Level ($start + 11000)
    # A reconnected peer advertises capability again before the host considers its door.
    $seen.SetValue($null, [Environment]::TickCount64)
    Require ((Read-Verdict $entry).Reason -ceq 'waiting') 'Same-level hold control failed'
    Receive-Line 'LEVEL|2|Ramparts'
    Receive-Line '2|540|552|1|Ramparts|4'
    $null = Step-Level ($start + 12000)
    $departed = Step-Level ($start + 12000 + $threshold)
    Write-Level 'ACTUAL_DEPARTURE' $departed
    Require ((Read-Verdict $entry).Reason -ceq 'partner-left-level') 'True-departure control failed'
    $openDoor = [Activator]::CreateInstance($entryType, $true)
    $openDoor.Held = $openDoor.Noted = $true
    $null = $release.Invoke($null, @($openDoor, 'partner-left-level', $net, ($start + 12000 + $threshold)))

    # A confirmed return supersedes a completed departure even before a new POS.
    Receive-Line "LEVEL|2|$gateLevel"
    $returned = Step-Level ($start + 13000 + $threshold)
    Write-Level 'CONFIRMED_RETURN' $returned
    $returnReason = (Read-Verdict $entry).Reason
    Require ($openDoor.Released -and $openDoor.Reason -ceq 'partner-left-level' -and (Read-Verdict $openDoor).Reason -ceq 'released') 'Returning rewrote a previously released door'
    if ($elapsed.Left -or $elapsed.PoseLevel -cne $fromLevel -or $arrived.Left -or
        $first.Verdict.ToString() -cne 'Hold' -or $first.Reason -cne 'waiting' -or
        $hostSecond.Verdict.ToString() -cne 'Release' -or $hostSecond.Reason -cne 'partner-done' -or
        $returned.Left -or $returnReason -cne 'waiting') {
        'FAIL First door releases after the partner has arrived'
        exit 1
    }
    'PASS First door holds until a valid release'

    $connectionType.GetField('<AssignedId>k__BackingField', $instance).SetValue($connection, $peer)
    Initialize-TestTcpReceive $connection
    $null = $connection.TryCompleteHandshake()
    $dispatch = $nodeType.GetMethod('DispatchReceivedLine', $instance)
    $drain = $nodeType.GetMethod('RunOneReceive', $instance)

    # A legacy LEVEL has no shared POS sequence. Its reliable successor owns the next map.
    $t = $start + 20000L
    Receive-FramedLine "LEVEL|2|$fromLevel"
    Receive-FramedLine "2|537|550|1|$fromLevel|5"
    $null = Step-Level $t
    Receive-FramedLine "LEVEL|2|$gateLevel"
    $null = Step-Level ($t + 1800)
    Receive-FramedLine "2|538|550|1|$fromLevel|6"
    $late = Step-Level ($t + 1950)
    $seen.SetValue($null, [Environment]::TickCount64)
    $entry.Held = $entry.LastWantOpen = $true
    $entry.Released = $false
    $null = Step-Level ($t + 1950 + $threshold)
    $decision = Read-Verdict $entry
    if ($openNow.Invoke($null, @($entry.Held,$entry.Released,$entry.LastWantOpen,$decision.Verdict))) {
        $null = $release.Invoke($null, @($entry,$decision.Reason,$net,($t + 1950 + $threshold)))
    }
    Receive-FramedLine "2|539|550|1|$gateLevel|7"
    $null = Step-Level ($t + 5200)
    if ($late.Announced -cne $gateLevel -or $entry.Released -or $decision.Reason -cne 'waiting') {
        "FAIL Late POS at 4950 ms announced=$($late.Announced) released=$($entry.Released) reason=$($decision.Reason)"
        exit 1
    }
    'PASS Legacy late POS keeps the door held at 4950 ms and after fresh POS'

    # A new sender orders LEVEL and POS in the same segment within its paired world.
    Receive-FramedLine "LEVELEPOCH|2|0|12|$gateLevel"
    Receive-FramedLine "LEVEL|2|$gateLevel"
    Receive-FramedLine "2|540|550|1|$fromLevel|8|11|0|0"
    $old = Step-Level ($t + 6000)
    Require ($old.PoseLevel -ceq $gateLevel -and $old.Announced -ceq $gateLevel) 'An earlier POS segment crossed a LEVEL'
    Receive-FramedLine '2|540|550|1|Ramparts|9|13|0|0'
    Receive-FramedLine "LEVELEPOCH|2|0|12|$gateLevel"
    Receive-FramedLine "LEVEL|2|$gateLevel"
    $next = Step-Level ($t + 6100)
    Require ($next.Announced -ceq 'Ramparts') 'A delayed LEVEL rolled back a newer POS segment'
    Receive-FramedLine "LEVELEPOCH|2|1|14|$gateLevel"
    Receive-FramedLine "LEVEL|2|$gateLevel"
    $wrongWorld = Step-Level ($t + 6100 + $threshold)
    Require ($wrongWorld.Announced -ceq 'Ramparts' -and (Read-Verdict $entry).Reason -ceq 'partner-left-level') 'Wrong-world LEVEL changed a genuine departure'
    'PASS Sender segment wins in both arrival orders; a genuine departure still releases at 3000 ms'

    $sender = New-TestServer
    $nodeType.GetField('_role',$instance).SetValue($sender,[Enum]::Parse($assembly.GetType('NetRole'),'Client'))
    $nodeType.GetField('ID',$instance).SetValue($sender,$peer)
    $nodeType.GetField('_hasRemote',$instance).SetValue($sender,$true)
    $nodeType.GetField('_steamHostId',$instance).SetValue($sender,[Steamworks.CSteamID]::new(77))
    $budget = $nodeType.GetField('_realtimePacketBudget',$instance)
    $budget.SetValue($sender,[Activator]::CreateInstance($budget.FieldType,$instance,$null,@(98304,16.0),$null))
    Receive-Wire $sender $true 'RESTART|baseline|7|0|0'
    $bridge = $nodeType.GetField('_steamBridge',$instance).GetValue($sender)
    $force = $nodeType.GetMethod('ForceNextPosition',$instance)
    $sender.SendLevelId($peer,$fromLevel)
    $sender.TickSend(1,1,1,$fromLevel)
    $oldSegment = $bridge.LastPosition.Split('|')[6]
    $sender.SendLevelId($peer,$gateLevel)
    $packet = ($bridge.Delivered[-1] -split ' ',2)[1] -split '\n'
    $null = $force.Invoke($sender,$null)
    $sender.TickSend(2,1,1,$fromLevel)
    $duringLoad = $bridge.LastPosition.Split('|')
    $null = $force.Invoke($sender,$null)
    $sender.TickSend(3,1,1,$gateLevel)
    $fresh = $bridge.LastPosition.Split('|')
    Require ($duringLoad[1] -eq '2' -and $duringLoad[6] -eq $oldSegment -and [long]$fresh[6] -gt [long]$oldSegment) 'Staggered sender stamped the old hero with the destination epoch'
    Require ($fresh[1] -eq '3' -and $fresh[8] -eq '7' -and $packet.Count -eq 2 -and
        $packet[0] -ceq "LEVELEPOCH|2|7|$($fresh[6])|$gateLevel" -and $packet[1] -ceq "LEVEL|2|$gateLevel") 'Emitted reliable LEVEL and destination POS do not share the sender epoch'
    'PASS Actual sender stamps loading hero and destination POS with their own epochs and emits the legacy LEVEL'
    exit 0
}
catch {
    "ERROR Fixture setup or control failed: $($_.Exception.GetBaseException().Message)"
    $_.ScriptStackTrace
    exit 2
}
