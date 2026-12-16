using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.tool;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using Math=System.Math;

// SL5 batch 1 cost rows (project plan section 5). Native rewards are stubbed: the numbers are the managed cost
// of the wrapper, gateway and witness only. Every series is 7 batches; the median batch is reported.
public static partial class SharedLootFix1
{
    static (double Us,long Bytes,string Samples) Series(Action call,int calls)
    {
        long warm=Stopwatch.GetTimestamp();
        do { for(int i=0;i<Math.Min(calls,20000);i++)call(); } while(Stopwatch.GetElapsedTime(warm).TotalSeconds<0.5);
        var us=new double[7];long bytes=0;
        for(int n=0;n<7;n++){
            long b=GC.GetAllocatedBytesForCurrentThread(),t=Stopwatch.GetTimestamp();
            for(int i=0;i<calls;i++)call();
            us[n]=Stopwatch.GetElapsedTime(t).TotalMicroseconds/calls;
            bytes+=GC.GetAllocatedBytesForCurrentThread()-b;
        }
        string samples=string.Join(",",us.Select(v=>v.ToString("F4",System.Globalization.CultureInfo.InvariantCulture)));
        Array.Sort(us);return(us[3],bytes,samples);
    }
    static void Cost(string name,Action call,int calls)
    {
        var (us,bytes,samples)=Series(call,calls);
        Console.WriteLine(FormattableString.Invariant($"COST {name} median_ns={us*1000:F1} bytes={bytes} per_call_B={bytes/(7.0*calls):F3} calls=7x{calls} samples_us=[{samples}]"));
    }

    // C1: the three PAIR wrappers in Ordinary with a stubbed native reward. 'fresh' runs before any PAIR run exists.
    public static void GatewayOrdinaryCosts(string label)
    {
        var hero=Blank<Hero>();
        var gold=Blank<GoldOre>();var cell=Blank<GenericCell>();var drop=Blank<ItemDrop>();var item=Blank<InventItem>();
        foreach(var e in new Entity[]{gold,cell,drop}){PairNativeFixture.Set(e,level,"_level");PairNativeFixture.Set(e,++mintedUid,"__uid");}
        PairNativeFixture.Set(drop,item,"item");
        int runs=0;
        Hook_GoldOre.orig_pickUp goldNative=(_,_)=>runs++;
        Hook_GenericCell.orig_pickUp cellNative=(_,_)=>runs++;
        Hook_ItemDrop.orig_onActivate itemNative=(_,_,_)=>runs++;
        var goldWrapper=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        var cellWrapper=(Hook_GenericCell.hook_pickUp)pairHooks["Hook_GenericCell.pickUp"];
        Want(LiveRunCount()==0,"Ordinary cost needs no Shared Loot run");
        Cost($"ordinary-{label} Gold wrapper",()=>goldWrapper(goldNative,gold,hero),1000000);
        Cost($"ordinary-{label} Cell wrapper",()=>cellWrapper(cellNative,cell,hero),1000000);
        Cost($"ordinary-{label} Item wrapper",()=>PairNativeDrops.ActivateItem(itemNative,drop,hero,false),1000000);
        Console.WriteLine($"ORDINARY {label} nativeRuns={runs} modeHooks={LiveRunCount()} lines={Trace.Count}");
    }
    static int LiveRunCount()=>live.GetValue(null)==null?0:1;

    static void GatewayCosts()
    {
        // Settled frame on each role: empty floor, then 128 published actors.
        foreach(var (role,seat) in new[]{("host",server),("client",peer)}){SeatOn(seat);Cost($"frame {role} empty",SharedLootRun.Frame,100000);}
        SeatOn(server);for(int i=0;i<128;i++){var g=GoldAt(20+i%40,1);PairNativeFixture.Set(g,++mintedUid,"__uid");Init(server.Native,g);}
        PumpGame();
        foreach(var (role,seat) in new[]{("host",server),("client",peer)}){SeatOn(seat);Cost($"frame {role} 128 actors",SharedLootRun.Frame,100000);}
        // Gateway decision and witness per active pickup, stubbed native reward, local hero, host-local actors.
        Roll(server,SliceKind.Gold);
        SeatOn(server);var gem=(Gem)HostDrop(SliceKind.Gem);PairNativeFixture.Set(gem,13,"value");PairNativeFixture.Set(gem,++mintedUid,"__uid");Init(server.Native,gem);
        var cell=CellAt(9);PairNativeFixture.Set(cell,++mintedUid,"__uid");Init(server.Native,cell);server.Native.FinishCreates();
        var weapon=PublishWeapons(1).Single();
        SeatOn(server);var hostGold=Living().OfType<GoldOre>().First(g=>g.value==11);var h=Me(server);
        var goldWrapper=(Hook_GoldOre.hook_pickUp)pairHooks["Hook_GoldOre.pickUp"];
        var cellWrapper=(Hook_GenericCell.hook_pickUp)pairHooks["Hook_GenericCell.pickUp"];
        Hook_GoldOre.orig_pickUp goldNative=(_,_)=>{};
        Hook_Gem.orig_pickUp gemNative=(_,_)=>{};
        Hook_GenericCell.orig_pickUp cellNative=(_,_)=>{};
        Hook_ItemDrop.orig_onActivate openChoice=(_,_,_)=>{};
        Hook_Hero.orig_onAfterPickItem afterNative=(_,_)=>{};
        var gemHook=server.Hooks.TryGetValue("Hook_Gem.pickUp",out var gh)?(Hook_Gem.hook_pickUp)gh:null;
        var afterHook=server.Hooks.TryGetValue("Hook_Hero.onAfterPickItem",out var ah)?(Hook_Hero.hook_onAfterPickItem)ah:null;
        void Gem(){if(gemHook!=null)gemHook(gemNative,gem,h);else gemNative(gem,h);}
        void Pick(){PairNativeDrops.ActivateItem(openChoice,weapon,h,false);if(afterHook!=null)afterHook(afterNative,h,weapon.item);else afterNative(h,weapon.item);}
        // Calibration: the fixture backs every proxied field with a dictionary; one read costs this much here.
        int sink=0;IntPtr psink=IntPtr.Zero;
        Cost("fixture calibration: one proxied int field read",()=>sink+=hostGold.value,1000000);
        Cost("fixture calibration: one HashlinkPointer read",()=>psink=hostGold.HashlinkPointer,1000000);
        Cost("active host Gold eligible pickup (sparse floor)",()=>goldWrapper(goldNative,hostGold,h),100000);
        Cost("active host Gem eligible pickup",Gem,100000);
        Cost("active host Cell eligible pickup",()=>cellWrapper(cellNative,cell,h),100000);
        Cost("active host Item activation (choice opened)",()=>PairNativeDrops.ActivateItem(openChoice,weapon,h,false),100000);
        Cost("active host Item activation + completion witness",Pick,100000);
        Cost("burst gold+gem+cell+item+completion then Frame",()=>{
            goldWrapper(goldNative,hostGold,h);Gem();cellWrapper(cellNative,cell,h);Pick();SharedLootRun.Frame();},20000);
        // The client role: a guarded gem replica and an eligible replica activation.
        SeatOn(peer);var ch=Me(peer);var cGem=Living().OfType<Gem>().Single();var cItem=Replicas().Single();
        var cGemHook=peer.Hooks.TryGetValue("Hook_Gem.pickUp",out var cgh)?(Hook_Gem.hook_pickUp)cgh:null;
        Cost("active client Gem eligible pickup (guarded replica)",()=>{if(cGemHook!=null)cGemHook(gemNative,cGem,ch);else gemNative(cGem,ch);},100000);
        Cost("active client Item activation (choice opened)",()=>PairNativeDrops.ActivateItem(openChoice,cItem,ch,false),100000);
        // A near-capacity host floor (about 3,970 published of the 4,096 world entries): the same pickup must stay O(1).
        // The sender outbox holds 256 records and the world 4,096 entries: publish 30 settled batches of 128.
        for(int batch=0;batch<30;batch++){SeatOn(server);for(int i=0;i<128;i++){var g=GoldAt(30+i%50,1);PairNativeFixture.Set(g,++mintedUid,"__uid");Init(server.Native,g);}
            try{PumpGame();}catch(Exception){Console.WriteLine($"FLOOR batch={batch} hostFaulted={server.Channel.Faulted} clientFaulted={peer.Channel.Faulted} hostSettled={server.Channel.Settled} clientSettled={peer.Channel.Settled} idle={server.Channel.IdleSender}/{peer.Channel.IdleSender} trace={string.Join(" ; ",Trace.TakeLast(4))}");throw;}}
        SeatOn(server);h=Me(server);Console.WriteLine($"FLOOR host actors={Living().Length}");
        Cost($"active host Gold eligible pickup ({Living().Length}-actor floor)",()=>goldWrapper(goldNative,hostGold,h),100000);        // Native codec: the publication image (Describe -> Pack) and its materialization (Unpack).
        Stub(typeof(ArrayObj),"push",typeof(PairNativeFixture),nameof(PairNativeFixture.Push));
        InventItem Equip(int affixes,int length){
            var it=NewMockItem(PairNativeFixture.Text("TwinDaggers"),null);
            PairNativeFixture.Set(it,4,"_itemLevel");PairNativeFixture.Set(it,-1,"ammo");PairNativeFixture.Set(it,-1,"posID");
            ArrayObj List(char c){var a=Blank<ArrayObj>();for(int i=0;i<affixes;i++)Append(a,PairNativeFixture.Text(c+new string('a',length-2)+(i%10)));return a;}
            PairNativeFixture.Set(it,List('A'),"affixes");PairNativeFixture.Set(it,List('I'),"inactiveAffixes");return it;
        }
        foreach(var (name,it) in new[]{("TwinDaggers",Equip(0,6)),("worst legal 64+64x28",Equip(64,28))}){
            string image=LootEquipment.Pack(it);
            Console.WriteLine($"IMAGE {name} decoded={Convert.FromBase64String(image).Length} base64={image.Length}");
            Cost($"codec Pack {name}",()=>LootEquipment.Pack(it),2000);
            Cost($"codec Unpack {name}",()=>LootEquipment.Unpack(image,game),2000);
        }
        int receipts=Receipts().Length;
        Console.WriteLine($"ACTIVE receipts retained={receipts} (ring bound 64) hostHooks={server.Native.Hooks.Count} clientHooks={peer.Native.Hooks.Count}");
        SeatOn(peer);DrainEnd();SeatOn(server);DrainEnd();
        GatewayOrdinaryCosts("after-run");
    }
}
