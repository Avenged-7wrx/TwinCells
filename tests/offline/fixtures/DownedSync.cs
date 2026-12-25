using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;
using TwinCells.Startup;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// The downed state as both PCs see it: a door that keeps the map id, a scene on one PC, a lost connection, and the
// button that starts a revive. The real node parser, the real fake-death flow and the real level hook run on the
// managed proxy heap of PairNativeFixture. Only drawing, native physics and the socket are replaced.
public static partial class PairNativeFixture
{
    const int Interact = 6; // Options.inGameAction "activate" of v35, checked against the bytecode below

    static readonly List<string> toasts = new();
    static readonly HashSet<int> keysDown = new(), padsDown = new();

    public static bool RecordToast(string __0) { toasts.Add(__0); return false; }
    public static bool RecordPose(string __0, ref bool __result) { downLines.Enqueue(__0.TrimEnd()); __result = true; return false; }
    public static bool KeyClass(ref dc.hxd._Key __result) { __result = Blank<dc.hxd._Key>(); return false; }
    public static bool KeyDown(ref HlFunc<bool, int> __result) { __result = code => keysDown.Contains(code); return false; }
    public static bool PadDown(int __0, ref bool __result) { __result = padsDown.Contains(__0); return false; }
    public static bool TrackView(dc.Viewport __instance, dc.Entity __0) { __instance.tracked = __0; return false; }
    public static bool FixtureLogger(ref Serilog.ILogger __result) { __result = Serilog.Log.Logger; return false; }

    // Controller.longPressLock: an action in it has already fired its long press and waits for the release.
    static readonly ConditionalWeakTable<dc.haxe.ds.IntMap, Dictionary<int, object>> Locks = new();
    public static bool LockSet(dc.haxe.ds.IntMap __instance, int __0, object __1) { Locks.GetOrCreateValue(__instance)[__0] = __1; return false; }
    public static bool LockExists(dc.haxe.ds.IntMap __instance, int __0, ref bool __result)
    { __result = Locks.GetOrCreateValue(__instance).ContainsKey(__0); return false; }

    public static bool ShowEnglish(string __0, ref string __result) { __result = __0; return false; }

    static string gameLanguage = "en";
    public static bool LangClass(ref dc._Lang __result) { __result = Blank<dc._Lang>(); return false; }
    public static bool LangId(ref dc.String __result) { __result = Text(gameLanguage); return false; }

    // Freeing the avatar slot of a departed partner, without the avatar.
    static SyncSeat focused;
    public static bool SlotFreed(int __0, bool __1) { if (__1) { focused.PartnerListed = false; ModEntry.clientIds[__0] = 0; } return false; }

    static void ClockIn(Type owner, params string[] methods) =>
        Clock(owner, methods.Where(m => owner.GetMethod(m, All) != null).ToArray());

    static object Read(object owner, string name) =>
        (owner as Type ?? owner.GetType()).GetField(name, All).GetValue(owner is Type ? null : owner);

    public static void RunDownedSync(string directory, string hlboot)
    {
        root = directory;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().CreateLogger();
        var errors = new List<string>();
        int rows = 0;
        void Row(string name, Action body)
        {
            rows++;
            try { body(); Console.WriteLine("PASS " + name); }
            catch (Exception e)
            {
                errors.Add(name);
                e = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
                Console.WriteLine("FAIL " + name + ": " + (e.GetType() == typeof(Exception) ? e.Message : e.ToString()));
            }
            finally
            {
                PairMode.Leave(); LobbySession.NetRef = null; ModEntry._net = null; nativeGame = null;
                keysDown.Clear(); padsDown.Clear(); toasts.Clear(); downLines.Clear(); gameLanguage = "en";
            }
        }
        try
        {
            InstallDownedSync();
            Row("INPUT the revive label draws the native interact action", () => InteractIcon(hlboot));
            Row("INPUT only R and the interact binding hold a revive", ReviveBindings);
            Row("INPUT a menu, a popup or a suspended pad stops the hold", MenuInFront);
            Row("INPUT a revive hold does not recycle or drop a weapon", InteractHold);
            foreach (bool hostDown in new[] { false, true })
                foreach (bool heroFirst in new[] { true, false })
                {
                    Row($"INPUT a hold beside a body raises and nothing else, hostDown={hostDown} heroFirst={heroFirst}", () => HeldBesideBody(hostDown, heroFirst));
                    Row($"INPUT what comes between a press and its release, hostDown={hostDown} heroFirst={heroFirst}", () => InterruptedPress(hostDown, heroFirst));
                }
            foreach (bool hostDown in new[] { false, true })
                Row($"INPUT no hint to raise while its player talks, hostDown={hostDown}", () => HintInATalk(hostDown));
            foreach (bool hostDown in new[] { false, true })
            {
                Row($"ROOM dragged to a map with the same id, hostDown={hostDown}", () => Dragged(hostDown, 1200, 3200, true));
                Row($"ROOM survivor falls while the dragged player loads, hostDown={hostDown}", () => Dragged(hostDown, 4000, 500, false));
                Row($"ROOM both down in different rooms still end the run, hostDown={hostDown}", () => SplitRooms(hostDown));
                Row($"ROOM an UP from another map does not raise a body here, hostDown={hostDown}", () => UpFromElsewhere(hostDown));
                Row($"SILENT a dropped body releases the avatar, hostDown={hostDown}", () => Silent(hostDown));
                Row($"SCENE a downed player keeps reporting, hostDown={hostDown}", () => Scene(hostDown));
            }
            foreach (bool hostDown in new[] { false, true })
                Row($"WORLD a run that ends while a player lies down, hostDown={hostDown}", () => NextWorld(hostDown));
            foreach (bool hostDown in new[] { false, true })
                foreach (var path in new[] { "Door", "Title", "Restart" })
                    Row($"FlyFix2-{path} hostDown={hostDown}", () => DownedTeam(hostDown, path));
            Row("CAMERA a running scene keeps its shot", SceneCamera);
            Row("CAMERA a running scene keeps its shot for the player who is down", DownedCamera);
            Row("LINK the host waits for a lost partner and can be revived", () => LostPartner("return"));
            Row("LINK a partner who reconnects but never enters the world", () => LostPartner("lobby"));
            Row("LINK the host can end the wait for a partner who is joining", () => LostPartner("lobby-skip"));
            Row("LINK a partner who stays away ends the run once", () => LostPartner("expire"));
            Row("LINK the host can end the wait", () => LostPartner("skip"));
            Row("LINK a host who was alone goes down as before", () => LostPartner("alone"));
            Row("LINK a partner lost while both are down ends the run", () => LostPartner("both"));
            Row("LINK a closed pair gate keeps its own exit", () => LostPartner("pair"));
            foreach (var (language, word) in new[] { ("es", "compa\u00f1ero"), ("zh", "\u961f\u53cb"), ("ru", "\u041d\u0430\u043f\u0430\u0440\u043d\u0438\u043a"), ("fr", "partner") })
                Row($"LINK the wait speaks {language}", () => LostPartner("speak", language, word));
        }
        finally { foreach (var p in Buffers) Marshal.FreeHGlobal(p); }
        Console.WriteLine($"DOWNED-SYNC passed={rows - errors.Count}/{rows}");
        if (errors.Count != 0) throw new Exception(string.Join(", ", errors));
    }

    static void InstallDownedSync()
    {
        Install();
        // Before InstallDowned: a patched copy of a method is compiled at once and keeps the getters it inlines.
        Properties(typeof(dc.Entity), "spr destroyed xr yr _targetable");
        Properties(typeof(dc.h2d.Object), "x y");
        Stub(typeof(ModEntry), "Localize", nameof(ShowEnglish)); // before its callers are patched and compiled with it inlined
        InstallDowned();
        IsolateNodes();
        Stub(typeof(NetNode), "HasAnyConnection", nameof(Connected));
        Stub(typeof(NetNode), "TryWritePosition", nameof(RecordPose));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(RecordToast));
        Stub(typeof(ModCore.Module), "get_Logger", nameof(FixtureLogger));
        Stub(typeof(dc.Lang), "get_Class", nameof(LangClass));
        Stub(typeof(dc._Lang), "get_LANG", nameof(LangId));
        Hooks.Unpatch(typeof(dc.haxe.ds.IntMap).GetMethod("set", All), HarmonyLib.HarmonyPatchType.Prefix, Hooks.Id);
        Stub(typeof(dc.haxe.ds.IntMap), "set", nameof(LockSet));
        Stub(typeof(dc.haxe.ds.IntMap), "exists", nameof(LockExists));
        Properties(typeof(dc.libs.Process), "destroyed");
        Properties(typeof(Game), "curCine");
        Properties(typeof(Level), "viewport");
        Properties(typeof(dc.Entity), "initDone dir");
        Properties(typeof(Hero), "awake controller needReleaseActivate");
        Stub(typeof(Team), "removeMember", nameof(RemoveHeroMember));
        Properties(typeof(dc.Entity), "needsLongPress");
        Stub(typeof(Hero), "activateFocus", nameof(UseFocus));
        Properties(typeof(ControllerAccess), "manualLock parent id");
        Properties(typeof(Controller), "isLocked exclusiveId suspendTimer longPressLock");
        Properties(typeof(BindingProfiles), "padA padB padC primary secondary third");
        Properties(typeof(ArrayBytes_Int), "bytes");
        Properties(typeof(Controller), "bindings");
        Stub(typeof(Controller), "padIsDown", nameof(PadDown));
        Stub(typeof(dc.hxd.Key), "get_Class", nameof(KeyClass));
        Stub(typeof(dc.hxd._Key), "get_isDown", nameof(KeyDown));
        Stub(typeof(dc.Viewport), "track", nameof(TrackView));
        Stub(typeof(ModEntry), "BeginRemoteReviveVisibilityRecovery", nameof(RecordRaise));
        foreach (var name in new[] { "ArmJoinSpawnForCurrentLevel", "EnsureHeroVisibilityAfterRoomChange",
            "ResetGhostHeadRuntimeState", "DrainRemoteCombatQueuesAfterLevelChange", "MarkDiveNetGuardAfterSpawnOrRoomChange", "MaybeReaffirmHeroAnim" })
            Stub(typeof(ModEntry), name, nameof(Skip));
        Stub(typeof(ModEntry), "DisposeClientSlot", nameof(SlotFreed));
        Stub(typeof(LobbySession), "Localize", nameof(ShowEnglish));
        Stub(typeof(MobSync), "RemoveHostClientInterestForUser", nameof(Skip));
        // A revive on the managed heap: everything but the native body.
        Stub(typeof(DeadBase), "IsHomunculusNearCorpse", nameof(FixtureTrue));
        foreach (var name in new[] { "StopLocalDeadCine", "RestoreLocalHeroPhysics" }) Stub(typeof(ModEntry), name, nameof(Skip));
        foreach (var name in new[] { "get_targetSprPosX", "get_targetSprPosY", "cancelVelocities" }) Stub(typeof(dc.Entity), name, nameof(Skip));
        foreach (var name in new[] { "unlockControls", "heal", "get_targetSprPosX", "get_targetSprPosY", "cancelVelocities" })
            if (typeof(Hero).GetMethod(name, All | BindingFlags.DeclaredOnly) is { } own) Stub(own, nameof(Skip));
        // The process update of a body, without its drawing.
        Stub(typeof(dc.GameCinematic), "update", nameof(Skip));
        foreach (var name in new[] { "SuppressCineEffects", "HasLiveHomunculus", "HideHero", "EnsureCorpse", "EnsureHomunculus",
            "MaintainLocalHomunculusControl", "EnsureCorpseFalling" }) Stub(typeof(DeadBase), name, nameof(Skip));
        var ghost = typeof(GhostHero);
        Stub(ghost.GetConstructors(All).Single(c => !c.IsStatic), nameof(Skip));
        Stub(ghost, "SetLabel", nameof(Skip));
        // InstallDowned already clocks the shared part. These run on the same clock.
        ClockIn(typeof(ModEntry), "RunFramePresence", "AwaitLostPartner", "hook_level_changed", "ConsumeReviveRequests",
            "ReviveLocalPlayer", "ProcessReviveHold", "ResetReviveHold");
        ClockIn(typeof(NetNode), "HandleLine");
        ClockIn(typeof(LobbySession), "ReleaseInteractAfterRevive");
    }

    // ---- one PC ----
    sealed class SyncSeat
    {
        internal readonly NetNode Net;
        internal readonly ModEntry Entry = Blank<ModEntry>();
        internal readonly Game Game = Player(2);
        internal readonly Level Hall = Blank<Level>(), Tower = Blank<Level>();
        internal bool PartnerListed = true;
        NetNode.SteamClientConnection guest;
        readonly Action<NetNode> prune, maintain, revive;
        readonly Action presence;

        internal SyncSeat(bool host, string hall = "Castle", string tower = "Castle")
        {
            Net = Node(host);
            Field(Net, "ID", host ? 1 : 2);
            Field(Net, "_connectedClientCount", host ? 1 : 0);
            Field(Net, "_clientBaselineReceived", 1);
            Net.MotionClock = FixtureTicks;
            if (host)
            {
                guest = new NetNode.SteamClientConnection(new Steamworks.CSteamID(42), 2);
                guest.TryCompleteHandshake();
                ((IDictionary)Read(Net, "_steamClients"))[2] = guest;
            }
            Game.hero.awake = Game.hero.initDone = true;
            Game.hero.spr = Blank<dc.libs.heaps.slib.HSprite>();
            Game.subLevels = VmList();
            foreach (var (level, id, sub, uid) in new[] { (Hall, hall, false, 700), (Tower, tower, true, 701) })
            {
                level.game = Game; level.map = Blank<dc.level.LevelMap>(); level.map.id = Text(id);
                level.isSubLevel = sub; level.__uid = uid; level.viewport = Blank<dc.Viewport>();
                Game.subLevels.push(level);
            }
            Game.curLevel = Game.hero._level = Hall;
            Entry.game = Game;
            // The proxy constructor never ran. Give every collection its field initializer.
            foreach (var field in typeof(ModEntry).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                if (field.GetValue(Entry) == null && field.FieldType.IsGenericType &&
                    field.FieldType.Namespace == "System.Collections.Generic" && field.FieldType.GetConstructor(Type.EmptyTypes) != null)
                    field.SetValue(Entry, Activator.CreateInstance(field.FieldType));
            var anchors = typeof(ModEntry).GetField("_safeReviveAnchors", All);
            anchors.SetValue(Entry, Array.CreateInstance(anchors.FieldType.GetElementType(), 24));
            Field(Entry, "_netRole", host ? NetRole.Host : NetRole.Client);
            Field(Entry, "levelId", string.Empty);
            Field(Entry, "_localDownedLevelId", string.Empty);
            Field(Entry, "_localLastDoorMarkerLevelId", hall);
            T Bind<T>(string name) where T : Delegate => typeof(ModEntry).GetMethod(name, All).CreateDelegate<T>(Entry);
            prune = Bind<Action<NetNode>>("PruneRemoteDownedStates");
            maintain = Bind<Action<NetNode>>("MaintainLocalFakeDeath");
            revive = Bind<Action<NetNode>>("ConsumeReviveRequests");
            presence = Bind<Action>("RunFramePresence");
        }

        internal int Id => Net.IsHost ? 1 : 2;
        internal int Partner => 3 - Id;
        internal IDictionary Bodies => (IDictionary)Read(Entry, "_remoteDowned");
        internal bool Down => (bool)Read(Entry, "_localFakeDead");
        internal bool RunEnded => Net.HostDeathLaunchDue;
        internal bool EndShown => (bool)Read(Entry, "_allDownedGameOverShown");
        internal object Peer => ((IDictionary)Read(Net, "_remotes"))[Partner];
        internal bool HeldDown => Peer != null && (bool)Read(Peer, "MotionDown");

        internal void Focus()
        {
            focused = this;
            // Assign the backing fields. The product setter retires the other PC's receiver.
            typeof(LobbySession).GetField("<NetRef>k__BackingField", All).SetValue(null, Net);
            ModEntry._net = Net;
            typeof(ModEntry).GetProperty("Instance", All).SetValue(null, Entry);
            ModEntry.me = Game.hero;
            ModEntry.clientIds[0] = PartnerListed ? Partner : 0;
            nativeGame = Game;
        }
        internal void Call(string name, params object[] args)
        {
            Focus();
            typeof(ModEntry).GetMethod(name, All).Invoke(Entry, args);
        }
        internal void Fall() => Call("EnterLocalFakeDeath", Game.hero, Net);
        internal void Announce() { Call("SendLevel", "Castle"); Call("SendCurrentRoomTarget", true); }

        // The host's real end of the link: the peer cleanup and, on the game thread, what follows from it.
        internal void Drop()
        {
            Focus();
            Net.CleanupHostSteamClient(guest);
            Pump();
        }
        internal void Reconnect()
        {
            Focus();
            guest = new NetNode.SteamClientConnection(new Steamworks.CSteamID(42), 2);
            ((IDictionary)Read(Net, "_steamClients"))[2] = guest;
            Net.CompleteHostHandshake(2);
            Pump();
        }
        // A frame takes no more work after 1 ms, so on a busy PC the end of a link needs several.
        static void Pump()
        {
            for (int frame = 0; frame < 8; frame++)
            {
                using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
                MainThreadPump.ProcessMainThreadQueue();
            }
        }
        internal void Hear(string line)
        {
            Focus();
            if (!Net.HandleLine(line, Partner, out _)) throw new Exception("line was refused: " + line);
        }

        // Hero.onLevelChanged runs after the native code has moved the hero to his new cell.
        internal void Enter(Level level, int cx, int cy, Action beforeChanged = null)
        {
            Focus();
            var old = Game.hero._level;
            Game.curLevel = Game.hero._level = level;
            beforeChanged?.Invoke();
            Game.hero.cx = cx; Game.hero.cy = cy;
            Game.hero.spr.x = cx * 24; Game.hero.spr.y = cy * 24;
            Entry.hook_level_changed((_, _) => { }, Game.hero, old);
            Field(Entry, "_ghost", null); // no avatar on this heap
        }

        // One frame: the presenter always runs, the hero update only without a scene.
        internal void Frame()
        {
            Focus();
            presence();
            if (Game.curCine != null) return;
            Entry.ConsumeRemoteDownedStates(Net);
            revive(Net);
            prune(Net);
            if (Down) maintain(Net);
        }
    }

    // Everything one PC wrote, in order, through the other PC's real parser.
    static List<string> Exchange(SyncSeat from, SyncSeat to)
    {
        var lines = new List<string>();
        while (downLines.TryDequeue(out var write))
            foreach (var line in write.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                lines.Add(line);
                to.Focus();
                if (!to.Net.HandleLine(line, from.Id, out _)) throw new Exception("line was refused: " + line);
            }
        return lines;
    }

    static (SyncSeat Down, SyncSeat Up) Seats(bool hostDown, string tower = "Castle")
    {
        LobbySession._deathRestartCooldownUntil = DateTime.MinValue;
        downLines.Clear();
        nowMs = 20000;
        var host = new SyncSeat(true, "Castle", tower);
        var guest = new SyncSeat(false, "Castle", tower);
        var (down, up) = hostDown ? (host, guest) : (guest, host);
        down.Announce(); Exchange(down, up);
        up.Announce(); Exchange(up, down);
        return (down, up);
    }

    static void Fallen(SyncSeat down, SyncSeat up)
    {
        down.Fall(); Exchange(down, up);
        up.Frame(); Exchange(up, down);
        Check(up.Bodies.Count == 1 && up.HeldDown, "the partner sees the body");
    }

    // The door commit moves both. The survivor arrives first, the downed player after his own load.
    static void Dragged(bool hostDown, int loadMs, int fallMs, bool poses)
    {
        var (down, up) = Seats(hostDown);
        Fallen(down, up);
        up.Enter(up.Tower, 30, 8); Exchange(up, down);
        long arrived = nowMs;
        bool standing = false, shownWhileAlive = false;
        double seen = double.NaN;
        for (; nowMs < arrived + 8000; nowMs += 50)
        {
            if (!standing && nowMs >= arrived + loadMs)
            {
                down.Enter(down.Tower, 31, 8);
                var lines = Exchange(down, up);
                standing = true;
                up.Frame(); Exchange(up, down);
                string order = string.Join(" ", lines.Select(l => l.Split('|')[0]));
                Console.WriteLine($"  arrival lines={order} body={up.Bodies.Count} held={up.HeldDown}");
                if (!poses) continue;
                Check(!down.Down && up.Bodies.Count == 0 && !up.HeldDown, "the player who stood up is not a body any more");
                var report = lines.Single(l => l.StartsWith("PDOWN|")).Split('|');
                Check(report[2] == "0" && report[3] == "744" && report[4] == "192" && report[5] == "Castle",
                    "he reports his new place after LEVEL and ZROOM: " + string.Join("|", report));
                Check(lines.FindIndex(l => l.StartsWith("PDOWN|")) == lines.Count - 1, "the report follows LEVEL and ZROOM");
            }
            if (nowMs == arrived + fallMs) { up.Fall(); Exchange(up, down); }
            if (standing)
            {
                if (poses && !up.Down)
                {
                    double x = 744 + (nowMs - arrived - loadMs) / 10.0;
                    down.Game.hero.spr.x = x;
                    down.Frame(); Exchange(down, up);
                    up.Focus();
                    up.Net.PresentPosition(up.Partner, FixtureTicks(), true, x, 192, 0, null, false, false,
                        out seen, out _, out _, downedView: false, dialog: false, out _);
                }
                else { down.Frame(); Exchange(down, up); }
            }
            up.Frame(); Exchange(up, down);
            shownWhileAlive |= up.EndShown && (standing || nowMs >= arrived + fallMs + 1500);
        }
        Console.WriteLine($"  drawnX={seen.ToString("F1", CultureInfo.InvariantCulture)} ended={up.RunEnded} shown={shownWhileAlive}");
        if (poses) Check(seen > 850, "the avatar moves with his poses");
        Check(!up.RunEnded && !down.RunEnded && !shownWhileAlive, "nobody ends the run while one player stands");
    }

    // A real double down across two rooms of one map id: the first one keeps reporting.
    static void SplitRooms(bool hostDown)
    {
        var (down, up) = Seats(hostDown);
        Fallen(down, up);
        up.Enter(up.Tower, 30, 8); Exchange(up, down);
        long arrived = nowMs;
        for (; nowMs < arrived + 5000; nowMs += 50)
        {
            if (nowMs == arrived + 2000) { up.Fall(); Exchange(up, down); }
            down.Frame(); Exchange(down, up);
            up.Frame(); Exchange(up, down);
            if (nowMs == arrived + 1950) Check(!up.RunEnded && !down.RunEnded && up.Bodies.Count == 1, "one survivor keeps the run");
        }
        var host = hostDown ? down : up;
        Check(host.RunEnded && up.EndShown && down.EndShown, "both down end the run");
    }

    static readonly List<string> raised = new();
    public static bool RecordRaise(int __0) { raised.Add("raise " + __0); return false; }

    static void UpFromElsewhere(bool hostDown)
    {
        var (down, up) = Seats(hostDown, tower: "Throne");
        Fallen(down, up);
        raised.Clear();
        // The survivor is still in the hall when the report of the next map arrives.
        down.Enter(down.Tower, 31, 8); Exchange(down, up);
        up.Frame();
        Check(up.Bodies.Count == 0 && raised.Count == 0, "gone from this map, nothing to show here");
        up.Enter(up.Tower, 30, 8); Exchange(up, down);
        down.Fall(); Exchange(down, up);
        up.Frame();
        Check(up.Bodies.Count == 1, "down again on the new map");
        down.Focus(); down.Net.SendPlayerDownState(false, 744, 192, "Throne"); Exchange(down, up);
        up.Frame();
        Check(up.Bodies.Count == 0 && raised.SequenceEqual(new[] { "raise " + down.Id }), "a revive on the same map still raises him");
    }

    // No report and no UP for six seconds, for example after a world that was cut short.
    static void Silent(bool hostDown)
    {
        var (down, up) = Seats(hostDown);
        Fallen(down, up);
        nowMs += 5950; up.Frame();
        Check(up.Bodies.Count == 1 && up.HeldDown, "six seconds of silence are allowed");
        nowMs += 100; up.Frame();
        Check(up.Bodies.Count == 0 && !up.HeldDown, "the body and the held avatar go together");
        nowMs += 500;
        down.Frame(); Exchange(down, up); up.Frame();
        Check(up.Bodies.Count == 1 && up.HeldDown, "a player who is still down comes back as a body");
    }

    // Team.removeMember #4475 removes one entry and does nothing if it wasn't there.
    static bool RemoveHeroMember(Team __instance, dc.Entity __0)
    {
        __instance.members.remove(__0);
        return false;
    }

    // A real downed exchange followed by the VM's two exits from the current level.
    // Never seed the partner shell as a member. KingSkin.new #10467 doesn't do that.
    static void DownedTeam(bool hostDown, string path)
    {
        var (down, up) = Seats(hostDown);
        foreach (var seat in new[] { down, up })
        {
            seat.Hall.teamHero = Blank<Team>();
            seat.Hall.teamHero.members = VmList();
            seat.Tower.teamHero = Blank<Team>();
            seat.Tower.teamHero.members = VmList();
            var local = seat.Game.hero;
            local.cd = Blank<Cooldown>();
            local._targetable = true; // Hero.new #4901, then wakeup #1984
            local._team = seat.Hall.teamHero;
            local._team.members.push(local);
        }
        Fallen(down, up);
        down.Focus();
        var hero = down.Game.hero;
        var hall = down.Hall.teamHero.members;
        var tower = down.Tower.teamHero.members;
        Check(down.Down && !hero._targetable && hall.length == 1, "downed hero masked in home team");
        void Unregister(Level level) => typeof(MobSync).GetMethod("Hook_Level_unregisterEntity", All).Invoke(null,
            new object[] { (Hook_Level.orig_unregisterEntity)((_, _) => { }), level, hero });
        void Door(Level next)
        {
            // #663 -> Hero.clean #1994 -> set_level(null) #790. For an awake hero
            // #665 moves the team BEFORE the level-changed hook can clear fake death.
            Unregister(hero._level);
            down.Enter(next, 20, 7, () =>
            {
                if (hero._team != next.teamHero && hero._targetable) // #757
                {
                    hero._team.members.remove(hero);
                    next.teamHero.members.push(hero);
                }
                hero._team = next.teamHero;
            });
        }
        if (path == "Door")
        {
            Door(down.Tower);
            bool moved = !down.Down && hero._targetable && hall.length == 0 && tower.length == 1 && tower.getDyn(0) == hero;
            Console.WriteLine($"  awake transfer old={hall.length} new={tower.length} targetable={hero._targetable}");
            Door(down.Hall);
            Check(moved && hall.length == 1 && hall.getDyn(0) == hero && tower.length == 0,
                $"one member each way, after return home={hall.length} away={tower.length}");
        }
        else
        {
            if (path == "Restart") ModEntry.ResetDownedPlayersForRestart();
            else ModEntry.ForgetEndedWorld();
            ModEntry.PrepareLevelProcessTeardown(down.Hall, "level_dispose_before");
            // #2355 destroys the remaining actors. #2356 dispatches #1989 -> #866
            // and unregisters the hero after the setter's only chance to remove it.
            hero.destroyed = true;
            hero.cd = null;
            if (hero._targetable) hero._team.members.remove(hero);
            hero._targetable = false;
            Unregister(down.Hall);
            Check(hall.length == 0 && !hero._targetable && hero.cd == null, $"disposed members={hall.length} flag={hero._targetable}");
        }
        Check(up.Hall.teamHero.members.length == 1 && up.Hall.teamHero.members.getDyn(0) == up.Game.hero &&
            up.Game.hero._targetable, "other seat still has its own live hero");
    }

    // The run ends without a restart boundary for these two: an ending, or the pair lobby and a new run. Each PC lets its own
    // world go (ReturnPairToLobby, User.newGame), then its hero stands in Prisoners' Quarters.
    static void NextWorld(bool hostDown)
    {
        var (down, up) = Seats(hostDown, tower: "PrisonStart");
        Fallen(down, up);
        nowMs += 500;
        foreach (var seat in new[] { down, up })
        {
            seat.Focus();
            typeof(ModEntry).GetMethod("ForgetEndedWorld", All)?.Invoke(null, null);
            // Game.initHero wakes the new hero up. Hero.onLevelChanged, which resets this state too, is not called.
            seat.Game.curLevel = seat.Game.hero._level = seat.Tower;
            seat.Game.hero.spr.x = 744; seat.Game.hero.spr.y = 192;
        }
        downLines.Clear();
        down.Call("SendLevel", "PrisonStart"); Exchange(down, up);
        up.Call("SendLevel", "PrisonStart"); Exchange(up, down);
        var lines = new List<string>();
        for (long end = nowMs + 5000; nowMs < end; nowMs += 50)
        {
            down.Frame(); lines.AddRange(Exchange(down, up));
            up.Frame(); lines.AddRange(Exchange(up, down));
        }
        Console.WriteLine($"  down={down.Down} bodies={up.Bodies.Count} held={up.HeldDown} reports={lines.Count(l => l.StartsWith("PDOWN|"))} at={down.Game.hero.spr.x},{down.Game.hero.spr.y} ended={up.RunEnded || down.RunEnded}");
        Check(!down.Down && lines.All(l => !l.StartsWith("PDOWN|")), "he stands in the next world and reports nothing");
        Check(up.Bodies.Count == 0 && !up.HeldDown, "his partner sees no body");
        Check(!up.RunEnded && !down.RunEnded, "and the run goes on");
    }

    static void Scene(bool hostDown)
    {
        var (down, up) = Seats(hostDown);
        Fallen(down, up);
        object body = up.Bodies[down.Id];
        int reports = 0;
        long start = nowMs;
        down.Game.curCine = Blank<dc.cine.BeholderDeath>();
        for (nowMs += 50; nowMs <= start + 8000; nowMs += 50)
        {
            down.Frame(); reports += Exchange(down, up).Count(l => l.StartsWith("PDOWN|"));
            up.Frame(); Exchange(up, down);
        }
        bool same = ReferenceEquals(body, up.Bodies[down.Id]);
        Console.WriteLine($"  reports in an 8 s scene={reports} sameEpisode={same}");
        Check(same && reports is >= 18 and <= 20, "the same body, and with it one paid revive, for the whole scene");
        // A door the pair commits is a scene as well. He leaves the body there: no more reports.
        var door = typeof(ModEntry).GetField("s_remoteKingRenderDetachedForTransition", All);
        door.SetValue(null, true);
        reports = 0;
        try { for (int i = 0; i < 40; i++, nowMs += 50) { down.Frame(); reports += Exchange(down, up).Count; } }
        finally { door.SetValue(null, false); }
        Check(reports == 0, "a door transition stays silent");
        down.Game.curCine = null;
        reports = 0;
        start = nowMs;
        for (; nowMs < start + 4000; nowMs += 50)
        {
            down.Frame(); reports += Exchange(down, up).Count(l => l.StartsWith("PDOWN|"));
            up.Frame(); Exchange(up, down);
        }
        Console.WriteLine($"  reports in 4 s without a scene={reports}");
        Check(reports is >= 9 and <= 11 && ReferenceEquals(body, up.Bodies[down.Id]), "the ordinary rate is unchanged");
    }

    static void SceneCamera()
    {
        var seat = new SyncSeat(true);
        seat.Focus();
        var view = seat.Hall.viewport;
        var boss = Blank<Mob>();
        var corpse = Blank<RemoteDownedCorpse>();
        Field(corpse, "_templateHero", seat.Game.hero);
        var ensure = typeof(RemoteDownedCorpse).GetMethod("EnsureViewportTracksTemplateHero", All);
        bool Pulled(dc.GameCinematic scene, bool immediate = false)
        {
            seat.Game.curCine = scene;
            view.tracked = boss;
            ensure.Invoke(corpse, new object[] { immediate });
            return ReferenceEquals(view.tracked, seat.Game.hero);
        }
        var shot = Blank<dc.cine.BeholderDeath>();
        Check(Pulled(null), "without a scene the camera follows the hero");
        Check(!Pulled(shot), "a boss scene keeps the boss in the picture");
        Check(Pulled(shot, immediate: true), "creating or removing the body still resets the camera");
        shot.destroyed = true;
        Check(Pulled(shot), "the camera returns after the scene");
        Check(Pulled(corpse) && Pulled(Blank<RemoteDownedCorpse>()) && Pulled(Blank<DeadBase>()), "a fake-death body is not a scene");
    }

    // The same scene for the player who is down: his own body and the automatic spectate camera follow the partner.
    static void DownedCamera()
    {
        var seat = new SyncSeat(true);
        seat.Focus();
        var view = seat.Hall.viewport;
        var boss = Blank<Mob>();
        var hero = seat.Game.hero;
        var body = Blank<DeadBase>();
        Field(body, "_hero", hero);
        var follow = typeof(ModEntry).GetMethod("TryTrackCameraTarget", All);
        bool Pulled(dc.GameCinematic scene, Action pull)
        {
            seat.Game.curCine = scene;
            view.tracked = boss;
            pull();
            return ReferenceEquals(view.tracked, hero);
        }
        void Body() => body.update();
        void Spectate(bool immediate) => follow.Invoke(seat.Entry, new object[] { hero, immediate, false });
        var shot = Blank<dc.cine.BeholderDeath>();
        Check(Pulled(null, Body) && Pulled(null, () => Spectate(false)), "without a scene the camera follows its target");
        Check(!Pulled(shot, Body), "the body leaves the shot alone");
        Check(!Pulled(shot, () => Spectate(false)), "so does the spectate camera");
        Check(Pulled(shot, () => Spectate(true)), "choosing a target still moves the camera");
        shot.destroyed = true;
        Check(Pulled(shot, Body) && Pulled(shot, () => Spectate(false)), "the camera returns after the scene");
        Check(Pulled(body, Body) && Pulled(Blank<RemoteDownedCorpse>(), () => Spectate(false)), "a fake-death body is not a scene");
    }

    // NetNode.PairTogether, which PairRunEnd covers with a real exchange: false as soon as the partner's link is gone.
    static bool partnerInWorld;
    public static bool PairWorldShared(ref bool __result) { __result = partnerInWorld; return false; }

    static void LostPartner(string mode, string language = "en", string word = null)
    {
        partnerInWorld = true;
        if (mode == "pair") Hooks.Patch(typeof(NetNode).GetProperty("PairTogether", All).GetMethod, prefix: new HarmonyLib.HarmonyMethod(typeof(PairNativeFixture), nameof(PairWorldShared)));
        LobbySession._deathRestartCooldownUntil = DateTime.MinValue;
        typeof(LobbySession).GetField("_role", All).SetValue(null, NetRole.Host); // or a reconnect would reset the run
        nowMs = 20000;
        headOffset = 0;
        var host = new SyncSeat(true);
        int pose = 0;
        // What the guest writes once his hero stands in the world. The body lies at 500, 300.
        void Arrive()
        {
            host.Hear("LEVEL|2|Castle"); host.Hear("ZROOM|2|Castle|0");
            host.Hear(FormattableString.Invariant($"2|520|300|1|Castle|{++pose}"));
            host.PartnerListed = true;
        }
        void Run(int ms) { for (long end = nowMs + ms; nowMs < end; nowMs += 50) { host.Frame(); downLines.Clear(); } }
        bool Toast(string part) => toasts.Any(t => t.Contains(part));
        if (mode == "alone") host.Drop(); else Arrive();
        toasts.Clear();
        if (mode == "pair") PairMode.Request();
        host.Fall();
        Field(host.Entry, "_localDeadCine", Blank<DeadBase>());
        Run(4000);
        if (mode == "alone")
        {
            Check(host.RunEnded && Toast("All players are down."), "nobody to wait for");
            return;
        }
        Check(!host.RunEnded && toasts.Count == 0, "a living partner keeps the run");
        if (mode == "both")
        {
            host.Hear("PDOWN|2|1|10|10|Castle");
            host.Frame();
            host.Drop();
            Run(1000);
            Check(host.RunEnded && Toast("All players are down."), "he was down as well");
            return;
        }
        keysDown.Add(82); // still held from the moment the connection died
        gameLanguage = language;
        smokeRussian = language == "ru";
        try
        {
            host.Drop();
            partnerInWorld = false;
            Check(host.Peer == null && !host.PartnerListed && NetNode.ConnectedClientCount == 0, "the host has cleared the lost peer");
            if (mode == "pair")
            {
                Run(1000);
                Check(!Toast("lost connection") && Toast("All players are down."), "no wait behind the pair gate");
                return;
            }
            Run(5000);
            Console.WriteLine($"  after 5 s ended={host.RunEnded} toasts={string.Join(" / ", toasts)}");
            Check(!host.RunEnded && Toast("90") && !Toast("All players"), "the run goes on with a visible limit");
            keysDown.Clear();
            Run(20000);
            Check(!host.RunEnded && Toast("70"), "the countdown moves on");
            if (mode == "speak")
            {
                host.Reconnect(); Run(1000);
                keysDown.Add(82); Run(2500);
                var own = toasts.Where(t => !t.Contains("disconnected from")).ToArray();
                Console.WriteLine("  " + string.Join(" / ", own.Distinct()));
                // Every line about the partner in his language. The hint between them has no partner in it.
                Check(own.Count(t => t.Contains(word, StringComparison.OrdinalIgnoreCase)) >= 5 && host.RunEnded, "all of the wait speaks " + language);
                Check(own.Any(t => t.Contains("Your partner")) == (language == "fr"), "no English line in between");
                return;
            }
        }
        finally { smokeRussian = false; }
        if (mode == "return")
        {
            toasts.Clear();
            host.Reconnect();
            Run(30000);
            Check(!host.RunEnded && host.Down && Toast("joining") && !Toast("lost connection"), "a finished handshake is not a partner in the world yet");
            Check(Toast(" 120 ") && Toast(" 100 "), "he gets the time of a world join, still counted");
            toasts.Clear();
            Arrive();
            bool told = false;
            for (long end = nowMs + 1000; nowMs < end; nowMs += 50) { host.Frame(); while (downLines.TryDequeue(out var line)) told |= line.StartsWith("PDOWN|1|1|"); }
            Check(told, "the guest who is back is told about the body");
            Run(150000);
            Check(!host.RunEnded && !host.EndShown && toasts.Count == 0, "and the countdown is over");
            host.Hear("PREVIVE|2|1");
            host.Frame();
            var sent = downLines.ToArray();
            Console.WriteLine($"  revived down={host.Down} life={host.Game.hero.life} sent={string.Join(" ", sent)}");
            Check(!host.Down && host.Game.hero.life >= host.Game.hero.maxLife / 2, "he revives the host");
            Check(sent.Any(l => l.StartsWith("PDOWN|1|0|")), "and hears that the host is up");
            host.Fall(); Run(4000);
            Check(!host.RunEnded && toasts.Count == 0, "the next fall starts without the old wait");
            host.Drop(); toasts.Clear(); Run(1000);
            Check(!host.RunEnded && Toast("90"), "a second loss gets its own full time");
            return;
        }
        toasts.Clear();
        if (mode.StartsWith("lobby"))
        {
            host.Reconnect();
            Run(60000);
            Check(!host.RunEnded && Toast("joining"), "he may take his time to load");
        }
        if (mode.EndsWith("skip"))
        {
            keysDown.Add(82); Run(1000);
            Check(!host.RunEnded, "a short press does not end the run");
            keysDown.Clear(); Run(100);
            keysDown.Add(82); Run(2500);
        }
        else
        {
            Run(mode == "lobby" ? 59500 : 64500);
            Check(!host.RunEnded && Toast(" 1 "), "the last seconds are counted");
            Run(3000);
        }
        Console.WriteLine($"  {mode} ended={host.RunEnded} last={toasts.LastOrDefault()}");
        Check(host.RunEnded && !Toast("All players"), "the run ends and says why");
        int said = toasts.Count;
        Run(2000);
        Check(toasts.Count == said, "said once");
    }
    // ui.LightTip.addActivate builds the label over the body. It shows the icon of one action for the active device.
    static void InteractIcon(string hlboot)
    {
        byte[] binary = System.IO.File.ReadAllBytes(hlboot);
        if (Convert.ToHexString(SHA256.HashData(binary)) != EnvironmentPins.HlbootSha256) throw new Exception("Unpinned HL input");
        var code = HlCode.FromBytes(binary);
        var tip = code.Types.OfType<HlTypeWithObj>().Single(t => t.Name == "ui.LightTip");
        var body = code.GetFunctionById(tip.Obj.Protos.Single(p => p.Name == "addActivate").FIndex);
        // [6] is allocated as four bytes: Int slot, Int value, Int shift, Shl, SetMem.
        int store = Array.FindIndex(body.Opcodes, o => o.Kind == HlOpcodeKind.SetMem);
        int value = body.Opcodes[store].Parameters[2];
        var load = body.Opcodes.Take(store).Last(o => o.Kind == HlOpcodeKind.Int && o.Parameters[0] == value);
        Check(code.Ints[load.Parameters[1]] == Interact, "the icon beside the label is action " + code.Ints[load.Parameters[1]]);
    }

    static ArrayBytes_Int Codes(Func<int, int> code)
    {
        const int actions = 38;
        var memory = Marshal.AllocHGlobal(actions * 4);
        Buffers.Add(memory);
        for (int i = 0; i < actions; i++) Marshal.WriteInt32(memory, i * 4, code(i));
        var array = Blank<ArrayBytes_Int>();
        array.length = actions;
        Set(array, memory, "bytes");
        return array;
    }

    // A hero with a pad and a keyboard. Interact is pad button 106 and key 406 unless a row binds it again.
    sealed class Controls
    {
        internal readonly Controller Pad = Blank<Controller>();
        internal readonly ControllerAccess Access = Blank<ControllerAccess>();
        readonly BindingProfiles bindings = Blank<BindingProfiles>();
        readonly Hero hero;

        internal Controls(Hero hero)
        {
            this.hero = hero;
            Access.parent = Pad; hero.controller = Access;
            Access.id = Text("hero");
            Pad.longPressLock = Blank<dc.haxe.ds.IntMap>();
            Set(Pad, bindings, "bindings");
            Bind(106, 406);
        }
        internal void Bind(int interactPadA, int interactKey)
        {
            bindings.padA = Codes(a => a == Interact ? interactPadA : 100 + a);
            bindings.padB = Codes(a => 200 + a);
            bindings.padC = Codes(a => a == Interact ? -1 : 300 + a);
            bindings.primary = Codes(a => a == Interact ? interactKey : 400 + a);
            bindings.secondary = Codes(a => 500 + a);
            bindings.third = Codes(a => a == Interact ? -1 : 600 + a);
        }
        internal static void Press(bool pad, params int[] codes)
        {
            keysDown.Clear(); padsDown.Clear();
            foreach (int code in codes) (pad ? padsDown : keysDown).Add(code);
        }
        internal bool Held(bool pad, params int[] codes)
        {
            Press(pad, codes);
            return ReviveInput.IsReviveHoldInputDown(hero);
        }
        internal bool LongPressFired => Locks.GetOrCreateValue(Pad.longPressLock).ContainsKey(Interact);
    }

    static void ReviveBindings()
    {
        var hero = Blank<Hero>();
        var controls = new Controls(hero);
        var wrong = new List<string>();
        for (int table = 1; table <= 6; table++)
            for (int action = 0; action < 38; action++)
            {
                int code = table * 100 + action;
                bool bound = action == Interact && table is 1 or 2 or 4 or 5;
                if (controls.Held(table <= 3, code) != bound) wrong.Add($"{table}:{action}");
            }
        Console.WriteLine($"  wrong table:action pairs={wrong.Count}" + (wrong.Count == 0 ? "" : " first=" + string.Join(" ", wrong.Take(8))));
        Check(wrong.Count == 0, "attack, shield, skills, heal, jump and movement never hold a revive");
        Check(!controls.Held(false, 402, 403, 411, 407) && !controls.Held(true, 102, 103, 121, 107), "nor any mix of them");
        Check(controls.Held(false, 82), "R holds it");
        controls.Bind(0, -1);
        Check(controls.Held(true, 0) && !controls.Held(false, 0), "the first pad button is a real binding, an unbound key is not");
        controls.Bind(-1, 0);
        Check(controls.Held(false, 0) && !controls.Held(true, 0), "so is the first mouse button");
        hero.controller = null;
        Check(controls.Held(false, 82) && !controls.Held(false, 406), "R works without a controller");
    }

    // The world keeps running behind a menu in a live session. The hero himself reads no input there.
    static void MenuInFront()
    {
        var hero = Blank<Hero>();
        var controls = new Controls(hero);
        bool Any() => controls.Held(false, 82) || controls.Held(true, 106) || controls.Held(false, 406);
        bool All() => controls.Held(false, 82) && controls.Held(true, 106) && controls.Held(false, 406);
        Check(All(), "R, the pad and the key work in the world");
        controls.Pad.exclusiveId = Text("ReplaceItem");
        Check(!Any(), "a popup or the pause inventory owns the buttons");
        controls.Pad.exclusiveId = controls.Access.id;
        Check(All(), "the hero may own them himself");
        controls.Pad.exclusiveId = null;
        controls.Pad.suspendTimer = double.MaxValue;
        Check(!Any(), "the pad is suspended for a moment after a menu");
        controls.Pad.suspendTimer = 0;
        controls.Pad.isLocked = true;
        Check(!Any(), "a locked controller");
        controls.Pad.isLocked = false;
        controls.Access.manualLock = true;
        Check(!Any(), "locked access");
    }

    // The native hold of the same button recycles the drop under the body, or throws the backpack weapon away.
    static void InteractHold()
    {
        var cost = typeof(CoopReviveCostPatch);
        void Bind(string name, object value) => cost.GetField(name, All).SetValue(null, value);
        int charges = 1;
        foreach (var (name, source) in new[] { ("RemoteDowned", "_remoteDowned"), ("RemoteDownedCines", "_remoteDownedCines") })
            Bind(name, typeof(ModEntry).GetField(source, All));
        Bind("ChargeReader", (Func<Hero, int>)(_ => charges));
        Bind("LangReader", (Func<string>)(() => "en"));
        Bind("Published", true);
        var hint = typeof(ModEntry).GetMethod("ShowReviveHintFor", All);
        Hooks.Patch(hint, new HarmonyLib.HarmonyMethod(cost, "BeforeShowHint"));
        try
        {
            bool Claimed(bool pad, int code, int held = 1, double x = 0, bool body = true, bool menu = false)
            {
                var (down, up) = Seats(false);
                if (body) Fallen(down, up);
                charges = held;
                up.Game.hero.spr.x = x;
                var controls = new Controls(up.Game.hero);
                if (menu) controls.Pad.exclusiveId = Text("ReplaceItem");
                Controls.Press(pad, code);
                for (int i = 0; i < 6; i++, nowMs += 50)
                {
                    up.Call("UpdateReviveHintsByProximity");
                    up.Call("ProcessReviveHold", up.Net);
                }
                return controls.LongPressFired;
            }
            Check(Claimed(true, 106) && Claimed(false, 406), "beside a body the hold is a revive and nothing else");
            Check(!Claimed(true, 102) && !Claimed(true, 999), "without the button nothing is taken from the game");
            Check(!Claimed(true, 106, held: 0), "without a flask charge the hold stays with the game");
            Check(!Claimed(true, 106, x: 300) && !Claimed(true, 106, body: false), "and so it does away from a body");
            Check(!Claimed(true, 106, menu: true), "or behind a menu");
        }
        finally { Hooks.Unpatch(hint, HarmonyLib.HarmonyPatchType.Prefix, Hooks.Id); Bind("Published", false); }
    }

    // In a scene the hero update of the mod ends early, because the game has the buttons. The label over the body must not go on promising the hold.
    static void HintInATalk(bool hostDown)
    {
        var (down, up) = Seats(hostDown);
        Fallen(down, up);
        up.Game.hero.spr.x = 0;
        var controls = new Controls(up.Game.hero);
        var cines = (IDictionary)Read(up.Entry, "_remoteDownedCines");
        var corpse = Blank<RemoteDownedCorpse>();
        cines.Clear();
        foreach (var id in ((IDictionary)Read(up.Entry, "_remoteDowned")).Keys) cines[id] = corpse;
        var update = typeof(ModEntry).GetMethods(All).Single(m => m.Name.EndsWith("IOnHeroUpdate.OnHeroUpdate", StringComparison.Ordinal));
        string Label() => (string)Read(corpse, "_interactionLabelText");
        up.Call("UpdateReviveHintsByProximity");
        Check(Label() == "Hold to revive.", "the hint is there beside the body: " + Label());
        up.Game.curCine = Blank<dc.GameCinematic>();
        controls.Pad.exclusiveId = null;
        Controls.Press(true, 106);
        for (int i = 0; i < 90; i++, nowMs += 16) update.Invoke(up.Entry, new object[] { 0.016 });
        Check(Label() == null && !downLines.Any(l => l.StartsWith("PREVIVE|")), "it is gone in the talk, where the hold raises nobody: " + Label());
        Controls.Press(true);
        up.Game.curCine = null;
        up.Call("UpdateReviveHintsByProximity");
        Check(Label() == "Hold to revive.", "and back behind it: " + Label());
        cines.Clear();
    }

    static readonly List<string> used = new();
    static dc.Entity thing;
    // Hero.hx:3203: the focus is cleared, and the button has to come up before the next use.
    public static bool UseFocus(Hero __instance, bool __0)
    {
        if (__instance.focused == null) return false;
        used.Add(__0 ? "long" : "short");
        __instance.focused = null;
        __instance.needReleaseActivate = true;
        return false;
    }

    // Controller.updateLongPress (Controller.hx:432) and the button part of Hero.updateInteraction (Hero.hx:3271).
    sealed class NativeInteract
    {
        readonly Hero hero;
        readonly Dictionary<int, object> spent;
        long since = -1;
        bool wasDown;
        internal NativeInteract(Hero hero, Controls controls) { this.hero = hero; spent = Locks.GetOrCreateValue(controls.Pad.longPressLock); }
        internal void Update(bool down)
        {
            int press = -1;
            if (down)
            {
                if (since < 0) since = nowMs;
                if (nowMs - since >= 700 && spent.TryAdd(Interact, true)) press = 2;
            }
            else
            {
                spent.Remove(Interact);
                if (since >= 0 && nowMs - since <= 250) press = 1;
                since = -1;
            }
            hero.focused = thing;
            if (!down) hero.needReleaseActivate = false;
            if (hero.focused != null && !hero.needReleaseActivate)
            {
                if (!thing.needsLongPress) { if (down && !wasDown) hero.activateFocus(false); }
                else if (press > 0) hero.activateFocus(press == 2);
            }
            wasDown = down;
        }
    }

    // A text, a door, a chest, a shop or a lever acts on the press. A drop or an altar can also be held (needsLongPress).
    static void HeldBesideBody(bool hostDown, bool heroFirst)
    {
        var flask = typeof(ModEntry).GetMethod("TryConsumeOneFlask", All);
        Hooks.Patch(flask, new HarmonyLib.HarmonyMethod(typeof(PairNativeFixture), nameof(FixtureTrue)));
        var wrong = new List<string>();
        int cases = 0;
        try
        {
            foreach (bool pad in new[] { true, false })
                foreach (bool holdable in new[] { false, true })
                    foreach (int held in new[] { 16, 100, 240, 300, 650, 690, 1000, 1600 })
                        foreach (var (body, leaves) in new[] { (true, false), (true, true), (false, false) })
                        {
                            cases++;
                            var (down, up) = Seats(hostDown);
                            if (body) Fallen(down, up);
                            var hero = up.Game.hero;
                            var controls = new Controls(hero);
                            var native = new NativeInteract(hero, controls);
                            thing = Blank<dc.en.Interactive>();
                            thing.needsLongPress = holdable;
                            used.Clear(); downLines.Clear();
                            hero.spr.x = 0; hero.needReleaseActivate = false;
                            long start = nowMs + 200;
                            for (long end = start + held + 400; nowMs < end; nowMs += 16)
                            {
                                bool press = nowMs >= start && nowMs < start + held;
                                if (press) Controls.Press(pad, pad ? 106 : 406); else Controls.Press(pad);
                                if (leaves && nowMs >= start + 48) hero.spr.x = 300;
                                if (heroFirst) native.Update(press);
                                foreach (var name in new[] { "PruneRemoteDownedStates", "UpdateReviveHintsByProximity", "ProcessReviveHold" })
                                    if (name == "UpdateReviveHintsByProximity") up.Call(name); else up.Call(name, up.Net);
                                if (!heroFirst) native.Update(press);
                            }
                            bool raised = downLines.Any(l => l.StartsWith("PREVIVE|"));
                            // Away from a body the game keeps its own rules. Beside it a press that is too short to raise
                            // still counts, with the game's own border for what it can also hold.
                            string want = !body ? (!holdable ? "short" : held <= 250 ? "short" : held >= 700 ? "long" : "")
                                : held <= (holdable ? 250 : 699) ? "short" : "";
                            bool raise = body && !leaves && held >= 700;
                            if (string.Join(",", used) != want || raised != raise)
                                wrong.Add($"pad={pad} holdable={holdable} held={held} body={body} leaves={leaves}: used=[{string.Join(",", used)}] want=[{want}] raised={raised}");
                        }
        }
        finally { thing = null; Hooks.Unpatch(flask, HarmonyLib.HarmonyPatchType.Prefix, Hooks.Id); }
        Console.WriteLine($"  cases={cases} wrong={wrong.Count}{string.Concat(wrong.Take(6).Select(w => Environment.NewLine + "    " + w))}");
        Check(wrong.Count == 0, "a hold that raises uses nothing, a short press still does, pad and keyboard");
    }

    // Everything here stands beside a body and in front of an object that acts on the press.
    static void InterruptedPress(bool hostDown, bool heroFirst)
    {
        var flask = typeof(ModEntry).GetMethod("TryConsumeOneFlask", All);
        Hooks.Patch(flask, new HarmonyLib.HarmonyMethod(typeof(PairNativeFixture), nameof(FixtureTrue)));
        var heroUpdate = typeof(ModEntry).GetMethods(All).Single(m => m.Name.EndsWith(".OnHeroUpdate"));
        var wrong = new List<string>();
        // The frame gets the time since the press and answers whether interact is down.
        void Case(string name, string want, bool raise, Func<int, Hero, Controls, SyncSeat, bool> frame, int length = 900)
        {
            foreach (bool pad in new[] { true, false })
            {
                var (down, up) = Seats(hostDown);
                Fallen(down, up);
                var hero = up.Game.hero;
                var controls = new Controls(hero);
                var native = new NativeInteract(hero, controls);
                thing = Blank<dc.en.Interactive>();
                used.Clear(); downLines.Clear();
                hero.spr.x = 0; hero.needReleaseActivate = false;
                for (int t = -208; t < length; t += 16, nowMs += 16)
                {
                    bool press = frame(t, hero, controls, up), r = keysDown.Contains(82);
                    if (press) Controls.Press(pad, pad ? 106 : 406); else Controls.Press(pad);
                    if (r) keysDown.Add(82);
                    bool popup = controls.Pad.exclusiveId != null; // a popup hides the button from the hero as well
                    if (heroFirst) native.Update(press && !popup);
                    if (up.Game.curCine != null) heroUpdate.Invoke(up.Entry, new object[] { 0.016 });
                    else
                        foreach (var step in new[] { "PruneRemoteDownedStates", "UpdateReviveHintsByProximity", "ProcessReviveHold" })
                        {
                            if (step != "PruneRemoteDownedStates" && up.Down) continue;
                            if (step == "UpdateReviveHintsByProximity") up.Call(step); else up.Call(step, up.Net);
                        }
                    if (!heroFirst) native.Update(press && !popup);
                }
                keysDown.Clear();
                Field(up.Entry, "_localFakeDead", false);
                up.Game.curCine = null;
                up.Call("PruneRemoteDownedStates", up.Net); // nothing is left over for the next seat
                bool raised = downLines.Any(l => l.StartsWith("PREVIVE|"));
                if (string.Join(",", used) != want || raised != raise)
                    wrong.Add($"{name} pad={pad}: used=[{string.Join(",", used)}] want=[{want}] raised={raised}");
            }
        }
        try
        {
            Case("a plain press", "short", false, (t, _, _, _) => t is >= 0 and < 300);
            Case("a popup takes over", "", false, (t, _, controls, _) =>
            {
                controls.Pad.exclusiveId = t is >= 32 and < 500 ? Text("ReplaceItem") : null;
                return t is >= 0 and < 100;
            });
            Case("a scene takes over", "", false, (t, _, _, up) =>
            {
                up.Game.curCine = t is >= 32 and < 500 ? Blank<dc.GameCinematic>() : null;
                return t is >= 0 and < 100;
            });
            // The first press opens a text. The next one falls on the end of that scene, and the game takes it itself.
            Case("a press on the end of a scene", "short,short", false, (t, _, _, up) =>
            {
                up.Game.curCine = t is >= 128 and < 500 ? Blank<dc.GameCinematic>() : null;
                return t is >= 0 and < 100 or >= 460 and < 540;
            });
            Case("the rescuer falls", "", false, (t, _, _, up) =>
            {
                Field(up.Entry, "_localFakeDead", t >= 32);
                return t is >= 0 and < 100;
            });
            Case("another map", "", false, (t, _, _, up) =>
            {
                if (t == 32) up.Enter(up.Tower, 160, 20);
                return t is >= 0 and < 100;
            });
            // Away from the body the game has the press at once. The hold goes on and raises.
            Case("he arrives with the button down", "short", true, (t, hero, _, _) => { hero.spr.x = t < 48 ? 300 : 0; return t is >= 0 and < 1000; }, 1200);
            Case("another object at the release", "", false, (t, _, _, _) =>
            {
                if (t == 48) thing = Blank<dc.en.Interactive>();
                return t is >= 0 and < 300;
            });
            Case("nothing there at the press", "", false, (t, _, _, _) =>
            {
                if (t == -208) thing = null;
                if (t == 48) thing = Blank<dc.en.Interactive>();
                return t is >= 0 and < 300;
            });
            void Key(bool held) { if (held) keysDown.Add(82); else keysDown.Remove(82); }
            Case("R alone", "", true, (t, _, _, _) => { Key(t is >= 0 and < 1000); return false; }, 1200);
            Case("a short press on R", "", false, (t, _, _, _) => { Key(t is >= 0 and < 100); return false; });
            Case("R raises during a short press on interact", "", true, (t, _, _, _) => { Key(t is >= 0 and < 1000); return t is >= 600 and < 800; }, 1200);
        }
        finally { thing = null; Hooks.Unpatch(flask, HarmonyLib.HarmonyPatchType.Prefix, Hooks.Id); }
        Console.WriteLine($"  wrong={wrong.Count}{string.Concat(wrong.Select(w => Environment.NewLine + "    " + w))}");
        Check(wrong.Count == 0, "only a press that nothing took from the player goes back to the game");
    }
}
