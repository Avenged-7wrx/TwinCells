using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using TwinCells.Diagnostics;
using TwinCells.Platform;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using dc.pr;
using HaxeProxy.Runtime;
using Serilog;
using LevelMob = dc.level.Mob;
using Spawn = NetNode.MobSpawn;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // Both death helpers need private MS state. Keep nested declarations
        // after RegistryCore in compile order (OptClient pins the type lambda).
        private static class TombstoneSchedule
        {
            // The original record has no encounter flag. Keep the exception
            // with that exact record across resets and same-ID replacements.
            internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HostDeathTombstone, object> Bosses = new();
            internal static bool Encounter(Mob mob) => CombatRules.Encounter(mob);

            internal static bool Short(HostDeathTombstone t) =>
                SwitchTable.TombstoneDiet.Enabled && !t.RetainUntilTtl && !Bosses.TryGetValue(t, out _);
        }

        // The game thread owns the rented batch. Never take Sync on the reader
        // or move this work into NetNode.TryConsumePending (which holds _sync).
        internal static class DeathReceipts
        {
            private const int Capacity = 8192;
            private static readonly Dictionary<int, long> First = new(Capacity);
            private static readonly PerfCounters.Counter Quiesced = new("quiesced");
            private static readonly PerfCounters.Counter Skipped = new("skipped");
            private static readonly PerfCounters.Counter Overflow = new("overflow");
            private static readonly PerfCounters.Counter[] Buckets;

            static DeathReceipts()
            {
                var fields = new List<PerfCounters.Counter>();
                foreach (string kind in new[] { "live", "dead", "unknown" })
                    foreach (string age in new[] { "First", "Lt8", "8", "40", "120" })
                        fields.Add(new(kind + age));
                Buckets = fields.ToArray();
                fields.Add(Quiesced);
                fields.Add(Skipped);
                fields.Add(Overflow);
                PerfCounters.Register("MOB_DIE", fields.ToArray());
            }

            internal static void ResetLocked() => First.Clear();

            private static int Age(int id, long now)
            {
                if (!First.TryGetValue(id, out long first))
                {
                    if (First.Count >= Capacity)
                    {
                        Overflow.Add();
                        return -1;
                    }
                    First.Add(id, now);
                    return 0;
                }
                // Compare at nominal 60F/s. The level clock may pause or be
                // unavailable while quiesced. Never read a native actor then.
                double frames = (now - first) * MobPredictionClock.FtimeUnitsPerSecond / Stopwatch.Frequency;
                return frames < 8 ? 1 : frames < 40 ? 2 : frames < 120 ? 3 : 4;
            }

            internal static void FilterLocked(List<NetNode.MobDie> dies, long now, bool quiesced)
            {
                if (quiesced) Quiesced.Add(dies.Count);
                int kept = 0;
                for (int i = 0; i < dies.Count; i++)
                {
                    var die = dies[i];
                    int id = die.MobIndex;
                    if (die.UserId == 1 && id > 0 && IsPacketGenerationCurrentLocked(die.Generation))
                    {
                        int age = Age(id, now);
                        if (quiesced) continue;
                        bool bound = IdToMob.TryGetValue(id, out var mob) && mob != null &&
                            MobToId.TryGetValue(mob, out int owner) && owner == id;
                        bool completed = bound && NativeDeathCompleted(mob!);
                        // An intent alone doesn't prove death. In particular an
                        // unpublished ID must stay observable on later retries.
                        int kind = completed || s_clientMobLifecycle.IsDead(die.Generation, id) ? 1 : bound ? 0 : 2;
                        if (age >= 0) Buckets[kind * 5 + age].Add();
                        if (completed && s_acceptedDeaths.Contains(id) && die.StoryReward == '\0' &&
                            !TombstoneSchedule.Encounter(mob!))
                        {
                            Skipped.Add();
                            continue;
                        }
                    }
                    if (kept != i) dies[kept] = die;
                    kept++;
                }
                if (kept < dies.Count) dies.RemoveRange(kept, dies.Count - kept);
            }
        }

        internal interface IClientBirthHistory { void Adopt(Mob? native); }

        private sealed class ClientBirth
        {
            public int Id;
            public string Type = "";
            public Spawn Spawn;
            public Mob? Replica, BoundNative;
            public IClientBirthHistory? History;
            public IntPtr Source;
            public int SourceUid, Life = -1, MaxLife;
            public bool Ambiguous;
            public NetNode? OwnerWaitSession;
        }

        // Origins are captured only by registration or the real Level.attachMob callback.
        // Rebuild can occur after both callbacks. Preserve origins on the same native level.
        private readonly record struct Origin(Mob Mob, int Uid, Spawn Spawn, IntPtr Source, int SourceUid);
        private const int BirthCapacity = 8192;
        private static Level? s_originLevel;
        private static readonly Dictionary<IntPtr, Origin> s_origins = new(BirthCapacity);
        private static readonly Dictionary<Spawn, Mob?> s_nativeBySpawn = new(BirthCapacity);
        private static readonly Dictionary<IntPtr, (Mob Native, bool AwaitInit)> s_registeredNatives = new(BirthCapacity);
        private static readonly Stack<ClientBirth> s_freeBirths = new();
        private static readonly Dictionary<int, ClientBirth> s_birthById = new();
        private static readonly Dictionary<Spawn, ClientBirth> s_plannedBirths = new();
        private static readonly Dictionary<IntPtr, (int Uid, int Id)> s_pointerOwners = new(BirthCapacity);
        private static readonly HashSet<int> s_acceptedDeaths = new();
        private static readonly Dictionary<int, Mob?> s_registryOrphans = new();
        private static readonly HashSet<IntPtr> s_unreadablePlans = new();
        private static readonly HashSet<(IntPtr Room, IntPtr Mobs, int Count)> s_scannedRooms = new();
        private static readonly Dictionary<(IntPtr Mobs, Spawn Key), (IntPtr Pointer, int Uid)> s_planSources = new();
        private static readonly Dictionary<IntPtr, Mob> s_failedRetirements = new();
        private readonly record struct DormantRuntime(Mob Actor, Level Level, int Uid, int Life, bool Visible,
            bool OnScreen, bool OutOfGame, bool SpriteVisible, int Index);
        private static readonly Dictionary<IntPtr, DormantRuntime> s_dormantRuntime = new();
        [ThreadStatic] private static int s_constructingClientReplica;
        private static bool s_runtimeCandidates;
        private static readonly HashSet<ClientBirth> s_readyBirths = new(BirthCapacity);

        private static bool OriginLevelMatches(Level? level) => level != null &&
            (ReferenceEquals(s_originLevel, level) || (s_originLevel != null &&
             s_originLevel.HashlinkPointer == level.HashlinkPointer && s_originLevel.__uid == level.__uid));

        private static void SelectOriginLevel(Level level)
        {
            if (OriginLevelMatches(level)) return;
            ResetNativeOriginsLocked();
            s_originLevel = level;
        }

        private static void ResetNativeOriginsLocked()
        {
            s_originLevel = null;
            s_origins.Clear();
            s_nativeBySpawn.Clear();
            s_registeredNatives.Clear();
        }

        private static bool TryRune(dc.hl.types.ArrayObj? loots, out string? rune)
        {
            rune = null;
            if (loots == null) return true;
            if (loots.length < 0 || loots.length > 128) return false;
            for (int i = 0; i < loots.length; i++)
            {
                if (loots.getDyn(i) is not dc.LootType.InvItem item ||
                    item.Param0?.kind is not dc.tool.InventItemKind.Meta meta) continue;
                if (rune != null || string.IsNullOrEmpty(rune = meta.Param0?.ToString())) return false;
            }
            return true;
        }

        private static Spawn PlanIdentity(dc.level.Room room, LevelMob source)
        {
            var kind = source.kind?.ToString();
            if (string.IsNullOrEmpty(kind) || !TryRune(source.loots, out var rune)) return default;
            int flags = Spawn.Registered | Spawn.Planned;
            if (source.elite) flags |= Spawn.Elite;
            if (source.inShrine) flags |= Spawn.Shrine;
            if (source.disableEliteSkill) flags |= Spawn.NoEliteSkill;
            return new(room.id, source.cx, source.cy, flags, kind, rune);
        }

        private static Spawn RuntimeIdentity(Mob mob, Spawn location)
        {
            if (!TryRune(mob.loots, out var rune)) return default;
            return new(location.Room, location.X, location.Y, Spawn.Registered | (mob.elite ? Spawn.Elite : 0),
                mob.type?.ToString() ?? mob.GetType().Name, rune);
        }

        private static void ObserveMobRegistrationLocked(Level level, Mob mob)
        {
            try
            {
                SelectOriginLevel(level);
                var ptr = mob.HashlinkPointer;
                if (ptr == IntPtr.Zero || s_origins.TryGetValue(ptr, out var old) && old.Uid == mob.__uid) return;
                if (s_origins.Count >= BirthCapacity) return;
                int x = mob.cx, y = mob.cy;
                var room = level.map?.getRoomAt(x, y);
                if (room == null) return;
                // Flags and loot can be filled during init, after registerEntity returns.
                s_origins[ptr] = new(mob, mob.__uid, new(room.id, x, y, 0, "", null), IntPtr.Zero, 0);
                s_registeredNatives[ptr] = (mob, mob._level == null);
                ObserveLoneBirthLocked(level, mob);
                if (s_plannedBirths.Count != 0) s_runtimeCandidates = true;
            }
            catch (Exception) { RecordBindFailure(-1, "birth-registration-unavailable"); }
        }

        private static void IndexNative(Spawn key, Mob native)
        {
            if (!key.Known) return;
            if (!s_nativeBySpawn.TryGetValue(key, out var prior) || prior != null &&
                (prior.HashlinkPointer == native.HashlinkPointer || prior.destroyed))
                s_nativeBySpawn[key] = native;
            else
            {
                s_nativeBySpawn[key] = null;
                if (s_plannedBirths.TryGetValue(key, out var birth)) RefuseBirthLocked(birth);
            }
        }

        private static void ForgetNativeBirthLocked(Mob native)
        {
            var ptr = native.HashlinkPointer;
            if (s_guestOnly.Count != 0) s_guestOnly.Remove((ptr, native.__uid));
            if (s_ownPlans.Count != 0) s_ownPlans.Remove((ptr, native.__uid));
            if (!s_origins.TryGetValue(ptr, out var origin) || origin.Uid != native.__uid) return;
            s_origins.Remove(ptr);
            s_registeredNatives.Remove(ptr);
            if (s_nativeBySpawn.TryGetValue(origin.Spawn, out var indexed) && indexed?.HashlinkPointer == ptr)
                s_nativeBySpawn.Remove(origin.Spawn);
        }

        private static void FinalizeRegistrationsLocked()
        {
            foreach (var pair in s_registeredNatives)
            {
                var (native, awaitInit) = pair.Value;
                try
                {
                    if (awaitInit && !native.destroyed && (native._level == null || !native.initDone)) continue;
                    s_registeredNatives.Remove(pair.Key);
                    if (native.destroyed || !s_origins.TryGetValue(pair.Key, out var origin) || origin.Source != IntPtr.Zero ||
                        origin.Uid != native.__uid || s_originLevel == null || !OnReplicaLevel(native, s_originLevel) || !IsSyncMob(native)) continue;
                    var key = RuntimeIdentity(native, origin.Spawn);
                    s_origins[pair.Key] = origin with { Spawn = key };
                    if (TakenByHostLocked(key, native)) continue;
                    IndexNative(key, native);
                    if (s_plannedBirths.TryGetValue(key, out var birth) && (birth.Replica != null || s_acceptedDeaths.Contains(birth.Id)))
                        s_readyBirths.Add(birth);
                }
                catch (Exception) { RecordBindFailure(-1, "unreadable-native-registration"); }
            }
        }

        internal static Spawn PublishedSpawn(Mob native)
        {
            lock (Sync)
            {
                if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
                if (s_origins.TryGetValue(native.HashlinkPointer, out var origin) && origin.Uid == native.__uid &&
                    s_nativeBySpawn.TryGetValue(origin.Spawn, out var unique))
                    // A shared cell is not an exact identity. Keep its room/cell/kind/rune
                    // for the join, but never advertise either occupant as the unique owner.
                    return unique?.HashlinkPointer == native.HashlinkPointer ? origin.Spawn : origin.Spawn with { Flags = 32 };
                return default;
            }
        }

        internal static bool IsPublishedShrine(NetNode.MobRegistryEntry entry) => entry.Spawn.Known &&
            s_birthById.TryGetValue(entry.NetId, out var birth) && !birth.Ambiguous && birth.Spawn == entry.Spawn &&
            (entry.Spawn.Flags & (Spawn.Planned | Spawn.Shrine | Spawn.Elite)) == (Spawn.Planned | Spawn.Shrine | Spawn.Elite) &&
            entry.Spawn.Rune == "LadderKey" && entry.Spawn.Kind == "Archer" &&
            entry.Spawn.X == (int)Math.Floor(entry.X / PixelsPerCase) &&
            entry.Spawn.Y == (int)Math.Ceiling(entry.Y / PixelsPerCase) - 1;

        private static void IndexRegistryPublicationsLocked(List<NetNode.MobRegistryEntry> entries)
        {
            BeginBirthBatchLocked();
            s_registryOrphans.Clear();
            if (!s_levelIdentityReady || s_levelIdentityToken <= 0) return;
            bool needRepair = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.Generation != s_levelIdentityToken || e.NetId <= 0) continue;
                IndexPublishedSpawnLocked(e.NetId, e.Type, e.Spawn);
                needRepair |= !IdToMob.ContainsKey(e.NetId);
            }
            if (!needRepair) return;
            // Keep the one-sided-map repair, but find missing forward entries once per batch.
            foreach (var pair in MobToId)
                if (!IdToMob.ContainsKey(pair.Value) && IsStateRebindCandidateLocked(pair.Key) &&
                    !s_registryOrphans.TryAdd(pair.Value, pair.Key)) s_registryOrphans[pair.Value] = null;
        }

        private static bool TryGetRegistryOwnerLocked(int id, out Mob? owner)
        {
            owner = null;
            if (!IdToMob.ContainsKey(id))
            {
                if (!s_registryOrphans.TryGetValue(id, out var recovered) || recovered == null) return false;
                IdToMob[id] = recovered;
                IndexClientOwner(recovered, id);
            }
            return TryGetTrackedMobBySyncIdLocked(id, out owner);
        }

        internal static void BeginBirthBatchLocked()
        {
            s_unreadablePlans.Clear();
            s_scannedRooms.Clear();
            s_planSources.Clear();
        }

        internal static void IndexPublishedSpawnLocked(int id, string type, Spawn key)
        {
            if (id <= 0 || string.IsNullOrEmpty(type)) return;
            NativeChildren.Published(id, type, key);
            if (!key.Known)
            {
                if (key.Flags == 32 && s_birthById.TryGetValue(id, out var conflict)) RefuseBirthLocked(conflict);
                return;
            }
            if (s_birthById.TryGetValue(id, out var birth))
            {
                if (birth.Type != type || birth.Spawn.Known && birth.Spawn != key) { RefuseBirthLocked(birth); return; }
                if (birth.Spawn.Known || birth.Ambiguous) return;
            }
            else
            {
                if (BirthIsDead(id) && IsUnshown(type, key)) return;
                birth = RentBirth(id, type);
                if (birth == null) return;
            }
            birth.Spawn = key;
            if (s_plannedBirths.TryGetValue(key, out var other))
            {
                // Only an ordered, completed runtime predecessor can give up its slot.
                // Two live rows or two authored plan entries are still ambiguous.
                if ((key.Flags & Spawn.Planned) == 0 && other.Id < id && BirthIsDead(other.Id))
                {
                    RefuseBirthLocked(other);
                    s_plannedBirths.Remove(key);
                }
                else
                {
                    birth.Ambiguous = true;
                    if (!(id < other.Id && BirthIsDead(id))) RefuseBirthLocked(other);
                    return;
                }
            }
            s_plannedBirths.Add(key, birth);
            if (birth.Replica != null) { s_readyBirths.Add(birth); s_runtimeCandidates = true; }
            if ((key.Flags & Spawn.Planned) == 0) return;
            try { IndexPlannedSourceLocked(birth, key); }
            catch (Exception) { birth.Ambiguous = true; RecordBindFailure(id, "unreadable-native-source", type); }
        }

        private static void IndexPlannedSourceLocked(ClientBirth birth, Spawn key)
        {
            var room = currentLevel?.map?.getRoomAt(key.X, key.Y);
            if (room == null || room.id != key.Room) { birth.Ambiguous = true; return; }
            var sources = room.mobs;
            if (sources == null) return;
            var array = sources.HashlinkPointer;
            if (s_unreadablePlans.Contains(array)) { birth.Ambiguous = true; return; }
            if (s_scannedRooms.Add((room.HashlinkPointer, array, sources.length)))
            {
                // An unreadable element could be a second match. Certify the table only
                // after the entire scan, including when a native accessor throws.
                s_unreadablePlans.Add(array);
                for (int i = 0; i < sources.length; i++)
                {
                    if (sources.getDyn(i) is not LevelMob plan) continue;
                    var signature = PlanIdentity(room, plan);
                    if (!signature.Known) continue;
                    var slot = (array, signature);
                    if (s_planSources.TryGetValue(slot, out var previous) && previous.Pointer != plan.HashlinkPointer)
                        s_planSources[slot] = default;
                    else s_planSources[slot] = (plan.HashlinkPointer, plan.__uid);
                }
                s_unreadablePlans.Remove(array);
            }
            if (s_planSources.TryGetValue((array, key), out var exact))
            {
                birth.Source = exact.Pointer;
                birth.SourceUid = exact.Uid;
                birth.Ambiguous = exact.Pointer == IntPtr.Zero;
            }
        }

        private static ClientBirth? RentBirth(int id, string type)
        {
            if (s_birthById.Count >= BirthCapacity) return null;
            var birth = s_freeBirths.Count == 0 ? new ClientBirth() : s_freeBirths.Pop();
            birth.Id = id;
            birth.Type = type;
            s_birthById.Add(id, birth);
            return birth;
        }

        private static void ClearPublishedBirthsLocked()
        {
            ResetServants();
            reportedPrepareFailures.Clear();
            DeathReceipts.ResetLocked();
            NativeChildren.Reset();
            foreach (var held in s_dormantRuntime.Values) RestoreDormantRuntime(held.Actor);
            foreach (var b in s_birthById.Values)
            {
                b.History = null;
                b.Replica = b.BoundNative = null;
                b.Type = "";
                b.Spawn = default;
                b.Source = IntPtr.Zero;
                b.SourceUid = b.MaxLife = 0;
                b.Life = -1;
                b.Ambiguous = false;
                b.OwnerWaitSession = null;
                s_freeBirths.Push(b);
            }
            s_birthById.Clear();
        }

        private static void RefuseBirthLocked(ClientBirth birth)
        {
            birth.Ambiguous = true;
            if (birth.BoundNative is not { } native || !OwnsPublishedBirth(birth.Id, native)) return;
            // Another indistinguishable publication or registration invalidates this binding.
            // The next host registry or manifest supplies the puppet, and then this actor goes.
            ObserveLostBindingLocked(native);
            MobToId.Remove(native);
            IdToMob.Remove(birth.Id);
            s_pointerOwners.Remove(native.HashlinkPointer);
            s_mobSyncAliases.Remove(native);
            TrackedMobAliasCache.Forget(native);
            clientMobTargets.Remove(native);
            ForgetClientHitStateLocked(native);
            ClientMobDraw.Forget(native);
            birth.BoundNative = null;
            birth.History?.Adopt(null);
            DropHeldBirthHits(birth.Id, native);
        }

        internal static bool AmbiguousBirth(int id) => s_birthById.TryGetValue(id, out var b) && b.Ambiguous;

        internal static void RememberPublishedBirthLocked(Mob replica, NetNode.MobRegistryEntry entry)
        {
            IndexClientOwner(replica, entry.NetId);
            IndexPublishedSpawnLocked(entry.NetId, entry.Type, entry.Spawn);
            if (!s_birthById.ContainsKey(entry.NetId)) RentBirth(entry.NetId, entry.Type);
            RememberRecoveredBirthLocked(entry.NetId, replica);
        }

        private static void RememberRecoveredBirthLocked(int id, Mob replica)
        {
            if (s_birthById.TryGetValue(id, out var birth))
            {
                birth.Replica = replica;
                birth.OwnerWaitSession = null;
                birth.BoundNative = null;
                if (birth.Spawn.Known && (s_registeredNatives.Count != 0 || s_nativeBySpawn.ContainsKey(birth.Spawn)))
                { s_readyBirths.Add(birth); s_runtimeCandidates = true; }
                birth.History?.Adopt(replica);
                BindDecision(id, birth.Type, "await-native-attach");
            }
        }

        internal static void RememberBirthHistory(int id, IClientBirthHistory record)
        {
            if (!s_birthById.TryGetValue(id, out var birth)) return;
            birth.History = record;
            if (birth.Replica == null && IdToMob.TryGetValue(id, out var owner)) birth.BoundNative = owner;
        }

        internal static void RememberBirthHealth(int id, int life, int maxLife)
        {
            if (!s_birthById.TryGetValue(id, out var birth) || (birth.Replica == null && !BossPartRoster.HasPublication(id))) return;
            birth.Life = Math.Clamp(life, 0, Math.Max(1, maxLife));
            birth.MaxLife = Math.Max(1, maxLife);
        }

        private static bool TryReadNativeIdentity(Mob mob, out IntPtr pointer, out int uid)
        {
            pointer = IntPtr.Zero;
            uid = 0;
            try
            {
                pointer = mob.HashlinkPointer;
                if (pointer == IntPtr.Zero) return false;
                uid = mob.__uid;
                return true;
            }
            catch (Exception) { return false; } // A released proxy has no native identity to claim.
        }

        private static void IndexClientOwner(Mob mob, int id)
        {
            s_replicaFailures.Remove(id);
            NativeChildren.Bound(mob, id);
            ForgetClientHitStateLocked(mob);
            if (TryReadNativeIdentity(mob, out var pointer, out var uid))
                s_pointerOwners[pointer] = (uid, id);
            // Local skill waves have no host birth IDs. Hand this particular Beholder
            // back to its roster before the next simulation tick, even for an empty wave.
            if (mob is dc.en.mob.boss.Beholder body && MobSyncActive && LobbySession.NetRef?.LegacyMobRegistry != true)
                RetireClientBeholderTentacles(body._level, body, unpublishedOnly: true);
        }

        private static bool TryClientPointerOwner(Mob mob, out int id)
        {
            id = -1;
            if (s_pointerOwners.Count == 0) return false;
            if (!TryReadNativeIdentity(mob, out var ptr, out var uid) ||
                !s_pointerOwners.TryGetValue(ptr, out var indexed) || indexed.Uid != uid ||
                !IdToMob.TryGetValue(indexed.Id, out var owner) ||
                !TryReadNativeIdentity(owner, out var ownerPtr, out var ownerUid) || ownerPtr != ptr || ownerUid != uid ||
                !MobToId.TryGetValue(owner, out id) || id != indexed.Id) return false;
            return true;
        }

        private static bool ClientPointerOwnedByOther(Mob mob, int id) =>
            TryClientPointerOwner(mob, out var existing) && existing != id;

        internal static bool OwnsPublishedBirth(int id, Mob actor) => TryClientPointerOwner(actor, out int owner) && owner == id;

        private static bool IsBirthCandidate(ClientBirth birth, Mob native)
        {
            if (birth.Ambiguous || native.destroyed || native.HashlinkPointer == IntPtr.Zero ||
                !s_origins.TryGetValue(native.HashlinkPointer, out var origin) || origin.Uid != native.__uid ||
                origin.Spawn != birth.Spawn || (birth.Source != IntPtr.Zero &&
                (origin.Source != birth.Source || origin.SourceUid != birth.SourceUid)) ||
                !s_nativeBySpawn.TryGetValue(birth.Spawn, out var unique) || unique?.HashlinkPointer != native.HashlinkPointer ||
                native._level?.HashlinkPointer != currentLevel?.HashlinkPointer || ClientPointerOwnedByOther(native, birth.Id)) return false;
            var type = birth.Type.AsSpan();
            int sep = type.IndexOf('|');
            return sep > 0 && type[..sep].SequenceEqual(origin.Spawn.Kind) &&
                type[(sep+1)..].SequenceEqual(native.GetType().Name);
        }

        private static bool TryBindPublishedNativeLocked(int id, HashSet<Mob>? reserved, out Mob? native)
        {
            native = null;
            if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
            if (s_clientMobLifecycle.IsDead(s_levelIdentityToken, id) || !s_birthById.TryGetValue(id, out var birth) || birth.Replica != null ||
                !s_nativeBySpawn.TryGetValue(birth.Spawn, out var found) || found == null ||
                !IsBirthCandidate(birth, found) || reserved?.Contains(found) == true) return false;
            RestoreDormantRuntime(found);
            if (!trackedMobIndices.ContainsKey(found))
            {
                trackedMobIndices[found] = trackedMobs.Count;
                trackedMobs.Add(found);
            }
            TryRebindTrackedMobSyncIdLocked(found, id);
            if (!OwnsPublishedBirth(id, found)) return false;
            if (found is dc.en.mob.boss.Beholder or dc.en.mob.boss.Giant) BossPartRoster.OwnerChanged();
            birth.BoundNative = native = found;
            birth.OwnerWaitSession = null;
            birth.History?.Adopt(found);
            return true;
        }

        internal static void LogJoinOriginsLocked(int firstId, int known)
        {
            if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
            Log.Information("[MobSync] join start firstId={FirstId} known={Known} origins={Origins} nativeBySpawn={Indexed} originCurrent={Current}",
                firstId, known, s_origins.Count, s_nativeBySpawn.Count, OriginLevelMatches(currentLevel));
        }

        // Keep this shared scan after RegistryCore so the OptClient closure ordinal stays pinned.
        private static bool BindNearestUnboundLocked(int netId, string type, double x, double y,
            HashSet<Mob>? reservedMobs, bool skipClaimed, out Mob? bound, out bool duplicateTwin)
        {
            bound = null;
            duplicateTwin = false;
            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            QuantizeWorldPositionToCells(x, y, out var entryCx, out var entryCy);
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            Mob? best = null;
            var bestCellExact = false;
            var secondBestCellExact = false;
            var candidateCount = 0;
            var twinCount = 0;

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || (reservedMobs != null && reservedMobs.Contains(mob)))
                    continue;
                if (!IsStateRebindCandidateLocked(mob))
                    continue;
                if (skipClaimed && NativeClaimedByOtherBirthLocked(mob, netId))
                    continue;
                if (!DoesMobMatchStateType(mob, type))
                    continue;

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - x;
                    dy = GetWorldY(mob) - y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq > maxDistanceSq)
                    continue;

                GetMobWorldCells(mob, out var mobCx, out var mobCy);
                var cellExact = mobCx == entryCx && mobCy == entryCy;

                var isBound = MobToId.TryGetValue(mob, out _);
                if (isBound)
                {
                    // Already owned by another NetId. A same-cell same-type "twin" means the host
                    // gave one native enemy two ids; the enemy is already present, so remember the
                    // twin for the caller instead of spawning a duplicate replica.
                    if (cellExact)
                        twinCount++;
                    continue;
                }

                candidateCount++;
                var prefer = best == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (best != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    best = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (best == null)
            {
                duplicateTwin = twinCount > 0;
                return false;
            }

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact)
            {
                var gap = Math.Sqrt(secondBestDistanceSq) - Math.Sqrt(bestDistanceSq);
                if (!IsBossRelatedEntity(type) && gap < ClientStateRebindMinimumGapPx)
                    return false;
            }

            TryRebindTrackedMobSyncIdLocked(best, netId);
            bound = best;
            return true;
        }

        private static bool NativeClaimedByOtherBirthLocked(Mob mob, int id) =>
            s_origins.TryGetValue(mob.HashlinkPointer, out var origin) && origin.Uid == mob.__uid &&
            origin.Spawn.Known && s_plannedBirths.TryGetValue(origin.Spawn, out var other) && other.Id != id;

        // Only a full join can break a near tie. Keep the wide scan's ambiguity
        // refusal outside this radius, even if the candidates share a cell.
        private static Mob? FindJoinTwinLocked(int id, string type, Spawn spawn, double x, double y,
            HashSet<Mob> reserved, bool sharedSpawn)
        {
            Mob? best = null;
            double limit = ClientStateRebindMinimumGapPx * ClientStateRebindMinimumGapPx;
            foreach (var mob in trackedMobs)
            {
                if (mob == null || reserved.Contains(mob) || MobToId.ContainsKey(mob) ||
                    !IsStateRebindCandidateLocked(mob) || ClientPointerOwnedByOther(mob, id) ||
                    NativeClaimedByOtherBirthLocked(mob, id) || !DoesMobMatchStateType(mob, type)) continue;
                double dx, dy;
                try { dx = GetWorldX(mob) - x; dy = GetWorldY(mob) - y; }
                catch { continue; }
                // Strict comparison keeps tracked order for identical positions.
                // Each successful row reserves its native before the next row.
                double distance = dx * dx + dy * dy;
                if (!double.IsFinite(distance) || distance >= limit || BossSyncHelpers.IsBossMob(mob)) continue;
                // A lone conflict needs a matching collision in the guest index.
                // Repeated rows also work when a sub-level erased that index.
                if (spawn.Flags == 32 && !sharedSpawn &&
                    (!s_origins.TryGetValue(mob.HashlinkPointer, out var origin) || origin.Uid != mob.__uid ||
                     !origin.Spawn.Known || (origin.Spawn with { Flags = 32 }) != spawn ||
                     !s_nativeBySpawn.TryGetValue(origin.Spawn, out var unique) || unique != null)) continue;
                best = mob;
                limit = distance;
            }
            return best;
        }

        // Only the full join has indexed every publication and still has birth coordinates.
        // State and MOBREG carry live positions and must wait for an exact native attachment.
        internal static bool TryBindJoinNativeLocked(int id, string type, Spawn spawn, double x, double y,
            HashSet<Mob> reserved, bool sharedSpawn, out Mob? native)
        {
            native = null;
            var net = LobbySession.NetRef;
            if (id <= 0 || string.IsNullOrWhiteSpace(type) || !double.IsFinite(x) || !double.IsFinite(y) ||
                !IsClient(net) || net!.LegacyMobRegistry || IsEncounterPart(type) ||
                s_clientMobLifecycle.IsDead(s_levelIdentityToken, id)) return false;
            if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
            // ContainsKey includes the deliberately null, non-unique entry.
            if (s_birthById.TryGetValue(id, out var birth))
            {
                if (birth.Ambiguous || birth.Replica != null ||
                    birth.Spawn.Known && s_nativeBySpawn.ContainsKey(birth.Spawn)) return false;
            }
            else if (spawn.Known) return false; // no room to index the publication
            if (spawn.Flags == 32 || !BindNearestUnboundLocked(id, type, x, y, reserved, true, out var found, out _))
            {
                found = FindJoinTwinLocked(id, type, spawn, x, y, reserved, sharedSpawn);
                if (found == null) return false;
                TryRebindTrackedMobSyncIdLocked(found, id);
            }
            if (found == null || !OwnsPublishedBirth(id, found)) return false;
            if (found is Beholder or Giant) BossPartRoster.OwnerChanged();
            if (birth != null)
            {
                birth.BoundNative = found;
                birth.OwnerWaitSession = null;
                birth.History?.Adopt(found);
            }
            native = found;
            return true;
        }

        internal static void AttachPublishedNative(Level level, LevelMob source, Mob native)
        {
            if (LobbySession.NetRef == null || s_constructingClientReplica != 0) return;
            lock (Sync)
            {
                SelectOriginLevel(level);
                var ptr = native.HashlinkPointer;
                if (ptr == IntPtr.Zero) return;
                bool known = s_origins.TryGetValue(ptr, out var old);
                if (known && old.Uid == native.__uid && old.Source == source.HashlinkPointer && old.SourceUid == source.__uid) return;
                var room = level.map?.getRoomAt(source.cx, source.cy);
                if (room == null || !known && s_origins.Count >= BirthCapacity) return;
                var key = PlanIdentity(room, source);
                if (!key.Known) return;
                if (known && s_nativeBySpawn.TryGetValue(old.Spawn, out var previous) && previous?.HashlinkPointer == ptr)
                    s_nativeBySpawn.Remove(old.Spawn);
                s_registeredNatives.Remove(ptr);
                s_origins[ptr] = new(native, native.__uid, key, source.HashlinkPointer, source.__uid);
                RememberOwnPlanLocked(level, source, native);
                IndexNative(key, native);
                if (level.HashlinkPointer == currentLevel?.HashlinkPointer && IsClient(LobbySession.NetRef) &&
                    s_plannedBirths.TryGetValue(key, out var birth) && IsBirthCandidate(birth, native))
                {
                    if (birth.Replica != null) TransferPublishedOwnerLocked(birth, native);
                    else CompleteUnattachedDeathLocked(birth, native);
                }
            }
        }

        private static void TransferPublishedOwnerLocked(ClientBirth birth, Mob native)
        {
            var old = birth.Replica!;
            int id = birth.Id;
            if (old.HashlinkPointer == native.HashlinkPointer ||
                !IdToMob.TryGetValue(id, out var owner) || !ReferenceEquals(owner, old) ||
                !MobToId.TryGetValue(old, out int back) || back != id ||
                !trackedMobIndices.TryGetValue(old, out int slot) || (uint)slot >= (uint)trackedMobs.Count ||
                !ReferenceEquals(trackedMobs[slot], old)) return;

            if (trackedMobIndices.TryGetValue(native, out int nativeSlot))
            {
                int last = trackedMobs.Count - 1;
                var moved = trackedMobs[last];
                trackedMobs[nativeSlot] = moved;
                trackedMobIndices[moved] = nativeSlot;
                trackedMobs.RemoveAt(last);
                if (slot == last) slot = nativeSlot;
            }
            trackedMobs[slot] = native;
            trackedMobIndices.Remove(old);
            trackedMobIndices[native] = slot;
            MobToId.Remove(old);
            MobToId[native] = id;
            IdToMob[id] = native;
            s_pointerOwners.Remove(old.HashlinkPointer);
            NativeChildren.Replaced(old, native);
            IndexClientOwner(native, id);
            s_mobSyncAliases.Remove(old);
            TrackedMobAliasCache.Forget(old);
            TrackedMobAliasCache.Forget(native);
            birth.Replica = null;
            birth.BoundNative = native;
            birth.History?.Adopt(native);
            if (native is dc.en.mob.boss.Beholder or dc.en.mob.boss.Giant)
            {
                BossPartRoster.RetireOwner(old);
                BossPartRoster.OwnerBindingsReady();
            }
            MoveHeldBirthHits(old, native, id);
            bool dead = s_acceptedDeaths.Contains(id);
            if (birth.Life >= 0)
            {
                native.maxLife = birth.MaxLife;
                native.life = dead ? 0 : birth.Life;
            }
            if (clientMobTargets.TryGetValue(old, out var target))
                clientMobTargets[native] = new(target.X, target.Y, target.Dir, dead ? 0 : native.life, native.maxLife,
                    target.AnimPayload, target.StatePayload, target.Time, target.Dx, target.Dy, target.ReceivedFrame,
                    target.ForcePositionSnap, target.ForceVerticalPositionSnap);
            if (clientLastReportedMobLife.TryGetValue(old, out var reported)) clientLastReportedMobLife[native] = reported;
            ClearPendingClientAuthoritativeDeath(old);
            CleanupTrackedMobCachesLocked(old);
            try { if (!old.destroyed) old.destroy(); }
            catch (Exception)
            {
                s_failedRetirements[old.HashlinkPointer] = old;
                RecordBindFailure(id, "retire-replica-failed", birth.Type);
            }
            if (dead && !TryDeferCulledClientMobDeath(native)) RunAuthoritativeClientDeathNow(native);
            s_retryClientHits = s_heldClientHitCount != 0;
        }

        internal static bool AwaitPublishedDeathLocked(int id)
        {
            if (ForgetUnshownDeathLocked(id) || !s_birthById.TryGetValue(id, out var birth) || !birth.Spawn.Known || birth.Ambiguous) return false;
            AcceptClientDeathLocked(id);
            if (birth.Replica is { } replica)
            {
                NativeChildren.Leaving(replica);
                replica.life = 0;
            }
            return true;
        }

        private static bool RetiredClientTarget(Mob mob) => s_failedRetirements.Count != 0 &&
            s_failedRetirements.TryGetValue(mob.HashlinkPointer, out var retired) && retired.__uid == mob.__uid;

        private static void CompleteUnattachedDeathLocked(ClientBirth birth, Mob native)
        {
            if (birth.Replica != null || birth.BoundNative != null || !s_acceptedDeaths.Contains(birth.Id)) return;
            if (s_clientMobLifecycle.IsDead(s_levelIdentityToken, birth.Id))
            {
                RetireCompletedNative(birth.Id, native);
                return;
            }
            TryRebindTrackedMobSyncIdLocked(native, birth.Id);
            if (!OwnsPublishedBirth(birth.Id, native)) return;
            birth.BoundNative = native;
            DropHeldBirthHits(birth.Id, native);
            if (!TryDeferCulledClientMobDeath(native)) RunAuthoritativeClientDeathNow(native);
        }

        internal static void ReconcileCompletedBirthLocked(int id)
        {
            if (!s_birthById.TryGetValue(id, out var birth) || !birth.Spawn.Known || birth.Ambiguous) return;
            AcceptClientDeathLocked(id);
            if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
            if (s_nativeBySpawn.TryGetValue(birth.Spawn, out var native) && native != null && IsBirthCandidate(birth, native))
                RetireCompletedNative(id, native);
        }

        private static (IntPtr Level, IntPtr Boss, int Uid, bool OpenSeal) s_completedDoorBoss;
        private static bool s_reconcileCompletedDoors;

        private static void ResetCompletedBossRoom()
        {
            s_completedDoorBoss = default;
            s_reconcileCompletedDoors = false;
        }

        private static void RememberCompletedBossRoom(Mob native)
        {
            if (native is not dc.en.mob.Boss boss || boss is Dooku) return;
            if (native._level is { } level && SameActor(boss, level.boss))
                s_completedDoorBoss = (level.HashlinkPointer, boss.HashlinkPointer, boss.__uid, boss is TimeKeeper);
            s_livingTrackedBossCacheTickMs = 0;
            ReconcileCompletedBossDoors();
        }

        private static bool IsCompletedDoorRoom(Level? level)
        {
            if (s_completedDoorBoss.Level == IntPtr.Zero || level == null) return false;
            var boss = level.boss;
            if (level.HashlinkPointer != s_completedDoorBoss.Level || boss != null &&
                (boss.HashlinkPointer != s_completedDoorBoss.Boss || boss.__uid != s_completedDoorBoss.Uid))
            {
                ResetCompletedBossRoom();
                return false;
            }
            return true;
        }

        private static bool HasPublishedLivingConcierge()
        {
            foreach (var birth in s_birthById.Values)
                if (!birth.Ambiguous && birth.Type.EndsWith("|Behemoth", StringComparison.Ordinal) &&
                    !BirthIsDead(birth.Id)) return true;
            return false;
        }

        private static bool CanUnlockCompletedBossDoors(Level level)
        {
            if (HasLivingTrackedBoss()) return false;
            // #11625 only sees locally registered actors. The host roster also
            // covers a Boss Rush clone whose constructor has yet to register it.
            if (level.boss is Behemoth && HasPublishedLivingConcierge()) return false;
            if (level.entitiesByClass?.get(13045) is dc.hl.types.ArrayObj concierges)
                for (int i = 0; i < concierges.length; i++)
                    if (concierges.getDyn(i) is Behemoth { destroyed: false, life: > 0 }) return false;
            return true;
        }

        private static void ReconcileCompletedBossDoors()
        {
            s_reconcileCompletedDoors = false;
            var level = currentLevel;
            if (!IsCompletedDoorRoom(level)) return;
            // BossDoor is class 30847 in the pinned Time Keeper onDie (#7466).
            if (level.entitiesByClass?.get(30847) is not dc.hl.types.ArrayObj doors) return;
            for (int i = 0; i < doors.length; i++)
                if (doors.getDyn(i) is BossDoor door && (door.locked || (s_completedDoorBoss.OpenSeal && door._closed)))
                {
                    if (!CanUnlockCompletedBossDoors(level)) return;
                    UnlockCompletedDoor(door);
                }
        }

        private static void UnlockCompletedDoor(BossDoor door)
        {
            if (s_completedDoorBoss.OpenSeal) door.openAndUnlock(Ref<int>.Null);
            else door.locked = false;
        }

        private static void Hook_BossDoor_closeAndLock(Hook_BossDoor.orig_closeAndLock orig, BossDoor door, HlAction onComplete)
        {
            orig(door, onComplete);
            ScheduleCompletedDoorReconciliation(door);
        }

        private static void Hook_Door_unserialize(Hook_Door.orig_unserialize orig, Door door, dc.hxbit.Serializer serializer)
        {
            orig(door, serializer);
            // #6951 restores locked and _closed directly, bypassing closeAndLock.
            if (door is BossDoor bossDoor) ScheduleCompletedDoorReconciliation(bossDoor);
        }

        private static void ScheduleCompletedDoorReconciliation(BossDoor door)
        {
            if (s_completedDoorBoss.Level != IntPtr.Zero && MobSyncActive && IsClient(LobbySession.NetRef) &&
                currentLevel is { } level && OnReplicaLevel(door, level)) s_reconcileCompletedDoors = true;
        }

        private static void Hook_BossDoor_openAndUnlock(Hook_BossDoor.orig_openAndUnlock orig, BossDoor door, Ref<int> duration)
        {
            if (ProtectServantDoor(door)) return;
            if (s_confirmedClientDeath is Behemoth && currentLevel is { } level && OnReplicaLevel(door, level) &&
                HasPublishedLivingConcierge()) return;
            orig(door, duration);
        }

        private static void RetireCompletedNative(int id, Mob native)
        {
            if (NativeDeathCompleted(native)) return;
            if (native is not dc.en.mob.Boss && !BossPartRoster.IsPart(native) &&
                s_birthById.TryGetValue(id, out var birth) && (birth.Spawn.Flags & Spawn.Planned) == 0)
            {
                HoldCompletedRuntime(native);
                return;
            }
            NativeChildren.Leaving(native);
            native.life = 0;
            RememberCompletedBossRoom(native);
            try { native.destroy(); }
            catch (Exception)
            {
                s_failedRetirements[native.HashlinkPointer] = native;
                RecordBindFailure(id, "retire-completed-native-failed");
            }
            if (OwnsPublishedBirth(id, native)) RemoveTrackedMobLocked(native, "completed_manifest_birth");
        }

        private static void HoldCompletedRuntime(Mob native)
        {
            var ptr = native.HashlinkPointer;
            if (s_dormantRuntime.TryGetValue(ptr, out var held) && held.Uid == native.__uid) return;
            // A runtime cell has no factory-turn identity. Keep its original available
            // for a later live row. Never enqueue it in Level.entitiesGC or run onDie.
            NativeChildren.Leaving(native, hold: true);
            int index = DetachDormantRuntime(native, native._level);
            s_dormantRuntime[ptr] = new(native, native._level, native.__uid, native.life, native.visible, native.isOnScreen,
                native.isOutOfGame, native.spr?.visible == true, index);
            native.life = 0;
            native.onDieDone = true;
            native.visible = native.isOnScreen = false;
            native.isOutOfGame = true;
            native.spr?.set_visible(false);
        }

        private static int DetachDormantRuntime(Mob native, Level level)
        {
            var entities = level.entities;
            for (int i = 0; entities != null && i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Mob entry || !SameActor(entry, native)) continue;
                int last = entities.length - 1;
                for (int j = i; j < last; j++) entities.setDyn(j, (object)entities.getDyn(j + 1));
                entities.setDyn(last, null);
                entities.length = last;
                return i;
            }
            return -1;
        }

        private static void RestoreDormantRuntime(Mob native)
        {
            if (s_dormantRuntime.Count == 0 || !s_dormantRuntime.Remove(native.HashlinkPointer, out var held) ||
                held.Uid != native.__uid || native.destroyed || !OnReplicaLevel(native, held.Level)) return;
            native.life = held.Life;
            native.onDieDone = false;
            NativeChildren.Resume(native);
            native.visible = held.Visible;
            native.isOnScreen = held.OnScreen;
            native.isOutOfGame = held.OutOfGame;
            native.spr?.set_visible(held.SpriteVisible);
            if (held.Index >= 0 && held.Level.entities is { } entities)
            {
                int last = entities.length;
                int index = Math.Min(held.Index, last);
                entities.push(native);
                for (int j = last; j > index; j--) entities.setDyn(j, (object)entities.getDyn(j - 1));
                if (index != last) entities.setDyn(index, native);
            }
        }

        internal static void ApplyBoundMobDeath(Mob mob, bool wakeForReplay = true)
        {
            // A previous boss callback can also kill its hands, eye or tentacles.
            if (mob == null) return;
            lock (Sync) ForgetClientHitStateLocked(mob);
            if (NativeDeathCompleted(mob)) return;
            if (!IsHost(LobbySession.NetRef) && !BossSyncHelpers.IsBossMob(mob) && TryDeferCulledClientMobDeath(mob))
                return;
            var runtimeBirth = RuntimeDeathOwner(mob);
            if (wakeForReplay) TryWakeMobForForcedSimulation(mob);
            try
            {
                RunWithAuthoritativeClientMobDie(mob, () =>
                {
                    RunWithSuppressedMobDieSend(() =>
                    {
                        mob.life = 0;
                        mob.onDie();
                    });
                });
                CompleteRuntimeDeath(runtimeBirth, mob);
                if (BossSyncHelpers.IsBossMob(mob) && NativeDeathCompleted(mob))
                {
                    lock (Sync)
                    {
                        clientCompletedAuthoritativeBossDeaths.Add(mob);
                        s_clientBossAuthoritativeZeroLifeFrame.Remove(mob);
                        RememberCompletedBossRoom(mob);
                    }
                }
            }
            catch
            {
            }
        }

        private static bool DeferProvisionalDeathLocked(int id)
        {
            if (!s_birthById.TryGetValue(id, out var birth) || !birth.Spawn.Known || birth.Ambiguous || birth.Replica is not { } old) return false;
            NativeChildren.Leaving(old);
            old.life = 0;
            return true;
        }

        internal static void RetirePublishedReplicasLocked()
        {
            if (s_failedRetirements.Count != 0)
                foreach (var pair in s_failedRetirements)
                {
                    try { if (!pair.Value.destroyed) pair.Value.destroy(); s_failedRetirements.Remove(pair.Key); }
                    catch (Exception) { RecordBindFailure(-1, "retire-replica-failed"); }
                }
            if (!s_runtimeCandidates) return;
            s_runtimeCandidates = false;
            // Finish every registration in the batch before deciding uniqueness.
            FinalizeRegistrationsLocked();
            foreach (var birth in s_readyBirths)
                if (s_nativeBySpawn.TryGetValue(birth.Spawn, out var native) && native != null && IsBirthCandidate(birth, native))
                {
                    if (birth.Replica != null) TransferPublishedOwnerLocked(birth, native);
                    else CompleteUnattachedDeathLocked(birth, native);
                }
            s_readyBirths.Clear();
        }

        private static long s_nextBindDiagnostic;
        internal static void BindDecision(int id, string type, string decision)
        {
            long now = Environment.TickCount64;
            if (now < s_nextBindDiagnostic) return;
            s_nextBindDiagnostic = now + 1000;
            Log.Information("[MobSync] client bind generation={Generation} id={Id} type={Type} decision={Decision}",
                s_levelIdentityToken, id, type, decision);
        }
    }
}
