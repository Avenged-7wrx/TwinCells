using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using TwinCells.Story;
using DeadCellsMultiplayerMod;
using static TwinCells.Tests.Offline.StoryDiskFixture;

namespace TwinCells.Tests.Offline;

public static class StoryNativeChecks
{
    private static byte[] NativeImage(dc.User user,bool run,bool knownHead=false)
    {
        byte[] shell=Image(user.Weapon,user.Cells,run?Empty:null);
        var chunks=Chunks(shell);
        if(knownHead) user.itemMeta.itemProgress.push(new(new("BossCellHead")){unlocked=false});
        user.itemMeta.permanentItems.Add(new("UnrelatedPermanent"));
        user.itemMeta.itemProgress.Add(new(new("OtherHead")){unlocked=true});
        user.story.counters["laterUnreviewed"]=77;
        chunks[0]=dc.hxbit.Serializer.Encode(user,null);
        if(run) chunks[2]=dc.hxbit.Serializer.Encode(user,new dc.tool.GameData{Blueprint="personal-"+user.Weapon});
        using var buffer=new MemoryStream();
        buffer.Write(shell[..5]);buffer.Write(new byte[20]);buffer.Write(shell[25..59]);
        using(var z=new ZLibStream(buffer,CompressionLevel.Optimal,true))
            foreach(var pair in chunks.OrderBy(p=>p.Key)){z.Write(BitConverter.GetBytes(pair.Value.Length));z.Write(pair.Value);}
        var bytes=buffer.ToArray();SHA1.HashData(bytes).CopyTo(bytes,5);return bytes;
    }

    public static void Run(string root)
    {
        var native=new V35StoryImage(new V35StoryUsers());
        foreach(bool revealed in new[]{true,false})
        {
            var bytes=NativeImage(new dc.User{Weapon="axe",Cells=38},true,revealed);
            var prior=native.Inspect(bytes);
            var target=new StoryProgress((1<<13)-1,true,1,1,1,1,0,9,5,1,1);
            var updated=native.Project(bytes,new(target,target));
            Require(native.Inspect(updated)==new StoryFields(target,target),"native readback");
            var a=Chunks(bytes);var b=Chunks(updated);
            foreach(var key in a.Keys)
            {
                if(key!=0 && key!=2) {Require(a[key].SequenceEqual(b[key]),"native opaque world/metadata changed");continue;}
                var old=JsonSerializer.Deserialize<dc.hxbit.Document>(a[key])!;
                var data=JsonSerializer.Deserialize<dc.hxbit.Document>(b[key])!;
                Require(data.Weapon==old.Weapon && data.Cells==old.Cells && data.Blueprint==old.Blueprint &&
                    data.Items.Contains("UnrelatedPermanent") && data.Counters["laterUnreviewed"]==77 && data.Progress["OtherHead"] &&
                    data.Progress.Count==2 && data.Progress["BossCellHead"],"unrelated user or head state");
            }
            Require(GameDataSync.Remote && !V35StoryUsers.Detached,"scope restore");
        }
        Console.WriteLine("PASS production V35StoryUsers read/write: all 13 items, both head paths, seven counters, two NPCs, two native User chunks; other fields and opaque chunks match");
        var folder=Dir(root);
        LobbySession.MSave=folder;
        int captured=0;
        dc.tool.Save.Class.genSave=(user,partial)=>
        {
            captured++;
            Require(!GameDataSync.Remote,"nonlocal Save.genSave");
            return dc.haxe.io.Bytes.From(NativeImage(user,user.Weapon!="empty"));
        };
        var local=ManualStoryRuntime.Prepare(Local,false);
        Require(captured==1 && File.Exists(Live(folder)),"empty native profile");
        var hostPlayer=new StoryPlayer(Other,Guid.NewGuid());
        var binding=new StoryStorage("lineage",null,0,hostPlayer,local,2);
        var rec=ManualStoryRuntime.Bound(binding,false)!;
        Require(rec!=null && ManualStoryRuntime.Bound(binding with {CoopId="old"},false)==null,"binding to physical lineage");
        rec!.Enqueue(Award(local));
        Require(ManualStoryRuntime.SaveAuthoritative(new dc.User{Weapon="FOREIGN CLIENT WORLD"},false) && captured==1,"client checkpoint serialized a world");
        ManualStoryRuntime.BeforeSwitch(1);
        ManualStoryRuntime.Cold(0);
        Require(native.Inspect(File.ReadAllBytes(Live(folder))).Profile.Items==1,"cold co-op profile lost award");
        var host=ManualStoryRuntime.Prepare(Local,true);
        Require(host==local,"same local incarnation on role swap");
        using(GameDataSync.BeginLocalSerializerSaveScope("Save.save"))
            Require(ManualStoryRuntime.SaveAuthoritative(new dc.User{Weapon="authoritative",Cells=99},false),"host autosave");
        Require(captured==2 && native.Inspect(File.ReadAllBytes(Live(folder))).RunProfile!.Items==1,"host fold into native capture");
        Require(JsonSerializer.Deserialize<dc.hxbit.Document>(Chunks(File.ReadAllBytes(Live(folder)))[0])!.Weapon=="authoritative","host world lost");
        bool exitCalled=false;
        Require(ManualStoryRuntime.OnExit(_=>{exitCalled=true;return true;},new()) && exitCalled,"clean exit barrier");
        Require(ManualStoryRuntime.Replaced(0,NativeImage(new dc.User{Weapon="imported"},false)),"import did not fence");
        Require(ManualStoryRuntime.Barrier() && native.Inspect(File.ReadAllBytes(Live(folder))).Profile.Items==0,"old journal replayed after import");
        Console.WriteLine("PASS production menu/save coordinator: empty, addressed binding, client checkpoint, offline cold read, host autosave, clean quit, import fence");
    }
}
