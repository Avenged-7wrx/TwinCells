using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using TwinCells.Pairs;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun
{
    // Main-thread state for a single physical link and floor. Only the PAIR
    // worker's durable answer is observed across threads, under the session lock.
    private sealed class Departure(PairSession pair, NetNode.PairLink link, string scope, long number, long now)
    {
        internal readonly PairSession Pair = pair;
        internal readonly NetNode.PairLink Link = link;
        internal readonly string Scope = scope;
        internal readonly long Number = number, BaseCaptures = pair.Captures, Deadline = now + 5000;
        internal Guid Cut;
        internal bool Saved, Released;
    }

    private long? armedFrame;
    private Departure? departure;
    private NetNode.PairLink? partnerAtTitle;
    private static long nextDeparture;

    private bool LiveFloor(PairSession pair) => ending == null && !closed && !exitCommitted &&
        candidate != null && !channel.Faulted && channel.Scope != null && native.Enabled &&
        net == LobbySession.NetRef && connection != null && connection == net.LootLink &&
        pair == PairMode.Bound && pair.LootRevision > 0 && pair.SameWorld(coop);

    internal static bool ArmDeparture(PairSession pair, long frame)
    {
        if (pair.Host || current is not { } run || !run.LiveFloor(pair)) return false;
        if (run.departure == null) run.armedFrame = frame;
        return true;
    }

    internal static bool HoldDeparture(long frame)
    {
        if (current is not { } run) return false;
        if (run.departure is { } held) return !held.Pair.Host && !held.Released;
        if (run.armedFrame != frame) return false;
        run.armedFrame = null;
        if (PairMode.Bound is not { Host:false } pair || !run.LiveFloor(pair)) return false;
        var tx = run.candidate!;
        var d = run.departure = new(pair,run.connection!,run.channel.Scope!,++nextDeparture,tx.Now);
        // No pause. Disposal, grants and wallet projection still need game frames.
        // A door withdrawal can reset ClientReady, so keep a separate intake latch.
        tx.Departing = true;
        tx.ClientReady(true);
        run.channel.QueueDeparture(d.Number);
        run.Log("departure requested");
        MultiplayerUI.PushSystemMessage(UI.GameLanguage.IsRussian()
            ? "Сохраняем прогресс пары…" : "Saving pair progress…");
        return true;
    }

    private void ReceiveDeparture(long number)
    {
        if (PairMode.Bound is not { } pair || !LiveFloor(pair)) return;
        if (!pair.Host)
        {
            if (departure is { Released:false } d && d.Number == number && d.Pair == pair &&
                d.Link == connection && d.Scope == channel.Scope && d.Cut != Guid.Empty)
                d.Saved = true;
            return;
        }
        if (departure != null || partnerAtTitle == connection) return; // replay or overtaken by EXIT
        // A preceding autosave fence may predate the final reports. Always take
        // a new full cut, even if the earlier cut already has a guest ACK.
        var tx = candidate!;
        if (tx.Saving) tx.ReleaseSave();
        departure = new(pair,connection!,channel.Scope!,number,tx.Now);
        saveRequested = fullSave = true;
        Log("departure settling");
    }

    private void CompleteDeparture(PairSession pair, Guid cut)
    {
        if (departure is not { Saved:false } d || d.Pair != pair || !LiveFloor(pair) ||
            d.Link != connection || d.Scope != channel.Scope || pair.Captures != d.BaseCaptures + 1) return;
        d.Cut = cut;
        d.Saved = true;
        candidate!.Departing = true;
        channel.QueueDeparture(d.Number); // must precede ReleaseSave's resume
        Log("departure captured");
    }

    // PAIR_EXIT runs after the partner has retired its world. It can only
    // accept a prior full capture on this link, never start a nested save.
    internal static bool DepartureSaved(PairSession pair)
    {
        if (current is not { ending:null } run || !pair.Host || !pair.SameWorld(run.coop) ||
            run.net != LobbySession.NetRef || pair != PairMode.Bound) return false;
        run.partnerAtTitle = run.net.CurrentPairLink;
        if (run.departure is not { Saved:true } d || d.Pair != pair ||
            d.Link != run.net.CurrentPairLink || run.channel.Scope != d.Scope ||
            pair.Captures != d.BaseCaptures + 1)
        {
            if (run.departure != null) run.CancelDeparture();
            return false;
        }
        return pair.HasSavedLootCut(d.Cut);
    }

    private void CancelDeparture()
    {
        departure = null;
        candidate!.Departing = false;
        saveRequested = fullSave = false;
        candidate.ReleaseSave();
    }

    internal static bool CrossingHostExit()
    {
        if (current is not { departure: { } d } run || d.Pair.Host || d.Pair != PairMode.Bound) return false;
        run.ReleaseGuest(d,"host-exit");
        return true;
    }

    private bool AdvanceDeparture()
    {
        var d = departure!;
        if (d.Released) return false;
        bool lost = !LiveFloor(d.Pair) || connection != d.Link || channel.Scope != d.Scope;
        if (d.Pair.Host)
        {
            if (lost || !d.Saved && candidate!.Now >= d.Deadline) CancelDeparture();
            return false;
        }
        // ASK can arrive before or after SAVED. Its answer is durable before
        // title opens the transfer window. Never wait here for the transfer.
        if (lost) ReleaseGuest(d,"run-or-link-ended");
        else if (d.Saved && d.Pair.AnsweredLootCut == d.Cut) ReleaseGuest(d,"saved");
        else if (candidate!.Now >= d.Deadline) ReleaseGuest(d,"timeout");
        return d.Released;
    }

    private void ReleaseGuest(Departure d,string reason)
    {
        if (d.Released) return;
        d.Released = true; // Boot may re-enter SaveWorld and Main.transition
        Log("departure release=" + reason);
        LobbySession.ForceExitToMainMenu();
    }
}
