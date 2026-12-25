[CmdletBinding()]
param(
    [string]$Comparator = (Join-Path $PSScriptRoot 'Compare-Sl3OrdinaryWire.ps1'),
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "tc-sl3-wire-$PID"),
    [string]$CaptureDir = (Join-Path $PSScriptRoot 'fixtures/sl3-wire'),
    [string]$Capture106Dir,
    [string]$Capture110Dir,
    [string]$Capture111Dir,
    [string]$Capture112Dir,
    [string]$Capture113Dir
)

$ErrorActionPreference = 'Stop'
$null = New-Item -ItemType Directory -Force -Path $WorkDir
$reference = Join-Path $WorkDir 'reference.wire'
$candidate = Join-Path $WorkDir 'candidate.wire'
$typedGate = (Get-Command $Comparator).Parameters.ContainsKey('LobbyType')
$passed = $failed = 0

function Encode-Run([string]$tag, $fields) {
    $json = ConvertTo-Json -InputObject $fields -Compress
    "$tag|" + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
}

# Cases that put a lobby action record on a NonPair wire, which otherwise has none.
$modeCases = 'optional-launchmode','other-action-first','launch-resend','prepared-new','prepared-world-changed',
    'prepared-continue','action-changed-after-ready','custom-accepted'

function New-Fixture([int]$protocol, [string]$lobby, [string]$action, [string]$case) {
    $resume = $action -eq 'Continue'
    $actionCode = if ($resume) { 1 } else { 2 }
    $otherCode = 3 - $actionCode
    $build = switch ($protocol) {
        113 { 'TwinCells-0.5.3-beta.1' }
        112 { 'TwinCells-0.5.2-beta.1' }
        111 { 'TwinCells-0.5.1-beta.1' }
        110 { 'TwinCells-0.5.0-beta.1' }
        default { "TwinCells-0.3.0-alpha.$($protocol - 100)" }
    }
    if ($case -eq 'wrong-build') { $build = 'TwinCells-0.3.0-alpha.4' }
    $id = if ($protocol -eq 103 -or $case -eq 'fixed') { '3e032ba9-f3f8-41dd-b0ab-073114c9ffa0' } else { '12ef658c-e24b-4840-9c2b-18c55de4f02c' }
    # Each build generates its own world for a prepared manual New.
    $prepared = if ($protocol -eq 103) { '1f' * 16 } else { '2e' * 16 }
    $run = [ordered]@{ SessionId=$id; RunId=1; Sequence=2 }
    $desc = $run + [ordered]@{
        ProtocolVersion=$protocol; RunSeed=42; LaunchKind=$(if ($resume) { 'dc.LaunchMode+LoadSave' } else { 'dc.LaunchMode+NewGame' })
        InitialLevelId='PrisonStart'; InitialLevelSeed=$null; Difficulty=0; BossCells=0; BossRush=$false; DlcFlags=0
        SaveSlot=0; BossRushSeed=0; LevelGenSeed=0; BossRushTier=0; Route=''; BossSequence=''; Modifiers=0; TargetArena=''
        CoopDifficulty=$(if ($resume) { 3 } else { 1 }); CoopMode=0; EffectiveTargetArena='PrisonStart'
    }
    switch ($case) {
        'wrong-commit-protocol' { $desc.ProtocolVersion = 105 }
        'wrong-difficulty' { $desc.CoopDifficulty = 2 }
        'wrong-action' { $desc.LaunchKind = if ($resume) { 'dc.LaunchMode+NewGame' } else { 'dc.LaunchMode+LoadSave' } }
        'wrong-mode' { $desc.CoopMode = 1 }
        'changed-seed' { if ($protocol -eq 105) { $desc.RunSeed++ } }
    }
    $commit = 'H> ' + (Encode-Run RUNCOMMIT $desc)
    if ($case -eq 'base64-whitespace' -and $protocol -eq 105) { $commit = $commit.Insert(16, ' ') }
    if ($case -eq 'single-105') { return $commit }
    if ($case -ne 'no-hello') { "C> HELLO|$protocol|$build" }
    if ($case -ne 'early-offer' -and $case -ne 'no-welcome') { "H> WELCOME|$protocol|$build" }
    if ($case -eq 'other-seat-stale') { 'H> READY|3|1' }
    if (($lobby -eq 'Manual' -or $case -in $modeCases) -and $case -ne 'no-launchmode') {
        if ($case -eq 'other-action-first') {
            "H> LAUNCHMODE|$otherCode|0|0|0|fixture-slot-0|1|rev=2"
            'H> COPTS|2|0|2|0|3'
        }
        $code = if ($case -eq 'wrong-manual-action') { $otherCode } else { $actionCode }
        $custom = if ($case -eq 'custom-accepted') { 1 } else { 0 }
        $rev = if ($case -eq 'wrong-manual-revision') { 2 } else { 3 }
        "H> LAUNCHMODE|$code|$custom|0|0|fixture-slot-0|1|rev=$rev"
    }
    if ($case -ne 'no-offer') { 'H> COPTS|3|0|1|0|3' }
    if ($case -eq 'early-offer') { "H> WELCOME|$protocol|$build" }
    if ($case -in 'host-unready','host-reready') { 'H> READY|1|0' }
    if ($case -eq 'host-reready') { 'H> READY|1|1' }
    if ($case -eq 'second-client-seat') { 'C> READY|3|0' }
    if ($case -ne 'no-receipt') { if ($case -eq 'stale-receipt') { 'C> COPTACK|2' } else { 'C> COPTACK|3' } }
    if ($case -ne 'no-ready') { 'C> READY|2|1' }
    if ($case -in 'second-seat','other-seat-cannot-rearm','fresh-seat-receipt') {
        '3 COPTACK|3'
        'C> READY|3|1'
        if ($case -ne 'second-seat') {
            'C> READY|3|0'
            '2 COPTACK|3'
            if ($case -eq 'fresh-seat-receipt') { '3 COPTACK|3' }
            'C> READY|3|1'
        }
    }
    if ($case -eq 'host-withdrew') { 'H> READY|1|0' }
    if ($case -eq 'withdrawn') { 'C> READY|2|0' }
    if ($case -eq 'forwarded-seat') { 'H> READY|3|1' }
    if ($case -eq 'other-seat-ready') { 'H> READY|3|1' }
    if ($case -eq 'other-seat-unready') { 'H> READY|3|0' }
    if ($case -eq 'superseded-manual') { "H> LAUNCHMODE|$actionCode|0|0|0|fixture-slot-0|1|rev=4" }
    # The title action restates or prepares the accepted revision.
    if ($case -eq 'launch-resend') { "H> LAUNCHMODE|$actionCode|0|0|0|fixture-slot-0|1|rev=3" }
    if ($case -in 'prepared-new','prepared-world-changed','prepared-continue') { "H> LAUNCHMODE|$actionCode|0|0|1|$prepared|1|rev=3" }
    if ($case -eq 'prepared-world-changed') { "H> LAUNCHMODE|$actionCode|0|0|1|$('3d' * 16)|1|rev=3" }
    if ($case -eq 'action-changed-after-ready') { "H> LAUNCHMODE|$otherCode|0|0|0|fixture-slot-0|1|rev=3" }
    if ($lobby -eq 'Pair') {
        $conn = if ($protocol -eq 103 -or $case -eq 'fixed') { 'a' * 64 } else { 'b' * 64 }
        $world = if ($resume -or $protocol -eq 103 -or $case -eq 'fixed') { 'c' * 32 } else { 'd' * 32 }
        $agreement = "$conn|$('e' * 64)|$('f' * 64)|$world|$([int]$resume)|3"
        $title = switch ($case) {
            'title-launchmode-wrong-action' { "H> LAUNCHMODE|$otherCode|0|0|0|$world|1" }
            'title-launchmode-wrong-world' { "H> LAUNCHMODE|$actionCode|0|0|0|$('9' * 32)|1" }
            'title-launchmode-revisioned' { "H> LAUNCHMODE|$actionCode|0|0|0|$world|1|rev=3" }
            default { "H> LAUNCHMODE|$actionCode|0|0|0|$world|1" }
        }
        if ($case -ne 'no-play') { "H> PAIR_PLAY|$agreement" }
        if ($case -eq 'title-launchmode-early') { $title }
        if ($case -eq 'wrong-echo') { $agreement = $agreement.Replace($world, ('0' * 32)) }
        if ($case -ne 'no-play-ack') { "C> PAIR_PLAY_ACK|$agreement" }
        if ($case -like 'title-launchmode*' -and $case -notin 'title-launchmode-early','title-launchmode-after-commit') { $title }
    }
    if ($case -ne 'no-commit') { $commit }
    if ($case -eq 'title-launchmode-after-commit') { $title }
    $ack = 'C> ' + (Encode-Run RUNACK ($run + @{Accepted=($case -ne 'negative-ack'); Error=''}))
    if ($case -eq 'ack-first') { $ack }
    $exec = [ordered]@{} + $run
    if ($case -eq 'wrong-sequence') { $exec.Sequence++ }
    if ($case -ne 'no-exec') {
        $direction = if ($case -eq 'wrong-sender') { 'C> ' } else { 'H> ' }
        $direction + (Encode-Run RUNEXEC $exec)
    }
    if ($case -notin 'no-ack','ack-first') { $ack }
    if ($case -eq 'queued-and-ready') {
        'C> ' + (Encode-Run RUNQUEUED ($run + [ordered]@{Queued=$true; Error=''}))
        'H> ' + (Encode-Run RUNREADY ($run + @{LevelId='PrisonStart'}))
    }
}

# The SL4 receipt fixtures record both clients. Project each view onto one physical connection:
# only its own COPTACK travels there, and the host forwards the other seat's Ready.
function Get-SeatWire([string[]]$records, [int]$seat) {
    foreach ($line in $records) {
        if ($line -cmatch '^([23]) (COPTACK\|.+)$') {
            if ([int]$Matches[1] -eq $seat) { 'C> ' + $Matches[2] }
        } elseif ($line -clike 'C> COPTACK|*') {
            if ($seat -eq 2) { $line }
        } elseif ($line -cmatch '^C> (READY\|([23])\|[01])$' -and [int]$Matches[2] -ne $seat) {
            'H> ' + $Matches[1]
        } else {
            $line
        }
    }
}

function Test-Comparison([string]$name, [string]$left, [string]$right, [string]$lobby, [string]$action, [bool]$expected, [bool]$fixed = $false, [int]$protocol = 105) {
    $options = @{Reference=$left; Candidate=$right; FixedIdentities=$fixed}
    if ($typedGate) { $options.LobbyType=$lobby; $options.Action=$action }
    if ($protocol -ne 105) { $options.CandidateProtocol=$protocol }
    $accepted = $true
    $reason = ''
    try { $null = & $Comparator @options } catch { $accepted = $false; $reason = $_.Exception.Message }
    if ($accepted -ne $expected) {
        $script:failed++
        Write-Output "FAIL $name expected=$expected accepted=$accepted $reason"
    } else {
        $script:passed++
        Write-Output "PASS $name accepted=$accepted$(if (!$accepted) { " reason=$reason" })"
    }
}

foreach ($lobby in 'Pair','Manual','NonPair') {
    foreach ($action in 'New','Continue') {
        $positive = 'complete','ack-first','early-offer','fixed','queued-and-ready','host-reready'
        $negative = @('single-105','both-105','wrong-build','wrong-commit-protocol','base64-whitespace','no-hello','no-welcome','no-offer','no-receipt',
            'no-ready','no-commit','no-exec','no-ack','negative-ack','stale-receipt','withdrawn','wrong-sender','wrong-sequence',
            'wrong-difficulty','wrong-action','wrong-mode','changed-seed','unequal-fixed-ids','host-unready','host-withdrew')
        if ($lobby -eq 'Pair') {
            $positive += 'title-launchmode'
            $negative += 'no-play','no-play-ack','wrong-echo','forwarded-seat','title-launchmode-early','title-launchmode-wrong-action',
                'title-launchmode-wrong-world','title-launchmode-revisioned','title-launchmode-after-commit'
        } else {
            $positive += 'other-action-first','launch-resend','other-seat-ready'
            $negative += 'other-seat-unready','other-seat-stale','second-client-seat','action-changed-after-ready','custom-accepted'
            if ($action -eq 'New') { $positive += 'prepared-new'; $negative += 'prepared-world-changed' }
            else { $negative += 'prepared-continue' }
        }
        if ($lobby -eq 'Manual') {
            $positive += 'second-seat','fresh-seat-receipt'
            $negative += 'no-launchmode','wrong-manual-revision','wrong-manual-action','superseded-manual','other-seat-cannot-rearm'
        }
        if ($lobby -eq 'NonPair') { $positive += 'optional-launchmode' }
        foreach ($case in $positive + $negative) {
            $leftProtocol = if ($case -in 'both-105','single-105') { 105 } else { 103 }
            $left = [string[]]@(New-Fixture $leftProtocol $lobby $action $case)
            $right = [string[]]@(New-Fixture 105 $lobby $action $case)
            if ($case -in 'second-seat','other-seat-cannot-rearm','fresh-seat-receipt') {
                [IO.File]::WriteAllLines($reference, [string[]]@(Get-SeatWire $left 2))
                [IO.File]::WriteAllLines($candidate, [string[]]@(Get-SeatWire $right 2))
                Test-Comparison "$lobby $action $case seat-2-view" $reference $candidate $lobby $action $true
                $left = [string[]]@(Get-SeatWire $left 3)
                $right = [string[]]@(Get-SeatWire $right 3)
            }
            [IO.File]::WriteAllLines($reference, $left)
            [IO.File]::WriteAllLines($candidate, $right)
            Test-Comparison "$lobby $action $case" $reference $candidate $lobby $action ($case -in $positive) ($case -in 'fixed','unequal-fixed-ids')
        }
    }
}

foreach ($test in @(@{Lobby='Pair'; Case='title-launchmode'}, @{Lobby='Manual'; Case='prepared-new'})) {
    [IO.File]::WriteAllLines($reference, [string[]]@(New-Fixture 103 $test.Lobby New $test.Case))
    [IO.File]::WriteAllLines($candidate, [string[]]@(New-Fixture 106 $test.Lobby New $test.Case))
    Test-Comparison "$($test.Lobby) New protocol-110-refuses-106" $reference $candidate $test.Lobby New $false $false 110
    Test-Comparison "$($test.Lobby) New protocol-106" $reference $candidate $test.Lobby New $true $false 106
    [IO.File]::WriteAllLines($candidate, [string[]]@(New-Fixture 105 $test.Lobby New $test.Case))
    Test-Comparison "$($test.Lobby) New protocol-106-refuses-105" $reference $candidate $test.Lobby New $false $false 106
    [IO.File]::WriteAllLines($candidate, [string[]]@(New-Fixture 110 $test.Lobby New $test.Case))
    Test-Comparison "$($test.Lobby) New protocol-110" $reference $candidate $test.Lobby New $true $false 110
    Test-Comparison "$($test.Lobby) New protocol-111-refuses-110" $reference $candidate $test.Lobby New $false $false 111
    [IO.File]::WriteAllLines($candidate, [string[]]@(New-Fixture 111 $test.Lobby New $test.Case))
    Test-Comparison "$($test.Lobby) New protocol-111" $reference $candidate $test.Lobby New $true $false 111
    Test-Comparison "$($test.Lobby) New protocol-112-refuses-111" $reference $candidate $test.Lobby New $false $false 112
    [IO.File]::WriteAllLines($candidate, [string[]]@(New-Fixture 112 $test.Lobby New $test.Case))
    Test-Comparison "$($test.Lobby) New protocol-112" $reference $candidate $test.Lobby New $true $false 112
    Test-Comparison "$($test.Lobby) New protocol-113-refuses-112" $reference $candidate $test.Lobby New $false $false 113
    [IO.File]::WriteAllLines($candidate, [string[]]@(New-Fixture 113 $test.Lobby New $test.Case))
    Test-Comparison "$($test.Lobby) New protocol-113" $reference $candidate $test.Lobby New $true $false 113
}
$fixtureCount = $passed + $failed
Write-Output "wire fixtures passed=$passed failed=$failed total=$fixtureCount"

# Captures of the managed title actions on the 103 control and the 105 candidate (closure review of
# SL3 fix 2), and the archived complete Ordinary runs. The derived files change only the named records.
function Write-Derived([string]$name, [string]$source, [scriptblock]$edit) {
    $path = Join-Path $WorkDir $name
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($line in [IO.File]::ReadAllLines((Join-Path $CaptureDir $source))) { & $edit $line $lines }
    [IO.File]::WriteAllLines($path, [string[]]$lines, [Text.UTF8Encoding]::new($false))
    return $path
}

$capturePassed = $passed
$captureFailed = $failed
foreach ($transport in 'TCP','Steam') {
    foreach ($action in 'New','Continue') {
        $pair = @(foreach ($p in 103, 105) { Join-Path $CaptureDir "entry-$p-Pair-$transport-$action.wire" })
        $manual = @(foreach ($p in 103, 105) { Join-Path $CaptureDir "entry-$p-Manual-$transport-$action.wire" })
        # PAIR: post-ACK title LAUNCHMODE. Manual: initial other-action offer, title resend or prepared New world.
        Test-Comparison "capture title Pair $transport $action" $pair[0] $pair[1] Pair $action $true
        foreach ($lobby in 'Manual','NonPair') {
            Test-Comparison "capture title $lobby $transport $action" $manual[0] $manual[1] $lobby $action $true
        }
        # Without the title action records: optional in PAIR and NonPair, required in manual slots.
        foreach ($source in 'Pair','Manual') {
            $files = @(foreach ($p in 103, 105) {
                Write-Derived "omit-$p-$source.wire" "entry-$p-$source-$transport-$action.wire" {
                    param($line, $lines) if ($line -cnotlike 'H> LAUNCHMODE|*') { $lines.Add($line) } }
            })
            $lobbies = if ($source -eq 'Pair') { @('Pair') } else { 'Manual','NonPair' }
            foreach ($lobby in $lobbies) {
                Test-Comparison "capture title-without-action $lobby $transport $action" $files[0] $files[1] $lobby $action ($lobby -ne 'Manual')
            }
        }
        # Archived complete runs (SL3 fix 2 acceptance) stay accepted.
        $normal = if ($action -eq 'New') { 'Normal' } else { 'Continue' }
        Test-Comparison "capture archived Pair $transport $action" (Join-Path $CaptureDir "ordinary-103-$transport-$normal.wire") (Join-Path $CaptureDir "ordinary-105-$transport-$normal.wire") Pair $action $true
        Test-Comparison "capture archived Manual $transport $action" (Join-Path $CaptureDir "ordinary-103-manual-$transport-$normal.wire") (Join-Path $CaptureDir "ordinary-105-manual-$transport-$normal.wire") Manual $action $true
    }
    # Seat checks of the review: the host (PAIR) or a third seat (manual slots) withdrew before the
    # receipt; the stock lobby reported AllPlayersReady=False. The forwarded form is how seat 2's
    # connection carries a third seat; a forwarded Ready restores the launch.
    $seatCases = @(
        @{ Name='host-withdrew'; Source=''; Record='H> READY|1|0'; After=$false; Lobbies=@('Pair'); Expected=$false },
        @{ Name='third-seat-withdrew'; Source='-manual'; Record='C> READY|3|0'; After=$false; Lobbies=@('Manual','NonPair'); Expected=$false },
        @{ Name='third-seat-forwarded-unready'; Source='-manual'; Record='H> READY|3|0'; After=$false; Lobbies=@('Manual','NonPair'); Expected=$false },
        @{ Name='third-seat-forwarded-unready-late'; Source='-manual'; Record='H> READY|3|0'; After=$true; Lobbies=@('Manual','NonPair'); Expected=$false },
        @{ Name='third-seat-forwarded-ready'; Source='-manual'; Record='H> READY|3|1'; After=$true; Lobbies=@('Manual','NonPair'); Expected=$true }
    )
    foreach ($seatCase in $seatCases) {
        $files = @(foreach ($p in 103, 105) {
            $record = $seatCase.Record
            $after = $seatCase.After
            Write-Derived "seat-$p.wire" "ordinary-$p$($seatCase.Source)-$transport-Normal.wire" {
                param($line, $lines)
                if (!$after -and $line -clike 'C> COPTACK|*') { $lines.Add($record) }
                $lines.Add($line)
                if ($after -and $line -clike 'C> READY|*') { $lines.Add($record) }
            }.GetNewClosure()
        })
        foreach ($lobby in $seatCase.Lobbies) {
            Test-Comparison "capture seat $($seatCase.Name) $lobby $transport New" $files[0] $files[1] $lobby New $seatCase.Expected
        }
    }
}
$captureCount = $passed + $failed - $capturePassed - $captureFailed
Write-Output "capture fixtures passed=$($passed - $capturePassed) failed=$($failed - $captureFailed) total=$captureCount"

foreach ($wireVersion in 106,110,111,112,113) {
    $directory = switch ($wireVersion) {
        106 { $Capture106Dir }
        110 { $Capture110Dir }
        111 { $Capture111Dir }
        112 { $Capture112Dir }
        113 { $Capture113Dir }
    }
    if (!$directory) { continue }
    foreach ($transport in 'TCP','Steam') {
        foreach ($lobby in 'Pair','Manual') {
            foreach ($action in 'New','Continue') {
                $left = Join-Path $CaptureDir "entry-103-$lobby-$transport-$action.wire"
                $right = Join-Path $directory "entry-$wireVersion-$lobby-$transport-$action.wire"
                Test-Comparison "capture $wireVersion title $lobby $transport $action" $left $right $lobby $action $true $false $wireVersion
            }
        }
    }
}
Write-Output "all wire fixtures passed=$passed failed=$failed total=$($passed + $failed)"
if ($failed) { exit 1 }
