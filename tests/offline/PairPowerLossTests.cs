using System.Security.Cryptography;
using System.Text;
using TwinCells.Pairs;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static partial class PairTests
{
    // One device per seat. Immutable versions follow file and directory renames;
    // a later append never changes the persistence of an earlier snapshot.
    private sealed record VersionAtCut(byte[] Bytes,int Write=0,bool Through=false,int Prefix=0);
    private sealed record DiskImage(string[] Directories,Dictionary<string,VersionAtCut> Files);
    private sealed record DiskEvent(int Index,string Op,string Path,DiskImage Image,bool WriteThroughMove=false);

    private sealed class DiskRecorder(string root)
    {
        internal readonly List<DiskEvent> Events = new();
        private readonly Dictionary<string,VersionAtCut> files = new();
        private string? movedTo;
        private bool fileMove;

        internal void Move(string from,string to)
        {
            string src = Path.GetRelativePath(root,from), dst = Path.GetRelativePath(root,to);
            True(movedTo==null,"missing rename step");
            movedTo = dst;
            fileMove = !Directory.Exists(to);
            if (fileMove) { files[dst]=files[src]; files.Remove(src); }
            else foreach (string path in Below(src))
            {
                files[dst+path[src.Length..]]=files[path];
                files.Remove(path);
            }
        }

        private string[] Below(string dir) =>
            files.Keys.Where(p=>p.StartsWith(dir+Path.DirectorySeparatorChar,StringComparison.Ordinal)).ToArray();

        internal void Step(string op,string path)
        {
            int index=Events.Count;
            string rel=Path.GetRelativePath(root,path);
            bool rename=op=="rename";
            Equal(rename ? rel : null,movedTo,"move and step agree");
            movedTo=null;
            if (op=="delete") files.Remove(rel);
            if (op=="remove-draft") foreach (string old in Below(rel)) files.Remove(old);

            var dirs = Directory.GetDirectories(root,"*",SearchOption.AllDirectories)
                .Select(p=>Path.GetRelativePath(root,p)).Order(StringComparer.Ordinal).ToArray();
            int count=0;
            foreach (string full in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
            {
                if (Path.GetFileName(full)=="pair.lock") continue;
                count++;
                string key=Path.GetRelativePath(root,full);
                // CreateNew holds an exclusive, still empty handle at this step.
                if (op=="create" && key==rel) { files.Add(key,new([])); continue; }
                byte[] bytes=File.ReadAllBytes(full);
                if (op=="base") { files.Add(key,new(bytes)); continue; }
                files.TryGetValue(key,out var old);
                if (rel==key && op is "write" or "write-through" or "append" or "truncate")
                {
                    if (op=="truncate")
                    {
                        True(old!=null && old.Bytes.AsSpan().StartsWith(bytes),"truncate retained prefix");
                        files[key]=new(bytes);
                    }
                    else
                    {
                        int prefix=op=="append" ? old?.Bytes.Length ?? 0 : 0;
                        True(op=="append" || old?.Bytes.Length==0,"write after create");
                        True(prefix==0 || bytes.AsSpan().StartsWith(old!.Bytes),"append retained prefix");
                        files[key]=new(bytes,index,op=="write-through",prefix);
                    }
                }
                else True(old!=null && old.Bytes.AsSpan().SequenceEqual(bytes),$"unhooked write at {index}: {key}");
            }
            Equal(files.Count,count,"no unhooked removals");
            if (op is "write" or "write-through" or "append") Equal(index,files[rel].Write,"observed write");
            Events.Add(new(index,op,rel,new(dirs,new(files)),rename && fileMove && OperatingSystem.IsWindows()));
        }
    }

    // Replay the pre-31976ca2 write policy over exactly the same contents.
    // Index is the original write clock; the list position is the crash point.
    private static List<DiskEvent> LegacyWrites(List<DiskEvent> trace)
    {
        var result=new List<DiskEvent>();
        foreach (var e in trace)
        {
            if (e.Op=="flush" && Path.GetFileName(e.Path) is "HEAD" or "WAITING") continue;
            if (e.Op=="write-through")
            {
                result.Add(e with {Op="write"});
                result.Add(e with {Op="flush"});
            }
            else result.Add(e);
        }
        return result;
    }

    private enum Damage { Zero, Stale, TornSector, LostSize }

    private static byte[] DamageTail(VersionAtCut file,Damage damage)
    {
        // A flushed previous chunk is outside the new write. The stale pattern
        // represents previously allocated sectors, independent of file contents.
        if (damage==Damage.LostSize) return file.Bytes[..file.Prefix];
        var bytes=file.Bytes.ToArray();
        var tail=bytes.AsSpan(file.Prefix);
        if (damage==Damage.Stale) tail.Fill(0xa5);
        else if (damage==Damage.TornSector) tail[..Math.Min(tail.Length,512)].Clear();
        else tail.Clear();
        return bytes;
    }

    private sealed record SeatImage(string Key,string[] Dirs,Dictionary<string,byte[]> Files);
    private static SeatImage SeatAt(DiskEvent step,string seat,int flushed,bool fua,bool legacy,Damage damage)
    {
        bool Own(string path) => path==seat || path.StartsWith(seat+Path.DirectorySeparatorChar,StringComparison.Ordinal);
        var dirs=step.Image.Directories.Where(Own).ToArray();
        var files=new Dictionary<string,byte[]>();
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var d in dirs) sha.AppendData(Encoding.UTF8.GetBytes("D"+d+"\n"));
        foreach (var (path,file) in step.Image.Files.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            if (!Own(path)) continue;
            bool through=file.Through && !legacy;
            // Only the historical comparison assumes resident tiny files.
            // A preallocated write can tear even for an 85-byte ticket.
            bool safe=file.Write<=flushed || (through ? fua : legacy && file.Bytes.Length<=600);
            byte[] data=safe ? file.Bytes : DamageTail(file,damage);
            files.Add(path,data);
            sha.AppendData(Encoding.UTF8.GetBytes("F"+path+"\n"));
            sha.AppendData(SHA256.HashData(data));
        }
        return new(Convert.ToHexString(sha.GetHashAndReset()),dirs,files);
    }

    private sealed record Reopened(bool Parent,string? Broken);
    private static Reopened ColdMeeting(TestContext ctx,SeatImage host,SeatImage peer,
        string parent,string child,byte[] evidence)
    {
        using var f=new Fixture(ctx);
        foreach (var seat in new[]{host,peer})
        {
            foreach (string dir in seat.Dirs) Directory.CreateDirectory(Path.Combine(f.Path,dir));
            foreach (var (key,bytes) in seat.Files) File.WriteAllBytes(Path.Combine(f.Path,key),bytes);
        }
        try
        {
            // A new ASK can recapture a hero in Cable. That must not mask
            // a renamed but unreadable write-ahead answer on the cold disk.
            foreach (var (path,data) in peer.Files)
                if (Path.GetFileName(path)=="local-confirmation.json")
                    True(data.SequenceEqual(evidence),"torn answer before recapture");
            void Personal(PairStore s)
            {
                var lane=PairStoryStore.Local(s,s.Head,out _);
                True(lane.Count==1 && lane.Facts.Single()==PairAward(lane.Player),"exact personal receipt");
            }
            foreach (var local in new[]{A,B})
            {
                using var s=new PairStore(Path.Combine(f.Path,local.Value[4..]),new(local,local==A ? B : A),GamePin)
                    {StoryPreview=true};
                var hash=s.ReopenStoryHead()?.Hash;
                True(hash==parent || hash==child,"cold published generation");
                var ticket=File.ReadAllText(Path.Combine(s.Root,"HEAD"));
                Equal(ticket,File.ReadAllText(Path.Combine(s.Root,"history",ticket)),"intact published history ticket");
                s.Waiting();
                Personal(s);
            }
            using var wire=new Cable(f,A,B,Codec);
            wire.Synced();
            Personal(wire.Left.Store); Personal(wire.Right.Store);
            True(wire.Left.Revision==parent || wire.Left.Revision==child,"unexpected reconnect generation");
            return new(wire.Left.Revision==parent,null);
        }
        catch (Exception ex) { return new(false,ex.GetType().Name+" "+ex.Message); }
    }

    private static void PowerSweep(TestContext ctx,bool large)
    {
        List<DiskEvent> trace;
        byte[] evidence;
        string parent,child;
        using (var f=new Fixture(ctx))
        {
            parent=OldStoryPair(f).Hash;
            using var wire=new Cable(f,A,B,Codec);
            var (a,b)=StoryPlay(wire);
            foreach (var r in new[]{a,b}) { r.Enqueue(PairAward(r.Player)); r.Flush(); }
            wire.Host.PauseRestart=name=>wire.Host.Boundary(true,name);
            wire.Client.PauseRestart=name=>wire.Client.Boundary(true,name);
            var world=StoryWorld;
            if (large)
            {
                var noise=new byte[PairWire.Chunk];
                new Random(31976).NextBytes(noise);
                world=Image(Convert.ToBase64String(noise),0,new(Items:2),new(Items:2));
                True(world.Length>PairWire.Chunk,"world spans multiple chunks");
            }
            var disk=new DiskRecorder(f.Path);
            disk.Step("base",f.Path);
            PairFiles.AfterMove.Value=disk.Move;
            PairFiles.AfterIo.Value=disk.Step;
            try
            {
                wire.Left.Save(world,Summary,Hero(A,7,27));
                wire.Left.Flush();
                disk.Step("saved",f.Path);
                wire.Host.HoldRestart();
                wire.Synced();
                disk.Step("end",f.Path);
            }
            finally { PairFiles.AfterIo.Value=null; PairFiles.AfterMove.Value=null; }
            child=wire.Left.Revision!;
            True(child!=parent && child==wire.Right.Revision,"reference child");
            evidence=File.ReadAllBytes(Path.Combine(wire.Right.Store.Root,"local-confirmation.json"));
            trace=disk.Events;
            int chunks=trace.Count(e=>e.Op=="append");
            if (large) True(chunks>=2,"real multi-chunk transfer");
            ctx.Note($"world={world.Length} chunks={chunks} steps={trace.Count} unhooked=0");
        }

        // Reuse a cold meeting only for identical *complete* disk images.
        // Whether falling back to the parent is a loss depends on k, not m.
        var cache=new Dictionary<(string,string),Reopened>();
        string[] seats=[A.Value[4..],B.Value[4..]];
        foreach (bool legacy in large ? new[]{false} : new[]{true,false})
        {
            var steps=legacy ? LegacyWrites(trace) : trace;
            int saved=steps.FindIndex(e=>e.Op=="saved");
            True(saved>0,"Save+Flush mark");
            foreach (string model in new[]{"nofua","cut","fua","fua-norename"})
            {
                bool fua=model is "fua" or "fua-norename";
                int broken=0, lost=0, count=0;
                string? failure=null;
                var images=new Dictionary<(int,int,bool,Damage),SeatImage>();
                int[] barrier=[0,0], flush=[0,0];
                for (int k=0;k<steps.Count;k++)
                {
                    var e=steps[k];
                    for (int seat=0;seat<2;seat++)
                    {
                        if (model=="cut") barrier[seat]=k;
                        if (!e.Path.StartsWith(seats[seat]+Path.DirectorySeparatorChar,StringComparison.Ordinal)) continue;
                        if (e.Op=="flush") flush[seat]=e.Index;
                        if (e.Op=="flush" || fua && e.Op=="write-through" || model=="fua" && e.WriteThroughMove)
                            barrier[seat]=k;
                    }
                    SeatImage At(int seat,int m,bool crash,Damage damage)
                    {
                        // Each allowed m is at or beyond this seat's last flush.
                        bool lose=crash && model!="cut";
                        var key=(seat,m,lose,lose ? damage : Damage.Zero);
                        if (!images.TryGetValue(key,out var image))
                            images[key]=image=SeatAt(steps[m],seats[seat],lose ? flush[seat] : int.MaxValue,fua,legacy,damage);
                        return image;
                    }
                    foreach (var damage in Enum.GetValues<Damage>())
                    {
                        void TryImage(int h,int p,bool left,bool right)
                        {
                            var host=At(0,h,left,damage);
                            var peer=At(1,p,right,damage);
                            var key=(host.Key,peer.Key);
                            if (!cache.TryGetValue(key,out var result))
                                cache[key]=result=ColdMeeting(ctx,host,peer,parent,child,evidence);
                            count++;
                            bool loss=result.Parent && k>=saved;
                            if (result.Broken!=null) broken++;
                            if (loss) lost++;
                            if (loss || result.Broken!=null)
                                failure ??= $"k={k} {e.Op} {e.Path} host={h} peer={p} {damage} {result.Broken ?? "lost save"}";
                        }
                        for (int h=barrier[0];h<=k;h++) TryImage(h,k,true,false);
                        for (int p=barrier[1];p<=k;p++) TryImage(k,p,false,true);
                        foreach (int h in new[]{barrier[0],k}.Distinct())
                        foreach (int p in new[]{barrier[1],k}.Distinct()) TryImage(h,p,true,true);
                    }
                }
                var row=$"{(legacy?"pre-31976ca2":"current")} {model} images={count} broken={broken} lost-save={lost} {failure}";
                ctx.Note(row.TrimEnd());
                if (!legacy) True(broken==0 && lost==0,row);
            }
        }
        ctx.Note($"distinct cold meetings={cache.Count}");
    }

    public static void TestPairPowerLoss(TestContext ctx) => PowerSweep(ctx,false);
    public static void TestPairPowerLossLarge(TestContext ctx) => PowerSweep(ctx,true);

    // Interrupt the first repair itself. Unlike the simulated power loss,
    // this second fault is an exception at each recorded I/O boundary.
    public static void TestPairPowerRecovery(TestContext ctx)
    {
        foreach (bool waiting in new[]{false,true})
        {
            int steps=0;
            for (int cut=0;cut<=steps;cut++)
            {
                using var f=new Fixture(ctx);
                var good=OldStoryPair(f);
                string damaged;
                using (var s=f.Store(A.Value[4..],A,B))
                {
                    var files=new Dictionary<string,byte[]>(good.Files);
                    if (waiting) files.Remove(B.HeroFile);
                    var bad=waiting ? s.SaveDraft(Coop,true,Summary,files,[]) : s.Commit(Coop,true,Summary,files);
                    damaged=bad.Hash;
                    File.WriteAllBytes(Path.Combine(s.Root,waiting ? "drafts" : "generations",bad.Hash,PairStore.World),[]);
                }
                int reached=0;
                PairFiles.AfterIo.Value=(_,_)=>{ if (++reached==cut) throw new InterruptedWrite(); };
                try
                {
                    using var first=f.Store(A.Value[4..],A,B);
                    first.Waiting();
                    True(cut==0 && reached>0,"recovery fault reached");
                    steps=reached;
                }
                catch (InterruptedWrite) { Equal(cut,reached,"exact second fault"); }
                finally { PairFiles.AfterIo.Value=null; }
                using var retry=f.Store(A.Value[4..],A,B);
                Equal(good.Hash,retry.ReopenStoryHead()!.Hash,"retry selected only the intact ticket");
                True(retry.Waiting()==null,"damaged draft cannot come back");
                // A cut between rejection and the object move leaves the
                // original in place, excluded by its per-ticket rejection.
                string folder=Path.Combine(retry.Root,"quarantine");
                bool rejected=!waiting && retry.HasObject(damaged) &&
                    Directory.EnumerateFiles(Path.Combine(retry.Root,"rejected"),"*-"+damaged).Any();
                True(rejected || Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(),
                    "evidence retained at second fault "+cut);
            }
            ctx.Note($"{(waiting?"Waiting":"Recover")} second faults={steps}");
        }
    }
}
