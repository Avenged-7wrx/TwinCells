using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.exit;
using dc.en.inter.zdoor;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;

public static partial class PairNativeFixture
{
    static readonly Dictionary<ExitPeer,dc.Entity> routeDoors = new();
    static readonly Dictionary<ExitPeer,LevelMap> routeMaps = new();
    static readonly Dictionary<LevelMap,Room> hallwayCells = new();
    static readonly Dictionary<EntranceTeleporter,Room> entranceRooms = new();
    static readonly Dictionary<Room,Room> entranceParents = new();
    static readonly Dictionary<Room,Marker> entranceMarkers = new();
    static int rushQueuedSends;
    static bool runningRush;

    public static bool HallwayCell(LevelMap __instance, ref Room __result)
    {
        hallwayCells.TryGetValue(__instance, out __result);
        return false;
    }

    public static bool EntranceRoom(EntranceTeleporter __instance, ref Room __result)
    { entranceRooms.TryGetValue(__instance, out __result); return false; }

    public static bool EntranceParent(Room __instance, ref Room __result)
    { entranceParents.TryGetValue(__instance, out __result); return false; }

    public static bool EntranceMarker(Room __instance, dc.String __0, ref Marker __result)
    {
        if (__0?.ToString() != "ZDoor") throw new Exception("wrong native entrance marker");
        entranceMarkers.TryGetValue(__instance, out __result);
        return false;
    }

    public static bool RunningRush(ref bool __result) { __result = runningRush; return false; }
    public static bool FixtureRushSeed(ref int __result) { __result = 12345; return false; }

    // Both detached peers share process statics. Deliver the host's descriptor and
    // execute/seed state, then run the shipped client gate and consumption logic.
    static void LaunchRole(NetRole role) => typeof(RunLaunchCoordinator).GetField("_role", All).SetValue(null, role);

    static bool ArmRush(int seed, int sequence, string launchKind, string bossRushType, ref RunLaunchDescriptor __result)
    {
        if (bossRushType != "normal" || !activeExitPeer.Net.IsHost) throw new Exception("wrong authoritative mode");
        LaunchRole(NetRole.Host);
        // M2 BETA1 B1: m2-sl5 made the co-op difficulty and mode required descriptor fields (Normal = 2, Ordinary = 0).
        __result = RunLaunchCoordinator.CreateOrReuseHostDescriptor(seed, sequence, launchKind, "BossRushZone",
            null, 0, 0, 0, 1, coopDifficulty: 2, coopMode: 0, route: bossRushType);
        // Production publishes and caches RUNCOMMIT/RUNEXEC here; only the native descriptor reads are replaced.
        activeExitPeer.Net.SendRunLaunchCommit(__result);
        activeExitPeer.Net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(__result));
        typeof(RunLaunchCoordinator).GetField("_remoteDescriptor", All).SetValue(null, __result);
        typeof(RunLaunchCoordinator).GetField("_remoteExecutedSequence", All).SetValue(null, sequence);
        LobbySession._remoteSeedSequence = sequence;
        return false;
    }

    public static void CheckRushQueue() => LaunchRole(activeExitPeer.Net.IsHost ? NetRole.Host : NetRole.Client);

    static bool DeliverRushQueued(RunLaunchQueued __0)
    {
        rushQueuedSends++;
        LaunchRole(NetRole.Host);
        RunLaunchCoordinator.ReceiveClientQueued(__0);
        LaunchRole(NetRole.Client);
        return false;
    }

    static void ResetRush(bool internalDoor = false)
    {
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Host);
        LobbySession.ResetRunLaunchCompatStateLocked();
        rushQueuedSends = 0;
        runningRush = internalDoor;
    }

    public static bool SwitchRouteRoom(Game __instance, LevelMap __0, bool __2, bool __3)
    {
        var p = activeExitPeer;
        var source = routeDoors[p]._level;
        if (__instance != p.Game || __0 != source.map || !p.Down || p.Penalties != expectedExitPenalties || __2 || __3)
            throw new Exception("wrong source or penalty order");
        p.Switches++;
        __instance.curLevel = source;
        var hero = __instance.hero = Blank<Hero>();
        hero._level = source;
        ModEntry.me = hero;
        p.Down = false;
        return false;
    }

    public static bool CrossRoute(dc.Entity __0, Hero __1)
    {
        var p = activeExitPeer;
        if (__0 != routeDoors[p] || __1 != p.Game.hero || __0._level != p.Game.curLevel || __1._level != __0._level ||
            (p.Switches != 0 && (__1.cx != __0.cx || __1.cy != __0.cy)))
            throw new Exception("wrong actor, source room, or hero");
        if (__0 is BossRushDoor && !runningRush)
        {
            if (rushQueuedSends != 1) throw new Exception("crossed the seed barrier");
            if (p.Net.IsHost && (!LobbySession.TryConsumePrecommittedHostRunSeed("dc.LaunchMode+BossRush", out int hostSeed, out _) || hostSeed != 12345))
                throw new Exception("host lost the seed before the native load");
            if (!p.Net.IsHost && (!LobbySession.TryConsumeNextRemoteRunSeed(out int seed, out _, out _) || seed != 12345))
                throw new Exception("client did not consume the authoritative native-load seed");
        }
        var dest = routeMaps[p];
        if (__0 is Exit e && e.destLevel.ToString() != dest.id.ToString() ||
            __0 is Portal portal && (!portal.visible || portal.destMap != dest) ||
            __0 is ZDoor z && (z.lockZDoor || z.destMap != dest)) throw new Exception("invalid native destination");
        if (__0 is EntranceTeleporter entrance &&
            ((Hashlink.Virtuals.virtual_contentClue_doorId_id_map_)entranceRooms[entrance].zLinks.getDyn(0)).map != dest)
            throw new Exception("wrong entrance teleporter destination");
        p.Crossings++;
        var next = FixtureLevel(false);
        next.game = p.Game; next.map = dest;
        p.Game.curLevel = __1._level = next;
        return false;
    }

    static void SetRoute(ExitPeer p, string route, bool fromHall)
    {
        var level = fromHall ? p.Sub : p.Main;
        var destination = FixtureLevel(false).map;
        dc.Entity target;
        switch (route)
        {
            case "Portal":
                destination.id = Text("Challenge");
                var portal = Blank<Portal>(); Set(portal, true, "visible"); Set(portal, destination, "destMap");
                target = portal; break;
            case "CastleHall":
            case "TeleportZ":
            case "PurpleTeleportZ":
            case "StoryZ":
                destination = fromHall ? p.Main.map : p.Sub.map;
                if (route == "StoryZ") { destination = FixtureLevel(false).map; destination.id = Text("DookuCastle"); }
                if (route == "CastleHall") {
                    var cell = Blank<Room>(); cell.rTemplate = Text("CastleZDoorRoom"); hallwayCells[level.map] = cell;
                }
                ZDoor hall = route switch {
                    "TeleportZ" => Blank<TeleportZDoor>(), "PurpleTeleportZ" => Blank<PurpleTeleportZDoor>(), _ => Blank<ZDoor>()
                };
                Set(hall, destination, "destMap"); Set(hall, 42, "linkId");
                target = hall; break;
            case "EntranceTeleport":
                destination = fromHall ? p.Main.map : p.Sub.map;
                var entrance = Blank<EntranceTeleporter>(); var room = Blank<Room>(); var parent = Blank<Room>();
                entranceRooms[entrance] = room; entranceParents[room] = parent;
                entranceMarkers[room] = Blank<Marker>(); entranceMarkers[parent] = Blank<Marker>();
                room.zLinks = VmList();
                var link = Blank<Hashlink.Virtuals.virtual_contentClue_doorId_id_map_>();
                link.id = 42; link.map = destination; room.zLinks.push(link);
                target = entrance; break;
            case "BossRush":
            case "BossRushInternal":
                destination.id = Text("FixtureRushDestination");
                var boss = Blank<BossRushDoor>(); Set(boss, Text("normal"), "bossRushType"); target = boss; break;
            default:
                Exit exit = route switch {
                    "TeleportExit" => Blank<TeleportExit>(), "Story" => Blank<BgDoor>(), "BossExit" => Blank<RockDoor>(), _ => Blank<Exit>()
                };
                destination.id = Text(route == "Story" ? "Astrolab" : "Passage");
                exit.destLevel = destination.id;
                target = exit; break;
        }
        p.Main.entities.remove(p.Door);
        target.cx = 18; target.cy = 7; target._level = level;
        level.entities.push(target);
        routeDoors[p] = target;
        routeMaps[p] = destination;
    }

    static void PressRoute(ExitPeer p)
    {
        p.Focus();
        var hero = p.Game.hero;
        switch (routeDoors[p])
        {
            case Exit e:
                Coordinator.GetMethod("Hook_Exit_onActivate", All).CreateDelegate<Hook_Exit.hook_onActivate>(p.Sync)
                    ((a,h,_) => CrossRoute(a,h), e, hero, false); break;
            case Portal a:
                Coordinator.GetMethod("Hook_Portal_onActivate", All).CreateDelegate<Hook_Portal.hook_onActivate>(p.Sync)
                    ((d,h,_) => CrossRoute(d,h), a, hero, false); break;
            case BossRushDoor b:
                // The activation hook checks the seat before it reaches the launch gate.
                LaunchRole(p.Net.IsHost ? NetRole.Host : NetRole.Client);
                Coordinator.GetMethod("Hook_BossRushDoor_onActivate", All).CreateDelegate<Hook_BossRushDoor.hook_onActivate>(p.Sync)
                    ((d,h,_) => CrossRoute(d,h), b, hero, false); break;
            case ZDoor z:
                var hook = Coordinator.GetMethod("Hook_ZDoor_onActivate", All);
                if (hook == null) CrossRoute(z, hero); // original native-only hallway activation
                else hook.CreateDelegate<Hook_ZDoor.hook_onActivate>(p.Sync)((d,h,_) => CrossRoute(d,h), z, hero, false);
                break;
            case EntranceTeleporter entrance:
                var entry = Coordinator.GetMethod("Hook_EntranceTeleporter_onActivate", All);
                if (entry == null) CrossRoute(entrance, hero);
                else entry.CreateDelegate<Hook_EntranceTeleporter.hook_onActivate>(p.Sync)((d,h,_) => CrossRoute(d,h), entrance, hero, false);
                break;
        }
    }

    static List<string> DrainExitFrames(ExitWire wire, ExitPeer side, bool steam)
    {
        const string end = "CHAT|end-of-transition-fixture";
        typeof(NetNode).GetMethod("SendRaw", All).Invoke(side.Net, new object[]{end});
        var receiver = typeof(ExitWire).GetField(steam
            ? (side.Net.IsHost ? "hostBridge" : "clientBridge") : (side.Net.IsHost ? "fromHost" : "fromClient"), All).GetValue(wire);
        var frames = new List<string>();
        for (int i = 0; i < 80; i++)
        {
            var line = steam ? ((ExitSteamLink)receiver).ReadFrame() : ((StreamReader)receiver).ReadLine();
            if (line == end) return frames;
            if (line == null) throw new EndOfStreamException();
            frames.Add(line);
        }
        throw new Exception("missing batch marker");
    }

    static void InstallRouteFixture()
    {
        InstallExitFixture();
        Properties(typeof(Game), "curCine");
        InstallRouteDoors();
    }

    static void InstallRouteDoors()
    {
        Properties(typeof(dc.Entity), "visible");
        Properties(typeof(Portal), "destMap");
        Properties(typeof(ZDoor), "lockZDoor linkId destMap");
        Properties(typeof(Room), "rTemplate");
        Properties(typeof(Hashlink.Virtuals.virtual_contentClue_doorId_id_map_), "map");
        Properties(typeof(BossRushDoor), "locked bossRushType");
        Stub(typeof(LevelMap), "getRoomAt", nameof(HallwayCell));
        Stub(typeof(EntranceTeleporter), "getTargetRoom", nameof(EntranceRoom));
        Stub(typeof(Room), "getZParent", nameof(EntranceParent));
        Stub(typeof(Room).GetMethods().Single(m => m.Name == "getMarker" && m.GetParameters()[2].ParameterType.IsByRef), nameof(EntranceMarker));
        Stub(typeof(Game), "isBossRush", nameof(RunningRush));
        Stub(typeof(LobbySession), "ForceGenerateServerSeed", nameof(FixtureRushSeed));
        Stub(typeof(LobbySession), "CommitHostRunLaunchFromHook", nameof(ArmRush));
        Stub(typeof(LobbySession), "TryBeginLocalBossRushLoad", nameof(CheckRushQueue));
        Stub(typeof(NetNode), "SendRunLaunchQueued", nameof(DeliverRushQueued));
        Stub(typeof(LobbySession), "ValidateClientBossRushVariant", nameof(Skip));
        var switchRoom = typeof(Game).GetMethods().Single(m => m.Name == "activateSubLevel" && m.GetParameters()[2].ParameterType.IsByRef);
        Hooks.Unpatch(switchRoom, HarmonyPatchType.Prefix, Hooks.Id);
        Stub(switchRoom, nameof(SwitchRouteRoom));
        var terminal = Coordinator.GetMethod("InvokeExitTargetActivate", All);
        Hooks.Unpatch(terminal, HarmonyPatchType.Prefix, Hooks.Id);
        Stub(terminal, nameof(CrossRoute));
    }

    static void AuditTransitions()
    {
        InstallRouteFixture();
        var failures = new List<string>();
        foreach (var route in new[]{"Exit","Portal","TeleportExit","BossExit","Story","BossRush","BossRushInternal","CastleHall",
            "TeleportZ","PurpleTeleportZ","EntranceTeleport","StoryZ"})
        foreach (bool steam in new[]{false,true})
        foreach (bool hostDown in new[]{false,true})
        foreach (bool fromHall in route is "CastleHall" or "TeleportZ" or "PurpleTeleportZ" or "EntranceTeleport" ? new[]{false,true} : new[]{false})
        {
            string biome = route switch { "Portal" => "SewerShort", "Story" => "Throne", "TeleportZ" or "PurpleTeleportZ" or "EntranceTeleport" => "SewerShort", "StoryZ" => "T_Castle", _ => "Castle" };
            var host = new ExitPeer(true, hostDown != fromHall, false, biome);
            var peer = new ExitPeer(false, !hostDown != fromHall, false, biome);
            SetRoute(host, route, fromHall); SetRoute(peer, route, fromHall);
            using var wire = new ExitWire(host, peer, steam, true);
            host.Refresh(); peer.Refresh();
            var down = hostDown ? host : peer;
            var live = hostDown ? peer : host;
            down.Down = true; live.RemoteDown();
            ResetRush(route == "BossRushInternal");
            var downHero = down.Game.hero;
            var downRoom = down.Game.curLevel;
            bool rescue = routeMaps[down] == downRoom.map;
            PressRoute(live);
            var frames = DrainExitFrames(wire, live, steam);
            var ready = frames.LastOrDefault(s => s.StartsWith("EXITREADY|"));
            if (ready != null) down.ReadReady(ready);
            down.Follow();
            if (rescue && hostDown) frames.AddRange(DrainExitFrames(wire, host, steam));
            if (rescue)
                foreach (var commit in frames.Where(s => s.StartsWith("EXITCOMMIT|"))) peer.Commit(commit);
            bool arrivedImmediately = live.Crossings == 1;
            Field(down.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 14);
            down.Follow();
            bool held = down.Crossings + down.Switches + down.Penalties == 0 && (!hostDown || host.Net.NextExitTransitionSequence == 0);
            if (route == "BossRush" && live.Crossings == 0) { PressRoute(live); frames.AddRange(DrainExitFrames(wire, live, steam)); }
            Field(down.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 16);
            down.Follow();
            if (hostDown) frames.AddRange(DrainExitFrames(wire, host, steam));
            var commits = frames.Where(s => s.StartsWith("EXITCOMMIT|")).ToArray();
            foreach (var commit in commits) { peer.Commit(commit); peer.Commit(commit); }
            string row = $"{route} {(steam?"Steam":"TCP")} down={(hostDown?"host":"client")} source={(fromHall?"hall":"main")}";
            Console.WriteLine($"TRANSITION {row} rescue={rescue} immediate={arrivedImmediately} commits={commits.Length} held14={held} host={host.Crossings} client={peer.Crossings} penalty={down.Penalties} switches={down.Switches} queued={rushQueuedSends} followNotices={down.FollowNotices} wire=[{string.Join(",",commits)}]");
            // A rescued hero is told nothing about following; a real follow announces its 15 s dwell once.
            bool valid = rescue
                ? arrivedImmediately && down.Crossings == 0 && down.Penalties == 0 && down.Switches == 0 && down.Down &&
                    down.Game.hero == downHero && down.Game.curLevel == downRoom && down.FollowNotices == 0
                : held && down.Crossings == 1 && down.Penalties == 1 && down.Switches == 1 && down.Game.curLevel.map == routeMaps[down] &&
                    down.FollowNotices == 1;
            if (!valid || commits.Length != 1 || live.Crossings != 1 || live.Penalties != 0 ||
                live.Game.curLevel.map != routeMaps[live] || down.Errors != 0) failures.Add(row);
        }
        Check(failures.Count == 0, "transition matrix: " + string.Join("; ", failures));
        CheckRouteControls();
        CheckLocalTeleportFollows();
    }

    static void CheckLocalTeleportFollows()
    {
        foreach (var route in new[] {"CastleHall", "TeleportZ", "PurpleTeleportZ", "EntranceTeleport"})
        foreach (bool hostDown in new[] {false, true})
        foreach (bool sameSource in new[] {false, true})
        {
            var host = new ExitPeer(true, hostDown && !sameSource, false, "Castle");
            var peer = new ExitPeer(false, !hostDown && !sameSource, false, "Castle");
            foreach (var p in new[] {host, peer})
            {
                SetRoute(p, route, false);
                if (!sameSource)
                {
                    // This is a different native map with the very same biome ID.
                    var destination = routeMaps[p] = FixtureLevel(false).map;
                    destination.id = p.Main.map.id;
                    if (routeDoors[p] is ZDoor z) Set(z, destination, "destMap");
                    else ((Hashlink.Virtuals.virtual_contentClue_doorId_id_map_)entranceRooms[(EntranceTeleporter)routeDoors[p]].zLinks.getDyn(0)).map = destination;
                }
            }
            using var wire = new ExitWire(host, peer, true, true);
            host.Refresh(); peer.Refresh();
            var live = hostDown ? peer : host;
            var down = hostDown ? host : peer;
            down.Down = true; live.RemoteDown(); PressRoute(live);
            down.ReadReady(wire.Read(!hostDown, "EXITREADY")); down.Follow();
            if (hostDown)
            {
                Field(host.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 14);
                host.Follow();
                Check(host.Net.NextExitTransitionSequence == 0 && live.Crossings == 0, route + " genuine host follow holds at 14 s");
                Field(host.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 16);
                host.Follow();
            }
            var commit = wire.Read(true, "EXITCOMMIT"); peer.Commit(commit); peer.Commit(commit);
            Check(down.Penalties == 1 && live.Penalties == 0 && down.Switches == (sameSource ? 0 : 1) &&
                host.Crossings == 1 && peer.Crossings == 1 && down.Game.curLevel.map == routeMaps[down],
                $"{route} genuine follow down={(hostDown ? "host" : "client")} sameSource={sameSource} crosses and pays once");
        }
    }

    static void CheckRouteControls()
    {
        var host = new ExitPeer(true, false, false, "SewerShort");
        var peer = new ExitPeer(false, true, false, "SewerShort");
        SetRoute(host, "Portal", false); SetRoute(peer, "Portal", false);
        using var wire = new ExitWire(host, peer, true, true);
        host.Refresh(); peer.Refresh(); peer.Down = true; host.RemoteDown();
        PressRoute(host);
        var commit = wire.Read(true, "EXITCOMMIT");
        var portal = (Portal)routeDoors[peer];
        Set(portal, false, "visible"); peer.Commit(commit);
        Set(portal, true, "visible"); Set(portal, (LevelMap)null, "destMap"); peer.Commit(commit);
        Set(portal, peer.Main.map, "destMap"); peer.Commit(commit);
        Check(peer.Penalties + peer.Crossings + peer.Switches == 0, "hidden, missing and divergent portal destinations hold without a penalty");
        Set(portal, routeMaps[peer], "destMap"); peer.Commit(commit); peer.Commit(commit);
        Check(peer.Penalties == 1 && peer.Crossings == 1 && peer.Switches == 1, "valid same-sequence portal retry crosses exactly once");

        var sender = new ExitPeer(true, false, false, "SewerShort");
        var down = new ExitPeer(false, true, false, "SewerShort");
        SetRoute(sender, "EntranceTeleport", false); SetRoute(down, "EntranceTeleport", false);
        // A genuine follow to a third map keeps the invalid-route and same-sequence retry controls.
        foreach (var p in new[] {sender, down})
        {
            var room = entranceRooms[(EntranceTeleporter)routeDoors[p]];
            routeMaps[p] = FixtureLevel(false).map;
            routeMaps[p].id = Text("Passage");
            ((Hashlink.Virtuals.virtual_contentClue_doorId_id_map_)room.zLinks.getDyn(0)).map = routeMaps[p];
        }
        using (var entranceWire = new ExitWire(sender, down, true, true))
        {
            sender.Refresh(); down.Refresh(); down.Down = true; sender.RemoteDown(); PressRoute(sender);
            var decision = entranceWire.Read(true, "EXITCOMMIT");
            var room = entranceRooms[(EntranceTeleporter)routeDoors[down]];
            var parent = entranceParents[room]; var marker = entranceMarkers[parent];
            var link = (Hashlink.Virtuals.virtual_contentClue_doorId_id_map_)room.zLinks.getDyn(0);
            entranceMarkers.Remove(parent); down.Commit(decision); entranceMarkers[parent] = marker;
            var destination = link.map; link.map = down.Main.map; down.Commit(decision); link.map = destination;
            link.id++; down.Commit(decision); link.id--;
            Check(down.Penalties + down.Crossings + down.Switches == 0, "missing entrance marker, same-map destination and wrong link all hold");
            down.Commit(decision); down.Commit(decision);
            Check(down.Penalties == 1 && down.Crossings == 1 && down.Switches == 1, "restored entrance route applies the same sequence exactly once");
        }

        foreach (var route in new[]{"CastleHall","TeleportZ","PurpleTeleportZ","EntranceTeleport","StoryZ"})
        {
            var local = new ExitPeer(true, false, false, "Castle");
            var friend = new ExitPeer(false, false, false, "Castle");
            using var hallWire = new ExitWire(local, friend, true, true);
            SetRoute(local, route, false);
            local.Refresh(); friend.Refresh(); PressRoute(local);
            Check(local.Crossings == 1 && local.Net.NextExitTransitionSequence == 0 &&
                !DrainExitFrames(hallWire, local, true).Any(s => s.StartsWith("EXITREADY|")), "living teammates traverse " + route + " independently");
        }
    }
}
