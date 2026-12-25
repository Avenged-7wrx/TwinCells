using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using HarmonyLib;
using Hashlink.Virtuals;
using ModCore.Events.Interfaces.Game.Hero;
using Steamworks;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

// Two detached game worlds, a loopback TCP pair or the real Steam send path with an in-memory SDK.
// Only the native room switch and terminal door activation move the detached actors.
public class ExitSteamLink : DispatchProxy
{
    internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Frames = new();
    internal byte[] LastPacket;
    internal string ReadFrame()
    {
        string frame = null;
        if (!System.Threading.SpinWait.SpinUntil(() => Frames.TryDequeue(out frame), 3000))
            throw new TimeoutException("Steam fixture frame");
        return frame;
    }
    protected override object Invoke(MethodInfo method, object[] args)
    {
        bool tracked = method.Name == "SendTrackedAsync";
        if (!tracked && method.Name != "TrySend") throw new InvalidOperationException(method.Name);
        LastPacket = (byte[])args[3];
        Frames.Enqueue(Encoding.UTF8.GetString(LastPacket).TrimEnd());
        if (tracked) return System.Threading.Tasks.Task.FromResult(true);
        args[4] = null;
        return true;
    }
}

public static partial class PairNativeFixture
{
    static readonly Type Coordinator = typeof(LevelExitSync);
    static void Field(object owner, string name, object value) => owner.GetType().GetField(name, All).SetValue(owner, value);

    sealed class ExitPeer
    {
        internal readonly NetNode Net;
        internal readonly ModEntry Entry = Blank<ModEntry>();
        internal readonly Level Main = FixtureLevel(false), Sub = FixtureLevel(true);
        internal readonly LevelExitSync Sync;
        internal readonly Game Game = Blank<Game>();
        internal readonly Exit Door;
        internal SharedLootRun Loot;
        internal LootChannel Channel => (LootChannel)AccessTools.Field(typeof(SharedLootRun),"channel").GetValue(Loot);
        internal int Switches, Penalties, Crossings, WrongDoors, Errors, FollowNotices;
        internal bool Down { get => (bool)typeof(ModEntry).GetField("_localFakeDead", All).GetValue(Entry);
            set => Field(Entry, "_localFakeDead", value); }

        internal ExitPeer(bool host, bool inSub, bool doorInSub, string biome, bool entrance = false)
        {
            Net = Node(host);
            Field(Net, "ID", host ? 1 : 2);
            Field(Net, "_hasRemote", true);
            var downed = typeof(ModEntry).GetField("_remoteDowned", All);
            downed.SetValue(Entry, Activator.CreateInstance(downed.FieldType));
            Sync = new LevelExitSync(Entry);
            Field(Sync, "_log", Serilog.Log.Logger);
            Main.game = Sub.game = Game;
            Main.map.id = Sub.map.id = Text(biome);
            var room = Blank<Room>();
            room.isZChild = true;
            room.zLinks = VmList();
            var link = Blank<virtual_contentClue_doorId_id_map_>();
            link.id = 42;
            room.zLinks.push(link);
            Sub.map.rooms.push(room);
            Game.subLevels = VmList();
            Game.subLevels.push(Sub);
            Game.subLevels.push(Main);
            Game.curLevel = inSub ? Sub : Main;
            Game.hero = Blank<Hero>();
            Game.hero._level = Game.curLevel;
            Door = entrance ? Blank<dc.en.inter.exit.BgDoor>() : Blank<Exit>();
            Door._level = doorInSub ? Sub : Main;
            Door._level.entities.push(Door);
            Door.cx = Game.hero.cx = 18;
            Door.cy = Game.hero.cy = 7;
            Door.destLevel = Text("Passage");
            if (doorInSub)
            {
                var otherDoor = Blank<Exit>();
                otherDoor._level = Main; otherDoor.cx = Door.cx; otherDoor.cy = Door.cy;
                otherDoor.destLevel = Text("OtherPassage");
                Main.entities.push(otherDoor);
            }
        }
        internal void Focus(bool independentProcess = false)
        {
            activeExitPeer = this;
            ModEntry._net = Net;
            if (Loot != null)
            {
                nativeGame = Game;
                liveLoot.SetValue(null, Loot);
            }
            if (independentProcess || Loot != null)
                typeof(LobbySession).GetField("<NetRef>k__BackingField", All).SetValue(null, Net);
            else LobbySession.NetRef = Net;
            ModEntry.me = Game.hero;
            typeof(ModEntry).GetProperty("Instance", All).SetValue(null, Entry);
        }
        internal void RemoteDown()
        {
            var field = typeof(ModEntry).GetField("_remoteDowned", All);
            var type = field.FieldType.GetGenericArguments()[1];
            var state = Activator.CreateInstance(type, true);
            Field(state, "LevelId", Main.map.id.ToString());
            Field(state, "UpdatedAtTicks", Stopwatch.GetTimestamp());
            ((IDictionary)field.GetValue(Entry))[Net.IsHost ? 2 : 1] = state;
        }
        internal void Refresh() { Focus(); Sync.RefreshActivePlayers(Net); }
        internal void Press()
        {
            Focus();
            var hook = Coordinator.GetMethod("Hook_Exit_onActivate", All).CreateDelegate<Hook_Exit.hook_onActivate>(Sync);
            hook((door, hero, _) => TerminalExit(door, hero), Door, Game.hero, false);
        }
        internal void ReadReady(string frame)
        {
            Focus();
            Net.HandleLine(frame, Net.IsHost ? 2 : 1, out _);
            if ((bool)Coordinator.GetMethod("ConsumeIncomingExitReadyStates", All).Invoke(Sync, new object[]{Net}))
                Coordinator.GetMethod("MarkExitUiStateDirty", All).Invoke(Sync, null);
        }
        internal void Commit(string frame)
        {
            Focus();
            Net.HandleLine(frame, 1, out _);
            Coordinator.GetMethod("ConsumeExitTransitionCommits", All).Invoke(Sync, new object[]{Net, Game.hero, Game.curLevel});
        }
        internal void Follow()
        {
            Focus();
            Coordinator.GetMethod("TryDelayedDownedExitFollow", All).Invoke(Sync, new object[]{Game.hero, Game.curLevel, Net});
        }
        internal void ReceiveLoot(string line)
        {
            Focus();
            var dispatch = AccessTools.Method(typeof(NetNode),"DispatchTransportLine")
                .CreateDelegate<Func<string,int?,object,System.Threading.Tasks.ValueTask>>(Net);
            dispatch(line,Net.IsHost ? 2 : 1,Net.LootLink.Peer).GetAwaiter().GetResult();
            if (Net.RunOneReceive(false) != line) throw new Exception("loot FIFO lost " + line.Split('|')[0]);
        }
    }

    sealed class ExitWire : IDisposable
    {
        readonly TcpListener listener;
        readonly TcpClient client, accepted;
        readonly StreamReader fromHost, fromClient;
        readonly ExitSteamLink hostBridge, clientBridge;
        internal readonly object HostPeer;
        internal ExitWire(ExitPeer host, ExitPeer peer, bool steam, bool tagged)
        {
            var hn = host.Net; var cn = peer.Net;
            Field(hn, "_useSteamTransport", steam);
            Field(cn, "_useSteamTransport", steam);
            if (steam)
            {
                var server = DispatchProxy.Create<ISteamP2PBridge, ExitSteamLink>();
                var remote = DispatchProxy.Create<ISteamP2PBridge, ExitSteamLink>();
                hostBridge = (ExitSteamLink)(object)server; clientBridge = (ExitSteamLink)(object)remote;
                Field(hn, "_steamBridge", server); Field(cn, "_steamBridge", remote);
                Field(cn, "_steamHostId", new CSteamID(41));
                var connection = new NetNode.SteamClientConnection(new CSteamID(42), 2);
                HostPeer = connection;
                connection.TryCompleteHandshake();
                ((IDictionary)typeof(NetNode).GetField("_steamClients", All).GetValue(hn))[2] = connection;
            }
            else
            {
                listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                client = new TcpClient(); client.Connect((IPEndPoint)listener.LocalEndpoint);
                accepted = listener.AcceptTcpClient();
                client.ReceiveTimeout = accepted.ReceiveTimeout = 3000;
                var connection = new NetNode.ClientConnection(accepted, 2);
                HostPeer = connection;
                connection.TryCompleteHandshake();
                Field(hn, "_listener", listener); Field(cn, "_client", client); Field(cn, "_stream", client.GetStream());
                ((IDictionary)typeof(NetNode).GetField("_clients", All).GetValue(hn))[2] = connection;
                fromHost = new StreamReader(client.GetStream()); fromClient = new StreamReader(accepted.GetStream());
            }
            Announce(host, peer, tagged);
            Announce(peer, host, tagged);
        }
        internal static void Announce(ExitPeer sender, ExitPeer reader, bool tagged)
        {
            int branch = CoopBranchVisibilityPatch.TokenFor(sender.Game.curLevel, out _);
            reader.Net.HandleLine($"ZROOM|{sender.Net.id}|{sender.Main.map.id}|{branch}" + (tagged ? "|b=" + branch : ""), sender.Net.IsHost ? 1 : 2, out _);
        }
        internal string Read(bool hostSent, string verb)
        {
            while (true)
            {
                string frame = hostBridge != null ? (hostSent ? hostBridge : clientBridge).ReadFrame()
                    : (hostSent ? fromHost : fromClient).ReadLine();
                if (frame == null) throw new EndOfStreamException(verb);
                if (frame.StartsWith(verb + "|", StringComparison.Ordinal)) return frame;
            }
        }
        public void Dispose() { fromHost?.Dispose(); fromClient?.Dispose(); client?.Dispose(); accepted?.Dispose(); listener?.Stop(); }
    }

    static ExitPeer activeExitPeer;
    static int expectedExitPenalties = 1;
    public static bool ExitMessage(string __0)
    {
        if (__0.Contains("failed to synchronize")) activeExitPeer.Errors++;
        if (__0.Contains("Following in")) activeExitPeer.FollowNotices++;
        return false;
    }
    public static bool ExitPenalty() { activeExitPeer.Penalties++; return false; }
    public static bool ExitRoomChange(Game __instance, LevelMap __0, bool __2, bool __3)
    {
        var peer = activeExitPeer;
        if (__instance != peer.Game || __0 != peer.Main.map || !peer.Down || peer.Penalties != expectedExitPenalties || __2 || __3)
            throw new Exception("Invalid parent switch or downed penalty order");
        peer.Switches++;
        __instance.curLevel = peer.Main;
        __instance.hero = Blank<Hero>();
        __instance.hero._level = peer.Main;
        ModEntry.me = __instance.hero;
        peer.Down = false; // ModEntry.hook_level_changed clears fake death.
        return false;
    }
    public static bool TerminalExit(dc.Entity __0, Hero __1)
    {
        var peer = activeExitPeer;
        if (__0 != peer.Door || __1 != peer.Game.hero || __1._level != __0._level || peer.Game.curLevel != __0._level ||
            (peer.Switches > 0 && (__1.cx != __0.cx || __1.cy != __0.cy)))
        {
            peer.WrongDoors++;
            throw new Exception("Door, hero and active native room disagree");
        }
        peer.Crossings++;
        var destination = FixtureLevel(false);
        destination.map.id = peer.Door.destLevel;
        destination.game = peer.Game;
        peer.Game.curLevel = __1._level = destination;
        return false;
    }
    public static bool ExitPosition(Hero __instance, int __0, int __1)
    {
        __instance.cx = __0;
        __instance.cy = __1;
        return false;
    }
    static void InstallExitFixture()
    {
        IsolateNodes();
        Properties(typeof(dc.Entity), "cx cy spr destroyed isOutOfGame isOnScreen");
        Properties(typeof(Level), "isSubLevel isSecret __uid boss");
        Properties(typeof(LevelMap), "rooms seed wid hei initDone");
        Properties(typeof(Room), "isZChild zLinks");
        Properties(typeof(virtual_contentClue_doorId_id_map_), "id");
        Properties(typeof(Exit), "destLevel");
        Properties(typeof(dc.String), "length");
        Stub(typeof(ModEntry), "ApplyLocalDownedExitPenaltyIfNeeded", nameof(ExitPenalty));
        Stub(typeof(ModEntry), "PrepareRemoteKingsForLevelTransition", nameof(Skip));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(ExitMessage));
        Stub(Coordinator, "PushReachedExitMessage", nameof(Skip));
        Stub(Coordinator, "IsInBossFight", nameof(Skip));
        Stub(Coordinator, "Localize", nameof(ExitLocalize));
        Stub(Coordinator, "InvokeExitTargetActivate", nameof(TerminalExit));
        Stub(typeof(Hero), "setPosCase", nameof(ExitPosition));
        Stub(typeof(Game).GetMethods().Single(m => m.Name == "activateSubLevel" && m.GetParameters()[2].ParameterType.IsByRef), nameof(ExitRoomChange));
        foreach (var (target, pre, post, final) in new (string, string, string, string)[]{
            ("RefreshActivePlayers", "RefreshHostExitPeers", null, null),
            ("ComputeExpectedPlayerCount", "CountHostExitPeers", null, null),
            ("EnsureReadyStateCache", "BeginExitCache", null, "EndExitCache"),
            ("IsPlayerDownedForExit", null, "FilterExitDowned", null),
            ("TryBeginCoordinatedTransition", "WaitForJoiningPlayers", null, null)})
        {
            HarmonyMethod Patch(string name) => name == null ? null : new HarmonyMethod(typeof(CoopSyncFixes).GetMethod(name, All));
            Hooks.Patch(Coordinator.GetMethod(target, All), prefix:Patch(pre), postfix:Patch(post), finalizer:Patch(final));
        }
    }
    public static bool ExitLocalize(string __0, ref string __result) { __result = __0; return false; }

    static void CheckAliveExit(bool steam, bool tagged, bool sub)
    {
        string biome = sub ? "Castle" : "Throne";
        var host = new ExitPeer(true, sub, sub, biome);
        var peer = new ExitPeer(false, sub, sub, biome);
        host.Door.destLevel = peer.Door.destLevel = Text(sub ? "Passage" : "Astrolab");
        using var wire = new ExitWire(host, peer, steam, tagged);
        host.Refresh(); peer.Refresh();
        int token = CoopBranchVisibilityPatch.TokenFor(host.Game.curLevel, out _);
        peer.Press();
        var ready = wire.Read(false, "EXITREADY");
        host.ReadReady(ready);
        Check(host.Net.NextExitTransitionSequence == 0 && peer.Crossings == 0, "living client waits for host at " + biome);
        host.Press();
        var commit = wire.Read(true, "EXITCOMMIT");
        peer.Commit(commit); peer.Commit(commit);
        string suffix = tagged ? "|b=" + token : "";
        string row = $"{(steam?"Steam":"TCP")} both alive {biome} tagged={tagged}";
        Console.WriteLine($"K3 {row} ready=[{ready}] commit=[{commit}] host={host.Crossings} client={peer.Crossings}");
        Check(host.Crossings == 1 && peer.Crossings == 1 && host.Penalties + peer.Penalties + host.Switches +
            peer.Switches + host.WrongDoors + peer.WrongDoors == 0, row + " keeps the ordinary exit");
        Check(ready == $"EXITREADY|2|18|7|1|1|0|0|{biome}{suffix}" &&
            commit == $"EXITCOMMIT|1|18|7|{biome}|{host.Door.destLevel}{suffix}", row + " exact wire");
    }

    static void CheckExitFences(bool steam)
    {
        var host = new ExitPeer(true, false, false, "Castle");
        var peer = new ExitPeer(false, true, false, "Castle");
        using var wire = new ExitWire(host, peer, steam, false);
        peer.Focus();
        // A real, different exit in the current room happens to occupy the same cell.
        var decoy = Blank<Exit>();
        decoy._level = peer.Sub; decoy.cx = peer.Door.cx; decoy.cy = peer.Door.cy;
        decoy.destLevel = Text("WrongDoor"); peer.Sub.entities.push(decoy);
        peer.Down = true;
        const string frame = "EXITCOMMIT|1|18|7|Castle|Passage";
        peer.Commit(frame); peer.Commit(frame + "|b=0");
        Check(peer.WrongDoors + peer.Crossings + peer.Switches + peer.Penalties == 0, "untagged or unadvertised peer cannot select a retained or colliding exit");
        peer.Net.HandleLine("ZROOM|1|Castle|0|b=0", 1, out _);
        foreach (var tail in new[]{"|b=-1","|b=2147483648","|b=0|b=0","|b=12"})
            peer.Commit(frame + tail);
        peer.Commit("EXITCOMMIT|9|18|7|Throne|Passage|b=0");
        peer.Commit("EXITCOMMIT|9|18|7|Castle|WrongDoor|b=0");
        // Admit the valid main commit, then recover before the game thread consumes it.
        peer.Net.HandleLine(frame + "|b=0", 1, out _);
        peer.Down = false;
        Coordinator.GetMethod("ConsumeExitTransitionCommits", All).Invoke(peer.Sync, new object[]{peer.Net, peer.Game.hero, peer.Sub});
        peer.Down = true;
        peer.Game.subLevels.remove(peer.Main);
        peer.Commit(frame + "|b=0");
        peer.Game.subLevels.push(peer.Main);
        var secondMain = FixtureLevel(false);
        secondMain.game = peer.Game; peer.Game.subLevels.push(secondMain);
        peer.Commit(frame + "|b=0");
        Check(peer.Net.LastAppliedExitTransitionSequence == 0 && peer.WrongDoors + peer.Crossings + peer.Switches + peer.Penalties == 0,
            "foreign biome/branch, bad suffix/destination, recovered hero and missing/duplicate parent all hold");
        peer.Game.subLevels.remove(secondMain);
        peer.Commit(frame + "|b=0"); peer.Commit(frame + "|b=0");
        Check(peer.Net.LastAppliedExitTransitionSequence == 1 && peer.WrongDoors == 0 && peer.Crossings == 1 &&
            peer.Penalties == 1 && peer.Switches == 1, "valid replay crosses only the unique parent door once");
    }

    static void CheckMixedDownedHost(bool steam)
    {
        var host = new ExitPeer(true, true, false, "Castle");
        var client = new ExitPeer(false, false, false, "Castle");
        using var wire = new ExitWire(host, client, steam, false);
        host.Refresh(); client.Refresh();
        host.Down = true; client.RemoteDown(); client.Press();
        string ready = wire.Read(false, "EXITREADY");
        host.ReadReady(ready); host.Follow();
        Field(host.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 16);
        host.Follow();
        Check(!ready.Contains("|b=") && host.Net.NextExitTransitionSequence == 0 &&
            host.Penalties + host.Switches + host.Crossings == 0, "legacy readiness cannot move the downed host across rooms");
    }

    static void AuditK3()
    {
        InstallExitFixture();
        var hostEntrance = new ExitPeer(true, false, false, "T_SewerShort", true);
        var guestEntrance = new ExitPeer(false, false, false, "T_SewerShort", true);
        using (var wire = new ExitWire(hostEntrance,guestEntrance,true,false))
        {
            hostEntrance.Door.destLevel = guestEntrance.Door.destLevel = null;
            hostEntrance.Door.cx = guestEntrance.Door.cx = hostEntrance.Game.hero.cx = guestEntrance.Game.hero.cx = 44;
            hostEntrance.Door.cy = guestEntrance.Door.cy = hostEntrance.Game.hero.cy = guestEntrance.Game.hero.cy = 20;
            hostEntrance.Focus();
            var press = Coordinator.GetMethod("Hook_Exit_onActivate",All).CreateDelegate<Hook_Exit.hook_onActivate>(hostEntrance.Sync);
            Hook_Exit.orig_onActivate unexpected = (_,_,_) => throw new Exception("null destination reached native onActivate");
            void HeldFrame()
            {
                press(unexpected,hostEntrance.Door,hostEntrance.Game.hero,false);
                if (hostEntrance.Sync.TryBeginCoordinatedTransition(hostEntrance.Net,hostEntrance.Door,hostEntrance.Game.hero))
                    throw new Exception("empty BgDoor published EXITCOMMIT");
            }
            HeldFrame();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i=0;i<6244;i++) HeldFrame();
            long allocated = GC.GetAllocatedBytesForCurrentThread()-before;
            guestEntrance.Commit("EXITCOMMIT|2|44|20|T_SewerShort|");
            guestEntrance.Commit("EXITCOMMIT|3|44|20|T_SewerShort|SewerShort");
            Check(allocated==0 && hostEntrance.Net.NextExitTransitionSequence==0 && guestEntrance.Crossings==0 &&
                guestEntrance.Net.LastAppliedExitTransitionSequence==3,"empty BgDoor 44:20 held 6244 frames, 0 B, zero commits or crossings");
        }
        var failures = new List<string>();
        // Frozen-mode penalty controls without a gateway. CheckLiveLootExits exercises the actual fence below.
        var difficulty = TwinCells.Difficulty.CoopDifficultyHooks.Session;
        foreach (int mode in new[]{0,1})
        {
            expectedExitPenalties = mode == 0 ? 1 : 0;
            Check(difficulty.BeginRun(TwinCells.Difficulty.CoopDifficulty.Normal,mode,"new"),"freeze exit mode");
            try
            {
                foreach (bool steam in new[]{false,true})
                foreach (bool hostDown in new[]{false,true})
                foreach (bool inSub in new[]{false,true})
                {
                    var host = new ExitPeer(true, hostDown && inSub, false, "Castle");
                    var peer = new ExitPeer(false, !hostDown && inSub, false, "Castle");
                    using var wire = new ExitWire(host, peer, steam, true);
                    var down = hostDown ? host : peer;
                    var live = hostDown ? peer : host;
                    host.Refresh(); peer.Refresh();
                    down.Down = true; live.RemoteDown();
                    live.Press();
                    string ready = wire.Read(!hostDown, "EXITREADY"), commit = "(none)";
                    down.ReadReady(ready);
                    down.Follow();
                    Field(down.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 14);
                    down.Follow();
                    bool held = down.Crossings == 0 && down.Switches == 0 && (!hostDown || host.Net.NextExitTransitionSequence == 0);
                    // Advance the existing 15-second deadline. Keep the actual candidate check and host gate.
                    Field(down.Sync, "_downedExitFollowStartedTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 16);
                    down.Follow();
                    if (host.Net.NextExitTransitionSequence != 0)
                    {
                        commit = wire.Read(true, "EXITCOMMIT");
                        peer.Commit(commit); peer.Commit(commit);
                    }
                    string row = $"mode={mode} transport={(steam?"Steam":"TCP")} down={(hostDown?"host":"client")} room={(inSub?"Z":"main")}";
                    Console.WriteLine($"K3 {row} ready=[{ready}] commit=[{commit}] held={held} host={host.Crossings} client={peer.Crossings} switch={down.Switches} penalty={down.Penalties} desync={down.Errors} watermark={peer.Net.LastAppliedExitTransitionSequence} levels={host.Game.curLevel.map.id}/{peer.Game.curLevel.map.id}");
                    if (!held || host.Crossings != 1 || peer.Crossings != 1 || down.Penalties != expectedExitPenalties || down.Errors != 0 ||
                        down.Switches != (inSub ? 1 : 0) || peer.Net.LastAppliedExitTransitionSequence != 1 ||
                        host.Game.curLevel.map.id.ToString() != "Passage" || peer.Game.curLevel.map.id.ToString() != "Passage") failures.Add(row);
                }
            }
            finally
            {
                difficulty.EndRun("exit test");
                expectedExitPenalties = 1;
            }
        }
        foreach (bool steam in new[]{false,true})
        foreach (bool sub in new[]{false,true})
            CheckAliveExit(steam, false, sub);
        Check(failures.Count == 0, "K3 exit schedules: " + string.Join("; ", failures));
        foreach (bool steam in new[]{false,true})
        {
            foreach (bool sub in new[]{false,true})
                CheckAliveExit(steam, true, sub);
            CheckExitFences(steam);
            CheckMixedDownedHost(steam);
        }
        CheckLiveLootExits();
    }

    static readonly FieldInfo liveLoot = AccessTools.Field(typeof(SharedLootRun),"current");
    const string ExitCoop = "00000000000000000000000000000001";
    // As the product: every room of the host has its own epoch, and the guest holds a ticket only in the host's room.
    sealed class ExitWorld(ExitPeer side, ExitPeer host) : ILootWorldSource
    {
        public bool TryRead(out LootWorld world)
        {
            bool sub = host.Game.curLevel == host.Sub;
            world = new(ExitCoop,7,new("00000000000000000000000000000002",sub ? 10 : 9,23,42,"Castle",123));
            return side == host || (side.Game.curLevel == side.Sub) == sub;
        }
    }

    // Substitute the admitted PAIR state and CSF epoch. Run the shipped gateway, snapshot,
    // wallet, ordered senders and transaction handlers on each peer's physical connection.
    static void BindExitLoot(ExitPeer side, ExitPeer host, object physical)
    {
        var link = new NetNode.PairLink(physical);
        var exchange = Blank<PairExchange>();
        Field(exchange,"worldAdmitted",true);
        Field(exchange,"playing",true);
        Field(exchange,"<PlaysSharedLoot>k__BackingField",true);
        link.Worker = Blank<PairWorker>();
        Field(link.Worker,"current",exchange);
        Field(side.Net,"_pairLink",link);
        // The restart generation both PCs agreed on when they connected.
        Field(side.Net,"_pairedPositionGeneration",7L);
        if (!side.Net.IsHost) Field(side.Net,"_clientBaselineReceived",1);
        side.Game.data = Blank<dc.tool.GameData>();
        side.Main.map.seed = side.Sub.map.seed = 123;
        side.Loot = (SharedLootRun)Activator.CreateInstance(typeof(SharedLootRun),All,null,new object[]{side.Net,ExitCoop},null);
        side.Focus();
        Field(side.Loot,"connection",link);
        Field(side.Loot,"source",new ExitWorld(side,host));
        side.Net.LootEffectsPending = side.Net.HasEarlierLootEffects;
        AccessTools.Method(typeof(SharedLootRun),"ActivateTransactions").Invoke(side.Loot,null);
        if (side.Net.LootLink != link || SharedLootRun.Gate != side.Loot || !side.Channel.RequireWalletAck)
            throw new Exception("missing live Shared Loot gateway");
    }

    static void CheckLiveLootExits()
    {
        InstallRouteDoors();
        Properties(typeof(dc.libs.Process),"destroyed");
        Properties(typeof(dc.pr.Level),"newLoots"); // the guest looks at the waiting rewards when he comes into a room
        var helper = typeof(HaxeProxy.Runtime.HaxeProxyBase).Assembly.GetType("HaxeProxy.Runtime.Internals.HaxeProxyHelper",true);
        Stub(helper,"AddHook",nameof(Skip));
        Stub(helper,"RemoveHook",nameof(Skip));
        Stub(typeof(SharedLootRun),"Log",nameof(Skip));
        Stub(typeof(Hero),"hudSetMoney",nameof(Skip));
        var difficulty = TwinCells.Difficulty.CoopDifficultyHooks.Session;
        Check(difficulty.BeginRun(TwinCells.Difficulty.CoopDifficulty.Normal,1,"new"),"freeze live Shared Loot mode");
        expectedExitPenalties = 0;
        var failures = new List<string>();
        try
        {
            foreach (bool steam in new[]{false,true})
            foreach (bool hostDown in new[]{false,true})
            foreach (bool sub in new[]{false,true})
            {
                LiveLootExit(steam,hostDown,sub,false,failures);
                if (sub) LiveLootExit(steam,hostDown,sub,true,failures);
            }
        }
        finally
        {
            liveLoot.SetValue(null,null);
            nativeGame = null;
            expectedExitPenalties = 1;
            difficulty.EndRun("exit test");
        }
        Check(failures.Count == 0,"K3 live Shared Loot: " + string.Join("; ",failures));
    }

    static void LiveLootExit(bool steam,bool hostDown,bool sub,bool rescue,List<string> failures)
    {
        var host = new ExitPeer(true,false,false,"Castle");
        var guest = new ExitPeer(false,false,false,"Castle");
        var down = hostDown ? host : guest;
        var live = hostDown ? guest : host;
        var hero = down.Game.hero;
        using var wire = new ExitWire(host,guest,steam,true);
        foreach (var side in new[]{host,guest})
        {
            SetRoute(side,rescue ? "TeleportZ" : "Exit",false);
            Set(routeDoors[side],true,"visible");
            BindExitLoot(side,host,side == host ? wire.HostPeer : null);
        }
        int fences=0,acks=0,commits=0,gains=0;
        bool settled=false, early=false;
        string delayedAck=null;
        void Pump(ExitPeer from,ExitPeer to)
        {
            from.Focus();
            SharedLootRun.Frame();
            var packets=DrainExitFrames(wire,from,steam);
            to.Focus();
            foreach (var line in packets.SelectMany(p=>p.Split('\n',StringSplitOptions.RemoveEmptyEntries)))
            {
                if (line.StartsWith("EXITREADY|")) to.ReadReady(line);
                if (line.StartsWith("EXITCOMMIT|"))
                {
                    commits++;
                    to.Commit(line); to.Commit(line);
                }
                if (!line.StartsWith("LOOT_")) continue;
                if (line.StartsWith("LOOT_FENCE|") && line.Contains("|door|")) fences++;
                if (line.StartsWith("LOOT_GAIN|")) gains++;
                if (line.StartsWith("LOOT_FENCE_ACK|") && !line.Contains("|open|"))
                {
                    acks++;
                    delayedAck=line;
                    continue;
                }
                to.ReceiveLoot(line);
            }
        }
        void Turn() { Pump(host,guest); Pump(guest,host); }
        void Update(ExitPeer side)
        {
            side.Focus();
            ((IOnHeroUpdate)side.Sync).OnHeroUpdate(0.016);
        }
        bool Drained() => host.Channel.Settled && guest.Channel.Settled && host.Channel.IdleSender && guest.Channel.IdleSender;
        for (int i=0;i<64 && !Drained();i++) Turn();
        if (!Drained()) throw new Exception("K3 opening snapshot and wallet did not settle");
        if (sub)
        {
            // One player goes through the Z-door alone. His partner's loot world stays behind or closes with the new epoch.
            down.Focus();
            down.Game.curLevel = down.Game.hero._level = down.Sub;
            ExitWire.Announce(down,live,true);
            for (int i=0;i<4;i++) Turn();
            if (guest.Channel.Settled) throw new Exception("the guest's loot world is still open in another room");
        }
        var room = down.Game.curLevel;
        host.Refresh(); guest.Refresh(); // Observe transport membership before the remote downed update.
        down.Down=true; live.RemoteDown();
        Update(host); Update(guest); Turn();
        // The guest has an unsent gain. Let the door race the report, including on the downed seat.
        guest.Focus(); guest.Channel.ObserveMoney(7);
        PressRoute(live);
        for(int frame=0;frame<16;frame++)
        {
            Turn();
            if (!rescue && frame is 3 or 5)
                Field(down.Sync,"_downedExitFollowStartedTicks",Stopwatch.GetTimestamp()-Stopwatch.Frequency*(frame==3 ? 14 : 16));
            // Repeat unpressed Ready and run the complete frame, including the withdrawal branch.
            Field(down.Sync,"_lastLocalStateSendTick",0L);
            if(frame==10 && delayedAck!=null)
            {
                settled=Drained() && host.Game.data.money==7 && guest.Game.data.money==7;
                host.ReceiveLoot(delayedAck);
            }
            if(host.Crossings==0) Update(host);
            if(guest.Crossings==0) Update(guest);
            // Nobody can acknowledge a fence from another room. Only a downed host still waits for his follow delay.
            if(frame<(!sub ? 10 : hostDown && !rescue ? 5 : 0) && (host.Net.NextExitTransitionSequence!=0 || host.Crossings+guest.Crossings+down.Switches!=0)) early=true;
            if(frame==4 && !rescue && hostDown && fences!=0) early=true;
        }
        Turn();
        // A downed host lies in his room for a while, so the gain of the guest gets into the one purse from another room. A living
        // host leaves at once. Then it waits in the journal of the guest for the next floor.
        if (sub)
        {
            var economy=AccessTools.Field(typeof(LootChannel),"economy").GetValue(guest.Channel);
            int waiting=(int)AccessTools.Field(economy.GetType(),"count").GetValue(economy);
            settled=hostDown ? waiting==0 && host.Game.data.money==7 && guest.Game.data.money==7 : waiting==1;
        }
        int expected=sub ? 0 : 1;
        string row=$"{(steam?"Steam":"TCP")} down={(hostDown?"host":"guest")} room={(sub?"Z":"main")} rescue={rescue}";
        Console.WriteLine($"K3 live {row} fence={fences} ack={acks} commits={commits} host={host.Crossings} guest={guest.Crossings} switches={down.Switches} penalty={down.Penalties} gain={gains} settled={settled} early={early}");
        bool moved = rescue
            ? down.Crossings==0 && down.Switches==0 && down.Down && down.Game.curLevel==room && down.Game.hero==hero &&
                down.FollowNotices==0 && (!hostDown || (bool)Coordinator.GetField("_rescueAuthorized",All).GetValue(down.Sync))
            : down.Crossings==1 && down.Switches==(sub?1:0) && down.Game.curLevel.map==routeMaps[down] &&
                down.FollowNotices==(sub && !hostDown ? 0 : 1); // the living host leaves at once, as in Ordinary
        if(!moved || early || !settled || gains!=expected || fences!=expected || acks!=expected || commits!=1 ||
            host.Net.NextExitTransitionSequence!=1 || guest.Net.LastAppliedExitTransitionSequence!=1 ||
            live.Crossings!=1 || live.Game.curLevel.map!=routeMaps[live] || live.Penalties+down.Penalties+down.Errors+live.Errors!=0 ||
            host.Channel.Faulted || guest.Channel.Faulted) failures.Add(row);
        foreach(var side in new[]{host,guest}) { side.Focus(); SharedLootRun.End("exit test"); SharedLootRun.Frame(); }
    }
}
