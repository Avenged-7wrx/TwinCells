[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Reference,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][ValidateSet('Pair','Manual','NonPair')][string]$LobbyType,
    [Parameter(Mandatory)][ValidateSet('New','Continue')][string]$Action,
    [switch]$FixedIdentities,
    [ValidateSet(105,106,110,111,112,113)][int]$CandidateProtocol=105
)

# One capture is one host/client connection: "H> " host to client, "C> " client to host.
# Seat 1 is the host. Its Ready is local, so the wire shows it only when it changes:
# it counts as on until READY|1|0 and again after READY|1|1. "C> READY" names the captured
# client's own seat. In manual slots the host forwards every other seat's Ready as "H> READY|n|x";
# a PAIR lobby has exactly one client seat. A new offer revision needs a fresh receipt and Ready
# from every client seat. Unprefixed host logs carry the first client seat as the captured one.
#
# PAIR: COPTS, COPTACK and Ready, then PAIR_PLAY and its exact echo. The title action then restates
# the agreed PLAY as an unrevisioned LAUNCHMODE (action, Normal, PLAY world) before RUNCOMMIT.
# Manual slots: each offer revision is a LAUNCHMODE|...|rev=n followed by COPTS|n. Earlier revisions
# may propose the other action. The accepted revision must name the action with Normal mode. At the
# title action the host resends that LAUNCHMODE, and New marks its freshly generated world prepared.
# NonPair: as manual slots, but a lobby without any LAUNCHMODE is also valid.

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$resume = $Action -eq 'Continue'
# PendingLaunchAction: LoadSave = 1, NewGame = 2.
$actionCode = if ($resume) { '1' } else { '2' }

function Set-OrdinalId($map, [string]$id, [string]$format) {
    if (!$map.ContainsKey($id)) {
        $map.Add($id, ($map.Count + 1).ToString($format, [Globalization.CultureInfo]::InvariantCulture))
    }
    return $map[$id]
}

function Read-Wire([string]$path, [int]$protocol, [string]$buildId) {
    $connections = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $worlds = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $records = [Collections.Generic.List[string]]::new()
    # Ready of every seat for the current offer revision; the host seat is on until withdrawn.
    $seats = [Collections.Generic.SortedDictionary[int,bool]]::new()
    $seats[1] = $true
    $forwarded = [Collections.Generic.HashSet[int]]::new()
    $clientSeat = 0
    $hello = $welcome = $played = $executed = $accepted = $false
    $revision = $receipt = $difficulty = 0
    $mode = $offer = $play = $playWorld = $identity = $null

    # Every seat Ready for the current revision, the captured client's receipt for it, and in manual
    # slots the accepted action. Read-only, so it runs in its own scope.
    function Assert-Agreement([string]$where) {
        foreach ($seat in $seats.Keys) {
            if (!$seats[$seat]) { throw "$where seat $seat is not Ready for revision $revision" }
        }
        if (!$clientSeat -or !$receipt -or $receipt -ne $revision) { throw "$where missing launch agreement" }
        if ($LobbyType -eq 'Manual' -and !$mode) { throw "$where manual slots launched without a lobby action" }
        if ($mode -and ($mode.Revision -ne $revision -or $mode.Action -cne $actionCode -or $mode.Custom -or $mode.Stream)) {
            throw "$where accepted revision $revision proposed action $($mode.Action) custom=$($mode.Custom) stream=$($mode.Stream), not Normal $Action"
        }
    }

    foreach ($line in [IO.File]::ReadAllLines((Resolve-Path -LiteralPath $path).Path, $utf8)) {
        if ($line.Length -eq 0) { continue }
        $prefix = if ($line -cmatch '^([HC]> )') { $Matches[1] } else { '' }
        $payload = $line.Substring($prefix.Length)
        $f = $payload.Split('|')
        $tag = $f[0]
        $where = "$path record $($records.Count + 1) ($tag)"
        $sender = switch -CaseSensitive ($tag) {
            { $_ -cin 'HELLO','COPTACK','PAIR_PLAY_ACK','RUNACK','RUNQUEUED' } { 'C> ' }
            { $_ -cin 'WELCOME','COPTS','LAUNCHMODE','PAIR_PLAY','RUNCOMMIT','RUNEXEC' } { 'H> ' }
        }
        if ($sender -and $prefix -in 'C> ','H> ' -and $prefix -cne $sender) { throw "$where wrong sender" }

        switch -CaseSensitive ($tag) {
            { $_ -cin 'HELLO','WELCOME' } {
                if ($f.Length -ne 3 -or $f[1] -cne [string]$protocol -or $f[2] -cne $buildId -or $receipt) {
                    throw "$where expected protocol $protocol and build $buildId in the handshake"
                }
                if ($tag -ceq 'HELLO') { $hello = $true } else { $welcome = $true }
                $f[1] = '105'
                $f[2] = 'TwinCells-0.3.0-alpha.5'
            }
            'LAUNCHMODE' {
                if ($identity) { throw "$where action record after the launch commit" }
                if ($LobbyType -eq 'Pair') {
                    if (!$played -or $payload -cnotmatch '^LAUNCHMODE\|([12])\|0\|0\|[01]\|([0-9a-f]{32})\|[01]$' -or
                        $Matches[1] -cne $actionCode -or $Matches[2] -cne $playWorld) {
                        throw "$where invalid PAIR title action"
                    }
                    if (!$FixedIdentities -and !$resume) { $f[5] = Set-OrdinalId $worlds $f[5] 'x32' }
                } else {
                    if ($payload -cnotmatch '^LAUNCHMODE\|([12])\|([01])\|([01])\|([01])\|([^|]*)\|[01]\|rev=([1-9][0-9]*)$') {
                        throw "$where invalid manual-slot action"
                    }
                    $next = [pscustomobject]@{
                        Revision = [int]$Matches[6]; Action = $Matches[1]; Custom = $Matches[2] -ceq '1'
                        Stream = $Matches[3] -ceq '1'; Prepared = $Matches[4] -ceq '1'; World = $Matches[5]
                    }
                    if ($next.Revision -lt $revision -or ($mode -and $next.Revision -lt $mode.Revision)) {
                        throw "$where stale manual-slot action"
                    }
                    if ($mode -and $next.Revision -eq $mode.Revision -and
                        ($next.Action -cne $mode.Action -or $next.Custom -ne $mode.Custom -or $next.Stream -ne $mode.Stream -or
                         ($mode.Prepared -and ($next.World -cne $mode.World -or !$next.Prepared)))) {
                        throw "$where action changed within revision $($next.Revision)"
                    }
                    if ($next.Prepared) {
                        # Only New generates a world: Guid "N" form, distinct on every build.
                        if ($next.Action -cne '2' -or $next.World -cnotmatch '^[0-9a-f]{32}$') { throw "$where invalid prepared New world" }
                        if (!$FixedIdentities) { $f[5] = Set-OrdinalId $worlds $next.World 'x32' }
                    }
                    if ($next.Revision -ne $revision) {
                        $receipt = 0
                        foreach ($seat in @($seats.Keys)) { if ($seat -ne 1) { $seats[$seat] = $false } }
                    }
                    $mode = $next
                }
            }
            'COPTS' {
                if ($play -or $identity -or $payload -cnotmatch '^COPTS\|([1-9][0-9]*)\|0\|([1-3])\|0\|([0-3])$') {
                    throw "$where expected an Ordinary offer before launch"
                }
                $nextRevision = [int]$Matches[1]
                $effective = if ($resume) { [int]$Matches[3] } else { [int]$Matches[2] }
                if ($nextRevision -lt $revision -or ($nextRevision -eq $revision -and $payload -cne $offer)) {
                    throw "$where stale or changed offer"
                }
                if ($nextRevision -ne $revision) {
                    $receipt = 0
                    foreach ($seat in @($seats.Keys)) { if ($seat -ne 1) { $seats[$seat] = $false } }
                }
                $offer = $payload
                $revision = $nextRevision
                $difficulty = $effective
            }
            'COPTACK' {
                if (!$hello -or !$welcome -or !$difficulty -or $play -or $identity -or $payload -cne "COPTACK|$revision" -or
                    (($LobbyType -eq 'Manual' -or $mode) -and (!$mode -or $mode.Revision -ne $revision))) {
                    throw "$where receipt without current offer and handshake"
                }
                $receipt = $revision
            }
            'READY' {
                if ($payload -cnotmatch '^READY\|([1-9][0-9]*)\|([01])$') { throw "$where invalid Ready record" }
                $actor = [int]$Matches[1]
                $on = $Matches[2] -ceq '1'
                if ($actor -gt 4 -or ($LobbyType -eq 'Pair' -and $actor -gt 2)) { throw "$where invalid Ready seat" }
                if ($play -or $identity) { throw "$where Ready outside current offer" }
                if ($actor -eq 1) {
                    if ($prefix -ceq 'C> ') { throw "$where invalid Ready seat" }
                } elseif ($prefix -ceq 'C> ' -or ($prefix -ceq '' -and (!$clientSeat -or $actor -eq $clientSeat))) {
                    if (($clientSeat -and $actor -ne $clientSeat) -or $forwarded.Contains($actor)) {
                        throw "$where Ready for seat $actor on the connection of seat $(if ($clientSeat) { $clientSeat } else { 'another seat' })"
                    }
                    if ($on -and (!$receipt -or $receipt -ne $revision)) { throw "$where Ready outside current offer" }
                    $clientSeat = $actor
                    if (!$on) { $receipt = 0 }
                } else {
                    # The host forwards another seat. It never echoes the captured client's own record.
                    if ($LobbyType -eq 'Pair' -or $actor -eq $clientSeat) { throw "$where invalid Ready seat" }
                    $null = $forwarded.Add($actor)
                }
                $seats[$actor] = $on
            }
            { $_ -cin 'PAIR_HEAD','PAIR_ACK','PAIR_SAFE','PAIR_PLAY','PAIR_PLAY_ACK' } {
                if ($LobbyType -ne 'Pair' -or $f.Length -lt 4 -or $f[1] -cnotmatch '^[0-9a-f]{64}$' -or
                    $f[2] -cnotmatch '^[0-9a-f]{64}$' -or $f[3] -cnotmatch '^(?:-|[0-9a-f]{64})$') { throw "$where invalid PAIR envelope" }
                if ($tag -cin 'PAIR_PLAY','PAIR_PLAY_ACK') {
                    if ($identity -or $f.Length -ne 7 -or $f[4] -cnotmatch '^[0-9a-f]{32}$' -or
                        $f[5] -cne [string][int]$resume -or $f[6] -cne [string]$revision -or ($resume -and $f[3] -ceq '-')) {
                        throw "$where PLAY differs from the accepted offer/action"
                    }
                    Assert-Agreement $where
                    $agreement = $payload.Substring($tag.Length)
                    if ($tag -ceq 'PAIR_PLAY') {
                        if ($play -and $play -cne $agreement) { throw "$where different PLAY within launch" }
                        $play = $agreement
                        $playWorld = $f[4]
                    } else {
                        if ($agreement -cne $play) { throw "$where ACK does not echo PLAY" }
                        $played = $true
                    }
                    if (!$FixedIdentities -and !$resume) { $f[4] = Set-OrdinalId $worlds $f[4] 'x32' }
                }
                if (!$FixedIdentities) { $f[1] = Set-OrdinalId $connections $f[1] 'x64' }
            }
            { $_ -cin 'RUNCOMMIT','RUNEXEC','RUNACK','RUNQUEUED','RUNREADY' } {
                if (($LobbyType -eq 'Pair' -and !$played) -or $f.Length -ne 2) { throw "$where missing launch agreement" }
                Assert-Agreement $where
                $bytes = [Convert]::FromBase64String($f[1])
                if (![StringComparer]::Ordinal.Equals($f[1], [Convert]::ToBase64String($bytes))) { throw "$where noncanonical RUN payload" }
                $json = $utf8.GetString($bytes)
                $record = ConvertFrom-Json -AsHashtable -InputObject $json
                $session = [regex]::Match($json, '"SessionId":"([0-9a-fA-F-]{36})"')
                $guid = [Guid]::Empty
                if (!$session.Success -or ![Guid]::TryParseExact($session.Groups[1].Value, 'D', [ref]$guid) -or $guid -eq [Guid]::Empty -or
                    $record.SessionId -cne $session.Groups[1].Value -or $record.RunId -isnot [long] -or $record.RunId -lt 1 -or
                    $record.Sequence -isnot [long] -or $record.Sequence -lt 1) { throw "$where invalid launch identity" }
                $id = "$($record.SessionId)/$($record.RunId)/$($record.Sequence)"
                if ($tag -ceq 'RUNCOMMIT') {
                    $kind = if ($resume) { 'dc.LaunchMode+LoadSave' } else { 'dc.LaunchMode+NewGame' }
                    if ($record.ProtocolVersion -ne $protocol -or $json -cnotmatch ('"ProtocolVersion":' + $protocol + '(?=[,}])') -or
                        $record.LaunchKind -cne $kind -or $record.CoopDifficulty -isnot [long] -or $record.CoopDifficulty -ne $difficulty -or
                        $record.CoopMode -isnot [long] -or $record.CoopMode -ne 0) { throw "$where protocol or accepted Ordinary profile differs" }
                    if ($identity -and $id -cne $identity) { throw "$where multiple launch identities" }
                    $identity = $id
                    $json = $json -creplace ('"ProtocolVersion":' + $protocol + '(?=[,}])'), '"ProtocolVersion":105'
                } elseif ($id -cne $identity) { throw "$where does not refer to a preceding RUNCOMMIT" }
                if ($tag -ceq 'RUNEXEC') { $executed = $true }
                if ($tag -ceq 'RUNACK') {
                    if ($record.Accepted -isnot [bool] -or !$record.Accepted) { throw "$where launch refused" }
                    $accepted = $true
                } elseif ($tag -ceq 'RUNQUEUED') {
                    if (!$executed -or $record.Queued -isnot [bool] -or !$record.Queued) { throw "$where launch not queued" }
                } elseif ($tag -ceq 'RUNREADY' -and (!$executed -or [string]::IsNullOrWhiteSpace($record.LevelId))) {
                    throw "$where invalid level readiness"
                }
                if (!$FixedIdentities) {
                    $group = $session.Groups[1]
                    $json = $json.Remove($group.Index, $group.Length).Insert($group.Index, '00000000-0000-0000-0000-000000000001')
                }
                $f[1] = [Convert]::ToBase64String($utf8.GetBytes($json))
            }
            default { throw "$where unexpected record in a successful $LobbyType launch" }
        }
        $records.Add($prefix + ($f -join '|'))
    }
    if (!$executed -or !$accepted) { throw "$path missing RUNEXEC or accepted RUNACK for $Action" }
    return ,$records.ToArray()
}

$left = Read-Wire $Reference 103 'TwinCells-0.3.0-alpha.3'
$candidateBuild = switch ($CandidateProtocol) {
    113 { 'TwinCells-0.5.3-beta.1' }
    112 { 'TwinCells-0.5.2-beta.1' }
    111 { 'TwinCells-0.5.1-beta.1' }
    110 { 'TwinCells-0.5.0-beta.1' }
    106 { 'TwinCells-0.3.0-alpha.6' }
    105 { 'TwinCells-0.3.0-alpha.5' }
}
$right = Read-Wire $Candidate $CandidateProtocol $candidateBuild
if ($left.Count -ne $right.Count) { throw "Record count differs ($($left.Count) vs $($right.Count))" }
for ($i = 0; $i -lt $left.Count; $i++) {
    if (![StringComparer]::Ordinal.Equals($left[$i], $right[$i])) { throw "Normalized bytes differ at record $($i + 1) ($($left[$i].Split('|')[0]))" }
}
$bytes = $utf8.GetByteCount(($left -join [char]10) + [char]10)
"VERIFIED protocols=103/$CandidateProtocol lobby=$LobbyType action=$Action accepted=True executed=True records=$($left.Count) bytes=$bytes fixedIdentities=$($FixedIdentities.IsPresent)"
