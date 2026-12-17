[CmdletBinding()]
param(
  # The build output folder (build.ps1 -OutDir): mod/TwinCells/TwinCells.dll is the subject.
  [Parameter(Mandatory)][string]$Build,
  # Report folder (G10.txt, the compiled harness, the child's output and result). Outside the repository, absent or empty.
  [Parameter(Mandatory)][string]$ReportDir,
  # DCCM 35.13.5 host DLLs (0Harmony.dll is the harness's Harmony; the rest resolves on demand). Default: build/local.json RefDir.
  [string]$RefDir,
  # The harness sources (default: this folder). build/gates/Test-GateNegatives.ps1 passes a planted copy; the verdict line
  # names the SHA-256 of the sources it compiled.
  [string]$HarnessDir,
  # Run only these scenario ids (log-grammar then skips its "every g10 row printed" check and the scenario list is not
  # compared); the verdict is PARTIAL. M1 B11 fixes round 1: an element may hold a comma list (pwsh -File passes
  # 'a,b' as one string), and an id that the scenario list does not name is refused ("G10 ERROR: unknown scenario id").
  [string[]]$Only,
  # M1 B3 fixes round 1: the reviewed list of scenario ids (default: scenarios.txt next to this script, never the
  # -HarnessDir copy). Without -Only every listed id must run, exactly once, and no other id may run.
  [string]$ScenarioList,
  [ValidateRange(10, 3600)][int]$TimeoutSec = 900
)
# Gate G10 (migration design section 3 row G10, section 10 items 12 and 13; infra.md 3.2.4; tests-matrix 2.1; batch B3b):
# per-module fault isolation with the real ModuleHost, HookHub, FaultGate, SwitchTable and PatchCounters of the built
# TwinCells.dll and the real HarmonyX 2.16.1 of RefDir, on stub modules (build/gates/G10/Stubs.cs, one per module table row
# with the row's name, version and events) and stand-in targets and events. The scenarios (Scenarios.cs): order; every
# canonical switch and every alias; global off (both names); the switch values; the notes; fail-after per module with
# complete rollback (QA, any module, with COOP_PROBE=1 only); a rollback step that throws (incomplete); the failures of
# Alpha2's G10 (init, field initializer, static constructor, constructor body, exception unwrapping, deferred and frame
# modules); frame fault isolation by consecutive and by total faults (the other frame modules and their counters keep
# going); a game-init failure; Present seen from an earlier module; a type-load failure in one Create (JIT isolation, an
# assembly compiled against but never deployed); transpiler count ok / mismatch / missing / no row; transpiler re-runs by a
# foreign Patch, by a rollback and by a game-init install after commit; adoption with and without rollback; counter
# transparency, per-target sub-slots and direct, counters off, the 5 s / 30 s counter output; a late install; a
# cross-module takeover; proxy-member-module and the ModEntry call structure that blocks every module on a missing core
# member; file-pin-mismatch (through ModuleHost.FileMatchesOverride, the seam B3c wires EnvironmentPins.FileMatches to); the
# QA frame, game-init and gate faults (by part and owner, gap G2-B3-2) and the QA stall; the production entry (30 rows not
# built in B3; M1 B4b: row 18 built and really installed in the child, its adopted worker patches rolled back, 29 not
# built; a second Install, the game-init delivery line); the build-data and host-error paths; and log-grammar: every
# line every scenario printed matches docs/log-grammar.tsv and every row marked g10 was printed (D-M1-31).
# M1 B3 fixes round 1: the scenarios of the verifier findings (a gate built in Create, a re-entrant and an adopt-then-throw
# game init, add/add/remove, a foreign late install during a transaction, an adopted unreported transpiler, the late
# MISMATCH, the unattributed QA gate, the DCCM receiver order with the real EventSystem of RefDir: ModCore.dll,
# ModCore.Common.dll and Serilog.dll are compile references of the harness); after every scenario what it left must be
# exactly HookHub's live records; and the ran ids are compared with the reviewed list scenarios.txt ("G10 scenario-list:").
# The harness assembly is compiled here under the exact name TwinCells.Tests.Parts (the one InternalsVisibleTo of
# TwinCells.dll, which this gate requires) and runs in a child pwsh of its own (G10Child.ps1) with the hermetic environment
# of G9 (no COOP_*, DCCM_*, MONOMOD_*, HARMONY_*, TC_*). Refuses audit-pair paths. Writes only into -ReportDir.
# M1 B11 fixes round 1 (verifier findings "G10 has no DCCM data-root sandbox"; G9 has had the same since M1 B6 fixes round 1):
# DCCM's FolderInfo (ModCore.Common.dll) roots every data folder it creates (config, logs, cache, data, mods, plugins,
# core/native, and save one level up) two folders above the ModCore.Common.dll it is loaded from (RefDir's), unless
# DCCM_OverridePath_CORE_ROOT names the root. A check that runs legacy code (B11b's reverse-copy check, a seed or a plant) can
# reach the legacy settings storage and so FolderInfo. The child gets the one variable G10 sets in the hermetic environment,
# DCCM_OverridePath_CORE_ROOT=<ReportDir>\dccm\coremod, and G10 lists FolderInfo's default folders next to RefDir before and
# after the child and fails when the run created or changed anything there ("G10 FAIL the run changed DCCM's data folders").
# Output: one line per scenario "G10 <id>: PASS checks=<n>" or "G10 <id>: FAIL <first failures>", the DCCM line
#   "G10 dccm data folders: unchanged (default root <dir>; <n> entries)" or "G10 FAIL the run changed DCCM's data folders ...", then
#   G10: PASS|PARTIAL|FAIL scenarios=<n> checks=<n>[ failed=<n>]
# Exit code 0 = PASS or PARTIAL, 1 = FAIL, 2 = error.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..\..'))
$AuditRx = '-Audit-(Host|Client)'
$HermeticRx = '^(COOP_|DCCM_|MONOMOD_|HARMONY_|TC_)'
$Exact = 'TwinCells.Tests.Parts'
$Defines = @('TRACE', 'DEBUG', 'NET', 'NET10_0', 'NETCOREAPP')
$out = [Collections.Generic.List[string]]::new()
function Say([string]$l) { $script:out.Add($l); Write-Host $l }
function Refuse-Audit([string]$what, [string]$p) { if ($p -and $p -match $AuditRx) { throw "audit pair path refused ($what): $p" } }
# M1 B11 fixes round 1: G9.ps1's Get-DccmDataState (M1 B6 fixes round 1), the same listing: the DCCM data folders FolderInfo
# creates by default next to RefDir (root = two folders above RefDir's ModCore.Common.dll), as "D" (a folder) / "F <length>
# <mtime>" (a file) / "-" (absent); the save folder (FolderInfo SaveRoot, one folder above the root) only by its existence and
# its own time ("D <mtime>"): G10 never lists a save folder
function Get-DccmDataState([string]$root) {
  $st = [ordered]@{}
  foreach ($d in @('config', 'logs', 'cache', 'data', 'mods', 'plugins', 'core\native' | ForEach-Object { Join-Path $root $_ })) {
    if (-not (Test-Path -LiteralPath $d -PathType Container)) { $st[$d] = '-'; continue }
    $st[$d] = 'D'
    foreach ($x in Get-ChildItem -LiteralPath $d -Recurse -Force) { $st[$x.FullName] = if ($x.PSIsContainer) { 'D' } else { "F $($x.Length) $($x.LastWriteTimeUtc.Ticks)" } }
  }
  $save = Join-Path (Split-Path $root -Parent) 'save'
  $st[$save] = if (Test-Path -LiteralPath $save -PathType Container) { "D $((Get-Item -LiteralPath $save -Force).LastWriteTimeUtc.Ticks)" } else { '-' }
  $st
}

function Compile-Exact([string]$name, [string[]]$sources, [string[]]$refPaths, [string]$outPath) {
  $lv = [Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Default
  if (-not [Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts]::TryParse('14.0', [ref]$lv)) { throw 'C# 14 not supported by this Roslyn' }
  $po = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new($lv, [Microsoft.CodeAnalysis.DocumentationMode]::None, [Microsoft.CodeAnalysis.SourceCodeKind]::Regular, [string[]]$Defines)
  $trees = [Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
  foreach ($src in $sources) { $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($src), $po, $src, [Text.Encoding]::UTF8)) }
  $mrefs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
  foreach ($f in ($tc.refPackFiles | Sort-Object Name)) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)) }
  foreach ($r in $refPaths) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($r)) }
  $co = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).
    WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable).
    WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Debug).WithDeterministic($true)
  $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($name, $trees, $mrefs, $co)
  $ms = [IO.MemoryStream]::new()
  $res = $comp.Emit($ms)
  if (-not $res.Success) {
    $errs = @($res.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error } | Select-Object -First 8 | ForEach-Object { $_.ToString() })
    throw "compile of $name failed: $($errs -join ' | ')"
  }
  if ($comp.AssemblyName -cne $name) { throw "compiled assembly is named '$($comp.AssemblyName)', expected '$name'" }
  New-Item -ItemType Directory -Force -Path (Split-Path $outPath -Parent) | Out-Null
  [IO.File]::WriteAllBytes($outPath, $ms.ToArray())
}

try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  foreach ($pp in @(@('-Build', $Build), @('-ReportDir', $ReportDir), @('-RefDir', $RefDir), @('-HarnessDir', $HarnessDir))) { Refuse-Audit $pp[0] $pp[1] }
  if (-not $RefDir) {
    $lj = Join-Path $RepoRoot 'build\local.json'
    if (Test-Path -LiteralPath $lj) { $RefDir = [string](Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).RefDir }
  }
  if (-not $RefDir) { throw '-RefDir (or build/local.json RefDir) is required' }
  if (-not $HarnessDir) { $HarnessDir = $GateDir }
  $Build = [IO.Path]::GetFullPath($Build); $ReportDir = [IO.Path]::GetFullPath($ReportDir); $RefDir = [IO.Path]::GetFullPath($RefDir); $HarnessDir = [IO.Path]::GetFullPath($HarnessDir)
  foreach ($pp in @(@('-Build', $Build), @('-ReportDir', $ReportDir), @('-RefDir', $RefDir), @('-HarnessDir', $HarnessDir))) { Refuse-Audit $pp[0] $pp[1] }
  if (($ReportDir + '\').StartsWith($RepoRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "-ReportDir must lie outside the repository: $ReportDir" }
  if ((Test-Path -LiteralPath $ReportDir) -and @(Get-ChildItem -LiteralPath $ReportDir -Force).Count -gt 0) { throw "-ReportDir is not empty: $ReportDir" }
  New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null
  $Dll = Join-Path $Build 'mod\TwinCells\TwinCells.dll'
  $Harmony = Join-Path $RefDir '0Harmony.dll'
  $Grammar = Join-Path $RepoRoot 'docs\log-grammar.tsv'
  $Shared = Join-Path $RepoRoot 'build\lib\LogGrammar.cs'
  # M1 B3 fixes round 1: the DCCM event system (gameinit-receiver-order) and the reviewed scenario list
  $DccmRefs = @('ModCore.Common.dll', 'ModCore.dll', 'Serilog.dll', 'HashlinkSharp.dll', 'HaxeProxy.dll') | ForEach-Object { Join-Path $RefDir $_ }
  if (-not $ScenarioList) { $ScenarioList = Join-Path $GateDir 'scenarios.txt' }
  $ScenarioList = [IO.Path]::GetFullPath($ScenarioList)
  Refuse-Audit '-ScenarioList' $ScenarioList
  foreach ($p in @($Dll, $Harmony, $Grammar, $Shared, $ScenarioList) + $DccmRefs) { if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "not found: $p" } }
  $pinned = @([IO.File]::ReadAllLines($ScenarioList) | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
  # M1 B11 fixes round 1 (verifier finding "G10 -Only with an id that names no scenario runs nothing and reports FAIL
  # (log-grammar)"): the -Only ids, comma lists split (as G9's -Only), each one an id of the scenario list
  $OnlyIds = @($Only | ForEach-Object { "$_" -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
  foreach ($id in $OnlyIds) { if ($pinned -cnotcontains $id) { throw "unknown scenario id $id (not in $ScenarioList)" } }
  # M1 B11 fixes round 1: FolderInfo's default root for RefDir's ModCore.Common.dll (G9.ps1's rule: Path.GetDirectoryName three times)
  $DccmRoot = Split-Path (Split-Path $RefDir -Parent) -Parent
  if (-not $DccmRoot -or -not (Split-Path $DccmRoot -Parent)) { throw "-RefDir $RefDir lies too close to its drive root: DCCM's default data root (two folders above it) and its save folder need two parent folders" }
  Refuse-Audit 'DCCM data root' $DccmRoot
  $sources = @(Get-ChildItem -LiteralPath $HarnessDir -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  if ($sources.Count -eq 0) { throw "no harness sources in $HarnessDir" }
  $hashText = (@($sources | ForEach-Object { "$([IO.Path]::GetFileName($_)) $((Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash)" }) -join "`n")
  $harnessSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($hashText)))
  . (Join-Path $RepoRoot 'build\lib\CompileOptions.ps1')
  $tc = Assert-TcToolchain -BuildDir (Join-Path $RepoRoot 'build')
  if (-not ('TwinCells.Gates.G9Metadata' -as [type])) { Add-Type -Path (Join-Path (Split-Path $GateDir -Parent) 'G9Loader.cs') -CompilerOptions '/nowarn:1701' }
  $ivt = [TwinCells.Gates.G9Metadata]::InternalsVisibleTo($Dll)
  if ($ivt -cnotcontains $Exact) { throw "TwinCells.dll grants InternalsVisibleTo to [$($ivt -join ', ')], not to '$Exact'" }
  # the assembly the type-load scenario's Create references but the child never finds (JIT isolation, infra 3.1.1)
  $absentSrc = Join-Path $ReportDir 'absent\Absent.cs'
  New-Item -ItemType Directory -Force -Path (Split-Path $absentSrc -Parent) | Out-Null
  [IO.File]::WriteAllText($absentSrc, "namespace TwinCells.G10.Absent { public sealed class AbsentEntry { public void Initialize() { } } }`n", [Text.UTF8Encoding]::new($false))
  $absent = Join-Path $ReportDir 'absent\TwinCells.G10.Absent.dll'
  Compile-Exact 'TwinCells.G10.Absent' @($absentSrc) @() $absent
  $image = Join-Path $ReportDir "harness\$Exact.dll"
  # The live feedback fixture calls the generated delegates. Use the same compile-time retarget as build.ps1.
  $proxyRef = Join-Path $ReportDir 'harness/GameProxy.compile.dll'
  [void][IO.Directory]::CreateDirectory((Split-Path $proxyRef -Parent))
  & (Join-Path $RepoRoot 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxyRef | Out-Null
  try { Compile-Exact $Exact ([string[]]@($sources + $Shared)) ([string[]]@(@($Dll, $Harmony, $absent, $proxyRef) + $DccmRefs)) $image }
  finally { Remove-Item -LiteralPath $proxyRef }
  $result = Join-Path $ReportDir 'result.json'
  $spec = [ordered]@{ harness = $image; dll = $Dll; harmony = $Harmony; refDir = $RefDir; grammar = $Grammar; result = $result; only = $OnlyIds }
  $spec['child'] = Join-Path $GateDir 'G10Child.ps1'
  # M1 B11b (gap G10-B11-2): transpiler-chain-csf takes CoopSyncFixes' transpiler owner and part 16's after from the build data:
  # the repository's build/patch-targets.txt, accepted by the harness only when its data rows hash to the build's build.json
  # partsPass.patchTargetsSha256 (G-PATCH's build-data rule); without build.json the two keys are left out (the scenario fails)
  $bjPath = Join-Path $Build 'build.json'
  if (Test-Path -LiteralPath $bjPath -PathType Leaf) {
    $ptSha = [string](Get-Content -Raw -LiteralPath $bjPath | ConvertFrom-Json).partsPass.patchTargetsSha256
    if ($ptSha) { $spec['patchTargets'] = Join-Path $RepoRoot 'build\patch-targets.txt'; $spec['patchTargetsSha256'] = $ptSha }
  }
  $specPath = Join-Path $ReportDir 'spec.json'
  [IO.File]::WriteAllText($specPath, ($spec | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
  $psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
  foreach ($a in @('-NoProfile', '-NonInteractive', '-File', (Join-Path $GateDir 'G10Child.ps1'), '-Spec', $specPath)) { $psi.ArgumentList.Add($a) }
  $psi.WorkingDirectory = $ReportDir
  $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
  foreach ($k in @($psi.Environment.Keys)) { if ($k -match $HermeticRx) { [void]$psi.Environment.Remove($k) } }
  # M1 B11 fixes round 1: DCCM's FolderInfo roots its data folders inside -ReportDir, never next to RefDir (the header; the one
  # variable G10 sets in the hermetic environment, as G9.ps1 for each child)
  $psi.Environment['DCCM_OverridePath_CORE_ROOT'] = Join-Path $ReportDir 'dccm\coremod'
  $dccmBefore = Get-DccmDataState $DccmRoot
  $clock = [Diagnostics.Stopwatch]::StartNew()
  $proc = [Diagnostics.Process]::Start($psi)
  $so = $proc.StandardOutput.ReadToEndAsync(); $se = $proc.StandardError.ReadToEndAsync()
  if (-not $proc.WaitForExit($TimeoutSec * 1000)) { try { $proc.Kill($true) } catch {}; [void]$proc.WaitForExit(10000); throw "timed out after $TimeoutSec s; process tree killed" }
  $proc.WaitForExit()
  [IO.File]::WriteAllText((Join-Path $ReportDir 'child.stdout.txt'), $so.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $ReportDir 'child.stderr.txt'), $se.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
  $shutdownFailed = $false
  if ($IsWindows -and ($OnlyIds -ccontains 'dualsense-boundaries' -or
      ($OnlyIds.Count -eq 0 -and $pinned -ccontains 'dualsense-boundaries'))) {
    foreach ($hold in 'acknowledged', 'before-dispatch', 'queued', 'direct', 'permanent', 'stalled') {
      $trace = Join-Path $ReportDir "clr-shutdown-$hold.log"
      foreach ($arg in '-ExitShutdownTrace', $trace, '-ExitShutdownHold', $hold) { $psi.ArgumentList.Add($arg) }
      $shutdown = [Diagnostics.Process]::Start($psi)
      for ($i = 0; $i -lt 4; $i++) { $psi.ArgumentList.RemoveAt($psi.ArgumentList.Count - 1) }
      $shutdownOut = $shutdown.StandardOutput.ReadToEndAsync()
      $shutdownErr = $shutdown.StandardError.ReadToEndAsync()
      $timedOut = !$shutdown.WaitForExit(15000)
      if ($timedOut) { $shutdown.Kill($true); $shutdown.WaitForExit() }
      [IO.File]::WriteAllText((Join-Path $ReportDir "clr-child-$hold.stdout.txt"), $shutdownOut.GetAwaiter().GetResult())
      [IO.File]::WriteAllText((Join-Path $ReportDir "clr-child-$hold.stderr.txt"), $shutdownErr.GetAwaiter().GetResult())
      $lines = @(if (Test-Path -LiteralPath $trace) { [IO.File]::ReadAllLines($trace) })
      $passed = !$timedOut -and $shutdown.ExitCode -eq 0 -and ($lines[-1] -cmatch '^shutdown_observer pass=True ')
      if (!$passed) { $shutdownFailed = $true }
      $resultWord = if ($passed) { 'PASS' } else { 'FAIL' }
      Say "G10 dualsense CLR shutdown ${hold}: $resultWord (see clr-shutdown-$hold.log)"
      $shutdown.Dispose()
    }
  }
  # M1 B11 fixes round 1: nothing may have been created, changed or removed in DCCM's default data folders next to RefDir (G9's
  # check); decided before the result is read, so a child that errors still reports what it wrote
  $dccmAfter = Get-DccmDataState $DccmRoot
  $dccmDiff = [Collections.Generic.List[string]]::new()
  foreach ($k in @($dccmBefore.Keys) + @($dccmAfter.Keys | Where-Object { -not $dccmBefore.Contains($_) })) {
    $b = if ($dccmBefore.Contains($k)) { [string]$dccmBefore[$k] } else { $null }; $a = if ($dccmAfter.Contains($k)) { [string]$dccmAfter[$k] } else { $null }
    if ($b -ceq $a) { continue }
    $dccmDiff.Add($(if ($null -eq $b -or $b -eq '-') { "created $k" } elseif ($null -eq $a -or $a -eq '-') { "removed $k" } else { "changed $k" }))
  }
  $dccmFailed = $dccmDiff.Count -gt 0
  if ($dccmFailed) { Say "G10 FAIL the run changed DCCM's data folders outside -ReportDir (FolderInfo's default root $DccmRoot, two folders above RefDir's ModCore.Common.dll; $($dccmDiff.Count) entr$(if ($dccmDiff.Count -eq 1) { 'y' } else { 'ies' })): $(@($dccmDiff | Select-Object -First 4) -join '; ')" }
  if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $result -PathType Leaf)) { throw "G10Child.ps1 exit $($proc.ExitCode), no result (see child.stdout.txt): $(($so.GetAwaiter().GetResult() -split "`n" | Select-Object -Last 3) -join ' / ')" }
  $res = Get-Content -Raw -LiteralPath $result | ConvertFrom-Json
  if ($res.error) { throw "harness error: $($res.error)" }
  $scen = @($res.scenarios)
  $checks = 0; $failed = 0
  foreach ($s in $scen) {
    $checks += [int]$s.checks
    if ($s.status -eq 'PASS') { Say "G10 $($s.id): PASS checks=$($s.checks)" }
    else { $failed++; Say "G10 $($s.id): FAIL $((@($s.failures) | Select-Object -First 3) -join ' || ')" }
  }
  if ($scen.Count -eq 0) { throw 'no scenario ran' }
  # M1 B11 fixes round 1: the DCCM data folders (the FAIL line was printed above, after the child)
  if ($dccmFailed) { $failed++ }
  else { Say "G10 dccm data folders: unchanged (default root $DccmRoot; $(@($dccmBefore.Values | Where-Object { $_ -ne '-' }).Count) entries)" }
  if ($shutdownFailed) { $failed++ }
  # M1 B3 fixes round 1: the ran ids against the reviewed list (a dropped, renamed, duplicated or unlisted scenario fails)
  $listSha = (Get-FileHash -LiteralPath $ScenarioList -Algorithm SHA256).Hash
  if ($OnlyIds.Count -eq 0) {
    $ran = @($scen | ForEach-Object { [string]$_.id })
    $dupPinned = @($pinned | Group-Object | Where-Object { $_.Count -gt 1 } | ForEach-Object Name)
    $dupRan = @($ran | Group-Object | Where-Object { $_.Count -gt 1 } | ForEach-Object Name)
    $missing = @($pinned | Where-Object { $ran -cnotcontains $_ } | Select-Object -Unique)
    $unlisted = @($ran | Where-Object { $pinned -cnotcontains $_ } | Select-Object -Unique)
    if ($missing.Count + $unlisted.Count + $dupPinned.Count + $dupRan.Count -gt 0) {
      $failed++
      Say ("G10 scenario-list: FAIL pinned=$($pinned.Count) ran=$($ran.Count) missing=[$($missing -join ', ')] unlisted=[$($unlisted -join ', ')]" +
           " duplicated=[$((@($dupPinned) + @($dupRan) | Select-Object -Unique) -join ', ')] list=$ScenarioList")
    }
    else { Say "G10 scenario-list: PASS pinned=$($pinned.Count) sha256=$listSha" }
  }
  Say "G10 harness: sources=$($sources.Count) sha256=$harnessSha dir=$HarnessDir child=$([Math]::Round($clock.Elapsed.TotalSeconds, 1))s"
  $verdict = if ($failed -gt 0) { 'FAIL' } elseif ($OnlyIds.Count -gt 0) { 'PARTIAL' } else { 'PASS' }
  Say ("G10: $verdict scenarios=$($scen.Count) checks=$checks" + $(if ($failed -gt 0) { " failed=$failed" } else { '' }))
  [IO.File]::WriteAllLines((Join-Path $ReportDir 'G10.txt'), [string[]]$out)
  if ($failed -gt 0) { exit 1 } else { exit 0 }
} catch {
  $e = $_.Exception; while ($e -is [Reflection.TargetInvocationException] -and $e.InnerException) { $e = $e.InnerException }
  Say "G10 ERROR: $($e.Message)"
  if ($ReportDir -and (Test-Path -LiteralPath $ReportDir)) { try { [IO.File]::WriteAllLines((Join-Path $ReportDir 'G10.txt'), [string[]]$out) } catch {} }
  exit 2
}
