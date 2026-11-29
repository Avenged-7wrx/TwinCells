[CmdletBinding()]
param(
  # The built assembly (normally <OutDir>/mod/TwinCells/TwinCells.dll).
  [Parameter(Mandatory)][string]$Dll,
  # Member list to compare with. Default: build/gameproxy-members.txt of this repository.
  [string]$MemberList,
  # Optional: a GameProxy.dll as DCCM generates it (coremod/cache). The run-time check (src/Startup/ProxyMemberCheck.cs)
  # then runs against it by reflection, loaded with -RefDir in an isolated, collectible load context (no code runs).
  [string]$GameProxy,
  # Folder with the DCCM host DLLs GameProxy needs to load (refs-manifest.tsv set). Required with -GameProxy.
  [string]$RefDir,
  # Optional: hlboot.dat and a DCCM coremod/core/host folder to run the identity decisions (EnvironmentPins) on.
  [string]$HlbootDat,
  [string]$HostDir,
  # Optional folder for the report (G8.txt).
  [string]$ReportDir,
  # Run only parts 1-2 when -GameProxy/-RefDir/-HlbootDat/-HostDir are not all given. The verdict is then PARTIAL,
  # never PASS (review R3-F2). Without this switch all four are required.
  [switch]$BuildTimeOnly,
  # M1 B3c: the type-origin.tsv of the build that made -Dll (the owner column of the member list is computed from it).
  # Default: <build>/type-origin.tsv for <build>/mod/TwinCells/TwinCells.dll, else type-origin.tsv next to the DLL.
  [string]$TypeOrigin
)
# M1 B3c (migration design 1.7 and section 3 row G8): each line of the member list carries its owner column ("core", or the
# modules that alone reference the member; build/gates/ProxyRefs.cs ExtractOwned over type-origin.tsv), so part 1 compares
# the lines with their owners; part 3 reports the missing members of core and of modules apart; the PASS line is
# "G8: PASS members=<n> core=<n> modules=<n> missing=0".
# Gate G8 (project plan section 5.9), build-time half plus an offline run of the start-up decisions:
#   1. the GameProxy members the DLL references (build/gates/ProxyRefs.cs) equal the committed list;
#   2. the DLL embeds that list (resource TwinCells.GameProxyMembers.txt, LF line endings) byte for byte;
#   3. every listed member resolves in a given GameProxy.dll (the start-up check, run offline);
#   4. hlboot.dat SHA-256 and the DCCM 35.13.5 generator files pass the start-up identity decisions.
# Parts 3 and 4 need -GameProxy/-RefDir and -HlbootDat/-HostDir; G8 is PASS only when all four parts ran. With
# -BuildTimeOnly the missing parts are skipped and the verdict is PARTIAL (exit 0).
# Read-only. Exit code 0 = PASS or (with -BuildTimeOnly) PARTIAL, 1 = FAIL, 2 = error.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..'))
$lines = [Collections.Generic.List[string]]::new()
$fail = 0
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  $missingInputs = @(@('GameProxy', 'RefDir', 'HlbootDat', 'HostDir') | Where-Object { -not (Get-Variable -Name $_ -ValueOnly) })
  if ($missingInputs.Count -gt 0 -and -not $BuildTimeOnly) { throw "missing -$($missingInputs -join ', -') (parts 3-4 of G8); pass them, or -BuildTimeOnly for a PARTIAL verdict" }
  if (-not $MemberList) { $MemberList = Join-Path $RepoRoot 'build\gameproxy-members.txt' }
  if (-not ('ProxyRefs' -as [type])) { Add-Type -Path (Join-Path $GateDir 'ProxyRefs.cs') -CompilerOptions '/nowarn:1701' }
  if (-not $TypeOrigin) {
    $dllDir = Split-Path ([IO.Path]::GetFullPath($Dll)) -Parent
    $cand = @((Join-Path (Split-Path (Split-Path $dllDir -Parent) -Parent) 'type-origin.tsv'), (Join-Path $dllDir 'type-origin.tsv'))
    $TypeOrigin = @($cand | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1)[0]
    if (-not $TypeOrigin) { throw "type-origin.tsv of the build not found ($($cand -join ' or ')); pass -TypeOrigin" }
  }
  $originMap = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
  foreach ($l in [IO.File]::ReadAllLines($TypeOrigin)) { if (-not $l -or $l.StartsWith('#')) { continue }; $c = $l.Split("`t"); if ($c.Count -ne 2) { throw "type-origin.tsv: bad line '$l'" }; $originMap[$c[0]] = $c[1] }
  $asm = & (Join-Path $GateDir 'Compile-InMemory.ps1') -Sources @(
    (Join-Path $RepoRoot 'src\Startup\ProxyMemberCheck.cs'), (Join-Path $RepoRoot 'src\Startup\EnvironmentPins.cs')) -AssemblyName 'TwinCells.G8'
  $pmc = $asm.GetType('TwinCells.Startup.ProxyMemberCheck', $true)
  $pins = $asm.GetType('TwinCells.Startup.EnvironmentPins', $true)
} catch { Write-Host "G8 ERROR: $($_.Exception.Message)"; exit 2 }

$lines.Add("G8 dll=$Dll")
$lines.Add("dll sha256: $((Get-FileHash -LiteralPath $Dll -Algorithm SHA256).Hash)")
# 1. list equality
$committed = @([IO.File]::ReadAllLines($MemberList) | ForEach-Object { $_.TrimEnd() } | Where-Object { $_.Length -gt 0 -and -not $_.StartsWith('#') })
$built = [string[]][ProxyRefs]::ExtractOwned([IO.File]::ReadAllBytes($Dll), 'GameProxy', $originMap)
$diff = @(Compare-Object -CaseSensitive -ReferenceObject $committed -DifferenceObject $built)
$coreN = @($built | Where-Object { $_.EndsWith("`tcore") }).Count
$lines.Add("1. member list: committed=$($committed.Count) referenced=$($built.Count) (owners: core=$coreN modules=$($built.Count - $coreN); type-origin $TypeOrigin) differences=$($diff.Count)")
foreach ($d in $diff | Select-Object -First 30) { $lines.Add("   $($d.SideIndicator) $($d.InputObject)") }
if ($diff.Count -gt 0) { $fail++ }
# 2. embedded resource
$expected = [Text.UTF8Encoding]::new($false).GetBytes((($committed -join "`n") + "`n"))
$res = [ProxyRefs]::Resource($Dll, 'TwinCells.GameProxyMembers.txt')
if ($null -eq $res) { $lines.Add('2. embedded list: MISSING'); $fail++ }
elseif ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($res)) -ne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($expected))) {
  $lines.Add("2. embedded list: DIFFERS ($($res.Length) bytes vs $($expected.Length))"); $fail++
} else { $lines.Add("2. embedded list: equal ($($res.Length) bytes, sha256 $([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($res))))") }
# 3. run-time member check against a GameProxy
if ($GameProxy) {
  if (-not $RefDir) { Write-Host 'G8 ERROR: -RefDir is required with -GameProxy'; exit 2 }
  if (-not ('TwinCellsG8Context' -as [type])) {
    Add-Type -CompilerOptions '/nowarn:1701' -TypeDefinition @'
#nullable enable
using System.IO; using System.Reflection; using System.Runtime.Loader;
public sealed class TwinCellsG8Context : AssemblyLoadContext {
  readonly string dir;
  public TwinCellsG8Context(string d) : base("twincells-g8", true) { dir = d; }
  protected override Assembly? Load(AssemblyName n) { var p = Path.Combine(dir, n.Name + ".dll"); return File.Exists(p) ? LoadFromAssemblyPath(p) : null; }
}
'@
  }
  $ctx = [TwinCellsG8Context]::new([IO.Path]::GetFullPath($RefDir))
  $gp = $ctx.LoadFromAssemblyPath([IO.Path]::GetFullPath($GameProxy))
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $check = $pmc.GetMethod('Check').Invoke($null, @($gp, [Collections.Generic.List[string]]$committed))
  $sw.Stop()
  $modMissing = 0; foreach ($v in $check.ModuleMissing.Values) { $modMissing += $v }
  $lines.Add("3. member check vs $([IO.Path]::GetFileName($GameProxy)) sha256 $((Get-FileHash -LiteralPath $GameProxy -Algorithm SHA256).Hash.Substring(0,8)): checked=$($check.Checked) types=$($check.Types) methods=$($check.Methods) fields=$($check.Fields) missing=$($check.Missing.Count) (core=$($check.CoreMissing.Count) module lines=$($check.Missing.Count - $check.CoreMissing.Count)) malformed=$($check.Malformed.Count) owned=$($check.Owned) moduleOwned=$($check.ModuleOwned) in $($sw.ElapsedMilliseconds) ms")
  foreach ($m in $check.Missing | Select-Object -First 30) { $lines.Add("   missing $m") }
  if (-not $check.Ok) { $fail++ }
} else { $lines.Add('3. member check: not run (no -GameProxy)') }
# 4. identity decisions on real files
if ($HlbootDat -or $HostDir) {
  if ($HlbootDat) {
    $b = [IO.File]::ReadAllBytes($HlbootDat)
    $h256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($b)); $h384 = [Convert]::ToHexString([Security.Cryptography.SHA384]::HashData($b))
    $args4 = [object[]]@($h384, $h256, $null)
    $ok = $pins.GetMethod('CheckHlboot').Invoke($null, $args4)
    $lines.Add("4a. hlboot: sha256=$($h256.Substring(0,8)) sha384=$($h384.Substring(0,8)) -> $(if ($ok) { 'ok' } else { "FAIL $($args4[2])" })")
    if (-not $ok) { $fail++ }
  }
  if ($HostDir) {
    $hashes = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($pin in $pins.GetField('Generators').GetValue($null)) {
      $p = Join-Path $HostDir $pin.Key
      $hashes[$pin.Key] = if (Test-Path -LiteralPath $p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash } else { $null }
    }
    $ver = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $HostDir 'ModCore.dll')).Version
    $problems = $pins.GetMethod('CheckDccm').Invoke($null, @($ver, [Collections.Generic.IReadOnlyDictionary[string,string]]$hashes))
    $lines.Add("4b. DCCM: ModCore $ver, generators=$($hashes.Count) -> $(if ($problems.Count -eq 0) { 'ok' } else { 'FAIL ' + ($problems -join '; ') })")
    if ($problems.Count -gt 0) { $fail++ }
    # M1 B3c (D-M1-08): the three DCCM framework files of EnvironmentPins.FileMatches, by the same decision (HashMatches)
    $fileBad = [Collections.Generic.List[string]]::new()
    foreach ($pin in $pins.GetField('PinnedFiles').GetValue($null)) {
      $p = Join-Path $HostDir $pin.Key
      $h = if (Test-Path -LiteralPath $p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash } else { $null }
      if (-not $pins.GetMethod('HashMatches').Invoke($null, @($pin.Key, $h))) { $fileBad.Add("$($pin.Key) $(if ($h) { $h.Substring(0, 8) } else { 'missing' }) (pinned $($pin.Value.Substring(0, 8)))") }
    }
    $lines.Add("4c. DCCM framework files (FileMatches pins): $($pins.GetField('PinnedFiles').GetValue($null).Count) -> $(if ($fileBad.Count -eq 0) { 'ok' } else { 'FAIL ' + ($fileBad -join '; ') })")
    if ($fileBad.Count -gt 0) { $fail++ }
  }
} else { $lines.Add('4. identity decisions: not run (no -HlbootDat / -HostDir)') }
$lines.Add('')
$partial = ($missingInputs.Count -gt 0)
$lines.Add("G8: $(if ($fail -gt 0) { "FAIL ($fail)" } elseif ($partial) { "PARTIAL (build-time only; not run: -$($missingInputs -join ', -'))" } else { "PASS members=$($committed.Count) core=$coreN modules=$($committed.Count - $coreN) missing=0" })")
if ($ReportDir) { New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null; [IO.File]::WriteAllLines((Join-Path $ReportDir 'G8.txt'), [string[]]$lines) }
foreach ($l in $lines) { Write-Host $l }
if ($fail -eq 0) { exit 0 } else { exit 1 }
