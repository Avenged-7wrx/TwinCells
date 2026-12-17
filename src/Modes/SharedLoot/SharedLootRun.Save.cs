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

    internal static bool RequestSave(PairSession session, bool onlyData, out PairSharedLoot? loot, out PairLootProof? proof)
    {
        loot = null;
        proof = null;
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
        if (candidate == null) return;
        if (candidate.SaveExpired || unsafeFloor)
        {
            saveRequested = fullSave = false;
            candidate.ReleaseSave();
            Log("save discarded, unconfirmed cut");
            return;
        }
        if (!SafeFloor || PairMode.Bound is not { LootRevision:>0 } session ||
            Game.Class.ME is not { user:{ } user, hero:not null, data:not null } game ||
            !SameLevel(game.curLevel,level) || !SameLevel(game.hero._level,level) ||
            user.mainGame == null && user.mainGameData == null) return;
        if (!candidate.PollSave(out var id,out var hash,out int bank)) return;
        bool full = fullSave;
        fullSave = saveRequested = false;
        try
        {
            capturing = new(id,hash!);
            component = new(1,session.LootRevision,bank);
            retrying = true;
            // Re-enter the PAIR guard, GhostKing purge and local serializer scope
            // from scratch. Never call an orig delegate outside its native hook.
            RetrySave(user,!full);
            if (!retrying && full) CompleteDeparture(session,id);
            if (retrying) saveRequested = true;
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

    private static void RetrySave(dc.User user,bool onlyData) => dc.tool.Save.Class.save.Invoke(user,onlyData);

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
