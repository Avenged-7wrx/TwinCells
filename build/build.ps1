[CmdletBinding()]
param(
  # Folder with the DCCM 35.13.5 host DLLs and GameProxy.dll (see refs-manifest.tsv). Default: local.json RefDir.
  [string]$RefDir,
  # Optional GameProxy.dll (runtime file from coremod/cache, or already retargeted). Default: <RefDir>/GameProxy.dll.
  [string]$GameProxy,
  # The two packaged binaries (see inputs.tsv). Default: local.json ResPak / SteamApi64.
  [string]$ResPak,
  [string]$SteamApi64,
  # Output folder; must not exist or be empty. Default: <OutRoot>/<Label>.
  [string]$OutDir,
  # Parent of per-label output folders. Default: local.json OutRoot, else <repo>/out.
  [string]$OutRoot,
  [string]$Label = 'dev',
  # Leave the commit out of AssemblyInformationalVersion.
  [switch]$NoCommitStamp,
  # Rewrite build/gameproxy-members.txt from this build's GameProxy references instead of failing on a difference
  # (gate G8 build-time half). Review and commit the new list.
  [switch]$UpdateGameProxyMembers,
  # Rewrite build/patch-targets.txt and build/patch-methods.tsv from this build's parts pass instead of failing on a
  # difference (gate G-PATCH build half). Review and commit the new files.
  [switch]$UpdatePatchData
)
# Builds TwinCells.dll from legacy/, parts/ and src/ with the Roslyn that ships in pwsh 7 (no .NET SDK, no NuGet) and
# packages the DCCM mod folder <OutDir>/mod/TwinCells/. Compiler options reproduce the DeadCellsMultiplayerMod 0.5.1
# release (Debug configuration with Optimize=true, so DEBUG is defined; C# 14; x64); they live in build/lib/CompileOptions.ps1,
# shared with the parity reference build. Everything the output depends on is pinned and checked: pwsh version, Roslyn file
# hashes, the pwsh reference pack, the DCCM reference DLLs (refs-manifest.tsv) and the packaged binaries (inputs.tsv).
# The output is deterministic: no timestamps, and source paths are mapped to /_/ so no machine path is embedded.
# M1 (migration design 1.8): parts/ compiles in the explicit order of parts/order.tsv; the parts pass (build/lib/PartsPass.cs)
# adds counters, transpiler report slots and JIT-parity attributes in memory and writes the G-PATCH build data; a
# src.SteamWorker/ folder, when present, compiles first into TwinCells.SteamWorker.dll. <OutDir> also receives
# type-origin.tsv (declared type -> origin) and parts-pass.json (the pass report); build.json records their hashes.
# M1 B1 review round 5 (D-M1-30): build/deny-list.tsv is required and validated on every build; its scope-"all" rows
# (a CS0435-CS0438 diagnostic, reported or suppressed; a bare `#pragma warning disable` or one naming those codes) fail the
# build on every compiled source, its scope-"parts" rows are the parts pass's.
$ErrorActionPreference = 'Stop'
$BuildDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $BuildDir '..'))
. (Join-Path $BuildDir 'lib\CompileOptions.ps1')
$MapPrefix = $TcMapPrefix
$Defines = $TcDefines
$Suppressed = $TcSuppressed
$SourceExcludes = $TcSourceExcludes
$AssemblyName = 'TwinCells'
$WorkerName = 'TwinCells.SteamWorker'
$MainType = 'DeadCellsMultiplayerMod.ModEntry'
$DccmVersionPinned = '35.13.5'

function Fail([string]$m) { throw "build.ps1: $m" }
function Sha256File([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }
function Sha256Bytes([byte[]]$b) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($b)) }
function Sha256Text([string]$s) { Sha256Bytes ([Text.Encoding]::UTF8.GetBytes($s)) }
# Hash of a committed text file with line endings normalised to LF, so it does not depend on the checkout.
function Sha256TextFile([string]$p) { Sha256Text (([IO.File]::ReadAllText($p)) -replace "`r`n", "`n") }
function Read-Tsv([string]$p) {
  foreach ($l in [IO.File]::ReadAllLines($p)) { if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }; , ($l.Split("`t")) }
}
function Invoke-Git([string[]]$a) { $o = & git.exe -C $RepoRoot @a 2>$null; if ($LASTEXITCODE -ne 0) { return $null }; $o }
function Read-LinesIfPresent([string]$p) { if (Test-Path -LiteralPath $p) { [string[]][IO.File]::ReadAllLines($p) } else { [string[]]@() } }
# SHA-256 of a file as stored, with CRLF -> LF and with LF -> CRLF (class 'unchanged' of parts/order.tsv accepts any).
function Get-EolHashes([string]$p) {
  $b = [IO.File]::ReadAllBytes($p); $t = [Text.Encoding]::Latin1.GetString($b)
  $lf = $t.Replace("`r`n", "`n"); $crlf = $lf.Replace("`n", "`r`n")
  [string[]]@((Sha256Bytes $b), (Sha256Bytes ([Text.Encoding]::Latin1.GetBytes($lf))), (Sha256Bytes ([Text.Encoding]::Latin1.GetBytes($crlf))))
}
# Every *.cs file under a folder, as repo-relative paths with '/'.
function Get-CsFiles([string]$dir) {
  if (-not (Test-Path -LiteralPath $dir)) { return [string[]]@() }
  [string[]]@(Get-ChildItem -LiteralPath $dir -Recurse -File -Filter *.cs | ForEach-Object { $_.FullName.Substring($RepoRoot.Length + 1).Replace('\', '/') } | Sort-Object)
}

# ---------- toolchain pins ----------
try { $tc = Assert-TcToolchain -BuildDir $BuildDir } catch { Fail $_.Exception.Message }
$pwshVersion = $tc.pwshVersion; $roslyn = $tc.roslyn; $refPackFiles = @($tc.refPackFiles); $refPackHash = $tc.refPackHash

# ---------- the parts pass (build/lib/PartsPass.cs, loaded once per session) ----------
$PartsPassPath = Join-Path $BuildDir 'lib\PartsPass.cs'
$partsPassSha = Sha256TextFile $PartsPassPath
if ('TwinCells.Build.PartsPass' -as [type]) {
  if ([TwinCells.Build.PartsPass]::LoadedSourceSha256 -ne $partsPassSha) { Fail 'a different build/lib/PartsPass.cs is already loaded in this session; run in a fresh pwsh' }
} else {
  Add-Type -Path $PartsPassPath -CompilerOptions '/nowarn:1701' -ReferencedAssemblies @(
    (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'),
    'netstandard', 'System.Runtime', 'System.Collections', 'System.Collections.Immutable', 'System.Linq', 'System.Security.Cryptography')
  [TwinCells.Build.PartsPass]::LoadedSourceSha256 = $partsPassSha
}

# ---------- parameters and local.json ----------
$local = @{}
$localJson = Join-Path $BuildDir 'local.json'
if (Test-Path -LiteralPath $localJson) {
  (Get-Content -Raw -LiteralPath $localJson | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $local[$_.Name] = [string]$_.Value }
}
function Pick([string]$v, [string]$key) { if ($v) { return $v }; if ($local.ContainsKey($key) -and $local[$key]) { return $local[$key] }; return $null }
$RefDir = Pick $RefDir 'RefDir'; $GameProxy = Pick $GameProxy 'GameProxy'
$ResPak = Pick $ResPak 'ResPak'; $SteamApi64 = Pick $SteamApi64 'SteamApi64'; $OutRoot = Pick $OutRoot 'OutRoot'
if (-not $RefDir) { Fail '-RefDir (or local.json RefDir) is required' }
if (-not $ResPak) { Fail '-ResPak (or local.json ResPak) is required' }
if (-not $SteamApi64) { Fail '-SteamApi64 (or local.json SteamApi64) is required' }
if ($Label -notmatch '^[A-Za-z0-9._-]+$') { Fail "label '$Label' may contain only letters, digits, '.', '_' and '-'" }
if (-not $OutDir) { if (-not $OutRoot) { $OutRoot = Join-Path $RepoRoot 'out' }; $OutDir = Join-Path $OutRoot $Label }
$OutDir = [IO.Path]::GetFullPath($OutDir)
if ((Test-Path -LiteralPath $OutDir) -and @(Get-ChildItem -LiteralPath $OutDir -Force).Count -gt 0) { Fail "output folder is not empty: $OutDir" }
$ModDir = Join-Path $OutDir "mod\$AssemblyName"
$ObjDir = Join-Path $OutDir 'obj'
New-Item -ItemType Directory -Force -Path $ModDir, $ObjDir | Out-Null

# ---------- reference DLLs ----------
$manifestPath = Join-Path $BuildDir 'refs-manifest.tsv'
$rows = @(Read-Tsv $manifestPath)
$compileRefs = New-Object System.Collections.Generic.List[string]
$refReport = New-Object System.Collections.Generic.List[object]
$hostMissing = New-Object System.Collections.Generic.List[string]
$gpCompile = $rows | Where-Object { $_[0] -eq 'GameProxy.dll' -and $_[1] -eq 'compile' }
$gpRuntime = $rows | Where-Object { $_[0] -eq 'GameProxy.dll' -and $_[1] -eq 'runtime-source' }
$gpInfo = $null
foreach ($r in $rows) {
  $name = $r[0]; $role = $r[1]; $size = [long]$r[2]; $sha = $r[3]
  if ($name -eq 'GameProxy.dll') {
    if ($role -ne 'compile') { continue }
    $src = if ($GameProxy) { $GameProxy } else { Join-Path $RefDir 'GameProxy.dll' }
    if (-not (Test-Path -LiteralPath $src)) { Fail "GameProxy.dll not found: $src" }
    $h = Sha256File $src
    if ($h -eq $sha) { $use = $src; $gpInfo = [ordered]@{ input = $h; retargeted = $false } }
    elseif ($h -eq $gpRuntime[3]) {
      $use = Join-Path $ObjDir 'GameProxy.dll'
      & (Join-Path $BuildDir 'retarget-gameproxy.ps1') -In $src -Out $use | Write-Host
      $h2 = Sha256File $use
      if ($h2 -ne $sha) { Fail "retargeted GameProxy SHA-256 $h2, expected $sha" }
      $gpInfo = [ordered]@{ input = $h; retargeted = $true }
    } else { Fail "GameProxy.dll SHA-256 $h matches neither the compile ($sha) nor the runtime ($($gpRuntime[3])) pin" }
    $compileRefs.Add($use); $refReport.Add([ordered]@{ name = $name; sha256 = $sha }); continue
  }
  $p = Join-Path $RefDir $name
  if (-not (Test-Path -LiteralPath $p)) {
    if ($role -eq 'compile') { Fail "missing reference $p" } else { $hostMissing.Add($name); continue }
  }
  $len = (Get-Item -LiteralPath $p).Length; $h = Sha256File $p
  if ($len -ne $size -or $h -ne $sha) { Fail "reference $name does not match refs-manifest.tsv (size $len, SHA-256 $h)" }
  if ($role -eq 'compile') { $compileRefs.Add($p); $refReport.Add([ordered]@{ name = $name; sha256 = $sha }) }
}
$known = @($rows | ForEach-Object { $_[0] })
$refExtra = @(Get-ChildItem -LiteralPath $RefDir -Filter *.dll -File | Where-Object { $known -notcontains $_.Name } | ForEach-Object Name | Sort-Object)
$modCoreVer = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $RefDir 'ModCore.dll')).Version
$dccmVersion = '{0}.{1}.{2}' -f $modCoreVer.Major, $modCoreVer.Minor, $modCoreVer.Build
if ($dccmVersion -ne $DccmVersionPinned) { Fail "ModCore.dll is DCCM $dccmVersion, $DccmVersionPinned pinned" }

# ---------- packaged binaries ----------
$inputs = [ordered]@{}
$inputSrc = @{ ResPak = $ResPak; SteamApi64 = $SteamApi64 }
foreach ($r in Read-Tsv (Join-Path $BuildDir 'inputs.tsv')) {
  $p = $inputSrc[$r[1]]
  if (-not (Test-Path -LiteralPath $p)) { Fail "$($r[0]) not found: $p" }
  $len = (Get-Item -LiteralPath $p).Length; $h = Sha256File $p
  if ($len -ne [long]$r[2] -or $h -ne $r[3]) { Fail "$($r[0]) does not match inputs.tsv (size $len, SHA-256 $h)" }
  $inputs[$r[0]] = [ordered]@{ path = $p; sha256 = $h }
}

# ---------- version and commit ----------
$version = ([IO.File]::ReadAllText((Join-Path $BuildDir 'version.txt'))).Trim()
if ($version -notmatch '^(\d+)\.(\d+)\.(\d+)(-[0-9A-Za-z.]+)?$') { Fail "bad version.txt '$version'" }
$numeric = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
# The product identity in code (handshake build "TwinCells-<version>", lobby keys, settings) must name the same version.
$productText = [IO.File]::ReadAllText((Join-Path $RepoRoot 'src\Identity\Product.cs'))
if ($productText -notmatch [regex]::Escape("public const string Version = `"$version`";")) { Fail "src/Identity/Product.cs Version is not $version (build/version.txt)" }
$asmInfoText = [IO.File]::ReadAllText((Join-Path $BuildDir 'generated\TwinCells.AssemblyInfo.cs'))
if ($asmInfoText -notmatch [regex]::Escape("AssemblyVersionAttribute(`"$numeric`")")) { Fail "generated/TwinCells.AssemblyInfo.cs AssemblyVersion is not $numeric" }
$commit = Invoke-Git @('rev-parse', 'HEAD'); if (-not $commit) { $commit = 'unknown' }
$status = @(Invoke-Git @('status', '--porcelain', '--untracked-files=normal'))
$dirty = ($commit -eq 'unknown') -or ($status.Count -gt 0 -and $status[0])
$infoVersion = if ($NoCommitStamp) { $version } elseif ($dirty) { "$version+$commit.dirty" } else { "$version+$commit" }

# ---------- sources ----------
$po = New-TcParseOptions
# Source order matters for the IL, not only for the PDB: in partial classes spread over several files it decides the
# member ordinals (<M>d__409, <>9__441_1, g__Local|441_9), the slots of the <>O delegate cache and the order of
# field initialisers in .ctor/.cctor. The release was compiled in MSBuild's `**/*.cs` glob order: in each folder its
# files first, then its sub-folders, both sorted case-insensitively (NTFS order). This order is reproduced explicitly
# here, so it does not depend on the file system.
$rels = New-Object System.Collections.Generic.List[string]
function Add-SourcesInGlobOrder([string]$dir, [string]$rel) {
  $files = [string[]]@([IO.Directory]::GetFiles($dir) | ForEach-Object { [IO.Path]::GetFileName($_) } | Where-Object { $_.EndsWith('.cs', [StringComparison]::OrdinalIgnoreCase) })
  [Array]::Sort($files, [StringComparer]::OrdinalIgnoreCase)
  foreach ($n in $files) {
    $r = "$rel/$n"; $skip = $false; foreach ($x in $SourceExcludes) { if ($r -like $x) { $skip = $true } }
    if (-not $skip) { $rels.Add($r) }
  }
  $dirs = [string[]]@([IO.Directory]::GetDirectories($dir) | ForEach-Object { [IO.Path]::GetFileName($_) })
  [Array]::Sort($dirs, [StringComparer]::OrdinalIgnoreCase)
  foreach ($n in $dirs) { Add-SourcesInGlobOrder (Join-Path $dir $n) "$rel/$n" }
}
# legacy/ first (glob order), then parts/ in the explicit order of parts/order.tsv (part order = parts.json, inside a part
# its parts.json files[] order; migration design 1.8 item 2), then src/ (glob order): adding src/ files, or a part, does not
# move any legacy ordinal or field-initialiser order.
$legacyDir = Join-Path $RepoRoot 'legacy'
if (Test-Path -LiteralPath $legacyDir) { Add-SourcesInGlobOrder $legacyDir 'legacy' }
$partsDir = Join-Path $RepoRoot 'parts'
$orderPath = Join-Path $partsDir 'order.tsv'
$partDisk = [string[]]@(Get-CsFiles $partsDir)
if (-not (Test-Path -LiteralPath $orderPath) -and $partDisk.Count -gt 0) { Fail 'parts/ holds .cs files but parts/order.tsv is missing' }
$orderLines = [string[]]@(Read-LinesIfPresent $orderPath)
$partHashes = [Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($f in $partDisk) { $partHashes[$f] = Get-EolHashes (Join-Path $RepoRoot $f) }
$order = [TwinCells.Build.PartsOrder]::Validate($orderLines, $partDisk, $partHashes)
if ($order.Errors.Count -gt 0) { $order.Errors | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }; Fail "parts/order.tsv: $($order.Errors.Count) error(s)" }
foreach ($e in $order.Compiled) { $rels.Add($e.RelPath) }
$srcDir = Join-Path $RepoRoot 'src'
if (Test-Path -LiteralPath $srcDir) { Add-SourcesInGlobOrder $srcDir 'src' }
$relArr = $rels.ToArray()

# Steam worker (migration design 1.8 item 1): compiled first, only when src.SteamWorker/ holds .cs files; its order is the
# explicit list src.SteamWorker/order.tsv (columns seq, file), like parts/order.tsv.
$WorkerDir = Join-Path $RepoRoot 'src.SteamWorker'
$workerDisk = [string[]]@(Get-CsFiles $WorkerDir)
$workerRels = New-Object System.Collections.Generic.List[string]
if ($workerDisk.Count -gt 0) {
  $wOrder = Join-Path $WorkerDir 'order.tsv'
  if (-not (Test-Path -LiteralPath $wOrder)) { Fail 'src.SteamWorker/ holds .cs files but src.SteamWorker/order.tsv is missing' }
  $seq = 0
  foreach ($l in [IO.File]::ReadAllLines($wOrder)) {
    if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
    $c = $l.Split("`t"); $seq++
    if ($c.Count -ne 2 -or $c[0] -ne "$seq") { Fail "src.SteamWorker/order.tsv: line '$l' is not '<seq $seq><TAB><file>'" }
    $wr = "src.SteamWorker/$($c[1])"
    if ($workerRels -contains $wr) { Fail "src.SteamWorker/order.tsv: duplicate $wr" }
    if ($workerDisk -cnotcontains $wr) { Fail "src.SteamWorker/order.tsv: listed file is missing (or differs in case): $wr" }
    $workerRels.Add($wr)
  }
  foreach ($f in $workerDisk) { if ($workerRels -cnotcontains $f) { Fail "src.SteamWorker/order.tsv: $f is not listed" } }
}

# Review R3-F1: the dirty flag comes from `git status`, which never lists ignored files, so a compiled source that git
# ignores (legacy/__decomp_gp/, out/, logs/, tools_tmp/, _Phase*, obj/ ...) would be built into a DLL stamped with a
# clean commit. Such a file can never be committed under that path: fail. Untracked files that are not ignored are
# still compiled and make the build dirty, as before.
if ($commit -ne 'unknown') {
  $ignoredOut = Invoke-Git @('ls-files', '--others', '--ignored', '--exclude-standard', '--', 'legacy', 'parts', 'src', 'src.SteamWorker')
  if ($null -eq $ignoredOut -and $LASTEXITCODE -ne 0) { Fail 'git ls-files --ignored failed; cannot prove that no ignored file is compiled' }
  $ignoredSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  foreach ($i in @($ignoredOut)) { if ($i) { [void]$ignoredSet.Add($i.Replace('\', '/')) } }
  $ignoredCompiled = @(@($relArr) + @($workerRels) | Where-Object { $ignoredSet.Contains($_) })
  if ($ignoredCompiled.Count -gt 0) { Fail "compiled source(s) ignored by git, not part of any commit: $($ignoredCompiled -join ', ')" }
}
$genArr = [string[]]@(Get-ChildItem -LiteralPath (Join-Path $BuildDir 'generated') -Filter *.cs -File | ForEach-Object { "build/generated/$($_.Name)" })
[Array]::Sort($genArr, [StringComparer]::Ordinal)
$trees = New-Object System.Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]
$treeByRel = @{}
$srcLines = New-Object System.Collections.Generic.List[string]
$sha256Alg = [Microsoft.CodeAnalysis.Text.SourceHashAlgorithm]::Sha256
function Read-Tree([string]$rel, $parseOptions) {
  $full = Join-Path $RepoRoot $rel
  $fs = [IO.File]::OpenRead($full)
  try { $txt = [Microsoft.CodeAnalysis.Text.SourceText]::From($fs, $null, $sha256Alg, $true, $true) } finally { $fs.Dispose() }
  [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($txt, $parseOptions, $MapPrefix + $rel)
}
foreach ($rel in @($relArr) + @($genArr)) {
  $t = Read-Tree $rel $po
  $trees.Add($t); $treeByRel[$rel] = $t
  $srcLines.Add("$rel`t$(Sha256File (Join-Path $RepoRoot $rel))")
}
$stampPath = $MapPrefix + 'obj/TwinCells.BuildStamp.g.cs'
$stampSrc = "// <auto-generated/>`n// Generated by build/build.ps1.`n[assembly: System.Reflection.AssemblyInformationalVersionAttribute(`"$infoVersion`")]`n"
$stampText = [Microsoft.CodeAnalysis.Text.SourceText]::From($stampSrc, [Text.UTF8Encoding]::new($false), $sha256Alg)
$trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($stampText, $po, $stampPath))
$sourceSetHash = Sha256Text (($srcLines -join "`n") + "`n")

# ---------- empty catches per folder (PLAN 8, F13), counted on the syntax trees as written ----------
$emptyCatches = [ordered]@{ legacy = 0 }
foreach ($e in $order.Compiled) { $emptyCatches["parts/$($e.Folder)"] = 0 }
$emptyCatches['src'] = 0
foreach ($rel in $relArr) {
  $origin = [TwinCells.Build.BuildFacts]::OriginOfPath($MapPrefix + $rel, $MapPrefix)
  $emptyCatches[$origin] += [TwinCells.Build.BuildFacts]::EmptyCatches($treeByRel[$rel])
}
$emptyCatches['src.SteamWorker'] = $null

# ---------- Steam worker compilation (the R-dbg options and emit options that S-IF1c proved; M1 B4a: src.SteamWorker/
# holds the worker, so this path runs on every build and TwinCells.dll gets the worker image as a reference) ----------
$workerInfo = $null; $workerBytes = $null; $workerComp = $null; $wRes = $null
if ($workerRels.Count -gt 0) {
  try { $rdbg = New-TcRDbgOptions -BaseDirectory $RepoRoot } catch { Fail $_.Exception.Message }
  $wTrees = New-Object System.Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]
  $wLines = New-Object System.Collections.Generic.List[string]
  $emptyCatches['src.SteamWorker'] = 0
  foreach ($rel in $workerRels) {
    $t = Read-Tree $rel $rdbg.Parse
    $wTrees.Add($t); $wLines.Add("$rel`t$(Sha256File (Join-Path $RepoRoot $rel))")
    $emptyCatches['src.SteamWorker'] += [TwinCells.Build.BuildFacts]::EmptyCatches($t)
  }
  # The DCCM host set the original worker build referenced: every refs-manifest DLL except GameProxy, manifest order.
  $wRefPaths = @($rows | Where-Object { $_[0] -ne 'GameProxy.dll' -and ($_[1] -eq 'compile' -or $_[1] -eq 'host') } | ForEach-Object {
    $p = Join-Path $RefDir $_[0]; if (-not (Test-Path -LiteralPath $p)) { Fail "the worker needs host reference $p" }; $p })
  $wRefs = New-TcReferences $refPackFiles $wRefPaths
  $workerComp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($WorkerName, $wTrees, $wRefs, $rdbg.Compilation)
  $wMs = [IO.MemoryStream]::new()
  # The parser's EmitOptions, as Build-ParityRef.ps1's R-dbg/worker compile (S-IF1c: equal to 3D574B49).
  $wRes = $workerComp.Emit($wMs, $null, $null, $null, $null, $rdbg.Emit, $null, $null, $null, $null, [Threading.CancellationToken]::None)
  $wErrs = @($wRes.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error })
  $wWarns = @($wRes.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Warning })
  Write-Host "compile ${WorkerName}: sources=$($wTrees.Count) refs=$($wRefs.Count) success=$($wRes.Success) errors=$($wErrs.Count) warnings=$($wWarns.Count)"
  if (-not $wRes.Success) { $wErrs | Select-Object -First 20 | ForEach-Object { Write-Host $_.ToString() }; Fail "$WorkerName compilation failed" }
  $workerBytes = $wMs.ToArray()
  $workerInfo = [ordered]@{
    assembly = "$WorkerName.dll"; sha256 = Sha256Bytes $workerBytes; options = 'R-dbg (build/lib/CompileOptions.ps1 New-TcRDbgOptions, parse, compilation and emit options; S-IF1)'
    languageVersion = $rdbg.LanguageVersion; sourceCount = $wTrees.Count; sourceSetSha256 = Sha256Text (($wLines -join "`n") + "`n")
    references = $wRefs.Count; errors = $wErrs.Count; warnings = $wWarns.Count
  }
}

# ---------- compile ----------
$workerImages = [object[]]@()
if ($workerBytes) { $workerImages = [object[]]@(, $workerBytes) }
$mrefs = New-TcReferences $refPackFiles ([string[]]$compileRefs) $workerImages
$co = New-TcCompilationOptions
$comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($AssemblyName, $trees, $mrefs, $co)
if ($null -eq $comp.GetTypeByMetadataName($MainType)) { Fail "main type $MainType not found" }

# Parts pass (migration design 1.8 item 3): counters, transpiler report slots, JIT-parity attributes and the G-PATCH build data,
# on the semantic model of this compilation; changed parts/ trees are replaced in place (tree order kept). No-op without
# parts/ sources.
$ppIn = [TwinCells.Build.PassInput]::new()
$ppIn.Compilation = $comp
foreach ($e in $order.Compiled) {
  $ps = [TwinCells.Build.PartSource]::new()
  $ps.Tree = $treeByRel[$e.RelPath]; $ps.RelPath = $e.RelPath; $ps.Folder = $e.Folder
  $ps.Number = [int]$e.Folder.Substring(0, 2); $ps.ModuleId = $e.Folder.Substring(3)
  $ppIn.Parts.Add($ps)
}
# Difficulty is core code. Its optional native events use the same install extraction and counters as the ports.
foreach ($difficultyHooks in 'src/Difficulty/CoopDifficultyHooks.cs','src/Difficulty/CoopDifficultyHealth.cs',
    'src/Difficulty/CoopDifficultyWorldHealth.cs','src/Difficulty/CoopDifficultyDispatch.cs') {
  if (!$treeByRel.ContainsKey($difficultyHooks)) { continue }
  $ps = [TwinCells.Build.PartSource]::new()
  $ps.Tree = $treeByRel[$difficultyHooks]; $ps.RelPath = $difficultyHooks
  $ps.Folder = '31-Difficulty'; $ps.Number = 31; $ps.ModuleId = 'Difficulty'
  $ppIn.Parts.Add($ps)
}
foreach ($l in (Read-LinesIfPresent (Join-Path $BuildDir 'transpilers.tsv'))) { $ppIn.TranspilerLines.Add($l) }
foreach ($l in (Read-LinesIfPresent (Join-Path $BuildDir 'subfeatures.tsv'))) { $ppIn.SubfeatureLines.Add($l) }
# M1 B1 review round 3: the reviewed HookHub API and HarmonyLib/MonoMod lists (required by the pass when parts/ has sources)
foreach ($l in (Read-LinesIfPresent (Join-Path $BuildDir 'hookhub-api.tsv'))) { $ppIn.HookHubApiLines.Add($l) }
foreach ($l in (Read-LinesIfPresent (Join-Path $BuildDir 'partspass-rules.tsv'))) { $ppIn.RulesLines.Add($l) }
# M1 B1 review round 5 (D-M1-30): the reviewed deny list, required on every build (its scope-"all" rows are checked below on
# every compiled source; its scope-"parts" rows by the parts pass)
$denyLines = [string[]]@(Read-LinesIfPresent (Join-Path $BuildDir 'deny-list.tsv'))
foreach ($l in $denyLines) { $ppIn.DenyListLines.Add($l) }
$denyErrs = @([TwinCells.Build.DenyList]::Validate($denyLines))
if ($denyErrs.Count -gt 0) { $denyErrs | Select-Object -First 20 | ForEach-Object { Write-Host "  $_" }; Fail "build/deny-list.tsv: $($denyErrs.Count) error(s)" }
$pp = [TwinCells.Build.PartsPass]::Run($ppIn)
if ($pp.Errors.Count -gt 0) { $pp.Errors | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }; Fail "parts pass: $($pp.Errors.Count) error(s)" }
$comp = $pp.Output
# G-PATCH build data: the committed files must equal what this build extracted.
function Sync-PatchData([string]$name, [string]$what, [string[]]$columns, [string[]]$built) {
  $path = Join-Path $BuildDir $name
  $committed = [string[]]@(Read-LinesIfPresent $path | ForEach-Object { $_.TrimEnd() } | Where-Object { $_.Length -gt 0 -and -not $_.StartsWith('#') })
  if (($committed -join "`n") -cne ($built -join "`n")) {
    if (-not $UpdatePatchData) {
      $only = @($committed | Where-Object { $built -cnotcontains $_ } | ForEach-Object { "  <= $_" }) + @($built | Where-Object { $committed -cnotcontains $_ } | ForEach-Object { "  => $_" })
      $only | Select-Object -First 20 | ForEach-Object { Write-Host $_ }
      Fail "G-PATCH: build/$name differs from this build's parts pass ('=>' = extracted but not committed; order counts). Rebuild with -UpdatePatchData, review and commit the file."
    }
    $header = @("# Gate G-PATCH, build half: $what. Generated by build/build.ps1 -UpdatePatchData from the parts pass",
      '# (build/lib/PartsPass.cs) and checked on every build. Do not edit by hand.', "# columns: $($columns -join '<TAB>')")
    [IO.File]::WriteAllText($path, ((@($header) + @($built)) -join "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))
    Write-Host "G-PATCH: build/$name rewritten ($($built.Count) lines)"
  }
  Sha256Text ((($built -join "`n")) + "`n")
}
$patchTargetsSha = Sync-PatchData 'patch-targets.txt' 'every HookHub install of parts/ (target, patch method, owner, order)' ([TwinCells.Build.PartsPass]::PatchTargetsHeader) ([string[]]$pp.PatchTargets)
$patchMethodsSha = Sync-PatchData 'patch-methods.tsv' 'counter slots of the counted part methods, with per-target sub-slots' ([TwinCells.Build.PartsPass]::PatchMethodsHeader) ([string[]]$pp.PatchMethods)

# ---------- type-origin.tsv (migration design 1.8 item 4): every declared type -> legacy | parts/NN-X | src | worker ----------
# M1 B3c: computed before the emit, because the owner column of the GameProxy member list (G8) is derived from it.
$typeLines = New-Object System.Collections.Generic.List[string]
foreach ($l in [TwinCells.Build.BuildFacts]::TypeOrigins($comp, $MapPrefix)) { $typeLines.Add($l) }
$originMap = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($l in $typeLines) { $c = $l.Split("`t"); $originMap[$c[0]] = $c[1] }
if ($workerComp) {
  $mainTypes = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  foreach ($l in $typeLines) { [void]$mainTypes.Add($l.Split("`t")[0]) }
  foreach ($l in [TwinCells.Build.BuildFacts]::TypeOrigins($workerComp, $MapPrefix)) {
    if ($mainTypes.Contains($l.Split("`t")[0])) { Fail "type $($l.Split("`t")[0]) is declared in both $AssemblyName.dll and $WorkerName.dll" }
    $typeLines.Add($l)
  }
}
$typeArr = $typeLines.ToArray(); [Array]::Sort($typeArr, [StringComparer]::Ordinal)
$typeOriginBytes = [Text.UTF8Encoding]::new($false).GetBytes(((@('# type<TAB>origin (ILTool type names). Generated by build/build.ps1.') + $typeArr) -join "`n") + "`n")
$byOrigin = [ordered]@{}
foreach ($l in $typeArr) { $o = $l.Split("`t")[1]; if (-not $byOrigin.Contains($o)) { $byOrigin[$o] = 0 }; $byOrigin[$o]++ }

$eo = New-TcEmitOptions -PdbName "$AssemblyName.pdb"
$embedded = [System.Collections.Generic.List[Microsoft.CodeAnalysis.EmbeddedText]]::new()
$embedded.Add([Microsoft.CodeAnalysis.EmbeddedText]::FromSource($stampPath, $stampText))
# Gate G8, build-time half: the GameProxy member list is embedded as a resource (read by TwinCells.Startup.StartupGate at
# start-up) and must equal the list of GameProxy members this very DLL references (build/gates/ProxyRefs.cs), each with its
# owner column (M1 B3c, migration design 1.7: "core", or the parts that alone reference it; ProxyRefs.ExtractOwned from
# type-origin.tsv). The committed file is hashed and embedded with LF line endings, so the checkout's line endings do not
# matter.
# M1 B3c (handover B3b-8): the build data ModuleHost reads at start-up are embedded too: TwinCells.Transpilers.tsv
# (build/transpilers.tsv as committed, LF) and TwinCells.PatchMethods.tsv (the parts pass's patch-methods rows, LF; equal to
# the committed build/patch-methods.tsv, checked above). Without them a built module fails closed in ModuleHost's pre-pass.
$MemberResource = 'TwinCells.GameProxyMembers.txt'
$TranspilersResource = 'TwinCells.Transpilers.tsv'
$PatchMethodsResource = 'TwinCells.PatchMethods.tsv'
$membersPath = Join-Path $BuildDir 'gameproxy-members.txt'
if (-not ('TwinCellsBuildResources' -as [type])) {
  Add-Type -ReferencedAssemblies (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), 'System.Runtime', 'System.IO', 'System.Collections' -CompilerOptions '/nowarn:1701' -TypeDefinition @'
public static class TwinCellsBuildResources {
  public static Microsoft.CodeAnalysis.ResourceDescription[] Make(string[] names, byte[][] data) {
    var r = new Microsoft.CodeAnalysis.ResourceDescription[names.Length];
    for (int i = 0; i < names.Length; i++) { var d = data[i]; r[i] = new Microsoft.CodeAnalysis.ResourceDescription(names[i], () => new System.IO.MemoryStream(d, false), true); }
    return r;
  }
}
'@
}
if (-not ('ProxyRefs' -as [type])) { Add-Type -Path (Join-Path $BuildDir 'gates\ProxyRefs.cs') -CompilerOptions '/nowarn:1701' }
if ($null -eq ('ProxyRefs' -as [type]).GetMethod('ExtractOwned')) { Fail 'an older build/gates/ProxyRefs.cs (without ExtractOwned) is already loaded in this session; run in a fresh pwsh' }
function Get-MemberListBytes([string[]]$lines) { [Text.UTF8Encoding]::new($false).GetBytes((($lines -join "`n") + "`n")) }
$transpilersPath = Join-Path $BuildDir 'transpilers.tsv'
$transpilerBytes = [Text.UTF8Encoding]::new($false).GetBytes($(if (Test-Path -LiteralPath $transpilersPath) { ([IO.File]::ReadAllText($transpilersPath)) -replace "`r`n", "`n" } else { '' }))
$patchMethodBytes = Get-MemberListBytes ([string[]]@(@('# columns: slot, sub, part, kind, method, target (the parts pass rows of build/patch-methods.tsv)') + @($pp.PatchMethods)))
$shaderCatalog = [IO.File]::ReadAllText((Join-Path $RepoRoot 'legacy/Mobs/MobShaderKeys.tsv')).Replace("`r`n", "`n")
$shaderBytes = [Text.Encoding]::UTF8.GetBytes($shaderCatalog)
function Emit-Once([byte[]]$memberBytes) {
  $peMs = [IO.MemoryStream]::new(); $pdbMs = [IO.MemoryStream]::new()
  $resDesc = [TwinCellsBuildResources]::Make([string[]]@($MemberResource, $TranspilersResource, $PatchMethodsResource, 'TwinCells.MobShaderKeys.tsv'), [byte[][]]@($memberBytes, $transpilerBytes, $patchMethodBytes, $shaderBytes))
  $r = $comp.Emit($peMs, $pdbMs, $null, $null, $resDesc, $eo, $null, $null, $embedded, $null, [Threading.CancellationToken]::None)
  @{ result = $r; pe = $peMs.ToArray(); pdb = $pdbMs.ToArray() }
}
$committedLines = @()
if (Test-Path -LiteralPath $membersPath) {
  $committedLines = @([IO.File]::ReadAllLines($membersPath) | ForEach-Object { $_.TrimEnd() } | Where-Object { $_.Length -gt 0 -and -not $_.StartsWith('#') })
}
$memberBytes = Get-MemberListBytes $committedLines
$emit = Emit-Once $memberBytes
$res = $emit.result
# M1 B1 review round 5 (D-M1-30; build/deny-list.tsv rows type-conflict-diagnostic and type-conflict-pragma): any
# CS0435-CS0438, reported or suppressed (the TC options report suppressed diagnostics), and any `#pragma warning disable`
# that is bare or names one of them, in every compiled source (the worker's trees included), fail the build
$tcTrees = @($comp.SyntaxTrees); if ($workerComp) { $tcTrees += @($workerComp.SyntaxTrees) }
$tcDiags = @($res.Diagnostics); if ($wRes) { $tcDiags += @($wRes.Diagnostics) }
$tcHits = Get-TcTypeConflictHits $tcTrees $tcDiags
if ($tcHits.Count -gt 0) { $tcHits | Select-Object -First 20 | ForEach-Object { Write-Host "  $_" }; Fail "deny list: $($tcHits.Count) type-conflict hit(s) (build/deny-list.tsv)" }
# suppressed diagnostics are reported (above) but are no warnings of this build: diagnostics.txt lists the effective ones
$diag = @($res.Diagnostics | Where-Object { $_.Severity -ne [Microsoft.CodeAnalysis.DiagnosticSeverity]::Hidden -and -not $_.IsSuppressed })
$errs = @($diag | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error })
$warns = @($diag | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Warning })
# M1 B1 review round 3: sorted (ordinal), because the concurrent compile reports diagnostics in a varying order
$diagLines = [Collections.Generic.List[string]]::new(); foreach ($d in $diag) { $diagLines.Add($d.ToString()) }; $diagLines.Sort([StringComparer]::Ordinal)
[IO.File]::WriteAllLines((Join-Path $OutDir 'diagnostics.txt'), [string[]](@($diagLines) + "end: errors=$($errs.Count) warnings=$($warns.Count)"))
Write-Host "compile: sources=$($trees.Count) refs=$($mrefs.Count) success=$($res.Success) errors=$($errs.Count) warnings=$($warns.Count)"
if (-not $res.Success) { $errs | Select-Object -First 20 | ForEach-Object { Write-Host $_.ToString() }; Fail 'compilation failed (see diagnostics.txt)' }
$builtLines = [string[]][ProxyRefs]::ExtractOwned([byte[]]$emit.pe, 'GameProxy', $originMap)
$memberDiff = @(Compare-Object -CaseSensitive -ReferenceObject $committedLines -DifferenceObject $builtLines)
if ($memberDiff.Count -gt 0) {
  if (-not $UpdateGameProxyMembers) {
    $memberDiff | Select-Object -First 20 | ForEach-Object { Write-Host "  G8 $($_.SideIndicator) $($_.InputObject)" }
    Fail "G8: build/gameproxy-members.txt differs from the GameProxy members this build references ($($memberDiff.Count) lines; '=>' = referenced but not listed). Rebuild with -UpdateGameProxyMembers, review and commit the list."
  }
  $header = @('# Gate G8: every GameProxy type (T), method (M) and field (F) TwinCells.dll references. Generated by',
    '# build/build.ps1 -UpdateGameProxyMembers from the compiled DLL (build/gates/ProxyRefs.cs); embedded as the resource',
    "# $MemberResource and checked by reflection at start-up (src/Startup/ProxyMemberCheck.cs). Do not edit by hand.",
    '# M1 B3c: after a TAB, the owner: "core" (blocks Twin Cells when missing, M0) or the modules that alone reference the',
    '# member (comma-separated; only they fail when it is missing); computed from type-origin.tsv (ProxyRefs.ExtractOwned).')
  [IO.File]::WriteAllText($membersPath, ((@($header) + $builtLines) -join "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))
  Write-Host "G8: build/gameproxy-members.txt rewritten ($($builtLines.Count) lines, $($memberDiff.Count) changed); re-emitting with the new list"
  $committedLines = @($builtLines)
  $memberBytes = Get-MemberListBytes $committedLines
  $emit = Emit-Once $memberBytes
  if (-not $emit.result.Success) { Fail 're-emit failed' }
  $again = [string[]][ProxyRefs]::ExtractOwned([byte[]]$emit.pe, 'GameProxy', $originMap)
  if (@(Compare-Object -CaseSensitive $committedLines $again).Count -gt 0) { Fail 'G8: member list unstable between emits' }
}
$coreLines = @($builtLines | Where-Object { $_.EndsWith("`tcore") }).Count
$memberInfo = [ordered]@{ resource = $MemberResource; lines = $builtLines.Count; sha256 = Sha256Bytes $memberBytes
  types = @($builtLines | Where-Object { $_.StartsWith('T ') }).Count; methods = @($builtLines | Where-Object { $_.StartsWith('M ') }).Count
  fields = @($builtLines | Where-Object { $_.StartsWith('F ') }).Count; core = $coreLines; modules = $builtLines.Count - $coreLines
  check = 'committed list (with the owner column) equals the DLL references' }
$buildData = [ordered]@{ transpilers = [ordered]@{ resource = $TranspilersResource; sha256 = Sha256Bytes $transpilerBytes }
  patchMethods = [ordered]@{ resource = $PatchMethodsResource; sha256 = Sha256Bytes $patchMethodBytes; rows = @($pp.PatchMethods).Count } }
Write-Host "G8 (build): GameProxy member list matches the DLL ($($builtLines.Count) lines, core=$coreLines modules=$($builtLines.Count - $coreLines), sha256 $($memberInfo.sha256.Substring(0,16)))"
$dllBytes = $emit.pe; $pdbBytes = $emit.pdb

# ---------- private path scan ----------
$needles = New-Object System.Collections.Generic.List[string]
foreach ($p in @($RepoRoot, $RefDir, $OutDir, $env:USERPROFILE, $HOME, (Split-Path $ResPak), (Split-Path $SteamApi64))) {
  if (-not $p) { continue }; $f = [IO.Path]::GetFullPath($p).TrimEnd('\')
  foreach ($v in @($f, $f.Replace('\', '/'))) { if ($v.Length -ge 4 -and -not $needles.Contains($v)) { $needles.Add($v) } }
}
$latin1 = [Text.Encoding]::Latin1
function Find-Needle([string]$hay, [string]$n) {
  # $hay is the file as a Latin-1 string (one char per byte); look for the needle as UTF-8 and UTF-16LE bytes.
  foreach ($enc in [Text.Encoding]::UTF8, [Text.Encoding]::Unicode) {
    $nb = $latin1.GetString($enc.GetBytes($n))
    if ($hay.IndexOf($nb, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
  }
  return $false
}
$scan = @(@('TwinCells.dll', $dllBytes), @('TwinCells.pdb', $pdbBytes))
if ($workerBytes) { $scan += , @("$WorkerName.dll", $workerBytes) }
foreach ($pair in $scan) {
  $hay = $latin1.GetString([byte[]]$pair[1])
  foreach ($n in $needles) { if (Find-Needle $hay $n) { Fail "$($pair[0]) contains a machine path ($($n.Length) chars)" } }
}

# ---------- package ----------
[IO.File]::WriteAllBytes((Join-Path $ModDir "$AssemblyName.dll"), $dllBytes)
[IO.File]::WriteAllBytes((Join-Path $ModDir "$AssemblyName.pdb"), $pdbBytes)
if ($workerBytes) { [IO.File]::WriteAllBytes((Join-Path $ModDir "$WorkerName.dll"), $workerBytes) }
# modinfo "assemblies": the worker first when it exists (Alpha2's proven load order, migration design D-M1-06).
$asmLines = if ($workerBytes) { @("    `"$WorkerName.dll`",", "    `"$AssemblyName.dll`"") } else { @("    `"$AssemblyName.dll`"") }
$modinfo = @(
  '{'
  "  `"name`": `"$AssemblyName`","
  "  `"version`": `"$version`","
  '  "type": "mod",'
  '  "tags": [],'
  "  `"dccmversion`": `"$dccmVersion`","
  '  "assemblies": ['
  $asmLines
  '  ],'
  "  `"main`": `"$MainType`","
  '  "dependencies": []'
  '}'
) -join "`r`n"
[IO.File]::WriteAllText((Join-Path $ModDir 'modinfo.json'), $modinfo, [Text.UTF8Encoding]::new($false))
foreach ($k in $inputs.Keys) {
  $dst = Join-Path $ModDir $k
  Copy-Item -LiteralPath $inputs[$k].path -Destination $dst
  if ((Sha256File $dst) -ne $inputs[$k].sha256) { Fail "copy of $k changed its hash" }
}
Remove-Item -LiteralPath $ObjDir -Recurse -Force
[IO.File]::WriteAllBytes((Join-Path $OutDir 'type-origin.tsv'), $typeOriginBytes)

# ---------- parts-pass report ----------
$rp = $pp.Report
$partsPassReport = [ordered]@{
  schema = 1
  source = 'build/lib/PartsPass.cs'; sourceSha256 = $partsPassSha
  partFiles = $rp.PartFiles; treesChanged = $rp.TreesChanged
  jitpMethods = $rp.JitpMethods; jitpMerged = $rp.JitpMerged; jitpAlready = $rp.JitpAlready; jitpNoBody = $rp.JitpNoBody
  jitpExempt = [ordered]@{}; lambdasParenthesised = $rp.LambdasParenthesised; propertiesExpanded = $rp.PropertiesExpanded
  implicitInitializers = $rp.ImplicitInitializers
  installs = $rp.Installs; targets = $rp.Targets; typedTargets = $rp.TypedTargets; deferredTargets = $rp.DeferredTargets
  dccmTargets = $rp.DccmTargets; nestedTargets = $rp.NestedTargets; nativeHooks = $rp.NativeHooks
  counterSlots = $rp.CounterSlots; subSlots = $rp.SubSlots; multiTargetMethods = $rp.MultiTargetMethods
  helperExpansions = $rp.HelperExpansions; foreachExpansions = $rp.ForeachExpansions
  transpilers = $rp.Transpilers; reported = $rp.Reported; selfAsserted = $rp.SelfAsserted; matchedRewrites = $rp.MatchedRewrites; helpers = $rp.Helpers
  patchTargetsSha256 = $patchTargetsSha; patchMethodsSha256 = $patchMethodsSha
  multiTarget = [string[]]@($rp.MultiTarget); exempt = [string[]]@($rp.Exempt); helperSites = [string[]]@($rp.HelperSites); changed = [string[]]@($rp.Changed)
}
foreach ($k in $rp.JitpExempt.Keys) { $partsPassReport.jitpExempt[$k] = $rp.JitpExempt[$k] }
$partsPassJson = ($partsPassReport | ConvertTo-Json -Depth 6) + "`n"
$partsPassBytes = [Text.UTF8Encoding]::new($false).GetBytes($partsPassJson)
[IO.File]::WriteAllBytes((Join-Path $OutDir 'parts-pass.json'), $partsPassBytes)

# ---------- G2 metric: non-empty lines of *.cs under legacy/ and parts/ (src.SteamWorker/ reported separately) ----------
$g2 = [ordered]@{ definition = 'non-empty (after trim) lines of every *.cs file under legacy/ and parts/'; legacy = 0; parts = 0; total = 0; srcSteamWorker = $null }
foreach ($top in 'legacy', 'parts', 'src.SteamWorker') {
  $d = Join-Path $RepoRoot $top; if (-not (Test-Path -LiteralPath $d)) { continue }
  $n = 0; foreach ($f in Get-ChildItem -LiteralPath $d -Recurse -File -Filter *.cs) { foreach ($l in [IO.File]::ReadAllLines($f.FullName)) { if ($l.Trim().Length -gt 0) { $n++ } } }
  if ($top -eq 'src.SteamWorker') { $g2.srcSteamWorker = $n } else { $g2[$top] = $n }
}
$g2.total = $g2.legacy + $g2.parts

# ---------- build.json ----------
$asmNames = [string[]]@(); if ($workerBytes) { $asmNames += "$WorkerName.dll" }; $asmNames += "$AssemblyName.dll"
$exemptTotal = 0; foreach ($v in $rp.JitpExempt.Values) { $exemptTotal += $v }
$outputs = [ordered]@{}
foreach ($f in Get-ChildItem -LiteralPath $ModDir -File | Sort-Object Name) { $outputs["mod/$AssemblyName/$($f.Name)"] = [ordered]@{ size = $f.Length; sha256 = Sha256File $f.FullName } }
$inputsOut = [ordered]@{}; foreach ($k in $inputs.Keys) { $inputsOut[$k] = $inputs[$k].sha256 }
$build = [ordered]@{
  schema = 2
  label = $Label
  product = $AssemblyName
  version = $version
  assemblyVersion = $numeric
  informationalVersion = $infoVersion
  commit = $commit
  dirty = [bool]$dirty
  modinfo = [ordered]@{ name = $AssemblyName; main = $MainType; dccmversion = $dccmVersion; dependencies = @(); assemblies = $asmNames }
  toolchain = [ordered]@{
    pwsh = $pwshVersion
    dotnetRuntime = [Environment]::Version.ToString()
    roslyn = $roslyn
    refPackCount = $refPackFiles.Count
    refPackSha256 = $refPackHash
    compileOptionsSha256 = Sha256TextFile (Join-Path $BuildDir 'lib\CompileOptions.ps1')
  }
  compile = [ordered]@{
    languageVersion = $TcLanguageVersion; optimization = 'release-debug-plus'; platform = 'x64'; nullable = 'enable'; deterministic = $true
    highEntropyVA = $true; pathMap = $MapPrefix; sourceOrder = 'legacy/ in MSBuild glob order (per folder: files, then sub-folders; OrdinalIgnoreCase), then parts/ in parts/order.tsv order, then src/ in glob order; then build/generated (ordinal); then the build stamp'
    defines = $Defines; suppressed = $Suppressed; excludes = $SourceExcludes
    sourceCount = $trees.Count; sourceSetSha256 = $sourceSetHash
    errors = $errs.Count; warnings = $warns.Count
  }
  references = [ordered]@{
    manifestSha256 = Sha256TextFile $manifestPath
    manifestHashNote = 'SHA-256 of build/refs-manifest.tsv with CRLF normalised to LF'
    compile = $refReport
    gameProxy = $gpInfo
    hostMissing = $hostMissing
    refDirExtra = $refExtra
  }
  inputs = $inputsOut
  gameProxyMembers = $memberInfo
  buildData = $buildData
  partsOrder = [ordered]@{
    file = 'parts/order.tsv'; present = (Test-Path -LiteralPath $orderPath); sha256 = $(if (Test-Path -LiteralPath $orderPath) { Sha256TextFile $orderPath } else { $null })
    entries = $order.Entries.Count; compiled = $order.Compiled.Count; deleted = @($order.Entries | Where-Object { $_.Change -eq 'deleted' }).Count
  }
  partsPass = [ordered]@{
    report = 'parts-pass.json'; reportSha256 = Sha256Bytes $partsPassBytes; sourceSha256 = $partsPassSha
    partFiles = $rp.PartFiles; treesChanged = $rp.TreesChanged; jitpMethods = $rp.JitpMethods; jitpExempt = $exemptTotal
    counterSlots = $rp.CounterSlots; multiTargetMethods = $rp.MultiTargetMethods; targets = $rp.Targets; helperExpansions = $rp.HelperExpansions
    patchTargetsSha256 = $patchTargetsSha; patchMethodsSha256 = $patchMethodsSha
    hookHubApiSha256 = $(if (Test-Path -LiteralPath (Join-Path $BuildDir 'hookhub-api.tsv')) { Sha256TextFile (Join-Path $BuildDir 'hookhub-api.tsv') } else { $null })
    rulesSha256 = $(if (Test-Path -LiteralPath (Join-Path $BuildDir 'partspass-rules.tsv')) { Sha256TextFile (Join-Path $BuildDir 'partspass-rules.tsv') } else { $null })
    # M1 B1 review round 5 (D-M1-30): the reviewed deny list (required; validated and enforced on every build)
    denyListSha256 = Sha256TextFile (Join-Path $BuildDir 'deny-list.tsv')
  }
  typeOrigin = [ordered]@{ file = 'type-origin.tsv'; sha256 = Sha256Bytes $typeOriginBytes; types = $typeArr.Count; byOrigin = $byOrigin }
  worker = $workerInfo
  emptyCatches = $emptyCatches
  outputs = $outputs
  privatePathScan = 'clean'
  g2 = $g2
}
$json = $build | ConvertTo-Json -Depth 8
[IO.File]::WriteAllText((Join-Path $OutDir 'build.json'), $json + "`n", [Text.UTF8Encoding]::new($false))
Write-Host "label=$Label commit=$commit dirty=$dirty informationalVersion=$infoVersion"
foreach ($k in $outputs.Keys) { Write-Host ("{0}  {1}" -f $outputs[$k].sha256, $k) }
Write-Host ("parts: files={0} changed={1} jitp={2} slots={3} targets={4}; type-origin: {5} types ({6}); emptyCatches: {7}" -f $rp.PartFiles, $rp.TreesChanged,
  $rp.JitpMethods, $rp.CounterSlots, $rp.Targets, $typeArr.Count, (($byOrigin.Keys | ForEach-Object { "$_=$($byOrigin[$_])" }) -join ' '),
  (($emptyCatches.Keys | ForEach-Object { "$_=$(if ($null -eq $emptyCatches[$_]) { '-' } else { $emptyCatches[$_] })" }) -join ' '))
Write-Host "G2 (non-empty .cs lines in legacy/ + parts/) = $($g2.total)"
Write-Host "build.ps1: OK -> $OutDir"
