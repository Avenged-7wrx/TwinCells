using System;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.hl.types;
using dc.pr;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private enum ClientReplicaOwner { None, Beholder, Lighthouse, Dracula }

    private static ClientReplicaOwner ReplicaOwnerKind(string runtimeClass) => runtimeClass switch
    {
        nameof(BeholderTtcl) => ClientReplicaOwner.Beholder,
        nameof(AmazonBrutal) or nameof(AmazonSurvival) or nameof(AmazonTactic) => ClientReplicaOwner.Lighthouse,
        nameof(Dooku) or nameof(DookuBeast) => ClientReplicaOwner.Dracula,
        _ => ClientReplicaOwner.None
    };

    private static Entity? FindClientReplicaOwner(Level level, ClientReplicaOwner kind, string runtimeClass)
    {
        // MOBREG has no parent ID. Use the same native class index as the encounter factories
        // and defer if it cannot identify a single live owner on the local level.
        switch (kind)
        {
            case ClientReplicaOwner.Beholder:
                var beholder = FindSingleReplicaOwner<Beholder>(level, Beholder.Class.__clid);
                return beholder is { isDying: false } ? beholder : null;
            case ClientReplicaOwner.Lighthouse:
                var manager = FindSingleReplicaOwner<AmazonManager>(level, AmazonManager.Class.__clid);
                if (manager == null) return null;
                // Amazon.init registers into a one-actor slot. Let the native bind path keep
                // ownership of a slot that is already occupied by a living sister.
                AmazonBase? sister = runtimeClass switch
                {
                    nameof(AmazonBrutal) => manager.amazonBrutal,
                    nameof(AmazonSurvival) => manager.amazonSurvival,
                    _ => manager.amazonTactic
                };
                return sister != null && IsLiveReplicaOwner(sister, level) ? null : manager;
            case ClientReplicaOwner.Dracula:
                return FindSingleReplicaOwner<DookuManager>(level, DookuManager.Class.__clid);
            default:
                return null;
        }
    }

    private static T? FindSingleReplicaOwner<T>(Level level, int classId) where T : Entity
    {
        return level.entitiesByClass?.get(classId) is ArrayObj { length: 1 } entries &&
            entries.getDyn(0) is T owner && IsLiveReplicaOwner(owner, level) ? owner : null;
    }

    private static bool OnReplicaLevel(Entity actor, Level level) => actor._level is { } actual &&
        (ReferenceEquals(actual, level) || (level.HashlinkPointer != IntPtr.Zero && actual.HashlinkPointer == level.HashlinkPointer));

    private static bool IsLiveReplicaOwner(Entity owner, Level level) => OnReplicaLevel(owner, level) &&
        owner.initDone && !owner.destroyed && owner.life > 0 && (owner is not Mob mob || !mob.onDieDone);

    private static void LinkClientReplicaOwner(Mob replica, Entity owner)
    {
        switch (replica)
        {
            case BeholderTtcl tentacle: tentacle.bldr = (Beholder)owner; break;
            case AmazonBase sister: sister.manager = (AmazonManager)owner; break;
            case Dooku dracula: dracula.manager = (DookuManager)owner; break;
            case DookuBeast beast: beast.manager = (DookuManager)owner; break;
        }
    }

    private static void DiscardFailedOwnedReplica(Mob replica)
    {
        try
        {
            if (!replica.destroyed) replica.destroy();
            if (replica is BeholderTtcl tentacle) tentacle.bldr = null;
        }
        catch (Exception ex)
        {
            MobSyncTrace.LogClientSpawn(replica.GetType().Name, false, "discard_" + ex.GetType().Name);
        }
    }

    private static void Hook_Mob_destroy(Hook_Mob.orig_destroy orig, Mob self)
    {
        orig(self);
        if (self is Beholder owner && IsClient(LobbySession.NetRef))
            RetireClientBeholderTentacles(owner._level, owner);
    }

    private static void CompleteClientBeholderDeath(Mob self)
    {
        // The tentacle's native onDie notifies bldr after calling Mob.onDie. Keep the link
        // through that callback, including on an authoritative client replay.
        if (self is Beholder owner && NativeDeathCompleted(owner))
            RetireClientBeholderTentacles(owner._level, owner);
        else if (self is BeholderTtcl tentacle && NativeDeathCompleted(tentacle))
            tentacle.bldr = null;
    }

    private static void RetireClientBeholderTentacles(Level? level, Beholder owner, bool unpublishedOnly = false)
    {
        if (level?.entitiesByClass?.get(BeholderTtcl.Class.__clid) is not ArrayObj entries) return;
        // Native destroy queues GC without mutating this class list. Cancel native skills
        // before clearing bldr so a living tentacle never reaches stroke with a null owner.
        for (var i = 0; i < entries.length; i++)
        {
            if (entries.getDyn(i) is not BeholderTtcl tentacle || !SameActor(owner, tentacle.bldr)) continue;
            if (unpublishedOnly && (MobToId.TryGetValue(tentacle, out int id) || TryClientPointerOwner(tentacle, out id)) &&
                SameActor(tentacle, BossPartRoster.Find(id))) continue;
            if (!tentacle.destroyed) tentacle.destroy();
            tentacle.bldr = null;
        }
    }
}
