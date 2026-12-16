using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwinCells.Story;
using static TwinCells.Tests.Offline.StoryDiskFixture;

namespace TwinCells.Tests.Offline;

internal static class ManualStoryTests
{
    private static string Root(TestContext ctx)=>Path.Combine(ctx.Need("TempDir"),"story-"+Guid.NewGuid().ToString("N"));

    public static void TestManualTwoComputersColdFields(TestContext ctx)
    {
        string root=Root(ctx);
        foreach (bool host in new[]{true,false})
        {
            string folder=Dir(root,host?"host":"client");
            byte[] old=Image(host?"bow":"sword",host?45:9,new(CollectorMet:1),new(GiantKilled:1));
            File.WriteAllBytes(Live(folder),old);
            var solo=Path.Combine(Directory.GetParent(folder)!.FullName,"user_0.dat");
            File.WriteAllBytes(solo,Image("lance",81,null));
            string soloHash=Hash(File.ReadAllBytes(solo));
            var slot=new ManualStorySlot(folder,0,Codec);
            var store=slot.Select(host?Other:Local,host);
            Require(store.Read().Durable==StoryCursor.Empty && File.ReadAllBytes(Live(folder)).SequenceEqual(old),"legacy migration");
            var fact=Award(store.Player);
            var receipt=store.Append(StoryCursor.Empty,fact);
            Require(store.Read().Saved==StoryCursor.Empty,"durable is distinct from saved");
            var authoritative=Image("new host weapon",97,new(CollectorMet:1),new(GiantKilled:1));
            if(host) store.SaveHost(()=>authoritative);
            else Fails(()=>store.SaveHost(()=>throw new Exception("client serialized world")),"client world write");
            var cold=new ManualStorySlot(folder,0,Codec).RecoverExisting()!;
            Require(cold.Durable==receipt && cold.Saved==receipt,"field-read checkpoint");
            byte[] actual=File.ReadAllBytes(Live(folder));
            var before=Chunks(host?authoritative:old);
            var after=Chunks(actual);
            foreach (var i in before.Keys)
            {
                if(i==0 || i==2)
                {
                    var u=Unheap(before[i]); var v=Unheap(after[i]);
                    Require(v==u with {Story=u.Story with {Items=1}},"unexpected User/hero field delta");
                }
                else Require(Hash(before[i])==Hash(after[i]),"unrelated native chunk "+i);
            }
            Require(Hash(File.ReadAllBytes(solo))==soloHash,"solo changed");
            Require(store.Append(StoryCursor.Empty,fact)==receipt,"lost ACK redelivery");
            Require(store.Checkpoint().Facts.Count==1 && File.ReadAllBytes(Live(folder)).SequenceEqual(actual),"duplicate replay");
            ctx.Note((host?"host":"client")+" user+run fields, four opaque chunks and solo digest reopened");
        }
    }

    public static void TestManualPendingDiskFullAndReopen(TestContext ctx)
    {
        foreach(var point in new[]{StoryWritePoint.BeforeReceipt,StoryWritePoint.BeforeStage,StoryWritePoint.BeforeReplace,StoryWritePoint.AfterReplace,StoryWritePoint.AfterReopen})
        {
            var folder=Dir(Root(ctx));
            bool full=false;
            var slot=new ManualStorySlot(folder,0,Codec,p=> {if(full && p==point) throw new IOException("injected disk full",unchecked((int)0x80070070));});
            var store=slot.Select(Local,false);
            var original=File.ReadAllBytes(Live(folder));
            var fact=Award(store.Player);
            full=true;
            Fails(()=> {store.Append(StoryCursor.Empty,fact);store.Checkpoint();},"injected "+point);
            Require(store.Read().Saved==StoryCursor.Empty,"false SAVED on "+point);
            if(point<=StoryWritePoint.BeforeReplace) Require(original.SequenceEqual(File.ReadAllBytes(Live(folder))),"last good slot "+point);
            full=false;
            var cursor=store.Append(StoryCursor.Empty,fact);
            Require(slot.RecoverExisting()!.Saved==cursor && Codec.Inspect(File.ReadAllBytes(Live(folder))).Profile.Items==1,"disk-full retry");
        }
    }

    public static void TestManualCorruptHeadAndCorruptNative(TestContext ctx)
    {
        string folder=Dir(Root(ctx));
        var slot=new ManualStorySlot(folder,0,Codec);
        var store=slot.Select(Local,false);
        var receipt=store.Append(StoryCursor.Empty,Award(store.Player));
        store.Checkpoint();
        var directory=Path.Combine(folder,"user_0.story-v1",store.Player.Slot.ToString("N"));
        File.WriteAllText(Path.Combine(directory,"HEAD"),"torn");
        Require(slot.RecoverExisting()!.Saved==receipt,"HEAD rebuilt from receipts");
        File.WriteAllText(Live(folder),"torn native image");
        Require(slot.RecoverExisting()!.Saved==receipt && Codec.Inspect(File.ReadAllBytes(Live(folder))).Profile.Items==1,"previous native + WAL recovery");
        byte[] valid=File.ReadAllBytes(Live(folder));
        File.WriteAllText(Path.Combine(directory,"0000000001.receipt"),"torn fact");
        Fails(()=>slot.RecoverExisting(),"corrupt durable chain");
        Require(valid.SequenceEqual(File.ReadAllBytes(Live(folder))),"corrupt journal changed native save");
    }

    public static void TestManualStaleWriterSlotChangeImport(TestContext ctx)
    {
        string folder=Dir(Root(ctx));
        var slot=new ManualStorySlot(folder,0,Codec);
        var first=slot.Select(Local,true);
        var fact=Award(first.Player);
        var concurrent=new ManualStorySlot(folder,0,Codec).Select(Local,true);
        Fails(()=>first.Append(StoryCursor.Empty,fact),"stale writer");
        Fails(()=>first.SaveHost(()=>Image("stale",99,null)),"stale authoritative world");
        var receipt=concurrent.Append(StoryCursor.Empty,fact);
        Fails(()=>concurrent.Append(StoryCursor.Empty,Award(first.Player,2)),"divergent parent");
        Fails(()=>concurrent.Append(receipt,fact with { Request=7 }),"conflicting ID");
        Fails(()=>concurrent.Append(receipt,fact with {Player=new(Other,Guid.NewGuid())}),"wrong participant");
        concurrent.Checkpoint();
        byte[] beforeImport=File.ReadAllBytes(Live(folder));
        Fails(()=>slot.ReplaceProfile([1,2,3]),"invalid import");
        Require(concurrent.Read().Saved==receipt && File.ReadAllBytes(Live(folder)).SequenceEqual(beforeImport),"invalid import replaced the selected slot");
        concurrent.RetireWriter();
        var another=new ManualStorySlot(folder,1,Codec).Select(Local,false);
        Fails(()=>concurrent.Append(receipt,Award(concurrent.Player,2)),"departed selection");
        Require(another.Read().Facts.Count==0 && Codec.Inspect(File.ReadAllBytes(Live(folder,1))).Profile.Items==0,"slot leak");
        byte[] imported=Image("import",41,Empty);
        slot.ReplaceProfile(imported);
        var replacement=slot.Select(Local,false);
        Require(replacement.Player.Slot!=first.Player.Slot && replacement.Read().Facts.Count==0,"import incarnation");
        Require(File.ReadAllBytes(Live(folder)).SequenceEqual(imported),"import changed fields");
        slot.ReplaceProfile(null);
        Require(!File.Exists(Live(folder)) && slot.RecoverExisting()==null,"delete resurrected old lineage");
    }

    public static void TestManualTerminalViewingAndCyclicConflict(TestContext ctx)
    {
        string folder=Dir(Root(ctx));
        File.WriteAllBytes(Live(folder),Image("sword",5,new(KickedBackByBerserk:0),new(KickedBackByBerserk:1,KingKilled:1)));
        var slot=new ManualStorySlot(folder,0,Codec);
        var store=slot.Select(Local,false);
        var offer=new StorySource(StoryRoute.CollectorKing,StoryItem.None,"king-outfit",0);
        StoryFact Phase(StoryKind k,int index,StoryReason reason=0)=>new(store.Player,
            new("lineage",Session,1,1,1,1,1,k,index),1,offer,Other,1,StoryRoutes.Steps(offer.Route)[index],reason,Empty,Empty);
        var reset=Phase(StoryKind.Advance,2) with {Before=new(KickedBackByBerserk:1),Effects=new(KickedBackByBerserk:0)};
        var c=store.Append(StoryCursor.Empty,reset);
        c=store.Append(c,Phase(StoryKind.Finished,4,StoryReason.NativeSkip));
        Require(!slot.Retired("lineage"),"credits prematurely retired continue");
        c=store.Append(c,Phase(StoryKind.Advance,5));
        Require(slot.Retired("lineage") && !slot.Retired("successor"),"terminal scope");
        var h=new ManualStorySlot(folder,0,Codec).RecoverExisting()!;
        Require(h.Saved==c && h.Facts.Count==3 && h.Facts[1].Viewing==StoryReason.NativeSkip,"personal viewing receipt");
        var fields=Codec.Inspect(File.ReadAllBytes(Live(folder)));
        Require(fields.Profile.KickedBackByBerserk==0 && fields.Profile.KingKilled==1 && fields.RunProfile!.KickedBackByBerserk==0,"legal reset and unrelated milestone");
        var conflict=StoryProjection.Merge(new(SewerCreature:9),new(SewerCreature:1),new(SewerCreature:2));
        Require(conflict.SewerCreature==9,"later personal NPC step overwritten");
    }

    public static void TestManualConcurrentAutosaveAndReceipt(TestContext ctx)
    {
        var folder=Dir(Root(ctx));
        var slot=new ManualStorySlot(folder,0,Codec);
        var store=slot.Select(Local,true);
        using var started=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var save=Task.Run(()=>store.SaveHost(()=> {started.Set();release.Wait();return Image("host autosave",73,Empty);}));
        Require(started.Wait(TimeSpan.FromSeconds(5)),"capture did not start");
        var append=Task.Run(()=>store.Append(StoryCursor.Empty,Award(store.Player)));
        release.Set();
        Task.WaitAll(save,append);
        store.Checkpoint();
        var result=Unheap(Chunks(File.ReadAllBytes(Live(folder)))[0]);
        Require(result.Story.Items==1 && result.Weapon=="host autosave" && result.Cells==73,"autosave lost a write");
    }

    public static void TestManualLastValidLegacyAndEmptySlot(TestContext ctx)
    {
        string folder=Dir(Root(ctx));
        var old=Image("legacy backup",19,Empty,new(Items:2));
        File.WriteAllText(Live(folder),"corrupt");
        File.WriteAllText(Live(folder)+".bak","also corrupt");
        File.WriteAllBytes(Live(folder)+".bak2",old);
        var slot=new ManualStorySlot(folder,0,Codec);
        var saved=slot.Select(Local,false);
        Require(saved.Read().Facts.Count==0 && old.SequenceEqual(File.ReadAllBytes(Live(folder))),"last valid local slot");
        slot.ReplaceProfile(null);
        slot.Select(Local,false);
        var fresh=Unheap(Chunks(File.ReadAllBytes(Live(folder)))[0]);
        Require(fresh.Story==Empty && fresh.Weapon=="empty","new slot used old backup");
    }

    public static void TestManualReducerTerminalAndWitnesses(TestContext ctx)
    {
        var root=Root(ctx);
        var clientFolder=Dir(root,"client");
        var h=new ManualStorySlot(Dir(root,"host"),0,Codec).Select(Other,true);
        var c=new ManualStorySlot(clientFolder,0,Codec).Select(Local,false);
        var b=new StoryBinding(new("lineage",null,0,h.Player,c.Player,2),
            new(Session,1,1,711,0,"ClockRoom",1,"0",new(Guid.NewGuid(),1,1,1,Guid.NewGuid())));
        foreach (bool host in new[]{true,false})
        {
            var store=host?h:c;
            var recorder=new StoryRecorder(store);
            var visit=new StoryRecordingVisit(b,host,recorder);
            var machine=new StoryMachine(b,host);
            void Send(StoryKind kind,int seat,StoryBody body)
            {
                var f=new StoryFrame(kind,b,seat,machine.Next(kind,seat),body);
                var receipt=machine.Receive(f,seat,seat==machine.LocalSeat);
                Require(receipt.Success,"reducer rejected "+kind);
                visit.Accept(f,receipt);
                visit.Accept(f,machine.Receive(f,seat,seat==machine.LocalSeat));
            }
            void Both(StoryKind kind,StoryBody body) { if (host) Send(kind,1,body); Send(kind,2,body); }
            var key=new StoryBody(Source:1,Action:1);
            var commit=key with {Revision=1};
            var scene=new StoryOutcome(StoryDisposition.Scene,Empty);
            var saved=new StoryFrame(StoryKind.Saved,b,machine.LocalSeat,1,commit);
            Send(StoryKind.Baseline,1,new(Snapshot:new(Empty,Empty,0,0)));
            Both(StoryKind.Applied,new());
            Send(StoryKind.SourceOpen,1,new(Source:1,Offer:new(StoryRoute.TimeKeeperKickBack,0,"clock",0)));
            Send(StoryKind.Intent,2,new(Source:1,Request:1));
            Send(StoryKind.EpisodePrepare,1,key with {Request=1,Picker=2});
            Both(StoryKind.Ready,key);
            Require(!recorder.Witness(saved),"saved before commit");
            Send(StoryKind.Commit,1,commit with {Results=new(scene,scene)});
            Require(recorder.Witness(saved with {Kind=StoryKind.Durable}) && !recorder.Witness(saved),"early terminal SAVED");
            int i=0;
            foreach(var p in StoryRoutes.Steps(StoryRoute.TimeKeeperKickBack))
            {
                var body=commit with {Index=i++,Phase=p};
                Both(StoryKind.Step,body);
                recorder.Flush();
                var cold=new ManualStorySlot(host ? Dir(root,"host") : clientFolder,0,Codec).RecoverExisting()!;
                Require(cold.Facts.Count(f=>f.Id.Kind==StoryKind.Step && f.Id.Step==body.Index)==1 &&
                    !cold.Facts.Any(f=>f.Id.Kind==StoryKind.Finished && f.Id.Step==body.Index),"personal presentation before its finish");
                Both(StoryKind.Finished,body with {Reason=StoryReason.Watched});
                var results=p==StoryPhase.EnterTimeKeeperRoomFirst ? new StoryResults(scene,scene with {Effects=new(KickedBackByBerserk:1)}) : null;
                Send(StoryKind.Advance,1,body with {Results=results});
            }
            Require(recorder.Witness(saved),"late verified SAVED refused");
            var history=store.Read();
            Require(history.Durable==history.Saved && history.Facts.Count==8 && history.Retired("lineage"),"prepare/commit/two shown/two finished/two advances");
            Require(history.Facts.All(f=>f.Player==store.Player) && history.Facts.Count(f=>f.Viewing==StoryReason.Watched)==2,"wrong personal receipt");
        }
        Require(Codec.Inspect(File.ReadAllBytes(Live(clientFolder))).Profile.KickedBackByBerserk==1,"client-specific phase result");
    }

    private sealed class WrongReadback : IStoryImageCodec
    {
        internal bool Wrong;
        public byte[] EmptyProfile()=>Codec.EmptyProfile();
        public StoryFields Inspect(byte[] image)=>Wrong ? new(Empty,null) : Codec.Inspect(image);
        public byte[] Project(byte[] image,StoryFields target)=>Codec.Project(image,target);
    }
    public static void TestManualSavedNeedsTargetFields(TestContext ctx)
    {
        var folder=Dir(Root(ctx));
        var native=new WrongReadback();
        var store=new ManualStorySlot(folder,0,native,p=> {if(p==StoryWritePoint.AfterReplace) native.Wrong=true;}).Select(Local,false);
        var tip=store.Append(StoryCursor.Empty,Award(store.Player));
        Fails(()=>store.Checkpoint(),"matching native digest but wrong targeted fields");
        Require(store.Read().Saved==StoryCursor.Empty,"unverified publication");
        native.Wrong=false;
        Require(store.Checkpoint().Saved==tip,"verified retry");
    }

    public static void TestManualExternalEditBetweenStageAndRetry(TestContext ctx)
    {
        var folder=Dir(Root(ctx));
        bool interrupt=false;
        var store=new ManualStorySlot(folder,0,Codec,p=> {if(interrupt && p==StoryWritePoint.BeforeReplace) throw new IOException("interrupted");}).Select(Local,false);
        store.Append(StoryCursor.Empty,Award(store.Player));
        interrupt=true;
        Fails(()=>store.Checkpoint(),"interrupted replace");
        interrupt=false;
        var external=Image("newer unrelated writer",75,null);
        File.WriteAllBytes(Live(folder),external);
        Fails(()=>store.Checkpoint(),"stale prepared image replaced a newer slot");
        Require(File.ReadAllBytes(Live(folder)).SequenceEqual(external) && store.Read().Durable.Number==1 && store.Read().Saved.Number==0,"pending record lost");
    }

    public static void TestManualAcceptedFactsSurviveWriterBacklog(TestContext ctx)
    {
        var folder=Dir(Root(ctx));
        using var writing=new ManualResetEventSlim();
        using var resume=new ManualResetEventSlim();
        var slot=new ManualStorySlot(folder,0,Codec,p=>
        {
            if(p==StoryWritePoint.BeforeReceipt && !resume.IsSet) { writing.Set(); resume.Wait(); }
        });
        var store=slot.Select(Local,false);
        var recorder=new StoryRecorder(store);
        recorder.Enqueue(Award(store.Player));
        try
        {
            Require(writing.Wait(TimeSpan.FromSeconds(10)),"writer never started");
            for(int i=2;i<=130;i++) recorder.Enqueue(Award(store.Player,i));
        }
        finally { resume.Set(); }
        var history=recorder.Checkpoint();
        Require(history.Saved.Number==130 && history.Facts.Count==130,"accepted facts dropped during a blocked write");
    }
}
