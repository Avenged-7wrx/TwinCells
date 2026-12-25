using dc.pr;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun
{
    // One coalescing request. Never retain a native User, hook continuation or a
    // serialized world while either side is still draining the ordered stream.
    private bool saveRequested, fullSave, retrying;
    private PairLootProof? capturing;
    private PairSharedLoot? component;
    private bool unsafeFloor;
    private Guid failedCapture;
    // No hero is saved while he chooses what to replace, and nobody tells the host how long that takes. A cut holds back the
    // pickups of both players, so after the first one that ran out only short ones follow: when the partner lays something
    // down, as at the end of such a choice, or after SaveRetryMs.
    private const int SaveRetryMs = 60_000, SaveGlanceMs = 2000;
    private long? saveRetry;

    // Ready() can still describe the previous save. Frame cannot take a new cut while the players are apart.
    internal static bool AwaitingCut(NetNode owner) =>
        current is { ending:null, saveRequested:true } run && run.net == owner && !run.channel.Faulted && !run.channel.Alone;

    internal static bool RequestSave(PairSession session, bool onlyData, out PairSharedLoot? loot, out PairLootProof? proof)
    {
        loot = null;
        proof = null;
        if (!onlyData) quitFrame = ModEntry.BootFrame; // see HoldDeparture
        if (current is not { ending:null } run || run.channel.Faulted || !session.SameWorld(run.coop) ||
            !run.net.IsHost || run.net != LobbySession.NetRef || session != PairMode.Bound ||
            run.departure is { Saved:true }) return false;
        if (run.retrying && run.capturing != null && run.IsFrozen(run.capturing))
        {
            run.retrying = false;
            loot = run.component;
            proof = run.capturing;
            return true;
        }
        run.saveRequested = true;
        run.fullSave |= !onlyData;
        run.saveRetry = null;
        return false;
    }

    private bool SafeFloor => native.Enabled && !closed && !exitCommitted && !unsafeFloor &&
        !native.NeedsFrame && permission == null && choiceContext == null && guestMenus is not { Count:>0 } && moneyDepth == 0 &&
        connection != null && net.LootLink == connection && net.PairCheckpointReady &&
        !net.HasEarlierLootEffects() && PairMode.Bound is { AwaitingLootHero:false } pair &&
        pair.CoopId == coop && !pair.NeedsRestore && !pair.ProfileLaunch && !pair.ProfilePreview;

    private bool IsFrozen(PairLootProof proof) => SafeFloor && candidate!.StillFrozen(proof.Cut) &&
        source.TryRead(out var live) && live == world && SameLevel(Game.Class.ME?.curLevel,level);

    internal static bool CheckCapture(PairLootProof proof) =>
        current is { ending:null } run && run.capturing == proof && run.IsFrozen(proof);

    private void AdvanceSave()
    {
        if (candidate == null || !candidate.Saving && candidate.Now < saveRetry) return;
        // ReplaceItem pauses the host without setting curCine. Answer the guest before his quit times out.
        if (LobbySession.SceneHolds(Game.Class.ME) || departure is { Saved:false } && guestMenus is { Count:>0 })
        {
            HoldForScene();
            return;
        }
        if (unsafeFloor)
        {
            saveRequested = fullSave = false;
            candidate.ReleaseSave();
            Log("save discarded, unsafe floor");
            return;
        }
        if (candidate.SaveExpired)
        {
            candidate.ReleaseSave();
            if (saveRetry == null) Log("save waits, unconfirmed cut");
            saveRetry = candidate.Now + SaveRetryMs;
            // The save of the way into a floor holds no floor: Continue builds it anew. Both have played on it by now.
            fullSave = true;
            return;
        }
        if (!SafeFloor || PairMode.Bound is not { LootRevision:>0 } session ||
            Game.Class.ME is not { user:{ } user, hero:not null, data:not null } game ||
            !SameLevel(game.curLevel,level) || !SameLevel(game.hero._level,level) ||
            user.mainGame == null && user.mainGameData == null) return;
        if (!candidate.PollSave(out var id,out var hash,out int bank,saveRetry == null ? LootLedger.LeaseDurationMs : SaveGlanceMs)) return;
        bool full = fullSave;
        fullSave = saveRequested = false;
        saveRetry = null;
        try
        {
            capturing = new(id,hash!);
            component = new(1,session.LootRevision,bank);
            retrying = true;
            // Re-enter the PAIR guard, GhostKing purge and local serializer scope
            // from scratch. Never call an orig delegate outside its native hook.
            bool asked = RetrySave(user,!full);
            if (!retrying && full) CompleteDeparture(session,id);
            if (retrying && asked) saveRequested = true;
            else if (retrying) { Log("save refused by the game"); RefuseDeparture(); }
        }
        catch (Exception ex) { Log("save deferred reason=" + ex.GetType().Name); }
        finally
        {
            if (saveRequested) fullSave |= full;
            retrying = false;
            capturing = null;
            component = null;
            candidate.ReleaseSave();
        }
    }

    // Native code asks Game.prepareSave before every save of a world and waits while a scene, a dialog or a popup is open.
    // A cut settles some frames after that question, or without it for a partner's departure. What it would keep of a boss
    // intro is a used-up trigger and a boss that nobody can fight. The request outlives the scene. The pickups do not wait.
    private void HoldForScene()
    {
        if (candidate!.Saving) candidate.ReleaseSave();
        // The fade between two rooms is a scene as well. Only one that stays open refuses the partner, before his own limit. At the
        // end of a fade this host stands in another room, and the guest's quit is over anyway (AdvanceDeparture).
        if (departure is { } d && candidate.Now >= d.Deadline - 3000) RefuseDeparture();
    }

    private void RefuseDeparture()
    {
        if (departure is not { Saved:false }) return;
        departure = null;
        Log("departure held");
        ModEntry.TellGuestSaveIsHeld();
    }

    // As Main.writeSave does it: the question also puts the map seen so far and the cooldowns of the gear into the world.
    private static bool RetrySave(dc.User user,bool onlyData)
    {
        if (!user.prepareSave()) return false;
        dc.tool.Save.Class.save.Invoke(user,onlyData);
        return true;
    }

    string? ILootEffects.FreezeHero(Guid cut)
    {
        if (departure is { Saved:true } or { Released:true } || failedCapture == cut || !SafeFloor || net.IsHost || PairMode.Bound is not { } pair ||
            Game.Class.ME is not { hero:{ } hero, data:{ } data } game ||
            !SameLevel(game.curLevel,level) || !SameLevel(hero._level,level)) return null;
        try
        {
            var local = NativeHero.Capture(pair.Players.Local,game);
            if (!SafeFloor) return null;
            var digest = pair.FreezeHero(cut,data.gameSeed,data.curRunId,local);
            frozenAt = candidate?.Now;
            if (departure != null) departure.Cut = cut;
            return digest;
        }
        catch (Exception ex)
        {
            Log("peer capture failed reason=" + ex.GetType().Name);
            failedCapture = cut;
            return null;
        }
    }

    internal static void RestoreBank(PairSession session,Game game,int bank)
    {
        if (current is not { ending:null } run || run.channel.Faulted || session != PairMode.Bound ||
            !session.SameWorld(run.coop) || run.net != LobbySession.NetRef)
            throw new InvalidOperationException("No accepted loot run for restore");
        var data = game.data;
        run.Project(game.hero,data,data.money,bank);
    }
}
