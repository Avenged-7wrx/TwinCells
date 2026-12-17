using TwinCells.Pairs;
using static TwinCells.Tests.Offline.StoryDiskFixture;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Pairs
{
    // Test assembly only. Follow the session writer across Task.Run without
    // arming unrelated stores or leaving a crash switch in the product.
    internal static partial class PairFiles
    {
        internal static readonly AsyncLocal<Action<string,string>?> AfterIo = new();
        internal static readonly AsyncLocal<Action<string,string>?> AfterMove = new();
        static partial void DiskStep(string operation, string path) => AfterIo.Value?.Invoke(operation,path);
        static partial void DiskMove(string from, string to) => AfterMove.Value?.Invoke(from,to);
    }

    internal sealed partial class PairStore
    {
        static partial void DiskStep(string operation, string path) => PairFiles.AfterIo.Value?.Invoke(operation,path);
    }

    internal sealed partial class PairPartial
    {
        static partial void DiskStep(string operation, string path) => PairFiles.AfterIo.Value?.Invoke(operation,path);
    }
}

namespace TwinCells.Tests.Offline
{
    public static partial class PairTests
    {
        private sealed class InterruptedWrite : Exception { }

        public static void TestPairRestartRepairsLaggingPrefix(TestContext ctx)
        {
            using var f = new Fixture(ctx);
            var first = OldStoryPair(f);
            using (var wire = new Cable(f,A,B,Codec))
            {
                var (a,b) = StoryPlay(wire);
                foreach (var recorder in new[]{a,b}) recorder.Enqueue(PairAward(recorder.Player));
                wire.Left.Save(StoryWorld,Summary,Hero(A,7,27));
                wire.Left.Flush();
                OpenStoryWindow(wire);
                // Simulate an older store which certified only the previous parent.
                wire.Left.Store.CoverPrefix(first.Hash);
            }
            using (var wire = new Cable(f,A,B,Codec))
            {
                StoryPlay(wire);
                Equal(first.Hash,wire.Left.Store.VerifiedPrefix,"equal tips cannot prove the missing suffix");
                wire.Left.Save(StoryWorld,Summary,Hero(A,7,27));
                wire.Left.Flush();
                wire.Host.PauseRestart = name => wire.Host.Boundary(true,name);
                wire.Client.PauseRestart = name => wire.Client.Boundary(true,name);
                wire.Host.HoldRestart();
                wire.Synced();
            }
            using var cold = f.Store(A.Value[4..],A,B);
            Equal(cold.Head!.Hash,cold.VerifiedPrefix,"completed parent proof covered the published child on disk");
        }

        public static void TestPairRestartIoColdReopen(TestContext ctx)
        {
            // First obtain a reference child from a complete exchange. Then
            // interrupt the same exchange after each mutation, including each
            // seat's own HEAD rename, before any subsequent worker action.
            string? child = null;
            int steps = 0, split = 0;
            for (int cut = 0; cut <= steps; cut++)
            {
                using var f = new Fixture(ctx);
                var parent = OldStoryPair(f);
                int reached = 0, releases = 0;
                bool waiting = false, host = false, peer = false;
                using (var wire = new Cable(f,A,B,Codec))
                {
                    var (a,b) = StoryPlay(wire);
                    foreach (var recorder in new[]{a,b})
                    {
                        recorder.Enqueue(PairAward(recorder.Player));
                        recorder.Flush();
                    }
                    var left = wire.Left.Store.Root;
                    var right = wire.Right.Store.Root;
                    wire.Host.PauseRestart = name => wire.Host.Boundary(true,name);
                    wire.Client.PauseRestart = name => wire.Client.Boundary(true,name);
                    wire.Host.ReleaseRestart = wire.Client.ReleaseRestart = () => releases++;
                    PairFiles.AfterIo.Value = (op,path) => {
                        // Flush can itself finish retiring an already confirmed
                        // draft on error. Freeze the oracle at the injected cut.
                        if (cut != 0 && reached == cut) return;
                        if (op == "rename")
                        {
                            if (path == Path.Combine(left,"WAITING")) waiting = true;
                            if (path == Path.Combine(left,"HEAD")) host = true;
                            if (path == Path.Combine(right,"HEAD")) peer = true;
                        }
                        if (++reached == cut) throw new InterruptedWrite();
                    };
                    try
                    {
                        wire.Left.Save(StoryWorld,Summary,Hero(A,7,27));
                        wire.Left.Flush();
                        wire.Host.HoldRestart();
                        wire.Drain();
                        True(cut == 0 && waiting && host && peer && releases == 2,"complete reference publication");
                        child = wire.Left.Revision;
                        True(child != null && child != parent.Hash,"distinct confirmed child");
                        Equal(child,wire.Left.Store.VerifiedPrefix,"an equal peer still advertising the parent cannot rewind coverage");
                        Equal(child,wire.Right.Store.VerifiedPrefix,"receiver covered the child");
                        steps = reached;
                    }
                    catch (InterruptedWrite) { True(cut > 0 && reached == cut && releases == 0,$"cut {cut}, reached {reached}, releases {releases}"); }
                    finally { PairFiles.AfterIo.Value = null; }
                }
                if (host && !peer) split++;
                foreach (var local in new[]{A,B})
                {
                    using var cold = f.Store(local.Value[4..],local,local == A ? B : A);
                    bool published = local == A ? host : peer;
                    Equal(published ? child : parent.Hash,cold.ReopenStoryHead()!.Hash,$"cut {cut} {local} HEAD");
                    Equal(local == A && waiting && !host,cold.Waiting() != null,"recoverable WAITING only");
                    var lane = PairStoryStore.Local(cold,cold.Head,out var saved);
                    Equal(1L,lane.Count,"personal receipt preserved");
                    Equal(published ? 1L : 0L,saved.Count,"published lane follows the local HEAD");
                }
                if (waiting)
                {
                    using var retry = new Cable(f,A,B,Codec);
                    retry.Synced();
                    Equal(child,retry.Left.Revision,"cold meeting reaches precisely the reference child");
                }
            }
            True(split > 0,"covered the gap between the two publications");
            ctx.Note($"{steps} interruptions, {2*steps} cold seat checks, {split} between HEAD renames");
        }

        public static void TestPairWholeHeroBeforeEnd(TestContext ctx)
        {
            using var f = new Fixture(ctx);
            var old = OldStoryPair(f);
            Guid challenge;
            using (var wire = new Cable(f,A,B,Codec))
            {
                StoryPlay(wire);
                wire.Left.Save(StoryWorld,Summary,Hero(A,7,27));
                wire.Left.Flush();
                challenge = wire.Left.PendingChallenge!.Value;
                wire.Host.PauseRestart = name => wire.Host.Boundary(true,name);
                wire.Client.PauseRestart = name => wire.Client.Boundary(true,name);
                wire.Host.HoldRestart();
                while (!wire.Wire.Peek().Line.StartsWith("PAIR_END|") || !wire.Wire.Peek().Line.Contains("|hero|"))
                    wire.Step();
                var part = Path.Combine(wire.Left.Store.Root,"receive","hero.part");
                True(!File.Exists(part) && !File.Exists(part+".json"),"no transient whole answer on disk");
                True(wire.Left.HasPending && wire.Left.Revision == old.Hash && wire.Right.Revision == old.Hash,
                    "both seats still on the parent before END");
            }
            using (var retry = new Cable(f,A,B,Codec))
            {
                while (!retry.Wire.Peek().Line.StartsWith("PAIR_ASK|")) retry.Step();
                True(retry.Left.PendingChallenge is { } next && next != challenge,"cold challenge replaced");
                retry.Synced();
                Equal(old.Hash,retry.Right.Store.Head!.Manifest.Parent,"one confirmation after reconnect");
            }

            var chunk = new byte[PairWire.Chunk];
            string address = PairFiles.Hash(chunk);
            var partial = new PairPartial(f.Path,"hero",address);
            partial.Append(0,chunk.Length+1,address,chunk);
            var resumed = new PairPartial(f.Path,"hero",address);
            Equal(chunk.Length,resumed.Offset,"multi-chunk hero still resumes");
            byte[] tail = [7];
            resumed.Append(chunk.Length,chunk.Length+1,PairFiles.Hash(tail),tail);
            True(resumed.Read(chunk.Length+1).SequenceEqual(chunk.Append((byte)7)),"complete resumed answer");
            resumed.Clear();
        }
    }
}
