using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HaxeProxy.Runtime;
using dc.hl.types;
using dc.pr;
using dc.tool;
using TwinCells.Pairs;
using String = dc.String;

// SL5 batch 1 controls C3/C4 (project plan section 4). Prints a transcript of the PAIR inventory restore order
// and of the shared-loot equipment image for a fixed set of graphs. Test-ItemRoots.ps1 runs it against two builds and
// compares the transcripts byte for byte; the round-trip checks run on each build.
public static partial class PairNativeFixture
{
    static readonly HlFunc<InventItem,String,int?> itemFactory=FactoryItem;
    static InventItem FactoryItem(String name,int? _)
    {
        var item=Blank<InventItem>();Set(item,Blank<InventItemKind.Weapon>(),"kind");Set(item,name,"kindText");return item;
    }
    public static bool ItemFactory(ref HlFunc<InventItem,String,int?> __result){__result=itemFactory;return false;}
    public static bool KindText(InventItem __instance,ref String __result){__result=Get<String>(__instance,"kindText");return false;}
    public static bool NoAffixes(ref bool __result){__result=false;return false;}

    static InventItem Node(string kind,int level,int ammo,int slot,int active=0,int inactive=0,int affixLength=6)
    {
        var item=FactoryItem(Text(kind),null);
        item._itemLevel=level;item.ammo=ammo;item.posID=slot;
        ArrayObj List(int n,char c){var a=Blank<ArrayObj>();int k=0;for(int i=0;i<n;i++)Push(a,Text(c+new string('a',affixLength-2)+(i%10)),ref k);return a;}
        Set(item,List(active,'A'),"affixes");Set(item,List(inactive,'I'),"inactiveAffixes");
        return item;
    }
    static string Describe(InventItem x)=>$"{Get<String>(x,"kindText")?.ToString()}/{x._itemLevel}/{x.ammo}/{x.posID}/{Get<ArrayObj>(x,"affixes")?.length}/{Get<ArrayObj>(x,"inactiveAffixes")?.length}";
    static List<InventItem> Reach(InventItem root)
    {
        var list=new List<InventItem>{root};
        for(int i=0;i<list.Count;i++)foreach(var n in new[]{list[i].pairedItem,list[i].altItem})
            if(n!=null&&!list.Any(x=>ReferenceEquals(x,n)))list.Add(n);
        return list;
    }

    public static void ItemRootsTranscript()
    {
        Install();
        Properties(typeof(InventItem),"kind affixes inactiveAffixes overridedMoneyValue");
        Stub(typeof(InventItem),"getItemKind",nameof(KindText));Stub(typeof(InventItem),"hasAffix",nameof(NoAffixes));
        Stub(typeof(dc.tool._InventItem),"get_fromItem",nameof(ItemFactory));
        var game=Blank<Game>();var data=Blank<GameData>();game.data=data;data.itemPermaId=100;
        var codec=typeof(NativeHero).Assembly.GetType("TwinCells.Modes.SharedLoot.LootEquipment",true);
        var pack=codec.GetMethod("Pack",All);var unpack=codec.GetMethod("Unpack",All);
        int failures=0;
        void Line(string s)=>Console.WriteLine(s);
        void Need(bool ok,string what){if(!ok){failures++;Line("FAIL "+what);}else Line("PASS "+what);}

        // C3: PAIR restore order of fresh permanent ids for ordered roots with cross-root paired/alternate links.
        var a=Node("A",1,-1,0);var b=Node("B",2,-1,1);var c=Node("C",3,5,2);var d=Node("D",4,-1,-1);var e=Node("E",5,-1,-1);
        a.pairedItem=b;b.altItem=d;c.altItem=a;d.pairedItem=e;e.altItem=c;
        var inventory=Blank<Inventory>();inventory.items=new ArrayObj();inventory.nbWeapons=2;inventory.nbActives=1;
        foreach(var r in new[]{a,c,b})inventory.items.push(r);
        var saved=NativeHero.Pack(inventory);
        Line("C3 PACK roots="+saved.Roots+" bytes="+Convert.ToHexString(saved.Hxbit));
        var restore=typeof(NativeHero).GetMethod("Unpack",All);
        var restored=(Inventory)restore.Invoke(null,new object[]{saved,data});
        var walk=new List<InventItem>();var queue=new Queue<InventItem>();
        for(int i=0;i<restored.items.length;i++)queue.Enqueue((InventItem)restored.items.getDyn(i));
        while(queue.TryDequeue(out var n)){if(walk.Any(x=>ReferenceEquals(x,n)))continue;walk.Add(n);if(n.pairedItem!=null)queue.Enqueue(n.pairedItem);if(n.altItem!=null)queue.Enqueue(n.altItem);}
        Line("C3 RESTORE "+string.Join(" ",walk.Select(n=>$"{n.posID}:{n._itemLevel}:{n.ammo}:perma={n.permanentId}")));
        var again=NativeHero.Pack(restored);
        Need(again.Hxbit.SequenceEqual(saved.Hxbit)&&walk.Select(n=>n.permanentId).SequenceEqual(walk.Select((_,i)=>101+i)),
            "C3 PAIR image re-packs identically and fresh ids follow the walk order");

        // C4: shared-loot equipment images and their round trip.
        var cases=new List<(string Name,InventItem Root)>();
        cases.Add(("TwinDaggers",Node("TwinDaggers",4,-1,-1)));
        {var x=Node("Bow",3,12,1);var y=Node("Quiver",3,-1,2);x.pairedItem=y;x.altItem=y;y.pairedItem=x;cases.Add(("PairAltCycle",x));}
        {var n=Enumerable.Range(0,8).Select(i=>Node("Graph"+i,i,-1,i%3-1,i,8-i)).ToArray();
         for(int i=0;i<8;i++){if(i+1<8)n[i].pairedItem=n[i+1];if(i>=2)n[i].altItem=n[i-2];}
         cases.Add(("EightNodes",n[0]));}
        cases.Add(("Affixes64x64",Node("Affixed",9,-1,-1,64,64)));
        cases.Add(("Largest",Node("Largest",9,-1,-1,64,64,28)));
        cases.Add(("TooLarge",Node("TooLarge",9,-1,-1,64,64,29)));
        {var n=Enumerable.Range(0,9).Select(i=>Node("Nine"+i,i,-1,-1)).ToArray();for(int i=0;i<8;i++)n[i].pairedItem=n[i+1];cases.Add(("NineNodes",n[0]));}
        foreach(var (name,root) in cases){
            string image;
            try{image=(string)pack.Invoke(null,new object[]{root});}
            catch(TargetInvocationException ex){Line($"C4 PACK {name} throws {ex.InnerException.GetType().Name} {ex.InnerException.Message}");continue;}
            int bytes=Convert.FromBase64String(image).Length;
            Line($"C4 PACK {name} decoded={bytes} image={image}");
            var copy=(InventItem)unpack.Invoke(null,new object[]{image,game});
            var src=Reach(root);var dst=Reach(copy);
            bool same=src.Count==dst.Count&&src.Zip(dst).All(p=>Describe(p.First)==Describe(p.Second)&&
                Enumerable.Range(0,Get<ArrayObj>(p.First,"affixes").length).All(i=>Get<ArrayObj>(p.First,"affixes").getDyn(i).ToString()==Get<ArrayObj>(p.Second,"affixes").getDyn(i).ToString())&&
                src.FindIndex(x=>ReferenceEquals(x,p.First.pairedItem))==dst.FindIndex(x=>ReferenceEquals(x,p.Second.pairedItem))&&
                src.FindIndex(x=>ReferenceEquals(x,p.First.altItem))==dst.FindIndex(x=>ReferenceEquals(x,p.Second.altItem)));
            var ids=dst.Select(x=>x.permanentId).ToArray();
            bool fresh=ids.Distinct().Count()==ids.Length&&ids.All(id=>id>100)&&dst.All(x=>Get<int?>(x,"overridedMoneyValue")==null);
            Line($"C4 ROUND {name} nodes={dst.Count} fields={same} fresh={fresh} ids={string.Join(",",ids)} "+string.Join(" ",dst.Select(Describe)));
            Need(same&&fresh,$"C4 {name} kind/level/ammo/slot/affixes/links round trip with fresh unique ids");
            // Equip, PAIR save and restore: the PAIR codec keeps slots, level, ammo and the alias graph.
            var held=Blank<Inventory>();held.items=new ArrayObj();held.items.push(copy);
            var back=(Inventory)restore.Invoke(null,new object[]{NativeHero.Pack(held),data});
            var after=Reach((InventItem)back.items.getDyn(0));
            Need(after.Count==dst.Count&&after.Zip(dst).All(p=>p.First.posID==p.Second.posID&&p.First._itemLevel==p.Second._itemLevel&&p.First.ammo==p.Second.ammo),
                $"C4 {name} survives equip + PAIR save/restore");
        }
        Line($"ITEM ROOTS transcript failures={failures}");
        if(failures!=0)throw new Exception("item roots failures="+failures);
    }
}
