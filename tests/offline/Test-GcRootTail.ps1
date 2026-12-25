# M2 B11 GC: the use-after-free of DCCM's GC root table (HashlinkObjManager.NativeEventReceiver.SearchRoots leaves the last
# dead slot counted, valid and unreported; a later collection Free()s its swept object) and part 07's repair (GcRootTail).
# Each phase runs in its own process with the real pinned HashlinkSharp.dll (fixtures/GcRootTail.cs explains the stand-in):
#   Red    the unchanged DCCM code: leftover slots and stale Free() calls must appear (the defect is still in the pinned DLL)
#   Green  the same workload with Twin Cells' repair (M2 B11 GC2: the DCCM event receiver GcRootTail.Install registers in the
#          built TwinCells.dll, sent HL_EV_BEGORE_GC and, right after SearchRoots, HL_EV_GC_SEARCH_ROOT): every leftover freed in
#          its own collection, no stale Free(), no slot write past a page or into another block, no lost proxy link and no
#          duplicate proxy. Test-GcRootTailNative.ps1 drives the same receiver through DCCM's real native GC entry.
# The workload is single-threaded and seeded (the same numbers on every run); -LoadThreads adds busy threads (CPU load).
# Without -Phase both phases run (Run-OfflineTests style: PASS/FAIL lines, exit 0 only when both pass).
[CmdletBinding()]
param(
    [string]$Build,
    [string]$RefDir,
    [ValidateSet('', 'Red', 'Green')][string]$Phase = '',
    [int]$Seed = 1216,
    [int]$Levels = 12,
    [int]$LoadThreads = 0
)
$ErrorActionPreference = 'Stop'
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $PSScriptRoot '../../build/local.json') | ConvertFrom-Json).RefDir }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))

if (!$Phase) {
    if (!$Build) { throw '-Build is required for the Green phase' }
    $shell = Join-Path $PSHOME 'pwsh.exe'
    $failed = 0
    foreach ($p in 'Red', 'Green') {
        $out = & $shell -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Phase $p -Seed $Seed -Levels $Levels -LoadThreads $LoadThreads
        $code = $LASTEXITCODE
        $out | ForEach-Object { "[$p] $_" }
        if ($code) { $failed++ }
    }
    if ($failed) { throw "GC root tail: $failed phase(s) failed" }
    'PASS GC root tail: Red reproduces the stale Free() of the pinned DCCM, Green has none'
    exit 0
}

# ---- one phase (a dedicated process)
$checks = 0; $failures = 0
function Test-Row([string]$name, [bool]$ok) {
    $script:checks++
    if (!$ok) { $script:failures++ }
    "$(if ($ok) {'PASS'} else {'FAIL'}) $name"
}
foreach ($name in '0Harmony', 'Mono.Cecil', 'MonoMod.Utils', 'MonoMod.Core', 'MonoMod.RuntimeDetour', 'Serilog', 'ModCore.Common', 'ModCore.Native', 'HashlinkSharp', 'ModCore') {
    $null = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $RefDir "$name.dll")).Path)
}
$sharp = (Resolve-Path -LiteralPath (Join-Path $RefDir 'HashlinkSharp.dll')).Path
$sha = (Get-FileHash -LiteralPath $sharp).Hash
"HashlinkSharp.dll SHA256=$sha"
$refs = @('0Harmony', 'HashlinkSharp', 'ModCore.Common') | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $RefDir "$_.dll")).Path }
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/GcRootTail.cs" -References $refs -AssemblyName 'TwinCells.Tests.GcRootTail'
$suite = $fixture.GetType('GcRootTailFixture', $true)
$repair = $null
if ($Phase -eq 'Green') {
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    "TwinCells.dll SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    $tc = [Reflection.Assembly]::LoadFrom($dll)
    $part = $tc.GetType('GcRootTail', $true)
    # the production install (the pin check, the binding against the real HashlinkSharp of this process, the receiver); the
    # model's stand-in skips EventSystem.AddReceiver, so the receiver is sent its two events by ViaReceiver
    $suite::Setup()
    $part.GetMethod('Install').Invoke($null, @()) | Out-Null
    $repair = $suite::ViaReceiver($part)
    $receiver = $part.GetField('Active', [Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
    $priority = [ModCore.Events.IEventReceiver].GetProperty('Priority').GetValue($receiver)
    Test-Row "GcRootTail.Install: ready, not disabled, an IOnNativeEvent receiver with Priority $priority (right after DCCM's -9999)" ([bool]$part.GetProperty('Ready').GetValue($null) -and -not $part.GetProperty('Disabled').GetValue($null) -and $receiver -is [ModCore.Events.Interfaces.IOnNativeEvent] -and $priority -eq -9998)
}
$watch = [Diagnostics.Stopwatch]::StartNew()
$line = $suite::Run($Phase, $Seed, $Levels, $repair, $LoadThreads)
$watch.Stop()
$seen = if ($Phase -eq 'Green') { [long]$part.GetProperty('Collections').GetValue($null) } else { 0 }
"RESULT $line wall=$([math]::Round($watch.Elapsed.TotalSeconds, 2))s"
$n = @{}
foreach ($m in [regex]::Matches($line, '(\w+)=(-?\d+)')) { $n[$m.Groups[1].Value] = [long]$m.Groups[2].Value }
Test-Row "pinned HashlinkSharp.dll 207FC8DD" ($sha -eq '207FC8DD54D8A0A804E4051F90D2375F2C58CF6E69EFC26EF3E7EC502DFE8B63')
Test-Row "collections=$($n.collections) wraps=$($n.wraps) frees=$($n.frees) (the workload ran)" ($n.collections -gt 100 -and $n.wraps -gt 10000 -and $n.freesInScan -gt 1000)
Test-Row "every Free() of a slot this run created is accounted (unknownFrees=$($n.unknownFrees))" ($n.unknownFrees -eq 0)
Test-Row "SearchRoots left a dead slot counted and unreported in $($n.leftovers) collections (the DCCM defect)" ($n.leftovers -gt 0)
if ($Phase -eq 'Red') {
    Test-Row "unchanged DCCM: stale Free() on swept HashLink objects staleFrees=$($n.staleFrees)" ($n.staleFrees -gt 0)
    Test-Row "unchanged DCCM: slot writes outside a live block start (interior=$($n.interiorWrites) crossPage=$($n.crossPageFaults)+$($n.crossPageWrites))" (($n.interiorWrites + $n.crossPageFaults + $n.crossPageWrites) -gt 0)
} else {
    $codes = [regex]::Match($line, 'repair=\[([^\]]*)\]').Groups[1].Value
    $hit = [regex]::Match($codes, '(^|,)1:(\d+)')
    $freed = if ($hit.Success) { [long]$hit.Groups[2].Value } else { 0 }
    $bad = [regex]::Matches($codes, '(^|,)-\d+:\d+').Count
    Test-Row "the receiver saw HL_EV_GC_SEARCH_ROOT in every collection (seen=$seen collections=$($n.collections))" ($seen -eq $n.collections)
    # B02 consumes the existing monotonic search-root count, including collections without repairs.
    $watchType = $tc.GetType('DeadCellsMultiplayerMod.Tools.RuntimeHitchWatch', $true)
    $snapshot = $watchType.GetMethod('Frame', [Reflection.BindingFlags]'Static,NonPublic')
    Test-Row "frame watch available with the probe off" ($null -ne $snapshot)
    if ($snapshot) {
        $frame = $snapshot.CreateDelegate([Func[long,long,bool,string]])
        $now = [Diagnostics.Stopwatch]::GetTimestamp()
        $null = $frame.Invoke($now,0,$false)
        $before = $part::Collections
    }
    $wrapperOk = $suite::CheckLiveWrapper($repair)
    if ($snapshot) {
        $delta = $part::Collections - $before
        $gap = [Diagnostics.Stopwatch]::Frequency
        $line1 = $frame.Invoke($now+$gap,$gap,$false)
        $line2 = $frame.Invoke($now+2*$gap,$gap,$false)
        Test-Row "HITCH contains the actual HashLink collection delta ($delta)" ($delta -gt 0 -and $line1.Contains(" hl=$delta "))
        Test-Row "HITCH does not repeat the last HashLink collection" ($line2.Contains(' hl=0 '))
    }
    Test-Row "repair freed the leftover in every collection that had one (freed=$freed leftovers=$($n.leftovers) codes=[$codes])" ($freed -eq $n.leftovers -and $bad -eq 0)
    Test-Row "repair calls Free() once and clears the nonzero wrapper word of a live HashLink object before sweep" $wrapperOk
    Test-Row "with the repair: no stale Free() (staleFrees=$($n.staleFrees))" ($n.staleFrees -eq 0)
    Test-Row "with the repair: no slot write outside a live block start (interior=$($n.interiorWrites) crossPage=$($n.crossPageFaults)+$($n.crossPageWrites))" (($n.interiorWrites + $n.crossPageFaults + $n.crossPageWrites) -eq 0)
    Test-Row "with the repair: every kept proxy keeps its link and identity (lostLinks=$($n.lostLinks) duplicates=$($n.duplicates))" (($n.lostLinks + $n.duplicates) -eq 0)
}
"$Phase checks=$checks failures=$failures"
exit [int]($failures -ne 0)
