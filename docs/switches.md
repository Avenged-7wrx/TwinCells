# Switches

Every environment variable that Twin Cells M1 reads to switch something off or to change a part's behaviour, with its
owner part, default and effect. The source of truth is `src/Platform/SwitchTable.cs` (migration design 1.6; decisions
D-M1-09, D-M1-10, D-M1-18); `tests/offline/platform/SwitchesDocTests.cs` compares the table "All names" below with
`SwitchTable.Describe()` and `SwitchTable.Rows` on every offline test run (same names, kinds, rows, owner parts and alias
targets), so a name added to or removed from the code fails the tests until this page follows. The harness keeps its own
copy of the names in `offline verification` (outside this repository).

## Rules

- **Install-time module switches** (kinds `canonical` and `alias` of rows 1-31 and `all`). ModuleHost reads them once,
  when the mod starts. Only the exact value `1` switches something off; any other value is ignored with a note in the log.
  The canonical name is `TC_<X>_DISABLE`; every Alpha2 pack row switch `COOP_PACK_*` is an alias, and the three PT3
  suspect parts (1, 2, 14) also accept their promoted inner name. A module that is off installs nothing: no patch, no
  native hook, no counter and no breadcrumb patch. ModuleHost logs one line
  `[TwinCells.Modules] <Part> switched off by <VAR>[ (alias of <TC_X>)]`, naming the canonical name when it is set, else
  the first alias in table order. `TC_MODULES_DISABLE` (alias `COOP_PACK_DISABLE`) switches every module off.
- **Inner switches** (kinds `inner` and `innerPrefix`) belong to individual parts or to TwinCells itself (row `-`).
  Each owner reads its switches at the time in the "Read" column. When a setting of row `-` or one of the two
  [partner settings](#partner-camera-body-and-weapon-replay) is set, ModuleHost logs one line after the switch notes,
  for example `[TwinCells.Modules] experiments: TC_PLAYOUT_VARIANT=A (b ignored) TC_SEND_COALESCE=1`. It shows the
  values in effect and marks a value that is ignored. Without this line every experiment has its default. Compare the
  line on both PCs before an A/B run. An inner name that several parts
  read is declared once, under the part that owns its family (`COOP_SYNC_DISABLE_COLORS` under 19, also read by 7 and 10;
  `COOP_SYNC_DISABLE_BRANCHES` under 19, also read by 20).
- **QA switches** (kind `qa`) act only when `COOP_PROBE=1` (D-M1-10); players cannot reach fault injection. `<Part>` is
  the Alpha2 part name of the "Owner part" column, `<step>` a breadcrumb id of `src/Diagnostics/LastStep.cs`.
- **Shared Loot** (M2 BETA1 B4) is a player beta mode of the PAIR panel, offered by default and never tied to
  `COOP_PROBE`. `TC_SHARED_LOOT_DISABLE=1` switches it off on that PC: the host cannot offer it, Continue of a Shared Loot
  save is disabled, and a client refuses a host's Shared Loot offer (Ready stays disabled); each hint names the switch.
  Any other value is ignored with a note; `TC_MODULES_DISABLE=1` also switches it off. The player launcher (1.0.3) passes
  `TC_SHARED_LOOT_DISABLE` through and strips `COOP_PROBE` and `TC_QA_SHARED_LOOT` (`TC_.*QA`). The former QA switch
  `TC_QA_SHARED_LOOT` is retired. The audit probe's loot actions and the "Replay old ACK (QA)" control still need
  `COOP_PROBE=1`.
- **Internal names** are set by the mod or the harness, never by a player. **Retired names** are accepted and logged
  `<NAME>=<v> ignored (retired)`.
- **Defaults.** Unset switches leave modules on and experiments off. The player launcher 1.0.3 changes this for every
  player (its launch profiles). It always sets
  `COOP_SYNC_DISABLE_COLORS=1` and `COOP_TWO_PLAYER_COLORS=1`, so part 19 draws no player colours and the lobby colours
  apply. It removes `COOP_SYNC_DISABLE_*` (then sets the one above), `COOP_PROBE*`, `COOP_AUDIT*`, `COOP_QA_*`,
  `COOP_STEAM_INVITE_*`, `COOP_NATURAL_RUNE_*`, `COOP_*_QA`, `COOP_SESSION_RECORD`, every `TC_` name that contains `QA`,
  `TC_PATCH_COUNTERS_DISABLE` and the `DCCM_*` names. All other `TC_*` names reach the game. The test runs set the same
  two colour values on R and on C, so their default arm draws as the players' game does. They also use the R kit's values
  of the base-parity names on both builds (port review 8 risk R15; `offline verification` BaseParity).
- **The Alpha2 test-kit launcher** (`Launch-Coop.ps1`) is another one. It clears every `COOP_SYNC_DISABLE_*` and
  `COOP_PROBE*` name and `COOP_REVIVE_BOUNDARY_DISABLE` and sets only `COOP_TWO_PLAYER_COLORS=1` (migration design 1.6 note;
  `parts/10-Lobby/LobbyColor.cs` header), so a switch set before its block is dropped. Gate G11 measures this launcher
  only, not the player launcher.
- **Wire-relevant switches.** `COOP_SYNC_DISABLE_CINEMATIC_PRESENTATION` and `COOP_SYNC_DISABLE_ELEVATORS` change
  handshake tokens: peers with different values refuse each other, peers with the same value connect.
  Co-op on protocol 113 needs part 19 with WIREEPOCH, WORLD, TRANSFERS and ACTIVATION. So `TC_MODULES_DISABLE`,
  `TC_SYNC_FIXES_DISABLE`, their aliases, `COOP_SYNC_DISABLE_WIREEPOCH`, `_WORLD`, `_TRANSFERS` and `_ACTIVATION` block
  every join on the machine that sets them, even when both players set the same value. Use them for solo checks only.
  That side shows "Co-op is unavailable" with the variable. A host sends the guest a reject in place of WELCOME, so the
  same title appears there. The same happens when part 19 did not start or the combat hooks of `+hitres1` did not
  install. A host learns about the guest only if the
  guest's part 19 is off or did not start, because the last four switches have no token and leave HELLO unchanged.

## All names

Columns: name; kind (`SwitchTable.Describe()`: canonical, alias, inner, innerPrefix, internal, qa, retired); row (module
row 1-31, `all` or `-`); owner part (the Alpha2 part name of the row, `TwinCells` for ModuleHost's own names); the
canonical name an alias stands for; default; when it is read; effect. Order: as `SwitchTable.Describe()` lists them.

| Name | Kind | Row | Owner part | Alias of | Default | Read | Effect |
|---|---|---|---|---|---|---|---|
| `TC_CORPSE_ROTATION_DISABLE` | canonical | 1 | CoopCorpseRotationFix | - | unset | install (ModuleHost) | part 1 installs nothing (no patch, hook, counter or breadcrumb); line "CoopCorpseRotationFix switched off by <VAR>" |
| `COOP_CORPSE_ROTATION_DISABLE` | alias | 1 | CoopCorpseRotationFix | `TC_CORPSE_ROTATION_DISABLE` | unset | install (ModuleHost); the part also reads it | promoted inner name (PLAN 10 M1): switches the module off at install like the canonical name |
| `COOP_PACK_CORPSE_ROTATION_DISABLE` | alias | 1 | CoopCorpseRotationFix | `TC_CORPSE_ROTATION_DISABLE` | unset | install (ModuleHost) | the pack row switch of Alpha2; switches the module off (the R name of the PT3 bisect, D-M1-18) |
| `TC_DEAD_CAMERA_DISABLE` | canonical | 2 | CoopDeadCameraFix | - | unset | install (ModuleHost) | part 2 installs nothing |
| `COOP_SYNC_DISABLE_DEAD_CAMERA` | alias | 2 | CoopDeadCameraFix | `TC_DEAD_CAMERA_DISABLE` | unset | install (ModuleHost); the part also reads it | promoted inner name: switches the module off at install (Alpha2 read it at call time with the transpiler installed) |
| `COOP_PACK_DEAD_CAMERA_DISABLE` | alias | 2 | CoopDeadCameraFix | `TC_DEAD_CAMERA_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off (R name of the PT3 bisect) |
| `TC_DIAG_DISABLE` | canonical | 3 | CoopDiag | - | unset | install (ModuleHost) | part 3 installs nothing |
| `COOP_PACK_DIAG_DISABLE` | alias | 3 | CoopDiag | `TC_DIAG_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_DIAG_DISABLE` | inner | 3 | CoopDiag | - | unset | install (part) | kill switch of CoopDiag: installs nothing |
| `COOP_DIAG_TIMING_DISABLE` | inner | 3 | CoopDiag | - | unset | install (part) | Disables FLUSH, AVATAR, mob core, sampled mob dispatch, send and rebuild timings. Diag still measures frame gaps, GC, JIT and both frame and hero callbacks. |
| `COOP_DIAG_WATCHDOG_DISABLE` | inner | 3 | CoopDiag | - | unset | install (part) | no timer-thread frame-loop watchdog (no STALL lines) |
| `COOP_DIAG_BOSS_DISABLE` | inner | 3 | CoopDiag | - | unset | install (part) | no boss trace while a player is downed |
| `COOP_DIAG_HEARTBEAT_SECONDS` | inner | 3 | CoopDiag | - | 5 (1..60) | install (part) | heartbeat period in seconds |
| `TC_DIALOG_PRESENCE_DISABLE` | canonical | 4 | CoopDialogPresenceFix | - | unset | install (ModuleHost) | part 4 installs nothing |
| `COOP_PACK_DIALOG_PRESENCE_DISABLE` | alias | 4 | CoopDialogPresenceFix | `TC_DIALOG_PRESENCE_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_DIALOG_PRESENCE_DISABLE` | inner | 4 | CoopDialogPresenceFix | - | unset | install (part), tested per call | the frame postfix stays installed and passes through |
| `COOP_DIALOG_PRESENCE_HEADS_DISABLE` | inner | 4 | CoopDialogPresenceFix | - | unset | static (part) | the heads step of dialog presence is skipped |
| `TC_DOWNED_ANCHOR_DISABLE` | canonical | 5 | CoopDownedAnchorFix | - | unset | install (ModuleHost) | part 5 installs nothing |
| `COOP_PACK_DOWNED_ANCHOR_DISABLE` | alias | 5 | CoopDownedAnchorFix | `TC_DOWNED_ANCHOR_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_DOWNED_ANCHOR_DISABLE` | inner | 5 | CoopDownedAnchorFix | - | unset | install (part), tested per call | the anchor prefix and postfix stay installed and pass through (row N1-Pctl needs it) |
| `TC_FLINT_DISABLE` | canonical | 6 | CoopFlintFix | - | unset | install (ModuleHost) | part 6 installs nothing |
| `COOP_PACK_FLINT_DISABLE` | alias | 6 | CoopFlintFix | `TC_FLINT_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_FLINT_GUARD_DISABLE` | inner | 6 | CoopFlintFix | - | unset | install (part), tested per call | the Behemoth hammer prefix stays installed and passes through |
| `TC_FRAME_DISABLE` | canonical | 7 | CoopFrameFix | - | unset | install (ModuleHost) | part 7 installs nothing |
| `COOP_PACK_FRAME_DISABLE` | alias | 7 | CoopFrameFix | `TC_FRAME_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_FRAME_CALLBACK_DISABLE` | inner | 7 | CoopFrameFix | - | unset | install (part) | keeps the framework callback finalization: nothing of sub-feature callback is patched |
| `COOP_FRAME_TINT_DISABLE` | inner | 7 | CoopFrameFix | - | unset | install (part) | Keeps the owner's per-sprite colour hook and the render adapter for mob drawing and QA input timing. |
| `COOP_FRAME_BOSSPART_DISABLE` | inner | 7 | CoopFrameFix | - | unset | install (part) | keeps the per-frame boss-part type test: the bossPart hot path is not installed |
| `COOP_FRAME_AFFECT_DISABLE` | inner | 7 | CoopFrameFix | - | unset | install (part) | keeps the dynamic affect payload builder: the affect hot path is not installed |
| `COOP_FRAME_POSGATE_DISABLE` | inner | 7 | CoopFrameFix | - | unset | install (part) | sends the position line on every hero update: the position gate is not installed |
| `COOP_FRAME_GCROOT_DISABLE` | inner | 7 | CoopFrameFix | - | unset | install (part) | keeps DCCM's GC root table handling: the gcRoot receiver is not registered, the last dead slot SearchRoots leaves is not freed |
| `COOP_FRAME_STATS` | inner | 7 | CoopFrameFix | - | unset (1 = on); test runs use the R kit value on both builds | install (part) | counters every 5 s; every 32nd affect payload is also built by the original and compared |
| `TC_INVENTORY_DISABLE` | canonical | 8 | CoopInventoryFix | - | unset | install (ModuleHost) | part 8 installs nothing |
| `COOP_PACK_INVENTORY_DISABLE` | alias | 8 | CoopInventoryFix | `TC_INVENTORY_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_INVENTORY_SLOTS_DISABLE` | inner | 8 | CoopInventoryFix | - | unset | install (part), tested per call | the three transpiled consumers keep the old slot handling |
| `TC_LOAD_DISABLE` | canonical | 9 | CoopLoadFix | - | unset | install (ModuleHost) | part 9 installs nothing |
| `COOP_PACK_LOAD_DISABLE` | alias | 9 | CoopLoadFix | `TC_LOAD_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_LOAD_CHAIN_DISABLE` | inner | 9 | CoopLoadFix | - | unset | install (part) | keeps the framework hook dispatch (the chain is rebuilt on every call): HookEntry is not patched |
| `COOP_LOAD_CHAIN_SHADOW` | inner | 9 | CoopLoadFix | - | unset (QA value: all) | install (part) | QA: compares the cached chain with a freshly built one on every call |
| `COOP_LOAD_STATS` | inner | 9 | CoopLoadFix | - | unset (1 = on) | install (part) | counters every 5 s |
| `TC_LOBBY_DISABLE` | canonical | 10 | CoopLobby | - | unset | install (ModuleHost) | part 10 installs nothing |
| `COOP_PACK_LOBBY_DISABLE` | alias | 10 | CoopLobby | `TC_LOBBY_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_LOBBY_DISABLE` | inner | 10 | CoopLobby | - | unset | install (part) | all five lobby sub-parts off (UI, pages, CAP, REFRESH, COLOR) |
| `COOP_LOBBY_UI_DISABLE` | inner | 10 | CoopLobby | - | unset | install (part) | lobby sub-part UI off (and with it the pages step) |
| `COOP_LOBBY_CAP_DISABLE` | inner | 10 | CoopLobby | - | unset | install (part) | lobby sub-part CAP (2-player admission) off; REFRESH is not installed either |
| `COOP_LOBBY_COLOR_DISABLE` | inner | 10 | CoopLobby | - | unset | install (part) | lobby sub-part COLOR off |
| `COOP_LOBBY_PAGES_DISABLE` | inner | 10 | CoopLobby | - | unset | install (part) | the multiplayer pages step inside UI is off |
| `COOP_LOBBY_REFRESH_DISABLE` | inner | 10 | CoopLobby | - | unset | install (part) | lobby sub-part REFRESH off |
| `COOP_LOBBY_VERSION_DISABLE` | inner | 10 | CoopLobby | - | unset | install (ModuleHost note) | accepted and logged "VERSION removed (D-M1-13)": VERSION is not built |
| `COOP_LOBBY_` | innerPrefix | 10 | CoopLobby | - | - | install (part) | prefix: the part builds COOP_LOBBY_<PART>_DISABLE from it |
| `TC_MOB_REGISTRATION_DISABLE` | canonical | 11 | CoopMobRegistrationFix | - | unset | install (ModuleHost) | part 11 installs nothing |
| `COOP_PACK_MOB_REGISTRATION_DISABLE` | alias | 11 | CoopMobRegistrationFix | `TC_MOB_REGISTRATION_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_MOB_REGISTRATION_DISABLE` | inner | 11 | CoopMobRegistrationFix | - | unset | install (part), tested per call | the registration transpiler stays installed; its commit guard keeps the original id >= 0 test |
| `TC_NETWORK_DISABLE` | canonical | 12 | CoopNetworkFixes | - | unset | install (ModuleHost) | part 12 installs nothing |
| `COOP_PACK_NETWORK_DISABLE` | alias | 12 | CoopNetworkFixes | `TC_NETWORK_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_NETWORK_REORDER_DISABLE` | inner | 12 | CoopNetworkFixes | - | unset | install (part), tested per call | the Upsert prefix stays installed and passes through |
| `TC_PERF_DISABLE` | canonical | 13 | CoopPerfFix | - | unset | install (ModuleHost) | part 13 installs nothing |
| `COOP_PACK_PERF_DISABLE` | alias | 13 | CoopPerfFix | `TC_PERF_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_PERF_BOSS_DISABLE` | inner | 13 | CoopPerfFix | - | unset | install (part), tested per call | the boss query memo prefixes stay installed and pass through |
| `COOP_PERF_STATS` | inner | 13 | CoopPerfFix | - | unset (1 = on); test runs use the R kit value on both builds | install (part) | counters every 10 s; every 256th remembered answer is compared with the original |
| `TC_REVIVE_BOUNDARY_DISABLE` | canonical | 14 | CoopReviveFix | - | unset | install (ModuleHost) | part 14 installs nothing (no native hook on Entity.applyAttackResult) |
| `COOP_REVIVE_BOUNDARY_DISABLE` | alias | 14 | CoopReviveFix | `TC_REVIVE_BOUNDARY_DISABLE` | unset | install only (ModuleHost and CoopReviveFix.Initialize) | promoted inner name: switches the module off at install; already an install-time switch in Alpha2 |
| `COOP_PACK_REVIVE_DISABLE` | alias | 14 | CoopReviveFix | `TC_REVIVE_BOUNDARY_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off (R name of the PT3 bisect) |
| `TC_RUNE_DROP_DISABLE` | canonical | 15 | CoopRuneDropFix | - | unset | install (ModuleHost) | part 15 installs nothing |
| `COOP_PACK_RUNE_DROP_DISABLE` | alias | 15 | CoopRuneDropFix | `TC_RUNE_DROP_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_RUNE_DROP_DISABLE` | inner | 15 | CoopRuneDropFix | - | unset | install (part), tested per call | the award transpiler stays installed; the captured drop is handled as in the base mod |
| `TC_SHRINE_DEATH_DISABLE` | canonical | 16 | CoopShrineDeathFix | - | unset | install (ModuleHost) | part 16 installs nothing |
| `COOP_PACK_SHRINE_DEATH_DISABLE` | alias | 16 | CoopShrineDeathFix | `TC_SHRINE_DEATH_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_SHRINE_EARLY_DEATH_DISABLE` | inner | 16 | CoopShrineDeathFix | - | unset | install (part), tested per call | the late shrine death patches stay installed and pass through |
| `TC_SHRINE_DISABLE` | canonical | 17 | CoopShrineFix | - | unset | install (ModuleHost) | part 17 installs nothing (part 16 then fails closed: it requires part 17) |
| `COOP_PACK_SHRINE_DISABLE` | alias | 17 | CoopShrineFix | `TC_SHRINE_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_SHRINE_REPLICA_DISABLE` | inner | 17 | CoopShrineFix | - | unset | install (part), tested per call | the shrine replica patches stay installed and pass through |
| `TC_STEAM_INVITE_DISABLE` | canonical | 18 | CoopSteamInviteFix | - | unset | install (ModuleHost) | part 18 installs nothing (the Steam worker parent patches are not made) |
| `COOP_PACK_STEAM_INVITE_DISABLE` | alias | 18 | CoopSteamInviteFix | `TC_STEAM_INVITE_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_SYNC_DISABLE_STEAM_INVITE_CONNECT_STRING` | inner | 18 | CoopSteamInviteFix | - | unset | static (worker code) | the connect-string Steam invite is off |
| `COOP_STEAM_INVITE_NONCE` | internal | 18 | CoopSteamInviteFix | - | set by the game process for the worker | worker start | internal: the presence nonce the parent passes to the Steam worker process; never a switch |
| `TC_SYNC_FIXES_DISABLE` | canonical | 19 | CoopSyncFixes | - | unset | install (ModuleHost) | part 19 CoopSyncFixes installs nothing. Blocks joining on protocol 113, also when both sides set it (see Wire-relevant switches) |
| `COOP_PACK_SYNC_FIXES_DISABLE` | alias | 19 | CoopSyncFixes | `TC_SYNC_FIXES_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off. Blocks joining like the canonical name |
| `COOP_SYNC_DISABLE_ACTIVATION` | inner | 19 | CoopSyncFixes | - | unset | call (part) | Blocks joining on protocol 113. CSF 13/14: no activation-only world refresh (CoopSyncFixes.Activation.cs:30), and no U2 cinematic hold: the client's incoming mob consume is never held for a cinematic (CoopSyncFixes.Manifest.cs:149, the start line "Cinematic gate: off (COOP_SYNC_DISABLE_ACTIVATION=1) ..."; it wins over COOP_SYNC_DISABLE_CINEGATE) |
| `COOP_SYNC_DISABLE_ATTACKALIAS` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 19: no attack alias in the wire epoch path |
| `COOP_SYNC_DISABLE_BATCH` | inner | 19 | CoopSyncFixes | - | unset | install and call (part) | CSF 6: no batch rebind of interchangeable same-type mobs; with DUPLICATES also set, the registry binder patches are not installed |
| `COOP_SYNC_DISABLE_BRANCHES` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 18 branch salt not installed; part 20 (Opt) also reads it: T1 is not bound |
| `COOP_SYNC_DISABLE_CATCHUP` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 9 catch-up window not installed |
| `COOP_SYNC_DISABLE_CINEGATE` | inner | 19 | CoopSyncFixes | - | unset | install (part), kept in a field | CSF 14: restores the Alpha1 rule: the client's incoming mob consume is held during every cinematic, not only while a level change is in progress (CoopSyncFixes.Manifest.cs:40-44, the start line "Cinematic gate: Alpha1 rule (COOP_SYNC_DISABLE_CINEGATE=1) ..."); COOP_SYNC_DISABLE_ACTIVATION wins over it |
| `COOP_SYNC_DISABLE_CINEMATIC_BRANCH` | inner | 19 | CoopSyncFixes | - | unset | install (part), kept in a field | CSF 28: no U9 branch hide |
| `COOP_SYNC_DISABLE_CINEMATIC_HEADS` | inner | 19 | CoopSyncFixes | - | unset | install (part), kept in a field | CSF 28: no U9 heads |
| `COOP_SYNC_DISABLE_CINEMATIC_PRESENTATION` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 28 cinematic presentation not installed; wire-relevant (handshake token) |
| `COOP_SYNC_DISABLE_COLORS` | inner | 19 | CoopSyncFixes | - | unset; the player launcher 1.0.3 and the test runs set 1 | install (part) | CSF 20 player colours not installed (its body-draw hook); parts 7 and 10 also read it (LobbyColor installs only when it is 1) |
| `COOP_SYNC_DISABLE_CULLED` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 11 culled placement not installed |
| `COOP_SYNC_DISABLE_DEATH` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 3 retained host deaths not installed |
| `COOP_SYNC_DISABLE_DIE_BOUNDARY` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 24: deaths are not held during a transition |
| `COOP_SYNC_DISABLE_DOORS` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 24: door arguments and state not installed |
| `COOP_SYNC_DISABLE_DUPLICATES` | inner | 19 | CoopSyncFixes | - | unset | install and call (part) | CSF 6: no duplicate-twin reset; with BATCH also set, the registry binder patches are not installed |
| `COOP_SYNC_DISABLE_ELEVATOR_DEADBAND` | inner | 19 | CoopSyncFixes | - | unset | install (part), kept in a field | CSF 29: no elevator deadband |
| `COOP_SYNC_DISABLE_ELEVATOR_REQUEST` | inner | 19 | CoopSyncFixes | - | unset (prediction on) | install (part) | CSF 29: a guest's lift waits for the host's answer as before B59; drops the optional +liftreq1 token |
| `COOP_SYNC_DISABLE_ELEVATOR_RIDE` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 29: no U11 RIDE; drops the optional +csfelev2 token |
| `COOP_SYNC_DISABLE_ELEVATORS` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 29 elevators not installed; wire-relevant (handshake token) |
| `COOP_SYNC_DISABLE_ELITE_DEATH` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 25 elite and culled death completion not installed (part 16 then fails closed) |
| `COOP_SYNC_DISABLE_EXACTBIRTH` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 14: no exact-birth map history |
| `COOP_SYNC_DISABLE_EXIT_MEMBERSHIP` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 23 exit membership not installed |
| `COOP_SYNC_DISABLE_HEALTH` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 2 reliable HP merge not installed |
| `COOP_SYNC_DISABLE_HISTORY` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 14: no map history |
| `COOP_SYNC_DISABLE_IDENTITY` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 1 native mob identity not installed |
| `COOP_SYNC_DISABLE_JOIN` | inner | 19 | CoopSyncFixes | - | unset | install and call (part) | CSF 5: late-join patch #37 not installed; READY identity validation skips the join check |
| `COOP_SYNC_DISABLE_LEASE` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 13: no join lease |
| `COOP_SYNC_DISABLE_LIFECYCLE` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 10 lifecycle fence not installed |
| `COOP_SYNC_DISABLE_READY` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 4 READY identity validation not installed |
| `COOP_SYNC_DISABLE_REGISTRYBATCH` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 8 registry batch reservations not installed |
| `COOP_SYNC_DISABLE_RELOAD` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 21 reload guard not installed |
| `COOP_SYNC_DISABLE_REMOTE_WEAPON_SLOT` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 27: the remote weapon is equipped as in the base mod |
| `COOP_SYNC_DISABLE_RETENTION` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 7 death tombstone retention not installed |
| `COOP_SYNC_DISABLE_REVIVE` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 22 living-reviver guard not installed |
| `COOP_SYNC_DISABLE_ROUTE_GENERATED_GRAPH` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 16: no generated route graph and no level counter for a late join |
| `COOP_SYNC_DISABLE_ROUTE_PORTAL` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 16: no portal route progress |
| `COOP_SYNC_DISABLE_SECRET_HISTORY` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 16: no secret family history |
| `COOP_SYNC_DISABLE_SLEEPMOTION` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 12 sleeping-motion stop not installed |
| `COOP_SYNC_DISABLE_SNAPSHOTFENCE` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 15 snapshot fence not installed |
| `COOP_SYNC_DISABLE_TRANSFERS` | inner | 19 | CoopSyncFixes | - | unset | call (part) | CSF 13: no world transfers. Blocks joining on protocol 113 |
| `COOP_SYNC_DISABLE_WEAPON_IDENTITY` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 26 weapon identity not installed |
| `COOP_SYNC_DISABLE_WIREEPOCH` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 19 wire epoch not installed. Blocks joining on protocol 113, with a notice (see Wire-relevant switches) |
| `COOP_SYNC_DISABLE_WORLD` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 13, 14 and 15 world join, manifests and snapshot fence not installed. Blocks joining on protocol 113 |
| `COOP_SYNC_DISABLE_ZLINKS` | inner | 19 | CoopSyncFixes | - | unset | install (part) | CSF 17 z-link restore not installed |
| `COOP_TWO_PLAYER_COLORS` | inner | 19 | CoopSyncFixes | - | unset; both launchers and the test runs set 1 | static (part) | the two-player palette of CSF 20; parts 7 (PlayerTint) and 10 (LobbyColor) follow it |
| `COOP_SYNC_DISABLE_` | innerPrefix | 19 | CoopSyncFixes | - | - | install and call (part) | prefix: CsfSwitches.Off builds the 44 COOP_SYNC_DISABLE_<NAME> names from it |
| `TC_OPT_DISABLE` | canonical | 20 | CoopOpt | - | unset | install (ModuleHost) | part 20 installs nothing |
| `COOP_PACK_OPT_DISABLE` | alias | 20 | CoopOpt | `TC_OPT_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_OPT_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | all three Opt sub-parts off |
| `COOP_OPT_HOST_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | Opt host sub-part off |
| `COOP_OPT_CLIENT_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | Opt client sub-part off |
| `COOP_OPT_MINIMAP_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | Opt minimap sub-part off |
| `COOP_OPT_HOST_A1_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | host item A1 not bound |
| `COOP_OPT_HOST_A3_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | host item A3 not bound |
| `COOP_OPT_HOST_T1_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | host item T1 not bound |
| `COOP_OPT_HOST_T2_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | host item T2 not bound |
| `COOP_OPT_HOST_T3_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | host item T3 not bound |
| `COOP_OPT_MINIMAP_MEMO_DISABLE` | inner | 20 | CoopOpt | - | unset | install (part) | no negative memo in the minimap sub-part |
| `COOP_OPT_SHADOW` | inner | 20 | CoopOpt | - | unset (QA value: all) | install (part) | QA: every call is shadowed by the original, whose result the game gets |
| `COOP_OPT_STATS` | inner | 20 | CoopOpt | - | unset (1 = on) | install (part) | one stats line per sub-part every 5 s |
| `COOP_OPT_` | innerPrefix | 20 | CoopOpt | - | - | install (part) | prefix: OptCore builds COOP_OPT_<HOST, CLIENT, MINIMAP>_DISABLE from it |
| `COOP_OPT_HOST_` | innerPrefix | 20 | CoopOpt | - | - | install (part) | prefix: OptHostRules builds COOP_OPT_HOST_<A1, A3, T1, T2, T3>_DISABLE from it |
| `TC_BOSSOUTRO_DISABLE` | canonical | 21 | CoopBossOutroFix | - | unset | install (ModuleHost) | part 21 installs nothing |
| `COOP_PACK_BOSSOUTRO_DISABLE` | alias | 21 | CoopBossOutroFix | `TC_BOSSOUTRO_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_BOSS_OUTRO_DISABLE` | inner | 21 | CoopBossOutroFix | - | unset | install (part) | kill switch: nothing is patched or hooked |
| `TC_BOSS_TARGET_DISABLE` | canonical | 22 | CoopBossTargetFix | - | unset | install (ModuleHost) | part 22 installs nothing |
| `COOP_PACK_BOSS_TARGET_DISABLE` | alias | 22 | CoopBossTargetFix | `TC_BOSS_TARGET_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_BOSS_TARGET_DISABLE` | inner | 22 | CoopBossTargetFix | - | unset | install (part) | kill switch: nothing is patched |
| `TC_BRANCH_VISIBILITY_DISABLE` | canonical | 23 | CoopBranchVisibilityFix | - | unset | install (ModuleHost) | part 23 installs nothing |
| `COOP_PACK_BRANCH_VISIBILITY_DISABLE` | alias | 23 | CoopBranchVisibilityFix | `TC_BRANCH_VISIBILITY_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_BRANCH_VISIBILITY_DISABLE` | inner | 23 | CoopBranchVisibilityFix | - | unset | install (part), tested per call | the patches stay installed and pass through |
| `COOP_BRANCH_VISIBILITY_MARKER_DISABLE` | inner | 23 | CoopBranchVisibilityFix | - | unset | install (part), tested per call | sub-feature branch-marker passes through |
| `COOP_BRANCH_VISIBILITY_HEAD_DISABLE` | inner | 23 | CoopBranchVisibilityFix | - | unset | install (part), tested per call | sub-feature branch-head passes through |
| `COOP_BRANCH_VISIBILITY_CORPSE_DISABLE` | inner | 23 | CoopBranchVisibilityFix | - | unset | install (part), tested per call | sub-feature branch-corpse passes through |
| `TC_COMBO_DISABLE` | canonical | 24 | CoopComboFix | - | unset | install (ModuleHost) | part 24 installs nothing |
| `COOP_PACK_COMBO_DISABLE` | alias | 24 | CoopComboFix | `TC_COMBO_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_COMBO_DISABLE` | inner | 24 | CoopComboFix | - | unset | install (part) | kill switch: nothing is patched |
| `TC_DEATH_SOUND_DISABLE` | canonical | 25 | CoopDeathSoundFix | - | unset | install (ModuleHost) | part 25 installs nothing |
| `COOP_PACK_DEATH_SOUND_DISABLE` | alias | 25 | CoopDeathSoundFix | `TC_DEATH_SOUND_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_DEATH_SOUND_DISABLE` | inner | 25 | CoopDeathSoundFix | - | unset | install (part) | kill switch: installs nothing |
| `TC_NAMEPLATE_DISABLE` | canonical | 26 | CoopNameplateFix | - | unset | install (ModuleHost) | part 26 installs nothing |
| `COOP_PACK_NAMEPLATE_DISABLE` | alias | 26 | CoopNameplateFix | `TC_NAMEPLATE_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_NAMEPLATE_DISABLE` | inner | 26 | CoopNameplateFix | - | unset | install (part) | kill switch: nothing is patched |
| `COOP_NAMEPLATE_SCALE` | inner | 26 | CoopNameplateFix | - | 0.5 (0.2..1) | install (part) | nickname label scale |
| `COOP_NAMEPLATE_ALPHA` | inner | 26 | CoopNameplateFix | - | 0.65 (0.2..1) | install (part) | nickname label alpha |
| `TC_PAD_DISABLE` | canonical | 27 | CoopPadFix | - | unset | install (ModuleHost) | part 27 installs nothing (and writes no player option) |
| `COOP_PACK_PAD_DISABLE` | alias | 27 | CoopPadFix | `TC_PAD_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_PAD_DISABLE` | inner | 27 | CoopPadFix | - | unset | install (part) | kill switch: nothing is installed (no player option is written) |
| `COOP_PAD_DPAD_DISABLE` | inner | 27 | CoopPadFix | - | unset | install (part) | no D-pad option change (docs/player-settings.md) |
| `COOP_PAD_GLYPHS_DISABLE` | inner | 27 | CoopPadFix | - | unset | install (part) | pad names unchanged (no DualSense glyph name) |
| `COOP_QA_PAD_STATE` | inner | 27 | CoopPadFix | - | unset (QA only) | install (part) | QA (COOP_PROBE=1): names the marker folder under <game>\qa\CoopPadFix\ |
| `TC_PARTY_HUD_DISABLE` | canonical | 28 | CoopPartyHud | - | unset | install (ModuleHost) | part 28 installs nothing |
| `COOP_PACK_PARTY_HUD_DISABLE` | alias | 28 | CoopPartyHud | `TC_PARTY_HUD_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_PARTY_HUD_DISABLE` | inner | 28 | CoopPartyHud | - | unset | install (part) | kill switch: nothing is patched (the base mod plate, no CPHUD1 wire) |
| `TC_REVIVE_COST_DISABLE` | canonical | 29 | CoopReviveCostFix | - | unset | install (ModuleHost) | part 29 installs nothing |
| `COOP_PACK_REVIVE_COST_DISABLE` | alias | 29 | CoopReviveCostFix | `TC_REVIVE_COST_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_REVIVE_COST_DISABLE` | inner | 29 | CoopReviveCostFix | - | unset | install (part) | kill switch: nothing is verified or patched |
| `TC_TRANSITION_GATE_DISABLE` | canonical | 30 | CoopTransitionGate | - | unset | install (ModuleHost) | part 30 installs nothing |
| `COOP_PACK_TRANSITION_GATE_DISABLE` | alias | 30 | CoopTransitionGate | `TC_TRANSITION_GATE_DISABLE` | unset | install (ModuleHost) | pack row switch; switches the module off |
| `COOP_TRANSITION_GATE_DISABLE` | inner | 30 | CoopTransitionGate | - | unset | install (part), tested per call | the hooks stay and pass through (CPTG1 is still consumed) |
| `TC_GUIDE_DISABLE` | canonical | 31 | CoopGuide | - | unset | install (ModuleHost) | skips installing the first-room guide |
| `TC_MODULES_DISABLE` | canonical | all | TwinCells | - | unset | install (ModuleHost) | no module installs; line "all modules switched off by <VAR>". Blocks joining on protocol 113, also when both sides set it (see Wire-relevant switches) |
| `COOP_PACK_DISABLE` | alias | all | TwinCells | `TC_MODULES_DISABLE` | unset | install (ModuleHost) | the pack switch of Alpha2; switches all modules off. Blocks joining like the canonical name |
| `TC_QA_MODULE_FAIL_AFTER` | qa | - | TwinCells | - | unset (QA only) | install (ModuleHost), only with COOP_PROBE=1 | QA: the named module (Alpha2 part name) fails after its install and is rolled back |
| `COOP_QA_PACK_FAIL_AFTER` | qa | - | TwinCells | `TC_QA_MODULE_FAIL_AFTER` | unset (QA only) | install (ModuleHost), only with COOP_PROBE=1 | the pack QA name; the canonical name wins when both are set and differ |
| `TC_QA_FAULT` | qa | - | TwinCells | - | unset (QA only) | install (ModuleHost), only with COOP_PROBE=1 | QA: <Part>@frame, <Part>@gameinit or <Part>@gate:<gate> injects one fault there |
| `TC_QA_STALL` | qa | - | TwinCells | - | unset (QA only) | install (ModuleHost), only with COOP_PROBE=1 | QA: <step>:<ms> sleeps once, at the first mark of that breadcrumb step (13 steps, 1..300000 ms) |
| `COOP_QA_RX_DROP` | qa | - | TwinCells | - | unset (QA only) | install (ModuleHost), only with COOP_PROBE=1 | Drop 1..100 percent of poses, `MOTIONEDGE`, `MOBMOVE2` and `INTERELEVSTATE` at ingress, or use `burst` for lines 50–52 of each 100. Each connection counts poses separately from the other three kinds. Both transports exempt `PING`, `MOBDRAW`, `ANIM`, `HEADANIM` and all reliable traffic, including `MOBANIM2`. |
| `COOP_PROBE` | internal | - | TwinCells | - | unset (QA runs set 1) | ModuleHost install and static initialization of ModEntry and Partner | Enables QA switches, input and spectate measurements and the detailed level load log. Input timing requires Diag and Frame. |
| `TC_PATCH_COUNTERS_DISABLE` | canonical | - | TwinCells | - | unset | install (ModuleHost) | the per-patch counters do not count (performance escape). The player launcher 1.0.3 removes this name before the game starts, so it acts only on a start without that launcher |
| `TC_DIFFICULTY_DISABLE` | canonical | - | TwinCells | - | unset | install (ModuleHost) | use player-count HP scaling and vanilla damage |
| `TC_SHARED_LOOT_DISABLE` | canonical | - | TwinCells | - | unset (Shared Loot beta offered) | install (ModuleHost) | kill switch of the Shared Loot beta on this PC: the PAIR host cannot offer it, Continue of a Shared Loot save is disabled, a host's Shared Loot offer is refused; hints name the switch |
| `TC_RX_ADAPTIVE_DRAIN` | inner | - | TwinCells | - | unset (off) | SwitchTable.Receive initialization | Set to 1 to extend the [receive budget](#receive-budget) for old reliable messages. |
| `TC_RX_FENCE_LOOP` | inner | - | TwinCells | - | unset (off) | SwitchTable.Receive initialization | Set to 1 to retry a blocked Shared Loot [receive pass](#receive-budget) after mob consumption. |
| `TC_RX_DECODE_OUTSIDE_LOCK` | inner | - | TwinCells | - | unset (off) | SwitchTable.Receive initialization | Set to 1 to test [reader-thread mob decoding](#reader-thread-mob-decoding) before taking the receive lock. |
| `TC_REMOTE_WEAPON_FTIME` | inner | - | TwinCells | - | unset (off) | SwitchTable.Partner initialization | Set to 1 to step remote weapons using changes in the live level's `ftime` clock. |
| `TC_PLAYOUT_VARIANT` | inner | - | TwinCells | - | A | PositionHistory initialization | Choose [partner playout](#partner-playout) A, B or C. Any other value, also a lower-case letter, selects A. |
| `TC_PRESENCE_FRAME_CLOCK` | inner | - | TwinCells | - | unset (off) | SwitchTable.Partner initialization | Only `1` selects the frame-start timestamp for [partner playout](#partner-playout). |
| `TC_HELD_HIT_MAX_MS` | inner | - | TwinCells | - | unset (off) | SwitchTable.Combat initialization | Limit the [guest hit lifetime](#guest-hit-lifetime) to 1,000 ms with `1` or enter a millisecond value greater than 1. |
| `TC_MOB_PREDICTION_DISABLE` | inner | - | TwinCells | - | unset (prediction on) | SwitchTable.MobPrediction initialization | Set to 1 for the pre-B21 apply-time and velocity rules. Overrides the host clock experiment. |
| `TC_MOB_HOST_CLOCK` | inner | - | TwinCells | - | unset (off) | SwitchTable.MobPrediction initialization | Set to 1 to estimate excess transit from the host's existing mob timestamps. |
| `TC_MOB_FLYER_ALPHA` | inner | - | TwinCells | - | unset (off) | SwitchTable.MobPrediction initialization | Set to 1 to test a minimum smoothing alpha of 0.65 for ordinary flying mobs on the guest. |
| `TC_MOB_TOMBSTONE_DIET` | inner | - | TwinCells | - | unset (off) | SwitchTable.TombstoneDiet initialization | Set to 1 to test [three resends](#host-death-resends) for non-retained deaths on the host. |
| `TC_MOB_KILL_PENDING` | inner | - | TwinCells | - | unset (on) | SwitchTable.KillPending initialization | Set to 0 to keep a [killed enemy](#guest-killing-blows) visible until the host confirms its death. Any other value leaves it on. |
| `TC_STEAM_POSE_LATEST_WINS` | inner | - | TwinCells | - | unset (off) | SwitchTable.SteamPose initialization | Set to 1 before launch to replace a queued Steam pose for the same peer, channel, actor, level, slot, world and segment. Any non-pose ends the search. Applies to both bridges. The peer counts each replaced pose as LINK `lost`. [Subtract](log-grammar.md#pose-replacement-and-sdk-waits) STEAM `superseded`. |
| `TC_SEND_COALESCE` | inner | - | TwinCells | - | unset (off) | SwitchTable.SendCoalesce initialization | Set to 1 before startup to [combine outgoing lines](#combining-outgoing-lines) per peer and frame on TCP and Steam. |
| `COOP_PACK_SHARED_PROXY_DISABLE` | retired | - | TwinCells | - | - | install (ModuleHost note) | retired: logged "ignored (retired)" |
| `COOP_QA_OPT_T3_SYMBOLIC` | retired | - | TwinCells | - | - | install (ModuleHost note) | retired: logged "ignored (retired)" |
| `TC_QA_SHARED_LOOT` | retired | - | TwinCells | - | - | install (ModuleHost note) | retired in M2 BETA1 B4 (the COOP_PROBE preview of Shared Loot): logged "ignored (retired)"; the mode is a player beta |
| `COOP_COMBO_PARTB_DISABLE` | retired | - | TwinCells | - | - | install (ModuleHost note) | retired in NET13 B56, which deleted Part B of part 24: logged "ignored (retired)" |

## First-room guide

Part 31 installs by default. Options > Multiplayer settings includes **Guide in the first room**
(default on) and **Show the guide again**. Switching the first setting off suppresses the
guide. The second clears the local manual-slot marker and the current pair's local
greeting marker. When no pair is connected, it clears the greeting markers for all
local pairs. Confirmation appears after the reset succeeds. Set `TC_GUIDE_DISABLE=1` before startup to skip
the part entirely, including its hooks and Options controls.

## DualSense feedback

Part 27 reads these settings at startup. The game's Vibrations option also controls motor output.

| Name | Default | Effect |
|---|---|---|
| `TC_DUALSENSE_DISABLE` | unset | Set to 1 to skip installing DualSense feedback. |
| `TC_DUALSENSE_TRIGGER_STRENGTH` | 4 | Choose 1–8 for ready skills. |
| `TC_DUALSENSE_VIBRATION_STRENGTH` | 100 | Choose 0–100 percent. Zero disables custom motor output. |
| `TC_DUALSENSE_XBOX_RUMBLE` | unset | Set to 1 to enable motor feedback on an identified physical Xbox pad with rumble. |
| `TC_DUALSENSE_HAPTICS` | auto | Select auto, hd or motors. Motor mode silences the HD-only cues. |
| `TC_DUALSENSE_MOVEMENT` | 1 | Set to 0 to mute movement and surface cues. |
| `TC_DUALSENSE_ENVIRONMENT` | 1 | Set to 0 to mute doors, lifts, chests and traps. |
| `TC_DUALSENSE_COMBAT` | 1 | Set to 0 to mute catalogue combat and skill cues. |
| `TC_DUALSENSE_STATES` | 1 | Set to 0 to mute flask and status cues. |
| `TC_DUALSENSE_WORLD` | 1 | Set to 0 to mute pickups, bosses, weather, trade and the opening scene. |
| `TC_DUALSENSE_COOP` | 1 | Set to 0 to mute the partner-down signal and rescue feedback. |
| `TC_DUALSENSE_WARNINGS` | 0 | Set to 1 to subscribe to aimed Archer and Runner wind-ups on HD. |
| `TC_DUALSENSE_SOUND_HAPTICS` | 1 | Set to 0 to use synthesis for catalogue cues. |
| `TC_DUALSENSE_SOUND_STEPS` | 1 | Set to 0 to mute step sounds in haptics. |
| `TC_DUALSENSE_SOUND_LAND` | 1 | Set to 0 to mute landing sounds in haptics. |
| `TC_DUALSENSE_SOUND_HITS` | 1 | Set to 0 to mute hit sounds in haptics. |
| `TC_DUALSENSE_SOUND_EXPLOSIONS` | 1 | Set to 0 to mute explosion sounds in haptics. |
| `TC_DUALSENSE_SOUND_OFFSET_MS` | 0 | Adjust onset trim by −100 to +100 ms. |

VERIFIED in `src/Platform/Haptics/MotionHaptics.cs` (MotionSettings), `SoundBank.cs` (SoundSettings),
`parts/27-Pad/DualSenseHooks.cs` (InstallFeedbackHooks) and `DualSenseWarnings.cs` (Aim).

## Partner camera, body and weapon replay

These independent M2 settings are read once when `SwitchTable.Partner` initializes. Set them before startup.
Only the exact value `1` enables an experiment. All default to off.

| Name | Default | Effect |
|---|---|---|
| `TC_SPECTATE_FOLLOW` | unset | Follow a detached, invisible camera target placed at the partner sprite each frame. Keep the gameplay body at its network pose. |
| `TC_PARTNER_BODY_PHYSICS_DISABLE` | unset | Disable gravity, weight, repelling and entity touch on a posed partner body. Keep its collision mode, team and targeting. Restore the original values on leaving the pose. |

Use `COOP_PROBE=1` to collect the [spectate histogram](log-grammar.md#spectate-steps)
for the baseline and compare it only with `TC_SPECTATE_FOLLOW` or
`TC_PARTNER_BODY_PHYSICS_DISABLE`. Weapon stepping has no effect on sampling.

Keep `TC_REMOTE_WEAPON_FTIME` off until the paired melee, bow and shield runs at 60 and 144 fps
show a frame-rate dependency from prepare to ready. Record B05 FTIME for both seats.
When enabled, replay runs at most two steps per hero update and discards excess whole steps.
The accumulator resets on the first sample, a level change, weapon rebuild or disposal,
clock rewind or an invalid clock. Stepping resumes with one step. Cooldowns still use
`tmod` each frame. Bow recovery uses only the post step.

### Partner playout

Set these receiver options before startup. Both are read once and leave the 30 Hz sender and reader timestamps unchanged.

* `A` keeps the two-bucket peak and the 12 ms fast-X threshold.
* `B` targets the rolling 90th percentile of excess delay over the last second. Late arrivals can
  raise the reserve immediately. Excess reserve drains over about 300 ms. The presenter starts
  following witnessed horizontal motion below 10 ms of jitter and stops above 14 ms. A stop of
  the partner keeps this state. A cut, pin, knockdown or turn clears it.
* `C` reduces lead by one send period, floored at zero. This adds about 33.3 ms of cursor delay
  on clean links. A horizontal dash can travel a full cell between poses. Without a fast-X cue,
  the sprite then previews part of the received segment to keep within the one-cell budget.
  Body animations wait for the same delayed cursor.

By default the ordinary, cinematic, revive and elevator presenters read the live clock. Use
`TC_PRESENCE_FRAME_CLOCK=1` to sample all four at the same Boot timestamp. Test this option
when the [PLAYOUT histogram](log-grammar.md#performance-counters) reports a p95 above 2,000 µs.

## Guest mob prediction

Leave both names unset for local queue age. For the A/B control set
`TC_MOB_PREDICTION_DISABLE=1` before launch. The guest uses reader timestamps
for MOVE and STATE. The total lookahead stays within 1.5 units
of level time for ground mobs and bosses, or 4 for other flyers. Placements,
landing recovery and world cuts discard queued age.

Test `TC_MOB_HOST_CLOCK=1` separately. The lowest observed clock offset over
about two seconds gives a baseline for excess transit. A constant one-way
delay is indistinguishable from clock offset. A host-only hit-stop, slow
motion or hitch raises the estimate, which falls back by at most 0.5 units
per second once the two-second window has passed, so log the host FTIME rate
during combat. Recheck B05 FTIME rate and dxUnit on both seats before
interpreting clean and delayed runs.

## Guest flyer correction

Leave `TC_MOB_FLYER_ALPHA` unset for the existing `MobsInterpolationQuality`
on both axes. With `TC_MOB_FLYER_ALPHA=1` the guest uses the larger of that
value and 0.65 for non-boss flyers. This leaves saved settings, grounded
movement, placement thresholds and the prediction horizon unchanged.
For the combat A/B, restart between runs and keep both clock settings fixed.

## Host death resends

The host sends `MOBDIE` immediately. With `TC_MOB_TOMBSTONE_DIET=1`, a non-retained
ordinary death gets three resends at +8, +40 and +120 units of level time (`ftime`). Only the
first resend carries a zero-life state row. Bosses and their encounter parts keep
the old schedule. [Guest counters](log-grammar.md#guest-death-receipts) run in both modes.

By default, part 19 marks **every** host death for retention before the first flush.
Retained deaths keep their existing retries across the full lifetime even with this
switch enabled. Keep retention enabled for the mid-level join check.

For a non-retained A/B test, set `COOP_SYNC_DISABLE_RETENTION=1` on the host in
**both** runs after the launcher clears `COOP_SYNC_DISABLE_*` and before the mod
starts. Leave `TC_MOB_TOMBSTONE_DIET` unset for the control, then restart with it
set to `1`. The launcher passes this switch through and the mod reads it once.

## Guest killing blows

On by default since B56. Restart the guest with `TC_MOB_KILL_PENDING=0` for the control run. After a lethal
strike the guest holds an ordinary enemy at 1 HP, stops its body, plays one blood burst, hides body and bar
and stops targeting it. An elite only waits at 1 HP and stays visible. Neither can hurt the local hero or
start an attack until the host answers. The host still controls death, rewards and loot.

The guest remembers the first lethal strike. `MOBDIE` completes the kill. The enemy comes back when the host's
answer to that strike or a later one, or its loss, leaves HP after the guest's still unanswered damage.
Otherwise the oldest unanswered strike decides. A state or a hit of the other player never brings it back. It
only refreshes the HP that the enemy would come back with.

The timeout is three times the fresh LINK RTT p95, at least 1,000 ms and at most 3,000 ms, and 1,000 ms without
a sample. The answer is reliable, so it only covers a lost line. The [HP ledger](design/combat-authority.md#guest)
of unanswered strikes uses the same rule and is always on.

With `0` the HP ledger still holds a killed enemy at 1 HP until that timeout or until the host answers. The enemy
keeps its bar and body, can be targeted and can hurt the guest.

## Combining outgoing lines

Only `TC_SEND_COALESCE=1` enables batching. Restart with the variable unset
to restore the original send path. The launcher passes the value through.
Batching starts after the late frame receiver is registered. Transports with
no frame pump keep sending directly.

The host and guest each group reliable and realtime lines separately for each peer.
They flush after the frame's senders run, or earlier if the next line would exceed
the batch limit. On Steam, the mod caps realtime batches at 1,100 bytes and
reliable batches at 16 KiB. On TCP, it caps both at 8 KiB. A valid larger
record travels alone. When the TCP writer is busy, realtime batches wait in the
buffer the unbatched path uses and leave with the write that frees the socket.
That buffer holds four batches and 16 KiB, and evicts the oldest first.

Handshake, control, disconnect, restart and pair traffic goes out immediately,
after everything the same peer is still owed. So do tracked sends, dedicated
poses and a final BYE or KICK, on TCP and on Steam. A TCP pose behind the frame's
own packet is parked and written right after it, without a second offer. If no
frame ends for 100 ms, for example during a blocking level load, the keep-alive
loop empties the pending batches.

A mob epoch change, a room or world cut and a pending restart do not drop a
waiting line. Without batching it would already be on the wire. Only a retired
peer, a finished session or a changed PAIR admission discards one. Batched sends
complete normally in every case, as direct sends do.
The switch stays off until a live comparison of both settings.
Use the same scene and frame rate to compare `sentPackets` with `sentLines` in
both modes. Check latency and Shared Loot ordering before enabling by default.

## Reader-thread mob decoding

Set `TC_RX_DECODE_OUTSIDE_LOCK=1` before startup to test B50. It works on protocol 113.
The TCP or Steam reader decodes stamped mob payloads before taking `NetNode._sync`.
MOBMOVE2 still replaces the latest move. Reliable records keep their FIFO position
and Shared Loot barriers. The receiver checks the current ticket, sender, generation
and floor under the same lock used to enqueue the records. MOBREG retains its
separate registry check and boss prerequisite handling.

Leave this off pending B06. Compare `rxcontention` over equal five-second windows
in both roles and check receive order before changing the default.

## Receive budget

The default network drain stops at 64 callbacks or 1 ms. Set `TC_RX_ADAPTIVE_DRAIN=1`
before startup to test catch-up when a reliable queue head predates the previous
drain start. The limit then rises to 256 callbacks or 4 ms total, including the
first slice. Each extra turn checks the age again. A callback already in progress
can finish. The Shared Loot fence still applies.

`SwitchTable.Receive` reads this setting once. It defaults to off. Enable it only
for comparisons when [the receive counters](log-grammar.md#receive-and-link-counters)
show a backlog across frames.

With `TC_RX_FENCE_LOOP=1`, a pass that ends at a Shared Loot fence with work
pending can retry after the hero and mob consumers return. The early drain and
up to two retries share 1 ms of receive time per frame. An in-progress callback
can finish. Retries use the normal ordered queue, stop at transition markers and
never start adaptive catch-up. If the early drain spent 1 ms there is no retry.

This setting is read once and defaults to off. Leave it off pending B06/M-COUNT.
Compare `rxfencemsP95` on both seats and verify M-SL before changing the default.

## Guest hit lifetime

`TC_HELD_HIT_MAX_MS` limits how long a guest hit can wait for a binding or an open
wire ticket. Leave it unset until the M-COMBAT hold ages are reviewed. The
default keeps the existing 15,000 ms deadline. Set `1` for the 1,000 ms trial or
specify an integer in milliseconds greater than 1. For example, `1250` keeps a
hit at 1,250 ms and expires it at 1,251 ms. The original deadline always applies.
Zero, negative, malformed and out-of-range Int32 values leave the trial off.

A held hit predicts nothing. The enemy keeps its HP until the host has answered.

`SwitchTable.Combat` reads this setting once. Set it before startup.
See [combat counters](log-grammar.md#combat-counters).
