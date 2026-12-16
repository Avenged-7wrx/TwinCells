using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Story;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

internal static class StoryTests
{
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static StoryBinding Binding() => new(new("coop-a", new string('a',64), 7,
        new("lan:" + Id(1).ToString("N"), Id(11)), new("lan:" + Id(2).ToString("N"), Id(12)), 2),
        new(Id(3), 9, 1, 123, 0, "Throne", 1, "0", new(Id(4), 5, 6, 1, Id(7))));
    private static readonly StoryProgress Empty = StoryProgress.Empty;
    private static readonly StoryOutcome Earned = new(StoryDisposition.Earned, new(StoryProgress.Bit(StoryItem.LadderKey)));
    private static readonly StoryOutcome Owned = new(StoryDisposition.Owned, Empty), Scene = new(StoryDisposition.Scene, Empty);
    private static readonly StoryBody Baseline = new(Revision: 7, Snapshot: new(Empty, Empty, 0, 0));
    private static readonly StoryBody Open = new(Source: 1, Revision: 7, Offer: new(StoryRoute.Vine,StoryItem.LadderKey,"guardian",0));
    private static readonly StoryBody Intent = new(Source: 1, Revision: 7, Request: 1);
    private static readonly StoryBody Key = new(Source: 1, Action: 1, Revision: 7), Committed = Key with { Revision = 8 };
    private sealed class Flow(bool host = true)
    {
        internal readonly StoryBinding B = Binding();
        internal readonly StoryMachine M = new(Binding(), host);
        internal StoryFrame Frame(StoryKind k, int seat, StoryBody body, StoryBinding? world = null) =>
            new(k, world ?? B, seat, M.Next(k,seat), body);
        internal StoryReceipt Send(StoryKind k, int seat, StoryBody body, StoryStatus status = StoryStatus.Accepted,
            StoryBinding? world = null)
        {
            var f = Frame(k,seat,body,world);
            if (StoryWire.Valid(f))
            {
                True(StoryWire.TryDecode(StoryWire.Encode(f), out var decoded), "decode " + k);
                Equal(f, decoded, "round trip " + k);
                f = decoded;
            }
            var receipt = M.Receive(f, seat, seat == M.LocalSeat);
            Equal(status,receipt.Status,k + " seat " + seat);
            return receipt;
        }
        internal void Both(StoryKind k, StoryBody b)
        {
            if (host) Send(k,1,b);
            Send(k,2,b);
        }
        internal void Start(StorySource? source = null)
        {
            Send(StoryKind.Baseline,1,Baseline);
            Both(StoryKind.Applied,new(Revision:7));
            Send(StoryKind.SourceOpen,1,source == null ? Open : Open with { Offer=source });
            Send(StoryKind.Intent,2,Intent);
            Send(source == null ? StoryKind.Permit : StoryKind.EpisodePrepare,1,Key with { Picker=2, Request=1 });
        }
        internal void Episode(StoryRoute route)
        {
            Start(new(route,StoryItem.None,"fixture",0));
            Both(StoryKind.Ready,Key);
            Send(StoryKind.Commit,1,Committed with { Results=new(Scene,Scene) });
            Both(StoryKind.Applied,Committed);
        }
        internal void Finish(StoryBody step)
        {
            Both(StoryKind.Step,step);
            Both(StoryKind.Finished,step with { Reason=StoryReason.Watched });
            Send(StoryKind.Advance,1,step);
        }
    }

    public static void TestClientFirstAndDuplicateReceipts(TestContext ctx)
    {
        foreach (bool host in new[] {true,false})
        {
            var f = new Flow(host);
            f.Start();
            if (host)
            {
                var other = f.Send(StoryKind.Intent,1,Intent,StoryStatus.Duplicate);
                Equal(1L,other.Action,"both intents select one action");
                f.Send(StoryKind.Observed,1,Key with { Witness=Earned },StoryStatus.Rejected);
            }
            f.Both(StoryKind.Ready,Key);
            var commit = Committed with { Results=new(Owned,Earned) };
            f.Send(StoryKind.Commit,1,commit,StoryStatus.Rejected);
            f.Send(StoryKind.Observed,2,Key with { Witness=Earned });
            f.Send(StoryKind.Commit,1,commit with { Results=new(Earned,Owned) },StoryStatus.Rejected);
            var packet = f.Frame(StoryKind.Commit,1,commit);
            f.Send(StoryKind.Commit,1,commit);
            Equal(StoryStatus.Duplicate,f.M.Receive(packet,1,host).Status,"same sequence and content");
            var again = f.Send(StoryKind.Commit,1,commit,StoryStatus.Duplicate);
            Equal(commit.Results,again.Results,"prior exact per-player outcomes");
            f.Send(StoryKind.Commit,1,commit with { Results=new(Earned,Owned) },StoryStatus.Rejected);
            f.Send(StoryKind.Saved,2,Committed,StoryStatus.Rejected);
            f.Both(StoryKind.Applied,Committed);
            f.Send(StoryKind.Saved,2,Committed,StoryStatus.Rejected);
            f.Both(StoryKind.Durable,Committed);
            f.Both(StoryKind.Saved,Committed);
            Equal(8L,f.M.Revision,"one earned revision");
            if (host) Equal(commit.Results,f.Send(StoryKind.Intent,1,Intent,StoryStatus.Duplicate).Results,"late intent");
        }
        ctx.Note("host and replica, picker-only witness, one commit, three independent receipt stages");
    }

    public static void TestBindingsAndSeatReuse(TestContext ctx)
    {
        var b = Binding(); var s=b.Store; var w=b.World; var t=w.Ticket;
        StoryBinding[] wrong = [b with { Store=s with { PairKey=null } },b with { Store=s with { PairKey=new string('b',64) } },
            b with { Store=s with { CoopId="other" } }, b with { Store=s with { BaseRevision=6 } },
            b with { Store=s with { Partner=s.Partner with { Slot=Id(18) } } },
            b with { Store=s with { Host=s.Host with { Slot=Id(22) } } },
            b with { Store=s with { Partner=s.Partner with { Id="lan:"+Id(88).ToString("N") } } },
            b with { Store=s with { PartnerSeat=3 } }, b with { World=w with { Session=Id(8) } },
            b with { World=w with { Run=12 } }, b with { World=w with { Launch=2 } }, b with { World=w with { Seed=124 } },
            b with { World=w with { Restart=1 } }, b with { World=w with { Entry=3 } },
            b with { World=w with { Branch="3" } }, b with { World=w with { Level="Other" } },
            b with { World=w with { Ticket=t with { Epoch=8 } } }, b with { World=w with { Ticket=t with { Generation=7 } } },
            b with { World=w with { Ticket=t with { Floor=13 } } }, b with { World=w with { Ticket=t with { RunNonce=Id(15) } } },
            b with { World=w with { Ticket=t with { Connection=Id(19) } } }];
        var m = new StoryMachine(b,false);
        foreach (var address in wrong)
            Equal(StoryStatus.Rejected,m.Receive(new(StoryKind.Baseline,address,1,1,Baseline),1).Status,"foreign binding " + address);
        var frame=new StoryFrame(StoryKind.Baseline,b,1,1,Baseline);
        Equal(StoryStatus.Rejected,m.Receive(frame,2).Status,"claimed host on client seat");
        Equal(StoryStatus.Rejected,new StoryMachine(b,true).Receive(frame,1).Status,"remote claiming host");
        var revisit = new StoryMachine(wrong[13],false);
        Equal(StoryStatus.Rejected,revisit.Receive(frame,1).Status,"late A after A-B-A with same seed");
        var rejoin = new StoryMachine(wrong[^1],false);
        Equal(StoryStatus.Rejected,rejoin.Receive(frame,1).Status,"old packet for reused seat");
        Equal(StoryStatus.Accepted,rejoin.Receive(frame with { Binding=wrong[^1] },1).Status,"new connection");
        ctx.Note(wrong.Length + " binding substitutions; same-name revisit, role spoof and reused seat");
    }

    public static void TestOrderedWindowAndTombstones(TestContext ctx)
    {
        var f=new Flow(false);
        var first=f.Frame(StoryKind.Baseline,1,Baseline with { Snapshot=new(Empty,Empty,2,2) });
        var future=first with { Sequence=3 };
        Equal(StoryStatus.Gap,f.M.Receive(future,1).Status,"gapped seq");
        Equal(1L,f.M.Receive(future,1).MissingSequence,"request missing seq");
        Equal(StoryStatus.Rejected,f.M.Receive(future with { Body=Baseline },1).Status,"conflicting future seq");
        Equal(StoryStatus.SnapshotRequired,f.M.Receive(first with {Sequence=100},1).Status,"far future seq");
        Equal(StoryStatus.Accepted,f.M.Receive(first,1).Status,"first");
        Equal(StoryStatus.Duplicate,f.M.Receive(first with {Sequence=2},1).Status,"baseline retry and drain");
        Equal(4L,f.M.Next(StoryKind.Baseline,1),"contiguous after replay");
        f.Send(StoryKind.Applied,2,new(Revision:7));
        f.Send(StoryKind.SourceOpen,1,Open with {Source=2},StoryStatus.Rejected);
        f.Send(StoryKind.SourceOpen,1,Open with {Source=4},StoryStatus.Rejected);
        f.Send(StoryKind.SourceOpen,1,Open with {Source=67},StoryStatus.SnapshotRequired);
        f.Send(StoryKind.SourceOpen,1,Open with {Source=3});
        for(int i=0;i<StoryWire.Window;i++) f.Send(StoryKind.SourceOpen,1,Open with {Source=3},StoryStatus.Duplicate);
        Equal(StoryStatus.Rejected,f.M.Receive(first,1).Status,"retired sequence");
    }

    public static void TestStepGapsVotesAndOverflow(TestContext ctx)
    {
        var f=new Flow(); f.Episode(StoryRoute.ThroneKing);
        var steps=StoryRoutes.Steps(StoryRoute.ThroneKing);
        var s0=Committed with { Phase=steps[0] };
        var s1=Committed with { Phase=steps[1],Index=1 };
        var credits=Committed with { Phase=steps[2],Index=2 };
        f.Send(StoryKind.Finished,2,s1 with {Reason=StoryReason.Watched},StoryStatus.Gap);
        f.Send(StoryKind.Step,2,s1,StoryStatus.Gap);
        f.Send(StoryKind.Step,1,s0 with {Phase=StoryPhase.Credits},StoryStatus.Rejected);
        f.Send(StoryKind.Advance,1,s0,StoryStatus.Rejected);
        f.Finish(s0);
        f.Send(StoryKind.Step,2,s1,StoryStatus.Duplicate);
        f.Send(StoryKind.Finished,2,s1 with {Reason=StoryReason.Watched},StoryStatus.Duplicate);
        f.Send(StoryKind.Step,1,s1);
        f.Send(StoryKind.Finished,1,s1 with {Reason=StoryReason.Watched});
        f.Send(StoryKind.Advance,1,s1);
        f.Both(StoryKind.Step,credits);
        f.Send(StoryKind.SkipVote,2,credits);
        f.Send(StoryKind.Advance,1,credits with {Reason=StoryReason.NativeSkip},StoryStatus.Rejected);
        f.Send(StoryKind.Finished,2,credits with {Reason=StoryReason.NativeSkip},StoryStatus.Rejected);
        f.Send(StoryKind.SkipVote,1,credits);
        f.Send(StoryKind.Advance,1,credits with {Reason=StoryReason.NativeSkip});
        f.Both(StoryKind.Finished,credits with {Reason=StoryReason.NativeSkip});
        f.Send(StoryKind.Advance,1,credits with {CreditsOutcome=StoryReason.NativeSkip});
        var overflow=new Flow(); overflow.Episode(StoryRoute.ThroneKing);
        var r=overflow.Send(StoryKind.Step,2,Committed with {Index=3,Phase=steps[3]},StoryStatus.Recover);
        Equal(StoryReason.Overflow,r.Reason,"bounded future storage");
        overflow.Send(StoryKind.Step,1,s0,StoryStatus.Stale);
        ctx.Note("2 future phases, exact receipts, two votes plus native finishes, recoverable overflow");
    }

    public static void TestSuccessorBothDisksAndFreshWorld(TestContext ctx)
    {
        var f=new Flow(); f.Episode(StoryRoute.TimeKeeperKickBack);
        var s=new StorySuccessor("coop-new",10,2,456,6,1,21,31,8);
        var body=Committed with {Successor=s};
        f.Send(StoryKind.SuccessorPrepare,1,body,StoryStatus.Rejected);
        int i=0;
        foreach(var phase in StoryRoutes.Steps(StoryRoute.TimeKeeperKickBack)) f.Finish(Committed with {Index=i++,Phase=phase});
        f.Both(StoryKind.Durable,Committed); f.Send(StoryKind.Saved,1,Committed);
        f.Send(StoryKind.SuccessorPrepare,1,body,StoryStatus.Rejected);
        f.Send(StoryKind.Saved,2,Committed);
        f.Send(StoryKind.SuccessorPrepare,1,body with {Successor=s with {Seed=123}},StoryStatus.Rejected);
        f.Send(StoryKind.SuccessorPrepare,1,body);
        f.Send(StoryKind.SuccessorReady,2,body with {Successor=s with {Seed=333}},StoryStatus.Rejected);
        f.Send(StoryKind.SuccessorReady,1,body); f.Send(StoryKind.SuccessorCommit,1,body,StoryStatus.Rejected);
        f.Send(StoryKind.SuccessorReady,2,body); f.Send(StoryKind.SuccessorCommit,1,body);
        var next=f.B with { Store=f.B.Store with {CoopId=s.CoopId,BaseRevision=s.Checkpoint},
            World=f.B.World with {Run=s.Run,Launch=s.Launch,Seed=s.Seed,Restart=s.Generation,Level="PrisonStart",
                Ticket=f.B.World.Ticket with {Epoch=s.Epoch,RunNonce=Id(111)} } };
        True(!f.M.EnterSuccessor(next with {World=next.World with {Run=11}}),"wrong descriptor");
        True(f.M.EnterSuccessor(next),"fresh descriptor");
        var live=body with {SeedSequence=22,GraphSequence=32};
        f.Send(StoryKind.SuccessorLive,1,live,StoryStatus.Rejected);
        f.Send(StoryKind.SuccessorLive,1,live with {SeedSequence=21},StoryStatus.Rejected,next);
        f.Send(StoryKind.SuccessorLive,1,live,world:next);
        f.Send(StoryKind.SuccessorLive,2,live with {GraphSequence=33},StoryStatus.Rejected,next);
        f.Send(StoryKind.SuccessorLive,2,live,world:next);
        Equal(live,f.M.Evidence(1,1,StoryKind.SuccessorLive,2),"participant-addressed live receipt");
    }

    public static void TestAbortAndSourceIsolation(TestContext ctx)
    {
        var f=new Flow(); f.Start();
        f.Send(StoryKind.Abort,1,Key with {Reason=StoryReason.Declined});
        f.Send(StoryKind.Abort,1,Key with {Reason=StoryReason.Declined},StoryStatus.Duplicate);
        f.Send(StoryKind.Intent,2,Intent,StoryStatus.Duplicate);
        f.Send(StoryKind.DeclineSettled,2,Key);
        f.Send(StoryKind.Intent,2,Intent with {Request=2});
        f.Send(StoryKind.Permit,1,Key with {Request=2,Picker=2},StoryStatus.Rejected);
        f.Send(StoryKind.Permit,1,Key with {Action=2,Request=2,Picker=2});
        f.Send(StoryKind.Ready,2,Key,StoryStatus.Stale);
        f.Send(StoryKind.Ready,2,Key with {Action=2,Source=2},StoryStatus.Rejected);
        f.Send(StoryKind.Ready,2,Key with {Action=2});
    }

    public static void TestReleasedWitnessDelivery(TestContext ctx)
    {
        var f = new Flow(); f.Episode(StoryRoute.ThroneKing);
        var step = Committed with { Phase=StoryPhase.NextScene, Index=1 };
        var presented = f.Frame(StoryKind.Step,2,step);
        var finished = presented with { Kind=StoryKind.Finished, Sequence=presented.Sequence+1,
            Body=step with { Reason=StoryReason.Watched } };
        Equal(StoryStatus.Gap,f.M.Receive(finished,2).Status,"missing sender sequence");
        var released=new List<(StoryFrame Frame,StoryReceipt Receipt)>();
        Equal(StoryStatus.Gap,f.M.Receive(presented,2,released:released).Status,"future native step");
        Equal(finished,released.Single().Frame,"released sequence addressed to its original sender");
        Equal(StoryStatus.Gap,f.M.Receive(presented,2).Status,"unpresented future retry stays pending");
        var first=Committed with {Phase=StoryPhase.KillKingCinem};
        f.Both(StoryKind.Step,first);
        f.Both(StoryKind.Finished,first with {Reason=StoryReason.Watched});
        released.Clear();
        Equal(StoryStatus.Accepted,f.M.Receive(f.Frame(StoryKind.Advance,1,first),1,true,released).Status,"advance");
        True(released.Select(e=>e.Frame).SequenceEqual(new[]{presented,finished}) && released.All(e=>e.Receipt.Success),
            "journal subscriber sees both buffered witnesses exactly once in native order");
        Equal(StoryStatus.Duplicate,f.M.Receive(presented,2).Status,"applied retry");
        var g=new Flow();
        g.Send(StoryKind.Baseline,1,Baseline); g.Both(StoryKind.Applied,new(Revision:7));
        g.Send(StoryKind.SourceOpen,1,Open);
        g.Send(StoryKind.SourceOpen,1,Open with {Source=2},StoryStatus.Rejected);
        g.Send(StoryKind.SourceOpen,1,Open with {Source=2,Offer=Open.Offer! with {Ordinal=1}});
    }

    public static void TestCodecBoundsAndRoutePins(TestContext ctx)
    {
        var b=Binding(); var f=new StoryFrame(StoryKind.Baseline,b,1,1,Baseline);
        var line=StoryWire.Encode(f);
        foreach(var bad in new[] {line+" ",line.Replace("\"Sender\":1","\"Sender\":1,\"Sender\":1"),line.Replace("\"Kind\":1","\"Kind\":99"),
            line.Replace("Throne",new string('x',129)),line.Replace("Throne","x|y"),line.Replace("guardian","x")+"\n",
            StoryWire.Prefix + new string('x',4096),line.Replace("\"Body\":","\"Other\":")})
            True(!StoryWire.TryDecode(bad,out _),"malformed input");
        True(!StoryWire.Valid(f with {Body=Baseline with {Picker=2}}),"irrelevant payload");
        True(!StoryWire.Valid(f with {Body=Baseline with {Snapshot=new(new(1<<13),Empty,0,0)}}),"unknown item bit");
        foreach(var route in Enum.GetValues<StoryRoute>())
        {
            bool award=StoryRoutes.Award(route);
            True(Enumerable.Range(0,14).Any(item=>StoryRoutes.Valid(new(route,(StoryItem)item,"source",0))),"legal source "+route);
            True(award == StoryRoutes.Steps(route).IsEmpty,"route kind "+route);
        }
        Equal(StoryPhase.StartCollectorFightAlt,StoryRoutes.Steps(StoryRoute.CollectorRepeat)[0],"repeat collector native branch");
        True(!StoryRoutes.Terminal(StoryRoute.DraculaPhase) && !StoryRoutes.Terminal(StoryRoute.GiantDeath4),"arena/phase paths");
        True(!StoryRoutes.Valid(new(StoryRoute.HandOrb,StoryItem.BossRune5,"orb",0)),"no Hand BC5");
        True(!StoryRoutes.Valid(new(StoryRoute.HandNote,StoryItem.BossRune4,"note",0)),"note grants no orb");
        True(!StoryRoutes.PhaseResults(StoryPhase.Note,new(Earned,Earned)),"note grants no effects");
        ctx.Note(Enum.GetValues<StoryKind>().Length+" message kinds; "+Enum.GetValues<StoryRoute>().Length+" typed routes");
    }
}
