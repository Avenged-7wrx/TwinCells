using System;
using dc;
using dc.en;
using dc.pr;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
{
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

            s_constructingClientReplica++;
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
                var cx = (int)System.Math.Floor(x / PixelsPerCase);
                var cy = (int)System.Math.Floor(y / PixelsPerCase);

                created = ctor.Invoke(BuildMobReplicaConstructorArgs(ctor, level, cx, cy)) as Mob;
                if (created == null)
                {
                    MobSyncTrace.LogClientSpawn(runtimeClass, false, "ctor_null");
                    return null;
                }

                TryInvokeNoArgMember(created, "init");
                TryInvokeLevelMember(created, "set_level", level);

                // Land exactly on the host's position rather than the rounded cell, so the first
                // interpolation step starts from the authoritative point instead of dragging the
                // replica up to half a tile.
                try { created.setPosPixel(x, y); } catch { }

                // The replica must never run its own AI; the host drives it like every other
                // client mob. Position is corrected by the normal authoritative stream.
                TryLockClientMobAiAuthority(created);

                System.Threading.Interlocked.Increment(ref s_clientSpawnSucceeded);
                MobSyncTrace.LogClientSpawn(runtimeClass, true, "created");
                return created;
            }
            catch (Exception ex)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, ex.GetType().Name);
                return null;
            }
            finally { s_constructingClientReplica--; }
        }
    }
}
