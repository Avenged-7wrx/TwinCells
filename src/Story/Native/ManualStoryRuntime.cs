// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using dc;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace TwinCells.Story;

// Game-thread save/menu integration. The background journal writer never enters
// this monitor or calls a proxy. Checks for an existing journal also run offline.
internal static class ManualStoryRuntime
{
    internal static readonly object Gate=new();
    private sealed record Selection(int Number, bool Host, ManualStorySlot.Store Store, StoryRecorder Recorder);
    private static Selection? selected;
    private static string? lastFailure;
    private static long saveFailures;
    private static ManualStorySlot Slot(int number) => new(LobbySession.GetAbsoluteSavePath(LobbySession.MultiplayerSaveFolderName),
        number,new V35StoryImage(new V35StoryUsers()));
    private static int Current => LobbySession.ResolveSaveSlotNumber(null);

    // Called with this PC's proved participant ID before constructing a network binding.
    internal static StoryPlayer Prepare(string localId,bool host)
        => Select(Current,Slot(Current),localId,host);

    internal static StoryPlayer Select(int number,ManualStorySlot slot,string localId,bool host)
    {
        lock (Gate)
        {
            Leave();
            var store=slot.Select(localId,host);
            selected=new(number,host,store,new(store));
            return store.Player;
        }
    }

    internal static StoryRecorder? Bound(StoryStorage storage,bool host)
    {
        lock (Gate) return storage.PairKey==null && selected is { } s && s.Number==Current && s.Host==host &&
            s.Store.Player==(host ? storage.Host : storage.Partner) &&
            MUser.GetCoopIdForSlot(s.Number)==storage.CoopId ? s.Recorder : null;
    }

    internal static void BeforeSwitch(int target)
    {
        lock (Gate) if (selected is { } s && s.Number!=target) Leave();
    }
    private static void Leave()
    {
        if (selected is not { } s) return;
        s.Recorder.Checkpoint();
        s.Store.RetireWriter();
        selected=null;
    }

    internal static void Cold(int number)
    {
        lock (Gate)
        {
            if (selected is { } s && s.Number==number) s.Recorder.Checkpoint();
            else Slot(number).RecoverExisting();
        }
    }

    internal static bool Barrier()
    {
        try
        {
            if (TwinCells.Pairs.PairMode.Enabled)
            {
                if (TwinCells.Pairs.PairMode.Bound?.StoryBarrier() == false)
                    throw new IOException("Pair story receipts await a confirmed checkpoint");
                return true;
            }
            lock (Gate)
            {
                if (selected is { } s) s.Recorder.Checkpoint();
                else if (LobbySession.ShouldUseMultiplayerSaveStore()) Cold(Current);
            }
            lastFailure=null;
            return true;
        }
        catch (Exception ex) { Pending(ex); return false; }
    }

    internal static bool OnExit(Hook_Main.orig_onExit orig, Main main)
    {
        // Main.onExit arms no retry for a refused quit. A second quit within ten seconds
        // closes the game anyway; durable receipts are recovered at the next start.
        long now=Environment.TickCount64, refused=refusedExit;
        if (refused!=0 && now-refused<=10_000)
        {
            // A live cinematic defers the quit (waitToExit=2) and Main.update calls onExit again.
            if (orig(main)) { refusedExit=0; return true; }
            refusedExit=now;
            return false;
        }
        refusedExit=0;
        long before=saveFailures;
        lastFailure=null; // show the reason on every refused quit
        if (!Barrier()) return RefuseExit(now);
        if (!orig(main)) return false;
        return before==saveFailures || RefuseExit(now);
    }

    private static long refusedExit;
    private static bool RefuseExit(long now)
    {
        refusedExit=now;
        MultiplayerUI.PushSystemMessage(TwinCells.UI.GameLanguage.IsRussian()
            ? "Выйдите ещё раз в течение 10 с, чтобы закрыть игру без сохранения сюжета"
            : "Quit again within 10 s to close without the story save");
        return false;
    }

    internal static bool CanContinue()
    {
        try { return !Retired(Current,MUser.GetCurrentCoopId()); }
        catch (Exception ex) { Pending(ex); return false; }
    }

    internal static void Pending(Exception error)
    {
        var message="Story save pending: "+error.GetBaseException().Message;
        if (lastFailure==message) return;
        lastFailure=message;
        LobbySession._log?.Warning("{StorySaveStatus}",message);
        MultiplayerUI.PushSystemMessage(TwinCells.UI.GameLanguage.IsRussian()
            ? "Сюжетный прогресс ещё не сохранён. Подробности в журнале."
            : "Story progress is not saved yet. See the log for details.");
    }

    internal static bool SaveAuthoritative(User u,bool onlyGameData)
    {
        if (!LobbySession.ShouldUseMultiplayerSaveStore()) return false;
        lock (Gate)
        {
            int number=Current;
            var slot=Slot(number);
            if (!slot.Exists) return false;
            try
            {
                Func<byte[]> capture=()=>V35StoryUsers.Copy(Save.Class.genSave.Invoke(u,onlyGameData));
                if (selected is { } s && s.Number==number)
                {
                    s.Recorder.Flush();
                    if (s.Host) s.Store.SaveHost(capture,MUser.GetCoopIdForSlot(number)); else s.Store.Checkpoint();
                }
                else return slot.RecoverExisting(capture,MUser.GetCoopIdForSlot(number))!=null;
                return true;
            }
            catch (Exception ex) { saveFailures++; Pending(ex); return true; }
        }
    }

    internal static bool Replaced(int number,byte[]? source)
    {
        lock (Gate)
        {
            var slot=Slot(number);
            if (!slot.Exists) return false;
            if (selected?.Number==number) Leave();
            slot.ReplaceProfile(source);
            MUser.ClearCoopId(number);
            return true;
        }
    }

    internal static bool Retired(int number,string? coopId)
    {
        lock (Gate)
        {
            if (selected is { } s && s.Number==number)
            {
                s.Recorder.Flush();
                return s.Store.Read().Retired(coopId);
            }
            return Slot(number).Retired(coopId);
        }
    }
}
