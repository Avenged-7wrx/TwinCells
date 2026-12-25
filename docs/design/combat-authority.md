# Combat authority from Beta 1.2 to 1.3

**B53 design. Combat part reviewed 2026-12-22 against `21c4369a`, before B56.** Read with
[protocol 113](../protocol-113.md). The B56–B58 sections below replace the B53 proposals. B17, B19 and B48
describe what 112 does. B56, B57 and B58 are implemented. B06 measurements and native acceptance are still open.

| Stage | Player-visible change | Authority and enablement |
|---|---|---|
| B17 · 112 | keep the local loss on the HP bar, show partner hits | limited positive guest life clamp |
| B19 · 112 | stale hits cannot undo newer HP | local order at typed admission |
| B48 · 112 | ordinary predicted kill stops threatening the guest | reversible presentation, off by default until B56 |
| B56 · 113 | the shown number is the applied number, kills stay final | guest sends finished damage, host resolves and answers per strike |
| B57 · 113 | knockback plays as motion on both screens | guest reports its push, host applies native bump |
| B58 · 113 | stun, freeze, root, petrify and parry reach the real enemy | guest reports, host applies natively with resistance |

B17, B19 and B48 change no wire field. B54 alone bumps `Product.Protocol` and supplies
ECHO. Later batches append to the 113 changelog. Both players always update together.
Never send new events to 112. Use the negotiated profiles in the wire specification.

## What must remain true

1. Local input, native contact feedback, dodge and parry proceed immediately. The host
   simulates without an added frame. Only movement may bypass the ordered **mob** inbox.
   No fixed mob interpolation delay, unbounded drain, exit timeout or live pause.
2. Host HP, immunity, defense, phase, threat, status effects, reward and death are canonical.
   Maintain separate guest values for last accepted host HP/max, pending local display
   and actual replica life. Never turn a predicted value into input to the host's HP,
   phase or reward calculation. No rollback replays native damage or a missed attack.
3. **Three groups of mobs.** *Ordinary*: current, live, unambiguous and safely bound, not an elite.
   Full prediction, including the kill mask. *Elite*: the same without the kill mask. HP ledger, knockback,
   control and strikes during a host popup work, and a killing blow only holds 1 HP and blocks its attacks
   until the host answers. *Excluded*: bosses, Giant Eye and encounter parts, Beholder tentacles, Medusa,
   boss-room Amazons, Dooku, pending culled deaths, unbound or retired replicas. For them keep the
   [boss and Eye restoration](../../legacy/Mobs/MonsterSynchronization.HostSend.cs#L169) immediately after
   local damage. Recheck the group at apply. From B56 on one shared predicate decides it.
4. Bind mutable state to physical connection incarnation, full CSF ticket, generation,
   sync id and reciprocal birth. Use an additional local binding revision to invalidate
   delayed callbacks. An id is unique for one birth in that ticket. New logical births
   require a new id or ticket. Never infer identity from proximity, a pointer or a
   repeated Continue level token. Hold no recycled AttackData. Network threads copy
   scalars only. All native calls run on the game thread outside transport locks.
5. The terminal signal is the existing reliable **host MOBDIE**. Keep host tombstones,
   accepted zero-life repair, bind-time death checks, the boss watchdog, culled deferral
   and retired story receipts on their existing guarded paths. No new death message,
   guest death credit or loot side channel. A lethal verdict cannot execute death.

## B17 — Nonlethal floor and partner feedback

**Correction, verified 2026-12-22.** Entity.applyAttackResult (f852 ops 207–225) writes life before it calls
onDamage. The hook therefore reads post-hit life, `life >= before` is always true for a nonlethal strike
and the floor below was never recorded in the real game. The offline fixture used the opposite order.
B56 replaced the floor with the ledger described there. The table remains as history.

Keep `clientPendingLocalLife` by Mob reference under the registry Sync lock. Check the
binding before each transition. This floor is a temporary cap on **positive native life**
and the bar. The canonical host cache stays untouched.

| Current state and event | Next state and write |
|---|---|
| Clear, no send, held, suppressed echo or excluded | Clear. Keep existing restoration. No speculative entry. |
| Clear or Pending, actual SendClientHit for local nonlethal loss | Require 0 < post < pre. Store min(unexpired pending life, post) with fresh deadline. |
| Pending, positive host HP above pending | Cache host HP. Write the lower pending HP within max life. Never raise an already lower speculative value. |
| Pending, host HP ≤ pending and positive | Clear, apply that authoritative value. A partner hit or DoT may satisfy this heuristic. |
| Pending, deadline reached | Clear before next draw and restore freshest valid host life, even when higher. Count this correction. |
| Any, accepted death, zero repair, rebind or cut | Clear, give the authoritative lifecycle precedence. No clamp to one on a host zero. |

Use monotonic local time. At B17 the lifetime is 400 ms from the actual send call.
A call alone cannot prove transport admission. Never start the timer on held input.
Clear in ClientBirth bind, MoveHeldBirthHits, ResetClientBirthsLocked, untracking,
ResetMobTrackingLocked, generation/restart and disconnect. The later correlation stage
tracks each sent sequence separately.

For an accepted visible partner HP drop, remember whether a local floor existed **before**
applying the answer. If none, play one cosmetic flash and a PlayerTint number for the
actual decrement. The game shows every hit, so the limit belongs to the screen and not to one mob: 30 numbers
at once and 60 a second, and ticks of fire or poison leave 15 of them to strikes. Up to GAMEFIXB it was ten per second
per mob, which swallowed every second hit of a fast weapon. Never call onDamage, wake an offscreen
mob or replay a hit to produce a number. This attribution is approximate until B56.
Test the native blink/number hook and fail closed to the HP bar if unavailable.

### Held input and B23

VERIFIED [ClientHits.cs:10–65](../../legacy/Mobs/Registry/MonsterSynchronization.ClientHits.cs#L10)
has 256 held slots, a 15 s deadline and rebinding. A held hit has no result yet.

- **Captured → Held** on missing id, closed client wire or older work ahead. Keep identity,
  source, timing, position and damage scalars. At B56 also preserve the original resolved
  terms, never the mutable attack or a factor computed later. Do not spend a sequence,
  lower life, hide a target or queue an effect before a real send.
- **Held → Sent** once on the same live verified birth, fresh eligibility and open ticket,
  FIFO order. B17 never backdates a floor for a retry. **Held → Dropped** on full queue,
  deadline, death, ambiguity, different birth, world/session change or failed send.
  Show a quiet miss/clear provisional feedback. Do not retry an uncertain native effect.
- Collect a frame of distinct strikes in order, flush before later attacks, MOBDIE or a
  level cut. No summing hits by mob. Keep the lighter state and full repair when necessary.
  B23 stops unused guest affect reports. Keep its shorter hold threshold behind the
  default-off switch (initial trial 1 s). Final cutoff **TBD after B06** — M-COMBAT /
  held-hit ages. No retroactive CC from an expired action.

## B19 — Ordered authority independent of motion

VERIFIED [FrameConsume.cs:24–36](../../legacy/Mobs/MonsterSynchronization.FrameConsume.cs#L24)
consumes states before hits, with moves, attacks and deaths between. The guest hit path
updates target health, birth memory or a pre-state cache before writing the actor.
A guard on the final setter alone cannot repair a stale cache.

1. Under NetNode `_sync` assign each accepted reliable state and hit **row** a strictly
   increasing per-link i64 when it enters its typed queue in
   [ApplyMobTraffic](../../legacy/server/server.NetNode.Protocol.Incoming.cs#L184).
   Preserve wire order within a batch. Carry the ordinal through PendingState, folds,
   deferred-owner Hold/RememberState, pre-state hits and delayed application. It never
   appears on the wire. No ordinal for a MOVE. Never renumber at consumption.
2. For each binding retain `lastHpOrdinal` and `lastMetaOrdinal`. Apply positive HP/max
   only if strictly newer, including legitimate healing. Advance the cache, remembered
   birth, target and native presentation through one decision with B17/B48. Suppress stale
   writes in every mirror including part 19 `MergeReliableHealth`, `EliteFencePendingPositiveLife`
   and `FenceDeadStates`. Recheck before a deferred write. Preserve every guest intent
   on the host. This filter applies to guest consumption of host authority.
3. Keep the host-time pose/anim guard separate. A stale transform may carry newer
   explicit shield, phase, platform or affect metadata. Apply that payload once if
   newer, retaining deduplication, culling and cinematic deferral. An omitted payload
   leaves the metadata ordinal alone. An explicit clear advances it. Never replay a
   previous transform to install fresh HP.
4. **Death wins.** Never suppress a legitimate authoritative zero/forceDie or MOBDIE
   using a positive HP watermark. Check current birth, phase successor and existing
   authority gates first. Fence later positives on a concluded birth. A successor
   receives its own valid binding. Clear per-actor guards on rebind and tracking reset.
   Reset link order only with queue retirement on a link/world/epoch cut.

Example trace with an empty pending floor. Admit hit 70 at ordinal 21 and state 60 at
22. Even if state consumes first, the hit cannot raise either cache or replica to 70.
Swap the ordinals and 70 wins. A move at host frame 102 can retain its pose when the
state at frame 101 carries the newest shield. A death between these records cannot be
undone. Repeat with an owner unbound until the following frame.

## B48 — Reversible kill-pending

After B17 and B46, inner SwitchTable switch **off by default**. With it off retain
[guest death suppression](../../legacy/Mobs/MonsterSynchronization.DeathHooks.cs#L78).
With it on, test the following transitions on ordinary mobs only.

| State and stimulus | Transition and presentation |
|---|---|
| Live, guest lethal suppressed and intent sent | Enter KillPending. Save tick, binding, admission watermark, latest positive host HP and pre-effect targeting/contact/bar state. From B56 include the causing sequence. |
| KillPending | Hold positive replica life at 1, hide bar, set `_targetable=false`, block contact damage to the local hero, suspend the replica's skill presentation, ignore its new replay cues. No death, drops, removal, threat change or real stun. |
| KillPending, accepted MOBDIE or existing authoritative death repair | Clear prediction and enter the existing authoritative path once. Preserve deferred culled and boss safety. |
| KillPending, newer host answer/state proving survival, rejection or timeout | Roll back on the same birth. Restore owned flags, contact, visible bar and freshest authoritative positive HP. Resume current motion and valid future cues. Discard skipped cues. |
| KillPending, destroyed, reclassified, rebound, cut or switch disabled | Remove every override on the old actor if still safe. Drop stale work. Never write into a replacement. |

From B56 on the mask remembers the **first** lethal strike. An own verdict or loss at or after it releases
the mask when the last host life minus the guest's still open damage is above 0. Otherwise the mask waits for
the oldest open strike. MOBDIE, the deadline and a cut also end it. A positive state or a verdict of another
player only refreshes the remembered host life. The host writes a strike's verdict before any state that
contains it, so such a state proves nothing about the strike.

While the mask is on, the body stands still and is hidden, and one native blood burst marks the kill. Hide
only the sprite, after the native postUpdate. Never write Entity.visible, because culling and interest read
it. A rollback shows the body at the current host pose.

**Shared timeout rule.** From B56 on predicted HP and the kill mask share
`max(1000 ms, 3 × RTT p95)`, at most 3000 ms, or 1000 ms without a fresh sample. The verdict is reliable, so
the timer only covers a lost line. Use monotonic time. A timeout never creates a kill.

B56 turns `TC_MOB_KILL_PENDING` on by default. `0` turns it off. Check rollbacks per 100 kills,
stuck actors, native deaths and loot counts in M-COMBAT before the release.

## B56 — One strike, one verdict

The wire shapes and limits are in [protocol 113](../protocol-113.md).

**Status 2026-12-22.** Implemented. B56A decided whose strike it is and captured the HP before and after it. Parts C to
L added the strike record, sequence and ring, the verdict, the HP ledger, the mask by strike, the corrected number, the
partner's sound and blood, the guest's own DoT and the token, and removed ComboFix Part B.
[Evidence](../protocol-113.md#b56-implementation-evidence). No game run yet.

### What still does not reach the host

Up to 1.2 the mirrored weapon carried the guest's knockback and crowd control to the host's mob. It no longer does since B56A.
B57 has brought back the knockback and the slams, B58 the stun, the freeze, the root, the petrify and the parry, GAMEFIXB all of
these [on bosses](#bosses). This is what is left in 1.3, with the reason why it may stay.

| Missing | Why it may stay in 1.3 |
|---|---|
| The halved speed of an enemy that the guest has parried. The host's enemy keeps its own until the stun arrives, so a lunge ends a little further on. | Half a round trip long. The replica [stays where it was stopped](#where-a-stopped-enemy-stands). |
| Control of powers and mutations that act without a strike: the grappling hook power (it also pulls), the end of the bubble shield, a struck decoy, the freeze when the hero stops or an item breaks, Yolo. | The effect shows on the guest's screen until it runs out or the next change of the enemy's effects. Few items do it, and their damage counts. |
| Control from an area or a body on the enemy: root of a level area, the Homunculus while it sits on an enemy | Set again in every step, and no strike belongs to it. Its damage counts. |
| Ice or roots that burst out of an enemy when it dies (affixes) | The guest's enemy dies by MOBDIE, after his item has done its work. |
| The slam of an enemy that hangs on the guest's Hand Hook into another enemy. The slam into a wall counts. | One item, and only with a second enemy in the way. |
| What an enemy takes extra when it lands (affects 16, 17 and 65) after a guest's item has thrown it up | A bonus of a few items. The strike itself counts. |
| Slow, shock, oil and time effects as a state of the host's mob, and the flames or poison on it that the partner would see. Every tick of the guest's burning, bleeding, poison, shock and root damage does count, and so does the stun of a shock. | The host's enemy keeps its pace, and the replica follows it. The guest's numbers contain his own bonuses for oil and water. |
| Marks that the guest's items leave on the replica (Networking, MarkBow, RootTrap). Their strikes count, but a keyframe with another set of effects ends the mark. | The mark is his alone, and the next strike sets it again. |
| World barrels and a reflected flail (both counted only when they killed), and ground fire touching an enemy (its burn ticks do count) | Rare, and the fire counts by its ticks. |
| Strikes that are not the guest's own on a boss or an encounter part, and strikes on a replica without an id | by design |

**Whose strike is it.** Decided once, before AttackUtils.hit runs.

- A partner's mirrored weapon never touches a mob, on both seats. The strike is skipped, and in King context
  also bump, affects and level areas (fire, lightning). Suppressing Entity.onDamage alone is not enough,
  because HP is already gone and the weapon's onHit callback still runs. An area acts later, outside King
  context, with the local hero as its source. A mirrored projectile acts outside King context as well. The same
  rule holds inside Bullet.fixedUpdate and Bullet.onTouch, which run all its callbacks (poison cloud, fire, ice).
- The guest's own strike: the hero, his weapon, projectile, pet, trap or repelled grenade. A strike without
  any source counts as own only while an own strike on the same mob is running. The same holds inside the
  guest's own bleed, whose last stack explodes without a source. His head, caltrops and magnet are his too,
  although they do not store him in Entity.parent. So are four effects of his items and perks that strike under
  another name: Retaliation (no source, inside a hit on the hero), LightningAoe (the enemy itself is the source),
  the corpse of an enemy marked by DeathExplosion, and the kill bomb of P_DeathBomb (its parent is the dead enemy).
- Damage from hitting a wall or landing is never the guest's own. The host's mob takes it natively. What an item needs for
  it goes to the host with the push, see [slams](#slams).
- Every other strike on an ordinary or elite replica is skipped on the guest. The host reports it. On a boss, an
  encounter part or a replica without an id it runs, but it is never reported, not even when it kills.

### Guest

| State and event | Next |
|---|---|
| Own strike on a bound, live replica | Record it before the native damage body runs: dmg, kind, tags, breach, source, side, position, removed HP, lethal flag. Show the native number at once. |
| No binding, closed wire or older held hits | Hold scalars only, restore pre-hit life. No prediction, no control, no push when it is sent later. |
| End of the native frame, or an earlier ordered line | Give every recorded strike the next seq and write it in order. A strike that cannot be written is lost. |
| Open strikes on an ordinary or elite mob | Displayed life = max(1, last host life − removed HP of open strikes). Removed HP is not capped at the displayed life. The host cache is never changed. |
| Own verdict `hit` | Close it and everything older. Correct the number only if the host's enemy has lost something else than the number says and than the guest's own one. A boss with a soft cap (`getCappedFinalDamage` f854) loses less than the number that the game prints, on every PC and offline. Apply life through B19. Test the kill mask. |
| Own verdict `none` | Close it. The number becomes 0. Test the kill mask. |
| Own verdict `gone` | Close it. Keep the number and the mask, MOBDIE or the deadline decides. |
| No answer in time | Drop the prediction, count it. A late verdict may still correct the number. |
| MOBDIE, rebind or untrack | Drop the prediction of that mob. Keep the open seq for its number. |
| New ticket index or new connection | Clear all. No miss is shown. |

Order inside one guest frame: take states, take hits, settle own verdicts, show partner hits, apply
states, moves, attacks and deaths, then apply HP of the taken hits. States first and hits second makes sure
that a state never arrives without the verdict of a strike it contains.

A partner hit shows flash and number. A physical one also plays the native damage sound and blood, because the
skipped mirrored strike no longer does, and since B57 the recoil and squash of the sprite. Never call onDamage for it.

**DoT.** A host keyframe never ends the guest's own burning, bleeding, poison, shock or root damage. The mod
remembers which DoT ids it installed from a payload and removes only those. If the guest's item then sets the same id, the installed entry goes first, so the two never stack.

### Host

1. Admission checks role, ticket, generation, floor, shape and seq. The rows go into the ordered hit queue.
2. Resolve all rows of the frame. Refusals keep their place in the list. A tombstone answers `gone`.
3. Apply one by one. Replay through the native hit path with the avatar as source. The capture compares the
   AttackData pointer: this strike belongs to the guest, every other damage in between belongs to the host.
   The capture is saved and restored around every native hit, so nested strikes cannot mix. Bonuses that the enemy
   gives on both seats (water, oil, Networking) are left to the guest, whose number contains them.
4. Write the verdict when onDamage starts. The native death prevention has then already decided, so an enemy
   that survives by it is reported alive.
5. If no damage was captured, answer `none`, or `gone` if something that the strike set off has killed the enemy.
   An exception after the capture keeps the verdict.
6. While the host has a popup or a cinematic open, ordinary mobs and elites still take the guest's strikes.
   Excluded mobs keep the native refusal.
7. Threat uses the captured HP difference, and the fight goes on as long as the enemy lives. Damage simulated by the host is
   reported by the same hook.

Deliberately absent: equipment, cadence and source policing, per-birth sequence marks, a result cache,
resync on a gap, and any retry of a native call.

## B57 — Knockback

**Status 2026-12-23.** Implemented. [Evidence](../protocol-113.md#b57-implementation-evidence). No game run yet.

Velocity is stored in cells per fixed step and one fixed step is two level clock units. The guest's
prediction uses 12 px per clock unit.

The guest never pauses convergence. It treats a push like an open strike:

    target = host pose + own pushes that this pose does not contain yet

For one push the guest remembers how far it has really moved the replica after each of its fixed steps (measured, so
walls count). Let m be the fixed steps between the host strike time `t` and the pose. Its share of the target is what it
has moved the replica since its step m, or all of it while no verdict has arrived or the pose is not newer than `t`. It
fades by itself as the host's own push plays out. In free flight this is P × (1 − f(m) / f(n)) with f(k) = 1 − r^k and the native
friction r (0.82 for bdx, 0.94 for bdy). At a wall that formula would aim into the wall, the memory does not. The prediction
carries the pose on with the host's velocity, which contains the push too, so that part is taken off again.

A push ends at once on `none`, `gone`, a loss, the strike timeout, a labelled warp, a leap pose, a cut, death,
a kill mask or an error of 96 px. Ordinary convergence takes the rest. While pushes are active the guest does
not write bdx (flyers: bdy) and does not copy host velocity, because that velocity may already contain the
same push.

There is one exception. An enemy that blocks a strike goes on with its attack, and the leap of a Zombie covers up to 22 px in a step. The
correction brings at most 10 of them, so the replica hung in the air until it was 96 px behind and jumped (two of the recorded leaps).
If every open push comes from a blocked strike and the replica plays an attack of the host, it takes the
horizontal speed of the pose without the part of its pushes (`GoesOnWith`). Pushes of a strike that has hit stay as above.

A flyer follows its pushes on both axes. Gravity places every other mob vertically, but the guest remembers its whole
vertical way too, and a push that throws it up lasts until the host's mob has landed. A hop that is not in its pushes is
the matter of "Where an enemy stands".

If the verdict is lost once, poses with the push come first. Then their velocity tells how old the push is, but only in a pose
that is late enough on the host's clock to have it. An earlier one shows the partner's push.

A push belongs to a strike, so a refused or lost strike moves nobody:

- It goes to the newest own strike on the same mob in the same native frame that is no DoT tick. If that one has already
  left in front of another line, a strike with dmg 0 follows it.
- A weapon can push before it hits (dive attack). Such a push waits for the next own strike of the frame. Without one it
  stays local, unless the item has also set affect 104 or 105 (Hand Hook, Bump Shield).
- The strike with dmg 0 that follows another one shares its fate. If the host has refused the first, it refuses both. So does the
  pull of the hook, because offline the hook catches nobody who withstands the hit.
- An enemy can block a strike with its shield. Most items then do nothing more, but the Bump Boots go on: `BumpBoots.hitFromWeapon` (f35281)
  asks for the success of the hit before its affects, and not before the last kick's affect 74 (op 200) and the bump (op 215). Offline a blocked
  kick moves the enemy, so both seats move it. A strike that the guest's replica has blocked is not recorded, because it has done no
  damage. What the item does behind it leaves as a strike with dmg 0 and without the bit of a follower, and the host's enemy is bumped
  natively. A blocked tick of poison or fire proves nothing.
- A lethal strike, a held one and a mob hidden by the kill mask take no push.
- Neither does what an enemy does to itself, because the host's enemy does it as well. That is what the base class of all
  enemies does in the fixed step and the late update, its skills, a replayed attack, and its reaction to the strike: the hop of a
  broken wind-up, the recoil of a Skull, Bomber or Demon in the air. The replica may keep such a reaction like a push until the
  host's poses have it. A parry inside the enemy's attack is the guest's own.
- Known limit: some classes bump themselves after the base class has returned. These are the landing of a TeleJump, the end of a
  Spiked Satyr's roll or of a Buer's rush, a Spinner, a Stomp Skeleton and a Samurai that touches a hero. If the guest strikes
  such an enemy in exactly that native frame, the host's enemy gets this small bump twice, about 20 px. Accepted for 1.3.
- Affect 74 of the last kick and of the hook never reaches the host's mob. The guest sends what the resistance has left then.

**A strike that arrives late still counts, with its push and its slam.** The guest lets go of a push after 1 to 3 s without an
answer, and the replica goes back. If the line comes through after that, the host's mob takes the damage and is thrown, and the guest
sees it in the poses. The host cannot tell the age of a strike, because `hit2` has no time. Damage without the kick that
dealt it would also cost the slam. Only a strike that had to be held on the guest loses its push.

### Slams

The guest's item gives the mob affect 104 or 105 with a value. `Mob.onTouchWall` (f1093) and `Mob.onTouch` (f1078) ask for the
highest value when the mob hits a wall or another mob, and deal it there. The strike carries the affect to the host in
reserved tag bits, and the host's game does the rest. The replica flies from its next step on, also for a hook or a bash without
a strike. So the host pays the slam and nobody else: the guest's
replica bounces, but its slam damage is skipped like any damage from a wall. A refused strike brings no affect. Two players who throw the
same mob at once leave two values, the higher one counts, and the first contact removes both.

The guest could have reported the slam as a strike of its own instead. The host would then need a link to the
strike that threw the mob, a rule against paying twice when the host player has thrown it too, and a second push for the
bounce and for every mob that it hits. An own field for the value would have changed the frozen shape.

The bounce off the wall, and the push of the mob that a thrown one runs into, are later parts of the same push on the
guest. If only the host player has thrown the mob, its poses bring them, and a keyframe never installs affects 104 and 105.

Hits of the other player move the replica through the pose stream, which already contains bump velocity. The
guest adds the native draw-only recoil and squash together with the flash and the number. Nothing here writes
AI, contact geometry or hero velocity, and the host never reads the replica's position beyond the existing
hit distance check.

## B58 — Host-owned crowd control

**Status 2026-12-23.** Implemented. [Evidence](../protocol-113.md#b58-implementation-evidence). No game run yet.

The guest reports what its own item did to the replica: the seconds that the item asked for, for the
native affects 8 (stun), 23 (freeze), 15 (root) and 46 (petrify). The host applies them with native setAffectS
after damage and bump, so resistance, keep-longest and expiry are the game's own. The cap of 10 s per effect
makes a permanent freeze impossible. A charging enemy is no exception: the native call breaks its wind-up.

An effect belongs to a strike when it lands on the same mob in the same native frame, before or after the
hit. It takes the same way as a push, so one strike carries the stun, the bump and the slam of one hit, and each of them once.
Inside a shield parry, the trigger of an Ice, Stunning or Root grenade, or the closing of a root trap of
the local hero it also counts without a hit. So does an effect inside any other hit that the guest deals or takes: the ice of a
shield or a bow on the enemies next to the target. Keyframe writes, King context, held hits and masked mobs never count.

A smashed door is the most frequent case without a hit. It pushes and stuns every enemy behind it for 3 s, and only the game of the
player who has smashed it knows from which side. A guest sends one strike with dmg 0 for each of these enemies. The
door that breaks because of the partner's line touches no enemy, on either seat. Up to 1.2 it did, mostly on its right side.

Neither does what the enemy does to itself, because the host's enemy does it as well: the stun of a broken wind-up or a hard
landing, and the stumble of a thawed one.

**Until its own verdict** the guest keeps the local effect, drops attack cues of a stunned, frozen or
petrified mob, holds back the host's animation of it, and blocks its contact and its blows against the local hero. An arrow in the air
still hits, as offline. A rooted enemy may attack. By wire order such a cue was decided before the
host saw the control. After `hit` the next keyframe decides and cues play again. After `none` the effect is
removed unless the host has it. A keyframe that was built before the strike cannot remove it. Dropped cues are never played later
(but see [a broken attack](#a-broken-attack)), also not out of the replica's own attack queue, and a run that was too early for them hides no later attack.
The kill mask uses the same three hooks, but `TC_MOB_KILL_PENDING=0` turns off only the mask.

A strike without tag 13 breaks ice on both seats. If a keyframe names ice that the guest has just broken, the
replica stays free until his strike has its answer.

### A broken attack

NET13-FEELA. Test: Test-GuestFeel. A strong strike breaks a wind-up (`Mob.onBreach` f1077): the attack is over, the enemy hops and is stunned
for 1.4 s. It does this to itself, so no control left with the strike and the rule above did not hold. The host's enemy can have struck before
the strike reaches it. In the first in-game runs 4 of 124 broken attacks still hurt the guest, 28 to 96 ms after his strike at 86 ms RTT.

A strike that ends a wind-up on the guest's screen now counts as a control until its answer. Nothing more goes on the wire, because the host's
game breaks the attack by itself. An attack that comes in front of the answer waits for it:

| The host's answer | The attack that waited | The enemy on the guest's screen |
|---|---|---|
| `hit` | gone, as offline | keyframes decide, as behind any control |
| `none` | is played now | its stun ends at once |
| `gone`, a loss, or none in time | gone | dead, or free as behind any lost control |

- It waits for at most 30 clock units (0.5 s). A blow that comes later than that would come out of nowhere.
- If a wind-up has waited together with its own blow, only the blow is played, and it hurts nobody: he has seen no warning.
- The same holds for a strike that also stuns, freezes or petrifies. Without a broken wind-up such an attack is dropped as before.
- An arrow in the air still hits. Bosses are left out, as in every rule of this kind.

`broke` and `brokeLate` in `g=COMBAT` count the broken attacks and those that came after all.

### Where a stopped enemy stands

The host's enemy walks or lunges on until the strike arrives. Up to GAMEFIXB the replica went with it in its ice, 59 px for a lunge at
120 ms RTT and 98 px at 250 ms. Now it stays where the player has stopped it. The replica remembers its way to the host's pose and
aims at the pose plus this way, like the part of a push that no pose contains yet. That ends with the first pose behind the
keyframe with the effect in which the host's enemy stands still, or after ten steps. Then the two come closer:

- As long as the enemy is controlled, by at most half a pixel in a step (15 px in a second). Nobody sees that, and
  a freeze of 2 s covers the gap of a walk.
- When it moves again, by at most 4 px in a step (120 px in a second) on top of its own way, the speed of a run.

A strike names its enemy by id, so the gap changes no hit. A stopped enemy does not strike either. A warp, a gap of more than 144 px and an
enemy that sleeps on this screen end it at once: it wakes at the host's place. The rule holds on the ground, in a leap (the replica falls down
where it is) and in flight.

**Other ground.** The host's enemy can come to rest higher or lower: its leap ended on a platform, its lunge led up a slope or off a ledge. Then
the two cannot meet by such small steps, and the recovery from below the floor would lift the replica at a place where there is no such floor, again
and again until the ice ends. So as soon as both stand still and 16 px or more lie between their heights, the replica makes up for the rest of the way
in one go, with 10 px in a step (0.2 to 0.6 s): up and then across, or across and then down. That is what it did in its ice before,
only later.

### Bosses

A boss was left out of B57 and B58 because it has phases and callbacks of its own on both seats. That reason does not hold for the host: a
control or a bump of his own item takes exactly the native call that the replay makes, `Mob.setAffectS` and `Entity.bump`, and what the
boss makes of it reaches the guest with `BossStateSync` as ever. It does hold for the guest: his replica must not break off an attack
or end a phase by itself. So nothing happens there.

- The guest's item gives a boss, one of its parts or a servant nothing on his own screen. The time and the bump leave with the strike as for any
  other enemy, and by his own actions (grenade, trap, parry) without one. The time is what the item asks for. What the class of a boss adds stays
  out on the guest too: Death (f10741) and Dooku (f10960) shorten every further control, and a stun ends the spin of AmazonBrutal (f7204).
- Some items act in front of their hit: the God Axe on its way back (f21966, bump at op 47, stun at op 63, hit at op 66), the death wave of the
  Scythe Claw (f35328) and a dive attack. Nobody knows then whose effect it is, so the call waits for the end of the native frame. A strike of the guest
  on this boss takes it along. Without one it was the boss itself, and the call runs on the replica as ever. A strike that has to be held takes
  nothing along either.
- What a boss does to itself in its steps and its skills never counts as the guest's. The Collector (f7689,
  op 509) and the Hand of the King (f10511) bump themselves behind the method of their base class, so the mod brackets these two steps
  whole. Known limit: what a cooldown, a timer or a scene does to the boss in exactly the frame of a strike. The Collector (f7648) and the Queen (f8754)
  stun themselves so when their spin or their guard ends. The host's boss does the same, and the longer time counts.
- The host's boss resists by its own rules: Behemoth takes a quarter off (f11654), the Beholder 30% but nothing off a root, the
  Collector 75% off a stun, Queen and Death 60 to 95%, Dooku 66% and more. The Giant and its hands cannot be controlled at all, while a tentacle
  of the Beholder freezes like any enemy. So the parts of an encounter need no list. What offline does nothing does nothing here.
- The keyframe names what the boss has. Of all effects the guest installs only these four and [the shield](#the-phases-of-a-boss) on a boss. Of the
  four it removes only what a keyframe has installed. A stun that the replica gives itself (Behemoth at a wall) ends by its own time. BossStateSync is applied after that and
  has the last word.
- While a scene runs on the host's screen, a strike that carries only control or a push is refused, like his boss refuses every other strike then
  (f6802).
- **Knockback.** The mob table gives a boss its resistance to bumps (`props.bumpResistance`): 0.9 for Behemoth, Collector, Death, GardenerBoss,
  KingsHand, Queen and TimeKeeper, 0.35 for AmazonBrutal, and at least 1 for Beholder and its tentacles, Dooku, DookuBeast, Giant, its eye and
  hands and MamaTick. So offline a strong kick moves the first ones by a few pixels. The host's bump does the same, and the guest sees it in
  the poses.

The guest sees the control of a boss a round trip later than that of another enemy. Until then the boss goes on on his screen and can hit
him, as it does on the host's. Nothing is taken back afterwards.

### The phases of a boss

NET13-FEELA. Test: Test-GuestFeel. In the first in-game runs the guest missed 13 of 18 phase changes of the Concierge: no roar, no shake, no shield, and
numbers on his strikes that the host's boss had blocked. There were two causes.

- **The shield.** A boss with affect 28 takes no damage (f6805), and `globalShieldFx` (f902) draws the bubble. The guest took only the four controls
  from a keyframe. Now a boss has the shield here as long as a keyframe names it, whoever has set it on this screen. The Concierge and Death get the
  2 s of the native call. The bubble blinks in its last second (f902), and theirs does so until the first keyframe without the shield. All others get
  12 s, and every keyframe starts them again. No keyframe tells when such a shield will end, so on the guest's screen it goes without a blink.
- **The level.** `Boss.canLevelUp` (f4446) asks for a free AI, and the AI of a replica is locked. So the Concierge stayed in his first phase for the whole
  fight. `Behemoth.initSkills` (f11631) gives him the fire at level 2, the shock wave at 3 and the leap at 4, so the guest's copy could not play
  them and only his claw ever hurt the guest. Now a new level in the keyframe runs the game's own `bossLevelUp` on the copy: roar, shake, sound, shield and
  attacks, once. A copy that has come to this level by itself does nothing more. If the copy is born in the middle of the fight, the Concierge and
  `DookuBeast` take level and attacks without a roar, and Death and the Giant catch up by themselves.
- **A scene.** While the guest watches a scene of this boss, neither the level nor the shield of a keyframe is applied. The first keyframe behind the
  scene does both: one roar, also for two levels, and the shield only if the host's boss still has it.

| Boss | Affect 28 | Roar at a new phase | The guest's copy |
|---|---|---|---|
| Concierge (`Behemoth`) | 2 s at each one (f11634) | f11632 | changes with the host's boss |
| `DookuBeast` | only its helpers (f8921) | f8934, own question f8935 | changes with the host's boss |
| Conjunctivius (`Beholder`) | - | f7516 | only roars, because her new phase builds tentacles and those come from the host. A copy in phase 2, 4 or 6 ends it by itself with the last tentacle (f7543) |
| Death | 2 s in the roar (f10718) | f10718 | changes with the host's boss. It can do so by itself, because it does not ask for the AI (f10721), but not while the guest is downed: it wants a target that lives (f4456) |
| Giant | - | f7828 | changes with the host's boss, or by itself as soon as his eye has the health for it (f7891) |
| Collector | while he drinks (f7671) and vanishes (f29184) | - | shield only |
| Queen | after a fall (f8757), when she takes the middle (f29952), in Boss Rush (f8707) | - | shield only |
| Hand of the King | only his helpers (f10488) | - | as before |
| Dooku, `TimeKeeper` | - | - | as before |
| `GardenerBoss`, `MamaTick` | - | only at the start | as before |
| `Medusa` | - | -, and no levels | as before |

These are all 13 subclasses of `Boss`. The three Servants of the Lighthouse (`AmazonBrutal`, `AmazonSurvival`, `AmazonTactic`) are ordinary enemies without
such a shield and without levels. The helpers are ordinary enemies too and get the shield from their own keyframes, as ever.

Known limit: the copies of Conjunctivius, Dooku, `MamaTick`, the Queen and `TimeKeeper` stay at a low level. Their new phase builds enemies or starts a
scene, so it must not run twice. What only a later phase of theirs can play is still missing on the guest's screen.

### How a control ends

Nothing may leave an enemy frozen for ever, on neither screen.

| What happens | Host's enemy | Guest's replica |
|---|---|---|
| Normal end | its own time, at most 10 s from a strike | the keyframe without the effect, half a round trip later |
| Refused, or the enemy is gone | never had it | removed at the verdict |
| The strike or its answer is lost | has it only if the strike arrived | removed after 1 to 3 s. If the host's enemy has it, the keyframe shows it again |
| Rebind, death, new level, another room, restart, reconnect | its own time | the enemy may attack at once. The effect ends by its own time or with the first full keyframe |
| The host is paused or gone, so no keyframe comes | stands still with the game | at most 12 s after the last one that names the effect |
| The guest is downed or dead | its own time | as in the normal end |

The last but one row is new. What a keyframe installs on a replica had 99,999 s, for every affect. Stun, freeze, root and petrify
now get 12 s, and every keyframe that names them renews the time.

Once the first keyframe after the verdict has named an effect, the replica keeps it until a keyframe does not. So both
enemies are free half a round trip apart, whatever the host's enemy has resisted, and the effect has no gap.

What the guest still cannot send is in [the list above](#what-still-does-not-reach-the-host).

## Enemies on the guest's screen

NET13-GAMEFIXB. Code: [LoneBirths.cs](../../legacy/Mobs/Registry/MonsterSynchronization.LoneBirths.cs),
[Footing.cs](../../legacy/Mobs/Registry/MonsterSynchronization.Footing.cs) and
[Cues.cs](../../legacy/Mobs/Registry/MonsterSynchronization.Cues.cs). Test: Test-GuestEnemies.

### Enemies that only the guest's game bears

Every living enemy of a shared room has an id of the host. An enemy without one can neither be hurt nor moved, and nobody ever
takes it away. There were two sources of such phantoms.

- **The replica bears.** Its skills are locked, but a Spawner needs none: `Spawner.fixedUpdate` (f21040) looks for a place about every 1.2 s and
  a timer builds the Spawnling (f28818) 0.4 s later. The two PCs roll different places, so the births never meet. A replica Spawner
  now has no range, so it finds no place. It gets its range back when the guest owns the room and when enemy sync goes off.
- **The host's enemy is another one.** Two enemies of a kind have been born in one place, or the replica has lost its binding.

A mob that the guest's own game builds is hidden at once, before its first picture. Throws, eggs, grenades with an enemy in them, elites
with minions, summoners and bosses with helpers all take this one way (`Level.registerEntity` with a mob that has no level yet). When the host's row
comes, the mob takes the id and is shown. If the row was first and has built a replica, the mob takes the place of that one. A birth that a
replayed attack has made keeps its actor and its loot that way. Without a row within 5 s the mob goes away without a death: no loot, no score
and no kill. So does the old actor of a birth that has lost its binding, as soon as the host is heard. The `elite` doors of a room open for such an
elite only if no other elite lives there.

Not every birth waits:

| Birth | What happens | Why |
|---|---|---|
| From the level plan by `Level.attachMob` (f2366): castle statue, elite shrine, egg in a wall, statue of the Sanctuary | It stands there from the start, locked, and the host's row finds it by its entry in the plan | Each player sets off his own one, and the host can come minutes later. The room's script counts living enemies (f6892). Without this one the guest would get a plain replica: no elite, no loot, and a death that waits for ever |
| Of a class that the mod cannot build from a row: a crow (f18591), the mimic that a purchase wakes (f18867) | It is the guest's, as offline | The host's one can never be shown. Each PC sends the crows at its own hero, and only the buyer has the mimic with the item that he has paid for |
| The guest has called it: altar of the Imps (f24215), switch of the training room (f24908) | It is the guest's, as offline | Nobody has used them on the host's PC |
| The guest's pets and everything else on his side, bosses and their parts | Left alone | BossPartRoster knows the latter |
| In a room that the guest owns, and from [his fights there](#players-in-different-rooms) | His | The host's copy of the room stands still |
| Actor of a scene on his screen | Waits until the scene is over | The scene moves it |

Every other enemy that a player meets can be built from a row. A constructor may ask for tiers, flags and the kind of the enemy, and the row has the
kind: the worms of a WormZombie (the thrown grenade's trigger f29003, `S_Worm` f20897) come that way. The tiers are those of the level, as for a boss part:
the guest's hero is hurt by the replica on his own PC, and that blow counts with the enemy's damage tier (f1802, f5962). The worm's `parent` stays
empty on a replica. Only `countChildren` (f21211) of a zombie that decides for itself reads it. A CastleFly or an EliteSideKick would need its owner,
but no code of the game ever makes one (f27720 and f6825 have no caller). Test-HeroPets holds the list of the classes that no row can build.

What is his keeps his brain, takes his damage and dies natively, until a row of the host names it. When the host walks out, the room becomes the
guest's. Then what still waits for a row is shown and is his too, but not a second copy of an enemy that has come from the host already
(the same class within three cells). That also holds for one that was born on the way, when the host had left and the room was not the guest's
yet: no row and no settlement comes in that time, so it was never hidden. `g=BIRTH` counts `loneHeld`, `loneClaimed` and `loneRetired`.

The entries of the plan that the guest has set off himself stay known as long as the floor (`s_ownPlans`). The registry of a room ends when he
walks out, and an enemy that is born in another room takes the origins of the first one away. Until XFIX4 the host's elite then found neither the
guest's one, so there were two, nor the note that he had ended it, so it stood there without HP after its death. One that
he had set off beside the host was taken away without loot when he came back.

The manifest of a meeting also names the host's living enemies of a class that no row can build. The guest logs `no-native-or-replica`, stores
nothing about them and goes on with the next row, as with a line of the registry. Until XFIX3A such a row ended his session. A
boss that cannot be built still does. When such an enemy dies, its birth is forgotten as well. Otherwise the death would wait for the next
one that is born in the same cell: the mimic that the guest wakes later by buying the same item.

### Where an enemy stands

The foot of a standing enemy is the lower edge of its cell (`Entity.updatePositionXY` f949, `yr` = 1). `Entity.setPosPixel` (f860) puts the same
pixel into the next cell, which is the floor. A gravity mob falls through it, 1 to 14 px, until the recovery lifts it by 18 px above
the host's place. That was the jump of 32 px when an enemy came on the screen: 203 recorded jumps had begun at a wake-up on
a cell edge, and the others after a warp or a small leap that ended on one. The mod now places a foot that is within half a pixel of an edge 0.01 px above it. From there the game itself puts it on the
ground (ops 1781 to 1929). This holds for sleeping replicas, new ones, bosses and leaps. The prediction of a leap also stops at the first
ground below the last pose of the host. `floor` in `g=SNAP` counts the replicas that still have to be lifted. A warp does not count.

An enemy can change its floor within one step. The Runner does so behind its prey (f20823, f28536), an elite does (f1117), and on a high difficulty
every enemy that walks (f1115). No clip and no velocity shows it: the pose says "idle" and stands 48 to 360 px higher or lower. The recovery from
below caught the way up. On the way down nothing did, and in 22 of 22 recorded cases the replica stood a floor too high, for up to 88 s.
All these jumps are charged skills, so the enemy stands before and after. Now two poses without any velocity that lie 36 px or more apart in
height are a warp of the host's enemy, and the replica is put there in one step by the same safe landing as any other warp. If the fall was
seen but the replica did not follow (a ledge holds it, a birth was bound a floor higher), it is put beside the host's enemy when both have
stood still for eight steps, 16 px or more apart (`down` in `g=SNAP`). A leap, a push, ice and the climb back onto a ledge keep their own rules.

The same net works upwards. If the enemy walks on right after a warp, a newer pose can overtake the one in which it stood, and then no two poses show
the warp. More than 144 px beside it the recovery from below does not help, and below 192 px no correction goes sideways across floors, so
the replica stayed on the lower floor until the next warp. Now it goes up after eight steps (`floor` in `g=SNAP`), but not while the enemy hops. A replica that is on
its way down to the ground of the last pose is no warp: the ground has given way under both, and the poses of the fall were lost. It lands by itself and walks
to its place there. This needs that ground as the first floor below it, less than 144 px beside the place, or 72 px for a boss. From nine cells on every pose
used to move it sideways at its own height. While it falls to that ground none does.

**A pair of Fugitives** hangs under the ceiling without gravity until a hero comes below it or a blow finds it (f20201, f20203). On the guest's PC neither happens when
it drops for the host. The replica then went along like one that flies, into the cell of the floor, and was drawn 60 px too low (f20197). Now it drops as soon as the
host's one leaves its height, awake or asleep (`DropAmbush`).

**A hop.** The recovery from below asks whether the host's enemy stands, and it took a small vertical speed for that. At the top of a hop the speed
is small too, and a strike can stop an enemy in the middle of its fall. If the partner had thrown the enemy, or a second strike had found it in the air, the replica was
on the ground by then and went up by 35 to 60 px in one step. Now every speed, however small, counts as a hop (`Hops`). The enemy stands with a rest on the edge of a cell, where
an enemy on flat ground has its feet, or with two poses at rest that are a step apart, because gravity lets nobody hang for that long. So the recovery comes later than
before: it used to lift the replica at the top of the leap, and now it lifts it one or two steps after the pose of the landing has come. On a slope it waits for the second
pose, which an enemy that stands sends up to 12 frames later. A leap without a clip of its own is now shown on the ground until it lands.

**The dash of a BatDasher and a Harpy.** Both take their velocity in each step from an angle (`chargeAng`, f19629, f20281) that they choose late in the
wind-up. A replica that has not seen that part dashed along its last angle, or to the right. The correction pulled the other way, and two jumps of more
than 100 px followed. While both dash, the angle now comes from the velocity in the pose (`AimDash`).

**A second wrapper.** The game's memory is collected, and then the mod can get a new managed object for the same native enemy, for good. It happens above all
after a Continue. The pose, the attacks and the lock of the brain are kept under the first object, so such a replica followed nobody:
the Concierge fought up to 486 px beside the host's one, by its own mind, with the right health. The calls of every frame now look the enemy up
in the registry (`KnownReplica`), and the checks for a replayed attack compare the native object. `rewrapped` in `g=SNAP` shows that it happened.

### The wind-up of an attack

A blow must never come before its wind-up. In the first in-game runs about 4% of the wind-ups were missing on the guest's screen, 119 in all.

- **Refused by the cooldown (88 of 119).** An enemy strikes again as soon as it can. The replica's cooldown began when the last cue came, and
  no two cues are equally late, so `OldSkill.isReady` (f1515) refused about 3 of 10 repeated attacks for one frame. The host has already
  decided, so his cue ends the cooldown of the replica (f1508, with its callback).
- **An old wind-up still runs.** The host's enemy was thrown out of its attack and begins again. The replica's charge of the same skill ends
  if it is older than 12 clock units. Bosses keep theirs. A queued attack is another thing: the replica can take it out of its own queue before the
  host's enemy may act again (`lockAiAfter`, 0.3 s for the Earthquaker, f27929). Then its wind-up is the right one. It goes on, and only its end
  moves to that of the host's.
- **Nobody to strike, or another refusal.** The attack was marked as running, which kept the host's animation away for a third of a second. That
  is the wind-up that came 0.3 to 0.5 s late. A refused cue now leaves no mark, neither the one of a wind-up nor the one of a blow, so
  the host's animation shows at once. After an attack the host's animation counts again, also if it is the one from before.
- **The wind-up was skipped here**, because the enemy slept or stood in the player's ice, or was hidden by the kill mask. It wakes in the middle of
  its attack. The blow is played but does not hurt the guest's hero, because he has seen no warning. An arrow that has left the enemy hurts as
  ever. Bosses are left out, their attacks follow patterns. The guest remembers the cue that he has skipped. A blow without any cue in front of it is
  no such case: an enemy whose own code starts the skill with `OldSkill.prepare` (ShopMimic f18885, Mimic f20641) sends only the blow, the
  host's animation shows its wind-up, and the blow counts.

`refused` and `silent` in `g=MOB_ATTACK` count the last two.

### Dead before the guest came

A manifest names enemies that died before the guest joined. Their native death waits until the body is on his screen, and until then it stood
there without HP. A sleeping ordinary enemy now goes at once and leaves its loot where it stood, like the kills of a partner
[in another room](#players-in-different-rooms). Elites and rewards of the story still die in front of him.

### Gone without a death

An enemy can leave the host's world without `onDie`. `Entity.fixedUpdate` (f950) calls `onLeaveMap` (f941) for one that has fallen out of the map, an Imp
goes when its time is over (f20354), a Skull bursts (f21010), a crow flies off (f18609). All of them end in `Mob.destroy` (f1139). No `MOBDIE` came, the
guest's copy stood there for good, and the host answered every strike on it with `gone`.

- **Both are there.** The host remembers the enemy among his dead, without a maximum of health, and sends the row of a
  [ghost despawn](../protocol-113.md#state-codec) instead of `MOBDIE`, as often as he repeats a death. The guest's copy goes at once (`TakeAway`):
  no death, no loot, no kill. Only the id names it, never the place.
- **He strikes a copy that the host does not have.** If the word was lost, the host sends the same row after three strikes over two seconds. That rule is an old
  one, but a fence of the host (`FenceSnapshotHit`) refused the strike before anybody counted it, and a fence of the guest took the row for an old one,
  because it has no time. The host counts only if his enemy has left without a death (`HasLeftWorld`): one that has died sends its `MOBDIE`,
  and one that lives can be without an id for a moment.
- **It left while the guest was in another room, or before he came.** The manifest has no row for it. An enemy that both PCs can name, by the cell where they have built it or by its birth id,
  and that no row names is gone in the host's world, and it goes here as well. In a room that the guest has never had alone this holds only if every living row of
  the same kind has found its enemy. One that was born while both were there has no record in the guest's history, only its birth id. The rows
  of the next manifest find it by this id, also if it has walked away from its birth place.
- The host's own rules stay: an elite that falls out of the map opens no doors, as offline. Bosses and their parts have their own watch.

A guest who is alone in the room when the host's enemy has already gone still finds his copy alive, and it is his to fight. It goes when the host returns.

## Players in different rooms

NET13-XFIXB. Code: [CoopSyncFixes.Rooms.cs](../../parts/19-SyncFixes/CoopSyncFixes.Rooms.cs) and
[RoomOwner.cs](../../legacy/Mobs/Registry/MonsterSynchronization.RoomOwner.cs). Tests: Test-RoomOwners, Test-RoomHandover.

**Who owns the enemies of a room.** The host owns the room he stands in. A guest owns the ordinary enemies and elites of
his room while the host is *announced* in another room of the same floor (`CSFEPOCH`, the verdict `HostInOtherRoom` that the
join, the lifts and the loot use). Then nothing waits for the host: the enemies move, attack, take damage and die as offline.
Silence never changes an owner. The host's `ZROOM` marker only tells the guest that the host is on his way.

**The turn of the guest.** He asks what has happened to the room (`CSFROOM ?`), and takes over with the answer or after
500 ms. The answer names the dead, and every living enemy with its health.
A death goes to the host at once. HP and places follow when the host's marker names this room, when he is
announced here, and when the guest walks out. The host changes his copies at once, also in a hidden room, because his
world is the one that is saved. On a slow link he can stand in the room already when he hears it. The guest's word about a
place then counts until the guest has joined him. The host puts the feet of his enemy just above
[the edge of the cell](#where-an-enemy-stands) and ends its old fall, also if his copy has no gravity at that moment. Until XFIX4 he put it
into the floor below: every enemy that had moved fell to the next floor when he came back, lost a quarter to half of its life and hurt whoever stood
there. A pair of Fugitives hangs under the ceiling until a hero comes below it (f20191, f20201). If the guest's pair has dropped, the host's one gets its
gravity with the new place (f20204). Otherwise it would be drawn 60 px too low on his screen (f20197).

**Which enemy a row means.** Both PCs build the same enemies in the same cells, so kind, cell and number (two of a
kind can be built in one cell) name an enemy before the two have met there. The host's birth id does the same afterwards.
The place inside the cell does not: the constructor of an entity (f963) lets `setPosCase` (f859) roll it, 0.3 to 0.7 of a
cell, and each PC rolls for itself. Until XFIX4 the two places had to agree within one pixel. In the recordings of
the test build 1 of 10 enemies did. For the others neither the host's health nor the guest's kills and wounds arrived.
One enemy of the plan is born in another cell on each PC: the init of a sewer tentacle (`SewerTtcl` f20930) picks any cell of its platform (f20954). The
cell of its entry in the plan names it.
After a Continue nothing is built. Each PC then takes the places from the saved rooms before they run. Only the room in
which the Continue starts has run already. There the first row about an enemy means the nearest one of its kind within
2.5 cells, and the receiver remembers it, because rows are repeated. An enemy that is born later has no place that both know,
so only its birth id names it. The guest keeps the id when he walks out, also if only a line of the
registry has brought it. In rooms with different seeds (the Challenge rift after a late join) nothing is matched.

| Enemy | Host leaves, the guest stays or enters | Host enters, or the guest returns to him |
|---|---|---|
| Alive | Brain unlocked, attacks and damage are native, the pin to the host's HP and place ends | The host's copy already has the guest's HP and place. It gets a new id and the guest's actor moves to that id, also if the host has built it as a later birth or has lost his birth history. Its brain is locked again after the attack that is running |
| With effects from keyframes | Everything a keyframe has installed ends, because no keyframe comes to end it: stun, fire, the shield of a Shielder. What the guest's copy has set itself stays | Keyframes as before |
| The clip on its sprite | The host's walk or idle loops without an end. It is marked as a pose of the enemy's own state, so it stays while it fits and gives way when it does not. An attack that runs ends by itself, and what the enemy's script loops is left alone | The host's first clip is always played, also if it was his last one |
| Wounded | Keeps the HP that the guest sees | The lower HP counts on both PCs, scaled to the host's maximum |
| Health of the co-op difficulty | Only the host's PC scales it. The guest takes the maximum of every living enemy from the host's answer and keeps the share of health that is left. If the answer comes late, this happens in the middle of his fight. He does so once: when he comes back to the room, the same maximum is no news, and an elite that has split in his fight keeps its health. A room of a Continue already has it. In a room with another seed (the rift after a late join) no row fits, and his PC scales it once | The host's maximum. A guest's report never changes it |
| Hit, no answer yet (B56) | The damage on the bar is final, and the host hears of it with the HP of every wounded enemy. The ring is cut and no verdict is awaited. Strikes that waited for the wire count now | New strikes get verdicts with the new ticket |
| Killed on the guest's screen, `MOBDIE` missing (mask) | Dies for good, once, unless the host's answer already names it dead | - |
| Dying (host death confirmed, body still culled) | Completes as before if the guest stays. If he has left the room and comes back alone, the enemy is gone when he takes over. Its loot lies where it stood, and the doors of an elite are open | Dead row in the manifest |
| Killed by the guest while alone | Native death with its loot for the guest. The host's copy goes at once | Dead row in the manifest, no replica. A host that has not heard of it yet is told again |
| Killed by the host while alone | The guest's copy goes when he takes the room over | Dead row in the manifest, native death as before |
| Elite | As an ordinary enemy. Its death also opens the `elite` doors of its room on the other PC | As an ordinary enemy |
| Boss, encounter part | Stays with the host: locked, no damage without him. The rules of its arena are unchanged | Unchanged |
| Summon or wave born while the guest is alone | His. His PC gives it the health of the difficulty, once, before its first step. The half that an elite splits off has it from the elite | Exists on his PC only. He fights it to the end. If the host's game later builds one in the same place, that one takes it over, and from then on it bears for the host |
| Born beside the host, no row of him has come | Shown, and his ([births](#enemies-that-only-the-guests-game-bears)). So is an elite, a statue or an egg that he has set off beside the host: it wakes and gets the health of the difficulty. One that a row of the host has named is not meant, also if the id has ended with the registry: it stays the host's, and he hears what becomes of it | Exists on his PC only, as above. A row of the host with the same entry of the plan takes it over |
| Born from the guest's fight after his turn | - | Also his: within 5 s (a trap that he has set off breaks open), or as long as an enemy that only he has is alive in the room (a summoner). Any other new enemy waits for the host's row |
| Enemy of a room that nobody has entered | Named by the cell where both PCs built it | Kills of the guest enter the first manifest as dead rows, so a guest who starts over learns them too |
| Downed player | The announced room counts, not the health. A living guest plays on, a downed one keeps his room | Unchanged |

**Loot.** Ordinary: every PC keeps its own copy of the loot, as together. The copy that disappears leaves its loot where it
stood, without the effects of a death. Shared Loot: the drops of the player who fought are the shared ones
(design decisions on rooms of one floor). The other copy leaves only what the mode does not
share: keys, blueprints, runes.

**MOBMOVE2, dictionary, keyframes, tombstones, fence.** All of them belong to a ticket. The ticket ends with the
announcement and the next meeting makes a new one with a full manifest, so none of them sees a change of owner.

Limits. A trap that builds its enemy itself (the statue elites of the castle towers) has not run in the host's world: he
meets that fight again when he walks there. If the guest has ended it already, he sees a plain copy of the host's enemy, which dies with
it. HP and places of a turn that ends with a lost connection are not reported, the
deaths are. The same holds for a save that the host makes during the turn. If the host walks away from the room of a Continue
before the guest has joined him there, two of a kind that stand close together can be swapped in it. An enemy that the
game rebuilds with new health in the guest's turn, as a Screamer that makes itself an elite (f28710), has the health of the
unscaled game until the two meet. The places where the host has left the living ones are not taken over.

## Enemies near the guest, outside the host's view

The host's game puts an enemy to sleep that is outside his own view. The activation pass
([RemoteActivation.cs](../../legacy/Mobs/MonsterSynchronization.RemoteActivation.cs)) keeps the ones around a guest awake, 768 px
to each side and 432 px up and down. Native facts: `Entity.updateCulling` (f908) runs in every frame for every enemy. It
computes `isOnScreen` again from the host's view, takes the length of the frame off `onScreenRecent`, and the enemy sleeps when
that is used up. A sleeping enemy gets no fixed step (f2386, f769).

- A promotion lasts 30 units. Before XFIX2A, also in Beta 1.2, it was 1 unit, the length of one frame at 60 fps. So at 60 fps and
  below an enemy that only the guest saw was asleep again before its step came. With 2% jitter around 60 fps it got 53% of its
  steps in the test, with 144 fps all of them.
- The whole state goes out once, when an enemy wakes up (`activationLines` in the MOB counters). While it is awake it goes the
  ordinary way: poses in `MOBMOVE2`, a keyframe every 8 units, changes of HP and effects at once. That it is outside the host's view
  is no reason to send it again. Before XFIX2A it was, in every frame, and always reliable.
- If the guest's game has not shown the enemy yet, there is no `MOBDRAW` and so no observation. It gets a pose every 8 units if it has moved.

| [Test-RemoteActivation](../../tests/offline/Test-RemoteActivation.ps1), framed bytes, enemies that walk | before | after | the same enemies on the host's screen |
|---|---:|---:|---:|
| 9 enemies, 60 fps | 57 KB/s | 18.6 KB/s | 18.6 KB/s |
| 9 enemies, 144 fps | 132 KB/s | 18.5 KB/s | 18.5 KB/s |
| 60 enemies, 60 fps | 348 KB/s | 89.4 KB/s | 89.3 KB/s |
| 60 enemies, 144 fps | 832 KB/s | 88.2 KB/s | 88.2 KB/s |

The guest sees them at most one fixed step behind, as on the host's screen, and at 60 fps they move at all.

## Death before loot

VERIFIED [DeathHooks.cs:95–136](../../legacy/Mobs/MonsterSynchronization.DeathHooks.cs#L95)
runs native death inside `SharedLootRun.Mob` and publishes through
[CompleteMobDeath](../../legacy/Mobs/Bosses/StoryBossDeaths.cs#L106). Host-native drops
can be created inside that callback. Keep their wire publication behind the death decision.

- Host finishes the current native phase check. A continuing encounter forces reliable
  state. Otherwise publish one reliable MOBDIE path, preserving type, story finisher,
  tombstone and B24 duplicate/late-bind behavior. Flush queued earlier hits before
  bypassed writes.
  The verdict of the killing strike is written before native onDie, so it precedes MOBDIE. Never hold MOBDIE
  for anything else.
- Guest routes combat and CC through the bounded ordered hit queue. Keep state, hits,
  attacks, registry, deaths and the existing draw exception in
  [HasPendingLootEffects](../../legacy/server/server.NetNode.PendingState.cs#L227).
  While owned batches are in use they still count. Apply death before dependent loot.
  Never reenter native death from ApplyOne or release the fence on a predictive cue.
  Preserve [HasUnappliedLootDeath](../../legacy/Mobs/SharedLootDeathFence.cs#L12).
  Do not deadlock an unresolved bind by blocking the registry traffic needed for retry.
- Prediction, timeout, recoil and CC create no drop, inventory change, wallet credit,
  sound of acquisition, death reward, early revive or exit release. The host owns the
  ledger. Credit only on Grant. Keep Claim/Grant/Deny, door/save fences, quarantine,
  FinishReceive and checkpoint compatibility. A lost verdict cannot duplicate or delay
  a valid Grant behind a new prediction fence.
- Replay permutations include host and guest lethal on one target, a continuing phase,
  a zero repair before MOBDIE, duplicate tombstones, MOBDIE before delayed receipt,
  culled then bound, untrack/reconnect and a following loot record in one drain.
  Assert one native completion and equal legitimate rewards, no invented drops,
  no credit before Grant and no duplicate credit after retries.

## Measurement and release gates

B06 has **one** M-COMBAT row with named observations. Each pending value below uses the
exact PLAN §7.2 label. The right column states acceptance goals and comparisons, never
measured results. Constants for safety, fixture values and plan thresholds are independent
of these observations. Record the baseline first, then compare each stage with its parent.

| Stage | Missing measurement and source | What to check |
|---|---|---|
| B17 | **TBD after B06** — M-COMBAT / Damage shown vs applied | 30 guest hits without pop-back. Count upward writes within 500 ms, floor expiries, hit-to-answer p50/p95, visible partner cues vs host hits and final HP equality. No extra onDamage or boss/Eye change. |
| B19 | **TBD after B06** — M-COMBAT / Damage shown vs applied | Five minutes, zero out-of-order HP applies. Count older hits suppressed, upward corrections per 100 hits by cause, stale-pose metadata applied, shield/phase divergence and deferred-owner cases. |
| B23 | **TBD after B06** — M-COMBAT / held-hit ages | Five dense minutes and level entries. Held, sent after hold, p50/p95 age, expired, dead, switched session, unresolved, reliable bytes/s and queue age. Establish the drop threshold before enabling it. |
| B45/B60 | **TBD after B06** — M-COMBAT / projectile gap | Ranged enemy, Giant grid, Beholder, phase swap. Spawn time/position, angle, warning duration, queued age, counts and dodges. B45 reduces origin gap. B60 only for residual error, goal within one frame. |
| B46/B48 | **TBD after B06** — M-COMBAT / idle-mob hit | Outside detection, track host target for 2 s, hit-to-target delay, aggro flips/min, threat during pending, recovery and no invalid targeting. |
| B48 | **TBD after B06** — M-COMBAT / Damage shown vs applied | Compare switch off/on. Lethal contact → MOBDIE → native onDie, rollbacks per 100 kills and the threshold for rare reverts. Zero contact damage from masked actors, stuck bars or untargetable survivors. |
| B56 | **TBD after B06** — M-COMBAT / Damage shown vs applied | Trace contact → native numeral → admission → host resolution → verdict → guest HP/death. Base, resolved, shown, actual delta, absolute error, rejected/mispredicted counts, reply p50/p95. Final shown equals applied per hit, no double cues or HP bounce. |
| B56 | **TBD after B06** — M-COMBAT / held-hit ages | Split never sent, admitted, timed out and repaired. Compare late binds and rejoin. No stale hit on a new birth. |
| B22/B57 | **TBD after B06** — M-COMBAT / snap attribution | Attribute snap6/min within 100 ms of hit, attack start or anim change. Record unknowns, recoil direction, stun, overrun and displacement. Aim for near-zero hit snaps and lower snap6 than B22. |
| B38/B57 control | **TBD after B06** — M-COMBAT / push test | Local hero dx/bdx inside partner body with body flags off/on. Separate collision push from mob recoil. |
| B58 | **TBD after B06** — M-COMBAT / parry/freeze | One parry, freeze and knockback weapon. Record native proc before patch, host effect and duration, actions during stun, recovery, displacement, guest corrections and double applications. Only whitelisted effects apply. |
| B56/B57/B58 | M-COMBAT / counters | `none`, `gone`, `lost`, `strikeExpired`, `mismatch`, `foreignSkip`, `avatarLeak` per 100 `strikes`. `avatarLeak` must be 0 and `lost` near 0 on a clean link. One FTIME row per seat: rate near 60, dxUnit near 12. |

Use direct hits with 0/1/many combo stacks, crits, DoT, rapid multi-hits, both players,
immune phases, story finishers, downing, late binds and rejoin. Compare both seats against
offline contact and the same host decisions. Repeat with delay, loss and burst conditions.
M-COUNT tracks 5 s B01 groups with the probe off. M-NET-C/D-Q checks quality and B22's
snap6 ≤50% of baseline. M-SL checks sl5, LoadSync, reward counts and native shared loot.
M-INPUT-Q guards local timing. Quiet timing comparisons use five alternating A/B/A/B/A
runs and median/spread. Only count differences outside spread. Reserve any game runs
for the isolated pair after preflight. No native run or suite result is claimed here.

**Future offline gates.** Test-GuestHpFloor, Test-GuestHpOrder, Test-HitBatching,
Test-KillPending, Test-StoryDeathAuthority, Test-HitVerdict, Test-HitImpulse,
Test-CcIntent, Combo managed tests and replay mutants. Include stale, hostile and
truncated cases in the wire spec, both switch states, queue exhaustion and an exception
during restoration. Every ordering change runs Test-ReceiveOrdering and all shared-loot
suites and mutants including checkpoint coverage. Require full offline and build gates
on each implementation. This design records no sign-off.
