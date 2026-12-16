using System;
using System.Collections.Generic;
using TwinCells.Story;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

internal static class StoryCrossingTests
{
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static readonly StoryBinding Binding = new(new("coop-a", null, 7,
        new("lan:" + Id(1).ToString("N"), Id(11)), new("lan:" + Id(2).ToString("N"), Id(12)), 2),
        new(Id(3), 9, 1, 123, 0, "Throne", 1, "0", new(Id(4), 5, 6, 1, Id(7))));
    private static readonly StoryBody Baseline = new(Revision: 7, Snapshot: new(new(), new(), 0, 0));
    private static readonly StoryBody Intent = new(Source: 1, Revision: 7, Request: 1);
    private static readonly StoryBody Key = new(Source: 1, Action: 1, Revision: 7);
    private static readonly StoryBody Commit = Key with { Revision = 8 };
    private static readonly StoryOutcome Scene = new(StoryDisposition.Scene, new());
    private static readonly StoryOutcome Earned = new(StoryDisposition.Earned, new(StoryProgress.Bit(StoryItem.LadderKey)));
    private static readonly StoryBody Successor = Commit with { Successor = new("fresh", 10, 2, 456, 6, 1, 21, 31, 8) };

    // Publication allocates from the sender even while the other endpoint is waiting for delivery.
    private sealed class Pair
    {
        internal readonly StoryMachine H = new(Binding, true), R = new(Binding, false);
        internal StoryFrame Local(int seat, StoryKind kind, StoryBody body, StoryStatus expect = StoryStatus.Accepted)
        {
            var sender = seat == 1 ? H : R;
            var frame = new StoryFrame(kind, Binding, seat, sender.Next(kind, seat), body);
            Equal(expect, sender.Receive(frame, seat, true).Status, $"publish {kind} s{seat} #{frame.Sequence}");
            return frame;
        }
        internal StoryReceipt Deliver(StoryFrame f, List<(StoryFrame, StoryReceipt)>? released = null)
        {
            True(StoryWire.TryDecode(StoryWire.Encode(f), out var wire), "wire " + f.Kind);
            return (f.Sender == 1 ? R : H).Receive(wire, f.Sender, released: released);
        }
        internal StoryReceipt Send(int seat, StoryKind kind, StoryBody body)
        {
            var f = Local(seat, kind, body);
            if (seat == 1 && !StoryWire.Authority(kind)) return new(StoryStatus.Accepted);
            var receipt = Deliver(f);
            True(receipt.Success, $"receive {kind} s{seat} #{f.Sequence} got {receipt}");
            return receipt;
        }
        internal void Both(StoryKind k, StoryBody b) { Send(1, k, b); Send(2, k, b); }
        internal void Open(StoryRoute route)
        {
            Send(1, StoryKind.Baseline, Baseline);
            Both(StoryKind.Applied, new(Revision: 7));
            Send(1, StoryKind.SourceOpen, new(Source: 1, Revision: 7, Offer:
                new(route, StoryRoutes.Award(route) ? StoryItem.LadderKey : StoryItem.None, "first", 0)));
        }
        internal void Prepare(StoryRoute route)
        {
            Open(route);
            Send(2, StoryKind.Intent, Intent);
            Send(1, StoryRoutes.Award(route) ? StoryKind.Permit : StoryKind.EpisodePrepare, Key with { Picker = 2, Request = 1 });
        }
        internal void Episode(StoryRoute route)
        {
            Prepare(route);
            Both(StoryKind.Ready, Key);
            Send(1, StoryKind.Commit, Commit with { Results = new(Scene, Scene) });
        }
        internal StoryBody Step(StoryRoute route, int index) => Commit with { Index = index, Phase = StoryRoutes.Steps(route)[index] };
        internal void Finish(StoryBody step)
        {
            Both(StoryKind.Step, step);
            Both(StoryKind.Finished, step with { Reason = StoryReason.Watched });
            Send(1, StoryKind.Advance, step);
        }
        internal void FreeLanes()
        {
            Equal(H.Next(StoryKind.Advance, 1), R.Next(StoryKind.Advance, 1), "authority next");
            Equal(R.Next(StoryKind.Ready, 2), H.Next(StoryKind.Ready, 2), "partner next");
            True(!H.WaitingForGap && !R.WaitingForGap, "both lanes drained");
        }
        internal void SecondSource()
        {
            var open = new StoryBody(Source: 2, Revision: 8, Offer: new(StoryRoute.Vine, StoryItem.LadderKey, "second", 0));
            Send(1, StoryKind.SourceOpen, open);
            Send(2, StoryKind.Intent, new(Source: 2, Revision: 8, Request: 2));
            Send(1, StoryKind.Permit, new(Source: 2, Revision: 8, Request: 2, Picker: 2, Action: 2));
            FreeLanes();
        }
    }

    public static void TestCrossedDecline(TestContext ctx)
    {
        var p = new Pair();
        p.Prepare(StoryRoute.ThroneKing);
        var ready = p.Local(2, StoryKind.Ready, Key);
        p.Send(1, StoryKind.Abort, Key with { Reason = StoryReason.Declined });
        var retry = p.Local(2, StoryKind.Intent, Intent with { Request = 2 });
        Equal(StoryStatus.Gap, p.Deliver(retry).Status, "re-INTENT held until READY settles");
        var released = new List<(StoryFrame, StoryReceipt)>();
        var cancelled = p.Deliver(ready, released);
        Equal(p.R.Next(StoryKind.Ready, 2), p.H.Next(StoryKind.Ready, 2), "P1 READY consumed and re-INTENT drained");
        True(!cancelled.Success && cancelled.Reason == StoryReason.Declined, "cancelled witness never applied");
        Equal(cancelled, p.Deliver(ready), "immutable cancellation receipt");
        True(released.Count == 1 && released[0].Item1 == retry && released[0].Item2.Success, "exact released re-INTENT");
        p.Send(1, StoryKind.EpisodePrepare, Key with { Action = 2, Request = 2, Picker = 2 });
        p.Both(StoryKind.Ready, Key with { Action = 2 });
        p.FreeLanes();
    }

    public static void TestCrossedAwardIntents(TestContext ctx)
    {
        var p = new Pair();
        p.Open(StoryRoute.Vine);
        p.Local(1, StoryKind.Intent, Intent);
        var other = p.Local(2, StoryKind.Intent, Intent with { Request = 9 });
        var losing = p.Deliver(other);
        Equal(p.R.Next(StoryKind.Intent, 2), p.H.Next(StoryKind.Intent, 2), "P2 competing intent consumed before PERMIT");
        Equal(losing, p.Deliver(other), "same losing intent returns its original outcome");
        p.Send(1, StoryKind.Permit, Key with { Request = 1, Picker = 1 });
        p.Both(StoryKind.Ready, Key);
        p.Local(1, StoryKind.Observed, Key with { Witness = Earned });
        p.Send(1, StoryKind.Commit, Commit with { Results = new(Earned, Earned) });
        Equal(8L, p.H.Revision, "one host award"); Equal(8L, p.R.Revision, "one partner award");
        p.FreeLanes();
    }

    public static void TestCrossedPartnerWitnesses(TestContext ctx)
    {
        StoryKind[] kinds = [StoryKind.Observed, StoryKind.Step, StoryKind.Finished, StoryKind.SkipVote,
            StoryKind.Applied, StoryKind.Durable, StoryKind.Saved, StoryKind.SuccessorReady];
        foreach (var k in kinds)
        {
            var p = new Pair();
            bool award = k == StoryKind.Observed;
            const StoryRoute route = StoryRoute.FountainCredits;
            var body = Commit;
            if (award)
            {
                p.Prepare(StoryRoute.Vine); p.Both(StoryKind.Ready, Key);
                body = Key with { Witness = Earned };
            }
            else
            {
                p.Episode(route);
                if (k is StoryKind.Step or StoryKind.Finished or StoryKind.SkipVote)
                {
                    p.Finish(p.Step(route, 0)); body = p.Step(route, 1);
                    if (k != StoryKind.Step) p.Both(StoryKind.Step, body);
                    if (k == StoryKind.Finished) body = body with { Reason = StoryReason.Watched };
                }
                if (k is StoryKind.Saved or StoryKind.SuccessorReady)
                    for (int i = 0; i < StoryRoutes.Steps(route).Length; i++) p.Finish(p.Step(route, i));
                if (k is StoryKind.Durable or StoryKind.Saved or StoryKind.SuccessorReady) p.Both(StoryKind.Applied, Commit);
                if (k is StoryKind.Saved or StoryKind.SuccessorReady) p.Both(StoryKind.Durable, Commit);
                if (k == StoryKind.SuccessorReady)
                {
                    p.Both(StoryKind.Saved, Commit);
                    p.Send(1, StoryKind.SuccessorPrepare, Successor); body = Successor;
                }
            }
            var issued = p.Local(2, k, body);
            p.Send(1, StoryKind.Abort, (award ? Key : Commit) with { Reason = StoryReason.Declined });
            var cancelled = p.Deliver(issued);
            p.FreeLanes();
            True(!cancelled.Success && cancelled.Reason == StoryReason.Declined, k + " crosses ABORT");
            Equal(cancelled, p.Deliver(issued), k + " replay cannot become successful");
            True(p.H.Evidence(1, 1, k, 2, body.Index) == null, k + " never applied to aborted host action");
        }
        ctx.Note("all eight remaining partner witnesses were issued on their own lane before ABORT");
    }

    public static void TestCrossedCreditsFinish(TestContext ctx)
    {
        var p = new Pair();
        const StoryRoute route = StoryRoute.FountainCredits;
        p.Episode(route);
        p.Finish(p.Step(route, 0));
        var credits = p.Step(route, 1);
        p.Both(StoryKind.Step, credits);
        p.Send(2, StoryKind.SkipVote, credits);
        var natural = p.Local(2, StoryKind.Finished, credits with { Reason = StoryReason.Watched });
        p.Local(1, StoryKind.SkipVote, credits);
        var skip = p.Local(1, StoryKind.Advance, credits with { Reason = StoryReason.NativeSkip });
        var permission = p.Deliver(skip);
        Equal(p.H.Next(StoryKind.Advance, 1), p.R.Next(StoryKind.Advance, 1), "P3 crossed permission consumed");
        Equal(permission, p.Deliver(skip), "finished player cannot invoke native skip on replay");
        True(p.Deliver(natural).Success, "partner's genuine finish reaches host");
        p.Local(1, StoryKind.Finished, credits with { Reason = StoryReason.Watched });
        var close = p.Send(1, StoryKind.Advance, credits);
        Equal(StoryReason.Watched, close.Reason, "one shared watched decision");
        foreach (var m in new[] {p.H, p.R})
            Equal(natural.Body, m.Evidence(1, 1, StoryKind.Finished, 2, 1), "actual local viewing");
        p.Finish(p.Step(route, 2));
        p.Both(StoryKind.Applied, Commit); p.Both(StoryKind.Durable, Commit); p.Both(StoryKind.Saved, Commit);
        p.Send(1, StoryKind.SuccessorPrepare, Successor); p.Both(StoryKind.SuccessorReady, Successor);
        p.Send(1, StoryKind.SuccessorCommit, Successor);
        p.FreeLanes();
    }

    public static void TestOverflowThenReserve(TestContext ctx)
    {
        var p = new Pair();
        p.Episode(StoryRoute.ThroneKing);
        var tooFar = p.Local(2, StoryKind.Step, p.Step(StoryRoute.ThroneKing, 3), StoryStatus.Recover);
        Equal(StoryReason.Overflow, p.Deliver(tooFar).Reason, "P4 bounded overflow on host");
        p.Send(1, StoryKind.Abort, Commit with { Reason = StoryReason.Overflow });
        p.SecondSource();
    }

    public static void TestOverflowCrossedAbort(TestContext ctx)
    {
        var p = new Pair();
        p.Episode(StoryRoute.ThroneKing);
        var tooFar = p.Local(2, StoryKind.Step, p.Step(StoryRoute.ThroneKing, 3), StoryStatus.Recover);
        p.Send(1, StoryKind.Abort, Commit with { Reason = StoryReason.MissingActor });
        var settled = p.Deliver(tooFar);
        Equal(StoryReason.MissingActor, settled.Reason, "P5 host abort controls the final reason");
        Equal(settled, p.Deliver(tooFar), "late overflow replay");
        p.SecondSource();
    }
}
