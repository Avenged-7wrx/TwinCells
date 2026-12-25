using dc.pr;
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
        internal bool Saved, Released, Away; // Away: the host has seen the guest in another room since
    }

    private const int ExitMs = 3000; // from the end of the guest's wait to his EXIT
    private long? armedFrame;
    private Departure? departure, hostQuit;
    private long? cutWarned;
    private NetNode.PairLink? partnerAtTitle;
    private static long nextDeparture;

    private bool LiveFloor(PairSession pair) => ending == null && !closed && !exitCommitted &&
        candidate != null && !channel.Faulted && channel.Scope != null && native.Enabled &&
        net == LobbySession.NetRef && connection != null && connection == net.LootLink &&
        pair == PairMode.Bound && pair.LootRevision > 0 && pair.SameWorld(coop);

    // Save and Quit is a full save and a title transition in one Boot frame. A room change also saves, but stays in the world.
    private static long? quitFrame;
    private static (PairSession Pair,long Captures,bool Alone)? quit; // the host has left, his save may still settle
    private (long Captures,Guid? Answered)? apartWarned; // the last save when the hint was shown; a later one shows it again
    private (long Captures,Guid? Answered,bool Partner)? sceneWarned;

    // The pair world of a run that a fault has ended before its first floor. No later save of that world is written either.
    private static string? offRun;
    private static bool offRepeated;

    internal static bool ArmDeparture(PairSession pair, long frame)
    {
        if (pair.Host) return false;
        quitFrame = frame;
        if (current is not { } run || !run.LiveFloor(pair)) return false;
        if (run.departure == null) run.armedFrame = frame;
        return true;
    }

    // putOff: the game itself refused the save of this quit, because a scene is open on this PC.
    internal static bool HoldDeparture(long frame, bool putOff = false)
    {
        if (putOff) quitFrame = frame;
        if (current is not { } run)
        {
            if (quitFrame == frame && offRun is { } lost && Leaving(lost) is { } alone) LeaveUnsaved(alone,off:true);
            return false;
        }
        if (run.departure is { } held && !held.Pair.Host) return !held.Released;
        if (run.armedFrame != frame) return quitFrame == frame && run.HoldQuit(putOff);
        run.armedFrame = null;
        if (PairMode.Bound is not { Host:false } pair || !run.LiveFloor(pair)) return run.HoldQuit();
        quitFrame = null;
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

    // This quit has no settled cut to wait for. While a scene is open or the partner stands in another room, the first one is
    // refused with the way to save, and the next one leaves.
    private bool HoldQuit(bool scene = false)
    {
        var pair = Leaving(coop);
        // The credits retire the run before their save and go to the title only once: nothing may hold them.
        if (ending != null || pair == null || departure is { Saved:true }) return false;
        if (!channel.Faulted && PartnerInRun)
        {
            if (scene && WarnOfScene(pair,partner:false)) return true;
            if (!scene && PartnerElsewhere())
            {
                if (apartWarned != (pair.Captures,pair.AnsweredLootCut))
                {
                    WarnApart(pair);
                    return true;
                }
            }
            else if (!scene && pair.Host && saveRequested && cutWarned != pair.Captures && LiveFloor(pair))
            {
                // A granted item can still be in ReplaceItem on the other PC. Only a
                // full cut proves that the choice and its possible return are over.
                hostQuit ??= new(pair,connection!,channel.Scope!,0,candidate!.Now);
                return true;
            }
        }
        LeaveUnsaved(pair,channel.Faulted,PartnerGone);
        return false;
    }

    private void AdvanceHostQuit(Departure d)
    {
        if (!LiveFloor(d.Pair) || connection != d.Link || channel.Scope != d.Scope || net.RestartPending)
        {
            hostQuit = null;
            return;
        }
        bool captured = d.Pair.Captures == d.BaseCaptures + 1;
        if (!captured && saveRequested && candidate!.Now < d.Deadline - 3000) return;
        hostQuit = null;
        if (captured)
        {
            quitFrame = null; // the full retry ran in this frame
            LobbySession.ForceExitToMainMenu();
            return;
        }
        // Keep the checkpoint request alive. A later receipt saves, but can no longer exit.
        cutWarned = d.Pair.Captures;
        Tell(SharedLootLobby.CutNotice(UI.GameLanguage.IsRussian()));
        LobbySession.KeepInviteForNextQuit();
        Log("quit held, unconfirmed cut");
    }

    private void WarnApart(PairSession pair)
    {
        apartWarned = (pair.Captures,pair.AnsweredLootCut);
        Tell(SharedLootLobby.ApartNotice(UI.GameLanguage.IsRussian()));
        LobbySession.KeepInviteForNextQuit();
        Log("quit held, partner in another room");
    }

    // The first refusal says how to save, the next one leaves. A new shared save, or a scene on the other PC, starts over.
    private bool WarnOfScene(PairSession pair, bool partner)
    {
        if (sceneWarned == (pair.Captures,pair.AnsweredLootCut,partner)) return false;
        sceneWarned = (pair.Captures,pair.AnsweredLootCut,partner);
        Tell(SharedLootLobby.SceneNotice(UI.GameLanguage.IsRussian(),partner));
        LobbySession.KeepInviteForNextQuit();
        Log("quit held, scene open partner=" + partner);
        return true;
    }

    // Guest: his quit has reached a host in a scene or an item swap. That can last for as long as the host reads, so nobody waits here.
    internal static void DepartureHeld()
    {
        if (current is not { departure: { Saved:false, Released:false } d } run || d.Pair.Host) return;
        if (!run.WarnOfScene(d.Pair,partner:true)) { run.ReleaseGuest(d,"scene"); return; }
        run.StayInRun();
    }

    // Guest: this quit is over and he plays on.
    private void StayInRun()
    {
        departure = null;
        candidate!.Departing = false;
        candidate.ClientReady(false); // he can pick things up again
    }

    // One of the two has walked through a door in the moment of the quit. That ends the shared room of this departure and not
    // the run. Every other end of it leaves nothing that a second quit could save.
    private bool OnlyRoomChanged(Departure d) => ending == null && !exitCommitted && !channel.Faulted && !net.RestartPending &&
        connection == d.Link && net.LootLink == d.Link && net == LobbySession.NetRef && d.Pair == PairMode.Bound && d.Pair.SameWorld(coop);

    // The session of a quit out of this very world, while it still has a run to save.
    private static PairSession? Leaving(string world)
    {
        quitFrame = null;
        return PairMode.Bound is { LootRevision: >0 } pair && pair.SameWorld(world) && Game.Class.ME?.user is { } user &&
            (user.mainGame != null || user.mainGameData != null) ? pair : null;
    }

    // A guest who leaves without a cut is told so now, the host at the title.
    private static void LeaveUnsaved(PairSession pair, bool off, bool gone = false)
    {
        if (off) Tell(SharedLootLobby.UnsavedNotice(UI.GameLanguage.IsRussian()));
        if (pair.Host) quit = (pair,pair.Captures,gone && !off);
        else LobbySession.StorageFailure(new IOException("Left the run without a settled loot cut"));
    }

    private static void Tell(string message) => MultiplayerUI.PushSystemMessage(message);

    // The world of such a run has no HUD yet when the fault is announced, and the text can expire before it has one.
    private static void RepeatOff()
    {
        if (offRepeated || ModEntry.me?._level is not { destroyed:false } || PairMode.Bound?.SameWorld(offRun!) != true) return;
        offRepeated = true;
        Tell(SharedLootLobby.UnsavedNotice(UI.GameLanguage.IsRussian()));
    }

    // Without him nobody can confirm a cut, so there is no save that a held quit could wait for.
    private bool PartnerInRun => connection != null && net.LootLink == connection && partnerAtTitle != connection;

    // Both seats derive a room from the same map. An unknown room never holds anybody. The last ROOM report of a partner who is
    // at the title outlives him.
    private bool PartnerElsewhere()
    {
        if (ModEntry.Instance is not { } mod) return false;
        mod.GetLocalDoorMarker(out var room,out int token);
        return net.PartnerInOtherRoom(room,token);
    }

    // The host's cut settles while the title fades in. If it did not, nothing of this floor was saved.
    private static void CheckQuitSaved()
    {
        if (quit is not { } left) return;
        quit = null;
        if (left.Pair != PairMode.Bound || left.Pair.Captures != left.Captures) return;
        if (left.Alone) LobbySession.TellUnsavedAlone();
        else LobbySession.StorageFailure(new IOException("The run ended before a shared loot cut settled"));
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
        // Replay or overtaken by EXIT. A higher number is a new quit of a guest who has stayed after the last one.
        if (departure?.Number >= number || partnerAtTitle == connection) return;
        // A preceding autosave fence may predate the final reports. Always take
        // a new full cut, even if the earlier cut already has a guest ACK.
        var tx = candidate!;
        if (tx.Saving) tx.ReleaseSave();
        departure = new(pair,connection!,channel.Scope!,number,tx.Now);
        saveRequested = fullSave = true;
        saveRetry = null;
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
        if (PairMode.Bound is not { Host:false } pair) return false;
        if (current is { departure: { } d } run)
        {
            if (d.Pair != pair) return false;
            run.ReleaseGuest(d,"host-exit");
            return true;
        }
        // The host has left first, with the last word on the save. This PC learns only here that there was none.
        var lost = current is { ending:null, boundLink:not null } live ? live.FreshCut ? null : live.coop : offRun;
        if (lost != null && !PairNativeIO.RunFinished(lost) && Leaving(lost) != null)
            LobbySession.StorageFailure(new IOException("The host left the run without a settled loot cut"));
        return false;
    }

    // A save of the host needs this hero's cut. One from the last moments belongs to his quit, or little is lost since.
    private long? frozenAt;
    private bool FreshCut => frozenAt is { } at && candidate!.Now - at < 30000;

    private bool AdvanceDeparture()
    {
        var d = departure!;
        if (d.Released) return false;
        bool lost = !LiveFloor(d.Pair) || connection != d.Link || channel.Scope != d.Scope;
        if (d.Pair.Host)
        {
            // A guest who walks through a door before he has read SAVED plays on (OnlyRoomChanged below). With SAVED he is at the
            // title before his own deadline has passed. His return, or no word of it, proves that he had not read it.
            d.Away |= channel.Alone && !channel.Answered; // one who has answered is back, and SyncRooms has not run yet
            if (lost || (d.Saved ? d.Away && (!channel.Alone || candidate!.Now >= d.Deadline + ExitMs) : d.Away || candidate!.Now >= d.Deadline)) CancelDeparture();
            return false;
        }
        // The host's epoch of the next room has already told this PC, so he sends no word of his own about it. The quit asked for
        // a save together, and it has not failed for want of trying: it never takes the guest out, however often he was warned.
        if (lost && !d.Saved && OnlyRoomChanged(d))
        {
            WarnApart(d.Pair);
            StayInRun();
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
        // The host sends SAVED before his half is on his disk. Only his question for this half (ASK) proves that it is, and
        // until then this half is only in memory.
        if (d.Cut != Guid.Empty && d.Pair.AnsweredLootCut != d.Cut)
        {
            PairNativeIO.StoreFrozenHero(d.Pair,d.Cut);
            if (d.Saved) Tell(PairSession.WaitingText(UI.GameLanguage.IsRussian()));
        }
        // A host who quits at the same time can have saved without a receipt. Every other release without one saved nothing.
        if (!d.Saved && (reason != "host-exit" || !FreshCut && !PairNativeIO.RunFinished(coop)))
            LobbySession.StorageFailure(new IOException("Left the run without a settled loot cut"));
        LobbySession.ForceExitToMainMenu();
    }
}
