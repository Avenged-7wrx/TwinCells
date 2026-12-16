// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Diagnostics.CodeAnalysis;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class LootLedger
{
    // The runtime calls this only once for an authenticated, retained UNSTARTED client
    // request at a new transport/consent edge. It never releases quarantine, allocates
    // another lease, changes money, or declares an unknown native effect absent.
    public bool TryRecoverUnstarted(string? request, string? lootId, int claimant, long expectedRevision, ClaimAction action,
        int price, long nowMs, [NotNullWhen(true)] out Receipt? receipt, [NotNullWhen(true)] out Entry? entry)
    {
        lock (Gate)
        {
            receipt = null;
            entry = null;
            if (claimant != 2 || nowMs < 0 || nowMs > long.MaxValue - LeaseDurationMs ||
                !Requests.TryGetValue(request ?? "", out var prior) ||
                prior.LootId != lootId || prior.Claimant != claimant ||
                prior.ExpectedRevision != expectedRevision || prior.Action != action || prior.Price != price ||
                prior.KeyKind != null || (prior.Status != "RESERVED" && prior.Status != "UNCERTAIN") ||
                !Entries.TryGetValue(lootId ?? "", out var held) || held.Request != request || held.Lease != prior.Lease ||
                held.Owner != claimant || !held.NativeStarted ||
                (held.State != LootState.Reserved && held.State != LootState.Quarantined))
                return false;
            // Reserved grants which never reached the native caller get one bounded renewed
            // delivery window. Quarantined rows remain quarantined until the exact callback.
            if (held.State == LootState.Reserved)
                held.Deadline = nowMs + LeaseDurationMs;
            receipt = prior.Copy();
            entry = held.Copy();
            return true;
        }
    }

    public bool KeepRecoveredNativePending(string? lootId, string? lease)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(lootId ?? "", out var held) || held.Lease != lease || !held.NativeStarted ||
                (held.State != LootState.Reserved && held.State != LootState.Quarantined))
                return false;
            held.Deadline = long.MaxValue;
            return true;
        }
    }
}
