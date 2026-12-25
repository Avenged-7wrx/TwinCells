namespace TwinCells.Modes.SharedLoot;

// Cells go to both players. While the players are together a COMMIT carries the partner's share. Everything he could not
// receive that way is settled by these growing totals, so a lost, late or repeated line never loses a cell or pays it twice.
// Index 0: ordinary cells. Index 1: cells that do not count in the native statistics.
internal sealed class LootShare
{
    private readonly long[] earned = new long[2], told = new long[2], owed = new long[2], paid = new long[2];
    private bool unheard, again;

    internal bool Pending => again || earned[0] != told[0] || earned[1] != told[1];
    internal bool Due => owed[0] > paid[0] || owed[1] > paid[1];

    // I picked up cells that the partner gets as well. Delivered: a COMMIT on the wire tells him.
    internal void Earn(int cells,bool bonus,bool delivered)
    {
        int kind = bonus ? 1 : 0;
        earned[kind] += cells;
        if (delivered) told[kind] += cells;
    }

    // Nobody confirmed that COMMIT. The next total tells him again. He has counted it if he did receive it.
    internal void Undelivered(int cells,bool bonus) => told[bonus ? 1 : 0] -= cells;

    // Heard: the partner's loot world is open. Otherwise repeat the total once when it opens.
    internal string Announce(string attempt,bool heard,string end)
    {
        again = false;
        unheard = !heard;
        told[0] = earned[0];
        told[1] = earned[1];
        return FormattableString.Invariant($"LOOT_SHARE|{attempt}|{earned[0]}|{earned[1]}{end}");
    }

    internal void PartnerOpened()
    {
        if (unheard) again = true;
        unheard = false;
    }

    internal void Owe(long plain,long bonus)
    {
        owed[0] = Math.Max(owed[0],plain);
        owed[1] = Math.Max(owed[1],bonus);
    }

    // Received with a COMMIT, or tried and uncertain. An uncertain native award is never repeated.
    // The host counts his own undelivered share of a guest pickup backwards: it becomes due.
    internal void Take(int cells,bool bonus) => paid[bonus ? 1 : 0] += cells;

    // Null means that the local hero is not available. The rest stays due.
    internal void Pay(Func<int,bool,string?> give,Action<string> log)
    {
        for (int kind = 0; kind < 2; kind++)
        {
            long due = owed[kind] - paid[kind];
            if (due <= 0) continue;
            int cells = (int)Math.Min(due,LootLedger.MaxMoney);
            string? outcome;
            try { outcome = give(cells,kind == 1); }
            catch { outcome = "unknown"; }
            if (outcome == null) return;
            paid[kind] += cells;
            log(FormattableString.Invariant($"cells of the other room count={cells} outcome={outcome}"));
        }
    }

    internal void Reset()
    {
        foreach (var totals in new[] { earned, told, owed, paid }) Array.Clear(totals);
        unheard = again = false;
    }
}