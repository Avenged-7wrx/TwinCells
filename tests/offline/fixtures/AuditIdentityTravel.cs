using System;
using System.Linq;
using System.Text;
using dc.en.inter;
using DeadCellsMultiplayerMod;
using ModCore.Events.Interfaces.Game.Hero;

public static partial class PairNativeFixture
{
    static void AuditRushEntry()
    {
        InstallRouteFixture();
        foreach (bool steam in new[] {false, true})
        {
            ResetRush();
            var host = new ExitPeer(true, false, false, "Castle");
            var client = new ExitPeer(false, false, false, "Castle");
            SetRoute(host, "BossRush", false); SetRoute(client, "BossRush", false);
            using var wire = new ExitWire(host, client, steam, true);
            host.Refresh(); client.Refresh();
            PressRoute(host); client.ReadReady(wire.Read(true, "EXITREADY"));
            PressRoute(client); host.ReadReady(wire.Read(false, "EXITREADY"));
            PressRoute(host);
            string commit = wire.Read(true, "EXITCOMMIT");
            client.Commit(commit); client.Commit(commit);
            Console.WriteLine($"RUSH living steam={steam} host={host.Crossings} client={client.Crossings} queued={rushQueuedSends} consumed={LobbySession._consumedRemoteSeedSequence}");
            Check(host.Crossings == 1 && client.Crossings == 1 && rushQueuedSends == 1 &&
                LobbySession._consumedRemoteSeedSequence == LobbySession._remoteSeedSequence &&
                !LobbySession.HasPendingRemoteBossRushLaunch(), "one queued launch reaches both living players and consumes its seed");
        }
    }

    // Stop the shipped User.newGame hook at the selected restart/launch branch.
    sealed class RestartRoute : Exception { internal RestartRoute(string route) : base(route) { } }
    public static bool CapturedLaunchKind(string __0) => throw new RestartRoute(__0);

    // The real coordinator decides the restart. Only the branch bodies are replaced by route markers.
    static void AuditRushAbandon()
    {
        InstallRouteFixture();
        InstallRestartRoutes();
        Stub(typeof(LobbySession), "TryConsumePrecommittedHostRunSeed", nameof(CapturedLaunchKind));
        foreach (bool steam in new[] {false, true})
        {
            ResetRush();
            var host = new ExitPeer(true, true, false, "Castle");
            var client = new ExitPeer(false, false, false, "Castle");
            SetRoute(host, "BossRush", false); SetRoute(client, "BossRush", false);
            using var wire = new ExitWire(host, client, steam, true);
            host.Refresh(); client.Refresh();
            HostLiveRun(host);
            host.Down = true; client.RemoteDown();
            PressRoute(client); host.ReadReady(wire.Read(false, "EXITREADY")); host.Follow();
            bool armed = LobbySession.HasPrecommittedHostBossRushLaunch();
            int sequence = LobbySession._precommittedHostSeedSequence;
            host.ReadReady("EXITREADY|2|18|7|0|0|0|0|Castle");
            host.Follow();
            bool pending = LobbySession.HasPrecommittedHostBossRushLaunch();
            string route = HostRestartRoute(host);
            Console.WriteLine($"ABANDON steam={steam} armed={armed} seq={sequence} pending={pending} phase={SessionPhase()} manual={route} commits={host.Net.NextExitTransitionSequence} penalty={host.Penalties}");
            Check(armed && !pending && route == "same-run" && host.Net.NextExitTransitionSequence == 0 &&
                host.Penalties + host.Switches + host.Crossings == 0, "walk-away releases the host seed and the manual restart stays the co-op same-run restart");
        }
    }

    static void AuditStandingDoor()
    {
        InstallRouteFixture();
        foreach (var route in new[] {"TeleportZ", "PurpleTeleportZ", "CastleHall", "EntranceTeleport"})
        {
            var host = new ExitPeer(true, false, false, "Castle");
            var client = new ExitPeer(false, false, false, "Castle");
            SetRoute(host, route, false); SetRoute(client, route, false);
            Set(routeDoors[client], true, "visible");
            using var wire = new ExitWire(host, client, true, true);
            host.Refresh(); client.Refresh(); client.Focus();
            var update = (IOnHeroUpdate)client.Sync;
            update.OnHeroUpdate(0.016); // Prime a negative nearest-target entry.
            host.Down = true; client.RemoteDown();
            PressRoute(client);
            update.OnHeroUpdate(0.016);
            var ready = DrainExitFrames(wire, client, true).Last(s => s.StartsWith("EXITREADY|"));
            bool pressed = (bool)Coordinator.GetField("_localPressed", All).GetValue(client.Sync);
            Console.WriteLine($"STANDING {route} pressed={pressed} ready=[{ready}]");
            Check(pressed && ready.Split('|')[4] == "1", "stationary first press survives the downed edge for " + route);
        }
    }

    static dc.String firstEntranceMarker;
    static int differentMarker, markerConversions, secretReads;
    public static void CountMarkerConversion(string __0) { if (__0 == "ZDoor") markerConversions++; }
    public static void CountSecretRead() { secretReads++; }
    public static void ObserveMarker(dc.String __0)
    {
        firstEntranceMarker ??= __0;
        if (!ReferenceEquals(firstEntranceMarker, __0)) differentMarker++;
    }

    static void AuditTravelCosts()
    {
        InstallRouteFixture();
        var host = new ExitPeer(true, false, false, "Castle");
        var client = new ExitPeer(false, false, false, "Castle");
        SetRoute(host, "EntranceTeleport", false); SetRoute(client, "EntranceTeleport", false);
        var raw = typeof(NetNode).GetMethod("SendRaw", All).CreateDelegate<Action<string>>(client.Net);
        using (var wire = new ExitWire(host, client, false, true))
        {
            raw("CHAT|Ж\nCHAT|one"); raw("CHAT|two\r\n"); raw(""); raw("CHAT|end-of-transition-fixture");
            var reader = (System.IO.StreamReader)typeof(ExitWire).GetField("fromClient", All).GetValue(wire);
            foreach (var expected in new[] {"CHAT|Ж", "CHAT|one", "CHAT|two", "", "CHAT|end-of-transition-fixture"})
                Check(reader.ReadLine() == expected, "TCP record boundary [" + expected + "]");
        }
        using (var wire = new ExitWire(host, client, true, true))
        {
            var bridge = (ExitSteamLink)typeof(ExitWire).GetField("clientBridge", All).GetValue(wire);
            foreach (var payload in new[] {"CHAT|Ж", "CHAT|two\r\n", "CHAT|one\nCHAT|two", ""})
            {
                raw(payload);
                var framed = payload.EndsWith('\n') ? payload : payload + "\n";
                Check(bridge.LastPacket.SequenceEqual(Encoding.UTF8.GetBytes(framed)), "Steam writes exact UTF-8 bytes including LF");
            }
            int limit = (int)typeof(NetNode).GetField("MaxProtocolLineChars", All).GetRawConstantValue();
            var atLimit = "Ж" + new string('a', limit - 3);
            raw(atLimit);
            var accepted = bridge.LastPacket;
            raw(atLimit + "a");
            Check(accepted.Length == limit && accepted[^1] == (byte)'\n' && ReferenceEquals(accepted, bridge.LastPacket),
                "wire size limit includes UTF-8 expansion and final LF");
        }
        // Isolate SendRaw's cost above the transport, while running the production method.
        Stub(typeof(NetNode), "SendLineSafe", nameof(Skip));
        long bytes = Measure("SendRaw-before-transport", () => raw("INTERCHEST|320|192|Castle|b=0"));
        var marker = typeof(dc.level.Room).GetMethods().Single(m => m.Name == "getMarker" && m.GetParameters()[2].ParameterType.IsByRef);
        Hooks.Patch(marker, prefix: new HarmonyLib.HarmonyMethod(typeof(PairNativeFixture), nameof(ObserveMarker)) {priority = HarmonyLib.Priority.First});
        Hooks.Patch(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", All),
            prefix: new HarmonyLib.HarmonyMethod(typeof(PairNativeFixture), nameof(CountMarkerConversion)) {priority = HarmonyLib.Priority.First});
        var link = Coordinator.GetMethod("EntranceLink", All)
            .CreateDelegate<Func<EntranceTeleporter, Hashlink.Virtuals.virtual_contentClue_doorId_id_map_>>();
        var entrance = (EntranceTeleporter)routeDoors[client];
        for (int i = 0; i < 128; i++) if (link(entrance) == null) throw new Exception("missing entrance link");
        long tokenBytes = Measure("TokenFor-Z", () => CoopBranchVisibilityPatch.TokenFor(client.Sub, out _), 10000);
        Stub(typeof(dc.pr.Level).GetProperty("isSecret", All).GetMethod, nameof(CountSecretRead));
        for (int i = 0; i < 128; i++) CoopBranchVisibilityPatch.TokenFor(client.Sub, out _);
        Console.WriteLine($"ENTRANCE rescans=128 conversions={markerConversions} markerChanged={differentMarker} ZTokenSecretReads={secretReads}");
        Check(bytes == 0 && firstEntranceMarker != null && markerConversions <= 1 && differentMarker == 0 &&
            tokenBytes == 0 && secretReads == 0, "raw framing and Z-token allocate zero steady bytes and rescans share one native marker");
    }
}
