[CmdletBinding()]
param(
  # The built assembly (normally <OutDir>/mod/TwinCells/TwinCells.dll). Its modinfo.json is read from the same folder.
  [string]$Dll,
  # Or the build output folder (build.ps1 -OutDir): the same as -Dll <Build>/mod/TwinCells/TwinCells.dll.
  [string]$Build,
  # The Steam worker. Default: TwinCells.SteamWorker.dll next to the DLL, when it exists (batch B4 on).
  [string]$WorkerDll,
  # Repository root whose compiled sources are scanned. Default: the repository this script lives in.
  [string]$RepoRoot,
  # Default: build/gates/g6-allowlist.txt of -RepoRoot.
  [string]$Allowlist,
  # Optional folder for the full report (G6.txt).
  [string]$ReportDir,
  # M1 exit mode (migration design D-M1-17, batch B10 on): the transitional ModuleHost.TypeIfPresent/TypeAnyState are
  # forbidden everywhere, and the worker DLL must exist (both DLLs are checked).
  [switch]$M1Exit
)
# Gate G6 (project plan section 5.9; migration design section 3, G6 row): no tie to the old mod or the Alpha2 pack.
# Nine rules, over the compiled sources (legacy/, parts/, src/, build/generated, and src.SteamWorker/ when present: Roslyn
# tokens with the build's defines, plus quoted text and words in disabled #if regions; comments are not checked) and over
# both DLLs (TwinCells.dll, and TwinCells.SteamWorker.dll when it exists):
#   R1 assembly-ref  no AssemblyRef to the old mod or a guarded mod (src/Compat/LegacyNames.cs GuardedMods; M0 checked
#                    DeadCellsMultiplayerMod, CoopPack, CoopSyncFixes and CoopTwinCells).
#   R2 modinfo       no dependency; no field other than "main" names the old mod or a guarded mod.
#   R3 hex           no string literal with a run of 64 or more hex digits outside src/Startup/EnvironmentPins.cs; in the
#                    DLL #US heaps and attribute blobs only the runs that EnvironmentPins.cs holds (TwinCells.dll; none in
#                    the worker). And no value of the forbidden pin list (base release, CoopPack, the Alpha2 GameProxy
#                    fingerprint and raw pins), matched as a case-insensitive substring, in string literals (also inside
#                    disabled #if regions), #US strings and attribute blobs. Not checked for pins (as in M0; M1 B1 review
#                    round 2): identifiers, numeric literals and metadata names.
#   R4 getIL         no GetILAsByteArray: identifier, string literal, #US string or MemberRef (D-M1-07, IlBytes instead).
#   R5 packRuntime   no CoopPackRuntime, PackParts, PackPins, PackProxyImage, FrozenRoots (identifiers, whole words in
#                    literals and #US strings, type/namespace/member names of both DLLs).
#   R6 transitional  ModuleHost.TypeIfPresent/TypeAnyState (D-M1-17): counted; only in parts/ and src/Platform/;
#                    forbidden everywhere with -M1Exit.
#   R7 oldName       the string "DeadCellsMultiplayerMod" only at the allowlisted literal sites (g6-allowlist.txt) or, in
#                    the worker (src.SteamWorker/ and its DLL), as the full name of a type defined in TwinCells.dll;
#                    TwinCells.dll's #US heap and attribute blobs only with allowlisted values. Namespaces (identifiers) and
#                    comments are counted and reported, not failed.
#   R8 guarded       a guarded mod name (LegacyNames.GuardedMods other than the old mod, case-insensitive) only in
#                    src/Compat/LegacyNames.cs, at an allowlisted literal site, or inside parts/<NN-Part>/ when every
#                    guarded name in it is the Alpha2 name of a contained part (D-M1-11, worded per the design re-check:
#                    any contained part's name in any part folder; own-folder and cross-part sites are reported apart).
#                    The DLLs: #US strings and type/namespace names only with values allowed in the sources; assembly
#                    names never.
#   R9 product       TwinCells.dll's assembly name equals src/Identity/Product.cs Name; the worker's #US heap holds that
#                    name exactly (the simple name it looks up), and no other casing of it.
#   G5 (-M1Exit only; migration design section 3 G5 row and revision 3 item 27, batch B12a): the message registry is still empty
#                    (project plan 10 M1 exit "G5 (registry still empty)"; the registry and its schema-hash gate arrive in M2a,
#                    PLAN 5.6 and 5.9): neither DLL defines a type named MessageRegistry or MessageSpec (PLAN 5.6's names) and
#                    neither #US heap holds a registry tag beyond FL-1 diagnostic literals used exclusively by its reader (PLAN 5.6: every registry
#                    message is tagged TC1.<NAME>|). One line "G5: PASS registry=0" (or "G5: FAIL registry=<n>") before the
#                    G6 verdict; each artefact is a violation of kind g5-registry (worker-g5-registry), so G6 -M1Exit fails too.
#                    M1 B12a fixes, round 1: the type name is compared without its generic arity (MessageSpec`1 is
#                    MessageSpec<T>) and in any casing (messageregistry); the tag prefix stays ordinal (PLAN 5.6's exact tag).
# Read-only. Exit code 0 = PASS, 1 = FAIL, 2 = error. Verdict line:
#   G6: PASS|FAIL rules=9 dlls=<n> hex=<violations> getIL=<violations> packRuntime=<violations> transitional=<sites>
#       oldName=<allowed sites> guarded=<contained-part sites>[ m1Exit][ violations=<n> <kind>=<n> ..., FAIL only: every
#       rule's violations, M1 B1 review finding; one count per violation kind, review round 3; the report lists them]
# Accepted residual (M1 B1 review round 3, finding "G6's DLL-side checks go by value"): the DLL side checks #US strings and
# attribute blobs by VALUE against what the sources allow. A constant-folded copy of an allowed value ("Coop" + "Probe"
# placed in src/, folded to the #US string "CoopProbe" that src/Compat/LegacyNames.cs legitimately holds) passes, since
# the source scan sees only the two halves and the #US heap has no site attribution. The same limit holds for the old-name
# allowlist values and the EnvironmentPins hex runs. Later batches must not assume #US attribution; a folded value that no
# source allows is still caught. M1 B12a (gap G11-B12-5, B11 review round 2 finding R2-F2): the same limit holds at run time:
# R3 checks literals, so a 64-hex pin assembled at run time from shorter literals (string.Concat of two 32-digit halves)
# passes G6; the backstop for new code is G-IL's allowlist (a new src/ type or method is unlisted) and, in parts/, G-PARITY
# (the method no longer equals SRC). No such split pin exists in parts/, src/ or src.SteamWorker/ at M1 exit (B11 round 2).
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  foreach ($p in @($Dll, $Build, $WorkerDll, $RepoRoot, $Allowlist, $ReportDir)) { if ($p -and $p -match '-Audit-(Host|Client)') { throw "audit pair path refused: $p" } }
  if ($Build -and $Dll) { throw 'pass -Build or -Dll, not both' }
  if ($Build) { $Dll = Join-Path ([IO.Path]::GetFullPath($Build)) 'mod\TwinCells\TwinCells.dll' }
  if (-not $Dll) { throw '-Dll or -Build is required' }
  $Dll = [IO.Path]::GetFullPath($Dll)
  if (-not (Test-Path -LiteralPath $Dll)) { throw "DLL not found: $Dll" }
  if ($WorkerDll) {
    $WorkerDll = [IO.Path]::GetFullPath($WorkerDll)
    if (-not (Test-Path -LiteralPath $WorkerDll)) { throw "worker DLL not found: $WorkerDll" }
  } else {
    $w = Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll'
    if (Test-Path -LiteralPath $w) { $WorkerDll = $w }
  }
  if (-not $RepoRoot) { $RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..')) }
  $RepoRoot = [IO.Path]::GetFullPath($RepoRoot)
  if (-not $Allowlist) { $Allowlist = Join-Path $RepoRoot 'build\gates\g6-allowlist.txt' }
  if (-not ('ProxyRefs' -as [type])) { Add-Type -Path (Join-Path $GateDir 'ProxyRefs.cs') -CompilerOptions '/nowarn:1701' }
  if (-not ('TwinCells.Gates.G6Meta' -as [type])) { Add-Type -Path (Join-Path $GateDir 'G6Meta.cs') -CompilerOptions '/nowarn:1701' }
  Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
  Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
} catch { Write-Host "G6 ERROR: $($_.Exception.Message)"; exit 2 }

$OldName = 'DeadCellsMultiplayerMod'
$LegacyNamesRel = 'src/Compat/LegacyNames.cs'
$ProductRel = 'src/Identity/Product.cs'
$EnvPinsRel = 'src/Startup/EnvironmentPins.cs'
# The M0 list; the guarded names of LegacyNames.cs are added below.
$ForbiddenRefs = [Collections.Generic.List[string]]@('DeadCellsMultiplayerMod', 'CoopPack', 'CoopSyncFixes', 'CoopTwinCells')
# Base release DLL, CoopPack DLL, the seven registered Alpha2 GameProxy fingerprint pins (alpha2-pack native/pins.json
# fingerprintPins; first 16 hex digits), and (M1) the raw GameProxy file hash and the hard-coded or unregistered part
# digests (first 8 hex digits; infra.md 1.6-1.7). Matched case-insensitively as substrings.
$ForbiddenPins = [ordered]@{
  'base release 378BE6B0' = '378BE6B0'
  'CoopPack 3D0A5880' = '3D0A5880'
  'pin CoopCorpseRotationFix' = 'B5940C22C05F4FCD'
  'pin CoopDeadCameraFix' = 'A497558489BA1C1C'
  'pin CoopRuneDropFix' = '1E31F2AB03BAEBC0'
  'pin CoopShrineFix' = 'F5878FBE24773BC3'
  'pin CoopShrineDeathFix' = 'E759E6B8E5E86908'
  'pin CoopNameplateFix' = '4730817F55DB4BF6'
  'pin CoopReviveCostFix' = '9036AAB167C39B56'
  'GameProxy raw file 2A1803BA' = '2A1803BA'
  'pin CoopReviveFix 33441935' = '33441935'
  'pin CoopBossTargetFix 45F78E82' = '45F78E82'
  'pin CoopBossOutroFix AAD286AD' = 'AAD286AD'
  'pin CoopComboFix D9D5D8CB' = 'D9D5D8CB'
  'pin CoopDeathSoundFix A39CFFB7' = 'A39CFFB7'
  'pin CoopOpt T3 B1B753A4' = 'B1B753A4'
}
$PackRuntimeNames = @('CoopPackRuntime', 'PackParts', 'PackPins', 'PackProxyImage', 'FrozenRoots')
# G5 (-M1Exit, M1 B12a): the message-registry type names and tag prefix of PLAN 5.6
$RegistryTypeNames = @('MessageRegistry', 'MessageSpec')
$RegistryTagPrefix = 'TC1.'
$registryCount = 0
$TransitionalNames = @('TypeIfPresent', 'TypeAnyState')
# Folders where the transitional helpers may appear before M1 exit: the parts that read CSF, and their definition.
$TransitionalFolders = @('parts/*', 'src/Platform/*')
# The part folders (build/lib/PartsPass.cs PartsOrder.Folders) and their module names. The first 30 follow
# Alpha2 parts.json (migration design table 1.2).
$ContainedParts = [ordered]@{
  '01-CorpseRotation' = 'CoopCorpseRotationFix'; '02-DeadCamera' = 'CoopDeadCameraFix'; '03-Diag' = 'CoopDiag'
  '04-DialogPresence' = 'CoopDialogPresenceFix'; '05-DownedAnchor' = 'CoopDownedAnchorFix'; '06-Flint' = 'CoopFlintFix'
  '07-Frame' = 'CoopFrameFix'; '08-Inventory' = 'CoopInventoryFix'; '09-Load' = 'CoopLoadFix'; '10-Lobby' = 'CoopLobby'
  '11-MobRegistration' = 'CoopMobRegistrationFix'; '12-Network' = 'CoopNetworkFixes'; '13-Perf' = 'CoopPerfFix'
  '14-Revive' = 'CoopReviveFix'; '15-RuneDrop' = 'CoopRuneDropFix'; '16-ShrineDeath' = 'CoopShrineDeathFix'
  '17-Shrine' = 'CoopShrineFix'; '18-SteamInvite' = 'CoopSteamInviteFix'; '19-SyncFixes' = 'CoopSyncFixes'; '20-Opt' = 'CoopOpt'
  '21-BossOutro' = 'CoopBossOutroFix'; '22-BossTarget' = 'CoopBossTargetFix'; '23-BranchVisibility' = 'CoopBranchVisibilityFix'
  '24-Combo' = 'CoopComboFix'; '25-DeathSound' = 'CoopDeathSoundFix'; '26-Nameplate' = 'CoopNameplateFix'; '27-Pad' = 'CoopPadFix'
  '28-PartyHud' = 'CoopPartyHud'; '29-ReviveCost' = 'CoopReviveCostFix'; '30-TransitionGate' = 'CoopTransitionGate'
  '31-CoopGuide' = 'CoopGuide'
}
# The defines and the excluded sources of build/build.ps1, from the one definition both use (build/lib/CompileOptions.ps1,
# dot-sourced from this script's own repository; M1 B1 review finding: no copy that can drift). The worker compiles
# without defines.
. (Join-Path (Split-Path $GateDir -Parent) 'lib\CompileOptions.ps1')
$Defines = $TcDefines
$SourceExcludes = $TcSourceExcludes

$fail = [Collections.Generic.List[string]]::new()
$info = [Collections.Generic.List[string]]::new()
$OIC = [StringComparison]::OrdinalIgnoreCase
function Has([string]$hay, [string]$needle) { $hay.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0 }
$po = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Preview,
  [Microsoft.CodeAnalysis.DocumentationMode]::None, [Microsoft.CodeAnalysis.SourceCodeKind]::Regular, [string[]]$Defines)
$poWorker = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Preview,
  [Microsoft.CodeAnalysis.DocumentationMode]::None, [Microsoft.CodeAnalysis.SourceCodeKind]::Regular, [string[]]@())
$SK = [Microsoft.CodeAnalysis.CSharp.SyntaxKind]
function Parse([string]$rel, $options) { [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText((Join-Path $RepoRoot $rel)), $options, $rel) }

# ---------- inputs from the sources: guarded names, product name ----------
try {
  $consts = @{}; $guardedInit = $null
  foreach ($node in (Parse $LegacyNamesRel $po).GetRoot().DescendantNodes()) {
    if ($node -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax] -or $null -eq $node.Initializer) { continue }
    $v = $node.Initializer.Value
    if ($v -is [Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax]) { $consts[$node.Identifier.ValueText] = [string]$v.Token.ValueText }
    if ($node.Identifier.ValueText -eq 'GuardedMods') { $guardedInit = $v }
  }
  if ($null -eq $guardedInit) { throw "$LegacyNamesRel has no GuardedMods initializer" }
  $exprs = if ($guardedInit -is [Microsoft.CodeAnalysis.CSharp.Syntax.InitializerExpressionSyntax]) { $guardedInit.Expressions }
    elseif ($guardedInit -is [Microsoft.CodeAnalysis.CSharp.Syntax.CollectionExpressionSyntax]) { $guardedInit.Elements | ForEach-Object { $_.Expression } }
    elseif ($null -ne $guardedInit.Initializer) { $guardedInit.Initializer.Expressions }
    else { throw "GuardedMods initializer of an unsupported form: $guardedInit" }
  $GuardedAll = [Collections.Generic.List[string]]::new()
  foreach ($e in $exprs) {
    if ($e -is [Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax]) { $GuardedAll.Add([string]$e.Token.ValueText) }
    elseif ($e -is [Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax] -and $consts.ContainsKey($e.Identifier.ValueText)) { $GuardedAll.Add($consts[$e.Identifier.ValueText]) }
    else { throw "GuardedMods element '$e' is neither a string literal nor a const of LegacyNames" }
  }
  if ($GuardedAll -notcontains $OldName) { throw "GuardedMods does not hold $OldName" }
  # The old mod has its own rule (R7); every other guarded name falls under R8.
  $Guarded = [string[]]@($GuardedAll | Where-Object { $_ -ne $OldName } | Sort-Object -Unique)
  foreach ($g in $Guarded) { if (-not ($ForbiddenRefs -contains $g)) { $ForbiddenRefs.Add($g) } }
  $ContainedNames = [Collections.Generic.HashSet[string]]::new([string[]]@($ContainedParts.Values), [StringComparer]::OrdinalIgnoreCase)
  $GuardedRe = [regex]::new('(' + (($Guarded | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')', 'IgnoreCase')
  $pm = [regex]::Match([IO.File]::ReadAllText((Join-Path $RepoRoot $ProductRel)), 'public const string Name = "([^"]+)";')
  if (-not $pm.Success) { throw "$ProductRel has no 'public const string Name = ...;'" }
  $ProductName = $pm.Groups[1].Value
} catch { Write-Host "G6 ERROR: $($_.Exception.Message)"; exit 2 }
$HexRe = [regex]::new('[0-9A-Fa-f]{64,}')
$PackRe = [regex]::new('(?<![A-Za-z0-9_])(' + ($PackRuntimeNames -join '|') + ')(?![A-Za-z0-9_])')
$TransRe = [regex]::new('(?<![A-Za-z0-9_])(' + ($TransitionalNames -join '|') + ')(?![A-Za-z0-9_])')
$WordRe = [regex]::new('[A-Za-z_][A-Za-z0-9_]*')
# Cheap pre-checks: a file, literal or identifier that matches none of these cannot violate a rule (the worker's
# Product.Name literal is checked separately).
$idWords = [string[]]@(@('GetILAsByteArray') + $Guarded + $PackRuntimeNames + $TransitionalNames)
$idNeedleRe = [regex]::new('(' + (($idWords | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')', 'IgnoreCase')
$textWords = [string[]]@(@($OldName) + @($ForbiddenPins.Values) + $idWords)
$textNeedleRe = [regex]::new('(' + (($textWords | ForEach-Object { [regex]::Escape($_) }) -join '|') + '|[0-9A-Fa-f]{64})', 'IgnoreCase')
$info.Add("guarded names (LegacyNames.GuardedMods without the old mod): $($Guarded -join ', ')")
$info.Add("contained guarded names (Alpha2 part names): $(($Guarded | Where-Object { $ContainedNames.Contains($_) }) -join ', ')")
$info.Add("Product.Name: $ProductName")

# ---------- allowlist ----------
$allow = @{}   # "file`tvalue" -> reason
$allowValues = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($l in [IO.File]::ReadAllLines($Allowlist)) {
  if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
  $c = $l.Split("`t")
  if ($c.Count -lt 3) { Write-Host "G6 ERROR: malformed allowlist line: $l"; exit 2 }
  $allow["$($c[0])`t$($c[1])"] = $c[2]; [void]$allowValues.Add($c[1])
}
$allowUsed = @{}

# ---------- TwinCells.dll type names (the worker's old-name literals must name one) ----------
$mainTypeNames = [Collections.Generic.HashSet[string]]::new([string[]][TwinCells.Gates.G6Meta]::TypeDefNames($Dll, [char]'+'), [StringComparer]::Ordinal)

# ---------- 1. AssemblyRefs, 2. modinfo.json ----------
function Check-AssemblyRefs([string]$path, [string]$prefix) {
  $refs = [ProxyRefs]::AssemblyRefs($path)
  foreach ($r in $refs) { foreach ($f in $ForbiddenRefs) { if ([string]::Equals($r, $f, $OIC)) { $script:fail.Add("${prefix}assembly-ref`t$r") } } }
  $script:info.Add("${prefix}assembly refs: $($refs.Count)")
}
Check-AssemblyRefs $Dll ''
$modinfo = Join-Path (Split-Path $Dll -Parent) 'modinfo.json'
if (-not (Test-Path -LiteralPath $modinfo)) { $fail.Add("modinfo`tmissing next to the DLL") }
else {
  $mt = [IO.File]::ReadAllText($modinfo)
  $mj = $mt | ConvertFrom-Json
  $deps = @($mj.dependencies)
  if ($null -eq $mj.dependencies -or $deps.Count -ne 0) { $fail.Add("modinfo`tdependencies not empty: $($deps -join ',')") }
  # "main" names the main type; until M2a that is DeadCellsMultiplayerMod.ModEntry inside TwinCells.dll (project plan
  # section 3: legacy namespaces stay). Every other field must not name an old mod.
  foreach ($prop in $mj.PSObject.Properties) {
    $v = ($prop.Value | ConvertTo-Json -Compress -Depth 5)
    if ($prop.Name -eq 'main') {
      if ($prop.Value -ne 'DeadCellsMultiplayerMod.ModEntry' -and $prop.Value -notlike 'TwinCells.*') { $fail.Add("modinfo`tunexpected main $v") }
      continue
    }
    foreach ($n in $ForbiddenRefs) { if (Has $v $n) { $fail.Add("modinfo`t$($prop.Name) mentions $n") } }
  }
  $info.Add("modinfo: name=$($mj.name) main=$($mj.main) (namespace) dependencies=$($deps.Count)")
}

# ---------- compiled source set ----------
$rels = [Collections.Generic.List[string]]::new()
foreach ($top in 'legacy', 'parts', 'src', 'src.SteamWorker') {
  $d = Join-Path $RepoRoot $top
  if (-not (Test-Path -LiteralPath $d)) { continue }
  foreach ($f in Get-ChildItem -LiteralPath $d -Recurse -File -Filter *.cs) {
    $rel = $f.FullName.Substring($RepoRoot.Length + 1).Replace('\', '/')
    $skip = $false; foreach ($x in $SourceExcludes) { if ($rel -like $x) { $skip = $true } }
    if (-not $skip) { $rels.Add($rel) }
  }
}
foreach ($f in Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'build\generated') -File -Filter *.cs) { $rels.Add("build/generated/$($f.Name)") }
$literalKinds = @($SK::StringLiteralToken, $SK::InterpolatedStringTextToken, $SK::CharacterLiteralToken,
  $SK::SingleLineRawStringLiteralToken, $SK::MultiLineRawStringLiteralToken, $SK::Utf8StringLiteralToken,
  $SK::Utf8SingleLineRawStringLiteralToken, $SK::Utf8MultiLineRawStringLiteralToken)

$n = [ordered]@{ hexViolations = 0; hexAllowedSites = 0; getIL = 0; packRuntime = 0; transitional = 0; transitionalParts = 0
  transitionalPlatform = 0; oldNameAllowlisted = 0; oldNameTypeName = 0; oldNameLiteralSites = 0; namespaces = 0; comments = 0
  guardedHome = 0; guardedAllowlisted = 0; guardedOwn = 0; guardedCross = 0; workerFiles = 0 }
$allowedHex = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$allowedGuardedValues = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$allowedGuardedIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

function Add-Fail([string]$kind, [string]$where, [string]$what) { $script:fail.Add("$kind`t$where`t$what") }
function Short([string]$s) { if ($s.Length -le 80) { $s } else { $s.Substring(0, 77) + '...' } }

# R8: one site whose value (literal or identifier) contains a guarded name.
function Test-GuardedSite([string]$rel, [int]$line, [string]$value, [string]$kind, [bool]$isLiteral) {
  $found = @($GuardedRe.Matches($value) | ForEach-Object { $_.Value })
  if ($found.Count -eq 0) { return }
  # (Not an if-expression: PowerShell would enumerate an empty set into $null.)
  $set = $script:allowedGuardedIds; if ($isLiteral) { $set = $script:allowedGuardedValues }
  if ($rel -eq $LegacyNamesRel) { $script:n.guardedHome++; [void]$set.Add($value); return }
  $k = "$rel`t$value"
  if ($allow.ContainsKey($k)) { $script:allowUsed[$k] = $true; $script:n.guardedAllowlisted++; [void]$set.Add($value); $script:info.Add("allowlisted guarded $kind`t$($rel):$line`t$value"); return }
  if ($rel -like 'parts/*/*') {
    $folder = $rel.Split('/')[1]
    if ($ContainedParts.Contains($folder) -and @($found | Where-Object { -not $ContainedNames.Contains($_) }).Count -eq 0) {
      $own = @($found | Where-Object { -not [string]::Equals($_, $ContainedParts[$folder], $OIC) }).Count -eq 0
      if ($own) { $script:n.guardedOwn++ } else { $script:n.guardedCross++; $script:info.Add("contained guarded $kind (cross-part)`t$($rel):$line`t$(Short $value)") }
      [void]$set.Add($value); return
    }
  }
  Add-Fail "guarded-$kind" "$($rel):$line" (Short $value)
}

# R6: one use of a transitional helper name.
function Test-TransitionalSite([string]$rel, [int]$line, [string]$name, [string]$suffix) {
  $script:n.transitional++
  if ($rel -like 'parts/*') { $script:n.transitionalParts++ } elseif ($rel -like 'src/Platform/*') { $script:n.transitionalPlatform++ }
  if ($M1Exit) { Add-Fail "transitional$suffix" "$($rel):$line" "$name (forbidden at M1 exit, D-M1-17)"; return }
  $okFolder = $false; foreach ($f in $TransitionalFolders) { if ($rel -like $f) { $okFolder = $true } }
  if (-not $okFolder) { Add-Fail "transitional-site$suffix" "$($rel):$line" "$name (only parts/ and src/Platform/ may use it before M1 exit)" }
}

# R3/R4/R5/R6/R7/R8/R9 on one string literal value.
function Test-Literal([string]$rel, [int]$line, [string]$val, [string]$suffix, [bool]$isWorker) {
  if (Has $val $OldName) {
    $script:n.oldNameLiteralSites++
    $k = "$rel`t$val"
    if ($allow.ContainsKey($k)) { $script:allowUsed[$k] = $true; $script:n.oldNameAllowlisted++; if (-not $suffix) { $script:info.Add("allowlisted literal`t$($rel):$line`t$val") } }
    elseif ($isWorker -and $mainTypeNames.Contains($val)) { $script:n.oldNameTypeName++; $script:info.Add("worker type-name literal`t$($rel):$line`t$val") }
    else { $script:fail.Add("literal$suffix`t$($rel):$line`t$val") }
  }
  foreach ($pk in $ForbiddenPins.Keys) { if (Has $val $ForbiddenPins[$pk]) { $script:fail.Add("pin-literal$suffix`t$($rel):$line`t$pk") } }
  foreach ($m in $HexRe.Matches($val)) {
    if ($rel -eq $EnvPinsRel) { $script:n.hexAllowedSites++; [void]$script:allowedHex.Add($m.Value) }
    else { $script:n.hexViolations++; Add-Fail "hex-literal$suffix" "$($rel):$line" "$($m.Length) hex digits $($m.Value.Substring(0, 16))... outside $EnvPinsRel" }
  }
  if ($val.Contains('GetILAsByteArray')) { $script:n.getIL++; Add-Fail "GetILAsByteArray-literal$suffix" "$($rel):$line" (Short $val) }
  foreach ($m in $PackRe.Matches($val)) { $script:n.packRuntime++; Add-Fail "pack-runtime-literal$suffix" "$($rel):$line" $m.Value }
  foreach ($m in $TransRe.Matches($val)) { Test-TransitionalSite $rel $line $m.Value "-literal$suffix" }
  Test-GuardedSite $rel $line $val "literal$suffix" $true
  if ($isWorker -and [string]::Equals($val, $ProductName, $OIC) -and $val -cne $ProductName) { Add-Fail "worker-product-name$suffix" "$($rel):$line" "'$val' differs from Product.Name '$ProductName' in case" }
}

# R4/R5/R6/R8 on one identifier.
function Test-Identifier([string]$rel, [int]$line, [string]$id, [string]$suffix) {
  if ($id -eq 'GetILAsByteArray') { $script:n.getIL++; $script:fail.Add("GetILAsByteArray$suffix`t$($rel):$line") }
  if ($PackRuntimeNames -ccontains $id) { $script:n.packRuntime++; Add-Fail "pack-runtime$suffix" "$($rel):$line" $id }
  if ($TransitionalNames -ccontains $id) { Test-TransitionalSite $rel $line $id $suffix }
  Test-GuardedSite $rel $line $id "identifier$suffix" $false
}

foreach ($rel in $rels) {
  $full = Join-Path $RepoRoot $rel
  $text = [IO.File]::ReadAllText($full)
  $isWorker = $rel -like 'src.SteamWorker/*'
  if ($isWorker) { $n.workerFiles++ }
  if (-not $isWorker -and -not $textNeedleRe.IsMatch($text)) { continue }
  $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($text, $(if ($isWorker) { $poWorker } else { $po }), $rel)
  $root = $tree.GetRoot()
  foreach ($tok in $root.DescendantTokens($null, $true)) {
    $kind = [Microsoft.CodeAnalysis.CSharp.CSharpExtensions]::Kind($tok)
    if ($literalKinds -contains $kind) {
      $v = [string]$tok.ValueText
      if ($textNeedleRe.IsMatch($v) -or ($isWorker -and [string]::Equals($v, $ProductName, $OIC))) {
        Test-Literal $rel ($tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1) $v '' $isWorker
      }
    } elseif ($kind -eq $SK::IdentifierToken) {
      $v = [string]$tok.ValueText
      if ($v -eq $OldName) { $n.namespaces++ }
      if ($idNeedleRe.IsMatch($v)) { Test-Identifier $rel ($tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1) $v '' }
    }
    if (-not $tok.HasLeadingTrivia -and -not $tok.HasTrailingTrivia) { continue }
    foreach ($tr in @($tok.LeadingTrivia) + @($tok.TrailingTrivia)) {
      $tk = [Microsoft.CodeAnalysis.CSharp.CSharpExtensions]::Kind($tr)
      $tt = $tr.ToFullString()
      if ($tk -eq $SK::DisabledTextTrivia) {
        # Code in an inactive #if region is not tokenised: check its quoted strings and words as text.
        $tline = $tr.GetLocation().GetLineSpan().StartLinePosition.Line + 1
        foreach ($m in [regex]::Matches($tt, '"(?:[^"\\\r\n]|\\.)*"')) { Test-Literal $rel $tline $m.Value.Substring(1, $m.Value.Length - 2) '(disabled #if)' $isWorker }
        $noStrings = [regex]::Replace($tt, '"(?:[^"\\\r\n]|\\.)*"', ' ')
        foreach ($m in $WordRe.Matches($noStrings)) { if ($m.Value -ne $OldName) { Test-Identifier $rel $tline $m.Value '(disabled #if)' } }
      } elseif ($tk -eq $SK::SingleLineCommentTrivia -or $tk -eq $SK::MultiLineCommentTrivia -or
                $tk -eq $SK::SingleLineDocumentationCommentTrivia -or $tk -eq $SK::MultiLineDocumentationCommentTrivia) {
        if (Has $tt $OldName) { $n.comments++ }
      }
    }
  }
}
$info.Add("sources scanned: $($rels.Count) (worker: $($n.workerFiles)); old-name literal sites: $($n.oldNameLiteralSites) (allowlisted $($n.oldNameAllowlisted), worker type names $($n.oldNameTypeName)); namespace identifiers: $($n.namespaces); comments mentioning it: $($n.comments)")
$info.Add("hex: $($n.hexAllowedSites) literal(s) in $EnvPinsRel; violations $($n.hexViolations)")
$info.Add("guarded sites: LegacyNames.cs $($n.guardedHome), allowlisted $($n.guardedAllowlisted), contained own-folder $($n.guardedOwn), contained cross-part $($n.guardedCross)")
$info.Add("transitional sites: $($n.transitional) (parts/ $($n.transitionalParts), src/Platform/ $($n.transitionalPlatform))$(if ($M1Exit) { '; -M1Exit: forbidden' })")

# ---------- DLLs ----------
$dllTransitional = 0
function Test-Dll([string]$path, [bool]$isWorker) {
  $p = if ($isWorker) { 'worker-' } else { '' }
  $label = Split-Path $path -Leaf
  if ($isWorker) { Check-AssemblyRefs $path 'worker-' }
  $asmName = [TwinCells.Gates.G6Meta]::AssemblyName($path)
  if ((Has $asmName $OldName) -or $GuardedRe.IsMatch($asmName)) { Add-Fail "${p}assembly-name" $label $asmName }
  if (-not $isWorker -and $asmName -cne $ProductName) { Add-Fail 'product-name' $label "assembly name '$asmName', Product.Name '$ProductName'" }
  # #US heap
  $us = [ProxyRefs]::UserStrings($path)
  $receiveOnly = @()
  if ($M1Exit -and !$isWorker) {
    $receiveOnly = @([ProxyRefs]::ExclusiveUserStrings($path, 'NetNode', 'AdmitTransportLine', [string[]]@('TC1.HB','TC1.LIFE','TC1.STALL')))
  }
  $usOld = 0; $productHits = [Collections.Generic.List[string]]::new()
  foreach ($s in $us) {
    if (Has $s $OldName) {
      $usOld++
      if ($allowValues.Contains($s)) { $script:info.Add("allowlisted ${p}#US`t$s") }
      elseif ($isWorker -and $mainTypeNames.Contains($s)) { $script:info.Add("worker #US type name`t$s") }
      else { $script:fail.Add("${p}dll-#US`t$s") }
    }
    foreach ($pk in $ForbiddenPins.Keys) { if (Has $s $ForbiddenPins[$pk]) { $script:fail.Add("${p}dll-#US-pin`t$pk`t$s") } }
    foreach ($m in $HexRe.Matches($s)) {
      if (-not $isWorker -and $allowedHex.Contains($m.Value)) { continue }
      $script:n.hexViolations++; Add-Fail "${p}dll-#US-hex" $label "$($m.Length) hex digits $($m.Value.Substring(0, 16))... not a literal of $EnvPinsRel"
    }
    if ($s.Contains('GetILAsByteArray')) { $script:n.getIL++; Add-Fail "${p}dll-#US-GetILAsByteArray" $label (Short $s) }
    foreach ($m in $PackRe.Matches($s)) { $script:n.packRuntime++; Add-Fail "${p}dll-#US-pack-runtime" $label $m.Value }
    foreach ($m in $TransRe.Matches($s)) { $script:dllTransitional++; if ($M1Exit) { Add-Fail "${p}dll-#US-transitional" $label $m.Value } }
    if ($GuardedRe.IsMatch($s) -and -not $allowedGuardedValues.Contains($s)) { Add-Fail "${p}dll-#US-guarded" $label (Short $s) }
    if ($isWorker -and [string]::Equals($s, $ProductName, $OIC)) { $productHits.Add($s) }
    if ($M1Exit -and $s.StartsWith($RegistryTagPrefix, [StringComparison]::Ordinal) -and $receiveOnly -cnotcontains $s) { $script:registryCount++; Add-Fail "${p}g5-registry" $label "#US '$(Short $s)' starts with the registry tag prefix $RegistryTagPrefix (G5: the registry is still empty at M1 exit)" }
  }
  $script:info.Add("${p}#US strings: $($us.Count); containing the old name: $usOld")
  if ($isWorker) {
    if ($productHits.Count -eq 0) { Add-Fail 'worker-product-name' $label "no #US string equals Product.Name '$ProductName' (the simple name the worker looks up)" }
    foreach ($h in $productHits) { if ($h -cne $ProductName) { Add-Fail 'worker-product-name' $label "#US '$h' differs from Product.Name '$ProductName' in case" } }
  }
  # Metadata names
  foreach ($row in [TwinCells.Gates.G6Meta]::Names($path)) {
    $kind, $name = $row.Split("`t", 2)
    if ($kind -eq 'memberref' -and $name -eq 'GetILAsByteArray') { $script:n.getIL++; $script:fail.Add("${p}dll-memberref`tGetILAsByteArray") }
    $segments = if ($kind -eq 'namespace') { $name.Split('.') } else { @($name) }
    foreach ($seg in $segments) { if ($PackRuntimeNames -ccontains $seg) { $script:n.packRuntime++; Add-Fail "${p}dll-pack-runtime" $label "$kind $name" } }
    if (($kind -eq 'method' -or $kind -eq 'memberref') -and $TransitionalNames -ccontains $name) { $script:dllTransitional++; if ($M1Exit) { Add-Fail "${p}dll-transitional" $label "$kind $name" } }
    if ($kind -eq 'typedef' -or $kind -eq 'namespace') {
      foreach ($seg in $segments) { if ($GuardedRe.IsMatch($seg) -and -not $allowedGuardedIds.Contains($seg)) { Add-Fail "${p}dll-guarded-name" $label "$kind $name" } }
    }
    # M1 B12a fixes, round 1: a generic type's metadata name carries its arity (MessageSpec`1); compared without it, in any casing
    if ($M1Exit -and $kind -eq 'typedef' -and $RegistryTypeNames -contains ($name -replace '`\d+$', '')) { $script:registryCount++; Add-Fail "${p}g5-registry" $label "typedef $name (G5: the registry is still empty at M1 exit)" }
  }
  # Attribute blobs
  $blobHits = [ProxyRefs]::AttributeBlobsContaining($path, $OldName)
  foreach ($b in $blobHits) { $script:fail.Add("${p}dll-attribute`t$b") }
  $script:info.Add("${p}member refs: $(@([ProxyRefs]::MemberRefNames($path)).Count); attribute blobs naming the old name: $(@($blobHits).Count)")
  foreach ($t in [TwinCells.Gates.G6Meta]::AttributeBlobTexts($path)) {
    foreach ($pk in $ForbiddenPins.Keys) { if (Has $t $ForbiddenPins[$pk]) { Add-Fail "${p}dll-attribute-pin" $label $pk } }
    foreach ($m in $HexRe.Matches($t)) {
      if (-not $isWorker -and $allowedHex.Contains($m.Value)) { continue }
      $script:n.hexViolations++; Add-Fail "${p}dll-attribute-hex" $label "$($m.Length) hex digits $($m.Value.Substring(0, 16))..."
    }
    foreach ($m in $PackRe.Matches($t)) { $script:n.packRuntime++; Add-Fail "${p}dll-attribute-pack-runtime" $label $m.Value }
  }
}
Test-Dll $Dll $false
$dlls = 1
if ($WorkerDll) { $dlls = 2; Test-Dll $WorkerDll $true }
elseif ($M1Exit) { Add-Fail 'worker-missing' (Split-Path $Dll -Parent) "-M1Exit checks both DLLs; TwinCells.SteamWorker.dll does not exist (it arrives with batch B4)" }
$info.Add("DLLs: $dlls ($Dll$(if ($WorkerDll) { "; $WorkerDll" })); transitional names in the DLLs: $dllTransitional")

$unused = @($allow.Keys | Where-Object { -not $allowUsed.ContainsKey($_) })
foreach ($u in $unused) { $info.Add("unused allowlist entry`t$u") }

$lines = [Collections.Generic.List[string]]::new()
$lines.Add("G6 dll=$Dll$(if ($M1Exit) { ' -M1Exit' })")
$lines.Add("dll sha256: $((Get-FileHash -LiteralPath $Dll -Algorithm SHA256).Hash)")
if ($WorkerDll) { $lines.Add("worker sha256: $((Get-FileHash -LiteralPath $WorkerDll -Algorithm SHA256).Hash)") }
$lines.Add("repo: $RepoRoot")
$lines.Add(''); $lines.Add("## info ($($info.Count))"); foreach ($l in $info) { $lines.Add($l) }
$lines.Add(''); $lines.Add("## violations ($($fail.Count))"); foreach ($l in $fail) { $lines.Add($l) }
$lines.Add('')
$verdict = if ($fail.Count -eq 0) { 'PASS' } else { 'FAIL' }
# M1 B1 review round 3 (finding "some FAIL verdict lines carry no counter for the failing rule"): a FAIL line ends with the
# count of every violation kind (forbidden-pin, assembly-ref, modinfo, worker-missing, ...); the PASS grammar is unchanged
$kindCounts = if ($fail.Count -gt 0) { ' ' + (@($fail | ForEach-Object { $_.Split("`t")[0] } | Group-Object | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join ' ') } else { '' }
# G5 (migration design revision 3 item 27): its own line in exit mode, before G6's verdict (its violations count in G6's)
if ($M1Exit) { $lines.Add("G5: $(if ($registryCount -eq 0) { 'PASS' } else { 'FAIL' }) registry=$registryCount") }
$lines.Add("G6: $verdict rules=9 dlls=$dlls hex=$($n.hexViolations) getIL=$($n.getIL) packRuntime=$($n.packRuntime) transitional=$($n.transitional) oldName=$($n.oldNameAllowlisted + $n.oldNameTypeName) guarded=$($n.guardedOwn + $n.guardedCross)$(if ($M1Exit) { ' m1Exit' })$(if ($fail.Count -gt 0) { " violations=$($fail.Count)$kindCounts" })")
if ($ReportDir) { New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null; [IO.File]::WriteAllLines((Join-Path $ReportDir 'G6.txt'), [string[]]$lines) }
foreach ($l in $lines) { Write-Host $l }
if ($fail.Count -eq 0) { exit 0 } else { exit 1 }
