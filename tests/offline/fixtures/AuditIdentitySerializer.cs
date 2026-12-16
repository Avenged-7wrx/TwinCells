using System;
using System.Collections.Generic;
using System.Linq;
using Path = System.IO.Path;
using File = System.IO.File;
using Convert = System.Convert;
using System.Security.Cryptography;
using dc.hxbit;
using dc.tool;
using DeadCellsMultiplayerMod;

// The game binary stays data. Execute the pinned InventItem constructor's __uid assignment,
// then run the complete pinned addKnownRef/getRef with separate, initially empty reference tables.
internal sealed partial class PairPinnedWriter
{
    internal static int AllocateItemId(_Serializer klass)
    {
        var vm = new PairPinnedWriter();
        vm.globals["UID"] = klass.UID;
        vm.globals["SEQ"] = klass.SEQ;
        var ctor = PairPinnedGraph.Pin.GetFunctionById(555);
        var item = new Dictionary<string,object>();
        var regs = new object[ctor.LocalVariables.Length];
        regs[0] = item;
        vm.Execute(ctor,regs,4,false,14);
        klass.UID = (int)vm.globals["UID"];
        return (int)item["__uid"];
    }

    internal static bool RoundTripIds(InventItem first,int firstUid,InventItem second,int secondUid)
    {
        var pin=PairPinnedGraph.Pin;
        PairPinnedWriter Heap()
        {
            var vm=new PairPinnedWriter();
            vm.globals["UID"]=0;
            vm.globals["CLIDS"]=new Dictionary<string,object>{["length"]=0};
            vm.writer["usedClasses"]=new Dictionary<string,object>{["length"]=1,["array"]=new object[1]};
            vm.writer["convert"]=null;vm.writer["newObjects"]=null;
            return vm;
        }
        first.permanentId=19;second.permanentId=37;
        var firstBody=Body("tool.InventItem",first);
        var secondBody=Body("tool.InventItem",second);
        if(firstBody.Length!=secondBody.Length || firstBody.SequenceEqual(secondBody))
            throw new Exception("InventItem bodies must be equal length with different contents");
        var encode=Heap();
        encode.ids[first]=firstUid;encode.ids[second]=secondUid;
        encode.Run(pin.GetFunctionById(277),encode.writer,first);
        encode.Run(pin.GetFunctionById(277),encode.writer,second);
        var decode=Heap();
        decode.itemBodyLength=firstBody.Length;
        int length=(int)encode.buffer["pos"];
        decode.writer["input"]=new Dictionary<string,object>{["b"]=encode.output,["length"]=length};
        decode.writer["inPos"]=0;
        var one=decode.Run(pin.GetFunctionById(279),decode.writer,typeof(InventItem),0);
        var two=decode.Run(pin.GetFunctionById(279),decode.writer,typeof(InventItem),0);
        if((int)decode.writer["inPos"]!=length)throw new Exception("Incomplete pinned reference stream");
        Console.WriteLine($"HXBIT definitions={encode.refs.Count} decoded-objects={decode.refs.Count} bytes={length} second-aliases-first={ReferenceEquals(one,two)}");
        return !ReferenceEquals(one,two) && PairNativeFixture.Get<byte[]>(one,"decodedBody").SequenceEqual(firstBody)
            && PairNativeFixture.Get<byte[]>(two,"decodedBody").SequenceEqual(secondBody);
    }
}

public static partial class PairNativeFixture
{
    static readonly _Serializer serializerClass = Blank<_Serializer>();
    public static bool SerializerClass(ref _Serializer __result) { __result=serializerClass; return false; }

    static void AuditC2()
    {
        Properties(typeof(_Serializer),"SEQ UID");
        IsolateNodes();
        Stub(typeof(Serializer),"get_Class",nameof(SerializerClass));
        Stub(typeof(GhostHero),"PurgeGhostKingsFromCurrentGame",nameof(Skip));
        var entry=Blank<ModEntry>();
        var save=typeof(ModEntry).GetMethod("Hook__Save_save",All).CreateDelegate<Hook__Save.hook_save>(entry);
        var first=Blank<InventItem>(); var second=Blank<InventItem>();
        var user=Blank<dc.User>();
        var entryRole=typeof(ModEntry).GetField("_netRole",All);
        var untouched=Player(2);
        var slot=Path.Combine(root,"user_3.dat");
        var expected=NativeFile(untouched.user,false);
        save((u,data)=>File.WriteAllBytes(slot,NativeFile(u,data)),untouched.user,false);
        var actual=File.ReadAllBytes(slot);
        Check(expected.SequenceEqual(actual),"ordinary full save matches the unwrapped pinned writer byte for byte");
        Console.WriteLine($"BYTES ordinary-user_3 length={actual.Length} sha256={Convert.ToHexString(SHA256.HashData(actual))}");
        bool correct=true;
        foreach (var next in new[]{ NetRole.Host,NetRole.None })
        {
            int start=next==NetRole.Host ? 100 : 800;
            serializerClass.SEQ=0; serializerClass.UID=start;
            LobbySession.SetRole(NetRole.Client);
            entryRole.SetValue(entry,NetRole.Client);
            var client=Node(false);
            if(next==NetRole.Host)
                Measure("hxsync-packet",()=>client.HandleLine("HXSYNC|1|300",1,out _));
            client.HandleLine("HXSYNC|1|300",1,out _);
            Check(GameDataSync.TryApplyRemoteSerializerSync() && serializerClass.UID==300,"remote serializer installed");
            LobbySession.SetRole(next);
            entryRole.SetValue(entry,next);
            GameDataSync.ClearRemoteSerializerState(true,"disconnect fixture");
            int id1=PairPinnedWriter.AllocateItemId(serializerClass);
            int inSave=0;
            save((u,data)=>inSave=PairPinnedWriter.AllocateItemId(serializerClass),user,false);
            int id2=PairPinnedWriter.AllocateItemId(serializerClass);
            bool exact=PairPinnedWriter.RoundTripIds(first,id1,second,id2);
            Console.WriteLine($"OBS {next} first={id1} during-save={inSave} second={id2} hxbit-second-is-own-object={exact}");
            correct &= exact && id1==start+1 && inSave==id1+1 && id2==inSave+1;
            save((u,data)=>{},user,true);
            correct &= serializerClass.UID==id2;
        }
        LobbySession.SetRole(NetRole.Client);
        var wire=Node(false);
        var fast=typeof(NetNode).GetMethod("TryHandleClientFastPathLine",All).CreateDelegate<Func<string,bool>>(wire);
        var payloads=new (string payload,int? seq,int? uid)[] {
            ("1|300",1,300),(" -2 | +42 |ignored", -2,42),("2147483647|-2147483648",int.MaxValue,int.MinValue),
            ("0|0||",0,0),("1",null,null),("1|",null,null),("|2",null,null),("1|2x",null,null),
            ("2147483648|0",null,null),("1|-2147483649",null,null),(" | ",null,null)
        };
        bool accepts=true;
        foreach(bool quick in new[]{false,true})
            foreach(var input in payloads)
            {
                string line="HXSYNC|"+input.payload;
                accepts &= quick ? fast(line) : wire.HandleLine(line,1,out _);
                bool applied=GameDataSync.TryApplyRemoteSerializerSync();
                accepts &= applied==input.seq.HasValue &&
                    (!applied || serializerClass.SEQ==input.seq && serializerClass.UID==input.uid);
                GameDataSync.ClearRemoteSerializerState(true,"parser compatibility fixture");
            }
        Check(accepts,"22 HXSYNC ingress vectors preserve signs, whitespace, suffixes, range and invalid-field handling");
        LobbySession.SetRole(NetRole.None);
        Check(correct,"host and offline full/data-only saves keep allocator progress and resolve the exact object");

        LobbySession.SetRole(NetRole.Client);
        var retired=Node(false);var active=Node(false);
        active.HandleLine("HXSYNC|2|700",1,out _);
        retired.HandleLine("HXSYNC|9|999",1,out _);
        Check(GameDataSync.TryApplyRemoteSerializerSync() && serializerClass.UID==700,"a retired connection cannot replace the active host packet");
        LobbySession.SetRole(NetRole.Host);
        var authoritative=Node(true);
        authoritative.HandleLine("HXSYNC|3|500",2,out _);
        Check(!GameDataSync.TryApplyRemoteSerializerSync() && serializerClass.UID==803,"incoming clients cannot replace an authoritative allocator");

        LobbySession.SetRole(NetRole.Client);
        var storyClient = Node(false);
        storyClient.HandleLine("HXSYNC|2|700",1,out _);
        Check(GameDataSync.TryApplyRemoteSerializerSync(),"install the story client's remote allocator");
        try
        {
            GameDataSync.WithLocalStorySerializer<int>(() =>
            {
                Check(serializerClass.UID == 803,"story profile starts with the advanced local cursor");
                ++serializerClass.UID;
                GameDataSync.WithLocalStorySerializer(() => ++serializerClass.UID);
                storyClient.HandleLine("HXSYNC|3|900",1,out _);
                Check(!GameDataSync.TryApplyRemoteSerializerSync(),"a queued HXSYNC waits for detached IO");
                throw new System.IO.IOException("synthetic story write failure");
            });
        }
        catch (System.IO.IOException ex) when (ex.Message == "synthetic story write failure") { }
        Check(serializerClass.SEQ == 2 && serializerClass.UID == 700 &&
            GameDataSync.TryApplyRemoteSerializerSync() && serializerClass.UID == 900,
            "failed nested story IO restores the live client and retains its pending packet");
        GameDataSync.WithLocalStorySerializer(() =>
        {
            Check(serializerClass.UID == 805,"local story allocations survive the next remote packet");
            ++serializerClass.UID;
            LobbySession.SetRole(NetRole.Host);
            return ++serializerClass.UID;
        });
        GameDataSync.ClearRemoteSerializerState(true,"story host swap");
        Check(serializerClass.SEQ == 0 && serializerClass.UID == 807,
            "host swap inside a story checkpoint keeps every local allocation through repeated teardown");
    }
}
