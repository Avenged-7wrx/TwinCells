using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using HashlinkNET.Bytecode;
using TwinCells.Startup;

// Decode the pinned VM bytecode as data. The expected personal projection is derived independently
// of NativeHero's C# accessors and of the managed-heap fixture used for the host-change replay.
public static class PairShapeChecks
{
    static IEnumerable<HlObjField> Fields(HlTypeWithObj type) =>
        (type.Obj.Super?.Value is HlTypeWithObj parent ? Fields(parent) : Enumerable.Empty<HlObjField>()).Concat(type.Obj.Fields);

    public static void Run(string hlboot)
    {
        byte[] binary=File.ReadAllBytes(hlboot);
        if (Convert.ToHexString(SHA256.HashData(binary))!=EnvironmentPins.HlbootSha256) throw new Exception("Unpinned HL input");
        var code=HlCode.FromBytes(binary);
        PairPinnedGraph.Load(code);
        if(PairPinnedGraph.Names("en.Hero").Length!=108 || PairPinnedGraph.Names("tool.GameData").Length!=50)
            throw new Exception("Incomplete pinned native field projection");
        var infection=PairPinnedGraph.NativeScalar("tool.GameData","heroInfection",1d);
        var gold=PairPinnedGraph.NativeScalar("en.Hero","goldCombo",34);
        var money=PairPinnedGraph.NativeScalar("tool.GameData","money",200);
        if(infection!="0000803F" || gold!="22" || money!="80C8000000")
            throw new Exception($"Pinned scalar bytes changed: {infection} {gold} {money}");
        Console.WriteLine($"PASS pinned write instructions heroInfection(1)={infection} goldCombo(34)={gold} money(200)={money}");
        var types=code.Types.OfType<HlTypeWithObj>().ToDictionary(t=>t.Name);
        HlFunction Method(string type,string method) => code.GetFunctionById(types[type].Obj.Protos.Single(p=>p.Name==method).FIndex);
        string[] Uses(HlFunction func,string klass,bool write)
        {
            var fields=Fields(types[klass]).ToArray();
            return func.Opcodes.Where(o=>o.Kind==(write?HlOpcodeKind.SetThis:HlOpcodeKind.GetThis))
                .Select(o=>fields[o.Parameters[write?0:1]].Name).ToArray();
        }
        bool Calls(HlFunction source, string type, string method)
        {
            var target=types[type].Obj.Protos.Single(p=>p.Name==method).FIndex;
            return source.Opcodes.Any(op=>(op.Kind==HlOpcodeKind.Call1 || op.Kind==HlOpcodeKind.Call2 ||
                op.Kind==HlOpcodeKind.Call3) && op.Parameters[1]==target);
        }
        // The native fields are ArrayObj/IntMap in the proxy, so their signatures
        // alone cannot establish whether a status or aggro record owns a hero.
        var objectCalls=new[]{"addKnownRef","addAnyRef","addObjRef"}.Select(n=>types["hxbit.Serializer"].Obj.Protos.Single(p=>p.Name==n).FIndex).ToHashSet();
        foreach(var (owner,field) in new[]{("Entity","affects"),("Entity","customStatuses"),("Entity","receivedAffixes"),("en.Mob","attackeds")})
        {
            var ops=Method(owner,"serialize").Opcodes;
            var fields=Fields(types[owner]).ToArray();
            int first=Array.FindIndex(ops,o=>o.Kind==HlOpcodeKind.GetThis && fields[o.Parameters[1]].Name==field);
            int end=Array.FindIndex(ops,first+1,o=>o.Kind==HlOpcodeKind.GetThis);
            if(first<0 || end<=first || ops.Skip(first).Take(end-first).Any(o=>
                (o.Kind==HlOpcodeKind.Call1 || o.Kind==HlOpcodeKind.Call2 || o.Kind==HlOpcodeKind.Call3) && objectCalls.Contains(o.Parameters[1])))
                throw new Exception("Pinned inline record has changed "+owner+"."+field);
            Console.WriteLine("PASS pinned inline record "+owner+"."+field+" has no hxbit reference writes");
        }
        foreach(var owner in new[]{"pr.Game","pr.Level","en.Hero"})
            if(PairPinnedGraph.Names(owner).Any(n=>n.Contains("hud",StringComparison.OrdinalIgnoreCase)))
                throw new Exception("HUD entered the pinned world at "+owner);
        Console.WriteLine("PASS pinned HUD is outside the Game, Level and Hero writers");
        void Same(string label,IEnumerable<string> actual,params string[] expected)
        {
            if(!actual.SequenceEqual(expected)) throw new Exception(label+" differs: "+string.Join(",",actual));
            Console.WriteLine("PASS shape "+label+" "+string.Join(",",expected));
        }
        var sync=Method("tool.GameData","sync");
        var reload=Method("tool.GameData","onReload");
        if(!Uses(reload,"tool.GameData",false).Contains("inventory") || !Calls(reload,"tool.Inventory","onReload"))
            throw new Exception("Pinned backup reload changed");
        Console.WriteLine("PASS shape GameData.onReload requires an Inventory before Save.readSave returns");
        Same("GameData.sync",Uses(sync,"tool.GameData",true),"mainLevel","blueprints","inventory","cells","healings","life","maxLife","tacticTier","brutalityTier","survivalTier","curseCounter");
        var data=Uses(Method("tool.GameData","serialize"),"tool.GameData",false);
        Same("Game roots",Uses(Method("pr.Game","serialize"),"pr.Game",false).Where(n=>n=="hero" || n=="data"),"data","hero");
        Same("Hero infection and combo",new[]{data.Contains("heroInfection").ToString(),
            Uses(Method("en.Hero","serialize"),"en.Hero",false).Contains("goldCombo").ToString(),
            Calls(Method("en.Hero","serialize"),"Entity","serialize").ToString()},"True","True","True");
        foreach(var fn in new[]{"addKnownRef","addAnyRef"})
        {
            var f=Method("hxbit.Serializer",fn);
            int write=Array.FindIndex(f.Opcodes,o=>o.Kind==HlOpcodeKind.Call2 && o.Parameters[1]==274);
            int lookup=Array.FindIndex(f.Opcodes,o=>o.Kind==HlOpcodeKind.Call2 && o.Parameters[1]==339);
            if(write<0 || lookup<=write)throw new Exception("Changed reference boundary "+fn);
        }
        if (!data.Contains("money") || !Uses(Method("tool.GameData","unserialize"),"tool.GameData",true).Contains("money"))
            throw new Exception("Gold missing from native serializer round trip");
        Console.WriteLine("PASS shape GameData.money serialize/unserialize");
        var shared=new[]{"bossRuneActivated","itemMeta","userStats"};
        foreach(var method in new[]{"serialize","unserialize"})
        {
            var user=Uses(Method("User",method),"User",method=="unserialize");
            Same("User."+method,shared.Where(user.Contains),shared);
        }
        var progress=Uses(Method("tool.ItemProgress","serialize"),"tool.ItemProgress",false);
        Same("ItemProgress",new[]{"investedCells","unlocked"}.Where(progress.Contains),"investedCells","unlocked");
        Same("Inventory.serialize",Uses(Method("tool.Inventory","serialize"),"tool.Inventory",false),"items");
        var item=Uses(Method("tool.InventItem","serialize"),"tool.InventItem",false);
        var equipment=new[]{"kind","posID","_itemLevel","affixes","inactiveAffixes","ammo","permanentId","altItem","overridedMoneyValue"};
        Same("InventItem.serialize",equipment.Where(item.Contains),equipment);
        if (!Calls(Method("tool.Inventory","serialize"),"hxbit.Serializer","addKnownRef") ||
            !Calls(Method("tool.Inventory","unserialize"),"hxbit.Serializer","getRef") ||
            !Calls(Method("tool.InventItem","serialize"),"tool.InventItem","get_pairedItem"))
            throw new Exception("Native item root or paired-item reference codec changed");
        Console.WriteLine("PASS shape native inventory addKnownRef/getRef and pairedItem serialization");
        Console.WriteLine("PAIR SHAPES PASS pinned="+EnvironmentPins.HlbootSha256);
    }
}
