[CmdletBinding()]
param(
  # The built assembly to check (normally <OutDir>/mod/TwinCells/TwinCells.dll).
  [Parameter(Mandatory)][string]$Dll,
  # DeadCellsMultiplayerMod.dll of the 0.5.1 release (SHA-256 checked). Default: build/local.json ReleaseDll.
  [string]$ReleaseDll,
  # M0a: raw comparison, only the differences in il-m0a-known.txt may appear, and all of them must.
  # allowlist: normalised comparison, every difference must be listed in -Allowlist with its content hash, and every
  # listed entry must occur.
  [ValidateSet('M0a', 'allowlist')][string]$Mode = 'M0a',
  [string]$Allowlist,
  # Folder for the IL and metadata dumps and the report (created; existing files with the same names are overwritten).
  [Parameter(Mandatory)][string]$ReportDir,
  # Allowlist mode only: rewrite the hash column of the allowlist entries that match a difference with the built
  # content hash (no entry is added or removed), then check. For use after an intended edit; review the file diff.
  [switch]$UpdateHashes,
  # all (default): the whole assembly, exactly as in M0. legacy (M1, migration design gate G-IL): only the legacy/ part of
  # the built assembly, against the whole release, in allowlist mode with il-allowlist-legacy.txt (see below).
  [ValidateSet('all', 'legacy')][string]$Scope = 'all',
  # -Scope legacy: the build's type-origin.tsv. Default: <OutDir>/type-origin.tsv for <OutDir>/mod/TwinCells/<Dll>.
  [string]$TypeOrigin,
  # -Scope legacy: the reviewed src/ exemptions (M1 B1 review round 4). Default: build/gates/il-legacy-src-exempt.txt.
  [string]$SrcExempt
)
# Gate G-IL: token-independent comparison of a built DLL against the DeadCellsMultiplayerMod 0.5.1 release (378BE6B0).
# ILTool.cs lists every type, field and method body with operands resolved to names (so metadata token numbers do not
# matter), and the metadata that changes behaviour without changing a body: type flags, base types, interfaces, custom
# attributes everywhere, method and field flags, P/Invoke maps, constants, RVA data, overrides, locals, properties,
# events, assembly/module identity and attributes, references, resources and PE flags. Read-only: nothing from either
# assembly is loaded for execution. The comparison code lives in build/gates/ILCompare.psm1 (moved there unchanged, M1
# B1b); -Scope all runs exactly the M0 gate.
#
# -Scope legacy (M1 B1b). The built side is filtered by the build's type-origin.tsv before the comparison:
#   - a type is in scope when the origin of its OUTERMOST declared type contains 'legacy' (compiler-made nested types
#     such as closures, iterators and delegate caches inherit it), or 'src' or 'generated' (last item); parts/ and worker
#     types are out of scope (G-PARITY covers parts/);
#   - <Module> and the assembly-level rows (assembly, module, PE, assembly and module references, resources, exported
#     types) are compared as in M0: a reference or resource that M1 code adds needs a reviewed allowlist row;
#   - compiler-made top-level types that no source declares (<PrivateImplementationDetails>, <>y__InlineArrayN`1,
#     <>z__*, <>f__AnonymousType*, embedded attributes) are compared for the members both sides have; members only the
#     build has are ignored (another origin's code made them; a legacy body that uses one differs from the release and
#     is reported on its own), members only the release has are reported;
#   - a type that is neither declared nor compiler-made fails the gate;
#   - every src/ and generated type is in scope too, with all its nested types (M1 B1 review round 4, fail closed; round
#     2 took only the src types the allowlist pinned, so deleting a pin row unpinned its type): the M0 start-up safety
#     code (StartupGate, LegacyGuard, EnvironmentPins, ProxyMemberCheck, ...) stays IL-pinned by its type-added rows, an
#     edit needs a reviewed -UpdateHashes re-pin, and a new src/ type is an off-list difference until it gets a reviewed
#     type-added row or an exemption row of build/gates/il-legacy-src-exempt.txt (type, reason; top-level TwinCells.*
#     types of origin src only, every row must name a type of the build). A src/ type that shadows a framework type
#     (System.*) can therefore never leave the scope. Review round 5 (finding "types with origin 'generated+src' are
#     dropped, and an M0 start-up type can be exempted"): the origin is split at '+' (a partial type declared in src/ and
#     build/generated/ is in scope through either part; one with a legacy part is in scope as legacy), and the M0 src/ type
#     set is a fixed list here ($M0SrcTypes): each must be a type of origin exactly 'src' with its type-added row in the
#     allowlist and no exemption row; anything else is a scope failure.
# The release side is not filtered (all of it is legacy code). Allowlist: build/gates/il-allowlist-legacy.txt = the M0
# list without the compiler-made inline-array types, plus the M1 legacy entries of each batch.
# Exit code 0 = PASS, 1 = FAIL, 2 = error.
$ErrorActionPreference = 'Stop'
$ReleaseSha = '378BE6B0B8517A2C2F50A7A95DD240A4F9026F34AE0FDE1A40576D0E77520D28'
# M1 B1 review round 5: the M0 src/ types (the start-up safety code and the M0 compatibility layer, type-origin.tsv of the
# M0 build m0b-fixes and of m1-b01g), pinned independently of the allowlist rows: never exempted, always IL-pinned.
$M0SrcTypes = @('TwinCells.Compat.LegacyNames', 'TwinCells.Compat.LobbyVerdict', 'TwinCells.Compat.PeerCompat', 'TwinCells.Compat.PeerKind',
  'TwinCells.Identity.Product', 'TwinCells.Settings.LegacySettingsImport', 'TwinCells.Settings.LegacySettingsImportResult',
  'TwinCells.Settings.MenuConfigLocation', 'TwinCells.Startup.EnvironmentPins', 'TwinCells.Startup.LegacyGuard', 'TwinCells.Startup.LoadedAssemblyFacts',
  'TwinCells.Startup.ModFolderFacts', 'TwinCells.Startup.ProxyMemberCheck', 'TwinCells.Startup.StartupGate', 'TwinCells.UI.GameLanguage')
$GateDir = $PSScriptRoot
$BuildDir = Split-Path $GateDir -Parent
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  Import-Module (Join-Path $GateDir 'ILCompare.psm1') -DisableNameChecking -Force
  if ($Scope -eq 'legacy') {
    if ($PSBoundParameters.ContainsKey('Mode') -and $Mode -ne 'allowlist') { throw '-Scope legacy runs in allowlist mode only' }
    $Mode = 'allowlist'
    if (-not $Allowlist) { $Allowlist = Join-Path $GateDir 'il-allowlist-legacy.txt' }
    if (-not $TypeOrigin) { $TypeOrigin = Join-Path (Split-Path (Split-Path (Split-Path ([IO.Path]::GetFullPath($Dll)) -Parent) -Parent) -Parent) 'type-origin.tsv' }
    if (-not (Test-Path -LiteralPath $TypeOrigin)) { throw "type-origin.tsv not found: $TypeOrigin (pass -TypeOrigin)" }
  } elseif ($TypeOrigin) { throw '-TypeOrigin needs -Scope legacy' }
  if ($UpdateHashes -and $Mode -ne 'allowlist') { throw '-UpdateHashes needs -Mode allowlist' }
  if (-not $ReleaseDll) {
    $lj = Join-Path $BuildDir 'local.json'
    if (Test-Path -LiteralPath $lj) { $ReleaseDll = [string](Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).ReleaseDll }
  }
  if (-not $ReleaseDll) { throw '-ReleaseDll (or build/local.json ReleaseDll) is required' }
  if (-not $Allowlist) { $Allowlist = Join-Path $GateDir 'il-allowlist.txt' }
  $relHash = (Get-FileHash -LiteralPath $ReleaseDll -Algorithm SHA256).Hash
  if ($relHash -ne $ReleaseSha) { throw "release DLL SHA-256 is $relHash, expected $ReleaseSha" }
  $dllHash = (Get-FileHash -LiteralPath $Dll -Algorithm SHA256).Hash
  New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null
  Initialize-ILTool $GateDir
  $pa = Join-Path $ReportDir 'release'; $pb = Join-Path $ReportDir 'built'
  $na = [ILTool]::Dump([IO.Path]::GetFullPath($ReleaseDll), $pa)
  $nb = [ILTool]::Dump([IO.Path]::GetFullPath($Dll), $pb)
  $ma = [ILTool]::DumpMeta([IO.Path]::GetFullPath($ReleaseDll), $pa)
  $mb = [ILTool]::DumpMeta([IO.Path]::GetFullPath($Dll), $pb)
  if ($Scope -eq 'legacy') { $origins = Read-TypeOrigin $TypeOrigin }
} catch { Write-Host "G-IL ERROR: $($_.Exception.Message)"; exit 2 }

$lines = [Collections.Generic.List[string]]::new()
$scopeFail = [Collections.Generic.List[string]]::new()
if ($Scope -eq 'all') {
  $rawA = Read-ILDump $pa $false; $rawB = Read-ILDump $pb $false
  $raw = Get-ILDiff $rawA $rawB
  $normA = Read-ILDump $pa $true; $normB = Read-ILDump $pb $true
  $norm = Get-ILDiff $normA $normB
  $mA = Count-Methods $pa; $mB = Count-Methods $pb
  $lines.Add("G-IL mode=$Mode")
  $lines.Add("release: $ReleaseSha")
  $lines.Add("built:   $dllHash")
  $lines.Add("method bodies dumped: release=$na built=$nb; methods (incl. bodiless): release=$mA built=$mB; metadata lines: release=$ma built=$mb")
  $lines.Add("types: release=$($rawA.types.Count) built=$($rawB.types.Count)")
  $lines.Add("raw: identical methods (body and metadata) $($raw.same) of $mA (release), changed $($raw.changed); difference entries $($raw.entries.Count)")
  $lines.Add("normalised: method keys release=$($normA.methods.Count) built=$($normB.methods.Count), identical $($norm.same), changed $($norm.changed); difference entries $($norm.entries.Count)")
} else {
  $tA = Read-ILDumpTables $pa $true
  $normA = Complete-ILDump $tA
  $tB = Read-ILDumpTables $pb $true
  # M1 B1 review round 4 (finding "deleting a pinned src type's rows unpins it"; fail closed): EVERY src/ and generated
  # type is in scope, with all its nested types, unless a reviewed row of build/gates/il-legacy-src-exempt.txt (type,
  # reason) exempts it; an exemption names a TwinCells.* type of origin src that exists. So deleting a type-added row
  # makes its type an off-list difference (FAIL) instead of dropping it from the scope, and a src/ type that shadows a
  # framework type (System.*) can never be exempted.
  $exemptFile = if ($SrcExempt) { $SrcExempt } else { Join-Path $GateDir 'il-legacy-src-exempt.txt' }
  $exempt = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  if (Test-Path -LiteralPath $exemptFile) {
    $ln = 0
    foreach ($l in [IO.File]::ReadAllLines($exemptFile)) {
      $ln++
      if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
      $c = $l.Split("`t")
      if ($c.Count -ne 2 -or $c[1].Trim().Length -eq 0) { $scopeFail.Add("il-legacy-src-exempt.txt:$ln`: 2 columns (type, reason) expected"); continue }
      if (-not $c[0].StartsWith('TwinCells.', [StringComparison]::Ordinal) -or $c[0].Contains('/')) { $scopeFail.Add("il-legacy-src-exempt.txt:$ln`: only a top-level TwinCells.* type may be exempted: $($c[0])"); continue }
      if (-not $origins.ContainsKey($c[0]) -or $origins[$c[0]] -cne 'src') { $scopeFail.Add("il-legacy-src-exempt.txt:$ln`: $($c[0]) is no src/ type of this build (unused exemption)"); continue }
      [void]$exempt.Add($c[0])
    }
  }
  # review round 5: the origin's '+' components decide (a src/ + build/generated/ partial type is in scope through either);
  # only a type of origin exactly 'src' can be exempted
  $inScope = { param($o, $t)
    $parts = @($o.Split('+'))
    ($parts -ccontains 'legacy') -or ((($parts -ccontains 'src') -or ($parts -ccontains 'generated')) -and $null -ne $t -and -not ($o -ceq 'src' -and $exempt.Contains($t.Split('/')[0]))) }.GetNewClosure()
  # M1 B3c (gap G2-B3-5): the detail count uses the scope filter's own test (an exemption covers its nested types: the
  # outer type decides), so it counts the src types the scope keeps
  $pinnedSrc = @($origins.Keys | Where-Object { $p = @($origins[$_].Split('+')); (($p -ccontains 'src') -or ($p -ccontains 'generated')) -and -not ($origins[$_] -ceq 'src' -and $exempt.Contains($_.Split('/')[0])) })
  # review round 5: the fixed M0 src/ type set stays pinned whatever the lists say
  $allowRows = @([IO.File]::ReadAllLines($Allowlist) | Where-Object { $_.Trim().Length -gt 0 -and -not $_.StartsWith('#') } | ForEach-Object { $c = $_.Split("`t"); "$($c[0])`t$($c[1])" })
  foreach ($t in $M0SrcTypes) {
    if (-not $origins.ContainsKey($t)) { $scopeFail.Add("M0 src/ type $t is missing from type-origin.tsv"); continue }
    if ($origins[$t] -cne 'src') { $scopeFail.Add("M0 src/ type $t has origin '$($origins[$t])', not 'src' (an M0 type is declared in src/ only)") }
    if ($exempt.Contains($t)) { $scopeFail.Add("M0 src/ type $t has an exemption row (il-legacy-src-exempt.txt): the M0 start-up and compatibility code is never exempted") }
    if ($allowRows -cnotcontains "type-added`t$t") { $scopeFail.Add("M0 src/ type $t has no type-added row in $([IO.Path]::GetFileName($Allowlist)) (its IL pin)") }
  }
  $sel = Select-ILScope $tB $origins $inScope $tA
  $normB = Complete-ILDump $sel.tables
  $norm = Get-ILDiff $normA $normB
  foreach ($u in $sel.unknown) { $scopeFail.Add("type without origin (neither declared in type-origin.tsv nor compiler-made): $u") }
  $byOrigin = [ordered]@{}; foreach ($o in $origins.Values) { if (-not $byOrigin.Contains($o)) { $byOrigin[$o] = 0 }; $byOrigin[$o]++ }
  $lines.Add("G-IL mode=$Mode scope=legacy")
  $lines.Add("release: $ReleaseSha")
  $lines.Add("built:   $dllHash")
  $lines.Add("type-origin: $TypeOrigin ($($origins.Count) declared types: $(($byOrigin.Keys | ForEach-Object { "$_=$($byOrigin[$_])" }) -join ' '))")
  $lines.Add("method bodies dumped: release=$na built=$nb; metadata lines: release=$ma built=$mb")
  $lines.Add("scope: built rows kept (legacy and $($pinnedSrc.Count) src types; $($exempt.Count) exempted by il-legacy-src-exempt.txt) $($sel.kept), dropped (other origins) $($sel.dropped); compiler-made rows kept $($sel.synthKept), dropped $($sel.synthDropped); types without origin $($sel.unknown.Count)")
  $lines.Add("types: release=$($normA.types.Count) built(in scope)=$($normB.types.Count) built(all)=$($tB.types.Count)")
  $lines.Add("normalised: method keys release=$($normA.methods.Count) built(in scope)=$($normB.methods.Count), identical $($norm.same), changed $($norm.changed); difference entries $($norm.entries.Count)")
}
$pass = $true
if ($Mode -eq 'M0a') {
  $known = Read-List (Join-Path $GateDir 'il-m0a-known.txt')
  $cmp = Compare-List $raw.entries $known $false
  # Every known difference must occur (review R1-3): a vanished one means the build is not the M0a build.
  $pass = ($cmp.offList.Count -eq 0) -and ($cmp.mismatch.Count -eq 0) -and ($cmp.unused.Count -eq 0) -and ($cmp.dups.Count -eq 0) -and ($mA -eq $mB)
  $lines.Add(''); $lines.Add("## raw differences ($($raw.entries.Count)): kind, key, built hash, (what changed)"); foreach ($e in $raw.entries) { $lines.Add((Show $e)) }
  $lines.Add(''); $lines.Add("## differences not in il-m0a-known.txt ($($cmp.offList.Count))"); foreach ($e in $cmp.offList) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## hash mismatches ($($cmp.mismatch.Count))"); foreach ($e in $cmp.mismatch) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## known differences that did not occur ($($cmp.unused.Count))"); foreach ($e in $cmp.unused) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## duplicate list entries ($($cmp.dups.Count))"); foreach ($e in $cmp.dups) { $lines.Add($e) }
} else {
  if ($UpdateHashes) {
    $hashOf = @{}; foreach ($d in $norm.entries) { $hashOf["$($d.Kind)`t$($d.Key)"] = $d.Hash }
    $src = [IO.File]::ReadAllText($Allowlist); $nl = if ($src.Contains("`r`n")) { "`r`n" } else { "`n" }
    $updated = 0; $outLines = [Collections.Generic.List[string]]::new()
    foreach ($l in ($src -split "`r?`n")) {
      if ($l.Trim().Length -gt 0 -and -not $l.StartsWith('#')) {
        $c = $l.TrimEnd().Split("`t"); $k = "$($c[0])`t$($c[1])"
        if ($hashOf.ContainsKey($k)) {
          $nlv = "$k`t$($hashOf[$k])"
          if ($nlv -cne $l) { $updated++ }
          $l = $nlv
        }
      }
      $outLines.Add($l)
    }
    while ($outLines.Count -gt 0 -and $outLines[$outLines.Count - 1] -eq '') { $outLines.RemoveAt($outLines.Count - 1) }
    [IO.File]::WriteAllText($Allowlist, (($outLines -join $nl) + $nl), [Text.UTF8Encoding]::new($false))
    $lines.Add("allowlist hashes rewritten: $updated line(s) in $Allowlist (review the file diff)")
  }
  $allow = Read-List $Allowlist
  $cmp = Compare-List $norm.entries $allow $true
  $pass = ($cmp.offList.Count -eq 0) -and ($cmp.mismatch.Count -eq 0) -and ($cmp.noHash.Count -eq 0) -and ($cmp.unused.Count -eq 0) -and ($cmp.dups.Count -eq 0) -and ($scopeFail.Count -eq 0)
  $lines.Add("allowlist: $Allowlist ($($allow.Count) entries)")
  $lines.Add(''); $lines.Add("## normalised differences ($($norm.entries.Count)): kind, key, built hash, (what changed)"); foreach ($e in $norm.entries) { $lines.Add((Show $e)) }
  $lines.Add(''); $lines.Add("## differences not on the allowlist ($($cmp.offList.Count))"); foreach ($e in $cmp.offList) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## hash mismatches: listed, but the built content differs from the pinned hash ($($cmp.mismatch.Count))"); foreach ($e in $cmp.mismatch) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## listed without the required hash ($($cmp.noHash.Count))"); foreach ($e in $cmp.noHash) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## unused allowlist entries: listed but not a difference ($($cmp.unused.Count))"); foreach ($e in $cmp.unused) { $lines.Add($e) }
  $lines.Add(''); $lines.Add("## duplicate allowlist entries ($($cmp.dups.Count))"); foreach ($e in $cmp.dups) { $lines.Add($e) }
  if ($Scope -eq 'legacy') { $lines.Add(''); $lines.Add("## scope failures ($($scopeFail.Count))"); foreach ($e in $scopeFail) { $lines.Add($e) } }
}
$lines.Add('')
$verdict = if ($pass) { 'PASS' } else { 'FAIL' }
if ($Scope -eq 'all') {
  $verdictLine = "G-IL $Mode`: $verdict"
  $report = Join-Path $ReportDir "G-IL-$Mode.txt"
} else {
  $verdictLine = "G-IL: $verdict legacy methods=$($normB.methods.Count) equal=$($norm.same) allowlisted=$($allow.Count - $cmp.unused.Count) unused=$($cmp.unused.Count)"
  # M1 B1 review round 3: a FAIL line counts every failing kind (the PASS grammar of migration design section 3 is unchanged)
  if (-not $pass) { $verdictLine += " mismatch=$($cmp.mismatch.Count) offList=$($cmp.offList.Count) noHash=$($cmp.noHash.Count) dups=$($cmp.dups.Count) scope=$($scopeFail.Count)" }
  $report = Join-Path $ReportDir 'G-IL-legacy.txt'
}
$lines.Add($verdictLine)
[IO.File]::WriteAllLines($report, [string[]]$lines)
$max = 60
foreach ($l in $lines) { if ($max-- -le 0) { Write-Host "... (full report: $report)"; Write-Host $verdictLine; break }; Write-Host $l }
if ($max -gt 0) { Write-Host "report: $report" }
if ($pass) { exit 0 } else { exit 1 }
