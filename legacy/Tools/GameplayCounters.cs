// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod.Tools;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod;

// Game thread only. Slot zero is the local hero. The four network ids have separate
// clocks so overlapping downs, retries and successive windows cannot borrow a timestamp.
internal struct RecoveryCounters
{
    private struct Episode
    {
        internal long Down, Sent, Up, Respawn;
    }

    [InlineArray(5)]
    private struct Episodes { private Episode first; }
    private Episodes seats;

    private static readonly PerfCounters.Counter Local = new("local"), Remote = new("remote"),
        Repairs = new("repairs"), Scanned = new("scanned"), Repaired = new("repaired"),
        Requests = new("request"), Sends = new("sent"), Accepted = new("accept"),
        Ups = new("remoteUp"), Resumed = new("resume"), PeerResumed = new("remoteResume");
    private static readonly PerfCounters.Histogram Conversion = new("conversionMs"),
        CineDelay = new("cineDelayMs"), PeerDelay = new("remoteCineDelayMs"),
        Cine = new("cineStartMs"), PeerCine = new("remoteCineStartMs"),
        Sweep = new("repairMs"), Notify = new("notifyMs"),
        Hold = new("holdMs"), Validate = new("acceptMs"), RoundTrip = new("requestToUpMs"),
        Reset = new("resetMs"), Stop = new("stopCineMs"), Physics = new("physicsMs"),
        Snap = new("snapMs"), Heal = new("healMs"), Send = new("sendUpMs"),
        Removal = new("localCorpseMs"), PeerRemoval = new("remoteCorpseMs"),
        DisposePeer = new("remoteDisposeMs"), RestorePeer = new("avatarMs"),
        Restore = new("respawnMs"), PeerRestore = new("remoteRespawnMs"),
        Resume = new("playoutMs"), PeerResume = new("remotePlayoutMs");

    static RecoveryCounters()
    {
        try
        {
            PerfCounters.Register(FrameLog.Downed, Local, Remote, Repairs, Scanned, Repaired,
                Conversion, CineDelay, PeerDelay, Cine, PeerCine, Notify, Sweep);
            PerfCounters.Register(FrameLog.Revive, Sends, Requests, Accepted, Ups, Resumed, PeerResumed,
                Hold, Validate, RoundTrip, Reset, Stop, Physics, Snap, Heal, Send, Removal, PeerRemoval,
                DisposePeer, RestorePeer, Restore, PeerRestore, Resume, PeerResume);
        }
        catch (Exception) { /* Diagnostics cannot prevent startup or a revive. */ }
    }

    internal static void WarmUp() { } // Run registration once, away from the first death.

    internal readonly struct Span(PerfCounters.Histogram? field) : IDisposable
    {
        private readonly long start = field == null ? 0 : RuntimeHitchWatch.Start();
        public void Dispose() => field?.Observe(RuntimeHitchWatch.GetElapsedMilliseconds(start));
    }

    private static long Mark(PerfCounters.Histogram field, long start)
    {
        long now = RuntimeHitchWatch.Start();
        if (start > 0 && start <= now) field.Observe(Stopwatch.GetElapsedTime(start, now).TotalMilliseconds);
        return now;
    }

    internal void LocalDown()
    {
        seats[0] = new Episode { Down = RuntimeHitchWatch.Start() };
        Local.Add();
    }

    internal void Converted() => Mark(Conversion, seats[0].Down);

    internal void RemoteDown(int id)
    {
        if (id is < 1 or > 4) return;
        seats[id] = new Episode { Down = RuntimeHitchWatch.Start() };
        Remote.Add();
    }

    internal void Forget(int id)
    {
        if (id is >= 1 and <= 4) seats[id] = default;
    }

    internal Span CineStart(int id)
    {
        if ((uint)id >= 5) return default;
        Mark(id == 0 ? CineDelay : PeerDelay, seats[id].Down);
        seats[id].Down = 0;
        return new(id == 0 ? Cine : PeerCine);
    }

    internal static Span Corpse(bool local) => new(local ? Removal : PeerRemoval);
    internal static Span CombatChange() => new(Notify);

    internal static void Repair(long start, int scanned, int repaired)
    {
        Mark(Sweep, start);
        Repairs.Add();
        Scanned.Add(scanned);
        Repaired.Add(repaired);
    }

    internal void SendRequest(int id, long hold)
    {
        if (id is < 1 or > 4) return;
        seats[id].Sent = Mark(Hold, hold);
        Sends.Add();
    }

    internal static long Request()
    {
        Requests.Add();
        return RuntimeHitchWatch.Start();
    }

    // Pad pins ReviveLocalPlayer. Observe its existing callees, including the static
    // snap helper, only during this synchronous call. Clear on exceptional exits too.
    [ThreadStatic] private static bool reviving;
    [ThreadStatic] private static long healStart;

    internal readonly struct AcceptedScope : IDisposable
    {
        public void Dispose()
        {
            reviving = false;
            healStart = 0;
        }
    }

    internal AcceptedScope Accept(long request)
    {
        seats[0].Up = Mark(Validate, request);
        Accepted.Add();
        reviving = true;
        return default;
    }

    internal static Span ResetTime() => reviving ? new(Reset) : default;
    internal static Span StopTime() => reviving ? new(Stop) : default;
    internal static Span PhysicsTime() => reviving ? new(Physics) : default;
    internal static Span SnapTime() => reviving ? new(Snap) : default;
    internal static void AfterNotify()
    {
        if (reviving) healStart = RuntimeHitchWatch.Start();
    }

    internal static Span SendUp()
    {
        if (!reviving) return default;
        Mark(Heal, healStart);
        return new(Send);
    }

    internal void Respawn() => seats[0].Respawn = Mark(Restore, seats[0].Up);

    internal void LocalResume()
    {
        if (seats[0].Respawn == 0) return;
        Mark(Resume, seats[0].Respawn);
        Resumed.Add();
        seats[0] = default;
    }

    // Only removal of an actual down is a peer acknowledgement. An initial or
    // repeated UP still takes the normal game path but adds no timing sample.
    internal void RemoteUp(int id)
    {
        if (id is < 1 or > 4) return;
        seats[id].Up = Mark(RoundTrip, seats[id].Sent);
        Ups.Add();
    }

    internal long RemoteDisposal(int id) =>
        id is >= 1 and <= 4 && seats[id].Up != 0 ? RuntimeHitchWatch.Start() : 0;

    internal static long AfterDisposal(long start) => start == 0 ? 0 : Mark(DisposePeer, start);

    internal void RemoteRespawn(int id, long start)
    {
        if (start == 0 || id is < 1 or > 4) return;
        Mark(RestorePeer, start);
        seats[id].Respawn = Mark(PeerRestore, seats[id].Up);
        seats[id].Up = 0;
    }

    internal void RemoteResume(int id)
    {
        if (id is < 1 or > 4 || seats[id].Respawn == 0) return;
        Mark(PeerResume, seats[id].Respawn);
        PeerResumed.Add();
        seats[id] = default;
    }
}

// QA-only, game-thread window. The network flush cannot label offline observations.
// Keep exact ticks (including sub-ms callback work) and nearest-rank percentiles.
internal static class InputProbe
{
    private const int Capacity = 4096;
    private static readonly long[] latency = new long[Capacity], frames = new long[Capacity], mod = new long[Capacity];
    private static long window, update, sample, renders;
    private static int count, updates, action, unmatched;
    private static nint jump, roll, weapon, effect;
    private static nint hero, level, before, baseline;
    private static NetRole role;
    private static bool consumed;

    internal static bool Pending => sample != 0 && consumed;

    internal static void Cancel()
    {
        if (sample != 0) unmatched++;
        sample = update = 0;
        action = 0;
        jump = roll = weapon = effect = 0;
        consumed = false;
    }

    internal static void Begin(nint actor, nint world, NetRole seat, nint group, long now)
    {
        if (seat != role || actor != hero || world != level || !consumed)
        {
            Cancel();
            if (seat != role) Flush();
            role = seat;
            hero = actor;
            level = world;
        }
        if (window == 0) window = now;
        before = group;
        update = now;
        consumed = false;
        jump = roll = weapon = 0;
    }

    internal static void Animation(int mask, nint group)
    {
        if (mask == 1) jump = group;
        if (mask == 2) roll = group;
        if (mask == 4) weapon = group;
        if (consumed && (action & mask) != 0) effect = group;
    }

    internal static void Consume(nint actor, nint world, NetRole seat, int edge)
    {
        if (hero == 0 || level == 0 || actor != hero || world != level || seat != role || update == 0)
        {
            Cancel();
            return;
        }
        if (edge != 0)
        {
            if (sample != 0) unmatched++;
            sample = update;
            baseline = before;
            action = edge;
            renders = 0;
            effect = 0;
        }
        if ((action & 1) != 0 && jump != 0) effect = jump;
        if ((action & 2) != 0 && roll != 0) effect = roll;
        if ((action & 4) != 0 && weapon != 0) effect = weapon;
        consumed = true;
    }

    internal static void Present(nint actor, nint world, nint group, long now)
    {
        if (!Pending) return;
        if (actor != hero || world != level || now < sample)
        {
            Cancel();
            return;
        }
        renders++;
        // A queued or refused play is not a displayed action. Keep a delayed matching
        // render even after a hitch. Expire only unmatched frames.
        if (group == 0 || group == baseline || group != effect)
        {
            if (now - sample >= Stopwatch.Frequency / 4) Cancel();
            return;
        }
        latency[count] = now - sample;
        frames[count++] = renders;
        sample = 0;
        if (count == Capacity) Flush();
    }

    internal static void UpdateTime(long now, long ticks)
    {
        if (window == 0) return;
        if (consumed && hero != 0 && level != 0) mod[updates++] = ticks;
        if (now - window >= 5 * Stopwatch.Frequency || updates == Capacity) Flush();
    }

    private static double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);

    private static void Flush()
    {
        window = 0;
        if (updates == 0 && count == 0 && unmatched == 0) return;
        Array.Sort(latency, 0, count);
        Array.Sort(frames, 0, count);
        Array.Sort(mod, 0, updates);
        static long Rank(long[] values, int n, int p) => n == 0 ? 0 : values[(n * p - 1) / 100];
        var mode = role == NetRole.Host ? "host" : role == NetRole.Client ? "guest" : "offline-with-mod";
        CoopDiagLog.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{CoopDiagRules.Prefix}{FrameLog.Input}{mode} samples={count} unmatched={unmatched}" +
            $" presentMsP50={Ms(Rank(latency, count, 50)):0.###} presentMsP95={Ms(Rank(latency, count, 95)):0.###}" +
            $" framesP50={Rank(frames, count, 50)} framesP95={Rank(frames, count, 95)} updates={updates}" +
            $" modMsP50={Ms(Rank(mod, updates, 50)):0.###} modMsP95={Ms(Rank(mod, updates, 95)):0.###}"));
        count = unmatched = updates = 0;
    }
}
