using System;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using dc.tool;
using TwinCells.Pairs;
using DeadCellsMultiplayerMod;

public static partial class PairNativeFixture
{
    static bool paidCheckpoint;
    static void AuditC3Paid() { paidCheckpoint=true; AuditC3(); }

    static void AuditC3()
    {
        CheckDeathRewards(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid()),true);
    }

    public static bool DestroyCopy(dc.Entity __instance) { __instance.destroyed=true; return false; }

    static T PickupHandler<T>(Type original) where T:Delegate
    {
        var closure=typeof(PairNativeDrops).GetNestedTypes(All)
            .SelectMany(t=>t.GetMethods(All|BindingFlags.DeclaredOnly))
            .Single(m=>m.GetParameters().FirstOrDefault()?.ParameterType==original);
        return closure.CreateDelegate<T>(closure.DeclaringType.GetField("<>9",All).GetValue(null));
    }

    static partial void CheckLoadedGrantCopies(PlayerId a, PlayerId b, Game host, HeroRecord peer, PairSession s)
    {
        foreach(var type in new[]{typeof(dc.Entity),typeof(ItemDrop),typeof(GoldOre),typeof(GenericCell)})
            if(type.GetMethod("destroy",All|BindingFlags.DeclaredOnly) is {} destroy) Stub(destroy,nameof(DestroyCopy));
        var level=host.curLevel;
        var ordinary=Blank<GoldOre>();ordinary.value=37;Attach(ordinary,level);
        // Level.serialize writes savedEntities. The native reload rebuilds the active entity list.
        var saved=new dc.hl.types.ArrayObj();
        for (int i=0;i<level.entities.length;i++) saved.push(level.entities.getDyn(i));
        Set(level,saved,"savedEntities");
        var pickGold=PickupHandler<Hook_GoldOre.hook_pickUp>(typeof(Hook_GoldOre.orig_pickUp));
        var paid=(GoldOre)level.entities.getDyn(1);
        var exchanged=(ItemDrop)level.entities.getDyn(0);
        if (paidCheckpoint)
        {
            int wallet=0;
            pickGold((d,h)=>wallet+=d.value,paid,host.hero);
            Check(wallet==37 && level.entities.length==4 && saved.length==3,
                "collection excludes only the paid actor from a checkpoint before entity cleanup");
            var replacement=Blank<InventItem>();replacement.permanentId=707;
            PairNativeDrops.ActivateItem((d,h,lp)=>d.item=replacement,exchanged,host.hero,false);
            Check(saved.length==3,"ordinary exchanged equipment stays in the saved list");
            // Recreate the saved list of an older Alpha3 world that already contained this paid UID.
            saved.push(paid);
        }
        nativeGame=host;
        var put=typeof(PairNativeIO).GetMethod("Put",All).CreateDelegate<Hook__File.hook_saveBytes>();
        PairNativeIO.Save((u,data)=>put((_,__)=>throw new Exception("escaped pair write"),Text(s.Prefix+PairStore.World),Blob(NativeFile(u,data))),host.user,false);
        s.ConfirmPeer(b,s.CoopId,4,17,s.PendingChallenge.Value,peer.Encode());s.Flush();
        var revision=s.Store.Head;
        var grants=revision.Manifest.Drops.Where(x=>x.Actor!=0).Select(x=>x.Actor).ToHashSet();
        Check(grants.Count==(paidCheckpoint?2:3),"checkpoint binds the remaining native UIDs");
        if (paidCheckpoint) Check(revision.Manifest.Drops.Any(g=>g.Actor==paid.__uid && g.Taken),
            "old full image carries the paid gold and its taken receipt");
        string path=root+"-owner-drops";
        // M2 BETA1 B1: m2-sl5 made the cell pickup hook the named PairNativeDrops.PickUpCell (its loot gateway entry);
        // the gold pickup is still the Install lambda.
        Hook_GenericCell.hook_pickUp pickCells=PairNativeDrops.PickUpCell;
        var payouts=new int[4];
        for(int pass=0;pass<payouts.Length;pass++)
        {
            bool isHost=pass>=2;
            PairMode.Leave(); PairMode.Request();
            s=PairMode.Bind(path,pass==1 || pass==2?new(a,b):new(b,a),isHost);
            s.Reconcile(revision.Hash); s.BeginContinue();
            var get=typeof(PairNativeIO).GetMethod("Get",All).CreateDelegate<Hook__File.hook_getBytes>();
            var bytes=get(_=>throw new Exception("escaped pair read"),Text(s.Prefix+PairStore.World));
            Check(NativeHero.CopyBytes(bytes,PairStore.WorldLimit).SequenceEqual(revision.Files[PairStore.World]),
                "Continue reads the identical published full image");
            var user=PairNativeIO.ReadSave(body=>{
                var loaded=ParseFile(body,true);
                var l=loaded.mainGame.curLevel;
                l.entities=Get<dc.hl.types.ArrayObj>(l,"savedEntities");
                return loaded;
            },bytes);
            var game=user.mainGame;
            var actors=Enumerable.Range(0,game.curLevel.entities.length)
                .Select(i=>(dc.Entity)game.curLevel.entities.getDyn(i)).ToArray();
            Check(actors.Count(x=>grants.Contains(x.__uid))==grants.Count,"all grant UIDs survived serialization");
            var ready=typeof(ModEntry).GetMethod("MarkReadyHero",All);
            ready.Invoke(Blank<ModEntry>(),new object[]{game,game.hero});
            var count=actors.Count(x=>grants.Contains(x.__uid) && !x.destroyed);
            Console.WriteLine($"OBS Continue pass={pass+1} host={isHost} collectible-grants={count} ordinary={actors.Count(x=>x.__uid==ordinary.__uid && !x.destroyed)}");
            Check(!actors.Single(x=>x.__uid==ordinary.__uid).destroyed,"ordinary same-value drop survives");
            if (paidCheckpoint)
            {
                Check(actors.Single(x=>x.__uid==paid.__uid).destroyed,"paid actor retired before pickup");
                var swap=actors.OfType<ItemDrop>().Single(x=>x.__uid==exchanged.__uid);
                Check(!swap.destroyed && swap.item.permanentId==707,"ordinary exchange on the same actor survives");
            }
            int items=0,gold=0,cells=0;
            foreach(var actor in actors.Where(x=>grants.Contains(x.__uid) && !x.destroyed))
                if(actor is ItemDrop item)
                    PairNativeDrops.ActivateItem((d,h,lp)=>{items++;d.destroyed=true;},item,game.hero,false);
                else if(actor is GoldOre money)
                    pickGold((d,h)=>{gold+=d.value;d.destroyed=true;},money,game.hero);
                else if(actor is GenericCell cell)
                    pickCells((d,h)=>{cells+=d.value;d.destroyed=true;},cell,game.hero);
            Console.WriteLine($"PAYOUT pass={pass+1} items={items} gold={gold} cells={cells}");
            payouts[pass]=items+gold+cells;
        }
        int outstanding=paidCheckpoint?12:50;
        Check(payouts.SequenceEqual(new[]{0,0,outstanding,outstanding}),"both owner assignments pay only the outstanding grants on the host");
    }
}
