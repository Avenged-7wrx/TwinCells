[CmdletBinding()]
param(
  # Parent folder for the two builds; <OutRoot>/<Label>-a and <OutRoot>/<Label>-b must not exist yet.
  [Parameter(Mandatory)][string]$OutRoot,
  [string]$Label = 'g1c',
  # Passed through to build.ps1 when given (otherwise build.ps1 reads build/local.json).
  [string]$RefDir, [string]$GameProxy, [string]$ResPak, [string]$SteamApi64,
  # M1 B1 review round 4 (finding "G1c has no negative case in the gate self-test"): compare <OutRoot>/<Label>-a and -b,
  # which must exist (two prepared build output folders), without building. The comparison is the same code, so the gate
  # self-test can prove that a per-build difference in any compared file fails G1c.
  [switch]$NoCommitStamp,
  [switch]$CompareOnly
)
# Gate G1c: two clean builds of the same tree into fresh folders must be byte-identical. Each build runs in its own child
# pwsh process (M1 B1 review round 5).
# Compares every file of mod/TwinCells/ (both DLLs once the worker exists, PDB, modinfo.json, res.pak, steam_api64.dll),
# the build facts type-origin.tsv, parts-pass.json and diagnostics.txt (M1 B1 review round 3: compared directly, not only
# through their build.json pins; diagnostics.txt is sorted by build.ps1), and build.json (without its "label" line).
# Verdict (migration design section 3): "G1c: PASS files=<n> identical=<n>" or "G1c: FAIL files=<n> identical=<n>
# differences=<n>" after the first differing file and offset. Exit code 0 = PASS, 1 = FAIL, 2 = error.
# M1 B4a (migration design section 10 item 4; engineering review B1R-19, B1R2-17): the Steam worker is a required file of the compare
# set. When this repository's src.SteamWorker/ holds .cs files, both builds must contain mod/TwinCells/TwinCells.SteamWorker.dll
# and name it in build.json ("worker", with the file's SHA-256; modinfo.json lists it first), else that build counts as a
# difference; a build.json "worker" whose file is missing or differs from its pin is a difference too. The worker line
# "G1c worker: <sha256> in both builds" is printed before the verdict. M1 B12a (gap G4-B12-4): that worker check is one more
# compared item (files and identical count it: files=11 identical=11 with the worker), and the line is printed only when it
# passed.
$ErrorActionPreference = 'Stop'
$BuildDir = Split-Path $PSScriptRoot -Parent
# the build facts next to the mod folder (build.ps1 writes all three on every build); Test-GateNegatives plants a
# per-build difference in each of them
$G1cBuildFacts = @('type-origin.tsv', 'parts-pass.json', 'diagnostics.txt')
$dirs = @((Join-Path $OutRoot "$Label-a"), (Join-Path $OutRoot "$Label-b"))
try {
  if ($CompareOnly) { foreach ($d in $dirs) { if (-not (Test-Path -LiteralPath (Join-Path $d 'mod\TwinCells'))) { throw "-CompareOnly: not a build output folder: $d" } } }
  else { foreach ($d in $dirs) { if (Test-Path -LiteralPath $d) { throw "output folder already exists: $d" } } }
  $pass = @()
  if ($NoCommitStamp) { $pass += '-NoCommitStamp' }
  foreach ($k in 'RefDir', 'GameProxy', 'ResPak', 'SteamApi64') { $v = Get-Variable -Name $k -ValueOnly; if ($v) { $pass += @("-$k", $v) } }
  # M1 B1 review round 5 (finding "G1c runs both builds inside its own pwsh process"): each build runs in a fresh child
  # pwsh, so per-process state (randomised string hashing, static caches, a type loaded by Add-Type) cannot make two
  # builds equal that two independent build processes would not
  $pw = Join-Path $PSHOME 'pwsh.exe'
  $i = 0
  foreach ($d in $dirs) {
    $i++
    if ($CompareOnly) { Write-Host "--- compare only: $d"; continue }
    Write-Host "--- build $i -> $d (child process)"
    & $pw -NoProfile -NonInteractive -File (Join-Path $BuildDir 'build.ps1') -OutDir $d -Label "$Label-$([char](96 + $i))" @pass | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "build $i failed (exit $LASTEXITCODE)" }
  }
} catch { Write-Host "G1c ERROR: $($_.Exception.Message)"; exit 2 }

function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }
$a = Join-Path $dirs[0] 'mod\TwinCells'; $b = Join-Path $dirs[1] 'mod\TwinCells'
$rels = @(@(Get-ChildItem -LiteralPath $a -File | ForEach-Object { "mod\TwinCells\$($_.Name)" }) + @(Get-ChildItem -LiteralPath $b -File | ForEach-Object { "mod\TwinCells\$($_.Name)" }) | Sort-Object -Unique)
# the build facts next to the mod folder (build.ps1 writes all three on every build)
$rels += $G1cBuildFacts
$fail = 0; $same = 0; $files = 0
Write-Host "--- compare"
foreach ($n in $rels) {
  $files++
  $pa = Join-Path $dirs[0] $n; $pb = Join-Path $dirs[1] $n
  if (-not (Test-Path -LiteralPath $pa) -or -not (Test-Path -LiteralPath $pb)) { Write-Host "DIFF  $n  present in only one build"; $fail++; continue }
  $ha = Sha $pa; $hb = Sha $pb
  if ($ha -eq $hb) { Write-Host "SAME  $ha  $n"; $same++; continue }
  $ba = [IO.File]::ReadAllBytes($pa); $bb = [IO.File]::ReadAllBytes($pb)
  $first = -1; $count = 0
  for ($j = 0; $j -lt [Math]::Min($ba.Length, $bb.Length); $j++) { if ($ba[$j] -ne $bb[$j]) { if ($first -lt 0) { $first = $j }; $count++ } }
  # equal common prefix, different sizes: the first difference is where the shorter file ends; the bytes only one file
  # has count as differing (review round 5 minor finding: "0 differing bytes" for a size-only difference)
  if ($first -lt 0) { $first = [Math]::Min($ba.Length, $bb.Length) }
  $count += [Math]::Abs($ba.Length - $bb.Length)
  Write-Host ("DIFF  {0}  sizes {1}/{2}, {3} differing bytes, first at 0x{4:X}" -f $n, $ba.Length, $bb.Length, $count, $first)
  $fail++
}
# M1 B4a: the worker of each build (required when src.SteamWorker/ has sources; its build.json pin and modinfo order)
$workerRel = 'mod\TwinCells\TwinCells.SteamWorker.dll'
$repoWorker = Join-Path (Split-Path $BuildDir -Parent) 'src.SteamWorker'
$expectWorker = (Test-Path -LiteralPath $repoWorker) -and @(Get-ChildItem -LiteralPath $repoWorker -Recurse -File -Filter *.cs).Count -gt 0
$workerSha = @()
# M1 B12a (gap G4-B12-4 of offline verification: a failed worker check left "files" equal to "identical" and still printed
# "G1c worker: ... in both builds"): the worker check is one compared item of its own; it is identical only when neither build
# has a worker problem and the two workers are equal (or neither build has one and none is expected), and only then is the
# "G1c worker:" line printed
$files++
$workerOk = $true
foreach ($d in $dirs) {
  $wf = Join-Path $d $workerRel
  $bj = Get-Content -Raw -LiteralPath (Join-Path $d 'build.json') | ConvertFrom-Json
  $has = Test-Path -LiteralPath $wf -PathType Leaf
  # (a consistency check per build, not a compared file: it adds to differences only)
  $problem = $null
  if ($expectWorker -and -not $has) { $problem = "src.SteamWorker/ has sources, but $workerRel is missing" }
  elseif ($bj.worker -and -not $has) { $problem = "build.json names a worker, but $workerRel is missing" }
  elseif ($has -and -not $bj.worker) { $problem = "$workerRel exists, but build.json names no worker" }
  elseif ($has -and (Sha $wf) -ne [string]$bj.worker.sha256) { $problem = "$workerRel differs from its build.json pin (worker.sha256)" }
  elseif ($has) {
    $mi = Get-Content -Raw -LiteralPath (Join-Path $d 'mod\TwinCells\modinfo.json') | ConvertFrom-Json
    if (@($mi.assemblies)[0] -ne 'TwinCells.SteamWorker.dll') { $problem = 'modinfo.json does not list TwinCells.SteamWorker.dll first' }
  }
  if ($problem) { Write-Host "DIFF  worker of $(Split-Path $d -Leaf): $problem"; $fail++; $workerOk = $false }
  if ($has) { $workerSha += (Sha $wf) }
}
if ($workerOk -and $workerSha.Count -eq 2 -and $workerSha[0] -eq $workerSha[1]) { Write-Host "G1c worker: $($workerSha[0]) in both builds"; $same++ }
elseif ($workerOk -and $workerSha.Count -eq 0 -and -not $expectWorker) { Write-Host 'G1c worker: none (src.SteamWorker/ has no sources)'; $same++ }
$files++
$ja = @([IO.File]::ReadAllLines((Join-Path $dirs[0] 'build.json')) | Where-Object { $_ -notmatch '^\s*"label":' })
$jb = @([IO.File]::ReadAllLines((Join-Path $dirs[1] 'build.json')) | Where-Object { $_ -notmatch '^\s*"label":' })
if (($ja -join "`n") -ceq ($jb -join "`n")) { Write-Host 'SAME  build.json (label line excluded)'; $same++ }
else {
  $fail++
  Write-Host 'DIFF  build.json (label line excluded):'
  Compare-Object $ja $jb | ForEach-Object { Write-Host "  $($_.SideIndicator) $($_.InputObject)" }
}
if ($fail -eq 0) { Write-Host "G1c: PASS files=$files identical=$same"; exit 0 }
Write-Host "G1c: FAIL files=$files identical=$same differences=$fail"; exit 1
