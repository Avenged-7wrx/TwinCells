[CmdletBinding()]
param(
  # The build output folder (build.ps1 -OutDir): mod/TwinCells/TwinCells.dll, type-origin.tsv and, from batch B4,
  # mod/TwinCells/TwinCells.SteamWorker.dll.
  [string]$Build,
  # Or the DLL itself (TwinCells.SteamWorker.dll is taken from the same folder when present; type-origin.tsv from the
  # build folder three levels up when present, else -TypeOrigin).
  [string]$Dll,
  # The launcher whose player block the M1 harness dot-sources before every row (NATIVE core-pins.json kit.launcher),
  # checked by SHA-256 against -LauncherSha256 (default: core-pins.json kit.launcherSha256).
  [Parameter(Mandatory)][string]$Launcher,
  [string]$LauncherSha256 = '5C0EFE7021E55C2EC5533B604482C7A2A2A1C8B0521DB4868E1D6D609769DDAB',
  # The pinned Run-FreshCache.ps1 whose Get-PlayerEnvironmentBlock cuts the player block (core-pins.json kit.fresh,
  # kit.freshSha256). Default: <kit candidate>\fresh\Run-FreshCache.ps1 next to <kit candidate>\kit\launcher\.
  [string]$FreshCache,
  [string]$FreshCacheSha256 = '43738E10D00168218F1EF9E119703C08DE75A4BB2F48ED182DC6CE356080EBF1',
  # The build's type-origin.tsv (default: see -Build / -Dll).
  [string]$TypeOrigin,
  # Self-test inputs only (Test-GateNegatives.ps1): another contract-literal file or launcher expectation. Either one
  # turns a PASS into PARTIAL (the repository's pinned data were not used).
  [string]$ContractLiterals,
  [string]$LauncherExpect,
  # Optional folder for the report (G11.txt).
  [string]$ReportDir,
  # M1 exit mode: the switch table must exist and no contract literal may wait for a part (every owner is checked).
  [switch]$M1Exit
)
# Gate G11 (migration design section 3, G11 row; section 10 item 14; batch B1 skeleton, completed in B2c). Three rules:
#   1. Switch table (src/Platform/SwitchTable.cs, B2a), read through the built DLL: canonical names, aliases, inner names,
#      QA, internal and retired names unique ignoring case; every canonical name starts with TC_ (D-M1-09) and none starts
#      with an inner prefix (COOP_LOBBY_, COOP_OPT_, ...); no name collides with TC_CORPSE_MODE (M4);
#      COOP_STEAM_INVITE_NONCE is declared (internal or inner, row 18). B2c adds the contract side (1b, switch-contract):
#      every switch name of the contract literals (parts.json switches, the worker's COOP_ literal, the row switches, the
#      pack switches) is declared in the table: a row switch COOP_PACK_<X>_DISABLE as an alias of its row, a pack switch
#      at row 'all' or '-', a 'COOP_..._' fragment as an innerPrefix.
#      Reading contract (B2 implements it; B2 may change both sides together): TwinCells.Platform.SwitchTable has
#      `public static string[] Describe()`, one line per name: "<kind>\t<row>\t<NAME>", kind one of canonical, alias,
#      inner, innerPrefix, qa, internal, retired; part row 1..31, 'all' (TC_MODULES_DISABLE and its alias)
#      or '-' (QA, retired, TC_PATCH_COUNTERS_DISABLE). The DLL is loaded into a collectible AssemblyLoadContext from
#      bytes (no file lock); only Describe() runs.
#   2. Switch versus launcher (project plan:509; revision 2; item 14). Run-FreshCache.ps1 (-FreshCache, SHA-256 checked first,
#      read only) is parsed, never run: only its function Get-PlayerEnvironmentBlock is imported (its exact AST text), and
#      it cuts the player block out of the pinned launcher, as Run-FreshCache.ps1:152 and NATIVE Run-CoreUnit.ps1:718 do.
#      In a child pwsh every canonical, alias, inner, QA, internal and retired name of rule 1 is set to "1", the block is
#      dot-sourced with dummy $dotnet, $gameRoot and $steamNativeDirectory (Launch-Coop.ps1:73-77; the block ends before
#      the launcher's first file write, so it only edits the child's environment), and each name is read back. Every
#      canonical TC_* name must survive (canonicalCleared=0), and the names the block clears (or changes) must equal
#      build/gates/g11-launcher-expect.tsv row for row (name, kind, row, state). B2 review round 1: a second pass in the
#      same child unsets every name first and records each one the block sets by itself (state set:<value>, also in the
#      expectation file); a canonical name or alias that the block sets fails (launcher-forced: that module would be
#      switched in every row).
#   3. Contract literals (successor of the pack's G5 literal lock; revision 2; item 14). build/contract-literals.txt
#      (generated once by build/gates/New-ContractLiterals.ps1 from the parts.json fields G5 read, each literal attributed
#      to its owners and SRC files; pinned below by the SHA-256 of its data rows) lists check rows and the reviewed
#      excluded rows, which must equal $ReviewedExclusions (the VERSION literals of D-M1-13 and the [CoopPack] prefix of
#      D-M1-11). A check row holds when, for each owner that is built, TwinCells.dll loads the literal (ldstr, by its match
#      mode: exact, prefix = starts with "<literal> ", substring) in a type of that owner (platform = origin src;
#      NN-ModuleId = origin parts/NN-ModuleId, by the build's type-origin.tsv; nested types count as their outer type), or
#      for dll=worker TwinCells.SteamWorker.dll's #US heap holds it. Rows whose owners are not built are counted as later
#      and skipped, except with -M1Exit, where every owner is checked (a missing part fails its rows).
# Read-only; offline; never reads the audit pair, a game install or a save. Exit code 0 = PASS (or PARTIAL), 1 = FAIL,
# 2 = error. Verdict line:
#   G11: PASS|PARTIAL|FAIL names=<n> aliases=<n> inner=<n> launcherCleared=<n> canonicalCleared=<n> literals=<found>/<checked>
#        later=<n> excluded=<n>
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..'))
$Kinds = @('canonical', 'alias', 'inner', 'innerPrefix', 'qa', 'internal', 'retired')
$Reserved = @('TC_CORPSE_MODE')           # M4 (PLAN 10); no switch may take the name
$RequiredInternal = 'COOP_STEAM_INVITE_NONCE'
# Rule 3 pins (B2c). The data rows of build/contract-literals.txt (non-comment lines, joined by LF, plus a final LF):
# M1 B3c (gap G2-B3-6): re-pinned after New-ContractLiterals.ps1 blanks comments before the files-column scan; exactly the 10
# rows the gap named changed, and only in their files column (+csf1.3a, +csfcine1, +csfelev1, +csfelev2, CCMB1|, CPHUD1|,
# [CoopOpt], [CoopReviveCostFix], REFRESH, [CoopDiag]); was 1199CF266ACD762F.
# NET13 B56: Part B of part 24 is deleted. CCMB1| is excluded, COOP_COMBO_PARTB_DISABLE is a retired platform switch and
# CoopLobby.Cap.20261110 is no longer required in 24-Combo; was E84F22DA14865E3E.
$ContractLiteralsSha256 = '4FFB37C7DAFAD2EBAAA8DAA28F548E2C65DCDEE00D16D95D990BD48C75C90A66'
# The reviewed exclusions (literal -> decision): no other row may be excluded, and each of these must be.
$ReviewedExclusions = [ordered]@{
  'CoopFrameFix.PositionGate.20261110' = 'network design batch 1'
  'CoopLobby.Version.20261112' = 'D-M1-13'
  'VERSION'                    = 'D-M1-13'
  '+TwinCells-Alpha2'          = 'D-M1-13'
  '[CoopPack]'                 = 'D-M1-11'
  'CCMB1|'                     = 'NET13 B56'
}
$partial = $false
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  foreach ($p in @($Build, $Dll, $Launcher, $FreshCache, $TypeOrigin, $ContractLiterals, $LauncherExpect, $ReportDir)) { if ($p -and $p -match '-Audit-(Host|Client)') { throw "audit pair path refused: $p" } }
  if ($Build -and $Dll) { throw 'pass -Build or -Dll, not both' }
  if ($Build) {
    $Build = [IO.Path]::GetFullPath($Build)
    $Dll = Join-Path $Build 'mod\TwinCells\TwinCells.dll'
    if (-not $TypeOrigin) { $TypeOrigin = Join-Path $Build 'type-origin.tsv'; if (-not (Test-Path -LiteralPath $TypeOrigin)) { throw "not a build output folder (missing $TypeOrigin)" } }
  }
  if (-not $Dll) { throw '-Build or -Dll is required' }
  $Dll = [IO.Path]::GetFullPath($Dll)
  if (-not (Test-Path -LiteralPath $Dll)) { throw "DLL not found: $Dll" }
  if (-not $TypeOrigin) { $t = Join-Path (Split-Path (Split-Path (Split-Path $Dll -Parent) -Parent) -Parent) 'type-origin.tsv'; if (Test-Path -LiteralPath $t) { $TypeOrigin = $t } }
  $Launcher = [IO.Path]::GetFullPath($Launcher)
  if (-not (Test-Path -LiteralPath $Launcher)) { throw "launcher not found: $Launcher" }
  $launcherHash = (Get-FileHash -LiteralPath $Launcher -Algorithm SHA256).Hash
  if ($launcherHash -ne $LauncherSha256.ToUpperInvariant()) { throw "launcher SHA-256 $launcherHash, expected $LauncherSha256 (core-pins.json kit.launcherSha256)" }
  if (-not $FreshCache) { $FreshCache = Join-Path (Split-Path (Split-Path (Split-Path $Launcher -Parent) -Parent) -Parent) 'fresh\Run-FreshCache.ps1' }
  $FreshCache = [IO.Path]::GetFullPath($FreshCache)
  if (-not (Test-Path -LiteralPath $FreshCache)) { throw "Run-FreshCache.ps1 not found: $FreshCache (pass -FreshCache)" }
  $freshHash = (Get-FileHash -LiteralPath $FreshCache -Algorithm SHA256).Hash
  if ($freshHash -ne $FreshCacheSha256.ToUpperInvariant()) { throw "Run-FreshCache.ps1 SHA-256 $freshHash, expected $FreshCacheSha256 (core-pins.json kit.freshSha256)" }
  if ($ContractLiterals) { $partial = $true } else { $ContractLiterals = Join-Path $RepoRoot 'build\contract-literals.txt' }
  if ($LauncherExpect) { $partial = $true } else { $LauncherExpect = Join-Path $GateDir 'g11-launcher-expect.tsv' }
  foreach ($f in $ContractLiterals, $LauncherExpect) { if (-not (Test-Path -LiteralPath $f)) { throw "missing $f" } }
  if (-not ('TwinCells.Gates.G6Meta' -as [type])) { Add-Type -Path (Join-Path $GateDir 'G6Meta.cs') -CompilerOptions '/nowarn:1701' }
  if (-not ('TwinCells.Gates.G11Meta' -as [type])) { Add-Type -Path (Join-Path $GateDir 'G11Meta.cs') -CompilerOptions '/nowarn:1701' }
} catch { Write-Host "G11 ERROR: $($_.Exception.Message)"; exit 2 }

$fail = [Collections.Generic.List[string]]::new()
$out = [Collections.Generic.List[string]]::new()
$out.Add("G11 dll=$Dll$(if ($M1Exit) { ' -M1Exit' })")
$out.Add("dll sha256: $((Get-FileHash -LiteralPath $Dll -Algorithm SHA256).Hash)")
$worker = Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll'
$hasWorker = Test-Path -LiteralPath $worker
$out.Add("worker: $(if ($hasWorker) { "$worker sha256 $((Get-FileHash -LiteralPath $worker -Algorithm SHA256).Hash)" } else { 'absent (batch B4)' })")

# ---------- 3a. contract literal file (read first: rule 1b uses it) ----------
$litRows = [Collections.Generic.List[object]]::new()
try {
  $data = @([IO.File]::ReadAllLines($ContractLiterals) | Where-Object { $_ -and -not $_.StartsWith('#') })
  $norm = ($data -join "`n") + "`n"
  $litSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($norm)))
  $seen = @{}
  foreach ($l in $data) {
    $c = $l.Split("`t")
    if ($c.Count -ne 10 -or $c[0] -cnotin 'check', 'excluded' -or $c[2] -cnotin 'exact', 'prefix', 'substring' -or $c[3] -cnotin 'main', 'worker' -or
        -not $c[9] -or @($c[5].Split(',') | Where-Object { $_ -cnotmatch '^(platform|(0[1-9]|[12][0-9]|30)-[A-Za-z]+)$' }).Count) { throw "malformed row (status, kind, match, dll, row, owners, sources, files, note, literal): $l" }
    $key = "$($c[9])`t$($c[2])`t$($c[3])"
    if ($seen.ContainsKey($key)) { throw "duplicate row: $($c[9]) ($($c[2]), $($c[3]))" }
    $seen[$key] = 1
    $litRows.Add([pscustomobject]@{ Status = $c[0]; Kind = $c[1]; Match = $c[2]; Dll = $c[3]; Row = $c[4]; Owners = @($c[5].Split(',')); Literal = $c[9] })
  }
} catch { Write-Host "G11 ERROR: $ContractLiterals`: $($_.Exception.Message)"; exit 2 }

# ---------- 1. switch table ----------
$rows = [Collections.Generic.List[object]]::new()
$tableType = 'TwinCells.Platform.SwitchTable'
$typeNames = [TwinCells.Gates.G6Meta]::TypeDefNames($Dll, [char]'+')
$present = $typeNames -ccontains $tableType
if (-not $present) {
  $out.Add("1. switch table: $tableType absent (src/Platform/SwitchTable.cs arrives with B2): empty table")
  if ($M1Exit) { $fail.Add("switch-table`tabsent at M1 exit") }
} else {
  try {
    $alc = [Runtime.Loader.AssemblyLoadContext]::new("G11-$([Guid]::NewGuid().ToString('N'))", $true)
    try {
      $asm = $alc.LoadFromStream([IO.MemoryStream]::new([IO.File]::ReadAllBytes($Dll)))
      $t = $asm.GetType($tableType, $true)
      $m = $t.GetMethod('Describe', [Reflection.BindingFlags]'Public,Static', $null, [Type]::EmptyTypes, $null)
      if ($null -eq $m -or $m.ReturnType -ne [string[]]) { throw "$tableType has no 'public static string[] Describe()' (the G11 reading contract)" }
      $lines = [string[]]$m.Invoke($null, $null)
    } finally { $alc.Unload() }
  } catch { Write-Host "G11 ERROR: reading the switch table: $($_.Exception.Message)"; exit 2 }
  foreach ($l in @($lines)) {
    $c = "$l".Split("`t")
    if ($c.Count -ne 3 -or $Kinds -cnotcontains $c[0] -or $c[2] -cnotmatch '^[A-Z][A-Z0-9_]*$' -or $c[1] -notmatch '^([1-9]|[12][0-9]|3[01]|all|-)$') { $fail.Add("switch-table`tmalformed line '$l' (kind<TAB>row<TAB>NAME)"); continue }
    $rows.Add([pscustomobject]@{ Kind = $c[0]; Row = $c[1]; Name = $c[2] })
  }
  $out.Add("1. switch table: $tableType Describe() lines=$(@($lines).Count)")
}
$named = @($rows | Where-Object { $_.Kind -ne 'innerPrefix' })
foreach ($g in ($named | Group-Object { $_.Name.ToUpperInvariant() } | Where-Object { $_.Count -gt 1 })) {
  $fail.Add("switch-unique`t$($g.Name) declared $($g.Count) times ignoring case: $(($g.Group | ForEach-Object { "$($_.Kind)/$($_.Row)/$($_.Name)" }) -join ', ')")
}
$prefixes = @($rows | Where-Object { $_.Kind -eq 'innerPrefix' } | ForEach-Object { $_.Name })
foreach ($r in @($rows | Where-Object { $_.Kind -eq 'canonical' })) {
  if (-not $r.Name.StartsWith('TC_', [StringComparison]::Ordinal)) { $fail.Add("switch-canonical`t$($r.Name) (row $($r.Row)) does not start with TC_ (D-M1-09)") }
  foreach ($p in $prefixes) { if ($r.Name.StartsWith($p, [StringComparison]::OrdinalIgnoreCase)) { $fail.Add("switch-prefix`tcanonical $($r.Name) starts with the inner prefix $p") } }
}
foreach ($r in $rows) { foreach ($x in $Reserved) { if ([string]::Equals($r.Name, $x, [StringComparison]::OrdinalIgnoreCase)) { $fail.Add("switch-reserved`t$($r.Kind) $($r.Name) collides with $x (M4)") } } }
if ($present -and -not @($rows | Where-Object { ($_.Kind -eq 'internal' -or $_.Kind -eq 'inner') -and $_.Name -ceq $RequiredInternal }).Count) {
  $fail.Add("switch-declared`t$RequiredInternal is not declared (internal or inner, row 18)")
}
if ($typeNames -ccontains 'TwinCells.CoopGuide.CoopGuidePart') {
  $guide = @($rows | Where-Object { $_.Row -eq '31' })
  if ($guide.Count -ne 1 -or $guide[0].Kind -cne 'canonical' -or $guide[0].Name -cne 'TC_GUIDE_DISABLE') {
    $fail.Add("switch-guide`tCoopGuide must declare the canonical TC_GUIDE_DISABLE kill switch at row 31")
  }
}
$cnt = @{}; foreach ($k in $Kinds) { $cnt[$k] = @($rows | Where-Object { $_.Kind -eq $k }).Count }
$out.Add("   canonical=$($cnt.canonical) alias=$($cnt.alias) inner=$($cnt.inner) innerPrefix=$($cnt.innerPrefix) qa=$($cnt.qa) internal=$($cnt.internal) retired=$($cnt.retired)")
# 1b. the contract's switch names are declared (B2c)
$byName = @{}; foreach ($r in $named) { $byName[$r.Name] = $r }
$contractSwitches = 0
foreach ($lr in $litRows) {
  $kinds = $lr.Kind.Split('+')
  $isSwitch = ($kinds -contains 'switch') -or ($kinds -contains 'workerLiteral' -and $lr.Literal.StartsWith('COOP_', [StringComparison]::Ordinal))
  if ($kinds -contains 'partSwitch') {
    $contractSwitches++
    $d = $byName[$lr.Literal]
    if (-not $d -or $d.Kind -ne 'alias' -or $d.Row -ne $lr.Row) { $fail.Add("switch-contract`trow switch $($lr.Literal) of parts.json row $($lr.Row) is not an alias of row $($lr.Row) (declared: $(if ($d) { "$($d.Kind)/$($d.Row)" } else { 'no' }))") }
  } elseif ($kinds -contains 'packSwitch') {
    $contractSwitches++
    $d = $byName[$lr.Literal]
    if (-not $d -or $d.Row -notin 'all', '-') { $fail.Add("switch-contract`tpack switch $($lr.Literal) is not declared at row all or - (declared: $(if ($d) { "$($d.Kind)/$($d.Row)" } else { 'no' }))") }
  } elseif ($isSwitch) {
    $contractSwitches++
    if (-not $byName.ContainsKey($lr.Literal)) { $fail.Add("switch-contract`t$($lr.Kind) $($lr.Literal) of parts.json row $($lr.Row) is not declared in the switch table") }
  } elseif (($kinds -contains 'switchFragment') -and $lr.Literal -cmatch '^COOP_[A-Z0-9_]*_$') {
    $contractSwitches++
    if ($prefixes -cnotcontains $lr.Literal) { $fail.Add("switch-contract`tfragment $($lr.Literal) of parts.json row $($lr.Row) is not an innerPrefix of the switch table") }
  }
}
$out.Add("   contract switch names: $contractSwitches (row switches, pack switches, part switches, COOP_ prefixes) checked against the table")

# ---------- 2. switch versus launcher ----------
$launcherCleared = 0; $canonicalCleared = 0
# environment names are case-insensitive on Windows: each distinct name once (a duplicate is rule 1's violation)
$tested = @($named | ForEach-Object { $_.Name } | Sort-Object -Unique)
$out.Add("2. launcher: $Launcher sha256 $($launcherHash.Substring(0, 8)) = pin; Get-PlayerEnvironmentBlock from $FreshCache sha256 $($freshHash.Substring(0, 8)) = pin; names set to 1: $($tested.Count)")
$child = {
  param([string]$fresh, [string]$launcher, [string[]]$names, [string]$dummy)
  $ErrorActionPreference = 'Stop'
  try {
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($fresh, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw "Run-FreshCache.ps1 does not parse: $($errors[0].Message)" }
    $defs = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) | Where-Object { $_.Name -eq 'Get-PlayerEnvironmentBlock' })
    if ($defs.Count -ne 1) { throw "Run-FreshCache.ps1 defines Get-PlayerEnvironmentBlock $($defs.Count) times" }
    . ([scriptblock]::Create($defs[0].Extent.Text))
    $block = Get-PlayerEnvironmentBlock (Get-Content -LiteralPath $launcher -Raw -Encoding UTF8)
    $dotnet = Join-Path $dummy 'dotnet'; $gameRoot = Join-Path $dummy 'game'; $steamNativeDirectory = Join-Path $dummy 'steam-native'
    # pass 1: every name "1" (what does the block clear or change?); pass 2 (B2 review round 1): every name unset (what does
    # the block set on its own, e.g. a switch forced to 1 in every row?)
    foreach ($pass in 1, 2) {
      foreach ($n in $names) { if ($pass -eq 1) { [Environment]::SetEnvironmentVariable($n, '1', 'Process') } else { [Environment]::SetEnvironmentVariable($n, [NullString]::Value, 'Process') } }
      . ([scriptblock]::Create($block))
      foreach ($n in $names) { $v = [Environment]::GetEnvironmentVariable($n, 'Process'); if ($null -eq $v) { "STATE$pass`t$n`t<unset>" } else { "STATE$pass`t$n`t$v" } }
    }
  } catch { "CHILD-ERROR`t$($_.Exception.Message)" }
}
$pwsh = Join-Path $PSHOME 'pwsh.exe'
# never created: the block only joins paths under it
$dummy = Join-Path $RepoRoot 'build\gates\.g11-dummy-game-root-never-created'
$res = @(& $pwsh -NoProfile -NonInteractive -Command $child -args $FreshCache, $Launcher, ([string[]]$tested), $dummy)
$err = @($res | Where-Object { "$_".StartsWith("CHILD-ERROR`t") })
if ($err.Count) { Write-Host "G11 ERROR: launcher child: $("$($err[0])".Substring(12))"; exit 2 }
$state = @{}; $state2 = @{}
foreach ($l in $res) { $c = "$l".Split("`t"); if ($c.Count -eq 3 -and $c[0] -eq 'STATE1') { $state[$c[1]] = $c[2] } elseif ($c.Count -eq 3 -and $c[0] -eq 'STATE2') { $state2[$c[1]] = $c[2] } }
foreach ($st in @($state, $state2)) { if ($st.Count -ne $tested.Count -or @($tested | Where-Object { -not $st.ContainsKey($_) }).Count) { Write-Host "G11 ERROR: launcher child returned $($st.Count) of $($tested.Count) names"; exit 2 } }
$measured = [Collections.Generic.List[string]]::new()
$launcherSet = 0
foreach ($r in $named) {
  $v = $state[$r.Name]
  if ($v -cne '1') {
    $st = if ($v -ceq '<unset>') { 'cleared' } else { "changed:$v" }
    $measured.Add("$($r.Name)`t$($r.Kind)`t$($r.Row)`t$st")
    $launcherCleared++
    if ($r.Kind -eq 'canonical') { $canonicalCleared++; $fail.Add("launcher-canonical`t$($r.Name) (row $($r.Row)) does not survive the launcher block ($st)") }
  }
  # B2 review round 1: a name the block sets by itself (state set:<value>); a switch (canonical or alias) set by the block
  # would force its module off (or on) in every row
  $v2 = $state2[$r.Name]
  if ($v2 -cne '<unset>') {
    $measured.Add("$($r.Name)`t$($r.Kind)`t$($r.Row)`tset:$v2")
    $launcherSet++
    if ($r.Kind -in 'canonical', 'alias') { $fail.Add("launcher-forced`t$($r.Name) ($($r.Kind) row $($r.Row)) is set to '$v2' by the launcher block (the module would be switched in every row)") }
  }
}
$expect = @([IO.File]::ReadAllLines($LauncherExpect) | Where-Object { $_ -and -not $_.StartsWith('#') })
foreach ($l in $expect) { if ($l.Split("`t").Count -ne 4) { Write-Host "G11 ERROR: $LauncherExpect`: malformed row '$l' (name, kind, row, state)"; exit 2 } }
foreach ($l in $measured) { if ($expect -cnotcontains $l) { $fail.Add("launcher-expect`tthe block $(if ($l -cmatch "`tset:") { 'sets' } else { 'clears' }) $($l.Replace("`t", ' ')), not listed in $(Split-Path $LauncherExpect -Leaf)") } }
foreach ($l in $expect) { if ($measured -cnotcontains $l) { $fail.Add("launcher-expect`t$(Split-Path $LauncherExpect -Leaf) lists $($l.Replace("`t", ' ')), the block does not $(if ($l -cmatch "`tset:") { 'set' } else { 'clear' }) it so") } }
$out.Add("   cleared or changed: $launcherCleared (canonical: $canonicalCleared); set by the block on its own: $launcherSet; expected rows: $($expect.Count)$(if ($LauncherExpect -ne (Join-Path $GateDir 'g11-launcher-expect.tsv')) { " (self-test file $LauncherExpect)" })")

# ---------- 3. contract literals ----------
$litFound = 0; $litChecked = 0; $litLater = 0; $litExcluded = 0
$defaultLiterals = $ContractLiterals -eq (Join-Path $RepoRoot 'build\contract-literals.txt')
$out.Add("3. contract literals: $ContractLiterals rows=$($litRows.Count) data sha256 $($litSha.Substring(0, 8))$(if ($defaultLiterals) { if ($litSha -ceq $ContractLiteralsSha256) { ' = pin' } else { ' PIN MISMATCH' } } else { ' (self-test file, pin not checked)' })")
if ($defaultLiterals -and $litSha -cne $ContractLiteralsSha256) { $fail.Add("literal-pin`tbuild/contract-literals.txt data rows SHA-256 $litSha, pinned $ContractLiteralsSha256 (regenerate with New-ContractLiterals.ps1 and review; G11.ps1 holds the pin)") }
foreach ($lr in $litRows) {
  if ($lr.Status -eq 'excluded') {
    $litExcluded++
    if (-not $ReviewedExclusions.Contains($lr.Literal)) { $fail.Add("literal-excluded`t'$($lr.Literal)' is excluded but is not on the reviewed exclusion list (network design part 07 owner, D-M1-13 VERSION, D-M1-11 [CoopPack])") }
  }
}
foreach ($k in $ReviewedExclusions.Keys) { if (-not @($litRows | Where-Object { $_.Status -eq 'excluded' -and $_.Literal -ceq $k }).Count) { $fail.Add("literal-excluded`tthe reviewed exclusion '$k' ($($ReviewedExclusions[$k])) is not an excluded row") } }
$checkRows = @($litRows | Where-Object { $_.Status -eq 'check' })
if ($checkRows.Count) {
  $origin = @{}
  if ($TypeOrigin) {
    foreach ($l in [IO.File]::ReadAllLines($TypeOrigin)) { if (-not $l -or $l.StartsWith('#')) { continue }; $c = $l.Split("`t"); if ($c.Count -ge 2) { $origin[$c[0]] = $c[1] } }
  } else { Write-Host "G11 ERROR: rule 3 needs the build's type-origin.tsv (-Build, a build folder layout, or -TypeOrigin)"; exit 2 }
  function OwnerOf([string]$type) {
    $x = $type
    while ($true) {
      if ($origin.ContainsKey($x)) { $o = $origin[$x]; if ($o.Split('+') -ccontains 'src') { return 'platform' }; if ($o -cmatch '^parts/(\d\d-[A-Za-z]+)$') { return $Matches[1] }; return $null }
      $i = $x.LastIndexOf('/'); if ($i -lt 0) { return $null }; $x = $x.Substring(0, $i)
    }
  }
  $strings = @{}   # owner -> List[string]
  foreach ($l in [TwinCells.Gates.G11Meta]::LdstrByType($Dll)) {
    $i = $l.IndexOf("`t"); $o = OwnerOf $l.Substring(0, $i)
    if (-not $o) { continue }
    if (-not $strings.ContainsKey($o)) { $strings[$o] = [Collections.Generic.List[string]]::new() }
    $strings[$o].Add($l.Substring($i + 1))
  }
  $builtParts = @($origin.Values | ForEach-Object { if ($_ -cmatch '^parts/(\d\d-[A-Za-z]+)$') { $Matches[1] } } | Sort-Object -Unique)
  $workerStrings = if ($hasWorker) { [TwinCells.Gates.G11Meta]::UserStrings($worker) } else { @() }
  function Test-Lit([string]$s, $lr) {
    switch ($lr.Match) { 'exact' { return $s -ceq $lr.Literal } 'prefix' { return $s.StartsWith($lr.Literal + ' ', [StringComparison]::Ordinal) } default { return $s.Contains($lr.Literal) } }
  }
  foreach ($lr in $checkRows) {
    $built = @($lr.Owners | Where-Object { $_ -eq 'platform' -or $builtParts -ccontains $_ })
    $toCheck = if ($M1Exit) { $lr.Owners } else { $built }
    if (-not $toCheck.Count) { $litLater++; continue }
    $litChecked++
    $missing = [Collections.Generic.List[string]]::new()
    foreach ($o in $toCheck) {
      $pool = if ($lr.Dll -eq 'worker') { $workerStrings } elseif ($strings.ContainsKey($o)) { $strings[$o] } else { @() }
      $hit = $false; foreach ($s in $pool) { if (Test-Lit $s $lr) { $hit = $true; break } }
      if (-not $hit) { $missing.Add($(if ($lr.Dll -eq 'worker') { "worker $o$(if (-not $hasWorker) { ' (no TwinCells.SteamWorker.dll)' })" } elseif ($builtParts -ccontains $o -or $o -eq 'platform') { $o } else { "$o (not built)" })) }
    }
    if ($missing.Count) { $fail.Add("literal-missing`t$($lr.Kind) '$($lr.Literal)' ($($lr.Match), parts.json row $($lr.Row)) is loaded by no type of: $($missing -join ', ')") }
    else { $litFound++ }
  }
  $out.Add("   built owners: platform$(if ($builtParts.Count) { ',' + ($builtParts -join ',') } else { ' (no part built)' }); type-origin $TypeOrigin")
}
$out.Add("   check rows: $($checkRows.Count) (checked $litChecked, found $litFound, later $litLater); excluded rows: $litExcluded")

$verdict = if ($fail.Count -gt 0) { 'FAIL' } elseif ($partial) { 'PARTIAL' } else { 'PASS' }
$out.Add(''); $out.Add("## violations ($($fail.Count))"); foreach ($l in $fail) { $out.Add($l) }
$out.Add('')
$out.Add("G11: $verdict names=$($cnt.canonical) aliases=$($cnt.alias) inner=$($cnt.inner) launcherCleared=$launcherCleared canonicalCleared=$canonicalCleared literals=$litFound/$litChecked later=$litLater excluded=$litExcluded")
if ($ReportDir) { New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null; [IO.File]::WriteAllLines((Join-Path $ReportDir 'G11.txt'), [string[]]$out) }
foreach ($l in $out) { Write-Host $l }
if ($fail.Count -eq 0) { exit 0 } else { exit 1 }
