using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Tools;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;
using TwinCells.Diagnostics;
using TwinCells.Platform;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // B48 owns only the guest presentation. No transport or death work originates here.
        // All accesses are on the game thread. Registry mutations share the existing Sync lock.
        // A killed ordinary mob gets a full mark: it freezes and disappears. An elite gets a light one: its bar waits at
        // one HP. Both kinds can no longer hurt the local hero.
        private static class KillPending
        {
            private sealed class Mark(Mob owner, int id, NetNode net, long strike, long tick, int life, bool full)
            {
                internal readonly Mob Owner = owner;
                internal readonly int Id = id, Uid = owner.__uid, Token = s_levelIdentityToken, Build = s_levelIdentityGeneration;
                internal readonly NetNode Net = net;
                // ClearMobSyncQueues rotates this even before the first admission on the same NetNode.
                internal readonly TrackedMobAliasCache.World World = TrackedMobAliasCache.CurrentWorld;
                internal readonly ClientBirth? Birth = s_birthById.GetValueOrDefault(id);
                internal NetNode.MobAdmission? Link = net.GuestAdmission;
                internal readonly bool Full = full, Targetable = owner._targetable;
                internal readonly long Tick = tick;
                // The strike whose answer decides (GuestStrikes), and when it was made.
                internal long Strike = strike, Since = tick;
                internal int HostLife = life;
                // The binding, the ticket or the enemy is gone. The next look ends the mark.
                internal bool Forgotten;
                internal dc.ui.LifeBar? Bar;
                internal bool Visible;
                internal bool[] Pieces = Array.Empty<bool>();
                internal dc.libs.heaps.slib.HSprite? Body;
                internal bool BodyVisible;
            }

            private static readonly Dictionary<Mob, Mark> Active = new(ReferenceEqualityComparer.Instance);
            // Enemies that came back and wait for their next fixed step.
            private static readonly HashSet<Mob> Returned = new(ReferenceEqualityComparer.Instance);
            private static bool attempted, ready;

            private static class Metrics
            {
                internal static readonly PerfCounters.Counter Marks = new("marks"), Hit = new("hit"),
                    Refused = new("refused"), Timeout = new("timeout"), Cut = new("cut"), Damage = new("damage");
                internal static readonly PerfCounters.Histogram Death = new("onDieMs");
                static Metrics() => PerfCounters.Register("MOB_KILL", Marks, Hit, Refused, Timeout, Cut, Death, Damage);
            }

            // Optional proxies are resolved once, as in B17. Entity.postUpdate copies visible to
            // the four BatchElements and every tick line before the mod's postUpdate callback.
            private static class Bars
            {
                private static readonly System.Type Bar = typeof(dc.ui.LifeBar);
                private static readonly Func<dc.ui.LifeBar, bool> Get = Bar.GetProperty("visible")!.GetMethod!
                    .CreateDelegate<Func<dc.ui.LifeBar, bool>>();
                private static readonly Action<dc.ui.LifeBar, bool> Set = Bar.GetProperty("visible")!.SetMethod!
                    .CreateDelegate<Action<dc.ui.LifeBar, bool>>();
                private static readonly Func<dc.ui.LifeBar, dc.hl.types.ArrayObj> Lines = Bar.GetProperty("lines")!.GetMethod!
                    .CreateDelegate<Func<dc.ui.LifeBar, dc.hl.types.ArrayObj>>();
                private static readonly Func<dc.ui.LifeBar, object>[] Pieces =
                    { Piece("bg"), Piece("bar"), Piece("lastMax"), Piece("outline") };
                private static Func<dc.ui.LifeBar, object> Piece(string name) =>
                    Bar.GetProperty(name)!.GetMethod!.CreateDelegate<Func<dc.ui.LifeBar, object>>();
                private static readonly (Func<object, bool> Get, Action<object, bool> Set) Element =
                    ((Func<object, bool>, Action<object, bool>))typeof(Bars)
                    .GetMethod(nameof(Bind), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .MakeGenericMethod(Bar.GetProperty("bg")!.PropertyType.GetProperty("visible")!.DeclaringType!)
                    .Invoke(null, null)!;

                private static (Func<object, bool>, Action<object, bool>) Bind<T>() where T : class
                {
                    var visible = typeof(T).GetProperty("visible")!;
                    var get = visible.GetMethod!.CreateDelegate<Func<T, bool>>();
                    var set = visible.SetMethod!.CreateDelegate<Action<T, bool>>();
                    return (item => item is T piece && get(piece),
                        (item, value) => { if (item is T piece) set(piece, value); });
                }

                internal static void Show(Mark mark, bool restore)
                {
                    var bar = mark.Owner.lifeBar;
                    if (bar == null) return;
                    var lines = Lines(bar);
                    int count = Pieces.Length + (lines?.length ?? 0);
                    bool capture = mark.Bar == null || (!ReferenceEquals(mark.Bar, bar) &&
                        (bar.HashlinkPointer == IntPtr.Zero || mark.Bar.HashlinkPointer != bar.HashlinkPointer));
                    if (capture)
                    {
                        if (restore) return;
                        mark.Visible = Get(bar);
                        mark.Pieces = new bool[count];
                        mark.Bar = bar;
                    }
                    Set(bar, restore && mark.Visible);
                    for (int i = 0; i < count; i++)
                    {
                        object item = i < Pieces.Length ? Pieces[i](bar) : lines!.getDyn(i - Pieces.Length);
                        if (capture) mark.Pieces[i] = Element.Get(item);
                        Element.Set(item, restore && (i < mark.Pieces.Length ? mark.Pieces[i] : mark.Visible));
                    }
                }
            }

            // The body of a killed mob. If it cannot be hidden, the dead enemy only freezes.
            private static class Corpse
            {
                // Runs after the native postUpdate, which writes this flag. Never write Entity.visible: culling and
                // interest read it.
                internal static void Hide(Mark mark)
                {
                    try
                    {
                        if (mark.Owner.spr is not { } body) return;
                        if (mark.Body == null || mark.Body.HashlinkPointer != body.HashlinkPointer)
                            (mark.Body, mark.BodyVisible) = (body, body.visible);
                        if (body.visible) body.set_visible(false);
                    }
                    catch (Exception) { /* The enemy is still frozen and harmless. */ }
                }

                internal static void Restore(Mark mark)
                {
                    if (mark.Body is { } body && body.visible != mark.BodyVisible) body.set_visible(mark.BodyVisible);
                    mark.Body = null;
                }

                internal static void Burst(Mob mob)
                {
                    try { dc.Splatter.Class?.singleHeavy?.Invoke(mob); }
                    catch (Exception) { /* The enemy is gone all the same. */ }
                }
            }
            private static bool Eligible(Mob owner, int id) =>
                !NativeDeathCompleted(owner) && IsLevelIdentityReadyLocked(owner._level) &&
                !s_pendingCulledMobDeaths.Contains(owner) && CombatRules.Shared(owner) &&
                !BossPartRoster.HasPublication(id) &&
                !RetiredClientTarget(owner) && !s_deferredOwnedReplicas.ContainsKey(id) &&
                (!s_birthById.TryGetValue(id, out var birth) || !birth.Ambiguous &&
                    (ReferenceEquals(owner, birth.Replica) || ReferenceEquals(owner, birth.BoundNative)));

            // A recorded own strike that the guest's game takes for a kill. Only the first one makes a mark: every later
            // tick on an enemy that waits at one HP is lethal too, and would push the decision away.
            internal static void Strike(Mob mob, long strike, int fallbackLife)
            {
                if (!ready || !TryClientPointerOwner(mob, out int id) || id <= 0 || BirthIsDead(id)) return;
                var owner = IdToMob[id];
                if (Live(owner) is { } old)
                {
                    Pin(old);
                    return;
                }
                var net = LobbySession.NetRef;
                if (!IsClient(net) || !Eligible(owner, id) || IsMobCulledLocally(owner)) return;
                if (s_birthById.TryGetValue(id, out var birth) && birth.Life > 0) fallbackLife = birth.Life;
                int hostLife = GetClientAuthoritativeLifeFallback(owner, fallbackLife);
                if (hostLife <= 0) return;
                var mark = new Mark(owner, id, net!, strike, GuestStrikes.TickOf(strike), hostLife, CombatRules.Ordinary(owner));
                Active[owner] = mark;
                Metrics.Marks.Add();
                if (Pin(mark) && mark.Full) Corpse.Burst(owner);
            }

            // One own strike got its answer or lost it. The host life without the damage that is still under way decides
            // whether the enemy can be alive. Legacy stands for no answer.
            internal static void Settle(Mob owner, int id, long strike, HitOutcome outcome, int life)
            {
                if (Active.Count == 0 || !Active.TryGetValue(owner, out var mark) || mark.Id != id || Live(owner) == null) return;
                bool alive = outcome == HitOutcome.Hit && life > 0;
                if (alive) mark.HostLife = life;
                // MOBDIE follows a kill. Until then, or until the deadline, the enemy stays gone.
                if (strike < mark.Strike || !alive && outcome is HitOutcome.Hit or HitOutcome.Gone) return;
                if (mark.HostLife - clientOpenDamage.GetValueOrDefault(owner).Sum > 0)
                {
                    Release(mark, alive ? Metrics.Hit : Metrics.Refused, true);
                    return;
                }
                long next = GuestStrikes.OldestOpen(owner);
                if (next != 0) (mark.Strike, mark.Since) = (next, GuestStrikes.TickOf(next));
            }

            private static bool Current(Mark mark)
            {
                var owner = mark.Owner;
                if (!ReferenceEquals(LobbySession.NetRef, mark.Net) || !IsClient(mark.Net) || !MobSyncActive ||
                    !ReferenceEquals(mark.World, TrackedMobAliasCache.CurrentWorld) ||
                    mark.Build != s_levelIdentityGeneration || mark.Token != s_levelIdentityToken ||
                    !ReferenceEquals(IdToMob.GetValueOrDefault(mark.Id), owner) ||
                    !ReferenceEquals(s_birthById.GetValueOrDefault(mark.Id), mark.Birth) ||
                    !TryClientPointerOwner(owner, out var id) || id != mark.Id || owner.__uid != mark.Uid ||
                    BirthIsDead(id) || !Eligible(owner, id)) return false;
                var link = mark.Net.GuestAdmission;
                mark.Link ??= link; // a registered mob can precede the very first HIT or STATE
                return ReferenceEquals(mark.Link, link);
            }

            private static Mark? Find(Mob mob)
            {
                if (Active.Count == 0) return null;
                if (Active.TryGetValue(mob, out var direct)) return direct;
                return TryClientPointerOwner(mob, out int id) ? Active.GetValueOrDefault(IdToMob[id]) : null;
            }

            // The mark itself keeps the enemy at one HP. ClientLifeForWrite asks for it.
            private static bool Pin(Mark mark)
            {
                var owner = mark.Owner;
                try
                {
                    if (owner.life != 1) owner.life = 1;
                    if (!mark.Full) return true;
                    if (owner._targetable) owner._targetable = false;
                    Bars.Show(mark, false);
                    Corpse.Hide(mark);
                    return true;
                }
                catch (Exception) { Release(mark, Metrics.Cut, true); return false; }
            }

            private static void Release(Mark mark, PerfCounters.Counter? cause, bool restoreLife)
            {
                var owner = mark.Owner;
                if (!Active.Remove(owner)) return;
                cause?.Add();
                clientPendingSuppressedMobDies.Remove(owner);
                try
                {
                    if (owner.__uid != mark.Uid || owner.destroyed) return;
                    // Entity.onDie sets onDieDone before calling destroy. Disposal still
                    // needs the original bit to unlink the body, even on this last call.
                    if (mark.Full && mark.Targetable && !owner._targetable) owner._targetable = true;
                    if (owner.onDieDone) return;
                    if (restoreLife && (cause != Metrics.Cut || owner.life == 1))
                    {
                        // The host life without the guest's strikes that are still under way.
                        owner.life = System.Math.Clamp(ClientLifeForWrite(owner, mark.HostLife), 1, System.Math.Max(1, owner.maxLife));
                        // Without an initial host sample the only safe fallback can be one.
                        // Ask for the normal reinterest repair instead of inventing missing HP.
                        if (cause == Metrics.Timeout && !clientMobTargets.ContainsKey(owner) &&
                            !s_clientHitBeforeState.ContainsKey(owner))
                            EnqueueClientMobDirtyLocked(mark.Id, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
                    }
                    if (!mark.Full) return;
                    Bars.Show(mark, true);
                    Corpse.Restore(mark);
                    if (restoreLife) Returned.Add(owner);
                }
                catch (Exception) { /* Proxy already retired. Never transfer its presentation to a replacement. */ }
            }

            private static Mark? Live(Mob mob)
            {
                var mark = Find(mob);
                if (mark == null) return null;
                try { if (!mark.Forgotten && Current(mark)) return mark; }
                catch (Exception) { /* A retired wrapper cannot remain a contact blocker. */ }
                Release(mark, Metrics.Cut, !BirthIsDead(mark.Id));
                return null;
            }

            // Under Sync. The native body still belongs to a registry change that is running, so only take note.
            internal static void Forget(Mob mob)
            {
                Returned.Remove(mob);
                if (Active.Count != 0 && Active.TryGetValue(mob, out var mark)) mark.Forgotten = true;
            }

            // Under Sync. The guest takes the room over, so nobody will answer for these any more. They are dead to him.
            internal static void HandOver(List<Mob> killed)
            {
                foreach (var mark in Active.Values)
                {
                    if (!killed.Contains(mark.Owner)) killed.Add(mark.Owner);
                    Release(mark, null, false);
                }
                Returned.Clear();
            }

            internal static void ForgetAll()
            {
                Returned.Clear();
                foreach (var mark in Active.Values) mark.Forgotten = true;
            }

            // A skipped first snapshot must not seed the authoritative target with our 1 HP.
            internal static int UnmaskedLife(Mob mob) => Live(mob)?.HostLife ?? mob.life;

            // True if nothing else may write this body or its HP.
            internal static bool Hold(Mob mob)
            {
                if (Active.Count == 0) return false;
                lock (Sync) return Live(mob) is { } mark && Pin(mark) && mark.Full;
            }

            // Neither kind can hurt the local hero or start an attack.
            internal static bool Blocks(Mob mob)
            {
                if (Active.Count == 0) return false;
                lock (Sync) return Live(mob) != null;
            }

            internal static bool Hidden(Mob mob)
            {
                if (Active.Count == 0) return false;
                lock (Sync) return Live(mob) is { Full: true };
            }

            // Called at the end of the replica's fixed step.
            internal static bool Freeze(Mob mob)
            {
                if (!Hidden(mob)) return false;
                mob.dx = mob.dy = mob.bdx = mob.bdy = 0;
                return true;
            }

            internal static bool TakeReturned(Mob mob)
            {
                if (Returned.Count == 0) return false;
                lock (Sync) return Returned.Remove(mob);
            }

            // Called under Sync after B19 accepts a row and before any target/birth write. The row proves nothing about
            // the strike, because its verdict comes first. It only refreshes the HP that a rollback shows.
            internal static bool Accept(Mob mob, int life, long ordinal)
            {
                if (Live(mob) is not { } mark) return true;
                if (life <= 0 || ordinal == 0) return false; // no speculative zero or unstamped catch-up
                mark.HostLife = life;
                return true;
            }

            internal static void Defer(Mob mob)
            {
                lock (Sync)
                    if (Find(mob) is { } mark) Release(mark, null, false);
            }

            internal static void Confirm(Mob mob, long now)
            {
                lock (Sync)
                {
                    if (Find(mob) is not { } mark) return;
                    if (ReferenceEquals(mark.Net, LobbySession.NetRef) && mark.Build == s_levelIdentityGeneration &&
                        mark.Token == s_levelIdentityToken && ReferenceEquals(IdToMob.GetValueOrDefault(mark.Id), mark.Owner))
                        Metrics.Death.Observe(Stopwatch.GetElapsedTime(mark.Tick, now).TotalMilliseconds);
                    Release(mark, null, false);
                }
            }

            internal static void Sweep(long now)
            {
                if (Active.Count == 0) return;
                lock (Sync)
                {
                    foreach (var mark in Active.Values)
                    {
                        try
                        {
                            if (mark.Forgotten || !Current(mark))
                                Release(mark, Metrics.Cut, !BirthIsDead(mark.Id));
                            else if (now == 0) continue;
                            else if (Stopwatch.GetElapsedTime(mark.Since, now).TotalMilliseconds >= GuestStrikes.TimeoutMs(mark.Net))
                                Release(mark, Metrics.Timeout, true);
                            else Pin(mark);
                        }
                        catch (Exception) { Release(mark, Metrics.Cut, false); }
                    }
                }
            }

            private static readonly Func<AttackData, int>? Inflicted = typeof(AttackData)
                .GetProperty("inflictedDmg")?.GetMethod?.CreateDelegate<Func<AttackData, int>>();

            // Install on the guest game thread, outside any network lock. A missing hook disables
            // prediction. Never register native hooks from a type initializer or a pre-JIT worker.
            // The switch decides about the marks alone. A controlled enemy needs the first three hooks without them too.
            internal static void Install()
            {
                if (attempted || !s_hooksInstalled) return;
                attempted = true;
                try
                {
                    Attach(nameof(Hook_Mob.contactAttack), (Hook_Mob.hook_contactAttack)Contact);
                    Attach(nameof(Hook_Mob.onTouch), (Hook_Mob.hook_onTouch)Touch);
                    Attach(nameof(Hook_Hero.canBeHitBy), (Hook_Hero.hook_canBeHitBy)CanHit);
                    Attach(nameof(Hook_Hero.onDamage), (Hook_Hero.hook_onDamage)Damage);
                    Attach(nameof(Hook_Mob.destroy), (Hook_Mob.hook_destroy)Destroy);
                    Attach(nameof(Hook_Level.onDispose), (Hook_Level.hook_onDispose)Dispose);
                    Attach(nameof(Hook_Boot.update), (Hook_Boot.hook_update)BootUpdate);
                    ready = Inflicted != null;
                }
                catch (Exception) { Detach(); }
            }

            // Match both accessors without changing GameProxy pins. Restore the single
            // Hero.canBeHitBy handler expected by OptHostTargets when leaving guest play.
            private static readonly List<(System.Reflection.EventInfo Event, Delegate Handler)> Hooks = new(7);

            private static void Attach(string name, Delegate handler)
            {
                var route = handler.GetType().DeclaringType!.GetEvent(name)!;
                Hooks.Add((route, handler));
                route.AddEventHandler(null, handler);
            }

            private static void Detach()
            {
                ready = false;
                for (int i = Hooks.Count - 1; i >= 0; i--)
                {
                    var (route, handler) = Hooks[i];
                    try { route.RemoveEventHandler(null, handler); Hooks.RemoveAt(i); }
                    catch (Exception) { /* Do not duplicate a handler after uncertain removal. */ }
                }
            }

            private static bool Local(Entity target) =>
                target != null && SameActor(target, ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance);

            // No mark, and no stun or freeze of the guest that waits for its answer.
            private static bool Idle => Active.Count == 0 && !GuestStrikes.AnyHold;
            private static bool Harmless(Mob mob) => Blocks(mob) || GuestStrikes.Controls(mob);

            private static void Contact(Hook_Mob.orig_contactAttack orig, Mob mob, Entity target)
            {
                if (Idle || !Local(target) || !Harmless(mob)) orig(mob, target);
            }

            private static void Touch(Hook_Mob.orig_onTouch orig, Mob mob, Entity target)
            {
                if (Idle || !Local(target) || !Harmless(mob)) orig(mob, target);
            }

            // Derived onTouch implementations can attack after the base method returns.
            // shouldMissEarly checks the exact source before the hero loses any life. An arrow in the air
            // still hits, as it does offline when its archer has just been frozen.
            private static bool CanHit(Hook_Hero.orig_canBeHitBy orig, Hero hero, Entity source) =>
                !(!Idle && source is Mob mob && Local(hero) && (Blocks(mob) || !GuestStrikes.InFlight && GuestStrikes.Controls(mob))) &&
                !(AttackPresentation.Silent != null && source is Mob silent && Local(hero) && !GuestStrikes.InFlight && AttackPresentation.IsSilent(silent)) &&
                orig(hero, source);

            private static void Damage(Hook_Hero.orig_onDamage orig, Hero hero, AttackData attack)
            {
                try
                {
                    if (Active.Count != 0 && attack?.source is Mob mob && Local(hero) && Blocks(mob) &&
                        Inflicted?.Invoke(attack) is int amount && amount > 0) Metrics.Damage.Add(amount);
                }
                catch (Exception) { /* A retired damage source cannot veto the native callback. */ }
                orig(hero, attack);
            }

            private static void Destroy(Hook_Mob.orig_destroy orig, Mob mob)
            {
                if (Active.Count != 0)
                    lock (Sync)
                    {
                        var mark = Find(mob);
                        // Transfer and tombstones can drop the pointer index before this
                        // hook sees another wrapper. Only destruction needs this fallback.
                        if (mark == null && TryReadNativeIdentity(mob, out var ptr, out var uid))
                            foreach (var other in Active.Values)
                                if (other.Uid == uid && TryReadNativeIdentity(other.Owner, out var p, out var u) && p == ptr && u == uid)
                                {
                                    mark = other;
                                    break;
                                }
                        if (mark != null) Release(mark, Metrics.Cut, false);
                    }
                orig(mob);
            }

            private static void Dispose(Hook_Level.orig_onDispose orig, Level level)
            {
                if (Active.Count != 0)
                    lock (Sync)
                        foreach (var mark in Active.Values)
                        {
                            try
                            {
                                var map = mark.Owner._level;
                                if (ReferenceEquals(map, level) || map != null && map.HashlinkPointer != IntPtr.Zero &&
                                    map.HashlinkPointer == level.HashlinkPointer) Release(mark, Metrics.Cut, true);
                            }
                            catch (Exception) { Release(mark, Metrics.Cut, false); }
                        }
                orig(level);
            }

            // The guest drain can stop completely during a disconnect or a world cut.
            private static void BootUpdate(Hook_Boot.orig_update orig, Boot boot, double dt)
            {
                // Nobody answers any more, so the marks show the host's last HP.
                if (!IsClient(LobbySession.NetRef)) GuestStrikes.Cut();
                if (Active.Count != 0) Sweep(0); // cuts only, let this frame's MOBDIE drain first
                if (!IsClient(LobbySession.NetRef))
                {
                    // The link can die after the sweep above. Once the hooks are gone
                    // nothing visits a mark or a strike, so none may outlive them.
                    GuestStrikes.Cut();
                    lock (Sync)
                        foreach (var mark in Active.Values) Release(mark, Metrics.Cut, !BirthIsDead(mark.Id));
                    Detach();
                    attempted = Hooks.Count != 0;
                }
                orig(boot, dt);
                if (!Idle) SweepClientStrikes(Stopwatch.GetTimestamp());
            }
        }

        private static void MarkSuppressedClientMobDie(Mob? mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientPendingSuppressedMobDies.Add(mob);
            }
        }


        private static int GetClientAuthoritativeLifeFallback(Mob? mob, int fallbackLife)
        {
            var recovered = System.Math.Max(1, fallbackLife);
            if (mob == null)
                return recovered;

            lock (Sync)
            {
                if (clientMobTargets.TryGetValue(mob, out var target)) recovered = System.Math.Max(0, target.Life);
                else if (s_clientHitBeforeState.TryGetValue(mob, out var life)) recovered = life;
            }

            return recovered;
        }

        private static void TryRecoverSuppressedClientMobDie(Mob? mob, int fallbackLife)
        {
            if (mob == null)
                return;

            bool hadSuppressedDie;
            lock (Sync)
            {
                hadSuppressedDie = clientPendingSuppressedMobDies.Remove(mob);
                if (SwitchTable.KillPending.Enabled && KillPending.Hold(mob)) return;
            }

            if (!hadSuppressedDie)
                return;

            try
            {
                if (!mob.destroyed && mob.life <= 0)
                    mob.life = DisplayedClientLife(mob, fallbackLife);
            }
            catch
            {
            }

            // Restore the older native handoff after a locally suppressed lethal callback. The
            // regular client authority update will relock the replica when no native attack/phase
            // callback remains active.
            TryUnlockClientMobAiAuthority(mob);
        }

        private static void MarkSuppressedClientBossDie(Mob? mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientPendingSuppressedBossDies.Add(mob);
            }
        }

        private static void ClearSuppressedClientBossDie(Mob? mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientPendingSuppressedBossDies.Remove(mob);
            }
        }

        private static void TryRecoverSuppressedClientBossDie(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net))
            {
                ClearSuppressedClientBossDie(mob);
                return;
            }

            bool hadSuppressedDie;
            lock (Sync)
            {
                hadSuppressedDie = clientPendingSuppressedBossDies.Remove(mob);
            }

            if (!hadSuppressedDie)
                return;

            try
            {
                if (mob.life <= 0)
                    mob.life = GetClientAuthoritativeLifeFallback(mob, fallbackLife);
            }
            catch
            {
            }
        }

        internal static void RunWithAuthoritativeClientMobDie(Mob? mob, Action action)
        {
            if (action == null)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net) || mob == null || !IsSyncMob(mob))
            {
                action();
                return;
            }

            var previous = s_confirmedClientDeath;
            s_confirmedClientDeath = mob;
            authoritativeClientMobDieDepth++;
            try
            {
                action();
            }
            finally
            {
                s_confirmedClientDeath = previous;
                authoritativeClientMobDieDepth--;
            }
        }
    }
}
