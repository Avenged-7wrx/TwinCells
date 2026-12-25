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
  `diag` = lines starting with `[CoopDiag] `, `gate` = a FaultGate line through a part's own sink,
  `msg` = a complete performance or load message or text that appears
  only inside a `{msg}` or `{step}` of another line; `ignore` = a string of a scanned file that is no log text;
  `serilog` (B3 fixes round 1) = a Serilog message template made only of properties (no line is matched against it).
- Template: the line after its channel prefix. `{name}` is a placeholder, `[ ... ]` an optional part, `\t` a TAB.
  A placeholder of a Serilog template keeps the code's render specifier: `{Product:l}` is the value rendered without
  quotes (the rendered line shows the bare value); its class is that of the name before `:`.
  Placeholder classes: `{Part}`, `{Part2}` = one of the 30 Alpha2 part names (SwitchTable); `{n}`, `{k}`, `{ms}`,
  `{slot}`, `{exp}`, `{hits}`, `{NN}` = digits; `{VAR}`, `{TC_X}`, `{NAME}` = an environment variable name; `{counts}` =
  `<key>=+<n>` pairs separated by one space; any other placeholder = one or more characters. Angle brackets such as
  `<Part>@frame` inside a template are literal text.
- Coverage is `g10` for lines printed by gate G10, `offline` for lines exercised by offline tests
  and `static` for lines checked against source only.
- `{record}` of the HookHub lines is `<kind> <target> <owner>::<method>` (`msg.record`), for a native hook
  `native <event> <method>` (`msg.record-native`).

## The lines in start-up order

One `[TwinCells.Modules]` run (ModuleHost.Install, right after StartupGate passed): the start line, the switch notes, the
experiments line if an experiment is set, then either the all-off line alone or one terminal line per module in parts.json order (switched off, not built, failed in the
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
(CoopComboFix: five Harmony patches and one native subscription since NET13 B56) too, and the summary says `notBuilt=12`; offline
(G10) parts 21 and 24 fail closed at their first native subscription (`failed: ...; rollback complete (3/3 steps)` and
`(5/5 steps)`), as part 14 does. From B7b parts 26 (CoopNameplateFix: `harmony=2`; its ready line prints `GameProxy symbolic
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
| `modules.note-retired` | g10 | `{VAR}={v} ignored (retired)` | COOP_PACK_SHARED_PROXY_DISABLE, COOP_QA_OPT_T3_SYMBOLIC, TC_QA_SHARED_LOOT (M2 BETA1 B4), COOP_COMBO_PARTB_DISABLE (NET13 B56) |
| `modules.note-version` | g10 | `COOP_LOBBY_VERSION_DISABLE=1 accepted: VERSION removed (D-M1-13)` | the removed VERSION sub-feature |
| `modules.experiments` | offline | `experiments: {list}` | NET13 AUD4: one line after the notes, on both roles, only when an inner setting of row `-` in [switches.md](switches.md#all-names) or one of the two partner settings is set. `{list}` holds `msg.experiment` entries separated by one space |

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
| `msg.experiment` | offline | `{NAME}={value}[ ({v} ignored)]` | `{value}` is the value in effect. The mark names a set value that is not recognised (`TC_PLAYOUT_VARIANT=A (b ignored)`) or has no effect (`TC_MOB_HOST_CLOCK` with prediction off) |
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
| `startup.identity` | static | `{Product:l} {Version:l} protocol={Protocol} build={Build:l}` | first TwinCells line. `Version` is the stamp of the DLL, with the commit outside a `-NoCommitStamp` build. `modules.start` tells such builds apart by the hash of the DLL |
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

`receive.wait` reports the duration and backlog for a suspended admission. `receive.exhausted` identifies the incoming kind, queued item count, bytes, incoming wire bytes and peer slot. `receive.overrun` records each individual dispatch longer than 1 ms, even with the adaptive budget. `receive.notice` records a remote liveness notice while the game thread is stopped.

For a decoded `ANIM` rejection the exhaustion line also records `reason`, `actor`, `pendingNameBytes` and `incomingNameChars`. Each of the four actor slots accepts names of 1–256 UTF-16 code units and queues up to 1,024 edges and 65,536 bytes of UTF-16 name data. A name or actor violation disconnects the sending peer once. At the item or byte limit the link stays open. The queue retains the latest edge and at most one predecessor needed for presentation. The grammar still accepts `reason=item-limit` and `reason=byte-limit` from builds before crash fix 2.

Ordinary and cinematic presentation fold all body edges due at the partner's position cursor. With at least 5 ms of estimated jitter, an edge stays queued until the cursor reaches its reader arrival time minus the history clock floor, or its age exceeds 150 ms. [Playout variant C](switches.md#partner-playout) delays the cursor on clean links too, so its edges wait at any jitter. Held names still count toward the byte limit. Head animations do not wait for the cursor.

After a gap longer than 250 ms, only the newest loop can play. Otherwise the latest eligible edge wins, except that a one-shot immediately before a loop gets one frame if it is younger than 150 ms. A missing shell keeps the loop and the head animation pending. A position cut clears held edges. Collision recovery at the latest endpoint releases them. World, slot and level changes retire old body loops. On a same-level teleport announced by POS alone, unplayed edges since the last old pose can belong to the new segment and survive. If none arrived, the newest unplayed loop survives until acknowledged. Older one-shots expire. A post-attack loop shown while a press waits gets one more chance when the weapon takes the press.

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

## Performance counters

`msg.perf` covers `[TwinCells.Perf] g={group} role={role} {fields}` in player and QA builds.
Each active group prints its registered keys in order every five seconds. Counters report
window totals. Gauges report the last value and append `Max` to the peak key. Histograms
append `P50`, `P95` and `Max`, in milliseconds with a decimal point. Percentiles use
nearest ranks and inclusive log2 upper bounds from 0.25 to 1024 ms. Samples above
1024 ms share an overflow bucket represented by 2000 ms. Both percentiles are
capped at the observed window maximum, which retains microsecond precision.
A single 6.25 ms sample therefore prints 6.25 for all three fields. Unsampled
fields print zeros. A measured zero still activates the group and also prints zeros
if it is the only sample. Empty groups emit no line.
The same template covers `FRAME`, `PLAYOUT`, `RX`, `RX_FENCE`, `LINK`, `STEAM`, `STEAM_MENU`, `MOB`, `MOB_ORDER`, `MOB_DIE`, `MOB_KILL`, `DOWNED`, `REVIVE`,
`REVIVE_RETRY`, `ANIM`, `PAIR_EXIT`, `TCPRT`, `SEND`, `MOBBUDGET`, `COMBAT`, `LOOT`, `LOOT_EXIT`, `MOB_ATTACK`, `MOB_AGGRO`, `BOSS_LEASE`, `SNAP`, `LIFT` and `BIRTH`.

`PLAYOUT` measures the time between consecutive presentation callbacks after the network drain
and pump, minus the current game frame's `dt`. Both roles report `samples`, `deltaUsP50` and
`deltaUsP95` independently of the clock switch. The signed histogram uses nearest ranks in
250 µs upper-bound buckets saturated at ±16,000 µs. A missing Boot frame breaks the pair.

### Guest killing blows

`[TwinCells.Perf] g=MOB_KILL role=client marks=3 hit=1 refused=0 timeout=0 cut=0 onDieMsP50=32 onDieMsP95=53 onDieMsMax=53 damage=0`

Unless `TC_MOB_KILL_PENDING=0`, `marks` counts guest actors that a lethal own strike masked, elites included.
Another lethal strike changes nothing. `hit` counts enemies that came back because the host answered with HP left,
`refused` those that came back after a refused or lost strike. `timeout` counts marks without an answer in time.
`cut` counts discarded marks, including disposal, binding or session
changes and failed presentation. These counters can span different windows.

`onDieMs` samples the first lethal strike to the authoritative native
death hook while still marked. A transfer to culled-death deferral ends the mark
without a latency sample. `damage` sums positive HP damage reported by the
local hero's native damage callback with a marked mob as its direct source.
Blocked contacts add zero. The expected total is zero.

### Host target changes

`[TwinCells.Perf] g=MOB_AGGRO role=Host hits=1 hitSwitches=1 hitSwitchFP50=44 hitSwitchFP95=44 hitSwitchFMax=44 flips=1`

`hits` counts positive, nonlethal HP losses credited to a guest for ordinary host mobs.
The first hit while the attacker is not the attack target opens one sample per mob and
guest. More hits add damage and refresh the inactivity timeout of 120 level frames.
`hitSwitches` counts completed samples. Here the histogram suffixes on `hitSwitchF`
use **level ftime units** with the same bucket bounds as the time histograms. A turn
inside native hit replay or in the same activation pass can take zero frames. Damage
to an enemy already targeting that guest does not start another sample. The interval
excludes transport and does not measure when the guest sees the windup.

`flips` counts changes between successive observed positive player IDs for a mob's
actual attack target. First acquisition is excluded. Sample points include the hit
path, selection after native pre-update, remote activation and confirmed assignments.
Intermediate native changes between samples can be missed. For flips per minute,
sum the window counts and multiply by 60 divided by elapsed wall seconds, including
silent windows. Measure guest entry and the first visible windup separately.

### Mob attacks and teleports

`[TwinCells.Perf] g=MOB_ATTACK role=Client culled=1 teleport=4 tells=1 shots=2 truncated=0 refused=1 silent=0`

The five-second totals count skipped routes, including individual queue, prepare
and completion packets. A culled teleport counts only in `culled`. `tells` counts
local warning effects played at the caster. The 113 core carries no destination
or wind-up duration. The effect lasts 0.2 s. A matching live animation suppresses it
for the whole wind-up. A queued or charging skill suppresses only the current cue, and
a later phase can still warn. Bosses and encounter parts keep their own presentation.

`refused` counts wind-ups that the guest's game did not take, for example because the replica had nobody to strike. The host's
animation shows them instead. `silent` counts blows whose wind-up this screen has skipped, because the enemy was asleep here or stood in
the player's ice when the attack began. They are played and hurt nobody. Both should be near 0 in relation to the attacks.

`shots` and `truncated` apply only with mob tracing and Debug enabled. The probe
checks at most 64 newly appended level entities per execute. A shot is a live
Bullet with the executing actor as its parent. A truncated observation exceeded
the cap or could not finish reading the proxies. A shot created later by a timer
falls outside this interval. Totals precede detail throttling.

- `[MobSync] ATTACK_CUE role={Role:l} gen={Gen} syncId={Id} type={Type:l} skill={Skill:l} seq={Seq} utcMs={UtcMs} frame={Frame} ordinal={Ordinal} queueF={QueueF} x={X} y={Y} gapPx={GapPx}`
  records the host send or client dispatch, including retries. Coordinates are
  the event's world pixels. `gapPx` measures the replica's distance from that
  point before alignment (zero on host). `ordinal` is the one-based dispatch
  count in the current level frame. `queueF` measures level time from pending
  boss insertion to dispatch. Zero includes direct dispatch and absent stamps.
  Transport and reader time are outside this interval.
- `[MobSync] SHOT role={Role:l} gen={Gen} syncId={Id} type={Type:l} skill={Skill:l} shot={Shot} utcMs={UtcMs} frame={Frame} x={X} y={Y}`
  samples world pixels at the end of native execute, with runtime mob type,
  unprefixed skill ID and one-based bullet index within the call. For a single
  ranged mob, pair the two logs in firing order by generation, sync ID, type,
  skill and shot. Compare Euclidean distance in pixels and client minus host
  `utcMs` on a common clock, correcting for measured clock offset across machines.
  `frame` is local level time. Discard ambiguous pairs, suppressed windows and
  truncated observations. The 113 core has no ordinary attack ID or fire timestamp.

### Guest boss callbacks

`[TwinCells.Perf] g=BOSS_LEASE role=Client attack=2 presentation=1 animation=3 bind=1 loop=12`

The five-second totals cover all guest bosses. `attack` counts host attack cues.
`presentation` counts extensions of an already open callback lease. An accepted
boss state payload can extend it. A host life write that changes the boss's HP
to a positive value can also extend it, even without a phase change. Reapplying
the same HP contributes nothing.
`animation` counts successful group plays and reverse or speed corrections, once per
application. `bind` counts a matching animation admitted on a new binding, a new
connection or recovery after expiry. `loop` counts deadline renewals that leave the
attack clock and AI lock untouched. Deadlines use level time, five units before
the 20-unit minimum or the 600-unit motion limit. A queued skill retains its own limit.
Holding the lease for post-update to try a fresh animation change adds no renewal.

During a recorded client outro, `GuardCalls` counts all visual-state checks that
the guard rejects. The scene's `host animation held back on {Calls} calls` and
`held=animation:N` include position, animation, lease maintenance and expiry
interrupt checks. Several can occur in one frame. Use the separate attack count
for blocked attack replays.

### Guest mob corrections

`[TwinCells.Perf] g=SNAP role=Client hit=2 attack=1 anim=0 other=1 floor=1 down=0 rewrapped=0`

One episode starts when a replica's correction from its post-native position
reaches 6 world pixels in XY. Consecutive steps at or above 6 count once,
even across a five-second flush. The measurement precedes sprite easing.
The paired campaign scorer separately compares consecutive rendered positions
with the simultaneous host trajectory. Use that scorer for snap6/min and RMS.

The first matching event in the preceding 100 ms, including the boundary,
wins in this order. `hit` means accepted host HP loss on HIT or STATE.
The 113 core cannot distinguish knockback from other damage. `attack`
means contact, skill execution or a newly observed non-boss attack start.
`anim` means a change of animation group, ignoring speed, frame and the reverse flag.
`other` covers the remaining episodes. Divide `hit` by the sum of all four
counts across the combat interval for the hit share. A zero sum gives no sample.

`floor` is no fifth cause. It counts the steps in which a replica had to be lifted 18 px above the ground, because it stood 16 px or more below the
host's enemy: it has fallen through its floor. Such a step is an episode of one of the four causes as well. A warp does not count. An enemy that comes on
the screen should not raise it. Since MOBFIX it also counts a replica that stood for eight steps a floor below a host's enemy too far beside it for that, because the
pose of a warp up was lost.

`down` counts the replicas that stood for eight steps a floor above a host's enemy that stood as well, and were put beside it. A warp of the host's
enemy is seen in its pose and needs none of this, so a few in a run are normal and many mean lost poses or ledges that hold replicas back.

`rewrapped` counts calls of the game for a replica that came under a second wrapper. It is no error: until GAMEFIXE such an enemy or boss left the
host's path. It grows by up to four in every frame for as long as such an enemy is on the screen, mostly behind a Continue.

### Births on the guest

`[TwinCells.Perf] g=BIRTH role=Client loneHeld=2 loneClaimed=1 loneRetired=1`

`loneHeld` counts enemies that the guest's own game has built in a shared room. They stay hidden. `loneClaimed` of them got their row from
the host and are shown, `loneRetired` went away after 5 s, or at once when they had lost their binding. A birth and its end can
span two windows. Many retired ones in one place mean that a replica there still bears enemies by itself. Enemies of the level plan and those that
stay the guest's (crows, the mimic of a shop) are not counted.

### Lift starts

`[TwinCells.Perf] g=LIFT role=Client predicted=1 echoMsP50=93 echoMsP95=93 echoMsMax=93 correctPxP50=3.8 correctPxP95=3.8 correctPxMax=3.8 refused=0 timeout=0 cancelled=0 backSnap=0 accepted=0 nack=0`

With `+liftreq1`, a guest's own press starts an ordinary lift at once. `predicted` counts
these starts and `echoMs` the time from the ACT to the first STATE with its request.
`correctPx` uses the histogram for **pixels**. It is the distance between the local platform
and the host's tuple when the wait ended, before any blend. An answered or expired wait
counts once: an echo, `refused` (NACK), `timeout` or `cancelled` (the rider left the platform
or went down). A floor change, a new host epoch, a replaced lift, a fault or the host's own
word that he is in another room of the floor drops the wait without a counter, so `predicted`
can be higher than their sum. An echo after the timeout stays a `timeout` and has no `echoMs`.
`backSnap` counts every STATE written against the trip by more than 2 px with the local
hero aboard, also on the way back after a refusal and for rides that were not predicted.
On the host, `accepted` counts lifts started by such a request and `nack` the refusals. After the
host has come back from another room, both also count the guest's calls for his lift, at most one
a second.

### Run clock

`[TwinCells.Perf] g=CLOCK role=Client cuts=1 nativeOffMsP50=16 nativeOffMsP95=17 nativeOffMsMax=155000`

Guest only. `nativeOffMs` is measured once a frame: how far the game's own count was from the clock that the guest shows, before
it is corrected. One frame of difference is normal. `cuts` counts the times the clock was set because it was more than 2 s off:
once per late join or Continue. Each one also gives a line at Information:

`[NetMod][Clock] The run clock is the host's now: 155.2 s, here it was 0.4 s`

### Frame timing

The identifiers in `FrameLog` in `src/Platform/SwitchTable.cs` are shared with the
offline grammar check. The producers are the frame postfix in `CoopDiagHooks.cs`,
`RuntimeHitchWatch.cs` and the existing slot finalizer in `CoopDiagTimers.cs`.

* `diag.hitch` records a gap of at least 25 ms between consecutive frame postfixes,
  including solo play. At most six lines are admitted in any rolling minute.
  `suppressed` counts skipped lines since the last admission. `worst` is `-` if
  none were skipped. Otherwise it gives the longest skipped interval (first on a tie)
  as `gap:gc0/gc1/gc2:pause:jit:hl:hooks:logs:frameMs:heroMs:mobMs`, using the same
  units as the current interval. Both samples have independent single-gap deltas.
  The next admission clears both the count and the saved sample.
* `diag.gcinfo` is printed once per active connection or solo run, detected
  with the heartbeat sampler. The environment list contains sorted, sanitized
  names matching `DOTNET_gc*` case-insensitively, or `-` when absent. Values are omitted.
* `diag.avatar` keeps the original inclusive `ms/calls` sub-stamps. Creation can
  include init, which can include graphics. JIT is game-thread `ms/methods`.
  The line covers real creation and slow slot checks of at least 20 ms.

```text
[CoopDiag] HITCH role={role} gap={gap} gc={gen0}/{gen1}/{gen2} pause={pause} jit={methods} hl={collections} hooks={dispatches} logs={lines} frameMs={frame} heroMs={hero} mobMs={mob} suppressed={held} worst={worst} lvl={level} cine={cine} {lastStepTail}
[CoopDiag] GCINFO IsServerGC={0|1} LatencyMode={mode} DOTNET_gc={names}
[CoopDiag] AVATAR #{n} slot={slot} created={0|1} total={ms} create={ms/n} check={ms/n} init={ms/n} gfx={ms/n} deps={ms/n} weapons={ms/n} skin={ms/n} head={ms/n} label={ms/n} dive={ms/n} notify={ms/n} jit={ms/methods} gc={gen0}/{gen1}/{gen2} pause={ms} alloc={mb}MB lvl={level}
```

Gap, pause and callback durations are in milliseconds. `frameMs` starts immediately
after `ModuleHost.Frame(dt)`. It excludes module frame forwarding, the early
network drain (B15) and early MOBMOVE2 processing on the guest before the
original `Boot.update` call (B20). The `[NetMod][Receive] action overrun` line
reports individual receive callbacks that exceed 1 ms.
GC and pause are process deltas, JIT counts methods compiled on the game thread, and `hl` counts root searches
seen by GcRootTail, including those without a repair. `hooks` counts cached and
uncached dispatches seen by ChainCache's HookHub prefix. `logs` counts submissions
through CoopDiagLog and RuntimeHitchWatch after rate limiting. It excludes other
Serilog callers and does not count physical sink writes. Role, level and cinematic
are the last heartbeat sample. The suffix is the existing `last step ...` breadcrumb.

`msg.perf.frame` uses B01's five-second gate for both network roles. The fixed fields
are `frames hitches suppressed gc0 gc1 gc2 pauseUs hl`. The two hitch counters include
all qualifying gaps and the suppressed subset respectively. The pause total is in
microseconds. Histograms follow in order, each with `P50`, `P95`, then `Max`. The upper bounds are 0.25 to 1024 ms for `gapMs` and
`rebuildMs`, and powers of two from 0.001 ms for the other ones. `hooks consumeMs flushMs` come last.

* `gapMs` covers every online interval.
* `preMs fixedMs postMs` sample every 61st call per cached chain. Each value times
  one successful `Mob.preUpdate`, `Mob.fixedUpdate` or `Mob.postUpdate` dispatch
  including the handlers, original game call and any nested work. The prime stride
  cycles through every position in stable groups of 64, 96 or 128 mobs.
* `sendStatesMs sendMovesMs` time the synchronous part of `SendMobStates` and
  `SendMobMoves` from entry through return, including early exits. The timers
  cover encoding and submission. After the send guards pass, `sendStatesMs` also
  includes flushing any pending `HitBatch` before state encoding (B23). Neither
  timer waits for transport completion.
  Every send line first offers the five-second NetTraffic window. The call that
  wins it only claims the window. A pool thread writes the lines, so logging no
  longer shows up in these samples or in a receive overrun.
* `rebuildMs` observes only slow KingWeaponsManager.Rebuild calls that reach the
  existing detailed log path (ShowPerfLogs, at least 2 ms), before its cooldown.
* `hooks` counts the calls of hooked game functions in the window, as `hooks` of a HITCH line does for one
  interval. The keys and pads that a QA driver hooks are part of it, so compare runs with the same driver.
* `consumeMs flushMs` observe the two halves of the mob sync once per frame. On the host `consumeMs` covers the replay of
  the guest's strikes, on the guest everything that the host's lines change, with the early MOBMOVE2 pass before the native
  update of the same frame. `flushMs` covers the outgoing lines, on the host with the registry and the keyframes. The
  activation pass is in neither, FLUSH has it.

The diagnostics kill switch stops the watch. The timing sub-switch leaves gap,
GC and JIT measurement running but disables the mob core and sampled timers, the
send and rebuild timers and the existing AVATAR and FLUSH hooks. A disabled
source contributes zero.

### Lobby method preparation

`diag.prejit` reports one lobby pass as
`[CoopDiag] PREJIT prepared=837 skipped=9 failed=0 ms=136.28` (example).
The table has the methods of the first avatar, lift, revive, boss scene and host flush, and those of the first strikes,
deaths and attacks (Test-FirstFight). The three counts partition it. Skipped includes nine originals detoured by
default (also skipped when the hooks are disabled), previously attempted entries,
unsupported signatures and the tail left on cancellation. Prepared counts successful
PrepareMethod calls on mod IL, including patch bodies and callees. A body may already
have native code. Elapsed wall time is in milliseconds with two decimals.
`diag.prejit-error` reports `[CoopDiag] PREJIT entry=Type.Method error=ExceptionType`.
`start` and `plan` identify setup failures. No game state is included.

### Cinematic and draw hooks

NET13 B29 uses `hookhub.late` for the first protected cinematic manager and
for the draw fallback. ChainCache returns before counting an empty handler list.
Check the absence of `HSprite.draw` in the route table separately from HITCH.
If restoring colours fails, PlayerTint logs the error and retries on the next render.

### Receive and link counters

The guest logs `[MobSync] early move exception contained during queue recovery`
with the exception at most once per link every three seconds. The early handler
attempts to clear transient mob queues on every failure, including suppressed
warnings. The registry survives and the native update still runs.

`src/Network/LinkQuality.cs` registers RX and LINK. `SwitchTable` reports the QA setting at install.

- `RX` reports `rxage` from reader arrival to dequeue, using the latest arrival for a
  folded pose. `rxbacklog` samples the depth of one physical inbox. `rxcap` counts
  passes stopped at the receive budget with inbox or critical work still queued.
  The default is 64 callbacks or 1 ms. The optional [adaptive budget](switches.md#receive-budget)
  allows up to 256 callbacks or 4 ms total and counts at most one hit per drain.
  A slow final callback alone can trigger an overrun warning without a cap hit.
  `rxfence` counts passes ending on the Shared Loot fence. `rxfenceLeft` samples
  the queued items on blocked seats at that stop.
  `rxfencems` measures completed holds from first block to normal release, including
  frames with prerequisite work. `rxmobdefer` counts guest Boot passes that defer
  the early MOVE take because this link has ordered MOB work. Count once per
  eligible pass, regardless of queue depth or whether a move is waiting. A row
  parked for a boss prerequisite still counts. If a fence retry moves ordered MOB
  work to a typed queue after its consumer, early MOVE stays deferred while that
  work is pending and counts the same way. Manifest holds return before this
  check. Raw and epoch-wrapped MOBMOVE2 bypass the ordered inbox.
  `rxcontention` counts failed immediate attempts
  to enter the WireEpoch monitor on the reader.
- `LINK` records `transport` (1 TCP, 2 Steam), `poses` (sequenced history endpoints),
  `lost` (missing sequence numbers), `holes` (delivery stalls), `txRefused` (local
  pose attempts without full admission) and `qaDrop` (all injected drops).
  `rttN` counts valid unicast replies. Nonempty windows include `rttP50` and
  `rttP95` in milliseconds (nearest rank, origin clock). `rttMiss` counts admitted
  requests expiring at five seconds. `echoRefused` counts local probe or reply
  refusals separately from network loss and pose gaps.
  Count a hole when the reader arrival interval exceeds the sender clock interval
  by strictly more than 150 ms between consecutive sequenced poses in one history.
  A history clear cuts the comparison. Both stamps must be full and the sender
  clock must not go backwards. Sender idle time cancels out. A late reader can
  still contribute to the measured delay. Compute the observed gap percentage as
  `100 * lost / (poses + lost)` over populated windows. Compare with the other seat's
  `txRefused` over the same interval. Sender refusals and truncated history can
  contribute to gaps even on TCP.
  On Steam also subtract the other seat's STEAM `superseded` and `poseFailed`
  ([pose replacement](#pose-replacement-and-sdk-waits)). Each pose they count had
  a sequence number and never left that machine. With one peer,
  `lost - txRefused - superseded - poseFailed` is what the link itself dropped.
  Without this step `TC_STEAM_POSE_LATEST_WINS=1` looks like network loss.
  This is exact for `path=bridge` only. With `path=worker` a pose succeeds once the
  pipe takes it. If the SDK then refuses it, only `rejectSdkU` or `rejectSdkError`
  counts it, together with other packets. The difference is then an upper bound, and
  subtracting both of these too gives a lower bound.

| QA message ID | Text |
| --- | --- |
| `modules.note-qa-rx-drop-bad` | `COOP_QA_RX_DROP={v} ignored: expected 1..100 or burst` |
| `modules.note-qa-armed-rx-drop` | `QA armed: COOP_QA_RX_DROP={v}` |

#### Shared Loot fence retries

`RX_FENCE` uses the same five-second windows. `loot` and `exit` count passes
ending at `LOOT_` and `EXITCOMMIT|` respectively, including retries. The first
blocked seat labels a pass when several seats are blocked. Divide `rxfence` by
the window length in seconds for the stop rate. Compare with retries disabled
for B06. With [fence retries](switches.md#receive-budget) enabled, `extra` counts
additional passes, including those still blocked. `released` counts inbox items
dequeued during them, excluding critical UI work. `extraMs` measures each extra
pass through FinishReceive in ms. A failed retry logs
`[MobSync] loot fence retry failed` and leaves the remaining queue for normal processing.

### Sent packets and frame coalescing

`[NetTraffic] PERF role={Role} sentLines={SentLines} sentPackets={SentPackets} sentBytes={SentBytes} receivedLines={ReceivedLines} receivedBytes={ReceivedBytes} sendErrors={SendErrors} budgetDrops={BudgetDrops}`

For either seat, `sentPackets` counts successful TCP writes or Steam SDK sends,
including direct writes. A multicast contributes once per recipient. Retries that
fail contribute zero. `sentLines` counts the framed protocol lines in those writes.
The fallback Steam worker counts its own successful SDK sends and reports them with
its line and byte deltas.

For M-COUNT, use a stable role and transport (`LINK.transport` 1 TCP or 2 Steam).
Sum complete windows and divide by elapsed seconds between the initial and final
traffic reports. Use the same interval for both switch settings. These are counts
at the application transport boundary. TCP segmentation and Steam's internal
packet handling are outside the measurement.

`[TwinCells.Perf] g=SEND role=Host coalescedLines=7 coalescedPackets=4 linesPerPacket=1.75 frame=1 urgent=1 cap=1 bypass=1`

With `TC_SEND_COALESCE=1`, each nonempty flush submitted to a writer contributes
one `coalescedPackets` sample and its `coalescedLines`, including single-line
flushes. `linesPerPacket` is the window mean rounded to three decimal places.
The four packet counts identify what prompted the flush. `frame` is the late
frame callback, `urgent` an immediate control send, `cap` a size limit and
`bypass` the drain before a direct write or during a stalled frame pump. A
bypassing write itself contributes only to NetTraffic on success. A batch
submitted to a busy TCP socket counts once here and in TCPRT.
The SEND window measures batching before transport completion, so failures and
queued writes can make its totals differ from NetTraffic. Idle windows emit no SEND line.

### TCP realtime

`TCPRT` counts lines per TCP connection, summed across peers for each five-second
window. The fields use `move` for MOBMOVE2 (including MOBEPOCH), `edge` for MOTIONEDGE
and `lift` for INTERELEVSTATE. Each has three suffixes.

* `Buffered` counts offers accepted while the gate was busy, including lines later evicted.
* `Skipped` counts buffered lines suppressed at drain after the stream or admission changed.
* `Dropped` counts the oldest lines evicted to stay within four lines and 16 KiB
  of framed UTF-8 per peer. A line that exceeds the cap is dropped against its own tag.
  With a pending pose, the same applies to a line that fits the full cap but exceeds
  the space left after reserving the pose bytes.

`poseSkipped` and `pingSkipped` count attempts that missed immediate admission.
The pose producer retains its retry. LINK still records refused pose offers.
With `TC_SEND_COALESCE=1` a buffered item is a whole batch, counted against the tag
of its first line. A pose parked behind its own frame's packet on an idle socket
adds to `poseSkipped` and `poseFlushed` but is not a refusal in LINK.
The latest due TCP pose reserves one of the four lines and its share of the
16 KiB limit. `poseFlushed` counts successful writes from that slot after the
buffered lines. Overwritten offers, stale slots and direct retries do not count.
An idle TCPRT window emits no line. Budget drops and socket errors remain in NetTraffic.

### Steam transport

The legacy NetNode logger appends `path={Path:l} reason={Reason:l}` to its existing
`[NetNode][Steam] Host started with Steam P2P transport` or
`[NetNode][Steam] Client started with Steam P2P transport` line at publication.
Count these lines once per session, including hosts with no peers and clients that
never finish HELLO. The bridge prints `path=bridge reason=none`. For `path=worker`,
the reason is one of `workerApi`, `workerNoHost`, `workerBusy`, `workerLobby`,
`workerHostStart` or `workerClientStart`.

The `STEAM` counters are process-wide window totals. A later role can
flush earlier starts. Use the immediate lines for attribution and keep the two
counts separate. Only transport queues contribute FIFO samples. Relay and queued
bytes cover active, established P2P sessions. A failed, connecting or inactive
query adds to `stateMiss`. Zero relay with no `stateSamples` gives no route information.

#### Pose replacement and SDK waits

* `fifoAgeMsP50/P95/Max` samples the oldest pending packet at the same nonempty
  admission, dispatch and cancellation points as `oldestMs`. The current write is
  excluded. Replacing a pose refreshes its timestamp. A later slot can then be
  the oldest. These percentiles weight queue observations, not wall time.
* `superseded` counts queued poses replaced before dispatch with
  `TC_STEAM_POSE_LATEST_WINS=1`. Both admissions count towards the unreliable
  size bins. Only the surviving pose can count as a write. `poseFailed` counts
  unsuccessful Steam position receipts that request retry, including cancellation.
  Neither counter measures peer delivery. A worker write ends at pipe acceptance.
  Admission succeeded, so `txRefused` includes neither. The peer sees one missing
  sequence per replaced pose and adds it to its LINK `lost`. STEAM and LINK close
  their windows together on one machine. Sum both seats over the same interval.
* `pollMs`, `sendMs` and `callbacksMs` measure SDK monitor hold time. Poll includes
  session sampling and one availability/read pair per channel attempt. Send includes
  peer close. `pollBusy` and `sendBusy` count missed immediate entries, with
  `pollWaitMs` and `sendWaitMs` measuring only contended waits. Each histogram emits
  P50, P95 and Max in milliseconds. `callbacksBusy` counts skipped owner turns.

#### Steam menu startup

The `STEAM_MENU` group covers starts selected from the title menu. The same
five-second window can include different requests. The usual traffic sink may
first become available after a bridge starts.

* `menuGapMsP50/P95/Max` measures elapsed time between host creation ticks,
  including the initial handoff and the frame that publishes the lobby. The
  first interval starts at selection. Use HITCH to attribute slow frames.
* `lobbyReadyMs` and `lobbyReadyMsMax` give the latest and longest successful
  host start in the window, in milliseconds rounded up. Zero means no completion.
* `cancelCleanups` counts cancelled or superseded transport starts once at
  disposal. A pending Steam result or worker can finish its cleanup later.

With `COOP_PROBE=1` the overlay join diagnostic is written from the main-thread
queue after callback dispatch. With the probe off no diagnostic file is queued.

### Mob traffic and timing

The `MOB` group uses the traffic role (`Host` or `Client`). The counters measure
outgoing inner lines at SendPublic, after its connection and input checks. Bytes
include the UTF-8 prefix, payload and LF, before epoch framing, transport admission
and fan-out. A send can still be dropped downstream.

* `state2Lines` and `state2Bytes` cover binary MOBSTATE2 only. Each line contributes
  once to one source pair, with suffixes `Lines` and `Bytes`. A missing tag goes to
  `untaggedLines` and `untaggedBytes`. M-COUNT requires both to be zero and the
  eight tagged sources to sum to the totals within 2%. The tagged sources are
  `dirty` (ordinary edges, forced repairs and client affects), `active` and `boss`
  (priority keyframes), `catchUp` (steady full pass), `bootstrap` (initial publication
  and startup full passes), `tombstone` (zero-life retries and ghost despawns),
  `reinterest` (state forced by an in-game MOBDRAW) and `activation` (an enemy that slept
  in the host's game wakes up because a guest is near it, one row each time). For a coalesced
  dirty row, initial publication takes precedence over a draw, then a wake-up, then an ordinary
  edge. The largest row group gets the whole line, with ties resolved in that same order.
  States have no other wire format since protocol 113. A text MOBSTATE line is refused.
* `moveLines`, `moveRows` and `moveBytes` describe MOBMOVE2. `animLines` and
  `animBytes` count its MOBANIM2 definitions as the host sends them ahead of a row,
  including repeats after a lost packet queue. The copies that a joining guest gets
  are not counted. Neither includes the MOBEPOCH address.
  `dieLines` includes
  MOBDIE retries and boss part despawns. The host samples `killMsP50`, `killMsP95`
  and `killMsMax` from entry to the base Mob.onDie hook until the first matching
  MOBDIE line passes the send guards and is built. This includes native processing
  from that entry, deferred story publication and waiting for a retry after refusal.
  Delivery is outside the interval. Only terminal deaths qualify. Up to 512 pending
  (id, generation) pairs are timed. Expiry and level changes discard pending times.
* On the client, `statesApplied` counts completed state applications including
  health retained from pose-stale states. `staleDrops` counts position guard
  rejections for states and moves, including untimed updates behind a timed pose.
  Generation mismatches, unresolved actors and duplicates are excluded.
  `replicas` and `replicasMax` give the latest and peak tracked mob count.

Both roles also log `[MobSync] FTIME rate={rate} dxUnit={unit}` once per live
level instance, ten active wall seconds after the first enemy has moved in it. A
level in which none moves has no line. Visits to a sublevel pause the
parent's window. Returning resumes the saved samples without measuring motion
across the gap. A registry rebuild on the same instance keeps the same window.
The rate is the sum of changes in `level.ftime` within visits divided by the
corresponding Stopwatch seconds. The unit estimate is the harmonic mean of the samples of
`abs(Δx / Δftime / dx)` that are within a factor of 2 of their median. A sample goes from one move
of a mob to its next one. The frames in between show the old place and count as time, and a mob
that has stood for more than 8 units starts anew. The host samples observed world X
and native `mob.dx`. The client uses accepted host positions and timestamps with
wire velocity (`dx + bdx`), so knockback can affect its estimate. Both values use invariant
decimal formatting.
Expect a rate near 60 and a dxUnit near 12: the game moves a mob by `dx + bdx` cells
of 24 px in one fixed step, and a step takes two units of `level.ftime`. The guest's
prediction uses the same 12 px (B57).

### Mob packet budgets

`MOBBUDGET` reports dirty queue decisions before fan-out. MOVE rows have the fixed
size of MOBMOVE2. DRAW lines are UTF-8 text. Both budgets include one LF and the
26-byte MOBEPOCH address.

* `moveSplits` and `drawSplits` count Steam splits between rows that each fit the
  1100-byte limit. A MOVE batch also splits where its rows cannot share one clock
  base. MOVE stays unreliable. DRAW stays reliable with a 50 ms cadence.
* `oversize` counts MOVE rows that MOBMOVE2 cannot carry. The id, position or
  velocity is outside its range, MOBANIM2 cannot name the animation, or all 255
  names of the level generation are taken.
* `rejected` counts the same rows as refused motion, on either transport. The host
  sends a full reliable state in the same flush. This count measures a local decision.
  Use `STEAM.uOver1100` for actual oversized unreliable packets admitted to the queue
  and `STEAM.reject*` for downstream refusals, including `rejectSdkU` at the SDK.

### Guest mob ordering

The client emits `MOB_ORDER` for active five-second windows. `hpOrderSkips` counts
positive HP writes rejected by local reliable admission order, including deferred
owner replay. Zero HP keeps death precedence. `stalePoseMeta` counts successful
affect or boss payload applications while retaining a newer pose. This includes
explicit clears and excludes duplicates, culled actors and cinematic deferrals.
These counts measure prevented writes and completed applications. Verify actual HP
against the host timeline separately.

### Guest death receipts

`MOB_DIE` uses the active five-second PERF window in both switch modes. It
counts current-generation host MOBDIE rows at guest consume, before the
snapshot and lifecycle filters. Several rows in a batch see the same pre-apply
state. Use the prefix to identify the case.

* `live` (a) has a two-way binding and no completed death. This includes a
  sleeping actor awaiting its native callback, even with zero HP.
* `dead` (b) has a completed lifecycle or a bound actor with native death
  complete. The lifecycle counts even after removal of the actor.
* `unknown` (c) has neither a binding nor completion. An accepted intent
  alone leaves an unpublished ID in this group on subsequent deliveries.

Each prefix has five suffixes. `First` counts the first observation per ID.
`Lt8`, `8`, `40` and `120` count subsequent arrivals in [0,8), [8,40),
[40,120) and [120,infinity) nominal frames from that first observation.
For example, `unknown40` counts unresolved retries at least 40 and under 120
frames later. Time is monotonic guest elapsed time at 60 units/s. The origin
survives PERF flushes and clears with the guest death evidence.

By default, `DIE_BOUNDARY` holds MOBDIE rows while sync is quiesced. When
consumption resumes, the generation check rejects old-level rows without
counting them, so `quiesced` stays at zero even if rows arrived during
the transition. Only with `COOP_SYNC_DISABLE_DIE_BOUNDARY=1` does
`quiesced` count each discarded row. A valid discard starts the clock
but contributes to no actor bucket. `skipped` counts
completed, bound and previously accepted duplicates removed before apply.
`overflow` counts observations beyond the 8192 tracked IDs per reset. They
keep normal delivery checks without an age bucket. Check this value before
interpreting the distribution.

### Local input and recovery

`diag.input` requires `COOP_PROBE=1`, Diag and the Frame render adapter. Each active
five-second window uses one role, `offline-with-mod`, `host` or `guest`. A role change
closes the window. Nearest ranks use the actual samples, up to 4096 per window.

```text
[CoopDiag] INPUT role={mode} samples={n} unmatched={lost} presentMsP50={ms} presentMsP95={ms} framesP50={frames} framesP95={frames} updates={n} modMsP50={ms} modMsP95={ms}
```

The start is the QPC boundary just before Boot.update refreshes controller state.
The ready hero callback reads the resulting jump, roll and weapon press bits. The
first successful outer Boot.render with a corresponding local animation and a
changed visible sprite group ends the sample. Forced renders are excluded. Frame
counts start at one. This measures the game pipeline through render return.
Hardware input age, GPU queueing and display scanout require external measurement.
Unmatched samples include superseded inputs, invalidated heroes and timeouts at
250 ms for an unmatched render. A matching render after a long frame still counts.
Held buttons without another press produce no sample. Callback time sums
B02 frame and hero ticks for the update, excluding ModuleHost.Frame and native work.

`msg.perf.downed`, `msg.perf.revive` and REVIVE_RETRY (`msg.perf`) use the five-second counter
format for both network roles, including player builds. The time fields below
are histograms with P50, P95 and Max suffixes. Durations are inclusive and can
overlap. A span belongs to the window in which it finishes.

* DOWNED counts local and remote down edges, host repairs, scanned and repaired mobs.
  `conversionMs` runs from the first dive reset after the conversion guard to the
  forced down send entry. `cineDelayMs` and `remoteCineDelayMs`
  measure down to first creation attempt, `cineStartMs` and `remoteCineStartMs`
  time construction. `notifyMs` measures combat state invalidation and `repairMs`
  covers the pending revision, lock and scan through the last mob. Other events
  such as avatar recreation can also trigger a combat state revision.
* REVIVE counts all send attempts (`sent`), targeted packets (`request`), successful
  validations (`accept`), remote up edges, local resume and remote resume. `holdMs`
  runs from hold start through its first send. `acceptMs` includes the pending
  wait on a successful retry. `requestToUpMs` runs from the last send to the matching
  down-to-up edge on that peer. The 113 core has no distinct acknowledgement.
  `resetMs stopCineMs physicsMs snapMs healMs sendUpMs` time local recovery.
  `healMs` covers the work between combat notification and the forced up send,
  including fallback healing. No clock is transmitted between seats.
  `localCorpseMs remoteCorpseMs` cover cinematic disposal including removal and
  visibility restoration, also during cleanup. `remoteDisposeMs avatarMs` cover
  peer teardown and recovery (including the unusable avatar path).
  `respawnMs remoteRespawnMs` run from acceptance or observed up through recovery.
  `playoutMs remotePlayoutMs` run from recovery to local position unlock or the
  first eligible interpolated presentation with two fresh samples, respectively.
  Checking the three-second visibility deadline after expiry also ends the remote
  span if no such presentation occurred. Visible motion depends on the pose stream.
* REVIVE_RETRY adds counters to the same five-second window. `resent` counts the
  automatic subset of `sent` at 200 ms intervals on a continuous hold. A new
  hold on the same paid episode remains free. Rechecking a pending packet on
  another frame adds no `request`. Each rejected packet counts once on final
  disposition. `dropPosition` and `dropHomunculus` record the last failed check
  at 500 ms or when another reviver already occupies the slot. `dropDuplicate`
  counts packets from the pending reviver without extending that window. It also
  counts PREVIVE packets framed locally before the 700 ms hold could finish on
  this DOWN, even if the receive pump or Hero.update runs late. TCP uses the read
  completing the line. Steam uses the start of payload processing. Direct calls
  use HandleLine time and unstamped requests use drain time. The 500 ms retry
  window still starts at the first validation.
  `dropLevel` covers a different map. `dropConnection` covers invalid or changed
  seats, sessions and world generations. `dropReviverDown` covers a downed helper.
  `dropNotDowned` covers late requests, another successful revive, a pending
  request from a previous DOWN and local fake-death resets. Counters can cross
  windows when a request waits.

`msg.loadsync` prints on both roles. The player row uses the commit or first
observed generation as origin. A cached level can have null graph timings.

```text
[NetMod][LoadSync] role={role} kind={kind} level={level} seq={seq} originTickMs={tick} pairMs={pair} HeldTransitionFrames={held} genStartMs={start} genEndMs={end} result=level
```

`pairMs` is the offset to host graph publication or the receipt claimed by the
client seed barrier. A receipt can predate the origin. `HeldTransitionFrames`
is the change in the transition gate counter since commit, or since the previous
level for uncommitted transitions. Since FEELA the guest prepares enemy shaders in
these frames. Each of them takes up to about 50 ms, so the same wait has fewer of
them. The QA row keeps the extra native, preparation,
snapshot and control fields and appends the held count after result.

### Partner animation repair

The slow-step detail for `ModEntry.ReceiveGhostCoords.Remote` on disposal is
`remoteId={id} slot={slot} disposed=1 headAnim={0|1}`. This path skips body selection.
The live-slot detail retains `anim={0|1}` for the body selected after placement.

The `ANIM` group counts Steam body and head refresh attempts (`resends`), duplicate outgoing body
tuples and head names suppressed on either transport (`dedupSkips`), and incoming loops deferred
during swings or shield holds (`guardSkips`). Each deferral counts, even when a newer pose
replaces it. Only the latest valid loop can play at release. Gaps over 100 ms between weapon
updates pause its one-second lifetime. A dive or cinematic body animation can cancel it.
Each refresh counts once regardless of transport admission or fan-out.

### Pair exit

`PAIR_EXIT` reports two histograms in milliseconds. `capture` measures the synchronous
checkpoint capture or Shared Loot departure check. `wait` measures each wait for a save
writer until the continuation is ready to queue on the game thread. The wait excludes
the time the continuation spends in that queue.

### Shared Loot pickups

`LOOT` uses the `msg.perf` five-second counter window. A guest sample
starts when the local claim is created and ends when the first matching Grant
passes the picker checks, before native pickup. The histogram covers all guest
claims, including equipment. Replays, denials and host pickups add no samples.
`claimGrantP50`, `claimGrantP95` and `claimGrantMax` use the high-resolution
Stopwatch clock and report milliseconds. Lease deadlines use the channel clock.
`refused16` counts each local occurrence refused solely at the 16-claim limit
once per uninterrupted period at that limit, on either seat. Falling below 16
starts a new count next time the limit is reached. A counter flush does not
reset this rule. Pending duplicates and incoming denials add nothing.
`madeWay` counts the rewards that the guest's own PC rolled in the host's room and that
went before they were drawn, because the host publishes his. `madeWayUnknown` counts those
among them whose origin the guest could not name. After fights and after a Continue it must stay at 0.

```text
[TwinCells.Perf] g=LOOT role={role} madeWay={count} madeWayUnknown={count} claimGrantP50={ms} claimGrantP95={ms} claimGrantMax={ms} refused16={count}
```

### Shared Loot exits

`LOOT_EXIT` uses the same five-second `msg.perf` window. `fence` counts host
door requests flushed immediately and `ack` counts guest replies flushed
immediately. These are local flushes. Queued writes, opening wallet receipts
and save or resume fences are excluded. Idle windows emit no line.

```text
[TwinCells.Perf] g=LOOT_EXIT role={role} fence={count} ack={count}
```

### Combat counters

```text
[TwinCells.Perf] g=COMBAT role={role} held={count} sentAfterHold={count} holdAgeMsP50={ms} holdAgeMsP95={ms} holdAgeMsMax={ms} expired={count} dead={count} session={count} unresolved={count} sentAfterHoldOver1s={count} sentAfterHoldOver2s={count} sentAfterHoldOver4s={count} sentAfterHoldOver8s={count} avatarSkip={count} avatarLeak={count} foreignSkip={count} strikes={count} hits={count} none={count} gone={count} lost={count} strikeExpired={count} seqGap={count} seqDup={count} mismatch={count} numberSkipped={count} verdictMsP50={ms} verdictMsP95={ms} verdictMsMax={ms} push={count} pushApplied={count} pushContained={count} pushRefused={count} pushCut={count} pushFar={count} pushErrPxP50={px} pushErrPxP95={px} pushErrPxMax={px} cc={count} ccApplied={count} ccExcluded={count} ccAttackDropped={count} ccUnmatchedStun={count} ccUnmatchedFreeze={count} ccUnmatchedRoot={count} ccUnmatchedStone={count} partnerShown={count} partnerSkipped={count} broke={count} brokeLate={count}
```

Like other PERF groups, COMBAT reports active five-second windows in player and QA
builds. Counts reset at each flush. A hold and its outcome can span two windows.

| Field | Meaning |
|---|---|
| held | Guest inputs admitted to the 256-slot queue while a binding, wire ticket or earlier retry was pending. |
| sentAfterHold | Held inputs submitted to the reliable event producer. This counts individual intents before transport acknowledgement. |
| holdAgeMsP50, holdAgeMsP95, holdAgeMsMax | Time from admission to submission in ms, for sentAfterHold only. Both percentiles are capped at the window maximum; above 1024 ms the estimate is the smaller of 2000 ms and the actual longest hold. Max retains the actual longest hold. All three are zero without samples. |
| expired | Guest holds reaching the 15 s deadline or exceeding the [optional lifetime](switches.md#guest-hit-lifetime). |
| dead | Held inputs discarded for host-confirmed deaths, including removal before the next retry. |
| session | Held inputs discarded on level reset, connection replacement or generation change during retry. |
| unresolved | Host drops at LogDamageDropped after generation and sender checks when no target resolves. |
| sentAfterHoldOver1s, sentAfterHoldOver2s, sentAfterHoldOver4s, sentAfterHoldOver8s | Cumulative counts of submitted hits held strictly longer than 1000, 2000, 4000 and 8000 ms respectively. A 4000 ms hold increments the first two counts. |
| avatarSkip | Strikes of the partner's mirrored weapon on an enemy, skipped before they do damage. One swing asks again every frame that it covers the enemy, so this is no hit count. |
| avatarLeak | Mirrored strikes that still reached the damage callbacks. They are never reported. Must stay 0. |
| foreignSkip | Guest only. Strikes on an ordinary or elite enemy that the host simulates, skipped here. A guest item that shows no damage at all would raise it. |
| strikes | Guest only. Own strikes recorded for the host, ticks of burning, bleeding and poison included. |
| hits, none, gone | Guest only. The host's answers to them. `none` is a strike that the game or a guard refused, `gone` one on an enemy that was already dead. |
| lost | Guest only. Strikes that were not written, or that the host passed over in a later answer. Near 0 on a clean link. |
| strikeExpired | Guest only. Strikes without an answer within the [timeout](switches.md#guest-killing-blows). They stop predicting HP. A later answer still counts in hits, none or gone. |
| mismatch | Guest only. Answers `hit` whose damage differs from the number on the screen and from what the guest's own enemy has lost. |
| numberSkipped | Guest only. Differing numbers that could not be corrected any more, for example because the text had faded. |
| verdictMsP50, verdictMsP95, verdictMsMax | Guest only. Time from the native strike to its answer. |
| seqGap, seqDup | Host only. Strike numbers that jumped, and strikes dropped because their number was not higher than the last one. |
| push | Guest only. Strikes sent with a push. |
| pushApplied | Host only. Pushes that the host gave its enemy. Fewer than `push` when a strike was refused or killed. |
| pushContained, pushRefused, pushCut, pushFar | Guest only. Why a replica stopped following an own push: the host's poses contain it, the strike was refused, lost or too old, the enemy warped, leapt, died or changed its world, or it was 96 px or more away from its place. One strike can have several pushes on several enemies, and an enemy that is off the screen follows none, so they do not add up to `push`. |
| pushErrPxP50, pushErrPxP95, pushErrPxMax | Guest only. Distance in pixels between a pushed replica and its place, once per fixed step. |
| cc | Guest only. Strikes sent with a stun, freeze, root or petrify. |
| ccApplied | Host only. Strikes whose control the host gave its enemy. Lower than the guest's `cc` by the refused and the deadly strikes. |
| ccExcluded | Guest only. Own effects on a boss or an encounter part that could not leave with a strike and stay on this screen, for example because no ticket is open. |
| ccAttackDropped | Guest only. Attack cues that the host decided before it knew of a stun, freeze or petrify, or that the attack was broken. |
| ccUnmatchedStun, ccUnmatchedFreeze, ccUnmatchedRoot, ccUnmatchedStone | Guest only. Effects on an enemy without a strike or an own action in the same frame. They stay on this screen until they run out or a keyframe with other effects comes. Areas and most powers count here. |
| partnerShown, partnerSkipped | Guest only. Hits that the host reports with and without a number, flash and sound on this screen. It takes 30 at once and 60 a second, and ticks of fire or poison leave 15 to strikes. partnerSkipped should stay near 0. |
| broke, brokeLate | Guest only. Own strikes that have ended the wind-up of an enemy on this screen, and attacks that were played after such a strike because the host refused it. |

With `TC_HELD_HIT_MAX_MS` off, subtract `sentAfterHoldOver4s` from
`sentAfterHoldOver2s` to count submissions in (2, 4] seconds. Compare the
cumulative counts with `sentAfterHold` to estimate the share beyond each cutoff.

A refused ambiguous binding, full queue or writer exception is still a bind
diagnostic. These cases do not count as a death or a timeout.

## Compatibility refusals (legacy, protocol 113)

The managed replay in `tests/offline/Test-PatchedJoin.ps1` checks these Serilog
templates. The static grammar scanner covers selected `src/` files only.

| Record | Existing warning template | Stage |
|---|---|---|
| `compat.peer` | `[TwinCells.Compat] Refused peer: side={Side:l} kind={Kind:l} remoteProtocol={RemoteProtocol} remoteBuild={RemoteBuild:l} localProtocol={LocalProtocol} localBuild={LocalBuild:l} stage={Stage:l}` | `steam-hello-host` on the host, `steam-welcome-guest` on the client or `tcp` on either side |
| `compat.lobby` | `[TwinCells.Compat] Refused Steam lobby: kind={Kind:l} lobbyId={LobbyId}` | Steam metadata on the guest before P2P. The host receives no handshake from this attempt. |
| `compat.core` | `[TwinCells.Compat] Co-op core unavailable: side={Side:l} fault={Fault:l} stage={Stage:l}` | The side whose part 19 is off or did not start, once per connection. `fault` is the switch or `part 19 not ready`. Such a host sends `WELCOME\|0\|CO-OP CORE OFF ON HOST [tc-core-off]` in place of WELCOME, which the guest logs as `compat.peer` with `kind=core-unavailable remoteProtocol=0`. A host logs the HELLO of a guest without part 19 as `kind=core-unavailable remoteProtocol=113`. |

## Extensions of a session

Every accepted handshake logs one line at Information level on both roles, before the seat completes:

```text
[NetNode] Extensions with seat {Seat}: own={Own} peer={Peer} active={Active}
```

`Own` and `Peer` are the extension tails of `docs/protocol-113.md` as the two sides offered them, in wire order,
or `-` for none. `Active` is what this session uses. Seat 1 is the host. Steam can repeat a handshake. The line
comes again only when that changes the set. A refused handshake logs the refusal instead.

## Spectate steps

`diag.spectate-steps` is a five-second window of consecutive frames with `COOP_PROBE=1`.
`[CoopDiag] spectate` reports the remote ID and the actual tracked target (`follow=1` for the
detached follower). The last sample gives viewport `realX,realY` and ghost sprite `x,y` in
pixels and target `cx,cy,xr,yr` in cells. Each of `camera`, `body` (target cells at 24 px per
cell) and `sprite` counts Euclidean steps in the same five bins, separated by slashes.
The bins are zero, (0,1], (1,2], (2,4] and over 4 pixels. Their sum per series is `steps`.
A new target, viewport, missing sample or exit starts a fresh window. The boundary sample
is the starting position of the next window. No per-frame log I/O.

## Room entry

`msg.entry` logs once per guarded transition at Information level on both roles.

```text
[NetMod][ENTRY] reason={Reason} finishMs={FinishMs} visibleMs={VisibleMs}
```

Both times start when the render guard arms. `finishMs` ends at the first
`FinishRemoteKingLevelTransition`. The comma-separated entries in `visibleMs`
are indexed by zero-based client slot. Each ends at its first completed
`PlaceMotionSprite` with positive opacity after the guard releases. A dash
means no sample, including empty slots. The next guard or teardown flushes
an incomplete row. Exclude dashes from latency percentiles and report missing
partners separately. On the host, a departure before guard release leaves
the slot out of the finish snapshot unless it is occupied again by then.
A restart clears every seat before the finish. The slots of the peers that are
still connected are then in the snapshot.
After release, a peer that leaves before its first draw gets a dash even if
the slot is reused. A recorded time survives departure. The host writes the
row as soon as the last pending peer draws or leaves.

Normal process teardown summaries, including door exits with the
native `LevelTransition` cinematic, require `COOP_PROBE=1`. Other cinematics,
a missing hero controller or a homunculus still trigger both warnings. The
process tree is always scanned for destroyed processes without controllers.

## Mob logging under Sync (legacy)

The template for a completed rate window is
`[MobSync] SUPPRESSED kind={Kind:l} count={Count}`.
For example, 200 removal attempts in a fresh one-second window produce the
first four detail lines and `[MobSync] SUPPRESSED kind=REMOVE_ATTEMPT count=196`.
The count excludes the printed events. It covers both roles in this process
and resets independently for each kind. The next frame after expiry reports
a quiet burst even if that kind never recurs. A tracking or level reset closes
partial windows. Summaries use the same level as the corresponding details.

To see per-entity details, enable mob sync trace in settings or set
`DCCM_MOB_SYNC_TRACE=1` before startup, and allow Debug in the host logger.
This includes `[MobSync] REMOVE_ATTEMPT syncId={SyncId} reason={Reason} destroyed={Destroyed} depth={Depth} role={Role}`.
A missing detail while trace is disabled contributes no suppression count.
Batch, registry, reset, PERF and probe DIAG_PERF lines keep their existing
templates and levels.

ID 43 uses `[MobSync] FOCUS syncId={SyncId} event={Event} detail={Detail}`
at Information even with trace off. Each event has its own limit of one line
per second. For this ID, `BIND` reports `reason={reason} type={type} x={x} y={y}`
and `APPLY_HIT` reports `hp={hp} user={userId}`. Both bypass the shared Debug
limits below. Repeated focus events do not contribute to `SUPPRESSED`.

| Level | Kind | Limit |
|---|---|---|
| Debug | REMOVE_ATTEMPT, RESOLVE_FAIL, HIT_RESOLVE_FAIL, REGISTER, REGISTER_DEFERRED, BIND, SEND_EVENT, FALLBACK_RESOLVED, APPLY_HIT, ATTACK_ROUTE, ATTACK_CUE, SHOT | 4 per second each |
| Debug | TOMBSTONE_CREATED, TOMBSTONE_RECOVERY, TOMBSTONE_CLEARED | 4 per second each |
| Debug | DAMAGE_APPLIED | 1 per second |
| Debug | RUNTIME_SPAWN, CLIENT_SPAWN, TARGET_ACQUIRE | 1 per two seconds each |
| Warning | STALE_MAPPING, MAPPING_MISMATCH | 1 per second each |
| Warning | AMBIGUOUS, INVARIANT | 4 per second each |
| Warning | DAMAGE_DROPPED (trace enabled) | 1 per two seconds |

RESOLVE_FAIL also counts repeats filtered by the existing 15-frame rule.
Warnings such as packet generation rejection are delivered immediately
outside Sync. Locked callers capture the original template and values in
order. Delivery resumes after the outer lock, at the next unlocked write,
frame flush or main-thread pump. The legacy template below the static TSV
rows is exercised by `Test-LogOutsideLock.ps1` against the built DLL.
