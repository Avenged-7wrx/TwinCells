using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;
using Level=dc.pr.Level;

public static partial class SharedLootFix1
{
    static readonly HlFunc<InventItem,dc.String,int?> equipmentFactory=NewMockItem;
    static InventItem NewMockItem(dc.String name,int? unused)
    {
        bool gem=PairNativeFixture.Get<string>(name,"text")?.EndsWith("Gem")==true;
        var item=Blank<InventItem>();PairNativeFixture.Set<InventItemKind>(item,gem ? Blank<InventItemKind.PreciousLoot>() : Blank<InventItemKind.Weapon>(),"kind");
        PairNativeFixture.Set(item,name,"kindText");
        return item;
    }
    public static bool FloorItemFactory(ref HlFunc<InventItem,dc.String,int?> __result){__result=equipmentFactory;return false;}
    public static bool ItemKindText(InventItem __instance,ref dc.String __result){__result=PairNativeFixture.Get<dc.String>(__instance,"kindText");return false;}
    public static bool GemAtCtor(Gem __instance,Level __0,int __1,int __2,int __3)
    {
        PairNativeFixture.Set(__instance,__0,"_level");PairNativeFixture.Set(__instance,__1,"cx");PairNativeFixture.Set(__instance,__2,"cy");
        PairNativeFixture.Set(__instance,__3,"value");Append(floor,__instance);return false;
    }
    public static bool ItemAtCtor(ItemDrop __instance,Level __0,int __1,int __2,InventItem __3,bool __4)
    {
        PairNativeFixture.Set(__instance,__0,"_level");PairNativeFixture.Set(__instance,__1,"cx");PairNativeFixture.Set(__instance,__2,"cy");
        PairNativeFixture.Set(__instance,__3,"item");PairNativeFixture.Set(__instance,__4,"isNew");Append(floor,__instance);return false;
    }
    static Entity HostDrop(SliceKind kind){
        if(kind==SliceKind.Gold)return GoldAt(4,11);
        if(kind==SliceKind.Cell)return CellAt(4);
        if(kind==SliceKind.Gem){var gem=Blank<Gem>();GemAtCtor(gem,level,4,5,11);return gem;}
        var item=NewMockItem(PairNativeFixture.Text("TwinDaggers"),null);
        PairNativeFixture.Set(item,4,"_itemLevel");PairNativeFixture.Set(item,-1,"ammo");PairNativeFixture.Set(item,-1,"posID");
        PairNativeFixture.Set(item,Blank<ArrayObj>(),"affixes");PairNativeFixture.Set(item,Blank<ArrayObj>(),"inactiveAffixes");
        var drop=Blank<ItemDrop>();ItemAtCtor(drop,level,4,5,item,true);return drop;
    }
    static void ConfigureDropActors()
    {
        Stub(typeof(ArrayObj),"push",typeof(PairNativeFixture),nameof(PairNativeFixture.PushBacked));
        Props(typeof(Gem),"value fromCombo");Props(typeof(Game),"data");Props(typeof(GameData),"itemPermaId");
        Props(typeof(InventItem),"_itemLevel ammo posID pairedItem altItem affixes inactiveAffixes permanentId");
        Stub(typeof(HaxeProxyBase),"ToString",typeof(PairNativeFixture),nameof(PairNativeFixture.ShowText));
        Stub(typeof(InventItem),"getItemKind",typeof(SharedLootFix1),nameof(ItemKindText));
        Stub(typeof(InventItem),"get_Class",typeof(PairNativeFixture),nameof(PairNativeFixture.ItemClass));
        Stub(typeof(_InventItem),"get_fromItem",typeof(SharedLootFix1),nameof(FloorItemFactory));
        Stub(typeof(GameData),"getNextItemPermanentId",typeof(PairNativeFixture),nameof(PairNativeFixture.Perma));
        PairNativeFixture.Set(game,Blank<GameData>(),"data");
        foreach(var type in new[]{typeof(Gem),typeof(ItemDrop),typeof(ArrayObj)}){
            var ctor=type.GetConstructors().Single(c=>c.GetParameters().Length==(type==typeof(Gem)?5:type==typeof(ItemDrop)?6:0));
            var hook=type==typeof(Gem)?new HarmonyMethod(typeof(SharedLootFix1),nameof(GemAtCtor)):
                type==typeof(ItemDrop)?new HarmonyMethod(typeof(SharedLootFix1),nameof(ItemAtCtor)):
                new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Skip));
            Hooks.Patch(ctor,prefix:hook);
        }
        if(AccessTools.DeclaredMethod(typeof(ItemDrop),"init") is {} overrideInit)
            Hooks.Patch(overrideInit,prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Skip)));
    }

    static void DropCostMatrix(NetNode host,NetNode client)
    {
        ConfigureDropActors();
        var init=AccessTools.Method(typeof(NativeLoot),"Init").CreateDelegate<Action<NativeLoot,Hook_Entity.orig_init,Entity>>();
        var initDrop=AccessTools.Method(typeof(NativeLoot),"InitDrop").CreateDelegate<Action<NativeLoot,Hook_ItemDrop.orig_init,ItemDrop>>();
        Hook_Entity.orig_init empty=_=>{};Hook_ItemDrop.orig_init emptyDrop=_=>{};
        var kinds=new[]{SliceKind.Gold,SliceKind.Gem,SliceKind.Cell,SliceKind.Equipment};
        const int n=256;var groups=kinds.Select(_=>new List<(double h,double c,double hb,double cb)>()).ToArray();
        for(int batch=0;batch<8;batch++)for(int k=0;k<4;k++){
            int i=(batch+k)%4;var kind=kinds[i];var h=Open(host);
            var physical=Enumerable.Range(0,n).Select(_=>HostDrop(kind)).ToArray();
            var hostCost=Once(()=>{
                foreach(var e in physical){
                    if(e is ItemDrop d)initDrop(h.Native,emptyDrop,d);else init(h.Native,empty,e);
                    if(kind==SliceKind.Cell)h.Native.FinishCreates();
                    h.Channel.Flush();
                }
            });
            var wire=Sent.Where(s=>s.StartsWith("LOOT_SPAWN|")).ToArray();
            Want(!h.Channel.Faulted&&wire.Length==n,"managed host "+kind+" "+string.Join(",",Trace.TakeLast(2)));
            EndRow();var c=Open(client);
            var clientCost=Once(()=>{foreach(var line in wire)c.Channel.Receive(c.Link,1,line);});
            Want(!c.Channel.Faulted&&Living().Length==n,"managed client "+kind+" "+string.Join(",",Trace.TakeLast(2)));
            if(batch!=0)groups[i].Add((hostCost.us/n,clientCost.us/n,(double)hostCost.bytes/n,(double)clientCost.bytes/n));
            EndRow();
        }
        for(int i=0;i<4;i++){
            var g=groups[i];
            double Median(Func<(double h,double c,double hb,double cb),double> f)=>g.Select(f).OrderBy(n=>n).ElementAt(3);
            Console.WriteLine(FormattableString.Invariant($"VERIFIED full managed {kinds[i]} 7x256 host_us={Median(x=>x.h):F2} client_us={Median(x=>x.c):F2} host_B={Median(x=>x.hb):F1} client_B={Median(x=>x.cb):F1}"));
        }
    }
}
