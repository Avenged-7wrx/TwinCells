# Protocol 113 for Beta 1.3

**B53 design for review.** Baseline `m2-beta12` at `2fa06ad9`, product 0.5.2-beta.1,
protocol 112. VERIFIED describes that checkout. The formats, bounds and policies below are
proposals (INFERRED) for implementation. No approval or measurement is implied. Review before
B54, then revisit [combat authority](design/combat-authority.md) after B48 and before B56.
B06 is still outstanding. Its rows must inform sign-off.

## Release and admission

Only **B54** changes `Product.Protocol` from 112 to 113 and opens the 113 entry in the
[protocol changelog](protocol-changelog.md). B55–B61 append to that entry as implemented.
No wire edits, new lobby keys or new checkpoint formats in 1.2.x. Its B08 RIDE semantics use
`+csfelev2`. B09 changes delivery only. Keep the existing transport, leave L7 deferred and
move unjustified B60/B61 to Deferred at freeze. There is no 114 allocation.

VERIFIED [Product](../src/Identity/Product.cs#L14) and
[Handshake](../legacy/server/server.NetNode.Handshake.cs#L47) use a three-field handshake.
After the CSF validators remove their tokens the protocol must match, then the selected
story build must match case-insensitively. A matching build string alone says nothing
about an intermediate build's implemented features.

```text
HELLO|113|<selectedBuild><existingCSFTokens><extensions>
WELCOME|113|<selectedBuild><existingCSFTokens><extensions>
```

- Both players update together. Require both existing Steam metadata pairs
  (`tc_proto/tc_build`, `dccm_protocol/dccm_build`) to agree with the selection, including
  story preview where selected. Keep launch validation and live PAIR domain tied to 113.
  Persistent pair identity, saves, loot and story checkpoints stay unchanged.
- B54 core is mandatory. Extensions are complete, unique, case-sensitive suffix tokens in
  the order below, concatenated with their leading `+`. No fourth field. Advertise only
  installed, ready handlers. Append after existing suffixes. Strip the whole recognized
  extension tail before the integrated CSF suffix check, retaining the original line for
  capability capture. Preserve required `+csf1.3a`, `+csfcine1`, `+csfelev1`, optional
  `+csfelev2` and the selected build's story suffix. Reject partial, repeated, misordered
  or unknown extensions. Cap the handshake at 512 framed bytes, reliable.
- HELLO advertises guest support. WELCOME advertises host support. Save both sets only on
  successful validation, per physical connection. The intersection enables optional
  features. Require identical mandatory sets, including prerequisites, in both directions.
  A mandatory mismatch fails admission. Do not mix intermediate builds. A disabled optional
  receiver must still recognize the token. Clear all negotiated state on replacement.
  Refuse core admission if WIREEPOCH or frozen transfer validation is unavailable. The
  side without them shows the cause once per connection. A host sends
  `WELCOME|0|CO-OP CORE OFF ON HOST [tc-core-off]<capabilities>` in place of its WELCOME,
  so the guest learns it. `<capabilities>` is empty without part 19. A peer with our
  protocol and build but no capability token is reported the same way.
- **R112 applies to every batch below.** Replay valid patched 112 HELLO and WELCOME with
  the 112 build and again with a matching build string. Refuse before ID/world admission
  on TCP and Steam, even with extension tokens. Check wrong 113 build, preview mismatch,
  missing core tokens, both Steam key pairs, launch and PAIR refusal. Verify the B11 host
  notice on HELLO, guest notice on WELCOME, guest-only metadata notice explaining that
  the host was never reached, and the per-stage counters. No downgrade or 113 traffic.

| Batch | Extension | Required when implemented | On mismatch |
|---|---|---|---|
| B54 | protocol 113 | ticket, v4 state, echo | refuse |
| B55 | `+move2` | yes | refuse |
| B56 | `+hitres1` | yes, requires move2. Freezes the complete combat grammar | refuse |
| B57 | `+recoil1` | yes, requires hitres1. Fills `kx,ky` and reserved tag bits, no new line shape | refuse |
| B58 | `+cc1` | yes, requires recoil1. Fills the control fields, no new line shape | refuse |
| B59 | `+liftreq1` | optional with csfelev1 | B08 |
| B60 | `+cue1` | optional after B45 and B58 | untimed attack |
| B61 | `+vel1`, then `+pose60` | optional, pose60 requires vel1 | 30 Hz, derive missing velocity |
| XFIXB | `+rooms1` | optional | the host keeps the enemies of a guest who is alone |
| GAMEFIXD | `+joinwait1` | optional | a world join ends after 120 s even if the host is only busy |
| GAMEFIXD | `+runclock1` | optional | each PC counts its own run time |

The mandatory combat profile retires the old hint replay in one step. Supporting an
unnegotiated 113 legacy hit path would leave a way to send absolute HP or apply combo twice.
For an optional broadcast extension use the intersection across all intended recipients
unless the writer already produces distinct addressed copies. A relay also checks its source.
Never accept a feature on the basis of payload shape alone.

### Extension tail (EXT113)

The table above is one ordered list, `Extensions113.Table` in
[Extensions113.cs](../src/Network/Extensions113.cs). It holds the token, whether it is
required, and its prerequisites (`+cue1` needs `+cc1`, because B60 follows B58). `+liftreq1`
needs `+csfelev1` in the same line, because two players who both set
`COOP_SYNC_DISABLE_ELEVATORS=1` connect without it. `+move2` is ready since B55, `+hitres1` since B56,
`+recoil1` since B57, `+liftreq1` since B59, `+rooms1` since XFIXB, `+joinwait1` and `+runclock1` since
GAMEFIXD. The other tokens wait for their batches.

**Turn a token on.** After the last handler of the batch is installed, and before the first
session exists:

```csharp
Extensions113.MarkReady(Extension113.Move2);
```

Also add the name to `$shipped` in [Test-Extensions113](../tests/offline/Test-Extensions113.ps1).
It lists every `MarkReady` call in the built DLL and fails on a missing or an extra one.

A session freezes its offer when `NetNode` is created. A token whose prerequisite is missing is
not offered. An optional batch that is switched off simply does not call `MarkReady`. The peer's
token is still recognized. A handler that switches itself off after faults calls
`Extensions113.Withdraw(x)`, so the next session no longer offers it. The running session keeps
its set, so the handler must still answer or ignore the peer's lines until then. Keep both calls
out of offline fixtures that feed a bare `BuildWelcomeLine()`. Those lines carry no tail.

A required batch has no fallback, and equal offers do not protect it: if its handler fails to
install on both PCs, both lines lack the token and match. Add the batch's own installed flag to
`WireOperational()` in
[WireEpoch.cs](../parts/19-SyncFixes/CoopSyncFixes.WireEpoch.cs#L19). A running game asks it for
every HELLO and WELCOME on both seats, so the install order of the modules does not matter. Do
not write `NetNode.WireCoreUnavailable`: `InitializeWireEpoch` overwrites it.

**Ask for support.** The set is the intersection of both offers. It is stored after validation,
on the physical connection, and it is gone with that connection. The queries do not allocate.
On the host they take `_clientsLock`. Ask before entering `_sync` or `_hostCacheSync`, never
inside them: the receive and join paths take those locks after `_clientsLock`.

| Question | Call |
|---|---|
| Host: does this guest support it? Also the source of a relay | `net.PeerSupports(actorId, x)` |
| Guest: does the host support it? | `net.PeerSupports(1, x)` |
| Host with the connection in hand | `connection.Supports(x)` |
| Do all recipients of one shared copy support it? | `net.AllPeersSupport(x)` |
| The same for a relay, without its source | `net.AllPeersSupport(x, except: sourceId)` |

`AllPeersSupport` is false without recipients, and while another seat is still joining. Use the
common form then. A required extension needs no query, every admitted peer has it.

**Admission.** `TryAcceptHandshake` removes the complete tail first, then runs the patched CSF and
build validators on the rest, then compares the sets. Use it instead of
`TryValidateHandshakeLine` for a received line, and `HelloOffer` or `WelcomeOffer` instead of the
`Build…Line` methods for a sent one. A partial, unknown, repeated or misordered token stays in the
build field and fails the exact build check. When only the extensions differ, the notice shows the
peer's build with the one token that differs, for example `TwinCells-0.5.3-beta.1 (-move2)`.
Test-Extensions113 covers both seats on TCP and Steam.

### End of a session

`KICK` (host to guest) and `BYE` (guest to host) keep their form. Code:
[LinkLoss.cs](../src/Network/LinkLoss.cs), covered by Test-LinkLoss.

- Every exit sends one while the transport is open: the menu, leaving the world, process exit, a
  newer join, and a guest that gives up on a broken link. A Steam session then stays open for
  another 250 ms, because closing it at once can drop the packet. If Steam is busy with another
  call, the line waits behind it. A return to the title gives it up after 1.25 s. A quit of the game
  still sends it when Steam answers within the 2 s that the quit waits for the end of the session, and
  the 250 ms start after that. If they no longer fit, the game leaves its Steam client loaded, but the
  process ends right away, so a line sent in the last 250 ms can still be lost. The same times hold
  when the fallback Steam process sends the line.
- The normal quit of the game shuts Steam down before the process exits. The session therefore ends
  in the hook on `steam.Api.shutdown`, while Steam still works
  ([ModEntry.Steam.cs](../legacy/ModEntry/ModEntry.Steam.cs), covered by Test-SteamExit). After that no
  code of the game process calls the Steam SDK. The handlers of the process exit cover any other way out.
- On Steam only a HELLO takes a seat. The host answers any other packet of an account without a
  seat with `KICK`, at most once a second. It does not answer `BYE`.
- A guest ignores a `KICK` that arrives before WELCOME. It belongs to the session it has left.
- A guest sends its first `PING` when it has its ID and does not repeat HELLO after that. A HELLO
  that arrives 3 s or more after the first `PING` therefore comes from a new process. The host ends
  the old seat like any departure and gives the account a new one.
- Steam discards queued packets when it reports a session as failed. The session ends on both
  sides, even if packets arrive again. There is no repair of a reliable gap. The old recovery wait
  of 5 s stays for a guest that is still joining, and for a report about an earlier session. A guest
  that came back as a new process uses the open Steam session of its old seat, so every report ends
  its new seat.
- The host keeps a peer whose HELLO has arrived for up to 45 s while its game thread is busy, for
  example with a level load. Without a HELLO the limit stays 8 s. A LAN guest waits just as long. A
  Steam guest makes three attempts instead and gives up after about 27 s.
- A LAN link survives a stall of about 20 s. The reliable queue holds 8192 lines, and the pair
  exchange waits up to 25 s for its own line.
- A host that is logged on to Steam but does not own its lobby in two checks, 5 s apart, has lost it.
  The game process then makes a new lobby for the live session. A host on the fallback Steam process
  gets no new lobby. It reads that the lobby is closed and has to host again.

## Common contract and fixture notation

Lines below include one final LF (omitted in examples). No CR, embedded LF, NUL or BOM.
Use strict UTF-8. Numeric text is invariant decimal, no whitespace, leading plus, negative
zero or redundant leading zeros in new integers. `iN/uN` are signed/unsigned N-bit integers,
`pN` positive signed N-bit integers. Binary values are packed little-endian, signed in
two's complement. `coord` is an invariant round-trip double, finite, absolute value ≤10⁷
([Parse.cs:8](../legacy/server/server.NetNode.Parse.cs#L8)). Direction is −1, 0 or 1.
`b64` means canonical padded standard Base64, no whitespace. `guid` means 32 lowercase hex
digits. Reject bad encoding, invalid direction of travel between peers, wrong field count,
unknown versions, reserved bits, overflow or trailing bytes. Parse and validate a whole line
before publishing any of it. Preflight bounded queue space. A full ordered queue takes the
existing failure/retirement path. No partially admitted batch.

| Class | Steam per packet | TCP per coalesced write | Delivery |
|---|---:|---:|---|
| U | 1,100 B | 8,192 B | `k_EP2PSendUnreliable`, droppable TCP try-write |
| R | 16,384 B | 8,192 B | `k_EP2PSendReliable`, bounded ordered TCP writer |

These are B14/B52 application limits. Steam uses channel 0 guest → host and 1 host → guest.
Keep distinct per-peer classes and ordered completion. Flush before a bypassing tracked write.
Charge actual final bytes including addressing, multibyte separators and LF. The separate
96 KiB / 16 ms realtime limiter and transport guards still apply. VERIFIED
[SendRouting.cs:17–109](../legacy/server/server.NetNode.SendRouting.cs#L17) overrides the
Steam realtime helper for full states. Classify the **inner** tag after addressing, using the
final send type. [ProtocolWire.FramedLength](../legacy/server/ProtocolWire.cs#L31) counts
characters. It cannot prove a UTF-8 byte budget.

For each new line enforce the smaller of its own cap and its class cap, split batches only at
row boundaries, flush a nonempty packet before crossing the cap. A singleton that cannot fit
must never be truncated. Use the specified repair or fail the reliable write explicitly.
Existing unrelated large transfer records retain their own framing. Do not mix them into these
batches. No new transport, fixed guest buffer, host frame delay or unbounded drain.

Fixture macros expand literally. `I=0000000000000007`, `R` in a GUID slot is 32 copies of
`a`, `C` is 32 copies of `b`, `E=MOBEPOCH|0000000000000007|`. Use the open fixture
ticket (epoch 9, generation 3, floor 40, transfer 5) and bound mob 42 of type `Mob`.
Unless stated otherwise, truncated or hostile means reject without state, watermark, native
call or relay. Mutations of binary or JSON fixtures happen before Base64 encoding.

## B54 — Epoch index, fixed-point MOBSTATE2 and RTT

After B42, B47, B50 merged or formally skipped, B52 and B53. Core 113 only. Run R112.
B54 keeps text MOBMOVE and current combat. B55 and B56 introduce their own changes.
For this intermediate build the addressed U line is
`MOBEPOCH|index|MOBMOVE|id,x,y,dir,generation,anim,time,dx,dy[;row...]`.
Repeat the same nine fields for each row, including empty anim. Keep the 112 p32 id
and generation, coord X/Y and native time/velocity, direction and existing anim string.
Count `26 + 9 + Σ(UTF8(row)) + n - 1` B, including LF, every comma and the addressed
prefix. Split at 1,100 B on Steam or 4,096 B on TCP. Promote an oversized row to full
reliable state. Keep MOVE before state flushes and off the ordered FIFO.

### Addressing

```text
CSFTICKET|index|run|epoch|generation|floor|connection|transfer
MOBEPOCH|index|inner
```

`CSFTICKET` is direct host → guest R, outside the mob envelope, ≤192 B. `index` is a
nonzero u64 as exactly 16 lowercase hex digits. Allocate from a fresh random starting point
and advance without reuse across host slots, epochs and reconnects. Refuse wrap. `run` and
`connection` are GUIDs, `epoch` and frozen `transfer` p64, `generation` and `floor` p32.
The data prefix is **26 B** including its final pipe. `inner` is exactly one allowed mob
record, without a second LF. Forbid nesting, raw MOB lines, old five-field headers and the
internal fan-out placeholder `-` on a live link. The index carries no authority by itself.

1. Keep the full immutable producer ticket until per-peer addressing. In
   [WireEpoch.cs:285–395](../parts/19-SyncFixes/CoopSyncFixes.WireEpoch.cs#L285)
   validate the original world and current peer before emitting the short form. Never
   re-stamp queued work into a new world. Classifier caches may retain syntax only.
   An index or string reference cannot cache a validated ticket across links.
2. On matching CSFJDONE reserve the index and admit its reliable announcement **ahead of**
   opening host data sends and queuing CSFJFINISH on that peer. Serialize this boundary with
   the per-peer writer. Do not wait on I/O under the registry or receive lock. Repeat DONE
   for the same transfer is idempotent. Verify the frozen request, transfer, revision and
   manifest hash using the existing join. A fresh activation gets a fresh mapping.
3. The guest binds one entry only against its adopted manifest, exact active connection,
   expected authority, transfer and current session/run/launch/restart. Accept an identical
   repeat. Reject conflicting or retired bindings. Before FINISH, ordered data may queue
   against that adopted ticket as today. No consumption, outgoing guest hits or draw until
   FINISH opens it. FINISH without the mapping fails closed. An early U move can overtake
   the announcement and is dropped. Never spend a FIFO slot waiting for its index.
   The reader raises RESTART ahead of queued lines. A ticket or FINISH that fails behind that
   cut is stale: handle it, open nothing and keep the connection for the restarted world.
   No FINISHACK follows, so the host ends its join leases at the same cut.
4. Lookup key is (physical peer incarnation, index). Recheck the live full ticket including
   both nonces, epoch, generation, floor, link, role and PAIR admission under `_sync` at
   enqueue even if B50 decoded outside. Host requires an open slot. Enforce id ≥ floor
   and matching generation for every row. Keep existing sender binding, queue caps and
   relay validation. Unknown reliable indices cannot create a mapping. Discard stale traffic,
   fail a conflicting current setup and recover through a fresh validated join.
5. On cut, activation replacement, restart, new authority, disconnect or teardown invalidate
   mapping, queues, table and combat state. Preserve the existing retired story receipts,
   loot epoch and PAIR fences using the full ticket. A map never opens any of these gates.

VERIFIED [WireControl.cs:35–80](../parts/19-SyncFixes/CoopSyncFixes.WireControl.cs#L35)
separates adoption and opening. [World.cs:302](../parts/19-SyncFixes/CoopSyncFixes.World.cs#L302)
grants the host slot before FINISH. A standalone announcement sent later could lose reliable
bootstrap rows. Keep `CSFEPOCH` as the existing authority notice.

### State codec

```text
MOBEPOCH|index|MOBSTATE2|b64
raw = version:u8=4 count:u16 row[count]
row = id:p32 generation:p32 x:i32 y:i32 dir:i8 life:i32 maxLife:i32
      time:u64 dx:i32 dy:i32 anim:str type:str state:str
str = byteCount:u16 utf8[byteCount]
```

- R, host → guest. Count 1–8,192 subject to byte and queue limits. Coordinates are world
  pixels ×16, absolute encoded bound 160,000,000. Round nearest, ties to even. Decode by
  division, error ≤1/32 px. `time` is host `level.ftime` ×1024, range 0–10,240,000,000.
  Zero means untimed. Round positive times to at least 1. Use this same clock in B55/B60.
  Its rate in real seconds is **TBD after B06** (M-COUNT / FTIME, both seats).
- `dx,dy` are native sums including bump velocity ×1024, same rounding, checked signed
  range. Preserve the 112 conversion branch at |v|=1.5. If rounding a larger magnitude
  yields 1536 encode magnitude 1537 with the same sign. Retain the replica clamps.
  Reject nonfinite or unrepresentable source values before conversion. No modulo casts.
  See [HostSend.cs:269](../legacy/Mobs/MonsterSynchronization.HostSend.cs#L269)
  and [ClientApply.cs:593](../legacy/Mobs/MonsterSynchronization.ClientApply.cs#L593).
- Life and max are nonnegative, life ≤ max. Preserve host zero-life tombstone repair
  and the specific ghost-despawn form (both zero, dir/time/velocity zero, empty anim
  and state, optional type). The host sends it for an ordinary enemy or an elite that has left
  his world without a death, and again when a guest has struck its copy three times over two seconds.
  The guest removes the enemy with this id, without a death and without loot. The row has no
  time, so no fence may compare it. Never synthesize a reward from a repair. Keep current
  three-part animation, full type signature, absent metadata (empty) vs explicit clear
  (`~` in state), reliable warp and bootstrap. Append all chunks. Apply B19 ordinals.
  B23 stops guest affect reports. Validate and discard the retired guest shape in v4
  (numeric fields after id/generation zero, empty anim/type, affect presence or clear).
  without enqueue or mutation. Reject other guest states. Neither path owns host effects.
- VERIFIED [MobWireCodec.cs:342](../legacy/Mobs/MobWireCodec.cs#L342) writes v3 with
  60 fixed bytes plus three lengths. [SendPublic.cs:1108](../legacy/server/server.NetNode.SendPublic.cs#L1108)
  has a text fallback. On 113 require v4 for live binary states. Keep archived v1–3 and
  text fixtures offline. Do not silently downgrade after encode failure or use a local
  text switch to change the live contract. Fail invalid reliable production explicitly.
- Size = `26 + 11 + 4*ceil((3 + Σ(47 + string bytes))/3)`. Keep a 4,096 B batch
  target, at most 3,042 raw bytes including header. An indivisible state may go alone
  up to 8,192 B (6,114 raw) on either link. Check before allocating or appending.

### ECHO and LINK

```text
ECHO|t
ECHOR|t
```

Both U, unicast in either direction, outside MOBEPOCH. `t` is a nonnegative i64 of local
monotonic microseconds at send, unique on this physical link. Max 25 B and 26 B respectively.
Set **both** `IsRealtimeSteamLine` and `IsDroppableTcpRealtimeLine` true for both tags.
Once per second per admitted peer, bypass B52 frame holding and retry buffers. A busy TCP
gate or budget refusal loses the sample. Preserve PING, heartbeat and timeouts.

Answer immediately on the managed reader after compatibility, current-peer and PAIR checks,
before FIFO, once per distinct increasing request with a two-per-second burst allowance.
Echo the same digits to that peer only. No reply to a reply. Track up to five admitted
probes per link for <5 s. Consume each matching reply once. Measure `(nowUs - sentUs)/1000`
in ms on the origin clock. Reject negative, expired, duplicate, foreign or unsolicited
samples. Clear on retirement. Include count, missing replies and nearest-rank p50/p95
per 5 s in B03 LINK via B01. Empty means unavailable. Keep losses separate from local
send refusals and pose gaps. For presentation timers use the latest completed nonempty
window's p95 for at most 5 s after publication, otherwise the 400 ms fallback. Timers
never grant authority.

### Fixtures and gates

| Path | Valid | Truncated | Hostile |
|---|---|---|---|
| Mapping | `CSFTICKET\|I\|R\|9\|3\|40\|C\|5` then `E` + valid state below | omit transfer | wrong nonce, old transfer, remap I, nested E or id 39 |
| State | below, 109 B, raw 54 B | remove final byte of state | v3, count 2, malformed UTF-8, x=160000001, generation 4, trailing byte |
| RTT | `ECHO\|1000000` → `ECHOR\|1000000` at 1042000 gives 42 ms | `ECHO\|` | negative, overflow, second reply, old slot, flood |

```text
MOBEPOCH|0000000000000007|MOBSTATE2|BAEAKgAAAAMAAABABgAA4P///wFLAAAAZAAAAAAoAAAAAAAAAAIAAAD///8AAAMATW9iAQB+
```

Expect id 42, generation 3, (100, −2), facing 1, 75/100, time 10, (0.5, −0.25),
empty anim, type Mob and explicit clear. `Test-Wire113.ps1` covers round trips, rounding
ties, maximums, multibyte lengths, bad second row, queue pressure, lost early moves, duplicate
DONE, two recipients, same-seat reconnect, reset during parse, RTT math and R112. Refresh
replay fixtures. Run Test-ReceiveOrdering, SharedLootWireTests and all shared-loot mutants.
M-COUNT bytes/s lower with LINK RTT populated, M-NET-C/D-Q unchanged within spread, M-SL green.

## B55 — MOBMOVE2 and animation dictionary

After B54, required `+move2`, R112. Host → guest only. Keep the 113 envelope. Supersede
the B54 text MOVE sender. Text replay remains an offline fixture. The reliable dictionary
and disposable motion have different routes.

```text
MOBEPOCH|index|MOBANIM2|slot|reverse|speed|group64
MOBEPOCH|index|MOBMOVE2|b64
raw = version:u8=1 count:u16 baseTime:u64 row[count]
row = idOffset:u16 x:i32 y:i32 dir:i8 dx:i16 dy:i16 dt:u16 slot:u8 flags:u8 [frame:u16]
```

- `MOBANIM2` is R, one immutable entry per line. `slot` 1–255, `reverse` 0/1,
  `speed` integer thousandths, 10–10000 (round to even), `group64` Base64 of 1–256
  UTF-8 bytes of the decoded group without control characters. Bound the line to
  400 B (widest fields fit). Validate the local animation group before play. The tuple
  is scoped to the sending session's generation and installed separately on each ticket.
  No conflicting redefinition or recycling. Reset at ticket retirement. Identical replay
  is a no-op. On new ticket send the active entries reliably before referencing them.
- Deliver definitions ahead of first use. U can arrive first. On unknown slot keep the
  pose, ignore only the animation, and remember at most the latest explicit edge per
  pending mob, expiring after 250 ms on the local monotonic clock or earlier on a newer
  edge, authoritative anim, cut or queue eviction. Recheck ticket, birth, clip and anim
  freshness on the game thread before applying a late definition. Repeat each changed
  anim on the next two move opportunities (B18). Reliable keyframes repair silence.
  On table exhaustion or
  an unencodable animation send a full reliable state for the change, no slot alias.
- `MOBMOVE2` is U. Count 1–8,192 subject to byte limits. Checked `id = floor + idOffset`
  must fit p32. Generation comes from the ticket. X/Y and velocities use B54 scales and
  bounds with the narrower i16 velocity range. `time = (baseTime + dt)/1024` checked
  against B54 limits. Choose the minimum tick in a batch. Split before a span exceeds
  65535 ticks. A timed batch has positive base and at least one zero delta. All deltas
  may be zero. Untimed batches require zero base and every delta zero. If id or velocity
  cannot fit, use reliable full state before advancing the sent baseline. Keep warps,
  HP, death and metadata off this path.
- Flags bit 0 = explicit animation change or repeat, bit 1 = loop, bit 2 = frame present.
  Bits 3–7 zero. Without bit 0 require slot and flags zero. With bit 0 require slot >0.
  Append the zero-based frame only for bit 2. If outside the local clip, ignore the seek.
  Preserve reverse/speed, loop only on bit 1. Do not restart an unchanged clip on repeat.
  No attack callbacks, AI activation or seeking through protected boss actions. Omit
  unknown frames. Do not append loop/frame to the legacy tilde grammar
  ([Targeting.cs:315](../legacy/Mobs/MonsterSynchronization.Targeting.cs#L315)).
- Parse on the reader. Both MOVE kinds must bypass ordered FIFO even on a bad index.
  Extend the inner classifier, part 19 validation and
  [Incoming.cs:119–126](../legacy/server/server.NetNode.Protocol.Incoming.cs#L119).
  Preserve B20 consumption, B21 arrival age and the part 12 latest mailbox by generation/id.
  Keep newest timed pose, last admitted on exact tie, existing untimed guard. Independently
  retain the latest explicit anim newer than the applied anim baseline across empty moves.
  An older pose cannot erase a newer pose or anim. A reliable intervening anim wins ties.
- **Budget.** `26 + 10 + 4*ceil((11 + 19*n + 2*f)/3)` B including LF, f rows with
  frame. Steam ≤1,100 B (798 raw, 41 rows with no frames or 37 with all frames).
  TCP keep the 4,096 B move target (3,045 raw, 159 or 144). Split before adding a row.
  41 plain rows cost 1,092 B, 42 cost 1,116 B. VERIFIED
  [DirtyQueue.cs:1017–1062](../legacy/Mobs/MonsterSynchronization.DirtyQueue.cs#L1017)
  reserves 117 B for 112 state but the move estimate omits time and both velocities.

**Parser fixtures.** Install slot 1 for `run` and decode this 80 B move. Expect id 42,
same pose, time and velocity as B54, loop on, frame 3.

```text
MOBEPOCH|0000000000000007|MOBANIM2|1|0|1000|cnVu
MOBEPOCH|0000000000000007|MOBMOVE2|AQEAACgAAAAAAAACAEAGAADg////AQACAP8AAAEHAwA=
```

Truncate the last frame byte or last Base64 quartet of the definition. Attack cases include
slot 0 definition, different group at 1, bad flag 128, overflow at floor + offset, oversized
count and a second half-row. Reorder definition behind motion, then reset before delivery.
`Test-MobMove2.ps1` covers round trips, loss of the change and first repeat, stationary
repair, resync, equal/older folds, frame vs one-shot, table full, 1,100/1,101 B coalescing
and no FIFO charge. M-COUNT MOVE bytes/s ≥40% lower vs B54 (report table and repair costs
too), reader cost/row, M-NET-C/D-Q mob quality no worse, M-NET-L anim correctness, M-SL.

## B56 — Guest strikes and host verdicts

**Reviewed 2026-12-22 against `21c4369a`.** After B55, required `+hitres1`, R112. All combat records and
the B60 cues use the existing **R** MOBEVENT container. B56 freezes both shapes below. B57 and B58 only
fill fields that B56 sends as zero, and B57 gives a meaning to tag bits that B56 refuses.

**Status 2026-12-22.** Implemented, see [the evidence](#b56-implementation-evidence). The token is advertised once the
strike hooks, the mob hooks and part 19's frame are installed. With B57 and B58 the guest's items work on the host's enemies
again, except for [this list](design/combat-authority.md#what-still-does-not-reach-the-host).

```text
MOBEPOCH|index|MOBEVENT|entry[;entry...]
entry = id,x,y,dir,generation,type§event
guest → host   hit2|seq|dmg|tags|kind|breach|source|kx|ky|stun|freeze|root|stone
host → guest   hitres|actor|seq|outcome|dmg|kind|life|t
```

Native order that both shapes rely on (Entity.applyAttackResult, f852): life is written, `inflictedDmg` is
set, `beforeTryToPreventDeath(attack, previousLife)`, `tryToPreventDeath`, `onDamage`, `onDie`. When the
mod's damage hook runs, HP is already reduced and a prevented death is already known.

One event per entry, no empty entries. `id,generation` p32, `x,y` coord, `type` 1–256 UTF-8 bytes of the
binding signature. `dir` is the mob's direction in a host row. In a guest row it is the side the strike came
from: −1 left of the mob, 1 right, 0 for a strike that never faces the mob (no source, or a projectile steeper than 72°).
Split the head at the first five commas. Preserve internal
pipes. Reject `§`, semicolon and control characters in the signature. The whole line is parsed and checked
before any row is queued. A bad row rejects the line.

**hit2** has exactly 13 parts.

- `seq` u32, canonical decimal, 1 for the first strike of a ticket index, then plus one for every strike
  of this guest on any mob, DoT ticks included. It restarts only with a new ticket index.
- `dmg` 0–100000000, whole damage units. The guest's final damage with item, affixes, perks, crit, combo
  and tier, without the target's own reduction, cap and negation. Zero is legal only with at least one
  nonzero field among `kx,ky,stun,freeze,root,stone`.
- `tags` u32 bit mask. Bits 3, 4, 5, 7, 8, 9, 12, 13, 14 and 29 are the native attack tags with the same
  number. Bit 30 means that the strike had a carrier (projectile or another body). Bits 2 and 31 belong to
  [the push](#b57--knockback-as-motion). Bits 0, 1, 6, 10, 11 and 15 to 28 describe a throw and
  are zero without one. The guest also sets bit 13 for
  a DoT tick and when its replica is still frozen after the strike, and bit 8 for the affix
  `IgnoreGlobalShield`. Native tag 2 is never sent. It forces a critical, and `dmg` already contains it. So bit 2 is
  refused with any damage.
- `kind` 0–11, the native DamageType index (0 physical).
- `breach` i16, native `breachBonus` × 1000.
- `source` is `-` or the existing story hint `C`, `V`, `F`, `T<id>` or `W<id>` (≤12 ASCII bytes).
- `kx,ky` i16, native bump arguments × 1024 (cells per fixed step, before resistance, except with bit 31), each
  within ±4096. Filled by B57.
- `stun,freeze,root,stone` u16 milliseconds, 0–10000. Filled by B58.

**hitres** has exactly 8 parts.

- `actor` 1–4. The issuing seat, taken by the host from the accepted connection, never from the guest.
  1 is any damage that was simulated by the host.
- `seq` repeats the strike. It is 0 if and only if `actor` is 1.
- `outcome` is `hit`, `none` (refused by the game or by a guard) or `gone` (dead, unknown or unbound id).
- `dmg` nonnegative i32, native `inflictedDmg` of this strike. Zero for `none` and `gone`.
- `kind` as above. Zero for `none` and `gone`.
- `life` nonnegative i32, HP after this strike and after the native death prevention. `-` for `none` and
  `gone`. Life 0 announces nothing. Only MOBDIE ends a mob on the guest.
- `t` host `level.ftime` × 1024 at the last fixed step before the strike (`level.ftime - level.accu`), same
  rounding and range as B54 state time, 0 if unknown. A pose with time p contains floor((p − t) / 2) steps
  after the strike.

Rules:

- The host keeps one `(ticket index, last seq)` pair per seat. A lower or equal seq is dropped and
  counted. A gap is legal and counted. Every admitted strike gets exactly one `hitres`, in input order.
- A verdict closes all older open strikes of the same guest as lost. The guest never repeats a strike.
- The verdict is written when `onDamage` starts, after the death prevention and before `onDie`. A death
  then flushes it first, so the wire order is verdict, MOBDIE, keyframe. Damage simulated by the host uses
  the same producer.
- The host replays with `createFromHero(avatar, dmg, 1)`, multiplier 1, the sent tags, kind, breach, carrier
  and side, then the native `hit`. Host mitigation, immunity, phases and death stay native. There is no
  damage ceiling relative to live HP. What the guest's game has already added is not added again: the type is set
  after the target's own bonuses (water makes electricity a critical, oil adds 12% to fire), and Networking does not
  share the replayed strike, because the guest sends its shares as strikes of their own.
- A tombstoned id answers `gone` before any lookup. A stale type string with a plausible position is
  accepted and triggers a typed state. Position mismatch answers `none` with a forced state.
- Refuse on the live link: `hit|`, `die`, MOBHIT, `hit2` to a guest, `hitres` or `attack` to a host, and
  any mix of roles in one line.
- ComboFix Part B and CCMB1 are gone. Part A stays.
- **Budget.** R line ≤8,192 B, `36 + Σ(UTF8(entry)) + n - 1`. Entry ≤512 B. The longest event is 95 B.
  Split at row boundaries. Never merge strikes on the same mob.

For B56–B58 prefix every fixture event with `E` + `MOBEVENT|42,100,-2,1,3,Mob§`.

```text
hit2|1|15|0|0|0|-|0|0|0|0|0|0
hitres|2|1|hit|15|0|60|10240
hitres|1|0|hit|10|0|50|10240
hit2|2|50|0|0|0|-|0|0|0|0|0|0
hitres|2|2|hit|50|0|0|11264
hit2|3|4|536884128|3|-1000|-|0|0|0|0|0|0
hitres|2|3|gone|0|0|-|11264
```

The sixth line is a poison tick (tags 5, 7, 8, 9, 12, 13, 29, kind 3, breach −1). An arrow sends tag 14 and
bit 30, for example `hit2|1|20|1073758208|0|0|-|0|0|0|0|0|0`. Truncate the last field of each line. Reject
seq 0, seq 01, dmg 100000001, dmg 0 without an effect, tag bits 2 and 6, kind 12, breach 32768, actor 0 or 5,
actor 1 with a seq, actor 2 with seq 0, `none` with damage, kind or life, an unknown outcome, a guest `hitres`
and a second event in the entry. `Test-HitVerdict.ps1` covers these, gaps, cumulative close, timeout, two
attackers, DoT, shields, refusal, prevented death, phases, elites, verdict before MOBDIE and both receive
decode paths.

## B57 — Knockback as motion

**Status 2026-12-23.** Implemented, see [the evidence](#b57-implementation-evidence).

After B56, required `+recoil1`, R112. No new shape. The guest fills `kx,ky` and tag bit 31 with the bumps its
own weapon gave the replica in the same native frame, before or after the hit, up to ±4.0 cells per fixed
step. The host calls native `bump` after a `hit` that left a supported mob alive, or for a strike with dmg 0.
Resistance stays native, also that of bosses and encounter parts ([bosses](design/combat-authority.md#bosses)). What the enemy does to itself is not sent,
because the host's enemy does it too: its hop or recoil when it is hit, and every move of its own skills.

**Bit 31.** The host's `bump` ignores resistance. Items ask for that themselves, or they set affect 74, which leaves a
quarter of the resistance for the next bump (last kick of the Bump Boots, pull of the Hand Hook). The host's enemy does not
have this affect. One bit covers the whole sum, so with it `kx,ky` are what the guest's resistance has left of every
bump in the strike. An elite with its resistance of 0.75 keeps 81% of a kick then, as offline.

**Bit 2.** Only with dmg 0: this push goes the way of the last strike of the same guest on the same mob. The host answers
`none` if it has refused that one. The guest sets it when the strike had to leave before the item bumped, and for the pull
of the Hand Hook, which needs a hit first. A shield bash has no such strike and goes without the bit.

The guest never stops following the host. It corrects toward the host pose plus the part of its own pushes
that this pose does not contain yet. `t` tells it from which pose on a push is contained. Knockback of host
hits arrives through STATE and MOVE, whose velocity already includes bump velocity. Velocity 1.0 is one cell
per fixed step, two level clock units, so 12 px per clock unit.

**Throw.** Kicks, hooks, the Bump Shield, the Heavy Bow, the Throwing Spear and the Nunchuck Pan also give the enemy
affect 104 or 105 with a value. The wall or the enemy that it flies into then hits it with that value. The host's enemy
needs the affect, so its strike carries it in the tags:

| Bits | Meaning |
|---|---|
| 0 or 1 | exactly one of them: affect 104 (against a wall or an enemy) or affect 105 (against an enemy) |
| 6 | the item sets the affect before its bump. Affect 104 lowers the resistance to a bump, so the order counts |
| 10, 11 | duration 0.5, 0.66, 1 or 2 s. A longer or odd one takes the next step, at most 2 s |
| 15 to 24 | the value, 1 to 1023 |
| 25 to 28 | times 2 to this power. Above 0 only with a value above 511, so every number has one spelling |

A value up to 1023 is exact, a larger one is off by at most 0.1%. The host calls `setAffectS` before or after its `bump`,
under the same conditions. Any of these bits without bit 0 or 1, both of them, a value of 0 or another spelling rejects
the line. A throw without a strike of its own (hook, shield bash) goes as a strike with dmg 0 and its push. An affect
without any push is not sent.

**Late.** A strike that waits on the guest because the mob has no binding or the link no ticket yet goes without its push. A
strike that the link delays has already left, and the host cannot see its age. It counts as a whole when it arrives, damage,
push and slam, also after the guest's timeout. The guest has let go of its push by then and follows the host's poses.

```text
hit2|1|15|0|0|0|-|512|-256|0|0|0|0
hitres|2|1|hit|15|0|60|10240
hit2|2|20|2458689|0|0|-|1024|0|0|0|0|0
hitres|2|2|hit|20|0|40|11264
hitres|1|0|hit|40|0|0|11776
hit2|3|0|4|0|0|-|768|-256|0|0|0|0
hitres|2|3|none|0|0|-|11904
```

The first line asks for (+0.5, −0.25). The third is a kick for 20 with a push of 1.0 and a throw against a wall that is
worth 75 for 0.66 s. Its slam is the host's own damage, so the fifth line has actor 1. The sixth is a push that follows a refused
strike. Reject 4097, and bit 2 with damage.
`Test-HitImpulse.ps1` covers the unit, a push before and after the hit, a combo on a walking mob, two pushes, a partner
push, refusal, a pose before and after `t`, wall, flyer, warp, kill, slams, own moves of the enemy, elites, a lost verdict, a late strike and both seats.

## B58 — Guest crowd control

**Status 2026-12-23.** Implemented, see [the evidence](#b58-implementation-evidence).

After B57, required `+cc1`, R112. No new shape. `stun,freeze,root,stone` are the native affects 8, 23, 15
and 46 that the guest's own weapon, shield, grenade or root trap put on the replica. The time is what the item asked for in
milliseconds, rounded up, before anything that the enemy takes off: its resistance, its shorter petrifies and the class of the Imp. The
host's enemy has all of that itself. Several may be set in one strike, each with its longest time. Control without damage
sends dmg 0.

The host applies them after the damage and the bump with native `setAffectS`, in the order stun, freeze, root, petrify, never
with ignored resistance and never longer than 10,000 ms. Elites, bosses and encounter parts are eligible, each with its own
resistance. Dead mobs and refused strikes are not. On a boss or an encounter part a strike with dmg 0 answers `none` while the host's
screen shows a scene. Native rules keep the longer remaining time. The verdict carries no control result.
The keyframe of the same host frame names the effects of the enemy in any case, also if they have not changed.

Until its own verdict the guest ignores attack cues of a mob that it has just stunned, frozen or petrified, and so it does with
a cue in front of the verdict that it reads in the same frame.
Such a cue was decided before the host saw the control.

The effect leaves with the strike of the same native frame. If that has left already, a strike with dmg 0 and tag bit 2 follows
it. A parry, an Ice, Stunning or Root grenade and a root trap send a strike with dmg 0 of their own if nothing has hit the enemy. A
parry always does so before its counter attack, because the host can refuse that one. A root trap sends one strike with
its whole time when it closes. A door that the guest has smashed sends one for each enemy behind it (kx 410 or -410, stun 3000).
Neither seat lets the door of an INTERDOOR line push or stun anybody.

```text
hit2|1|15|0|0|250|-|307|0|1200|0|0|0
hit2|2|0|0|0|0|-|51|0|1500|0|0|0
hitres|2|2|hit|0|0|60|12288
```

The first line is a hit for 15 that pushes and stuns for 1.2 s, the second an ordinary parry. Reject 10001, and dmg 0 without any
effect. `Test-CcIntent.ps1` covers combined effects, effects before the hit, parry, grenades, the root
trap, smashed doors, dropped attack cues, elite resistance, refusal, two attackers, DoT on a frozen mob, an
old keyframe before the verdict and expiry. `Test-GuestEnemies.ps1` covers bosses.

Not supported in 1.3: ground and area affects of guest items, slow,
shock, oil and time effects, pulls and grabs beyond a plain bump. The
[whole list](design/combat-authority.md#what-still-does-not-reach-the-host) says why.

## B59 — Lift activation echo

After B36 and B54, parallel to the combat chain. R112. Negotiate `+liftreq1` independently
of B08's `+csfelev2`. Without mutual support use B08, no prediction or NACK.
VERIFIED [ElevatorProtocol.cs:21–55](../parts/19-SyncFixes/CoopSyncFixes.ElevatorProtocol.cs#L21)
already serializes Request. Reuse it and V=1. Keep SUB, ACK and RIDE unchanged.

```text
CSFEL1|b64(UTF8(compact ElevatorMessage JSON))
i32    V Sender Cx Cy Left Right Top Bottom Width MoveDir
i64    Epoch Sequence Request BuildSerial
string Kind Token Floor Boot Track ConnectionNonce
double Xr Yr Ty Dy Bdy Speed
```

R direct, no MOBEPOCH or relay. Write all above properties once in this order, declared
case, no whitespace. Use the existing WriteJson escapes and round-trip doubles (append
`.0` to an integer mantissa without exponent). No Ride/Offset on these kinds. Reject
duplicates, missing or extra keys and nonfinite numbers even on the fallback JSON path.
`8 + 4*ceil(jsonBytes/3) ≤ 8192`, raw ≤6,138 B. Retain the 256-message queue.

- Common fixture and grammar for ACT, STATE and NACK below. `Sender=0` on write,
  bind actual sender at receive. `Token`, `Boot`, `ConnectionNonce` are GUIDs.
  Match current subscription, exact existing Floor string (1–1024 characters), host
  Boot/Epoch, local BuildSerial (both numbers positive), physical link and a canonical
  `Left:Right:Top:Bottom:Width` Track (1–200 characters). Keep ID, welcome and age guards
  (≤1,500 ms from local receive, SUB ≤3,000 ms). Match again at game-thread apply.
- Guest ACT increments a positive i64 Request per subscription without wrap. Sequence
  and all motion/bounds fields zero. Host NACK has the same fields except Kind. STATE is
  host-only with strictly increasing positive Sequence per track, complete post-physics
  tuple passing [ValidElevatorState](../parts/19-SyncFixes/CoopSyncFixes.Elevators.cs#L288).
  Request is the accepted id for the requester on that track from first moving STATE
  through the first stop inclusive. Write zero otherwise, explicitly for all other peers
  sharing the cached tuple. Never let a peer-specific stamp leak into the next copy.
- Retain B08 pre-ACK SUB and one 500 ms intent for the same living rider. Predict once on
  valid ACT with a fresh rollback tuple, acknowledged subscription and unique supported
  SimpleElevator. Save tuple, request, rider and monotonic deadline. Guard local native
  activation against recursive ACT, duplicate haptics and legacy INTERELEV activation.
  A second press cannot replace a pending request. Other lift types keep their own path.
- Host checks a fresh post-subscription pose, living rider, range, unique track, new
  Request, `RemoteCanActivateElevator` and `isReady()`. Consume an authenticated new id
  once. NACK a valid request with no unique track, a refusal or a failure to start.
  Never mutate an ambiguous track or its riders. Never re-activate a duplicate. Drop invalid
  sessions silently. On success mark the next observed start urgent **after physics**.
  ACK alone never confirms motion. No immediate echo of a pre-motion tuple.
- Pending guest stores the newest valid STATE as rollback truth. Suppress stale or
  unrelated keepalive snaps. Detect matching confirmation before latest-state folding
  can hide the first move. For matching direction/target and |foot error| <48 px blend
  over 150 ms without a backward snap. For larger errors, reversal or stop correct native
  collision state immediately and ease only safe draw/camera error. A matching NACK or
  no echo by `max(300 ms, 2 × RTT)` (400 ms if unavailable) restores the newest valid
  host tuple with 150 ms visual blend. NACK never advances STATE sequence. A late echo
  is ordinary fresh host state. Cancel prediction on cut, jump, down or replacement.
  Keep exact endpoint yr=1 and lastCy handling. Apply rider Y only while still riding.
  Resume the 6–24 px deadband and B08 RIDE pin, preserving raw X and blending drawn Y.

**Fixture generator.** Encode this single JSON object as above for the first moving STATE.
For ACT and NACK change Kind, zero Sequence and the eight i32 fields from Cx through
MoveDir, and set all six doubles to 0.0. Use the same subscribed track and Request.

```json
{"V":1,"Sender":0,"Cx":3,"Cy":6,"Left":2,"Right":4,"Top":2,"Bottom":8,"Width":2,"MoveDir":-1,"Epoch":9,"Sequence":21,"Request":7,"BuildSerial":1,"Kind":"STATE","Token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","Floor":"00000000-0000-0000-0000-000000000001:1:2:PrisonStart:0:3","Boot":"cccccccccccccccccccccccccccccccc","Track":"2:4:2:8:2","ConnectionNonce":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","Xr":0.5,"Yr":0.5,"Ty":72.0,"Dy":-0.1,"Bdy":0.0,"Speed":1.0}
```

Truncate before Speed or cut Base64. Reject duplicate Request key, swapped nonce, stale
Sequence, wrong Boot or duplicate track. Exercise valid NACK, mismatched id, keepalive,
lost echo, two peers, a jump and a reversal in `ElevatorRideChecks.cs`. M-LIFT and U11-elev
with delay and loss, near one frame to local motion, no rider pop in ten rides. Record
ACT → echo, corrective distance, refusals, timeouts and backward snaps separately.

## B60 — Optional attack timing

Conditional after B45 and B58. R112. Run only on skills whose residual gap exceeds
the agreed threshold, **TBD after B06** (M-COMBAT / projectile gap, repeat after B45).
Use `+cue1` and an inner switch initially off. Otherwise keep B45's untimed attacks,
origin alignment and safe tells. Host → guest R via the B56 entry.

```text
attack|skill|0|0|area|data|target|dir|attackSeq[|grid]
attack|skill|0|0|area|data|target|dir|attackSeq|grid|t1|activation|phase|cue|fire|ratio|aim|seed
```

- Preserve indices 0–9 in [Attacks.cs:55–65](../legacy/Mobs/MonsterSynchronization.Attacks.cs#L55)
  and [Parse.cs:541–585](../legacy/server/server.NetNode.Parse.cs#L541).
  `skill` is Uri.EscapeDataString UTF-8 (1–512 encoded bytes, decode once, reject invalid
  escapes). Preserve prepare/execute prefixes. The two zeros are block and forced-dir
  seconds. `area` 0/1, `data` i32 (0 absent), `target` 0 or player 1–4, `dir`
  direction, `attackSeq` nonnegative i32 (0 ordinary, boss watermark unchanged).
  Entry x,y are launch origin in world pixels. Grid is empty when timed without a grid,
  otherwise decimal width, literal colon and row-major 0/1 bits for 1–64 columns and
  1–64 integral rows, ≤4,099 B. Keep actual Giant grids. Never read t1 as the grid.
- `activation` p64, increasing per birth per use of the skill, shared across phases.
  `phase` one of `queue`, `prepare`, `charge`, `execute`, `cancel`. `cue` positive
  B54 host ticks, `fire` same clock or `-` if unknown. For planned fire require fire ≥ cue,
  execute uses actual fire=cue, cancel has no fire. `ratio` u16 in [0,10000] for native
  ratio ×10000, `aim` i32 milliradians from +X toward +Y in [−3142,3142], `seed` u32
  for a supported deterministic pattern. Each of these three may independently be `-`.
  Round to nearest even. Never guess a seed or change the global RNG.
- Validate the complete extension before dispatch. Align relative wind-up and projectile
  presentation from fire−cue, B21 clock estimate if valid, otherwise bounded local queue
  age only. Never subtract unrelated device clocks. Do not fast-forward damage, remove
  a dodge window or make a second shot. Coalesce obsolete phases per activation, retain
  required callbacks, part ownership, phase fences and boss high-water checks. Preserve
  quarantine and culled skips. Unsafe teleport tells stay cosmetic.
- Budget ≤6,144 B per entry including grid, ≤8,192 B per R line under the B56 formula.
  Flush before a large entry. A noneligible skill stays on the base grammar.

**Fixtures.** With the B56 prefix, `attack|shot|0|0|1|0|2|1|0||t1|7|prepare|10240|12288|5000|0|-`
has a two-ftime-unit lead. With a matching bound Giant hand head and prior boss sequence
8 use `attack|shootGrid|0|0|1|0|2|1|9|2:1001|t1|8|execute|12288|12288|10000|-|-`.
Truncate the final seed field. Reject a missing grid placeholder, backward
fire, unknown phase, nonbinary grid, old activation or a timed cue without support.
Extend `Test-BossCombatReplay.ps1` for retries, multi-cue bursts, ranged trash, Giant,
Beholder and phase swaps. M-COMBAT / projectile gap must put shot and tell within one
frame without lost callbacks, extra projectiles or a change to the host timeline.

## B61 — Optional velocity and moving pose rate

Last on the Parse/Incoming chain after B36, B54, B58 and B60 merged or formally skipped.
R112. Require residual hero err RMS above the agreed target after B36 in M-NET-C/D-Q
(target **TBD after B06** — M-NET-C-Q and M-NET-D-Q / hero err RMS). Test velocity at
30 Hz first. Enable the separate 60 Hz experiment only for remaining error. Both inner
switches start off. Without mutual `+vel1` send eleven fields. A sender may omit both
velocities when the sample is invalid. No literal POS prefix.

```text
id|x|y|dir|level|sequence|segment|slotBase|generation|clockLo|clockHi[|vx|vy]
```

- Both directions and host relay, U. `id` 1–4, world pixel coords, direction, sanitized
  level (≤128 UTF-16 code units, may be empty, replace pipes with slash and remove CR/LF),
  `sequence` p64, `segment,slotBase,generation` nonnegative i64. Slot base < sequence.
  Require the paired restart generation, including initial zero. Full monotonic sender
  milliseconds since first offer as in [WriteClock](../src/Presence/PositionMotion.cs#L210).
  Alphabet `0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_`.
  Low 12 bits in two digits high first, remaining bits least significant digit first,
  1–9 digits with no redundant final zero and ninth digit ≤7. Preserve both clock words.
- `vx,vy` i16, signed world px/s ×4, nearest even from the sender at this pose.
  Positive Y down. Omit the pair on overflow, cut, unavailable speed or inconsistent
  units. Zero is a measured stop. Only 11 or 13 fields on this live profile. Historical
  unstamped samples remain offline fixtures. Reject an invalid suffix before raising a
  watermark. Without velocity derive it from adjacent same-segment samples.
- VERIFIED path to change together. Sample alongside
  [GhostSync.cs:451](../legacy/ModEntry/ModEntry.GhostSync.cs#L451).
  [SendPublic.cs:27](../legacy/server/server.NetNode.SendPublic.cs#L27) calls
  [BuildPosLine at Build.cs:158](../legacy/server/server.NetNode.Build.cs#L158).
  [Parse.cs:1144](../legacy/server/server.NetNode.Parse.cs#L1144) runs on the reader
  at [Receive.cs:177](../legacy/server/server.NetNode.Receive.cs#L177). Carry presence
  and both components through PoseStamp, EarlierAt, ReadPositionForApply and History.Add
  for each retained sample. [Incoming.cs:1532](../legacy/server/server.NetNode.Protocol.Incoming.cs#L1532)
  rebuilds the relay with forced sender id, host slot base and mapped sequence. Preserve
  that sample's velocity, absence and original clock, subject to recipient support.
  The host writes one byte array to several peers. A mixed fan-out takes the common form.
- Preserve latest-wins folding, arrival stamps, cut/down/slot/restart fences and
  [TryWritePosition](../legacy/server/server.NetNode.Position.cs#L51) with TCP Wait(0)
  and producer retry. Use sender velocity in Evaluate only for bounded extrapolation
  consistent with observed travel. Clear on discontinuity or lift pin, preserve gravity,
  MOTIONEDGE, collision sweeps and B35 facing. Retune period, idle, repeats, edge credit,
  short prediction and knee/caps together for 60 Hz. Do not speed up the game clock.
- **Proposed budget per outgoing actor per recipient**, including relay. A velocity
  suffix costs ≤14 B. Target ≤256 framed UTF-8 bytes for ordinary sends. Drop the suffix
  first on long levels. Charge the full base pose up to 640 B. Keep the receiver's
  existing folding test (≤256 UTF-16 code units excluding LF, level ≤128), so longer
  lines in characters keep their FIFO position. At 30/60 Hz the 256 B stream is
  7,680/15,360 B/s.
  Budget 8/16 KiB/s averaged over each 5 s window including borrowed slots, idles and
  retries. Never truncate the level or suppress a required cut. Count overages, disable
  60 Hz and fail that budget row. Report aggregate cost across seats and MOTIONEDGE
  separately. Respect the shared realtime limiter and 1,100 B packet cap.
- Require mutual `+pose60` and all relevant links healthy for two complete LINK windows.
  Proposed trial gate is RTT p95 ≤80 ms, observed receive gaps <1% of expected poses,
  no >150 ms hole, no budget drop or growing send backlog, projected pose rate within
  16 KiB/s. Use gaps conservatively. Sequences advance even on failed offers. Report
  local refusals separately, never subtract them from the other sender's gaps.
  Revert to 30 Hz on first failed or missing window without resetting sequence or
  inventing motion. These proposed engineering limits still need an A/B measurement.

**Fixtures.** `2|100|-2|1|PrisonStart|31|4|0|0|01|0|480|-40` means stamp 1 ms,
(+120, −10) px/s. Strip both velocity fields for the base case. Relay to slot base 100
with sequence 101 and the same stamp and velocity. Truncate at 480. Reject i16 overflow,
extra field, wrong world, invalid clock, slot base 31, or velocity without capability.
Extend `Test-PositionMotion.ps1`, `fixtures/Test-PartnerVelocity.ps1` and replay fixtures
for busy TCP retry, folded earlier samples, relay remap, rapid stop, fall, wall, stale
segments and link regression. M-NET-C/D-Q policy A/B must lower delayed hero err RMS
within budget. Check latency, snaps, packets/s, bytes/s per role and M-NET-L before
any default is selected.

## XFIXB — Enemies of a room without the host

The rules are in [combat authority](design/combat-authority.md#players-in-different-rooms). One reliable line, both ways,
outside `MOBEPOCH`, because the guest has no ticket while he is alone:

```text
CSFROOM|connection|run|restart|level|token|kind|rows
row = birth,life,max,homeX,homeY,nth,x,y,type    rows are separated by ;
```

- `connection` is the nonce of the physical link, `run` the host's run nonce as in `CSFEPOCH`, `restart` the common restart
  generation. A line with another value is dropped. `level` and `token` name a room of the current floor as `CSFEPOCH`
  does. A room that the floor does not have is dropped.
- `?` guest to host, no rows: the guest is alone in this room. Once a second until it is answered.
- `=` and `.` host to guest: the enemies of the room in the host's world, first the living ones, then the dead. The guest needs
  `max` of each living one, because the co-op difficulty scales the health on the host's PC only. The dot ends the answer
  and can be empty. The host does not answer for the room he stands in. A guest without a turn in that room drops it.
- `+` guest to host: final states of the room he is alone in. A repeated row changes nothing.
- `birth` is the birth id of the join manifest, 0 if the two have not met there. `home` is the place where both PCs built the
  enemy, and `nth` its number among those of its type at that place, from 1. Together with the type they name it where the
  birth id does not. `nth` 0: the enemy was born later, and only the birth id counts. `nth` -1: the sender knows the place only
  roughly (see the design). A receiver without an enemy of that name drops the row.
- `life` 0 means dead. Integers are plain decimal, 0 to 2^31-1, `max` at least 1, `life` at most `max`. Places are world
  pixels under the coordinate rule above. `type` is the signature of `MOBSTATE2` and the last field.
- At most 2,048 rows for one answer and 8,192 characters for one line. The host leaves out living ones first. One bad row
  refuses the whole line.
- A row can change only ordinary enemies and elites. The guest takes the maximum of the host's rows and keeps the share of
  health that the enemy has left. A maximum that the host has already named is not taken again. The host keeps his own
  maximum. Apart from that HP can only fall.
- An entry of the join manifest has the same number in the optional field `Nth`. It is left out when it is 1.
- `+rooms1` is optional. Without it the guest never owns a room and the host drops the line.

## GAMEFIXD — Waiting for a busy host

A world join ends with "World join timed out" after 120 s. That limit is for a join that makes no progress, not for a host
who cannot serve it yet. One reliable line, host to guest:

```text
CSFJWAIT|nonce[.activation]|0|
```

- `nonce` is the nonce of the request (`CSFJGET`, or `CSFJACT` with its activation token) that the host has just put off:
  he watches a scene, is downed, loads a level or stands at the title. He sends it once for each request that he puts off.
- The guest starts the 120 s again. An answer to another request is dropped. The guest repeats his request once a second,
  so a host who has gone silent still ends the join after 120 s.
- The clock also stands still, without any line, while this PC itself stood still for more than a second, while the host is
  announced in another room, while this player watches a scene or is downed, and while only his own save slots hold the start.
- A player in a scene of his own does not say that he is ready (`CSFJREADY`) before it is over. If the scene begins between
  `CSFJACCEPT` and his `CSFJDONE`, he repeats his request with a new token, and the host drops the approval.
- The host waits 30 s for the `CSFJDONE` of a join that he has approved. Each request that he puts off because he is busy
  himself starts these 30 s again, but not while a level load of his own waits for that join. A silent guest still loses his
  place after 30 s.
- A guest who may not enter the host's world at all asks for nothing and has no clock: he waits in the lobby of a pair run
  that goes on without him, or he has declined the pair. He knows that from his own pair exchange.
- `+joinwait1` is optional. Without it the host says nothing and the guest's clock runs as before.

## GAMEFIXD — Run clock

The game counts a run in `GameData.gameTimeS`. The timed doors, the speedrun table, the run timer, the end screen and the
malaise read it. Each PC stops its own count in its own shops and scenes, and a guest who joins late starts at zero. The guest
therefore shows the host's clock. One reliable line, host to guest:

```text
RUNCLOCK|run|sequence|restart|time|running[|level:time,level:time]
```

- `run` and `sequence` are the run id and the sequence of the run launch, `restart` the common restart generation. A line with
  other values is dropped, and so is one that arrives during a restart. The link outlives a run, so the guest also forgets the
  last line when his own run is another one.
- `time` is the host's clock in microseconds, at most 100 hours. `running` is 1 while it runs.
- The host sends it once a second and at every start, stop and step back of his clock.
- The last field is the host's table of floor times (`gameTimePerLevel`), at most 64 rows. A level is letters, digits and `_`,
  at most 64 characters. It is sent when the partner is new, when a row is added and every tenth line. The guest does not
  change the row of the floor he stands on.
- The guest follows the slowest of the last eight lines, so he shows a little less than the host, and never goes back by
  himself. A distance of up to 2 s is closed at one and a half times the speed, also at the start of a run. A larger one is
  another clock (a late join, a Continue) and is taken over at once. Where the host's clock stands still both show the same
  microsecond.
- After 1.5 s without a line the guest's clock waits, after 30 s his own game counts again.
- The malaise stays with each PC. The game adds what the clock has gained since `Hero.oldTime` and asks nothing else, so the
  guest moves `Hero.oldTime` by the same amount as his clock. Only the time that his own game has counted is left between the
  two: his own shop stops the malaise as offline, the host's shop does not, and the time before he came does not count.
- `+runclock1` is optional. Without it each PC counts for itself. A handler that fails withdraws the token.

## GAMEFIXD — Rift portals

`INTERPORTAL|action|x|y|level` keeps its format. The point is now the place of the portal's own cell: a portal has no sprite,
and its old point was 0,0. Only `show` is sent, with every repeat of the interaction state as well, so a
partner who comes later sees an open rift. `close` was the end of the host's own challenge and must not close the partner's
rift. It is not sent any more, and a received one is ignored.

## Implementation review and evidence

- Reconcile the file lists of the later stages with these integration points before
  coding. The B54–B61 stages do not include edits to adjacent partials by default.
  B54 needs the join order in WireControl/World and extension validators. B55 needs
  [WirePayloads.cs:80](../parts/19-SyncFixes/CoopSyncFixes.WirePayloads.cs#L80)'s closed
  kind list and [Receive.cs:67](../legacy/server/server.NetNode.Receive.cs#L67)'s
  MOVE-only classifier covered. Include the SendPublic producer, HostSend sampling and
  ClientApply loop handling. B56–B60 need typed fields preserved through Protocol.Types,
  PendingState and deferred owners. B61 needs Receive and ReceiveInbox stamp changes.
  Add the files where required or prove equivalent coverage in the assigned
  hooks. Respect the serial chains and the shared patch data.
- Every implementation runs the full offline suite and build with parity, patch, IL,
  G6 and G8–G11 gates. Exercise patched validators and replay fixtures on both transports.
  Any drain, ordering or flush change also requires Test-ReceiveOrdering and **all**
  `tests/offline/shared-loot` suites and mutants. Use B01 allocation-free counters per
  5 s, register grammar and switches. Keep local input independent, exit and Collector
  rendezvous unbounded, live pause disabled, death before loot and credit only on Grant.
- Compare each implementation to its immediate predecessor after the B06 baseline.
  Quiet timing rows use five alternating A/B/A/B/A runs with median and spread. Include
  clean, delay (20,20,20,55,20,80,20,20 ms) and 1%, 3% and burst realtime loss.
  Probe off for counter runs. Reserve real two-PC Steam for M-STEAM. These
  are future acceptance checks. B53 ships no executable changes.

## B54 implementation evidence

Managed replays on the integration base `7a6832c9` plus B54, protocol 113 core only.

- [Test-Wire113](../tests/offline/Test-Wire113.ps1) checks the exact 109-byte state
  fixture, fixed-point boundaries and decoder rejection, physical ticket admission,
  rollover refusal, pre-FINISH queueing, retirement, probe ordering and the B48 timer.
  The private fan-out header participates in local budgeting only.
- [B16WorldJoin](../tests/offline/fixtures/B16WorldJoin.cs) records the reliable
  announcement before FINISH over memory TCP and simulated Steam. A delayed duplicate
  DONE across a birth can refresh the snapshot. The binding survives the original
  ACK only for the same owner. Both loss cases passed 49 checks.
- [PatchedJoin](../tests/offline/Test-PatchedJoin.ps1) refused protocol 112 on both
  transports, including with the current build string. The live PAIR domain moved to
  113 in FIX52, and [PairExchangeTests](../tests/offline/PairExchangeTests.cs) refuses a 112 proof.
- At 10 batches/s of 48 active states with 14 string bytes each, six host HIT lines/s,
  one probe and one reply/s, [Test-Bytes113](../tests/offline/Test-Wire113.ps1)
  gives 53,816 → 39,789 framed B/s for one recipient. The 102-byte ticket announcement
  is separate. This is a wire model. M-COUNT, LINK, M-NET-C/D-Q, M-SL and mixed-version
  UI acceptance still require the campaign.

## B55 implementation evidence

Managed replays on `21c4369a` plus B55, one recipient, both `TC_RX_DECODE_OUTSIDE_LOCK` values.

- [Test-MobMove2](../tests/offline/Test-MobMove2.ps1) holds both parser fixtures byte for byte,
  the round trip at every bound, the refusal of each attack case above, the budget formula against
  the encoder (41/42 rows are 1,092/1,116 B, 41 rows with four frames exactly 1,100 B), queue splits,
  the full table, the epoch gate on both transports without a FIFO slot, the 250 ms edge, resets and
  the folds of pose and animation. It also runs the stamped and addressed send path with and without
  B52 frame batches: two moves of 1,100 B leave as one packet, 1,101 B as two, and a definition never
  shares a packet with them.
- A definition can be lost while its ticket goes on, when Steam drops its queue in a path
  renegotiation. The host then sends each name again with its next use, and also after a contained
  frame exception has cleared the mob queues. An identical repeat is a no-op on the guest.
- [B16WorldJoin](../tests/offline/fixtures/B16WorldJoin.cs) joins over memory TCP and simulated
  Steam after the host has named two animations. Both definitions arrive between CSFTICKET and
  FINISH, also with a lost FINISH, and one named move then crosses the live link. So does a name that
  is new after FINISH, and its repeat after a recovered Steam path.
- Traffic model of a dense fight, 5 s at 60 level frames/s, LF and address included. With changes
  each mob changes its animation every 20 frames and repeats it twice. The eight definitions cost
  428 B once. They count in the saving and not in the B/s column. The text rows are pinned to a
  line that the B54 build wrote.

| Mobs | Changes | Link | Text MOBMOVE B/s, packets/s | MOBMOVE2 B/s, packets/s | Saved |
|---:|---|---|---:|---:|---:|
| 10 | no | both | 54,942, 60 | 18,240, 60 | 66.8% |
| 10 | yes | both | 55,881, 60 | 18,552, 60 | 66.6% |
| 50 | no | Steam | 274,555, 300 | 82,320, 120 | 70.0% |
| 50 | yes | Steam | 279,319, 300 | 83,352, 120 | 70.1% |
| 50 | yes | TCP | 273,199, 120 | 80,328, 60 | 70.6% |
| 96 | no | Steam | 525,156, 530 | 155,520, 180 | 70.4% |
| 96 | yes | Steam | 534,615, 539 | 157,416, 180 | 70.5% |
| 96 | yes | TCP | 522,381, 180 | 151,320, 60 | 71.0% |

- Behind the framing a received line costs one allocation. It is the copy that the epoch gate takes
  of the inner text of every mob line, as before B55 (2,152 B for 41 rows). Decoding, mailbox and
  drain allocate nothing. On a shared machine a row takes 120 to 180 ns to decode (text 600 to 870 ns)
  and 470 to 830 ns with gate, mailbox and drain. The sender allocates the finished line only.
- Audit A13 was still open on the base. A pose and an explicit animation now have separate clocks
  on the guest, so a state behind a newer move still delivers its animation, and an older one of
  either kind never replaces a newer one. A state cannot say how a clip plays, so a change that
  only a state carries still loops, as before.
- A boss one-shot is forced once. The guest keeps the native clip that shows the host's animation,
  whether it played it or found it on the sprite. Only a clip whose own play count has run out may
  be followed by a local one. Any other local change is repaired as before. This needs no clock:
  mobs run with a `genSpeed` of about 0.5, and `play` can put a registered transition in front.
- The rows name neither generation nor world. The host therefore encodes them only for the
  generation of its published authority, and a guest binds them only to its live ticket.
- M-COUNT, M-NET-C/D-Q, M-NET-L, M-COMBAT and the visible refusal of a build without `+move2`
  still require the campaign.

## B56 implementation evidence

Offline only, on `1830820d` plus B56 parts C to L. The guest's ring is in
[GuestStrikes.Ring.cs](../legacy/Mobs/Combat/GuestStrikes.Ring.cs), the replay in
[HostStrikes.cs](../legacy/Mobs/Combat/HostStrikes.cs), ranges and spelling in
[CombatRecords.cs](../legacy/Mobs/Combat/CombatRecords.cs).

- [Test-HitVerdict](../tests/offline/Test-HitVerdict.ps1) runs both seats in one process: native strike order on the
  guest, the real line, admission, host replay, answer, guest settle. It runs with `TC_MOB_KILL_PENDING` unset and 0
  and with both `TC_RX_DECODE_OUTSIDE_LOCK` values. On the build before B56 the guard, ice, elite and DoT rows fail.
- [Test-Wire113](../tests/offline/Test-Wire113.ps1) `Test-Combat113` puts every shape and every refusal of B56 through both
  places that decode, and compares them: spelling and range of each field, the reserved tag bits, wrong roles, two events
  in an entry, heads, one bad row in a line, 8,192 B exactly and one row more.
- [Test-HitBatching](../tests/offline/Test-HitBatching.ps1): strikes keep their order in front of any other ordered line,
  a line splits at 8,192 B with multibyte signatures, and writing a strike or an answer allocates nothing but the line.
- The wire model of B54 with one answer per strike in place of the old hit line gives 39,987 framed B/s.
- **Native facts from the bytecode.** Front, back and shield blocks (f6815 to f6817) ask `isFacingAttack` and never
  `getFromX`, so the host answers that question with the side in `dir`. f6817 is false without carrier and source, and for a
  projectile more than 0.4π from the horizontal. Damage types are compared as objects, so the
  replay uses the game's own enum values. Entity.fixedUpdate ticks nine affects through `createFromDot`: 75, 88 to 91, 93,
  102, 130 and 133. MobAttackTarget.updateAffixes (f21275) forces a critical for electricity on a wet enemy, and
  computeBonusMul (f6806) adds 0.12 for fire on an oiled one. Both ask only for the damage type and run before
  computeReduceMul (f6808), where the replay gets its type. applyNetworkingPerk (f21281) runs for every hit on a mob with
  affect 87 and asks for no owner.
- The host answers `gone` for a second strike of the frame that killed, and for a strike whose own Shatter killed the enemy
  first. An enemy whose death the game prevents answers with
  its HP. A strike that sets off another host strike (Shatter) produces its own record with actor 1.
- [Shared Loot](../tests/offline/fixtures/SharedLootTransactions.cs): neither a queued answer to a kill nor the frame that has
  settled it lets a following grant pass. Only the death does. Two mutants that release it early fail the row.
- M-COMBAT, M-COUNT, M-NET-C/D-Q, M-SL and the refusal of a build without `+hitres1` still require the campaign.

## B57 implementation evidence

Offline only, on `b8716926` plus B57. The capture is in
[GuestStrikes.Push.cs](../legacy/Mobs/Combat/GuestStrikes.Push.cs), what the replica follows in
[OwnPush.cs](../legacy/Mobs/Registry/MonsterSynchronization.OwnPush.cs), the host's part in
[HostStrikes.cs](../legacy/Mobs/Combat/HostStrikes.cs) `Push`, the bits of a throw in
[CombatRecords.cs](../legacy/Mobs/Combat/CombatRecords.cs).

- [Test-HitImpulse](../tests/offline/Test-HitImpulse.ps1) runs both seats with their own clocks and a link with delay. Each
  seat steps as Level.update (f2386) does and moves its enemy as Entity.updatePositionXY (f949) does. The strike, the
  lines, admission, replay, answer, poses and correction are those of the built DLL.
  `TC_MOB_KILL_PENDING` 0 and `TC_MOB_PREDICTION_DISABLE` 1 have runs of their own. On the build before B57 the rows for the unit,
  capture, own pushes, dive attack, slam and partner recoil fail.
- At 30, 120 and 250 ms RTT the replica stays within 0.5 px of the offline way after one push, on both axes and also with the vertical
  sync setting, and within 24 px during a combo of 5 s on a walking enemy, also with a partner who pushes it either way.
- A verdict that comes one round trip late leaves the replica less than 1 px beyond the place where the enemy stops. The
  velocity in the poses tells of the push first, but only once a push can have come back.
- [Test-Wire113](../tests/offline/Test-Wire113.ps1) checks ±4096 and 4097 and the spelling of a throw in both places that
  decode.
- **Native facts from the bytecode.** Entity.bump (f833) multiplies by 1 − resistance, and by 0.1 with affect 15. It does nothing on a
  dead enemy and with affect 80, and it ends affect 74. Entity.bumpAwayFrom (f835) goes through it. Mob.getBumpResistanceFactor
  (f1107) leaves a third of the resistance with affect 104, not on elites, and a quarter with 74 (f834). Mob.setElite (f1001) raises it to at
  least 0.75. Mob.onDirectHitFromHero (f1076) bumps nobody. Mob.onBreach (f1077), Skull, Bomber and Demon.onDamage (f21006, f8147, f20023) and
  Enforcer.applyAttackResult (f20087) bump the struck enemy itself, all inside AttackTargetImpl.applyHit (f6812). Skills are processes. Their
  lunges run in OldSkill.execute (f1505), or in dynOnAttackAnim and dynOnChargeComplete out of OldSkill.update (f1527), never in
  Mob.fixedUpdate. Mob.onTouchWall (f1093) asks for the highest value of affect 104, hits, stops the enemy, bumps it off the wall with 0.2 and removes the affect. Mob.onTouch
  (f1078) does the same with 105 to both enemies. With 104 it needs a cooldown that only the Hand Hook sets.
- M-COMBAT, M-COUNT, the FTIME line (rate near 60, dxUnit near 12) and the refusal of a build without `+recoil1` still
  require the campaign.

## B58 implementation evidence

Offline only, on `4172d39b` plus B58. What the guest sends and what it waits for is in
[GuestStrikes.Control.cs](../legacy/Mobs/Combat/GuestStrikes.Control.cs), what a keyframe may do to its enemy in
[OwnControl.cs](../legacy/Mobs/Registry/MonsterSynchronization.OwnControl.cs), the host's part in
[HostStrikes.cs](../legacy/Mobs/Combat/HostStrikes.cs) `Control`.

- [Test-CcIntent](../tests/offline/Test-CcIntent.ps1) runs the two seats and the link of Test-HitImpulse. An affect has its native
  time (f888: resistance, the longer time wins, nothing on a dead enemy) and runs out by frames (f907), the waiting time of a strike by
  real milliseconds. It runs with `TC_MOB_KILL_PENDING` unset and 0 and with `TC_RX_DECODE_OUTSIDE_LOCK=1`. On the build
  before B58 110 of 145 rows fail: stun, freeze, root, petrify, parry, grenades, trap, door, and an enemy that hits back.
- At 120 ms RTT the guest's enemy is free 67 ms after the host's (four affects), without a gap in between.
- **No enemy stays controlled.** A row each for a refused and a lost strike, one that arrives after the guest has given it up, a
  rebind, a reconnect, a restart without a new ticket, a disposed level, a lost connection, a frame error that clears the queues, the death of
  the enemy, a downed guest, a paused host and a keyframe that never comes. The rooms go through the production level change: the guest
  leaves for a side room and comes back, with his strike answered or lost, and the host leaves with it answered or under way. The host's
  effect has at most 10 s from the strike. What a keyframe installs on
  the guest had 99,999 s before. For these four affects it now has 12 s, and every further keyframe that names the affect renews them.
- A door smashed from either side stuns both enemies behind it on both seats, once each. [Test-DoorWorld](../tests/offline/Test-DoorWorld.ps1)
  sends the real INTERDOOR line: the other seat's door never touches an enemy, also when that player enters the room later.
- Until the strike arrives the host's enemy goes on: 8, 12 and 20 px for a walk (0.08 cells per fixed step) and 39, 59 and 98 px for a
  lunge (0.4) at 30, 120 and 250 ms RTT. Up to GAMEFIXB the guest's enemy went with it in its ice. Now it stays, and the two meet by at
  most 0.5 px in a step while it is controlled and 4 px in a step afterwards.
- [Test-Wire113](../tests/offline/Test-Wire113.ps1): 10,000 passes and 10,001 is refused in every field, and so is dmg 0 without an
  effect, in both places that decode.
- A frame with eight strikes, a stun, their answers and the questions of the enemy's touch allocates nothing.
- **Native facts from the bytecode.** Entity.setAffectS (f888) keeps the longer time for all four and asks getAffectResist. Shock (93)
  stuns by a call of its own. Mob.setAffectS (f1081) shortens a petrify after a petrify, unless resistance is ignored. Imp.setAffectS
  (f20340) shortens the other three in front of that and gives the third call within 15 s nothing, whoever calls, so a keyframe
  renews an effect with Entity.resetAllAffectToTime (f884). Door.onDie (f6938) bumps with 0.4 and stuns for 3 s what stands up to 7 cells
  behind the door in the direction of the last blow, which Door.onDamage (f6934) writes. A thawed enemy (f1080) stuns itself for
  0.6 s and is slow, on both seats.
  Items set their effects right after the hit, in AttackData.onHit or, like RootBomb (f23057), right before it. The random stun of a
  direct hit comes from postHitResultUpdate (f21279) and only with a Hero as its source, so the host's replay never rolls it.
  BaseShield.applyStunAndBumpFromParry (f4897) halves the attacker's own speed, bumps it with 0.05 and stuns it unless the attack has
  tag 22. RootTrap.fixedUpdate (f18400) hits its victim once, holds it as long as its cooldown 132120576 lasts and renews a root of 0.4 s in
  every step.
- M-COMBAT / parry/freeze and the refusal of a build without `+cc1` still require the campaign.

## GAMEFIXB implementation evidence

Offline only, on `5a446790` plus GAMEFIXB. No shape, token or limit changes. What is new on the wire: strikes with dmg 0 for an item
that acts on a blocked hit, and `kx,ky` and control on bosses and encounter parts, which the host no longer ignores. The rules are in
[Enemies on the guest's screen](design/combat-authority.md#enemies-on-the-guests-screen) and [Bosses](design/combat-authority.md#bosses).

- [Test-GuestEnemies](../tests/offline/Test-GuestEnemies.ps1) runs the two seats and the link of Test-CcIntent. On the build before it 61 of
  83 rows fail: phantoms, blocked kicks, bosses, the partner's numbers, the floor and the wind-ups. In Test-CcIntent the rows for an enemy that
  is stopped in its walk, its leap or its flight fail there. The rows for planned enemies, attacks without a cue for the wind-up and moves of a boss's
  own pass there and guard against a rule that is too wide.
- A minute beside a Spawner leaves up to 40 enemies on the guest's screen that nobody can hurt. Now none. The host's game bears about 50 in that
  minute, the guest sees every one of them, and at the end both rosters are equal.
- An enemy that is frozen in a leap onto a platform, on its way up a slope or off a ledge ends at the host's place in one move, in steps of 12 px at
  most, at 30, 120 and 250 ms RTT.
- 24 attacks in a row with cues that are 0 to 14 ms late: 17 wind-ups seen before, 24 now, and no blow without one.
- [Test-RoomOwners](../tests/offline/Test-RoomOwners.ps1) `SleepingCorpse`: a late join through the real transfer, with an enemy that the host
  had killed far away from the guest. `HeldBirth`: the host walks out while an enemy of the guest's own waits for its row, with the real gate of the
  join in front of the frame's consumer, and a shop's mimic stays the guest's through both changes.
- **Native facts from the bytecode.** `DecisionHelper.getBest` (f8294) returns nothing for an empty list, so a Spawner without a range bears nobody and
  its timer never starts. Every other *enemy* bears its helpers in a skill, in a callback of a bullet or a timer, or in a scene. But interactives, managers
  and malaise bear enemies too: `Level.attachMob` (f2366) for the statue (f24291), the elite shrine (f11733), the egg in a wall (f25077) and the Sanctuary
  (f23264, f3267), CrowManager (f18591), ShopMimicManager (f18867), ImpAltar (f24215), the training room (f24868), chests (f9521), and
  MoreMobs and MobBecomesElite (f34300, f34291). All of them end in the constructor of
  Entity, which registers the enemy before it has a level. `OldSkill.isReady` (f1515) asks for the cooldown, the charge and `active`.
  `OldSkill.resetCoolDown` (f1508) calls `dynOnCoolDownComplete`, as the end of the cooldown does.

## FEELA implementation evidence

Offline only, on `2955fc56` plus FEELA. Nothing changes on the wire. The rules are in
[A broken attack](design/combat-authority.md#a-broken-attack) and [The phases of a boss](design/combat-authority.md#the-phases-of-a-boss).

- [Test-GuestFeel](../tests/offline/Test-GuestFeel.ps1) runs the two seats and the link of Test-GuestEnemies at 30, 120 and 250 ms RTT. On the build
  before it 89 of 121 rows fail. The other rows pass there and guard against a rule that is too wide.
- The fixture transcribes `Boss.bossLevelUp` (f4448), the health at which each boss changes its phase, what the class asks before that, and `Mob.onBreach`
  (f1077). The eye of the Giant is not an enemy of its own there. That the native calls draw, shake and sound on the guest's copy still needs
  the in-game check.
- A refused blow comes 83, 183 and 300 ms after the strike.
- The loading screen: every map of a floor had half a second of its own for the guest's shaders, 3.5 s for seven maps. Now one loading screen has half a
  second in all. The rest of the 753 materials comes later in two ways that cost the player nothing. While his door waits for the host's line under the cover
  (`HeldTransitionFrames`, 32 to 126 frames in T1-F), each of these frames prepares for about 33 ms. And the next loading screen begins with the
  enemies that he has met without a prepared material. Nothing is built while he plays. Until its material is there, such an enemy is drawn at its raw
  place without the smoothing, as before on the first floors of a session.
- The mode `LoadingScreen` of [Test-MobShaderCache](../tests/offline/Test-MobShaderCache.ps1) builds floors with 3, 7 and 10 maps through the hook of
  `Level.entitiesPostCreate`, with a real host node and a real guest node, and 11 ms for each material. An enemy that he meets on one floor is smooth on the
  next one, the Concierge (place 218 of the catalog) too. On the build before, that took one floor more.
- In T1-F 79 maps in one session cost the guest about half a second each, 39 s in all, and the catalog was still not complete, although an earlier run
  (b11a) had prepared 26 materials in half a second. One cause is closed: `HashlinkObjManager` of the loader cuts off the managed wrapper that the mod
  holds when an older one of the same object is collected. Then the file cache or the driver looked like a new one, and everything started again. They
  are compared by their native address now. Whether that was the cause, `generation=` in the line
  `MobShaderCache` shows in the game (`COOP_FRAME_STATS=1`).

## B59 implementation evidence

Offline only, on `21c4369a` plus B59. The rules are in
[LiftPrediction.cs](../src/Network/LiftPrediction.cs), the wire and native parts in
[ElevatorProtocol.cs](../parts/19-SyncFixes/CoopSyncFixes.ElevatorProtocol.cs) and
[Elevators.cs](../parts/19-SyncFixes/CoopSyncFixes.Elevators.cs).
`COOP_SYNC_DISABLE_ELEVATOR_REQUEST=1` or three faults withdraw the token.

- [ElevatorRideChecks](../tests/offline/parts/19-SyncFixes/ElevatorRideChecks.cs) replays one
  press through the real messages, pacing and bookkeeping of both seats. The native lift is
  transcribed from the game's bytecode (`SimpleElevator.onActivate` f@17642,
  `Elevator.fixedUpdate` f@8051, `onArrival` f@8047, `Entity.updatePositionXY` f@949). Each cell
  is the worst of both directions, 6 and 24 cell shafts and four host phases, with the rider
  aboard. A frame runs the native update before the pump, as in the game, and half of the
  presses fall between two physics ticks. "Lost" drops the first moving STATE, or for a refusal
  the next STATE.

| | RTT 30 | RTT 80 | RTT 200 |
|---|---:|---:|---:|
| Local start without `+liftreq1`, ms | 67–117 | 117–150 | 250–283 |
| Local start with it | next physics tick, ≤33 ms | next physics tick, ≤33 ms | next physics tick, ≤33 ms |
| Echo after, ms (lost) | 67–117 (167–217) | 117–150 (217–250) | 250–283 (350–383) |
| Lead at the echo, px (lost) | 2.4 (5.0) | 4.2 (8.2) | 16.0 (25.0) |
| Blend, ms (lost) | 33–167 (33–167) | 167 (167–200) | 333–367 (333–400) |
| Largest change of the rider's step between two ticks on confirm, px (lost) | 0.9 (1.4) | 1.5 (2.1) | 3.1 (3.6) |
| NACK: after ms, lead px, worst return step px | 83, 1.4, 0.3 | 133, 2.8, 0.6 | 250, 12.9, 2.6 |
| Timeout: after ms, lead px, worst return step px | 333, 20.5, 4.1 | 333, 20.5, 4.1 | 433, 34.8, 7.0 |
| Largest change between two ticks on NACK / timeout, px | 1.2 / 8.1 | 2.0 / 8.1 | 5.7 / 12.1 |
| Echo up to 300 ms after the deadline: written step px, backward snaps | 0.5, 0 | 0.5, 0 | 0.5, 0 |
| Guest stalled for 250–600 ms after the press: timeouts, backward snaps | 0, 0 | 0, 0 | 0, 0 |

- Confirm, NACK and timeout never move the rider by a written position. The exact rest tuple at the
  end of a way back is less than 0.01 px away. On confirm no tick goes backwards, none is slower
  than half of the lift's own pace, and no later STATE of the ride snaps. The 0.5 px of a late
  echo are the first host tick on a lift that rests again, as without the token. After a stall of
  the guest a host that is 48 px or more ahead is corrected forwards at once, also as without it.
- **Confirm.** The guest takes the host's velocity at the echo and loses the lead by a lower
  velocity in the next native ticks. At full speed the same lead would be several cells. Half pace
  is the floor, so a long lead takes more than the 150 ms.
- **Way back.** The native lift carries the rider back in five physics ticks (167 ms, at most one
  cell per tick), then the exact host tuple is written, including `yr=1`. A drawn offset over an
  immediate restore was rejected. `Hero.postUpdate` f@2142 places the head, the weapons and
  the scarf from the hero's sprite before any hook after it, so a later offset would tear them off.
  A late echo of the same trip turns the lift round where it is and blends like a confirm. The pad
  drops its ride before the tick that lands. That tick mostly ends exactly on the floor the rider
  never left, and an arrival there would give a stop pulse.
- **Deadline.** The pump reads the clock after the messages of the frame. The native update comes
  first in a frame, so a stalled guest would otherwise time out with the answer in its queue.
- **Pose on the host.** For a `+liftreq1` guest the pose may also lie further along the shaft, up to
  its middle. Its own lift has carried it on while the ACT was under way. Everybody else keeps the
  48 px of B08.
- **Duplicate track.** The one-match rule is tested with no, one and two lifts of a track. Two give a
  NACK on the host and no prediction on the guest. No fixture builds two native lifts.
- Larger errors, a reversal and a stop take the B08 correction at once, without an extra ease.
- **The rest of the ride (GAMEFIXD).** In the in-game check the rider stepped back one tick on 2 of 19 rides. The echo came
  with no lead, so the prediction ended. The next STATE was two ticks old, more than the deadband allows, and was written.
  The prediction now stays with the lift until the stop. It ignores a STATE within the deadband and blends any other one of
  this trip. A lift ahead of the host by up to 240 px only slows down, to half pace at least. Behind him it still jumps at
  48 px. A ride of the host's start is followed in the same way from the first STATE outside the deadband. The replay runs
  6,912 rides with a host that stands still for 70 to 170 ms and up to 70 ms of jitter: 3,394 stepped back before, none does
  now.
- Counters are in the [LIFT group](log-grammar.md#lift-starts). M-LIFT and U11-elev with delay and
  loss still have to show the start, the echo and `backSnap=0` in ten rides.

## LIFTA — Separated players, bank and castle lifts

No new line, kind or field. Offline evidence only.

### Ordinary lifts while the host is in another room of the floor

The host answers an ACT for his own floor key only, so a guest in another room never got an answer.
The guest now runs these lifts itself, as offline. There is no ACT, no prediction and no RIDE.

- `HostElsewhere` takes the first of two signals. The host's `ZROOM` marker names another room of
  this map (`CoopBranchVisibilityRules.Relate`), or his `CSFEPOCH` announcement does (the test of
  HOT1). The marker comes when the maps switch, the announcement 0.3 to 0.4 s later, after the
  cinematic behind the door. On his way back the announcement decides, because his lifts answer
  only from then on. Silence never counts.
- The signal releases an open B59 start. The lift goes on without a way back.
- The host's map stands still from the start of the transition, 0.3 to 0.5 s before the marker. An
  ACT from that time gets no answer. If the wait of B59 ends before the marker is there, the start is
  taken back. The table gives the length of this window.
- When the host is back in this map, the guest sends SUB at once. His first valid STATE takes a lift
  over if nobody is in its shaft. With the local player in the shaft the lift stays the guest's until
  both lifts rest on the same floor or the player leaves. A STATE of a resting lift that does not fit
  yet waits for the next tick. A press on such a lift runs it natively. Neither player is drawn on the
  other's copy.
- If both lifts rest on different floors and the guest stands on his, he sends an ACT, at most once a
  second. With `+liftreq1` the host accepts it from the other end of the shaft too, unless he is in
  that shaft himself. His empty lift comes to the guest, whose own does not move. Until it is there,
  or while the host stays in the shaft, the two players see this lift on different floors.
- [ElevatorRideChecks](../tests/offline/parts/19-SyncFixes/ElevatorRideChecks.cs) compares each ride
  with the same press offline, tick by tick, in both directions, with 6 and 24 cell shafts and four
  host phases. The door times are those of the game's logs.
  [SeparatedRooms](../tests/offline/Test-SeparatedRooms.ps1) presses a lift on two real seats in
  every separation of HOT1. Its case `RoomMarker` sends the real `ZROOM` line.

| At RTT 30, 80 and 200 | Before | Now |
|---|---|---|
| Press with the host in another room | no start | next physics tick, 0 px off the offline ride |
| Host returns at any point of the ride | no ride | 0 px written, the ride ends as offline |
| Host returns, his lift at the other end, the guest stands on this one | rider moved by up to 576 px | 0 px, the host's lift comes to him |
| Host goes through a door around the press | way back after 300–400 ms | the ride goes on if the marker arrives within the wait |
| Presses that are still taken back then, slowest door (0.5 s to the marker) | all without an answer | those within 280, 320 and 340 ms |
| Empty lift follows the returned host | with the next SUB, up to 1 s later | after 100, 133 and 267 ms |

### Bank lift (`MultiFloorElevator`) and castle lift (`PurpleElevator`)

They do not fit the CSFEL1 tuple. The bank lift has a floor index, a door per floor and a choice of
direction. A button can raise the top of the castle lift, and with it the track text. The old path
replayed `onStep`, which is the crush test and starts nothing, and the host wrote his platform
position into the guest's lift.

- Each player runs an own copy. `INTERELEV` is sent on the first step of a ride only. X is the column
  of the lift. Y is the platform height at the **end** of the ride (`Elevator.ty`), so the point
  names the floor.
- The receiver takes the lift of that column whose shaft has this floor. The bank lift gets the call
  of the door there (`onDistantTrigger` f@23330). It closes the old door, sets the floor and carries
  a rider along. The castle lift gets what its button writes (`PurpleElevatorButton.onActivate`
  f@24441): target, direction and, for a button above the shaft, the new top.
- The host answers every accepted ride of a guest with the target of his own lift. If both start at
  once, both lifts end on the floor of the last message that the host handled.
- The castle lift takes a new press in the shaft (`PurpleElevator.isReady` f@17648). The guest drops
  an answer to a ride that he has replaced since, so his platform does not turn back under him. A
  ride without an answer counts for 1.5 s.
- The partner hears the ride. The door plays the start and the chains itself. For the castle lift the
  receiver plays them as `SimpleElevator.onActivate` f@17642 does.
- `INTERELEVSTATE` is neither sent nor applied for these two types. Nobody writes a position.
- A ride made while the players are apart is not repeated. The next ride brings both lifts to one
  floor.
- Speed follows from the shaft height, so both copies move alike, one way of the link apart.
- `PurpleElevator.onArrival` f@17654 also runs on the copy without a rider. The first arrival at the
  bottom sets the story counter `purpleElevatorFirstStop`. It only gates the short jolt of
  `BrokenElevator`, which a player who was not aboard does not see later.
- Audit case `Lifts` of [Test-PairNative](../tests/offline/Test-PairNative.ps1) runs two seats.

## NET13 — Collector room changes

Only the Collector adds an optional final field to the existing dot-separated boss state.
For example, `bb:1.bid:17.bp:2.bcs:1:1` becomes `bb:1.bid:17.bp:2.bcs:1:0` when the host
resumes fighting. In `bcs:visit:safe`, visit is decimal native `stepPhase2` (0 before the
first visit) and safe is exactly `0` or `1`. A change of safety invalidates cached state.
For this boss `bp` describes the host. A snapshot never writes the guest's room.

For a wave the recipient needs one `bb:1`, one `bp` in 1–4 and one complete `bcs`
with visit 1–1,000,000. Only room 2 can be safe. Visit 0, missing or truncated
extensions and doubled states cannot release a wave. Keep the highest visit per
Collector even during a local cinematic. For that visit a release supersedes
protection. The latest state may be the only sample delivered, e.g.
`bb:1.bid:17.bp:3.bcs:1:0` after the host has left the first wave.

The cinematic still defers application and deduplication. Recheck after the guest's
native switch and after Collector.setReady, which counts room 2 again if the guest
was still reading. Keep the visit established by the switch until a newer host
visit arrives. An older release cannot shorten the next wave. Only a live, locally
protected Collector can run `backToFight`. Repeated state cannot replay it. No
snapshot starts a room change or makes a fresh boss ready.

The existing signed `data` on `@oldprep:switchRoom` carries
`1000 * priorVisit + 100 * from + 10 * drink + destination`. At prepare the host has
priorVisit 0–999,999, from 1–3 and drink 1–4. Destination is 4 for drink 4, otherwise
`from % 3 + 1`. For example, 1244 goes from room 2 to the final room after one visit
to room 2. Zero (old sender), wrong range or inconsistent destination leaves native
inputs alone. Normal boss sequence checks still apply. The guest keeps the value on
that OldSkill and restores the three inputs just before native execute. Native code
increments phase once and selects both battleZone and spawnHero, whether the snapshot
arrived before prepare, during charge or after execute. The execute cue adds no step.
Before the boss identity is known, the same data at its destination also rejects a
repeat prepare. The host cannot start another switch while safe. A valid later
switch therefore ends protection for its prior visit before native placement,
even if the guest missed the release state entirely.
No protocol number, frame layout or saved data changes.
