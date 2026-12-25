[CmdletBinding()]
param(
  # The Alpha2 pack build (build/local.json ParityPackBuild): inputs/parts.json, CoopPack.dll, CoopSteamInviteWorker.dll and
  # source/ (the 183 SRC files), each checked against its pin below.
  [string]$PackBuild,
  # The R-opt entry of the parity cache (a folder <ParityCache>/ropt-<key>/ written by Build-ParityRef.ps1): its
  # type-origin.tsv and parts.tsv map each Alpha2 type to its part. Read only; checked against its result.json.
  [Parameter(Mandatory)][string]$ROpt,
  # A TwinCells.dll whose TwinCells.Platform.SwitchTable (Describe(), the G11 reading contract) says which contract names
  # the platform reads at install time.
  [Parameter(Mandatory)][string]$Dll,
  # The worker sources (build/local.json ParityWorkerSource): SteamPresenceReliability.cs and SteamInviteRuntime.cs, pinned
  # below as in Build-ParityRef.ps1; only for the files column of the worker literals.
  [string]$WorkerSource,
  # Default: build/contract-literals.txt.
  [string]$Out,
  # Compare with the file instead of writing it (exit 1 when the generated rows differ).
  [switch]$Check
)
# The one-time generator of build/contract-literals.txt, the data of gate G11 rule 3 (migration design section 3, G11 row;
# section 10 item 14; batch B2c). Kept in the repository so a reviewer can regenerate the file and compare (-Check).
# Offline and read-only except -Out; never reads the audit pair.
#
# The literals: the parts.json fields the pack's G5 read (Alpha2 verification files:914-923): per part harmonyIds,
# switches, switchFragments, logPrefix, workerLiterals and the row switch; wireTokens, configNames and packSwitches; plus
# the pack's own log prefix "[CoopPack]" (PackLog.cs), listed so that its exclusion (D-M1-11) is explicit. Match modes as
# in G5: logPrefix = a string that starts with "<prefix> ", wireToken = a substring, everything else exact; worker
# literals are strings of the worker DLL (TwinCells.SteamWorker.dll from B4; CoopSteamInviteWorker.dll 3D574B49 in Alpha2).
# One row per distinct (literal, match, dll); '_DISABLE' is a fragment of both CoopLobby and CoopOpt.
#
# Owners (who must load the literal in TwinCells.dll, checked per owner by G11 once the owner is built): the parts whose
# types load the literal (ldstr) in CoopPack.dll 3D0A5880, by R-opt's type-origin.tsv (the same type names); a literal
# that only the pack runtime loads belongs to 'platform' (src/, where SwitchTable reads the COOP_PACK_* names). Reviewed
# adjustments, each named in the row's note:
#   - a literal the pack runtime loads besides parts (CsfRollback.cs: the CSF Harmony ids) is required in the parts only;
#     CsfRollback becomes part 19's AfterRollback (migration design 4.1 row B10);
#   - 'platform' is added to every literal the switch table declares as an install-time name (canonical, alias, qa,
#     internal, retired), because SwitchTable.Read reads it (migration design 1.6);
#   - $LeavesPart: the names the design moves out of a part (1.6 rows 1 and 2: promoted aliases, the part keeps no inner
#     read; the retired COOP_QA_OPT_T3_SYMBOLIC of part 20).
# Files: every SRC file (source/<folder>/<file>; for a worker literal the worker source, worker:<file>) that holds the
# literal in a C# string literal (text scan after the comments are blanked, M1 B3c gap G2-B3-6; the same match mode), for
# the reviewer; G11 does not read them.
# Status 'excluded' (G11 hard-codes the same reviewed list): the VERSION literals of D-M1-13 (LobbyVersion.cs and
# LobbyVersionRules.cs are not compiled, CoopLobby.cs drops its VERSION row) and the [CoopPack] prefix of D-M1-11.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..'))
$Pins = @{
  PartsJson = '43E5423C54EBCB39883DA2395DF55592FEBE779FCBF88A1442107D56B2C979A3'
  Pack      = '3D0A58807946E01A8E68683905EF96A7757185470476AFA5550FB09F6F58C2D1'
  Worker    = '3D574B4977FD91F2DE7CC3292254678CAABA874BC0A646A5CC05C7BD16DF2C8B'
  'SteamPresenceReliability.cs' = '9DD783DA26E27D99785FFE5F337E3F55AE9C08AA87FB1D881E054A99CD9287CF'
  'SteamInviteRuntime.cs'       = '4C6632FEE888B5B4FD4FD68B8D0E44B10B86A6117211EEE6DD02313211F62A0B'
}
$Excluded = [ordered]@{
  'CoopFrameFix.PositionGate.20261110' = 'network design batch 1: NetNode owns position admission; part 07 no longer installs either position hook'
  'CoopLobby.Version.20261112' = 'D-M1-13: the Harmony id of LobbyVersion.cs, which M1 does not compile'
  'VERSION'                    = 'D-M1-13: the VERSION row of CoopLobby.cs Parts (COOP_LOBBY_VERSION_DISABLE is accepted by SwitchTable under its full name)'
  '+TwinCells-Alpha2'          = 'D-M1-13: the VERSION token of LobbyVersion.cs and LobbyVersionRules.cs'
  '[CoopPack]'                 = 'D-M1-11: the pack prefix; [CoopPack] lines are no longer printed (ModuleHost prints [TwinCells.Modules])'
  'CCMB1|'                     = 'NET13 B56: protocol 113 carries the damage of the guest''s own hit, so Part B of part 24 and its capability exchange are deleted'
}
$LeavesPart = [ordered]@{
  'COOP_CORPSE_ROTATION_DISABLE'  = @('01-CorpseRotation', 'migration design 1.6 row 1: promoted to an install-time alias, no inner read')
  'COOP_SYNC_DISABLE_DEAD_CAMERA' = @('02-DeadCamera', 'migration design 1.6 row 2: promoted to an install-time alias, no inner read')
  'COOP_QA_OPT_T3_SYMBOLIC'       = @('20-Opt', 'migration design 1.6 retired row: SwitchTable reports it "ignored (retired)"')
  'COOP_COMBO_PARTB_DISABLE'      = @('24-Combo', 'NET13 B56: Part B is deleted; SwitchTable reports it "ignored (retired)"')
  'CoopLobby.Cap.20261110'        = @('24-Combo', 'NET13 B56: ComboFixWire.cs, which named it in HarmonyMethod.after, is deleted')
}
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  $local = @{}
  $lj = Join-Path $RepoRoot 'build\local.json'
  if (Test-Path -LiteralPath $lj) { (Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $local[$_.Name] = [string]$_.Value } }
  if (-not $PackBuild) { $PackBuild = $local['ParityPackBuild'] }
  if (-not $WorkerSource) { $WorkerSource = $local['ParityWorkerSource'] }
  if (-not $Out) { $Out = Join-Path $RepoRoot 'build\contract-literals.txt' }
  foreach ($p in @($PackBuild, $ROpt, $Dll, $WorkerSource, $Out)) { if ($p -and $p -match '-Audit-(Host|Client)') { throw "audit pair path refused: $p" } }
  if (-not $PackBuild) { throw '-PackBuild (or build/local.json ParityPackBuild) is required' }
  function Pin([string]$path, [string]$sha) { $h = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash; if ($h -ne $sha) { throw "$path is $h, pinned $sha" } }
  $partsJson = Join-Path $PackBuild 'inputs\parts.json'; Pin $partsJson $Pins.PartsJson
  $packDll = Join-Path $PackBuild 'CoopPack.dll'; Pin $packDll $Pins.Pack
  $workerDll = Join-Path $PackBuild 'CoopSteamInviteWorker.dll'; Pin $workerDll $Pins.Worker
  $src = Join-Path $PackBuild 'source'
  if (-not $WorkerSource) { throw '-WorkerSource (or build/local.json ParityWorkerSource) is required' }
  foreach ($wf in 'SteamPresenceReliability.cs', 'SteamInviteRuntime.cs') { Pin (Join-Path $WorkerSource $wf) $Pins[$wf] }
  $rj = Get-Content -Raw -LiteralPath (Join-Path $ROpt 'result.json') | ConvertFrom-Json
  foreach ($f in 'type-origin.tsv', 'parts.tsv') { Pin (Join-Path $ROpt $f) ([string]$rj.files.$f) }
  if (-not ('TwinCells.Gates.G11Meta' -as [type])) { Add-Type -Path (Join-Path $GateDir 'G11Meta.cs') -CompilerOptions '/nowarn:1701' }
} catch { Write-Host "New-ContractLiterals ERROR: $($_.Exception.Message)"; exit 2 }

# ---------- inputs ----------
$j = Get-Content -Raw -LiteralPath $partsJson | ConvertFrom-Json
$origin = @{}; foreach ($l in [IO.File]::ReadAllLines((Join-Path $ROpt 'type-origin.tsv'))) { if ($l -match '^#' -or -not $l) { continue }; $c = $l.Split("`t"); $origin[$c[0]] = $c[1] }
$folderOf = @{}; $rowOf = @{}
foreach ($l in [IO.File]::ReadAllLines((Join-Path $ROpt 'parts.tsv'))) { if ($l -match '^#' -or -not $l) { continue }; $c = $l.Split("`t"); $folderOf[$c[1]] = $c[0]; $rowOf[$c[1]] = [int]$c[0].Substring(0, 2) }
if ($folderOf.Count -ne 30) { throw "R-opt parts.tsv lists $($folderOf.Count) parts, not 30" }
function OriginOf([string]$t) { $x = $t; while ($true) { if ($origin.ContainsKey($x)) { return $origin[$x] }; $i = $x.LastIndexOf('/'); if ($i -lt 0) { return $null }; $x = $x.Substring(0, $i) } }
$ld = foreach ($l in [TwinCells.Gates.G11Meta]::LdstrByType($packDll)) { $i = $l.IndexOf("`t"); [pscustomobject]@{ Origin = (OriginOf $l.Substring(0, $i)); S = $l.Substring($i + 1) } }
$unmapped = @($ld | Where-Object { -not $_.Origin })
if ($unmapped.Count) { throw "$($unmapped.Count) ldstr of CoopPack.dll in types without an R-opt origin" }
$workerStrings = [TwinCells.Gates.G11Meta]::UserStrings($workerDll)
# the switch table's install-time names (G11 reading contract)
$alc = [Runtime.Loader.AssemblyLoadContext]::new("NCL-$([Guid]::NewGuid().ToString('N'))", $true)
try {
  $asm = $alc.LoadFromStream([IO.MemoryStream]::new([IO.File]::ReadAllBytes([IO.Path]::GetFullPath($Dll))))
  $describe = [string[]]$asm.GetType('TwinCells.Platform.SwitchTable', $true).GetMethod('Describe').Invoke($null, $null)
} finally { $alc.Unload() }
$installNames = @{}
foreach ($l in $describe) { $c = $l.Split("`t"); if ($c[0] -in 'canonical', 'alias', 'qa', 'internal', 'retired') { $installNames[$c[2]] = $c[0] } }
# SRC string literals per file, for the files column. M1 B3c (gap G2-B3-6): comments are blanked first (Roslyn trivia:
# single-line, multi-line and documentation comments), so a literal that a file holds only in a comment no longer lists
# that file (the column is "SRC files holding the literal in a string literal").
if (-not ('Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree' -as [type])) { [void][Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')) }
$CommentKinds = @('SingleLineCommentTrivia', 'MultiLineCommentTrivia', 'SingleLineDocumentationCommentTrivia', 'MultiLineDocumentationCommentTrivia')
function Remove-Comments([string]$text) {
  $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($text)
  $chars = $text.ToCharArray()
  foreach ($tr in $tree.GetRoot().DescendantTrivia($null, $true)) {
    if ($CommentKinds -notcontains [string][Microsoft.CodeAnalysis.CSharp.CSharpExtensions]::Kind($tr)) { continue }
    for ($i = $tr.Span.Start; $i -lt $tr.Span.End; $i++) { if ($chars[$i] -ne "`n" -and $chars[$i] -ne "`r") { $chars[$i] = ' ' } }
  }
  [string]::new($chars)
}
$srcText = [ordered]@{}
foreach ($f in Get-ChildItem -LiteralPath $src -Recurse -Filter *.cs -File | Sort-Object FullName) {
  $rel = $f.FullName.Substring($src.Length + 1).Replace('\', '/')
  $srcText[$rel] = @([regex]::Matches((Remove-Comments ([IO.File]::ReadAllText($f.FullName))), '"((?:[^"\\\r\n]|\\.)*)"') | ForEach-Object { $_.Groups[1].Value })
}
if ($srcText.Count -ne 183) { throw "SRC holds $($srcText.Count) .cs files, not 183" }
$workerText = [ordered]@{}
foreach ($wf in 'SteamPresenceReliability.cs', 'SteamInviteRuntime.cs') { $workerText["worker:$wf"] = @([regex]::Matches((Remove-Comments ([IO.File]::ReadAllText((Join-Path $WorkerSource $wf)))), '"((?:[^"\\\r\n]|\\.)*)"') | ForEach-Object { $_.Groups[1].Value }) }

# ---------- literals ----------
$rows = [ordered]@{}
function Add-Literal([string]$lit, [string]$kind, [string]$match, [string]$dll, [string]$row, [string]$source) {
  if ([string]::IsNullOrEmpty($lit)) { throw "empty literal ($kind, $source)" }
  if ($lit.Contains("`t") -or $lit.Contains("`n") -or $lit.Contains("`r")) { throw "literal with a TAB or line break: $source" }
  $key = "$lit`t$match`t$dll"
  if (-not $rows.Contains($key)) { $rows[$key] = [pscustomobject]@{ Lit = $lit; Kinds = [Collections.Generic.List[string]]::new(); Match = $match; Dll = $dll; Rows = [Collections.Generic.List[string]]::new(); Sources = [Collections.Generic.List[string]]::new() } }
  $r = $rows[$key]
  if (-not $r.Kinds.Contains($kind)) { $r.Kinds.Add($kind) }
  if (-not $r.Rows.Contains($row)) { $r.Rows.Add($row) }
  $r.Sources.Add($source)
}
foreach ($p in $j.parts) {
  $n = [string]$p.name; $row = [string]$rowOf[$n]
  if (-not $row) { throw "parts.json part $n is not in R-opt parts.tsv" }
  foreach ($h in @($p.harmonyIds)) { Add-Literal $h 'harmonyId' 'exact' 'main' $row "$n.harmonyIds" }
  foreach ($h in @($p.switches)) { Add-Literal $h 'switch' 'exact' 'main' $row "$n.switches" }
  foreach ($h in @($p.switchFragments)) { Add-Literal $h 'switchFragment' 'exact' 'main' $row "$n.switchFragments" }
  if ($p.logPrefix) { Add-Literal $p.logPrefix 'logPrefix' 'prefix' 'main' $row "$n.logPrefix" }
  foreach ($h in @($p.workerLiterals)) { Add-Literal $h 'workerLiteral' 'exact' 'worker' $row "$n.workerLiterals" }
  Add-Literal $p.switch 'partSwitch' 'exact' 'main' $row "$n.switch"
}
foreach ($t in @($j.wireTokens)) { Add-Literal $t 'wireToken' 'substring' 'main' '-' 'wireTokens' }
foreach ($t in @($j.configNames)) { Add-Literal $t 'configName' 'exact' 'main' '-' 'configNames' }
foreach ($pp in $j.packSwitches.PSObject.Properties) { Add-Literal ([string]$pp.Value) 'packSwitch' 'exact' 'main' '-' "packSwitches.$($pp.Name)" }
Add-Literal '[CoopPack]' 'logPrefix' 'prefix' 'main' '-' 'pack (PackLog.cs)'

function Test-Match([string]$s, [string]$lit, [string]$match) {
  switch ($match) { 'exact' { return $s -ceq $lit } 'prefix' { return $s.StartsWith($lit + ' ', [StringComparison]::Ordinal) } 'substring' { return $s.Contains($lit) } }
  throw "match mode $match"
}
$dataRows = [Collections.Generic.List[string]]::new()
$report = [Collections.Generic.List[string]]::new()
$counts = @{ check = 0; excluded = 0 }
foreach ($r in $rows.Values) {
  $notes = [Collections.Generic.List[string]]::new()
  $ilOwners = [Collections.Generic.List[string]]::new()
  if ($r.Dll -eq 'worker') {
    if (-not @($workerStrings | Where-Object { Test-Match $_ $r.Lit $r.Match }).Count) { throw "worker literal '$($r.Lit)' is not a string of CoopSteamInviteWorker.dll" }
    foreach ($row in $r.Rows) { $ilOwners.Add(($folderOf.GetEnumerator() | Where-Object { $rowOf[$_.Key] -eq [int]$row }).Value) }
  } else {
    $hits = @($ld | Where-Object { Test-Match $_.S $r.Lit $r.Match } | ForEach-Object Origin | Sort-Object -Unique)
    if (-not $hits.Count) { throw "literal '$($r.Lit)' ($($r.Match)) is loaded by no type of CoopPack.dll" }
    foreach ($h in $hits) { $ilOwners.Add($(if ($h -eq 'pack') { 'pack' } else { $h.Substring(6) })) }
  }
  $owners = [Collections.Generic.List[string]]::new()
  foreach ($o in $ilOwners) { if ($o -ne 'pack') { $owners.Add($o) } }
  if ($ilOwners.Contains('pack')) {
    if ($owners.Count) { $notes.Add('the pack runtime also loads it (CsfRollback.cs -> part 19 AfterRollback, migration design 4.1 B10): parts only') }
    else { $owners.Add('platform') }
  }
  if ($LeavesPart.Contains($r.Lit)) {
    $lp = $LeavesPart[$r.Lit]
    if (-not $owners.Remove($lp[0])) { throw "reviewed adjustment: '$($r.Lit)' is not loaded by $($lp[0])" }
    $notes.Add("not required in $($lp[0]): $($lp[1])")
  }
  if ($installNames.ContainsKey($r.Lit) -and -not $owners.Contains('platform')) { $owners.Insert(0, 'platform'); $notes.Add("platform: SwitchTable reads it at install ($($installNames[$r.Lit]))") }
  if (-not $owners.Count) { throw "literal '$($r.Lit)' has no owner left" }
  $ordered = @($owners | Sort-Object { if ($_ -eq 'platform') { '' } else { $_ } } -Unique)
  $scan = if ($r.Dll -eq 'worker') { $workerText } else { $srcText }
  $files = @(foreach ($kv in $scan.GetEnumerator()) { if (@($kv.Value | Where-Object { Test-Match $_ $r.Lit $r.Match }).Count) { $kv.Key } })
  $status = 'check'
  if ($Excluded.Contains($r.Lit)) { $status = 'excluded'; $notes.Insert(0, $Excluded[$r.Lit]) }
  $counts[$status]++
  $dataRows.Add(($status, ($r.Kinds -join '+'), $r.Match, $r.Dll, ($r.Rows -join ','), ($ordered -join ','), ($r.Sources -join ','), $(if ($files.Count) { $files -join ',' } else { '-' }), $(if ($notes.Count) { $notes -join '; ' } else { '-' }), $r.Lit) -join "`t")
  $fileParts = @($files | ForEach-Object { $_.Split('/')[0] } | Sort-Object -Unique)
  $report.Add("$status`t$($r.Lit)`til=$($ilOwners -join ',') owners=$($ordered -join ',') fileFolders=$($fileParts -join ',')")
}
foreach ($k in $Excluded.Keys) { if (-not @($rows.Values | Where-Object { $_.Lit -ceq $k }).Count) { throw "reviewed exclusion '$k' is no contract literal" } }
foreach ($k in $LeavesPart.Keys) { if (-not @($rows.Values | Where-Object { $_.Lit -ceq $k }).Count) { throw "reviewed adjustment '$k' is no contract literal" } }

$header = @(
  '# Contract literals of gate G11 rule 3 (migration design section 3, G11 row; section 10 item 14; batch B2c): the successor',
  '# of the pack''s G5 literal lock. GENERATED by build/gates/New-ContractLiterals.ps1 (see its header for the rules); do not',
  '# edit by hand: G11.ps1 pins the data rows (SHA-256 of the rows joined by LF) and the reviewed exclusions.',
  "# Inputs: parts.json $($Pins.PartsJson.Substring(0, 8)), CoopPack.dll $($Pins.Pack.Substring(0, 8)), CoopSteamInviteWorker.dll $($Pins.Worker.Substring(0, 8)), R-opt type-origin.tsv $(([string]$rj.files.'type-origin.tsv').Substring(0, 8)), SwitchTable.Describe().",
  '# A check row passes when, for each owner that is built (with G11 -M1Exit: each owner), TwinCells.dll loads the literal',
  '# (ldstr, by the match mode) in a type of that owner: platform = a src/ type, NN-ModuleId = a type of parts/NN-ModuleId',
  '# (build type-origin.tsv); for dll=worker, TwinCells.SteamWorker.dll holds it. Rows whose owners are not built yet are',
  '# counted as later.',
  '# Columns (one TAB): status (check|excluded), kind, match (exact|prefix|substring), dll (main|worker), row (parts.json',
  '# row numbers, - for the pack level), owners, sources (parts.json fields), files (SRC files holding the literal in a',
  '# string literal), note, literal (last, verbatim).'
)
$text = [string[]]($header + $dataRows)
Write-Host "rows: check=$($counts.check) excluded=$($counts.excluded) total=$($dataRows.Count)"
if ($Check) {
  if (-not (Test-Path -LiteralPath $Out)) { Write-Host "New-ContractLiterals: FAIL $Out is missing"; exit 1 }
  $have = @([IO.File]::ReadAllLines($Out) | Where-Object { $_ -and -not $_.StartsWith('#') })
  if (($have -join "`n") -ceq ($dataRows -join "`n")) { Write-Host "New-ContractLiterals: PASS $Out equals the generated rows ($($dataRows.Count))"; exit 0 }
  Write-Host "New-ContractLiterals: FAIL $Out differs from the generated rows"
  Compare-Object $have $dataRows -CaseSensitive | ForEach-Object { Write-Host "  $($_.SideIndicator) $($_.InputObject)" }
  exit 1
}
[IO.File]::WriteAllLines($Out, $text, [Text.UTF8Encoding]::new($false))
foreach ($l in $report) { Write-Host $l }
$norm = ($dataRows -join "`n") + "`n"
Write-Host "rows sha256 (G11 pin): $([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($norm))))"
Write-Host "written: $Out"
