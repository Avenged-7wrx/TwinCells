using System;
using System.IO;
using System.Linq;
using System.Reflection;
using DeadCellsMultiplayerMod;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using dc.tool;
using dc.hl.types;
using TwinCells.Pairs;

// All three constructors below stand in for the VM allocation. The shipped code chooses the
// native class, its item/value, placement, receipt, save, and pickup route.
public static partial class PairNativeFixture
{
#if !BASELINE
    static int minted;
    static bool russian;
    static string notice;
    public static bool Language(ref bool __result) { __result=russian;return false; }
    public static bool Notice(string __0) { notice=__0;return false; }

    static void CheckWaitingStatus(PlayerId a,PlayerId b)
    {
        var lobby=typeof(LobbySession);
        var status=lobby.GetMethod("HostPairWaitingText",All)?.CreateDelegate<Func<string>>();
        var beforeExit=lobby.GetMethod("NotifyPairBeforeExit",All)?.CreateDelegate<Action>();
        if(status==null || beforeExit==null)throw new Exception("host disconnect and lobby have no durable save status");
        Stub(typeof(TwinCells.UI.GameLanguage),"IsRussian",nameof(Language));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PushSystemMessage",nameof(Notice));
        var path=root+"-waiting-status";var world=Guid.NewGuid().ToString("N");
        PairMode.Request();var s=PairMode.Bind(path,new(a,b),true);s.SetWorld(world);
        var summary=new PairSummary("",0,0,0,false,DateTimeOffset.UnixEpoch.ToString("O"));
        var profile=new PersonalProfile(1,0,0,null,null,null);
        try
        {
            s.Save(new byte[]{1},summary,null,profile);
            beforeExit();
            Check(notice=="Saved locally, waiting for the partner's confirmation." && s.Store.Head==null,
                "before exit host sees EN local-save notice with unpublished checkpoint");
            PairMode.Leave();PairMode.Request();s=PairMode.Bind(path,new(a,b),true);
            russian=true;
            Check(status()=="Сохранено локально, ожидается подтверждение напарника." && s.PendingChallenge==null,
                "reopened lobby shows RU waiting status before partner readiness");
            s.Reconcile(null);
            s.ConfirmPeer(b,world,0,0,s.PendingChallenge.Value,(HeroRecord.Starter(b) with {Profile=profile}).Encode());s.Flush();
            Check(status()==null,"confirmed checkpoint clears lobby notice");
        }
        finally { russian=false;PairMode.Leave(); }
    }
    static bool Attach(dc.Entity actor,Level level)
    {
        actor._level=level; actor.__uid=++minted;level.entities.push(actor);return false;
    }
    public static bool MakeBossItem(string __0,ref InventItem __result)
    {
        if(__0!="BossBlade")throw new Exception("unexpected queued boss item");
        __result=Blank<InventItem>();return false;
    }
    public static bool NewItem(ItemDrop __instance,Level __0,InventItem __3)
    { __instance.item=__3;return Attach(__instance,__0); }
    public static bool NewGold(GoldOre __instance,Level __0,int? __3)
    { __instance.value=__3.Value;return Attach(__instance,__0); }
    public static bool NewCells(GenericCell __instance,Level __0) => Attach(__instance,__0);

    // M2 BETA1 B1: implemented by AuditIdentityDrops.cs (m2-int8). A partial method, so the m2-sl5 suites that compile
    // this file without the AuditIdentity*.cs fixtures still build; only the C3 audit case sets continueCopies.
    static partial void CheckLoadedGrantCopies(PlayerId a,PlayerId b,Game host,HeroRecord peer,PairSession s);

    static void CheckDeathRewards(PlayerId a,PlayerId b,bool continueCopies=false)
    {
        var native=typeof(PairNativeIO).Assembly.GetType("TwinCells.Pairs.PairNativeDrops");
        Properties(typeof(dc.Entity),"__uid destroyed cx cy");
        Properties(typeof(ItemDrop),"item");Properties(typeof(GoldOre),"value");Properties(typeof(GenericCell),"value");
        Properties(typeof(dc.tool.bossRush.BossRushMode),"game");
        Stub(typeof(LobbySession),"MarkInRun",nameof(Skip));
        Stub(typeof(ItemDrop).GetConstructors()[0],nameof(NewItem));
        Stub(typeof(GoldOre).GetConstructors()[0],nameof(NewGold));
        Stub(typeof(GenericCell).GetConstructors()[0],nameof(NewCells));
        foreach(var type in new[]{typeof(dc.Entity),typeof(ItemDrop),typeof(GoldOre),typeof(GenericCell)})
            if(type.GetMethod("init",All|BindingFlags.DeclaredOnly) is {} init) Stub(init,nameof(Skip));
        if(native!=null)Stub(native,"BossItem",nameof(MakeBossItem));

        var game=Player(2);LinkWorld(game);game.curLevel.entities=new ArrayObj();
        var clean=FixtureProfile(2) with {DeathItem=null,DeathMoney=0,DeathCells=0};
        var award=FixtureProfile(5) with {DeathItem="BossBlade",DeathMoney=37,DeathCells=12};
        NativeProjection.ApplyProfile(game.user,clean);
        var other=Player(5);NativeProjection.ApplyProfile(other.user,award);
        game.data.maxKillCount=-1;other.data.maxKillCount=8;
        if(continueCopies){game.hero.focused=null;game.hero.lastHitHero=null;}
        var local=NativeHero.Capture(a,game);var partner=NativeHero.Capture(b,other);
        var path=root+"-owner-drops";var world=Guid.NewGuid().ToString("N");
        var summary=new PairSummary("PrisonCourtyard",17,4,0,false,DateTimeOffset.UnixEpoch.ToString("O"));
        PairMode.Request();var session=PairMode.Bind(path,new(a,b),true);session.SetWorld(world);
        void Publish(HeroRecord own,HeroRecord peer)
        {
            session.Save(new byte[]{1},summary,own);
            session.ConfirmPeer(session.Players.Peer,world,4,17,session.PendingChallenge.Value,peer.Encode());
            session.Flush();
        }
        try
        {
            Publish(local,partner);session.Reconcile(session.Revision);
            var rush=Blank<dc.tool.bossRush.BossRushMode>();rush.game=game;
            var generation=typeof(PairNativeIO).Assembly.GetType("TwinCells.Pairs.PairWorldGeneration");
            var predicate=generation?.GetMethod("BossTreasure",All)?.CreateDelegate<dc.tool.bossRush.Hook_BossRushMode.hook_shouldHaveLegMultiTreasure>();
            bool treasure=predicate==null ? game.data.maxKillCount>=0 : predicate(mode=>mode.game.data.maxKillCount>=0,rush);
            Console.WriteLine((treasure?"PASS":"FAIL")+" Boss Rush world treasure with A streak=-1 and B streak=8");
            var scoped=generation?.GetNestedType("DisplaySeed",All)?.GetConstructors(All).Single();
            int seedA=0,seedB=0;
            void Seed(dc.User u,Action sample) { using var scope=(IDisposable)scoped?.Invoke(new object[]{u}); sample(); }
            Seed(game.user,()=>seedA=game.user.userId);Seed(other.user,()=>seedB=other.user.userId);
            Console.WriteLine((seedA==seedB?"PASS":"FAIL")+" same pair display seed for two different native user IDs");
            var ready=typeof(ModEntry).GetMethod("MarkReadyHero",All);
            var entry=Blank<ModEntry>();
            void Ready() => ready.Invoke(entry,new object[]{game,game.hero});
            Ready();Ready();
            Check(minted==3,"host ready spawned B's boss item, gold and cells exactly once");
            Check(seedA==seedB && game.user.userId==clean.UserId && other.user.userId==award.UserId,"pair display seed is scoped to the shared object generator");
            Check(treasure && game.data.maxKillCount==-1,"Boss Rush uses shared best streak and restores A's own streak");
            var item=(ItemDrop)game.curLevel.entities.getDyn(0);
            var gold=(GoldOre)game.curLevel.entities.getDyn(1);var cells=(GenericCell)game.curLevel.entities.getDyn(2);
            Check(gold.value==37 && cells.value==12,"both native currency actors carry B's amount at spawn");
            if(continueCopies)
            {
                CheckLoadedGrantCopies(a,b,game,partner,session);
                return;
            }
            var activate=native.GetMethod("ActivateItem",All).CreateDelegate<Hook_ItemDrop.hook_onActivate>();
            activate((d,h,lp)=>{if(h!=game.hero)throw new Exception("claimant");d.destroyed=true;},item,game.hero,false);
            Publish(local,partner);var revision=session.Store.Head;
            var remaining=HeroRecord.Read(revision.Files[b.HeroFile],b);
            Check(remaining.Profile==(award with {DeathItem=null,DeathMoney=0,DeathCells=0}),
                "fresh peer capture cannot resurrect the three spawned owner grants");
            PairMode.Leave();PairMode.Request();session=PairMode.Bind(path,new(b,a),true);session.Reconcile(revision.Hash);
            NativeProjection.ApplyProfile(game.user,remaining.Profile);
            native.GetMethod("Loaded",All).Invoke(null,new object[]{session,game});
            Ready();
            Check(minted==3,"BA full world rebinds the two unclaimed currency actors and preserves A's item claim");
            game=Player(5);LinkWorld(game);game.curLevel.entities=new ArrayObj();NativeProjection.ApplyProfile(game.user,remaining.Profile);
            Ready();Ready();
            Check(minted==5 && game.curLevel.entities.length==2 && game.curLevel.entities.getDyn(0) is GoldOre &&
                game.curLevel.entities.getDyn(1) is GenericCell,"BA data-only world reconstructs exactly the two outstanding actors");
        }
        finally { PairMode.Leave(); }
    }
#endif
}
