using DeadCellsMultiplayerMod;
using dc.en;
using dc.en.loot;
using dc.en.inter;
using dc.tool.atk;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;

namespace TwinCells.Modes.SharedLoot;

internal sealed partial class SharedLootRun
{
    private int moneyDepth;

    // EarlyDrain runs before SharedLootRun.Frame. The regular frame can drain afterwards if unclaimed.
    // Close each nonempty batch once on the same live link, whichever path handled it.
    internal static void FinishReceive()
    {
        if (current is not { ending: null, connection: { } link } run || !run.net.IsHost ||
            link != run.net.LootLink || link.LootOff || !run.native.Enabled) return;
        try { run.channel.FinishReceive(); }
        catch (Exception ex) { run.Fail(ex); }
    }

    int? ILootEffects.OpeningMoney()
    {
        var game = Game.Class.ME;
        return game?.hero?._level is { } floor && floor.HashlinkPointer == game.curLevel?.HashlinkPointer
            ? game.data?.money : null;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    bool ILootEffects.ProjectMoney(int bank)
    {
        var game = Game.Class.ME;
        // The loot world is the room of the host. A guest alone in another one has the same bank.
        if (game?.hero is not { } hero || hero._level is not { } floor || !SameLevel(floor,net.IsHost || !native.PartnerAway ? level : game.curLevel) ||
            game.data is not { } data) return false;
        int previous = data.money;
        if (previous != bank) Project(hero,data,previous,bank);
        return true;
    }

    private void Project(Hero hero,GameData data,int previous,int bank)
    {
        moneyDepth++;
        try
        {
            data.money = bank;
            hero.hudSetMoney(bank);
            if (previous != bank && ModEntry.Instance != null)
                Log(FormattableString.Invariant($"wallet repair native={previous} bank={bank}"));
        }
        finally { moneyDepth--; }
    }

    // Only the two typed outer money hooks own unsolicited native deltas. Absolute
    // projections assign GameData.money directly. A granted pickup owns its own witness.
    private GameData? MoneySource(Hero hero)
    {
        if (moneyDepth != 0 || permission.HasValue || choiceContext != null || ending != null ||
            channel.Faulted || net.RestartPending || !TryLocal(hero,out var game) ||
            hero._level is not { } floor || game!.curLevel?.HashlinkPointer != floor.HashlinkPointer) return null;
        if (level?.HashlinkPointer != floor.HashlinkPointer)
        {
            // Hero callbacks can precede CSF publication on a normal floor change. Keep
            // that attempt's journal during the gap. A replacement attempt needs its opening hero.
            SyncWorld();
            if (ending != null || channel.Faulted) return null;
            // A guest who is alone here before his first ticket has a journal already (SyncRooms).
            if ((!world.Valid || world.Restart != net.LootRestartGeneration) &&
                !(native.PartnerAway && !net.IsHost && channel.Runs(net.LootRestartGeneration))) return null;
        }
        return game.data;
    }

    private void AddMoney(Hook_Hero.orig_addMoney orig,Hero hero,int amount,Ref<bool> flag)
    {
        var data = MoneySource(hero);
        if (data == null) { orig(hero,amount,flag); return; }
        int before = data.money;
        moneyDepth++;
        try { orig(hero,amount,flag); }
        catch { channel.Fault("native-money-unknown"); throw; }
        finally { moneyDepth--; }
        channel.ObserveMoney((long)data.money-before);
    }

    private void SubtractMoney(Hook_Hero.orig_substractMoney orig,Hero hero,int amount,Ref<bool> flag)
    {
        var data = MoneySource(hero);
        if (data == null) { orig(hero,amount,flag); return; }
        int before = data.money;
        moneyDepth++;
        try { orig(hero,amount,flag); }
        catch { channel.Fault("native-money-unknown"); throw; }
        finally { moneyDepth--; }
        channel.ObserveMoney((long)data.money-before);
    }

    // Level.generateBreakableProps #2333 gives every prop the value 0. A coin would belong to the player who broke it.
    private void PropMoney(Hook_BreakableProp.orig_onDie orig,BreakableProp prop)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(prop); }
    // Both PCs have these. One copy pays into the one bank, the other one goes (NativeLoot.Fixtures.cs).
    private void NuggetMoney(Hook_GoldNugget.orig_onDie orig,GoldNugget nugget)
    { using var source=Breaks(nugget,LootFixture.Nugget); orig(nugget); }
    private void PileMoney(Hook_PileOfGold.orig_drop orig,PileOfGold pile,int amount,double angle)
    { using var source=Breaks(pile,LootFixture.Pile); orig(pile,amount,angle); }
    private SharedSource Breaks(dc.Entity fixture,char kind) =>
        ending != null || channel.Faulted || candidate == null ? default : native.Breaks(fixture,kind);

    // A piggy bank gives back only what the player has put into his own copy.
    private void PiggyMoney(Hook_PiggyBank.orig_drop orig,PiggyBank piggy,int amount,double angle)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(piggy,amount,angle); }
    // The candles of Richter's castle hold hearts, food and his weapons, never money. Each player breaks his own.
    private void TorchLoot(Hook_VaniaTorch.orig_onDamage orig,VaniaTorch torch,AttackData hit)
    { using var source=new SharedSource(native,NativeLoot.LocalOnly); orig(torch,hit); }

    // Selling the item of an altar or a timed pedestal pays its coins the same way. The scope must not cover the whole
    // source: the same call also takes the item, and the weapon it replaces is still offered to both players.
    private void AltarSale(Hook_ItemAltar.orig_onActivate orig,ItemAltar altar,Hero by,bool longPress)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(altar,by,longPress); }
    private void LegendarySale(Hook_LegendaryAltar.orig_onActivate orig,LegendaryAltar altar,Hero by,bool longPress)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(altar,by,longPress); }
    private void TimedSale(Hook_TimedItem.orig_onActivate orig,TimedItem pedestal,Hero by,bool longPress)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(pedestal,by,longPress); }

    // These fixtures are not synchronized: each player opens or breaks his own copy and gets his own reward (Ordinary
    // rules, DECISIONS O8). Without the mark the guest would wait for a host copy that never comes. Money is the exception,
    // it goes into the one bank once: a wall with a gem breaks for both, and a cursed chest keeps everything but its gems.
    private void CursedReward(Hook_CursedChest.orig_onCooldownEnd orig,CursedChest chest,dc.String key,int subIndex)
    { using var source=new SharedSource(native,NativeLoot.CursedSource(chest)); orig(chest,key,subIndex); }
    private void BossRushReward(Hook_BossRushChest.orig_onCooldownEnd orig,BossRushChest chest,dc.String key,int subIndex)
    { using var source=new SharedSource(native,NativeLoot.LocalOnly); orig(chest,key,subIndex); }
    private void WallReward(Hook_HiddenBlock.orig_onDie orig,HiddenBlock block)
    { using var source=Wall(block,block.item,LootFixture.Wall); orig(block); }
    private void GroundReward(Hook_HiddenGroundBlock.orig_onDie orig,HiddenGroundBlock block)
    { using var source=Wall(block,block.item,LootFixture.Ground); orig(block); }
    private SharedSource Wall(dc.Entity block,InventItem? item,char kind) => LootEquipment.IsTreasure(item)
        ? Breaks(block,kind) : new(native,NativeLoot.LocalOnly);
    private void ShrineReward(Hook_CellShrine.orig_fixedUpdate orig,CellShrine shrine)
    { using var source=new SharedSource(native,NativeLoot.LocalOnly); orig(shrine); }

    // A wallet sent during early receive also counts against the frame budget.
    // Reuse the scope only for the preceding COMMIT on the same link and floor.
    private void WriteWallet(string scope,LootWallet wallet)
    {
        if (ending != null || connection == null) return;
        const string commit = "LOOT_COMMIT|";
        var prior = singlePacket.AsSpan();
        bool inCommit = prior.StartsWith(commit,StringComparison.Ordinal) && prior[commit.Length..].StartsWith(scope,StringComparison.Ordinal) &&
            prior.Length > commit.Length + scope.Length && prior[commit.Length+scope.Length] == ':';
        var suffix = new LootWalletSuffix(scope,wallet,inCommit);
        if (packet.Length == 0 && (singlePacket?.Length ?? 0) + suffix.Capacity <= LootWire.LineBytes)
        {
            _ = net.SendLootPacket(connection,singlePacket ?? "",suffix);
            singlePacket = null;
        }
        else Send(wallet.Encode(scope,"\n"));
    }

    private void RetireAttempt()
    {
        channel.RetireAttempt();
        native.DiscardChildren();
        permission = null;
        choiceContext = null;
    }
}
