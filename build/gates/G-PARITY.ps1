[CmdletBinding()]
param(
  # The build output folder (build.ps1 -OutDir / <OutRoot>/<label>): mod/TwinCells/TwinCells.dll, type-origin.tsv, build.json.
  [Parameter(Mandatory)][string]$Build,
  # Folder for the dumps and the report G-PARITY.txt (created; existing files with the same names are overwritten).
  [Parameter(Mandatory)][string]$ReportDir,
  # Default: build/gates/parity-allowlist.txt and build/gates/parity-sigmap.tsv.
  [string]$Allowlist,
  [string]$SigMap,
  # The reviewed plumbing lists (M1 B1 review round 3). Default: build/gates/parity-rules.tsv and build/hookhub-api.tsv.
  [string]$Rules,
  [string]$HookHubApi,
  # Passed to Build-ParityRef.ps1 (defaults there: build/local.json ParityCache, ParityPackBuild, RefDir, ReleaseDll,
  # ParityBase).
  [string]$CacheRoot, [string]$PackBuild, [string]$RefDir, [string]$ReleaseDll, [string]$BaseDll,
  # Rewrite the tcHash/refHash columns of the allowlist rows that match a difference (no row is added or removed), then
  # check. Review the file diff. M1 B4a: the same for the rows of the worker list (-WorkerList).
  [switch]$UpdateHashes,
  # M1 B4a: the reviewed list of the worker's differences against CoopSteamInviteWorker 3D574B49. Default:
  # build/gates/parity-worker.txt.
  [string]$WorkerList,
  # M1 exit mode: class TRANSITIONAL is forbidden (migration design D-M1-17, batch B10 on).
  [switch]$M1Exit
)
# Gate G-PARITY (migration design section 3; infra.md 4.3-4.5; M1 B1b). Every method of every part type in TwinCells.dll must
# equal the same method of R-opt (the 183 Alpha2 sources compiled with TwinCells' options, build/gates/Build-ParityRef.ps1)
# after normalisation, except hunks explained by a plumbing class; structural differences and MANUAL hunks need a row of
# parity-allowlist.txt, pinned by both hashes; every row must occur. Every class accepts only what the reviewed lists of
# build/gates/parity-rules.tsv and build/hookhub-api.tsv name (M1 B1 review round 3, fail closed; a missing or malformed
# list is a gate error). The engine is build/gates/ILParity.cs; the dumps come
# from the unchanged build/gates/ILTool.cs. Parts not built yet (no type with origin parts/NN-X in the build's
# type-origin.tsv) are not compared.
# The worker (M1 B4a; migration design section 3 row G-PARITY, section 10 items 4 and 20; gap G-B4-2): when the build has
# TwinCells.SteamWorker.dll (build.json "worker"), the whole assembly is compared with CoopSteamInviteWorker 3D574B49 (the
# pinned file of the Alpha2 pack build, -PackBuild / build/local.json ParityPackBuild) through the same ILTool dumps and
# ILCompare.psm1's difference (G-IL's allowlist-mode normalisation: position ordinals of closures and state machines are
# '#'). Every difference must be a row of build/gates/parity-worker.txt, pinned by both content hashes, and every row must
# occur. Class IDENTITY is allowed for exactly the three identity rows a rename leaves (assembly-changed assembly,
# module-changed module, pe-changed headers; engineering review B1b-5); every other difference is MANUAL with a reviewer note
# (the exact-count asserts, the removed base-release pin, the simple name TwinCells). The report (G-PARITY.txt, section
# "worker") prints each difference with its hunks (the IL lines removed and added, offsets as instruction indices) for the
# review. Its line: "G-PARITY worker: PASS|FAIL anchor=3D574B49 methods=<anchor>/<built> identical=<n> entries=<n>
# identity=<n> manual=<n> unexplained=<n> mismatch=<n> unused=<n>"; a worker FAIL turns the verdict line into FAIL and
# appends " worker=fail" to it (the PASS grammar is unchanged).
# Read-only for the repository; R-opt is built or reused in the parity cache (outside the repo) by Build-ParityRef.ps1 in a
# child pwsh. Offline: no game, no install, no save, never the audit pair.
# Prints one line per compared part and the verdict line "G-PARITY: PASS|FAIL parts=<n> unexplained=<n> allowlist=<n>
# unused=<n>". Exit code 0 = PASS, 1 = FAIL, 2 = error.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$BuildDir = Split-Path $GateDir -Parent
$RepoRoot = Split-Path $BuildDir -Parent
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  foreach ($p in @($Build, $ReportDir, $Allowlist, $SigMap, $Rules, $HookHubApi, $CacheRoot, $PackBuild, $RefDir, $ReleaseDll, $BaseDll, $WorkerList)) { if ($p -and $p -match '-Audit-(Host|Client)') { throw "audit pair path refused: $p" } }
  $Build = [IO.Path]::GetFullPath($Build)
  $dll = Join-Path $Build 'mod\TwinCells\TwinCells.dll'
  $typeOrigin = Join-Path $Build 'type-origin.tsv'
  foreach ($f in $dll, $typeOrigin) { if (-not (Test-Path -LiteralPath $f)) { throw "not a build output folder (missing $f)" } }
  $buildJson = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
  if (-not $Allowlist) { $Allowlist = Join-Path $GateDir 'parity-allowlist.txt' }
  if (-not $SigMap) { $SigMap = Join-Path $GateDir 'parity-sigmap.tsv' }
  if (-not $Rules) { $Rules = Join-Path $GateDir 'parity-rules.tsv' }
  if (-not $HookHubApi) { $HookHubApi = Join-Path $BuildDir 'hookhub-api.tsv' }
  foreach ($f in $Rules, $HookHubApi) { if (-not (Test-Path -LiteralPath $f)) { throw "missing reviewed list $f" } }
  New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null
  $ReportDir = [IO.Path]::GetFullPath($ReportDir)

  # R-opt (cached by input hash).
  $refJson = Join-Path $ReportDir 'parityref.json'
  $pass = @{}
  foreach ($k in 'CacheRoot', 'PackBuild', 'RefDir', 'ReleaseDll', 'BaseDll') { $v = Get-Variable -Name $k -ValueOnly; if ($v) { $pass[$k] = $v } }
  $args2 = @('-NoProfile', '-NonInteractive', '-File', (Join-Path $GateDir 'Build-ParityRef.ps1'), '-Make', 'ropt', '-ResultJson', $refJson)
  foreach ($k in $pass.Keys) { $args2 += @("-$k", $pass[$k]) }
  $refOut = & (Join-Path $PSHOME 'pwsh.exe') @args2 2>&1 | ForEach-Object { "$_" }
  if ($LASTEXITCODE -ne 0) { throw "Build-ParityRef.ps1 failed (exit $LASTEXITCODE): $(($refOut | Select-Object -Last 4) -join ' / ')" }
  $ref = (Get-Content -Raw -LiteralPath $refJson | ConvertFrom-Json).refs.ropt
  $rDir = [string]$ref.dir; $rDll = [string]$ref.dll
  # review round 2: the R-opt data files read below are the ones its result.json pins (Build-ParityRef checks them on a
  # cache hit; checked again here, right before they are read)
  if ((Get-FileHash -LiteralPath $rDll -Algorithm SHA256).Hash -ne [string]$ref.sha256) { throw "R-opt DLL differs from its result ($rDll)" }
  foreach ($n in 'type-origin.tsv', 'type-files.tsv', 'parts.tsv') {
    $pin = [string]$ref.result.files.$n
    if (-not $pin) { throw "R-opt result.json does not pin $n" }
    if ((Get-FileHash -LiteralPath (Join-Path $rDir $n) -Algorithm SHA256).Hash -ne $pin) { throw "R-opt $n differs from its result.json pin" }
  }

  # Dumps (the unchanged ILTool, as G-IL) and the engine.
  Import-Module (Join-Path $GateDir 'ILCompare.psm1') -DisableNameChecking -Force
  Initialize-ILTool $GateDir
  $cPrefix = Join-Path $ReportDir 'built'; $rPrefix = Join-Path $ReportDir 'ropt'
  $null = Invoke-ILDumps $dll $cPrefix
  $null = Invoke-ILDumps $rDll $rPrefix
  $engine = Join-Path $GateDir 'ILParity.cs'
  $engineSha = (Get-FileHash -LiteralPath $engine -Algorithm SHA256).Hash
  if ('TwinCells.Gates.ParityGate' -as [type]) {
    if ([Environment]::GetEnvironmentVariable('TC_GPARITY_ENGINE_SHA') -ne $engineSha) { throw 'a different ILParity.cs is already loaded in this session; run in a fresh pwsh' }
  } else {
    Add-Type -Path $engine -CompilerOptions '/nowarn:1701'
    [Environment]::SetEnvironmentVariable('TC_GPARITY_ENGINE_SHA', $engineSha)
  }
  # The leading comma keeps an empty or one-line file a string[] (PowerShell would unroll it).
  function Lines([string]$p) { if (Test-Path -LiteralPath $p) { , [string[]][IO.File]::ReadAllLines($p) } else { , [string[]]@() } }
  function Side([string]$prefix) {
    [TwinCells.Gates.IlSide]::Read((Lines "$prefix.types.tsv"), (Lines "$prefix.methods.tsv"), (Lines "$prefix.il.txt"), (Lines "$prefix.meta.tsv"))
  }
  $in = [TwinCells.Gates.ParityInput]::new()
  $in.C = Side $cPrefix
  $in.R = Side $rPrefix
  $in.COrigins = Lines $typeOrigin
  $in.ROrigins = Lines (Join-Path $rDir 'type-origin.tsv')
  $in.RTypeFiles = Lines (Join-Path $rDir 'type-files.tsv')
  $in.PartNames = Lines (Join-Path $rDir 'parts.tsv')
  $in.OrderLines = Lines (Join-Path $RepoRoot 'parts\order.tsv')
  # M1 B5a (gap G4-B5-3): the SRC files and hashes of R-opt (its key.txt, checked against the key Build-ParityRef returned);
  # the engine checks parts/order.tsv's SRC column of every edited and deleted row against them
  $keyTxt = Join-Path $rDir 'key.txt'
  if (-not (Test-Path -LiteralPath $keyTxt -PathType Leaf)) { throw "R-opt has no key.txt ($rDir)" }
  $keyText = [IO.File]::ReadAllText($keyTxt)
  if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.UTF8Encoding]::new($false).GetBytes($keyText))) -ne [string]$ref.key) { throw "R-opt key.txt differs from the key Build-ParityRef returned ($keyTxt)" }
  $in.SrcLines = [string[]]@($keyText -split "`n" | Where-Object { $_.StartsWith('src parts/') })
  $in.PatchMethodsLines = Lines (Join-Path $BuildDir 'patch-methods.tsv')
  # M1 B1 review round 4: REPORT explains HookHub.Matched only inside a reported transpiler (absent before B3: none)
  $in.TranspilerLines = Lines (Join-Path $BuildDir 'transpilers.tsv')
  $in.AllowlistLines = Lines $Allowlist
  $in.SigmapLines = Lines $SigMap
  $in.RulesLines = Lines $Rules
  $in.HookHubApiLines = Lines $HookHubApi
  $in.M1Exit = [bool]$M1Exit
  $in.UpdateHashes = [bool]$UpdateHashes
} catch { Write-Host "G-PARITY ERROR: $($_.Exception.Message)"; exit 2 }

$res = [TwinCells.Gates.ParityGate]::Run($in)
$out = [Collections.Generic.List[string]]::new()
$out.Add("G-PARITY build=$Build")
$out.Add("built:  $((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash) ($($buildJson.label), commit $($buildJson.commit))")
$out.Add("R-opt:  $($ref.sha256) cache=$($ref.cache) $rDll")
$out.Add("engine: ILParity.cs $engineSha; allowlist $Allowlist; sigmap $SigMap$(if ($M1Exit) { '; -M1Exit' })")
$out.Add("rules: $Rules $((Get-FileHash -LiteralPath $Rules -Algorithm SHA256).Hash.Substring(0, 16)); hookhub-api $HookHubApi $((Get-FileHash -LiteralPath $HookHubApi -Algorithm SHA256).Hash.Substring(0, 16))")
$partFolders = @([IO.File]::ReadAllLines($typeOrigin) | Where-Object { $_ -notmatch '^#' -and $_ -match "`tparts/" } | ForEach-Object { $_.Split("`t")[1] } | Sort-Object -Unique)
$alpha2PartFolders = @($partFolders | Where-Object { [int]$_.Substring(6, 2) -le 30 })
$out.Add("parts in the build: $($partFolders.Count) ($(($partFolders | ForEach-Object { $_.Substring(6) }) -join ', ')); Alpha2 parts not built: $(30 - $alpha2PartFolders.Count)")
foreach ($e in $res.Errors) { $out.Add("ERROR $e") }
foreach ($l in $res.Summary) { $out.Add($l) }

# ---------- the worker (M1 B4a): TwinCells.SteamWorker.dll against CoopSteamInviteWorker 3D574B49 ----------
$WorkerAnchorSha = '3D574B4977FD91F2DE7CC3292254678CAABA874BC0A646A5CC05C7BD16DF2C8B'
$failWorker = $false
$wReport = [Collections.Generic.List[string]]::new()
$wBuilt = Join-Path $Build 'mod\TwinCells\TwinCells.SteamWorker.dll'
# the IL text of a method as instruction lines, offsets replaced by instruction indices (@n) for the hunk listing
function Get-WorkerIlLines([string]$text) {
  $raw = @($text -split "`n" | Where-Object { $_.Trim().Length -gt 0 })
  $index = @{}; $n = 0
  foreach ($l in $raw) { if ($l -match '^\s*IL_([0-9a-f]{4}):') { $index[$Matches[1]] = $n }; $n++ }
  , [string[]]@($raw | ForEach-Object {
      $l = $_ -replace '^\s*IL_[0-9a-f]{4}:\s*', ''
      [regex]::Replace($l, 'IL_([0-9a-f]{4})', { param($m) if ($index.ContainsKey($m.Groups[1].Value)) { '@' + $index[$m.Groups[1].Value] } else { $m.Value } })
    })
}
# LCS hunks of two line lists: "-R<i> line" (anchor only) and "+C<j> line" (built only)
function Get-WorkerHunks([string[]]$ra, [string[]]$cb) {
  $n = $ra.Count; $m = $cb.Count
  $t = New-Object 'int[,]' ($n + 1), ($m + 1)
  for ($i = $n - 1; $i -ge 0; $i--) { for ($j = $m - 1; $j -ge 0; $j--) { $t[$i, $j] = if ($ra[$i] -ceq $cb[$j]) { $t[($i + 1), ($j + 1)] + 1 } else { [Math]::Max($t[($i + 1), $j], $t[$i, ($j + 1)]) } } }
  $h = [Collections.Generic.List[string]]::new(); $i = 0; $j = 0
  while ($i -lt $n -or $j -lt $m) {
    if ($i -lt $n -and $j -lt $m -and $ra[$i] -ceq $cb[$j]) { $i++; $j++ }
    elseif ($j -lt $m -and ($i -ge $n -or $t[$i, ($j + 1)] -ge $t[($i + 1), $j])) { $h.Add("+C$j $($cb[$j])"); $j++ }
    else { $h.Add("-R$i $($ra[$i])"); $i++ }
  }
  , $h
}
if ($buildJson.worker -or (Test-Path -LiteralPath $wBuilt)) {
  $wProblems = [Collections.Generic.List[string]]::new()
  try {
    if (-not $WorkerList) { $WorkerList = Join-Path $GateDir 'parity-worker.txt' }
    if (-not (Test-Path -LiteralPath $WorkerList -PathType Leaf)) { throw "missing reviewed list $WorkerList" }
    $pb = $PackBuild
    if (-not $pb) { $lj = Join-Path $BuildDir 'local.json'; if (Test-Path -LiteralPath $lj) { $pb = [string](Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).ParityPackBuild } }
    if (-not $pb) { throw '-PackBuild (or build/local.json ParityPackBuild) is required for the worker comparison' }
    if ($pb -match '-Audit-(Host|Client)') { throw "audit pair path refused: $pb" }
    $wAnchor = Join-Path $pb 'CoopSteamInviteWorker.dll'
    if (-not (Test-Path -LiteralPath $wAnchor -PathType Leaf)) { throw "worker anchor not found: $wAnchor" }
    if ((Get-FileHash -LiteralPath $wAnchor -Algorithm SHA256).Hash -ne $WorkerAnchorSha) { throw "worker anchor $wAnchor is not CoopSteamInviteWorker 3D574B49" }
  } catch { Write-Host "G-PARITY ERROR: $($_.Exception.Message)"; exit 2 }
  if (-not (Test-Path -LiteralPath $wBuilt -PathType Leaf)) { $wProblems.Add("build.json names a worker, but $wBuilt is missing") }
  elseif (-not $buildJson.worker) { $wProblems.Add('the build folder has TwinCells.SteamWorker.dll, but build.json names no worker') }
  elseif ((Get-FileHash -LiteralPath $wBuilt -Algorithm SHA256).Hash -ne [string]$buildJson.worker.sha256) { $wProblems.Add('TwinCells.SteamWorker.dll differs from its build.json pin (worker.sha256)') }
  if ($wProblems.Count -gt 0) {
    $failWorker = $true
    foreach ($p in $wProblems) { $wReport.Add("worker problem: $p") }
    $out.Add("G-PARITY worker: FAIL $($wProblems[0])")
  } else {
    $wa = Join-Path $ReportDir 'worker-anchor'; $wb = Join-Path $ReportDir 'worker-built'
    $null = Invoke-ILDumps $wAnchor $wa
    $null = Invoke-ILDumps $wBuilt $wb
    $da = Read-ILDump $wa $true; $db = Read-ILDump $wb $true
    $wd = Get-ILDiff $da $db
    $metaKind = @{}; foreach ($k in $OtherKinds.Keys) { $metaKind[$OtherKinds[$k]] = $k }
    function RefContent([string]$kind, [string]$key) {
      $base = $kind.Substring(0, $kind.LastIndexOf('-'))
      switch ($base) {
        'method' { return (MethodContent $da $key) }
        'field' { return (FieldContent $da $key) }
        'type' { if ($kind -eq 'type-removed') { return (TypeFullContent $da $key) } else { return (MetaOf $da 'T' $key) } }
        default { if ($metaKind.ContainsKey($base)) { return (MetaOf $da $metaKind[$base] $key) } else { return $null } }
      }
    }
    # the reviewed list: kind, key, tcHash, refHash, class (IDENTITY | MANUAL), note
    $IdentityRows = @("assembly-changed`tassembly", "module-changed`tmodule", "pe-changed`theaders")
    $rows = [ordered]@{}; $listErrors = [Collections.Generic.List[string]]::new(); $ln = 0
    foreach ($l in [IO.File]::ReadAllLines($WorkerList)) {
      $ln++
      if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
      $c = $l.Split("`t")
      if ($c.Count -ne 6) { $listErrors.Add("parity-worker.txt:$ln`: 6 columns (kind, key, tcHash, refHash, class, note) expected, got $($c.Count)"); continue }
      $k = "$($c[0])`t$($c[1])"
      if ($rows.Contains($k)) { $listErrors.Add("parity-worker.txt:$ln`: duplicate row $($c[0]) $($c[1])"); continue }
      if ($c[4] -cne 'IDENTITY' -and $c[4] -cne 'MANUAL') { $listErrors.Add("parity-worker.txt:$ln`: class $($c[4]) is not IDENTITY or MANUAL"); continue }
      if ($c[4] -ceq 'IDENTITY' -and $IdentityRows -cnotcontains $k) { $listErrors.Add("parity-worker.txt:$ln`: IDENTITY is only for assembly-changed assembly, module-changed module and pe-changed headers"); continue }
      if ($c[5].Trim().Length -lt 12) { $listErrors.Add("parity-worker.txt:$ln`: a row needs its reviewer note"); continue }
      $rows[$k] = [pscustomobject]@{ Line = $ln; Kind = $c[0]; Key = $c[1]; Tc = $c[2]; Ref = $c[3]; Class = $c[4]; Note = $c[5]; Used = $false }
    }
    $nIdentity = 0; $nManual = 0; $unexplained = 0; $mismatch = 0
    $wReport.Add("anchor: $wAnchor (CoopSteamInviteWorker 3D574B49)"); $wReport.Add("built:  $wBuilt $((Get-FileHash -LiteralPath $wBuilt -Algorithm SHA256).Hash)")
    $wReport.Add("list:   $WorkerList $((Get-FileHash -LiteralPath $WorkerList -Algorithm SHA256).Hash.Substring(0, 16))")
    foreach ($e in $listErrors) { $wReport.Add("ERROR $e") }
    $pairs = @{}   # type::name -> removed key (for the hunks of a removed/added overload pair)
    foreach ($e in $wd.entries) { if ($e.Kind -eq 'method-removed') { $pairs[$e.Key.Substring(0, $e.Key.IndexOf('|'))] = $e.Key } }
    foreach ($e in $wd.entries) {
      $k = "$($e.Kind)`t$($e.Key)"
      $tc = if ($e.Kind.EndsWith('-removed')) { '-' } else { $e.Hash }
      $rc = RefContent $e.Kind $e.Key
      $rf = if ($e.Kind.EndsWith('-added') -or $null -eq $rc) { '-' } else { Hash $rc }
      $verdictText = $null
      if (-not $rows.Contains($k)) { $unexplained++; $verdictText = 'UNEXPLAINED (no row)' }
      else {
        $row = $rows[$k]; $row.Used = $true
        if ($UpdateHashes) { $row.Tc = $tc; $row.Ref = $rf }
        if ($row.Tc -cne $tc -or $row.Ref -cne $rf) { $mismatch++; $verdictText = "HASH MISMATCH (row $($row.Line): tc $($row.Tc) ref $($row.Ref))" }
        elseif ($row.Class -ceq 'IDENTITY') { $nIdentity++; $verdictText = 'IDENTITY' } else { $nManual++; $verdictText = 'MANUAL' }
      }
      $wReport.Add(''); $wReport.Add("$($e.Kind)`t$($e.Key)`ttc=$tc ref=$rf`t$verdictText"); if ($rows.Contains($k)) { $wReport.Add("  note: $($rows[$k].Note)") }
      if ($e.Kind -eq 'method-changed') { foreach ($h in (Get-WorkerHunks (Get-WorkerIlLines $da.methods[$e.Key]) (Get-WorkerIlLines $db.methods[$e.Key]))) { $wReport.Add("  $h") }; if ($e.Detail -ne 'body') { $wReport.Add("  meta R: $(MetaOf $da 'M' $e.Key)"); $wReport.Add("  meta C: $(MetaOf $db 'M' $e.Key)") } }
      elseif ($e.Kind -eq 'method-added') {
        $tn = $e.Key.Substring(0, $e.Key.IndexOf('|'))
        if ($pairs.ContainsKey($tn)) { $wReport.Add("  against the removed $($pairs[$tn]):"); foreach ($h in (Get-WorkerHunks (Get-WorkerIlLines $da.methods[$pairs[$tn]]) (Get-WorkerIlLines $db.methods[$e.Key]))) { $wReport.Add("  $h") } }
        else { foreach ($h in (Get-WorkerIlLines $db.methods[$e.Key])) { $wReport.Add("  +$h") } }
        $wReport.Add("  meta C: $(MetaOf $db 'M' $e.Key)")
      } elseif ($e.Kind -ne 'method-removed') {
        $wReport.Add("  R: $(if ($null -eq $rc) { '-' } else { $rc -replace "`n", ' | ' })")
        if (-not $e.Kind.EndsWith('-removed')) { $kb = $e.Kind.Substring(0, $e.Kind.LastIndexOf('-')); $bc = switch ($kb) { 'field' { FieldContent $db $e.Key } 'type' { MetaOf $db 'T' $e.Key } default { MetaOf $db $metaKind[$kb] $e.Key } }; $wReport.Add("  C: $($bc -replace "`n", ' | ')") }
      }
    }
    $unused = @($rows.Values | Where-Object { -not $_.Used })
    foreach ($u in $unused) { $wReport.Add(''); $wReport.Add("UNUSED row $($u.Line): $($u.Kind) $($u.Key)") }
    $wMethodsA = Count-Methods $wa; $wMethodsB = Count-Methods $wb
    $wPass = ($listErrors.Count -eq 0 -and $unexplained -eq 0 -and $mismatch -eq 0 -and $unused.Count -eq 0)
    if (-not $wPass) { $failWorker = $true }
    $wLine = "G-PARITY worker: $(if ($wPass) { 'PASS' } else { 'FAIL' }) anchor=3D574B49 methods=$wMethodsA/$wMethodsB identical=$($wd.same) entries=$($wd.entries.Count) identity=$nIdentity manual=$nManual unexplained=$unexplained mismatch=$mismatch unused=$($unused.Count)$(if ($listErrors.Count) { " errors=$($listErrors.Count)" })"
    $out.Add($wLine)
    if ($UpdateHashes) {
      $src = [IO.File]::ReadAllText($WorkerList); $nl = if ($src.Contains("`r`n")) { "`r`n" } else { "`n" }
      $new = foreach ($l in ($src -split "`r?`n")) {
        $c = $l.Split("`t")
        if (-not $l.StartsWith('#') -and $c.Count -eq 6 -and $rows.Contains("$($c[0])`t$($c[1])")) { $r = $rows["$($c[0])`t$($c[1])"]; $c[2] = $r.Tc; $c[3] = $r.Ref; $c -join "`t" } else { $l }
      }
      [IO.File]::WriteAllText($WorkerList, (($new -join $nl).TrimEnd("`r", "`n")) + $nl, [Text.UTF8Encoding]::new($false))
      $out.Add("worker list hashes rewritten in $WorkerList (review the file diff)")
    }
  }
} else { $out.Add('worker: not built (src.SteamWorker absent)') }

if ($UpdateHashes -and $null -ne $res.UpdatedAllowlist) {
  $src = [IO.File]::ReadAllText($Allowlist); $nl = if ($src.Contains("`r`n")) { "`r`n" } else { "`n" }
  [IO.File]::WriteAllText($Allowlist, ($res.UpdatedAllowlist -replace "`n", $nl).TrimEnd("`r", "`n") + $nl, [Text.UTF8Encoding]::new($false))
  $out.Add("allowlist hashes rewritten in $Allowlist (review the file diff)")
}
$verdict = $res.Verdict
# M1 B4a (finding R4-M7, rejected before B4 because there was no worker comparison): a worker FAIL is flagged on the FAIL line
if ($failWorker) { $verdict = $verdict.Replace('G-PARITY: PASS', 'G-PARITY: FAIL') + ' worker=fail' }
$report = [Collections.Generic.List[string]]::new()
foreach ($l in $out) { $report.Add($l) }
$report.Add(''); $report.Add('## details')
foreach ($l in $res.Report) { $report.Add($l) }
if ($wReport.Count -gt 0) { $report.Add(''); $report.Add('## worker'); foreach ($l in $wReport) { $report.Add($l) } }
$report.Add(''); $report.Add($verdict)
[IO.File]::WriteAllLines((Join-Path $ReportDir 'G-PARITY.txt'), [string[]]$report)
foreach ($l in $out) { Write-Host $l }
Write-Host "report: $(Join-Path $ReportDir 'G-PARITY.txt')"
Write-Host $verdict
if ($res.Pass -and -not $failWorker) { exit 0 } else { exit 1 }
