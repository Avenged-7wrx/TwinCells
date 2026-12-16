using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;

namespace TwinCells.Pairs;

internal static class PairNativeDrops
{
    private sealed class Active
    {
        internal IntPtr Game, FullImage;
        internal Dictionary<int,WorldDrop>? RestoreRemovals;
        internal readonly Dictionary<int,dc.Entity> Actors = new();
        internal readonly Dictionary<int,IntPtr> Offers = new();
    }
    private static readonly ConditionalWeakTable<PairSession,Active> bindings = new();

    private static dc.Entity? materializing;
    internal static bool OwnsActor(dc.Entity actor) => materializing is { } creating &&
        (ReferenceEquals(actor,creating) || actor.HashlinkPointer == creating.HashlinkPointer) ||
        PairMode.Bound is { } pair && bindings.TryGetValue(pair, out var state) &&
        state.Actors.Count != 0 && state.Actors.TryGetValue(actor.__uid, out var bound) &&
        (ReferenceEquals(actor,bound) || bound.HashlinkPointer == actor.HashlinkPointer);

    internal static void Loaded(PairSession session, Game? fullImage)
    {
        var state=bindings.GetOrCreateValue(session);
        state.Game=IntPtr.Zero;
        state.FullImage=fullImage?.HashlinkPointer ?? IntPtr.Zero;
        state.Actors.Clear(); state.Offers.Clear();
        state.RestoreRemovals=null;
        if (fullImage != null && session.LoadingDrops is { } receipts)
            foreach (var grant in receipts)
                if (grant.Actor != 0 && (grant.Taken || !session.Host))
                    (state.RestoreRemovals ??= new())[grant.Actor] = grant;
    }

    internal static void Install()
    {
        dc.Hook_User.pickDeathItem += (orig,user) => PairMode.Enabled ? null! : orig(user);
        Hook_Level.attachSpecialEquipments += (orig,level,room,rng,transition) => {
            if (!PairMode.Enabled) { orig(level,room,rng,transition); return; }
            var user = level.game.user;
            var money = user.deathMoney; var cells = user.deathCells;
            try { user.deathMoney=0; user.deathCells=0; orig(level,room,rng,transition); }
            finally { user.deathMoney=money; user.deathCells=cells; }
        };
        Hook_GoldOre.pickUp += (orig,drop,hero) => {
            var gate = LootGateway.Enter(GateEntry.Gold,drop,hero);
            if (!gate.Runs) return;
            if (gate.Route == GateRoute.PairOwned && SharedLootRun.Gate is { } run)
                run.CollectPairGold(orig,drop,hero);
            else orig(drop,hero);
            LootGateway.Exit(in gate,drop,hero);
            Took(drop);
        };
        Hook_GenericCell.pickUp += PickUpCell;
        Hook_ItemDrop.onActivate += ActivateItem;
    }

    // One gateway decision before any native effect, PAIR offer tracking or Took. In Ordinary it is a
    // single static read that returns the native route.
    internal static void PickUpCell(Hook_GenericCell.orig_pickUp orig, GenericCell drop, Hero hero)
    {
        var gate = LootGateway.Enter(GateEntry.Cell,drop,hero);
        if (!gate.Runs) return;
        orig(drop,hero);
        LootGateway.Exit(in gate,drop,hero);
        Took(drop);
    }

    internal static void ActivateItem(Hook_ItemDrop.orig_onActivate orig,ItemDrop drop,Hero hero,bool longPress)
    {
        var gate = LootGateway.Enter(GateEntry.Item,drop,hero,longPress);
        if (!gate.Runs) return;
        if (PairMode.Bound is { } pair && bindings.TryGetValue(pair,out var state) &&
            state.Actors.ContainsKey(drop.__uid)) state.Offers[drop.__uid] = drop.item.HashlinkPointer;
        orig(drop,hero,longPress);
        LootGateway.Exit(in gate,drop,hero);
        ObserveClaims();
    }

    private static void Took(dc.Entity actor, bool exchanged = false)
    {
        if (PairMode.Bound is not { } pair || !bindings.TryGetValue(pair,out var state) ||
            !state.Actors.TryGetValue(actor.__uid,out var bound) || bound.HashlinkPointer != actor.HashlinkPointer) return;
        // unregisterEntity will remove it from entities during native cleanup. A full
        // checkpoint can run first, even after the receipt has been confirmed and pruned.
        var level = actor._level;
        if (!exchanged) level.savedEntities?.remove(actor);
        pair.TookDrop(level.map.id.ToString(),actor.__uid,exchanged);
        state.Actors.Remove(actor.__uid);
        state.Offers.Remove(actor.__uid);
    }

    // Equipment selection can finish asynchronously after ItemDrop.onActivate has returned.
    internal static void ObserveClaims()
    {
        if (PairMode.Bound is not { } pair || !bindings.TryGetValue(pair,out var state)) return;
        foreach (var offer in state.Offers.ToArray())
            if (state.Actors[offer.Key] is ItemDrop item && (item.destroyed || item.item?.HashlinkPointer != offer.Value))
                Took(item, !item.destroyed && item.item?.HashlinkPointer != offer.Value);
    }

    private static bool Matches(dc.Entity actor, WorldDrop grant) => grant.Kind switch {
        DeathReward.Item => actor is ItemDrop,
        DeathReward.Money => actor is GoldOre gold && gold.value == grant.Amount,
        _ => actor is GenericCell cells && cells.value == grant.Amount
    };

    private static InventItem BossItem(string name) => InventItem.Class.fromItem.Invoke(name.AsHaxeString(),null);

    private static dc.Entity Spawn(Level level, Hero hero, WorldDrop grant)
    {
        dc.Entity actor = grant.Kind switch {
            DeathReward.Item => new ItemDrop(level,hero.cx,hero.cy,BossItem(grant.Item!),true,Ref<bool>.Null),
            DeathReward.Money => new GoldOre(level,hero.cx,hero.cy,grant.Amount,Ref<bool>.Null),
            _ => new GenericCell(level,hero.cx,hero.cy,Ref<bool>.Null,Ref<double>.Null,null) {value=grant.Amount}
        };
        var previous = materializing;
        materializing = actor;
        try { actor.init(); return actor; }
        catch { actor.destroy(); throw; }
        finally { materializing = previous; }
    }

    // The host keeps outstanding grants. Both roles discard already-paid actors in older images.
    private static void RemoveRestoredActors(Game game, Active state)
    {
        if (state.RestoreRemovals is not { } grants || state.FullImage != game.HashlinkPointer) return;
        void RemoveFrom(Level? level)
        {
            if (level?.entities is not { } entities || level.map?.id is not { } id) return;
            var levelId = id.ToString();
            for (int i=entities.length-1;i>=0;i--)
                if (entities.getDyn(i) is dc.Entity actor && grants.TryGetValue(actor.__uid,out var grant) &&
                    grant.Level == levelId && !actor.destroyed && Matches(actor,grant))
                {
                    level.savedEntities?.remove(actor);
                    actor.destroy();
                }
        }
        RemoveFrom(game.curLevel);
        if (game.subLevels is { } levels)
            for (int i=0;i<levels.length;i++) RemoveFrom(levels.getDyn(i) as Level);
        state.RestoreRemovals = null;
    }

    private static void BindGuestRewards(PairSession pair, Game game)
    {
        if (pair.CoopId is not { } world || game.user is not { } owner || game.data is not { } data)
        {
            pair.GuestRewardsReduced = null;
            return;
        }
        var gameId = game.HashlinkPointer;
        var userPointer = owner.HashlinkPointer;
        var run = data.curRunId;
        var seed = data.gameSeed;
        // HEAD adoption runs on the pair worker. Only the game thread may read or write proxies.
        pair.GuestRewardsReduced = (before,remaining) => MainThreadPump.EnqueueMainThread(() => {
            if (PairMode.Bound != pair || pair.NativeLoadFailed || pair.CoopId != world ||
                Game.Class.ME is not { } current || current.HashlinkPointer != gameId ||
                current.data is not { } live || live.curRunId != run || live.gameSeed != seed ||
                current.user is not { } user || user.HashlinkPointer != userPointer || user.userId != before.UserId ||
                user.deathMoney != before.DeathMoney || user.deathCells != before.DeathCells ||
                user.deathItem?.ToString() != before.DeathItem) return;
            user.deathItem=remaining.DeathItem?.AsHaxeString()!;
            user.deathMoney=remaining.DeathMoney;
            user.deathCells=remaining.DeathCells;
        });
    }

    internal static void Ready(Game game, Hero hero)
    {
        if (PairMode.Bound is not { } pair) return;
        if (bindings.TryGetValue(pair,out var loaded)) RemoveRestoredActors(game,loaded);
        if (!pair.Host) { BindGuestRewards(pair,game); return; }
        if (hero._level is not { } level || level.map?.id is not { } id) return;
        var state = bindings.GetOrCreateValue(pair);
        pair.RewardsChanged ??= () => MainThreadPump.EnqueueMainThreadCoalesced("pair:confirmed-rewards", () => {
            if (PairMode.Bound == pair && Game.Class.ME is { } current && current.HashlinkPointer == state.Game &&
                current.hero is { } currentHero) Ready(current,currentHero);
        });
        if (state.Game != game.HashlinkPointer)
        {
            state.Game=game.HashlinkPointer; state.Actors.Clear(); state.Offers.Clear();
        }
        ObserveClaims();
        int Materialize(WorldDrop grant)
        {
            if (grant.Actor != 0 && state.Actors.TryGetValue(grant.Actor,out var bound) && !bound.destroyed) return grant.Actor;
            dc.Entity? actor = null;
            if (grant.Actor != 0 && state.FullImage==game.HashlinkPointer)
                for (int i=0;i<level.entities.length;i++)
                    if (level.entities.getDyn(i) is dc.Entity existing && existing.__uid==grant.Actor &&
                        !existing.destroyed && Matches(existing,grant)) { actor=existing; break; }
            actor ??= Spawn(level,hero,grant);
            state.Actors[actor.__uid]=actor;
            return actor.__uid;
        }
        var original=NativeProjection.Profile(game.user);
        var remaining=pair.DeliverDrops(original,id.ToString(),Materialize);
        if (original != remaining)
        {
            game.user.deathItem=remaining.DeathItem?.AsHaxeString()!;
            game.user.deathMoney=remaining.DeathMoney; game.user.deathCells=remaining.DeathCells;
        }
    }
}
