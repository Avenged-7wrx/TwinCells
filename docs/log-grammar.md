# Log grammar

Decision D-M1-31 (2026-11-18): the text of every line the mod prints for the harness is set by the mod's code; the
harness scripts (`offline verification`: `qa/module-grammar.psd1`, `qa/core-translate.psd1`, `CoreChecks.ps1`, `core-pins-m1.json`)
follow it. This page and its machine-readable twin `docs/log-grammar.tsv` are the one reference of those lines, created
in M1 batch B3 (B3b). After each batch the harness scripts are compared with this reference.

## How it is kept true

- `docs/log-grammar.tsv` (one row per line form; columns id, channel, coverage, sources, template, note) is read by
  `build/lib/LogGrammar.cs`.
- `tests/offline/platform/LogGrammarTests.cs` (offline tests and G9's platform suite) checks it against the code
  statically, in both directions: every format string of `src/Platform`, `src/Platform/Dccm`, `src/Diagnostics`,
  `src/Startup/StartupGate.cs` and (from B3c) `src/Startup/EnvironmentPins.cs` matches a row of its file (or is an `ignore` row: a string that is no log text), and every
  fixed character of every row is made by string literals of the row's source files. It also checks that every id of the
  tsv is listed on this page and the other way round.
  B3 fixes round 1: a Serilog message template (the first argument of `Information`, `Warning`, `Error`, `Debug`,
  `Fatal`, `Verbose`) is always checked and keeps its properties as text with their render specifier, so a template
  changed from `{Line:l}` to `{Line}` (Serilog would then quote every `[TwinCells.Modules]` line) or from
  `{Product:l}` to `{Product}` fails the test; a row without fixed text must be one Serilog template of its sources.
- Gate G10 (`build/gates/G10`) checks it by behaviour: every line its scenarios print matches a row of its channel, and
  every row with coverage `g10` is printed by at least one scenario.
- A change of a line text changes the tsv and this page in the same commit. B2's texts are kept as they are
  (D-M1-31: `switched off by`, `all modules switched off by`, the notes).

## Syntax

- Channel: `modules` = lines that start with `[TwinCells.Modules] `, `hookhub` = `[TwinCells.HookHub] `, `startup`,
  `guard`, `verify` = the M0 lines `[TwinCells.Startup] `, `[TwinCells.Guard] `, `[TwinCells.Verify] `;
  `file:<name>` = a row of a file the mod writes into `coremod/logs` with `COOP_PROBE=1` (every 30 s and at process exit);
  `gate` = a FaultGate line written through a part's own sink (the part chooses its prefix); `msg` = text that appears
  only inside a `{msg}` or `{step}` of another line; `ignore` = a string of a scanned file that is no log text;
  `serilog` (B3 fixes round 1) = a Serilog message template made only of properties (no line is matched against it).
- Template: the line after its channel prefix. `{name}` is a placeholder, `[ ... ]` an optional part, `\t` a TAB.
  A placeholder of a Serilog template keeps the code's render specifier: `{Product:l}` is the value rendered without
  quotes (the rendered line shows the bare value); its class is that of the name before `:`.
  Placeholder classes: `{Part}`, `{Part2}` = one of the 30 Alpha2 part names (SwitchTable); `{n}`, `{k}`, `{ms}`,
  `{slot}`, `{exp}`, `{hits}`, `{NN}` = digits; `{VAR}`, `{TC_X}`, `{NAME}` = an environment variable name; `{counts}` =
  `<key>=+<n>` pairs separated by one space; any other placeholder = one or more characters. Angle brackets such as
  `<Part>@frame` inside a template are literal text.
- Coverage: `g10` = gate G10 prints it; `static` = only the static check covers it (no offline run makes the line).
- `{record}` of the HookHub lines is `<kind> <target> <owner>::<method>` (`msg.record`), for a native hook
  `native <event> <method>` (`msg.record-native`).

## The lines in start-up order

One `[TwinCells.Modules]` run (ModuleHost.Install, right after StartupGate passed): the start line, the switch notes, then
either the all-off line alone or one terminal line per module in parts.json order (switched off, not built, failed in the
pre-pass, installed, deferred, or failed with its rollback) and the summary. HookHub lines (adoption, transpiler
decisions and re-runs, takeovers, failed rollback steps) appear where they happen. Later: the game-init delivery line
and the game-init installs, the frame fault and frame off lines of the module gates, the 5-second `hits` lines, and with
`COOP_PROBE=1` the two files. In B3 no part is ported: a normal start prints `start`, 30 `not built` lines and
`summary: installed=0 deferred=0 off=0 failed=0 notBuilt=30 ...`, and at game init `game init: deferred=0`. From B4b
part 18 is built: its terminal line is `CoopSteamInviteFix 0.1.1-steam-invites-test installed in <ms> ms: harmony=21
transpilers=6 selfAsserted=6 hooks=0 adopted=21`, after the 21 `hookhub.adopted` lines of its worker-made parent patches
(D-M1-06, D-M1-24), and the summary says `notBuilt=29`. From B5a parts 1, 2 and 14 are built too (`notBuilt=26`); from
B5b parts 3 (CoopDiag: `harmony=43` on 23 targets in G10's install-once scenario) and 5 (CoopDownedAnchorFix:
`harmony=2`) too, and the summary says `notBuilt=24`. CoopDiag's STALL and STALL-ended lines end with `LastStep.Tail()`
(`msg.laststep-*`). From B6a parts 4 (CoopDialogPresenceFix: `harmony=1`), 6 (CoopFlintFix: `harmony=1`), 8
(CoopInventoryFix: `harmony=3 transpilers=3`, with three `hookhub.transpiler-ok` decisions `sites=1/1 ok`) and 9 (CoopLoadFix:
`harmony=1`) too, and the summary says `notBuilt=20`; their own Serilog lines keep their Alpha2 prefixes and texts. From B6b
parts 11 (CoopMobRegistrationFix: `harmony=1 transpilers=1`, one `hookhub.transpiler-ok` decision `sites=1/1 ok`), 12
(CoopNetworkFixes: `harmony=1`), 13 (CoopPerfFix: `harmony=2`, one prefix on two targets) and 15 (CoopRuneDropFix: `harmony=1
transpilers=1`, one `sites=1/1 ok` decision) too, and the summary says `notBuilt=16`. From B7a parts 21 (CoopBossOutroFix:
three Harmony patches and the native Hook_Behemoth.tryToPreventDeath subscription), 22 (CoopBossTargetFix: `harmony=4`, one
prefix on two targets), 23 (CoopBranchVisibilityFix: `harmony=6 transpilers=2`, one transpiler on two targets, each install
deciding its own slot with `sites=1/1 ok`; a report whose target is no row's prints `hookhub.unknown-target`) and 24
(CoopComboFix: eight Harmony patches and up to three native subscriptions) too, and the summary says `notBuilt=12`; offline
(G10) parts 21 and 24 fail closed at their first native subscription (`failed: ...; rollback complete (3/3 steps)` and
`(8/8 steps)`), as part 14 does. From B7b parts 26 (CoopNameplateFix: `harmony=2`; its ready line prints `GameProxy symbolic
core`, D-M1-12), 27 (CoopPadFix: three native subscriptions, no Harmony; its ready line prints `proxy=core`, D-M1-12) and 29
(CoopReviveCostFix: `harmony=4` on three targets) too, and the summary says `notBuilt=9`; offline (G10) part 27 fails closed at
its first native subscription (`failed: ...; rollback complete (0/0 steps)`), as part 14 does. Their own Serilog lines keep their
Alpha2 prefixes and texts. From B8a parts 7 (CoopFrameFix: callback finalization, hot paths and position gate, `harmony=6`; its
player colours subscribe Hook_Boot.render natively and, offline (G10), fail closed at that subscription while the module
installs) and 10 (CoopLobby: one module, five sub-parts with their own gates; offline `harmony=9`, CAP 6 and REFRESH 3, UI
rolls itself back at its render subscription and COLOR refuses without COOP_SYNC_DISABLE_COLORS=1) too, and the summary says
`notBuilt=7`. Part 10's gates write their `<part> fault...` lines through the reviewed Sink LobbyCore.GateSink, one `{Text}`
property under the `[CoopLobby] ` prefix (Alpha2 logged `{Part} fault{Off}: {Error}`; the words are the same); VERSION is
not compiled (D-M1-13). From B8b parts 28 (CoopPartyHud: `harmony=5`; its ready line prints `symbolic=core` and its
partner-colour line prints the source `TwinCells`, where Alpha2 printed `CoopPack`: `Partner name colour from TwinCells LobbyColorState
({Count} colours)`) and 30 (CoopTransitionGate: two Harmony patches and two native setDoor subscriptions; offline (G10) it
fails closed at its first native subscription, `failed: ...; rollback complete (2/2 steps)`, as part 14 does; its ready line
prints `symbolic=core`) too, and the summary says `notBuilt=5`. Their own Serilog lines keep their Alpha2 prefixes and
texts. From B9a parts 16 (CoopShrineDeathFix, the game-init row: `{Part} {ver} deferred to game init` at Install, then at game init
`installed at game init` or `failed at game init`) and 17 (CoopShrineFix) too, and the summary says `notBuilt=3` (with `deferred=1`).
Both need CoopSyncFixes (part 19, B10): until it is built part 17 fails at its first check, `CoopShrineFix 0.1.0-candidate failed: CoopShrineFix
requires reviewed CoopSyncFixes FFF00CA3; rollback complete (0/0 steps)`, and part 16 at game init at its first companion check,
`CoopShrineDeathFix failed at game init: Exact companion required: ShrineReplicaPatch; rollback complete (0/0 steps)` (with a part 17
present: `Exact companion required: CoopSyncFixes`), SRC's texts. No new line text.
From B9b part 25 (CoopDeathSoundFix: three Harmony patches and two native playDamageSounds subscriptions; offline (G10) it fails closed at
its first native subscription, `failed: ...; rollback complete (3/3 steps)`, as part 14 does) too, and the summary says `notBuilt=2`.
Its ready line keeps SRC's text with `proxy=core` (D-M1-12) and `snapshotFence=`/`shrineReceipts=` from ModuleHost's presence of parts
19 and 16 (migration design 2.2 row 25). No new line text.
From B10a part 19 (CoopSyncFixes: its Harmony patches, its three reported transpilers (build/transpilers.tsv slots 9, 10 and 11: 2, 1 and 1
sites) and its native subscriptions, all through HookHub; offline (G10) it fails at its first native subscription, after the 44 Harmony
entries of its sub-features 1-13, `CoopSyncFixes 1.3.0-integration-test failed: Object reference not set to an instance of an object.;
rollback complete (44/44 steps)`) too, and the summary says `notBuilt=1`. With CSF built, part 17 passes its CoopSyncFixes check and
fails offline at its native subscription (`rollback complete (4/4 steps)`), so part 16 fails at game init at its part-17 companion
check. CSF's own Serilog lines keep their Alpha2 prefixes and texts. No new line text.
From B10b parts 7, 10, 16, 17, 25, 28 and 30 read CoopSyncFixes typed (`Present(SyncFixes) ? typeof(CoopSyncFixes) : null` where
Alpha2 used PackParts.FindType, `typeof(CoopSyncFixes)` where it scanned the loaded assemblies) and ModuleHost's two transitional
lookups are deleted (D-M1-17). No line text changes: the offline module lines of G10 install-once are the B10a ones.
From B11-pre part 20 (CoopOpt) is built too (pre-ported on m1/b09 before CoopSyncFixes, integrated after B10 by B11a): its module line is
`installed in <ms> ms: harmony=4 ...` (OptClient's prefix and finalizer, OptMinimap's two prefixes); OptHost binds at Install and makes
its patches at DCCM's end-init as late installs (`hookhub.late` lines, its transpiler's `sites=2/2 ok` decision), and the summary says
`notBuilt=0` (M1 exit). Its own Serilog lines keep the Alpha2 prefix `[CoopOpt]` and texts; its seven gates write their `<name> fault...`
lines through the reviewed Sink OptCore.GateSink. From B11a OptHost reads CoopSyncFixes typed (R11-R13): T1 binds while CoopSyncFixes is
Present, and its `not installed: CoopSyncFixes is not loaded` text stays SRC's for the absent case. No new line text.

## ModuleHost and SwitchTable (`[TwinCells.Modules] `)

| id | coverage | template | when |
|---|---|---|---|
| `modules.start` | g10 | `start: modules={n} dll={dll} build={build}` | first line of Install; dll = SHA-256 of TwinCells.dll (unknown when unreadable), build = Product.Build |
| `modules.all-off` | g10 | `all modules switched off by {VAR}[ (alias of TC_MODULES_DISABLE)]` | TC_MODULES_DISABLE or COOP_PACK_DISABLE = 1; no module line and no summary follow (B2 text), and no counter line, QA file or game-init line later (B3 fixes round 2: Frame and the exit write do nothing) |
| `modules.off` | g10 | `{Part} switched off by {VAR}[ (alias of {TC_X})]` | the module's canonical switch or an alias = 1 (B2 text); terminal line |
| `modules.not-built` | g10 | `{Part} not built` | ModuleRow.Create is null (the part is not ported yet); terminal line; notBuilt=30 in B3, 29 from B4b (row 18 built), 26 from B5a (rows 1, 2, 14), 24 from B5b (rows 3, 5), 20 from B6a (rows 4, 6, 8, 9), 16 from B6b (rows 11, 12, 13, 15), 12 from B7a (rows 21, 22, 23, 24), 9 from B7b (rows 26, 27, 29), 7 from B8a (rows 7, 10), 5 from B8b (rows 28, 30), 3 from B9a (rows 16, 17), 2 from B9b (row 25), 1 from B10a (row 19), 0 from B11a (row 20, pre-ported on m1/b09 by B11-pre and integrated after B10; M1 exit) |
| `modules.failed-proxy` | g10 | `{Part} {ver} failed: GameProxy members missing ({n})` | pre-pass: module-owned GameProxy members missing (infra 3.5); terminal line |
| `modules.failed-build-data` | g10 | `{Part} {ver} failed: build data missing ({names})` | pre-pass: a built module and the build data resources are missing; terminal line |
| `modules.installed` | g10 | `{Part} {ver} installed in {ms} ms: harmony={n} transpilers={n}[ selfAsserted={n}][ breadcrumbs={n}] hooks={n} adopted={n}` | terminal line (HookHubCommit.Counts); B4b: `selfAsserted={n}` only when not 0, i.e. part 18 (its worker-made transpilers, D-M1-24; adopted parent patches: `harmony=21 transpilers=6 selfAsserted=6 hooks=0 adopted=21`); B5a: `breadcrumbs={n}` only when not 0, i.e. parts 1 (1) and 2 (2): HookHub's own breadcrumb patches (migration design 1.4 rule 4), not counted in `harmony={n}` |
| `modules.deferred` | g10 | `{Part} {ver} deferred to game init` | the game-init row after its Initialize; terminal line |
| `modules.failed` | g10 | `{Part} {ver} failed: {msg}; rollback complete ({k}/{n} steps)[; AfterRollback failed: {msg2}]` | terminal line; msg = the innermost exception message or a msg row |
| `modules.failed-incomplete` | g10 | `{Part} {ver} failed: {msg}; rollback incomplete ({k}/{n} steps; first failed: {step})[; AfterRollback failed: {msg2}]` | terminal line; the summary then ends with "; rollback incomplete; restart recommended" |
| `modules.failed-host` | g10 | `{Part} {ver} failed: host error: {msg}` | HookHub.Begin threw for this module; terminal line |
| `modules.summary` | g10 | `summary: installed={n} deferred={n} off={n} failed={n} notBuilt={n} totalMs={n} harmony={n} transpilers={n} hooks={n} adopted={n} rerunMismatch={n}[; rollback incomplete; restart recommended]` | last line of Install (not after all-off) |
| `modules.install-again` | g10 | `install called again: ignored (modules install once per process)` | a second ModuleHost.Install |
| `modules.host-error` | g10 | `host error: {type}: {msg}` | an exception outside every module's own try (the run stops; legacy start-up goes on) |
| `modules.gameinit` | g10 | `game init: deferred={n}` | DCCM delivered IOnGameInit to GameInitReceiver (once; spike S-IF6); its priority -1 runs it before every priority-0 receiver such as LocalSaveIsolation (Q14, B3 fixes round 1: DCCM runs the lowest priority first and a throwing receiver ends the broadcast) |
| `modules.gameinit-again` | g10 | `game init again: ignored` | a second delivery |
| `modules.gameinit-installed` | g10 | `{Part} installed at game init in {ms} ms: harmony={n} transpilers={n}[ selfAsserted={n}][ breadcrumbs={n}] hooks={n} adopted={n}` | a deferred module after its OnGameInit (HookHubCommit.Counts; `selfAsserted={n}` only when not 0, B4b; `breadcrumbs={n}` only when not 0, B5a) |
| `modules.gameinit-failed` | g10 | `{Part} failed at game init: {msg}; rollback complete ({k}/{n} steps)[; AfterRollback failed: {msg2}]` | a deferred module whose OnGameInit failed |
| `modules.gameinit-failed-incomplete` | static | `{Part} failed at game init: {msg}; rollback incomplete ({k}/{n} steps; first failed: {step})[; AfterRollback failed: {msg2}]` | as above, a rollback step threw |
| `modules.gameinit-failed-host` | g10 | `{Part} failed at game init: host error: {msg}; rollback complete ({k}/{n} steps)[; AfterRollback failed: {msg2}]` | HookHub.Begin threw at game init; B3 fixes round 2: the module's Initialize installs are rolled back as on every other failure (an incomplete rollback is `modules.gameinit-failed-incomplete` with msg = "host error: ...") |
| `modules.frame-fault` | g10 | `{Part} frame fault: {msg}` | the module forwarding gate's first fault (FaultGate.Fail(what, error), B2 text) |
| `modules.frame-off` | g10 | `{Part} frame switched off for this session after {n} faults` | the module gate tripped (Standard 8/64); its frame forwarding stops |
| `modules.part-note` | g10 | `{Part}: {text}` | ModuleContext.Log of a module |
| `modules.qa-stall` | g10 | `QA stall at {step}: sleeping {ms} ms (TC_QA_STALL)` | the one-shot QA stall fired (COOP_PROBE=1) |
| `modules.qa-stall-ended` | g10 | `QA stall at {step} ended` | after the stall's sleep |
| `modules.note-value` | g10 | `{VAR}={v} ignored: only the value 1 switches a module off` | a module switch with another value |
| `modules.note-value-all` | g10 | `{VAR}={v} ignored: only the value 1 switches all modules off` | TC_MODULES_DISABLE / COOP_PACK_DISABLE with another value |
| `modules.note-value-counters` | g10 | `TC_PATCH_COUNTERS_DISABLE={v} ignored: only the value 1 switches the patch counters off` | TC_PATCH_COUNTERS_DISABLE with another value |
| `modules.note-value-shared-loot` | static | `TC_SHARED_LOOT_DISABLE={v} ignored: only the value 1 switches Shared Loot off` | M2 BETA1 B4: the Shared Loot kill switch with another value (the mode stays offered); `tests/offline/platform/SwitchTableTests.cs` covers it |
| `modules.note-qa-no-probe` | g10 | `{VAR}={v} ignored: COOP_PROBE is not 1 (QA switches act only in QA runs)` | a QA switch outside a QA run |
| `modules.note-qa-precedence` | g10 | `COOP_QA_PACK_FAIL_AFTER={v} ignored: TC_QA_MODULE_FAIL_AFTER={v2} takes precedence` | both fail-after names set, different values |
| `modules.note-qa-no-part` | g10 | `{VAR}={v} ignored: no module part has this name` | fail-after names no Alpha2 part |
| `modules.note-qa-guide-unlisted` | static | `{VAR}={v} ignored: CoopGuide is not listed for this run` | QA diagnostic for a test run that explicitly omits the guide |
| `modules.note-qa-armed-fail-after` | g10 | `QA armed: {VAR}={Part}[ (alias of TC_QA_MODULE_FAIL_AFTER)]` | TC_QA_MODULE_FAIL_AFTER or its alias armed |
| `modules.note-qa-fault-bad` | g10 | `TC_QA_FAULT={v} ignored: expected <Part>@frame, <Part>@gameinit or <Part>@gate:<gate> with a module part name` | malformed TC_QA_FAULT (the angle brackets are literal text) |
| `modules.note-qa-fault-frame` | g10 | `TC_QA_FAULT={v} ignored: {Part} has no frame forwarding` | M1 B3b (gap G2-B3-2): @frame for a module without frame forwarding |
| `modules.note-qa-fault-gameinit` | g10 | `TC_QA_FAULT={v} ignored: {Part} has no game-init event` | M1 B3b (gap G2-B3-2): @gameinit for a module without the game-init event |
| `modules.note-qa-armed-fault` | g10 | `QA armed: TC_QA_FAULT={v}` | TC_QA_FAULT armed; a gate fault (`@gate:<gate>`) reaches only a gate of that owner the part builds inside a module call (Create, Initialize, OnFrameUpdate, OnGameInit, AfterRollback), see the next two rows |
| `modules.note-qa-fault-unattributed` | g10 | `TC_QA_FAULT={Part}@gate:{gate}: gate {gate2} was built outside every module call and is not armed` | B3 fixes round 1: once per arming, when a gate with the armed owner is constructed outside every module call (a static holder first touched in a patch callback or on another thread); the fault cannot fire on it. A gate built before Install is never noted (nothing is armed yet; B3 fixes round 2) |
| `modules.note-qa-fault-other-module` | g10 | `TC_QA_FAULT={Part}@gate:{gate}: gate {gate2} was built during {Part2}'s call and is not armed` | B3 fixes round 2: once per arming, when a gate with the armed owner is constructed during another module's call (a cross-part static holder another part touches first, or that part's own gate of the same name); the fault cannot fire on it |
| `modules.note-qa-stall-bad` | g10 | `TC_QA_STALL={v} ignored: expected <step>:<ms> with a breadcrumb step of LastStep and 1..{max} ms` | malformed TC_QA_STALL (max = LastStep.MaxStallMilliseconds, 300000) |
| `modules.note-qa-armed-stall` | g10 | `QA armed: TC_QA_STALL={step}:{ms} (sleeps once, at the first mark of that step)` | TC_QA_STALL armed |
| `modules.note-retired` | g10 | `{VAR}={v} ignored (retired)` | COOP_PACK_SHARED_PROXY_DISABLE, COOP_QA_OPT_T3_SYMBOLIC, TC_QA_SHARED_LOOT (M2 BETA1 B4) |
| `modules.note-version` | g10 | `COOP_LOBBY_VERSION_DISABLE=1 accepted: VERSION removed (D-M1-13)` | the removed VERSION sub-feature |

## HookHub (`[TwinCells.HookHub] `)

| id | coverage | template | when |
|---|---|---|---|
| `hookhub.adopted` | g10 | `{Part} adopted {record} (installed outside HookHub during its transaction)` | adoption safety net (1.4 item 8) |
| `hookhub.late` | g10 | `{Part} late {record}` | an install after the module's Commit (Opt at end-init); a late transpiler's MISMATCH or missing report only makes Patch throw: nothing rolls a late install back, the part's own catch unpatches it (HookHub.Unpatch by owner; Opt in B11) |
| `hookhub.transpiler-ok` | g10 | `{Part} transpiler {slot} on {target}: sites={n}/{exp} ok` | the first report inside its owner's install decides (D-M1-22): ok |
| `hookhub.transpiler-mismatch` | g10 | `{Part} transpiler {slot} on {target}: sites={n}/{exp} MISMATCH` | the deciding report differs: the owner fails closed and is rolled back after its Patch returns |
| `hookhub.transpiler-none` | g10 | `{Part} transpiler {slot} on {target}: sites=none/{exp} MISMATCH` | the owner's install ended without a report |
| `hookhub.transpiler-rerun` | g10 | `{Part} transpiler {slot} on {target}: rerun sites={n}/{exp}` | a later report with another count (logged only; summary field rerunMismatch) |
| `hookhub.transpiler-early-ok` | g10 | `{Part} transpiler {slot} on {target}: early sites={n}/{exp} ok (outside its owner's install; not a decision)` | a report before the decision, outside the owner's install |
| `hookhub.transpiler-early-mismatch` | static | `{Part} transpiler {slot} on {target}: early sites={n}/{exp} MISMATCH (outside its owner's install; not a decision)` | as above, another count |
| `hookhub.takeover-unpatch` | g10 | `{Part} removed {Part2}'s {record} ({what}; takeover)` | a module's Unpatch removed another module's patch (what = Unpatch or UnpatchSelf) |
| `hookhub.takeover` | g10 | `{Part} removed {Part2}'s {record} (takeover)` | a module's Remove removed another module's native handler (1.4 item 7) |
| `hookhub.rollback-step-failed` | g10 | `{Part} rollback step failed: {record}: {msg}` | one step of a rollback threw |
| `hookhub.unknown-slot` | g10 | `transpiler report for unknown slot {slot}: sites={n} (ignored)` | a report with a slot no transpilers.tsv row has |
| `hookhub.unknown-target` | g10 | `transpiler report for unknown slot {slot} on {target}: sites={n} (ignored)` | M1 B7a (gap G3-P-4): a report Matched(slot, n, original) of a transpiler with a row per target whose original is no target of a row of that transpiler (or a slot no row has) |
| `hookhub.no-slot` | g10 | `transpiler report without a slot: sites={n} (ignored; the build inserts the slot)` | the source form Matched(n) reached run time |
| `hookhub.hits` | g10 | `hits {counts}` | COOP_PROBE=1 every 5 s from ModuleHost.Frame. Changed counters "<Part>/<kind>/<target>/<method>=+n", at most 20 per line |
| `hookhub.hits-summary` | g10 | `hits changed={n} total={n2}` | Players every 5 s from ModuleHost.Frame. Number of changed keys and sum of deltas. Silent when idle |
| `hookhub.mob-alias-observer` | g10 | `mob alias observer post-start notifications={count} generation={generation} canCertify={canCertify} channelFallbacks={channelFallbacks}` | With `COOP_PROBE=1`, every 5 s and at exit. Notifications count from the first observed frame. An outstanding native write or an unverified listener list makes `canCertify` false. `channelFallbacks` counts lookups sent to the full scan because of a listener list since observer startup. |

## Files in coremod/logs

Channel `file:twincells-counters.tsv`:

| id | coverage | template | when |
|---|---|---|---|
| `file.counters-header` | g10 | `# key\tslot\tsub\thits` | PatchCounters.TableLines header (B2 text) |
| `file.counters-dualsense` | g10 | `# dualsense\t{active}\t{observed}\t{detected}\t{state}` | Current, installed and detected capabilities. Bit 1 denotes triggers and bit 2 denotes motors. State records the latest installation outcome. |
| `file.counters-row` | g10 | `{key}\t{slot}\t{sub}\t{hits}` | One counter cell. Sub is -, 0 (direct), 1..n or unmatched. The last counter cell is "unconfigured". |

Channel `file:twincells-hookhub-install.tsv`:

| id | coverage | template | when |
|---|---|---|---|
| `file.install-header` | g10 | `# module\tpart\tkind\towner\ttarget\tmethod\tcounter\tstate\tflags` | HookHub.InstallLines header (gap G2-B3-1 item 4: which keys are installed) |
| `file.install-dualsense` | g10 | `# dualsense\t{active}\t{observed}\t{detected}\t{state}` | Same capability record as in the counter table from this snapshot. |
| `file.install-row` | g10 | `{NN}\t{Part}\t{kind}\t{owner}\t{target}\t{method}\t{counter}\t{state}\t{flags}` | one journal record; state installed, undone, takenOver, rolledBack, rollbackFailed; flags -, late, adopted, breadcrumb (B5a: HookHub's own breadcrumb patch, owner TwinCells.HookHub.Breadcrumbs), comma-joined |

## FaultGate lines through a part's sink

| id | coverage | template | when |
|---|---|---|---|
| `gate.fault` | g10 | `{Owner} fault: {msg}` | Fail(error): the gate's first fault (LobbyCore / Opt copies) |
| `gate.fault-off` | g10 | `{Owner} fault; part switched off for this session: {msg}` | Fail(error): every fault once tripped |
| `gate.what-fault` | g10 | `{Owner} {what} fault: {msg}` | Fail(what, error): the first fault (PartGate form) |
| `gate.what-off` | g10 | `{Owner} {what} switched off for this session after {n} faults` | Fail(what, error): the trip |

## Text inside other lines

| id | coverage | template | when |
|---|---|---|---|
| `msg.transpiler-no-report` | static | `transpiler {slot} on {target} did not report its count in its install` | module failure (after "<Part>: " in the exception message) |
| `msg.breadcrumb-patch` | static | `breadcrumb patch on {target}: {msg}` | B5a: module failure (after "<Part>: " in the exception message, and the transaction's failure): HookHub's breadcrumb patch of part 1 or 2 could not be installed (migration design 1.4 rule 4) |
| `msg.transpiler-mismatch` | static | `transpiler {slot} on {target}: sites={n}/{exp} MISMATCH` | module failure |
| `msg.transpiler-mismatch-unknown` | static | `transpiler {slot} on {target}: sites={n}/? MISMATCH` | as msg.transpiler-mismatch when the slot has no row (cannot happen after Configure) |
| `msg.record` | static | `{kind} {target} {owner}::{method}` | {record} of the hookhub lines: a Harmony patch (kind prefix, postfix, transpiler, finalizer, reverse) |
| `msg.record-native` | static | `native {event} {method}` | {record} of a native hook (event = event:<type>::<name>) |
| `msg.transpiler-not-ok` | static | `transpiler {slot} on {target} is not decided ok` | module failure |
| `msg.transpiler-no-row` | static | `transpiler {transpiler} on {target} has no reported row in build/transpilers.tsv` | module failure |
| `msg.rollback-host` | static | `rollback incomplete (0/0 steps; first failed: host error: {msg})` | HookHub.Rollback itself threw |
| `msg.qa-fail-after` | static | `QA fault injection ({VAR})` | TC_QA_MODULE_FAIL_AFTER (or its alias) after Initialize |
| `msg.qa-frame` | static | `QA fault injection (TC_QA_FAULT={Part}@frame)` | the module forwarder's QA throw |
| `msg.qa-gameinit` | static | `QA fault injection (TC_QA_FAULT={Part}@gameinit)` | the game-init QA throw |
| `msg.qa-gate` | static | `QA fault injection: TC_QA_FAULT gate {gate}` | FaultGate.Ok of the armed part's gate |
| `msg.create-null` | static | `Create returned no module` | ModuleRow.Create returned null |
| `msg.shape-frame-missing` | static | `a frame module without OnFrameUpdate` | ModuleInstance shape check |
| `msg.shape-frame-extra` | static | `OnFrameUpdate given for a module without frame forwarding` | ModuleInstance shape check |
| `msg.shape-gameinit-missing` | static | `a game-init module without OnGameInit` | ModuleInstance shape check |
| `msg.shape-gameinit-extra` | static | `OnGameInit given for a module without a game-init event` | ModuleInstance shape check |
| `msg.laststep-none` | static | `last step none` | LastStep.Tail before the first mark (M1 B5b: CoopDiag's STALL and STALL-ended lines end with " " + LastStep.Tail(), CoopDiagHooks.AfterFrame and CoopDiagWatchdog) |
| `msg.laststep-open` | static | `last step {step} (open) seq={n} thread={n} age={ms} ms` | LastStep.Tail after an enter mark |
| `msg.laststep-closed` | static | `last step {step} (closed) seq={n} thread={n} age={ms} ms` | LastStep.Tail after an exit mark |
| `msg.transpiler-row-columns` | static | `7 columns (slot, part, transpiler, target, expected, reported\|selfAsserted, helpers) and an optional note expected` | TranspilerRow.TryParse error (inside a host error) |
| `msg.transpiler-row-slot` | static | `slot must be a positive integer` | TranspilerRow.TryParse error |
| `msg.transpiler-row-required` | static | `part, transpiler (Type::Method) and target are required` | TranspilerRow.TryParse error |
| `msg.transpiler-row-count` | static | `expected count '{v}' is not a positive integer (M1 counts are exact)` | TranspilerRow.TryParse error |
| `msg.transpiler-row-mode` | static | `mode must be reported or selfAsserted` | TranspilerRow.TryParse error |
| `msg.transpiler-row-self` | static | `selfAsserted is part 18's mode only (D-M1-24)` | TranspilerRow.TryParse error |
| `msg.transpiler-row-helper` | static | `helper '{v}' is not Type::Method` | TranspilerRow.TryParse error |
| `msg.transpiler-row-none` | static | `no line` | TranspilerRow.TryParse error |
| `msg.verify-proxy` | static | `GameProxy types={n} methods={n} fields={n} missing={n}[ moduleMissing={list}]` | {Proxy} of verify.ok; missing = the core members missing; M1 B3c: moduleMissing = `<Module>:<n>,...` of members owned only by modules (those modules fail in ModuleHost's pre-pass), only when there are any |
| `msg.verify-proxy-missing` | static | `GameProxy list missing` | {Proxy} without the member list resource |
| `msg.verify-hlboot` | static | `hlboot code sha384={hash} file sha256={hash2}` | {Hlboot} of verify.ok |
| `msg.verify-resource` | static | `GameProxy member list resource missing` | a {Problems} item |
| `msg.verify-members` | static | `GameProxy members missing={n} malformed={n} of {n} (first: {list})` | a {Problems} item |
| `msg.verify-error` | static | `verifier error: {type}: {msg}` | a {Problems} item |
| `msg.guard-error` | static | `(guard error: {type})` | the legacy list when the guard threw |
| `msg.verify-not-run` | static | `not run` | {Proxy} or {Hlboot} when the verifier threw before that check |
| `msg.verify-owner` | static | `GameProxy member owner '{owner}' is no module ({n} missing)` | a {Problems} item (M1 B3c): an owner column that names no ModuleId blocks, fail closed |
| `msg.verify-hlboot-none` | static | `hlboot: no hash available` | a {Problems} item (EnvironmentPins.CheckHlboot; M0 text, listed from B3c) |
| `msg.verify-hlboot-code` | static | `hlboot code sha384 {hash} (expected {hash2})` | a {Problems} item (CheckHlboot: DCCM's hash of the loaded code; hashes as 8 hex digits) |
| `msg.verify-hlboot-file` | static | `hlboot.dat sha256 {hash} (expected {hash2})` | a {Problems} item (CheckHlboot: the cached file) |
| `msg.verify-dccm-version` | static | `DCCM {version} (expected {version2})` | a {Problems} item (CheckDccm: the ModCore assembly version; unknown when absent) |
| `msg.verify-generator-missing` | static | `{file} missing` | a {Problems} item (CheckDccm: a GameProxy generator file is absent) |
| `msg.verify-generator-hash` | static | `{file} sha256 {hash} (expected {hash2})` | a {Problems} item (CheckDccm: a generator file with another SHA-256) |

## M0 start-up lines (StartupGate)

M1 B3c: the verifier's member list carries an owner column (`core` or the modules that alone reference a member). A
missing core member still blocks (`verify.failed`, M0 text); members owned only by modules are listed after
`moduleMissing=` in `{Proxy}` of `verify.ok`, and ModuleHost then prints `modules.failed-proxy` for exactly those modules.
With no module-owned member missing (B3: every member is core) the lines are the M0 texts. The problem texts of
`src/Startup/EnvironmentPins.cs` (`msg.verify-hlboot-*`, `msg.verify-dccm-version`, `msg.verify-generator-*`) are
listed from B3c on; `EnvironmentPins.FileMatches` (the three DCCM file pins of D-M1-08) prints nothing.

B3 fixes round 1: these are Serilog templates; their placeholders carry the code's render specifier (`{Product:l}`: the
value without quotes). The rendered lines are unchanged.

| id | coverage | template | when |
|---|---|---|---|
| `startup.identity` | static | `{Product:l} {Version:l} protocol={Protocol} build={Build:l}` | first TwinCells line |
| `guard.legacy` | static | `Legacy mod installed: {Folders:l}. TwinCells installed no hooks.` | legacy guard tripped |
| `guard.ok` | static | `ok: no legacy mod (mod folders={FolderCount}, assemblies={AssemblyCount}) in {Ms} ms` | legacy guard passed |
| `verify.ok` | static | `ok: {Proxy:l}; {Hlboot:l}; DCCM {Dccm:l} generators={Generators} in {Ms} ms` | environment verifier passed (G10-verify row) |
| `verify.failed` | static | `FAILED: {Problems:l}. TwinCells installed no hooks. ({Ms} ms)` | environment verifier failed |
| `guard.notice-hook-failed` | static | `Title notice hook failed: {Message:l}` | the blocked state's notice hook |
| `guard.notice-shown` | static | `Title notice shown: {Label:l}` | the blocked state's notice |
| `guard.notice-failed` | static | `Title notice failed: {Message:l}` | the blocked state's notice |

## Serilog templates made only of properties

Every `[TwinCells.Modules]` and `[TwinCells.HookHub]` line is one Serilog event of the TwinCells logger whose message
template is `{Line:l}` (SerilogModuleLogSink, and the host error of `ModuleHost.Install(ModBase)`): the line is the
property, rendered without quotes, so the harness's anchored matches see the bare text.

| id | coverage | template | when |
|---|---|---|---|
| `serilog.line` | static | `{Line:l}` | SerilogModuleLogSink.Info / Warn (Information / Warning) and Install(ModBase)'s host error (Warning) |

## Strings that are no log text

| id | coverage | template | when |
|---|---|---|---|
| `ignore.fault-policy-text` | static | `Name + " " + Consecutive.ToString(CultureInfo.InvariantCulture) + "/" + (Total == long.MaxValue ? "-" : Total.ToString(CultureInfo.InvariantCulture))` | FaultPolicy.ToString: a debugging text, never logged |
| `ignore.rollback-order-noop` | static | `"noop " + r.Describe()` | HookHubRollback.Order: the per-step result list the tests and G10 read; never logged |
| `ignore.rollback-order-undone` | static | `"undone " + r.Describe()` | HookHubRollback.Order (as above) |
| `ignore.rollback-order-failed` | static | `"failed " + r.Describe()` | HookHubRollback.Order (as above) |
| `ignore.module-name-fallback` | static | `ModuleTable.IsDefined(module) ? ModuleTable.Row(module).Name : "module " + ((int)module).ToString(CultureInfo.InvariantCulture)` | the {Part} of a value that is no module (cannot reach a line: HookHub refuses such a module first) |
| `ignore.build-data-separator` | static | `", "` | the separator of {names} in modules.failed-build-data |
| `ignore.verify-first-separator` | static | `" \| "` | the separator of {list} in msg.verify-members |


## Protocol 101 same-run restart

The product emits each transition with the prefix `[NetMod][Restart]`. On the host native generation produces the authoritative pair during launch. Its claim record identifies that pair once both sequences exist.

| ID | Product line after the prefix |
| --- | --- |
| `restart.begin` | `begin g={G} role={Role:l} runSeed={Seed}` |
| `restart.claim` | `claim g={G} level=PrisonStart seedSeq={SeedSeq} graphSeq={GraphSeq}` |
| `restart.launch` | `launch g={G} role={Role:l}` |
| `restart.applied` | `applied g={G} level=PrisonStart seedSeq={SeedSeq} graphSeq={GraphSeq} postRand={PostRand:R}` |
| `restart.commit` | `commit g={G} role={Role:l}` |
| `restart.fail` | `fail g={G} phase={Phase:l} reason={Reason:l}` |
| `restart.reject` | `reject g={G} reason={Reason:l}` |

## Receive diagnostics

`diag.heartbeat` appends five process-lifetime counters to the existing CoopDiag heartbeat. `rxwait` counts incomplete receive admissions and `rxwaitms` sums their elapsed milliseconds. `rxcoal` counts superseded poses, including duplicate and reordered sequences. `rxposedrop` counts rejected poses and older pose slots evicted under pressure. `rxkeepdrop` counts must-keep exhaustion events.

`receive.wait` reports the duration and backlog for a suspended admission. `receive.exhausted` identifies the incoming kind, queued item count, bytes, incoming wire bytes and peer slot. `receive.overrun` records each individual dispatch longer than the frame budget. `receive.notice` records a remote liveness notice while the game thread is stopped.

For a decoded `ANIM` rejection the exhaustion line also records `reason`, `actor`, `pendingNameBytes` and `incomingNameChars`. Each of the four actor slots accepts names of 1–256 UTF-16 code units and queues up to 1,024 edges and 65,536 bytes of UTF-16 name data. A name or actor violation disconnects the sending peer once. Reaching the item or byte bound does not (crash fix 2): it means the ghost's consumer is parked, for example through a cinematic without a presenter, so the slot's queued edges fold into the newest edge and each later edge replaces it until the consumer takes one. Below the bounds every admitted edge retains its FIFO position until consumption or world retirement. The grammar still accepts `reason=item-limit` and `reason=byte-limit`, which builds before crash fix 2 print.

## DualSense feedback

- At exit, `msg.dualsense.worker-stopped` confirms the SDL worker returned. `msg.dualsense.worker-close-timeout` and `msg.dualsense.audio-close-timeout` identify the SDL or USB render worker whose cleanup exceeded the exit budget.

- `msg.dualsense.device` identifies the game's open gamepad and its hardware path. `msg.dualsense.instance` gives the SDL module path, version and base address.
- `msg.dualsense.io-ok` and `msg.dualsense.io-error` report each distinct return code once per connection and operation. USB writes report bytes and gamepad motor calls report the SDL boolean.
- `msg.dualsense.cue` records the source, outcome, reason, cumulative count and latest monotonic timestamp in milliseconds. Each combination is printed on first occurrence, at most once per 30 seconds after that, and at exit if its total changed. The stock original still runs when its motor mirror is dropped. A selected Sony with `steamPlayStation=True` uses stock feedback.
- `msg.dualsense.history` records every drop and the most recent 64 outcomes in completion order. Each entry gives the sequence number, monotonic posting time, device ID, source, outcome, reason and requested motor duration in milliseconds (zero for a diagnostic). Accepted worker writes also give the driver call time (`driverAtMs`) and the duration sent (`issuedMs`). The first drop flushes immediately. Further drop batches are limited to one per two seconds. Exit flushes the remaining events. `overflow` counts events displaced from the ring since the previous batch. Displaced misses appear first. Consecutive misses with identical fields and timestamp can share an entry from `seq` to `throughSeq` inclusive.
- `msg.dualsense.exit-timeout` reports an unconfirmed reset when the shared 600 ms quit deadline expires.
- `msg.dualsense.world` reports changes to the native hero, attached level, loaded map, pause, transition, menus, controller ownership, life and window. The co-op hero cache and main-level slot are diagnostic fields. Positive local combat events on the gamepad-only route each issue a worker motor command, including multiple contacts within one frame.
- `ignore.dualsense-op-native-combat` identifies a combat contact that restarts an active native haptic for its remaining duration. Independent stock and nested hurt record the selected controller's return as `played reason=native-accepted` or `dropped reason=native-refused`. A wrapper that returns without a matching controller call records `dropped reason=native-unconfirmed`.
- `msg.dualsense.stock-route` records the available motor interface. `msg.dualsense.selection` and `msg.dualsense.focus` track selection and window focus.
- The operation names are `ignore.dualsense-op-shared`, `ignore.dualsense-op-hid-open`, `ignore.dualsense-op-trigger`, `ignore.dualsense-op-stock`, `ignore.dualsense-op-custom`, `ignore.dualsense-op-stop` and `ignore.dualsense-op-arbitration`.
- `msg.dualsense.pin` records feedback inactive after the local SDL check.
- `msg.dualsense.worker-error` records worker-level failure.
- `msg.dualsense.cleanup-error` records worker cleanup exception.
- `ignore.dualsense-thread` records worker thread name.
- The cue reason includes the SDL result as `ignore.dualsense-rc-ok` or `ignore.dualsense-rc-error`.

USB movement diagnostics report the first failed operation for each open attempt. During playback a route change records its cause before fallback. The selected pad result includes the operation name. The grammar lists the following message fragments.

`ignore.dualsense-motion-movement`, `ignore.dualsense-motion-pre`, `ignore.dualsense-motion-post`, `ignore.dualsense-motion-new`, `ignore.dualsense-motion-path`, `ignore.dualsense-motion-set`, `ignore.dualsense-motion-interface`, `ignore.dualsense-motion-detail`, `ignore.dualsense-motion-container`, `ignore.dualsense-motion-state`, `ignore.dualsense-motion-removed`, `ignore.dualsense-motion-default`, `ignore.dualsense-motion-properties`, `ignore.dualsense-motion-activation`.

The `ignore.dualsense-motion-format` field identifies a change to the shared mix. The `msg.dualsense.coverage` line counts approved plays with a captured clip, procedural fallback, and silent uncaptured grenades for one level.
The `ignore.dualsense-motion-default-check` field identifies the render role for a failed default-endpoint lookup.

## Downed anchor runtime diagnostics

`parts/05-DownedAnchor/DownedAnchorPatch.cs` writes a decision for a checked local death. The legacy resolver runs first, so its `[NetMod][ReviveAnchor]` lines describe the provisional anchor. These native play diagnostics describe the result of the postfix.

| Format | Meaning |
|---|---|
| `[CoopDownedAnchorFix] Downed anchor kept: {Decision}` | `Keep`. With the check enabled, the supported death position passed the hazard check. With the check disabled, the observed legacy anchor was Supported or Unknown and was kept. |
| `[CoopDownedAnchorFix] Replaced unsupported downed anchor: {Decision}` | `History`, `StraightDown` or `NearestGround` recovered an Unsupported death position. |
| `[CoopDownedAnchorFix] Selected safe downed anchor: {Decision}` | The same recovery actions from a Supported or Unknown death position. |
| `[CoopDownedAnchorFix] Unsupported downed anchor left unchanged: {Decision}` | `Keep` with the check disabled and an Unsupported legacy anchor. |
| `[CoopDownedAnchorFix] No safe downed ground found: {Decision}` | `NoSafeGround`. All checked candidates failed or the bounded search was exhausted. The legacy anchor was kept. |
| `[CoopDownedAnchorFix] Preserved original anchor; level grid unavailable: {Decision}` | `NoSafeGround`, `failure=GridUnavailable`. The legacy anchor was kept. |
| `[CoopDownedAnchorFix] Preserved original anchor; check failed: {Error} {Decision}` | `NoSafeGround`, `failure=<base exception type>`. `{Error}` is the base exception message. The legacy anchor was kept. |

`{Decision}` includes `original` (legacy anchor), `support` (Supported, Unsupported or Unknown), `death` (lethal feet), `environmental` (recent environmental damage flag captured before the legacy resolver), `samples` (history samples supplied to the check), `action`, `final` (published anchor) and `disabled` (observe-only switch). Coordinate pairs are X,Y in pixels. `support` classifies the death position in active mode and the legacy anchor in observe-only mode. It is Unknown if classification was unavailable. The environmental flag describes the last damage event. Active hazard checks also use earlier environmental contacts that are still recent.

`History` means a connected history sample, `StraightDown` means the first floor directly below, and `NearestGround` means the first qualifying cell in the bounded connected search. The two failure forms with a `failure` field append it after `disabled`. Exhausted search and missing grid each warn once per process. Exceptions warn once per base exception type. `LastDecision` still updates for each attempt that reaches a decision or failure.

## First-room guide

Part 31 installs as `CoopGuide 1.0.0` and emits `[TwinCells.Modules] CoopGuide: …` using `modules.part-note`. Trace the opening through `intro armed`, `intro complete`,
`registration savedEntities=False` and `spawn room=… cell=… anchor=…`. A skipped
spawn includes its reason.

`start` identifies greet or Talk, language and loot mode. `line shown` and
`line revealed` carry the bubble ID, including `5a` or `5b`. The sequence logs
`complete` or `cancel reason=… revealed=…`. Disposal logs `teardown reason=…`.
The spawn, visuals, speech deck and line-show records include elapsed
milliseconds for the audit.

`guide stage={name} {ok|fail} {detail}` records the first success and first
failure of each stage per process. The stages identify construction, registration,
positioning, base graphics, atlas, sprite, animation, init, speech, teardown and
the asynchronous seen write. A successful seen write records its scope.

A persistence operation that fails logs `persistence failed op={op} scope={scope} error={ExceptionType}`
through `modules.part-note`. `op` identifies `read`, `write` or `clear`. `scope` identifies `Pair`
or `ManualSlot`. A reset of all local pair markers reports the first pair failure once. The failure line records the exception type. `spawn skipped reason=scope-unavailable`
records an unavailable persistence scope.
