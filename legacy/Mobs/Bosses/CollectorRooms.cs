using System.Globalization;
using System.Runtime.CompilerServices;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod.Mobs.Bosses;

internal static class CollectorRooms
{
    internal const string Prepare = "@oldprep:switchRoom";
    // Per native object across proxy rewraps. Positive while protected, negative
    // once released. Only a higher visit can make a released wave safe again.
    private static readonly ConditionalWeakTable<object, StrongBox<int>> SafeVisit = new();

    private static void Remember(Collector boss, int visit, bool safe)
    {
        var seen = SafeVisit.GetOrCreateValue((object?)boss.HashlinkObj ?? boss);
        if (visit > Math.Abs(seen.Value) || (!safe && visit == seen.Value))
            seen.Value = safe ? visit : -visit;
    }

    // #7677:488 passes null. #1504:4 keeps data on this particular wind-up until
    // #1505 runs #29186. Even the final room can follow any of rooms 1, 2 and 3.
    private static int Destination(int from, int drink) => drink >= 4 ? 4 : from % 3 + 1;

    internal static int Encode(Collector boss)
    {
        int from = boss.phase, drink = boss.drinkPhase, visit = boss.stepPhase2;
        if (from is < 1 or > 3 || drink is < 1 or > 4 || visit is < 0 or > 999999) return 0;
        return visit * 1000 + from * 100 + drink * 10 + Destination(from, drink);
    }

    internal static void BeforeExecute(Collector boss, int? data)
    {
        if (data is not int code || code is < 100 or > 999999999) return;
        int from = code / 100 % 10, drink = code / 10 % 10;
        if (from is < 1 or > 3 || drink is < 1 or > 4 || code % 10 != Destination(from, drink)) return;
        // #7674:13-19 forbids leaving a protected wave. Even if every open
        // snapshot was lost, finish that visit while still in its native room.
        int prior = code / 1000;
        if (prior > 0)
        {
            Remember(boss, prior, false);
            if (boss.phase == 2 && boss.isSafe && Live(boss)) boss.backToFight();
        }
        // Restore the inputs, never the result. Native increments phase once and
        // increments stepPhase2 only on entry into the summons room (#29186:455).
        boss.phase = from;
        boss.drinkPhase = drink;
        boss.stepPhase2 = prior;
    }

    private static bool Live(Collector boss) =>
        !boss.destroyed && boss.initDone && boss.life > 0 && !boss.onDieDone && boss._level != null;

    // Let an identical keyframe retry a temporarily uninitialised replica.
    internal static bool Reconcile(Collector boss)
    {
        if (!SafeVisit.TryGetValue((object?)boss.HashlinkObj ?? boss, out var seen) ||
            boss.phase != 2 || !boss.isSafe) return true;
        if (!Live(boss)) return false;
        int visit = Math.Abs(seen.Value);
        // #29186 has already counted the new wave. An older false must never
        // lift it, even if the new true hasn't arrived yet.
        if (visit < boss.stepPhase2) return true;
        if (visit != boss.stepPhase2) boss.stepPhase2 = visit;
        if (seen.Value < 0) boss.backToFight();
        return true;
    }

    // Remember complete states even during an intro, without applying them there.
    internal static bool TryObserve(Collector boss, ReadOnlySpan<char> wire)
    {
        int phase = 0, markers = 0, visit = 0;
        bool safe = false;
        foreach (var range in wire.Split('.'))
        {
            var token = wire[range].Trim();
            if (token.StartsWith("bp:", StringComparison.OrdinalIgnoreCase))
            {
                if (phase != 0 || token.Length != 4 || token[3] is < '1' or > '4') return false;
                phase = token[3] - '0';
            }
            else if (token.StartsWith("bb:", StringComparison.OrdinalIgnoreCase))
            {
                if (++markers != 1 || !token.SequenceEqual("bb:1")) return false;
            }
            else if (token.StartsWith("bcs:", StringComparison.OrdinalIgnoreCase))
            {
                if (visit != 0 || token.Length < 7 || token[^2] != ':' || token[^1] is not ('0' or '1') ||
                    !int.TryParse(token[4..^2], NumberStyles.None, CultureInfo.InvariantCulture, out visit) ||
                    visit is < 1 or > 1000000) return false;
                safe = token[^1] == '1';
            }
        }
        if (phase == 0 || markers != 1 || visit == 0 || (safe && phase != 2)) return false;
        Remember(boss, visit, safe);
        return true;
    }
}
