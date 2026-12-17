[CmdletBinding()]
param(
  # Output folder for patch-target-map.tsv and patch-target-map.md (outside the repository; B12 copies the reviewed result
  # to docs/). Must not exist or be empty.
  [Parameter(Mandatory)][string]$OutDir,
  # The repository whose build/ and docs/ data are read (default: this one).
  [string]$RepoRoot,
  # Optional: the HookHub install list of C runs (coremod/logs/twincells-hookhub-install.tsv, COOP_PROBE=1). Each item is a
  # path (run id "-"), "<run id>=<path>" or "@<manifest>" (a file of "<run id>=<path>" lines). M1 B12b: a run id of the form
  # "<row>/<role>" (role host or client) names the P1 row and role; the install-list check runs once per run.
  [string[]]$InstallList = @(),
  # Optional, with -InstallList (M1 B12a): the same run's TwinCells log; a module that its "[TwinCells.Modules] <Part> switched
  # off by", "<Part> not built", "<Part> <ver> failed:" or "<Part> failed at game init:" line names was off or failed in that
  # run, so its targets are excused from the install-list check (migration design section 6, last check). Items as -InstallList,
  # matched to an install list by run id.
  [string[]]$ModuleLog = @(),
  # Optional, with -InstallList (M1 B12b, gap G12-B12b-4): the same run's environment, either the harness's env.json (the
  # role's "launch.<role>" block, else "effective") or "NAME=value" lines. An env:<VAR>=<v> reason of build/not-installed.tsv
  # excuses an absence only in a run whose environment sets VAR to v. Items as -InstallList.
  [string[]]$RunEnv = @(),
  # M1 exit mode (migration design 4.1 row B12; batch B12a): a part that is not built is a problem, never pending. Without it a
  # pending part is a problem as soon as all 30 module numbers are built (a misspelt part then cannot hide as pending).
  [switch]$M1Exit,
  # Optional (M1 B12b): the counter tables of the P1 C rows, each "<row id>[/<role>]=<path to twincells-counters.tsv>" or
  # "@<manifest>". The digest of what they hold is written to -OutDir as p1-counters.tsv.
  [string[]]$CounterTables = @(),
  # Optional (M1 B12b), instead of -CounterTables: a digest written by -CounterTables (docs/p1-counters.tsv, committed).
  [string]$CounterDigest,
  # Allow the frozen M1 P1 digest only for the offline structural map. New digests always use the strict checks.
  [switch]$HistoricalDigest,
  # Optional (M1 B12b): R evidence of P2/P3 and the r4 receipt, a TSV "part<TAB>counter key<TAB>row<TAB>line[<TAB>source]"
  # (D-M1-20; docs/r-evidence.tsv). The counter key is the key text of twincells-counters.tsv.
  [string]$REvidence
)
# The patch-target map generator (migration design section 6; skeleton of batch M1 B3c, statuses of batch B12, P1 checks of
# B12b). Offline and read-only on its inputs; writes only -OutDir. It joins, per (normalised target key, part, sub-feature):
#   1. build/patch-targets.txt and build/patch-methods.tsv (gate G-PATCH, build half): every install with its counter slots;
#   2. build/subfeatures.tsv: the sub-feature of each counted method (a reverse-patch stand-in takes the sub-feature of its
#      part's other patches on the same target);
#   3. the install lists of C runs (-InstallList): what was really installed (late, adopted, native);
#   4. build/not-installed.tsv: build-list targets absent from a correct install list by design, with the reason;
#   5. build/worker-targets.tsv: part 18's patches, one map row per worker-targets row (S1-S13 game process, W1-W4 worker);
#   6. docs/rewrite-targets.tsv: rewrite id, milestone, target key, optional part and sub-feature, planned status;
#   7. docs/retirement.tsv: (part, sub-feature) -> default status and milestone;
#   8. build/legacy-pins.tsv: relied-on, replica and twin bodies ("review on edit");
#   9. the counter tables of the P1 rows (-CounterTables, or their digest -CounterDigest) and the R evidence (-REvidence,
#      D-M1-20): FIRST FULL C PASS (P1), batch B12b.
# Statuses. The default of a patch is its retirement.tsv row, rendered "absorbed in <m>", "deleted in <m>" or "kept until
# <m>". Rewrite rows match a patch when the target is equal and the row's part and sub-feature are '-' or equal; per
# rewrite the most specific matching row counts (sub-feature > part > target only). A rewrite overrides the default only when
# its milestone is earlier than the patch's retirement milestone (a later rewrite finds the patch gone; a rewrite at the
# same milestone is the retirement itself). The overriding rewrites are written in milestone order before the default:
# "must still fire (M2a-x); then absorbed in M4". "must still fire" on a transpiler becomes "transpiler match (<expected>)"
# (PLAN 9 rule 2). Part 18's rows say "no counter in M1 (worker-made; two-PC rows, M7)" (D-M1-24); relied-on, replica and
# twin pins say "review on edit". Without docs/retirement.tsv (before B12) every status is "status pending (B12)"; since the
# B12a fixes that is a problem once all 30 module numbers are built or with -M1Exit (checks below).
# Counter keys (M1 B12b): the counterKey column lists slot/sub of the patch's own counter on its target (a multi-target
# method's per-target sub-slot, not its direct row); a transpiler's are the build/transpilers.tsv helpers it calls on that
# target. The counter of a P1 run is the twincells-counters.tsv row of the same key text ("<Part>/<kind>/<target>/<method>")
# and sub; counterRows lists the P1 rows (any role) where it advanced, as "<n>/<rows>: <row>,..." ("<n>/<n>: all" when it advanced in every row).
# Checks (the script fails on any):
#   built now:  a patch without a status (no retirement.tsv row); a counted method without a subfeatures.tsv row; a
#               retirement.tsv row that is malformed, duplicated or names no sub-feature of a built part, or a sub-feature
#               without a row; a rewrite-targets.tsv row that is malformed, matches no patch (a plan correction must say
#               "no patch") or says "no patch" where a patch sits (a stale correction), or is ambiguous within its rewrite;
#               a rewrite that absorbs or deletes a patch before its retirement milestone (retirement.tsv disagrees);
#               M1 B12a (B12-pre review): a rewrite at the same milestone as a patch's retirement is the retirement itself,
#               so it must say the same thing: a same-milestone row (the most specific of its rewrite) whose status is
#               "must still fire", "transpiler match", or the other one of absorbed / deleted, fails (it would otherwise be
#               dropped silently, as the target-only "must still fire" of M2a-receive-backpressure was for CSF #114); a
#               part whose number is a built module folder under another name (a misspelt ModuleId) is malformed, not
#               pending;
#               M1 B12a fixes, round 1: a most specific row that names a part (or a sub-feature) and says "must still fire"
#               or "transpiler match" at a milestone after the patch's retirement milestone fails (the patch is gone by then,
#               so the obligation would be dropped silently; a target-only row may outlive some of its patches); a "kept"
#               retirement names R-final (where parts/ is emptied); with -M1Exit or once all 30 module numbers are built, a
#               missing docs/retirement.tsv or docs/rewrite-targets.tsv is a problem (every status would read "status
#               pending (B12)", or no rewrite would be joined);
#               M1 B12b (gap G12-B12b-3): with -M1Exit or once all 30 are built, docs/rewrite-targets.tsv must hold a data row
#               of each of the 17 rewrites of the M1 exit map ($ExitRewrites) and, with -M1Exit, at least one "no patch"
#               plan correction (an emptied or comments-only file fails);
#   pending:    a part with rows but no build rows is pending; that is a problem with -M1Exit or once all 30 module
#               numbers are built (M1 B12a);
#   not-installed (M1 B12b, gap G12-B12b-4): an env:<VAR>=<v> reason whose VAR is no switch name of docs/switches.md (its
#               table is pinned to SwitchTable.Describe() by SwitchesDocTests); docs/switches.md is required with -M1Exit
#               or once all 30 are built; a reason other than env:, role:, process:worker, physical-pad, no-row-yet, post-p1
#               and profile:hp=1 / profile:dmg=1 (31-Difficulty only);
#   -InstallList: per run, a build-list target the install list does not show in state "installed" (column 8; undone,
#               takenOver, rolledBack and rollbackFailed records do not count, M1 B12a) and that no not-installed.tsv
#               reason excuses in that run: env:<VAR>=<v> only when the run's -RunEnv sets VAR=v (M1 B12b; without
#               -RunEnv no env: reason holds), role:<r> only in a run of the other role, process:worker only for
#               worker-process rows; physical-pad and no-row-yet excuse a zero counter, never a missing install (gaps
#               G4-B12-2, G7-B12-2), unless -ModuleLog names its module off, not built or failed in that run (M1 B12a);
#               M1 B12b: a target shown installed in a run whose environment holds its env: reason (a stale reason);
#               M2: ready DualSense evidence requires each applicable late Pad hook (1=triggers, 2=motors).
#               Pending or failed installation evidence fails validation, even after cleanup.
#   counters (M1 B12b, with -CounterTables or -CounterDigest): post-p1 marks a new M2 DualSense counter absent from the
#               archived M1 digest. Fresh counter tables must have every key. A "must still fire" row whose counter is 0 in every P1 row
#               and that has no physical-pad or no-row-yet reason (G12-B12b-1, -2); a no-row-yet reason on a row whose
#               counter advanced (stale); a counter key of the build that no P1 table holds;
#   parity (M1 B12b, with -REvidence and counters): a row whose C counter is 0 in every P1 row while its R evidence says
#               "fired" in a row that P1 ran too (D-M1-20); an R evidence row whose part and counter key match no map row.
# A row of a part that is not built in this tree (no build/patch-targets.txt row, e.g. part 20 before B11) is reported as
# pending; it fails only under the pending rule above.
# Output: patch-target-map.tsv (columns below), patch-target-map.md (grouped by the milestone of the first obligation, then
# by part), p1-counters.tsv with -CounterTables, the problems, one "checks:" line and one verdict line
#   gen-patch-target-map: OK|FAIL rows=<n> installs=<n> notInstalled=<n> worker=<n> reliedOn=<n> statuses=<n>/<n>
#     retirement=<n> rewrites=<n> corrections=<n> counterRuns=<n> rEvidence=<n> pendingParts=<n> problems=<n>
# Exit code 0 = OK, 1 = a check failed, 2 = error.
$ErrorActionPreference = 'Stop'
$Repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$Columns = @('part', 'subFeature', 'kind', 'target', 'patchMethod', 'ownerPriority', 'counterKey', 'transpiler', 'status', 'retirement', 'rewrites', 'notInstalledReason', 'counterRows', 'rEvidence', 'note')
$Order = @{ 'M2a' = 1; 'M2b' = 2; 'M3' = 3; 'M4' = 4; 'M5' = 5; 'M6' = 6; 'M7' = 7; 'R-id' = 8; 'R-net' = 9; 'R-mob' = 10; 'R-level' = 11; 'R-interaction' = 12; 'R-weapon' = 13; 'R-final' = 14 }
$RetireStatuses = @('absorbed', 'deleted', 'kept')
$RewriteStatuses = @('must still fire', 'transpiler match', 'absorbed', 'deleted', 'review on edit', 're-checked', 'no patch')
$Part18Status = 'no counter in M1 (worker-made; two-PC rows, M7)'
# M1 B12b (gap G12-B12b-3): the rewrites of the M1 exit map (PLAN 9.1 with the corrections of migration design 2.4, and the two
# rewrites PLAN 9's table names, B12pre-2); each needs at least one data row of docs/rewrite-targets.tsv at the M1 exit
$ExitRewrites = @('M2a-frame-scheduler', 'M2a-player-registry', 'M2a-position-gate', 'M2a-message-registry', 'M2a-receive-backpressure', 'M2a-breadcrumbs',
  'M2b-mob-hygiene', 'M2b-handleline-ordinal', 'M2b-direct-edits', 'M3-remote-intent-applier', 'M3-apply-host-death', 'M3-client-consume-peek',
  'M4-exit-rendezvous', 'M4-deaths-held', 'M4-life-state', 'M5-menu-hud', 'M6-handshake-admission')
$ReasonRx = '^(env:[A-Z][A-Z0-9_]*=\S+|role:host|role:client|process:worker|physical-pad|no-row-yet|post-p1|profile:(hp|dmg)=1)$'
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  if (-not $RepoRoot) { $RepoRoot = $Repo }
  foreach ($p in @($OutDir, $RepoRoot, $REvidence, $CounterDigest) + @($InstallList) + @($ModuleLog) + @($RunEnv) + @($CounterTables)) { if ($p -and $p -match '-Audit-(Host|Client)') { throw "audit pair path refused: $p" } }
  if ($ModuleLog.Count -gt 0 -and $InstallList.Count -eq 0) { throw '-ModuleLog belongs to the run of -InstallList' }
  if ($RunEnv.Count -gt 0 -and $InstallList.Count -eq 0) { throw '-RunEnv belongs to the run of -InstallList' }
  $usingM1Archive = $false
  if ($HistoricalDigest) {
    if (!$CounterDigest -or $CounterTables.Count -or $InstallList.Count) { throw '-HistoricalDigest requires the archived P1 digest alone as C evidence' }
    $digest = [IO.File]::ReadAllText($CounterDigest).Replace("`r`n", "`n")
    $sha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($digest)))
    $usingM1Archive = $sha -ceq '7ADA9D03B557F441E092CA2F6777C770A6C889C26C1B27AEDADB2639802B6EEB'
  }
  if ($CounterTables.Count -gt 0 -and $CounterDigest) { throw '-CounterTables and -CounterDigest are two forms of the same input; give one' }
  $OutDir = [IO.Path]::GetFullPath($OutDir)
  if (($OutDir + '\').StartsWith($Repo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "-OutDir must lie outside the repository (B12 copies the reviewed map to docs/): $OutDir" }
  if ((Test-Path -LiteralPath $OutDir) -and @(Get-ChildItem -LiteralPath $OutDir -Force).Count -gt 0) { throw "-OutDir is not empty: $OutDir" }
  function Rows([string]$rel, [int]$min, [int]$max) {
    $p = Join-Path $RepoRoot $rel
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { return $null }
    $n = 0
    , @(foreach ($l in [IO.File]::ReadAllLines($p)) {
        $n++
        if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
        $c = $l.Split("`t")
        if ($c.Count -lt $min -or $c.Count -gt $max) { throw "$rel line $n has $($c.Count) columns ($min-$max expected)" }
        , $c
      })
  }
  # M1 B12b: run-keyed inputs ("<id>=<path>", "@<manifest>", or a bare path with run id "-")
  function Read-RunItems([string[]]$items, [string]$what) {
    $h = [ordered]@{}
    $flat = [Collections.Generic.List[string]]::new()
    foreach ($it in $items) {
      if (-not $it) { continue }
      if ($it.StartsWith('@')) { foreach ($l in [IO.File]::ReadAllLines($it.Substring(1))) { if ($l.Trim() -and -not $l.StartsWith('#')) { $flat.Add($l.Trim()) } } } else { $flat.Add($it) }
    }
    foreach ($it in $flat) {
      $eq = $it.IndexOf('=')
      if ($eq -gt 0 -and $it.Substring(0, $eq) -match '^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)?$') { $id = $it.Substring(0, $eq); $path = $it.Substring($eq + 1) } else { $id = '-'; $path = $it }
      if ($h.Contains($id)) { throw "$what`: run id '$id' given twice" }
      if ($path -match '-Audit-(Host|Client)') { throw "audit pair path refused: $path" }
      if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "$what`: not found: $path" }
      $h[$id] = $path
    }
    $h
  }
  function Read-PadCapability($caps, [string]$id, [string[]]$fields) {
    if ($caps.ContainsKey($id) -or $fields.Count -notin 2, 4 -or
        $fields[0] -cnotmatch '^[0-3]$' -or $fields[1] -cnotmatch '^[0-3]$') {
      throw "invalid or duplicate DualSense capability for run '$id'"
    }
    $active = [int]$fields[0]; $observed = [int]$fields[1]
    $detected = $active -bor $observed
    $state = 'Legacy'
    if ($fields.Count -eq 4) {
      if ($fields[2] -cnotmatch '^[0-3]$' -or $fields[3] -cnotin 'None', 'Pending', 'Ready', 'Failed') {
        throw "invalid DualSense install evidence for run '$id'"
      }
      $detected = [int]$fields[2]; $state = $fields[3]
      if ((($active -bor $observed) -band $detected) -ne ($active -bor $observed) -or
          ($state -eq 'None' -and $detected -ne 0) -or
          ($state -eq 'Pending' -and $detected -eq 0) -or
          ($state -eq 'Ready' -and ($observed -eq 0 -or ($active -band $observed) -ne $active))) {
        throw "inconsistent DualSense install evidence for run '$id'"
      }
    }
    $caps[$id] = @{ Active = $active; Observed = $observed; Detected = $detected; State = $state; Text = $fields -join "`t" }
  }
  $targets = Rows 'build\patch-targets.txt' 9 9; if ($null -eq $targets) { $targets = @() }
  $methods = Rows 'build\patch-methods.tsv' 6 6; if ($null -eq $methods) { $methods = @() }
  $subs = Rows 'build\subfeatures.tsv' 4 5; if ($null -eq $subs) { throw 'build/subfeatures.tsv is missing' }
  $notInst = Rows 'build\not-installed.tsv' 3 4; if ($null -eq $notInst) { throw 'build/not-installed.tsv is missing' }
  $pins = Rows 'build\legacy-pins.tsv' 4 6; if ($null -eq $pins) { throw 'build/legacy-pins.tsv is missing' }
  $transp = Rows 'build\transpilers.tsv' 7 8; if ($null -eq $transp) { throw 'build/transpilers.tsv is missing' }
  $worker = Rows 'build\worker-targets.tsv' 13 14; if ($null -eq $worker) { $worker = @() }
  $rewrite = Rows 'docs\rewrite-targets.tsv' 7 8
  $retire = Rows 'docs\retirement.tsv' 5 6
  # M1 B12b: the switch names of docs/switches.md (first column of its tables, in backticks)
  $switchNames = $null
  $swPath = Join-Path $RepoRoot 'docs\switches.md'
  if (Test-Path -LiteralPath $swPath -PathType Leaf) {
    $switchNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($l in [IO.File]::ReadAllLines($swPath)) { $m = [regex]::Match($l, '^\| `([A-Z][A-Z0-9_]*)` \|'); if ($m.Success) { [void]$switchNames.Add($m.Groups[1].Value) } }
  }
  $installRuns = Read-RunItems $InstallList '-InstallList'
  $logRuns = Read-RunItems $ModuleLog '-ModuleLog'
  $envRuns = Read-RunItems $RunEnv '-RunEnv'
  foreach ($id in @($logRuns.Keys) + @($envRuns.Keys)) { if (-not $installRuns.Contains($id)) { throw "run '$id' of -ModuleLog/-RunEnv has no -InstallList" } }
  $install = [ordered]@{}; $installCaps = @{}; $padInstalls = @{}
  $padHeader = "# dualsense`t"
  foreach ($id in $installRuns.Keys) {
    $set = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $padInstalls[$id] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($l in [IO.File]::ReadAllLines($installRuns[$id])) {
      if ($l.StartsWith($padHeader)) {
        Read-PadCapability $installCaps $id ($l.Substring($padHeader.Length).Split("`t"))
      }
      if (-not $l -or $l.StartsWith('#')) { continue }
      $c = $l.Split("`t")
      $nn = 0
      if ($c.Count -ge 8 -and $c[7] -eq 'installed' -and [int]::TryParse($c[0], [ref]$nn)) {
        [void]$set.Add("$nn|$($c[4])")
        if ($nn -eq 27) { [void]$padInstalls[$id].Add("$($c[4])|$($c[5])") }
      }
    }
    $install[$id] = $set
  }
  # M1 B12a: the modules the run's log names off, not built or failed (the module line grammar, docs/log-grammar.tsv
  # modules.off, modules.not-built, modules.failed*, modules.gameinit-failed*), by their Part name
  $offModules = @{}
  $difficultyProfiles = @{}
  foreach ($id in $logRuns.Keys) {
    $set = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($l in [IO.File]::ReadAllLines($logRuns[$id])) {
      $m = [regex]::Match($l, '\[TwinCells\.Modules\] (?<p>[A-Za-z0-9]+) (switched off by |not built$|\S+ failed: |failed at game init: )')
      if ($m.Success) { [void]$set.Add($m.Groups['p'].Value) }
      $profile = [regex]::Match($l, '\[Difficulty\] run=(Easy|Normal|Hard) mode=0 hp=([0-9.]+) dmg=([0-9.]+) source=\w+ role=(host|client) hooks=\d+\b')
      if ($profile.Success) { $difficultyProfiles[$id] = @{ hp = $profile.Groups[2].Value; dmg = $profile.Groups[3].Value } }
    }
    $offModules[$id] = $set
  }
  # M1 B12b: the run's environment (env.json: launch.<role>, else effective, else the object itself; or NAME=value lines)
  $runEnvs = @{}
  foreach ($id in $envRuns.Keys) {
    $p = $envRuns[$id]; $text = [IO.File]::ReadAllText($p); $em = @{}
    if ($text.TrimStart().StartsWith('{')) {
      $j = $text | ConvertFrom-Json
      $role = if ($id.Contains('/')) { $id.Substring($id.LastIndexOf('/') + 1) } else { $null }
      $blk = if ($role -and $j.launch -and $j.launch.$role) { $j.launch.$role } elseif ($j.effective) { $j.effective } else { $j }
      foreach ($pr in $blk.PSObject.Properties) { $em[$pr.Name] = [string]$pr.Value }
    } else {
      foreach ($l in [IO.File]::ReadAllLines($p)) { if (-not $l.Trim() -or $l.StartsWith('#')) { continue }; $i = $l.IndexOf('='); if ($i -gt 0) { $em[$l.Substring(0, $i).Trim()] = $l.Substring($i + 1).Trim() } }
    }
    $runEnvs[$id] = $em
  }
  # M1 B12b: the P1 counters, from the raw tables (and their digest written to -OutDir) or from a digest
  $counterRuns = [Collections.Generic.List[string]]::new()
  $counterSha = @{}; $counterCaps = @{}; $padKeysByRun = @{}
  $archivedM1 = $false
  $adv = @{}; $seenKey = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  if ($CounterTables.Count -gt 0) {
    $ct = Read-RunItems $CounterTables '-CounterTables'
    foreach ($id in $ct.Keys) {
      if ($id -eq '-') { throw '-CounterTables needs "<row id>[/<role>]=<path>" items (a bare path names no row)' }
      $counterRuns.Add($id); $counterSha[$id] = (Get-FileHash -LiteralPath $ct[$id] -Algorithm SHA256).Hash
      $padKeysByRun[$id] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
      $n = 0
      foreach ($l in [IO.File]::ReadAllLines($ct[$id])) {
        $n++
        if ($l.StartsWith($padHeader)) {
          Read-PadCapability $counterCaps $id ($l.Substring($padHeader.Length).Split("`t"))
        }
        if (-not $l -or $l.StartsWith('#')) { continue }
        $c = $l.Split("`t")
        if ($c.Count -ne 4) { throw "$($ct[$id]) line $n has $($c.Count) columns (key, slot, sub, hits expected)" }
        $k = "$($c[0])|$($c[2])"; [void]$seenKey.Add($k)
        if ($c[0] -clike 'CoopPadFix/*/DualSenseHooks::*') { [void]$padKeysByRun[$id].Add($k) }
        $hits = 0L; if (-not [long]::TryParse($c[3], [ref]$hits)) { throw "$($ct[$id]) line $n`: hits '$($c[3])' is no number" }
        if ($hits -gt 0) { if (-not $adv.ContainsKey($k)) { $adv[$k] = [Collections.Generic.List[string]]::new() }; $adv[$k].Add($id) }
      }
    }
  } elseif ($CounterDigest) {
    if (-not (Test-Path -LiteralPath $CounterDigest -PathType Leaf)) { throw "-CounterDigest not found: $CounterDigest" }
    $digestLines = [IO.File]::ReadAllLines($CounterDigest)
    # Only the frozen M1 evidence has the smaller counter schema. Ignore checkout line endings.
    $digestBytes = [Text.Encoding]::UTF8.GetBytes(($digestLines -join "`n") + "`n")
    $archivedM1 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($digestBytes)) -ceq
        '7ADA9D03B557F441E092CA2F6777C770A6C889C26C1B27AEDADB2639802B6EEB'
    $n = 0
    foreach ($l in $digestLines) {
      $n++
      if (-not $l -or $l.StartsWith('#')) { continue }
      $c = $l.Split("`t")
      if ($c[0] -eq 'run' -and $c.Count -eq 3) { $counterRuns.Add($c[1]); $counterSha[$c[1]] = $c[2]; continue }
      if ($c[0] -ceq 'dualsense' -and $c.Count -ge 3 -and $counterSha.ContainsKey($c[1])) {
        Read-PadCapability $counterCaps $c[1] $c[2..($c.Count - 1)]; continue
      }
      if ($c[0] -eq 'key' -and $c.Count -eq 4) {
        $k = "$($c[1])|$($c[2])"; [void]$seenKey.Add($k)
        if ($c[3] -eq '*') { $adv[$k] = [Collections.Generic.List[string]]::new(); foreach ($r in $counterRuns) { $adv[$k].Add($r) } }
        elseif ($c[3] -ne '-') { $adv[$k] = [Collections.Generic.List[string]]::new(); foreach ($r in $c[3].Split(',')) { if (-not $counterSha.ContainsKey($r)) { throw "-CounterDigest line $n names run '$r' before (or without) its run line" }; $adv[$k].Add($r) } }
        continue
      }
      throw "-CounterDigest line $n is not a valid run, key or DualSense capability row"
    }
    if ($counterRuns.Count -eq 0) { throw "-CounterDigest names no run: $CounterDigest" }
  }
  $counterRows = @($counterRuns | ForEach-Object { if ($_.Contains('/')) { $_.Substring(0, $_.LastIndexOf('/')) } else { $_ } } | Sort-Object -Unique)
  $haveCounters = $counterRuns.Count -gt 0
  $motorRuns = @($counterRuns | Where-Object { !$counterCaps.ContainsKey($_) -or ($counterCaps[$_].Observed -band 2) })
  # M1 B12b: the R evidence (D-M1-20)
  $rev = @{}; $revRows = 0
  if ($REvidence) {
    if (-not (Test-Path -LiteralPath $REvidence -PathType Leaf)) { throw "-REvidence not found: $REvidence" }
    $n = 0
    foreach ($l in [IO.File]::ReadAllLines($REvidence)) {
      $n++
      if (-not $l.Trim() -or $l.StartsWith('#') -or $l.StartsWith("part`tcounterKey`t")) { continue }
      $c = $l.Split("`t")
      if ($c.Count -lt 4 -or $c.Count -gt 5) { throw "-REvidence line $n has $($c.Count) columns (part, counter key, row, line, [source] expected)" }
      $k = "$($c[0])|$($c[1])"
      if (-not $rev.ContainsKey($k)) { $rev[$k] = [Collections.Generic.List[object]]::new() }
      $rev[$k].Add([pscustomobject]@{ Row = $c[2]; Line = $c[3]; Source = $(if ($c.Count -gt 4) { $c[4] } else { '-' }); FileLine = $n })
      $revRows++
    }
  }
} catch { Write-Host "gen-patch-target-map ERROR: $($_.Exception.Message)"; exit 2 }
# The Part names of the 30 module folders (the module line's {Part}; the Alpha2 part names, src/Platform/ModuleTable.cs and
# build/gates/G6.ps1 ContainedParts), for -ModuleLog and the counter key text
$PartNames = @{
  '01' = 'CoopCorpseRotationFix'; '02' = 'CoopDeadCameraFix'; '03' = 'CoopDiag'; '04' = 'CoopDialogPresenceFix'; '05' = 'CoopDownedAnchorFix'
  '06' = 'CoopFlintFix'; '07' = 'CoopFrameFix'; '08' = 'CoopInventoryFix'; '09' = 'CoopLoadFix'; '10' = 'CoopLobby'; '11' = 'CoopMobRegistrationFix'
  '12' = 'CoopNetworkFixes'; '13' = 'CoopPerfFix'; '14' = 'CoopReviveFix'; '15' = 'CoopRuneDropFix'; '16' = 'CoopShrineDeathFix'; '17' = 'CoopShrineFix'
  '18' = 'CoopSteamInviteFix'; '19' = 'CoopSyncFixes'; '20' = 'CoopOpt'; '21' = 'CoopBossOutroFix'; '22' = 'CoopBossTargetFix'
  '23' = 'CoopBranchVisibilityFix'; '24' = 'CoopComboFix'; '25' = 'CoopDeathSoundFix'; '26' = 'CoopNameplateFix'; '27' = 'CoopPadFix'
  '28' = 'CoopPartyHud'; '29' = 'CoopReviveCostFix'; '30' = 'CoopTransitionGate'
  '31' = 'Difficulty'
}

$problems = [Collections.Generic.List[string]]::new()
$checks = [ordered]@{ 'subfeatures' = 0; 'status' = 0; 'retirement' = 0; 'rewrites' = 0; 'pending' = 0; 'not-installed' = 0; 'install-list' = 0; 'counters' = 0; 'parity' = 0 }
function Problem([string]$check, [string]$text) { $script:problems.Add("$check`: $text"); $script:checks[$check]++ }
$infos = [Collections.Generic.List[string]]::new()
$subIndex = @{}
foreach ($s in $subs) { $k = "$($s[0])|$($s[2])"; if ($subIndex.ContainsKey($k)) { $subIndex[$k] = $null } else { $subIndex[$k] = $s[3] } }
function Sub([string]$part, [string]$method) { $k = "$part|$method"; if ($subIndex.ContainsKey($k)) { $subIndex[$k] } else { $null } }
# legacy-pins.tsv names a member as ILTool prints it ("Type::Name|Ret(params)", primitives by short name); the map uses the
# target-key form of build/patch-targets.txt ("Type::Name(params)", System.* names).
function PinKey([string]$member) {
  $bar = $member.IndexOf('|'); if ($bar -lt 0) { return $member }
  $open = $member.IndexOf('(', $bar); if ($open -lt 0) { return $member.Substring(0, $bar) }
  $params = $member.Substring($open + 1, $member.LastIndexOf(')') - $open - 1)
  $params = [regex]::Replace($params, '(?<=^|[<,])(Void|Boolean|Byte|SByte|Char|Int16|UInt16|Int32|UInt32|Int64|UInt64|Single|Double|Decimal|String|Object|IntPtr|UIntPtr)(?=$|[&\[\*,>])', 'System.$1')
  $member.Substring(0, $bar) + '(' + $params + ')'
}
function Ord([string]$m) { if ($Order.ContainsKey($m)) { $Order[$m] } else { 99 } }
function Render([string]$status, [string]$m) { switch ($status) { 'absorbed' { "absorbed in $m" } 'deleted' { "deleted in $m" } 'kept' { "kept until $m" } 're-checked' { "re-checked in $m" } default { $status } } }
function RowOf([string]$run) { if ($run.Contains('/')) { $run.Substring(0, $run.LastIndexOf('/')) } else { $run } }
function RoleOf([string]$run) { if ($run.Contains('/')) { $run.Substring($run.LastIndexOf('/') + 1) } else { $null } }

# ---- the built parts and their sub-features
$builtParts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($t in $targets) { [void]$builtParts.Add($t[0]) }
if (@($worker).Count -gt 0) { [void]$builtParts.Add('18-SteamInvite') }
$subPairs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$partsWithSubs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($s in $subs) { [void]$subPairs.Add("$($s[0])|$($s[3])"); [void]$partsWithSubs.Add($s[0]) }
$pending = [Collections.Generic.SortedDictionary[string, int[]]]::new([StringComparer]::Ordinal)
function Pend([string]$part, [int]$i) { if (-not $script:pending.ContainsKey($part)) { $script:pending[$part] = @(0, 0) }; $script:pending[$part][$i]++ }
# M1 B12a (B12-pre review): the module number of each built part; a row whose part is not built but whose number is (a
# misspelt ModuleId, e.g. 19-SyncFix) is malformed, never pending
$builtNN = @{}
foreach ($p in $builtParts) { $builtNN[$p.Substring(0, 2)] = $p }
$allBuilt = @(1..30 | Where-Object { $builtNN.ContainsKey($_.ToString('00')) }).Count -eq 30
function Misnamed([string]$part) { $part -match '^\d\d-' -and -not $builtParts.Contains($part) -and $builtNN.ContainsKey($part.Substring(0, 2)) }
# M1 B12a fixes, round 1: at the M1 exit (and once every module is built) both docs/ files are required; without them every
# status reads "status pending (B12)" or no rewrite is joined, and no other gate reads docs/retirement.tsv
$exitRules = $M1Exit -or $allBuilt
$docsWhy = if ($M1Exit) { '-M1Exit' } else { 'all 30 module numbers are built' }
if ($exitRules) {
  if ($null -eq $retire) { Problem 'retirement' "docs/retirement.tsv is missing ($docsWhy): every patch needs its retirement status" }
  if ($null -eq $rewrite) { Problem 'rewrites' "docs/rewrite-targets.tsv is missing ($docsWhy): the rewrite obligations and plan corrections are not joined" }
  # M1 B12b (gap G12-B12b-3): an emptied or comments-only file, or one that lost a rewrite, no longer passes
  elseif (@($rewrite).Count -eq 0) { Problem 'rewrites' "docs/rewrite-targets.tsv has no data rows ($docsWhy): the rewrite obligations and plan corrections of the M1 exit map are gone" }
  else { foreach ($x in $ExitRewrites) { if (-not @($rewrite | Where-Object { $_[0] -eq $x }).Count) { Problem 'rewrites' "docs/rewrite-targets.tsv has no row of rewrite $x ($docsWhy; one of the $($ExitRewrites.Count) rewrites of the M1 exit map)" } } }
  if ($null -eq $switchNames) { Problem 'not-installed' "docs/switches.md is missing ($docsWhy): the env: reasons of build/not-installed.tsv cannot be checked against the switch names" }
}

# ---- build/not-installed.tsv reasons (M1 B12b, gap G12-B12b-4)
foreach ($n in $notInst) {
  if ($n[2] -notmatch $ReasonRx) { Problem 'not-installed' "$($n[0]) $($n[1]): reason '$($n[2])' is not env:<VAR>=<v>, role:host, role:client, process:worker, physical-pad, no-row-yet, post-p1 or profile:hp=1 / profile:dmg=1"; continue }
  if ($n[2] -like 'profile:*' -and $n[0] -ne '31-Difficulty') { Problem 'not-installed' "$($n[0]) $($n[1]): profile reasons apply to 31-Difficulty only"; continue }
  if ($n[2] -like 'env:*' -and $null -ne $switchNames) {
    $var = $n[2].Substring(4, $n[2].IndexOf('=') - 4)
    if (-not $switchNames.Contains($var)) { Problem 'not-installed' "$($n[0]) $($n[1]): env reason names $var, which is no switch name of docs/switches.md" }
  }
}

# ---- docs/retirement.tsv
$ret = @{}
if ($null -ne $retire) {
  foreach ($r in $retire) {
    $key = "$($r[0])|$($r[1])"
    if ($r[0] -notmatch '^\d\d-[A-Za-z]+$') { Problem 'retirement' "malformed part '$($r[0])'"; continue }
    if (Misnamed $r[0]) { Problem 'retirement' "malformed part '$($r[0])': module $($r[0].Substring(0, 2)) is built as $($builtNN[$r[0].Substring(0, 2)])"; continue }
    if ($ret.ContainsKey($key)) { Problem 'retirement' "duplicate row $($r[0]) $($r[1])"; continue }
    if ($RetireStatuses -notcontains $r[2]) { Problem 'retirement' "$($r[0]) $($r[1]): status '$($r[2])' is not one of $($RetireStatuses -join ', ')" }
    if (-not $Order.ContainsKey($r[3])) { Problem 'retirement' "$($r[0]) $($r[1]): milestone '$($r[3])' is unknown" }
    # M1 B12a fixes, round 1: "kept" means kept past Alpha3 until parts/ is emptied (R-final, the header of docs/retirement.tsv)
    if ($r[2] -eq 'kept' -and $r[3] -ne 'R-final') { Problem 'retirement' "$($r[0]) $($r[1]): status 'kept' needs milestone R-final (got '$($r[3])'; a patch retired earlier is absorbed or deleted there)" }
    $ret[$key] = $r
    if (-not $builtParts.Contains($r[0]) -and -not $partsWithSubs.Contains($r[0])) { Pend $r[0] 0; continue }
    if ($partsWithSubs.Contains($r[0])) { if (-not $subPairs.Contains($key)) { Problem 'retirement' "$($r[0]) $($r[1]): no such sub-feature in build/subfeatures.tsv" } }
    elseif ($r[1] -ne '-') { Problem 'retirement' "$($r[0]) has no build/subfeatures.tsv rows, so its one row needs sub-feature '-' (got '$($r[1])')" }
  }
  foreach ($k in $subPairs) { if (-not $ret.ContainsKey($k)) { Problem 'retirement' "no docs/retirement.tsv row for $($k.Replace('|', ' '))" } }
  foreach ($p in $builtParts) { if (-not $partsWithSubs.Contains($p) -and -not $ret.ContainsKey("$p|-")) { Problem 'retirement' "no docs/retirement.tsv row for $p -" } }
}

# ---- the entries of the map
# M1 B12b: the counter rows of each (part, target): the patch's own method on that target, and for a transpiler its helpers
$methodsAt = @{}
foreach ($m in $methods) { if ($m[3] -eq 'direct') { continue }; $k = "$($m[2])|$($m[5])"; if (-not $methodsAt.ContainsKey($k)) { $methodsAt[$k] = [Collections.Generic.List[object]]::new() }; $methodsAt[$k].Add($m) }
$entries = [Collections.Generic.List[object]]::new()
foreach ($t in $targets) {
  $part = $t[0]; $kind = $t[1]; $target = $t[2]; $method = $t[3]
  $sf = Sub $part $method
  if ($kind -eq 'reverse') {
    $sib = @($targets | Where-Object { $_[0] -eq $part -and $_[2] -eq $target -and $_[1] -ne 'reverse' } | ForEach-Object { Sub $part $_[3] } | Where-Object { $_ } | Sort-Object -Unique)
    $sf = if ($sib.Count -eq 1) { $sib[0] } else { '-' }
  } elseif ($null -eq $sf) { Problem 'subfeatures' "no subfeatures.tsv row: $part $method"; $sf = '?' }
  $tr = @($transp | Where-Object { $_[1] -eq $part -and $_[2] -eq $method -and $_[3] -eq $target })
  $helpers = @($tr | ForEach-Object { if ($_[6] -ne '-') { $_[6].Split(',') } })
  $own = @()
  if ($kind -ne 'reverse' -and $methodsAt.ContainsKey("$part|$target")) { $own = @($methodsAt["$part|$target"] | Where-Object { $_[4] -eq $method -or ($kind -eq 'transpiler' -and $helpers -contains $_[4]) }) }
  $keys = @($own | ForEach-Object { "$($_[0])/$($_[1])" })
  $texts = @($own | ForEach-Object { [pscustomobject]@{ Text = "$($PartNames[$part.Substring(0, 2)])/$($_[3])/$($_[5])/$($_[4])"; Sub = $_[1] } })
  $entries.Add([pscustomobject]@{ Part = $part; Sf = $sf; Kind = $kind; Target = $target; Method = $method; Owner = "$($t[4]) $($t[5]) $($t[6]) $($t[7])"
      CounterKey = ($keys -join ','); Counters = $texts; Transpiler = (($tr | ForEach-Object { "$($_[0]) $($_[4])" }) -join ','); Expected = $(if ($tr.Count -eq 1) { $tr[0][4] } else { '?' })
      Source = 'install'; Process = 'parent'; Reason = @(); Note = "site $($t[8])" })
}
foreach ($w in $worker) {
  $kinds = @(); $ms = @()
  foreach ($i in 8..11) { if ($w[$i] -ne '-') { $kinds += @('prefix', 'postfix', 'transpiler', 'finalizer')[$i - 8]; $ms += "SteamInviteRuntime::$($w[$i])" } }
  $tr = @($transp | Where-Object { $w[3] -ne '-' -and $_[0] -eq $w[3] })
  $entries.Add([pscustomobject]@{ Part = '18-SteamInvite'; Sf = '-'; Kind = ($kinds -join '+'); Target = $w[7]; Method = ($ms -join ','); Owner = $w[2]
      CounterKey = '-'; Counters = @(); Transpiler = (($tr | ForEach-Object { "$($_[0]) $($_[4]) $($_[5])" }) -join ','); Expected = $(if ($tr.Count -eq 1) { $tr[0][4] } else { '?' })
      Source = 'worker'; Process = $w[1]; Reason = @(); Note = "$($w[0]) ($($w[1]) process)" })
}
# not-installed.tsv reasons: process:worker belongs to the worker-process rows of part 18 only (gap G4-B12-2); every other
# reason to the install rows of its part and target. A reason that matches no row becomes a row of its own.
foreach ($n in $notInst) {
  $hit = @($entries | Where-Object { $_.Part -eq $n[0] -and $_.Target -eq $n[1] -and $_.Kind -ne 'reverse' -and $(if ($n[2] -eq 'process:worker') { $_.Process -eq 'worker' } else { $_.Source -eq 'install' }) })
  foreach ($e in $hit) { $e.Reason += $n[2] }
  if ($hit.Count -eq 0) {
    $entries.Add([pscustomobject]@{ Part = $n[0]; Sf = '-'; Kind = 'not-installed'; Target = $n[1]; Method = '-'; Owner = '-'; CounterKey = '-'; Counters = @(); Transpiler = '-'; Expected = '?'
        Source = 'notinstalled'; Process = '-'; Reason = @($n[2]); Note = $(if ($n.Count -gt 3) { $n[3] } else { '-' }) })
  }
}
foreach ($p in $pins | Where-Object { $_[0] -eq 'relied-on' -or $_[0] -eq 'replica' -or $_[0] -eq 'twin' }) {
  $entries.Add([pscustomobject]@{ Part = $p[1]; Sf = '-'; Kind = $p[0]; Target = (PinKey $p[2]); Method = '-'; Owner = '-'; CounterKey = '-'; Counters = @(); Transpiler = '-'; Expected = '?'
      Source = 'pin'; Process = '-'; Reason = @(); Note = $(if ($p.Count -gt 5) { $p[5] } else { '-' }) })
}

# ---- docs/rewrite-targets.tsv
$rw = [Collections.Generic.List[object]]::new()
$corrections = [Collections.Generic.List[object]]::new()
if ($null -ne $rewrite) {
  foreach ($r in $rewrite) {
    $o = [pscustomobject]@{ Id = $r[0]; M = $r[1]; Target = $r[2]; Part = $r[3]; Sf = $r[4]; Status = $r[5]; Source = $r[6]; Note = $(if ($r.Count -gt 7) { $r[7] } else { '' }) }
    $label = "$($o.Id) $($o.Target) $($o.Part) $($o.Sf)"
    if ($o.Id -notmatch '^(M[2-7][ab]?|R-[a-z]+)-[a-z0-9-]+$') { Problem 'rewrites' "malformed rewrite id: $label" }
    if (-not $Order.ContainsKey($o.M) -or -not $o.Id.StartsWith($o.M + '-')) { Problem 'rewrites' "milestone '$($o.M)' unknown or not the id's prefix: $label" }
    if ($RewriteStatuses -notcontains $o.Status) { Problem 'rewrites' "status '$($o.Status)' is not one of $($RewriteStatuses -join ', '): $label"; continue }
    if ($o.Part -ne '-' -and $o.Part -notmatch '^\d\d-[A-Za-z]+$') { Problem 'rewrites' "malformed part: $label"; continue }
    if ($o.Part -ne '-' -and (Misnamed $o.Part)) { Problem 'rewrites' "malformed part (module $($o.Part.Substring(0, 2)) is built as $($builtNN[$o.Part.Substring(0, 2)])): $label"; continue }
    if ($o.Sf -ne '-' -and $o.Part -eq '-') { Problem 'rewrites' "a sub-feature needs a part: $label"; continue }
    if ($o.Part -ne '-' -and -not $builtParts.Contains($o.Part)) { Pend $o.Part 1; continue }
    if ($o.Sf -ne '-' -and $partsWithSubs.Contains($o.Part) -and -not $subPairs.Contains("$($o.Part)|$($o.Sf)")) { Problem 'rewrites' "no such sub-feature in build/subfeatures.tsv: $label"; continue }
    $hits = @($entries | Where-Object { $_.Target -eq $o.Target -and ($o.Part -eq '-' -or $_.Part -eq $o.Part) -and ($o.Sf -eq '-' -or $_.Sf -eq $o.Sf) })
    if ($o.Status -eq 'no patch') {
      if ($hits.Count -gt 0) { Problem 'rewrites' "stale plan correction ('no patch', but $(($hits | ForEach-Object { "$($_.Part) $($_.Kind)" }) -join ', ') sits there): $label" } else { $corrections.Add($o) }
      continue
    }
    if ($o.Status -eq 'review on edit') { if (@($hits | Where-Object { $_.Source -eq 'pin' }).Count -eq 0) { Problem 'rewrites' "'review on edit' but no build/legacy-pins.tsv row matches (a plan correction must say 'no patch'): $label" } }
    elseif (@($hits | Where-Object { $_.Source -ne 'pin' }).Count -eq 0) { Problem 'rewrites' "the row matches no patch (a plan correction must say 'no patch'): $label" }
    $rw.Add($o)
  }
}
# M1 B12b (gap G12-B12b-3): at the M1 exit PLAN 9.1's plan corrections must be there
if ($M1Exit -and $null -ne $rewrite -and @($rewrite).Count -gt 0 -and $corrections.Count -eq 0) { Problem 'rewrites' "docs/rewrite-targets.tsv has no 'no patch' plan correction (-M1Exit: PLAN 9.1's corrections are part of the M1 exit map)" }

# ---- statuses
$statusDone = 0
$rows = [Collections.Generic.List[object]]::new()
foreach ($e in $entries) {
  # a pin has no sub-feature: every rewrite row of its target and part (or without a part) is listed with it
  $matched = @($rw | Where-Object { $_.Target -eq $e.Target -and ($_.Part -eq '-' -or $_.Part -eq $e.Part) -and ($_.Sf -eq '-' -or $_.Sf -eq $e.Sf -or $e.Source -eq 'pin') })
  $best = [Collections.Generic.List[object]]::new()
  foreach ($g in ($matched | Group-Object Id)) {
    $spec = @($g.Group | ForEach-Object { $(if ($_.Sf -ne '-') { 2 } elseif ($_.Part -ne '-') { 1 } else { 0 }) } | Measure-Object -Maximum).Maximum
    $top = @($g.Group | Where-Object { $(if ($_.Sf -ne '-') { 2 } elseif ($_.Part -ne '-') { 1 } else { 0 }) -eq $spec })
    if ($e.Source -ne 'pin' -and @($top | Select-Object -ExpandProperty Status -Unique).Count -gt 1) { Problem 'rewrites' "ambiguous rows of $($g.Name) for $($e.Part) $($e.Sf) on $($e.Target)" }
    $best.Add($top[0])
  }
  $ids = ($best | Sort-Object { Ord $_.M }, Id | ForEach-Object { $_.Id }) -join ','
  $retCol = '-'; $status = $null; $group = $null
  if ($e.Source -eq 'pin') { $status = 'review on edit'; $group = 'relied-on' }
  elseif ($null -eq $retire) { $status = 'status pending (B12)'; $group = 'pending' }
  else {
    $d = if ($e.Part -eq '18-SteamInvite' -or $e.Sf -eq '-') { $ret["$($e.Part)|-"] } else { $ret["$($e.Part)|$($e.Sf)"] }
    if ($null -eq $d -and $e.Kind -eq 'reverse') { $d = $ret["$($e.Part)|-"] }
    if ($null -eq $d) { Problem 'status' "no status (no docs/retirement.tsv row for $($e.Part) $($e.Sf)): $($e.Kind) on $($e.Target)"; $status = '?'; $group = '?' }
    else {
      $retCol = Render $d[2] $d[3]
      $apply = @($best | Where-Object { (Ord $_.M) -lt (Ord $d[3]) } | Sort-Object { Ord $_.M }, Id)
      foreach ($a in $apply | Where-Object { $_.Status -eq 'absorbed' -or $_.Status -eq 'deleted' }) {
        Problem 'rewrites' "$($a.Id) says '$($a.Status)' in $($a.M) for $($e.Part) $($e.Sf) on $($e.Target), before its retirement milestone $($d[3]) (docs/retirement.tsv)"
      }
      # M1 B12a (B12-pre review, CSF #114): a rewrite at the retirement milestone is the retirement itself, so its most specific
      # row must say the same status; a "must still fire" there (or absorbed against deleted) contradicts the retirement and
      # would otherwise vanish from the map. Part 18 (D-M1-24) and the relied-on statuses are not retirements.
      if ($e.Part -ne '18-SteamInvite') {
        foreach ($a in $best | Where-Object { (Ord $_.M) -eq (Ord $d[3]) -and $_.Status -ne 'review on edit' -and $_.Status -ne 're-checked' }) {
          if ($a.Status -ne $d[2]) { Problem 'rewrites' "$($a.Id) says '$($a.Status)' in $($a.M) for $($e.Part) $($e.Sf) on $($e.Target), where docs/retirement.tsv retires it ('$retCol'): a same-milestone rewrite is the retirement and must agree (write a more specific row of $($a.Id), or correct the retirement)" }
        }
        # M1 B12a fixes, round 1 (the mirror case): a most specific row that names this part (or its sub-feature) and keeps the
        # patch firing after its retirement milestone is an obligation the map would drop; a "kept" retirement has no later
        # milestone. A target-only row may outlive some of its patches (it speaks for whatever still sits there).
        if ($d[2] -ne 'kept') {
          foreach ($a in $best | Where-Object { (Ord $_.M) -gt (Ord $d[3]) -and $_.Part -ne '-' -and ($_.Status -eq 'must still fire' -or $_.Status -eq 'transpiler match') }) {
            Problem 'rewrites' "$($a.Id) says '$($a.Status)' in $($a.M) for $($e.Part) $($e.Sf) on $($e.Target), after docs/retirement.tsv retires it ('$retCol'): the obligation would be dropped (correct the retirement, or the row's milestone or part)"
          }
        }
      }
      $segs = [Collections.Generic.List[string]]::new(); $segIds = [Collections.Generic.List[string]]::new()
      foreach ($a in $apply) {
        $text = switch ($a.Status) {
          'must still fire' { if ($e.Kind -match 'transpiler') { "transpiler match ($($e.Expected))" } else { 'must still fire' } }
          'transpiler match' { "transpiler match ($($e.Expected))" }
          default { Render $a.Status $a.M }
        }
        if ($segs.Count -gt 0 -and $segs[$segs.Count - 1] -eq $text) { $segIds[$segIds.Count - 1] += ", $($a.Id)" } else { $segs.Add($text); $segIds.Add($a.Id) }
      }
      $parts = for ($i = 0; $i -lt $segs.Count; $i++) { "$($segs[$i]) ($($segIds[$i]))" }
      $terminal = $apply.Count -gt 0 -and ($apply[-1].Status -eq 'absorbed' -or $apply[-1].Status -eq 'deleted')
      $status = if ($apply.Count -eq 0) { $retCol } elseif ($terminal) { $parts -join '; ' } else { ($parts -join '; ') + "; then $retCol" }
      $group = if ($apply.Count -gt 0) { $apply[0].M } else { $d[3] }
      if ($e.Part -eq '18-SteamInvite') { $status = $Part18Status; $group = 'M7' }
      if ($e.Part -eq '31-Difficulty') { $status = 'lazy at run start'; $group = 'M2'; $retCol = 'kept' }
      $statusDone++
    }
  }
  # ---- M1 B12b: the P1 counters and the R evidence of this row
  $cRows = '-'; $rCol = '-'; $advRuns = $null
  $presenceTarget = $e.Target -ceq 'DeadCellsMultiplayerMod.ModEntry::PresentRemotePresence()' -and
    $e.Method -cin @('DialogPresencePatch::AfterFrame','CoopSyncFixes::TickCinematicPresentation')
  # A reviewed M2 hook is outside the schema of the archived M1 digest. Fresh counter tables still require every key.
  $isDualSense = $e.Part -eq '27-Pad' -and $e.Method -clike 'DualSenseHooks::*'
  $postP1 = $e.Reason -contains 'post-p1'
  if ($postP1 -and ($e.Part -ne '27-Pad' -or $e.Method -notlike 'DualSenseHooks::*')) {
    Problem 'counters' "post-p1 is reserved for the M2 DualSense installs: $($e.Part) $($e.Method) on $($e.Target)"
  }
  if ($usingM1Archive -and $e.Part -eq '31-Difficulty') {
    $cRows = 'pending: difficulty requires new P1'
  } elseif ($usingM1Archive -and $presenceTarget) {
    $cRows = 'pending: guarded presence requires new P1'
  } elseif ($usingM1Archive -and $e.Method -ceq 'CoopSyncFixes::PinGeneratedRouteSeed' -and
            $e.Target -ceq 'DeadCellsMultiplayerMod.GameDataSync::TryWaitApplyRemoteLevelPair(System.String,dc.libs.Rand,System.Int32,System.Int32)') {
    # The archived counter belongs to the old Seed wrapper, not this Pair call.
    $cRows = 'pending: eager route pair requires new P1'
  } elseif ($archivedM1 -and $postP1 -and @($e.Counters).Count -gt 0) {
    foreach ($c in $e.Counters) {
      if ($seenKey.Contains("$($c.Text)|$($c.Sub)")) {
        Problem 'counters' "post-p1 counter already exists in the archived digest: $($e.Part) $($c.Text)"
      }
    }
    $cRows = 'post-P1'
  } elseif ($haveCounters -and @($e.Counters).Count -gt 0) {
    $runsAdv = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($c in $e.Counters) {
      $k = "$($c.Text)|$($c.Sub)"
      if (-not $seenKey.Contains($k)) { Problem 'counters' "the counter $($c.Text) (sub $($c.Sub)) of $($e.Part) $($e.Kind) on $($e.Target) is in no P1 counter table (the tables are of another build?)" }
      elseif ($isDualSense) {
        foreach ($r in $padKeysByRun.Keys) {
          if (!$padKeysByRun[$r].Contains($k)) { Problem 'counters' "$r is missing DualSense counter $($c.Text) (sub $($c.Sub))" }
        }
      }
      if ($adv.ContainsKey($k)) { foreach ($r in $adv[$k]) { [void]$runsAdv.Add($r) } }
    }
    $advRuns = $runsAdv
    $advRowList = @($runsAdv | ForEach-Object { RowOf $_ } | Sort-Object -Unique)
    $cRows = "$($advRowList.Count)/$($counterRows.Count)$(if ($advRowList.Count -eq $counterRows.Count) { ': all' } elseif ($advRowList.Count) { ': ' + ($advRowList -join ',') } else { '' })"
  }
  $revHits = @()
  if ($REvidence -and $e.Source -eq 'install') {
    foreach ($c in $e.Counters) { $k = "$($e.Part)|$($c.Text)"; if ($rev.ContainsKey($k)) { $revHits += $rev[$k]; $rev[$k] | ForEach-Object { $_ | Add-Member -NotePropertyName Used -NotePropertyValue $true -Force } } }
    if ($revHits.Count -gt 0) {
      $rRowsAll = @($revHits | ForEach-Object { $_.Row } | Sort-Object -Unique)
      $first = $revHits[0]
      $line = if ($first.Line.Length -gt 140) { $first.Line.Substring(0, 140) + '...' } else { $first.Line }
      $rCol = "fired: $($first.Row): $line$(if ($rRowsAll.Count -gt 1) { " (+$($rRowsAll.Count - 1) row(s): $(@($rRowsAll | Where-Object { $_ -ne $first.Row }) -join ','))" })"
    } elseif (@($e.Counters).Count -gt 0) { $rCol = 'not observable' }
  }
  if ($null -ne $advRuns -and $e.Source -eq 'install' -and $e.Part -ne '18-SteamInvite') {
    $zero = $advRuns.Count -eq 0
    $excuse = @($e.Reason | Where-Object { $_ -eq 'physical-pad' -or $_ -eq 'no-row-yet' })
    if ($status -like '*must still fire*' -and $isDualSense -and $e.Method -ceq 'DualSenseHooks::AfterDowned') {
      if ($motorRuns.Count -gt 0 -and !@($motorRuns | Where-Object { $advRuns.Contains($_) }).Count) {
        Problem 'counters' "must still fire, but DualSense AfterDowned stayed 0 in every motor-capable run ($($motorRuns.Count) runs)"
      }
    } elseif (($presenceTarget -or $status -like '*must still fire*') -and $zero -and $excuse.Count -eq 0) { Problem 'counters' "must still fire, but the counter ($($e.CounterKey)) stayed 0 in every P1 row ($($counterRows.Count) rows) and no physical-pad or no-row-yet reason: $($e.Part) $($e.Sf) $($e.Kind) $($e.Method) on $($e.Target)" }
    if (-not $zero -and @($e.Reason | Where-Object { $_ -eq 'no-row-yet' }).Count) { Problem 'counters' "stale no-row-yet reason: the counter ($($e.CounterKey)) advanced in $(@($advRuns | ForEach-Object { RowOf $_ } | Sort-Object -Unique) -join ','): $($e.Part) $($e.Kind) $($e.Method) on $($e.Target)" }
    if ($zero -and $status -like '*transpiler match*') { $infos.Add("transpiler match with a zero helper counter in every P1 row (no failure; the match is the HookHub install line's sites=n/n): $($e.Part) $($e.Method) on $($e.Target) ($(if ($e.CounterKey) { $e.CounterKey } else { 'no helper' }))") }
    if ($zero -and $revHits.Count -gt 0) {
      $same = @($revHits | Where-Object { $counterRows -contains $_.Row })
      if ($same.Count -gt 0) { Problem 'parity' "C counter ($($e.CounterKey)) 0 in every P1 row while R fired in the same row $($same[0].Row) ($($same[0].Source)): $($e.Part) $($e.Kind) $($e.Method) on $($e.Target)" }
      else { $infos.Add("R fired only in rows P1 did not run ($(@($revHits | ForEach-Object { $_.Row } | Sort-Object -Unique) -join ',')), C counter 0 in every P1 row: $($e.Part) $($e.Method) on $($e.Target)") }
    }
  }
  $rows.Add([pscustomobject]@{ Group = $group; Cells = @($e.Part, $e.Sf, $e.Kind, $e.Target, $e.Method, $e.Owner, $(if ($e.CounterKey) { $e.CounterKey } else { '-' }), $(if ($e.Transpiler) { $e.Transpiler } else { '-' }), $status, $retCol, $(if ($ids) { $ids } else { '-' }), $(if ($e.Reason.Count -gt 0) { $e.Reason -join ',' } else { '-' }), $cRows, $rCol, $e.Note) })
}
# M1 B12b: every R evidence row must belong to a map row (a stale or misspelt counter key would otherwise vanish)
foreach ($k in $rev.Keys) { foreach ($x in $rev[$k]) { if (-not $x.PSObject.Properties['Used']) { Problem 'parity' "R evidence line $($x.FileLine) ($($k.Replace('|', ' ')), row $($x.Row)) matches no install row of the map" } } }

# ---- the install lists of C runs
$excusedByLog = 0; $excusedByEnv = 0; $excusedByRole = 0; $logRunsUsed = [Collections.Generic.HashSet[string]]::new()
$checked = @($entries | Where-Object { ($_.Source -eq 'install' -and $_.Kind -ne 'reverse') -or ($_.Source -eq 'worker' -and $_.Process -eq 'parent') })
function DualSenseLateMask($entry) {
  if ($entry.Part -ne '27-Pad' -or $entry.Method -cnotlike 'DualSenseHooks::*') { return 0 }
  switch ($entry.Sf) {
    'dualsense-bindings' { return 1 }
    'dualsense-triggers' { return 1 }
    'dualsense-vibration' { return 2 }
    'dualsense-lifecycle' {
      if ($entry.Method -cnotin @('DualSenseHooks::AfterBootInit', 'DualSenseHooks::AfterPadEnabled',
          'DualSenseHooks::AroundPadDisabled', 'DualSenseHooks::AroundExit')) { return 3 }
    }
  }
  return 0
}
function Check-PadEvidence([string]$check, [string]$prefix, $capability) {
  if ($null -eq $capability) { return }
  if ($capability.State -eq 'Failed') {
    Problem $check "$($prefix)DualSense hook installation failed (detected=$($capability.Detected))"
  } elseif ($capability.State -in 'Pending', 'Legacy') {
    Problem $check "$($prefix)DualSense installation evidence incomplete ($($capability.State)), detected=$($capability.Detected)"
  }
}
foreach ($run in $counterCaps.Keys) { Check-PadEvidence 'counters' "$($run): " $counterCaps[$run] }
foreach ($run in $install.Keys) {
  $set = $install[$run]; $role = RoleOf $run
  $off = if ($offModules.ContainsKey($run)) { $offModules[$run] } else { $null }
  $em = if ($runEnvs.ContainsKey($run)) { $runEnvs[$run] } else { $null }
  $pfx = if ($run -eq '-') { '' } else { "$run`: " }
  $padCap = $installCaps[$run]
  if ($counterRuns.Contains($run) -and $padCap.Text -cne $counterCaps[$run].Text) {
    Problem 'install-list' "$($pfx)DualSense evidence disagrees between install list and counter table"
  }
  Check-PadEvidence 'install-list' $pfx $padCap
  foreach ($e in $checked) {
    $nn = [int]$e.Part.Substring(0, 2)
    # M1 B12a: only a record in state "installed" (column 8) shows the install; an undone, taken-over or rolled-back record does not
    $seen = $set.Contains("$nn|$($e.Target)")
    # M1 B12b (gap G12-B12b-4): an env: reason holds only when the run's environment sets VAR=v
    $envHolds = @($e.Reason | Where-Object { $_ -like 'env:*' -and $null -ne $em -and $em[$_.Substring(4, $_.IndexOf('=') - 4)] -eq $_.Substring($_.IndexOf('=') + 1) })
    $roleHolds = @($e.Reason | Where-Object { $_ -like 'role:*' -and $role -and $_.Substring(5) -ne $role })
    $padMask = if ($null -ne $padCap) { DualSenseLateMask $e } else { 0 }
    if ($padMask -ne 0 -and $padCap.State -in 'Pending', 'Failed', 'Legacy') { continue }
    if ($null -ne $padCap -and $nn -eq 27 -and $e.Method -clike 'DualSenseHooks::*') {
      $seen = $padInstalls[$run].Contains("$($e.Target)|$($e.Method)")
    }
    $padAbsent = $padMask -ne 0 -and !($padCap.Active -band $padMask)
    $padRequired = $padMask -ne 0 -and !$padAbsent
    if ($seen) {
      if ($envHolds.Count -gt 0) { Problem 'install-list' "$($pfx)installed although its $($envHolds[0]) reason holds in this run (a stale not-installed.tsv reason): $($e.Part) $($e.Kind) $($e.Target)" }
      elseif ($padAbsent) { Problem 'install-list' "$($pfx)installed without its recorded DualSense capability: $($e.Part) $($e.Kind) $($e.Target)" }
      continue
    }
    if (!$padRequired) {
      if ($envHolds.Count -gt 0) { $excusedByEnv++; continue }
      if ($roleHolds.Count -gt 0) { $excusedByRole++; continue }
      # the difficulty profile excuse (31-Difficulty only; padRequired is never set outside part 27)
      if ($e.Part -eq '31-Difficulty') {
        $profile = $difficultyProfiles[$run]
        if ($null -ne $profile -and (($e.Reason -contains 'profile:hp=1' -and $profile.hp -eq '1') -or
            ($e.Reason -contains 'profile:dmg=1' -and $profile.dmg -eq '1'))) { continue }
      }
      if ($null -ne $off -and $off.Contains($PartNames[$e.Part.Substring(0, 2)])) { $script:excusedByLog++; [void]$logRunsUsed.Add($run); continue }
    }
    if ($padAbsent) { continue }
    $envNote = if (@($e.Reason | Where-Object { $_ -like 'env:*' }).Count) { " ($(@($e.Reason | Where-Object { $_ -like 'env:*' }) -join ',') does not hold$(if ($null -eq $em) { ': no -RunEnv for this run' } else { ' in this run' }))" } else { '' }
    Problem 'install-list' "$($pfx)not in the install list and no not-installed.tsv reason that excuses an install: $($e.Part) $($e.Kind) $($e.Target)$envNote"
  }
}
$allOff = [Collections.Generic.HashSet[string]]::new(); foreach ($r in $offModules.Keys) { foreach ($m in $offModules[$r]) { [void]$allOff.Add($m) } }
$excusedText = ''
if ($install.Count -eq 1 -and $logRuns.Count -gt 0) { $excusedText = " (excused by -ModuleLog: $excusedByLog target(s) of $($allOff.Count) module(s) off, not built or failed: $(@($allOff | Sort-Object) -join ', '))" }
elseif ($install.Count -gt 1) { $excusedText = " (runs=$($install.Count); excused by -ModuleLog: $excusedByLog target(s) in $($logRunsUsed.Count) run(s) of module(s) off, not built or failed: $(@($allOff | Sort-Object) -join ', '))" }
if ($excusedByEnv -gt 0 -or $excusedByRole -gt 0) { $excusedText += " (env: reasons held: $excusedByEnv; role: reasons held: $excusedByRole)" }

# ---- pending parts (M1 B12a): under -M1Exit, or once all 30 module numbers are built, a pending part is a problem
if ($exitRules) {
  foreach ($p in $pending.Keys) { Problem 'pending' "$p has docs/ rows but is not built ($(if ($M1Exit) { '-M1Exit' } else { 'all 30 module numbers are built, so it is no module folder' }))" }
}

# ---- output
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$inputsLine = if ($haveCounters -or $REvidence) { "# P1 counters: $(if ($haveCounters) { "$($counterRuns.Count) C role(s) in $($counterRows.Count) row(s)" } else { 'none' }); R evidence: $(if ($REvidence) { "$revRows line(s)" } else { 'none' }) (M1 B12b)." } else { '# P1 counters and R evidence: not given (the counterRows and rEvidence columns read -).' }
$header = @('# Patch-target map (migration design section 6). GENERATED by build/gen-patch-target-map.ps1 from build/ and docs/ data, the counter tables of the first full C pass (P1) and the R evidence of P2/P3 and r4 (D-M1-20).',
  $inputsLine,
  "# columns: $($Columns -join '<TAB>')")
[IO.File]::WriteAllLines((Join-Path $OutDir 'patch-target-map.tsv'), [string[]]($header + @($rows | ForEach-Object { $_.Cells -join "`t" })), [Text.UTF8Encoding]::new($false))
# the digest of the counter tables (M1 B12b): committed as docs/p1-counters.tsv, read back with -CounterDigest
if ($CounterTables.Count -gt 0 -and $checks['counters'] -eq 0) {
  $dg = [Collections.Generic.List[string]]::new()
  $dg.Add('# P1 counter digest (M1 B12b). GENERATED by build/gen-patch-target-map.ps1 -CounterTables from the twincells-counters.tsv of every fresh C role of pass P1; read with -CounterDigest.')
  $dg.Add("# run<TAB><row>/<role><TAB><SHA-256 of its twincells-counters.tsv>; key<TAB><counter key text><TAB><sub><TAB><runs where hits > 0: * = every run above, - = none>")
  foreach ($r in $counterRuns) { $dg.Add("run`t$r`t$($counterSha[$r])") }
  foreach ($r in $counterRuns) {
    if ($counterCaps.ContainsKey($r)) { $dg.Add("dualsense`t$r`t$($counterCaps[$r].Text)") }
  }
  foreach ($k in ($seenKey | Sort-Object)) { $bar = $k.LastIndexOf('|'); $dg.Add("key`t$($k.Substring(0, $bar))`t$($k.Substring($bar + 1))`t$(if (-not $adv.ContainsKey($k)) { '-' } elseif ($adv[$k].Count -eq $counterRuns.Count) { '*' } else { $adv[$k] -join ',' })") }
  [IO.File]::WriteAllLines((Join-Path $OutDir 'p1-counters.tsv'), [string[]]$dg, [Text.UTF8Encoding]::new($false))
}
$checkLine = 'checks: ' + (($checks.Keys | ForEach-Object {
        if ($_ -eq 'install-list' -and $install.Count -eq 0) { 'install-list=not run (needs -InstallList of a C run)' }
        elseif ($usingM1Archive -and $_ -in @('counters','parity') -and !$checks[$_]) { "$_=historical (guarded presence pending)" }
        elseif ($_ -eq 'counters' -and -not $haveCounters) { 'counters=needs P1 (-CounterTables or -CounterDigest)' }
        elseif ($_ -eq 'parity' -and -not ($haveCounters -and $REvidence)) { "parity=needs $(if (-not $haveCounters) { 'P1 counters and ' })R evidence (-REvidence)" }
        else { "$_=$(if ($checks[$_] -eq 0) { 'PASS' } else { "FAIL($($checks[$_]))" })$(if ($_ -eq 'install-list') { $excusedText } elseif ($_ -eq 'counters') { " (runs=$($counterRuns.Count) rows=$($counterRows.Count))" } elseif ($_ -eq 'parity') { " (R evidence lines=$revRows)" })" }
      }) -join ' ')
$md = [Collections.Generic.List[string]]::new()
$md.Add('# Patch-target map'); $md.Add('')
$md.Add("Generated by ``build/gen-patch-target-map.ps1`` (migration design section 6) from ``build/patch-targets.txt``, ``build/worker-targets.tsv``, ``build/not-installed.tsv``, ``build/legacy-pins.tsv``, ``docs/retirement.tsv`` and ``docs/rewrite-targets.tsv``$(if ($haveCounters) { ", the counters of $($counterRuns.Count) recorded C role(s) in $($counterRows.Count) P1 row(s)" })$(if ($REvidence) { " and $revRows R evidence line(s) (D-M1-20)" }). Rows: $($rows.Count). Grouped by the milestone of each patch's first obligation (the earliest rewrite that overrides its default, else its retirement), then by part. counterRows: the P1 rows where the counter advanced on C (``<n>/<rows>``; the .tsv lists them); rEvidence: ``fired`` with the R row and line, or ``not observable``.")
$md.Add(''); $md.Add($checkLine); $md.Add('')
function MdRow($cells) { '| ' + (($cells | ForEach-Object { ([string]$_).Replace('|', '\|') }) -join ' | ') + ' |' }
foreach ($g in ($rows | Group-Object Group | Sort-Object { $(if ($Order.ContainsKey($_.Name)) { $Order[$_.Name] } elseif ($_.Name -eq 'relied-on') { 50 } else { 60 }) })) {
  $md.Add("## $(if ($g.Name -eq 'relied-on') { 'Relied-on, replica and twin bodies (review on edit)' } elseif ($g.Name -eq 'M7' ) { 'M7 (part 18: no counter in M1, two-PC rows)' } else { $g.Name })"); $md.Add('')
  $md.Add('| ' + ($Columns -join ' | ') + ' |'); $md.Add('|' + (($Columns | ForEach-Object { '---' }) -join '|') + '|')
  foreach ($r in ($g.Group | Sort-Object { $_.Cells[0] }, { $_.Cells[3] }, { $_.Cells[4] })) {
    $cells = @($r.Cells)
    # the .md shows the count and at most three rows of the counter column
    if ($cells[12] -match '^(\d+/\d+): (.*)$') { $l = $Matches[2].Split(','); $cells[12] = "$($Matches[1]): $(@($l | Select-Object -First 3) -join ', ')$(if ($l.Count -gt 3) { ', ...' })" }
    $md.Add((MdRow $cells))
  }
  $md.Add('')
}
$md.Add('## Plan corrections (rewrite rows without a patch)'); $md.Add('')
$md.Add('| rewrite | milestone | target | part | source | note |'); $md.Add('|---|---|---|---|---|---|')
foreach ($c in $corrections) { $md.Add((MdRow @($c.Id, $c.M, $c.Target, $c.Part, $c.Source, $c.Note))) }
$md.Add('')
$pendingLines = @($pending.Keys | ForEach-Object { "$_ is not built in this tree: retirement rows=$($pending[$_][0]) rewrite rows=$($pending[$_][1]) (not joined, not checked)" })
if ($pendingLines.Count -gt 0) { $md.Add('## Pending (part not built in this tree)'); $md.Add(''); foreach ($p in $pendingLines) { $md.Add("- $p") }; $md.Add('') }
[IO.File]::WriteAllLines((Join-Path $OutDir 'patch-target-map.md'), [string[]]$md, [Text.UTF8Encoding]::new($false))
foreach ($p in $problems) { Write-Host "problem: $p" }
foreach ($p in $infos) { Write-Host "info: $p" }
foreach ($p in $pendingLines) { Write-Host "pending: $p" }
Write-Host "gen-patch-target-map $checkLine"
$verdict = if ($problems.Count -eq 0) { 'OK' } else { 'FAIL' }
$installs = @($targets).Count
Write-Host ("gen-patch-target-map: $verdict rows=$($rows.Count) installs=$installs notInstalled=$(@($notInst).Count) worker=$(@($worker).Count) reliedOn=$(@($pins).Count) statuses=$statusDone/$(@($entries | Where-Object { $_.Source -ne 'pin' }).Count) retirement=$(if ($null -eq $retire) { 0 } else { @($retire).Count }) rewrites=$($rw.Count) corrections=$($corrections.Count) counterRuns=$($counterRuns.Count) rEvidence=$revRows pendingParts=$($pending.Count) problems=$($problems.Count)")
if ($problems.Count -eq 0) { exit 0 } else { exit 1 }
