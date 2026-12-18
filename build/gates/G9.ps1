[CmdletBinding()]
param(
  # The build output folder (build.ps1 -OutDir): mod/TwinCells/TwinCells.dll is the subject of the ProtocolReplay suite
  # (and, from batch B5, of the bound suites); its type-origin.tsv tells which parts are built (re-pointing check).
  [Parameter(Mandatory)][string]$Build,
  # Report folder: G9.txt, <suite>.stdout.txt / .stderr.txt / .tests.txt, the staged suite copies (stage/<suite>/) and
  # the in-process suite folders (inproc/<suite>/). It must lie outside the repository and must be absent or empty.
  [Parameter(Mandatory)][string]$ReportDir,
  # The suite map, schema 2. Default: tests/offline/parts/suites.json. Its "in":"suite" files are read relative to its
  # folder, and every file under that folder must be listed (a copy of the folder can be handed in, see
  # build/gates/Test-GateNegatives.ps1).
  [string]$Suites,
  # DCCM 35.13.5 host DLLs and the runtime GameProxy.dll (default: build/local.json RefDir).
  [string]$RefDir,
  # SRC: the source folder of the Alpha2 pack build CoopPack 3D0A5880 (default: build/local.json ParityPackBuild +
  # \source). The "in":"src" files (the Rules files of parts not ported yet) are read from it, each pinned by SHA-256.
  [string]$SrcRoot,
  # The DeadCellsMultiplayerMod 0.5.1 release DLL (default: build/local.json ReleaseDll), pinned in suites.json inputs.
  [string]$ReleaseDll,
  # Run only these suite ids (the file checks still cover every suite); the verdict is then PARTIAL, never PASS.
  [string[]]$Only,
  [ValidateRange(1, 16)][int]$ThrottleLimit = 4,
  [ValidateRange(10, 3600)][int]$TimeoutSec = 900
)
# Gate G9 (migration design section 3, G9 row; batch B2 creates it; section 10 items 9, 12 and 13): the offline part suites of
# tests/offline/parts/suites.json schema 2.
#   kind rules     the 23 Rules + Checks pairs of Alpha2 (its 24 minus LobbyVersion, D-M1-13). Each suite's files are
#                  staged into stage/<id>/ at their "to" paths: the Checks file and driver script moved from the Alpha2
#                  suite snapshots into tests/offline/parts/<NN-Module>/, and the Rules file read from SRC (pinned by
#                  SHA-256) until the part's batch ports it and re-points the row to parts/<NN-Module>/. The driver runs
#                  in a child pwsh (as Alpha2's G9 ran it); its exit code and its non-empty stdout lines must equal the
#                  pinned ones exactly, and the row's expect.checks (the checks= of its verdict) must be a number that its
#                  pinned lines print (B2 review round 1). A rules row whose part is built (the build's type-origin.tsv
#                  has a type of origin parts/<NN-Module>) or has its parts/<NN-Module> folder, while one of its files is
#                  still "in":"src", fails: the part's batch re-points it (migration design 4.1; B2 review round 1).
#                  Part 31 CoopGuide adds a rules suite with repository-owned fixtures and sources.
#   kind platform  the platform suite of batch B2a (tests/offline/platform/*.cs on src/Platform, src/Diagnostics and
#                  build/lib/PartsPass.cs, through tests/offline/TestKit.cs).
#   kind replay    legacy/ProtocolReplay.Tests/LaunchProtocolReplayTests.cs (pinned) with the xUnit shim of
#                  tests/offline/parts/replay/, against the built TwinCells.dll.
#   kind worker    (M1 B4b; tests-matrix 1.2 row 18) part 18's Steam worker suites, derived from the steam-invites drivers
#                  Test-Offline.ps1 and Test-HostInvites.ps1: staged like a rules suite and run in a child pwsh with the
#                  same exit-code and stdout-line comparison, against the build's mod folder (TwinCells.dll and
#                  TwinCells.SteamWorker.dll, run.args placeholder {modDir}) and the DCCM host DLLs ({refDir}); the
#                  driver builds the fake Steamworks.NET fixture and its runner in its staged folder and runs it with the
#                  machine's dotnet host (the original's dotnet exec; steam_api64 is never loaded). Only part 18 has worker
#                  suites, and a build without TwinCells.SteamWorker.dll fails them.
#                  M1 B6 fixes round 1 (finding "G9 bound verdict compares only pass/fail counts"): a bound mode that
#                  pins failures (expect.fail > 0) also pins the names of the failing checks (expect.failed, exactly
#                  expect.fail names, never control-expectation), and the run compares the names of its FAIL lines with
#                  them, so a mode whose own Alpha2 control expectation fails cannot pass because a repair oracle turned
#                  to PASS at the same time (the counts alone matched: a dropped inner-switch guard of part 12).
#                  M1 B6 fixes round 1 (finding "part 9's DCCM file-pin checks have offline tests only for the matching
#                  path"): bound.Load, new in M1 (tests-matrix 1.2 row 9 has the rules suite only), runs the real row 9
#                  under the FileMatches test seam in four modes (tests/offline/parts/09-Load/LoadBound.cs).
#   In-process suites are compiled here under their exact assembly names (TwinCells.Tests.Platform,
#   TwinCells.ProtocolReplay.Tests, and TwinCells.Tests.Parts for the bound suites from B5), never with a GUID suffix;
#   build/gates/Compile-InMemory.ps1 is not used. The replay suite also requires TwinCells.dll to grant InternalsVisibleTo
#   to its name. B2 review round 1: each in-process suite then runs in a child pwsh of its own (build/gates/G9InProc.ps1),
#   loaded into one collectible AssemblyLoadContext (build/gates/G9Loader.cs); after the run the context is unloaded and
#   must be gone within $UnloadRounds forced collections, else the suite fails, unless $UnloadExempt names it (reviewed;
#   its context ends with its process). The verdict line says unloaded=yes or unloaded=no(reviewed). M1 B5a: a bound suite
#   runs one child per mode; a mode that patches with HarmonyX runs in the child's default context instead (suites.json
#   "context":"default", with its reviewed $DefaultContext row; no unload check), and the verdict adds default=<n>(reviewed).
#   deleted rows   Alpha2 suites removed with the pins, each with the gate that replaces it (printed, never run).
#   later rows     Alpha2 suites that a named later batch (or harness step) moves (printed, never run).
# Fail closed: every listed file must exist and match its SHA-256 pin (a missing or changed file fails its suite; a file
# entry without a 64-hex pin is unpinned and fails it too); an exact copy must also equal its Alpha2 pin; every file under
# the suite folder must be listed (else "unlisted file", a global failure); every file of a pinned test folder ("dirs")
# must be listed; suites.json must hold exactly the suite, deleted and later rows of the $Required list below (a missing
# or an extra row fails); the Alpha2 files it accounts for (deleted, later, moved and tooling rows) must equal
# build/gates/g9-alpha2-accounted.txt, whose data rows are pinned below (B2 review round 1). With -Only the file checks
# still cover every suite, and a suite outside the run set whose files fail them still fails G9.
# Audit pair (item 9; B2 review round 1 widened it): G9 refuses a path parameter, a suites.json file path, a rules
# suite's run.script and every run.args value (after {stage} and {releaseDll} are filled in), and every resolved
# reference and load path that names the audit pair (Fixture-Audit-Host / -Client), and it fails a suite whose listed
# files (suite, src and repo) or subject files name it in their text; it never reads an audit copy.
# The child processes and the in-process suites run without COOP_*, DCCM_*, MONOMOD_*, HARMONY_* and TC_* variables
# (hermetic environment, tests-matrix 1.3), with one variable G9 sets itself (M1 B6 fixes round 1, finding "G9
# bound.MobRegistration writes DCCM's config folder <RefDir>/../../config"): DCCM's FolderInfo (ModCore.Common.dll) roots
# every data folder it creates (config, logs, cache, data, mods, plugins, core/native, and save one level up) two folders
# above the ModCore.Common.dll it is loaded from (RefDir's), unless DCCM_OverridePath_CORE_ROOT names the root; each child
# gets DCCM_OverridePath_CORE_ROOT=<its own folder in -ReportDir>\dccm\coremod. G9 also lists those default folders next to
# RefDir before and after the run and fails when the run created or changed anything there ("G9 FAIL the run changed
# DCCM's data folders outside -ReportDir").
# Output: "G9 dccm data folders: unchanged ..." (M1 B6 fixes round 1; else a "G9 FAIL the run changed DCCM's data folders
#   ..." line), one line per suite "G9 <id>: PASS|FAIL ...", one line per deleted and later row, and the verdict
#   G9: PASS|PARTIAL|FAIL suites=<n> ran=<n> failed=<n> deleted=<n> later=<n> notRun=<n> accounted=<n> wall=<s>s
# Exit code 0 = PASS or PARTIAL (-Only), 1 = FAIL, 2 = error. Writes into -ReportDir. Known, recorded and not checked
# (B2 review round 1, evasions, D-M1-30): a "to" staging path or a run.script of suites.json is not checked for '..' or
# for being a staged pinned file, and which files are "copy":"exact" is decided by suites.json alone.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..'))
$AuditRx = '-Audit-(Host|Client)'
$HermeticRx = '^(COOP_|DCCM_|MONOMOD_|HARMONY_|TC_)'
# The exact assembly name of each in-process kind (item 12). The IVT names of TwinCells.dll: TwinCells.ProtocolReplay.Tests
# today, TwinCells.Tests.Parts from B3.
$ExactNames = [ordered]@{ platform = 'TwinCells.Tests.Platform'; replay = 'TwinCells.ProtocolReplay.Tests'; bound = 'TwinCells.Tests.Parts' }
# The kinds this G9 runs. B4 adds 'worker' (TwinCells.SteamWorker.dll) and B5 'bound' (TwinCells.dll through
# ModuleHost.InstallForTest, assembly TwinCells.Tests.Parts) together with their runners; until then such a row fails.
# M1 B4b: 'worker' is in; it runs as a child-script suite, like 'rules' ($ChildKinds).
# M1 B5a (handovers G2-P-5, G4-P-5): 'bound' is in: an in-process suite compiled as TwinCells.Tests.Parts against the build's
# TwinCells.dll (InternalsVisibleTo required) and the DCCM host files, run once per mode (each mode in a child process of its
# own, with its own unload check, G2-B5-1), its parts built (type-origin.tsv).
$Kinds = @('rules', 'platform', 'replay', 'worker', 'bound')
$ChildKinds = @('rules', 'worker')
# The rows suites.json must hold, kept here so that suites.json cannot drop (or add) a suite, a deleted row or a later
# row on its own: a missing or an extra id fails G9. The batch that moves a later row in as a bound or worker suite edits
# this list in the same commit (reviewed). B2: the 23 rules pairs (Alpha2's 24 minus LobbyVersion), the platform suite
# of B2a, ProtocolReplay; 8 deleted rows; 18 later rows. M1 B4b: the later row SteamInvite.worker moved in as the two
# worker suites worker.SteamInviteOffline and worker.SteamInviteHost (17 later rows). M1 B5a: the later rows
# CorpseRotation.managed, DeadCamera.managed and Revive.boundary moved in as the bound suites bound.CorpseRotation,
# bound.DeadCamera and bound.ReviveBoundary, plus the new bound.LastStep (14 later rows). M1 B6a: the later rows Flint.managed and
# Inventory.managed moved in as the bound suites bound.Flint and bound.Inventory (12 later rows). M1 B6b: the later rows
# MobRegistration.managed, Network.offline and RuneDrop.managed moved in as the bound suites bound.MobRegistration,
# bound.Network and bound.RuneDrop (9 later rows). M1 B6 fixes round 1: + the bound suite bound.Load (part 9's DCCM file
# checks under the FileMatches seam; no Alpha2 file: it accounts for nothing). M1 B7a: the later rows BossOutro.bind and
# BossTarget.glue moved in as the bound suites bound.BossOutro and bound.BossTarget (7 later rows; their Alpha2 drivers are
# tooling rows now, so the accounted file list is unchanged). M1 B8b: the later rows PartyHud.install and Lobby.handshake moved in
# as the bound suites bound.PartyHud and bound.LobbyHandshake (5 later rows; their Alpha2 drivers are tooling rows now, so the
# accounted file list is unchanged). M1 B9a: the new bound suites bound.ShrineDeath (with Alpha2's GuardChecks, moved out of the later
# row ShrineDeath.managed; its driver Test-Guards.ps1 is a tooling row now) and bound.Shrine; the later rows ShrineDeath.managed and
# Shrine.managed stay (their managed checks need CoopSyncFixes, owner B10), so 5 later rows and the accounted file list unchanged.
# M1 B9 fixes round 1: + the bound suite bound.DeathSound (part 25's X1 companion read of part 16, its inner kill switch and its
# 0Harmony file check under the FileMatches seam; no Alpha2 file: it accounts for nothing, as bound.Load).
# M1 B10a-cont: the later row SyncFixes.suites moved in as the bound suite bound.SyncFixes (part 19's PaletteChecks x2,
# CineGateChecks with its 51 source mutants and ElevatorRideChecks without the pin section; its five Alpha2 drivers are tooling
# rows now and its three checks files derived copies, so the accounted file list is unchanged): 45 suites, 4 later rows.
# M1 B11-pre: the later row Diag.optguard moved in as the bound suite bound.OptGuard (part 20's own guards on TwinCells.dll; its Alpha2
# driver CoopDiag/Test-OptGuardDisjoint.ps1 and Test-PackSuite.ps1#suite8 are tooling rows now, so the accounted file list is unchanged; with B10's bound.SyncFixes: 46 suites, 3 later rows; M1 B11a)
# M1 B11b (gap G10-B11-4): the later rows ShrineDeath.managed and Shrine.managed name owner B12, not B10: B10b re-deferred their port
# (engineering review B10b-9; the work is gap G10-B12-1 of offline verification); the "owner B10" above is history. ReviveCost.names: H2.
# M1 B12a: both rows name owner M3 (gap G10-B12-1 re-deferred: M3's ApplyHostDeath calls part 16's death path, so the managed checks of
# parts 16 and 17 are M3's work); a later row's owner may be a batch B3-B12, a harness step H1-H3 or a later milestone M2a-M7.
$Required = [ordered]@{
  suites  = @('rules.Diag', 'rules.DialogPresence', 'rules.DownedAnchor', 'rules.Frame', 'rules.Load', 'rules.LobbyCap',
              'rules.LobbyColor', 'rules.LobbyUi', 'rules.LobbyRefresh', 'rules.OptClient', 'rules.OptHost', 'rules.OptMinimap',
              'rules.BossOutro', 'rules.BossTarget', 'rules.BranchVisibility', 'rules.Combo', 'rules.DeathSound', 'rules.Nameplate',
              'rules.PadAbi', 'rules.PadRules', 'rules.PartyHud', 'rules.ReviveCost', 'rules.TransitionGate', 'rules.CoopGuide', 'platform', 'replay',
              'worker.SteamInviteOffline', 'worker.SteamInviteHost',
              'bound.CorpseRotation', 'bound.DeadCamera', 'bound.ReviveBoundary', 'bound.LastStep', 'bound.Flint', 'bound.Inventory',
              'bound.MobRegistration', 'bound.Network', 'bound.RuneDrop', 'bound.Load', 'bound.BossOutro', 'bound.BossTarget', 'bound.PartyHud',
              'bound.LobbyHandshake', 'bound.ShrineDeath', 'bound.Shrine', 'bound.DeathSound', 'bound.SyncFixes',
              'bound.OptGuard')
  deleted = @('Diag.pins', 'Lobby.version', 'Opt.t3proxy', 'BossOutro.proxy', 'BossTarget.pins', 'BranchVisibility.pins',
              'TransitionGate.pins', 'Revive.portability')
  later   = @('ShrineDeath.managed', 'Shrine.managed',
              'ReviveCost.names')
}
# B2 review round 1: the reviewed list of the Alpha2 files suites.json accounts for, and the SHA-256 of its data rows
# (non-comment lines joined by LF, plus a final LF, so a CRLF checkout keeps the pin). M1 B4b: + the three checks files of
# part 18's worker suites (125 files).
$AccountedList = Join-Path $GateDir 'g9-alpha2-accounted.txt'
$AccountedSha256 = '3F14390ADF1E54CC8F63337E51FE316648C24C7AC4B3D898622FCF00D4FC46DB'
# B2 review round 1: the unload check of the in-process suites (G9InProc.ps1) and its reviewed exceptions. The replay
# suite's context stays alive after LaunchProtocolReplayTests.CommitLine_RoundTripsDescriptor (the verifier's probe; the
# test serialises through Newtonsoft.Json in RunLaunchWireCodec; the root is UNKNOWN, INFERRED to be a default-context
# cache that path fills). It runs in its own process, so the context ends with it.
$UnloadRounds = 20
$UnloadExempt = @{ replay = 'kept alive after CommitLine_RoundTripsDescriptor (Newtonsoft.Json path; root UNKNOWN); own process'
                   'bound.ReviveBoundary.boundary' = 'kept alive by BoundaryChecks.Run''s JsonConvert.SerializeObject(new { ... }) (Alpha2 07A7FA59, kept); own process'
                   'bound.SyncFixes.elevator' = 'kept alive by ElevatorRideChecks'' JsonConvert.SerializeObject/DeserializeObject of CoopSyncFixes.ElevatorMessage and its Alpha1Message (Alpha2 C8469F76, kept; without that section it unloads after 2 collections, M1 B10a-cont); own process' }
# M1 B5a (gap G2-B5-1), the measured causes (offline verification and Probe-Collectible.ps1):
#   - bound.ReviveBoundary mode boundary stays alive (its modes install, off and alias unload after 1-2 collections). A
#     Newtonsoft.Json serialization of an object whose type lives in the collectible context keeps that context alive: in
#     a G9LoadContext with RefDir's files, SerializeObject(new { result, n }) -> still alive after 20 collections, while
#     SerializeObject(42), JObject.Parse and no Newtonsoft call -> unloaded after 1 (VERIFIED); BoundaryChecks.Run returns
#     its verdict that way. Which default-context cache holds the type is UNKNOWN. The replay row is INFERRED the same.
#   - HarmonyX cannot patch from a collectible context: MonoMod.Core's JIT hook setup (PlatformTriple.CreateCurrent ->
#     Core21Runtime.InstallManagedJitHook -> ILGeneratorShim.GetProxy -> ILGeneratorBuilder.GenerateProxy) resolves a
#     MonoMod.Utils type by name from a non-collectible assembly, and the runtime refuses: NotSupportedException "Resolving
#     to a collectible assembly is not supported" (FileLoadException 0x80131515) at the first Harmony patch (VERIFIED, stack
#     of CorpseRotationChecks.Leaves). The bound-suite modes that patch therefore run in the default context of their own
#     child process (G9Loader.cs RunDefault): a mode with "context":"default" in suites.json needs its row here, and a row
#     whose mode runs collectible fails G9. Such a mode has no unload check; it ends with its process. Every other bound
#     mode runs collectible and must unload.
# M1 B10a-cont: bound.SyncFixes mode elevator stays alive for the same Newtonsoft.Json cause: ElevatorRideChecks' csf group
# serializes CoopSyncFixes.ElevatorMessage (TwinCells.dll, loaded into the collectible context) and the suite's own Alpha1Message;
# a copy of the suite without that JSON section unloads after 2 forced collections (offline verification
# -Variant json, VERIFIED), so the mode has its reviewed $UnloadExempt row. Its other four modes unload after 1-2 collections
# (palette and palette-pair run CoopSyncFixes' type initializer; cine-gate-mutants loads 52 compiled sets, each into a
# collectible context of its own that resolves through the suite's context).
$DefaultContext = @{}
foreach ($dm in @('bound.CorpseRotation.baseline', 'bound.CorpseRotation.fixed', 'bound.CorpseRotation.disabled', 'bound.DeadCamera.baseline',
                  'bound.DeadCamera.fixed', 'bound.DeadCamera.disabled', 'bound.LastStep.corpse', 'bound.LastStep.camera', 'bound.LastStep.stall-probe',
                  'bound.LastStep.stall-noprobe')) { $DefaultContext[$dm] = 'HarmonyX patches the fixtures; MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)' }
# M1 B6a: the bound.Flint and bound.Inventory modes that install their module (a HarmonyX prefix on KingWeaponSupport, three
# transpilers on NetNode); their baseline modes switch the module off, patch nothing and run collectible
foreach ($dm in @('bound.Flint.fixed', 'bound.Flint.disabled', 'bound.Inventory.fixed', 'bound.Inventory.disabled', 'bound.Inventory.reset')) { $DefaultContext[$dm] = 'HarmonyX patches the part''s targets; MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)' }
# M1 B6b: the bound.MobRegistration and bound.RuneDrop modes all patch (their Alpha2 Checks install native leaves with their own
# Harmony owner, baseline included); bound.Network's fixed and disabled modes install the part's prefix, its baseline patches
# nothing and runs collectible
foreach ($dm in @('bound.MobRegistration.baseline', 'bound.MobRegistration.fixed', 'bound.MobRegistration.disabled', 'bound.RuneDrop.baseline', 'bound.RuneDrop.fixed',
                  'bound.RuneDrop.disabled')) { $DefaultContext[$dm] = 'HarmonyX patches the fixture''s native leaves (and, but in baseline, the part''s target); MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)' }
foreach ($dm in @('bound.Network.fixed', 'bound.Network.disabled')) { $DefaultContext[$dm] = 'HarmonyX patches the part''s target; MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)' }
# M1 B6 fixes round 1: bound.Load's mode match installs part 9's prefix on DCCM's HookEntry; its modes hls, harmony (a DCCM
# file check fails before anything is patched) and disabled (the inner switch: nothing checked or patched) run collectible
$DefaultContext['bound.Load.match'] = 'HarmonyX patches the part''s DCCM target (HashlinkHookManager.HookEntry); MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)'
# M1 B7a: bound.BossOutro's modes both patch (bind: Test-Bind's three patches under a private owner; module: the module's three
# patches, undone by its own catch); bound.BossTarget's main and rollback install the part's patches (rollback also places the
# foreign prefix), its killswitch patches nothing and runs collectible
foreach ($dm in @('bound.BossOutro.bind', 'bound.BossOutro.module', 'bound.BossTarget.main', 'bound.BossTarget.rollback')) { $DefaultContext[$dm] = 'HarmonyX patches the part''s targets; MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)' }
# M1 B8b: bound.PartyHud's install mode installs the part's five patches through ModuleHost (its disabled mode patches nothing and
# runs collectible); bound.LobbyHandshake's chain installs part 10 and the CoopSyncFixes copies on TwinCells.dll's handshake
$DefaultContext['bound.PartyHud.install'] = 'HarmonyX patches the part''s targets; MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)'
$DefaultContext['bound.LobbyHandshake.chain'] = 'HarmonyX patches part 10''s targets and the CoopSyncFixes copies on the handshake methods; MonoMod.Core refuses a collectible MonoMod.Utils (0x80131515)'
# M1 B6b (gap G5-B6-3): such a mode no longer runs in the child's default context but in a non-collectible G9LoadContext of
# its own with the suite's files (G9Loader.cs RunDefault: the default context binds what pwsh loaded first, Newtonsoft.Json),
# and fails when a reference that names a suite file binds anywhere else; suites.json keeps the word "default" for it
$Defines = @('TRACE', 'DEBUG', 'NET', 'NET10_0', 'NETCOREAPP')
$wall = [Diagnostics.Stopwatch]::StartNew()
$out = [Collections.Generic.List[string]]::new()
function Say([string]$l) { $script:out.Add($l); Write-Host $l }
function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }
function Refuse-Audit([string]$what, [string]$p) { if ($p -and $p -match $AuditRx) { throw "audit pair path refused ($what): $p" } }
# M1 B6 fixes round 1: ordinal sort (the failing-check names), the pinned failure names of a bound mode, and the check name
# of a result line ("FAIL <name>: <why>" or "FAIL <name>", BoundKit.cs Check)
function Get-Sorted([string[]]$a) { $c = [string[]]@($a); [Array]::Sort($c, [StringComparer]::Ordinal); , $c }
function Get-PinnedFailed($m) { @($m.expect.failed | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_ }) }
# Recorded limit (M1 B12a, gap G10-B12-5 of offline verification): the name ends at the first ": ", so a check whose own
# name holds ": " (most CineGate and ElevatorRide checks of bound.SyncFixes, e.g. "handshake: ...", "token: ...") gives only
# its prefix, and several such checks give the same name; expect.failed refuses repeated names (below), so such a check can
# not be pinned as an expected failure by name. No bound.SyncFixes mode pins a failure (every FAIL fails its mode), so nothing
# is accepted wrongly; a later mode that must pin one first gives those checks names without ": " (a separator G9 can split on).
function Get-CheckName([string]$line) { $r = $line.Substring(5); $i = $r.IndexOf(': ', [StringComparison]::Ordinal); if ($i -ge 0) { $r.Substring(0, $i) } else { $r } }
# M1 B6 fixes round 1: the DCCM data folders FolderInfo creates by default next to RefDir (root = two folders above RefDir's
# ModCore.Common.dll), listed as "D" (a folder) / "F <length> <mtime>" (a file) / "-" (absent); the save folder (FolderInfo
# SaveRoot, one folder above the root) only by its existence and its own time ("D <mtime>"): G9 never lists a save folder
function Get-DccmDataState([string]$root) {
  $st = [ordered]@{}
  foreach ($d in @('config', 'logs', 'cache', 'data', 'mods', 'plugins', 'core\native' | ForEach-Object { Join-Path $root $_ })) {
    if (-not (Test-Path -LiteralPath $d -PathType Container)) { $st[$d] = '-'; continue }
    $st[$d] = 'D'
    foreach ($x in Get-ChildItem -LiteralPath $d -Recurse -Force) { $st[$x.FullName] = if ($x.PSIsContainer) { 'D' } else { "F $($x.Length) $($x.LastWriteTimeUtc.Ticks)" } }
  }
  $save = Join-Path (Split-Path $root -Parent) 'save'
  $st[$save] = if (Test-Path -LiteralPath $save -PathType Container) { "D $((Get-Item -LiteralPath $save -Force).LastWriteTimeUtc.Ticks)" } else { '-' }
  $st
}

try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  foreach ($pp in @(@('-Build', $Build), @('-ReportDir', $ReportDir), @('-Suites', $Suites), @('-RefDir', $RefDir), @('-SrcRoot', $SrcRoot), @('-ReleaseDll', $ReleaseDll))) { Refuse-Audit $pp[0] $pp[1] }
  $local = @{}
  $lj = Join-Path $RepoRoot 'build\local.json'
  if (Test-Path -LiteralPath $lj) { (Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $local[$_.Name] = [string]$_.Value } }
  if (-not $RefDir) { $RefDir = $local['RefDir'] }
  if (-not $ReleaseDll) { $ReleaseDll = $local['ReleaseDll'] }
  if (-not $SrcRoot -and $local['ParityPackBuild']) { $SrcRoot = Join-Path $local['ParityPackBuild'] 'source' }
  if (-not $Suites) { $Suites = Join-Path $RepoRoot 'tests\offline\parts\suites.json' }
  foreach ($pp in @(@('RefDir', $RefDir), @('SrcRoot', $SrcRoot), @('ReleaseDll', $ReleaseDll))) { if (-not $pp[1]) { throw "-$($pp[0]) (or its build/local.json key) is required" } }
  $Build = [IO.Path]::GetFullPath($Build); $ReportDir = [IO.Path]::GetFullPath($ReportDir); $Suites = [IO.Path]::GetFullPath($Suites)
  $RefDir = [IO.Path]::GetFullPath($RefDir); $SrcRoot = [IO.Path]::GetFullPath($SrcRoot); $ReleaseDll = [IO.Path]::GetFullPath($ReleaseDll)
  foreach ($pp in @(@('-Build', $Build), @('-ReportDir', $ReportDir), @('-Suites', $Suites), @('-RefDir', $RefDir), @('-SrcRoot', $SrcRoot), @('-ReleaseDll', $ReleaseDll))) { Refuse-Audit $pp[0] $pp[1] }
  if (($ReportDir + '\').StartsWith($RepoRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "-ReportDir must lie outside the repository: $ReportDir" }
  if ((Test-Path -LiteralPath $ReportDir) -and @(Get-ChildItem -LiteralPath $ReportDir -Force).Count -gt 0) { throw "-ReportDir is not empty: $ReportDir" }
  $Dll = Join-Path $Build 'mod\TwinCells\TwinCells.dll'
  # M1 B4b: the mod folder the worker suites run against ({modDir}) and the worker DLL they need
  $ModDir = Split-Path $Dll -Parent
  $WorkerDll = Join-Path $ModDir 'TwinCells.SteamWorker.dll'
  $TypeOrigin = Join-Path $Build 'type-origin.tsv'
  foreach ($p in @($Dll, $TypeOrigin, $Suites, $ReleaseDll)) { if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "not found: $p" } }
  foreach ($p in @($RefDir, $SrcRoot)) { if (-not (Test-Path -LiteralPath $p -PathType Container)) { throw "folder not found: $p" } }
  # M1 B6 fixes round 1: FolderInfo's default root for RefDir's ModCore.Common.dll (Path.GetDirectoryName three times)
  $DccmRoot = Split-Path (Split-Path $RefDir -Parent) -Parent
  if (-not $DccmRoot -or -not (Split-Path $DccmRoot -Parent)) { throw "-RefDir $RefDir lies too close to its drive root: DCCM's default data root (two folders above it) and its save folder need two parent folders" }
  Refuse-Audit 'DCCM data root' $DccmRoot
  . (Join-Path $RepoRoot 'build\lib\CompileOptions.ps1')
  $tc = Assert-TcToolchain -BuildDir (Join-Path $RepoRoot 'build')
  if (-not ('TwinCells.Gates.G9LoadContext' -as [type])) { Add-Type -Path (Join-Path $GateDir 'G9Loader.cs') -CompilerOptions '/nowarn:1701' }
  $doc = Get-Content -Raw -LiteralPath $Suites | ConvertFrom-Json -Depth 64
  if ($doc.schema -ne 2) { throw "suites.json schema is '$($doc.schema)', expected 2" }
  $SuitesDir = Split-Path $Suites -Parent
  # the parts this build holds (origin parts/NN-ModuleId of build.ps1's type-origin.tsv)
  $builtParts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  foreach ($l in [IO.File]::ReadAllLines($TypeOrigin)) { if (-not $l -or $l.StartsWith('#')) { continue }; $c = $l.Split("`t"); if ($c.Count -ge 2 -and $c[1] -cmatch '^parts/\d\d-[A-Za-z0-9]+$') { [void]$builtParts.Add($c[1]) } }
  New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null
  # Hermetic environment: this process (in-process suites) and every child inherit it.
  $dropped = @(Get-ChildItem env: | Where-Object { $_.Name -match $HermeticRx } | ForEach-Object Name | Sort-Object)
  foreach ($n in $dropped) { Remove-Item -LiteralPath "env:$n" }
} catch { Write-Host "G9 ERROR: $($_.Exception.Message)"; exit 2 }

Say "G9 suites=$Suites sha256=$(Sha $Suites)"
Say "G9 build=$Dll sha256=$(Sha $Dll)"
Say "G9 src=$SrcRoot refDir=$RefDir pwsh=$($tc.pwshVersion) hermetic: dropped $($dropped.Count) variable(s)$(if ($dropped.Count) { ' (' + ($dropped -join ', ') + ')' })"

# ---------------------------------------------------------------- integrity (fail closed)
$global = [Collections.Generic.List[string]]::new()       # failures that belong to no single suite
$suiteProblems = @{}                                        # id -> List[string]
$listed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
[void]$listed.Add($Suites)
$resolvedFiles = @{}                                        # id -> list of @{ entry; full }
$ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
function Resolve-Entry($f) {
  $rel = [string]$f.path
  if (-not $rel -or [IO.Path]::IsPathRooted($rel) -or $rel -match '(^|[\\/])\.\.([\\/]|$)' -or $rel.Contains(':')) { throw "file path '$rel' must be relative, without '..'" }
  $base = switch ([string]$f.in) { 'suite' { $SuitesDir } 'src' { $SrcRoot } 'repo' { $RepoRoot } default { throw "file '$rel': unknown 'in' value '$($f.in)'" } }
  $full = [IO.Path]::GetFullPath((Join-Path $base $rel))
  Refuse-Audit "suites.json file" $full
  $full
}
# A run.args value as the child gets it (rules and worker suites; M1 B4b adds {modDir} and {refDir}).
function Expand-Arg([string]$a, [string]$stage) { $a.Replace('{stage}', $stage).Replace('{releaseDll}', $ReleaseDll).Replace('{modDir}', $ModDir).Replace('{refDir}', $RefDir) }
function Resolve-Ref([string]$token) {
  switch -Regex ($token) {
    '^build$' { return $Dll }
    '^pshome:(.+)$' { return (Join-Path $PSHOME $Matches[1]) }
    '^refdir:(.+)$' { return (Join-Path $RefDir $Matches[1]) }
    default { throw "unknown reference '$token'" }
  }
}
$suiteRows = @($doc.suites)
foreach ($s in $suiteRows) {
  $id = [string]$s.id
  if (-not $id -or -not $ids.Add($id)) { $global.Add("suite id '$id' is empty or repeated"); continue }
  $probs = [Collections.Generic.List[string]]::new(); $suiteProblems[$id] = $probs
  if ($Kinds -notcontains [string]$s.kind) { $probs.Add("unknown kind '$($s.kind)'") }
  if ($s.kind -eq 'worker') {
    # M1 B4b: only part 18 has worker suites (D-M1-06), and they need the build's worker DLL
    if ([string]$s.part -ne '18' -or [string]$s.module -cne 'SteamInvite') { $probs.Add("worker suite of part '$($s.part)' '$($s.module)': only part 18 SteamInvite has worker suites (D-M1-06)") }
    if (-not (Test-Path -LiteralPath $WorkerDll -PathType Leaf)) { $probs.Add("the build has no TwinCells.SteamWorker.dll next to TwinCells.dll ($WorkerDll); a worker suite runs against it") }
  } elseif ($s.kind -ne 'rules') {
    $want = $ExactNames[[string]$s.kind]
    if ([string]$s.assembly -match '\.[0-9A-Fa-f]{32}$') { $probs.Add("assembly name '$($s.assembly)' carries a GUID suffix; the exact name is '$want' (item 12)") }
    elseif ($want -and [string]$s.assembly -cne $want) { $probs.Add("assembly name '$($s.assembly)' is not the exact name '$want' of kind $($s.kind)") }
    if ($s.kind -eq 'bound') {
      # M1 B5a: a bound suite names the parts it binds (parts/NN-Module folders), each built in this build, and one or more
      # modes, each with its pinned counts
      $bp = @($s.parts | Where-Object { $_ })
      if ($bp.Count -eq 0) { $probs.Add("bound suite without parts (a bound suite binds built parts)") }
      foreach ($p in $bp) { if (-not ([string]$p -cmatch '^\d\d-[A-Za-z0-9]+$') -or -not $builtParts.Contains("parts/$p")) { $probs.Add("bound suite part '$p' is not a part this build holds (type-origin.tsv has no type of origin parts/$p)") } }
      $bm = @($s.modes | Where-Object { $_ })
      if ($bm.Count -eq 0) { $probs.Add("bound suite without modes") }
      $seenModes = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
      foreach ($m in $bm) {
        if (-not ([string]$m.mode -cmatch '^[a-z0-9-]+$') -or -not $seenModes.Add([string]$m.mode)) { $probs.Add("bound suite mode '$($m.mode)' is empty, malformed or repeated") }
        foreach ($k in 'total', 'pass', 'fail', 'skip') { if (-not ([string]$m.expect.$k -match '^\d+$')) { $probs.Add("bound suite mode '$($m.mode)' has no pinned expect.$k") } }
        # M1 B6 fixes round 1: the names of the pinned failures (expect.failed), one per pinned failure, distinct, never the
        # control expectation (Alpha2's verdict rule must hold in every mode)
        $pf = @(Get-PinnedFailed $m)
        if ([string]$m.expect.fail -match '^\d+$' -and $pf.Count -ne [int]$m.expect.fail) { $probs.Add("bound suite mode '$($m.mode)' pins fail=$($m.expect.fail) but names $($pf.Count) failing check(s) in expect.failed (each pinned failure is named)") }
        if (@($pf | Where-Object { -not $_ -or $_ -ceq 'control-expectation' }).Count -gt 0) { $probs.Add("bound suite mode '$($m.mode)': expect.failed names an empty check or control-expectation (the control expectation passes in every mode)") }
        if ([Collections.Generic.HashSet[string]]::new([string[]]$pf, [StringComparer]::Ordinal).Count -ne $pf.Count) { $probs.Add("bound suite mode '$($m.mode)': expect.failed repeats a name") }
      }
    }
  } elseif ($id -ceq 'rules.CoopGuide') {
    # Part 31 is new. Its rules and fixtures originate in this repo.
    if ($s.part -ne 31 -or $s.module -cne 'CoopGuide' -or $s.alpha2Part -or $s.repoint -or
        @($s.files | Where-Object { $_.in -eq 'src' -or $_.from }).Count -gt 0) {
      $probs.Add('rules.CoopGuide must name part 31 CoopGuide and repository-owned sources')
    }
  } elseif (-not ([string]$s.repoint -match '^B([5-9]|1[01])$')) { $probs.Add("rules suite without a re-pointing batch B5-B11 ('$($s.repoint)')") }
  $rf = [Collections.Generic.List[object]]::new(); $resolvedFiles[$id] = $rf
  foreach ($f in @($s.files)) {
    try { $full = Resolve-Entry $f } catch { $probs.Add($_.Exception.Message); continue }
    $name = "$($f.in):$($f.path)"
    if ($f.in -eq 'suite') { [void]$listed.Add($full) }
    if (-not ([string]$f.sha256 -cmatch '^[0-9A-F]{64}$')) { $probs.Add("suite file $name is unpinned (no 64-hex sha256)"); continue }
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { $probs.Add("suite file $name is missing, pinned $(([string]$f.sha256).Substring(0, 8))"); continue }
    $h = Sha $full
    if ($h -cne [string]$f.sha256) { $probs.Add("suite file $name is $h, pinned $($f.sha256)"); continue }
    if ($f.copy -eq 'exact' -and [string]$f.alpha2Sha256 -cne $h) { $probs.Add("suite file $name is marked an exact Alpha2 copy but its pin differs from the Alpha2 pin $($f.alpha2Sha256)") }
    # B2 review round 1: the text of every listed file (suite, src and repo), not only of the suite folder's
    if ([IO.File]::ReadAllText($full) -match $AuditRx) { $probs.Add("suite file $name names the audit pair") }
    if ($ChildKinds -contains [string]$s.kind -and -not $f.to) { $probs.Add("suite file $name has no staging path 'to'") }
    $rf.Add(@{ entry = $f; full = $full })
  }
  foreach ($d in @($s.dirs)) {
    if (-not $d) { continue }
    try { $dirFull = Resolve-Entry ([pscustomobject]@{ in = $d.in; path = $d.path }) } catch { $probs.Add($_.Exception.Message); continue }
    $mine = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase); foreach ($x in $rf) { [void]$mine.Add($x.full) }
    if (-not (Test-Path -LiteralPath $dirFull -PathType Container)) { $probs.Add("pinned test folder $($d.in):$($d.path) is missing"); continue }
    foreach ($x in Get-ChildItem -LiteralPath $dirFull -File -Filter ([string]$d.pattern)) { if (-not $mine.Contains($x.FullName)) { $probs.Add("unlisted file in the pinned test folder $($d.in):$($d.path): $($x.Name)") } }
  }
  foreach ($g in @($s.subjects)) {
    if (-not $g) { continue }
    try { [void](Resolve-Entry ([pscustomobject]@{ in = 'repo'; path = (Split-Path $g -Parent) })) } catch { $probs.Add($_.Exception.Message); continue }
    # B2 review round 1: the subject files' text too
    foreach ($x in @(Get-ChildItem -Path (Join-Path $RepoRoot $g) -File -ErrorAction SilentlyContinue)) {
      if ([IO.File]::ReadAllText($x.FullName) -match $AuditRx) { $probs.Add("subject file $([IO.Path]::GetRelativePath($RepoRoot, $x.FullName)) names the audit pair") }
    }
  }
  # B2 review round 1: the driver script, every run.args value as the child gets it, every resolved reference and load
  if ($ChildKinds -contains [string]$s.kind) {
    $stage = Join-Path $ReportDir "stage\$id"
    try { Refuse-Audit 'run.script' ([string]$s.run.script) } catch { $probs.Add($_.Exception.Message) }
    foreach ($a in @($s.run.args)) {
      if ($null -eq $a) { continue }
      try { Refuse-Audit 'run.args' (Expand-Arg ([string]$a) $stage) } catch { $probs.Add($_.Exception.Message) }
    }
    # re-pointing (migration design 4.1): a built part's rules row reads its Rules file from parts/, not from SRC
    $partDir = 'parts/{0:00}-{1}' -f [int]$s.part, [string]$s.module
    $built = $builtParts.Contains($partDir) -or (Test-Path -LiteralPath (Join-Path $RepoRoot $partDir) -PathType Container)
    if ($built -and $s.kind -eq 'rules') { foreach ($f in @($s.files)) { if ($f.in -eq 'src') { $probs.Add("part $partDir is built (type-origin.tsv or its parts folder) but src:$($f.path) is still read from SRC: re-point the row ($($s.repoint))") } } }
    # the checks= label of the verdict is a count the pinned lines print
    if ($null -ne $s.expect.checks) {
      $c = [string]$s.expect.checks
      if ($c -notmatch '^\d+$' -or @($s.expect.lines | Where-Object { [string]$_ -match "(?<![0-9])$c(?![0-9])" }).Count -eq 0) { $probs.Add("expect.checks=$c appears in none of the pinned lines (the label must be a count the driver prints)") }
    }
  }
  foreach ($tok in @(@($s.references) + @($s.load))) {
    if (-not $tok -or [string]$tok -eq 'refdir:*') { continue }
    try { Refuse-Audit 'reference or load' (Resolve-Ref ([string]$tok)) } catch { $probs.Add($_.Exception.Message) }
  }
}
foreach ($x in Get-ChildItem -LiteralPath $SuitesDir -Recurse -File -Force) {
  if (-not $listed.Contains($x.FullName)) { $global.Add("unlisted file in the suite folder: $([IO.Path]::GetRelativePath($SuitesDir, $x.FullName))") }
}
# Inputs pinned by suites.json (the release DLL that rules.ReviveCost hands to its checks).
$relPin = [string]$doc.inputs.releaseDll.sha256
$relSha = Sha $ReleaseDll
if ($relPin -cnotmatch '^[0-9A-F]{64}$') { $global.Add('inputs.releaseDll is unpinned') } elseif ($relSha -cne $relPin) { $global.Add("release DLL $ReleaseDll is $relSha, pinned $relPin") }
# Deleted and later rows, and the accounting of every Alpha2 file they name.
$acct = @{}
function Add-Acct([string]$ref, [string]$where) {
  if (-not $ref) { $script:global.Add("$where names an empty Alpha2 file"); return }
  if ($script:acct.ContainsKey($ref)) { if ($script:acct[$ref] -ne $where) { $script:global.Add("Alpha2 file $ref is accounted twice: $($script:acct[$ref]) and $where") } } else { $script:acct[$ref] = $where }
}
$rowIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($d in @($doc.deleted)) {
  if (-not $rowIds.Add([string]$d.id)) { $global.Add("deleted row id '$($d.id)' repeated") }
  if (@($d.replacedBy | Where-Object { $_ }).Count -eq 0) { $global.Add("deleted row '$($d.id)' names no replacing gate") }
  if (@($d.alpha2 | Where-Object { $_ }).Count -eq 0) { $global.Add("deleted row '$($d.id)' names no Alpha2 file") }
  foreach ($a in @($d.alpha2)) { Add-Acct ([string]$a) "deleted:$($d.id)" }
}
foreach ($l in @($doc.later)) {
  if (-not $rowIds.Add([string]$l.id)) { $global.Add("later row id '$($l.id)' repeated") }
  # M1 B12a: B12 is the last M1 batch, so a later row may also name a later milestone M2a-M7 (gap G10-B12-1 re-deferred to M3)
  if (-not ([string]$l.owner -cmatch '^(B([3-9]|1[0-2])|H[1-3]|M(2a|2b|[3-7]))$')) { $global.Add("later row '$($l.id)' has no owning batch B3-B12, harness step H1-H3 or later milestone M2a-M7 ('$($l.owner)')") }
  if (@($l.alpha2 | Where-Object { $_ }).Count -eq 0) { $global.Add("later row '$($l.id)' names no Alpha2 file") }
  foreach ($a in @($l.alpha2)) { Add-Acct ([string]$a) "later:$($l.id)" }
}
# A moved Alpha2 file has exactly one repository copy (several suites may stage that one copy, e.g. a shared driver).
foreach ($s in $suiteRows) { foreach ($f in @($s.files)) { if ($f.from) { Add-Acct ([string]$f.from) "moved:$($f.in):$($f.path)" } } }
foreach ($t in @($doc.tooling)) { if (-not $t.disposition) { $global.Add("tooling row '$($t.alpha2)' has no disposition") }; Add-Acct ([string]$t.alpha2) "tooling" }
$accountedFiles = [string[]]@($acct.Keys | ForEach-Object { ($_ -split '#', 2)[0] } | Sort-Object -Unique)
$accounted = $accountedFiles.Count
# B2 review round 1: completeness against the reviewed list (a dropped or an added Alpha2 file fails)
if (-not (Test-Path -LiteralPath $AccountedList -PathType Leaf)) { $global.Add("the reviewed accounting list $AccountedList is missing") }
else {
  $listRows = @([IO.File]::ReadAllLines($AccountedList) | Where-Object { $_ -and -not $_.StartsWith('#') })
  $listSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($listRows -join "`n") + "`n")))
  if ($listSha -cne $AccountedSha256) { $global.Add("build/gates/g9-alpha2-accounted.txt data rows SHA-256 $listSha, pinned $AccountedSha256 (a reviewed change edits the list and the pin in G9.ps1)") }
  $have = [Collections.Generic.HashSet[string]]::new([string[]]$accountedFiles, [StringComparer]::Ordinal)
  $want = [Collections.Generic.HashSet[string]]::new([string[]]$listRows, [StringComparer]::Ordinal)
  foreach ($r in $listRows) { if (-not $have.Contains($r)) { $global.Add("Alpha2 file $r is no longer accounted by suites.json (deleted, later, moved or tooling row; g9-alpha2-accounted.txt lists it)") } }
  foreach ($r in $accountedFiles) { if (-not $want.Contains($r)) { $global.Add("Alpha2 file $r is accounted by suites.json but not listed in g9-alpha2-accounted.txt") } }
}
# The required rows (independent of suites.json).
foreach ($set in @(@('suite', $Required.suites, @($suiteRows | ForEach-Object { [string]$_.id })),
                   @('deleted row', $Required.deleted, @($doc.deleted | ForEach-Object { [string]$_.id })),
                   @('later row', $Required.later, @($doc.later | ForEach-Object { [string]$_.id })))) {
  foreach ($r in $set[1]) { if ($set[2] -cnotcontains $r) { $global.Add("required $($set[0]) $r is missing from suites.json") } }
  foreach ($r in $set[2]) { if ($set[1] -cnotcontains $r) { $global.Add("$($set[0]) $r is not in G9's required list") } }
}

# ---------------------------------------------------------------- the run set
# M1 B6 fixes round 1: DCCM's default data folders next to RefDir before any suite runs (compared after the run)
$dccmBefore = Get-DccmDataState $DccmRoot
$runIds = if ($Only) { @($Only | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { @($suiteRows | ForEach-Object { [string]$_.id }) }
foreach ($r in $runIds) { if (-not $ids.Contains($r)) { Write-Host "G9 ERROR: -Only names an unknown suite '$r'"; exit 2 } }
$verdicts = [ordered]@{}                                     # id -> @{ ok; line }
function Set-Verdict([string]$id, [bool]$ok, [string]$text) { $script:verdicts[$id] = @{ ok = $ok; line = "G9 ${id}: $(if ($ok) { 'PASS' } else { 'FAIL' }) $text" } }
$pw = Join-Path $PSHOME 'pwsh.exe'
$childQueue = [Collections.Generic.Queue[object]]::new()
$inProc = [Collections.Generic.List[object]]::new()
foreach ($s in $suiteRows) {
  $id = [string]$s.id
  if (-not $suiteProblems.ContainsKey($id)) { continue }   # a repeated id (a global failure)
  # a suite whose files fail their checks fails even outside the -Only set: the file checks always cover every suite
  if ($suiteProblems[$id].Count -gt 0) { Set-Verdict $id $false ("not run: " + ($suiteProblems[$id] -join '; ')); continue }
  if ($runIds -notcontains $id) { continue }
  if ($ChildKinds -contains [string]$s.kind) { $childQueue.Enqueue($s) } else { $inProc.Add($s) }
}
function New-ChildInfo([string[]]$arguments, [string]$workDir) {
  $psi = [Diagnostics.ProcessStartInfo]::new($pw)
  foreach ($a in $arguments) { $psi.ArgumentList.Add($a) }
  $psi.WorkingDirectory = $workDir
  $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
  foreach ($k in @($psi.Environment.Keys)) { if ($k -match $HermeticRx) { [void]$psi.Environment.Remove($k) } }
  # M1 B6 fixes round 1: DCCM's FolderInfo roots its data folders inside this child's own folder of -ReportDir, never next
  # to RefDir (G9.ps1 header; the one variable G9 sets in the hermetic environment)
  $psi.Environment['DCCM_OverridePath_CORE_ROOT'] = Join-Path $workDir 'dccm\coremod'
  $psi
}

# ---------------------------------------------------------------- rules suites: staged copies, one child pwsh each
function Start-RulesSuite($s) {
  $id = [string]$s.id
  $stage = Join-Path $ReportDir "stage\$id"
  foreach ($x in $resolvedFiles[$id]) {
    $to = Join-Path $stage ([string]$x.entry.to)
    New-Item -ItemType Directory -Force -Path (Split-Path $to -Parent) | Out-Null
    [IO.File]::WriteAllBytes($to, [IO.File]::ReadAllBytes($x.full))
  }
  $arguments = @('-NoProfile', '-NonInteractive', '-File', (Join-Path $stage ([string]$s.run.script)))
  foreach ($a in @($s.run.args)) { if ($null -ne $a) { $arguments += (Expand-Arg ([string]$a) $stage) } }
  $p = [Diagnostics.Process]::Start((New-ChildInfo $arguments $stage))
  @{ suite = $s; id = $id; process = $p; stdout = $p.StandardOutput.ReadToEndAsync(); stderr = $p.StandardError.ReadToEndAsync(); clock = [Diagnostics.Stopwatch]::StartNew(); timedOut = $false }
}
function Complete-RulesSuite($r) {
  if (-not $r.timedOut) { $r.process.WaitForExit() }
  $stdout = $r.stdout.GetAwaiter().GetResult(); $stderr = $r.stderr.GetAwaiter().GetResult()
  $code = if ($r.timedOut) { -1 } else { $r.process.ExitCode }
  $secs = [Math]::Round($r.clock.Elapsed.TotalSeconds, 1)
  [IO.File]::WriteAllText((Join-Path $ReportDir "$($r.id).stdout.txt"), $stdout, [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $ReportDir "$($r.id).stderr.txt"), $stderr, [Text.UTF8Encoding]::new($false))
  $x = $r.suite.expect
  $why = [Collections.Generic.List[string]]::new()
  if ($r.timedOut) { $why.Add("timed out after $TimeoutSec s; process tree killed") }
  if ($code -ne [int]$x.exit) { $why.Add("exit $code, expected $($x.exit)") }
  $got = @(($stdout -split "`r?`n") | ForEach-Object { $_.TrimEnd() } | Where-Object { $_ })
  $want = @($x.lines | ForEach-Object { [string]$_ })
  if (($got -join "`n") -cne ($want -join "`n")) {
    $k = 0; while ($k -lt $got.Count -and $k -lt $want.Count -and $got[$k] -ceq $want[$k]) { $k++ }
    $g = if ($k -lt $got.Count) { $got[$k] } else { '<end>' }; $w = if ($k -lt $want.Count) { $want[$k] } else { '<end>' }
    $why.Add("stdout differs from the pinned $($want.Count) line(s) at line $($k + 1): got '$g', expected '$w' ($($got.Count) line(s))")
  }
  $checks = if ($null -ne $x.checks) { [string]$x.checks } else { 'unprinted' }
  if ($why.Count -eq 0) { Set-Verdict $r.id $true "checks=$checks lines=$($want.Count)/$($want.Count) exit=$code ${secs}s" }
  else { Set-Verdict $r.id $false (($why -join '; ') + " ${secs}s") }
}

# ---------------------------------------------------------------- in-process suites: exact names, own child, unload check
function Compile-Exact([string]$name, [string[]]$sources, [string[]]$refPaths) {
  $lv = [Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Default
  if (-not [Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts]::TryParse('14.0', [ref]$lv)) { throw 'C# 14 not supported by this Roslyn' }
  $po = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new($lv, [Microsoft.CodeAnalysis.DocumentationMode]::None, [Microsoft.CodeAnalysis.SourceCodeKind]::Regular, [string[]]$Defines)
  $trees = [Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
  foreach ($src in $sources) { $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($src), $po, $src, [Text.Encoding]::UTF8)) }
  $mrefs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
  foreach ($f in ($tc.refPackFiles | Sort-Object Name)) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)) }
  foreach ($r in $refPaths) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($r)) }
  $co = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).
    WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable).
    WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Debug).WithDeterministic($true)
  $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($name, $trees, $mrefs, $co)
  $ms = [IO.MemoryStream]::new()
  $res = $comp.Emit($ms)
  if (-not $res.Success) {
    $errs = @($res.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error } | Select-Object -First 5 | ForEach-Object { $_.ToString() })
    throw "compile failed: $($errs -join ' | ')"
  }
  if ($comp.AssemblyName -cne $name) { throw "compiled assembly is named '$($comp.AssemblyName)', expected '$name'" }
  , $ms.ToArray()
}
# One in-process run in a child pwsh (G9InProc.ps1): writes spec.json into $dir and returns the result object (lines,
# resolved, unloaded) plus the child's output; M1 B5a: shared by the single-run kinds and each mode of a bound suite.
function Invoke-InProcChild([string]$id, [string]$exact, [string]$imagePath, $deps, $s, $settings, [string]$dir, [string]$label, [string]$context = 'collectible') {
  $resultPath = Join-Path $dir 'result.json'
  $spec = [ordered]@{ id = $id; exact = $exact; image = $imagePath; deps = @($deps); entryType = [string]$s.entry.type; entryMethod = [string]$s.entry.method
                      settings = $settings; result = $resultPath; unloadRounds = $UnloadRounds; context = $context }
  $specPath = Join-Path $dir 'spec.json'
  [IO.File]::WriteAllText($specPath, ($spec | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
  $p = [Diagnostics.Process]::Start((New-ChildInfo @('-NoProfile', '-NonInteractive', '-File', (Join-Path $GateDir 'G9InProc.ps1'), '-Spec', $specPath) $dir))
  $so = $p.StandardOutput.ReadToEndAsync(); $se = $p.StandardError.ReadToEndAsync()
  if (-not $p.WaitForExit($TimeoutSec * 1000)) { try { $p.Kill($true) } catch {}; [void]$p.WaitForExit(10000); throw "timed out after $TimeoutSec s; process tree killed" }
  $p.WaitForExit()
  [IO.File]::WriteAllText((Join-Path $ReportDir "$label.stdout.txt"), $so.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $ReportDir "$label.stderr.txt"), $se.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
  if ($p.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $resultPath -PathType Leaf)) { throw "G9InProc.ps1 exit $($p.ExitCode), no result (see $label.stdout.txt)" }
  Get-Content -Raw -LiteralPath $resultPath | ConvertFrom-Json
}

function Invoke-InProcSuite($s) {
  $id = [string]$s.id
  $clock = [Diagnostics.Stopwatch]::StartNew()
  try {
    $exact = $ExactNames[[string]$s.kind]
    if ($s.kind -eq 'replay' -or $s.kind -eq 'bound') {
      $ivt = [TwinCells.Gates.G9Metadata]::InternalsVisibleTo($Dll)
      if ($ivt -cnotcontains $exact) { throw "TwinCells.dll grants InternalsVisibleTo to [$($ivt -join ', ')], not to '$exact'" }
    }
    $sources = [Collections.Generic.List[string]]::new()
    foreach ($g in @($s.subjects)) {
      if (-not $g) { continue }
      $hit = @(Get-ChildItem -Path (Join-Path $RepoRoot $g) -File | Sort-Object Name)
      if ($hit.Count -eq 0) { throw "subject '$g' matches no file" }
      foreach ($x in $hit) { $sources.Add($x.FullName) }
    }
    foreach ($x in $resolvedFiles[$id]) { if ([string]$x.full -like '*.cs') { $sources.Add($x.full) } }
    $refPaths = @(@($s.references) | Where-Object { $_ } | ForEach-Object { Resolve-Ref ([string]$_) })
    foreach ($r in $refPaths) { Refuse-Audit 'reference' $r; if (-not (Test-Path -LiteralPath $r -PathType Leaf)) { throw "reference not found: $r" } }
    $image = Compile-Exact $exact ([string[]]$sources) ([string[]]$refPaths)
    $deps = @(@($s.load) | Where-Object { $_ } | ForEach-Object {
        $t = [string]$_
        if ($t -eq 'refdir:*') { Get-ChildItem -LiteralPath $RefDir -Filter *.dll -File | Sort-Object Name | ForEach-Object FullName } else { Resolve-Ref $t }
      })
    foreach ($d in $deps) { Refuse-Audit 'load' $d }
    $dir = Join-Path $ReportDir "inproc\$id"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $imagePath = Join-Path $dir "$exact.dll"
    [IO.File]::WriteAllBytes($imagePath, [byte[]]$image)
    if ($s.kind -eq 'bound') {
      # M1 B5a: one child per mode (its own process, context and unload check); the entry gets the mode and the folders
      $why = [Collections.Generic.List[string]]::new(); $counts = [Collections.Generic.List[string]]::new(); $unloadAll = 'unloaded=yes'; $skipAll = 0; $nDefault = 0
      $allLines = [Collections.Generic.List[string]]::new()
      foreach ($m in @($s.modes)) {
        $mode = [string]$m.mode
        # M1 B5a: a mode's context (default "collectible"); "default" only with its reviewed $DefaultContext row
        $context = if ($m.PSObject.Properties['context']) { [string]$m.context } else { 'collectible' }
        if ($context -cne 'collectible' -and $context -cne 'default') { $why.Add("mode ${mode}: context '$context' is not collectible or default"); continue }
        if ($context -ceq 'default') {
          if (-not $DefaultContext.ContainsKey("$id.$mode")) { $why.Add("mode ${mode}: runs in the default context, but G9.ps1 `$DefaultContext has no reviewed row for $id.$mode"); continue }
          $nDefault++
        } elseif ($DefaultContext.ContainsKey("$id.$mode")) { $why.Add("mode ${mode}: G9.ps1 `$DefaultContext names $id.$mode, but the mode runs collectible (remove the row)"); continue }
        $mdir = Join-Path $dir $mode
        New-Item -ItemType Directory -Force -Path (Join-Path $mdir 'tmp') | Out-Null
        $settings = [ordered]@{ Mode = $mode; RefDir = $RefDir; RepoRoot = $RepoRoot; ModDir = $ModDir; TempDir = Join-Path $mdir 'tmp' }
        $res = Invoke-InProcChild $id $exact $imagePath $deps $s $settings $mdir "$id.$mode" $context
        $lines = @($res.lines | ForEach-Object { [string]$_ })
        foreach ($l in $lines) { $allLines.Add("$mode`t$l") }
        $allLines.Add("$mode`tresolved from the suite's files: $(@($res.resolved) -join ', ')")
        $unloadedAt = [int]$res.unloaded
        $allLines.Add("$mode`t" + $(if ($context -ceq 'default') { "own non-collectible context of its own process (M1 B6b, gap G5-B6-3; reviewed: $($DefaultContext["$id.$mode"]))" } elseif ($unloadedAt -gt 0) { "context unloaded after $unloadedAt forced collection(s)" } else { "context still alive after $UnloadRounds forced collections" }))
        if ($res.error) { $why.Add("mode ${mode}: error: $($res.error)"); continue }
        $pass = @($lines | Where-Object { $_.StartsWith('PASS') }).Count; $fail = @($lines | Where-Object { $_.StartsWith('FAIL') }).Count; $skip = @($lines | Where-Object { $_.StartsWith('SKIP') }).Count
        $skipAll += $skip
        $x = $m.expect
        $countsDiffer = $lines.Count -ne [int]$x.total -or $pass -ne [int]$x.pass -or $fail -ne [int]$x.fail -or $skip -ne [int]$x.skip
        if ($countsDiffer) {
          $why.Add("mode ${mode}: total=$($lines.Count) pass=$pass fail=$fail skip=$skip, pinned total=$($x.total) pass=$($x.pass) fail=$($x.fail) skip=$($x.skip)")
          # the lines that differ from the pinned verdicts: the unexpected FAILs (and, for a pinned FAIL count, the first FAILs)
          foreach ($l in @($lines | Where-Object { -not $_.StartsWith('PASS') } | Select-Object -First 3)) { $why.Add("mode ${mode}: $l") }
        }
        # M1 B6 fixes round 1: the failing checks by name, against expect.failed (equal counts are not enough)
        $gotFailed = Get-Sorted @($lines | Where-Object { $_.StartsWith('FAIL ') } | ForEach-Object { Get-CheckName $_ })
        $pinFailed = Get-Sorted @(Get-PinnedFailed $m)
        if (($gotFailed -join "`n") -cne ($pinFailed -join "`n")) {
          $why.Add("mode ${mode}: failing checks [$($gotFailed -join ', ')], pinned [$($pinFailed -join ', ')]")
          if (-not $countsDiffer) { foreach ($l in @($lines | Where-Object { $_.StartsWith('FAIL ') } | Select-Object -First 3)) { $why.Add("mode ${mode}: $l") } }
        }
        $counts.Add("${mode}:$pass/$($lines.Count)")
        if ($context -ceq 'collectible' -and $unloadedAt -le 0) {
          if ($UnloadExempt.ContainsKey("$id.$mode")) { $unloadAll = 'unloaded=no(reviewed)' }
          else { $why.Add("mode ${mode}: its collectible context did not unload (something outside the context roots it; G9.ps1 `$UnloadExempt lists the reviewed cases)") }
        } elseif ($context -ceq 'collectible' -and $UnloadExempt.ContainsKey("$id.$mode")) { $why.Add("mode ${mode}: G9.ps1 `$UnloadExempt names $id.$mode, but its context unloaded (remove the row)") }
      }
      [IO.File]::WriteAllLines((Join-Path $ReportDir "$id.tests.txt"), [string[]]$allLines)
      $secs = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
      $defaultText = if ($nDefault -gt 0) { " default=$nDefault(reviewed)" } else { '' }
      if ($nDefault -eq @($s.modes).Count) { $unloadAll = 'unloaded=n/a' }
      if ($why.Count -eq 0) { Set-Verdict $id $true "assembly=$exact modes=$(@($s.modes).Count) tests=$($counts -join ',') skip=$skipAll $unloadAll$defaultText ${secs}s" }
      else { Set-Verdict $id $false (($why -join '; ') + " ${secs}s") }
      return
    }
    $settings = $null
    if ($s.kind -eq 'platform') {
      $settings = [ordered]@{
        FixtureDir = Join-Path $RepoRoot 'tests\offline\fixtures'; RefDir = $RefDir; MemberList = Join-Path $RepoRoot 'build\gameproxy-members.txt'
        RepoRoot = $RepoRoot; RefPackDir = Join-Path $PSHOME 'ref'; TempDir = Join-Path $dir 'tmp'
      }
      New-Item -ItemType Directory -Force -Path $settings.TempDir | Out-Null
    }
    $resultPath = Join-Path $dir 'result.json'
    $spec = [ordered]@{ id = $id; exact = $exact; image = $imagePath; deps = @($deps); entryType = [string]$s.entry.type; entryMethod = [string]$s.entry.method
                        settings = $settings; result = $resultPath; unloadRounds = $UnloadRounds }
    $specPath = Join-Path $dir 'spec.json'
    [IO.File]::WriteAllText($specPath, ($spec | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    $p = [Diagnostics.Process]::Start((New-ChildInfo @('-NoProfile', '-NonInteractive', '-File', (Join-Path $GateDir 'G9InProc.ps1'), '-Spec', $specPath) $dir))
    $so = $p.StandardOutput.ReadToEndAsync(); $se = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($TimeoutSec * 1000)) { try { $p.Kill($true) } catch {}; [void]$p.WaitForExit(10000); throw "timed out after $TimeoutSec s; process tree killed" }
    $p.WaitForExit()
    [IO.File]::WriteAllText((Join-Path $ReportDir "$id.stdout.txt"), $so.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $ReportDir "$id.stderr.txt"), $se.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
    if ($p.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $resultPath -PathType Leaf)) { throw "G9InProc.ps1 exit $($p.ExitCode), no result (see $id.stdout.txt)" }
    $res = Get-Content -Raw -LiteralPath $resultPath | ConvertFrom-Json
    $lines = @($res.lines | ForEach-Object { [string]$_ })
    $unloadedAt = [int]$res.unloaded
    $unload = if ($unloadedAt -gt 0) { "context unloaded after $unloadedAt forced collection(s)" } else { "context still alive after $UnloadRounds forced collections" }
    [IO.File]::WriteAllLines((Join-Path $ReportDir "$id.tests.txt"), [string[]]@($lines + "resolved from the suite's files: $(@($res.resolved) -join ', ')" + $unload))
    if ($res.error) { throw [string]$res.error }
    $pass = @($lines | Where-Object { $_.StartsWith('PASS') }).Count; $fail = @($lines | Where-Object { $_.StartsWith('FAIL') }).Count; $skip = @($lines | Where-Object { $_.StartsWith('SKIP') }).Count
    $x = $s.expect
    $why = [Collections.Generic.List[string]]::new()
    if ($lines.Count -ne [int]$x.total -or $pass -ne [int]$x.pass -or $fail -ne [int]$x.fail -or $skip -ne [int]$x.skip) {
      $why.Add("total=$($lines.Count) pass=$pass fail=$fail skip=$skip, pinned total=$($x.total) pass=$($x.pass) fail=$($x.fail) skip=$($x.skip)")
      foreach ($l in @($lines | Where-Object { -not $_.StartsWith('PASS') } | Select-Object -First 3)) { $why.Add($l) }
    }
    $unloadText = 'unloaded=yes'
    if ($unloadedAt -le 0) {
      if ($UnloadExempt.ContainsKey($id)) { $unloadText = 'unloaded=no(reviewed)' }
      else { $why.Add("its collectible context did not unload: $unload (something outside the context roots it; G9.ps1 `$UnloadExempt lists the reviewed cases)") }
    }
    $secs = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
    if ($why.Count -eq 0) { Set-Verdict $id $true "assembly=$exact tests=$pass/$($lines.Count) skip=$skip $unloadText ${secs}s" }
    else { Set-Verdict $id $false (($why -join '; ') + " ${secs}s") }
  } catch {
    $e = $_.Exception; while ($e -is [Reflection.TargetInvocationException] -and $e.InnerException) { $e = $e.InnerException }
    Set-Verdict $id $false "error: $($e.Message)"
  }
}

# ---------------------------------------------------------------- run: up to -ThrottleLimit children, in-process suites meanwhile
$running = [Collections.Generic.List[object]]::new()
$inProcDone = $false
while ($childQueue.Count -gt 0 -or $running.Count -gt 0 -or -not $inProcDone) {
  while ($running.Count -lt $ThrottleLimit -and $childQueue.Count -gt 0) {
    $s = $childQueue.Dequeue()
    try { $running.Add((Start-RulesSuite $s)) } catch { Set-Verdict ([string]$s.id) $false "could not start: $($_.Exception.Message)" }
  }
  if (-not $inProcDone) { foreach ($s in $inProc) { Invoke-InProcSuite $s }; $inProcDone = $true; continue }
  foreach ($r in @($running)) {
    if ($r.process.HasExited) { Complete-RulesSuite $r; [void]$running.Remove($r) }
    elseif ($r.clock.Elapsed.TotalSeconds -gt $TimeoutSec) { try { $r.process.Kill($true) } catch {}; $r.timedOut = $true; [void]$r.process.WaitForExit(10000); Complete-RulesSuite $r; [void]$running.Remove($r) }
  }
  if ($running.Count -gt 0) { Start-Sleep -Milliseconds 100 }
}

# ---------------------------------------------------------------- report
# M1 B6 fixes round 1: nothing may have been created, changed or removed in DCCM's default data folders next to RefDir
$dccmAfter = Get-DccmDataState $DccmRoot
$dccmDiff = [Collections.Generic.List[string]]::new()
foreach ($k in @($dccmBefore.Keys) + @($dccmAfter.Keys | Where-Object { -not $dccmBefore.Contains($_) })) {
  $b = if ($dccmBefore.Contains($k)) { [string]$dccmBefore[$k] } else { $null }; $a = if ($dccmAfter.Contains($k)) { [string]$dccmAfter[$k] } else { $null }
  if ($b -ceq $a) { continue }
  $dccmDiff.Add($(if ($null -eq $b -or $b -eq '-') { "created $k" } elseif ($null -eq $a -or $a -eq '-') { "removed $k" } else { "changed $k" }))
}
if ($dccmDiff.Count -gt 0) { $global.Add("the run changed DCCM's data folders outside -ReportDir (FolderInfo's default root $DccmRoot, two folders above RefDir's ModCore.Common.dll; $($dccmDiff.Count) entr$(if ($dccmDiff.Count -eq 1) { 'y' } else { 'ies' })): $(@($dccmDiff | Select-Object -First 4) -join '; ')") }
else { Say "G9 dccm data folders: unchanged (default root $DccmRoot; $(@($dccmBefore.Values | Where-Object { $_ -ne '-' }).Count) entries)" }
foreach ($s in $suiteRows) { $id = [string]$s.id; if ($verdicts.Contains($id)) { Say $verdicts[$id].line } }
foreach ($d in @($doc.deleted)) { Say "G9 deleted $($d.id): replaced by $(@($d.replacedBy) -join ', ') ($(@($d.alpha2).Count) Alpha2 file(s))" }
foreach ($l in @($doc.later)) { Say "G9 later $($l.id): $($l.owner) $($l.kind) ($(@($l.alpha2).Count) Alpha2 file(s))" }
foreach ($g in $global) { Say "G9 FAIL $g" }
$ran = @($verdicts.Keys | Where-Object { $verdicts[$_].line -notmatch ': FAIL not run: ' }).Count
$failed = @($verdicts.Keys | Where-Object { -not $verdicts[$_].ok }).Count
$notRun = $suiteRows.Count - $ran
$verdict = if ($failed -gt 0 -or $global.Count -gt 0) { 'FAIL' } elseif ($notRun -gt 0) { 'PARTIAL' } else { 'PASS' }
Say ("G9: {0} suites={1} ran={2} failed={3} deleted={4} later={5} notRun={6} accounted={7} wall={8}s" -f $verdict, $suiteRows.Count, $ran, $failed, @($doc.deleted).Count, @($doc.later).Count, $notRun, $accounted, [int]$wall.Elapsed.TotalSeconds)
[IO.File]::WriteAllLines((Join-Path $ReportDir 'G9.txt'), [string[]]$out)
if ($verdict -eq 'FAIL') { exit 1 } else { exit 0 }
