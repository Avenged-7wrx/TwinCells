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

    // The normal loot slice precedes the network drain. Close the batch once,
    // while this frame still owns the live hero and the same physical writer.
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
        if (game?.hero is not { } hero || hero._level is not { } floor || !SameLevel(floor,level) ||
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
            if (!world.Valid || world.Restart != net.LootRestartGeneration || ending != null || channel.Faulted) return null;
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

    // These destructibles call the same native currency factory as shared world loot.
    // Mark just their coins and gems as local through the synchronous factory/init call.
    private void PropMoney(Hook_BreakableProp.orig_onDie orig,BreakableProp prop)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(prop); }
    private void NuggetMoney(Hook_GoldNugget.orig_onDie orig,GoldNugget nugget)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(nugget); }
    private void PileMoney(Hook_PileOfGold.orig_drop orig,PileOfGold pile,int amount,double angle)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(pile,amount,angle); }
    private void PiggyMoney(Hook_PiggyBank.orig_drop orig,PiggyBank piggy,int amount,double angle)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(piggy,amount,angle); }
    private void TorchMoney(Hook_VaniaTorch.orig_onDamage orig,VaniaTorch torch,AttackData hit)
    { using var scope=new NativeLoot.MoneyDropScope(native); orig(torch,hit); }

    internal void CollectPairGold(Hook_GoldOre.orig_pickUp orig,GoldOre drop,Hero hero)
    {
        moneyDepth++;
        try { orig(drop,hero); }
        finally { moneyDepth--; }
    }

    // Both operations have already consumed their frame budget. Share an envelope
    // only with the immediately preceding COMMIT on this same physical link and floor.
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
