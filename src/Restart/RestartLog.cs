using Serilog;

namespace TwinCells.Restart;

internal static class RestartLog
{
    internal static void Begin(ILogger? log, long g, string role, int seed) =>
        log?.Information("[NetMod][Restart] begin g={G} role={Role:l} runSeed={Seed}", g, role, seed);

    internal static void Claim(ILogger? log, long g, long seed, long graph) =>
        log?.Information("[NetMod][Restart] claim g={G} level=PrisonStart seedSeq={SeedSeq} graphSeq={GraphSeq}", g, seed, graph);

    internal static void Launch(ILogger? log, long g, string role) =>
        log?.Information("[NetMod][Restart] launch g={G} role={Role:l}", g, role);

    internal static void Applied(ILogger? log, long g, long seed, long graph, double rng) =>
        log?.Information("[NetMod][Restart] applied g={G} level=PrisonStart seedSeq={SeedSeq} graphSeq={GraphSeq} postRand={PostRand:R}", g, seed, graph, rng);

    internal static void Commit(ILogger? log, long g, string role) =>
        log?.Information("[NetMod][Restart] commit g={G} role={Role:l}", g, role);

    internal static void Fail(ILogger? log, long g, string phase, string reason) =>
        log?.Warning("[NetMod][Restart] fail g={G} phase={Phase:l} reason={Reason:l}", g, phase, reason);

    internal static void Reject(ILogger? log, long g, string reason) =>
        log?.Warning("[NetMod][Restart] reject g={G} reason={Reason:l}", g, reason);
}
