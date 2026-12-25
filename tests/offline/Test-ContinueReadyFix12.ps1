[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    # Use the same fixture against a built baseline and the matching Git source.
    [ValidatePattern('^[0-9a-f]{7,40}$')][string]$Revision
)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

function Read-Source([string]$path) {
    if (!$Revision) { return [IO.File]::ReadAllText((Join-Path $repo $path)) }
    $lines = git --no-pager -C $repo show "${Revision}:$path"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read ${Revision}:$path" }
    $lines -join "`n"
}

function Read-Method([string]$source, [string]$name, [string]$endBefore) {
    $symbol = [regex]::Escape($name)
    $match = [regex]::Match($source, "(?ms)^ {8}(?:private|internal|public|void) [^\r\n]*\b$symbol\([^)]*\)(?:\r?\n {8}\{.*?^ {8}\}| =>[^;]*;)")
    if (!$match.Success) { throw "Missing $name" }
    if (!$endBefore) { return $match.Value }
    $end = $match.Value.IndexOf("            $endBefore", [StringComparison]::Ordinal)
    if ($end -lt 0) { throw "Missing offline boundary in $name" }
    $match.Value.Substring(0, $end) + '        }'
}

$entrySource = Read-Source 'legacy/ModEntry/ModEntry.cs'
$entry = @(
    foreach ($method in 'OnHeroInit', 'MarkReadyHero', 'TryGetReadyLocalHero', 'IsHeroRuntimeReadyForCoop',
        'HasHeroEntityRuntimeInitialized') { Read-Method $entrySource $method }
    $timers = if ($entrySource.Contains('var hitchStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;')) { 'var perfEnabled = RuntimeHitchWatch.Enabled;' } else { 'var hitchStart = RuntimeHitchWatch.Start();' }
    Read-Method $entrySource 'IOnHeroUpdate.OnHeroUpdate' $timers
    Read-Method $entrySource 'EnsureCoopRuntimeBootstrap' 'if (_ghost == null)'
    if ($entrySource.Contains('private static bool IsSameGame(')) { Read-Method $entrySource 'IsSameGame' }
    if ($entrySource.Contains('private static bool HasHeroRuntime(')) { Read-Method $entrySource 'HasHeroRuntime' }
)
$capture = Read-Method (Read-Source 'legacy/UI/ConnectionUI/RunLaunchFlow.MultiplayerLaunch.cs') 'CaptureContinuedWorld'
$fixture = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'fixtures/ContinueReadyReplay.cs')
Add-Type -CompilerOptions '/nowarn:0649' -TypeDefinition @"
#nullable enable
$fixture
public partial class ModEntry
{
$($entry -join "`n")
}
static partial class LobbySession
{
$capture
}
"@

function Report-Replay([string]$run, $result, [int]$expectedTicks, [int]$expectedCommits) {
    $ok = $result.ReadyTicks -eq $expectedTicks -and $result.FirstReadyTick -eq 0 -and
        $result.Marks -eq 1 -and $result.Commits -eq $expectedCommits -and
        !$result.WaitingForHero -and !$result.WaitingForWorld
    $verdict = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host "VERIFIED $run $verdict ready=$($result.ReadyTicks)/$expectedTicks firstReadyTick=$($result.FirstReadyTick) commits=$($result.Commits) inRun=$($result.Marks) waitingForHero=$($result.WaitingForHero) waitingForWorld=$($result.WaitingForWorld)"
    return $ok
}

# r7 host stdout lines 777, 779–1241. One pre-init sample, then 148 identical owner aliases.
$hostPass = Report-Replay 'r7 host' ([ModEntry]::Replay($true, 0x230499E0308, 839470, 1, @(148))) 148 1
# r6 client stdout HB 8–17 records these predicate counts. Client owner inputs are inferred.
$clientWindows = @(671, 823, 754, 707, 832, 719, 719, 850, 775)
$clientTicks = ($clientWindows | Measure-Object -Sum).Sum
Write-Host 'INFERRED r6 client input: the post-init owner is a distinct wrapper with the same native pointer.'
$clientPass = Report-Replay 'r6 client' ([ModEntry]::Replay($false, 101, 464979, 2, $clientWindows)) $clientTicks 0

# r6 client stdout line 953 records 256 pending records when the next EXITREADY arrived.
# Feed the built ingress with the consumer parked, then consume the latest host snapshot.
$queueLimit = $nodeType.GetField('PendingControlStateLimit', $static).GetRawConstantValue()
$queueField = $nodeType.GetField('_pendingExitReadyStates', $instance)
$queueCtor = $queueField.FieldType.GetConstructor($instance, $null, [type[]]@([int]), $null)
$handleLine = $nodeType.GetMethod('HandleLine', $instance)
$consume = $nodeType.GetMethod('TryConsumeExitReadyStates', $instance)
$waiting = $nodeType.GetField('AwaitingReadyHero', $instance)
$client = New-Client $false
$queue = $queueCtor.Invoke(@($queueLimit))
$queueField.SetValue($client, $queue)
$waiting.SetValue($client, $true)

function Send-ExitReady($node, [int]$sender, [string]$wire) {
    $invokeArgs = @($wire, $sender, $null)
    if (!$handleLine.Invoke($node, $invokeArgs)) { throw "EXITREADY rejected for sender $sender" }
    $invokeArgs[2]
}

function Receive-ExitReady($node) {
    $invokeArgs = @($null)
    if ($consume.Invoke($node, $invokeArgs)) { $invokeArgs[0] }
}

try {
    # Frame the burst on the integrated per-connection inbox. The game thread drains it
    # while Continue is parked, before the gameplay consumer takes its first snapshot.
    $dispatch = $nodeType.GetMethod('DispatchReceivedLine', $instance)
    $drain = $nodeType.GetMethod('RunOneReceive', $instance)
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($client)
    $repeated = 'EXITREADY|1|0|0|0|0|0|0|PrisonCourtyard'
    $newest = 'EXITREADY|1|17|4|1|1|0|1|PrisonCourtyard'
    for ($i = 0; $i -le $queueLimit; $i++) {
        $line = if ($i -eq $queueLimit) { $newest } else { $repeated }
        $offer = $dispatch.Invoke($client, @($line, [Diagnostics.Stopwatch]::GetTimestamp(), 1, $null))
        $offer.GetAwaiter().GetResult()
    }
    $framed = Read-Property $inbox 'Count'
    Assert-Value ($framed -eq ($queueLimit + 1)) 'r6 burst did not enter the connection inbox'
    for ($i = 0; $i -lt $framed; $i++) {
        $expected = if ($i -eq $queueLimit) { $newest } else { $repeated }
        Assert-Value ($drain.Invoke($client, @($false)) -ceq $expected) 'r6 burst did not drain in order'
    }
    $stillOpen = $inbox.GetType().GetMethod('BeginRead', $instance).Invoke($inbox, $null)
    if ($stillOpen) { $inbox.GetType().GetMethod('EndRead', $instance).Invoke($inbox, $null) }
    $states = @(Receive-ExitReady $client)
    $dropped = $queue.GetType().GetProperty('DroppedCount', $instance).GetValue($queue)
    $latest = $states.Count -gt 0 -and $states[-1].UserId -eq 1 -and $states[-1].DoorCx -eq 17 -and
        $states[-1].Pressed -and $states[-1].InsideCircle -and $states[-1].LevelId -ceq 'PrisonCourtyard'
    $backlogPass = $states.Count -eq 1 -and $dropped -eq 0 -and $latest -and $stillOpen -and $waiting.GetValue($client)
    $verdict = if ($backlogPass) { 'PASS' } else { 'FAIL' }
    Write-Host "VERIFIED r6 EXITREADY $verdict framed=$framed consumed=$($states.Count) dropped=$dropped latest=$latest inboxOpen=$stillOpen"

    if (!$hostPass -or !$clientPass -or !$backlogPass) { exit 1 }
    [ModEntry]::CheckOwnerGuards()
    Write-Host 'VERIFIED owner controls PASS: one read, optional owner, foreign/zero rejection, map/cooldown and host/client ghost ownership'

    $null = Send-ExitReady $client 1 'EXITREADY|1|17|4|1|1|0|1|PrisonCourtyard'
    $null = Send-ExitReady $client 1 'EXITREADY|3|17|4|1|1|0|1|PrisonCourtyard'
    $null = Send-ExitReady $client 1 'EXITREADY|1|17|4|0|0|0|1|PrisonStart'
    $states = @(Receive-ExitReady $client)
    Assert-Value ($states.Count -eq 2 -and $states[0].UserId -eq 3 -and $states[1].UserId -eq 1 -and
        !$states[1].Pressed -and $states[1].LevelId -ceq 'PrisonStart') 'EXITREADY lost peer or newer level state'
    foreach ($i in 1..($queueLimit + 1)) {
        $null = Send-ExitReady $client 1 "EXITREADY|$i|17|4|1|1|0|1|PrisonCourtyard"
    }
    $states = @(Receive-ExitReady $client)
    Assert-Value (($states.UserId -join ',') -ceq '1,2,3,4' -and
        (Read-Property $queue 'DroppedCount') -eq 0) 'EXITREADY admitted an invalid slot or lost a peer'

    # HOST-02 admits only four slots. Exercise oldest-first eviction with four legal senders.
    $smallQueue = $queueCtor.Invoke(@(3))
    $queueField.SetValue($client, $smallQueue)
    foreach ($i in 1..4) {
        $null = Send-ExitReady $client 1 "EXITREADY|$i|17|4|1|1|0|1|PrisonCourtyard"
    }
    $states = @(Receive-ExitReady $client)
    Assert-Value (($states.UserId -join ',') -ceq '2,3,4' -and
        (Read-Property $smallQueue 'DroppedCount') -eq 1) 'EXITREADY did not enforce the distinct-peer bound'

    # Also exercise a two-entry queue with non-contiguous legal senders.
    $twoSlots = $queueCtor.Invoke(@(2))
    $queueField.SetValue($client, $twoSlots)
    foreach ($i in 1,3,4) {
        $null = Send-ExitReady $client 1 "EXITREADY|$i|17|4|1|1|0|1|PrisonCourtyard"
    }
    $states = @(Receive-ExitReady $client)
    Assert-Value (($states.UserId -join ',') -ceq '3,4' -and
        (Read-Property $twoSlots 'DroppedCount') -eq 1) 'EXITREADY lost non-contiguous peers'

    $server = New-TestServer
    $invalid = Send-ExitReady $server 2 'EXITREADY|9|17|4|1|1|0|1|PrisonCourtyard'
    Assert-Value (!$invalid -and @(Receive-ExitReady $server).Count -eq 0) 'host accepted invalid EXITREADY slot'
    $forward = Send-ExitReady $server 2 'EXITREADY|3|17|4|1|1|0|1|PrisonCourtyard'
    $null = Send-ExitReady $server 2 'EXITREADY|3|17|4|0|0|0|1|PrisonCourtyard'
    $states = @(Receive-ExitReady $server)
    Assert-Value ($forward -clike 'EXITREADY|2|*' -and ($states.UserId -join ',') -ceq '2,2' -and
        $states[0].Pressed -and !$states[1].Pressed) 'host lost the ordered and sender-attributed EXITREADY states'
    Write-Host 'VERIFIED EXITREADY controls PASS: newest level, independent peers, bounded distinct peers, host FIFO and relay'
} finally {
    $current.SetValue($null, $null)
}
