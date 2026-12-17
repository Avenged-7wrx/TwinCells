# M2 B11 GC2: part 07's GC root tail repair on the path the game really takes. In the game every HashLink major collection
# enters DCCM through libhl's detoured gc_major: the [UnmanagedCallersOnly] ModCore.Native.Native.Hook_gc_major ->
# Hook_gc_mark -> Hook_gc_allocator_after_mark, which broadcasts HL_EV_GC_SEARCH_ROOT (DCCM's SearchRoots) and then runs the
# managed-root scan Native.GcScanManagedRef that the JIT compiled into it. This test calls Hook_gc_major's function pointer
# (fixtures/GcRootTailNative.cs) with the real pinned HashlinkSharp.dll and ModCore of DCCM 35.13.5 and the heap model of
# fixtures/GcRootTail.cs, after the hooks have run once (the game collects before any mod starts), then installs GcRootTail
# from the built TwinCells.dll:
#   * a build whose GcRootTail is a DCCM event receiver (M2 B11 GC2): GcRootTail.Install(), as CoopFrameFix calls it;
#   * a build whose GcRootTail is the Harmony prefix on Native.GcScanManagedRef (M2 B11 GC, 13a54c47): its Install needs a HookHub
#     transaction, so the test makes what it makes (the Repair binding, the BeforeScan prefix with Priority.First, Ready).
# Main: GcRootTail must see every collection (Collections), free every leftover in its own collection (Freed), and no stale
# Free() may remain; on 13a54c47 the prefix is never called (Collections 0) and the stale Free() calls stay (exit 1).
# Disabled (COOP_FRAME_GCROOT_DISABLE=1): nothing is registered, DCCM's behaviour (and its stale Free calls) stays.
# Without -Phase both phases run in their own processes (Run-OfflineTests style: exit 0 only when both pass).
[CmdletBinding()]
param(
    [string]$Build,
    [string]$RefDir,
    [ValidateSet('', 'Main', 'Disabled')][string]$Phase = '',
    [int]$Seed = 1216,
    [int]$Levels = 12
)
$ErrorActionPreference = 'Stop'
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $PSScriptRoot '../../build/local.json') | ConvertFrom-Json).RefDir }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$Build) { throw '-Build is required' }

if (!$Phase) {
    $shell = Join-Path $PSHOME 'pwsh.exe'
    $failed = 0
    $keep = $env:COOP_FRAME_GCROOT_DISABLE
    try {
        foreach ($p in 'Main', 'Disabled') {
            $env:COOP_FRAME_GCROOT_DISABLE = if ($p -eq 'Disabled') { '1' } else { $null }
            $out = & $shell -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Phase $p -Seed $Seed -Levels $Levels
            $code = $LASTEXITCODE
            $out | ForEach-Object { "[$p] $_" }
            if ($code) { $failed++ }
        }
    } finally { $env:COOP_FRAME_GCROOT_DISABLE = $keep }
    if ($failed) { throw "GC root tail native entry: $failed phase(s) failed" }
    'PASS GC root tail native entry: the receiver repairs every leftover inside Hook_gc_major, the switch keeps DCCM as it is'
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
$refs = @('0Harmony', 'HashlinkSharp', 'ModCore.Common', 'ModCore.Native') | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $RefDir "$_.dll")).Path }
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/GcRootTail.cs", "$PSScriptRoot/fixtures/GcRootTailNative.cs" -References $refs -AssemblyName 'TwinCells.Tests.GcRootTailNative'
$suite = $fixture.GetType('GcRootTailFixture', $true)
"setup $($suite::SetupNative(5))"

$dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
"TwinCells.dll SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$part = [Reflection.Assembly]::LoadFrom($dll).GetType('GcRootTail', $true)
$static = [Reflection.BindingFlags]'Static,NonPublic,Public'
$prefixShape = $null -ne $part.GetMethod('BeforeScan', $static)
if ($prefixShape) {
    # GcRootTail.Install of 13a54c47 (outside a HookHub transaction): the switch, the binding, the prefix, Ready
    if ($env:COOP_FRAME_GCROOT_DISABLE -eq '1') {
        $part.GetProperty('Disabled').GetSetMethod($true).Invoke($null, @($true))
    } else {
        $manager = [Hashlink.Marshaling.ObjHandle.HashlinkObjHandle].Assembly.GetType('Hashlink.Marshaling.ObjHandle.HashlinkObjManager', $true)
        $part.GetField('Repair', $static).SetValue($null, $part.GetMethod('Bind', $static).Invoke($null, @($manager)))
        $native = [AppDomain]::CurrentDomain.GetAssemblies() | ForEach-Object { $_.GetType('ModCore.Native.Native', $false) } | Where-Object { $_ } | Select-Object -First 1
        $scan = $native.GetMethod('GcScanManagedRef', [Reflection.BindingFlags]'Instance,NonPublic,Public', $null, [Type[]]@([Span[IntPtr]]), $null)
        $prefix = [HarmonyLib.HarmonyMethod]::new($part.GetMethod('BeforeScan', $static))
        $prefix.priority = [HarmonyLib.Priority]::First
        $null = [HarmonyLib.Harmony]::new('CoopFrameFix.GcRootTail.20261216').Patch($scan, $prefix)
    }
    $part.GetField('Published', $static).SetValue($null, $true)
    'install: the 13a54c47 shape (Harmony prefix GcRootTail.BeforeScan on Native.GcScanManagedRef), made by this test'
} else {
    $part.GetMethod('Install').Invoke($null, @()) | Out-Null
    'install: GcRootTail.Install()'
}
$suite::BindTail($part)
$suite::ResetNative()
$watch = [Diagnostics.Stopwatch]::StartNew()
$line = $suite::Run($Phase, $Seed, $Levels, $null, 0)
$watch.Stop()
$nativeLine = $suite::NativeLine()
function Get-Tail([string]$name) { $part.GetProperty($name).GetValue($null) }
$tail = "ready=$(Get-Tail Ready) disabled=$(Get-Tail Disabled) error=$(Get-Tail InitializationError) collections=$(Get-Tail Collections) freed=$(Get-Tail Freed) leftAlone=$(Get-Tail LeftAlone) lastLeftAlone=$(Get-Tail LastLeftAlone) faults=$(Get-Tail Faults)"
"RESULT $line wall=$([math]::Round($watch.Elapsed.TotalSeconds, 2))s"
"NATIVE $nativeLine"
"TAIL $tail"
$n = @{}
foreach ($m in [regex]::Matches("$line $nativeLine", '(\w+)=(-?\d+)')) { $n[$m.Groups[1].Value] = [long]$m.Groups[2].Value }
$seen = [long](Get-Tail Collections); $freed = [long](Get-Tail Freed); $alone = [long](Get-Tail LeftAlone); $faults = [long](Get-Tail Faults)
Test-Row "pinned HashlinkSharp.dll 207FC8DD" ($sha -eq '207FC8DD54D8A0A804E4051F90D2375F2C58CF6E69EFC26EF3E7EC502DFE8B63')
Test-Row "every collection went through Native.Hook_gc_major to the sweep (collections=$($n.collections) native=$($n.native) searches=$($n.searches) sweeps=$($n.sweeps))" ($n.collections -gt 100 -and $n.native -eq $n.collections -and $n.searches -eq $n.collections -and $n.sweeps -eq $n.collections)
Test-Row "the workload ran (wraps=$($n.wraps) freesInScan=$($n.freesInScan))" ($n.wraps -gt 10000 -and $n.freesInScan -gt 1000)
Test-Row "a Harmony prefix on Native.GcScanManagedRef attached after the hooks first ran is never called (scanPrefixCalls=$($n.scanPrefixCalls))" ($n.scanPrefixCalls -eq 0)
Test-Row "every Free() of a slot this run created is accounted (unknownFrees=$($n.unknownFrees))" ($n.unknownFrees -eq 0)
Test-Row "SearchRoots left a dead slot counted and unreported in $($n.leftovers) collections (the DCCM defect)" ($n.leftovers -gt 0)
if ($Phase -eq 'Main') {
    Test-Row "GcRootTail ready, not disabled, no error ($tail)" ((Get-Tail Ready) -and -not (Get-Tail Disabled) -and $null -eq (Get-Tail InitializationError))
    Test-Row "GcRootTail saw every collection (calls seen: collections=$seen of $($n.searches))" ($seen -eq $n.searches)
    Test-Row "GcRootTail freed the leftover of every collection in that collection (freed=$freed leftovers=$($n.leftovers) leftAlone=$alone faults=$faults leftoversAfter=$($n.leftoversAfter) postBad=$($n.postBad))" ($freed -eq $n.leftovers -and $alone -eq 0 -and $faults -eq 0 -and $n.leftoversAfter -eq 0 -and $n.postBad -eq 0)
    Test-Row "no stale Free() (staleFrees=$($n.staleFrees))" ($n.staleFrees -eq 0)
    Test-Row "no slot write outside a live block start (interior=$($n.interiorWrites) crossPage=$($n.crossPageFaults)+$($n.crossPageWrites))" (($n.interiorWrites + $n.crossPageFaults + $n.crossPageWrites) -eq 0)
    Test-Row "every kept proxy keeps its link and identity (lostLinks=$($n.lostLinks) duplicates=$($n.duplicates))" (($n.lostLinks + $n.duplicates) -eq 0)
    Test-Row "the receiver allocates nothing after its first repair: no window between the -9999 and -9997 probes exceeds DCCM's own dispatch (baseline $($n.allocBaseline) B; repairs max $($n.allocFreedMax) B over $($n.allocFreedCount), other collections max $($n.allocNothingMax) B; first repair $($n.allocFirstRepair) B)" ($n.allocFreedCount -gt 0 -and $n.allocFreedMax -le $n.allocBaseline -and $n.allocNothingMax -le $n.allocBaseline)
} else {
    Test-Row "COOP_FRAME_GCROOT_DISABLE=1: GcRootTail ready and disabled, nothing seen or freed ($tail)" ((Get-Tail Ready) -and (Get-Tail Disabled) -and $seen -eq 0 -and $freed -eq 0)
    Test-Row "COOP_FRAME_GCROOT_DISABLE=1: DCCM's behaviour stays, stale Free() calls included (staleFrees=$($n.staleFrees))" ($n.staleFrees -gt 0)
}
"$Phase checks=$checks failures=$failures"
exit [int]($failures -ne 0)
