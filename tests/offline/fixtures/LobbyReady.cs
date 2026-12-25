using System;
using System.Collections.Generic;
using System.Linq;
using DeadCellsMultiplayerMod;
using TwinCells.Difficulty;
using TwinCells.Pairs;

// NET13-GAMEFIX D4. What the guest reads in the lobby after a run and in a fresh one. Two seats of ChallengeSeedJoin with the real
// lobby code and lines. LobbySession is static, one copy per game process, so each seat keeps its own Ready here.
public static partial class ChallengeSeedJoin
{
    static readonly Dictionary<Peer, bool> lobbyReady = new();
    static bool pairMode;
    public static bool PairModeOn(ref bool __result) { __result = pairMode; return false; }

    static void AtLobby(Peer seat, Action act)
    {
        Use(seat);
        LobbySession._role = seat.Host ? NetRole.Host : NetRole.Client;
        LobbySession._localReady = lobbyReady.GetValueOrDefault(seat);
        act();
        foreach (string queue in new[] { "_criticalCoalescedActions" })
        {
            var actions = (System.Collections.IDictionary)StaticField(Pump, queue)!;
            foreach (var key in actions.Keys.Cast<object>().Where(k => !k.ToString()!.Contains("refresh")).ToArray())
            { var run = (Action)actions[key]!; actions.Remove(key); run(); }
        }
        lobbyReady[seat] = LobbySession._localReady;
    }
    static void Relay(Peer host, Peer guest)
    {
        for (int round = 0; round < 3; round++)
        {
            if (!host.Steam) { FlushTcp(host); FlushTcp(guest); }
            var down = Drain(host, "202"); var up = Drain(guest, "101");
            if (down.Length != 0) AtLobby(guest, () => Receive(guest, down, null, 1));
            if (up.Length != 0) AtLobby(host, () => Receive(host, up, host.Connection, 2));
        }
    }

    static partial void LobbyReady(bool steam)
    {
        try { ReadySeats(steam); Words(); }
        catch (Exception error) { Check(false, "fixture error " + error); }
    }
    // D7. Two lines that a player reads or that only concern a host.
    static int hints;
    public static bool CountHint() { hints++; return false; }
    public static bool NameOf(string __0, ref string __result) { __result = "name of " + __0; return false; }
    static void Words()
    {
        var host = NewPeer("host", true, false, 0);
        var guest = NewPeer("guest", false, false, 0);
        // OptHost asks after three minutes why its fast paths have not been called. On a guest they never are.
        var opt = Mod.GetType("OptHost", true)!;
        Stub(opt.GetMethod("QuietHint", Any), nameof(CountHint));
        var tick = opt.GetMethod("OnTick", Any)!;
        LobbySession._inActualRun = true;
        foreach (var (seat, wanted) in new[] { (guest, 0), (host, 1) })
        {
            hints = 0; Use(seat);
            for (int second = 0; second < 400; second++) tick.Invoke(null, new object?[] { null });
            Check(hints == wanted, $"D7 the log of the {seat.Name} asks {hints} times about the host's fast paths");
        }
        LobbySession._inActualRun = false;
        // The Challenge rift leads to a level that has no exit door with a name of its own.
        if (Mod.GetType("TwinCells.UI.LevelNames") is { } names) Stub(names.GetMethod("Of", Any), nameof(NameOf));
        var portal = Blank<dc.en.inter.Portal>(); var map = Blank<dc.level.LevelMap>();
        map.id = Text("Challenge"); portal.destMap = map;
        var said = (string)Call(Mod.GetType("DeadCellsMultiplayerMod.UI.LevelExitSync") ?? Mod.GetTypes().Single(t => t.Name == "LevelExitSync"), "ResolveExitDestinationName", portal)!;
        Check(said == "name of Challenge", $"D7 the exit message has the game's name of the level ({said})");
    }
    static void ReadySeats(bool steam)
    {
        Stub(typeof(PairMode).GetProperty("Enabled", Any)!.GetMethod, nameof(PairModeOn));
        pairMode = true;
        var host = NewPeer("host", true, steam, 0);
        var guest = NewPeer("guest", false, steam, 0);
        foreach (string field in new[] { "_hostCacheSync", "_cachedHostLevelSeedsByLevelId", "_cachedHostLevelGraphsByLevelId" })
            SetField(guest.Net, field, Activator.CreateInstance(FieldOf(typeof(NetNode), field).FieldType, true));
        foreach (var seat in new[] { host, guest })
        {
            SetField(seat.Net, "_remoteDifficulty", new CoopDifficultySession());
            SetField(seat.Net, "_pairProblem", new PairProblem());
        }
        FieldOf(Lobby, "_hostDifficultyLoaded").SetValue(null, true); // no settings file here
        Receive(guest, [((string)Call(typeof(NetNode), "BuildWelcomeLine")!).Trim()], null, 1);
        Connect(host, guest);
        LobbySession._inActualRun = false;
        var session = CoopDifficultyHooks.Session;
        string Wait(Peer seat) => lobbyReady.GetValueOrDefault(seat) ? "ready" : "not ready";
        bool HostShown() { Use(guest); return guest.Net.TryGetRemoteReady(1, out bool ready) && ready; }
        bool Notice() { Use(guest); return guest.Net.RemoteDifficultyOptions is { } offer && guest.Net.DifficultyNoticeRevision == offer.Revision; }
        void Ready(Peer seat, bool ready)
        {
            AtLobby(seat, () =>
            {
                if (!seat.Host && ready && !seat.Net.AcknowledgeDifficultyOptions(seat.Net.RemoteDifficultyOptions?.Revision ?? 0)) throw new InvalidOperationException("no offer to confirm");
                LobbySession.SetLocalReady(ready, sendToRemote: true, refreshMenu: true);
            });
            Relay(host, guest);
        }
        void Host(Action act) { AtLobby(host, act); Relay(host, guest); }

        // A fresh lobby. The pair's save is read after the connection, so the first offer is followed by the real one.
        Host(() => Call(Lobby, "PublishLobbyDifficulty", true));
        Host(() => { session.TrySetContinue(CoopDifficulty.Hard, 0); host.Net.SendDifficultyOptions(session.Options); });
        Check(!Notice(), "D4 a fresh lobby does not say that the host has changed anything");
        Ready(host, true); Ready(guest, true);
        Check(HostShown() && !Notice() && host.Net.HasDifficultyConsent(session.Revision), "D4 both are ready");
        // The launch, which resets the host's own Ready, and the run itself.
        AtLobby(host, () => LobbySession.PrepareLobbyForNewNetworkSession()); // StartHostServerOnly with a live host
        Relay(host, guest);
        LobbySession._inActualRun = true;
        // Save and Quit. The guest follows a moment later, and the offer of the lobby may reach him before or after that.
        foreach (bool hostFirst in new[] { true, false })
        {
            LobbySession._inActualRun = false;
            Host(() => { if (hostFirst) LobbySession.ReturnPairToLobby(host.Net); });
            AtLobby(guest, () => LobbySession.ReturnPairToLobby(guest.Net)); Relay(host, guest);
            Host(() => { if (!hostFirst) LobbySession.ReturnPairToLobby(host.Net); });
            Check(HostShown() == lobbyReady[host] && !lobbyReady[host] && !lobbyReady[guest],
                $"D4 after Save and Quit the guest sees the host as he is, {(hostFirst ? "host" : "guest")} first: host {Wait(host)}, the guest sees {(HostShown() ? "ready" : "not ready")}");
            Check(!Notice(), "D4 and nobody has changed the options");
            Check(!host.Net.HasDifficultyConsent(session.Revision), "D4 the Ready of the last run is used up");
            Ready(host, true); Ready(guest, true);
            Check(HostShown() && host.Net.HasDifficultyConsent(session.Revision), "D4 both can be ready again");
        }
        // Now he does change something, once for a guest who is ready and once for one who is not.
        Host(() => { session.TrySelect(CoopDifficultyRules.Next(session.Options.Level), 0); host.Net.SendDifficultyOptions(session.Options); });
        Check(Notice() && !lobbyReady[guest], "D4 a change that takes his Ready back is told");
        Host(() => { session.TrySelect(CoopDifficultyRules.Next(session.Options.Level), 0); host.Net.SendDifficultyOptions(session.Options); });
        Check(Notice(), "D4 also after the next click");
        Ready(guest, true);
        Check(!Notice() && lobbyReady[guest], "D4 until he presses Ready again");
        Ready(guest, false);
        Host(() => { session.TrySelect(CoopDifficultyRules.Next(session.Options.Level), 0); host.Net.SendDifficultyOptions(session.Options); });
        Check(!Notice(), "D4 without a Ready there is nothing to press again");
    }
}
