using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using TwinCells.Modes.SharedLoot;

public static partial class SharedLootFix1
{
    // Same prepared payload, 32 warm drops and rotated 9 x 1200 batches as the
    // design timer. The two publication channels exchange their actual handshake.
    static void PublicationBudget()
    {
        var world=Get<LootWorld>(server.Run,"world");
        string image=Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "[{\"Kind\":\"TwinDaggers\",\"Level\":4,\"Ammo\":-1,\"Slot\":-1,\"Active\":[],\"Inactive\":[],\"Pair\":-1,\"Alt\":-1}]"));
        var items=new[]{Gold,Gold with {Kind=SliceKind.Gem},Gold with {Kind=SliceKind.Cell},
            Gold with {Kind=SliceKind.Equipment,Value=0,Item=image}};
        var samples=items.Select(_=>new List<(double Host,double Client,double HostUs,double ClientUs)>()).ToArray();
        const int count=1200;
        (double,double,double,double) Measure(LootSpawn item)
        {
            var packets=new List<string>(count+16);
            var replies=new List<string>();
            var h=new LootChannel(true,world.Coop,packets.Add,(_,_)=>{},_=>{});
            var c=new LootChannel(false,world.Coop,replies.Add,(_,_)=>{},_=>{});
            var hostLink=server.Link;
            var peerLink=peer.Link;
            h.Enter(world,hostLink);
            c.Enter(world,peerLink);
            for(int i=0;i<32 && (!h.Settled || !c.Settled);i++){
                c.Flush();
                foreach(string r in replies)h.Receive(hostLink,2,r);
                replies.Clear();
                h.Flush();
                foreach(string r in packets)c.Receive(peerLink,1,r);
                packets.Clear();
            }
            Want(h.Settled && c.Settled,"publication peers did not reach END");
            for(int i=0;i<32;i++){h.Author(item);h.Flush();c.Receive(peerLink,1,packets[^1]);}
            packets.Clear();
            long t0=Stopwatch.GetTimestamp(), b0=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<count;i++){h.Author(item);h.Flush();}
            long t1=Stopwatch.GetTimestamp(), b1=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<count;i++)c.Receive(peerLink,1,packets[i]);
            long t2=Stopwatch.GetTimestamp(), b2=GC.GetAllocatedBytesForCurrentThread();
            Want(packets.Count==count && !h.Faulted && !c.Faulted,"incomplete publication batch");
            double us=1e6/Stopwatch.Frequency/count;
            return ((b1-b0)/(double)count,(b2-b1)/(double)count,(t1-t0)*us,(t2-t1)*us);
        }
        foreach(var item in items)Measure(item);
        for(int round=0;round<9;round++)
            for(int step=0;step<items.Length;step++){
                int i=(round+step)%items.Length;
                samples[i].Add(Measure(items[i]));
            }
        bool ok=true;
        for(int i=0;i<items.Length;i++){
            var batch=samples[i];
            double host=batch.Select(x=>x.Host).Order().ElementAt(4), client=batch.Select(x=>x.Client).Order().ElementAt(4);
            double hostUs=batch.Select(x=>x.HostUs).Order().ElementAt(4), clientUs=batch.Select(x=>x.ClientUs).Order().ElementAt(4);
            Console.WriteLine(FormattableString.Invariant($"OBSERVED {items[i].Kind} host={host:F1} B/{hostUs:F3} us client={client:F1} B/{clientUs:F3} us"));
            bool equipment=items[i].Kind==SliceKind.Equipment;
            ok &= host<=(equipment?3840:3072) && client<=(equipment?2304:1536);
        }
        Want(ok,"publication allocation budget");
    }
}
