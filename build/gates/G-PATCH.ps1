[CmdletBinding()]
param(
  # The build output folder (build.ps1 -OutDir): mod/TwinCells/TwinCells.dll (and TwinCells.SteamWorker.dll from B4),
  # type-origin.tsv and build.json.
  [Parameter(Mandatory)][string]$Build,
  # Optional report folder (G-PATCH.txt). Outside the repository.
  [string]$ReportDir,
  # DCCM 35.13.5 refs: GameProxy.dll (the runtime-source pin) and the DCCM host DLLs. Default: build/local.json RefDir.
  [string]$RefDir,
  # The repository whose build/ data files are checked (default: this one). Test-GateNegatives passes seeded copies.
  [string]$RepoRoot,
  # M1 exit: every module folder built, transpilers=22 reported=14 selfAsserted=8.
  [switch]$M1Exit,
  # Tool mode: print the legacy-pins.tsv body hash of one member of the build's TwinCells.dll ("Type::Name|Sig" as ILTool
  # prints it) and exit; no verdict.
  [string]$PinHash
)
# Gate G-PATCH, build half (migration design section 3; batch M1 B3c). The parts pass inside build/build.ps1 is the first half
# (it extracts every HookHub install of parts/ under D-M1-23, inserts the counters and transpiler slots, and fails the build
# when build/patch-targets.txt or build/patch-methods.tsv differs from what it extracted, or a counted method has no
# build/subfeatures.tsv row). This script is the DLL side, on the build's binaries and the pinned DCCM refs
# (build/gates/GPatch.cs, System.Reflection.Metadata only): every target resolves to exactly one member with HookHub's
# rules and any access (typed keys, the parameterless "()" of gap G-B3-9, name-only "(*)", Nested, events), the DCCM
# targets against build/dccm-targets.txt and the pinned DCCM assemblies, the name-only HookHub.Method/Ctor sites of part
# types unique with any access (gap G-B3-9, DLL half), no direct Harmony/EventInfo/Hook_ install and no slot-less
# Matched(int) in part types, every counted method with its slot and its PatchCounters.Hit in the IL, the sub-feature rows,
# transpilers.tsv (form, rows against installs, the M1 exit counts), not-installed.tsv, legacy-pins.tsv (body hashes),
# manual-targets.tsv, the embedded build data equal to the committed files, and with -M1Exit notBuilt=0. M1 B12b: no-row-yet is a
# reason, an env: reason names a switch of docs/switches.md, -M1Exit needs a "no patch" row, and docs/patch-target-map.tsv equals
# a fresh generation (this script runs build/gen-patch-target-map.ps1 with docs/p1-counters.tsv and docs/r-evidence.tsv; "map"). M1 B11b (gap
# G6-B7-2): every by-name lookup string of a built part that names a DCCM member has a bind (or target) row of its part in
# build/dccm-targets.txt or a reviewed name row ("dccm-bind"). M1 B12a: every "no patch" row of docs/rewrite-targets.tsv
# resolves to one member ("rewrite-target"; the file is required with -M1Exit), the relied-on rows of parts 21-30 are required
# (RequiredPins) and physical-pad is part 27's two pad hooks' reason only. Each check is listed in the header of GPatch.cs.
# Output: info lines, one line per violation "<kind> <where> <what>", then
#   G-PATCH (build): targets=<n> typed=<n> dccm=<n> worker=<n> patchMethods=<n> slots=<n> subSlots=<n> transpilers=<n>
#     reported=<n> selfAsserted=<n> nonConstant=<n> direct=<n> legacyPins=<n> changed=<n> notBuilt=<n> nameOnly=<n> PASS|FAIL ...
# (the line of migration design section 3 plus nameOnly; dccm = resolved target rows of build/dccm-targets.txt, worker = rows of
# build/worker-targets.tsv). Offline and read-only; refuses audit-pair paths. Exit code 0 = PASS, 1 = FAIL, 2 = error.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$Repo = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..'))
$AuditRx = '-Audit-(Host|Client)'
$out = [Collections.Generic.List[string]]::new()
function Say([string]$l) { $script:out.Add($l); Write-Host $l }
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  if (-not $RepoRoot) { $RepoRoot = $Repo }
  if (-not $RefDir) {
    $lj = Join-Path $Repo 'build\local.json'
    if (Test-Path -LiteralPath $lj) { $RefDir = [string](Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).RefDir }
  }
  if (-not $RefDir) { throw '-RefDir (or build/local.json RefDir) is required' }
  foreach ($pp in @(@('-Build', $Build), @('-ReportDir', $ReportDir), @('-RefDir', $RefDir), @('-RepoRoot', $RepoRoot))) { if ($pp[1] -and $pp[1] -match $AuditRx) { throw "audit pair path refused ($($pp[0])): $($pp[1])" } }
  $Build = [IO.Path]::GetFullPath($Build); $RefDir = [IO.Path]::GetFullPath($RefDir); $RepoRoot = [IO.Path]::GetFullPath($RepoRoot)
  if ($ReportDir) {
    $ReportDir = [IO.Path]::GetFullPath($ReportDir)
    if (($ReportDir + '\').StartsWith($Repo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "-ReportDir must lie outside the repository: $ReportDir" }
  }
  $dll = Join-Path $Build 'mod\TwinCells\TwinCells.dll'
  $workerDll = Join-Path $Build 'mod\TwinCells\TwinCells.SteamWorker.dll'
  foreach ($p in @($dll, (Join-Path $Build 'type-origin.tsv'), (Join-Path $Build 'build.json'), (Join-Path $RefDir 'GameProxy.dll'))) { if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "not found: $p" } }
  if (-not ('TwinCells.Gates.GPatch' -as [type])) { Add-Type -Path (Join-Path $GateDir 'GPatch.cs') -CompilerOptions '/nowarn:1701' }
  if ($PinHash) { Write-Host "$PinHash`t$([TwinCells.Gates.GPatch]::PinHash($dll, $PinHash))"; exit 0 }
  $bj = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
  function Lines([string]$rel, [switch]$Optional) {
    $p = Join-Path $RepoRoot $rel
    if (Test-Path -LiteralPath $p -PathType Leaf) { return , [string[]][IO.File]::ReadAllLines($p) }
    if ($Optional) { return $null }
    return , [string[]]@()
  }
  $in = [TwinCells.Gates.GPatchInput]::new()
  $in.Dll = $dll
  if (Test-Path -LiteralPath $workerDll -PathType Leaf) { $in.WorkerDll = $workerDll }
  $in.RefDir = $RefDir
  $in.TypeOrigin = [IO.File]::ReadAllLines((Join-Path $Build 'type-origin.tsv'))
  $in.PatchTargets = Lines 'build\patch-targets.txt'
  $in.PatchMethods = Lines 'build\patch-methods.tsv'
  $in.Transpilers = Lines 'build\transpilers.tsv'
  $in.Subfeatures = Lines 'build\subfeatures.tsv'
  $in.NotInstalled = Lines 'build\not-installed.tsv'
  $in.LegacyPins = Lines 'build\legacy-pins.tsv'
  $in.DccmTargets = Lines 'build\dccm-targets.txt'
  $in.ManualTargets = Lines 'build\manual-targets.tsv' -Optional
  $in.WorkerTargets = Lines 'build\worker-targets.tsv' -Optional
  # M1 B12a (B12-pre review): the "no patch" plan corrections of docs/rewrite-targets.tsv must name one member each
  $in.RewriteTargets = Lines 'docs\rewrite-targets.tsv' -Optional
  foreach ($req in 'build\transpilers.tsv', 'build\subfeatures.tsv', 'build\not-installed.tsv', 'build\legacy-pins.tsv', 'build\dccm-targets.txt') {
    if (-not (Test-Path -LiteralPath (Join-Path $RepoRoot $req) -PathType Leaf)) { throw "$req is missing (the reviewed G-PATCH data of migration design 1.1)" }
  }
  $in.BuildPatchTargetsSha = [string]$bj.partsPass.patchTargetsSha256
  $in.BuildPatchMethodsSha = [string]$bj.partsPass.patchMethodsSha256
  if (-not $in.BuildPatchTargetsSha -or -not $in.BuildPatchMethodsSha) { throw 'build.json has no partsPass.patchTargetsSha256 / patchMethodsSha256' }
  # M1 B12b (gap G12-B12b-4): the switch names of docs/switches.md (its table is pinned to SwitchTable.Describe() by SwitchesDocTests)
  $swPath = Join-Path $RepoRoot 'docs\switches.md'
  if (Test-Path -LiteralPath $swPath -PathType Leaf) {
    $in.SwitchNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($l in [IO.File]::ReadAllLines($swPath)) { $m = [regex]::Match($l, '^\| `([A-Z][A-Z0-9_]*)` \|'); if ($m.Success) { [void]$in.SwitchNames.Add($m.Groups[1].Value) } }
  }
  # M1 B12b (migration design section 6, last paragraph): docs/patch-target-map.tsv must equal a fresh generation from the same data,
  # the committed P1 counter digest (docs/p1-counters.tsv) and R evidence (docs/r-evidence.tsv); the generator writes into a
  # folder of its own (under -ReportDir, else under the temporary folder, removed afterwards), never into the repository
  $mapPath = Join-Path $RepoRoot 'docs\patch-target-map.tsv'
  if (Test-Path -LiteralPath $mapPath -PathType Leaf) {
    $in.MapCommitted = [IO.File]::ReadAllLines($mapPath)
    $gen = Join-Path $Repo 'build\gen-patch-target-map.ps1'
    $mapOut = if ($ReportDir) { Join-Path $ReportDir 'map-fresh' } else { Join-Path ([IO.Path]::GetTempPath()) ("g-patch-map-" + [guid]::NewGuid().ToString('N')) }
    if (Test-Path -LiteralPath $mapOut) { Remove-Item -LiteralPath $mapOut -Recurse -Force }
    $genArgs = @('-OutDir', $mapOut, '-RepoRoot', $RepoRoot)
    $inputs = [Collections.Generic.List[string]]::new()
    foreach ($pair in @(@('-CounterDigest', 'docs\p1-counters.tsv'), @('-REvidence', 'docs\r-evidence.tsv'))) {
      $p = Join-Path $RepoRoot $pair[1]
      if (Test-Path -LiteralPath $p -PathType Leaf) { $genArgs += @($pair[0], $p); $inputs.Add($pair[1].Replace('\', '/')) }
    }
    if ($inputs.Contains('docs/p1-counters.tsv')) { $genArgs += '-HistoricalDigest' }
    if ($M1Exit) { $genArgs += '-M1Exit' }
    $genLog = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $gen @genArgs 2>&1 | ForEach-Object { [string]$_ })
    $genCode = $LASTEXITCODE
    $fresh = Join-Path $mapOut 'patch-target-map.tsv'
    $verdictLine = @($genLog | Where-Object { $_ -like 'gen-patch-target-map: *' -or $_ -like 'gen-patch-target-map ERROR*' } | Select-Object -Last 1) -join ''
    if ($genCode -eq 0 -and (Test-Path -LiteralPath $fresh -PathType Leaf)) { $in.MapFresh = [IO.File]::ReadAllLines($fresh) }
    else { $in.MapFreshError = "build/gen-patch-target-map.ps1 exit $genCode$(if ($verdictLine) { ": $verdictLine" })" }
    $in.MapInputs = "generator $(if ($inputs.Count) { 'with ' + ($inputs -join ', ') } else { 'without P1 counters or R evidence' })$(if ($M1Exit) { ' -M1Exit' }): $verdictLine"
    if (-not $ReportDir) { Remove-Item -LiteralPath $mapOut -Recurse -Force -ErrorAction SilentlyContinue }
  }
  $in.M1Exit = [bool]$M1Exit
  $res = [TwinCells.Gates.GPatch]::Run($in)
} catch {
  $e = $_.Exception; while ($e -is [Reflection.TargetInvocationException] -and $e.InnerException) { $e = $e.InnerException }
  Say "G-PATCH ERROR: $($e.Message)"
  if ($ReportDir) { try { New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null; [IO.File]::WriteAllLines((Join-Path $ReportDir 'G-PATCH.txt'), [string[]]$out) } catch {} }
  exit 2
}
Say "G-PATCH build=$Build"
Say "dll sha256: $((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)"
Say "data: $RepoRoot\build (patch-targets.txt, patch-methods.tsv, transpilers.tsv, subfeatures.tsv, not-installed.tsv, legacy-pins.tsv, dccm-targets.txt$(if ($null -ne $in.ManualTargets) { ', manual-targets.tsv' })$(if ($null -ne $in.WorkerTargets) { ', worker-targets.tsv' }))$(if ($null -ne $in.RewriteTargets) { ', docs\rewrite-targets.tsv' }); refs: $RefDir"
foreach ($l in $res.Info) { Say $l }
foreach ($v in $res.Violations) { Say $v }
Say $res.Verdict
if ($ReportDir) { New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null; [IO.File]::WriteAllLines((Join-Path $ReportDir 'G-PATCH.txt'), [string[]]$out) }
if ($res.Pass) { exit 0 } else { exit 1 }
