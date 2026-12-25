using dc.en;
using dc.tool;
using dc.tool.hero;
using dc.tool.weap;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Utilities;
using System.Collections.Generic;
using System.Diagnostics;

namespace DeadCellsMultiplayerMod.Ghost
{
    public class KingWeaponsManager : HeroWeaponsManager
    {
        // Vanilla affect ids used by shield block/hold/parry; remote clear must stay aligned with game data.
        private const int ShieldAffectClearBlockOrHold0 = 96;
        private const int ShieldAffectClearBlockOrHold1 = 98;
        private const int ShieldAffectClearBlockOrHold2 = 99;

        private const double ShieldReleaseAfterLastPulseSeconds = 0.22;
        private const double ShieldPulseIgnoreAfterReleaseSeconds = 0.25;

        private readonly GhostKing king;
        private Inventory inventory = null!;
        private Weapon weapon = null!;
        private InventItem weaponItem = null!;
        // One pre-sized circular FIFO. Slot/edge and its inline timestamp share the queue's
        // count and advance together in RemoveHead. No action object or second pending stage.
        private const int MaxQueuedActions = 8;
        [System.Runtime.CompilerServices.InlineArray(MaxQueuedActions)]
        private struct ArrivalTimes { private long _first; }
        private readonly Queue<(int Slot, bool Interrupt)> queuedActions = new(MaxQueuedActions);
        private ArrivalTimes _arrivals;
        private int _head;
        private int pendingSlot = -1;
        private dc.pr.Level? _stepLevel;
        private double _lastFrame, _fraction;
        private long _shieldLastPulseTicks;
        private bool _shieldActive;
        private bool _idleShieldClean, _idleVisualOnly;
        private int _idleSlot, _idlePermanentId;
        private long _lastShieldReleaseTimestamp;
        private string _activeKindId = string.Empty;
        private bool _meleeSwingActive;
        private readonly HashSet<string> _quarantinedKinds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _visualOnlyNoticeKinds = new(StringComparer.OrdinalIgnoreCase);

        public bool IsShieldActive => _shieldActive;
        internal bool IsMeleeSwingActive => _meleeSwingActive;
        public bool IsAttackActive => _meleeSwingActive || _shieldActive;
        internal bool HasQueuedPress => queuedActions.Count != 0 && QueuedPresses() != 0;
        // A follow-up press can wait behind a running swing. Only the successful
        // prepare transfers facing, before SyncSource copies the king's direction.
        internal System.Action<GhostKing>? BeforePrepare;
        internal (string? Name, int? Queue, bool? G) PendingLoop;
        // Reader time of the body edge that the presenter offers now, and of PendingLoop.
        internal long OfferedAt, PendingAt;

        // A weapon is ready for the next strike long before its swing is over on screen. The own hero shows the rest,
        // until the pose ends or he walks (Hero.hx:5122), so the avatar holds it as well.
        private bool _poseHeld;
        private nint _poseBefore; // what the sprite was playing at the press
        private long _poseStart;  // when the swing replaced it, 0 while the weapon charges
        internal bool IsPoseHeld => _poseHeld;

        /// <summary>A loop that waits for the running swing, or that does not end the one on screen.</summary>
        internal bool Defers(string? loop) => IsAttackActive || (_poseHeld && !HasLeft(loop, OfferedAt));

        // The partner leaves a swing by walking or jumping. He also stands idle while it charges, and Steam sends that idle
        // three times (MaybeReaffirmHeroAnim), so a copy can come after the swing has begun. One that ends it comes much later.
        private bool HasLeft(string? loop, long at) =>
            loop != null && at > _poseStart + (loop == "idle" ? Stopwatch.Frequency * 3 / 20 : 0);

        public KingWeaponsManager(Hero hero, GhostKing king) : base(hero)
        {
            this.king = king;
        }

        public override void init()
        {
            var inv = king.inventory;
            if(inv != null)
                inventory = inv;
        }

        /// <summary>
        /// Runs remote weapon visuals defensively. A remote weapon is never important enough to let a
        /// Hashlink/weapon-specific failure terminate the co-op run: known-dangerous kinds are visual-only,
        /// and any unexpected runtime failure quarantines that kind for this ghost until it is recreated.
        /// Real enemy HP/death remains authoritative through MobSync.
        /// </summary>
        public void update()
        {
            try
            {
                if(_poseHeld && KingWeaponSupport.PlayingOnce(king.spr) == 0) RestoreRemoteIdlePose();
                UpdateCore();
            }
            catch(Exception ex)
            {
                QuarantineCurrentWeapon("update", ex);
            }
        }

        private void UpdateCore()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            if(hero == null) return;
            var inv = king.inventory;
            if(inventory == null && inv != null)
                inventory = inv;

            // Consume at most one transition per hero tick. A blocked press stays at
            // the head and cannot be overtaken by a later press or interrupt.
            long now = Stopwatch.GetTimestamp();
            while(HeadExpired(now)) RemoveHead();
            bool hasAction = queuedActions.TryPeek(out var action);
            bool press = hasAction && !action.Interrupt;
            if(hasAction && action.Interrupt && action.Slot >= 0 && pendingSlot >= 0 && action.Slot != pendingSlot)
            {
                // Switching already ended that slot's action. Its delayed INT must
                // not retire the weapon that took its place.
                RemoveHead();
                hasAction = false;
            }
            else if(hasAction && action.Slot >= 0 && action.Slot != pendingSlot)
            {
                if(weapon != null && (IsAttackActive || (!weapon.destroyed && weapon.isCharging())))
                    InterruptCurrent(weapon, now);
                DisposeCurrentWeaponSafely();
                pendingSlot = action.Slot;
                _shieldActive = _meleeSwingActive = false;
                _shieldLastPulseTicks = _lastShieldReleaseTimestamp = 0;
            }

            var item = GetWeaponItem(pendingSlot);
            if(item == null || item.kind?.Index == InventItemKind.Indexes.Meta)
            {
                _idleShieldClean = false;
                return;
            }

            var kindId = GetWeaponKindId(item) ?? string.Empty;
            bool unsafeKind = KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId);
            bool quarantine = kindId.Length > 0 && _quarantinedKinds.Contains(kindId);
            if(_idleShieldClean && weapon == null && !_shieldActive && !hasAction &&
                ReferenceEquals(weaponItem, item) && _activeKindId == kindId && _idleSlot == pendingSlot &&
                _idlePermanentId == item.permanentId && _idleVisualOnly == (unsafeKind || quarantine) && ShieldBucketsEmpty())
                return;
            _idleShieldClean = false;
            if(unsafeKind || quarantine)
            {
                if(hasAction) RemoveHead();
                EnterVisualOnlyMode(item, kindId, unsafeKind ? "known-unsafe" : "runtime-quarantine");
                return;
            }

            if(NeedsWeaponRebuild(item))
            {
                var rebuildStart = RuntimeHitchWatch.Start();
                DisposeCurrentWeaponSafely();

                weaponItem = item;
                _activeKindId = kindId;
                _shieldActive = false;
                _shieldLastPulseTicks = 0;
                _lastShieldReleaseTimestamp = 0;
                _meleeSwingActive = false;
                bool cleared = ClearShieldAffects();

                // Do not construct an idle detached weapon merely because the remote player equipped it.
                // A runtime is needed only when an actual remote attack arrives. Flint's sender never
                // requests that duplicated execution, so its powered-feedback runtime is never created.
                if(!press)
                {
                    RememberIdleCleanup(item, false, cleared);
                    if(hasAction) RemoveHead();
                    return;
                }

                // Create only the raw vanilla runtime first. Flint/powered-feedback weapons must be
                // recognized before binding the detached ghost or patching/advancing any skill.
                var candidate = KingWeaponSupport.CreateWeaponCandidate(hero, item);
                weapon = candidate;
                if(KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, candidate, out var unsafeReason))
                {
                    if(kindId.Length > 0)
                        _quarantinedKinds.Add(kindId);

                    // Do not call dispose on this raw unsafe candidate: a Flint dispose/interrupt path
                    // can itself enter stopPoweredFeedback. It was never bound or advanced and is left
                    // for the Hashlink runtime to reclaim.
                    RemoveHead();
                    EnterVisualOnlyMode(item, kindId, unsafeReason, disposeCurrent: false);
                    return;
                }

                KingWeaponSupport.ActivateRemoteWeapon(candidate, king);
                if(perfEnabled && RuntimeHitchWatch.GetElapsedMilliseconds(rebuildStart) >= RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                    LogKingWeaponsStepIfSlow(
                        "KingWeaponsManager.Rebuild",
                        rebuildStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"pendingSlot={pendingSlot} permanentId={item.permanentId} kind={kindId} weapon={weapon?.GetType().Name ?? "null"}"));
            }

            var activeWeapon = weapon;
            if(activeWeapon == null)
                return;

            var game = dc.pr.Game.Class.ME;
            if(game != null) activeWeapon.cd.update(game.tmod);
            now = Stopwatch.GetTimestamp();
            // The first native build can take time. Recheck before consuming its press.
            if(hasAction && HeadExpired(now))
            {
                RemoveHead();
                press = hasAction = false;
            }
            bool interrupt = hasAction && action.Interrupt;
            int steps = StepsThisFrame();

            if(activeWeapon is BaseShield shield)
            {
                var shieldStart = RuntimeHitchWatch.Start();
                if(interrupt)
                {
                    RemoveHead();
                    InterruptCurrent(shield, now);
                }
                else if(press)
                {
                    // Only the 220 ms fallback leaves a late-pulse suppression window.
                    bool ignore = _lastShieldReleaseTimestamp != 0 &&
                        Stopwatch.GetElapsedTime(_lastShieldReleaseTimestamp, now).TotalSeconds < ShieldPulseIgnoreAfterReleaseSeconds;
                    if(ignore || _shieldActive || shield.isReady())
                    {
                        do { RemoveHead(); }
                        while(queuedActions.TryPeek(out var next) && next == action);
                        if(!ignore)
                        {
                            _shieldLastPulseTicks = now;
                            if(!_shieldActive)
                            {
                                ClearShieldAffects();
                                BeforePrepare?.Invoke(king);
                                KingWeaponSupport.SyncSource(shield);
                                shield.prepare(getWeaponAttackSpeed(shield));
                                _shieldActive = true;
                            }
                        }
                    }
                }

                if(_shieldActive && !shield.destroyed)
                {
                    try { shield.onShieldHolding(1.0); } catch { }
                    bool release = _shieldLastPulseTicks != 0 &&
                        Stopwatch.GetElapsedTime(_shieldLastPulseTicks, now).TotalSeconds > ShieldReleaseAfterLastPulseSeconds;
                    // ReleaseShield itself performs a final step.
                    if(release && steps > 1) steps = 1;
                    for(int i = 0; i < steps && !shield.destroyed; i++)
                    {
                        shield.fixedUpdate();
                        shield.postUpdate();
                    }
                    if(release) ReleaseShield(now);
                }

                if(perfEnabled && RuntimeHitchWatch.GetElapsedMilliseconds(shieldStart) >= RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                    LogKingWeaponsStepIfSlow(
                        "KingWeaponsManager.ShieldUpdate",
                        shieldStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"shieldActive={(_shieldActive ? 1 : 0)} pendingAttacks={QueuedPresses()} pendingInterrupts={queuedActions.Count - QueuedPresses()} weapon={activeWeapon.GetType().Name}"));

                var shieldTotalMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
                if(perfEnabled && shieldTotalMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
                {
                    RuntimeHitchWatch.LogSlow(
                        ModEntry.Instance?.Logger,
                        "KingWeaponsManager.Update",
                        shieldTotalMs,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"pendingAttacks={QueuedPresses()} pendingInterrupts={queuedActions.Count - QueuedPresses()} shieldActive={(_shieldActive ? 1 : 0)} weapon={activeWeapon.GetType().Name}"));
                }

                return;
            }

            if(press && activeWeapon.isReady())
            {
                RemoveHead();
                BeforePrepare?.Invoke(king);
                KingWeaponSupport.SyncSource(activeWeapon);
                _poseBefore = KingWeaponSupport.PlayingOnce(king.spr);
                _poseStart = 0;
                _poseHeld = false;
                KingWeaponSupport.LetShoot(activeWeapon);
                activeWeapon.prepare(getWeaponAttackSpeed(activeWeapon));
                _meleeSwingActive = true;
            }

            // An interrupt can need its own finishing step. Bows advance recoveries
            // only, without re-triggering the full bow fixed logic.
            if(interrupt && steps > 1) steps = 1;
            for(int i = 0; i < steps && !activeWeapon.destroyed; i++)
            {
                if(activeWeapon is not BaseBow) KingWeaponSupport.FixedStep(activeWeapon);
                activeWeapon.postUpdate();
            }
            if(_meleeSwingActive && _poseStart == 0 && KingWeaponSupport.PlayingOnce(king.spr) is var pose and not 0 && pose != _poseBefore)
                _poseStart = ModEntry.AttackPoseNow();

            if(interrupt)
            {
                RemoveHead();
                InterruptCurrent(activeWeapon, now);
            }
            else if(_meleeSwingActive &&
                     !activeWeapon.destroyed &&
                     !activeWeapon.isCharging() &&
                     activeWeapon.isReady())
            {
                // Melee/ranged ATK uses stopOnLastFrame; without a locomotion ANIM change the
                // ghost stays frozen on the last attack frame while the player stands still.
                _meleeSwingActive = false;
                _poseHeld = KingWeaponSupport.PlayingOnce(king.spr) != 0 && !HasLeft(PendingLoop.Name, PendingAt);
                if(!_poseHeld) RestoreRemoteIdlePose();
            }

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if(hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    ModEntry.Instance?.Logger,
                    "KingWeaponsManager.Update",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"pendingAttacks={QueuedPresses()} pendingInterrupts={queuedActions.Count - QueuedPresses()} shieldActive={(_shieldActive ? 1 : 0)} weapon={activeWeapon.GetType().Name}"));
            }
        }

        // age is the time since the reader received the action. The network queue
        // can stay parked for seconds behind a local scene or dialog.
        public void queueAttack(int slot = -1, long age = 0) => QueueAction(slot, false, age);

        public void queueInterrupt(int slot = -1, long age = 0) => QueueAction(slot, true, age);

        internal static bool IsOver(long age) => age > Stopwatch.Frequency * 3 / 10;

        // The slot rules of UpdateCore for a row that is too old to play: a press of the other
        // slot ends the running action, a delayed interrupt of the other slot does not.
        internal bool IsEndedBy(int slot, bool interrupt) => IsAttackActive &&
            (interrupt ? slot < 0 || pendingSlot < 0 || slot == pendingSlot : slot >= 0 && slot != pendingSlot);

        private void QueueAction(int slot, bool interrupt, long age)
        {
            long arrival = Stopwatch.GetTimestamp() - age;
            // The first drain may precede weapon creation. Only a known shield can
            // refresh the tail here. An intervening INT or other slot breaks the run.
            if(!interrupt && weapon is BaseShield && slot >= 0 && slot == pendingSlot && queuedActions.Count != 0)
            {
                (int Slot, bool Interrupt) tail = default;
                foreach(var edge in queuedActions) tail = edge;
                if(tail == (slot, false) && StillEquipped(slot))
                {
                    _arrivals[(_head + queuedActions.Count - 1) % MaxQueuedActions] = arrival;
                    return;
                }
            }

            if(queuedActions.Count == MaxQueuedActions) RemoveHead();
            _arrivals[(_head + queuedActions.Count) % MaxQueuedActions] = arrival;
            queuedActions.Enqueue((slot, interrupt));
        }

        private bool StillEquipped(int slot)
        {
            // INV may already have replaced this shield before the next update.
            // If the proxy is unavailable, preserve both edges for the consumer.
            try { return ReferenceEquals(king.inventory?.getEquippedWeaponOn(slot), weaponItem); }
            catch { return false; }
        }

        private void RemoveHead()
        {
            queuedActions.Dequeue();
            _head = (_head + 1) % MaxQueuedActions;
        }

        private bool HeadExpired(long now) =>
            queuedActions.Count != 0 && IsOver(now - _arrivals[_head]);

        // Presentation and slow-log fields only. Playback consumes the ordered edges.
        private int QueuedPresses()
        {
            int count = 0;
            foreach(var edge in queuedActions)
                if(!edge.Interrupt) count++;
            return count;
        }

        private int StepsThisFrame()
        {
            if(!TwinCells.Platform.SwitchTable.Partner.WeaponFtime) return 1;

            // Follow the same live clock as B05 FTIME. Never assume a fixed 30 or 60 Hz.
            dc.pr.Level? level;
            double frame;
            try
            {
                level = king._level;
                frame = level?.ftime ?? double.NaN;
            }
            catch
            {
                _stepLevel = null;
                return 1;
            }

            double delta = frame - _lastFrame;
            bool reset = level == null || !ReferenceEquals(level, _stepLevel) ||
                !double.IsFinite(delta) || delta < 0;
            _stepLevel = double.IsFinite(frame) ? level : null;
            _lastFrame = frame;
            if(reset)
            {
                _fraction = 0;
                return 1;
            }

            double due = delta + _fraction;
            double whole = Math.Floor(due);
            _fraction = due - whole; // Drop excess whole steps after a stall.
            return (int)Math.Min(2, whole);
        }

        private void InterruptCurrent(Weapon current, long now)
        {
            if(current is BaseShield)
            {
                if(!current.destroyed && (_shieldActive || current.isCharging())) ReleaseShield(now);
                // Reliable INT closes this hold. The next ATK is a fresh press even
                // if the fallback released the shield first.
                _lastShieldReleaseTimestamp = 0;
                return;
            }

            if(!current.destroyed && (current.isCharging() || (_meleeSwingActive && !current.isReady())))
            {
                try { current.interrupt(); } catch { }
                if(current is not BaseBow)
                {
                    try { KingWeaponSupport.FixedStep(current); } catch { }
                }
                try { current.postUpdate(); } catch { }
            }
            _meleeSwingActive = false;
            RestoreRemoteIdlePose();
        }

        /// <summary>Disposes the managed weapon and clears shield state; call when GhostKing is torn down to avoid use-after-dispose.</summary>
        internal void DisposeManagedWeapon()
        {
            ClearShieldAffects();
            DisposeCurrentWeaponSafely();
            weaponItem = null!;
            _activeKindId = string.Empty;
            queuedActions.Clear();
            _head = 0;
            pendingSlot = -1;
            _shieldActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = 0;
            _meleeSwingActive = false;
            _poseHeld = false;
            PendingLoop = default;
            _quarantinedKinds.Clear();
            _visualOnlyNoticeKinds.Clear();
        }

        private void EnterVisualOnlyMode(InventItem item, string kindId, string reason, bool disposeCurrent = true)
        {
            if(disposeCurrent)
            {
                DisposeCurrentWeaponSafely();
            }
            else
            {
                var unsafeCandidate = weapon;
                weapon = null!;
                try
                {
                    if(unsafeCandidate != null)
                        KingWeaponSupport.Unbind(unsafeCandidate);
                }
                catch
                {
                }
            }

            weaponItem = item;
            _activeKindId = kindId;
            _shieldActive = false;
            _meleeSwingActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = 0;
            RememberIdleCleanup(item, true, ClearShieldAffects());

            var logKey = string.IsNullOrWhiteSpace(kindId) ? "<unknown>" : kindId;
            if(_visualOnlyNoticeKinds.Add(logKey))
            {
                ModEntry.Instance?.Logger.Information(
                    "[NetMod][RemoteWeaponGuard] visual-only remote replay kind={Kind} reason={Reason}; MobSync still carries authoritative damage",
                    logKey,
                    reason);
            }
        }

        private void QuarantineCurrentWeapon(string step, Exception ex)
        {
            var kindId = !string.IsNullOrWhiteSpace(_activeKindId)
                ? _activeKindId
                : GetWeaponKindId(weaponItem) ?? "<unknown>";

            if(!string.Equals(kindId, "<unknown>", StringComparison.Ordinal))
                _quarantinedKinds.Add(kindId);

            DisposeCurrentWeaponSafely();
            queuedActions.Clear();
            _head = 0;
            pendingSlot = -1;
            _shieldActive = false;
            _meleeSwingActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = 0;
            ClearShieldAffects();

            var logger = ModEntry.Instance?.Logger;
            if(logger != null)
            {
                logger.Warning(
                    ex,
                    "[NetMod][RemoteWeaponGuard] quarantined unsafe remote weapon kind={Kind} step={Step}; continuing with visual-only replay",
                    kindId,
                    step);
            }
        }

        private void DisposeCurrentWeaponSafely()
        {
            _stepLevel = null;
            var current = weapon;
            weapon = null!;
            if(current == null)
                return;

            try { KingWeaponSupport.RetireRemoteWeapon(current); } catch { }
        }

        private bool NeedsWeaponRebuild(InventItem item)
        {
            if(item == null)
                return false;
            if(weapon == null || weapon.destroyed || weaponItem == null)
                return true;
            if(ReferenceEquals(weaponItem, item))
                return false;

            var oldPermanentId = weaponItem.permanentId;
            var newPermanentId = item.permanentId;
            if(oldPermanentId != 0 && newPermanentId != 0 && oldPermanentId != newPermanentId)
                return true;

            var oldKind = GetWeaponKindId(weaponItem);
            var newKind = GetWeaponKindId(item);
            if(!string.Equals(oldKind, newKind, StringComparison.Ordinal))
                return true;

            if(weaponItem.posID != item.posID)
                return true;

            return false;
        }

        private static string? GetWeaponKindId(InventItem? item)
        {
            if(item?.kind is InventItemKind.Weapon w)
                return w.Param0?.ToString();
            return null;
        }

        private void RememberIdleCleanup(InventItem item, bool visualOnly, bool cleared)
        {
            _idleSlot = pendingSlot;
            _idlePermanentId = item.permanentId;
            _idleVisualOnly = visualOnly;
            _idleShieldClean = cleared;
        }

        // Native code can add affects between ticks, even without an incoming replay.
        // Match GhostKing.HasAffect's bucket representation. Unreadable state retries cleanup.
        private bool ShieldBucketsEmpty()
        {
            try
            {
                var affects = king.affects;
                var buckets = affects?.array;
                if(buckets == null) return false;
                int length = affects!.length;
                bool Empty(int id) => id >= length || buckets[id] is null or dc.hl.types.ArrayObj { length: 0 };
                return Empty(ShieldAffectClearBlockOrHold0) && Empty(ShieldAffectClearBlockOrHold1) &&
                    Empty(ShieldAffectClearBlockOrHold2);
            }
            catch { return false; }
        }

        private bool ClearShieldAffects()
        {
            _idleShieldClean = false;
            bool ok = true;
            try { king.removeAllAffects(ShieldAffectClearBlockOrHold0); } catch { ok = false; }
            try { king.removeAllAffects(ShieldAffectClearBlockOrHold1); } catch { ok = false; }
            try { king.removeAllAffects(ShieldAffectClearBlockOrHold2); } catch { ok = false; }
            return ok;
        }

        private void ReleaseShield(long now)
        {
            var hitchStart = RuntimeHitchWatch.Start();
            if(weapon is BaseShield shieldToRelease)
            {
                try { shieldToRelease.tryToCancel(false); } catch { }
                try { shieldToRelease.onShieldReleased(); } catch { }
            }

            try { weapon.interrupt(); } catch { }
            try { weapon.fixedUpdate(); } catch { }
            try { weapon.postUpdate(); } catch { }
            _shieldActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = now;
            ClearShieldAffects();
            RestoreRemoteIdlePose();
            if(RuntimeHitchWatch.Enabled && RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart) >= RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                LogKingWeaponsStepIfSlow(
                    "KingWeaponsManager.ReleaseShield",
                    hitchStart,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"weapon={weapon?.GetType().Name ?? "null"}"));
        }

        /// <summary>Another pose has taken the sprite. The held swing must not put idle over it.</summary>
        internal void ReleasePose() => _poseHeld = false;

        private void RestoreRemoteIdlePose()
        {
            _poseHeld = false;
            try { king.spr?._animManager?.play("idle".AsHaxeString(), null, null)?.loop(null); } catch { }
        }

        private static void LogKingWeaponsStepIfSlow(string key, long stepStart, string? details)
        {
            var stepMs = RuntimeHitchWatch.GetElapsedMilliseconds(stepStart);
            if(stepMs < RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                return;

            RuntimeHitchWatch.LogSlow(ModEntry.Instance?.Logger, key, stepMs, details);
        }

        private InventItem? GetWeaponItem(int slot)
        {
            var inv = inventory;
            if(inv != null)
            {
                if(slot >= 0)
                {
                    var prefer = inv.getEquippedWeaponOn(slot);
                    if(prefer != null) return prefer;
                }
                var w0 = inv.getEquippedWeaponOn(0);
                if(w0 != null) return w0;
                var w1 = inv.getEquippedWeaponOn(1);
                if(w1 != null) return w1;
            }

            if(ModEntry._net == null)
                return ModEntry.Instance?.inventItem;
            return null;
        }
    }
}
