using TwinCells.Pairs;

namespace TwinCells.Tests.Offline;

// The few entry points that the PAIR part 2 fix 1 regressions reach through. A red run against e0a69c2 compiles the
// same regression bodies with a replacement of this one file that maps each entry point to that build's behaviour
// (offline verification).
public static partial class PairTests
{
    private static bool Unattested(PairView v) => v.Unattested;
    private static bool PeerPending(PairView v) => v.PeerPending;
    private static void KeepAside(PairExchange x) => x.SetAside();
    private static IReadOnlyList<PairManifest> KeptAside(PairStore s) => s.AsideDrafts();
    private static PairView IdleView(PairSession s) => PairExchange.Idle(s);
    private static bool RecoveryNotice(PairStore s) => s.DraftRecovered;
    private static void RetireWorker(Task worker) => PairMode.Retire(worker, null, false)();
    private static Action RetireSession(Task worker, PairSession? session, bool release) => PairMode.Retire(worker, session, release);
    private static Task Retiring => PairMode.Retiring;
}
