# Protocol changelog

Every change to a line format or Steam lobby key against DeadCellsMultiplayerMod 0.5.1 (commit 57af5cf, protocol 19)
is recorded here (project plan section 5.6). The handshake selects the compatible protocol revision.

## Beta 1.3, protocol 113

- B54 changes the protocol number for HELLO, WELCOME, launch and both Steam metadata
  pairs. Both seats must update together. The existing incompatibility notice applies
  to 112, even with an identical build string. Earlier 113 test builds had no name of their own. Beta 1.3
  identifies itself as `TwinCells-0.5.3-beta.1`.
- PAIR keeps the `.loot6` Shared Loot format, including `LOOT_FENCE|scope|` and
  `QUARANTINE`. Save and ledger formats are unchanged.
- The live PAIR proof uses `TwinCells/pair/113`. A 112 proof is refused before a store
  opens. The persistent pair key keeps its `TwinCells/pair/v1` domain.
- Run endings use the existing records. An ending in Pair progress opens `PAIR_HOLD` like a
  restart. The `RESTART|begin` that follows an ending carries a new run seed, and a
  `RUNCOMMIT` of the same launch identity may repeat it. A seat whose PAIR exchange has
  stopped still sends `PAIR_EXIT` on its return to the lobby. A guest without a world of a
  finished run answers its `PAIR_ASK` with the profile of the last common save.
- A host without its wire core (part 19 off or not started) sends
  `WELCOME|0|CO-OP CORE OFF ON HOST [tc-core-off]<capabilities>` in place of WELCOME, the
  lobby-full reject form. Guests on 113 show the cause.
- The host announces a per-connection, per-transfer `CSFTICKET` before FINISH.
  `MOBEPOCH|<16 lowercase hex digits>|` replaces the repeated ticket fields.
- Reliable `MOBSTATE2` requires binary v4 in canonical Base64. Coordinates use
  sixteenths of a pixel. Level time and velocities use 1/1024 units. See the
  [wire contract](protocol-113.md#state-codec).
- Both peers send unicast `ECHO` and `ECHOR` on the unreliable class. LINK reports
  RTT on the sender's clock. B17 and B48 use a recent p95 for presentation only.
- EXT113 lets HELLO and WELCOME end in extension tokens in a fixed order. See the
  [extension tail](protocol-113.md#extension-tail-ext113).
- B55 adds the required token `+move2`. An earlier 113 development build is refused in
  either role. Mob movement is binary `MOBMOVE2` on the unreliable class. Reliable
  `MOBANIM2` lines name its animations per ticket. The host does not send the text
  `MOBMOVE` any more and a live guest does not take it. Animation speeds have
  thousandths in both `MOBANIM2` and `MOBSTATE2`. See
  [MOBMOVE2](protocol-113.md#b55--mobmove2-and-animation-dictionary).
- B56 adds the required token `+hitres1`, which needs `+move2`. `MOBEVENT` now carries one event per entry. A guest
  strike is `hit2` with a number, the finished damage, native tags, damage type, breach and side, and never an HP
  value. The host repeats it through the native hit path and answers every strike with one `hitres`: actor, number,
  outcome, applied damage, HP and host time. It reports its own damage with the same record. `hit|`, `die` and
  `MOBHIT` are refused on a live link, and so is a line in the wrong direction. The fields for knockback and crowd
  control exist and stay zero until B57 and B58. The `CCMB1` lines and `COOP_COMBO_PARTB_DISABLE` are gone. See
  [strikes and verdicts](protocol-113.md#b56--guest-strikes-and-host-verdicts).
- B57 adds the required token `+recoil1`, which needs `+hitres1`. The guest fills `kx,ky` of `hit2` with the bumps of its
  weapon and may send a strike with damage 0 for a bump alone. Tag bits 0, 1, 6, 10, 11 and 15 to 28 now describe a
  throw against a wall or another enemy: which one, its value, its duration and its order with the bump. Bit 2 marks a push with damage 0
  that the host refuses together with the strike before it. `t` of `hitres`
  is the host's clock at its last fixed step before the strike. See
  [knockback](protocol-113.md#b57--knockback-as-motion).
- B58 adds the required token `+cc1`, which needs `+recoil1`. The guest fills `stun,freeze,root,stone` of `hit2` with what its
  weapon, shield, grenade or root trap did to the enemy, in milliseconds up to 10,000 and before any resistance. A strike with
  damage 0 may carry them alone. The host applies them natively after the damage and the push. No line changes its shape and no
  verdict reports them. The enemies behind a door that the guest has smashed get such a strike each, and an `INTERDOOR` line no longer
  lets the door push or stun anybody. GAMEFIXB lets the same fields act on bosses and encounter parts, with their own resistance, and sends the
  push of a kick that the enemy has blocked as a strike with damage 0. Not carried in 1.3: what powers, mutations, areas or a kill
  do without a strike of their own (the pull of the grappling hook power, bubble shield, decoy, Homunculus, explosions of ice on
  a kill), slow, shock, oil and time effects. See [crowd control](protocol-113.md#b58--guest-crowd-control).
- B59 advertises the optional `+liftreq1` after the existing suffixes. When both sides have
  it, the host answers each `CSFEL1` ACT. The requester's copies of STATE carry its
  `Request` from the first moving tuple through the first stop, every other copy zero.
  A refusal is the new host to guest kind `NACK`. ACT, STATE and NACK must then use the
  exact key order and number text. The host's pose check for an ACT also accepts a guest whose
  own start has carried it along the shaft. SUB, ACK, RIDE and `V=1` are unchanged. Without the
  token on both sides the lines and their handling are those of `+csfelev1`. See the
  [lift activation echo](protocol-113.md#b59--lift-activation-echo).
- NET13 AUD4 adds the optional JSON number `LevelCounter` to the `CSFJLEVEL` header of a late join. It is the
  host's `GameData.uniq` before it generated the floor. The guest counts levels from there, so the Challenge rift and
  later floors get the host's seeds. A header with `CheckpointLayout` can now also name a side room or a rift of the
  restored floor. It then has no route version.
- LOOTA adds five Shared Loot lines for players in different rooms of one floor. They use
  the ordered reliable LOOT stream and name the attempt (`coop.restart`), not a loot scope:
  `LOOT_ROOM|attempt|level|room|ask`, `LOOT_GONE|occurrence`, `LOOT_SPENT|attempt|level|room|chest`,
  `LOOT_SHARE|attempt|cells|bonusCells` and `LOOT_BACK|attempt|offer`. An earlier 113 test
  build ignores them. The `.loot6` records, the ledger and the save format are unchanged. A guest whose
  loot world is closed answers a `LOOT_GRANT` he has not used with `LOOT_DONE` `none`.
  See the design decisions on rooms of one floor.
- GAMEFIXC adds loot kind 5 to `LOOT_SPAWN` and `LOOT_OFFER`: a gem item, with an item image like
  equipment and a money credit like a coin. `LOOT_SPENT` also names the fixtures `N` (nugget),
  `W` and `H` (wall and floor with a gem), `K` (cursed chest), `G` and `F` (gold pile and camp fire, with `Q` and
  the hits they have left) and `J` (gem item, with `Q` and its kind) next to the chest `C`, each with its cell. Three
  lines are new. All of them use the ordered reliable LOOT stream and the attempt:
  - `LOOT_BREAK|attempt|level|room|fixture`, guest to host: his copy broke, the host's copy pays for both. `QB`
    after a wall or a floor means that he wears BetterSecrets. He repeats the line when the host enters that room,
    until a `LOOT_SPENT` names the fixture.
  - `LOOT_BANK|attempt|revision|balance|hostGain|peerGain|hostDebit|peerDebit`, host to guest while they
    stand in different rooms. The fields are those of `LOOT_WALLET`.
  - `LOOT_PURSE|attempt|number|amount`, guest to host at that time. Amount 0 is a `LOOT_GAIN` total,
    otherwise the numbered purchase of a `LOOT_SPEND`.

  An earlier 113 test build ignores the new lines and switches Shared Loot off at a loot kind it
  does not know. The save format is unchanged.
  See the design decisions on money on the floor.
- STORYA adds three entries to the host's `RUNEPROG` list. They are the host's story, not
  unlocks, and choose the scene that a guest plays instead of his own save:
  `@kickback=1` when the next visit to the Time Keeper ends the host's run (King and Collector
  killed, not kicked back yet, King outfit locked), `@collectormet=1` when the host has met the
  Collector, `@tickpriest=1` when he has met the Tick Priest. Otherwise the value is 0.
- STORYA adds events of the host's own scenes to `BOSSCINE`: `BOSSCINE|<level or ->|<event>`.
  - `@run-ending`: a scene starts that ends the run (King, Queen, Dracula and Collector endings,
    kick-back, homunculus exits). The guest shows a message and starts nothing.
  - `@story-ending`: the same for the Collector ending in the King outfit, which ends on the
    title screen.
  - `@clock-tower`: the glitch in the Prisoners' Quarters takes the host to the Clock Room. The
    guest goes there too. No `EXITCOMMIT` belongs to this trip.
  - `@boss-intro` and `@boss-intro-end`: the host's boss scene starts and ends. The guest shows a
    message while he waits for it.
  - `@save-held` (XFIX2B): the answer to `LOOT_DEPART` while a scene, a dialog or a popup is open on
    the host. The game saves no world then, so no `LOOT_SAVED` follows. The guest stays in the run and
    reads why. If he has read it before and quits again, he leaves without a save. An earlier 113 test
    build ignores the event and leaves without a save after its 5 s limit.
- XFIX2B: a guest whose quit ends because one of the two has walked through a door stays in the run as
  well. The host therefore takes a `LOOT_DEPART` with a higher number than the last one as a new quit.
- LIFTA keeps every format. For the bank and castle lifts `INTERELEV` is sent once per ride, and its
  point names the end of the ride instead of the current platform. `INTERELEVSTATE` is not sent for
  them, and one that arrives is ignored. For an ordinary lift an ACT can also come without a press,
  from a guest who stands at the other end of the shaft after the host was in another room. The host
  answers it like any other. See
  [separated players, bank and castle lifts](protocol-113.md#lifta--separated-players-bank-and-castle-lifts).
- No format change: `KICK` and `BYE` now end every session that is left on purpose, and a Steam
  host answers a guest it has dropped with `KICK`. See
  [the end of a session](protocol-113.md#end-of-a-session).
- PAIR records keep their format. A guest who gets PAIR_ASK for a floor he has not
  reached yet answers when his hero stands on it, at most 90 s later. PAIR_HERO also
  goes out while no transfer window is open. The owner of the save cannot pull the
  record then, but he learns which save the partner can confirm.
- The door transfer window is gone. It never opened in the game: `Hero.clean` detaches
  the hero before the departing level is disposed. A pair save is transferred in the
  lobby and inside a restart hold only.
- Local pair files (never exchanged, ignored by Beta 1.2): `ANSWERED`,
  `local-confirmation-1.json`, `local-confirmation-2.json`, `local-departure.json`
  and `refused-load`. HEAD, generations, drafts, WAITING, PREVIOUS and
  `local-confirmation.json` keep their format.
  SAVES2: `local-departure.json` can also hold the hero of one Shared Loot cut (`Cut`), for a guest who left
  before `PAIR_ASK`. Two interrupted loads of a verified save count like two refusals in `refused-load` and
  no longer reject it. The other PC counts such a load too, when the connection ends before the partner stands in
  the world. `refused-load` then ends with an `i`, which an older build reads as no refusal at all.
- XFIXB adds the optional token `+rooms1` and the reliable line `CSFROOM`. While the host is announced in another room of
  the floor, the guest owns the ordinary enemies of his room, and the two tell each other which of them are dead or wounded.
  XFIX2A: the host's answer also names the living ones with their maximum. The format is the same.
  See [the contract](protocol-113.md#xfixb--enemies-of-a-room-without-the-host).
- GAMEFIXD adds two optional tokens and two reliable lines from the host to a guest. `CSFJWAIT` (`+joinwait1`) says that the
  host cannot serve a world join yet, so its 120 s start again. `RUNCLOCK` (`+runclock1`) carries the host's run time and his
  table of floor times. `INTERPORTAL` keeps its format, names the portal's cell and is repeated for a rift that is already
  open. `close` is not sent any more. See
  [waiting](protocol-113.md#gamefixd--waiting-for-a-busy-host), [the clock](protocol-113.md#gamefixd--run-clock) and
  [the rift](protocol-113.md#gamefixd--rift-portals).

## 0.5.2-beta.x (Beta 1.2.1, protocol 112)

- **Compatible, no format change.** With `+csfelev2` in HELLO and WELCOME, the host also sends `CSFEL1` RIDE to subscribed guests. The guest uses the report to keep the host avatar on the local lift. Without the token, the host sends no RIDE.
- Compatible, delivery class only, no format change. MOBDRAW now uses reliable delivery on TCP and
  Steam. Guests batch visibility changes at 50 ms intervals and immediately publish current interest
  on wire open, epoch change and guest Steam session recovery. ANIM and HEADANIM use ordered delivery
  on TCP and remain unreliable on Steam. Both suppress duplicate head plays. Steam refreshes the
  current head name every 300 ms and repeats only idle, run and walk body loops.

## 0.5.2-beta.1 (Beta 1.2, protocol 112)

- **VERIFIED.** HELLO, WELCOME and both Steam lobby key pairs use protocol 112 and `TwinCells-0.5.2-beta.1`. The story preview adds `+story1r5`. Launch descriptors are checked against 112. Both peer roles require compatible builds and report a version mismatch to Beta 1.1 peers. [Product](../src/Identity/Product.cs#L14) · [Handshake](../legacy/server/server.NetNode.Handshake.cs#L47) · [Lobby](../src/Compat/PeerCompat.cs#L208) · [Refusal coverage](../tests/offline/Test-PatchedJoin.ps1#L233) · [Launch validation](../legacy/LaunchSync/RunLaunchCoordinator.cs#L921)
- **VERIFIED.** The live PAIR proof uses `TwinCells/pair/112`. PAIR checkpoints keep the v1 pair key and the `.loot6` Shared Loot format. The `LOOT_FENCE|scope|` and `QUARANTINE` records still apply. [Live proof](../src/Pairs/PairWire.cs#L85) · [Checkpoint format](../src/Pairs/PairStore.cs#L92) · [PAIR exchange](../src/Pairs/PairExchange.cs#L374)

## 0.5.1-beta.1 (Beta 1.1, protocol 111)

- **VERIFIED** — Both [handshake lines](../legacy/server/server.NetNode.Handshake.cs#L47) and [Steam advertisements](../legacy/SteamP2P/SteamConnect.cs#L1118) select 111 and `TwinCells-0.5.1-beta.1`. [Story preview](../src/Story/StoryContract.cs#L12) still adds `+story1r5`. The handshake does not compare the DLL digest. On the patched wire, [join](../parts/19-SyncFixes/CoopSyncFixes.Join.cs#L54), [cinematic](../parts/19-SyncFixes/CoopSyncFixes.CinematicPresentation.cs#L68) and [elevator](../parts/19-SyncFixes/CoopSyncFixes.ElevatorProtocol.cs#L194) hooks check and strip `+csf1.3a`, `+csfcine1` and `+csfelev1` before base validation. Ride support `+csfelev2` is optional. Both [lobby key pairs](../src/Compat/PeerCompat.cs#L208) must agree. Beta 1 (110) fails [in either role](../tests/offline/Test-PatchedJoin.ps1#L233), including the preview. [Launch descriptors](../legacy/LaunchSync/RunLaunchCoordinator.cs#L921) must also carry 111.
- **VERIFIED** — The live [PAIR proof](../src/Pairs/PairWire.cs#L85) uses `TwinCells/pair/111`. [PLAY/ACK](../src/Pairs/PairExchange.cs#L374) retains the acknowledged options revision and `.loot6` for Shared Loot, including the `LOOT_FENCE|scope|` door and save records and `QUARANTINE` on failed claims from 110. [Checkpoints](../src/Pairs/PairStore.cs#L92) retain the v1 pair key, format and game pin. [Continue](../src/Pairs/PairStore.cs#L745) moves a matching Beta 1 `loading` directly to `load-retry` under the pair lock and arms only `loading-v2` so Beta 1 cannot quarantine a retryable load on rollback. Torn or stale markers are quarantined. Conflicting valid markers [fail closed](../tests/offline/PairTests.cs#L298).
- **INFERRED** — Isolating the new send cadence, recovery and replay behavior prevents mixed peers from making different decisions about the same traffic. The offline checks exercise admission and ordering. Live performance, packet loss and recovery still need a game run.

## 0.5.0-beta.1 (Beta 1 with SL5, protocol 110)

- **VERIFIED.** HELLO, WELCOME and both Steam lobby key pairs advertise 110 and `TwinCells-0.5.0-beta.1`. The live PAIR connection proof uses the 110 domain. The persistent pair key stays unchanged. Legacy protocol 19, protocols 100–109 including the earlier Beta 1 with the same build name, and the SL5-only alpha build cannot join. The refusal asks both players for the same build. [Identity](../src/Identity/Product.cs) · [Proof](../src/Pairs/PairWire.cs) · [Refusal](../tests/offline/Test-PatchedJoin.ps1)
- **VERIFIED.** This retains the Beta 1 PAIR offer and story variant isolation. Shared Loot requires the `.loot6` suffix on PAIR_PLAY. [Options](../src/Pairs/PairExchange.cs#L419) · [Compatibility](../tests/offline/CompatTests.cs)

**VERIFIED** — An admitted pair uses revisioned SPAWN and RETIRE with OFFER, CLAIM, GRANT, DONE, COMMIT, APPLIED, DENY and QUARANTINE. GAIN and SPEND carry attempt watermarks. The host folds the absolute WALLET into a matching single COMMIT when both fit. Other batches and independent adjustments use a separate WALLET. A client acknowledges the opening projection with `LOOT_FENCE_ACK|scope|open|hostCut.clientCut`. [Records](../src/Modes/SharedLoot/Rules/LootWire.Transactions.cs#L8) · [Wallet](../src/Modes/SharedLoot/Rules/LootChannel.Economy.cs#L35) · [Opening](../src/Modes/SharedLoot/Rules/LootChannel.Save.cs#L7)

**VERIFIED** — Door and save fences share one ordered stream. A [door fence](../src/Modes/SharedLoot/Rules/LootChannel.Door.cs#L46) uses `LOOT_FENCE|scope|cut|door|through` and `LOOT_FENCE_ACK|scope|cut|through`. `LOOT_FENCE|scope|serial|save|order|walletRevision|cut` requests a frozen partner record. `LOOT_FENCE_ACK|scope|serial|saved|order|cut|sha256` binds the capture to the draft. A matching `resume` releases pickup admission. The mode-only PAIR challenge carries that cut. The committed format-1 extension has exactly `mode`, `rev` and `bank`. Continue restores personal records before applying the bank. [Fences](../src/Modes/SharedLoot/Rules/LootChannel.Save.cs#L34) · [Challenge](../src/Pairs/PairSession.cs#L5) · [Admission](../src/Pairs/PairStore.cs#L233) · [Restore](../src/Pairs/PairNativeIO.cs#L591)

**VERIFIED** — After admission on 110, `MOBREG` can carry room, spawn cell, flags, kind and rune, or boss owner, slot and parent damage with an activation record. `MOBEVENT` can extend a hit with its source and a grid attack with width and row-major bits. `MOBDIE` can append a story reward. [Encoder](../legacy/Mobs/MobWireCodec.cs#L88) · [Reader](../legacy/server/server.NetNode.Parse.cs#L236) · [Grid](../legacy/Mobs/Bosses/BossCombatReplay.cs#L63)

**VERIFIED** — `CSFJMOBPART` keeps manifest V2. Entries can include `Spawn`, `BossOwner`, `BossSlot`, `HurtParent`, `Activation` and `StoryReward`. Hosts send `MobSyncDisabled` even when false. Its absence identifies the earlier payload shape on an already admitted connection. Protocol 109 still fails admission. [Manifest](../parts/19-SyncFixes/CoopSyncFixes.Manifest.cs#L15) · [Admission](../src/Compat/PeerCompat.cs#L275)

## 0.5.0-beta.1 (earlier Beta 1 integration, protocol 109)

- **VERIFIED (protocol allocation, 2026-12-08, project plan section 0).** The pre-SL5 merge used 109, the next free number above 108. It carried the 108 story frames and PAIR address-header request, the Shared Loot frames and the `COPTS`/`COPTACK` co-op difficulty and mode options of 105/106. Crash fix 2, shader fix 9 and DualSense live fix 6 changed no line format. [Product identity](../src/Identity/Product.cs)
- **VERIFIED (4df889e).** Shared Loot used `.loot6` in PAIR_PLAY and the SPAWN, OFFER, CLAIM, GRANT, DONE, COMMIT, APPLIED, DENY, QUARANTINE and RETIRE records. The host closed the floor with `LOOT_EXIT|scope`. See `src/Pairs/PairExchange.cs:418`, `src/Modes/SharedLoot/Rules/LootWire.Transactions.cs:5` and `src/Modes/SharedLoot/SharedLootRun.cs:264` at that revision.
- **VERIFIED.** HELLO, WELCOME and both sets of Steam lobby keys advertised protocol 109 and `TwinCells-0.5.0-beta.1`. Every earlier Twin Cells revision from 100 to 108 was refused in both directions on TCP and in the Steam lobby, including Alpha 4 (107) and INT8 (108), which both advertise `TwinCells-0.4.0-alpha`. The other-build notice asks both players for the same build. The Alpha2/0.5.1 and unknown-peer notices name `Twin Cells 0.5.0-beta.1`, taken from `Product.Version`. [Admission and refusal text](../src/Compat/PeerCompat.cs) · [Revision regression](../tests/offline/CompatTests.cs) · [Framed refusal](../tests/offline/Test-PatchedJoin.ps1)
- **VERIFIED.** The live PAIR connection proof used the 109 domain. The persistent pair key, format 1, world projection 2 and the Shared Loot and story extensions keep their formats. [Connection proof](../src/Pairs/PairWire.cs)
- **VERIFIED.** The story preview stays off. `TC_STORY_PREVIEW=1` selects `TwinCells-0.5.0-beta.1+story1r5`, which a plain Beta 1 refuses as another build. [Feature identity](../src/Story/StoryContract.cs) · [Story transport](../tests/offline/Test-StoryTransport.ps1)

## 0.4.0-alpha (INT8 with shared story, protocol 108)

- **VERIFIED.** With preview off, the first ordinary header pull now sends an address-offer request. This changes the shipped PAIR transcript from protocol 107. Both Steam metadata key sets and HELLO/WELCOME require 108 and the same selected build. The connection proof uses the 108 domain. Persistent PAIR identity, format 1 and world projection 2 are shared with Alpha 4. [Pair header request](../src/Pairs/PairExchange.cs) · [Connection proof](../src/Pairs/PairWire.cs) · [Peer selection](../src/Compat/PeerCompat.cs)

- **VERIFIED.** When two fork tips have identical payloads, the vote records `SelectedStoryParent` even with preview off. This preserves the chosen ancestry for a returning player's receipts. The extra manifest field changes the checkpoint digest. The world and both personal payloads keep their bytes. [Vote construction and ancestry lookup](../src/Pairs/PairStore.Exchange.cs)

- **VERIFIED.** Protocol 108 retains the int6 delta walk, parent order, entry and byte budgets, descent test and published-ancestor permission. An empty ordinary receiver requests the tip and its direct parents. Before its first ordinary header pull, a current reader requests optional replies once with BEGIN at revision `-`, kind `address-header` and `0|0`. After this request a sender can offer a retained manifest outside the int6 permission set with `PAIR_BEGIN|connection|pairKey|requestedHash|address-header|advertisedHead|0`. A current reader answers with `PAIR_ADDRESS|connection|pairKey|requestedHash|advertisedHead|offset` to pull that specific header. Save payloads remain restricted to the advertised HEAD. [Exchange](../src/Pairs/PairExchange.cs) · [Addressed supply test](../tests/offline/PairStoryLimitTests.cs)

- **VERIFIED.** A missing ordinary header for a reader that requested optional replies produces `PAIR_BEGIN|connection|pairKey|requestedHash|missing-header|advertisedHead|0`. Int6 ignores BEGIN for an object kind it did not request. Current readers match the outstanding request and advertisement before retiring an optional missing edge. A missing direct parent or required receipt proof keeps the local HEAD. Both players must select the same verified payload to publish a fork. [Refusals and votes](../src/Pairs/PairExchange.cs) · [Ordinary relay votes](../tests/offline/PairStoryDeviceTests.cs)

- **VERIFIED.** Preview peers advertise the `parents` and `header-range` capabilities with separate BEGIN records at revision `-` and offsets `0|0`. A RANGE request names the advertisement, request ID, first digest, stop digest, maximum entry count, uncompressed byte budget and wire byte credit. RANGE_DATA carries the request ID, compressed offset and Base64 data. RANGE_END closes the batch. Each decoded manifest must match the next digest on the primary-parent chain. The receiver follows merge arms separately. A single header that cannot fit the negotiated batch uses the resumable pull. Manifests fitting the batch can span multiple transport frames. A closed window or changed advertisement invalidates stale range replies. The earlier preview inventory uses PARENTS/PARENT and the oldest preview uses WANT/NOHEADER. [Range records and credit](../src/Pairs/PairExchange.Range.cs) · [Compatibility handlers](../src/Pairs/PairExchange.cs)

- **VERIFIED.** Matching heads skip the relay archive. A pending personal receipt can still require an addressed proof. A completed archive records a durable verified-prefix digest under the PAIR lease. Later children can reuse it across connections. Partial or refused branches cannot certify a prefix. Wire credit covers accepted header payload bytes and completed headers on the physical connection. The manifest and expanded batch sizes have separate bounds. A fresh connection can resume from individually verified headers when the remaining credit cannot cover a mandatory proof. [Store watermark](../src/Pairs/PairStore.Exchange.cs) · [Cold and bounded disk checks](../tests/offline/PairStoryLimitTests.cs)

## STORY preview on 0.4.0-alpha

- **VERIFIED.** Ordinary startup advertises protocol 108 and `TwinCells-0.4.0-alpha`. Setting `TC_STORY_PREVIEW=1` before startup selects `TwinCells-0.4.0-alpha+story1r5` before the existing CSF suffixes. TCP and both Steam backends require the same protocol and selected build. Steam advertises protocol 108 and the selected build in both key sets. [Feature identity](../src/Story/StoryContract.cs) · [Handshake](../legacy/server/server.NetNode.Handshake.cs) · [Lobby](../src/Compat/PeerCompat.cs)
- **VERIFIED.** Explicitly bound sessions accept `STORY1|` plus canonical bounded JSON on the framed, item- and byte-bounded world FIFO. Both framing and apply check the connection, current PAIR admission and run scope, launch descriptor, PT3R generation and part 19 level ticket. PAIR bindings also require the exchange's proved PairKey and accepted world. Story writes require an explicit event. [Codec](../src/Story/StoryWire.cs) · [Transport binding](../legacy/server/server.NetNode.Story.cs) · [PAIR world](../src/Pairs/PairExchange.cs)
- **VERIFIED.** Each authenticated in-order event consumes its sender sequence and retains its outcome for 32 frames. Binding a visit or detecting a missing sequence sends an addressed `STORY1|REPLAY|` request. The sender replays the retained frames verbatim or reports the missing prefix as unavailable. A partner overrun requests a host ABORT. After a declined partner-picked award, the picker reports whether its native effect already happened before the host can reissue the permit. [Reducer](../src/Story/StoryMachine.cs) · [Replay transport](../legacy/server/server.NetNode.Story.cs)
- **VERIFIED.** The closing credits ADVANCE records a shared skipped outcome if either player reports a verified native skip after mutual authorization. Otherwise it records watched. Each disk retains that player's actual FINISHED reason. For a prepared successor, the host enqueues SUCCESSOR_COMMIT before PT3R BEGIN on the same writer. The client can finish the queued commit at the fence only for the exact generation, run seed and seed/graph floors. [Credits reduction](../src/Story/StoryMachine.cs) · [Host and client fences](../legacy/server/server.NetNode.Story.cs)
- **VERIFIED.** A story-enabled PAIR draft adds an optional decision digest and parent hash to the existing checkpoint question. Its personal reply carries the same player's hero and receipt history. Revision 2 of the kind-2 extension authenticates `story-v2.json` (format 4). Opening an older preview selects its ordinary PAIR profile and existing HEAD. R5 stores its personal receipts separately. Continue and cold recovery keep the selected HEAD when it carries a story descriptor or inherits a verified personal receipt along the winning ancestry. Both peers verify the native fields against a reopened story component before acknowledging it. Preview votes identify the chosen parent even when both manifests are ordinary. An ordinary merge can also identify the winner by its unique saved payload. Older empty seals leave earlier compatible receipts eligible. A repeated merge advertisement can recover a lost acknowledgement. [Confirmation and readback](../src/Pairs/PairExchange.cs) · [Receipt carry](../src/Pairs/PairStory.cs) · [Continue recovery](../src/Pairs/PairStore.cs) · [Fork and Continue regressions](../tests/offline/PairStoryMatrixTests.cs)

## 0.4.0-alpha (Alpha 4, protocol 107)

- **VERIFIED (protocol allocation, 2026-12-06).** The integration line uses 102, Difficulty has 103, Story has 104, SL3 has 105 and SL4 has 106. INT8 takes 107. SL5 will take the next free protocol at its own integration. [INT8 identity](../src/Identity/Product.cs)
- **VERIFIED.** Protocol 107 carries the confirmed guest pause-menu restart request `RESTART|pause|generation|sequence`. HELLO, WELCOME and both sets of Steam lobby keys advertise `TwinCells-0.4.0-alpha`. Mixed builds are refused before world admission. The English notice tells both players to use the same Twin Cells build. A Russian translation is available. [Product identity](../src/Identity/Product.cs) · [Restart request](../legacy/server/server.NetNode.Restart.cs) · [Admission and refusal text](../src/Compat/PeerCompat.cs) · [Revision regression](../tests/offline/CompatTests.cs)
- **VERIFIED.** Pair saves still use format 1 and world projection 2. The digest for the live connection includes the new protocol domain, while the persistent pair key and the on-disk generation layout retain their existing formats. [Connection proof](../src/Pairs/PairWire.cs) · [Pair key](../src/Pairs/PairIdentity.cs) · [Save codec](../src/Pairs/PairStore.cs)

## 106 — 0.3.0-alpha.6 (SL4)

**VERIFIED.** In an admitted, mode-1 QA pair, each world entry or physical reconnect exchanges `LOOT_READY|scope`. The host freezes one live-item cut per admitted connection and scope, sends `LOOT_OPEN|scope|count`, one `LOOT_SPAWN|scope:seq|kind|x|y|value|flag|scale|color|item` per item, then `LOOT_END|scope`. Later creations use the same SPAWN record. The CSF run nonce prefixes the scope. Its world key includes PAIR CoopId, PT3R generation and CSF run/epoch/generation/floor. Each sender uses the existing reliable transport. Records consume core FIFO slots and the ordinary main-thread drain budget. [Channel](../src/Modes/SharedLoot/Rules/LootChannel.cs#L103) · [Admission](../legacy/server/server.NetNode.Receive.cs#L125) · [Game-thread drain](../legacy/server/server.NetNode.Receive.cs#L251)

**VERIFIED.** Payloads allow 7,680 UTF-8 bytes and lines allow 8,192 bytes including LF. A full outbound queue of 256 deltas faults the run when another delta arrives. The next flush sends `LOOT_OFF|coop` through the same link. A normal flush sends at most eight lines. Protocol 105 is refused by HELLO and WELCOME. 104 remains reserved for story. [Bounds](../src/Modes/SharedLoot/Rules/LootWire.cs#L52) · [Fault and flush](../src/Modes/SharedLoot/Rules/LootChannel.cs#L79) · [Compatibility](../tests/offline/CompatTests.cs#L95)

## 0.3.0-alpha.5 (M2 Shared Loot SL3)

- **VERIFIED.** Protocol 105 activates mode 1 in `COPTS|rev|mode|diff|cmode|cdiff` and `RunLaunchDescriptor.CoopMode`. `COPTACK|rev` and Ready acknowledge one revision for both settings. Protocol 104 is reserved for the story line. [Identity](../src/Identity/Product.cs) · [Options](../src/Difficulty/CoopDifficultyRules.cs) · [Descriptor](../legacy/PortableCore/RunLaunchDescriptor.cs)
- **VERIFIED.** `TC_QA_SHARED_LOOT=1` and `COOP_PROBE=1` expose Shared Loot in the pair panel. Continue uses the mode and difficulty from pair HEAD. New uses the host's selection. Shared Loot launches are disabled in SL3. [QA switches](switches.md) · [PAIR agreement](../src/Pairs/PairExchange.cs)

## 0.3.0-alpha.3 (M2 co-op difficulty)

- **VERIFIED.** Protocol 103 and build `TwinCells-0.3.0-alpha.3` identify a lobby that negotiates co-op difficulty. TCP and Steam refuse protocol 102. [Product](../src/Identity/Product.cs) · [Compatibility tests](../tests/offline/CompatTests.cs)
- **VERIFIED.** The host sends `COPTS|rev|mode|diff|cmode|cdiff`. Ready on the client sends `COPTACK|rev` before READY. The current receipt belongs to that connection. Mode 0 is Ordinary, difficulty 1–3 selects Easy, Normal or Hard, and continue 0/0 means no saved run. [Lobby options](../legacy/server/server.NetNode.Difficulty.cs) · [Ready](../legacy/server/server.NetNode.SendPublic.cs)
- **VERIFIED.** RUNCOMMIT appends immutable `CoopDifficulty` and `CoopMode`. PAIR_PLAY and PAIR_PLAY_ACK bind the launch to the acknowledged options revision. Pair Continue also requires the same saved profile on both sides. [Launch descriptor](../legacy/PortableCore/RunLaunchDescriptor.cs) · [PAIR exchange](../src/Pairs/PairExchange.cs)
- **VERIFIED.** Removed HPMULT. The descriptor supplies the mushroom coefficient and `ENEMYSYNC|0/1` carries the host's effective mob-sync override when it changes. Replay supplies an active override before RUNEXEC. [Override](../legacy/server/server.NetNode.Difficulty.cs) · [Mushroom health](../src/Difficulty/CoopDifficultyHealth.cs)

- **VERIFIED.** Ordinary slots and pair HEAD store the run profile. Beta 1 continues saves with no recorded difficulty on Easy (Alpha 4 balance). New runs default to Normal. The host preference applies to new runs. [Slot metadata](../legacy/MUser.cs) · [PAIR checkpoint](../src/Pairs/PairNativeIO.cs)

## 0.3.0-alpha.2 (M2 PAIR)

- **VERIFIED.** Protocol 102 permits a final `|b=<branch>` on a pressed, in-circle `EXITREADY` and on the host's `EXITCOMMIT`. It identifies the door's source room. Main uses 0 and a sublevel uses its stable branch token. A direct peer advertises support in its own tagged `ZROOM`. Each unadvertised TCP or Steam recipient receives the original frame. Only an explicit main-room address authorizes a downed hero to follow from a Z-room to its retained parent. [Wire builders](../legacy/server/server.NetNode.Build.cs#L98) · [Capability and compatibility](../legacy/server/server.NetNode.InteractionRooms.cs#L38) · [Exit room selection](../legacy/UI/LevelExitSync.cs#L648)
- **VERIFIED.** Protocol 102 uses the three fields in HELLO/WELCOME, the existing CSF capability suffixes, and build `TwinCells-0.3.0-alpha.2`. Both Steam metadata key sets use the same product constants. Protocol 101 is refused during compatibility checks. [Product.cs:14](../src/Identity/Product.cs#L14) · [CompatTests.cs:58](../tests/offline/CompatTests.cs#L58)
- **VERIFIED.** Pair mode is off until explicitly selected in the lobby. PAIR_ID carries role, typed player ID, a fresh 32-byte nonce, and the LAN public key when applicable. PAIR_PROOF binds the ordered nonces to this connection and PairKey. LAN peers prove key possession and verify their saved pin. Steam peers verify the transport sender, lobby owner and membership in the active bridge. [PairSession.cs](../src/Pairs/PairSession.cs#L523) · [PairWire.cs](../src/Pairs/PairWire.cs#L38) · [server.NetNode.Pair.cs](../legacy/server/server.NetNode.Pair.cs#L188)
- **VERIFIED.** After proof, each record carries the connection digest, PairKey and revision. PAIR_HEAD announces HEAD, waiting draft and repair state. PAIR_WANT specifies object kind and offset. Each pull returns PAIR_BEGIN with the verified extent, followed by PAIR_CHUNK with offset, SHA-256 and up to 12 KiB raw Base64-encoded data, or PAIR_END at the declared length. The receiver persists a verified offset, validates ancestry and every component, and sends PAIR_ACK after durable publication. A fork exchanges PAIR_CONFLICT votes for both named tips. The host publishes the chosen payload at max+1 with two parents. [PairExchange.cs:126](../src/Pairs/PairExchange.cs#L126) · [PairStore.Exchange.cs:65](../src/Pairs/PairStore.Exchange.cs#L65)
- **VERIFIED.** PAIR_ASK challenges a particular draft. PAIR_HERO offers that player's capture bound to the draft and challenge. Header, save and hero payloads use the same bounded pull loop. PAIR_SAFE opens content transfer only in matching local and remote windows. PAIR_PLAY and its receipt bind native launch to the agreed revision and CoopId. PAIR_EXIT moves a playing partner to the title for save-and-quit. PAIR_HOLD and PAIR_RELEASE coordinate both game processes at a confirmed same-run restart. [PairExchange.cs:165](../src/Pairs/PairExchange.cs#L165) · [LobbySession.Pair.cs:120](../legacy/UI/ConnectionUI/LobbySession.Pair.cs#L120)
- **VERIFIED.** TCP and Steam keep identity and lobby control available while world admission is closed. Their initial replay skips the manual world's cached state in a pair lobby. PAIR records take their turn in each physical peer's bounded, framed inbox. The apply step checks that peer's handshake before handing PAIR records to its exchange worker. A published PT3R restart fence still retires the previous world while the pair gate is closed. [server.Tcp.cs](../legacy/server/server.Tcp.cs#L229) · [server.NetNode.Steam.cs](../legacy/server/server.NetNode.Steam.cs#L744) · [server.NetNode.Receive.cs](../legacy/server/server.NetNode.Receive.cs#L116) · [server.NetNode.Pair.cs](../legacy/server/server.NetNode.Pair.cs#L52)
- A door window was specified between departing-level disposal and the first hero update in the next level. The game never opened it, and Beta 1.3 removed it. A restart hold has its own transfer window. [server.NetNode.Pair.cs](../legacy/server/server.NetNode.Pair.cs)
- **VERIFIED (PAIR format, unreleased protocol 102).** `PAIR_PLAY|conn|key|rev|world|resume|optsRev` and `PAIR_PLAY_ACK|conn|key|rev|world|resume|optsRev` send `0` for `optsRev`. Receivers ignore its value. Format 1 manifests can declare one revision-1 Shared Loot extension in `Extensions`. The `mode-sharedloot.json` component uses the existing file digest and is capped at 4 KiB. Summary difficulty accepts 0–3 and mode accepts 0–1. Both default to 0 when absent from an older generation. [PairExchange.cs](../src/Pairs/PairExchange.cs#L242) · [PairStore.cs](../src/Pairs/PairStore.cs#L7)
- **VERIFIED (part 2 fix 1, same protocol 102).** A receiver answers PAIR_ASK for any draft above its HEAD, also while it still pulls earlier generations, and ignores a question for a generation it already holds. `PAIR_NOHERO|conn|key|draft|challenge` tells the draft owner that this PC holds no captured or live personal record for that draft; the owner can then keep the draft aside and both PCs continue from the last confirmed HEAD. `PAIR_PLAY_NO|conn|key|rev|world` refuses a launch request whose copy changed in flight. `PAIR_NO|-|-|-` (before any proof) declines a partner's pair offer without closing the session. A late or repeated PAIR_HOLD/PAIR_RELEASE outside a run is ignored. PAIR_EXIT is accepted for the sender's advertised HEAD as well as the receiver's own, so a playing PC that still lags the partner's last published generation leaves the run too. The history proof covers only the remote generations above the local HEAD; a gap beyond 4,096 headers stays unproven and is shown as a fork. [PairExchange.cs](../src/Pairs/PairExchange.cs) · [server.NetNode.Pair.cs](../legacy/server/server.NetNode.Pair.cs)

## 0.3.0-alpha.1 (M2-PT3R)

- **VERIFIED.** Protocol 101 POS appends two clock fields after the paired restart generation. The clock counts whole monotonic milliseconds since the sender's first pose offer. Field ten retains the low 12 bits, high digit first. Field eleven encodes the remaining bits, least significant digit first, using `0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_`. Zero is `0`. Both fields together cover a nonnegative Int64. A sender gap over 250 ms starts a fresh segment even when packets arrive together. [Clock codec and history](../src/Presence/PositionMotion.cs) · [Wire round trips](../tests/offline/Test-PositionMotion.ps1)
- **VERIFIED.** The current relay preserves both fields. A tune-1 relay forwards the low word alone. Earlier protocol-101 relays strip both clock fields. The current receiver uses framed arrival time whenever the full clock is unavailable. World, segment and slot changes clear the history. [Writer](../legacy/server/server.NetNode.Build.cs#L157) · [Parser](../legacy/server/server.NetNode.Parse.cs#L1138) · [Admission](../legacy/server/server.NetNode.Protocol.Incoming.cs#L1396)

- **VERIFIED.** NET-motion sends `id|x|y|dir|level|sequence|teleportSegment|slotBase|restartGeneration`. Zero is the initial paired world. A joining client takes its generation from the host baseline. Each side advances when its restart succeeds. A tagged POS must match the receiver's paired generation before it can update the raw pose, display history or relay. [Writer](../legacy/server/server.NetNode.Build.cs#L157) · [Pairing](../legacy/server/server.NetNode.Restart.cs#L20) · [Admission](../legacy/server/server.NetNode.Protocol.Incoming.cs#L1397)
- **VERIFIED.** Earlier protocol-101 receivers ignore the ninth field. Earlier hosts strip it on relay. An updated host preserves its absence for poses from older senders. These untagged poses retain the fix-2 pending, arrival-epoch and sequence checks. An unseen leaving-world sequence first delivered after restart release can therefore still be accepted on an untagged path. [Parser](../legacy/server/server.NetNode.Parse.cs#L1138) · [Framing](../legacy/server/server.NetNode.Position.cs#L134) · [Mixed-peer check](../tests/offline/Test-PositionMotion.ps1#L255)
- HELLO and WELCOME carry protocol 101 and build `TwinCells-0.3.0-alpha.1`. The existing CSF capability tokens follow the build in the handshake. Steam advertises the protocol and build in both `tc_*` and `dccm_*` keys. Revision 100 and Alpha2 peers fail the existing three-field handshake.
- `RESTART|begin|g|runSeed|sf|gf` announces the host connection's restart generation and the last seed and graph sequences issued before it. `LSEED|PrisonStart|seq|rng|g` and `LGRAPH|R|g|seq|<json>` identify the first replacement pair. Each sequence must exceed its floor. The graph's JSON sequence must match its header.
- During collection, `LSEEDREQ|PrisonStart|g` and `LGRAPHREQ|PrisonStart|g` recover the original begin and available requested component on the requesting connection. Collection expires at 10 seconds. Once claimed, the client has 25 seconds to apply both components and reach a live PrisonStart hero.
- An ordinary LGRAPH carries its level seed and seed sequence in the JSON `GenerationSeed` object. The client publishes a complete pair and keeps the selected graph through native level loading. Previously cached graphs use the preceding LSEED from ordered replay.
- A fresh connection receives `RESTART|baseline|g|sf|gf` and answers `RESTART|ack|g`. The host retries the baseline every 750 ms for up to eight seconds and sends ID and ordinary replay after the receipt. A client sends `RESTART|ready|g|runSequence` when its hero has entered the run. It retries at 750 ms intervals for up to eight seconds and publishes ordinary `RUNREADY` after the matching `RESTART|readyack|g|runSequence`. The host acknowledges duplicates for the current peer, generation and launch sequence. The next boundary selects peers that have finished replay and reported that generation and run sequence. Each generation is scoped to the live host session. `RESTART|fail|g|code` terminates a failed attempt. Saves retain the native format.

## 0.3.0-alpha.0 (M0b)

- Handshake: `HELLO|100|TwinCells-0.3.0-alpha.0` and `WELCOME|100|TwinCells-0.3.0-alpha.0` (was `|19|0.8.91`). Same
  3-field shape; the protocol number and an exact (case-insensitive) build match are still required, until M6.
- Line formats behind the handshake: unchanged from protocol 19 (protocol 100 is the 0.5.1 wire format under a new
  number, chosen far from 19 so 0.5.1 and Alpha2 refuse on the number).
- Steam lobby keys written by the host: `tc_proto=100` and `tc_build=TwinCells-0.3.0-alpha.0` (new, written first),
  then `dccm_protocol=100`, `dccm_build=TwinCells-0.3.0-alpha.0`, `dccm_joinable`, `dccm_host_steam_id` as before.
  `dccm_mod` is now `TwinCells` (was the base mod name), which also scopes the lobby-code search.
- Steam join: a lobby whose legacy keys are visible but that has no `tc_proto` (0.5.1, Alpha2) is refused with the
  Twin Cells refusal text; a Twin Cells lobby with another `tc_proto`, `dccm_protocol`, `dccm_build` or `tc_build` is
  refused as another build. A Twin Cells lobby whose `tc_*` keys are not visible yet is treated as still propagating.
