# Managed endpoints and the real admission/apply pair. No socket, game or Steam client.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$failures = 0
function Check($ok, [string]$name) {
    if (!$ok) { $script:failures++; "FAIL $name" } else { "PASS $name" }
}
Add-Type 'public static class PoseCounts {
    public static int Parses, Builds;
    public static void Parse() { Parses++; }
    public static void Build() { Builds++; }
}'
$patcher = [HarmonyLib.Harmony]::new("tests.offline.posecounts")
foreach ($name in 'TryParsePositionLine','BuildPosLine') {
    $method = $nodeType.GetMethod($name,$static)
    $prefix = [PoseCounts].GetMethod($(if ($name -like 'Try*') {'Parse'} else {'Build'}))
    $null = $patcher.Patch($method, [HarmonyLib.HarmonyMethod]::new($prefix))
}
$admit = $nodeType.GetMethod('AdmitTransportLine',$instance)
$apply = $nodeType.GetMethod('HandleFramedLine',$instance)
function Admit([string]$line) {
    $null = $admit.Invoke($node,@($inbox,$line,1L,0L,$id,$peer))
}
function Take-Frame {
    $take = @($false,$null)
    if (!$inbox.GetType().GetMethod('TryTake',$instance).Invoke($inbox,$take)) { throw 'missing item' }
    try {
        $call = @($take[1],$id,$peer,$null)
        if (!$apply.Invoke($node,$call)) { throw 'apply failed' }
        return $call[3]
    } finally { $null = $inbox.GetType().GetMethod('Applied',$instance).Invoke($inbox,$null) }
}
foreach ($hostSide in $true,$false) {
    $node = New-TestServer
    $peer = $null
    if ($hostSide) {
        $id = 2
        $peer = New-TestPeer 10 $id
        $clients = $nodeType.GetField('_steamClients',$instance).GetValue($node)
        $clients[$id] = $peer
        $inbox = $peer.GetType().GetField('Receive',$instance).GetValue($peer)
    } else {
        $id = 1
        $nodeType.GetField('_role',$instance).SetValue($node,[Enum]::Parse($assembly.GetType('NetRole'),'Client'))
        $inbox = $nodeType.GetProperty('ClientReceive',$instance).GetValue($node)
    }
    $nodeType.GetField('ID',$instance).SetValue($node,(3-$id))
    $nodeType.GetField('_clientBaselineReceived',$instance).SetValue($node,1)
    [PoseCounts]::Parses = [PoseCounts]::Builds = 0
    $wireId = if ($hostSide) {4} else {1}
    Admit "$wireId|2|3|-1|A|1|0|0|0"
    Admit "$wireId|8|9|1|A|2|0|0|0"
    Admit "$wireId|20|21|-1|A|1|0|0|0"
    $forward = Take-Frame
    $state = $nodeType.GetField('_remotes',$instance).GetValue($node)[$id]
    Check ($state.X -eq 8 -and $state.Y -eq 9 -and $state.Dir -eq 1 -and $state.LastPositionSequence -eq 2) "host=$hostSide latest body, direction and order"
    Check ([PoseCounts]::Parses -eq 3) "host=$hostSide parses=$([PoseCounts]::Parses) for 3 arrivals"
    Check (!$forward -and ![PoseCounts]::Builds) "host=$hostSide relay builds=$([PoseCounts]::Builds) with two seats"
    if ($hostSide) { $clients[3] = New-TestPeer 11 3 }
    Admit "$wireId|11|10|-1|B|3|1|0|0|0o"
    $forward = Take-Frame
    Check (($hostSide -and $forward -ceq "2|11|10|-1|B|3|1|0|0|0o" + [char]10) -or (!$hostSide -and !$forward)) "host=$hostSide third seat relay, generation, clock and level"
    $long = 'z' * 270
    Admit "$wireId|12|14|-1|$long|4|2|0|0"
    $forward = Take-Frame
    Check ($state.LevelId -ceq $long.Substring(0,128) -and $state.X -eq 12 -and $state.LastPositionSequence -eq 4) "host=$hostSide FIFO retains unkeyed level"
    Admit "$wireId|18|10|1|B|5|3|0|0"
    $nodeType.GetField('_pairedPositionGeneration',$instance).SetValue($node,1L)
    $forward = Take-Frame
    Check (!$forward -and $state.X -eq 12) "host=$hostSide generation changed between framing and apply"
    $one = $two = $null
    $empty = !$node.TryConsumeRemoteWeaponSnapshots([ref]$one) -and !$node.TryConsumeRemoteWeaponSnapshots([ref]$two)
    Check ($empty -and [object]::ReferenceEquals($one,$two) -and !$one.Count) "host=$hostSide empty poll returns sentinel"
    $state.HasDisplayPosition = $false
    $first = $second = $null
    $noPose = !$node.TryConsumeRemoteSnapshot([ref]$first) -and !$node.TryConsumeRemoteSnapshot([ref]$second)
    Check ($noPose -and [object]::ReferenceEquals($first,$second) -and !$first.Count) "host=$hostSide empty display returns sentinel"
    $state.HasDisplayPosition = $true
    Check ($node.TryConsumeRemoteSnapshot([ref]$second) -and $second.Count -eq 1 -and !$first.Count) "host=$hostSide restored display returns independent list"
    [NetNode]::ReleaseConsumedList[NetNode+RemoteSnapshot]($second)
    $state.HasWeaponUpdate = $true
    $state.WeaponSlot = 1
    $state.WeaponKind = 'fixture'
    $batch = $null
    Check ($node.TryConsumeRemoteWeaponSnapshots([ref]$batch) -and $batch.Count -eq 1 -and $batch[0].Slot -eq 1 -and !$one.Count) "host=$hostSide nonempty batch is independent"
    [NetNode]::ReleaseConsumedList[NetNode+RemoteWeaponSnapshot]($batch)
    Check (!$node.TryConsumeRemoteWeaponSnapshots([ref]$batch)) "host=$hostSide edge consumed once"
}
if ($failures) { throw "$failures failed checks" }
