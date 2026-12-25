using System.Runtime.CompilerServices;
using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Which damage over time on a replica came from a host keyframe. Only that may a keyframe take away again: the guest's
// own burning, bleeding or poison never reaches the host's affect list. Installed and own entries never exist together.
internal static class ReplicaDots
{
    private sealed class Bits { internal int Installed; }
    // With the actor, not with its binding. The entries stay on the actor when only the binding changes.
    private static readonly ConditionalWeakTable<Mob, Bits> s_bits = new();

    // Every affect whose tick in Entity.fixedUpdate (#950) hits through createFromDot: seven branches of the switch at
    // op 310, 75 at op 1666 and the frost stacks 133 at op 1998. A frozen enemy (23) reaches that last call too, but
    // freeze is crowd control and belongs to the host.
    private static int Bit(int affect) => affect switch
    {
        88 => 1, 89 => 2, 90 => 4, 91 => 8, 93 => 16, 102 => 32, 130 => 64, 75 => 128, 133 => 256, _ => 0
    };

    internal static bool IsOwn(Mob mob, int affect) => Bit(affect) is var bit and not 0 &&
        !(s_bits.TryGetValue(mob, out var bits) && (bits.Installed & bit) != 0);

    internal static void Installed(Mob mob, int affect)
    {
        if (Bit(affect) is var bit and not 0) s_bits.GetOrCreateValue(mob).Installed |= bit;
    }

    internal static void Removed(Mob mob, int affect)
    {
        if (s_bits.TryGetValue(mob, out var bits)) bits.Installed &= ~Bit(affect);
    }

    // The guest's game is about to set its own. The entry of the keyframe would stack with it.
    internal static void BeforeOwn(Mob mob, int affect)
    {
        if (Bit(affect) == 0) return;
        mob = MobsSynchronization.RegisteredReplica(mob);
        if (IsOwn(mob, affect)) return;
        MobsSynchronization.suppressClientAffectDirtyDepth++;
        try { mob.removeAllAffects(affect); }
        finally { MobsSynchronization.suppressClientAffectDirtyDepth--; }
        Removed(mob, affect);
    }
}
