using System.Threading;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using TwinCells.Network;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// Which combat rules a mob follows. Top-level on purpose: a new member of MobsSynchronization in a file
// before RegistryCore moves the compiler-made closure name that OptClient binds.
internal static class CombatRules
{
    // After onDie the Level.boss lookup can already be unavailable. Parts include the Giant Eye and hands,
    // the Beholder tentacles, Dooku and every Amazon.
    internal static bool Encounter(Mob mob) =>
        mob is dc.en.mob.Medusa || mob is dc.en.mob.Boss || MobsSynchronization.BossPartRoster.IsPart(mob);

    // Ordinary mobs and elites. Bosses and encounter parts keep the native strike and their own restoration.
    internal static bool Shared(Mob mob) => !Encounter(mob) && !BossSyncHelpers.IsBossMob(mob);

    internal static bool Ordinary(Mob mob) => Shared(mob) && !mob.elite;
}

// +hitres1 promises that this seat records, replays and answers strikes. Three installers provide that, in an order
// that the modules decide. The last one advertises the token. +recoil1 also needs the hooks on bumps and affects, and +cc1
// those on the shield, the grenades and the trap.
internal static class CombatWire
{
    internal const int Strikes = 1, Mobs = 2, Frames = 4, Pushes = 8, Controls = 16;
    private static int s_installed;

    internal static bool Ready => (Volatile.Read(ref s_installed) & (Strikes | Mobs | Frames)) == (Strikes | Mobs | Frames);
    internal static bool PushReady => Ready && (Volatile.Read(ref s_installed) & Pushes) != 0;
    internal static bool ControlReady => PushReady && (Volatile.Read(ref s_installed) & Controls) != 0;

    internal static void Installed(int part)
    {
        Interlocked.Or(ref s_installed, part);
        if (Ready) Extensions113.MarkReady(Extension113.HitRes1);
        if (PushReady) Extensions113.MarkReady(Extension113.Recoil1);
        if (ControlReady) Extensions113.MarkReady(Extension113.Cc1);
    }
}
