using System;
using System.Collections.Generic;
using dc;
using dc.en;
using dc.pr;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
{
        // All ingress paths share the failure count for this host ID. Only failed
        // factories occupy space. Neither a resend nor a fresh snapshot buys a retry.
        private static readonly Dictionary<int, (int Failures, long After)> s_replicaFailures = new();

        private static bool CanBuildReplica(int id) =>
            s_replicaFailures.TryGetValue(id, out var failure)
                ? failure.Failures < ClientMobTombstoneMaxRecreateFails && Environment.TickCount64 >= failure.After
                : s_replicaFailures.Count < BirthCapacity;

        private static void ReplicaFailed(int id)
        {
            int failures = s_replicaFailures.GetValueOrDefault(id).Failures + 1;
            s_replicaFailures[id] = (failures, Environment.TickCount64 + (200L << (failures - 1)));
            if (failures < ClientMobTombstoneMaxRecreateFails) return;
            s_deferredOwnedReplicas.Remove(id);
            if (s_birthById.TryGetValue(id, out var birth)) birth.OwnerWaitSession = null;
        }

        // Entity.new registers before the outer constructor can return a reference.
        // Keep that reference through init, including when a native call throws.
        [ThreadStatic] private static Mob? s_registeredReplica;

        private readonly struct ReplicaBuild : IDisposable
        {
            private readonly Mob? previous;
            public ReplicaBuild()
            {
                previous = s_registeredReplica;
                s_registeredReplica = null;
                s_constructingClientReplica++;
            }
            public void Dispose()
            {
                s_constructingClientReplica--;
                s_registeredReplica = previous;
            }
        }

        private static Mob? CreateClientMobReplica(string? typeSignature, double x, double y, out bool waitingForOwner)
        {
            waitingForOwner = false;
            System.Threading.Interlocked.Increment(ref s_clientSpawnAttempts);

            var runtimeClass = ExtractRuntimeClassKey(typeSignature);
            if (string.IsNullOrWhiteSpace(runtimeClass) || IsEncounterPart(runtimeClass))
                return null;

            var mobType = ResolveMobRuntimeType(runtimeClass);
            if (mobType == null)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "type_not_found");
                return null;
            }

            Level? level = null;
            try
            {
                level = ModCore.Modules.Game.Instance?.HeroInstance?._level;
            }
            catch
            {
                level = null;
            }

            if (level == null)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "no_level");
                return null;
            }

            using var build = new ReplicaBuild();
            Mob? created = null;
            try
            {
                var ctor = ResolveMobReplicaConstructor(mobType);
                if (ctor == null)
                {
                    MobSyncTrace.LogClientSpawn(runtimeClass, false, "no_ctor");
                    return null;
                }

                // Entity constructors take GRID CELL coordinates (see Entity.setPosCase versus
                // Entity.setPosPixel, and dc.level.Mob storing spawns as cx/cy), but MOBREG carries
                // world pixels. Feeding pixels straight in placed every replica 24x too far out,
                // usually outside the level entirely.
                y = FootY(y);
                var cx = (int)System.Math.Floor(x / PixelsPerCase);
                var cy = (int)System.Math.Floor(y / PixelsPerCase);

                created = ctor.Invoke(BuildMobReplicaConstructorArgs(ctor, level, cx, cy, ExtractKind(typeSignature))) as Mob;
                if (created == null)
                {
                    MobSyncTrace.LogClientSpawn(runtimeClass, false, "ctor_null");
                    return null;
                }

                InitClientReplica(created, level);

                // Land exactly on the host's position rather than the rounded cell, so the first
                // interpolation step starts from the authoritative point instead of dragging the
                // replica up to half a tile.
                created.setPosPixel(x, y);

                // The replica must never run its own AI; the host drives it like every other
                // client mob. Position is corrected by the normal authoritative stream.
                TryLockClientMobAiAuthority(created);

                System.Threading.Interlocked.Increment(ref s_clientSpawnSucceeded);
                MobSyncTrace.LogClientSpawn(runtimeClass, true, "created");
                return created;
            }
            catch (Exception ex)
            {
                if ((created ?? s_registeredReplica) is { } failed) DiscardFailedOwnedReplica(failed);
                MobSyncTrace.LogClientSpawn(runtimeClass, false, ex.GetType().Name);
                return null;
            }
        }

        // The part in front of the runtime class.
        private static string ExtractKind(string? typeSignature)
        {
            var pipe = typeSignature?.LastIndexOf('|') ?? -1;
            var kind = pipe > 0 ? typeSignature![..pipe].Trim() : string.Empty;
            return kind.Length != 0 ? kind : ExtractRuntimeClassKey(typeSignature);
        }
    }
}
