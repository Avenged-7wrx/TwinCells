[CmdletBinding(DefaultParameterSetName = 'All')]
param(
  # A built TwinCells.dll that passes G6, G8, G-IL, G-PARITY and G11, in its build output folder
  # (<OutDir>/mod/TwinCells/TwinCells.dll with modinfo.json next to it, <OutDir>/type-origin.tsv and <OutDir>/build.json;
  # M1 B4a: with the build's TwinCells.SteamWorker.dll next to it).
  [Parameter(Mandatory)][string]$Dll,
  # Scratch folder for the seeded copies; must not exist yet. Nothing outside it is written.
  [Parameter(Mandatory)][string]$WorkDir,
  # Passed to G-IL.ps1 (default there: build/local.json ReleaseDll).
  [string]$ReleaseDll,
  # G8 parts 3-4 (review R3-F3): the runtime GameProxy.dll, the DCCM host DLL folder it loads with, hlboot.dat and a
  # DCCM coremod/core/host folder. -RefDir defaults to build/local.json RefDir, -GameProxy to <RefDir>/GameProxy.dll.
  [string]$GameProxy,
  [string]$RefDir,
  [Parameter(Mandatory, ParameterSetName = 'All')][string]$HlbootDat,
  [Parameter(Mandatory, ParameterSetName = 'All')][string]$HostDir,
  # Inputs of the seeded source builds (build/build.ps1). Default: build/local.json ResPak / SteamApi64.
  [string]$ResPak,
  [string]$SteamApi64,
  # Passed to G-PARITY.ps1 -CacheRoot (default there: build/local.json ParityCache).
  [string]$ParityCache,
  # M1 B2c (G11 rules 2 and 3): the pinned test-kit launcher Launch-Coop.ps1 (NATIVE core-pins.json kit.launcher) and its
  # Run-FreshCache.ps1 (kit.fresh; default: G11's default next to the launcher). Only read; stand-ins are edited copies.
  [Parameter(Mandatory, ParameterSetName = 'All')][string]$Launcher,
  [string]$FreshCache,
  # Skip the seeded source builds (about half a minute each); the self-test is then PARTIAL, never PASS.
  [Parameter(ParameterSetName = 'All')][switch]$NoBuildSeeds,
  # Run only the G10 DualSense producer timing seed against the given build.
  [Parameter(Mandatory, ParameterSetName = 'DualSenseTiming')][switch]$DualSenseTimingOnly
)
# Gate self-test: proves that G6, G8, G-IL (allowlist mode) and G11 can fail. Every case seeds exactly one violation into
# a temporary copy (sources, DLL bytes, modinfo, member list, GameProxy, hlboot, host folder or allowlist) and expects the
# gate to exit 1; every unseeded baseline must exit 0. Source seeds are compiled with build/build.ps1 from a copy of the
# repository. M1 (batch B1c): one planted case per new G6 rule (64-hex outside EnvironmentPins.cs, the extended pin list,
# GetILAsByteArray as a literal, the pack runtime names, the transitional helpers with and without -M1Exit, the
# contained-part rule of D-M1-11 with its own-folder and cross-part positives, the worker DLL and worker sources, the
# worker's Product.Name literal), using small stand-in worker DLLs compiled here; and the G11 switch-table rules on small
# stand-in TwinCells.dll files that carry only a SwitchTable (the launcher and contract-literal rules are B2 stubs). The
# B1 fixes (review finding "no failing case for the gates B1 adds") seed the two per-batch gates of migration design 4.1:
# G-IL -Scope legacy (a type-origin.tsv without a legacy type row; with the source seeds also a legacy body change, a
# src-only addition that the legacy scope accepts and the M0 form rejects, and - review round 2 - the gutted StartupGate,
# a src/ type the legacy list still pins) and G-PARITY (a src type relabelled as a
# part in a copy of the build folder, a build.json that names a worker, and - review round 3 - a parity-rules.tsv row
# without its source and a hookhub-api.tsv row for HookHub.Add). G-PARITY reads R-opt from the parity cache
# (build/local.json Parity* keys, or -ParityCache). Review round 4 adds: G1c (identical copies of the build folder pass
# with -CompareOnly; a per-build value planted in diagnostics.txt, parts-pass.json or type-origin.tsv fails), G-IL -Scope
# legacy fail-closed (deleted StartupGate rows fail, with the gutted seed too; a src-only type fails unless exempted;
# exemption rows for a System.* or an absent type fail), the G-PARITY errors count, and two shadow-type source seeds
# that must not compile (CS0436). Review round 5 (D-M1-30) adds: the scope-"all" deny-list rows (a pragma that hides CS0436
# - named, bare, numeric, with a src/ + build/generated/ partial shadow - and a deny list without one of its rows fail to
# build), G-IL -Scope legacy on 'generated+src' types (a new partial type, the gutted StartupGate made partial) and an
# exemption of an M0 type, and G1c's child-process builds (a per-process value planted in a copy of build.ps1). The
# scope-"parts" rows are parts-pass unit tests (tests/offline/partspass). Review round 6 adds G-PARITY after the build's
# real parts pass: one unchanged SRC file of part 07 (from build/local.json ParityPackBuild) must be explained by JITP
# alone, and the same file with [MethodImpl(AggressiveInlining)] must not. M1 B2a: the given DLL carries the real switch
# table (G11-baseline pins its counts) and the platform types, so the src-only exemption seed adds its row to the
# repository's reviewed exemptions. M1 B2b adds G9 (build/gates/G9.ps1 on copies of tests/offline/parts): an unplanted
# copy passes (-Only, PARTIAL); the sensitivity port of Alpha2's Test-GateSensitivity.ps1 D2-D4 (a pinned suite file
# deleted, an unlisted script, an emptied Checks file), a behavioural defect in a copy of one Rules file, a missing suite
# row and a missing later row, a GUID-suffixed assembly name, audit-pair paths (parameter, suites.json, suite driver), a
# changed pin, an unpinned entry and an edited exact copy all fail. M1 B2c completes G11: the baseline pins the real
# launcher and literal counts; the stand-in switch tables run with self-test inputs (PARTIAL); one planted case per new
# rule: a contract switch name missing from the table (1b), a launcher block that clears a canonical name, a cleared
# name missing from the expectation and an expected name that survives (2), the Run-FreshCache.ps1 pin and a copy
# without Get-PlayerEnvironmentBlock (2, the import), a platform literal missing, a built part without its literals, a
# worker literal missing, a wrong prefix match, an unreviewed exclusion and a dropped one, an edited literal file under
# the pin, and -M1Exit with parts not built (3); plus a positive with a stand-in part that holds its literals. M1 B2
# review round 1 adds: G11, a launcher block that sets a module switch by itself; G9, an audit-pair path in run.args and
# in a load token and in the text of an SRC file (a copy of SRC), an Alpha2 file dropped from the accounting, a checks=
# label no pinned line prints, a built part whose rules row still reads SRC, and an in-process suite whose context is
# kept alive on purpose (the unload check). M1 B3b adds G10 (build/gates/G10/Invoke-ModuleHarness.ps1): the given build
# passes; a planted defect in a copy of the stub modules (the harness's Stubs.cs, -HarnessDir) fails it; an audit-pair path and
# a TwinCells.dll without the InternalsVisibleTo of TwinCells.Tests.Parts are refused; and four source seeds plant a
# defect in src/Platform/ModuleHost.cs (frame order reversed, the rollback skipped, an installed-line text changed, the
# pre-pass's switch test dropped) that G10 must catch (the case migration design section 10 item 13 moved from B2). The
# reverted-edit seed of G-IL also removes the ModuleHost.Install call (ModEntry's B3 edit). M1 B3c adds G-PATCH (build/gates/
# G-PATCH.ps1, the build half's DLL side): the given build passes (and a copy of its data); -M1Exit fails on the 30 module
# folders not built; an audit-pair RefDir is refused; seeded copies of the build data fail each for its own violation (a
# zero transpiler count, selfAsserted outside part 18, a dccm-targets.txt row that does not resolve and one with an unknown
# part, an install of a part that is not built, whose target does not resolve and whose data rows are not the build's, a
# free-text not-installed reason, worker-targets.tsv before B4, a legacy-pins.tsv body hash that changed - and the real hash
# passes), and a changed byte of the embedded TwinCells.Transpilers.tsv fails; G8 gets an owner-column seed (a line moved
# from core to a module); G10 gets a source seed where EnvironmentPins.FileMatches ignores ModuleHost's test override
# (file-pin-mismatch must catch it); the G6 hex positive counts the three new DCCM file pins of EnvironmentPins.cs (10); and
# DLL copies carry type-origin.tsv (G8 derives the owner column from it). M1 B3 fixes round 1 adds: G10's reviewed scenario
# list (a harness copy without one scenario fails) and four source seeds that only the new G10 scenarios catch (game init
# marked done after its loop, the adoption's held set limited to the own journal, Commit's unreported-transpiler check
# off, GameInitReceiver's priority back at int.MaxValue). M1 B3 fixes round 2 adds eight G10 source seeds: the leftover
# check and the unattributed-gate note (round 1's rules), HookHub's held check in any state and AfterUnpatch's owner
# filter off, and the reverts of the round-2 host fixes (no rollback when Begin throws at game init, Frame after an all-off
# Install, the receiver wired for an all-off run, no note for a gate built in another module's call). M1 B4a (the Steam
# worker): the copies carry src.SteamWorker/ and the build's worker DLL; G6 runs on both DLLs (and -M1Exit without a worker
# still fails on worker-missing, on a DLL copy without it); G1c counts the worker among its files and fails on a changed,
# missing or unpinned worker and on a modinfo that does not list it first; G-PARITY's worker half fails on a missing worker,
# on the Alpha2 worker itself in its place, on a changed worker string, and on a worker list without a row, with a changed
# hash, with an extra row and with IDENTITY on a MANUAL row; G-PATCH reads build/worker-targets.tsv and fails on a changed
# key, a member that does not resolve, a missing patch method, a dropped row, a changed sites pattern, a wrong expected
# count, a slot named twice, a missing or foreign process:worker row and a missing worker-targets.tsv. M1 B4b (part 18):
# the baselines count the built part (G-PARITY parts=1, G-PATCH notBuilt=29, G11 literals=41/41, G9 27 suites and 17
# later rows, G6 own-folder guarded=4, and the part-07 JITP seeds insert their order.tsv row before part 18's); G9's kind
# worker fails on a build without the worker DLL, on a worker suite of another part, and (source
# seeds) on a planted defect in the worker source for each of the two suites. M1 B5a (parts 1, 2, 14): the baselines count
# the built parts (G-PARITY parts=4 allowlist=32, G-PATCH targets=3 notBuilt=26 nameOnly=1 with part 02's real transpiler
# (gap G3-B5-1), G11 literals=46/46, G9 31 suites and 14 later rows, G6 guarded=8 + 3 seeded); G-PARITY fails on an edited
# and on a deleted parts/order.tsv row whose SRC column is not the SRC file's hash (gap G4-B5-3); the JITP seeds add SRC
# LobbyUiRules.cs of part 10 (gap G-B5-3) and a converted-part negative (DeadCameraPatch's HookHub.Matched count changed,
# gap G-B5-4); and G9's kind bound fails on a planted defect in a seeded build: part 1's dirty flag, part 2's resolved
# target, part 1's exit mark, the one-shot stall firing on every mark, and the stall armed without COOP_PROBE=1 (both
# guards removed). M1 B5b (parts 3, 5): the baselines count the built parts (G-PARITY parts=6 allowlist=80, G-PATCH
# targets=27 typed=25 patchMethods=33 slots=33 notBuilt=24, G11 literals=56/56 later=180); the type-as-part seed and the
# install of an unbuilt part move to part 04 (part 03 is built); the shadowed BitConverter is now reported by the parts
# pass (part 05 calls BitConverter) in its "compile error CS0436" form; new seeds: part 05's by-reference parameter type
# dropped (gap G-B5-1: the parts pass resolves no target), and two converted part-03 lines G-PARITY must not explain (the
# STALL tail with another separator, a verifier field with another constant than core). M1 B6a (parts 4, 6, 8, 9): the
# baselines count the built parts (G-PARITY parts=10 allowlist=93, G-PATCH targets=32 typed=29 patchMethods=39 slots=39
# notBuilt=20, G11 literals=71/71 later=165, G9 33 suites and 12 later rows, G6 guarded=18 + 3 seeded); the type-as-part
# seed, the install of an unbuilt part and G11's part-counted-as-built seed move to part 07 (parts 4 and 6 are built). M1 B6b
# (parts 11, 12, 13, 15): the baselines count the built parts (G-PARITY parts=14 allowlist=111, G-PATCH targets=37 typed=34
# patchMethods=43 slots=43 subSlots=20 legacyPins=1 notBuilt=16, G11 literals=84/84 later=152 and -M1Exit 82/236, G9 36 suites
# and 9 later rows, G6 guarded=33 + 3 seeded); the legacy-pins seeds append after part 13's twin row (row 2); new seeds: two of
# G-PATCH's constructed generic target key (part 12), two of part 13's twin row (a twin body that differs, the row's hash
# changed) and one of G9's own non-collectible context binding (gap G5-B6-3). M1 B6 fixes round 1: G9 has 37 suites (+
# bound.Load); new seeds: a bound mode's failing checks by name (expect.failed: a list shorter than fail=, the control
# expectation named, another name with equal counts, and part 12's dropped Disabled guard in a seeded build, which equal
# counts hid), DCCM's data folders next to RefDir (a RefDir copy two folders deep in the work folder: G9 passes and leaves
# them unchanged; a G9.ps1 copy without DCCM_OverridePath_CORE_ROOT fails), part 13's twin row deleted and pointed at its
# own member, one planted part defect per B6 bound suite (parts 6, 8, 9, 11, 12, 15), and a G10 source seed where part 4
# never publishes (install-once now checks every built row's state). M1 B7a (parts 21, 22, 23, 24): the baselines count the
# built parts (G-PARITY parts=18 allowlist=242, G-PATCH targets=57 typed=50 patchMethods=67 slots=67 subSlots=23 legacyPins=11
# notBuilt=12 nameOnly=5, G11 literals=102/102 later=134 and -M1Exit 99/236, G9 39 suites and 7 later rows, G6 guarded=33 + 3
# seeded); the type-as-part seed sees parts=19; the legacy-pins seeds append after the ten relied-on rows of parts 21 and 22
# (row 12); new seeds: one planted part defect per B7a bound suite (parts 21, 22), G3-P-4's report of a transpiler with a row
# per target (HookHub to the first slot: G10 transpiler-per-target; no __originalMethod parameter: the parts pass refuses the
# build) and G6-B7-1's helpers column (part 23's transpiler emits the other helper: G10 install-once). M1 B7b (parts 26, 27,
# 29): the baselines count the built parts (G-PARITY parts=21 allowlist=325, G-PATCH targets=65 typed=55 patchMethods=76
# slots=76 legacyPins=22 notBuilt=9 nameOnly=8, G11 literals=115/115 later=121 and -M1Exit 113/236; G9 39 suites and 7 later
# rows and G6 guarded=33 + 3 seeded unchanged); the type-as-part seed sees parts=22; the legacy-pins seeds append after the 11
# relied-on rows of part 29 (row 23); new seeds: D-M1-16's marker fallback off in ModuleContext (G10 install-once: part 27's
# context and state path) and part 27's PadFixGate without its field update at the trip (gap G2-B7-1: G10 install-once). M1 B8a (parts 7,
# 10): the baselines count the built parts (G-PARITY parts=23 allowlist=416, G-PATCH targets=84 typed=72 patchMethods=105 slots=105
# subSlots=32 notBuilt=7 nameOnly=13, G11 literals=143/143 later=93 and -M1Exit 140/236, G6 guarded=43 + 3 seeded); the type-as-part
# seed sees parts=24; the repository now holds 5 transitional sites (D-M1-17: parts 07 and 10 and the two ModuleHost helpers), so the
# seeded copy counts 6 and G6 -M1Exit fails on them alone (allowed until B10). M1 B8b (parts 28, 30): the baselines count the
# built parts (G-PARITY parts=25 allowlist=517, G-PATCH targets=89 typed=75 patchMethods=114 slots=114 legacyPins=36 notBuilt=5, G11
# literals=151/151 later=85 and -M1Exit 148/236, G9 41 suites and 5 later rows, G6 guarded=45 + 3 seeded, 7 transitional sites: parts
# 28 and 30 add one each, so the seeded copy counts 8); the type-as-part seed sees parts=26; the legacy-pins seeds append after the 36
# relied-on and twin rows (row 37); new seeds: one planted defect per new bound suite (bound.PartyHud: the wire prefix consumes every
# line; bound.LobbyHandshake: the base validator lets protocol 19 through). M1 B9a (parts 16, 17): the baselines count the built parts
# (G-PARITY parts=27 allowlist=550, G-PATCH targets=99 typed=83 patchMethods=125 slots=125 notBuilt=3 nameOnly=16, G11 literals=157/157
# later=79 and -M1Exit 154/236, G9 43 suites and 5 later rows, G6 guarded=63 + 3 seeded, 9 transitional sites: parts 16 and 17 add one each,
# so the seeded copy counts 10); the type-as-part seed sees parts=28; new seeds: one planted defect per new bound suite
# (bound.ShrineDeath: part 16's lookup of part 17 drops the presence check; bound.Shrine: part 17 forgets its earlier
# initialization error). M1 B9b (part 25): the baselines count the built parts (G-PARITY parts=28 allowlist=584, G-PATCH targets=101
# typed=83 patchMethods=130 slots=130 notBuilt=2 nameOnly=17 and -M1Exit 2 module folders, G11 literals=160/160 later=76 and -M1Exit 157/236, G6 guarded=68 + 3
# seeded, 10 transitional sites: part 25 adds one, so the seeded copy counts 11); the type-as-part seed sees parts=29; new seeds: the
# two REFL bindings of part 25's ShrineNames (gap G-B9-1: a binding dropped, a binding naming another member) and the realistic part-25
# port with a planted defect at its converted 0Harmony check (gap G3-B9-1: another file, the condition inverted): with the repository's
# allowlist Bind's hash-pinned row fails (HASH), and with a copy without that row G-PARITY's CheckFilePin now names the defect. M1 B9
# fixes round 1: G9 has 44 suites (+ bound.DeathSound); new seeds: one planted part defect per new bound mode set (bound.DeathSound:
# part 25's X1 read of part 16 without the Present condition; bound.ShrineDeath: part 16's companion check of part 17 without
# requireEnabled) and part 9's real converted 0Harmony check with its IsNullOrEmpty guard dropped (checklist K4; the B9b engine
# explained it as PIN): with the repository's allowlist ChainCache::Install's hash-pinned row fails (HASH), and with a copy without
# that row CheckFilePin names the lost condition. M1 B10a-cont (part 19's G9 suites): G9 has 45 suites and 4 later rows (+
# bound.SyncFixes, the later row SyncFixes.suites moved in); new seeds: one planted part-19 defect per mode family of
# bound.SyncFixes (the pair palette maps player 1 to palette 2: palette and palette-pair fail "pair id 1"; the cinematic
# rule tests the level transition only once the identity is ready, Alpha2's mutant transition-after-identity on the shipped
# bytes: cine-gate fails; the RIDE freshness window excludes its own bound: elevator fails "fresh"), and a copy of the suite
# folder whose CineGateChecks.cs lacks the one check that kills mutant mode-line-dropped (the check of the checks:
# cine-gate-mutants reports it survived). M1 B10b (the typed CoopSyncFixes access, D-M1-17): the repository has no transitional
# site, so G6 -M1Exit passes with a worker and the seeded copy counts 1; G6 guarded=324 + 3 seeded; G-PARITY 645 rows; new seed: part
# 16's companion check of part 11 without requireEnabled (bound.ShrineDeath's new modes companion-11-*, gap G9-B10-4). M1 B11a
# (part 20 integrated after B10, R11-R13 typed): every module folder is built, so the baselines are the M1-exit ones (G-PARITY
# parts=30 allowlist=731, G-PATCH targets=189 typed=160 patchMethods=281 slots=281 legacyPins=78 notBuilt=0 nameOnly=66 and -M1Exit
# PASS, G11 literals=236/236 later=0 and -M1Exit PASS, G9 46 suites and 3 later rows, G6 guarded=338 + 3 seeded); the cases that needed
# an unbuilt part now build that state in a copy: the G11 and G-PATCH -M1Exit failures and the install of an unbuilt part use a
# type-origin.tsv whose parts/20-Opt types are relabelled src (part 20 counted as not built); the part-literal seed renames one of
# part 20's #US literals in a DLL copy; the G9 SRC-text and re-pointing seeds turn rules.OptHost's Rules file back into an in:src
# entry in their suites copy (no rules row reads SRC any more); the later-row seed drops ReviveCost.names (Diag.optguard moved in).
# M1 B11b (the remaining B11 items): G-PATCH legacyPins=79 (+ part 20's relied-on row of the <IsSyncMobByType>b__660_0 closure, risk
# 10), so the legacy-pin seeds append row 80. New cases: G6's DLL-side transitional rule (gap G10-B11-3: a DLL copy with a method
# renamed TypeIfPresent or TypeAnyState is counted without -M1Exit and is the one violation with it); G-PARITY without part 20's R13
# MANUAL row or its gate-sink row; G-PATCH's CSF replica row with another hash, the closure row with the next ordinal, and the new
# DCCM bind-row completeness rule (gap G6-B7-2: a needed bind row of parts 09 and 20 dropped, a reviewed name row dropped, a stale and a
# redundant name row); G10's transpiler-chain-csf on a build-folder copy whose embedded row 9 expects 3 and on one whose build.json
# names another patch-targets.txt hash (gap G10-B11-2); source seeds: bound.OptGuard (T1's guard without CSF's Field; the guard walk
# without the ModCore assembly, which the new pinned guard sizes catch: mode guard 45 checks), opt-csf-present
# (R13 by name only), csf-rollback-ticket (gap G10-B11-1: AfterRollback emptied, TryGetClientTicket always open), install-once (CoopOpt
# without IlBytes.Clear, gap G2-B11-3).
# M1 B11 fixes round 1 (the B11 verifiers' findings): G-PATCH's RequiredPins (part 20's 41 replica rows, CSF's replica row and the
# risk-10 closure row each required once: pl17's dropped IsWithinRangeBox and MatchTrackedNativeLevel rows, the closure row's kind
# changed); G10's -Only (an unknown id is a G10 ERROR; a comma list runs its ids); G10's DCCM data-root sandbox (a RefDir copy two
# folders deep in the work folder and a harness copy whose not-built-row reads the legacy settings storage: G10 passes, leaves the
# copy's default root unchanged and the settings file lands under -ReportDir; a G10 copy whose child gets no
# DCCM_OverridePath_CORE_ROOT fails); source seeds rebuilt with -UpdatePatchData in their copy (the developer's step, so the build
# data follows the defect) and run through the copy's own G10: A1's two reverse sources swapped (pl03 / s13; install-once's
# reverse pairing fails, the copy never runs and the default root stays unchanged) and the A1 prefixes swapped in OptHost.Install
# (pl04; install-once's reviewed pairing fails); OptHost.Install without its EventSystem.AddReceiver (b8; install-once's
# registration check, end-init now broadcast through DCCM's EventSystem); OptClient's guard list without EnsureLegacyImportUnsafe
# (b6; bound.OptGuard mode guard, now 73 checks with OptClient's guarded set: client-guard-sizes-pinned).
# M1 B12a (M1 exit packaging, before the freeze; the B12-pre review and the B12-owned gaps): G5 in G6 -M1Exit (the given build
# prints "G5: PASS registry=0"; a DLL copy with a type renamed MessageRegistry and one with a #US string that starts with the registry
# tag prefix TC1. fail -M1Exit only); G1c counts the worker check as a compared item (files=11; a failed worker check is not
# identical and prints no "G1c worker:" line, gap G4-B12-4); G-PATCH's RequiredPins holds the relied-on rows of parts 21-30 (gaps
# G7-B12-1, G11-B12-8: a dropped row of parts 29 and 21, a kind changed in part 22), physical-pad is part 27's two pad hooks'
# reason only (gap G7-B12-2: a dropped pad row, the load hook, another part's target) and a misspelt "no patch" key of
# docs/rewrite-targets.tsv fails (and -M1Exit without that file); the map generator's own cases (the B12-pre self-test moved in,
# plus the B12a rules: a same-milestone rewrite against its retirement, CSF #114 under 28 again, part 24's Part B kept, misspelt
# parts, a pending part once all are built, a renamed sub-feature, the install list's state column and -ModuleLog excuses); and
# G6 guarded=343 for the seeded copy (part 16's two nameof sites, gap G10-B12-2); G9 refuses a later row owned by no batch, harness step or
# later milestone (M8; the two managed rows of parts 16 and 17 are owned by M3 since B12a, gap G10-B12-1).
# M1 B12a fixes, round 1 (the two B12a verifier lenses): G5 counts a generic MessageSpec`1 and another casing (messageregistry);
# G-PATCH names the file line of a failing "no patch" key and counts the resolved rows (20/21 with one key broken); the map
# generator fails a part- or sub-feature-specific "must still fire" after the patch's retirement (M6 on CSF 28, M5 on part 26),
# "kept" with a milestone other than R-final and a missing docs/retirement.tsv or docs/rewrite-targets.tsv; an install list of a
# C run without CSF 20's colour hook passes on its env:COOP_SYNC_DISABLE_COLORS=1 row (and fails without that row);
# the baseline map carries CSF 13's M6 obligation on its HandleLine prefix.
# M1 B12b (the P1 checks of migration design section 6 and gaps G12-B12b-1 to -6): the env: reasons hold only with a run environment that
# sets them (-RunEnv; none, an unset one and a stale installed target fail; per-run manifests), a misspelt switch, an unknown reason
# word and a missing docs/switches.md fail the generator and G-PATCH; an emptied, comments-only or rewrite-less docs/rewrite-targets.tsv
# and one without a "no patch" row fail (-M1Exit); the committed P1 counter digest and R evidence give the committed map, a zeroed
# "must still fire" counter fails (and its parity with R), a stale or dropped no-row-yet reason fails, an R evidence line of no map row
# fails, a digest run without its run line and -CounterTables with -CounterDigest are refused, raw tables write the digest; G-PATCH
# passes a copy with the committed map and fails an edited map line, data the generator fails on, and -M1Exit without the map.
# The repository, the given DLL and all inputs are only read.
# Exit code 0 = every case behaved as expected, 1 = a gate missed a seeded violation (or a baseline failed), 2 = error.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $GateDir '..\..'))
if ($PSVersionTable.PSVersion.Major -lt 7) { Write-Host 'run with pwsh 7'; exit 2 }
if (Test-Path -LiteralPath $WorkDir) { Write-Host "work folder already exists: $WorkDir"; exit 2 }
$local = @{}
$lj = Join-Path $RepoRoot 'build\local.json'
if (Test-Path -LiteralPath $lj) { (Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $local[$_.Name] = [string]$_.Value } }
if (-not $RefDir) { $RefDir = $local['RefDir'] }
if (-not $ResPak) { $ResPak = $local['ResPak'] }
if (-not $SteamApi64) { $SteamApi64 = $local['SteamApi64'] }
if (-not $RefDir) { Write-Host '-RefDir (or build/local.json RefDir) is required'; exit 2 }
if (-not $GameProxy) { $GameProxy = Join-Path $RefDir 'GameProxy.dll' }
if ($PSCmdlet.ParameterSetName -eq 'All' -and -not $NoBuildSeeds -and (-not $ResPak -or -not $SteamApi64)) { Write-Host '-ResPak and -SteamApi64 (or build/local.json) are required for the source seeds'; exit 2 }
$Dll = [IO.Path]::GetFullPath($Dll)
$BuildOut = Split-Path (Split-Path (Split-Path $Dll -Parent) -Parent) -Parent
foreach ($f in 'type-origin.tsv', 'build.json') { if (-not (Test-Path -LiteralPath (Join-Path $BuildOut $f))) { Write-Host "-Dll must lie in a build output folder: $(Join-Path $BuildOut $f) is missing"; exit 2 } }
New-Item -ItemType Directory -Path $WorkDir | Out-Null
$WorkDir = [IO.Path]::GetFullPath($WorkDir)
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$results = [Collections.Generic.List[string]]::new()
$bad = 0

# Runs a gate; expected exit code, and optionally a regex that the log (or, for G-IL, whose console output is cut at 60
# lines, the report file $searchFile) must match, so a seed counts only when it fails for its own reason.
function Invoke-Gate([string]$name, [int]$expected, [string]$script, [string[]]$gateArgs, [string]$mustMatch, [string]$searchFile) {
  $log = Join-Path $WorkDir ("$name.log")
  & $pwsh -NoProfile -File (Join-Path $GateDir $script) @gateArgs *> $log
  $code = $LASTEXITCODE
  $ok = ($code -eq $expected)
  if ($ok -and $mustMatch) { $ok = [bool](Select-String -LiteralPath $(if ($searchFile) { $searchFile } else { $log }) -Pattern $mustMatch -Quiet) }
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G-PATCH \(build\): |^G-PATCH ERROR|^(G1c|G6|G8|G-IL|G11|G-PARITY)[^:]*: |^G9 (rules\.|platform|replay|worker\.|bound\.)[^:]*: FAIL|^G9: |^G9 FAIL |^G(1c|8|9|10|11|-PARITY) ERROR|^G10 [^:]+: FAIL|^G10: |violations \(|^## (differences not|hash mismatches|unused|scope failures)|^DIFF  |^ ?[1-4][ab]?\. .*(FAIL|DIFFERS|MISSING|missing=[1-9])' } | Select-Object -Last 3) -join ' / '
  $script:results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f $name, $expected, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $script:bad++ }
}

function Complete-Negatives([string]$partialReason) {
  $verdict = if ($bad -gt 0) { 'GATE NEGATIVES: FAIL' } elseif ($partialReason) { "GATE NEGATIVES: PARTIAL ($partialReason)" } else { 'GATE NEGATIVES: PASS' }
  $out = @('gate negatives (seeded violations must fail, baselines must pass):') + $results + "cases=$($results.Count) unexpected=$bad" + $verdict
  [IO.File]::WriteAllLines((Join-Path $WorkDir 'negatives.txt'), [string[]]$out)
  foreach ($l in $out) { Write-Host $l }
  if ($bad -eq 0) { exit 0 } else { exit 1 }
}

# A copy of the compiled source set and the gate inputs (G6 scans <RepoRoot>/legacy, parts, src, build/generated).
function New-RepoCopy([string]$name) {
  $dst = Join-Path $WorkDir $name
  foreach ($top in 'legacy', 'parts', 'src', 'src.SteamWorker') {
    $s = Join-Path $RepoRoot $top
    if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination (Join-Path $dst $top) -Recurse }
  }
  New-Item -ItemType Directory -Force -Path (Join-Path $dst 'build\gates') | Out-Null
  Copy-Item -LiteralPath (Join-Path $RepoRoot 'build\generated') -Destination (Join-Path $dst 'build\generated') -Recurse
  Copy-Item -LiteralPath (Join-Path $GateDir 'g6-allowlist.txt') -Destination (Join-Path $dst 'build\gates\g6-allowlist.txt')
  $dst
}
function New-DllCopy([string]$name) {
  $dst = Join-Path $WorkDir $name
  New-Item -ItemType Directory -Path $dst | Out-Null
  Copy-Item -LiteralPath $Dll -Destination (Join-Path $dst 'TwinCells.dll')
  Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'modinfo.json') -Destination (Join-Path $dst 'modinfo.json')
  # M1 B3c: G8 computes the owner column of the member list from the build's type-origin.tsv (next to the DLL in a copy)
  Copy-Item -LiteralPath (Join-Path $BuildOut 'type-origin.tsv') -Destination (Join-Path $dst 'type-origin.tsv')
  $dst
}
function Find-Bytes([byte[]]$hay, [byte[]]$needle) {
  for ($i = 0; $i -le $hay.Length - $needle.Length; $i++) {
    if ($hay[$i] -ne $needle[0]) { continue }
    $match = $true; for ($j = 1; $j -lt $needle.Length; $j++) { if ($hay[$i + $j] -ne $needle[$j]) { $match = $false; break } }
    if ($match) { return $i }
  }
  return -1
}
# Overwrites one #Strings heap entry (same length or shorter, NUL-terminated) of a copied assembly.
function Set-StringHeapEntry([string]$path, [string]$old, [string]$new, [string]$table) {
  $bytes = [IO.File]::ReadAllBytes($path)
  $ms = [IO.MemoryStream]::new($bytes, $false); $pe = [Reflection.PortableExecutable.PEReader]::new($ms)
  $md = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
  $handle = $null
  if ($table -eq 'AssemblyRef') {
    foreach ($h in $md.AssemblyReferences) { $ar = $md.GetAssemblyReference($h); if ($md.GetString($ar.Name) -eq $old) { $handle = $ar.Name } }
  } elseif ($table -eq 'TypeDef') {
    # M1 B12a (the G5 seed): a type's simple name
    foreach ($h in $md.TypeDefinitions) { $td = $md.GetTypeDefinition($h); if ($md.GetString($td.Name) -eq $old) { $handle = $td.Name; break } }
  } else {
    foreach ($h in $md.MethodDefinitions) { $m = $md.GetMethodDefinition($h); if ($md.GetString($m.Name) -eq $old) { $handle = $m.Name; break } }
  }
  if ($null -eq $handle) { throw "string '$old' not found in $table of $path" }
  $heapOff = [Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetHeapMetadataOffset($md, [Reflection.Metadata.Ecma335.HeapIndex]::String)
  $strOff = [Reflection.Metadata.Ecma335.MetadataTokens]::GetHeapOffset([Reflection.Metadata.StringHandle]$handle)
  $abs = $pe.PEHeaders.MetadataStartOffset + $heapOff + $strOff
  $pe.Dispose(); $ms.Dispose()
  if ($new.Length -gt $old.Length) { throw 'replacement longer than the original' }
  $nb = [Text.Encoding]::ASCII.GetBytes($new + "`0")
  [Array]::Copy($nb, 0, $bytes, $abs, $nb.Length)
  [IO.File]::WriteAllBytes($path, $bytes)
}
# Builds a copy of the repository with build/build.ps1, after one regex replacement in one file that must match exactly
# once (no replacement for the baseline), or with one new file (-newFile/-newText). The copy is not a git repository:
# the build is stamped "+unknown.dirty".
function New-SeededBuild([string]$name, [string]$file, [string]$pattern, [string]$replacement, [string]$newFile, [string]$newText) {
  $dst = Join-Path $WorkDir $name
  foreach ($top in 'legacy', 'parts', 'src', 'src.SteamWorker', 'build', 'docs') {
    $s = Join-Path $RepoRoot $top
    if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination (Join-Path $dst $top) -Recurse }
  }
  Remove-Item -LiteralPath (Join-Path $dst 'build\local.json') -ErrorAction SilentlyContinue
  if ($newFile) {
    $p = Join-Path $dst $newFile
    if (Test-Path -LiteralPath $p) { throw "seed $name`: $newFile exists" }
    [IO.File]::WriteAllText($p, $newText, [Text.UTF8Encoding]::new($true))
  }
  if ($file) {
    $p = Join-Path $dst $file
    $text = [IO.File]::ReadAllText($p)
    $n = [regex]::Matches($text, $pattern).Count
    if ($n -ne 1) { throw "seed $name`: pattern matched $n times in $file" }
    [IO.File]::WriteAllText($p, [regex]::Replace($text, $pattern, $replacement), [Text.UTF8Encoding]::new($true))
  }
  $out = Join-Path $dst 'out'
  $log = Join-Path $WorkDir "$name.build.log"
  & $pwsh -NoProfile -File (Join-Path $dst 'build\build.ps1') -RefDir $RefDir -ResPak $ResPak -SteamApi64 $SteamApi64 -OutDir $out -Label $name *> $log
  if ($LASTEXITCODE -ne 0) { throw "seed $name did not build (see $log)" }
  Join-Path $out 'mod\TwinCells\TwinCells.dll'
}
# M1 B1 review round 4: a source seed that must NOT build (the compile itself rejects it); the build log must match.
function Test-SeededBuildFails([string]$name, [string]$newFile, [string]$newText, [string]$mustMatch) {
  $dst = Join-Path $WorkDir $name
  foreach ($top in 'legacy', 'parts', 'src', 'src.SteamWorker', 'build', 'docs') {
    $s = Join-Path $RepoRoot $top
    if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination (Join-Path $dst $top) -Recurse }
  }
  Remove-Item -LiteralPath (Join-Path $dst 'build\local.json') -ErrorAction SilentlyContinue
  [IO.File]::WriteAllText((Join-Path $dst $newFile), $newText, [Text.UTF8Encoding]::new($true))
  $log = Join-Path $WorkDir "$name.build.log"
  & $pwsh -NoProfile -File (Join-Path $dst 'build\build.ps1') -RefDir $RefDir -ResPak $ResPak -SteamApi64 $SteamApi64 -OutDir (Join-Path $dst 'out') -Label $name *> $log
  $code = $LASTEXITCODE
  $ok = $code -ne 0 -and [bool](Select-String -LiteralPath $log -Pattern $mustMatch -Quiet)
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match $mustMatch -or $_ -match 'compilation failed' } | Select-Object -First 2) -join ' / '
  $script:results.Add(("{0,-34} expected the build to fail, got exit {1}: {2}   [{3}]" -f $name, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $script:bad++ }
}
# M1 B1 review round 5: a repository copy with several edits ({file, pattern, replacement}: each regex must match exactly
# once) and several new files ({path, text}); built with build/build.ps1 unless -NoBuild. Returns the copy and the build's
# exit code and log. M1 B3b: the source copies include docs/ (the platform suite's log-grammar test reads docs/log-grammar.*).
function New-SeededCopy([string]$name, [object[]]$edits = @(), [object[]]$newFiles = @(), [switch]$NoBuild) {
  $dst = Join-Path $WorkDir $name
  foreach ($top in 'legacy', 'parts', 'src', 'src.SteamWorker', 'build', 'docs') {
    $s = Join-Path $RepoRoot $top
    if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination (Join-Path $dst $top) -Recurse }
  }
  Remove-Item -LiteralPath (Join-Path $dst 'build\local.json') -ErrorAction SilentlyContinue
  foreach ($n in $newFiles) {
    $p = Join-Path $dst $n.path
    if (Test-Path -LiteralPath $p) { throw "seed $name`: $($n.path) exists" }
    [IO.File]::WriteAllText($p, $n.text, [Text.UTF8Encoding]::new($true))
  }
  foreach ($e in $edits) {
    $p = Join-Path $dst $e.file
    $text = [IO.File]::ReadAllText($p)
    $n = [regex]::Matches($text, $e.pattern).Count
    if ($n -ne 1) { throw "seed $name`: pattern '$($e.pattern)' matched $n times in $($e.file)" }
    [IO.File]::WriteAllText($p, [regex]::Replace($text, $e.pattern, $e.replacement), [Text.UTF8Encoding]::new($true))
  }
  $log = Join-Path $WorkDir "$name.build.log"
  $code = $null
  if (-not $NoBuild) {
    & $pwsh -NoProfile -File (Join-Path $dst 'build\build.ps1') -RefDir $RefDir -ResPak $ResPak -SteamApi64 $SteamApi64 -OutDir (Join-Path $dst 'out') -Label $name *> $log
    $code = $LASTEXITCODE
  }
  [pscustomobject]@{ Dir = $dst; Code = $code; Log = $log; Dll = (Join-Path $dst 'out\mod\TwinCells\TwinCells.dll') }
}
# M1 B1 review round 5: a seeded copy that must NOT build; every regex of $mustMatch must match the build log.
function Test-SeedFailsToBuild([string]$name, [object[]]$edits, [object[]]$newFiles, [string[]]$mustMatch) {
  $s = New-SeededCopy $name $edits $newFiles
  $ok = $s.Code -ne 0
  foreach ($m in $mustMatch) { if ($ok -and -not [bool](Select-String -LiteralPath $s.Log -Pattern $m -Quiet)) { $ok = $false } }
  $tail = (Get-Content -LiteralPath $s.Log | Where-Object { $l = $_; @($mustMatch | Where-Object { $l -match $_ }).Count -gt 0 -or $l -match 'build\.ps1: ' } | Select-Object -First 3) -join ' / '
  $script:results.Add(("{0,-34} expected the build to fail, got exit {1}: {2}   [{3}]" -f $name, $s.Code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $script:bad++ }
}
function GilArgs([string]$dll, [string]$report, [string]$allowlist) {
  $a = @('-Dll', $dll, '-Mode', 'allowlist', '-ReportDir', (Join-Path $WorkDir $report))
  if ($allowlist) { $a += @('-Allowlist', $allowlist) }
  if ($ReleaseDll) { $a += @('-ReleaseDll', $ReleaseDll) }
  , $a
}
# G-IL -Scope legacy (migration design 4.1, the per-batch form): the type-origin.tsv next to the build, or the given one.
function GilLegacyArgs([string]$dll, [string]$report, [string]$typeOrigin) {
  $a = @('-Dll', $dll, '-Scope', 'legacy', '-ReportDir', (Join-Path $WorkDir $report))
  if ($typeOrigin) { $a += @('-TypeOrigin', $typeOrigin) }
  if ($ReleaseDll) { $a += @('-ReleaseDll', $ReleaseDll) }
  , $a
}
# A copy of the build output folder with what G-PARITY reads (the DLL, type-origin.tsv, build.json; M1 B4a: the worker DLL
# and modinfo.json when the build has them).
function New-BuildFolderCopy([string]$name) {
  $dst = Join-Path $WorkDir $name
  New-Item -ItemType Directory -Force -Path (Join-Path $dst 'mod\TwinCells') | Out-Null
  Copy-Item -LiteralPath $Dll -Destination (Join-Path $dst 'mod\TwinCells\TwinCells.dll')
  foreach ($f in 'TwinCells.SteamWorker.dll', 'modinfo.json') { $s = Join-Path (Split-Path $Dll -Parent) $f; if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination (Join-Path $dst "mod\TwinCells\$f") } }
  foreach ($f in 'type-origin.tsv', 'build.json') { Copy-Item -LiteralPath (Join-Path $BuildOut $f) -Destination (Join-Path $dst $f) }
  $dst
}
function GParityArgs([string]$build, [string]$report) {
  $a = @('-Build', $build, '-ReportDir', (Join-Path $WorkDir $report))
  if ($ParityCache) { $a += @('-CacheRoot', $ParityCache) }
  if ($RefDir) { $a += @('-RefDir', $RefDir) }
  if ($ReleaseDll) { $a += @('-ReleaseDll', $ReleaseDll) }
  , $a
}
# Replaces exactly one occurrence of $old in a text file (ordinal), or throws.
function Set-TextOnce([string]$path, [string]$old, [string]$new) {
  $t = [IO.File]::ReadAllText($path)
  $n = ([regex]::Matches($t, [regex]::Escape($old))).Count
  if ($n -ne 1) { throw "'$old' found $n times in $path" }
  [IO.File]::WriteAllText($path, $t.Replace($old, $new), [Text.UTF8Encoding]::new($false))
}

# Add at least 10 microseconds inside the measured producer call, without allocating or changing its output.
function Test-DualSenseProducerTiming {
  $seedHarness = Join-Path $WorkDir 'g10-harness-dualsense-producer-time'
  New-Item -ItemType Directory -Path $seedHarness | Out-Null
  Copy-Item -Path (Join-Path $GateDir 'G10\*.cs') -Destination $seedHarness
  $producer = 'var evicted=new BodyMeasurement("Sound.play.jump-evicted",()=>play(start,js,false,1,group,null!),'
  $slowProducer = @'
var evicted=new BodyMeasurement("Sound.play.jump-evicted",()=>{
                    play(start,js,false,1,group,null!);
                    long until=Stopwatch.GetTimestamp()+(Stopwatch.Frequency+99999)/100000;
                    while(Stopwatch.GetTimestamp()<until) System.Threading.Thread.SpinWait(1);
                },
'@
  Set-TextOnce (Join-Path $seedHarness 'DualSenseCatalogueCases.cs') $producer $slowProducer
  $gateArgs = @('-Build', $BuildOut, '-RefDir', $RefDir, '-ReportDir', (Join-Path $WorkDir 'g10-dualsense-producer-time-report'),
    '-HarnessDir', $seedHarness, '-Only', 'dualsense-catalogue')
  Invoke-Gate 'G10-seed-dualsense-producer-time' 1 'G10\Invoke-ModuleHarness.ps1' $gateArgs '^G10 dualsense-catalogue: FAIL .*producer p95 and allocation budget Sound\.play\.jump-evicted'
}

if ($PSCmdlet.ParameterSetName -eq 'DualSenseTiming') {
  try { Test-DualSenseProducerTiming } catch { Write-Host "gate negatives ERROR: $($_.Exception.Message)"; exit 2 }
  Complete-Negatives 'DualSense timing only'
}

$g8Full = @('-GameProxy', $GameProxy, '-RefDir', $RefDir, '-HlbootDat', $HlbootDat, '-HostDir', $HostDir)

# ---------- M1 helpers (B1c) ----------
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
if (-not ('ProxyRefs' -as [type])) { Add-Type -Path (Join-Path $GateDir 'ProxyRefs.cs') -CompilerOptions '/nowarn:1701' }
# Compiles C# into <dir>/<assemblyName>.dll against the pwsh reference pack (plus extra reference paths). Stand-in DLLs
# for the worker and for G11's switch table; they are never loaded into this process.
function New-TinyDll([string]$dir, [string]$assemblyName, [string]$source, [string[]]$refs = @()) {
  New-Item -ItemType Directory -Force -Path $dir | Out-Null
  $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
  $mr = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
  foreach ($f in Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter *.dll -File | Sort-Object Name) { $mr.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)) }
  foreach ($r in $refs) { $mr.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($r)) }
  $co = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
  $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($assemblyName, [Microsoft.CodeAnalysis.SyntaxTree[]]@($tree), $mr, $co)
  $path = Join-Path $dir "$assemblyName.dll"
  $fs = [IO.File]::Create($path)
  try { $res = $comp.Emit($fs) } finally { $fs.Dispose() }
  if (-not $res.Success) { throw "stand-in $assemblyName did not compile: $(($res.Diagnostics | Where-Object { $_.Severity -eq 'Error' } | Select-Object -First 3) -join ' / ')" }
  $path
}
# A copy of the DLL (and modinfo) with a stand-in TwinCells.SteamWorker.dll next to it.
$WorkerOk = 'public const string Parent = "TwinCells"; public static string P() => Parent; public static string T() => "DeadCellsMultiplayerMod.ModEntry";'
function New-WorkerCase([string]$name, [string]$members, [string[]]$refs = @(), [string]$extraTypes = '') {
  $d = New-DllCopy $name
  [void](New-TinyDll $d 'TwinCells.SteamWorker' "namespace TwinCells.SteamWorkerSeed { public static class W { $members } $extraTypes }" $refs)
  Join-Path $d 'TwinCells.dll'
}
# Overwrites the start of one #US string of a copied DLL (UTF-16, same length or shorter) and checks the result.
function Set-UserStringStart([string]$path, [string]$find, [string]$new) {
  $bytes = [IO.File]::ReadAllBytes($path)
  $at = Find-Bytes $bytes ([Text.Encoding]::Unicode.GetBytes($find))
  if ($at -lt 0) { throw "'$find' not found in $path" }
  $nb = [Text.Encoding]::Unicode.GetBytes($new)
  [Array]::Copy($nb, 0, $bytes, $at, $nb.Length)
  [IO.File]::WriteAllBytes($path, $bytes)
  if (-not @([ProxyRefs]::UserStrings($path) | Where-Object { $_.StartsWith($new, [StringComparison]::Ordinal) }).Count) { throw "the seed '$new' did not land in the #US heap of $path" }
}
# A stand-in TwinCells.dll whose only type is TwinCells.Platform.SwitchTable with the given Describe() lines.
function New-SwitchTableDll([string]$name, [string[]]$lines) {
  $items = ($lines | ForEach-Object { '"' + $_.Replace("`t", '\t') + '"' }) -join ', '
  New-TinyDll (Join-Path $WorkDir $name) 'TwinCells' "namespace TwinCells.Platform { public static class SwitchTable { public static string[] Describe() => new string[] { $items }; } }"
}
$SwitchOk = @("canonical`t1`tTC_CORPSE_ROTATION_DISABLE", "alias`t1`tCOOP_PACK_CORPSE_ROTATION_DISABLE", "canonical`tall`tTC_MODULES_DISABLE",
  "alias`tall`tCOOP_PACK_DISABLE", "inner`t10`tCOOP_LOBBY_DISABLE", "innerPrefix`t10`tCOOP_LOBBY_", "internal`t18`tCOOP_STEAM_INVITE_NONCE",
  "inner`t18`tCOOP_SYNC_DISABLE_STEAM_INVITE_CONNECT_STRING", "qa`t-`tTC_QA_FAULT", "retired`t-`tCOOP_PACK_SHARED_PROXY_DISABLE")
$Hex64 = 'C0FFEE00' * 8

try {
  # ---------- baselines ----------
  $base = New-RepoCopy 'repo-baseline'
  # M1 B4a: both DLLs (the build's worker next to $Dll) and the worker sources of the copy
  Invoke-Gate 'G6-baseline' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $base) '^G6: PASS rules=9 dlls=2 '
  Invoke-Gate 'G8-baseline' 0 'G8.ps1' (@('-Dll', $Dll) + $g8Full) '^G8: PASS'
  Invoke-Gate 'G-IL-baseline' 0 'G-IL.ps1' (GilArgs $Dll 'gil-baseline' $null)

  # ---------- G6 seeds ----------
  $r = New-RepoCopy 'repo-literal'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededLiteral.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { public static class A { public static string X() => "DeadCellsMultiplayerMod.Seeded"; } }'
  Invoke-Gate 'G6-seed-source-literal' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r)

  $r = New-RepoCopy 'repo-disabled'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededDisabled.cs') -Encoding utf8 -Value "namespace TwinCells.Seeded {`n#if TWINCELLS_NEVER_DEFINED`n  public static class B { public const string X = `"DeadCellsMultiplayerMod.Hidden`"; }`n#endif`n}"
  Invoke-Gate 'G6-seed-disabled-if' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r)

  $r = New-RepoCopy 'repo-pin'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededPin.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { public static class C { public const string Pin = "3D0A5880"; } }'
  Invoke-Gate 'G6-seed-pack-pin' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r)

  $r = New-RepoCopy 'repo-ilpin'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededIl.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { public static class D { public static int L(System.Reflection.MethodInfo m) => m.GetMethodBody()!.GetILAsByteArray()!.Length; } }'
  Invoke-Gate 'G6-seed-GetILAsByteArray' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r)

  $d = New-DllCopy 'dll-userstring'
  $bytes = [IO.File]::ReadAllBytes((Join-Path $d 'TwinCells.dll'))
  $at = Find-Bytes $bytes ([Text.Encoding]::Unicode.GetBytes('[TwinCells.Settings] Legacy settings import skipped: '))
  if ($at -lt 0) { throw 'seed string not found in the DLL' }
  $seed = [Text.Encoding]::Unicode.GetBytes('DeadCellsMultiplayerMod')
  [Array]::Copy($seed, 0, $bytes, $at, $seed.Length)
  [IO.File]::WriteAllBytes((Join-Path $d 'TwinCells.dll'), $bytes)
  Invoke-Gate 'G6-seed-dll-#US' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base)

  $d = New-DllCopy 'dll-modinfo'
  $mi = Join-Path $d 'modinfo.json'
  [IO.File]::WriteAllText($mi, ([IO.File]::ReadAllText($mi) -replace '"dependencies": \[\]', '"dependencies": ["DeadCellsMultiplayerMod"]'))
  Invoke-Gate 'G6-seed-modinfo-dependency' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base)

  # Review R3-F3: AssemblyRef "Steamworks.NET" renamed to "CoopPack" in #Strings.
  $d = New-DllCopy 'dll-asmref'
  Set-StringHeapEntry (Join-Path $d 'TwinCells.dll') 'Steamworks.NET' 'CoopPack' 'AssemblyRef'
  Invoke-Gate 'G6-seed-assemblyref' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base) 'assembly-ref\s+CoopPack'

  # Review R3-F3: an attribute blob naming the old mod (AssemblyCompany "Twin Cells contributors", same length).
  $d = New-DllCopy 'dll-attrblob'
  $bytes = [IO.File]::ReadAllBytes((Join-Path $d 'TwinCells.dll'))
  $at = Find-Bytes $bytes ([Text.Encoding]::UTF8.GetBytes('Twin Cells contributors'))
  if ($at -lt 0) { throw 'AssemblyCompany value not found in the DLL' }
  $seed = [Text.Encoding]::UTF8.GetBytes('DeadCellsMultiplayerMod')
  [Array]::Copy($seed, 0, $bytes, $at, $seed.Length)
  [IO.File]::WriteAllBytes((Join-Path $d 'TwinCells.dll'), $bytes)
  Invoke-Gate 'G6-seed-attribute-blob' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base) 'dll-attribute'

  # ---------- G6 M1 rules (B1c): one planted violation per rule, plus the positives each rule must let through ----------
  # R3 hex: a 64-hex literal outside src/Startup/EnvironmentPins.cs fails; the same literal inside it passes; a #US run
  # that is not one of its literals fails.
  $r = New-RepoCopy 'repo-hex'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededHex.cs') -Encoding utf8 -Value "namespace TwinCells.Seeded { public static class H { public const string Pin = `"$Hex64`"; } }"
  Invoke-Gate 'G6-seed-hex-literal' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'hex-literal\s+src/SeededHex\.cs:1\s+64 hex digits'
  $r = New-RepoCopy 'repo-hex-envpins'
  Add-Content -LiteralPath (Join-Path $r 'src\Startup\EnvironmentPins.cs') -Encoding utf8 -Value "namespace TwinCells.Startup { static class SeededPin { public const string X = `"$Hex64`"; } }"
  Invoke-Gate 'G6-hex-in-envpins' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'hex: 11 literal\(s\) in src/Startup/EnvironmentPins\.cs'
  $d = New-DllCopy 'dll-us-hex'
  Set-UserStringStart (Join-Path $d 'TwinCells.dll') 'A37869A3C91443B5' 'F37869A3C91443B5'
  Invoke-Gate 'G6-seed-dll-#US-hex' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base) 'dll-#US-hex\s+TwinCells\.dll\s+64 hex digits F37869A3'
  # R3 extended pin list (M1): the raw GameProxy hash.
  $r = New-RepoCopy 'repo-pin-gameproxy'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededPin2.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { public static class C2 { public const string Raw = "gameproxy 2a1803ba"; } }'
  Invoke-Gate 'G6-seed-pin-2A1803BA' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'pin-literal\s+src/SeededPin2\.cs:1\s+GameProxy raw file 2A1803BA'
  # R4: GetILAsByteArray named by a string (reflection), not only as an identifier.
  $r = New-RepoCopy 'repo-getil-literal'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededIl2.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { public static class D2 { public static object M() => typeof(System.Reflection.MethodBody).GetMethod("GetILAsByteArray"); } }'
  Invoke-Gate 'G6-seed-GetIL-literal' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'GetILAsByteArray-literal\s+src/SeededIl2\.cs:1'
  # R5: a pack runtime name.
  $r = New-RepoCopy 'repo-pack-runtime'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededRuntime.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { public static class PackParts { } }'
  Invoke-Gate 'G6-seed-pack-runtime' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'pack-runtime\s+src/SeededRuntime\.cs:1\s+PackParts'
  # R6: the transitional helpers are counted in parts/, fail outside parts/ and src/Platform/, and fail anywhere with
  # -M1Exit (run with a stand-in worker, so the transitional call is the only exit violation).
  $tCall = 'namespace TwinCells.Seeded { static class T { static object M() => TwinCells.Platform.ModuleHost.TypeIfPresent(19, "Csf"); } }'
  $r = New-RepoCopy 'repo-transitional-src'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededTransitional.cs') -Encoding utf8 -Value $tCall
  Invoke-Gate 'G6-seed-transitional-site' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'transitional-site\s+src/SeededTransitional\.cs:1\s+TypeIfPresent'
  $rT = New-RepoCopy 'repo-transitional-parts'
  New-Item -ItemType Directory -Force -Path (Join-Path $rT 'parts\07-Frame') | Out-Null
  Set-Content -LiteralPath (Join-Path $rT 'parts\07-Frame\SeededTransitional.cs') -Encoding utf8 -Value $tCall
  # M1 B8a: the repository's own transitional sites are 5 (parts 07 and 10: 3; their two definitions in src/Platform/ModuleHost.cs), so the
  # seeded copy has 6. M1 B10b (D-M1-17): the repository has none any more (typed CoopSyncFixes access, both helpers deleted), so the
  # seeded copy has 1
  Invoke-Gate 'G6-transitional-in-parts' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $rT) '^G6: PASS .*transitional=1 '
  $wOk = New-WorkerCase 'dll-worker-ok' $WorkerOk
  Invoke-Gate 'G6-worker-baseline' 0 'G6.ps1' @('-Dll', $wOk, '-RepoRoot', $base) '^G6: PASS rules=9 dlls=2 '
  # M1 B8a (D-M1-17): the transitional helpers and their 5 sites exist until B10, so -M1Exit fails on them alone (no worker-missing).
  # M1 B10b: they are gone, so -M1Exit passes on the repository with a worker
  Invoke-Gate 'G6-m1exit-with-worker' 0 'G6.ps1' @('-Dll', $wOk, '-RepoRoot', $base, '-M1Exit') '^G6: PASS rules=9 dlls=2 .* transitional=0 .* m1Exit$'
  # M1 B4a: the given build has a worker, so the no-worker case runs on a copy of TwinCells.dll alone
  Invoke-Gate 'G6-m1exit-no-worker' 1 'G6.ps1' @('-Dll', (Join-Path (New-DllCopy 'dll-no-worker') 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') 'worker-missing'
  Invoke-Gate 'G6-m1exit-real-worker' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $base, '-M1Exit') '^G6: PASS rules=9 dlls=2 .* transitional=0 .* m1Exit$'
  Invoke-Gate 'G6-seed-transitional-m1exit' 1 'G6.ps1' @('-Dll', $wOk, '-RepoRoot', $rT, '-M1Exit') 'transitional\s+parts/07-Frame/SeededTransitional\.cs:1\s+TypeIfPresent'
  # M1 B11b (gap G10-B11-3 of offline verification): G6's DLL-side transitional rule. Since B10b no committed case reached it (the
  # two B10a cases became PASS controls); a copy of the real DLL (with the build's worker beside it) whose method NetNode::BuildWelcomeLine
  # is renamed TypeIfPresent, or TypeAnyState, in #Strings: without -M1Exit G6 only counts it (PASS), with -M1Exit it is the one violation
  foreach ($tn in @(@('dll-transitional-typeifpresent', 'TypeIfPresent'), @('dll-transitional-typeanystate', 'TypeAnyState'))) {
    $d = New-DllCopy $tn[0]
    Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll') -Destination (Join-Path $d 'TwinCells.SteamWorker.dll')
    Set-StringHeapEntry (Join-Path $d 'TwinCells.dll') 'BuildWelcomeLine' $tn[1] 'MethodDef'
    if ($tn[1] -eq 'TypeIfPresent') { Invoke-Gate "G6-$($tn[0])-counted" 0 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base) 'transitional names in the DLLs: 1$' }
    Invoke-Gate "G6-seed-$($tn[0])-m1exit" 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') "^dll-transitional\s+TwinCells\.dll\s+method $($tn[1])$"
    Invoke-Gate "G6-seed-$($tn[0])-m1exit-only" 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') "^G6: FAIL rules=9 dlls=2 .* m1Exit violations=1 dll-transitional=1$"
  }
  # M1 B12a (migration design revision 3 item 27): G5 in G6 -M1Exit, "the message registry is still empty". The given build prints
  # "G5: PASS registry=0"; a DLL copy (with the build's worker) whose type LegacySettingsImport is renamed MessageRegistry, and one
  # whose #US string "CPTG1|C|" (part 30's wire prefix) starts with the registry tag prefix TC1., each fail -M1Exit with G5's line
  # and as G6's one violation; without -M1Exit G5 is not checked (G6 passes on the renamed type)
  Invoke-Gate 'G5-m1exit-real-worker' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $base, '-M1Exit') '^G5: PASS registry=0$'
  $d = New-DllCopy 'dll-g5-registry-type'
  Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll') -Destination (Join-Path $d 'TwinCells.SteamWorker.dll')
  Set-StringHeapEntry (Join-Path $d 'TwinCells.dll') 'LegacySettingsImport' 'MessageRegistry' 'TypeDef'
  Invoke-Gate 'G5-registry-type-not-exit' 0 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base) '^G6: PASS rules=9 dlls=2 '
  Invoke-Gate 'G5-seed-registry-type' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^G5: FAIL registry=1$'
  Invoke-Gate 'G5-seed-registry-type-only' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^G6: FAIL rules=9 dlls=2 .* m1Exit violations=1 g5-registry=1$'
  $d = New-DllCopy 'dll-g5-registry-tag'
  Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll') -Destination (Join-Path $d 'TwinCells.SteamWorker.dll')
  Set-UserStringStart (Join-Path $d 'TwinCells.dll') 'CPTG1|C|' 'TC1.TG|C'
  Invoke-Gate 'G5-seed-registry-tag' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^g5-registry\s+TwinCells\.dll\s+#US ''TC1\.TG\|C'' starts with the registry tag prefix TC1\.'
  $d = New-DllCopy 'dll-g5-receive-tag-on-writer'
  Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll') -Destination (Join-Path $d 'TwinCells.SteamWorker.dll')
  Set-UserStringStart (Join-Path $d 'TwinCells.dll') 'CPTG1|C|' 'TC1.LIFE'
  Invoke-Gate 'G5-seed-receive-tag-on-writer' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^g5-registry\s+TwinCells\.dll\s+#US ''TC1\.LIFE'' starts with the registry tag prefix'
  # M1 B12a fixes, round 1 (verifier seed x-g5gen: a generic MessageSpec<T> gave "G5: PASS registry=0"): a generic type's metadata
  # name carries its arity, so part 20's OptClientPathBase`1 renamed MessageSpec`1 is MessageSpec<T>; and another casing
  # (messageregistry) counts too
  $d = New-DllCopy 'dll-g5-registry-generic'
  Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll') -Destination (Join-Path $d 'TwinCells.SteamWorker.dll')
  Set-StringHeapEntry (Join-Path $d 'TwinCells.dll') 'OptClientPathBase`1' 'MessageSpec`1' 'TypeDef'
  Invoke-Gate 'G5-seed-registry-generic' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^g5-registry\s+TwinCells\.dll\s+typedef MessageSpec`1 \(G5: the registry is still empty at M1 exit\)'
  Invoke-Gate 'G5-seed-registry-generic-line' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^G5: FAIL registry=1$'
  $d = New-DllCopy 'dll-g5-registry-casing'
  Copy-Item -LiteralPath (Join-Path (Split-Path $Dll -Parent) 'TwinCells.SteamWorker.dll') -Destination (Join-Path $d 'TwinCells.SteamWorker.dll')
  Set-StringHeapEntry (Join-Path $d 'TwinCells.dll') 'LegacySettingsImport' 'messageregistry' 'TypeDef'
  Invoke-Gate 'G5-seed-registry-casing' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base, '-M1Exit') '^G5: FAIL registry=1$'
  # R8 (D-M1-11 as re-worded): a contained part's name in its own folder and in another part's folder passes; a guarded
  # name of no contained part inside parts/, a guarded name in src/, a guarded identifier and a guarded #US string fail.
  $r = New-RepoCopy 'repo-guarded-own'
  New-Item -ItemType Directory -Force -Path (Join-Path $r 'parts\19-SyncFixes') | Out-Null
  Set-Content -LiteralPath (Join-Path $r 'parts\19-SyncFixes\Seeded.cs') -Encoding utf8 -Value 'public static class CoopSyncFixes { const string Prefix = "[CoopSyncFixes] "; const string Id = "local.deadcells.coopsyncfixes"; }'
  # M1 B4b: + the own-folder site of part 18 (the CoopSteamInviteFix class of parts/18-SteamInvite): 3 seeded + 1
  # M1 B5a: the repository's own guarded sites are 8 (G6 baseline guarded=8: parts 1, 2, 14 and 18 and the reviewed
  # g6-allowlist.txt rows): 3 seeded + 8. M1 B6a: 18 (+ the own-folder sites of parts 6 and 8 and their two ModuleTable rows).
  # M1 B6b: 33 (+ the own-folder sites of parts 11, 12 and 15 and their three ModuleTable rows). M1 B8a: 43 (+ the own-folder sites
  # of parts 7 and 10). M1 B10a: 308 (+ the own-folder sites of part 19; the normal G6 run: guarded=68 at the B9 merge, 305 in B10a).
  # M1 B10b: 327 (the typed CoopSyncFixes identifiers of parts 7, 10, 16, 17, 25, 28 and 30 are contained cross-part sites, less the
  # "CoopSyncFixes" strings of the deleted TypeIfPresent/TypeAnyState calls; the normal G6 run: guarded=324). M1 B11a: 341 (+ the
  # own-folder sites of part 20 and its typed CoopSyncFixes identifiers; the normal G6 run: guarded=338). M1 B12a: 343 (+ part 16's two
  # nameof(global::CoopSyncFixes.X) sites of gap G10-B12-2, contained cross-part identifiers; the normal G6 run: guarded=340)
  # PT3R fixes 9 and 10 add one part-19 receipt per role: 342 in the product, plus three in this fixture.
  # B14 and NET2 add three guarded sites to the integrated baseline.
  # M2 CRASH fix 1 Q1 adds part 19's own-folder "[CoopSyncFixes] Aborting incomplete world join" warning (the normal G6 run: guarded=346).
  # M2 crash fix 2 Q2 seed adds part 19's own-folder "[CoopSyncFixes] Pinned eager route seed" and "[CoopSyncFixes] Cannot pin eager
  # route seed" lines (the normal G6 run: guarded=348).
  # B12 adds two part-19 references for the elevator draw height (guarded=350 before this seed).
  # M2 CoopGuide adds one contained cross-part reference to the part 19 join query.
  # NET13 adds ten elevator references and a world join warning in part 19 (362 plus the three seeded sites).
  # NET13 B07 reads CoopSyncFixes.HeldTransitionFrames in part 03 (363 plus three seeded sites).
  # NET13 B30 (+1), B25 (+1) and B29 (+6) bring guarded to 371. B59 adds eleven in part 19's elevator files (382), LIFTA two more (384). The fixture adds three sites.
  # The last NET13 jobs bring it to 399.
  Invoke-Gate 'G6-guarded-own-folder' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) '^G6: PASS .* guarded=402$'
  $r = New-RepoCopy 'repo-guarded-cross'
  New-Item -ItemType Directory -Force -Path (Join-Path $r 'parts\10-Lobby') | Out-Null
  Set-Content -LiteralPath (Join-Path $r 'parts\10-Lobby\Seeded.cs') -Encoding utf8 -Value 'static class LobbyColorSeed { const string Text = "colour choice off: in-run body tint is owned by CoopSyncFixes"; }'
  Invoke-Gate 'G6-guarded-cross-part' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'contained guarded literal \(cross-part\)\s+parts/10-Lobby/Seeded\.cs:1'
  $r = New-RepoCopy 'repo-guarded-pack-in-part'
  New-Item -ItemType Directory -Force -Path (Join-Path $r 'parts\10-Lobby') | Out-Null
  Set-Content -LiteralPath (Join-Path $r 'parts\10-Lobby\Seeded.cs') -Encoding utf8 -Value 'static class LobbySeed { const string Text = "[CoopPack] lobby"; }'
  Invoke-Gate 'G6-seed-guarded-noncontained-in-part' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'guarded-literal\s+parts/10-Lobby/Seeded\.cs:1'
  $r = New-RepoCopy 'repo-guarded-src'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededGuarded.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { static class G { const string P = "[CoopSyncFixes] x"; } }'
  Invoke-Gate 'G6-seed-guarded-src' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'guarded-literal\s+src/SeededGuarded\.cs:1'
  $r = New-RepoCopy 'repo-guarded-identifier'
  Set-Content -LiteralPath (Join-Path $r 'src\SeededGuardedId.cs') -Encoding utf8 -Value 'namespace TwinCells.Seeded { static class CoopProbeHelper { } }'
  Invoke-Gate 'G6-seed-guarded-identifier' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'guarded-identifier\s+src/SeededGuardedId\.cs:1\s+CoopProbeHelper'
  $d = New-DllCopy 'dll-us-guarded'
  Set-UserStringStart (Join-Path $d 'TwinCells.dll') '[TwinCells.Settings] Legacy settings import skipped: ' 'CoopProbe'
  Invoke-Gate 'G6-seed-dll-#US-guarded' 1 'G6.ps1' @('-Dll', (Join-Path $d 'TwinCells.dll'), '-RepoRoot', $base) 'dll-#US-guarded\s+TwinCells\.dll\s+CoopProbe'
  # Both DLLs (stand-in workers): hex, GetILAsByteArray, an old-name literal that names no TwinCells.dll type, the
  # Product.Name literal in another case, an AssemblyRef to a guarded assembly, a pack runtime type.
  $w = New-WorkerCase 'dll-worker-hex' ($WorkerOk + " public static string H() => `"$Hex64`";")
  Invoke-Gate 'G6-seed-worker-hex' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) 'worker-dll-#US-hex\s+TwinCells\.SteamWorker\.dll'
  $w = New-WorkerCase 'dll-worker-getil' ($WorkerOk + ' public static int L(System.Reflection.MethodInfo m) => m.GetMethodBody().GetILAsByteArray().Length;')
  Invoke-Gate 'G6-seed-worker-GetIL' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) 'worker-dll-memberref\s+GetILAsByteArray'
  $w = New-WorkerCase 'dll-worker-oldname' ($WorkerOk + ' public static string N() => "DeadCellsMultiplayerMod.NoSuchType";')
  Invoke-Gate 'G6-seed-worker-oldname' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) 'worker-dll-#US\s+DeadCellsMultiplayerMod\.NoSuchType'
  $w = New-WorkerCase 'dll-worker-productname-case' $WorkerOk.Replace('"TwinCells"', '"Twincells"')
  Invoke-Gate 'G6-seed-worker-product-case' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) "worker-product-name\s+TwinCells\.SteamWorker\.dll\s+#US 'Twincells' differs"
  $w = New-WorkerCase 'dll-worker-productname-missing' $WorkerOk.Replace('"TwinCells"', '"DeadCellsCoop"')
  Invoke-Gate 'G6-seed-worker-product-missing' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) 'worker-product-name\s+TwinCells\.SteamWorker\.dll\s+no #US string equals'
  $stub = New-TinyDll (Join-Path $WorkDir 'stub-coop-pack') 'CoopPack' 'namespace CoopStub { public static class S { public static int V() => 1; } }'
  $w = New-WorkerCase 'dll-worker-asmref' ($WorkerOk + ' public static int X() => CoopStub.S.V();') @($stub)
  Invoke-Gate 'G6-seed-worker-assemblyref' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) 'worker-assembly-ref\s+CoopPack'
  $w = New-WorkerCase 'dll-worker-runtime' $WorkerOk @() 'public static class FrozenRoots { }'
  Invoke-Gate 'G6-seed-worker-pack-runtime' 1 'G6.ps1' @('-Dll', $w, '-RepoRoot', $base) 'worker-dll-pack-runtime\s+TwinCells\.SteamWorker\.dll\s+typedef FrozenRoots'
  # R7 in the worker sources: an old-name literal passes only as the full name of a TwinCells.dll type.
  $r = New-RepoCopy 'repo-worker-typename'
  New-Item -ItemType Directory -Force -Path (Join-Path $r 'src.SteamWorker') | Out-Null
  Set-Content -LiteralPath (Join-Path $r 'src.SteamWorker\Seeded.cs') -Encoding utf8 -Value 'static class WorkerSeed { const string Boot = "DeadCellsMultiplayerMod.ModEntry"; const string Parent = "TwinCells"; }'
  Invoke-Gate 'G6-worker-source-typename' 0 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'worker type-name literal\s+src\.SteamWorker/Seeded\.cs:1'
  $r = New-RepoCopy 'repo-worker-oldname'
  New-Item -ItemType Directory -Force -Path (Join-Path $r 'src.SteamWorker') | Out-Null
  Set-Content -LiteralPath (Join-Path $r 'src.SteamWorker\Seeded.cs') -Encoding utf8 -Value 'static class WorkerSeed { const string Boot = "DeadCellsMultiplayerMod.NoSuchType"; }'
  Invoke-Gate 'G6-seed-worker-source-oldname' 1 'G6.ps1' @('-Dll', $Dll, '-RepoRoot', $r) 'literal\s+src\.SteamWorker/Seeded\.cs:1\s+DeadCellsMultiplayerMod\.NoSuchType'

  # ---------- G8 seeds (all with parts 3-4 inputs, so only the seeded part can fail) ----------
  $list = Join-Path $WorkDir 'members-extra.txt'
  $lines = @([IO.File]::ReadAllLines((Join-Path $RepoRoot 'build\gameproxy-members.txt'))) + 'M dc.en.Hero::noSuchMethod():System.Void'
  [IO.File]::WriteAllLines($list, [string[]]$lines)
  Invoke-Gate 'G8-seed-member-list' 1 'G8.ps1' (@('-Dll', $Dll, '-MemberList', $list) + $g8Full)
  $list2 = Join-Path $WorkDir 'members-short.txt'
  [IO.File]::WriteAllLines($list2, [string[]]@([IO.File]::ReadAllLines((Join-Path $RepoRoot 'build\gameproxy-members.txt')) | Where-Object { $_ -notlike '*Hook_TitleScreen/orig_mainMenu::Invoke*' }))
  Invoke-Gate 'G8-seed-member-missing' 1 'G8.ps1' (@('-Dll', $Dll, '-MemberList', $list2) + $g8Full)
  # M1 B3c: the owner column is part of the list: a line moved from core to a module (core members would no longer block)
  $list3 = Join-Path $WorkDir 'members-owner.txt'
  $ownerLines = @([IO.File]::ReadAllLines((Join-Path $RepoRoot 'build\gameproxy-members.txt')))
  $ownerAt = [Array]::FindIndex([string[]]$ownerLines, [Predicate[string]]{ param($x) $x -like '*Hook_TitleScreen/orig_mainMenu::Invoke*' })
  if ($ownerAt -lt 0 -or -not $ownerLines[$ownerAt].EndsWith("`tcore")) { throw 'the mainMenu orig member line with owner core was not found' }
  $ownerLines[$ownerAt] = $ownerLines[$ownerAt].Substring(0, $ownerLines[$ownerAt].Length - 4) + 'Shrine'
  [IO.File]::WriteAllLines($list3, [string[]]$ownerLines)
  Invoke-Gate 'G8-seed-member-owner' 1 'G8.ps1' (@('-Dll', $Dll, '-MemberList', $list3) + $g8Full) '1\. member list: .* differences=2'

  # Embedded member list tampered (one byte of the resource changed): part 2.
  $d = New-DllCopy 'dll-resource'
  $bytes = [IO.File]::ReadAllBytes((Join-Path $d 'TwinCells.dll'))
  $at = Find-Bytes $bytes ([Text.Encoding]::UTF8.GetBytes("`nM dc.pr.Hook_TitleScreen/orig_mainMenu::Invoke"))
  if ($at -lt 0) { throw 'member line not found in the embedded resource' }
  $bytes[$at + 1] = [byte][char]'X'
  [IO.File]::WriteAllBytes((Join-Path $d 'TwinCells.dll'), $bytes)
  Invoke-Gate 'G8-seed-embedded-resource' 1 'G8.ps1' (@('-Dll', (Join-Path $d 'TwinCells.dll')) + $g8Full) '2\. embedded list: DIFFERS'

  # Runtime GameProxy without a listed member (method "mainMenu" renamed in a copy): part 3.
  $gpDir = Join-Path $WorkDir 'gameproxy-renamed'; New-Item -ItemType Directory -Path $gpDir | Out-Null
  $gp2 = Join-Path $gpDir 'GameProxy.dll'; Copy-Item -LiteralPath $GameProxy -Destination $gp2
  Set-StringHeapEntry $gp2 'mainMenu' 'mainMenX' 'MethodDef'
  Invoke-Gate 'G8-seed-runtime-member' 1 'G8.ps1' @('-Dll', $Dll, '-GameProxy', $gp2, '-RefDir', $RefDir, '-HlbootDat', $HlbootDat, '-HostDir', $HostDir) '3\. member check.*missing=[1-9]'

  # Another file as hlboot.dat: part 4a. A host folder with ModCore.dll only (generators missing): part 4b.
  Invoke-Gate 'G8-seed-hlboot' 1 'G8.ps1' @('-Dll', $Dll, '-GameProxy', $GameProxy, '-RefDir', $RefDir, '-HlbootDat', (Join-Path (Split-Path $Dll -Parent) 'modinfo.json'), '-HostDir', $HostDir) '4a\. hlboot: .*FAIL'
  $host2 = Join-Path $WorkDir 'host-no-generators'; New-Item -ItemType Directory -Path $host2 | Out-Null
  Copy-Item -LiteralPath (Join-Path $HostDir 'ModCore.dll') -Destination $host2
  Invoke-Gate 'G8-seed-generators' 1 'G8.ps1' @('-Dll', $Dll, '-GameProxy', $GameProxy, '-RefDir', $RefDir, '-HlbootDat', $HlbootDat, '-HostDir', $host2) '4b\. DCCM: .*FAIL'

  # Review R3-F2: without the part 3-4 inputs G8 is an error, and with -BuildTimeOnly it is PARTIAL, never PASS.
  Invoke-Gate 'G8-missing-inputs' 2 'G8.ps1' @('-Dll', $Dll) 'missing -GameProxy'
  Invoke-Gate 'G8-build-time-only' 0 'G8.ps1' @('-Dll', $Dll, '-BuildTimeOnly') '^G8: PARTIAL'

  # ---------- G-IL seeds ----------
  $al = Join-Path $WorkDir 'il-allowlist-short.txt'
  [IO.File]::WriteAllLines($al, [string[]]@([IO.File]::ReadAllLines((Join-Path $GateDir 'il-allowlist.txt')) | Where-Object { $_ -notlike 'method-changed*ModEntry::Initialize*' }))
  Invoke-Gate 'G-IL-seed-allowlist-entry' 1 'G-IL.ps1' (GilArgs $Dll 'gil-seed' $al)

  # ---------- G-IL -Scope legacy and G-PARITY (M1 B1 fixes: the per-batch gates of migration design 4.1 can fail) ----------
  Invoke-Gate 'G-IL-legacy-baseline' 0 'G-IL.ps1' (GilLegacyArgs $Dll 'gil-legacy-baseline' $null) '^G-IL: PASS legacy '
  # a legacy type without its type-origin row: neither declared nor compiler-made, so the scope fails
  $to = Join-Path $WorkDir 'type-origin-no-modentry.tsv'
  [IO.File]::WriteAllLines($to, [string[]]@([IO.File]::ReadAllLines((Join-Path $BuildOut 'type-origin.tsv')) | Where-Object { $_ -cne "DeadCellsMultiplayerMod.ModEntry`tlegacy" }))
  if (@([IO.File]::ReadAllLines($to)).Count -ne @([IO.File]::ReadAllLines((Join-Path $BuildOut 'type-origin.tsv'))).Count - 1) { throw 'the ModEntry row of type-origin.tsv was not found' }
  Invoke-Gate 'G-IL-legacy-seed-type-without-origin' 1 'G-IL.ps1' (GilLegacyArgs $Dll 'gil-legacy-no-origin' $to) 'type without origin .*: DeadCellsMultiplayerMod\.ModEntry' (Join-Path $WorkDir 'gil-legacy-no-origin\G-IL-legacy.txt')
  $gp = New-BuildFolderCopy 'gparity-baseline'
  # M1 B4a: exit 0 is the PASS verdict; the worker half passes with the reviewed rows of build/gates/parity-worker.txt
  # B11 LOW removes the sleep callback. See the four reviewed changes in parity-worker.txt. NET13 STEAMEXIT changes ActiveAppId.
  Invoke-Gate 'G-PARITY-baseline' 0 'G-PARITY.ps1' (GParityArgs $gp 'gparity-baseline-report') '^G-PARITY worker: PASS anchor=3D574B49 methods=175/175 identical=163 entries=18 identity=3 manual=15 unexplained=0 mismatch=0 unused=0$'
  # a src type relabelled as a part: the part's R-opt types are missing and the type is new, so parts=1 fails
  $gp = New-BuildFolderCopy 'gparity-type-as-part'
  # M1 B5a: parts 1, 2, 14 and 18 are built, so the type is relabelled into the unbuilt part 03 (parts=5). M1 B5b: parts 3
  # and 5 are built too, so the unbuilt part 04 (parts=7). M1 B6a: parts 4, 6, 8, 9 are built too, so the unbuilt part 07
  # (parts=11). M1 B6b: parts 11, 12, 13, 15 are built too, so the unbuilt part 07 makes parts=15. M1 B7a: parts 21-24 are
  # built too (parts=19). M1 B7b: parts 26, 27, 29 too (parts=22). M1 B8a: parts 7 and 10 are built too, so the type is
  # relabelled into the unbuilt part 20 (Opt, B11's; parts=26 from B8b, 28 from B9a, 29 from B9b, 30 from B10a). M1 B11a: part 20
  # is built too (parts=30): the relabelled type is a part-20 type R-opt does not have, so the part fails as unexplained
  Set-TextOnce (Join-Path $gp 'type-origin.tsv') "TwinCells.Startup.LegacyGuard`tsrc" "TwinCells.Startup.LegacyGuard`tparts/20-Opt"
  Invoke-Gate 'G-PARITY-seed-type-as-part' 1 'G-PARITY.ps1' (GParityArgs $gp 'gparity-type-as-part-report') '^G-PARITY: FAIL parts=31 '
  # M1 B4a (the worker half; B1-B3 had a placeholder FAIL here): a build.json that names a worker whose DLL is missing
  $gp = New-BuildFolderCopy 'gparity-worker'
  Remove-Item -LiteralPath (Join-Path $gp 'mod\TwinCells\TwinCells.SteamWorker.dll')
  Invoke-Gate 'G-PARITY-seed-worker' 1 'G-PARITY.ps1' (GParityArgs $gp 'gparity-worker-report') '^G-PARITY worker: FAIL build\.json names a worker, but .*TwinCells\.SteamWorker\.dll is missing'
  # the Alpha2 worker 3D574B49 itself in the built worker's place (build.json pin moved with it): its identity rows and the
  # MANUAL rows' hashes no longer match, and the verdict line carries the worker flag
  $gp = New-BuildFolderCopy 'gparity-worker-anchor'
  $wAnchorSrc = Join-Path ([string]$local['ParityPackBuild']) 'CoopSteamInviteWorker.dll'
  Copy-Item -LiteralPath $wAnchorSrc -Destination (Join-Path $gp 'mod\TwinCells\TwinCells.SteamWorker.dll') -Force
  $wBj = Join-Path $gp 'build.json'; $wSha = (Get-FileHash -LiteralPath (Join-Path $gp 'mod\TwinCells\TwinCells.SteamWorker.dll') -Algorithm SHA256).Hash
  [IO.File]::WriteAllText($wBj, [regex]::Replace([IO.File]::ReadAllText($wBj), '("assembly":\s*"TwinCells\.SteamWorker\.dll",\s*"sha256":\s*")[0-9A-F]{64}"', "`${1}$wSha`""), [Text.UTF8Encoding]::new($false))
  # M1 B5a: parts=4 with the 32 reviewed structural rows of parts 1, 2, 14. M1 B5b: parts=6 with the 80 rows of parts 1, 2,
  # 3, 5, 14. M1 B6a: parts=10 with the 93 rows of parts 1-6, 8, 9, 14. M1 B6b: parts=14 with the 111 rows (+ parts 11, 12, 13, 15).
  # M1 B7a: parts=18 with the 242 rows (+ parts 21-24 and part 4's gate conversion, gap G6-B7-3). M1 B7b: parts=21 with the
  # 325 rows (+ parts 26, 27, 29). M1 B10a: parts=29 with the 634 rows (+ part 19). M1 B10b: 645 rows (+ the 11 rows of the typed CSF access).
  # PT3R fix 2 adds the atomic part 19 world pin to the 731 M1 rows.
  # M2 NET-mob smooth 2 adds the field-removed row for PlayerTint.RenderHookRemoved (INT merge 5: 811 + 1 rows).
  # M2 PAIR adds the two reviewed LobbyUiView rows (INT merge 6: 812 + 2 rows).
  # INT8 merge 4 combines the 821 session, crash and loadsync rows with six part 23 audit rows.
  # INT8 and STORY add the audited fixes and the part 19 ticket accessor.
  # M2 crash fix 2 Q2 seed adds three part 19 rows (BeginGeneratedRouteGraph, PinGeneratedChildSeed, ChildSeedPinned).
  # M2 BETA1 B0 combines them: the 834 INT8/STORY rows + the three Q2 seed rows = 837.
  # M2 BETA1 B1 adds the 27 rows of m2-sl5 ff22a20 (difficulty lobby part 10 rows and the part 19 TryReadLootEpoch row): 837 + 27 = 864.
  # The count stays a measured literal (m2-sl5 derived it from the file instead; B1 keeps the stricter pin).
  # m2-dualsense c43b659 adds 14 rows to the 731 M1 rows (745; part 27's DualSense rows, including the live fix 3
  # gameplay-input snapshot row). M2 BETA1 B2 combines them: 864 + 14 = 878.
  # BETA1 B8: 889 used rows, including nine explicit part 10 status/layout changes.
  # BETA1 B13 adds six reviewed part 19 checkpoint-activation rows to B11's 896.
  # B16 and SL5 use 909 rows. Story adds 68 distinct keys. DualSense adds three keys (PumpElevators already counted) for 980. C3d adds eight local structs and four branch entries, replacing one previous Decide key (net +11, total 991).
  # Beta 1.1 adds 11 STALL and 18 LOW keys. WORLD only changes existing entries.
  # INT5 includes 37 more rows since INT2 (07 +6, 19 +21, 26 +3, 30 +7).
  # INT6 added five entries. GC2's part 07 receiver replaces four rows with nine (1062 + 5).
  # M2 CoopGuide adds eight guide types (including compiler helpers) and one part 19 query.
  # M3A adds the guide scope enum. M3B pins the emitted marker and persistence closure types.
  # NET13 B07 adds six Diag entries and one Frame entry to the 1260 reviewed rows.
  # NET13 B19 and FIX33 add two part 19 methods, bringing the reviewed list to 1269.
  # NET13 B30 (LiftMethodOwner), FIX20 (WaitForManifestBindings) and FIX23 (BeforeRouteSub, BeginWireRebuild,
  # FlushGuestBranchHits) add five rows, bringing the reviewed list to 1274; NET13 B26 adds 18 (parts 14 and 20) and B24 7 (part 19), 1299.
  # NET13 B27 adds SendWireFanout and B25 101 rows (all part 19), bringing the count to 1401. B29 adds 13 rows for tint and cinematic routing (1414); FIXCINE adds the part 19 facing type and event field (1416); B50 adds 6 for the reader decode (1422); B31 adds 3 tint rows (1425). B54 adds 43 net ticket rows (1468). HOT1 (7 rows, separate rooms) brings the merged list to 1476. AUD1 (2 rows, join leases) brings the merged list to 1478. B59 (41 rows, lift requests) brings the merged list to 1519. B55 (11 rows, MOBMOVE2) brings the merged list to 1530. AUD4 (7 rows, restored rooms and level counter) brings the merged list to 1537. LIFTA brings the merged list to 1556. UIA brings the merged list to 1676. B56B brings the merged list to 1757. XFIXB (76 rows, enemies of a room without the host) brings the merged list to 1834. GAMEFIXA brings the merged list to 1835. GAMEFIXD brings the merged list to 1879. XFIX2A brings the merged list to 1883. XFIX4 brings the merged list to 1886.
  # The last NET13 jobs bring the list to 1905.
  Invoke-Gate 'G-PARITY-seed-worker-anchor' 1 'G-PARITY.ps1' (GParityArgs $gp 'gparity-worker-anchor-report') '^G-PARITY: FAIL parts=31 unexplained=0 allowlist=1905 unused=0 worker=fail$'
  # an honest edit of the built worker: one #US character of the simple name ("TwinCells" -> "TwinCellz", pin moved)
  $gp = New-BuildFolderCopy 'gparity-worker-edit'
  $wDll = Join-Path $gp 'mod\TwinCells\TwinCells.SteamWorker.dll'
  Set-UserStringStart $wDll 'TwinCells' 'TwinCellz'
  $wSha = (Get-FileHash -LiteralPath $wDll -Algorithm SHA256).Hash
  [IO.File]::WriteAllText((Join-Path $gp 'build.json'), [regex]::Replace([IO.File]::ReadAllText((Join-Path $gp 'build.json')), '("assembly":\s*"TwinCells\.SteamWorker\.dll",\s*"sha256":\s*")[0-9A-F]{64}"', "`${1}$wSha`""), [Text.UTF8Encoding]::new($false))
  Invoke-Gate 'G-PARITY-seed-worker-edit' 1 'G-PARITY.ps1' (GParityArgs $gp 'gparity-worker-edit-report') '^G-PARITY worker: FAIL .* mismatch=1 unused=0$'
  # the reviewed worker list: a row missing, a hash changed, an extra row, IDENTITY on a MANUAL row
  $gp = New-BuildFolderCopy 'gparity-worker-list'
  $wl = [IO.File]::ReadAllLines((Join-Path $GateDir 'parity-worker.txt'))
  $wlBind = @($wl | Where-Object { $_ -like "method-changed`tCoopSteamPresenceProposal.SteamInviteRuntime::Bind|*" })
  if ($wlBind.Count -ne 1) { throw 'the Bind row of parity-worker.txt was not found' }
  $wlNoBind = Join-Path $WorkDir 'parity-worker-no-bind.txt'; [IO.File]::WriteAllLines($wlNoBind, [string[]]@($wl | Where-Object { $_ -cne $wlBind[0] }))
  Invoke-Gate 'G-PARITY-seed-worker-row-missing' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-worker-nobind-report') + @('-WorkerList', $wlNoBind)) '^G-PARITY worker: FAIL .* unexplained=1 mismatch=0 unused=0$'
  $c = $wlBind[0].Split("`t"); $c[2] = '0000000000000000'
  $wlHash = Join-Path $WorkDir 'parity-worker-hash.txt'; [IO.File]::WriteAllLines($wlHash, [string[]]@($wl | ForEach-Object { if ($_ -ceq $wlBind[0]) { $c -join "`t" } else { $_ } }))
  Invoke-Gate 'G-PARITY-seed-worker-hash' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-worker-hash-report') + @('-WorkerList', $wlHash)) '^G-PARITY worker: FAIL .* unexplained=0 mismatch=1 unused=0$'
  $wlExtra = Join-Path $WorkDir 'parity-worker-extra.txt'; [IO.File]::WriteAllLines($wlExtra, [string[]](@($wl) + "method-changed`tCoopSteamPresenceProposal.SteamInviteRuntime::Tick|Void()`t0000000000000000`t0000000000000000`tMANUAL`tseeded: a row no difference uses"))
  Invoke-Gate 'G-PARITY-seed-worker-unused' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-worker-extra-report') + @('-WorkerList', $wlExtra)) '^G-PARITY worker: FAIL .* unexplained=0 mismatch=0 unused=1$'
  $c = $wlBind[0].Split("`t"); $c[4] = 'IDENTITY'
  $wlIdent = Join-Path $WorkDir 'parity-worker-identity.txt'; [IO.File]::WriteAllLines($wlIdent, [string[]]@($wl | ForEach-Object { if ($_ -ceq $wlBind[0]) { $c -join "`t" } else { $_ } }))
  Invoke-Gate 'G-PARITY-seed-worker-identity' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-worker-identity-report') + @('-WorkerList', $wlIdent)) '^G-PARITY worker: FAIL .* errors=1$'
  # M1 B1 review round 3: the reviewed lists are required and checked even with no part (a row without its source, and a
  # HookHub member the tools cannot extract, make the gate fail)
  $gp = New-BuildFolderCopy 'gparity-rules'
  $rules = Join-Path $WorkDir 'parity-rules-seeded.tsv'
  [IO.File]::WriteAllLines($rules, [string[]](@([IO.File]::ReadAllLines((Join-Path $GateDir 'parity-rules.tsv'))) + "pin-member`tEvil::Hash`t-`t-"))
  Invoke-Gate 'G-PARITY-seed-rules-unsourced' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-rules-report') + @('-Rules', $rules)) 'ERROR parity-rules\.tsv:\d+: a reviewed row names its source'
  $hub = Join-Path $WorkDir 'hookhub-api-seeded.tsv'
  [IO.File]::WriteAllLines($hub, [string[]](@([IO.File]::ReadAllLines((Join-Path (Split-Path $GateDir -Parent) 'hookhub-api.tsv'))) + "Add`tinstall-native`tseeded"))
  Invoke-Gate 'G-PARITY-seed-hookhub-add' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-hub-report') + @('-HookHubApi', $hub)) 'ERROR hookhub-api\.tsv:\d+: HookHub\.Add is not a install-native member'
  # M1 B1 review round 4: a list error is counted on the FAIL verdict line (the PASS grammar is unchanged). M1 B10a: parts=29, 634 rows; M1 B10b: 645 rows;
  # PT3R fix 9 adds the first-level exception to the join lease in part 19.
  # INT merge 6 combines the 812 INT5 rows and the two PAIR LobbyUiView changes.
  # One invalid rule adds one list error. All reviewed product rows remain accounted for: at M2 BETA1 B0 the 834 INT8/STORY
  # rows + the three Q2 seed rows of crash fix 2 = 837; M2 BETA1 B1 adds the 27 m2-sl5 rows = 864; M2 BETA1 B2 adds the
  # 14 m2-dualsense rows (731 + 14 = 745 on that line) = 878.
  # NET13 B19, FIX33, B30, FIX20, FIX23, B26, B24, B27 and B25 raise the list to 1401. B29 adds 13, FIXCINE 2 and B50 6 (1422); B31 adds 3 tint rows (1425). B54 adds 43 net ticket rows (1468). HOT1 (7 rows, separate rooms) brings the merged list to 1476. AUD1 (2 rows, join leases) brings the merged list to 1478. B59 (41 rows, lift requests) brings the merged list to 1519. B55 (11 rows, MOBMOVE2) brings the merged list to 1530. AUD4 (7 rows, restored rooms and level counter) brings the merged list to 1537. LIFTA brings the merged list to 1556. UIA brings the merged list to 1676. B56B brings the merged list to 1757. XFIXB (76 rows, enemies of a room without the host) brings the merged list to 1834. GAMEFIXA brings the merged list to 1835. GAMEFIXD brings the merged list to 1879. XFIX2A brings the merged list to 1883. XFIX4 brings the merged list to 1886. The invalid rule still adds one error.
  # The last NET13 jobs bring the list to 1905.
  Invoke-Gate 'G-PARITY-seed-errors-count' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-errors-report') + @('-Rules', $rules)) '^G-PARITY: FAIL parts=31 unexplained=0 allowlist=1905 unused=0 errors=1$'
  # M1 B9b (gap G-B9-1 of offline verification): part 25's ShrineNames reads part 16's receipt list and Receipt.ReplicaPointer typed
  # through the two REFL bindings of parity-sigmap.tsv (cached FieldInfo fields of SRC); without the ShrineReplicaPointer row, or with
  # it naming another member of Receipt, REFL does not explain the read
  $sm = [IO.File]::ReadAllLines((Join-Path $GateDir 'parity-sigmap.tsv'))
  $smRow = @($sm | Where-Object { $_ -like "25`tREFL`tDeathSoundPatch::ShrineReplicaPointer:*" })
  if ($smRow.Count -ne 1) { throw 'the ShrineReplicaPointer REFL row of parity-sigmap.tsv was not found' }
  $smDrop = Join-Path $WorkDir 'parity-sigmap-refl-dropped.tsv'; [IO.File]::WriteAllLines($smDrop, [string[]]@($sm | Where-Object { $_ -cne $smRow[0] }))
  $gp = New-BuildFolderCopy 'gparity-refl-binding'
  Invoke-Gate 'G-PARITY-seed-refl-binding-dropped' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-refl-dropped-report') + @('-SigMap', $smDrop)) 'UNEXPLAINED method-changed\tDeathSoundPatch::ShrineNames' (Join-Path $WorkDir 'gparity-refl-dropped-report\G-PARITY.txt')
  $c = $smRow[0].Split("`t"); $c[3] = 'ShrineLateDeathPatch/Receipt::NativePointer'
  $smOther = Join-Path $WorkDir 'parity-sigmap-refl-other.tsv'; [IO.File]::WriteAllLines($smOther, [string[]]@($sm | ForEach-Object { if ($_ -ceq $smRow[0]) { $c -join "`t" } else { $_ } }))
  Invoke-Gate 'G-PARITY-seed-refl-binding-other' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-refl-other-report') + @('-SigMap', $smOther)) 'UNEXPLAINED method-changed\tDeathSoundPatch::ShrineNames' (Join-Path $WorkDir 'gparity-refl-other-report\G-PARITY.txt')
  # M1 B10b (gaps G-B9-1 / G9-B10-6): part 16 calls CoopSyncFixes' EliteHasNativeFault typed through the REFL binding of its cached
  # MethodInfo NativeFault; without the row, or with it naming another CSF member (DeadOnClient), REFL does not explain NativeReady
  $nfRow = @($sm | Where-Object { $_ -like "16`tREFL`tShrineLateDeathPatch::NativeFault:*" })
  if ($nfRow.Count -ne 1) { throw 'the NativeFault REFL row of parity-sigmap.tsv was not found' }
  $nfDrop = Join-Path $WorkDir 'parity-sigmap-refl-nativefault-dropped.tsv'; [IO.File]::WriteAllLines($nfDrop, [string[]]@($sm | Where-Object { $_ -cne $nfRow[0] }))
  Invoke-Gate 'G-PARITY-seed-refl-nativefault-dropped' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-refl-nf-dropped-report') + @('-SigMap', $nfDrop)) 'UNEXPLAINED method-changed\tShrineLateDeathPatch::NativeReady' (Join-Path $WorkDir 'gparity-refl-nf-dropped-report\G-PARITY.txt')
  $c = $nfRow[0].Split("`t"); $c[3] = 'CoopSyncFixes::DeadOnClient'
  $nfOther = Join-Path $WorkDir 'parity-sigmap-refl-nativefault-other.tsv'; [IO.File]::WriteAllLines($nfOther, [string[]]@($sm | ForEach-Object { if ($_ -ceq $nfRow[0]) { $c -join "`t" } else { $_ } }))
  Invoke-Gate 'G-PARITY-seed-refl-nativefault-other' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-refl-nf-other-report') + @('-SigMap', $nfOther)) 'UNEXPLAINED method-changed\tShrineLateDeathPatch::NativeReady' (Join-Path $WorkDir 'gparity-refl-nf-other-report\G-PARITY.txt')
  # M1 B11b (B11pre-14 / B11a-14: seeds for part 20's new parity rows): without the reviewed MANUAL row of R13 (OptClient::PatchName,
  # the method identity in place of SRC's IL length 74) the R13 hunk is unexplained; without the gate-sink row OptFaultGate ->
  # OptCore::GateSink (gap G2-B11-1's reviewed Sink form) GATE no longer explains part 20's converted gates
  $al20 = [IO.File]::ReadAllLines((Join-Path $GateDir 'parity-allowlist.txt'))
  $pnRow = @($al20 | Where-Object { $_ -like "method-changed`tOptClient::PatchName|String(HarmonyLib.Patch)`t*" })
  if ($pnRow.Count -ne 1) { throw 'the OptClient::PatchName row of parity-allowlist.txt was not found' }
  $alNoPn = Join-Path $WorkDir 'parity-allowlist-no-patchname.txt'; [IO.File]::WriteAllLines($alNoPn, [string[]]@($al20 | Where-Object { $_ -cne $pnRow[0] }))
  $gp = New-BuildFolderCopy 'gparity-opt-rows'
  Invoke-Gate 'G-PARITY-seed-opt-r13-row' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-opt-r13-report') + @('-Allowlist', $alNoPn)) 'UNEXPLAINED method-changed\tOptClient::PatchName\|String\(HarmonyLib\.Patch\)' (Join-Path $WorkDir 'gparity-opt-r13-report\G-PARITY.txt')
  $pr20 = [IO.File]::ReadAllLines((Join-Path $GateDir 'parity-rules.tsv'))
  $sinkRow = @($pr20 | Where-Object { $_ -like "gate-sink`tOptFaultGate`tOptCore::GateSink`t*" })
  if ($sinkRow.Count -ne 1) { throw 'the OptFaultGate gate-sink row of parity-rules.tsv was not found' }
  $rulesNoSink = Join-Path $WorkDir 'parity-rules-no-optsink.tsv'; [IO.File]::WriteAllLines($rulesNoSink, [string[]]@($pr20 | Where-Object { $_ -cne $sinkRow[0] }))
  Invoke-Gate 'G-PARITY-seed-opt-gate-sink-row' 1 'G-PARITY.ps1' ((GParityArgs $gp 'gparity-opt-sink-report') + @('-Rules', $rulesNoSink)) '^G-PARITY 20 CoopOpt: .* unexplained=[1-9]'
  # M1 B5a (gap G4-B5-3, B4 review R1-F10 mutant m21): parts/order.tsv's SRC column of an edited row one hex digit off (the
  # copy's own G-PARITY.ps1 reads the copy's parts/order.tsv; the real build) fails on that row; the baseline above is the
  # control. A deleted row with another file's hash fails the same way.
  foreach ($oc in @(@('gparity-order-src-edited', '(?m)(?<=^4\t02-DeadCamera\tDeadCameraPatch\.cs\t1D8544A55ED56A254769E4653FD7C9623CB539D809BCC567C2ABC7DAF9DA978)9(?=\tedited)', 'A',
                      'ERROR parts/order\.tsv:\d+: parts/02-DeadCamera/DeadCameraPatch\.cs \(edited\) has SRC SHA-256 1D8544A5[0-9A-F]{55}A, the SRC file''s is 1D8544A5'),
                    @('gparity-order-src-deleted', '(?m)(?<=^5\t02-DeadCamera\tDeadCameraProxyFingerprint\.cs\t)166498CC[0-9A-F]{56}(?=\tdeleted)', '1D8544A55ED56A254769E4653FD7C9623CB539D809BCC567C2ABC7DAF9DA9789',
                      'ERROR parts/order\.tsv:\d+: parts/02-DeadCamera/DeadCameraProxyFingerprint\.cs \(deleted\) has SRC SHA-256 1D8544A5[0-9A-F]{56}, the SRC file''s is 166498CC'))) {
    $s = New-SeededCopy $oc[0] @(@{ file = 'parts\order.tsv'; pattern = $oc[1]; replacement = $oc[2] }) @() -NoBuild
    $ga = (GParityArgs (New-BuildFolderCopy "$($oc[0])-build") "$($oc[0])-report") + @('-PackBuild', $local['ParityPackBuild'], '-BaseDll', $local['ParityBase'])
    if (-not $ParityCache -and $local['ParityCache']) { $ga += @('-CacheRoot', $local['ParityCache']) }
    if (-not $RefDir -and $local['RefDir']) { $ga += @('-RefDir', $local['RefDir']) }
    if (-not $ReleaseDll -and $local['ReleaseDll']) { $ga += @('-ReleaseDll', $local['ReleaseDll']) }
    $log = Join-Path $WorkDir "$($oc[0]).log"
    & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G-PARITY.ps1') @ga *> $log
    $code = $LASTEXITCODE
    $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern $oc[3] -Quiet)
    $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^(G-PARITY: |ERROR parts/order)' } | Select-Object -Last 2) -join ' / '
    $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f $oc[0], 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
    if (-not $ok) { $bad++ }
  }

  # ---------- G-IL -Scope legacy, fail closed (M1 B1 review round 4) ----------
  # deleting the type-added rows of a pinned src/ type no longer unpins it: the type becomes an off-list difference
  $alNoGate = Join-Path $WorkDir 'il-allowlist-legacy-no-startupgate.txt'
  $alAll = [IO.File]::ReadAllLines((Join-Path $GateDir 'il-allowlist-legacy.txt'))
  $alKept = @($alAll | Where-Object { $_ -notmatch "^type-added`tTwinCells\.Startup\.StartupGate(/|`t)" })
  if ($alAll.Count - $alKept.Count -ne 3) { throw "the 3 StartupGate rows of il-allowlist-legacy.txt were not found ($($alAll.Count - $alKept.Count))" }
  [IO.File]::WriteAllLines($alNoGate, [string[]]$alKept)
  Invoke-Gate 'G-IL-legacy-seed-row-deletion' 1 'G-IL.ps1' ((GilLegacyArgs $Dll 'gil-legacy-rowdel' $null) + @('-Allowlist', $alNoGate)) '^## differences not on the allowlist \([1-9]' (Join-Path $WorkDir 'gil-legacy-rowdel\G-IL-legacy.txt')
  # an exemption may name a top-level TwinCells.* src/ type of the build only
  $exBad = Join-Path $WorkDir 'il-legacy-src-exempt-system.txt'
  [IO.File]::WriteAllLines($exBad, [string[]]@("System.Buffers.Binary.BinaryPrimitives`tseeded: a shadow of a framework type"))
  Invoke-Gate 'G-IL-legacy-seed-exempt-system' 1 'G-IL.ps1' ((GilLegacyArgs $Dll 'gil-legacy-exempt-system' $null) + @('-SrcExempt', $exBad)) 'only a top-level TwinCells\.\* type may be exempted' (Join-Path $WorkDir 'gil-legacy-exempt-system\G-IL-legacy.txt')
  $exUnused = Join-Path $WorkDir 'il-legacy-src-exempt-unused.txt'
  [IO.File]::WriteAllLines($exUnused, [string[]]@("TwinCells.Seeded.Absent`tseeded"))
  Invoke-Gate 'G-IL-legacy-seed-exempt-unused' 1 'G-IL.ps1' ((GilLegacyArgs $Dll 'gil-legacy-exempt-unused' $null) + @('-SrcExempt', $exUnused)) 'is no src/ type of this build \(unused exemption\)' (Join-Path $WorkDir 'gil-legacy-exempt-unused\G-IL-legacy.txt')

  # ---------- G1c (M1 B1 review round 4: the compare set of B1R3-21 can fail) ----------
  # two copies of the given build folder compared with -CompareOnly: identical copies pass; a per-build value planted in
  # one copy of each build fact fails with its DIFF line (a G1c that dropped the file from its compare set would pass)
  function New-G1cPair([string]$label) {
    $pair = @((Join-Path $WorkDir "$label-a"), (Join-Path $WorkDir "$label-b"))
    foreach ($d in $pair) { New-Item -ItemType Directory -Path $d | Out-Null; Copy-Item -Path (Join-Path $BuildOut '*') -Destination $d -Recurse }
    , $pair
  }
  $null = New-G1cPair 'g1c-base'
  # M1 B4a: 10 files with the worker (6 in mod/TwinCells, 3 build facts, build.json). M1 B12a (gap G4-B12-4): 11, the worker
  # check is one more compared item
  Invoke-Gate 'G1c-baseline' 0 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', 'g1c-base', '-CompareOnly') '^G1c: PASS files=11 identical=11$'
  foreach ($f in 'diagnostics.txt', 'parts-pass.json', 'type-origin.tsv', 'mod\TwinCells\TwinCells.SteamWorker.dll') {
    $label = 'g1c-' + [IO.Path]::GetFileNameWithoutExtension($f).Replace('.', '-')
    $pair = New-G1cPair $label
    [IO.File]::AppendAllText((Join-Path $pair[1] $f), "planted per-build value $([Guid]::NewGuid().ToString('N'))`n")
    Invoke-Gate "G1c-seed-$([IO.Path]::GetFileName($f))" 1 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', $label, '-CompareOnly') ('^DIFF  ' + [regex]::Escape($f) + '  ')
  }
  # M1 B4a: the worker is a required file: missing in one build, missing in both, its build.json pin changed in both,
  # modinfo.json listing it second in both
  $pair = New-G1cPair 'g1c-worker-one'
  Remove-Item -LiteralPath (Join-Path $pair[1] 'mod\TwinCells\TwinCells.SteamWorker.dll')
  Invoke-Gate 'G1c-seed-worker-one-missing' 1 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', 'g1c-worker-one', '-CompareOnly') '^DIFF  mod\\TwinCells\\TwinCells\.SteamWorker\.dll  present in only one build'
  $pair = New-G1cPair 'g1c-worker-both'
  foreach ($d in $pair) { Remove-Item -LiteralPath (Join-Path $d 'mod\TwinCells\TwinCells.SteamWorker.dll') }
  Invoke-Gate 'G1c-seed-worker-both-missing' 1 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', 'g1c-worker-both', '-CompareOnly') '^DIFF  worker of g1c-worker-both-a: src\.SteamWorker/ has sources, but mod\\TwinCells\\TwinCells\.SteamWorker\.dll is missing'
  $pair = New-G1cPair 'g1c-worker-pin'
  foreach ($d in $pair) { $bjp = Join-Path $d 'build.json'; [IO.File]::WriteAllText($bjp, [regex]::Replace([IO.File]::ReadAllText($bjp), '("assembly":\s*"TwinCells\.SteamWorker\.dll",\s*"sha256":\s*")[0-9A-F]{64}"', "`${1}$('0' * 64)`""), [Text.UTF8Encoding]::new($false)) }
  Invoke-Gate 'G1c-seed-worker-pin' 1 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', 'g1c-worker-pin', '-CompareOnly') '^DIFF  worker of g1c-worker-pin-a: .* differs from its build\.json pin'
  $pair = New-G1cPair 'g1c-worker-order'
  foreach ($d in $pair) {
    $mip = Join-Path $d 'mod\TwinCells\modinfo.json'; $mit = [IO.File]::ReadAllText($mip)
    $mis = [regex]::Replace($mit, '"TwinCells\.SteamWorker\.dll",(\s*)"TwinCells\.dll"', '"TwinCells.dll",$1"TwinCells.SteamWorker.dll"')
    if ($mis -ceq $mit) { throw 'the modinfo.json assemblies of the build were not swapped' }
    [IO.File]::WriteAllText($mip, $mis, [Text.UTF8Encoding]::new($false))
  }
  Invoke-Gate 'G1c-seed-worker-modinfo-order' 1 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', 'g1c-worker-order', '-CompareOnly') '^DIFF  worker of g1c-worker-order-a: modinfo\.json does not list TwinCells\.SteamWorker\.dll first'
  # M1 B12a (gap G4-B12-4, the B4 verifier's c3 and c5): a failed worker check is a compared item that is not identical, and the
  # "G1c worker:" line is printed only when the check passed (both builds' problems are differences: 2)
  foreach ($wc in @(@('G1c-seed-worker-pin', 'g1c-worker-pin'), @('G1c-seed-worker-modinfo-order', 'g1c-worker-order'))) {
    Invoke-Gate "$($wc[0])-counts" 1 'G1c.ps1' @('-OutRoot', $WorkDir, '-Label', $wc[1], '-CompareOnly') '^G1c: FAIL files=11 identical=10 differences=2$'
    $wl = @(Select-String -LiteralPath (Join-Path $WorkDir "$($wc[0])-counts.log") -Pattern '^G1c worker: ')
    $results.Add(("{0,-34} expected no 'G1c worker:' line: {1}   [{2}]" -f "$($wc[0])-no-worker-line", $(if ($wl.Count -eq 0) { 'OK' } else { 'UNEXPECTED' }), (@($wl | ForEach-Object Line) -join ' / ')))
    if ($wl.Count -ne 0) { $bad++ }
  }

  # ---------- G11 (B1c skeleton, completed in B2c): switch table, launcher survival, contract literals ----------
  # The real pinned launcher and Run-FreshCache.ps1 (read only); planted launchers and fresh-cache scripts are edited
  # copies in the work folder, passed with their own SHA-256 (the pins are parameters of G11.ps1).
  $Launcher = [IO.Path]::GetFullPath($Launcher)
  if (-not $FreshCache) { $FreshCache = Join-Path (Split-Path (Split-Path (Split-Path $Launcher -Parent) -Parent) -Parent) 'fresh\Run-FreshCache.ps1' }
  $g11 = @('-Launcher', $Launcher, '-FreshCache', $FreshCache)
  $typeOriginReal = Join-Path $BuildOut 'type-origin.tsv'
  $litReal = Join-Path $RepoRoot 'build\contract-literals.txt'
  $litHeader = @([IO.File]::ReadAllLines($litReal) | Where-Object { $_.StartsWith('#') })
  $litData = @([IO.File]::ReadAllLines($litReal) | Where-Object { $_ -and -not $_.StartsWith('#') })
  $litExcl = @($litData | Where-Object { $_.StartsWith("excluded`t") })
  function New-G11File([string]$name, [string[]]$lines) { $p = Join-Path $WorkDir $name; [IO.File]::WriteAllLines($p, [string[]]$lines); $p }
  # a planted copy of a pinned script: one ordinal replacement that must match exactly once; returns (path, SHA-256)
  function New-PlantedCopy([string]$from, [string]$name, [string]$old, [string]$new) {
    $text = [IO.File]::ReadAllText($from)
    $n = ([regex]::Matches($text, [regex]::Escape($old))).Count
    if ($n -ne 1) { throw "planted copy $name`: '$old' found $n times in $from" }
    $p = Join-Path $WorkDir $name
    [IO.File]::WriteAllText($p, $text.Replace($old, $new), [Text.UTF8Encoding]::new($false))
    , @($p, (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash)
  }
  # self-test inputs for the stand-in switch tables (G11 then says PARTIAL): no contract literal but the reviewed
  # exclusions, and the launcher expectation of the $SwitchOk names (the block clears the two row-18 names)
  $litEmpty = New-G11File 'g11-literals-exclusions-only.txt' ($litHeader + $litExcl)
  $expOk = New-G11File 'g11-expect-switchok.tsv' @("COOP_STEAM_INVITE_NONCE`tinternal`t18`tcleared", "COOP_SYNC_DISABLE_STEAM_INVITE_CONNECT_STRING`tinner`t18`tcleared")
  $g11Stand = $g11 + @('-ContractLiterals', $litEmpty, '-LauncherExpect', $expOk)
  # M1 B2a: the given DLL carries the real switch table (src/Platform/SwitchTable.cs): 32 canonical names (30 modules,
  # TC_MODULES_DISABLE, TC_PATCH_COUNTERS_DISABLE), 34 aliases, 109 inner names. B2c: the launcher block clears 58 of the
  # table's names (build/gates/g11-launcher-expect.tsv), no canonical one; 38 contract literals are platform-owned and
  # checked now, 198 wait for their parts, 4 are the reviewed exclusions.
  # M1 B4b: part 18 is built, so its three worker literals are checked (38/38 later=198 before). M1 B5b: parts 3 and 5 add
  # 10 (46/46 later=190 in B5a). M1 B7b: parts 26, 27, 29 add 13 (102/102 later=134 in B7a). M1 B10a: part 19 adds 57 (160/160
  # later=76 at the B9 merge). M1 B11a: part 20 adds 19 (217/217 later=19 at the B10 merge): no row waits for a part.
  # M2 BETA1 B4: the Shared Loot kill switch TC_SHARED_LOOT_DISABLE was the 34th canonical name (names=33 before; the
  # retired TC_QA_SHARED_LOOT is no canonical name, and the launcher block clears neither).
  # M2 CoopGuide: TC_GUIDE_DISABLE is the 35th canonical name.
  # Beta 1.1 GC adds COOP_FRAME_GCROOT_DISABLE to the inner names of part 07.
  # NET13 B03 adds COOP_QA_RX_DROP to the QA names cleared by the launcher block.
  # NET13 B23 adds TC_HELD_HIT_MAX_MS, B21 two mob prediction switches, B22 TC_MOB_FLYER_ALPHA and B24 TC_MOB_TOMBSTONE_DIET.
  # The launcher passes them through, along with B50's TC_RX_DECODE_OUTSIDE_LOCK, B49's TC_STEAM_POSE_LATEST_WINS
  # and B16's TC_RX_FENCE_LOOP. NET13 B48 adds TC_MOB_KILL_PENDING and B36 adds TC_PLAYOUT_VARIANT and TC_PRESENCE_FRAME_CLOCK.
  # B52 adds TC_SEND_COALESCE. The launcher leaves it unchanged. B59 adds COOP_SYNC_DISABLE_ELEVATOR_REQUEST for 125 inner
  # switches. The launcher block clears it with the other COOP_SYNC_DISABLE_* names (60).
  Invoke-Gate 'G11-baseline' 0 'G11.ps1' (@('-Dll', $Dll) + $g11) '^G11: PASS names=35 aliases=34 inner=124 launcherCleared=60 canonicalCleared=0 literals=234/234 later=0 excluded=6$'
  Invoke-Gate 'G11-table-valid' 0 'G11.ps1' (@('-Dll', (New-SwitchTableDll 'g11-valid' $SwitchOk)) + $g11Stand) '^G11: PARTIAL names=2 aliases=2 inner=2 launcherCleared=2 canonicalCleared=0 literals=0/0 later=0 excluded=6$'
  Invoke-Gate 'G11-seed-duplicate' 1 'G11.ps1' (@('-Dll', (New-SwitchTableDll 'g11-dup' ($SwitchOk + "alias`t2`tCOOP_LOBBY_DISABLE"))) + $g11Stand) 'switch-unique\s+COOP_LOBBY_DISABLE'
  Invoke-Gate 'G11-seed-inner-prefix' 1 'G11.ps1' (@('-Dll', (New-SwitchTableDll 'g11-prefix' ($SwitchOk + "innerPrefix`t1`tTC_CORPSE_"))) + $g11Stand) 'switch-prefix\s+canonical TC_CORPSE_ROTATION_DISABLE'
  Invoke-Gate 'G11-seed-reserved' 1 'G11.ps1' (@('-Dll', (New-SwitchTableDll 'g11-reserved' ($SwitchOk + "canonical`t1`tTC_CORPSE_MODE"))) + $g11Stand) 'switch-reserved\s+canonical TC_CORPSE_MODE'
  Invoke-Gate 'G11-seed-no-nonce' 1 'G11.ps1' (@('-Dll', (New-SwitchTableDll 'g11-nononce' @($SwitchOk | Where-Object { $_ -notlike '*NONCE' }))) + $g11Stand) 'switch-declared\s+COOP_STEAM_INVITE_NONCE'
  Invoke-Gate 'G11-seed-canonical-name' 1 'G11.ps1' (@('-Dll', (New-SwitchTableDll 'g11-coop-canonical' ($SwitchOk + "canonical`t3`tCOOP_DIAG_X_DISABLE"))) + $g11Stand) 'switch-canonical\s+COOP_DIAG_X_DISABLE'
  Invoke-Gate 'G11-launcher-pin' 2 'G11.ps1' @('-Dll', $Dll, '-Launcher', $Launcher, '-LauncherSha256', ('0' * 64)) 'G11 ERROR: launcher SHA-256'
  # rule 1b: a contract switch name the table no longer declares (the inner name COOP_FLINT_GUARD_DISABLE renamed in a
  # copy of the DLL, so Describe() returns XOOP_FLINT_GUARD_DISABLE)
  $d = New-DllCopy 'g11-contract-switch'; Set-UserStringStart (Join-Path $d 'TwinCells.dll') 'COOP_FLINT_GUARD_DISABLE' 'XOOP_FLINT_GUARD_DISABLE'
  Invoke-Gate 'G11-seed-switch-contract' 1 'G11.ps1' (@('-Dll', (Join-Path $d 'TwinCells.dll'), '-TypeOrigin', $typeOriginReal) + $g11) 'switch-contract\s+switch COOP_FLINT_GUARD_DISABLE of parts\.json row 6 is not declared'
  # rule 2: a launcher block that also removes a canonical name; one that no longer nulls an expected alias; an
  # expectation without one cleared row; the Run-FreshCache.ps1 pin; a fresh-cache copy whose extractor was renamed
  # (G11 imports the function, it has no cut of its own)
  $pl = New-PlantedCopy $Launcher 'g11-launcher-clears-canonical.ps1' "`$_.Name -like 'COOP_PROBE*'" "`$_.Name -like 'COOP_PROBE*' -or `$_.Name -eq 'TC_DEAD_CAMERA_DISABLE'"
  Invoke-Gate 'G11-seed-launcher-canonical' 1 'G11.ps1' @('-Dll', $Dll, '-Launcher', $pl[0], '-LauncherSha256', $pl[1], '-FreshCache', $FreshCache) 'launcher-canonical\s+TC_DEAD_CAMERA_DISABLE \(row 2\) does not survive'
  $pl = New-PlantedCopy $Launcher 'g11-launcher-keeps-alias.ps1' '$env:COOP_REVIVE_BOUNDARY_DISABLE=$null;' ''
  Invoke-Gate 'G11-seed-launcher-survives' 1 'G11.ps1' @('-Dll', $Dll, '-Launcher', $pl[0], '-LauncherSha256', $pl[1], '-FreshCache', $FreshCache) 'launcher-expect\s+g11-launcher-expect\.tsv lists COOP_REVIVE_BOUNDARY_DISABLE alias 14 cleared, the block does not clear it so'
  $expMissing = New-G11File 'g11-expect-missing-row.tsv' @([IO.File]::ReadAllLines((Join-Path $GateDir 'g11-launcher-expect.tsv')) | Where-Object { -not $_.StartsWith("COOP_REVIVE_BOUNDARY_DISABLE`t") })
  Invoke-Gate 'G11-seed-launcher-expect' 1 'G11.ps1' (@('-Dll', $Dll, '-LauncherExpect', $expMissing) + $g11) 'launcher-expect\s+the block clears COOP_REVIVE_BOUNDARY_DISABLE alias 14 cleared, not listed'
# B2 review round 1 (finding "G11 rule 2 cannot see a launcher block that sets a switch to 1"): a block that forces a
# module switch on its own (set while every name was unset) fails, next to the COOP_TWO_PLAYER_COLORS the real block sets
$pl = New-PlantedCopy $Launcher 'g11-launcher-forces-off.ps1' "`$env:COOP_TWO_PLAYER_COLORS='1'" "`$env:COOP_TWO_PLAYER_COLORS='1';`$env:TC_DIAG_DISABLE='1'"
Invoke-Gate 'G11-seed-launcher-forced' 1 'G11.ps1' @('-Dll', $Dll, '-Launcher', $pl[0], '-LauncherSha256', $pl[1], '-FreshCache', $FreshCache) "launcher-forced\s+TC_DIAG_DISABLE \(canonical row 3\) is set to '1' by the launcher block"
  Invoke-Gate 'G11-fresh-pin' 2 'G11.ps1' (@('-Dll', $Dll, '-FreshCacheSha256', ('0' * 64)) + $g11) 'G11 ERROR: Run-FreshCache\.ps1 SHA-256'
  $pf = New-PlantedCopy $FreshCache 'g11-fresh-renamed.ps1' 'function Get-PlayerEnvironmentBlock(' 'function Get-PlayerEnvironmentBlockRenamed('
  Invoke-Gate 'G11-seed-fresh-no-extractor' 2 'G11.ps1' @('-Dll', $Dll, '-Launcher', $Launcher, '-FreshCache', $pf[0], '-FreshCacheSha256', $pf[1]) 'G11 ERROR: launcher child: Run-FreshCache\.ps1 defines Get-PlayerEnvironmentBlock 0 times'
  # rule 3: a platform literal missing (a row switch renamed in a copy of the DLL)
  $d = New-DllCopy 'g11-literal-platform'; Set-UserStringStart (Join-Path $d 'TwinCells.dll') 'COOP_PACK_FLINT_DISABLE' 'XOOP_PACK_FLINT_DISABLE'
  Invoke-Gate 'G11-seed-literal-platform' 1 'G11.ps1' (@('-Dll', (Join-Path $d 'TwinCells.dll'), '-TypeOrigin', $typeOriginReal) + $g11) "literal-missing\s+partSwitch 'COOP_PACK_FLINT_DISABLE' \(exact, parts\.json row 6\) is loaded by no type of: platform$"
  # rule 3: a part counted as built (a src type relabelled in a copy of type-origin.tsv) without its literals. M1 B6a: part 06
  # is built (its literals are loaded), so the relabelled part is 07 (not built before B8). M1 B8a: part 07 is built, so the
  # relabelled part is 20 (Opt, not built before B11); its harmonyId CoopOpt.Host.20261111 has 20-Opt as its only owner.
  # M1 B11a: every part is built, so the seed is a built part's literal renamed in a copy of the DLL (OptHost's Harmony id
  # CoopOpt.Host.20261111 -> XoopOpt.Host.20261111; 20-Opt is its only owner)
  $d = New-DllCopy 'g11-literal-part'; Set-UserStringStart (Join-Path $d 'TwinCells.dll') 'CoopOpt.Host.20261111' 'XoopOpt.Host.20261111'
  Invoke-Gate 'G11-seed-literal-part' 1 'G11.ps1' (@('-Dll', (Join-Path $d 'TwinCells.dll'), '-TypeOrigin', $typeOriginReal) + $g11) "literal-missing\s+harmonyId 'CoopOpt\.Host\.20261111' \(exact, parts\.json row 20\) is loaded by no type of: 20-Opt$"
  # rule 3 positive: a stand-in part 06 type that loads its three literals (exact, exact, prefix) passes; the same with
  # the prefix glued to the text ("[CoopFlintFix]guard") fails the prefix match
  $litFlint = New-G11File 'g11-literals-flint.txt' ($litHeader + @($litData | Where-Object { $_.Split("`t")[5] -ceq '06-Flint' }) + $litExcl)
  $expFlint = New-G11File 'g11-expect-flint.tsv' (@([IO.File]::ReadAllLines($expOk)) + "COOP_FLINT_GUARD_DISABLE`tinner`t6`tcleared")
  $flintTable = ($SwitchOk + "inner`t6`tCOOP_FLINT_GUARD_DISABLE" | ForEach-Object { '"' + $_.Replace("`t", '\t') + '"' }) -join ', '
  foreach ($fc in @(@('g11-flint-part', '[CoopFlintFix] guard installed', 0, '^G11: PARTIAL names=2 aliases=2 inner=3 launcherCleared=3 canonicalCleared=0 literals=3/3 later=0 excluded=6$'),
                    @('g11-flint-prefix-glued', '[CoopFlintFix]guard installed', 1, "literal-missing\s+logPrefix '\[CoopFlintFix\]' \(prefix, parts\.json row 6\) is loaded by no type of: 06-Flint$"))) {
    $fd = Join-Path $WorkDir $fc[0]
    $fdll = New-TinyDll $fd 'TwinCells' ("namespace TwinCells.Platform { public static class SwitchTable { public static string[] Describe() => new string[] { $flintTable }; } } " +
      "public static class CoopFlintFix { public static string Id() => `"CoopFlintFix.BehemothHammer.20261108`"; public static string Off() => `"COOP_FLINT_GUARD_DISABLE`"; public static string Line() => `"$($fc[1])`"; }")
    $fto = New-G11File "$($fc[0])-type-origin.tsv" @('# type<TAB>origin', "CoopFlintFix`tparts/06-Flint", "TwinCells.Platform.SwitchTable`tsrc")
    Invoke-Gate "G11-$(if ($fc[2] -eq 0) { 'literal-part-positive' } else { 'seed-literal-prefix' })" $fc[2] 'G11.ps1' @('-Dll', $fdll, '-TypeOrigin', $fto, '-ContractLiterals', $litFlint, '-LauncherExpect', $expFlint, '-Launcher', $Launcher, '-FreshCache', $FreshCache) $fc[3]
  }
  # rule 3: part 18 counted as built with a worker DLL that lacks the worker literals
  $toWorker = New-G11File 'g11-type-origin-worker.tsv' @([IO.File]::ReadAllLines($typeOriginReal) | ForEach-Object { if ($_ -ceq "TwinCells.Platform.IlBytes`tsrc") { "TwinCells.Platform.IlBytes`tparts/18-SteamInvite" } else { $_ } })
  Invoke-Gate 'G11-seed-literal-worker' 1 'G11.ps1' (@('-Dll', (New-WorkerCase 'g11-worker' $WorkerOk), '-TypeOrigin', $toWorker) + $g11) "literal-missing\s+workerLiteral 'local\.deadcells\.steaminvite\.parent\.1' \(exact, parts\.json row 18\) is loaded by no type of: worker 18-SteamInvite$"
  # rule 3: the reviewed exclusion list: a check row turned excluded, and a reviewed exclusion turned into a check row
  $litExtra = New-G11File 'g11-literals-extra-exclusion.txt' ($litHeader + @($litData | ForEach-Object { if ($_.EndsWith("`tCoopFlintFix.BehemothHammer.20261108")) { 'excluded' + $_.Substring(5) } else { $_ } }))
  Invoke-Gate 'G11-seed-literal-exclusion-added' 1 'G11.ps1' (@('-Dll', $Dll, '-ContractLiterals', $litExtra) + $g11) "literal-excluded\s+'CoopFlintFix\.BehemothHammer\.20261108' is excluded but is not on the reviewed exclusion list"
  $litDropped = New-G11File 'g11-literals-dropped-exclusion.txt' ($litHeader + @($litData | ForEach-Object { if ($_.EndsWith("`t+TwinCells-Alpha2")) { 'check' + $_.Substring(8) } else { $_ } }))
  Invoke-Gate 'G11-seed-literal-exclusion-dropped' 1 'G11.ps1' (@('-Dll', $Dll, '-ContractLiterals', $litDropped) + $g11) "literal-excluded\s+the reviewed exclusion '\+TwinCells-Alpha2' \(D-M1-13\) is not an excluded row"
  # rule 3: the pin: a copy of G11 with its repository data, where build/contract-literals.txt lost one later row
  # (a row G11 would only skip today); the copy's own G11.ps1 runs
  $gr = Join-Path $WorkDir 'g11-pin-repo'
  New-Item -ItemType Directory -Force -Path (Join-Path $gr 'build\gates') | Out-Null
  foreach ($f in 'G11.ps1', 'G6Meta.cs', 'G11Meta.cs', 'g11-launcher-expect.tsv') { Copy-Item -LiteralPath (Join-Path $GateDir $f) -Destination (Join-Path $gr "build\gates\$f") }
  [IO.File]::WriteAllLines((Join-Path $gr 'build\contract-literals.txt'), [string[]]($litHeader + @($litData | Where-Object { -not $_.EndsWith("`tCoopFlintFix.BehemothHammer.20261108") })))
  $log = Join-Path $WorkDir 'G11-seed-literal-pin.log'
  & $pwsh -NoProfile -File (Join-Path $gr 'build\gates\G11.ps1') -Dll $Dll @g11 *> $log
  $code = $LASTEXITCODE
  $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^literal-pin\s+build/contract-literals\.txt data rows SHA-256 [0-9A-F]{64}, pinned ' -Quiet)
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G11[^:]*: |^literal-pin' } | Select-Object -Last 2) -join ' / '
  $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G11-seed-literal-pin', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $bad++ }
  # -M1Exit: no row waits for its part; every unbuilt owner fails its rows (36 platform-only rows hold)
  # M1 B4a: the build's worker next to $Dll holds part 18's 3 worker literals (36 -> 39 found). M1 B5b: 45 -> 55 found
  # (parts 3 and 5). M1 B6a: 55 -> 69 found (parts 4, 6, 8, 9). M1 B6b: 69 -> 82 found (parts 11, 12, 13, 15). M1 B7a: 82 -> 99 found (parts 21, 22, 23, 24). M1 B7b: 99 -> 113 found (parts 26, 27, 29). M1 B8a: 113 -> 140 found (parts 7, 10). M1 B8b: 140 -> 148 found (parts 28, 30)
  # M1 B11a: part 20 is built, so -M1Exit passes on the given build (236 found); the failure needs an unbuilt part: a copy of
  # type-origin.tsv with part 20's types relabelled src makes its 22 rows fail (214/236, as at the B10 merge)
  # NET13 B21-B24, B50, B49, B16, B48, B36, B52 and B59 bring inner to 125 without adding Alpha2 contract literals.
  # NET13 B56 retires COOP_COMBO_PARTB_DISABLE (inner 124) and excludes CCMB1| (234 check rows, 6 exclusions).
  Invoke-Gate 'G11-m1exit-literals' 0 'G11.ps1' (@('-Dll', $Dll, '-M1Exit') + $g11) "^G11: PASS names=35 aliases=34 inner=124 launcherCleared=60 canonicalCleared=0 literals=234/234 later=0 excluded=6$"
  $toNo20 = New-G11File 'g11-type-origin-no-opt.tsv' @([IO.File]::ReadAllLines($typeOriginReal) | ForEach-Object { if ($_.EndsWith("`tparts/20-Opt")) { $_.Substring(0, $_.Length - 'parts/20-Opt'.Length) + 'src' } else { $_ } })
  # NET13 B21-B24, B50, B49, B16, B48, B36 and B52 switches belong to TwinCells and B59's to part 19, so omitting part 20 keeps all 124 inner names and loses 22 literals.
  Invoke-Gate 'G11-seed-m1exit-unbuilt' 1 'G11.ps1' (@('-Dll', $Dll, '-M1Exit', '-TypeOrigin', $toNo20) + $g11) "^G11: FAIL names=35 aliases=34 inner=124 launcherCleared=60 canonicalCleared=0 literals=212/234 later=0 excluded=6$"

  # ---------- G9 (M1 B2b): the part suites, and the sensitivity port of Alpha2's Test-GateSensitivity.ps1 D2-D4 ----------
  # Every case hands G9 a copy of tests/offline/parts (with its own suites.json; the repository folder is only read) and
  # runs one cheap suite (-Only rules.Frame, or the replay suite), so the file checks, which always cover every suite,
  # decide; each planted case must fail for its own reason. D2: a pinned suite file deleted; D3: an unlisted script in a
  # suite folder; D4: a Checks file emptied to a passing stub (its pin catches it before it runs). Then a behavioural
  # defect planted in a copy of one Rules file (the pin moved with it, so the suite runs and its pinned output fails), a
  # suite row and its folder removed (only G9's required list knows it), a later row removed, a GUID-suffixed assembly
  # name for the replay suite (item 12), an audit-pair path as a parameter, in suites.json and inside a suite driver, a
  # changed SRC pin, an unpinned entry and an "exact" Alpha2 copy that was edited. The full G9 run is a step of the batch
  # gate runner. SRC = build/local.json ParityPackBuild\source (read only).
  if (-not $local['ParityPackBuild']) { throw 'build/local.json ParityPackBuild is required for the G9 cases (SRC)' }
  $g9Src = Join-Path $local['ParityPackBuild'] 'source'
  $g9Rel = if ($ReleaseDll) { $ReleaseDll } else { $local['ReleaseDll'] }
  function New-G9Copy([string]$name) { $d = Join-Path $WorkDir $name; Copy-Item -LiteralPath (Join-Path $RepoRoot 'tests\offline\parts') -Destination $d -Recurse; $d }
  function G9Args([string]$copy, [string]$report, [string]$only = 'rules.Frame') {
    , @('-Build', $BuildOut, '-Suites', (Join-Path $copy 'suites.json'), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir $report), '-Only', $only)
  }
  function Edit-G9Json([string]$copy, [scriptblock]$edit) {
    $p = Join-Path $copy 'suites.json'; $doc = Get-Content -Raw -LiteralPath $p | ConvertFrom-Json -Depth 64
    & $edit $doc
    [IO.File]::WriteAllText($p, ($doc | ConvertTo-Json -Depth 64), [Text.UTF8Encoding]::new($false))
  }
  function G9File($doc, [string]$id, [string]$like) { @(@($doc.suites | Where-Object { $_.id -ceq $id })[0].files | Where-Object { "$($_.in):$($_.path)" -like $like })[0] }
  $c = New-G9Copy 'g9-base'
  # M1 B4b: the later row SteamInvite.worker moved in as the two worker suites (27 suites, 17 later rows). M1 B6 fixes
  # round 1: + bound.Load (37 suites). M1 B9 fixes round 1: + bound.DeathSound (44 suites). M1 B10a-cont: the later row
  # SyncFixes.suites moved in as bound.SyncFixes (45 suites, 4 later rows). M1 B11a: the later row Diag.optguard moved in as
  # bound.OptGuard (46 suites, 3 later rows). The CoopGuide suite brings the count to 47.
  Invoke-Gate 'G9-baseline-copy' 0 'G9.ps1' (G9Args $c 'g9-base-report' 'rules.Frame,replay') '^G9: PARTIAL suites=47 ran=2 failed=0 deleted=8 later=3 notRun=45 '
  $c = New-G9Copy 'g9-d2'; Remove-Item -LiteralPath (Join-Path $c '10-Lobby\LobbyUiChecks.cs')
  Invoke-Gate 'G9-seed-D2-file-deleted' 1 'G9.ps1' (G9Args $c 'g9-d2-report') '^G9 rules\.LobbyUi: FAIL not run: suite file suite:10-Lobby/LobbyUiChecks\.cs is missing, pinned 2EB9E30D'
  $c = New-G9Copy 'g9-d3'; [IO.File]::WriteAllText((Join-Path $c '20-Opt\Test-Extra.ps1'), "# planted (sensitivity D3): an unlisted suite script`nWrite-Host 'Test-Extra: PASS'`n")
  Invoke-Gate 'G9-seed-D3-extra-file' 1 'G9.ps1' (G9Args $c 'g9-d3-report') '^G9 FAIL unlisted file in the suite folder: 20-Opt\\Test-Extra\.ps1$'
  $c = New-G9Copy 'g9-d4'
  [IO.File]::WriteAllText((Join-Path $c '07-Frame\FrameFixChecks.cs'), "public static class FrameFixChecks{public static System.Collections.Generic.List<string> Run(ref int total){total=53;return new System.Collections.Generic.List<string>();}}`n")
  Invoke-Gate 'G9-seed-D4-checks-emptied' 1 'G9.ps1' (G9Args $c 'g9-d4-report') '^G9 rules\.Frame: FAIL not run: suite file suite:07-Frame/FrameFixChecks\.cs is [0-9A-F]{64}, pinned B43F1AF0'
  # a behavioural defect in a copy of the Rules file (a forced send reported as a changed position), pin moved along
  $c = New-G9Copy 'g9-rules-defect'
  $ffr = [IO.File]::ReadAllText((Join-Path $g9Src 'CoopFrameFix\FrameFixRules.cs'))
  if (([regex]::Matches($ffr, [regex]::Escape('if(force)return Position.Forced;'))).Count -ne 1) { throw 'the force branch of FrameFixRules.cs was not found exactly once' }
  New-Item -ItemType Directory -Path (Join-Path $c 'planted') | Out-Null
  [IO.File]::WriteAllText((Join-Path $c 'planted\FrameFixRules.cs'), $ffr.Replace('if(force)return Position.Forced;', 'if(force)return Position.Changed;'), [Text.UTF8Encoding]::new($false))
  $plantedSha = (Get-FileHash -LiteralPath (Join-Path $c 'planted\FrameFixRules.cs') -Algorithm SHA256).Hash
  # M1 B8a: rules.Frame reads parts/07-Frame/FrameFixRules.cs (in:repo, re-pointed); the planted copy replaces that entry
  Edit-G9Json $c { param($d) $f = G9File $d 'rules.Frame' 'repo:*/FrameFixRules.cs'; $f.in = 'suite'; $f.path = 'planted/FrameFixRules.cs'; $f.sha256 = $plantedSha }
  Invoke-Gate 'G9-seed-rules-defect' 1 'G9.ps1' (G9Args $c 'g9-rules-defect-report') '^G9 rules\.Frame: FAIL exit 1, expected 0; stdout differs from the pinned 1 line\(s\) at line 1: got ''RESULT: FAIL '
  # a suite row and its files removed: only the required list of G9.ps1 can see it
  $c = New-G9Copy 'g9-suite-missing'; Remove-Item -LiteralPath (Join-Path $c '09-Load') -Recurse
  Edit-G9Json $c { param($d) $d.suites = @($d.suites | Where-Object { $_.id -cne 'rules.Load' }) }
  Invoke-Gate 'G9-seed-suite-missing' 1 'G9.ps1' (G9Args $c 'g9-suite-missing-report') '^G9 FAIL required suite rules\.Load is missing from suites\.json$'
  $c = New-G9Copy 'g9-later-missing'
  # M1 B11a: Diag.optguard moved in (bound.OptGuard), so the dropped later row is ReviveCost.names
  Edit-G9Json $c { param($d) $d.later = @($d.later | Where-Object { $_.id -cne 'ReviveCost.names' }) }
  Invoke-Gate 'G9-seed-later-missing' 1 'G9.ps1' (G9Args $c 'g9-later-missing-report') '^G9 FAIL required later row ReviveCost\.names is missing from suites\.json$'
  # M1 B12a (gap G10-B12-1 re-deferred to M3): a later row's owner may be a later milestone M2a-M7, nothing else (here M8)
  $c = New-G9Copy 'g9-later-owner'
  Edit-G9Json $c { param($d) @($d.later | Where-Object { $_.id -ceq 'ShrineDeath.managed' })[0].owner = 'M8' }
  Invoke-Gate 'G9-seed-later-owner' 1 'G9.ps1' (G9Args $c 'g9-later-owner-report') '^G9 FAIL later row ''ShrineDeath\.managed'' has no owning batch B3-B12, harness step H1-H3 or later milestone M2a-M7 \(''M8''\)$'
  # item 12: the replay suite under a Compile-InMemory style name (GUID suffix) is refused
  $c = New-G9Copy 'g9-guid-name'
  Edit-G9Json $c { param($d) @($d.suites | Where-Object { $_.id -ceq 'replay' })[0].assembly = 'TwinCells.ProtocolReplay.Tests.' + [Guid]::NewGuid().ToString('N') }
  Invoke-Gate 'G9-seed-guid-assembly' 1 'G9.ps1' (G9Args $c 'g9-guid-report' 'replay') '^G9 replay: FAIL not run: assembly name ''TwinCells\.ProtocolReplay\.Tests\.[0-9a-f]{32}'' carries a GUID suffix'
  # item 9: audit-pair paths (never created or read; the refusal comes first)
  Invoke-Gate 'G9-seed-audit-refdir' 2 'G9.ps1' @('-Build', $BuildOut, '-RefDir', (Join-Path $WorkDir 'Fixture-Audit-Host\coremod\core\host'), '-ReportDir', (Join-Path $WorkDir 'g9-audit-refdir-report')) '^G9 ERROR: audit pair path refused \(-RefDir\)'
  $c = New-G9Copy 'g9-audit-json'
  Edit-G9Json $c { param($d) $f = G9File $d 'rules.Frame' 'repo:*/FrameFixRules.cs'; $f.in = 'repo'; $f.path = 'Fixture-Audit-Client/FrameFixRules.cs' }
  Invoke-Gate 'G9-seed-audit-suites-json' 1 'G9.ps1' (G9Args $c 'g9-audit-json-report') '^G9 rules\.Frame: FAIL not run: audit pair path refused \(suites\.json file\)'
  $c = New-G9Copy 'g9-audit-text'
  $drv = Join-Path $c '07-Frame\Test-Managed.ps1'
  [IO.File]::AppendAllText($drv, "# planted: `$game='..\fixture-workspace\local\Fixture-Audit-Host'`n")
  $drvSha = (Get-FileHash -LiteralPath $drv -Algorithm SHA256).Hash
  Edit-G9Json $c { param($d) $f = G9File $d 'rules.Frame' 'suite:*/Test-Managed.ps1'; $f.sha256 = $drvSha; $f.copy = 'derived' }
  Invoke-Gate 'G9-seed-audit-in-driver' 1 'G9.ps1' (G9Args $c 'g9-audit-text-report') '^G9 rules\.Frame: FAIL not run: suite file suite:07-Frame/Test-Managed\.ps1 names the audit pair'
  # pins: a changed SRC pin, an unpinned entry, an edited "exact" Alpha2 copy re-pinned without its Alpha2 pin
  $c = New-G9Copy 'g9-hash'
  # M1 B8a: rules.Frame's Rules file is parts/07-Frame/FrameFixRules.cs (in:repo, SRC's text in CRLF, 2632309D)
  Edit-G9Json $c { param($d) (G9File $d 'rules.Frame' 'repo:*/FrameFixRules.cs').sha256 = ('0' * 64) }
  Invoke-Gate 'G9-seed-hash-mismatch' 1 'G9.ps1' (G9Args $c 'g9-hash-report') '^G9 rules\.Frame: FAIL not run: suite file repo:parts/07-Frame/FrameFixRules\.cs is 2632309D[0-9A-F]{56}, pinned 0{64}$'
  $c = New-G9Copy 'g9-unpinned'
  Edit-G9Json $c { param($d) (G9File $d 'rules.Frame' 'suite:*/FrameFixChecks.cs').sha256 = '' }
  Invoke-Gate 'G9-seed-unpinned' 1 'G9.ps1' (G9Args $c 'g9-unpinned-report') '^G9 rules\.Frame: FAIL not run: suite file suite:07-Frame/FrameFixChecks\.cs is unpinned'
  $c = New-G9Copy 'g9-exact'
  $chk = Join-Path $c '07-Frame\FrameFixChecks.cs'
  [IO.File]::AppendAllText($chk, "// planted: an edit of an exact Alpha2 copy`n")
  $chkSha = (Get-FileHash -LiteralPath $chk -Algorithm SHA256).Hash
  Edit-G9Json $c { param($d) (G9File $d 'rules.Frame' 'suite:*/FrameFixChecks.cs').sha256 = $chkSha }
  Invoke-Gate 'G9-seed-exact-copy-edited' 1 'G9.ps1' (G9Args $c 'g9-exact-report') '^G9 rules\.Frame: FAIL not run: suite file suite:07-Frame/FrameFixChecks\.cs is marked an exact Alpha2 copy'
  # ---------- B2 review round 1 ----------
  # item 9, widened: an audit-pair path in run.args (after {releaseDll} is filled in) and in a load token of the replay
  # suite are refused before anything runs (no such folder exists; G9 never reads it)
  $c = New-G9Copy 'g9-audit-args'
  Edit-G9Json $c { param($d) @($d.suites | Where-Object { $_.id -ceq 'rules.ReviveCost' })[0].run.args = @('-BaseDll', (Join-Path $WorkDir 'Fixture-Audit-Host\DeadCellsMultiplayerMod.dll')) }
  Invoke-Gate 'G9-seed-audit-run-args' 1 'G9.ps1' (G9Args $c 'g9-audit-args-report') '^G9 rules\.ReviveCost: FAIL not run: audit pair path refused \(run\.args\)'
  $c = New-G9Copy 'g9-audit-load'
  Edit-G9Json $c { param($d) $r = @($d.suites | Where-Object { $_.id -ceq 'replay' })[0]; $r.load = @($r.load) + 'refdir:..\Fixture-Audit-Client\x.dll' }
  Invoke-Gate 'G9-seed-audit-load' 1 'G9.ps1' (G9Args $c 'g9-audit-load-report' 'replay') '^G9 replay: FAIL not run: audit pair path refused \(reference or load\)'
  # ... and the text of an "in":"src" file: a copy of SRC (-SrcRoot) whose FrameFixRules.cs names the audit pair in a
  # comment, re-pinned in the suites copy. M1 B8a: rules.Frame no longer reads SRC (re-pointed), so the case uses
  # rules.OptHost, whose OptHostRules.cs stays in:src until B11 builds part 20. M1 B11a: rules.OptHost reads parts/20-Opt (no rules
  # row reads SRC any more), so the suites copy turns that entry back into the in:src one; G9 checks a file's text before the
  # re-pointing rule, so the audit text is the row's first problem
  $srcCopy = Join-Path $WorkDir 'g9-src-copy'
  Copy-Item -LiteralPath $g9Src -Destination $srcCopy -Recurse
  $ffrCopy = Join-Path $srcCopy 'CoopOpt\OptHostRules.cs'
  [IO.File]::AppendAllText($ffrCopy, "// planted: ..\fixture-workspace\local\Fixture-Audit-Client`n")
  $ffrCopySha = (Get-FileHash -LiteralPath $ffrCopy -Algorithm SHA256).Hash
  $c = New-G9Copy 'g9-audit-src-text'
  Edit-G9Json $c { param($d) $f = G9File $d 'rules.OptHost' 'repo:*/OptHostRules.cs'; $f.in = 'src'; $f.path = 'CoopOpt/OptHostRules.cs'; $f.sha256 = $ffrCopySha }
  $ga = G9Args $c 'g9-audit-src-text-report'; $ga[([array]::IndexOf($ga, '-SrcRoot')) + 1] = $srcCopy
  Invoke-Gate 'G9-seed-audit-src-text' 1 'G9.ps1' $ga '^G9 rules\.OptHost: FAIL not run: suite file src:CoopOpt/OptHostRules\.cs names the audit pair'
  # accounting completeness: an Alpha2 file dropped from a deleted row (only the reviewed list in build/gates knows it)
  $c = New-G9Copy 'g9-acct-dropped'
  Edit-G9Json $c { param($d) $r = @($d.deleted | Where-Object { $_.id -ceq 'Lobby.version' })[0]; $r.alpha2 = @($r.alpha2 | Where-Object { $_ -cne 'CoopLobby/LobbyVersionReceiptChecks.cs' }) }
  Invoke-Gate 'G9-seed-accounting-dropped' 1 'G9.ps1' (G9Args $c 'g9-acct-report') '^G9 FAIL Alpha2 file CoopLobby/LobbyVersionReceiptChecks\.cs is no longer accounted'
  # the checks= label must be a count the pinned lines print
  $c = New-G9Copy 'g9-checks-label'
  Edit-G9Json $c { param($d) @($d.suites | Where-Object { $_.id -ceq 'rules.Frame' })[0].expect.checks = 999 }
  Invoke-Gate 'G9-seed-checks-label' 1 'G9.ps1' (G9Args $c 'g9-checks-label-report') '^G9 rules\.Frame: FAIL not run: expect\.checks=999 appears in none of the pinned lines'
  # M1 B10a-cont (the check of the checks, Alpha2's CineGate-Test-Mutants.ps1): a copy of the suite folder whose
  # CineGateChecks.cs (re-pinned in the copy) lacks "wiring: the mode line", the one check that kills mutant mode-line-dropped;
  # bound.SyncFixes compiles the copy's checks file for its mutants (the driver's own folder), so the mutant survives (and
  # cine-gate counts 435 of its pinned 436)
  $c = New-G9Copy 'g9-csf-survivor'
  $cgc = Join-Path $c '19-SyncFixes\CineGateChecks.cs'
  $cgcText = [IO.File]::ReadAllText($cgc)
  $modeLine = '        c.That(n.Strings.Any(x=>x.StartsWith("[CoopSyncFixes] Cinematic gate: ")) && n.Strings.Contains("incoming mob sync held during a cinematic only while a level change is in progress"),"wiring: the mode line");' + "`n"
  if (([regex]::Matches($cgcText, [regex]::Escape($modeLine))).Count -ne 1) { throw 'the mode-line check of CineGateChecks.cs was not found exactly once' }
  [IO.File]::WriteAllText($cgc, $cgcText.Replace($modeLine, ''), [Text.UTF8Encoding]::new($false))
  $cgcSha = (Get-FileHash -LiteralPath $cgc -Algorithm SHA256).Hash
  Edit-G9Json $c { param($d) (G9File $d 'bound.SyncFixes' 'suite:19-SyncFixes/CineGateChecks.cs').sha256 = $cgcSha }
  Invoke-Gate 'G9-seed-csf-mutant-survives' 1 'G9.ps1' (G9Args $c 'g9-csf-survivor-report' 'bound.SyncFixes') 'mode cine-gate-mutants: failing checks \[mutant-mode-line-dropped, mutants-summary\], pinned \[\]'
  # re-pointing: a build whose type-origin.tsv has a part-07 type, while rules.Frame still reads FrameFixRules.cs from SRC.
  # M1 B8a: part 07 is built and rules.Frame re-pointed, so the relabelled type is part 20's (Opt, not built before B11),
  # whose three rules rows still read SRC (rules.OptHost is matched). M1 B11a: part 20 is built and its rules rows re-pointed, so the
  # suites copy turns rules.OptHost's Rules file back into SRC's (in:src, SRC's pin) on the given build
  $c = New-G9Copy 'g9-repoint'
  $ohrSrcSha = (Get-FileHash -LiteralPath (Join-Path $g9Src 'CoopOpt\OptHostRules.cs') -Algorithm SHA256).Hash
  Edit-G9Json $c { param($d) $f = G9File $d 'rules.OptHost' 'repo:*/OptHostRules.cs'; $f.in = 'src'; $f.path = 'CoopOpt/OptHostRules.cs'; $f.sha256 = $ohrSrcSha }
  $ga = G9Args $c 'g9-repoint-report'
  Invoke-Gate 'G9-seed-repoint' 1 'G9.ps1' $ga '^G9 rules\.OptHost: FAIL not run: part parts/20-Opt is built \(type-origin\.tsv or its parts folder\) but src:CoopOpt/OptHostRules\.cs is still read from SRC'
  # M1 B4b (kind worker): a build folder without TwinCells.SteamWorker.dll fails both worker suites before they run (the
  # check covers every suite, so -Only rules.Frame is enough), and a worker suite of another part is refused
  $bf = New-BuildFolderCopy 'g9-worker-nodll-build'
  Remove-Item -LiteralPath (Join-Path $bf 'mod\TwinCells\TwinCells.SteamWorker.dll')
  $ga = G9Args (New-G9Copy 'g9-worker-nodll') 'g9-worker-nodll-report'; $ga[([array]::IndexOf($ga, '-Build')) + 1] = $bf
  Invoke-Gate 'G9-seed-worker-no-dll' 1 'G9.ps1' $ga '^G9 worker\.SteamInviteOffline: FAIL not run: the build has no TwinCells\.SteamWorker\.dll next to TwinCells\.dll'
  $c = New-G9Copy 'g9-worker-part'
  Edit-G9Json $c { param($d) @($d.suites | Where-Object { $_.id -ceq 'worker.SteamInviteHost' })[0].part = 17 }
  Invoke-Gate 'G9-seed-worker-part' 1 'G9.ps1' (G9Args $c 'g9-worker-part-report') '^G9 worker\.SteamInviteHost: FAIL not run: worker suite of part ''17'' ''SteamInvite'': only part 18 SteamInvite has worker suites'
  # the in-process platform suite is live: a repository copy (with tests/) whose Standard policy trips at 65 instead of 64
  # fails it when that copy's own G9.ps1 runs (the platform sources are the suite's subjects, compiled from its repository)
  $s = New-SeededCopy 'g9-platform-defect' @(@{ file = 'src\Platform\FaultPolicies.cs'; pattern = 'new FaultPolicy\("Standard", 8, 64\)'; replacement = 'new FaultPolicy("Standard", 8, 65)' }) @() -NoBuild
  Copy-Item -LiteralPath (Join-Path $RepoRoot 'tests') -Destination (Join-Path $s.Dir 'tests') -Recurse
  $log = Join-Path $WorkDir 'G9-seed-platform-defect.log'
  & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G9.ps1') -Build $BuildOut -RefDir $RefDir -SrcRoot $g9Src -ReleaseDll $g9Rel -ReportDir (Join-Path $WorkDir 'g9-platform-defect-report') -Only platform *> $log
  $code = $LASTEXITCODE
  $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^G9 platform: FAIL total=(\d+) pass=\d+ fail=[1-9]\d* skip=0, pinned total=\1 pass=\1 fail=0 skip=0; FAIL FaultGateTests\.' -Quiet)  # M1 B3a: the pinned row's own total (B2: 49, B3a: 57), every pinned test ran, a FaultGate test failed
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G9 platform: |^G9: |^G9 ERROR' } | Select-Object -Last 2) -join ' / '
  $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G9-seed-platform-defect', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $bad++ }
  # B2 review round 1 (finding "the collectible context never unloads, and G9 never checks that it does"): a repository
  # copy whose TestKit.cs (re-pinned in the copy's suites.json) subscribes a handler to AppDomain.ProcessExit keeps the
  # platform suite's context alive on purpose; every test still passes, the unload check fails the suite
  $s = New-SeededCopy 'g9-unload-kept' @() @() -NoBuild
  Copy-Item -LiteralPath (Join-Path $RepoRoot 'tests') -Destination (Join-Path $s.Dir 'tests') -Recurse
  $kit = Join-Path $s.Dir 'tests\offline\TestKit.cs'
  $kitOld = (Get-FileHash -LiteralPath $kit -Algorithm SHA256).Hash
  $kitText = [IO.File]::ReadAllText($kit)
  $anchor = 'public static List<string> Run(Assembly assembly, IReadOnlyDictionary<string, string> settings)'
  if (([regex]::Matches($kitText, [regex]::Escape($anchor))).Count -ne 1) { throw 'TestRunner.Run of TestKit.cs was not found exactly once' }
  $i = $kitText.IndexOf('{', $kitText.IndexOf($anchor))
  [IO.File]::WriteAllText($kit, $kitText.Substring(0, $i + 1) + ' AppDomain.CurrentDomain.ProcessExit += (s, e) => { }; /* planted: roots the suite context */' + $kitText.Substring($i + 1), [Text.UTF8Encoding]::new($false))
  $kitNew = (Get-FileHash -LiteralPath $kit -Algorithm SHA256).Hash
  $sj = Join-Path $s.Dir 'tests\offline\parts\suites.json'
  [IO.File]::WriteAllText($sj, ([IO.File]::ReadAllText($sj)).Replace($kitOld, $kitNew), [Text.UTF8Encoding]::new($false))
  # the same copy also plants the audit-pair name in the text of an "in":"repo" file of the replay suite (re-pinned)
  $rt = Join-Path $s.Dir 'legacy\ProtocolReplay.Tests\LaunchProtocolReplayTests.cs'
  $rtOld = (Get-FileHash -LiteralPath $rt -Algorithm SHA256).Hash
  [IO.File]::AppendAllText($rt, "// planted: ..\fixture-workspace\local\Fixture-Audit-Host`r`n")
  $rtNew = (Get-FileHash -LiteralPath $rt -Algorithm SHA256).Hash
  [IO.File]::WriteAllText($sj, ([IO.File]::ReadAllText($sj)).Replace($rtOld, $rtNew), [Text.UTF8Encoding]::new($false))
  $log = Join-Path $WorkDir 'G9-seed-audit-repo-text.log'
  & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G9.ps1') -Build $BuildOut -RefDir $RefDir -SrcRoot $g9Src -ReleaseDll $g9Rel -ReportDir (Join-Path $WorkDir 'g9-audit-repo-text-report') -Only replay *> $log
  $code = $LASTEXITCODE
  $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^G9 replay: FAIL not run: suite file repo:legacy/ProtocolReplay\.Tests/LaunchProtocolReplayTests\.cs names the audit pair' -Quiet)
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G9 replay: |^G9: |^G9 ERROR' } | Select-Object -Last 2) -join ' / '
  $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G9-seed-audit-repo-text', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $bad++ }
  $log = Join-Path $WorkDir 'G9-seed-unload-kept.log'
  & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G9.ps1') -Build $BuildOut -RefDir $RefDir -SrcRoot $g9Src -ReleaseDll $g9Rel -ReportDir (Join-Path $WorkDir 'g9-unload-kept-report') -Only platform *> $log
  $code = $LASTEXITCODE
  $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^G9 platform: FAIL its collectible context did not unload: context still alive after 20 forced collections' -Quiet)
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G9 platform: |^G9: |^G9 ERROR' } | Select-Object -Last 2) -join ' / '
  $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G9-seed-unload-kept', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $bad++ }
  # M1 B6a (gap G5-B6-4, the B5 round-1 gates lens's s16a/s16c/s16d): the bound kind's reviewed context rows. A copy of G9.ps1
  # with one row changed runs one bound suite of the real build and must fail for that row: a default-context mode without
  # its $DefaultContext row (s16a), a collectible mode that does not unload without its $UnloadExempt row (s16c: the row of
  # bound.ReviveBoundary.boundary renamed away), a $DefaultContext row for a mode that runs collectible (s16d), and an
  # $UnloadExempt row for a mode whose context unloads
  foreach ($g9c in @(
      @('g9-ctx-default-row', "'bound\.Flint\.fixed', ", '', 'bound.Flint', '^G9 bound\.Flint: FAIL mode fixed: runs in the default context, but G9\.ps1 \$DefaultContext has no reviewed row for bound\.Flint\.fixed'),
      @('g9-ctx-unload-row', "'bound\.ReviveBoundary\.boundary' = ", "'bound.ReviveBoundary.boundaryRenamed' = ", 'bound.ReviveBoundary', '^G9 bound\.ReviveBoundary: FAIL mode boundary: its collectible context did not unload'),
      @('g9-ctx-default-extra', "foreach \(\`$dm in @\('bound\.Flint\.fixed', ", "foreach (`$dm in @('bound.Flint.baseline', 'bound.Flint.fixed', ", 'bound.Flint', '^G9 bound\.Flint: FAIL mode baseline: G9\.ps1 \$DefaultContext names bound\.Flint\.baseline, but the mode runs collectible'),
      @('g9-ctx-unload-extra', '\$UnloadExempt = @\{ replay = ', "`$UnloadExempt = @{ 'bound.Flint.baseline' = 'planted'; replay = ", 'bound.Flint', '^G9 bound\.Flint: FAIL mode baseline: G9\.ps1 \$UnloadExempt names bound\.Flint\.baseline, but its context unloaded'))) {
    $s = New-SeededCopy $g9c[0] @(@{ file = 'build\gates\G9.ps1'; pattern = $g9c[1]; replacement = $g9c[2] }) @() -NoBuild
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'tests') -Destination (Join-Path $s.Dir 'tests') -Recurse
    $log = Join-Path $WorkDir "G9-seed-$($g9c[0]).log"
    & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G9.ps1') -Build $BuildOut -RefDir $RefDir -SrcRoot $g9Src -ReleaseDll $g9Rel -ReportDir (Join-Path $WorkDir "$($g9c[0])-report") -Only $g9c[3] *> $log
    $code = $LASTEXITCODE
    $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern $g9c[4] -Quiet)
    $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G9 bound\.|^G9: |^G9 ERROR' } | Select-Object -Last 2) -join ' / '
    $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f "G9-seed-$($g9c[0])", 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
    if (-not $ok) { $bad++ }
  }
  # M1 B6b (gap G5-B6-3, B5 round-1 finding R1-F9): a mode HarmonyX patches from runs in a non-collectible G9LoadContext of
  # its own and must bind every reference that names a suite file to that file. A copy of G9Loader.cs whose context leaves
  # Newtonsoft.Json to the default context (where pwsh 7.6.9 has loaded its own copy at start-up: the B5 lens's substitution)
  # must fail bound.Flint's two patching modes for that binding
  $s = New-SeededCopy 'g9-ctx-own-binding' @(@{ file = 'build\gates\G9Loader.cs'; pattern = 'if \(assemblyName\.Name != null && _files\.TryGetValue\(assemblyName\.Name, out var path\)\)'; replacement = 'if (assemblyName.Name != null && assemblyName.Name != "Newtonsoft.Json" && _files.TryGetValue(assemblyName.Name, out var path))' }) @() -NoBuild
  Copy-Item -LiteralPath (Join-Path $RepoRoot 'tests') -Destination (Join-Path $s.Dir 'tests') -Recurse
  $log = Join-Path $WorkDir 'G9-seed-g9-ctx-own-binding.log'
  & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G9.ps1') -Build $BuildOut -RefDir $RefDir -SrcRoot $g9Src -ReleaseDll $g9Rel -ReportDir (Join-Path $WorkDir 'g9-ctx-own-binding-report') -Only bound.Flint *> $log
  $code = $LASTEXITCODE
  $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^G9 bound\.Flint: FAIL mode fixed: error: the suite''s context binds Newtonsoft\.Json \(referenced by TwinCells\) to .+ in context Default, not the suite''s file .+Newtonsoft\.Json\.dll; mode disabled: error: ' -Quiet)
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G9 bound\.|^G9: |^G9 ERROR' } | Select-Object -Last 2) -join ' / '
  $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G9-seed-g9-ctx-own-binding', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $bad++ }
  # M1 B6 fixes round 1 (finding "G9 bound verdict compares only pass/fail counts"): a bound mode with pinned failures names
  # them in expect.failed, and G9 compares the names of the mode's FAIL lines with them. File checks (-Only rules.Frame: they
  # cover every suite): a list shorter than fail=, the control expectation named; a run (-Only bound.Network on the given
  # build): another check pinned in place of a real failure, with equal counts (the seeded build of part 12 is below)
  function BoundMode($doc, [string]$id, [string]$mode) { @(@($doc.suites | Where-Object { $_.id -ceq $id })[0].modes | Where-Object { $_.mode -ceq $mode })[0] }
  $c = New-G9Copy 'g9-failed-count'
  Edit-G9Json $c { param($d) $m = BoundMode $d 'bound.Network' 'baseline'; $m.expect.failed = @($m.expect.failed | Select-Object -First 1) }
  Invoke-Gate 'G9-seed-bound-failed-count' 1 'G9.ps1' (G9Args $c 'g9-failed-count-report') '^G9 bound\.Network: FAIL not run: bound suite mode ''baseline'' pins fail=2 but names 1 failing check\(s\) in expect\.failed'
  $c = New-G9Copy 'g9-failed-control'
  Edit-G9Json $c { param($d) $m = BoundMode $d 'bound.Network' 'disabled'; $m.expect.failed = @('newestPendingSurvivesReordering', 'control-expectation') }
  Invoke-Gate 'G9-seed-bound-failed-control' 1 'G9.ps1' (G9Args $c 'g9-failed-control-report') '^G9 bound\.Network: FAIL not run: bound suite mode ''disabled'': expect\.failed names an empty check or control-expectation'
  $c = New-G9Copy 'g9-failed-names'
  Edit-G9Json $c { param($d) $m = BoundMode $d 'bound.Network' 'disabled'; $m.expect.failed = @('newestPendingSurvivesReordering', 'counterMatchesActualRejection') }
  Invoke-Gate 'G9-seed-bound-failed-names' 1 'G9.ps1' (G9Args $c 'g9-failed-names-report' 'bound.Network') '^G9 bound\.Network: FAIL mode disabled: failing checks \[burstKeepsNewestPending, newestPendingSurvivesReordering\], pinned \[counterMatchesActualRejection, newestPendingSurvivesReordering\]'
  # M1 B6 fixes round 1 (finding "G9 bound.MobRegistration writes DCCM's config folder <RefDir>/../../config"): DCCM's
  # FolderInfo roots its data folders two folders above the ModCore.Common.dll it is loaded from, unless
  # DCCM_OverridePath_CORE_ROOT names the root (G9.ps1 sets it for every child). A copy of RefDir two folders deep in the work
  # folder (g9-dccm\root\host\refs): G9 (bound.MobRegistration, whose legacy settings storage writes FolderInfo.Config) passes
  # and leaves g9-dccm\root unchanged; a G9.ps1 copy whose children do not get the variable fails for what it created there
  $dccmRef = Join-Path $WorkDir 'g9-dccm\root\host\refs'
  New-Item -ItemType Directory -Force -Path (Split-Path $dccmRef -Parent) | Out-Null
  Copy-Item -LiteralPath $RefDir -Destination $dccmRef -Recurse
  $ga = G9Args (New-G9Copy 'g9-dccm-suites') 'g9-dccm-ok-report' 'bound.MobRegistration'; $ga[([array]::IndexOf($ga, '-RefDir')) + 1] = $dccmRef
  Invoke-Gate 'G9-dccm-root-unchanged' 0 'G9.ps1' $ga '^G9 dccm data folders: unchanged \(default root .+\\g9-dccm\\root; 0 entries\)'
  $s = New-SeededCopy 'g9-dccm-no-override' @(@{ file = 'build\gates\G9.ps1'; pattern = "\`$psi\.Environment\['DCCM_OverridePath_CORE_ROOT'\] = Join-Path \`$workDir 'dccm\\coremod'"; replacement = '# planted: the child gets no DCCM_OverridePath_CORE_ROOT' }) @() -NoBuild
  Copy-Item -LiteralPath (Join-Path $RepoRoot 'tests') -Destination (Join-Path $s.Dir 'tests') -Recurse
  $log = Join-Path $WorkDir 'G9-seed-dccm-root-written.log'
  & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G9.ps1') -Build $BuildOut -RefDir $dccmRef -SrcRoot $g9Src -ReleaseDll $g9Rel -ReportDir (Join-Path $WorkDir 'g9-dccm-no-override-report') -Only bound.MobRegistration *> $log
  $code = $LASTEXITCODE
  $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^G9 FAIL the run changed DCCM''s data folders outside -ReportDir \(FolderInfo''s default root .+\\g9-dccm\\root, two folders above RefDir''s ModCore\.Common\.dll; \d+ entries\): created .+\\g9-dccm\\root\\config' -Quiet)
  $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G9 bound\.|^G9: |^G9 FAIL |^G9 ERROR' } | Select-Object -Last 2) -join ' / '
  $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G9-seed-dccm-root-written', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
  if (-not $ok) { $bad++ }

  # ---------- G10 (M1 B3b): the module harness ----------
  function G10Args([string]$build, [string]$report, [string[]]$extra = @()) { , (@('-Build', $build, '-RefDir', $RefDir, '-ReportDir', (Join-Path $WorkDir $report)) + $extra) }
  Invoke-Gate 'G10-baseline' 0 'G10\Invoke-ModuleHarness.ps1' (G10Args $BuildOut 'g10-baseline-report') '^G10: PASS scenarios=\d+ checks=\d+$'
  Test-DualSenseProducerTiming
  # a planted defect in a copy of the stub modules: the default stub no longer installs its patch
  $hc = Join-Path $WorkDir 'g10-harness-stub-defect'
  New-Item -ItemType Directory -Path $hc | Out-Null
  Copy-Item -Path (Join-Path $GateDir 'G10\*.cs') -Destination $hc
  Set-TextOnce (Join-Path $hc 'Stubs.cs') 'if (plan == null || !plan.NoDefaultPatch)' 'if (plan != null && plan.NoDefaultPatch)'
  Invoke-Gate 'G10-seed-stub-defect' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args $BuildOut 'g10-stub-defect-report' @('-HarnessDir', $hc)) '^G10 order: FAIL '
  Invoke-Gate 'G10-seed-audit-refdir' 2 'G10\Invoke-ModuleHarness.ps1' @('-Build', $BuildOut, '-RefDir', (Join-Path $WorkDir 'Fixture-Audit-Host\coremod\core\host'), '-ReportDir', (Join-Path $WorkDir 'g10-audit-report')) '^G10 ERROR: audit pair path refused \(-RefDir\)'
  # a TwinCells.dll whose InternalsVisibleTo names another assembly (the attribute blob's UTF-8 name patched in a copy)
  $ivtCopy = New-BuildFolderCopy 'g10-ivt-copy'
  $ivtDll = Join-Path $ivtCopy 'mod\TwinCells\TwinCells.dll'
  $ivtBytes = [IO.File]::ReadAllBytes($ivtDll)
  $ivtAt = Find-Bytes $ivtBytes ([Text.Encoding]::UTF8.GetBytes('TwinCells.Tests.Parts'))
  if ($ivtAt -lt 0) { throw 'the InternalsVisibleTo name TwinCells.Tests.Parts is not in the DLL' }
  $ivtBytes[$ivtAt + 'TwinCells.Tests.Parts'.Length - 1] = [byte][char]'z'
  [IO.File]::WriteAllBytes($ivtDll, $ivtBytes)
  Invoke-Gate 'G10-seed-ivt-missing' 2 'G10\Invoke-ModuleHarness.ps1' (G10Args $ivtCopy 'g10-ivt-report') "^G10 ERROR: TwinCells\.dll grants InternalsVisibleTo to \[.*TwinCells\.Tests\.Partz.*\], not to 'TwinCells\.Tests\.Parts'"
  # M1 B3 fixes round 1: the reviewed scenario list (build/gates/G10/scenarios.txt): a harness copy that no longer
  # registers one design scenario fails, although every scenario it runs passes
  $hd = Join-Path $WorkDir 'g10-harness-dropped'
  New-Item -ItemType Directory -Path $hd | Out-Null
  Copy-Item -Path (Join-Path $GateDir 'G10\*.cs') -Destination $hd
  Set-TextOnce (Join-Path $hd 'Scenarios.cs') '            yield return ("gate-total", GateTotal);' ''
  Invoke-Gate 'G10-seed-scenario-dropped' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args $BuildOut 'g10-dropped-report' @('-HarnessDir', $hd)) '^G10 scenario-list: FAIL pinned=\d+ ran=\d+ missing=\[gate-total\] unlisted=\[\]'
  # M1 B11b (gap G10-B11-2 of offline verification: B10's seed s2 edited transpilers.tsv rows 7-11 and the dry run still passed):
  # transpiler-chain-csf takes its counts from the TwinCells.Transpilers.tsv the DLL embeds and its owners and order from
  # build/patch-targets.txt bound to the build's build.json. A copy of the build folder whose embedded row 9 expects 3 door calls (one
  # byte; CSF's transpiler replaces 2) fails it, and so does a copy whose build.json records another patch-targets.txt hash
  $cc = New-BuildFolderCopy 'g10-chain-table-copy'
  $ccDll = Join-Path $cc 'mod\TwinCells\TwinCells.dll'
  $ccBytes = [IO.File]::ReadAllBytes($ccDll)
  $ccNeedle = [Text.Encoding]::UTF8.GetBytes("`n9`t19-SyncFixes`tCoopSyncFixes::RewriteRemoteDoorCalls`tDeadCellsMultiplayerMod.Interaction.InteractionSync::ApplyRemoteDoorEvents(System.Collections.Generic.List``1<DeadCellsMultiplayerMod.Interaction.InterDoorEvent>)`t2`treported`t")
  $ccAt = Find-Bytes $ccBytes $ccNeedle
  if ($ccAt -lt 0) { throw 'the transpilers.tsv row 9 is not in the embedded resource' }
  $ccBytes[$ccAt + $ccNeedle.Length - "2`treported`t".Length] = [byte][char]'3'
  [IO.File]::WriteAllBytes($ccDll, $ccBytes)
  Invoke-Gate 'G10-seed-chain-table-count' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args $cc 'g10-chain-table-report' @('-Only', 'transpiler-chain-csf')) '^G10 transpiler-chain-csf: FAIL .*TwinCells\.Transpilers\.tsv row 9|^G10 transpiler-chain-csf: FAIL .*the table''s 3 door open call'
  $cs = New-BuildFolderCopy 'g10-chain-sha-copy'
  $csBj = Join-Path $cs 'build.json'
  $csText = [IO.File]::ReadAllText($csBj)
  if ([regex]::Matches($csText, '"patchTargetsSha256":\s*"[0-9A-F]{64}"').Count -ne 1) { throw 'build.json has no single patchTargetsSha256' }
  [IO.File]::WriteAllText($csBj, [regex]::Replace($csText, '("patchTargetsSha256":\s*")[0-9A-F]{64}"', "`${1}$('0' * 64)`""), [Text.UTF8Encoding]::new($false))
  Invoke-Gate 'G10-seed-chain-patchtargets-sha' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args $cs 'g10-chain-sha-report' @('-Only', 'transpiler-chain-csf')) '^G10 transpiler-chain-csf: FAIL build/patch-targets\.txt is this build''s data: build/patch-targets\.txt data rows SHA-256 [0-9A-F]{16} differ from the build''s'
  # M1 B11 fixes round 1 (verifier finding "G10 -Only with an id that names no scenario runs nothing and reports FAIL (log-grammar)"): an
  # unknown id is refused before anything runs; a comma list (pwsh -File passes it as one string) runs its ids plus log-grammar
  Invoke-Gate 'G10-seed-only-unknown' 2 'G10\Invoke-ModuleHarness.ps1' (G10Args $BuildOut 'g10-only-unknown-report' @('-Only', 'no-such-scenario')) '^G10 ERROR: unknown scenario id no-such-scenario \(not in .+scenarios\.txt\)$'
  Invoke-Gate 'G10-only-comma-list' 0 'G10\Invoke-ModuleHarness.ps1' (G10Args $BuildOut 'g10-only-comma-report' @('-Only', 'csf-rollback-ticket,not-built-row')) '^G10: PARTIAL scenarios=3 checks=\d+$'
  # M1 B11 fixes round 1 (verifier findings "G10 has no DCCM data-root sandbox"; G9's own cases are G9-dccm-root-unchanged and
  # G9-seed-dccm-root-written above): a copy of RefDir two folders deep in the work folder (g10-dccm\root\host\refs, so FolderInfo's
  # default root is g10-dccm\root) and a harness copy whose not-built-row first reads MultiplayerSettingsStorage.EnableMobsSync (the
  # legacy settings storage: FolderInfo.Config, the path of the verifier's plant pl03). G10 passes, leaves g10-dccm\root unchanged and
  # the settings file lands under its -ReportDir (DCCM_OverridePath_CORE_ROOT); a copy of G10 whose child gets no override fails for
  # what it created there
  function Invoke-PathGate([string]$name, [int]$expected, [string]$scriptPath, [string[]]$gateArgs, [string[]]$mustMatch) {
    $log = Join-Path $WorkDir "$name.log"
    & $pwsh -NoProfile -File $scriptPath @gateArgs *> $log
    $code = $LASTEXITCODE
    $ok = $code -eq $expected
    foreach ($m in $mustMatch) { if ($ok -and -not [bool](Select-String -LiteralPath $log -Pattern $m -Quiet)) { $ok = $false } }
    $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G10 [^:]+: FAIL|^G10: |^G10 FAIL |^G10 dccm |^G10 ERROR' } | Select-Object -Last 3) -join ' / '
    $script:results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f $name, $expected, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
    if (-not $ok) { $script:bad++ }
  }
  $g10Ref = Join-Path $WorkDir 'g10-dccm\root\host\refs'
  New-Item -ItemType Directory -Force -Path (Split-Path $g10Ref -Parent) | Out-Null
  Copy-Item -LiteralPath $RefDir -Destination $g10Ref -Recurse
  $settingsRead = '            _ = global::DeadCellsMultiplayerMod.MultiplayerSettingsStorage.EnableMobsSync; // planted: the legacy settings storage (FolderInfo.Config)' + "`n"
  $notBuiltInstall = '            sc.Install(sc.Table().Select(r => r.Number == 20 ? r.WithCreate(null) : r).ToList());'
  $hs = Join-Path $WorkDir 'g10-harness-settings'
  New-Item -ItemType Directory -Path $hs | Out-Null
  Copy-Item -Path (Join-Path $GateDir 'G10\*.cs') -Destination $hs
  Set-TextOnce (Join-Path $hs 'Scenarios.cs') $notBuiltInstall ($settingsRead + $notBuiltInstall)
  $hsReport = Join-Path $WorkDir 'g10-dccm-ok-report'
  Invoke-PathGate 'G10-dccm-root-unchanged' 0 (Join-Path $GateDir 'G10\Invoke-ModuleHarness.ps1') @('-Build', $BuildOut, '-RefDir', $g10Ref, '-ReportDir', $hsReport, '-HarnessDir', $hs, '-Only', 'not-built-row') @(
    '^G10 dccm data folders: unchanged \(default root .+\\g10-dccm\\root; 0 entries\)$', '^G10: PARTIAL scenarios=2 ')
  $settingsFile = @(Get-ChildItem -LiteralPath (Join-Path $hsReport 'dccm') -Recurse -File -Filter 'TwinCells.Settings.json' -ErrorAction SilentlyContinue)
  $ok = $settingsFile.Count -eq 1 -and -not (Test-Path -LiteralPath (Join-Path $WorkDir 'g10-dccm\root\config'))
  $results.Add(("{0,-34} expected the settings file under -ReportDir\dccm: {1}   [{2}]" -f 'G10-dccm-settings-in-report', $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), (@($settingsFile | ForEach-Object FullName) -join ', ')))
  if (-not $ok) { $bad++ }
  $s = New-SeededCopy 'g10-dccm-no-override' @(
    @{ file = 'build\gates\G10\Invoke-ModuleHarness.ps1'; pattern = "\`$psi\.Environment\['DCCM_OverridePath_CORE_ROOT'\] = Join-Path \`$ReportDir 'dccm\\coremod'"; replacement = '# planted: the child gets no DCCM_OverridePath_CORE_ROOT' },
    @{ file = 'build\gates\G10\Scenarios.cs'; pattern = [regex]::Escape($notBuiltInstall); replacement = ($settingsRead + $notBuiltInstall).Replace('$', '$$') }) @() -NoBuild
  Invoke-PathGate 'G10-seed-dccm-root-written' 1 (Join-Path $s.Dir 'build\gates\G10\Invoke-ModuleHarness.ps1') @('-Build', $BuildOut, '-RefDir', $g10Ref, '-ReportDir', (Join-Path $WorkDir 'g10-dccm-no-override-report'), '-Only', 'not-built-row') @(
    '^G10 FAIL the run changed DCCM''s data folders outside -ReportDir \(FolderInfo''s default root .+\\g10-dccm\\root, two folders above RefDir''s ModCore\.Common\.dll; \d+ entries\): created .+\\g10-dccm\\root\\config')
  # ---------- G-PATCH (M1 B3c): the build half's DLL side ----------
  # The given build passes; with -M1Exit it fails on the 30 module folders not built (M1 B4a: the transpiler counts hold); every
  # other case seeds one defect into a copy of the build data (-RepoRoot: a folder with build/<the G-PATCH files>) or of the
  # build folder, and must fail for its own reason (the violation line the regex names).
  # M1 B12b: -WithMap also copies the committed map and its generator inputs (docs/patch-target-map.tsv, p1-counters.tsv,
  # r-evidence.tsv, retirement.tsv), so G-PATCH compares the map in the copy; an edit with all = $true may match several times
  function New-GPatchData([string]$name, [object[]]$edits = @(), [switch]$WithMap) {
    $dst = Join-Path $WorkDir $name
    New-Item -ItemType Directory -Force -Path (Join-Path $dst 'build') | Out-Null
    foreach ($n in 'patch-targets.txt', 'patch-methods.tsv', 'transpilers.tsv', 'subfeatures.tsv', 'not-installed.tsv', 'legacy-pins.tsv', 'dccm-targets.txt', 'manual-targets.tsv', 'worker-targets.tsv') {
      $s = Join-Path $RepoRoot "build\$n"
      if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination (Join-Path $dst "build\$n") }
    }
    # M1 B12a: G-PATCH also reads docs/rewrite-targets.tsv (its "no patch" rows); an edit names it '..\docs\rewrite-targets.tsv'
    New-Item -ItemType Directory -Force -Path (Join-Path $dst 'docs') | Out-Null
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'docs\rewrite-targets.tsv') -Destination (Join-Path $dst 'docs\rewrite-targets.tsv')
    # M1 B12b: G-PATCH checks env: reasons against the switch names of docs/switches.md
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'docs\switches.md') -Destination (Join-Path $dst 'docs\switches.md')
    if ($WithMap) { foreach ($n in 'patch-target-map.tsv', 'p1-counters.tsv', 'r-evidence.tsv', 'retirement.tsv') { Copy-Item -LiteralPath (Join-Path $RepoRoot "docs\$n") -Destination (Join-Path $dst "docs\$n") } }
    foreach ($e in $edits) {
      $p = Join-Path $dst "build\$($e.file)"
      if ($e.append) { [IO.File]::AppendAllText($p, $e.append + "`r`n", [Text.UTF8Encoding]::new($false)); continue }
      $text = [IO.File]::ReadAllText($p)
      $nm = [regex]::Matches($text, $e.pattern).Count
      if (($e.all -and $nm -lt 1) -or (-not $e.all -and $nm -ne 1)) { throw "seed $name`: pattern '$($e.pattern)' does not match $(if ($e.all) { 'at all' } else { 'once' }) in $($e.file)" }
      [IO.File]::WriteAllText($p, [regex]::Replace($text, $e.pattern, $e.replacement), [Text.UTF8Encoding]::new($false))
    }
    $dst
  }
  function GPatchArgs([string]$build, [string]$report, [string]$repo, [string[]]$extra = @()) { $a = @('-Build', $build, '-RefDir', $RefDir, '-ReportDir', (Join-Path $WorkDir $report)); if ($repo) { $a += @('-RepoRoot', $repo) }; , ($a + $extra) }
  # M1 B4a: the worker's 17 string targets (build/worker-targets.tsv) and part 18's 8 selfAsserted transpiler rows
  # M1 B4b: part 18 is built (notBuilt=29)
  # M1 B5a (gap G3-B5-1): parts 1, 2, 14 built (notBuilt=26): three installs (two typed Harmony targets and part 14's
  # native event, name only), three counted methods, and part 02's reported transpiler (slot 1) with its helper slot: the
  # real transpiler baseline of G-PATCH's pairing. M1 B5b: parts 3 and 5 built (notBuilt=24): 27 targets (25 typed, part
  # 3's DCCM target InheritanceManager.Check, part 14's event), 33 patch-method slots (slot 28 is CoopDiagTimers.TimePre on
  # 16 targets: subSlots=17). M1 B7b: parts 26, 27, 29 built (notBuilt=9): 65 targets (55 typed, part 27's three events),
  # 76 slots, 22 legacy pins (+ part 29's 11 relied-on rows), 8 name-only sites (+ part 27's three boundary probes)
  # M1 B11a: part 20 built (notBuilt=0): 189 targets (160 typed), 281 slots, 78 legacy pins (+ part 20's 41 replica rows and CSF's
  # MatchTrackedNativeLevel replica), 66 name-only sites
  # M2 BETA1 B2 (measured on the merge build): from the merge base's 189 targets (160 typed), 281 slots and 79 legacy pins,
  # m2-beta1 B1 had 201 (159), 292, 79 and m2-dualsense c43b659 had 217 (162), 310, 81 (part 27's DualSense installs and two
  # relied-on pins); the merge holds both: 229 targets (161 typed), 321 slots, 81 legacy pins
  # B6 G-PATCH measured 240 targets and 332 slots after adding 11 part 27 hooks. Typed targets stay at 161.
  # 22 DualSense slots, 19 new targets. Entity damage, elevator tick and simple lift activation already have observers.
  # DS2-C3d adds 101 distinct native targets and slots over Beta 1, including three opt-in warnings.
  # Beta 1.1 P14 adds Game.serialize and Game.unserialize for host world health.
  # GcRootTail.BeforeScan added one DCCM target, patch method and slot; M2 B11 GC2 made it a DCCM event receiver (none of them).
  Invoke-Gate 'G-PATCH-baseline' 0 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-baseline' $null) '^G-PATCH \(build\): targets=359 typed=160 dccm=3 worker=17 patchMethods=455 slots=455 subSlots=66 transpilers=22 reported=14 selfAsserted=8 .* legacyPins=78 changed=0 notBuilt=0 nameOnly=64 PASS$'
  Invoke-Gate 'G-PATCH-copy-baseline' 0 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-copy-baseline' (New-GPatchData 'gpatch-data-baseline')) ' PASS$'
  # M1 B9b: rows 19 and 20 are the module folders without a compiled part (2; B9a: 3 with row 25). M1 B10a: row 20 alone (1).
  # M1 B11a: every module folder is built, so -M1Exit passes on the given build; the failure needs a part counted as not built: a
  # copy of the build folder whose type-origin.tsv relabels part 20's types src (its installs then have no compiled type either)
  Invoke-Gate 'G-PATCH-M1Exit' 0 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-m1exit' $null @('-M1Exit')) '^G-PATCH \(build\): .* notBuilt=0 nameOnly=64 PASS$'
  $noOpt = New-BuildFolderCopy 'gpatch-no-opt-build'
  $noOptTo = Join-Path $noOpt 'type-origin.tsv'
  [IO.File]::WriteAllLines($noOptTo, [string[]]@([IO.File]::ReadAllLines($noOptTo) | ForEach-Object { if ($_.EndsWith("`tparts/20-Opt")) { $_.Substring(0, $_.Length - 'parts/20-Opt'.Length) + 'src' } else { $_ } }))
  Invoke-Gate 'G-PATCH-seed-m1exit-not-built' 1 'G-PATCH.ps1' (GPatchArgs $noOpt 'gpatch-m1exit-no-opt' $null @('-M1Exit')) '^not-built\s+type-origin\.tsv\s+1 module folder'
  Invoke-Gate 'G-PATCH-seed-audit-refdir' 2 'G-PATCH.ps1' @('-Build', $BuildOut, '-RefDir', (Join-Path $WorkDir 'Fixture-Audit-Host\coremod\core\host')) '^G-PATCH ERROR: audit pair path refused \(-RefDir\)'
  $gd = New-GPatchData 'gpatch-data-transpiler-count' @(@{ file = 'transpilers.tsv'; pattern = '(?m)^(1\t02-DeadCamera\t[^\t]+\t[^\t]+\t)5\t'; replacement = "`${1}0`t" })
  Invoke-Gate 'G-PATCH-seed-transpiler-count' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-transpiler-count' $gd) "^transpiler\s+build/transpilers\.tsv row 1\s+expected count '0' is not one positive integer"
  $gd = New-GPatchData 'gpatch-data-transpiler-self' @(@{ file = 'transpilers.tsv'; pattern = '(?m)^(2\t08-Inventory\t[^\t]+\t[^\t]+\t1\t)reported\t'; replacement = "`${1}selfAsserted`t" })
  Invoke-Gate 'G-PATCH-seed-transpiler-mode' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-transpiler-mode' $gd) '^transpiler\s+build/transpilers\.tsv row 2\s+selfAsserted is part 18''s mode only'
  $gd = New-GPatchData 'gpatch-data-dccm' @(@{ file = 'dccm-targets.txt'; pattern = '::HookEntry\(System\.Object\[\]\)'; replacement = '::HookEntry(System.String)' })
  Invoke-Gate 'G-PATCH-seed-dccm-unresolved' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-dccm' $gd) '^dccm\s+build/dccm-targets\.txt row 3\s+dccm:ModCore\.Hooks\.HashlinkHookManager::HookEntry\(System\.String\) resolves to 0 member'
  $gd = New-GPatchData 'gpatch-data-dccm-part' @(@{ file = 'dccm-targets.txt'; pattern = '(?m)^target\t09-Load\t'; replacement = "target`t99-Load`t" })
  Invoke-Gate 'G-PATCH-seed-dccm-part' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-dccm-part' $gd) '^row\s+build/dccm-targets\.txt row 3\s+part 99-Load is no module folder'
  # M1 B6a (G3-P-3, part 09's bind rows): a bind row with a signature names one overload (UtilityDelegates.Bind has three):
  # a signature of no overload resolves to none (not (Delegate,Object): that is the generic Bind<T>'s key), and the name
  # alone names three declared members
  $gd = New-GPatchData 'gpatch-data-bind-sig' @(@{ file = 'dccm-targets.txt'; pattern = '::Bind\(System\.Delegate,System\.Object,System\.Type\)'; replacement = '::Bind(System.Delegate,System.Object,System.String)' })
  Invoke-Gate 'G-PATCH-seed-dccm-bind-signature' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-bind-sig' $gd) '^dccm\s+build/dccm-targets\.txt row \d+\s+Hashlink\.UnsafeUtilities\.UtilityDelegates::Bind\(System\.Delegate,System\.Object,System\.String\) resolves to 0 member'
  $gd = New-GPatchData 'gpatch-data-bind-name' @(@{ file = 'dccm-targets.txt'; pattern = '::Bind\(System\.Delegate,System\.Object,System\.Type\)'; replacement = '::Bind' })
  Invoke-Gate 'G-PATCH-seed-dccm-bind-overloaded' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-bind-name' $gd) '^dccm\s+build/dccm-targets\.txt row \d+\s+Hashlink\.UnsafeUtilities\.UtilityDelegates::Bind names 3 declared members, not exactly one'
  # M1 B6b (part 12, the first constructed generic target type key; GPatch.cs Resolver.TypeArguments): the method is matched
  # with the key's type arguments put for the type parameters, so a parameter that names another argument resolves to none,
  # and a key with a type-argument count other than the definition's arity is refused
  $gd = New-GPatchData 'gpatch-data-generic-arg' @(@{ file = 'patch-targets.txt'; pattern = '::Upsert\(System\.ValueTuple`2<System\.Int32,System\.Int32>,'; replacement = '::Upsert(System.ValueTuple`2<System.Int32,System.Int64>,' })
  Invoke-Gate 'G-PATCH-seed-generic-argument' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-generic-arg' $gd) '^target\s+NetNode/LatestValueQueue`2<System\.ValueTuple`2<System\.Int32,System\.Int32>,NetNode/MobMoveSnapshot>::Upsert\(System\.ValueTuple`2<System\.Int32,System\.Int64>,NetNode/MobMoveSnapshot\)\s+resolves to 0 member'
  $gd = New-GPatchData 'gpatch-data-generic-arity' @(@{ file = 'patch-targets.txt'; pattern = '<System\.ValueTuple`2<System\.Int32,System\.Int32>,NetNode/MobMoveSnapshot>::Upsert'; replacement = '<System.ValueTuple`2<System.Int32,System.Int32>>::Upsert' })
  Invoke-Gate 'G-PATCH-seed-generic-arity' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-generic-arity' $gd) '^target\s+NetNode/LatestValueQueue`2<System\.ValueTuple`2<System\.Int32,System\.Int32>>::Upsert\(.*\)\s+resolves to a type key with 1 type argument\(s\) for NetNode/LatestValueQueue`2, which takes 2'
  # M1 B5b: part 03 is built, so the install of an unbuilt part is part 04's (a stand-in patch method and owner). M1 B6a:
  # part 04 is built, so it is part 07's. M1 B8a: part 07 is built, so it is part 20's (Opt, not built before B11). M1 B11a: every
  # part is built, so the seed is the build folder copy above whose type-origin.tsv counts part 20 as not built, with the
  # repository's build data (part 20's real installs); the stand-in row below still serves the next two seeds
  $gd = New-GPatchData 'gpatch-data-install' @(@{ file = 'patch-targets.txt'; append = "20-Opt`tprefix`tNetNode::NoSuchMethod(*)`tOptHost::Before`tCoopOpt`t-`t-`t-`tOptHost::Install" })
  Invoke-Gate 'G-PATCH-seed-install-unbuilt' 1 'G-PATCH.ps1' (GPatchArgs $noOpt 'gpatch-install' $null) '^row\s+build/patch-targets\.txt row \d+\s+part 20-Opt has an install but no compiled type'
  Invoke-Gate 'G-PATCH-seed-target-unresolved' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-install-target' $gd) '^target\s+NetNode::NoSuchMethod\(\*\)\s+resolves to 0 member'
  Invoke-Gate 'G-PATCH-seed-build-data' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-install-data' $gd) '^build-data\s+build/patch-targets\.txt\s+data rows SHA-256'
  $gd = New-GPatchData 'gpatch-data-not-installed' @(@{ file = 'not-installed.tsv'; append = "07-Frame`tModCore.Hooks.HookOrigClosure::.ctor(*)`tbecause" })
  # M1 B4a: the file has data rows now (W1-W4), so the appended row is not row 1
  Invoke-Gate 'G-PATCH-seed-not-installed' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-not-installed' $gd) '^row\s+build/not-installed\.tsv row \d+\s+reason because is not'
  # M1 B4a (gap G3-P-1; B3 had "worker-targets.tsv before B4" here): G-PATCH reads build/worker-targets.tsv; each seed
  # below changes one thing in a copy of the build data and must fail for its own reason
  $gd = New-GPatchData 'gpatch-data-worker-key' @(@{ file = 'worker-targets.tsv'; pattern = 'TrySetSteamHostRichPresence\(System\.UInt64\)'; replacement = 'TrySetSteamHostRichPresence(System.Int64)' })
  Invoke-Gate 'G-PATCH-seed-worker-key' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-key' $gd) '^worker\s+build/worker-targets\.tsv row \d+ \(S8\)\s+resolves to NetNode::TrySetSteamHostRichPresence\(System\.UInt64\), the key column says'
  $gd = New-GPatchData 'gpatch-data-worker-member' @(@{ file = 'worker-targets.tsv'; pattern = '\tmethod\tTryOpenInviteOverlay\t'; replacement = "`tmethod`tNoSuchOverlay`t" })
  Invoke-Gate 'G-PATCH-seed-worker-member' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-member' $gd) '^worker\s+build/worker-targets\.tsv row \d+ \(S11\)\s+DeadCellsMultiplayerMod\.SteamConnect method NoSuchOverlay resolves in TwinCells\.dll to 0 member'
  $gd = New-GPatchData 'gpatch-data-worker-closure' @(@{ file = 'worker-targets.tsv'; pattern = 'closure:<TryOpenInviteOverlay>'; replacement = 'closure:<TryOpenInviteOverlayX>' })
  Invoke-Gate 'G-PATCH-seed-worker-closure' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-closure' $gd) '^worker\s+build/worker-targets\.tsv row \d+ \(S12\)\s+DeadCellsMultiplayerMod\.SteamConnect closure:<TryOpenInviteOverlayX> - resolves in TwinCells\.dll to 0 member'
  $gd = New-GPatchData 'gpatch-data-worker-patch' @(@{ file = 'worker-targets.tsv'; pattern = '\tStartInfoPostfix\t'; replacement = "`tStartInfoPostfixX`t" })
  Invoke-Gate 'G-PATCH-seed-worker-patch-method' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-patch' $gd) '^worker\s+build/worker-targets\.tsv row \d+ \(S3\)\s+the postfix StartInfoPostfixX names 0 methods'
  $gd = New-GPatchData 'gpatch-data-worker-dropped' @(@{ file = 'worker-targets.tsv'; pattern = '(?m)^S11\t[^\r\n]*\r?\n'; replacement = '' })
  Invoke-Gate 'G-PATCH-seed-worker-row-dropped' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-dropped' $gd) '^worker-site\s+parent install 11\s+the worker patches DeadCellsMultiplayerMod\.SteamConnect method TryOpenInviteOverlay '
  $gd = New-GPatchData 'gpatch-data-worker-order' @(@{ file = 'worker-targets.tsv'; pattern = '(?m)^(S9\t[^\r\n]*\r?\n)(S10\t[^\r\n]*\r?\n)'; replacement = '$2$1' })
  Invoke-Gate 'G-PATCH-seed-worker-order' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-order' $gd) '^worker-site\s+parent install 9\s+the worker patches NetNode method Dispose '
  $gd = New-GPatchData 'gpatch-data-worker-sites' @(@{ file = 'worker-targets.tsv'; pattern = 'ldtoken:DeadCellsMultiplayerMod\.SteamWorkerBootstrap'; replacement = 'ldtoken:DeadCellsMultiplayerMod.SteamWorkerBootstrapX' })
  Invoke-Gate 'G-PATCH-seed-worker-sites-pattern' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-sites' $gd) "^worker-sites\s+build/worker-targets\.tsv row \d+ \(S6\)\s+the target's IL in TwinCells\.dll has 0 site"
  $gd = New-GPatchData 'gpatch-data-worker-count' @(@{ file = 'transpilers.tsv'; pattern = '(?m)^(16\t18-SteamInvite\t[^\t]+\t[^\t]+\t)6\t'; replacement = "`${1}4`t" })
  Invoke-Gate 'G-PATCH-seed-worker-count' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-count' $gd) "^worker-sites\s+build/worker-targets\.tsv row \d+ \(S2\)\s+the target's IL in TwinCells\.dll has 6 site\(s\) .* slot 16 expects 4"
  $gd = New-GPatchData 'gpatch-data-worker-slot' @(@{ file = 'worker-targets.tsv'; pattern = '(?m)^(W1\t[^\t]+\t[^\t]+\t)21\t'; replacement = "`${1}15`t" })
  Invoke-Gate 'G-PATCH-seed-worker-slot-twice' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-slot' $gd) '^transpiler\s+build/transpilers\.tsv row \d+\s+selfAsserted slot 15 is named by 2 build/worker-targets\.tsv rows'
  $gd = New-GPatchData 'gpatch-data-worker-ni-missing' @(@{ file = 'not-installed.tsv'; pattern = '(?m)^18-SteamInvite\t[^\t]*::HandleCommand\([^\r\n]*\r?\n'; replacement = '' })
  Invoke-Gate 'G-PATCH-seed-worker-ni-missing' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-ni-missing' $gd) '^not-installed\s+build/not-installed\.tsv\s+the worker-process target DeadCellsMultiplayerMod\.SteamP2PWorker::HandleCommand\(.* has 0 process:worker rows'
  $gd = New-GPatchData 'gpatch-data-worker-ni-foreign' @(@{ file = 'not-installed.tsv'; append = "07-Frame`tModCore.Hooks.HookOrigClosure::.ctor(*)`tprocess:worker" })
  Invoke-Gate 'G-PATCH-seed-worker-ni-foreign' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-ni-foreign' $gd) "^not-installed\s+build/not-installed\.tsv row \d+\s+process:worker is part 18-SteamInvite's reason only, not 07-Frame's"
  $gd = New-GPatchData 'gpatch-data-worker-file'
  Remove-Item -LiteralPath (Join-Path $gd 'build\worker-targets.tsv')
  Invoke-Gate 'G-PATCH-seed-worker-targets-missing' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-worker-file' $gd) '^worker\s+build/worker-targets\.tsv\s+missing: the build has TwinCells\.SteamWorker\.dll'
  # legacy-pins.tsv: a relied-on legacy body with its real hash passes, with a wrong hash fails (changed=1)
  $pinOut = & $pwsh -NoProfile -File (Join-Path $GateDir 'G-PATCH.ps1') -Build $BuildOut -RefDir $RefDir -PinHash 'NetNode::BuildWelcomeLine|String()'
  $pinHash = (@($pinOut) | Where-Object { $_ -match "^NetNode::BuildWelcomeLine\|String\(\)`t[0-9A-F]{64}$" } | Select-Object -First 1)
  if (-not $pinHash) { throw "G-PATCH -PinHash printed no hash: $($pinOut -join ' / ')" }
  $pinHash = $pinHash.Split("`t")[1]
  $gd = New-GPatchData 'gpatch-data-pin-ok' @(@{ file = 'legacy-pins.tsv'; append = "relied-on`t30-TransitionGate`tNetNode::BuildWelcomeLine|String()`t$pinHash`tseeded" })
  # M1 B11a: the appended row is row 79 (78 rows: B10's 36, part 20's 41 replica rows and CSF's MatchTrackedNativeLevel). M1 B11b: row 80
  # (+ part 20's relied-on row of the <IsSyncMobByType>b__660_0 closure, risk 10). NET13 B56 dropped three rows of part 24: row 79 again.
  Invoke-Gate 'G-PATCH-legacy-pin-ok' 0 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-pin-ok' $gd) ' legacyPins=79 changed=0 .* PASS$'
  $gd = New-GPatchData 'gpatch-data-pin-changed' @(@{ file = 'legacy-pins.tsv'; append = "relied-on`t30-TransitionGate`tNetNode::BuildWelcomeLine|String()`t$('F' * 64)`tseeded" })
  Invoke-Gate 'G-PATCH-seed-legacy-pin' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-pin-changed' $gd) '^legacy-pin\s+build/legacy-pins\.tsv row 79\s+NetNode::BuildWelcomeLine\|String\(\) body hash [0-9A-F]{16}, pinned FFFFFFFFFFFFFFFF \(changed\)'
  # M1 B6b: part 13's twin row (row 1; SRC PerfPatches.cs:77-79's run-time twin check moved to the build, migration design 2.2 row 13):
  # a twin member whose body differs from IsBossMob's fails (the stand-in twin NetNode::BuildWelcomeLine plays a changed
  # IsBossEncounterCombatant body), and so does the twin row's own hash changed
  $gd = New-GPatchData 'gpatch-data-twin-differs' @(@{ file = 'legacy-pins.tsv'; pattern = '\tDeadCellsMultiplayerMod\.Mobs\.Bosses\.BossSyncHelpers::IsBossEncounterCombatant\|Boolean\(dc\.en\.Mob\)\t'; replacement = "`tNetNode::BuildWelcomeLine|String()`t" })
  Invoke-Gate 'G-PATCH-seed-twin-differs' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-twin-differs' $gd) '^legacy-pin\s+build/legacy-pins\.tsv row 1\s+twin NetNode::BuildWelcomeLine\|String\(\) body hash [0-9A-F]{16} differs from DeadCellsMultiplayerMod\.Mobs\.Bosses\.BossSyncHelpers::IsBossMob\|Boolean\(dc\.en\.Mob\)'
  $gd = New-GPatchData 'gpatch-data-twin-hash' @(@{ file = 'legacy-pins.tsv'; pattern = '(?m)^(twin\t13-Perf\t[^\t]+\t)[0-9A-F]{64}'; replacement = "`${1}$('0' * 64)" })
  Invoke-Gate 'G-PATCH-seed-twin-hash' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-twin-hash' $gd) '^legacy-pin\s+build/legacy-pins\.tsv row 1\s+DeadCellsMultiplayerMod\.Mobs\.Bosses\.BossSyncHelpers::IsBossMob\|Boolean\(dc\.en\.Mob\) body hash 3FCA1C2568EE4A31, pinned 0000000000000000 \(changed\)'
  # M1 B6 fixes round 1 (finding "part 13's twin row is not required by any correctness gate"): part 13 is built, so its twin
  # row must exist and name the two install targets of PerfPatches::BeforeIsBoss (GPatch.cs RequiredTwins); a twin row whose
  # twin is its own member is refused
  $gd = New-GPatchData 'gpatch-data-twin-dropped' @(@{ file = 'legacy-pins.tsv'; pattern = '(?m)^twin\t13-Perf\t[^\r\n]*(\r?\n)?'; replacement = '' })
  Invoke-Gate 'G-PATCH-seed-twin-dropped' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-twin-dropped' $gd) '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 13-Perf has no twin row naming the two targets of PerfPatches::BeforeIsBoss'
  $gd = New-GPatchData 'gpatch-data-twin-self' @(@{ file = 'legacy-pins.tsv'; pattern = '\tDeadCellsMultiplayerMod\.Mobs\.Bosses\.BossSyncHelpers::IsBossEncounterCombatant\|Boolean\(dc\.en\.Mob\)\t'; replacement = "`tDeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers::IsBossMob|Boolean(dc.en.Mob)`t" })
  Invoke-Gate 'G-PATCH-seed-twin-self' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-twin-self' $gd) '^row\s+build/legacy-pins\.tsv row 1\s+a twin row''s twin member DeadCellsMultiplayerMod\.Mobs\.Bosses\.BossSyncHelpers::IsBossMob\|Boolean\(dc\.en\.Mob\) is its own member'
  # M1 B11b (B11pre-14 / B11a-14: seeds for CoopSyncFixes' replica row; port review risk 10): CSF's MatchTrackedNativeLevel row
  # (row 75, a part body hashed without its leading counter) with another hash fails as changed; the closure row of risk 10 (row 76)
  # naming the next ordinal (what a lambda added before it in MobsSynchronization would make of the name) resolves to no method
  $gd = New-GPatchData 'gpatch-data-csf-replica' @(@{ file = 'legacy-pins.tsv'; pattern = '(?m)^(replica\t20-Opt\tCoopSyncFixes::MatchTrackedNativeLevel\|Boolean\(dc\.pr\.Level,Boolean&\)\t)[0-9A-F]{64}'; replacement = "`${1}$('0' * 64)" })
  Invoke-Gate 'G-PATCH-seed-csf-replica-hash' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-csf-replica' $gd) '^legacy-pin\s+build/legacy-pins\.tsv row 75\s+CoopSyncFixes::MatchTrackedNativeLevel\|Boolean\(dc\.pr\.Level,Boolean&\) body hash 3D9017FC45559F1F, pinned 0000000000000000 \(changed\)'
  $gd = New-GPatchData 'gpatch-data-closure-ordinal' @(@{ file = 'legacy-pins.tsv'; pattern = '<IsSyncMobByType>b__660_0\|'; replacement = '<IsSyncMobByType>b__660_1|' })
  Invoke-Gate 'G-PATCH-seed-closure-ordinal' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-closure-ordinal' $gd) '^legacy-pin\s+build/legacy-pins\.tsv row 76\s+DeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization/<>c::<IsSyncMobByType>b__660_1\|Boolean\(System\.Type\): 0 method\(s\) with that signature and a body, not one'
  # M1 B11 fixes round 1 (verifier findings "part 20's replica and relied-on rows are not required by any correctness gate", "no
  # completeness rule for replica rows"; plant pl17 passed G-PATCH with legacyPins=77): GPatch.cs RequiredPins. A dropped replica row
  # (MobsSynchronization.IsWithinRangeBox, A3's callee), CSF's dropped MatchTrackedNativeLevel row and the closure row of risk 10
  # turned into a replica row each fail "legacy-pin" for the required member
  foreach ($rq in @(
      @('gpatch-required-range-dropped', '(?m)^replica\t20-Opt\tDeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::IsWithinRangeBox\|[^\r\n]*\r?\n', '', '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 20-Opt has 0 replica row\(s\) of DeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::IsWithinRangeBox\|Boolean\(dc\.en\.Mob,dc\.Entity,Double,Double\), not 1 \(a required pin: SRC OptHostRules\.cs:184'),
      @('gpatch-required-csf-dropped', '(?m)^replica\t20-Opt\tCoopSyncFixes::MatchTrackedNativeLevel\|[^\r\n]*\r?\n', '', '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 20-Opt has 0 replica row\(s\) of CoopSyncFixes::MatchTrackedNativeLevel\|Boolean\(dc\.pr\.Level,Boolean&\), not 1'),
      @('gpatch-required-closure-kind', '(?m)^relied-on(\t20-Opt\tDeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization/<>c::<IsSyncMobByType>b__660_0\|)', 'replica$1', '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 20-Opt has 0 relied-on row\(s\) of DeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization/<>c::<IsSyncMobByType>b__660_0\|Boolean\(System\.Type\), not 1'))) {
    $gd = New-GPatchData "$($rq[0])-data" @(@{ file = 'legacy-pins.tsv'; pattern = $rq[1]; replacement = $rq[2] })
    Invoke-Gate "G-PATCH-seed-$($rq[0].Substring(7))" 1 'G-PATCH.ps1' (GPatchArgs $BuildOut "$($rq[0])-report" $gd) $rq[3]
  }
  # M1 B12a (gaps G7-B12-1 and G11-B12-8: B7's lp-drop-29, lp-drop-21-b and n6-relied-row-deleted passed G-PATCH): RequiredPins
  # holds every relied-on row of parts 21, 22, 24, 28, 29 and 30; dropping one, or turning one into another kind, fails "legacy-pin"
  foreach ($rq in @(
      @('gpatch-required-reliedon-29', '(?m)^relied-on\t29-ReviveCost\tNetNode::get_id\|[^\r\n]*\r?\n', '', '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 29-ReviveCost has 0 relied-on row\(s\) of NetNode::get_id\|Int32\(\), not 1 \(a required pin: SRC CoopReviveCostRules\.cs:123'),
      @('gpatch-required-reliedon-21', '(?m)^relied-on\t21-BossOutro\tDeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::RunClientAuthoritativeBossDeath\|[^\r\n]*\r?\n', '', '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 21-BossOutro has 0 relied-on row\(s\) of DeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::RunClientAuthoritativeBossDeath\|Void\(dc\.en\.Mob,String\), not 1'),
      @('gpatch-required-reliedon-22-kind', '(?m)^relied-on(\t22-BossTarget\tDeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::TrySetNemesisTargetExact\|)', 'replica$1', '^legacy-pin\s+build/legacy-pins\.tsv\s+built part 22-BossTarget has 0 relied-on row\(s\) of DeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::TrySetNemesisTargetExact\|Void\(dc\.en\.Mob,dc\.Entity\), not 1'))) {
    $gd = New-GPatchData "$($rq[0])-data" @(@{ file = 'legacy-pins.tsv'; pattern = $rq[1]; replacement = $rq[2] })
    Invoke-Gate "G-PATCH-seed-$($rq[0].Substring(7))" 1 'G-PATCH.ps1' (GPatchArgs $BuildOut "$($rq[0])-report" $gd) $rq[3]
  }
  # M2 DualSense: the archived P1 marker cannot excuse an existing M1 install.
  $priorTarget = ('27-Pad','event:dc.Hook__Options::load','post-p1','seeded: present in M1') -join [char]9
  $gd = New-GPatchData 'gpatch-post-p1-legacy-data' @(@{ file = 'not-installed.tsv'; append = $priorTarget })
  Invoke-Gate 'G-PATCH-seed-post-p1-legacy' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-post-p1-legacy-report' $gd) '^not-installed\s+build/not-installed\.tsv row \d+\s+post-p1 is reserved for the M2 DualSense and CoopGuide installs'

  # M1 B12a (gap G7-B12-2: B7's ni27-row-dropped, ni27-load-hook-excused and ni27-foreign-part passed G-PATCH): physical-pad is the
  # reason of part 27's two pad hooks only, one row each
  $gd = New-GPatchData 'gpatch-pad-row-dropped-data' @(@{ file = 'not-installed.tsv'; pattern = "(?m)^27-Pad\tevent:dc\.tool\.Hook_Controller::onPadEnabled\tphysical-pad\t[^\r\n]*\r?\n"; replacement = '' })
  Invoke-Gate 'G-PATCH-seed-pad-row-dropped' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-pad-row-dropped-report' $gd) '^not-installed\s+build/not-installed\.tsv\s+built part 27-Pad has 0 physical-pad row\(s\) for event:dc\.tool\.Hook_Controller::onPadEnabled, not 1'
  $gd = New-GPatchData 'gpatch-pad-load-hook-data' @(@{ file = 'not-installed.tsv'; append = "27-Pad`tevent:dc.Hook__Options::load`tphysical-pad`tseeded: the load hook fires at every start" })
  Invoke-Gate 'G-PATCH-seed-pad-load-hook' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-pad-load-hook-report' $gd) '^not-installed\s+build/not-installed\.tsv row \d+\s+physical-pad is the reason of part 27''s two pad hooks only .*, not of 27-Pad event:dc\.Hook__Options::load$'
  $gd = New-GPatchData 'gpatch-pad-foreign-data' @(@{ file = 'not-installed.tsv'; append = "26-Nameplate`tDeadCellsMultiplayerMod.GhostHero::UpdateLabels()`tphysical-pad`tseeded: another part's target" })
  Invoke-Gate 'G-PATCH-seed-pad-foreign-part' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-pad-foreign-report' $gd) '^not-installed\s+build/not-installed\.tsv row \d+\s+physical-pad is the reason of part 27''s two pad hooks only .*, not of 26-Nameplate DeadCellsMultiplayerMod\.GhostHero::UpdateLabels\(\)$'
  # M1 B12a (B12-pre review, "'no patch' plan corrections are not checked to exist"): a misspelt 'no patch' key fails "rewrite-target";
  # -M1Exit without docs/rewrite-targets.tsv fails too
  $gd = New-GPatchData 'gpatch-nopatch-key-data' @(@{ file = '..\docs\rewrite-targets.tsv'; pattern = '\tNetNode::RecvLoop\('; replacement = "`tNetNode::RecvLoopX(" })
  # M1 B12a fixes, round 1: the location is the file line of docs/rewrite-targets.tsv (62 for RecvLoop), and the info line counts
  # the resolved rows (one of them fails here, so it is not n/n)
  Invoke-Gate 'G-PATCH-seed-nopatch-key' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-nopatch-key-report' $gd) '^rewrite-target\s+docs/rewrite-targets\.tsv line 62\s+M2a-receive-backpressure: the ''no patch'' key NetNode::RecvLoopX\(.*\) resolves to 0 member\(s\), not one'
  # M2 BETA1 B2: 22 'no patch' rows (B1's 23 less the EnterLocalFakeDeath breadcrumb, which m2-dualsense turned into its
  # 27-Pad downed postfix row); the seeded key leaves 21 of them resolved
  Invoke-Gate 'G-PATCH-seed-nopatch-key-count' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-nopatch-key-count-report' $gd) '^rewrite targets: 21/22 ''no patch'' row\(s\) of docs/rewrite-targets\.tsv resolved to one member \(plan corrections\)$'
  $gd = New-GPatchData 'gpatch-nopatch-nodocs-data'
  Remove-Item -LiteralPath (Join-Path $gd 'docs') -Recurse
  Invoke-Gate 'G-PATCH-seed-m1exit-no-rewrites' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-nopatch-nodocs-report' $gd @('-M1Exit')) '^rewrite-target\s+docs/rewrite-targets\.tsv\s+missing \(the M1 exit needs its plan corrections checked\)'
  # M1 B12b: docs/patch-target-map.tsv equals a fresh generation (a copy of the data with the committed map passes; an edited map line and
  # data the generator fails on are caught; -M1Exit without the map fails); an env: reason must name a switch of docs/switches.md (and
  # -M1Exit needs that file); -M1Exit needs at least one "no patch" row (gap G12-B12b-3: comments only, or no correction left)
  Invoke-Gate 'G-PATCH-copy-map-baseline' 0 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-map-copy-report' (New-GPatchData 'gpatch-map-copy-data' -WithMap)) '^patch-target map: docs/patch-target-map\.tsv equals a fresh generation \(\d+ lines; generator with docs/p1-counters\.tsv, docs/r-evidence\.tsv: gen-patch-target-map: OK ' 
  $gd = New-GPatchData 'gpatch-map-stale-data' @(@{ file = '..\docs\patch-target-map.tsv'; pattern = '(?m)^# columns: '; replacement = '# Columns: ' }) -WithMap
  Invoke-Gate 'G-PATCH-seed-map-stale' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-map-stale-report' $gd) '^map\s+docs/patch-target-map\.tsv line 3\s+differs from a fresh generation'
  $gd = New-GPatchData 'gpatch-map-genfail-data' @(@{ file = 'not-installed.tsv'; append = "27-Pad`tevent:dc.Hook__Options::load`tno-row-yet`tseeded: the load hook fires at every start (a stale no-row-yet)" }) -WithMap
  Invoke-Gate 'G-PATCH-seed-map-generator-fails' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-map-genfail-report' $gd) '^map\s+docs/patch-target-map\.tsv\s+no fresh generation to compare with: build/gen-patch-target-map\.ps1 exit 1: gen-patch-target-map: FAIL '
  Invoke-Gate 'G-PATCH-seed-m1exit-no-map' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-m1exit-no-map-report' (New-GPatchData 'gpatch-m1exit-no-map-data') @('-M1Exit')) '^map\s+docs/patch-target-map\.tsv\s+missing \(the M1 exit needs the committed map'
  $gd = New-GPatchData 'gpatch-env-switch-data' @(@{ file = 'not-installed.tsv'; append = "07-Frame`tevent:dc.Hook_Boot::render`tenv:COOP_SYNC_DISABLE_COLOURS=1`tseeded: a misspelt switch" })
  Invoke-Gate 'G-PATCH-seed-env-unknown-switch' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-env-switch-report' $gd) '^not-installed\s+build/not-installed\.tsv row \d+\s+env reason names COOP_SYNC_DISABLE_COLOURS, which is no switch name of docs/switches\.md$'
  $negatedEnvironmentReason = "07-Frame`tevent:dc.Hook_Boot::render`tenv:TC_GUIDE_DISABLE!=1`tseeded: negated switch value"
  $gd = New-GPatchData 'gpatch-env-negated-data' @(@{ file = 'not-installed.tsv'; append = $negatedEnvironmentReason })
  Invoke-Gate 'G-PATCH-seed-env-negated' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-env-negated-report' $gd) '^row\s+build/not-installed\.tsv row \d+\s+reason env:TC_GUIDE_DISABLE!=1 is not env:'
  $gd = New-GPatchData 'gpatch-no-switches-data'; Remove-Item -LiteralPath (Join-Path $gd 'docs\switches.md')
  Invoke-Gate 'G-PATCH-seed-m1exit-no-switches' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-no-switches-report' $gd @('-M1Exit')) '^not-installed\s+docs/switches\.md\s+missing'
  $gd = New-GPatchData 'gpatch-no-nopatch-data' @(@{ file = '..\docs\rewrite-targets.tsv'; pattern = "(?m)^[^\r\n]*\tno patch\t[^\r\n]*\r?\n"; replacement = ''; all = $true })
  Invoke-Gate 'G-PATCH-seed-m1exit-no-nopatch' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-no-nopatch-report' $gd @('-M1Exit')) '^rewrite-target\s+docs/rewrite-targets\.tsv\s+no ''no patch'' row \(the M1 exit needs PLAN 9\.1''s plan corrections'
  $gd = New-GPatchData 'gpatch-comments-only-data' @(@{ file = '..\docs\rewrite-targets.tsv'; pattern = "(?m)^[^#\r\n][^\r\n]*\r?\n"; replacement = ''; all = $true })
  Invoke-Gate 'G-PATCH-seed-m1exit-comments-only' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-comments-only-report' $gd @('-M1Exit')) '^rewrite targets: 0/0 ''no patch'' row'
  # M1 B11b (gap G6-B7-2 of offline verification: B6's seeds dccm-bind-dropped and s11-dccm-bind-removed passed every gate): a bind
  # row a built part still needs, dropped (part 09's HashlinkHookManager.hooks, part 20's .callback and Config`1.Save), fails "dccm-bind"
  # at the lookup's method; a reviewed name row dropped (OptClient.Bind's "Config") fails the same way; a stale and a redundant name row fail
  foreach ($db in @(
      @('gpatch-dccm-bind-hooks', "(?m)^bind\t09-Load\tModCore\.Hooks\.HashlinkHookManager::hooks\t[^\r\n]*\r?\n", '', '^dccm-bind\s+ChainCache::Install\s+ldstr "hooks" \(System\.Type::GetField\) names a member of DCCM type\(s\) .*: part 09-Load has no bind row naming ''hooks'''),
      @('gpatch-dccm-bind-opt-callback', "(?m)^bind\t20-Opt\tModCore\.Hooks\.HashlinkHookManager::callback\t[^\r\n]*\r?\n", '', '^dccm-bind\s+OptHost::BindHookManagers\s+ldstr "callback" \(helper OptCore::Field\) .*: part 20-Opt has no bind row naming ''callback'''),
      @('gpatch-dccm-bind-opt-save', "(?m)^bind\t20-Opt\tModCore\.Storage\.Config``1::Save\t[^\r\n]*\r?\n", '', '^dccm-bind\s+OptClient::Bind\s+ldstr "Save" \(helper OptClient::<Bind>g__Cf\|\d+_\d+\) .*: part 20-Opt has no bind row naming ''Save'''),
      @('gpatch-dccm-name-dropped', "(?m)^name\t20-Opt\tOptClient::Bind `"Config`"\t[^\r\n]*\r?\n", '', '^dccm-bind\s+OptClient::Bind\s+ldstr "Config" \(helper OptClient::ReadOnly\) .*no reviewed name row ''OptClient::Bind "Config"'''))) {
    $gd = New-GPatchData "$($db[0])-data" @(@{ file = 'dccm-targets.txt'; pattern = $db[1]; replacement = $db[2] })
    Invoke-Gate "G-PATCH-seed-$($db[0].Substring(7))" 1 'G-PATCH.ps1' (GPatchArgs $BuildOut "$($db[0])-report" $gd) $db[3]
  }
  $gd = New-GPatchData 'gpatch-dccm-name-stale-data' @(@{ file = 'dccm-targets.txt'; append = "name`t20-Opt`tOptClient::Bind `"Label`"`tseeded: no such lookup in that method" })
  Invoke-Gate 'G-PATCH-seed-dccm-name-stale' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-dccm-name-stale-report' $gd) '^dccm-bind\s+build/dccm-targets\.txt row \d+\s+name row OptClient::Bind "Label" of built part 20-Opt matches no by-name lookup of a DCCM member name in that method \(stale row\)'
  $gd = New-GPatchData 'gpatch-dccm-name-redundant-data' @(@{ file = 'dccm-targets.txt'; append = "name`t09-Load`tChainCache::Install `"hooks`"`tseeded: the part has a bind row of that name" })
  Invoke-Gate 'G-PATCH-seed-dccm-name-redundant' 1 'G-PATCH.ps1' (GPatchArgs $BuildOut 'gpatch-dccm-name-redundant-report' $gd) '^dccm-bind\s+build/dccm-targets\.txt row \d+\s+name row ChainCache::Install "hooks" is redundant: part 09-Load has a bind or target row naming ''hooks'''
  # ---------- the patch-target map generator (M1 B12a): build/gen-patch-target-map.ps1 on seeded copies of its inputs ----------
  # The B12-pre self-test (offline verification, outside the repository) moved here, plus one case per B12a rule
  # (the B12-pre review): a same-milestone rewrite that contradicts the retirement (CSF #114 filed under 28 again; a disagreeing
  # absorbed/deleted), a misspelt part in either file, a pending part once every module is built and under -M1Exit, the sub-feature
  # names pinned by docs/retirement.tsv (gap G7-B12-1), and the install-list rules (state "installed" only; -ModuleLog's off,
  # not-built and failed modules excused).
  $mapGen = Join-Path $RepoRoot 'build\gen-patch-target-map.ps1'
  function New-MapData([string]$name, [object[]]$edits = @()) {
    $root = Join-Path $WorkDir "$name\root"
    # M1 B12b: also docs/switches.md (the env: reasons are checked against its names) and the committed P1 inputs of the map
    foreach ($rel in 'build\patch-targets.txt', 'build\patch-methods.tsv', 'build\subfeatures.tsv', 'build\not-installed.tsv', 'build\legacy-pins.tsv', 'build\transpilers.tsv', 'build\worker-targets.tsv', 'docs\rewrite-targets.tsv', 'docs\retirement.tsv', 'docs\switches.md', 'docs\p1-counters.tsv', 'docs\r-evidence.tsv', 'docs\patch-target-map.tsv') {
      New-Item -ItemType Directory -Force -Path (Split-Path (Join-Path $root $rel) -Parent) | Out-Null
      Copy-Item -LiteralPath (Join-Path $RepoRoot $rel) -Destination (Join-Path $root $rel)
    }
    foreach ($e in $edits) {
      $p = Join-Path $root $e.file
      if ($e.append) { [IO.File]::AppendAllText($p, $e.append + "`r`n", [Text.UTF8Encoding]::new($false)); continue }
      $text = [IO.File]::ReadAllText($p)
      $nm = [regex]::Matches($text, $e.pattern).Count
      if (($e.all -and $nm -lt 1) -or (-not $e.all -and $nm -ne 1)) { throw "map seed $name`: pattern '$($e.pattern)' does not match $(if ($e.all) { 'at all' } else { 'once' }) in $($e.file)" }
      [IO.File]::WriteAllText($p, [regex]::Replace($text, $e.pattern, $e.replacement), [Text.UTF8Encoding]::new($false))
    }
    $root
  }
  function Invoke-MapGen([string]$name, [int]$expected, [string]$root, [string[]]$extra, [string[]]$mustMatch) {
    $log = Join-Path $WorkDir "$name.log"
    & $pwsh -NoProfile -File $mapGen -OutDir (Join-Path $WorkDir "$name\out") -RepoRoot $root @extra *> $log
    $code = $LASTEXITCODE
    $ok = $code -eq $expected
    foreach ($m in $mustMatch) { if ($ok -and -not [bool](Select-String -LiteralPath $log -Pattern $m -Quiet)) { $ok = $false } }
    $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^gen-patch-target-map(:| ERROR)' } | Select-Object -Last 1) -join ' / '
    $script:results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f $name, $expected, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
    if (-not $ok) { $script:bad++ }
  }
  # a synthetic install list of a C run (docs/log-grammar.tsv file.install-row): every install and parent worker row, state as given
  function New-InstallList([string]$root, [string]$path, [scriptblock]$state) {
    $lines = @("# module`tpart`tkind`towner`ttarget`tmethod`tcounter`tstate`tflags")
    foreach ($l in [IO.File]::ReadAllLines((Join-Path $root 'build\patch-targets.txt'))) {
      if (-not $l -or $l.StartsWith('#')) { continue }; $c = $l.Split("`t"); if ($c[1] -eq 'reverse') { continue }
      $st = & $state $c[0] $c[2]; if ($null -eq $st) { continue }
      $lines += "$($c[0].Substring(0, 2))`tPart`t$($c[1])`t$($c[4])`t$($c[2])`t$($c[3])`t-`t$st`t-"
    }
    foreach ($l in [IO.File]::ReadAllLines((Join-Path $root 'build\worker-targets.tsv'))) {
      if (-not $l -or $l.StartsWith('#')) { continue }; $c = $l.Split("`t"); if ($c[1] -ne 'parent') { continue }
      $st = & $state '18-SteamInvite' $c[7]; if ($null -eq $st) { continue }
      $lines += "18`tCoopSteamInviteFix`tprefix`t$($c[2])`t$($c[7])`t-`t-`t$st`tadopted"
    }
    [IO.File]::WriteAllLines($path, [string[]]$lines)
    $path
  }
  $mr = New-MapData 'map-baseline'
  Invoke-MapGen 'map-baseline' 0 $mr @() @('^gen-patch-target-map: OK rows=\d+ .* pendingParts=0 problems=0$')
  Invoke-MapGen 'map-baseline-m1exit' 0 $mr @('-M1Exit') @('^gen-patch-target-map checks: subfeatures=PASS status=PASS retirement=PASS rewrites=PASS pending=PASS ', '^gen-patch-target-map: OK .* pendingParts=0 problems=0$')
  # the B12-pre cases: a dropped retirement row, a rewrite row without a patch, a stale "no patch", an ambiguous rewrite
  $mr = New-MapData 'map-seed-retirement-dropped' @(@{ file = 'docs\retirement.tsv'; pattern = "(?m)^05-DownedAnchor\t[^\r\n]*\r?\n"; replacement = '' })
  Invoke-MapGen 'map-seed-retirement-dropped' 1 $mr @() @('^problem: retirement: no docs/retirement\.tsv row for 05-DownedAnchor supported-downed-anchor$')
  $mr = New-MapData 'map-seed-rewrite-without-patch' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^(M4-life-state\tM4\tDeadCellsMultiplayerMod\.ModEntry::ResolvePreferredCameraTarget\(dc\.Entity\)\t-\t-\t)no patch\t"; replacement = "`${1}must still fire`t" })
  Invoke-MapGen 'map-seed-rewrite-without-patch' 1 $mr @() @('^problem: rewrites: the row matches no patch \(a plan correction must say ''no patch''\): M4-life-state ')
  $mr = New-MapData 'map-seed-stale-correction' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^(M2a-frame-scheduler\tM2a\tDeadCellsMultiplayerMod\.ModEntry::OnFrameUpdate\(System\.Double\)\t-\t-\t)must still fire\t"; replacement = "`${1}no patch`t" })
  Invoke-MapGen 'map-seed-stale-correction' 1 $mr @() @('^problem: rewrites: stale plan correction \(''no patch'', but ')
  $mr = New-MapData 'map-seed-ambiguous' @(@{ file = 'docs\rewrite-targets.tsv'; append = "M2a-frame-scheduler`tM2a`tDeadCellsMultiplayerMod.ModEntry::OnFrameUpdate(System.Double)`t03-Diag`t-`tmust still fire`tseeded`t" })
  Invoke-MapGen 'map-seed-ambiguous' 1 $mr @() @('^problem: rewrites: ambiguous rows of M2a-frame-scheduler for 03-Diag ')
  # M1 B12a, same milestone: CSF #114 filed under 28-cinematic-presentation again reads "deleted in M2a" under a target-only "must
  # still fire" of M2a (the B12-pre review's medium finding), and a same-milestone "absorbed" against a "deleted" retirement fails
  $mr = New-MapData 'map-seed-114-under-28' @(@{ file = 'build\subfeatures.tsv'; pattern = "(?m)^(19-SyncFixes\tparts\tCoopSyncFixes::ObserveReceivedLineAge\t)29-elevators\t"; replacement = "`${1}28-cinematic-presentation`t" })
  Invoke-MapGen 'map-seed-114-under-28' 1 $mr @() @('^problem: rewrites: M2a-receive-backpressure says ''must still fire'' in M2a for 19-SyncFixes 28-cinematic-presentation on NetNode::TryHandleFastPathLine\(System\.String,System\.Nullable`1<System\.Int32>\), where docs/retirement\.tsv retires it \(''deleted in M2a''\)')
  $mr = New-MapData 'map-seed-same-milestone-status' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^(M2a-frame-scheduler\tM2a\tDeadCellsMultiplayerMod\.ModEntry::PresentRemotePresence\(\)\t04-DialogPresence\t-\t)deleted\t"; replacement = "`${1}absorbed`t" })
  Invoke-MapGen 'map-seed-same-milestone-status' 1 $mr @() @('^problem: rewrites: M2a-frame-scheduler says ''absorbed'' in M2a for 04-DialogPresence live-partner-in-dialog on DeadCellsMultiplayerMod\.ModEntry::PresentRemotePresence\(\), where docs/retirement\.tsv retires it \(''deleted in M2a''\)')
  # part 24's Part A kept until R-final: M3's absorbing row then comes before the retirement (the B12-pre review's second medium; NET13 B56
  # deleted Part B, which this seed used before)
  $mr = New-MapData 'map-seed-combo-a-kept' @(@{ file = 'docs\retirement.tsv'; pattern = "(?m)^(24-Combo\tcombo-part-a\t)absorbed\tM3\t"; replacement = "`${1}kept`tR-final`t" })
  Invoke-MapGen 'map-seed-combo-a-kept' 1 $mr @() @('^problem: rewrites: M3-remote-intent-applier says ''absorbed'' in M3 for 24-Combo combo-part-a on DeadCellsMultiplayerMod\.Mobs\.MobsSynchronization\.MobsSynchronization::TryReplayIncomingSpecialHitReaction\(dc\.en\.Mob,System\.Double\), before its retirement milestone R-final')
  # misspelt parts (a built module number under another name) are malformed, not pending; a part number no module has is pending,
  # which fails once all 30 are built
  $mr = New-MapData 'map-seed-misspelt-retirement' @(@{ file = 'docs\retirement.tsv'; pattern = "(?m)^21-BossOutro\t"; replacement = "21-BossOut`t" })
  Invoke-MapGen 'map-seed-misspelt-retirement' 1 $mr @() @('^problem: retirement: malformed part ''21-BossOut'': module 21 is built as 21-BossOutro$')
  $mr = New-MapData 'map-seed-misspelt-rewrite' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^(M4-deaths-held\tM4\t[^\t]+\t)19-SyncFixes\t"; replacement = "`${1}19-SyncFix`t" })
  Invoke-MapGen 'map-seed-misspelt-rewrite' 1 $mr @() @('^problem: rewrites: malformed part \(module 19 is built as 19-SyncFixes\): M4-deaths-held ')
  $mr = New-MapData 'map-seed-pending-all-built' @(@{ file = 'docs\retirement.tsv'; append = "32-Extra`t-`tdeleted`tM2a`tseeded`tno such module" })
  Invoke-MapGen 'map-seed-pending-all-built' 1 $mr @() @('^problem: pending: 32-Extra has docs/ rows but is not built \(all 30 module numbers are built')
  # the sub-feature names of the built parts are pinned by docs/retirement.tsv (gap G7-B12-1, B7's sf-rename-27)
  $mr = New-MapData 'map-seed-subfeature-renamed' @(@{ file = 'build\subfeatures.tsv'; pattern = "(?m)^(27-Pad\tparts\t[^\t]+\t)pad-glyph-name\t"; replacement = "`${1}pad-glyph`t" })
  Invoke-MapGen 'map-seed-subfeature-renamed' 1 $mr @() @('^problem: retirement: no docs/retirement\.tsv row for 27-Pad pad-glyph$')
  # M1 B12a fixes, round 1 (verifier plants later-ms-msf, later-ms-msf2, ret-kept-m4, map-noret, map-norw): a part- or
  # sub-feature-specific "must still fire" after the patch's retirement (CSF 28 deleted in M2a, part 26 absorbed in M2b) fails;
  # "kept" needs R-final; a missing docs/retirement.tsv (-M1Exit) or docs/rewrite-targets.tsv (all 30 built) fails
  $mr = New-MapData 'map-seed-later-msf' @(@{ file = 'docs\rewrite-targets.tsv'; append = "M6-handshake-admission`tM6`tNetNode::BuildHelloLine()`t19-SyncFixes`t28-cinematic-presentation`tmust still fire`tseeded`t" })
  Invoke-MapGen 'map-seed-later-msf' 1 $mr @() @('^problem: rewrites: M6-handshake-admission says ''must still fire'' in M6 for 19-SyncFixes 28-cinematic-presentation on NetNode::BuildHelloLine\(\), after docs/retirement\.tsv retires it \(''deleted in M2a''\)')
  $mr = New-MapData 'map-seed-later-msf-part' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^(M5-menu-hud\tM5\tDeadCellsMultiplayerMod\.GhostHero::UpdateLabels\(\)\t26-Nameplate\t-\t)absorbed\t"; replacement = "`${1}must still fire`t" })
  Invoke-MapGen 'map-seed-later-msf-part' 1 $mr @() @('^problem: rewrites: M5-menu-hud says ''must still fire'' in M5 for 26-Nameplate nameplate-look on DeadCellsMultiplayerMod\.GhostHero::UpdateLabels\(\), after docs/retirement\.tsv retires it \(''absorbed in M2b''\)')
  $mr = New-MapData 'map-seed-kept-m4' @(@{ file = 'docs\retirement.tsv'; pattern = "(?m)^(27-Pad\tpad-glyph-name\t)kept\tR-final\t"; replacement = "`${1}kept`tM4`t" })
  Invoke-MapGen 'map-seed-kept-m4' 1 $mr @() @('^problem: retirement: 27-Pad pad-glyph-name: status ''kept'' needs milestone R-final \(got ''M4''')
  $mr = New-MapData 'map-seed-no-retirement'
  Remove-Item -LiteralPath (Join-Path $mr 'docs\retirement.tsv')
  Invoke-MapGen 'map-seed-no-retirement' 1 $mr @('-M1Exit') @('^problem: retirement: docs/retirement\.tsv is missing \(-M1Exit\)', 'statuses=0/')
  $mr = New-MapData 'map-seed-no-rewrites'
  Remove-Item -LiteralPath (Join-Path $mr 'docs\rewrite-targets.tsv')
  Invoke-MapGen 'map-seed-no-rewrites' 1 $mr @() @('^problem: rewrites: docs/rewrite-targets\.tsv is missing \(all 30 module numbers are built\)')
  # M1 B12a fixes, round 1 (PLAN 9.1 M6 row, "CSF 13: must still fire inside the single replay"): CSF 13's HandleLine prefix carries
  # its M6 obligation in the generated map
  $mapTsv = Join-Path $WorkDir 'map-baseline\out\patch-target-map.tsv'
  $csf13 = "^19-SyncFixes`t13-world-join`tprefix`tNetNode::HandleLine\(System\.String,System\.Nullable``1<System\.Int32>,System\.String&\)`tCoopSyncFixes::ReadWorldLine`t[^`t]*`t[^`t]*`t[^`t]*`tmust still fire \(M2a-message-registry, M2b-handleline-ordinal, M6-handshake-admission\); then absorbed in R-level`t"
  $csf13Ok = [bool](Select-String -LiteralPath $mapTsv -Pattern $csf13 -Quiet)
  $script:results.Add(("{0,-34} expected the map row, got {1}: {2}   [{3}]" -f 'map-baseline-csf13-m6', $(if ($csf13Ok) { 'it' } else { 'none' }), $(if ($csf13Ok) { 'OK' } else { 'UNEXPECTED' }), 'patch-target-map.tsv ReadWorldLine'))
  if (-not $csf13Ok) { $script:bad++ }
  # the install list of a C run: complete (PASS); part 27's get_name hook rolled back (its record is no install); part 27 missing
  # from the list (FAIL), and the same with a module log that says CoopPadFix was switched off (excused); -ModuleLog alone is refused
  $mr = New-MapData 'map-install'
  $il = New-InstallList $mr (Join-Path $WorkDir 'map-install-complete.tsv') { param($part, $target) 'installed' }
  Invoke-MapGen 'map-install-complete' 0 $mr @('-InstallList', $il) @('install-list=PASS ')
  $il = New-InstallList $mr (Join-Path $WorkDir 'map-install-rolledback.tsv') { param($part, $target) if ($target -eq 'event:dc.hxd.Hook_Pad::get_name') { 'rolledBack' } else { 'installed' } }
  Invoke-MapGen 'map-seed-install-rolledback' 1 $mr @('-InstallList', $il) @('^problem: install-list: not in the install list and no not-installed\.tsv reason that excuses an install: 27-Pad native event:dc\.hxd\.Hook_Pad::get_name$', 'install-list=FAIL\(1\)')
  $il = New-InstallList $mr (Join-Path $WorkDir 'map-install-no27.tsv') { param($part, $target) if ($part -eq '27-Pad') { $null } else { 'installed' } }
  Invoke-MapGen 'map-seed-install-no27' 1 $mr @('-InstallList', $il) @(
    'install-list=FAIL\(166\)', '27-Pad native event:dc\.en\.Hook_Hero::playStepSound ',
    '27-Pad native event:dc\.en\.Hook_Hero::onLand ', '27-Pad native event:dc\.en\.Hook_Hero::onDie ',
    '27-Pad native event:dc\.hxd\.snd\.Hook_Manager::fillSoundBuffer ',
    '27-Pad native event:dc\.level\.Hook_LevelAudio::playEvent ',
    '27-Pad native event:dc\.level\.Hook_LevelAudio::playEventAt ',
    '27-Pad native event:dc\.level\.Hook_LevelAudio::postUpdate ',
    '27-Pad native event:dc\.level\.Hook_LevelAudio::getSfxChannelGroup ',
    '27-Pad native event:dc\.level\.Hook_LevelAudio::canPlaySfxOn ',
    '27-Pad native event:dc\.hxd\.res\.Hook_Sound::play ',
    '27-Pad native event:dc\.en\.Hook_Grenade::fixedUpdate ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_JumpBeheaded::normalJump ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_JumpCastlevania::normalJump ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_AirJumpBeheaded::onStart ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_AirJumpUppercut::onStart ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_AirJumpBackflip::onStart ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_DodgeRoll::onStart ',
    '27-Pad native event:dc\.en\.Hook_Hero::commonCliffGrabEffect ',
    '27-Pad native event:dc\.en\.inter\.Hook_Door::onActivate ',
    '27-Pad native event:dc\.en\.inter\.Hook_Door::openWithAKick ',
    '27-Pad native event:dc\.Hook_Entity::applyAttackResult ',
    '27-Pad native event:dc\.Hook_Entity::kill ',
    '27-Pad native event:dc\.en\.inter\.Hook_Door::onDamage ',
    '27-Pad native event:dc\.en\.inter\.Hook_Door::onDie ',
    '27-Pad native event:dc\.hxd\.res\.Hook_Loader::loadCache ',
    '27-Pad native event:dc\.en\.inter\.elevator\.Hook_SimpleElevator::onActivate ',
    '27-Pad native event:dc\.en\.inter\.elevator\.Hook_MultiFloorElevator::onActivate ',
    '27-Pad native event:dc\.en\.inter\.elevator\.Hook_PurpleElevator::onActivate ',
    '27-Pad native event:dc\.en\.inter\.Hook_Elevator::fixedUpdate ',
    '27-Pad native event:dc\.en\.inter\.Hook_Elevator::onArrival ',
    '27-Pad native event:dc\.level\.Hook_LevelAudio::playEventOn ',
    '27-Pad native event:dc\.en\.inter\.Hook_Teleport::startTeleport ',
    '27-Pad native event:dc\.en\.inter\.Hook_TreasureChest::open ',
    '27-Pad native event:dc\.en\.loot\.Hook_Gem::pickUp ',
    '27-Pad native event:dc\.en\.Hook_Hero::applyItemPickEffect ',
    '27-Pad native event:dc\.en\.Hook_Hero::onAfterPickItem ',
    '27-Pad native event:dc\.en\.inter\.Hook_UpgradeShrine::onActivate ',
    '27-Pad native event:dc\.tool\.atk\.Hook_AttackData::init ',
    '27-Pad native event:dc\.en\.Hook_Hero::onPerfectParry ',
    '27-Pad native event:dc\.tool\.weap\.Hook_BaseShield::onShieldCounterSuccessful ',
    '27-Pad native event:dc\.en\.mob\.boss\.Hook_KingsHand::stompHit ',
    '27-Pad native event:dc\.en\.loot\.Hook_GoldOre::pickUp ',
    '27-Pad native event:dc\.en\.loot\.Hook_GenericCell::pickUp ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_HealFlask::onStart ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_HealFlask::onCancel ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_HealFlask::onEnd ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_CollectorFlask::onStart ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_CollectorFlask::onCancel ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_CollectorFlask::onEnd ',
    '27-Pad native event:dc\.pow\.Hook__Heal::__constructor__ ',
    '27-Pad native event:dc\.pow\.Hook_Heal::onEnd ',
    '27-Pad native event:dc\.en\.Hook_Hero::postUpdate ',
    '27-Pad native event:dc\.en\.Hook_Hero::onFatalFallStart ',
    '27-Pad native event:dc\.en\.Hook_Hero::onTeleportation ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_DiveAttack::onStart ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_DiveAttack::onOwnerLand ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_DiveAttack::onEnd ',
    '27-Pad native event:dc\.tool\.mainSkills\.Hook_DiveAttack::onCancel ',
    '27-Pad native event:dc\.en\.Hook_Hero::playClimbSfx ',
    '27-Pad native event:dc\.en\.Hook_Hero::stopClimbing ',
    '27-Pad native event:dc\.en\.Hook_Hero::breakBreakableGround ',
    '27-Pad native event:dc\.en\.inter\.Hook_BreakableGround::onDie ',
    '27-Pad native event:dc\.en\.inter\.Hook_VineLadder::onActivate ',
    '27-Pad native event:dc\.en\.inter\.Hook_VineLadder::activate ',
    '27-Pad native event:dc\.en\.Hook_Hero::onAffectChange ',
    '27-Pad native event:dc\.en\.Hook_Hero::curse ',
    '27-Pad native event:dc\.en\.Hook_Hero::reduceCurse ',
    '27-Pad native event:dc\.en\.Hook_Hero::endCurse ',
    '27-Pad native event:dc\.en\.Hook_Mob::onDie ',
    '27-Pad native event:dc\.tool\.atk\.Hook__AttackUtils::createFromDot ',
    '27-Pad native event:dc\.en\.mob\.Hook_BackShield::applyAttackResult ',
    '27-Pad native event:dc\.en\.mob\.Hook_Earthquaker::applyAttackResult ',
    '27-Pad native event:dc\.tool\.weap\.Hook_BaseShield::onOwnerAttackResultReceived ',
    '27-Pad native event:dc\.tool\.weap\.Hook_BaseShield::onShieldBlock ',
    '27-Pad native event:dc\.en\.Hook_Mob::applyAttackResult ',
    '27-Pad native event:dc\.en\.Hook_Hero::onMobDeath ',
    '27-Pad native event:dc\.tool\.weap\.Hook_FlameThrower::tick ',
    '27-Pad native event:dc\.tool\.weap\.Hook_Lightning::tick ',
    '27-Pad native event:dc\.tool\.weap\.Hook_WiggleWhip::tick ',
    '27-Pad native event:dc\.tool\.Hook_Weapon::playReleaseSfx ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldSkill::playReleaseSfx ',
    '27-Pad native event:dc\.tool\.weap\.sh\.Hook_ThunderShield::onShieldHolding ',
    '27-Pad native event:dc\.tool\.weap\.sh\.Hook_ThunderShield::onShieldReleased ',
    '27-Pad native event:dc\.tool\.weap\.Hook_LightningWhip::onExecute ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldSkill::prepare ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldSkill::execute ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldSkill::resetCharge ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldSkill::onDispose ',
    '27-Pad native event:dc\.tool\.Hook_Weapon::interrupt ',
    '27-Pad native event:dc\.en\.mob\.Hook_Boss::setReady ',
    '27-Pad native event:dc\.en\.mob\.Hook_Boss::bossLevelUp ',
    '27-Pad native event:dc\.en\.mob\.Hook_Boss::onDie ',
    '27-Pad native event:dc\.en\.Hook_AmazonManager::onBossFightCinematicStarted ',
    '27-Pad native event:dc\.en\.Hook_AmazonManager::activateDeactivateAmazonsBossRoom ',
    '27-Pad native event:dc\.en\.Hook_AmazonManager::onAmazonDeath ',
    '27-Pad native event:dc\.en\.Hook_AmazonManager::resetBossFightData ',
    '27-Pad native event:dc\.en\.ltrap\.Hook_Spikes::goOut ',
    '27-Pad native event:dc\.en\.ltrap\.Hook_Shooter::trigger ',
    '27-Pad native event:dc\.en\.ltrap\.Hook_RotatingAxes::fixedUpdate ',
    '27-Pad native event:dc\.en\.ltrap\.Hook_RotatingBall::fixedUpdate ',
    '27-Pad native event:dc\.en\.ltrap\.Hook_Spikes::fixedUpdate ',
    '27-Pad native event:dc\.level\.disp\.Hook_Cliff::thunder ',
    '27-Pad native event:dc\.level\.disp\.Hook_DookuArena::thunderSoundDelay ',
    '27-Pad native event:dc\.en\.gr\.Hook_HolyRain::init ',
    '27-Pad native event:dc\.en\.inter\.Hook_BigBell::ring ',
    '27-Pad native event:dc\.cine\.Hook_GotoClockTower::update ',
    '27-Pad native event:dc\.en\.inter\.elevator\.Hook_MultiFloorElevator::onArrival ',
    '27-Pad native event:dc\.en\.inter\.npc\.Hook_CollectorPanelNpc::onActivate ',
    '27-Pad native event:dc\.en\.inter\.npc\.Hook_Blacksmith::onActivate ',
    '27-Pad native event:dc\.en\.inter\.npc\.Hook_SmallBlacksmith::onActivate ',
    '27-Pad native event:dc\.en\.inter\.npc\.Hook_Blacksmith::openUI ',
    '27-Pad native event:dc\.en\.inter\.npc\.Hook_SmallBlacksmith::openUI ',
    '27-Pad native event:dc\.ui\.Hook__CollectorPanel::__constructor__ ',
    '27-Pad native event:dc\.ui\.Hook__ForgeLegendary::__constructor__ ',
    '27-Pad native event:dc\.ui\.Hook__ForgeUnderground::__constructor__ ',
    '27-Pad native event:dc\.ui\.Hook_CollectorPanel::onDispose ',
    '27-Pad native event:dc\.ui\.Hook_ForgeLegendary::onDispose ',
    '27-Pad native event:dc\.ui\.Hook_ForgeUnderground::onDispose ',
    '27-Pad native event:dc\.ui\.Hook_CollectorPanel::tryInvest ',
    '27-Pad native event:dc\.ui\.Hook_ForgeLegendary::onTryToInvest ',
    '27-Pad native event:dc\.tool\.Hook_ItemMetaManager::f_getIngameLootRatio ',
    '27-Pad native event:dc\.ui\.Hook_ForgeUnderground::reforge ',
    '27-Pad native event:dc\.tool\.Hook_InventItem::addAffix ',
    '27-Pad native event:dc\.en\.Hook_Hero::onEquipedItemsChange ',
    '27-Pad native event:dc\.en\.inter\.Hook_ShopBooth::buy ',
    '27-Pad native event:dc\.pr\.Hook_Level::attachSpecialEquipments ',
    '27-Pad native event:dc\.en\.Hook_UsableBody::onActivateHomunculus ',
    '27-Pad native event:dc\.cine\.Hook__HomunculusAnal::__constructor__ ',
    '27-Pad native event:dc\.cine\.Hook_HomunculusAnal::update ',
    '27-Pad native event:dc\.cine\.Hook_HomunculusAnal::spawnHero ',
    '27-Pad native event:dc\.cine\.Hook_HomunculusAnal::onDispose ',
    '27-Pad native event:dc\.en\.Hook_Mob::queueAttack ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldMobSkill::prepareOnOwnerTarget ',
    '27-Pad native event:dc\.tool\.skill\.Hook_OldMobSkill::prepare ')
  # gap G4-B12-2: S1's target is W1's process:worker target too; that reason excuses no missing install of the game-process row
  $ilS1 = New-InstallList $mr (Join-Path $WorkDir 'map-install-no-s1.tsv') { param($part, $target) if ($part -eq '18-SteamInvite' -and $target -like 'DeadCellsMultiplayerMod.SteamConnect::TryCreateLobbyForP2PHost(*') { $null } else { 'installed' } }
  Invoke-MapGen 'map-seed-install-no-s1' 1 $mr @('-InstallList', $ilS1) @('^problem: install-list: not in the install list and no not-installed\.tsv reason that excuses an install: 18-SteamInvite \S+ DeadCellsMultiplayerMod\.SteamConnect::TryCreateLobbyForP2PHost\(', 'install-list=FAIL\(1\)')
  $ml = Join-Path $WorkDir 'map-install-off27.log'
  [IO.File]::WriteAllLines($ml, [string[]]@('[12:00:00 INF] [TwinCells.Modules] start: modules=30 dll=x build=y', '[12:00:00 INF] [TwinCells.Modules] CoopPadFix switched off by TC_PAD_DISABLE'))
  Invoke-MapGen 'map-install-no27-off' 0 $mr @('-InstallList', $il, '-ModuleLog', $ml) @('install-list=PASS \(excused by -ModuleLog: 166 target\(s\) of 1 module\(s\) off, not built or failed: CoopPadFix\)')
  Invoke-MapGen 'map-seed-modulelog-alone' 2 $mr @('-ModuleLog', $ml) @('^gen-patch-target-map ERROR: -ModuleLog belongs to the run of -InstallList$')
  # Every C run sets COOP_SYNC_DISABLE_COLORS=1. The env: row excuses the missing CSF 20 draw hook.
  # Part 7 installs its render bracket under the switch. Removing the CSF 20 reason fails on that target alone.
  $colorsOff = { param($part, $target) if ($part -eq '19-SyncFixes' -and $target -eq 'event:dc.libs.heaps.slib.Hook_HSprite::draw') { $null } else { 'installed' } }
  $il = New-InstallList $mr (Join-Path $WorkDir 'map-install-colors-off.tsv') $colorsOff
  # M1 B12b (gap G12-B12b-4): an env: reason holds only in a run whose environment sets VAR=v (-RunEnv)
  $envOn = Join-Path $WorkDir 'map-env-colors-on.env'; [IO.File]::WriteAllLines($envOn, [string[]]@('COOP_SYNC_DISABLE_COLORS=1', 'COOP_TWO_PLAYER_COLORS=1'))
  $envOff = Join-Path $WorkDir 'map-env-colors-off.env'; [IO.File]::WriteAllLines($envOff, [string[]]@('COOP_TWO_PLAYER_COLORS=1'))
  # M2 BETA1 B2: build/not-installed.tsv holds 165 rows: the merge base's 71, - 1 (part 7's render row, which int8 retired),
  # + 37 of m2-beta1 B1 (33-Difficulty rows) and + 58 of m2-dualsense c43b659 (part 27's DualSense rows)
  # B6 map generation measured 187 not-installed rows, including 22 more part 27 reasons.
  # The 22 additional DualSense targets each contribute two reasons. Only CSF 20 skips the color hook.
  # Beta 1.1 P14 adds three absence reasons for each of the two world health hooks.
  # GcRootTail added two reasons (post-p1 and COOP_FRAME_GCROOT_DISABLE); M2 B11 GC2 removed them with its prefix.
  # M2 CoopGuide adds two absence reasons for each of its three hooks.
  # NET13 B56 removed the ten reasons of part 24's Part B.
  Invoke-MapGen 'map-install-colors-off' 0 $mr @('-InstallList', $il, '-RunEnv', $envOn) @('install-list=PASS \(env: reasons held: 1; role: reasons held: 0\)', 'notInstalled=438 ')
  $mc = New-MapData 'map-seed-install-colors-row' @(@{ file = 'build\not-installed.tsv'; pattern = "(?m)^19-SyncFixes\tevent:dc\.libs\.heaps\.slib\.Hook_HSprite::draw\tenv:COOP_SYNC_DISABLE_COLORS=1\t[^\r\n]*\r?\n"; replacement = '' })
  $il = New-InstallList $mc (Join-Path $WorkDir 'map-install-colors-row.tsv') $colorsOff
  Invoke-MapGen 'map-seed-install-colors-row' 1 $mc @('-InstallList', $il, '-RunEnv', $envOn) @('^problem: install-list: not in the install list and no not-installed\.tsv reason that excuses an install: 19-SyncFixes native event:dc\.libs\.heaps\.slib\.Hook_HSprite::draw$', 'install-list=FAIL\(1\)')
  # M1 B12b (gaps G12-B12b-4, -5): without -RunEnv, or in a run that does not set the switch, the env: reason excuses nothing; a run
  # that sets it and still installs the target fails as a stale reason; -RunEnv alone is refused; a VAR that is no switch name of
  # docs/switches.md, an unknown reason word and (-M1Exit) a missing docs/switches.md fail; run-keyed manifests check each run alone
  $ilOff = Join-Path $WorkDir 'map-install-colors-off.tsv'; $ilAll = Join-Path $WorkDir 'map-install-complete.tsv'
  $guideOffEnv = Join-Path $WorkDir 'map-env-guide-off.env'
  [IO.File]::WriteAllLines($guideOffEnv, [string[]]@('COOP_TWO_PLAYER_COLORS=1', 'TC_GUIDE_DISABLE=1'))
  $withoutGuide = New-InstallList $mr (Join-Path $WorkDir 'map-install-guide-off.tsv') {
    param($part, $target) if ($part -ne '31-CoopGuide') { 'installed' }
  }
  Invoke-MapGen 'map-install-guide-off' 0 $mr @('-InstallList', $withoutGuide, '-RunEnv', $guideOffEnv) @('install-list=PASS \(env: reasons held: 3; role: reasons held: 0\)')
  Invoke-MapGen 'map-seed-install-guide-with-kill-switch' 1 $mr @('-InstallList', $ilAll, '-RunEnv', $guideOffEnv) @('installed although its env:TC_GUIDE_DISABLE=1 reason holds', 'install-list=FAIL\(3\)')
  Invoke-MapGen 'map-seed-install-colors-no-env' 1 $mr @('-InstallList', $ilOff) @('^problem: install-list: not in the install list and no not-installed\.tsv reason that excuses an install: 19-SyncFixes native event:dc\.libs\.heaps\.slib\.Hook_HSprite::draw \(env:COOP_SYNC_DISABLE_COLORS=1 does not hold: no -RunEnv for this run\)$', 'install-list=FAIL\(1\)')
  Invoke-MapGen 'map-seed-install-colors-env-unset' 1 $mr @('-InstallList', $ilOff, '-RunEnv', $envOff) @('^problem: install-list: not in the install list .*19-SyncFixes native event:dc\.libs\.heaps\.slib\.Hook_HSprite::draw \(env:COOP_SYNC_DISABLE_COLORS=1 does not hold in this run\)$', 'install-list=FAIL\(1\)')
  Invoke-MapGen 'map-seed-install-env-stale' 1 $mr @('-InstallList', $ilAll, '-RunEnv', $envOn) @('^problem: install-list: installed although its env:COOP_SYNC_DISABLE_COLORS=1 reason holds in this run \(a stale not-installed\.tsv reason\): 19-SyncFixes native event:dc\.libs\.heaps\.slib\.Hook_HSprite::draw$', 'install-list=FAIL\(1\)')
  Invoke-MapGen 'map-seed-runenv-alone' 2 $mr @('-RunEnv', $envOn) @('^gen-patch-target-map ERROR: -RunEnv belongs to the run of -InstallList$')
  $runs = Join-Path $WorkDir 'map-runs.manifest'; [IO.File]::WriteAllLines($runs, [string[]]@("R1/host=$ilAll", "R1/client=$ilOff"))
  $envs = Join-Path $WorkDir 'map-envs.manifest'; [IO.File]::WriteAllLines($envs, [string[]]@("R1/host=$envOff", "R1/client=$envOn"))
  Invoke-MapGen 'map-install-runs' 0 $mr @('-InstallList', "@$runs", '-RunEnv', "@$envs") @('install-list=PASS \(runs=2; ', '\(env: reasons held: 1; role: reasons held: 0\)')
  $envs2 = Join-Path $WorkDir 'map-envs-2.manifest'; [IO.File]::WriteAllLines($envs2, [string[]]@("R1/host=$envOff", "R1/client=$envOff"))
  Invoke-MapGen 'map-seed-install-runs' 1 $mr @('-InstallList', "@$runs", '-RunEnv', "@$envs2") @('^problem: install-list: R1/client: not in the install list and no not-installed\.tsv reason that excuses an install: 19-SyncFixes native ', 'install-list=FAIL\(1\)')
  $me = New-MapData 'map-seed-env-misspelt' @(@{ file = 'build\not-installed.tsv'; append = "07-Frame`tevent:dc.Hook_Boot::render`tenv:COOP_SYNC_DISABLE_COLOURS=1`tseeded: a misspelt switch" })
  Invoke-MapGen 'map-seed-env-misspelt' 1 $me @() @('^problem: not-installed: 07-Frame event:dc\.Hook_Boot::render: env reason names COOP_SYNC_DISABLE_COLOURS, which is no switch name of docs/switches\.md$')
  $me = New-MapData 'map-seed-env-negated' @(@{ file = 'build\not-installed.tsv'; append = $negatedEnvironmentReason })
  Invoke-MapGen 'map-seed-env-negated' 1 $me @() @('^problem: not-installed: 07-Frame event:dc\.Hook_Boot::render: reason ''env:TC_GUIDE_DISABLE!=1'' is not env:')
  $me = New-MapData 'map-seed-reason-word' @(@{ file = 'build\not-installed.tsv'; append = "07-Frame`tevent:dc.Hook_Boot::render`tbecause`tseeded" })
  Invoke-MapGen 'map-seed-reason-word' 1 $me @() @('^problem: not-installed: 07-Frame event:dc\.Hook_Boot::render: reason ''because'' is not env:')
  $me = New-MapData 'map-seed-no-switches'; Remove-Item -LiteralPath (Join-Path $me 'docs\switches.md')
  Invoke-MapGen 'map-seed-no-switches' 1 $me @('-M1Exit') @('^problem: not-installed: docs/switches\.md is missing \(-M1Exit\)')
  # M1 B12b (gap G12-B12b-3): an emptied or comments-only docs/rewrite-targets.tsv, one without a rewrite of the M1 exit map, and (-M1Exit)
  # one without a "no patch" plan correction fail
  $me = New-MapData 'map-seed-rewrites-comments-only' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^[^#\r\n][^\r\n]*\r?\n"; replacement = ''; all = $true })
  Invoke-MapGen 'map-seed-rewrites-comments-only' 1 $me @('-M1Exit') @('^problem: rewrites: docs/rewrite-targets\.tsv has no data rows \(-M1Exit\)')
  $me = New-MapData 'map-seed-rewrites-empty'; [IO.File]::WriteAllBytes((Join-Path $me 'docs\rewrite-targets.tsv'), [byte[]]@())
  Invoke-MapGen 'map-seed-rewrites-empty' 1 $me @() @('^problem: rewrites: docs/rewrite-targets\.tsv has no data rows \(all 30 module numbers are built\)')
  $me = New-MapData 'map-seed-rewrite-dropped' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^M4-deaths-held\t[^\r\n]*\r?\n"; replacement = ''; all = $true })
  Invoke-MapGen 'map-seed-rewrite-dropped' 1 $me @() @('^problem: rewrites: docs/rewrite-targets\.tsv has no row of rewrite M4-deaths-held ')
  $me = New-MapData 'map-seed-no-corrections' @(@{ file = 'docs\rewrite-targets.tsv'; pattern = "(?m)^[^\r\n]*\tno patch\t[^\r\n]*\r?\n"; replacement = ''; all = $true })
  Invoke-MapGen 'map-seed-no-corrections' 1 $me @('-M1Exit') @('^problem: rewrites: docs/rewrite-targets\.tsv has no ''no patch'' plan correction \(-M1Exit', 'corrections=0 ')
  # M1 B12b (gaps G12-B12b-1, -2; D-M1-20): the committed P1 counter digest and R evidence give the committed map (counters and parity
  # PASS); a "must still fire" counter set to 0 fails (and, where R fired in the same row, parity fails too); a no-row-yet reason whose
  # counter advanced is stale, and one dropped leaves its zero counter unexcused; an R evidence line of no map row fails; a digest run
  # without its run line, and -CounterTables with -CounterDigest, are refused; raw tables give the same checks and write the digest
  $mp = New-MapData 'map-p1'
  $p1Args = @('-CounterDigest', (Join-Path $mp 'docs\p1-counters.tsv'), '-REvidence', (Join-Path $mp 'docs\r-evidence.tsv'))
  Invoke-MapGen 'map-p1-stale-presence' 1 $mp $p1Args @('^problem: counters: the counter .*PresentRemotePresence.* is in no P1 counter table')
  Invoke-MapGen 'map-p1-baseline' 0 $mp (@('-M1Exit','-HistoricalDigest') + $p1Args) @(' counters=historical \(guarded presence pending\) parity=historical \(guarded presence pending\)$', '^gen-patch-target-map: OK .* problems=0$')
  $p1Same = $false
  $p1Out = Join-Path $WorkDir 'map-p1-baseline\out\patch-target-map.tsv'
  if (Test-Path -LiteralPath $p1Out) { $p1Same = ([IO.File]::ReadAllLines($p1Out) -join "`n") -ceq ([IO.File]::ReadAllLines((Join-Path $RepoRoot 'docs\patch-target-map.tsv')) -join "`n") }
  $script:results.Add(("{0,-34} expected the committed map, got {1}: {2}   [{3}]" -f 'map-p1-equals-committed', $(if ($p1Same) { 'it' } else { 'another' }), $(if ($p1Same) { 'OK' } else { 'UNEXPECTED' }), 'docs/patch-target-map.tsv'))
  if (-not $p1Same) { $script:bad++ }
  $tg = "CoopTransitionGate/postfix/DeadCellsMultiplayerMod\.ModEntry::OnFrameUpdate\(System\.Double\)/CoopTransitionGatePatch::AfterFrame"
  $mz = New-MapData 'map-seed-counter-zero' @(@{ file = 'docs\p1-counters.tsv'; pattern = "(?m)^(key\t$tg\t-\t)[^\t\r\n]+"; replacement = '${1}-' })
  $mzArgs = @('-CounterDigest', (Join-Path $mz 'docs\p1-counters.tsv'), '-REvidence', (Join-Path $mz 'docs\r-evidence.tsv'))
  Invoke-MapGen 'map-seed-counter-zero' 1 $mz $mzArgs @('^problem: counters: must still fire, but the counter \(\d+/-\) stayed 0 in every P1 row \(\d+ rows\) and no physical-pad or no-row-yet reason: 30-TransitionGate \S+ postfix CoopTransitionGatePatch::AfterFrame on ', '^problem: parity: C counter \(\d+/-\) 0 in every P1 row while R fired in the same row \S+ \(.*\): 30-TransitionGate postfix CoopTransitionGatePatch::AfterFrame on ')
  $wj = "CoopSyncFixes/prefix/DeadCellsMultiplayerMod\.MultiplayerModUI\.LevelExit\.LevelExitSync::TryBeginCoordinatedTransition\(NetNode,dc\.Entity,dc\.en\.Hero\)/CoopSyncFixes::WaitForJoiningPlayers"
  $post = New-MapData 'map-seed-dualsense-post-p1-dropped' @(@{ file = 'build\not-installed.tsv'; pattern = '(?m)^27-Pad\tevent:dc\.Hook_Options::configController\tpost-p1\t[^\r\n]*\r?\n'; replacement = '' })
  Invoke-MapGen 'map-seed-dualsense-post-p1-dropped' 1 $post @('-CounterDigest', (Join-Path $post 'docs\p1-counters.tsv')) @('^problem: counters: the counter .* of 27-Pad native on event:dc\.Hook_Options::configController is in no P1 counter table')

  $ms = New-MapData 'map-seed-no-row-yet-stale' @(@{ file = 'docs\p1-counters.tsv'; pattern = "(?m)^(key\t$wj\t-\t)-"; replacement = '${1}N0/host' })
  Invoke-MapGen 'map-seed-no-row-yet-stale' 1 $ms @('-CounterDigest', (Join-Path $ms 'docs\p1-counters.tsv')) @('^problem: counters: stale no-row-yet reason: the counter \(\d+/-\) advanced in N0: 19-SyncFixes prefix CoopSyncFixes::WaitForJoiningPlayers on ')
  $md0 = New-MapData 'map-seed-no-row-yet-dropped' @(@{ file = 'build\not-installed.tsv'; pattern = "(?m)^19-SyncFixes\tDeadCellsMultiplayerMod\.MultiplayerModUI\.LevelExit\.LevelExitSync::TryBeginCoordinatedTransition\([^\t]*\tno-row-yet\t[^\r\n]*\r?\n"; replacement = '' })
  Invoke-MapGen 'map-seed-no-row-yet-dropped' 1 $md0 @('-CounterDigest', (Join-Path $md0 'docs\p1-counters.tsv')) @('^problem: counters: must still fire, but the counter \(\d+/-\) stayed 0 in every P1 row .*: 19-SyncFixes 13-world-join prefix CoopSyncFixes::WaitForJoiningPlayers on ')
  $mr2 = New-MapData 'map-seed-revidence-key' @(@{ file = 'docs\r-evidence.tsv'; append = "30-TransitionGate`tCoopTransitionGate/postfix/Bogus::Target()/X::Y`tN0`t[CoopTransitionGate] seeded`tseeded" })
  Invoke-MapGen 'map-seed-revidence-key' 1 $mr2 @('-CounterDigest', (Join-Path $mr2 'docs\p1-counters.tsv'), '-REvidence', (Join-Path $mr2 'docs\r-evidence.tsv')) @('^problem: parity: R evidence line \d+ \(30-TransitionGate CoopTransitionGate/postfix/Bogus::Target\(\)/X::Y, row N0\) matches no install row of the map$')
  $mu = New-MapData 'map-seed-digest-run' @(@{ file = 'docs\p1-counters.tsv'; pattern = "(?m)^(key\t$wj\t-\t)-"; replacement = '${1}ZZ/host' })
  Invoke-MapGen 'map-seed-digest-run' 2 $mu @('-CounterDigest', (Join-Path $mu 'docs\p1-counters.tsv')) @('^gen-patch-target-map ERROR: -CounterDigest line \d+ names run ''ZZ/host'' before \(or without\) its run line$')
  $rawT = Join-Path $WorkDir 'map-raw-counters.tsv'
  # Synthetic fresh M2 table: take every slot and target from the current ledger. Recover the part
  # name and hit bit by kind, sub and callback across retargets (guarded presence, eager route pair).
  # A target or a nested callback type can itself contain '/', so match the whole callback suffix.
  $m1ByKindSub = @{}
  foreach ($l in [IO.File]::ReadAllLines((Join-Path $mp 'docs\p1-counters.tsv'))) {
    $c = $l.Split([char]9)
    if ($c[0] -ne 'key' -or $c[1] -eq 'unconfigured') { continue }
    $part, $kind, $rest = $c[1] -csplit '/', 3
    $m1ByKindSub["$kind|$($c[2])"] += @([pscustomobject]@{ Part = $part; Path = $rest; Hits = [int]($c[3] -ne '-') })
  }
  $rawL = @("# key`tslot`tsub`thits")
  foreach ($l in [IO.File]::ReadAllLines((Join-Path $mp 'build\patch-methods.tsv'))) {
    if (!$l -or $l.StartsWith('#')) { continue }
    $slot, $sub, $folder, $kind, $method, $target = $l.Split([char]9)
    if ($folder -eq '33-Difficulty') {
      $part = 'Difficulty'; $hits = 0
    } elseif ($folder -eq '31-CoopGuide') {
      $part = 'CoopGuide'; $hits = 0
    } elseif ($folder -eq '27-Pad' -and $method -clike 'DualSenseHooks::*') {
      $part = 'CoopPadFix'; $hits = [int]($method -ceq 'DualSenseHooks::AfterDowned')
    } else {
      $old = @($m1ByKindSub["$kind|$sub"] | Where-Object { $_ -and $_.Path.EndsWith("/$method", [StringComparison]::Ordinal) })
      if ($old.Count -ne 1) { throw "expected one M1 counter for $folder $kind $method (sub $sub), found $($old.Count)" }
      $part = $old[0].Part; $hits = $old[0].Hits
    }
    $rawL += "$part/$kind/$target/$method`t$slot`t$sub`t$hits"
  }
  [IO.File]::WriteAllLines($rawT, [string[]]$rawL)
  Invoke-MapGen 'map-seed-counter-both' 2 $mp @('-CounterTables', "T1/host=$rawT", '-CounterDigest', (Join-Path $mp 'docs\p1-counters.tsv')) @('^gen-patch-target-map ERROR: -CounterTables and -CounterDigest are two forms of the same input; give one$')
  Invoke-MapGen 'map-counter-tables' 0 $mp @('-CounterTables', "T1/host=$rawT") @(' counters=PASS \(runs=1 rows=1\) ')
  $dgOk = (Test-Path -LiteralPath (Join-Path $WorkDir 'map-counter-tables\out\p1-counters.tsv')) -and [bool](Select-String -LiteralPath (Join-Path $WorkDir 'map-counter-tables\out\p1-counters.tsv') -Pattern "^run`tT1/host`t[0-9A-F]{64}$" -Quiet)
  $script:results.Add(("{0,-34} expected the digest, got {1}: {2}   [{3}]" -f 'map-counter-tables-digest', $(if ($dgOk) { 'it' } else { 'none' }), $(if ($dgOk) { 'OK' } else { 'UNEXPECTED' }), 'p1-counters.tsv run line'))
  if (-not $dgOk) { $script:bad++ }
  $freshDigest = Join-Path $WorkDir 'map-counter-tables\out\p1-counters.tsv'
  Invoke-MapGen 'map-fresh-digest-roundtrip' 0 $mp @('-CounterDigest', $freshDigest) @(' counters=PASS \(runs=1 rows=1\) ')
  $roundtripMap = Join-Path $WorkDir 'map-fresh-digest-roundtrip\out\patch-target-map.tsv'
  $tableMap = Join-Path $WorkDir 'map-counter-tables\out\patch-target-map.tsv'
  $sameMap = (Test-Path -LiteralPath $roundtripMap) -and
    ((Get-FileHash -LiteralPath $roundtripMap).Hash -ceq (Get-FileHash -LiteralPath $tableMap).Hash)
  $script:results.Add(("{0,-34} expected identical maps: {1}" -f 'map-fresh-digest-equals-tables', $(if ($sameMap) { 'OK' } else { 'UNEXPECTED' })))
  if (-not $sameMap) { $script:bad++ }
  $incompleteDigest = Join-Path $WorkDir 'map-fresh-digest-without-dualsense.tsv'
  [IO.File]::WriteAllLines($incompleteDigest, @([IO.File]::ReadAllLines($freshDigest) | Where-Object { $_ -notmatch '/DualSenseHooks::' }))
  Invoke-MapGen 'map-fresh-digest-missing-keys' 1 $mp @('-CounterDigest', $incompleteDigest) @(
    '^problem: counters: the counter .* of 27-Pad native on event:dc\.Hook_Options::configController is in no P1 counter table')
  $noRoute = Join-Path $WorkDir 'map-fresh-digest-without-route.tsv'
  [IO.File]::WriteAllLines($noRoute, [string[]]@([IO.File]::ReadAllLines($freshDigest) | Where-Object { $_ -cnotmatch '/CoopSyncFixes::PinGeneratedRouteSeed\t' }))
  Invoke-MapGen 'map-fresh-digest-missing-route' 1 $mp @('-CounterDigest', $noRoute) @(
    '^problem: counters: the counter .*/CoopSyncFixes::PinGeneratedRouteSeed \(sub -\) of 19-SyncFixes prefix on .* is in no P1 counter table', 'counters=FAIL\(1\)')
  # Fresh pad evidence. Classify fixtures independently of the generator, using the registered callback names.
  $padMasks = @{}
  foreach ($line in [IO.File]::ReadAllLines((Join-Path $mp 'build\patch-targets.txt'))) {
    $cols = $line.Split([char]9)
    if ($cols.Length -ne 9 -or $cols[8] -cne 'DualSenseHooks::InstallFeedbackHooks') { continue }
    $padMasks[$cols[2]] = switch -Regex ($cols[3]) {
      '::(AfterControllerConfig|AfterProfile|AfterSkillUse|AfterEquip|AfterTransform|AfterCooldownRestore|AfterHudCooldown)$' { 1; break }
      '::(BeforeMap|AfterMap|BeforePause|BeforeLevel|BeforeGameDispose)$' { 3; break }
      default { 2 }
    }
  }
  $padRaw = Join-Path $WorkDir 'map-pad-counters.tsv'
  $padInstall = Join-Path $WorkDir 'map-pad-install.tsv'
  foreach ($mode in 0, 1, 2, 3) {
    $state = if ($mode -eq 0) { 'None' } else { 'Ready' }
    $header = [string]::Join([char]9, '# dualsense', $mode, $mode, $mode, $state)
    New-InstallList $mp $padInstall {
      param($part, $target)
      if ($part -ne '27-Pad' -or !$padMasks.ContainsKey($target) -or ($padMasks[$target] -band $mode)) { 'installed' }
    } | Out-Null
    [IO.File]::AppendAllLines($padInstall, [string[]]@($header))
    if ($mode -eq 0) { $noPadRows = [IO.File]::ReadAllLines($padInstall) }
    $padRows = [string[]]@($rawL | ForEach-Object {
      if (!($mode -band 2) -and $_ -match '/DualSenseHooks::AfterDowned\t') { $_ -replace '\t1$', ([char]9 + '0') } else { $_ }
    })
    [IO.File]::WriteAllLines($padRaw, [string[]]($padRows + $header))
    Invoke-MapGen "map-pad-capability-$mode" 0 $mp @('-InstallList', "T1/host=$padInstall", '-CounterTables', "T1/host=$padRaw") @('install-list=PASS ', 'counters=PASS')
  }

  $completePadRows = [IO.File]::ReadAllLines($padInstall)
  [IO.File]::WriteAllLines($padInstall, [string[]]@($noPadRows | Where-Object { $_ -notmatch 'Hook_Boot::init\t' }))
  Invoke-MapGen 'map-pad-missing-startup' 1 $mp @('-InstallList', "T1/host=$padInstall") @('^problem: install-list: .*27-Pad native event:dc\.Hook_Boot::init \(env:TC_DUALSENSE_DISABLE=1', 'install-list=FAIL\(1\)')
  [IO.File]::WriteAllLines($padInstall, [string[]]@($completePadRows | Where-Object { $_ -notmatch 'Hook_GamePad::rumble\t' }))
  Invoke-MapGen 'map-pad-missing-motor-hook' 1 $mp @('-InstallList', "T1/host=$padInstall") @('^problem: install-list: .*27-Pad native event:dc\.libs\.heaps\.Hook_GamePad::rumble \(env:TC_DUALSENSE_DISABLE=1', 'install-list=FAIL\(1\)')
  [IO.File]::WriteAllLines($padInstall, [string[]]@($completePadRows | Where-Object { $_ -notmatch 'Hook_Options::configController\t' }))
  Invoke-MapGen 'map-pad-missing-trigger-hook' 1 $mp @('-InstallList', "T1/host=$padInstall") @('^problem: install-list: .*27-Pad native event:dc\.Hook_Options::configController \(env:TC_DUALSENSE_DISABLE=1', 'install-list=FAIL\(1\)')
  [IO.File]::WriteAllLines($padInstall, [string[]]($completePadRows -creplace 'DualSenseHooks::FilterStockRumble', 'Other::FilterStockRumble'))
  Invoke-MapGen 'map-pad-wrong-subscriber' 1 $mp @('-InstallList', "T1/host=$padInstall") @('^problem: install-list: .*27-Pad native event:dc\.libs\.heaps\.Hook_GamePad::rumble', 'install-list=FAIL\(1\)')

  $startupRows = @($noPadRows | Where-Object { $_ -notlike '# dualsense*' })
  $bareCounters = @($padRows)
  $detached = [string]::Join([char]9, '# dualsense', 0, 3, 3, 'Ready')
  [IO.File]::WriteAllLines($padInstall, [string[]]($startupRows + $detached))
  [IO.File]::WriteAllLines($padRaw, [string[]]($bareCounters + $detached))
  Invoke-MapGen 'map-pad-clean-detach' 0 $mp @('-InstallList', "T1/host=$padInstall", '-CounterTables', "T1/host=$padRaw") @('install-list=PASS ', 'counters=PASS')
  $pending = [string]::Join([char]9, '# dualsense', 3, 0, 3, 'Pending')
  [IO.File]::WriteAllLines($padInstall, [string[]]($startupRows + $pending))
  [IO.File]::WriteAllLines($padRaw, [string[]]($bareCounters + $pending))
  Invoke-MapGen 'map-pad-pending' 1 $mp @('-InstallList', "T1/host=$padInstall", '-CounterTables', "T1/host=$padRaw") @(
    '^problem: install-list: T1/host: DualSense installation evidence incomplete \(Pending\), detected=3',
    '^problem: counters: T1/host: DualSense installation evidence incomplete \(Pending\), detected=3', 'install-list=FAIL\(1\)')
  $failed = [string]::Join([char]9, '# dualsense', 0, 0, 3, 'Failed')
  [IO.File]::WriteAllLines($padInstall, [string[]]($startupRows + $failed))
  [IO.File]::WriteAllLines($padRaw, [string[]]($bareCounters + $failed))
  Invoke-MapGen 'map-pad-failed-rollback' 1 $mp @('-InstallList', "T1/host=$padInstall", '-CounterTables', "T1/host=$padRaw") @(
    '^problem: install-list: T1/host: DualSense hook installation failed \(detected=3\)',
    '^problem: counters: T1/host: DualSense hook installation failed \(detected=3\)')
  $withoutOutcome = [string]::Join([char]9, '# dualsense', 0, 0)
  [IO.File]::WriteAllLines($padInstall, [string[]]($startupRows + $withoutOutcome))
  Invoke-MapGen 'map-pad-missing-outcome' 1 $mp @('-InstallList', "T1/host=$padInstall") @('^problem: install-list: T1/host: DualSense installation evidence incomplete \(Legacy\)')

  [IO.File]::WriteAllLines($padInstall, $completePadRows)
  $zeroPadRows = [string[]]@($padRows | ForEach-Object {
    if ($_ -match '/DualSenseHooks::AfterDowned\t') { $_ -replace '\t1$', ([char]9 + '0') } else { $_ }
  })
  $padHeaderMotor = [string]::Join([char]9, '# dualsense', 2, 2, 2, 'Ready')
  $padHeaderNone = [string]::Join([char]9, '# dualsense', 0, 0, 0, 'None')
  [IO.File]::WriteAllLines($padRaw, [string[]]($zeroPadRows + $padHeaderMotor))
  Invoke-MapGen 'map-pad-motor-zero-hit' 1 $mp @('-CounterTables', "T1/host=$padRaw") @('^problem: counters: must still fire, but DualSense AfterDowned stayed 0 in every motor-capable run')
  $padRawNone = Join-Path $WorkDir 'map-pad-counters-none.tsv'
  [IO.File]::WriteAllLines($padRawNone, [string[]]($zeroPadRows + $padHeaderNone))
  Invoke-MapGen 'map-pad-conflicting-capability' 1 $mp @('-InstallList', "T1/host=$padInstall", '-CounterTables', "T1/host=$padRawNone") @('^problem: install-list: T1/host: DualSense evidence disagrees')
  $padNoneDigest = Join-Path $WorkDir 'map-pad-capability-0\out\p1-counters.tsv'
  Invoke-MapGen 'map-pad-none-digest' 0 $mp @('-CounterDigest', $padNoneDigest) @('counters=PASS')
  $padRawMissing = Join-Path $WorkDir 'map-pad-counters-missing.tsv'
  [IO.File]::WriteAllLines($padRawMissing, [string[]](@($zeroPadRows | Where-Object { $_ -notmatch '/DualSenseHooks::AfterBootInit\t' }) + $padHeaderNone))
  $padManifest = Join-Path $WorkDir 'map-pad-counter-runs.manifest'
  [IO.File]::WriteAllLines($padManifest, [string[]]@("T1/host=$padRawNone", "T1/client=$padRawMissing"))
  Invoke-MapGen 'map-pad-missing-key-in-one-run' 1 $mp @('-CounterTables', "@$padManifest") @('^problem: counters: T1/client is missing DualSense counter .*DualSenseHooks::AfterBootInit')
  # the build data the DLL embeds: a byte of the TwinCells.Transpilers.tsv resource changed in a copy of the build folder
  $rc = New-BuildFolderCopy 'gpatch-resource-copy'
  $rcDll = Join-Path $rc 'mod\TwinCells\TwinCells.dll'
  $rcBytes = [IO.File]::ReadAllBytes($rcDll)
  $rcAt = Find-Bytes $rcBytes ([Text.Encoding]::UTF8.GetBytes("`n1`t02-DeadCamera`t"))
  if ($rcAt -lt 0) { throw 'the transpilers.tsv row 1 is not in the embedded resource' }
  $rcBytes[$rcAt + 1] = [byte][char]'7'
  [IO.File]::WriteAllBytes($rcDll, $rcBytes)
  Invoke-Gate 'G-PATCH-seed-embedded-transpilers' 1 'G-PATCH.ps1' (GPatchArgs $rc 'gpatch-resource' $null) '^build-data\s+TwinCells\.dll\s+resource TwinCells\.Transpilers\.tsv differs from build/transpilers\.tsv'

  if (-not $NoBuildSeeds) {
    # The unseeded copy must pass, so each seed below fails for its own reason only.
    $b0 = New-SeededBuild 'build-baseline' $null $null $null
    Invoke-Gate 'G-IL-build-baseline' 0 'G-IL.ps1' (GilArgs $b0 'gil-build-baseline' $null)
    # Review R1-1: metadata-only behaviour changes.
    $b1 = New-SeededBuild 'build-iface' 'legacy\ModEntry\ModEntry.cs' 'IOnFrameUpdate,\r?\n\s*' ''
    Invoke-Gate 'G-IL-seed-dropped-interface' 1 'G-IL.ps1' (GilArgs $b1 'gil-iface' $null) 'type-changed\s+DeadCellsMultiplayerMod\.ModEntry\s' (Join-Path $WorkDir 'gil-iface\G-IL-allowlist.txt')
    $b2 = New-SeededBuild 'build-attribute' 'legacy\Ghost\KingWeapon\KingWeaponSupport.cs' '\[ThreadStatic\]\r?\n(\s*private static int _contextDepth;)' '$1'
    Invoke-Gate 'G-IL-seed-dropped-attribute' 1 'G-IL.ps1' (GilArgs $b2 'gil-attribute' $null) 'field-changed\s+\S*KingWeaponSupport::_contextDepth' (Join-Path $WorkDir 'gil-attribute\G-IL-allowlist.txt')
    $b3 = New-SeededBuild 'build-dllimport' 'legacy\UI\ClipboardHelper.cs' '\[DllImport\("user32\.dll"\)\](\r?\n\s*private static extern bool OpenClipboard\()' '[DllImport("user32.dll", EntryPoint = "CloseClipboard")]$1'
    Invoke-Gate 'G-IL-seed-dllimport-entry' 1 'G-IL.ps1' (GilArgs $b3 'gil-dllimport' $null) 'method-changed\s+\S*ClipboardHelper::OpenClipboard' (Join-Path $WorkDir 'gil-dllimport\G-IL-allowlist.txt')
    # Review R1-3: a required edit that vanished (unused entry) and extra edits inside allowlisted code (hash mismatch).
    # Revert the complete startup edit, from the gate to the process-exit registration (B15's receivers and the
    # counters stand between them), to recover the reference Initialize body.
    $b4 = New-SeededBuild 'build-no-startupgate' 'legacy\ModEntry\ModEntry.cs' 'if \(!TwinCells\.Startup\.StartupGate\.Run\(Logger\)\)\r?\n\s*return;\r?\n\s*TwinCells\.Platform\.ModuleHost\.Install\(this\);[^\r\n]*\r?\n(?:[^\r\n]*\r?\n){1,12}?\s*EnsureSteamProcessExitHook\(\);[^\r\n]*' ''
    Invoke-Gate 'G-IL-seed-reverted-edit' 1 'G-IL.ps1' (GilArgs $b4 'gil-no-startupgate' $null) '^## unused allowlist entries.*\([1-9]' (Join-Path $WorkDir 'gil-no-startupgate\G-IL-allowlist.txt')
    $b5 = New-SeededBuild 'build-extra-statement' 'legacy\MultiplayerSettingsStorage.cs' '(\r?\n\s*)EnsureLegacyImportUnsafe\(\);(\r?\n\s*var data = Config\.Value)' '$1EnsureLegacyImportUnsafe();$1System.GC.KeepAlive(SyncRoot);$2'
    Invoke-Gate 'G-IL-seed-extra-statement' 1 'G-IL.ps1' (GilArgs $b5 'gil-extra-statement' $null) '^## hash mismatches.*\([1-9]' (Join-Path $WorkDir 'gil-extra-statement\G-IL-allowlist.txt')
    $b6 = New-SeededBuild 'build-gutted-type' 'src\Startup\StartupGate.cs' 'return !Blocked;' 'return true;'
    Invoke-Gate 'G-IL-seed-gutted-added-type' 1 'G-IL.ps1' (GilArgs $b6 'gil-gutted' $null) 'type-added\s+TwinCells\.Startup\.StartupGate\s.*expected' (Join-Path $WorkDir 'gil-gutted\G-IL-allowlist.txt')
    # M1 B1 review round 2: the per-batch form keeps the M0 src/ pins, so the gutted StartupGate fails it too
    Invoke-Gate 'G-IL-legacy-seed-gutted-src-pin' 1 'G-IL.ps1' (GilLegacyArgs $b6 'gil-legacy-gutted' $null) 'type-added\s+TwinCells\.Startup\.StartupGate\s.*expected' (Join-Path $WorkDir 'gil-legacy-gutted\G-IL-legacy.txt')
    # M1 B1 fixes: G-IL -Scope legacy on source seeds. The unseeded build passes; a changed legacy string fails. Review
    # round 4 (fail closed): a src-only addition now fails the legacy scope too unless a reviewed exemption row names it.
    Invoke-Gate 'G-IL-legacy-build-baseline' 0 'G-IL.ps1' (GilLegacyArgs $b0 'gil-legacy-build-baseline' $null) '^G-IL: PASS legacy '
    # M1 B2b: the in-process replay suite is live: a build whose (internal) NetPacketBudget no longer counts a dropped
    # packet fails it (G9 -Only replay against that build; the suite reaches the internal type through the exact name)
    $bReplay = New-SeededBuild 'build-replay-defect' 'legacy\server\NetTransport.cs' 'DroppedPackets\+\+;' 'DroppedPackets += 0;'
    Invoke-Gate 'G9-seed-replay-defect' 1 'G9.ps1' @('-Build', (Split-Path (Split-Path (Split-Path $bReplay -Parent) -Parent) -Parent), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir 'g9-replay-defect-report'), '-Only', 'replay') '^G9 replay: FAIL total=7 pass=6 fail=1 skip=0, pinned total=7 pass=7 fail=0 skip=0; FAIL LaunchProtocolReplayTests\.RealtimeBudgetDropsOnlyWhenWindowIsFull'
    # M1 B4b (kind worker, the sensitivity of part 18's suites): a planted defect in the worker source of a seeded build
    # fails its suite through the pinned stdout. Host: the connect-string invite dialog replaced by the plain one (fixed
    # mode's repair rows fail, disabled mode still passes); offline: the optional dccm_host_steam_id lobby key made
    # required (the parent mode's owner-fallback check fails).
    $bWh = New-SeededBuild 'build-worker-host-defect' 'src.SteamWorker\SteamInviteRuntime.cs' 'else SteamFriends\.ActivateGameOverlayInviteDialogConnectString\("\+connect_lobby "\+owned\.ToString\(System\.Globalization\.CultureInfo\.InvariantCulture\)\);' 'else SteamFriends.ActivateGameOverlayInviteDialog(lobby);'
    Invoke-Gate 'G9-seed-worker-host-defect' 1 'G9.ps1' @('-Build', (Split-Path (Split-Path (Split-Path $bWh -Parent) -Parent) -Parent), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir 'g9-worker-host-defect-report'), '-Only', 'worker.SteamInviteHost') '^G9 worker\.SteamInviteHost: FAIL exit 1, expected 0; stdout differs from the pinned 3 line\(s\) at line 1: got ''Test-HostInvites fixed: result=FAIL checks=\d+ failures=[1-9]'
    $bWo = New-SeededBuild 'build-worker-offline-defect' 'src.SteamWorker\SteamInviteRuntime.cs' 'key=="dccm_host_steam_id"\)' 'key=="dccm_host_steam_id_planted")'
    Invoke-Gate 'G9-seed-worker-offline-defect' 1 'G9.ps1' @('-Build', (Split-Path (Split-Path (Split-Path $bWo -Parent) -Parent) -Parent), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir 'g9-worker-offline-defect-report'), '-Only', 'worker.SteamInviteOffline') '^G9 worker\.SteamInviteOffline: FAIL exit 1, expected 0; stdout differs from the pinned 4 line\(s\) at line 1: got ''Test-Offline parent: result=FAIL checks=\d+ failures=[1-9]'
    # M1 B5a (kind bound; Alpha2 Test-GateSensitivity D1, the managed route, on the M1 install path): a planted defect in
    # a ported part or in the LastStep wiring of a seeded build fails its bound suite through the pinned counts (G9 -Only
    # that suite against the seeded build; the suite files are the repository's). Corpse: AfterPin stops marking the
    # sprite dirty (fixed mode's repair oracles fail); camera: SelectTarget forwards the local hero instead of the resolved
    # target; LastStep: AfterPin's exit mark is an enter mark (corpse mode); the stall fires on every mark, not once
    # (stall-probe mode); the stall arms without COOP_PROBE=1 (stall-noprobe mode).
    foreach ($bs in @(
        @('build-bound-corpse-defect', 'parts\01-CorpseRotation\CorpseRotationPatch.cs', 'sprite\.posChanged=true;', 'sprite.posChanged=false;', 'bound.CorpseRotation',
          '^G9 bound\.CorpseRotation: FAIL mode fixed: total=37 pass=\d+ fail=[1-9]\d* skip=0, pinned total=37 pass=37 fail=0 skip=0'),
        @('build-bound-camera-defect', 'parts\02-DeadCamera\DeadCameraPatch.cs', 'var target=Resolve\(local\);', 'var target=local;', 'bound.DeadCamera',
          '^G9 bound\.DeadCamera: FAIL mode fixed: total=46 pass=\d+ fail=[1-9]\d* skip=0, pinned total=46 pass=46 fail=0 skip=0'),
        @('build-bound-laststep-exit', 'parts\01-CorpseRotation\CorpseRotationPatch.cs', 'LastStep\.Exit\("p1\.after\.exit"\)', 'LastStep.Enter("p1.after.exit")', 'bound.LastStep',
          '^G9 bound\.LastStep: FAIL mode corpse: total=7 pass=6 fail=1 skip=0, pinned total=7 pass=7 fail=0 skip=0; mode corpse: FAIL p1-after-exit-closed'),
        @('build-bound-stall-every-mark', 'src\Diagnostics\LastStep.cs', 'if \(Interlocked\.Exchange\(ref s_stallFired, 1\) != 0\)', 'if (Interlocked.Exchange(ref s_stallFired, 1) != 0 && false)', 'bound.LastStep',
          '^G9 bound\.LastStep: FAIL mode stall-probe: total=7 pass=\d+ fail=[1-9]\d* skip=0, pinned total=7 pass=7 fail=0 skip=0; mode stall-probe: FAIL stall-once'),
        # M1 B6 fixes round 1 (finding "Test-GateNegatives has no part-defect seed for the five new bound suites"; the B6 behaviour
        # lens's mutants f6-trim, i8-order, m11-resolved, n12-equal, r15-ambiguous and l9-hls-check-dropped): part 6's kind
        # compared untrimmed, part 8's two slots emitted in arrival order, part 11 commits a failed lookup's id, part 12 drops an
        # equal timestamp, part 15 retires one of two matching runes, part 9's HashlinkSharp file check dropped (bound.Load)
        @('build-bound-flint-defect', 'parts\06-Flint\CoopFlintFix.cs', 'string\.Equals\(__0\?\.Trim\(\),"BehemothHammer",StringComparison\.OrdinalIgnoreCase\)', 'string.Equals(__0,"BehemothHammer",StringComparison.OrdinalIgnoreCase)', 'bound.Flint',
          '^G9 bound\.Flint: FAIL mode fixed: total=23 pass=\d+ fail=[1-9]\d* skip=0, pinned total=23 pass=23 fail=0 skip=0; mode fixed: FAIL kind-06-'' BehemothHammer '''),
        @('build-bound-inventory-defect', 'parts\08-Inventory\InventorySlotPatch.cs', 'output\.Add\(LastSlot==0\?Slot1:Slot0\);output\.Add\(LastSlot==0\?Slot0:Slot1\);', 'output.Add(LastSlot==0?Slot0:Slot1);output.Add(LastSlot==0?Slot1:Slot0);', 'bound.Inventory',
          '^G9 bound\.Inventory: FAIL mode fixed: total=43 pass=\d+ fail=[1-9]\d* skip=0, pinned total=43 pass=43 fail=0 skip=0; mode fixed: FAIL both-slots-before-one-frame'),
        @('build-bound-mobreg-defect', 'parts\11-MobRegistration\MobRegistrationPatch.cs', 'bool allowed = resolved && id > 0;', 'bool allowed = id > 0;', 'bound.MobRegistration',
          '^G9 bound\.MobRegistration: FAIL mode fixed: total=39 pass=\d+ fail=[1-9]\d* skip=0, pinned total=39 pass=39 fail=0 skip=0; mode fixed: FAIL lookup-false-positive-out-cannot-commit'),
        @('build-bound-network-defect', 'parts\12-Network\MobMoveQueuePatch.cs', '__1\.Time >= previous\.Time\)', '__1.Time > previous.Time)', 'bound.Network',
          '^G9 bound\.Network: FAIL mode fixed: total=27 pass=\d+ fail=[1-9]\d* skip=0, pinned total=27 pass=27 fail=0 skip=0; mode fixed: FAIL equalTimestampUsesLatestArrival'),
        @('build-bound-runedrop-defect', 'parts\15-RuneDrop\RuneDropPatch.cs', 'if\(found!=null\|\|!drop\.initDone', 'if(!drop.initDone', 'bound.RuneDrop',
          '^G9 bound\.RuneDrop: FAIL mode fixed: total=52 pass=\d+ fail=[1-9]\d* skip=0, pinned total=52 pass=52 fail=0 skip=0; mode fixed: FAIL ambiguous-two-runes-are-untouched'),
        @('build-bound-load-defect', 'parts\09-Load\ChainCache.cs', '\|\|\(file!=null&&!TwinCells\.Startup\.EnvironmentPins\.FileMatches\(file\)\)', '', 'bound.Load',
          '^G9 bound\.Load: FAIL mode match: total=6 pass=5 fail=1 skip=0, pinned total=6 pass=6 fail=0 skip=0; mode match: FAIL load-files-asked: asked \[0Harmony\.dll\], expected \[HashlinkSharp\.dll,0Harmony\.dll\]'),
        # M1 B7a: the two new bound suites. Part 21 marks its native handler added only after HookHub.AddEvent returned (SRC
        # sets the flag first, so its catch also removes a half-added handler): the module mode's failure-cause check fails;
        # part 22's postfix no longer returns for a non-allowlisted mob before any other read (it reaches the game-thread check)
        @('build-bound-bossoutro-defect', 'parts\21-BossOutro\BossOutroPatch.cs', 'hookAdded=true;HookHub\.AddEvent\(ModuleId\.BossOutro,_hookEvent,_hookHandler,HookHub\.Method\(typeof\(BossOutroPatch\),nameof\(BeforePreventDeath\)\)\);', 'HookHub.AddEvent(ModuleId.BossOutro,_hookEvent,_hookHandler,HookHub.Method(typeof(BossOutroPatch),nameof(BeforePreventDeath)));hookAdded=true;', 'bound.BossOutro',
          '^G9 bound\.BossOutro: FAIL mode module: total=7 pass=6 fail=1 skip=0, pinned total=7 pass=7 fail=0 skip=0; mode module: FAIL m1-failure-cause'),
        @('build-bound-bosstarget-defect', 'parts\22-BossTarget\CoopBossTargetPatch.cs', 'if\(mob==null\|\|!R\.IsAllowlisted\(mob\.GetType\(\)\.FullName\)\)return;', 'if(mob==null)return;', 'bound.BossTarget',
          '^G9 bound\.BossTarget: FAIL mode main: total=26 pass=\d+ fail=[1-9]\d* skip=0, pinned total=26 pass=26 fail=0 skip=0; mode main: FAIL postfix-not-allowlisted'),
        # M1 B8b: the two new bound suites. Part 28's wire prefix no longer passes a line without its tag (it consumes every line);
        # TwinCells' base validator lets protocol 19 through (an M1 edit of the M0b refusal), so Alpha2 and Alpha1 reach the build check
        @('build-bound-partyhud-defect', 'parts\28-PartyHud\CoopPartyHudWire.cs', 'if\(line==null\|\|!line\.StartsWith\(R\.Tag,StringComparison\.Ordinal\)\)return true;', 'if(line==null)return true;', 'bound.PartyHud',
          '^G9 bound\.PartyHud: FAIL mode install: total=26 pass=\d+ fail=[1-9]\d* skip=0, pinned total=26 pass=26 fail=0 skip=0; mode install: FAIL prefix:HP\|1\|2\|3'),
        @('build-bound-handshake-defect', 'legacy\server\server.NetNode.Handshake.cs', 'if \(remoteProtocol != BuildInfo\.NetworkProtocolVersion\)', 'if (remoteProtocol != BuildInfo.NetworkProtocolVersion && remoteProtocol != 19)', 'bound.LobbyHandshake',
          '^G9 bound\.LobbyHandshake: FAIL mode chain: total=21 pass=\d+ fail=[1-9]\d* skip=0, pinned total=21 pass=21 fail=0 skip=0; mode chain: FAIL row:alpha2-hello'),
        # M1 B9a: the two new bound suites. Part 16's companion lookup of part 17 drops its presence check (typeof without Present: a
        # part 17 that is not present is taken, so the enabled-companion text replaces SRC's exact-companion one); part 17 forgets an
        # earlier initialization error, so a second Install runs again
        @('build-bound-shrinedeath-defect', 'parts\16-ShrineDeath\ShrineLateDeathPatch.cs', 'ModuleHost\.Present\(ModuleId\.Shrine\)\?typeof\(ShrineReplicaPatch\):null', 'typeof(ShrineReplicaPatch)', 'bound.ShrineDeath',
          '^G9 bound\.ShrineDeath: FAIL mode gameinit: total=11 pass=\d+ fail=[1-9]\d* skip=0, pinned total=11 pass=11 fail=0 skip=0; mode gameinit: FAIL gameinit-failed-line'),
        @('build-bound-shrine-defect', 'parts\17-Shrine\ShrineReplicaPatch.cs', 'if\(InitializationError!=null\)throw new InvalidOperationException\("Earlier shrine initialization failed: "\+InitializationError\);', '', 'bound.Shrine',
          '^G9 bound\.Shrine: FAIL mode csf-absent: total=7 pass=\d+ fail=[1-9]\d* skip=0, pinned total=7 pass=7 fail=0 skip=0; mode csf-absent: FAIL second-install-rethrows'),
        # M1 B9 fixes round 1: the new bound suite and modes. Part 25's X1 read of part 16 drops the Present condition (an unconditional
        # typeof: receipts bound with row 16 off); part 16's companion check of part 17 drops requireEnabled (a present part 17 that is
        # not Ready passes, so the CoopSyncFixes text replaces SRC's enabled-companion one)
        @('build-bound-deathsound-defect', 'parts\25-DeathSound\DeathSoundPatch.cs', 'var shrine=ModuleHost\.Present\(ModuleId\.ShrineDeath\)\?typeof\(ShrineLateDeathPatch\):null;', 'var shrine=typeof(ShrineLateDeathPatch);', 'bound.DeathSound',
          '^G9 bound\.DeathSound: FAIL mode x1: total=10 pass=\d+ fail=[1-9]\d* skip=0, pinned total=10 pass=10 fail=0 skip=0; mode x1: FAIL x1-off-not-bound'),
        @('build-bound-shrinedeath-enabled-defect', 'parts\16-ShrineDeath\ShrineLateDeathPatch.cs', '"ShrineReplicaPatch",true\);F=', '"ShrineReplicaPatch",false);F=', 'bound.ShrineDeath',
          '^G9 bound\.ShrineDeath: FAIL mode companion-not-ready: total=9 pass=\d+ fail=[1-9]\d* skip=0, pinned total=9 pass=9 fail=0 skip=0; mode companion-not-ready: FAIL gameinit-failed-line'),
        # M1 B10b (gap G9-B10-4): part 16's companion check of part 11 drops requireEnabled (a present part 11 that is not Ready
        # passes, so the CoopSyncFixes completion text replaces SRC's enabled-companion one)
        @('build-bound-shrinedeath-11-enabled-defect', 'parts\16-ShrineDeath\ShrineLateDeathPatch.cs', '"MobRegistrationPatch",true\);', '"MobRegistrationPatch",false);', 'bound.ShrineDeath',
          '^G9 bound\.ShrineDeath: FAIL mode companion-11-not-ready: total=12 pass=\d+ fail=[1-9]\d* skip=0, pinned total=12 pass=12 fail=0 skip=0; mode companion-11-not-ready: FAIL gameinit-failed-line'),
        # M1 B10a-cont: the new bound suite bound.SyncFixes, one part-19 defect per mode family. The pair palette maps player 1 to
        # palette 2 too (both palette modes run the pair checks); the cinematic rule tests the level transition only once the
        # identity is ready (Alpha2's mutant transition-after-identity, here on the shipped bytes); the RIDE freshness window
        # excludes its own 1500 ms bound
        @('build-bound-syncfixes-palette-defect', 'parts\19-SyncFixes\CoopSyncFixes.Colors.cs', '\(pairProfile && id!=1\?2:id\)', '(pairProfile?2:id)', 'bound.SyncFixes',
          '^G9 bound\.SyncFixes: FAIL mode palette: total=20 pass=19 fail=1 skip=0, pinned total=20 pass=20 fail=0 skip=0; mode palette: FAIL pair id 1: expected 1, actual 2; .*mode palette-pair: FAIL pair id 1: expected 1, actual 2'),
        @('build-bound-syncfixes-cinegate-defect', 'parts\19-SyncFixes\CoopSyncFixes.Manifest.cs', 'if\(levelTransition\)return CineGateHoldTransition;', 'if(levelTransition && identityReady)return CineGateHoldTransition;', 'bound.SyncFixes',
          '^G9 bound\.SyncFixes: FAIL mode cine-gate: total=436 pass=\d+ fail=[1-9]\d* skip=0, pinned total=436 pass=436 fail=0 skip=0; mode cine-gate: FAIL rule cine=True alpha1=False transition=True ready=False '),
        @('build-bound-syncfixes-elevator-defect', 'parts\19-SyncFixes\CoopSyncFixes.Elevators.cs', 'now-receivedAt<=FreshMs;', 'now-receivedAt<FreshMs;', 'bound.SyncFixes',
          '^G9 bound\.SyncFixes: FAIL mode elevator: total=573 pass=\d+ fail=[1-9]\d* skip=0, pinned total=573 pass=573 fail=0 skip=0; mode elevator: FAIL fresh: 0\.\.1500 ms'),
        # M1 B11b (B11pre-14 / B11a-14: a part-20 defect bound.OptGuard must catch): T1's guard no longer holds CoopSyncFixes' Field helper
        # (SRC OptHostTargets.cs:61 guards the owner's prefix and its Field helper, so a foreign patch on Field switches T1 off)
        @('build-bound-optguard-t1-field', 'parts\20-Opt\OptHostTargets.cs', 'T1Guard=NewGuard\(new MethodBase\[\]\{IdentityMethod,OwnerPrefix,OwnerField\}', 'T1Guard=NewGuard(new MethodBase[]{IdentityMethod,OwnerPrefix}', 'bound.OptGuard',
          '^G9 bound\.OptGuard: FAIL mode guard: total=73 pass=\d+ fail=[1-9]\d* skip=0, pinned total=73 pass=73 fail=0 skip=0; .*mode guard: FAIL guard-T1Guard-holds-csf'),
        # M1 B11b: OptHost's guard walk no longer counts ModCore's members as guarded (mutant m20-guarded-no-modcore passed G10 and every
        # bound.OptGuard check before the pinned sizes): mode guard's guard-sizes-pinned fails
        @('build-bound-optguard-guarded', 'parts\20-Opt\OptHost.cs', '\|\|a==typeof\(ModCore\.Mods\.ModBase\)\.Assembly\|\|', '||', 'bound.OptGuard',
          '^G9 bound\.OptGuard: FAIL mode guard: total=73 pass=\d+ fail=[1-9]\d* skip=0, pinned total=73 pass=73 fail=0 skip=0; mode guard: FAIL guard-sizes-pinned'),
        # M1 B11 fixes round 1 (verifier finding "bound.OptGuard checks only OptHost's five guards"; plant b6): OptClient's mirrored guard
        # list without EnsureLegacyImportUnsafe (port review risk 9) passed G10 and bound.OptGuard; mode guard now reads OptClient's
        # guarded set: client-guard-sizes-pinned and client-guard-risk9 fail
        @('build-bound-optguard-client-import', 'parts\20-Opt\OptClient.cs', '\(OptCore\.Method\(settings,"EnsureLegacyImportUnsafe",true,typeof\(void\)\),Mir\),', '', 'bound.OptGuard',
          '^G9 bound\.OptGuard: FAIL mode guard: total=73 pass=71 fail=2 skip=0, pinned total=73 pass=73 fail=0 skip=0; mode guard: FAIL client-guard-sizes-pinned'))) {
      $bb = New-SeededBuild $bs[0] $bs[1] $bs[2] $bs[3]
      Invoke-Gate "G9-seed-$($bs[0].Substring(6))" 1 'G9.ps1' @('-Build', (Split-Path (Split-Path (Split-Path $bb -Parent) -Parent) -Parent), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir "$($bs[0])-g9-report"), '-Only', $bs[4]) $bs[5]
    }
    # M1 B6 fixes round 1 (finding "G9 bound verdict compares only pass/fail counts", the parts lens's p12-disabled-guard): part
    # 12's prefix without its Disabled guard turns mode disabled's two repair oracles to PASS and fails
    # counterMatchesActualRejection and the control expectation instead; the counts stay 25/27, only the names show it
    # M1 B9b (gap G3-B9-1 of offline verification): the realistic part-25 port of DeathSoundPatch::Bind with a planted defect at its
    # converted 0Harmony check: another file, and the condition inverted. With the repository's allowlist Bind's reviewed MANUAL row no
    # longer matches the changed body (the report prints a HASH line for the row, not the hunks). With a copy of the allowlist without
    # that row (Bind's other hunks stay unexplained, so G-PARITY fails either way) the report lists Bind's hunks: since IlDiff leaves the
    # deleted base check's `||` brtrue and the brtrue on FileMatches unpaired, PIN's CheckFilePin judges the conversion inside the real
    # Bind and names the defect (before B9b the hunk was "a matched branch targets another place"; on the unseeded build with the same
    # copy the conversion hunk is explained and neither text is printed)
    $alAll = [IO.File]::ReadAllLines((Join-Path $GateDir 'parity-allowlist.txt'))
    $bindRow = @($alAll | Where-Object { $_ -like "method-changed`tDeathSoundPatch::Bind|Void()`t*" })
    if ($bindRow.Count -ne 1) { throw 'the DeathSoundPatch::Bind row of parity-allowlist.txt was not found' }
    $alNoBind = Join-Path $WorkDir 'parity-allowlist-no-bind.txt'; [IO.File]::WriteAllLines($alNoBind, [string[]]@($alAll | Where-Object { $_ -cne $bindRow[0] }))
    foreach ($fs in @(
        @('build-gparity-filepin-wrongfile', 'FileMatches\("0Harmony\.dll"\)\)throw', 'FileMatches("HashlinkSharp.dll"))throw', 'PIN: EnvironmentPins\.FileMatches\(ldstr "HashlinkSharp\.dll"\) does not name the constant "0Harmony\.dll", the file of the removed pin 70E76478'),
        @('build-gparity-filepin-inverted', 'if\(!TwinCells\.Startup\.EnvironmentPins\.FileMatches\("0Harmony\.dll"\)\)throw', 'if(TwinCells.Startup.EnvironmentPins.FileMatches("0Harmony.dll"))throw', 'PIN: .*\(the condition is inverted\)'))) {
      $fb = New-SeededBuild $fs[0] 'parts\25-DeathSound\DeathSoundPatch.cs' $fs[1] $fs[2]
      $fbDir = Split-Path (Split-Path (Split-Path $fb -Parent) -Parent) -Parent
      Invoke-Gate "G-PARITY-seed-$($fs[0].Substring(14))" 1 'G-PARITY.ps1' (GParityArgs $fbDir "$($fs[0])-report") 'HASH method-changed\tDeathSoundPatch::Bind\|Void\(\)' (Join-Path $WorkDir "$($fs[0])-report\G-PARITY.txt")
      Invoke-Gate "G-PARITY-seed-$($fs[0].Substring(14))-no-row" 1 'G-PARITY.ps1' ((GParityArgs $fbDir "$($fs[0])-no-row-report") + @('-Allowlist', $alNoBind)) $fs[3] (Join-Path $WorkDir "$($fs[0])-no-row-report\G-PARITY.txt")
    }
    # M1 B9 fixes round 1 (verifier finding "B9b's IlDiff branch unpairing lets PIN/CheckFilePin explain a dropped IsNullOrEmpty guard
    # of a converted 0Harmony check"; checklist K4): the real part 9 with the IsNullOrEmpty(harmonyAssembly.Location) disjunct of its
    # converted 0Harmony check dropped (ChainCache.cs:133, the verifier's plant p09-nullguard-drop). With the repository's allowlist
    # ChainCache::Install's hash-pinned MANUAL row fails (HASH); with a copy without that row the report lists Install's hunks and
    # CheckFilePin refuses the guard's removed brtrue (the B9b engine explained the conversion hunk R[50..60)/C[50..53) as PIN; on the
    # unseeded build with the same copy the conversion hunk R[54..60)/C[54..57) is PIN and the text is not printed)
    $ccRow = @($alAll | Where-Object { $_ -like "method-changed`tChainCache::Install|Void()`t*" })
    if ($ccRow.Count -ne 1) { throw 'the ChainCache::Install row of parity-allowlist.txt was not found' }
    $alNoCc = Join-Path $WorkDir 'parity-allowlist-no-chaincache.txt'; [IO.File]::WriteAllLines($alNoCc, [string[]]@($alAll | Where-Object { $_ -cne $ccRow[0] }))
    $gb9 = New-SeededBuild 'build-gparity-p09-guard-dropped' 'parts\09-Load\ChainCache.cs' 'if\(string\.IsNullOrEmpty\(harmonyAssembly\.Location\)\|\|!TwinCells\.Startup\.EnvironmentPins\.FileMatches\("0Harmony\.dll"\)\)throw' 'if(!TwinCells.Startup.EnvironmentPins.FileMatches("0Harmony.dll"))throw'
    $gb9Dir = Split-Path (Split-Path (Split-Path $gb9 -Parent) -Parent) -Parent
    Invoke-Gate 'G-PARITY-seed-p09-guard-dropped' 1 'G-PARITY.ps1' (GParityArgs $gb9Dir 'build-gparity-p09-guard-dropped-report') 'HASH method-changed\tChainCache::Install\|Void\(\)' (Join-Path $WorkDir 'build-gparity-p09-guard-dropped-report\G-PARITY.txt')
    Invoke-Gate 'G-PARITY-seed-p09-guard-dropped-no-row' 1 'G-PARITY.ps1' ((GParityArgs $gb9Dir 'build-gparity-p09-guard-dropped-no-row-report') + @('-Allowlist', $alNoCc)) "PIN: removed 'brtrue\.s #\d+' jumps out of the removed code and no removed pin decides it: the converted check loses a condition \(checklist K4: its IsNullOrEmpty guard stays\)" (Join-Path $WorkDir 'build-gparity-p09-guard-dropped-no-row-report\G-PARITY.txt')
    $bb = New-SeededBuild 'build-bound-network-disabled-guard' 'parts\12-Network\MobMoveQueuePatch.cs' 'if \(Disabled\) return true;' ''
    Invoke-Gate 'G9-seed-bound-network-disabled-guard' 1 'G9.ps1' @('-Build', (Split-Path (Split-Path (Split-Path $bb -Parent) -Parent) -Parent), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir 'build-bound-network-disabled-guard-g9-report'), '-Only', 'bound.Network') '^G9 bound\.Network: FAIL mode disabled: failing checks \[control-expectation, counterMatchesActualRejection\], pinned \[burstKeepsNewestPending, newestPendingSurvivesReordering\]; mode disabled: FAIL '
    # the stall without COOP_PROBE=1: both guards removed (SwitchTable drops TC_QA_STALL without the probe, LastStep.Arm
    # checks the probe again), so stall-noprobe sleeps while its note still says ignored
    $s = New-SeededCopy 'build-bound-stall-no-probe' @(
      @{ file = 'src\Diagnostics\LastStep.cs'; pattern = 'if \(snapshot == null \|\| !snapshot\.Probe \|\| stall == null\)'; replacement = 'if (snapshot == null || stall == null)' },
      @{ file = 'src\Platform\SwitchTable.cs'; pattern = 'if \(!probe\)\r?\n\s*\{\r?\n\s*notes\.Add\(ProbeOff\(QaStallName, value\)\);\r?\n\s*return null;\r?\n\s*\}'; replacement = 'if (!probe) notes.Add(ProbeOff(QaStallName, value));' })
    if ($s.Code -ne 0) { throw "seed build-bound-stall-no-probe did not build (see $($s.Log))" }
    Invoke-Gate 'G9-seed-bound-stall-no-probe' 1 'G9.ps1' @('-Build', (Join-Path $s.Dir 'out'), '-RefDir', $RefDir, '-SrcRoot', $g9Src, '-ReleaseDll', $g9Rel, '-ReportDir', (Join-Path $WorkDir 'build-bound-stall-no-probe-g9-report'), '-Only', 'bound.LastStep') 'mode stall-noprobe: total=5 pass=\d+ fail=[1-9]\d* skip=0, pinned total=5 pass=5 fail=0 skip=0; mode stall-noprobe: FAIL no-sleep'
    # M1 B3b (section 10 item 13): a planted defect in ModuleHost turns G10 red; each seed fails for its own reason
    foreach ($gs in @(
        @('build-g10-frame-order', 'for \(int i = 0; i < frames\.Length; i\+\+\)', 'for (int i = frames.Length - 1; i >= 0; i--)', '^G10 order: FAIL .*frame forwarding'),
        @('build-g10-no-rollback', [regex]::Escape('" failed: " + message + "; " + RollBack(run, s));'), '" failed: " + message + "; rollback complete (0/0 steps)");', '^G10 fail-init-first: FAIL '),
        @('build-g10-text', [regex]::Escape('" installed in "'), '" installed after "', '^G10 log-grammar: FAIL '),
        @('build-g10-prepass', 'if \(snapshot\.IsOff\(n\)\)', 'if (false && snapshot.IsOff(n))', '^G10 switch-CoopCorpseRotationFix-TC_CORPSE_ROTATION_DISABLE: FAIL '))) {
      $gb = New-SeededBuild $gs[0] 'src\Platform\ModuleHost.cs' $gs[1] $gs[2]
      Invoke-Gate "G10-seed-$($gs[0].Substring(10))" 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Split-Path (Split-Path (Split-Path $gb -Parent) -Parent) -Parent) "$($gs[0])-report") $gs[3]
    }
    # M1 B3c (D-M1-08): EnvironmentPins.FileMatches must ask ModuleHost's test override first; the G10 file-pin stubs call it
    $gPin = New-SeededBuild 'build-g10-pin-override' 'src\Startup\EnvironmentPins.Files.cs' 'var over = TwinCells\.Platform\.ModuleHost\.FileMatchesOverride;' 'System.Func<string, bool>? over = null;'
    Invoke-Gate 'G10-seed-pin-override' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Split-Path (Split-Path (Split-Path $gPin -Parent) -Parent) -Parent) 'build-g10-pin-override-report') '^G10 file-pin-mismatch: FAIL '
    # M1 B7a (gap G3-P-4): HookHub.Matched(slot, n, original) must report to the row whose target is the rebuilt method; the
    # B6 form (the first slot for every target) fails G10's transpiler-per-target scenario
    $gRep = New-SeededBuild 'build-g10-report-target' 'src\Platform\HookHub.cs' 'ReportFor\(slot, sites, original\);' 'Report(slot, sites);'
    Invoke-Gate 'G10-seed-report-target' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Split-Path (Split-Path (Split-Path $gRep -Parent) -Parent) -Parent) 'build-g10-report-target-report') '^G10 transpiler-per-target: FAIL '
    # M1 B7a (gap G6-B7-1 of offline verification): part 23's transpiler emits the other helper on each of its two targets,
    # so build/transpilers.tsv's helpers column of slots 13 and 14 no longer names the part methods its output calls; G10
    # install-once's helper check fails (the parts pass and the transpiler decisions sites=1/1 still pass)
    $gHelp = New-SeededBuild 'build-g10-helper-swap' 'parts\23-BranchVisibility\CoopBranchVisibilityPatch.cs' '\?nameof\(ReviveSameBranch\):nameof\(CorpseSameBranch\)' '?nameof(CorpseSameBranch):nameof(ReviveSameBranch)'
    Invoke-Gate 'G10-seed-helper-swap' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Split-Path (Split-Path (Split-Path $gHelp -Parent) -Parent) -Parent) 'build-g10-helper-swap-report') "^G10 install-once: FAIL .*slot 13's helpers column equals the part methods its output calls"
    # The four existing frame delegates must still be public, even if the new Pad callback needs different wiring.
    $frameSeed = "void IOnFrameUpdate.OnFrameUpdate(double dt) => OnFrameUpdate(dt);`r`n    internal void OnFrameUpdate(double dt)"
    $gFrameVisibility = New-SeededBuild 'build-g10-frame-visibility' 'parts\22-BossTarget\CoopBossTargetFix.cs' 'public void OnFrameUpdate\(double dt\)' $frameSeed
    $gFrameBuild = Split-Path (Split-Path (Split-Path $gFrameVisibility -Parent) -Parent) -Parent
    Invoke-Gate 'G10-seed-frame-visibility' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args $gFrameBuild 'g10-frame-visibility-report' @('-Only', 'install-once')) '^G10 install-once: FAIL .*row 22 frame is the entry.s own OnFrameUpdate'
    # M1 B7b (D-M1-16): ModuleContext hands part 27 TwinCells' data root even when only the old CoopPack folder holds a marker,
    # so the upgrader's earlier D-pad choice would be decided again; G10 install-once's real-folder check of part 27 fails
    $gPad = New-SeededBuild 'build-g10-pad-marker' 'src\Platform\ModuleContext.cs' 'DataRoot = row\.Id == ModuleId\.Pad \? PadMarkerRoot\(dataRoot, fileExists\) : dataRoot;' 'DataRoot = dataRoot;'
    Invoke-Gate 'G10-seed-pad-marker' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Split-Path (Split-Path (Split-Path $gPad -Parent) -Parent) -Parent) 'build-g10-pad-marker-report') "^G10 install-once: FAIL .*part 27's context passes the old CoopPack folder"
    # M1 B7b (gap G2-B7-1): PadFixGate no longer sets its public field Tripped at the trip, which the pad probe reads by
    # reflection (FaultGate's own Tripped still trips); G10 install-once's product-type check of the gate fails
    $gGate = New-SeededBuild 'build-g10-padgate-field' 'parts\27-Pad\PadFixGate.cs' 'protected override void OnTripped\(\) => Tripped = true;' 'protected override void OnTripped() { }'
    Invoke-Gate 'G10-seed-padgate-field' 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Split-Path (Split-Path (Split-Path $gGate -Parent) -Parent) -Parent) 'build-g10-padgate-field-report') "^G10 install-once: FAIL .*8 consecutive faults: FaultEdge true once, at the 8th"
    # M1 B3 fixes round 1 (verifier findings): host, journal and receiver defects that only the new G10 scenarios catch -
    # game init marked done after the loop (a nested delivery installs twice), the adoption's "held" set limited to the
    # module's own journal (a foreign late install is adopted), Commit's unreported-transpiler check off, and the
    # IOnGameInit receiver back at int.MaxValue (DCCM runs it last, after a throwing priority-0 receiver)
    foreach ($gs in @(
        @{ name = 'build-g10-gameinit-done-late'; match = '^G10 gameinit-reentrant: FAIL '; edits = @(
            @{ file = 'src\Platform\ModuleHost.cs'; pattern = '(\r?\n\s*)run\.GameInitDone = true;'; replacement = '' },
            @{ file = 'src\Platform\ModuleHost.cs'; pattern = '(foreach \(var s in deferred\)\r?\n\s*InstallAtGameInit\(run, s\);)'; replacement = '$1 run.GameInitDone = true;' }) },
        @{ name = 'build-g10-held-own-journal'; match = '^G10 foreign-late-during-tx: FAIL '; edits = @(
            @{ file = 'src\Platform\HookHub.Journal.cs'; pattern = [regex]::Escape('var held = new HashSet<string>(s_all.Where('); replacement = 'var held = new HashSet<string>(j.Records.Where(' }) },
        @{ name = 'build-g10-commit-report-off'; match = '^G10 transpiler-adopted-unreported: FAIL '; edits = @(
            @{ file = 'src\Platform\HookHub.Journal.cs'; pattern = [regex]::Escape('if (installed && (!s.State.Decided || !s.State.Ok))'); replacement = 'if (false && installed && (!s.State.Decided || !s.State.Ok))' }) },
        @{ name = 'build-g10-gameinit-priority'; match = '^G10 gameinit-receiver-order: FAIL '; edits = @(
            @{ file = 'src\Platform\Dccm\GameInitReceiver.cs'; pattern = 'internal const int GameInitPriority = -1;'; replacement = 'internal const int GameInitPriority = int.MaxValue;' }) },
        # M1 B3 fixes round 2 (verifier findings): the two round-1 rules without a seed (the leftover check: a Harmony rollback
        # step that marks its record undone without unpatching; the unattributed-gate note left unwired), the two journal
        # defects of the uninstall bookkeeping (InstallPatch's held check in any state, AfterUnpatch's owner filter off), and
        # the reverts of this round's host fixes (no rollback when Begin throws at game init, Frame's counter cadence after
        # an all-off Install, the receiver registered for an all-off run, no note for a gate built in another module's call)
        @{ name = 'build-g10-harmony-rollback-skipped'; match = '^G10 [a-z0-9-]+: FAIL .*a patch HookHub does not hold'; edits = @(
            @{ file = 'src\Platform\HookHub.Journal.cs'; pattern = [regex]::Escape('r.Harmony!.Unpatch(r.Target!, r.PatchMethod!);'); replacement = '_ = r.PatchMethod;' }) },
        @{ name = 'build-g10-qanote-not-wired'; match = '^G10 qa-gate-unattributed: FAIL '; edits = @(
            @{ file = 'src\Platform\ModuleHost.cs'; pattern = [regex]::Escape('FaultGate.QaNote = line => Say(log, false, line);'); replacement = 'FaultGate.QaNote = null;' }) },
        @{ name = 'build-g10-patch-held-any-state'; match = '^G10 unpatch-then-repatch: FAIL '; edits = @(
            @{ file = 'src\Platform\HookHub.Journal.cs'; pattern = [regex]::Escape('r.Kind == RecordKind.Harmony && r.State == RecordState.Installed && r.PatchKind == kind'); replacement = 'r.Kind == RecordKind.Harmony && r.PatchKind == kind' }) },
        @{ name = 'build-g10-unpatch-owner-ignored'; match = '^G10 unpatch-own-owner-shared-target: FAIL '; edits = @(
            @{ file = 'src\Platform\HookHub.Journal.cs'; pattern = [regex]::Escape('if (owner != "*" && r.Owner != owner)'); replacement = 'if (false && owner != "*" && r.Owner != owner)' }) },
        @{ name = 'build-g10-gameinit-begin-no-rollback'; match = '^G10 hookhub-misuse: FAIL '; edits = @(
            @{ file = 'src\Platform\ModuleHost.cs'; pattern = [regex]::Escape('" failed at game init: host error: " + FaultGate.Innermost(e) + "; " + RollBack(run, s));'); replacement = '" failed at game init: host error: " + FaultGate.Innermost(e) + "; rollback complete (1/1 steps)");' }) },
        @{ name = 'build-g10-frame-alloff'; match = '^G10 all-off-probe-files: FAIL '; edits = @(
            @{ file = 'src\Platform\ModuleHost.cs'; pattern = [regex]::Escape('if (run == null || run.Switches.AllOff)'); replacement = 'if (run == null)' }) },
        @{ name = 'build-g10-wire-alloff'; match = '^G10 wire-after-install: FAIL '; edits = @(
            @{ file = 'src\Platform\Dccm\GameInitReceiver.cs'; pattern = [regex]::Escape('if (run == null || run.Switches.AllOff)'); replacement = 'if (run == null)' }) },
        @{ name = 'build-g10-crossmodule-note-off'; match = '^G10 qa-gate-cross-module: FAIL '; edits = @(
            @{ file = 'src\Platform\FaultGate.cs'; pattern = [regex]::Escape('else if (Module != s_qaModule)'); replacement = 'else if (false)' }) },
        # M1 B5a (gap G4-B5-1, B4 mutant m20): a built row's Create that returns a no-op frame (row 18) or a stand-in
        # Initialize (row 14) passes every install line it can; install-once's CheckCreates catches both
        @{ name = 'build-g10-create-noop-frame'; match = "^G10 install-once: FAIL .*row 18 frame is the entry's own OnFrameUpdate"; edits = @(
            # M1 B7a: rows 21 and 22 are frame rows too, so the edit names row 18's Create
            @{ file = 'src\Platform\Parts\ModuleTable.Parts.cs'; pattern = '(new global::CoopSteamInviteFix\(\);\r?\n\s*return new ModuleInstance\(m, m\.Initialize, )frame: m\.OnFrameUpdate\);'; replacement = '${1}frame: d => { });' }) },
        @{ name = 'build-g10-create-standin-init'; match = "^G10 install-once: FAIL .*row 14 Initialize is the entry's own Initialize"; edits = @(
            @{ file = 'src\Platform\Parts\ModuleTable.Parts.cs'; pattern = '(new global::CoopReviveFix\(\);\r?\n\s*return new ModuleInstance\(m, )m\.Initialize\);'; replacement = '${1}() => { });' }) },
        # M1 B6a (gap G5-B6-1, the B5 round-1 gates lens's s03b): the breadcrumb prefix without Priority.First runs after the
        # module's own prefix; breadcrumb-patches checks the run order (the step current when the module's prefix ran)
        @{ name = 'build-g10-crumb-priority'; match = "^G10 breadcrumb-patches: FAIL .*the breadcrumb prefix \(Priority\.First\) runs before the module's own prefix"; edits = @(
            @{ file = 'src\Platform\HookHub.Breadcrumbs.cs'; pattern = [regex]::Escape('new HarmonyMethod(BreadcrumbMethod(row.Prefix, false)) { priority = Priority.First };'); replacement = 'new HarmonyMethod(BreadcrumbMethod(row.Prefix, false));' }) },
        # M1 B6a (gap G5-B6-2, the B5 round-1 behaviour lens's f1): part 14 failing before its native subscription (the pinned
        # fake-death field check inverted) no longer passes install-once
        @{ name = 'build-g10-revive-early-failure'; match = "^G10 install-once: FAIL .*(row 14 line|part 14 failed in the native add accessor through HookHub\.AddEvent)"; edits = @(
            @{ file = 'parts\14-Revive\CoopReviveFix.cs'; pattern = [regex]::Escape('if(FakeDead==null ||'); replacement = 'if(FakeDead!=null ||' }) },
        # M1 B6 fixes round 1 (finding "G10 install-once checks the Ready/Disabled state of parts 9, 11, 12, 13 and 15 but not 4, 6
        # and 8"; the behaviour lens's d4-unpublished): part 4 never publishes, so its postfix returns at once every frame while
        # its install line still says harmony=1; install-once now checks the state of every built row
        @{ name = 'build-g10-dialog-unpublished'; match = "^G10 install-once: FAIL .*part 4 is ready to run"; edits = @(
            @{ file = 'parts\04-DialogPresence\DialogPresencePatch.cs'; pattern = 'Published=true;'; replacement = '' }) },
        # M1 B11b (B11pre-14 / B11a-14, the R13 identity): OptClient.PatchName accepts CoopSyncFixes' prefix by its name only, so a
        # same-name method of another type passes as CSF's; opt-csf-present's PatchName checks fail
        @{ name = 'build-g10-opt-r13-name-only'; match = '^G10 opt-csf-present: FAIL '; edits = @(
            @{ file = 'parts\20-Opt\OptClient.cs'; pattern = [regex]::Escape('return m==_csfLevelPrefix?m.Name:m.Name+"(unpinned body)";'); replacement = 'return m.Name;' }) },
        # M1 B11b (gap G10-B11-1; B10's plants p14 and p15): CoopSyncFixes' AfterRollback emptied, and TryGetClientTicket reporting every
        # wire open; csf-rollback-ticket fails on each (before B11b only G-PARITY's hash pin caught them)
        @{ name = 'build-g10-csf-afterrollback-empty'; match = '^G10 csf-rollback-ticket: FAIL .*IRollbackAware\.AfterRollback resets RepairInitializationComplete'; edits = @(
            @{ file = 'parts\19-SyncFixes\CoopSyncFixes.cs'; pattern = [regex]::Escape('void IRollbackAware.AfterRollback(){if(RepairInitializationComplete)RepairInitializationComplete=false;}'); replacement = 'void IRollbackAware.AfterRollback(){}' }) },
        @{ name = 'build-g10-csf-ticket-open'; match = '^G10 csf-rollback-ticket: FAIL .*TryGetClientTicket with an entry \(ticket set, closed\)'; edits = @(
            @{ file = 'parts\19-SyncFixes\CoopSyncFixes.WireEpoch.cs'; pattern = [regex]::Escape('ticket=state.ClientTicket;open=state.ClientOpen;return true;'); replacement = 'ticket=state.ClientTicket;open=true;return true;' }) },
        # M1 B11b (gap G2-B11-3): CoopOpt.Initialize without its IlBytes.Clear keeps the module images of the install-time IL reads
        @{ name = 'build-g10-opt-ilbytes-kept'; match = '^G10 install-once: FAIL .*IlBytes holds no module image after row 20''s Initialize'; edits = @(
            @{ file = 'parts\20-Opt\CoopOpt.cs'; pattern = [regex]::Escape('}TwinCells.Platform.IlBytes.Clear();'); replacement = '}' }) },
        # M1 B11 fixes round 1 (verifier finding "no offline test checks that OptHost registers its IOnGameEndInit receiver with DCCM's
        # EventSystem"; plant b8): OptHost.Install without EventSystem.AddReceiver; install-once's registration check fails (and its
        # end-init, now broadcast through DCCM's EventSystem, installs nothing)
        @{ name = 'build-g10-opt-endinit-unregistered'; match = '^G10 install-once: FAIL .*OptHost''s end-init receiver is registered with DCCM''s EventSystem once'; edits = @(
            @{ file = 'parts\20-Opt\OptHost.cs'; pattern = [regex]::Escape('ModCore.Events.EventSystem.AddReceiver(EndInitReceiver);'); replacement = '' }) })) {
      $gsCopy = New-SeededCopy $gs.name $gs.edits
      if ($gsCopy.Code -ne 0) { throw "seed $($gs.name) did not build (see $($gsCopy.Log))" }
      Invoke-Gate "G10-seed-$($gs.name.Substring(10))" 1 'G10\Invoke-ModuleHarness.ps1' (G10Args (Join-Path $gsCopy.Dir 'out') "$($gs.name)-report") $gs.match
    }
    # M1 B11 fixes round 1 (verifier findings "G10 does not check which patch method or reverse source each part-20 late install uses",
    # "the G8-B11-1 reverse-copy check cannot tell A1's two reverse copies apart"; plants pl03 / s13 and pl04): a source seed that changes
    # an install is rebuilt with -UpdatePatchData inside its copy (the developer's step: the copy's build/patch-targets.txt follows the
    # defect, so the build and G-PATCH pass) and runs through the copy's own G10 (its patch-targets.txt is the one the build's build.json
    # names), with the RefDir copy two folders deep of the DCCM cases above. A1's two reverse sources swapped: install-once's reverse
    # pairing fails, so the copy (IsSyncMob's body, which reads the legacy settings storage) never runs and the default root stays
    # unchanged (pl03 wrote DCCM's folders into the EXP root); A1's two prefixes swapped in OptHost.Install: the reviewed pairing fails
    foreach ($us in @(
        @{ name = 'build-g10-opt-reverse-swap'; match = '^G10 install-once: FAIL .*A1''s reverse records pair each source with its own stub'; edits = @(
            @{ file = 'parts\20-Opt\OptHostMobs.cs'; pattern = [regex]::Escape('nameof(MS.IsMobHostileToPlayers),typeof(Mob)),HookHub.Method(typeof(OptHost),nameof(OriginalHostileStub))'); replacement = 'nameof(MS.IsSyncMob),typeof(Mob)),HookHub.Method(typeof(OptHost),nameof(OriginalHostileStub))' },
            @{ file = 'parts\20-Opt\OptHostMobs.cs'; pattern = [regex]::Escape('var syncCopy=HookHub.ReversePatch(ModuleId.Opt,HookHub.Method(typeof(MS),nameof(MS.IsSyncMob),typeof(Mob))'); replacement = 'var syncCopy=HookHub.ReversePatch(ModuleId.Opt,HookHub.Method(typeof(MS),nameof(MS.IsMobHostileToPlayers),typeof(Mob))' }) },
        @{ name = 'build-g10-opt-prefix-swap'; match = '^G10 install-once: FAIL .*part 20''s Harmony records \(kind target method owner priority\) are the reviewed SRC pairing'; edits = @(
            @{ file = 'parts\20-Opt\OptHost.cs'; pattern = [regex]::Escape('nameof(MS.IsMobHostileToPlayers),typeof(Mob)),prefix:HookHub.Prefix(typeof(OptHost),nameof(BeforeHostile),Priority.Last)'); replacement = 'nameof(MS.IsMobHostileToPlayers),typeof(Mob)),prefix:HookHub.Prefix(typeof(OptHost),nameof(BeforeSyncMob),Priority.Last)' },
            @{ file = 'parts\20-Opt\OptHost.cs'; pattern = [regex]::Escape('nameof(MS.IsSyncMob),typeof(Mob)),prefix:HookHub.Prefix(typeof(OptHost),nameof(BeforeSyncMob),Priority.Last)'); replacement = 'nameof(MS.IsSyncMob),typeof(Mob)),prefix:HookHub.Prefix(typeof(OptHost),nameof(BeforeHostile),Priority.Last)' }) })) {
      $usCopy = New-SeededCopy $us.name $us.edits @() -NoBuild
      & $pwsh -NoProfile -File (Join-Path $usCopy.Dir 'build\build.ps1') -RefDir $RefDir -ResPak $ResPak -SteamApi64 $SteamApi64 -OutDir (Join-Path $usCopy.Dir 'out') -Label $us.name -UpdatePatchData *> $usCopy.Log
      if ($LASTEXITCODE -ne 0) { throw "seed $($us.name) did not build with -UpdatePatchData (see $($usCopy.Log))" }
      Invoke-PathGate "G10-seed-$($us.name.Substring(10))" 1 (Join-Path $usCopy.Dir 'build\gates\G10\Invoke-ModuleHarness.ps1') @('-Build', (Join-Path $usCopy.Dir 'out'), '-RefDir', $g10Ref, '-ReportDir', (Join-Path $WorkDir "$($us.name)-report"), '-Only', 'install-once') @(
        $us.match, '^G10 dccm data folders: unchanged \(default root .+\\g10-dccm\\root; ')
    }
    $b7 = New-SeededBuild 'build-legacy-body' 'legacy\Tools\MultiplayerUILang.cs' 'Initializing MultiplayerModLang\.\.\.' 'Initializing MultiplayerModLang..!'
    Invoke-Gate 'G-IL-legacy-seed-body-change' 1 'G-IL.ps1' (GilLegacyArgs $b7 'gil-legacy-body' $null) '^method-changed\s+DeadCellsMultiplayerMod\.Tools\.ModLang\.MultiplayerModLang::\S+\s+[0-9A-F]{16}\s+\(body\)' (Join-Path $WorkDir 'gil-legacy-body\G-IL-legacy.txt')
    $b8 = New-SeededBuild 'build-src-only' $null $null $null 'src\SeededSrcOnly.cs' "namespace TwinCells.Seeded { public static class SrcOnly { public static int A() => 2; } }`n"
    Invoke-Gate 'G-IL-legacy-seed-src-only' 1 'G-IL.ps1' (GilLegacyArgs $b8 'gil-legacy-src-only' $null) '^## differences not on the allowlist \([1-9]' (Join-Path $WorkDir 'gil-legacy-src-only\G-IL-legacy.txt')
    $exOk = Join-Path $WorkDir 'il-legacy-src-exempt-srconly.txt'
    # M1 B2a: the repository's reviewed exemptions (the platform types) plus the seeded one, so only the seed decides
    [IO.File]::WriteAllLines($exOk, [string[]](@([IO.File]::ReadAllLines((Join-Path $GateDir 'il-legacy-src-exempt.txt'))) + "TwinCells.Seeded.SrcOnly`tseeded: a new src/ type exempted by a reviewed row"))
    Invoke-Gate 'G-IL-legacy-src-only-exempted' 0 'G-IL.ps1' ((GilLegacyArgs $b8 'gil-legacy-src-exempted' $null) + @('-SrcExempt', $exOk)) '^G-IL: PASS legacy '
    Invoke-Gate 'G-IL-all-seed-src-only' 1 'G-IL.ps1' (GilArgs $b8 'gil-all-src-only' $null) 'type-added\s+TwinCells\.Seeded\.SrcOnly\s' (Join-Path $WorkDir 'gil-all-src-only\G-IL-allowlist.txt')
    # review round 4 (finding L-unpin): the gutted StartupGate with its rows deleted from the list still fails
    Invoke-Gate 'G-IL-legacy-seed-unpin-gutted' 1 'G-IL.ps1' ((GilLegacyArgs $b6 'gil-legacy-unpin-gutted' $null) + @('-Allowlist', $alNoGate)) '^## differences not on the allowlist \([1-9]' (Join-Path $WorkDir 'gil-legacy-unpin-gutted\G-IL-legacy.txt')
    # review round 4 (finding "a non-part type that shadows a referenced framework type"): CS0436/CS0435/CS0437/CS0438 are
    # build errors (build/lib/CompileOptions.ps1 $TcErrors), so the shadow never reaches G-IL or G-PARITY. Review round 5:
    # build.ps1 reports them as deny-list hits (row type-conflict-diagnostic) before the compile-error path
    Test-SeededBuildFails 'build-shadow-binaryprimitives' 'src\SeededShadow.cs' ("namespace System.Buffers.Binary { internal static class BinaryPrimitives { public static ushort ReadUInt16LittleEndian(System.ReadOnlySpan<byte> s) => 0; " +
      "public static int ReadInt32LittleEndian(System.ReadOnlySpan<byte> s) => 0; } }`n") 'deny-list type-conflict-diagnostic: CS0436 '
    # M1 B5b: part 05 (DownedAnchorPatch.cs:132) calls BitConverter, so the parts pass reports the conflict first, in its
    # form "deny-list type-conflict-diagnostic: compile error CS0436" (the same deny-list row; the build fails before the
    # compile)
    Test-SeededBuildFails 'build-shadow-bitconverter' 'src\SeededShadow2.cs' "namespace System { internal static class BitConverter { public static double ToDouble(byte[] v, int i) => 0; public static long DoubleToInt64Bits(double d) => 0; } }`n" 'deny-list type-conflict-diagnostic: (compile error )?CS0436 '
    # M1 B5b (gap G-B5-1): part 05's target with one by-reference parameter type given as by-value: the parts pass matches
    # RefKind, so no method has these parameter types and the build fails
    Test-SeedFailsToBuild 'build-byref-target-byvalue' @(@{ file = 'parts\05-DownedAnchor\DownedAnchorPatch.cs'; pattern = 'byRef,byRef\);'; replacement = 'byRef,typeof(double));' }) @() @('target DeadCellsMultiplayerMod\.ModEntry::ResolveLocalDownedAnchor\(dc\.en\.Hero,System\.Double,System\.Double,System\.Double&,System\.Double\) not found')
    # M1 B7a (gap G3-P-4): part 23's reported transpiler on two targets (slots 13, 14) whose MethodBase parameter is not
    # Harmony's __originalMethod: its report could not name the target it rebuilt, so the parts pass refuses the build
    Test-SeedFailsToBuild 'build-transpiler-two-targets-no-original' @(
      @{ file = 'parts\23-BranchVisibility\CoopBranchVisibilityPatch.cs'; pattern = 'IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod\)'; replacement = 'IEnumerable<CodeInstruction> instructions,MethodBase original)' },
      @{ file = 'parts\23-BranchVisibility\CoopBranchVisibilityPatch.cs'; pattern = 'GetMethod\(__originalMethod\.Name=='; replacement = 'GetMethod(original.Name==' },
      @{ file = 'parts\23-BranchVisibility\CoopBranchVisibilityPatch.cs'; pattern = 'in "\+__originalMethod\.Name\+'; replacement = 'in "+original.Name+' }) @() @(
      'reported transpiler CoopBranchVisibilityPatch::DownedLevelTestTranspiler has more than one install but no parameter')

    # ---------- review round 5 (D-M1-30): the scope-"all" rows of build/deny-list.tsv, the G-IL origin split and the M0
    # src/ type pins, and G1c in child processes ----------
    # a-pragma, g-bare-pragma (and the numeric spelling): a pragma that hides CS0436 is a deny-list hit, and so is the
    # suppressed CS0436 itself (WithReportSuppressedDiagnostics); the shadow never builds
    $shadowBp = "namespace System.Buffers.Binary { internal static class BinaryPrimitives { public static ushort ReadUInt16LittleEndian(System.ReadOnlySpan<byte> s) => 0; " +
                "public static int ReadInt32LittleEndian(System.ReadOnlySpan<byte> s) => 0; } }`n"
    $codec = 'legacy\Mobs\MobWireCodec.cs'
    foreach ($pc in @(@('cs0436', '#pragma warning disable CS0436'), @('bare', '#pragma warning disable'), @('numeric', '#pragma warning disable 436'))) {
      Test-SeedFailsToBuild "build-pragma-$($pc[0])" @(@{ file = $codec; pattern = '\A'; replacement = $pc[1] + "`r`n" }) @(@{ path = 'src\SeededShadow.cs'; text = $shadowBp }) @(
        'MobWireCodec\.cs:1: deny-list type-conflict-pragma', 'deny-list type-conflict-diagnostic: CS0436 \(suppressed\)')
    }
    # c-pragma-genpartial: the shadow declared partial in src/ and build/generated/ (origin generated+src)
    Test-SeedFailsToBuild 'build-pragma-genpartial' @(@{ file = $codec; pattern = '\A'; replacement = "#pragma warning disable CS0436`r`n" }) @(
      @{ path = 'src\SeededShadow.cs'; text = $shadowBp.Replace('internal static class', 'internal static partial class') },
      @{ path = 'build\generated\SeededShadow.g.cs'; text = "namespace System.Buffers.Binary { internal static partial class BinaryPrimitives { } }`n" }) @('MobWireCodec\.cs:1: deny-list type-conflict-pragma')
    # the deny list is required: a check without its reviewed row fails the build
    Test-SeedFailsToBuild 'build-denylist-row-missing' @(@{ file = 'build\deny-list.tsv'; pattern = '(?m)^type-conflict-pragma\t[^\n]*\n'; replacement = '' }) @() @("the check 'type-conflict-pragma' has no reviewed row")
    # e-newtype-genpartial: a new type declared partial in src/ and build/generated/ is in the legacy scope (off-list)
    $s = New-SeededCopy 'build-newtype-genpartial' @() @(@{ path = 'src\SeededSneak.cs'; text = "namespace TwinCells.Seeded { internal static partial class Sneak { public static int A() => 2; } }`n" },
      @{ path = 'build\generated\SeededSneak.g.cs'; text = "namespace TwinCells.Seeded { internal static partial class Sneak { } }`n" })
    if ($s.Code -ne 0) { throw "seed build-newtype-genpartial did not build (see $($s.Log))" }
    Invoke-Gate 'G-IL-legacy-seed-newtype-genpartial' 1 'G-IL.ps1' (GilLegacyArgs $s.Dll 'gil-legacy-newtype-genpartial' $null) '^## differences not on the allowlist \([1-9]' (Join-Path $WorkDir 'gil-legacy-newtype-genpartial\G-IL-legacy.txt')
    # d-unpin-genpartial: the gutted StartupGate made partial with a build/generated/ part, its rows deleted
    $s = New-SeededCopy 'build-unpin-genpartial' @(@{ file = 'src\Startup\StartupGate.cs'; pattern = 'internal static class StartupGate'; replacement = 'internal static partial class StartupGate' },
      @{ file = 'src\Startup\StartupGate.cs'; pattern = 'return !Blocked;'; replacement = 'return true;' }) @(@{ path = 'build\generated\StartupGate.g.cs'; text = "namespace TwinCells.Startup { internal static partial class StartupGate { } }`n" })
    if ($s.Code -ne 0) { throw "seed build-unpin-genpartial did not build (see $($s.Log))" }
    Invoke-Gate 'G-IL-legacy-seed-unpin-genpartial' 1 'G-IL.ps1' ((GilLegacyArgs $s.Dll 'gil-legacy-unpin-genpartial' $null) + @('-Allowlist', $alNoGate)) "M0 src/ type TwinCells\.Startup\.StartupGate has origin 'generated\+src'" (Join-Path $WorkDir 'gil-legacy-unpin-genpartial\G-IL-legacy.txt')
    # f-exempt-startupgate: the gutted StartupGate, its rows deleted, and an exemption row for it
    $exGate = Join-Path $WorkDir 'il-legacy-src-exempt-startupgate.txt'
    [IO.File]::WriteAllLines($exGate, [string[]]@("TwinCells.Startup.StartupGate`tseeded: an exemption of M0 start-up code"))
    Invoke-Gate 'G-IL-legacy-seed-exempt-startupgate' 1 'G-IL.ps1' ((GilLegacyArgs $b6 'gil-legacy-exempt-startupgate' $null) + @('-Allowlist', $alNoGate, '-SrcExempt', $exGate)) 'M0 src/ type TwinCells\.Startup\.StartupGate has an exemption row' (Join-Path $WorkDir 'gil-legacy-exempt-startupgate\G-IL-legacy.txt')
    # G1c builds each side in its own process: a per-process value planted in a copy of build.ps1 (this process's string
    # hash) must make the copy's G1c fail with a DIFF line for diagnostics.txt
    $s = New-SeededCopy 'g1c-per-process' @(@{ file = 'build\build.ps1'; pattern = [regex]::Escape('"end: errors=$($errs.Count) warnings=$($warns.Count)"'); replacement = '"end: errors=$($errs.Count) warnings=$($warns.Count) seed=$(''TwinCells''.GetHashCode())"' }) @() -NoBuild
    $log = Join-Path $WorkDir 'G1c-seed-per-process.log'
    & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G1c.ps1') -OutRoot $WorkDir -Label 'g1c-proc' -RefDir $RefDir -ResPak $ResPak -SteamApi64 $SteamApi64 *> $log
    $code = $LASTEXITCODE
    $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern '^DIFF  diagnostics\.txt  ' -Quiet)
    $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^(G1c|DIFF)' } | Select-Object -Last 3) -join ' / '
    $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f 'G1c-seed-per-process', 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
    if (-not $ok) { $bad++ }

    # ---------- review round 6: G-PARITY after the build's real parts pass ----------
    # Blocker "JITP never explains the attribute the parts pass adds" (ILTool prints NoInlining|NoOptimization as impl=72)
    # and minor finding "B1's G-PARITY evidence never exercises the build's parts pass": a repository copy with ONE SRC file
    # of part 07 (FrameFixRules.cs, order.tsv 'unchanged', copied byte for byte) is built by the copy's build.ps1 (the parts
    # pass adds [MethodImpl(NoInlining|NoOptimization)] to its 7 methods) and checked by the copy's own G-PARITY.ps1 (it
    # reads the copy's parts/order.tsv): all 7 methods are explained by JITP alone. The gate still exits 1 on the 16
    # type-removed rows of the partly built part (its other files are not in the copy), so the seed matches the part line.
    # The same file with [MethodImpl(AggressiveInlining)] on PaletteId (order.tsv 'edited') leaves that method unexplained.
    $packBuild = $local['ParityPackBuild']; $baseDll = $local['ParityBase']
    if (-not $packBuild -or -not $baseDll) { throw 'build/local.json ParityPackBuild and ParityBase are required for the G-PARITY pipeline seeds' }
    $ffr = Join-Path $packBuild 'source\CoopFrameFix\FrameFixRules.cs'
    $ffrSha = (Get-FileHash -LiteralPath $ffr -Algorithm SHA256).Hash
    $ffrText = [IO.File]::ReadAllText($ffr)
    $aggr = $ffrText.Replace('public static int PaletteId(', '[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] public static int PaletteId(')
    if ($aggr -eq $ffrText) { throw 'the PaletteId declaration of FrameFixRules.cs was not found' }
    # M1 B5a (gap G-B5-3, B1 R7-M1: the JITP seed was one small file): + SRC LobbyUiRules.cs of part 10 unchanged (76
    # lambdas, 13 yield returns): its 89 methods are identical (the compiler-made closure and iterator members) or explained
    # by JITP alone; the 71 unexplained rows are the type-removed rows of part 10's other types. (gap G-B5-4, B1 R6-M3: no
    # seed ran a converted part file through the build's parts pass and G-PARITY): the real build now holds parts 1, 2 and
    # 14 (the G-PARITY baselines are the positive); the negative below changes one converted call of a copy's
    # DeadCameraPatch.cs (HookHub.Matched(loads.Length) -> loads.Length - 1): REPORT no longer explains it.
    # M1 B8a: parts 07 and 10 are built, so the two
    # one-file positives are the real build's own G-PARITY lines (`G-PARITY 07 CoopFrameFix: ...` and `G-PARITY 10 CoopLobby:
    # ...` of the gate run, every method explained, JITP among the classes) and the copy-a-file form is gone. The negatives stay
    # as converted-part cases: [MethodImpl(AggressiveInlining)] on one method of each Rules file in a repository copy, its
    # order.tsv row 'unchanged' -> 'edited' for FrameFixRules.cs, leaves exactly that method unexplained.
    $ffrEdit = @{ file = 'parts\order.tsv'; pattern = '(\t07-Frame\tFrameFixRules\.cs\t[0-9A-F]{64}\t)unchanged\t'; replacement = '${1}edited' + "`t" }
    foreach ($jc in @(@('gparity-jitp-aggressive', $null, '[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] public static int PaletteId(', '^G-PARITY 07 CoopFrameFix: methods=\d+ identical=\d+ explained=\d+ \([A-Z0-9= ]+\) unexplained=1$', $null, 'parts\07-Frame\FrameFixRules.cs', 'public static int PaletteId\(', $ffrEdit),
                      @('gparity-jitp-lobbyui', $null, '[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] public static string Hint(', '^G-PARITY 10 CoopLobby: methods=\d+ identical=\d+ explained=\d+ \([A-Z0-9= ]+\) unexplained=1$', $null, 'parts\10-Lobby\LobbyUiRules.cs', 'public static string Hint\('),
                      @('gparity-converted-matched', $null, 'HookHub.Matched(loads.Length - 1);', '^G-PARITY 02 CoopDeadCameraFix: methods=23 identical=4 explained=18 \(BREADCRUMB=5 COUNTER=1 DERIVED=2 DROP=7 ENTRY=4 HOOK=4 JITP=17 PIN=4 PROXYV=1 TARGET=2\) unexplained=1$', $null, 'parts\02-DeadCamera\DeadCameraPatch.cs', 'HookHub\.Matched\(loads\.Length\);'),
                      # M1 B5b: two converted lines of part 03 (CoopDiag) that G-PARITY must not explain: the watchdog's STALL tail
                      # with another separator (BREADCRUMB's tail form is exactly " " + LastStep.Tail()) and a D-M1-12 verifier field
                      # with another constant than the proxyv-core row's
                      @('gparity-converted-tail', $null, '"; ",TwinCells.Diagnostics.LastStep.Tail()));', '^G-PARITY 03 CoopDiag: methods=144 identical=14 explained=129 \([A-Z0-9= ]+\) unexplained=1$', $null, 'parts\03-Diag\CoopDiagWatchdog.cs', '" ",TwinCells\.Diagnostics\.LastStep\.Tail\(\)\)\);'),
                      @('gparity-converted-core', $null, 'ProxyRaw="kore";', '^G-PARITY 03 CoopDiag: methods=144 identical=14 explained=129 \([A-Z0-9= ]+\) unexplained=1$', $null, 'parts\03-Diag\CoopDiagHooks.cs', 'ProxyRaw="core";'))) {
      if ($null -eq $jc[4]) {
        # a converted-part negative: one replacement (jc[6] -> jc[2]) in one part file (jc[5]) of the copy (M1 B8a: plus the
        # extra edit jc[7] when the case has one, the order.tsv class of that file)
        $jEdits = @(@{ file = $jc[5]; pattern = $jc[6]; replacement = $jc[2] }); if ($jc.Count -gt 7 -and $null -ne $jc[7]) { $jEdits += $jc[7] }
        $s = New-SeededCopy $jc[0] $jEdits @() -NoBuild
      } else {
      $s = New-SeededCopy $jc[0] @() @() -NoBuild
      New-Item -ItemType Directory -Path (Join-Path $s.Dir "parts\$($jc[4])") | Out-Null
      $dstFile = Join-Path $s.Dir "parts\$($jc[4])\$($jc[5])"
      if ($null -eq $jc[2]) { Copy-Item -LiteralPath $jc[6] -Destination $dstFile } else { [IO.File]::WriteAllText($dstFile, $jc[2], [Text.UTF8Encoding]::new($false)) }
      $srcSha = (Get-FileHash -LiteralPath $jc[6] -Algorithm SHA256).Hash
      # M1 B4b: parts/order.tsv already lists part 18 (seq 1): the part-07 row goes before it (parts.json order) and the
      # later data rows are renumbered (G-PARITY then sees parts=2; the seed matches the part-07 line). M1 B5a: parts 01,
      # 02 and 14 are listed too: the row goes before the first row of a later part (parts=5)
      $orderPath = Join-Path $s.Dir 'parts\order.tsv'
      $orderOut = [Collections.Generic.List[string]]::new(); $seqNo = 1; $added = $false; $partNo = [int]$jc[4].Substring(0, 2)
      foreach ($ol in [IO.File]::ReadAllLines($orderPath)) {
        if ($ol.Trim().Length -eq 0 -or $ol.StartsWith('#')) { $orderOut.Add($ol); continue }
        if (-not $added -and [int]$ol.Split("`t")[1].Substring(0, 2) -gt $partNo) { $orderOut.Add("$seqNo`t$($jc[4])`t$($jc[5])`t$srcSha`t$($jc[1])"); $seqNo++; $added = $true }
        $oc = $ol.Split("`t"); $oc[0] = "$seqNo"; $seqNo++; $orderOut.Add($oc -join "`t")
      }
      if (-not $added) { $orderOut.Add("$seqNo`t$($jc[4])`t$($jc[5])`t$srcSha`t$($jc[1])") }
      [IO.File]::WriteAllLines($orderPath, [string[]]$orderOut)
      }
      $blog = Join-Path $WorkDir "$($jc[0]).build.log"
      & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\build.ps1') -RefDir $RefDir -ResPak $ResPak -SteamApi64 $SteamApi64 -OutDir (Join-Path $s.Dir 'out') -Label $jc[0] *> $blog
      if ($LASTEXITCODE -ne 0) { throw "seed $($jc[0]) did not build (see $blog)" }
      $ga = @('-Build', (Join-Path $s.Dir 'out'), '-ReportDir', (Join-Path $WorkDir "$($jc[0])-report"), '-PackBuild', $packBuild, '-BaseDll', $baseDll, '-RefDir', $RefDir)
      $cache = if ($ParityCache) { $ParityCache } else { $local['ParityCache'] }
      if ($cache) { $ga += @('-CacheRoot', $cache) }
      $rel = if ($ReleaseDll) { $ReleaseDll } else { $local['ReleaseDll'] }
      if ($rel) { $ga += @('-ReleaseDll', $rel) }
      $log = Join-Path $WorkDir "$($jc[0]).log"
      & $pwsh -NoProfile -File (Join-Path $s.Dir 'build\gates\G-PARITY.ps1') @ga *> $log
      $code = $LASTEXITCODE
      $ok = $code -eq 1 -and [bool](Select-String -LiteralPath $log -Pattern $jc[3] -Quiet)
      $tail = (Get-Content -LiteralPath $log | Where-Object { $_ -match '^G-PARITY' } | Select-Object -Last 2) -join ' / '
      $results.Add(("{0,-34} expected exit {1}, got {2}: {3}   [{4}]" -f $jc[0], 1, $code, $(if ($ok) { 'OK' } else { 'UNEXPECTED' }), $tail))
      if (-not $ok) { $bad++ }
    }
  }
} catch { Write-Host "gate negatives ERROR: $($_.Exception.Message)"; exit 2 }

Complete-Negatives $(if ($NoBuildSeeds) { 'no source seeds' })
