using System;

// The mailbox, audit directory and PID checks belong to CoreQaExtras. Keep the
// order of inputs and the evidence rules independent of the HashLink adapter.
internal static class B11
{
    internal static readonly string[] Actions = { "b11-door", "b11-wallet", "b11-drop", "b11-boss", "b11-stop" };
    internal static bool Enabled => Environment.GetEnvironmentVariable("COOP_PROBE") == "1";

    internal static bool Allow(string action, string role, Func<string> liveRole) =>
        Enabled && Array.IndexOf(Actions, action) >= 0 && role is "client" or "host" &&
        (action != "b11-drop" || role == "client") && role == liveRole();
}

internal sealed class DoorTrial
{
    internal readonly string First, Second;
    private readonly Action<string> log;
    private readonly bool p1;
    private Action held;
    private string key;
    private bool sent, terminal, fenced;
    internal bool Pending => held != null;
    internal long Dispatched { get; private set; }

    internal DoorTrial(string mode, string first, string second, Action<string> log)
    {
        if (mode is not ("p1" or "window") || first == second || string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second))
            throw new ArgumentException("Expected p1/window and two distinct occurrences");
        p1 = mode == "p1";
        First = first;
        Second = second;
        this.log = log;
    }

    internal void Touch(Func<string,bool> contact, Action ready)
    {
        if (!contact(First) || !contact(Second))
            throw new InvalidOperationException("FIXTURE_UNMET contact rejected before Ready");
        ready();
    }

    // One real decoded guest claim. Keep the original value and sender, not
    // a synthetic award, ACK, denial or a replacement request on another link.
    internal bool Hold(string id, string request, Action deliver)
    {
        if (!p1 || id != Second || string.IsNullOrEmpty(request)) return false;
        if (key != null) return held != null && key == request;
        key = request;
        held = deliver;
        log($"hold id={id} request={key}");
        return true;
    }

    internal void WatchDenial(string request)
    {
        key = request;
        sent = true;
    }

    internal bool WitnessFence(long cut, string pendingRequest)
    {
        if (!p1 || !sent || terminal || fenced || cut <= 0 || key != pendingRequest) return false;
        fenced = true;
        log($"door fence role=client id={Second} request={key} state=ungranted cut={cut}");
        return true;
    }

    internal bool Release(bool closed)
    {
        if (!closed || held == null) return false;
        var deliver = held;
        held = null;
        sent = true;
        deliver();
        return true;
    }

    internal bool Denied(string id, string request, string reason, string availability)
    {
        if (!fenced || terminal || id != Second || key != request || reason != "closed" || availability != "A")
            return false;
        terminal = true;
        log($"denied id={id} request={request} reason=closed state=A");
        return true;
    }

    internal bool Dispatch(long contact, long now, long frequency, int delay, Action activate)
    {
        if (Dispatched != 0 || contact <= 0 || frequency <= 0 || now < contact ||
            (now - contact) * 1000 < (long)delay * frequency) return false;
        Dispatched = now;
        activate();
        return true;
    }

    // At 60 Hz a normal frame per request/response would already exceed the
    // window. Bound both elapsed time and work on the two QA frame threads.
    // The real fence can still miss the window. Never synthesize a timestamp.
    internal int DriveWindow(long contact, long frequency, Func<long> clock, Func<bool> step, Action yield)
    {
        int polls = 0;
        if (p1 || frequency <= 0 || contact <= 0) return polls;
        while (polls < 32)
        {
            long now = clock();
            if (now < contact || (now-contact)*1000 > 30*frequency) break;
            polls++;
            if (step()) break;
            yield();
        }
        return polls;
    }

    internal static bool TooEarly(long contact, long now, long frequency) =>
        contact > 0 && now >= contact && frequency > 0 && (now-contact)*1000 < 25*frequency;

    internal static bool InWindow(long contact, long dispatch, long commit, long frequency) =>
        frequency > 0 && contact > 0 && dispatch >= contact && commit >= dispatch &&
        (decimal)(commit-contact)*1000 >= 25m*frequency && (decimal)(commit-contact)*1000 <= 30m*frequency;
}

internal sealed record Wallet(object Link, string Scope, long Revision, int Bank, int Money)
{
    internal string Values => $"rev={Revision} bank={Bank} money={Money}";
    internal bool SameValues(Wallet after) => Scope == after.Scope && Revision == after.Revision &&
        Bank == after.Bank && Bank == Money && after.Bank == after.Money;
    internal bool Kept(Wallet after) => Link != null && after.Link != null && !ReferenceEquals(Link,after.Link) &&
        SameValues(after);
}

internal sealed class LinkTrial
{
    internal readonly Wallet Before;
    internal readonly string Transport;
    private readonly Action<string> log;
    private Action join;
    internal bool Requested { get; private set; }

    internal LinkTrial(Wallet before, bool steam, Action<string> log)
    {
        Before = before;
        Transport = steam ? "steam" : "tcp";
        this.log = log;
    }

    internal void Drop(Action closeTcp, Action closeSteam, Action reconnect)
    {
        if (join != null || Requested) throw new InvalidOperationException("Drop already requested");
        log($"before transport={Transport} {Before.Values}");
        if (Transport == "steam") closeSteam(); else closeTcp();
        join = reconnect;
        log("drop transport=" + Transport);
    }

    internal void Poll(bool released, bool atTitle)
    {
        if (join == null || !released || !atTitle) return;
        var call = join;
        join = null;
        Requested = true;
        call();
        log("rejoin transport=" + Transport);
    }

    internal bool Compare(Wallet after) => Requested && Before.Kept(after);
}

internal sealed class BossTrial
{
    private readonly Action<string> log;
    private readonly string label;
    private int? actor, phase;
    private bool moved, damaged;
    private int previousLife;
    internal readonly string Arena;
    internal bool Started { get; private set; }
    internal bool Ended { get; private set; }

    internal BossTrial(string boss, string role, Action<string> log)
    {
        Arena = boss switch {
            "Behemoth" => "Bridge",
            "TimeKeeper" => "TopClockTower",
            "KingsHand" => "Throne",
            _ => throw new ArgumentException("Expected Behemoth, TimeKeeper or KingsHand")
        };
        label = $"boss role={role} level={Arena} type={boss}";
        this.log = log;
    }

    internal void Enter(string origin, string destination, Action activate)
    {
        if (destination != Arena) throw new ArgumentException("Boss and destination differ");
        if (origin != Arena) activate();
    }

    internal void Sample(int uid, int hp, int stage, bool fighting, bool cinematic, Action approach)
    {
        if (Ended) return;
        if (actor != uid)
        {
            actor = uid;
            phase = null;
            previousLife = 0;
            log($"{label} seen uid={uid} life={hp}");
        }
        if (!damaged && Started && hp > 0 && hp < previousLife && !cinematic)
        {
            damaged = true;
            log($"{label} damage uid={uid} from={previousLife} to={hp}");
        }
        previousLife = hp;
        if (!Started && !cinematic && fighting && hp > 0)
        {
            Started = true;
            log($"{label} start uid={uid} life={hp}");
        }
        if (!Started && !moved && !cinematic && !fighting && hp > 0)
        {
            approach();
            moved = true;
        }
        if (phase != stage)
        {
            log($"{label} phase uid={uid} from={phase?.ToString() ?? "-"} to={stage} life={hp}");
            phase = stage;
        }
    }

    internal void Death(int uid)
    {
        if (Ended || actor != uid) return;
        Ended = true;
        log($"{label} end uid={uid} phase={phase} started={Started} damage={damaged} witness=onDie");
    }
}
