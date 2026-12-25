using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.inter;
using dc.en.inter.button;
using dc.en.inter.door;
using dc.en.inter.npc;
using dc.hl.types;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using HaxeProxy.Runtime;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// NET13 WORLDA. Two seats run the built interaction code and talk through the real text protocol. There is no HashLink VM
// here, so the native bodies the doors depend on are repeated below from the pinned hlboot.dat. The numbers are its function ids.
public static partial class PairNativeFixture
{
    static WorldSeat acting;
    static int lagMs; // one way

    sealed class WorldSeat
    {
        internal readonly bool Host;
        internal readonly NetNode Net;
        internal readonly InteractionSync Sync = new(Blank<ModEntry>());
        internal readonly Hero Hero = Blank<Hero>();
        internal readonly Level Main = FixtureLevel(false), Side = LinkedSibling(40);
        internal readonly Queue<(long Due,string Line)> Inbox = new();
        internal readonly List<string> Sent = new();
        internal readonly Dictionary<string,dc.Entity> Things = new();
        internal readonly Dictionary<string,int> Toggles = new();
        internal readonly List<(long Due,Action Run)> Timers = new();
        internal readonly List<string> Upgrades = new();
        // For each door that broke here: may it push and stun the enemies behind it?
        internal readonly Dictionary<Door,bool> Strikes = new();
        internal WorldSeat Peer;
        internal bool Rune = true, SanctuaryOpen, StoryDoor;
        internal int Money = 1000, Keys = 1, Refusals, Pulled, Weights, PlateMs = 300;
        NetNode.SteamClientConnection _link;

        internal WorldSeat(bool host)
        {
            Host = host;
            Net = Node(host);
            Field(Net,"ID",host ? 1 : 2);
            Field(Sync,"_log",Serilog.Log.Logger);
            RetainRooms(Main,Side);
            Main.game.hero = Hero;
            Hero.life = 10;
            Hero._level = Main;
        }

        internal T Hook<T>(string name) where T:Delegate =>
            typeof(InteractionSync).GetMethod(name,All)?.CreateDelegate<T>(Sync);
        internal void Focus() { acting = this; LobbySession.NetRef = Net; ModEntry.me = Hero; }
        internal void Tick()
        {
            Focus();
            for (int i = 0; i < Timers.Count; i++)
                if (Timers[i].Due <= nowMs) { var run = Timers[i].Run; Timers.RemoveAt(i--); run(); }
            ((ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate)Sync).OnHeroUpdate(0);
        }
        internal void Read(int lines = int.MaxValue)
        {
            Focus();
            while (lines-- > 0 && Inbox.TryPeek(out var mail) && mail.Due <= nowMs) Net.HandleLine(Inbox.Dequeue().Line,Host ? 2 : 1,out _);
        }
        internal void Announce() { Focus(); Net.SendRoomTarget("Castle",CoopBranchVisibilityPatch.TokenFor(Hero._level,out _)); }
        internal void Go(Level level) { Hero._level = level; Announce(); }

        internal void Link()
        {
            _link = new NetNode.SteamClientConnection(new Steamworks.CSteamID(42),2);
            _link.TryCompleteHandshake();
            ((IDictionary)typeof(NetNode).GetField("_steamClients",All).GetValue(Net))[2] = _link;
        }
        internal void Unlink()
        {
            Focus();
            typeof(NetNode).GetMethod("CleanupHostSteamClient",All).Invoke(Net,new object[]{_link});
        }

        internal T Put<T>(string name,int cx,int cy = 12,Level level = null) where T:dc.Entity
        {
            var e = AtFixture<T>(level ?? Main);
            e.cx = cx; e.cy = cy; e.life = 1;
            e.spr.x = cx*24; e.spr.y = cy*24;
            Things[name] = e;
            return e;
        }
        internal T PutDoor<T>(string name,int cx,bool closed,bool locked) where T:Door
        {
            var d = Put<T>(name,cx);
            d._closed = closed; d.locked = locked;
            Focus();
            Hook<Hook_Door.hook_init>("Hook_Door_init")(_ => {},d);
            return d;
        }
        internal T Get<T>(string name) where T:dc.Entity => (T)Things[name];
        internal bool Open(string name) => !Get<Door>(name)._closed;
        internal bool Whole(string floor) => Things[floor].life > 0;

        internal string State()
        {
            var all = new List<string>();
            foreach (var (name,e) in Things)
                all.Add(name+"="+(e switch
                {
                    Door d => d.broken ? "broken" : d._closed ? "closed" : "open",
                    Button b => b.activated ? "on" : "off",
                    PressurePlate { multiUse: true } => "-",
                    PressurePlate p => p.active ? "up" : "down",
                    VineLadder v => v.used ? "grown" : "seed",
                    Teleport p => p.opened ? "on" : "off",
                    Portal p => p.visible ? "shown" : "hidden",
                    SecretLever l => l.destroyed ? "gone" : "there",
                    BreakableGround f => f.life > 0 ? "whole" : "gone",
                    _ => "-"
                }));
            return string.Join(" ",all);
        }
    }

    // ---- native bodies ----
    public static bool Carry(NetNode __instance,string __0)
    {
        if (acting == null || acting.Net != __instance) throw new Exception("send from the wrong seat");
        acting.Sent.Add(__0.TrimEnd());
        acting.Peer?.Inbox.Enqueue((nowMs+lagMs,__0.TrimEnd()));
        return false;
    }
    static void Toggled(Door d)
    {
        var name = acting.Things.FirstOrDefault(p => ReferenceEquals(p.Value,d)).Key ?? "?";
        acting.Toggles[name] = acting.Toggles.GetValueOrDefault(name)+1;
    }
    static void Shift(Door d,bool closed) { if (d._closed != closed) { d._closed = closed; Toggled(d); } }
    // Door.open #6927: a broken or open door ignores it. Door.close #6928 closes whatever the lock says.
    public static bool NativeDoorOpen(Door __instance)
    {
        acting.Hook<Hook_Door.hook_open>("Hook_Door_open")((d,_,_,_) => { if (!d.broken) Shift(d,false); },__instance,1,null,null);
        return false;
    }
    public static void NativeDoorClose(Door door,Ref<int> delay) =>
        acting.Hook<Hook_Door.hook_close>("Hook_Door_close")((d,_) =>
        {
            if (d.broken) throw new Exception("Can't close broken door");
            Shift(d,true);
        },door,delay);
    // Harmony cannot patch a proxy method that takes a Ref<T>. Redirect the calls instead.
    public static IEnumerable<CodeInstruction> DoorCloseCalls(IEnumerable<CodeInstruction> code)
    {
        var close = typeof(Door).GetMethod("close",All,null,new[]{typeof(Ref<int>)},null);
        foreach (var op in code)
        {
            if (op.Calls(close)) { op.opcode = System.Reflection.Emit.OpCodes.Call; op.operand = typeof(PairNativeFixture).GetMethod(nameof(NativeDoorClose)); }
            yield return op;
        }
    }
    static void Close(Door d) => NativeDoorClose(d,Ref<int>.Null);
    // Door.onDie #6938, then the curse of MoneyDoor.onDie #25212 op 192 and BankMoneyCheckDoor.onDie #25121 op 203.
    public static bool NativeDoorDie(Door __instance)
    {
        var level = __instance._level;
        acting.Hook<Hook_Door.hook_onDie>("Hook_Door_onDie")(d =>
        {
            d.broken = true; d._closed = false;
            acting.Strikes[d] = !(bool)typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks",true).GetProperty("IsAvatarActing",All).GetValue(null);
        },__instance);
        if (__instance is MoneyDoor or BankMoneyCheckDoor && Get<int>(__instance,"penalty") is > 0 and var n)
            NativeCurse(level.game.hero,n);
        return false;
    }
    // Hero.curse #2029 through this module's own hook, when the build has one.
    static void NativeCurse(Hero hero,int count)
    {
        Hook_Hero.orig_curse curse = (h,n,_,_,_) => h.curseCounter += n;
        var hook = acting.Hook<Hook_Hero.hook_curse>("Hook_Hero_curse");
        if (hook == null) curse(hero,count,null,Ref<bool>.Null,Ref<bool>.Null);
        else hook(curse,hero,count,null,Ref<bool>.Null,Ref<bool>.Null);
    }
    // Button.isActivated #22407, Button.setActivated #22405, ATSwitch.onActivationSuccess #25102 -> updateState #3267.
    // The manager counts marked switches. onActivationSuccess marks nothing: Button.onActivate #22406 does that before it.
    public static bool NativeIsActivated(Button __instance,ref bool __result) { __result = __instance.activated; return false; }
    public static bool NativeSetActivated(Button __instance) { __instance.activated = true; return false; }
    public static bool NativeSwitchSuccess(Button __instance)
    {
        var seat = acting;
        if (__instance is BossRushTierButton)
        {
            // #22419: the upgrade of this colour. BossRushTierHotel.setActivated #22389 then marks all three buttons.
            seat.Upgrades.Add(seat.Things.Single(p => ReferenceEquals(p.Value,__instance)).Key);
            foreach (var b in seat.Things.Values.OfType<BossRushTierButton>()) b.activated = true;
            return false;
        }
        if (__instance is not ATSwitch || seat.SanctuaryOpen) return false;
        var here = seat.Things.Values.Where(e => ReferenceEquals(e._level,__instance._level)).ToArray();
        if (here.OfType<ATSwitch>().Any(s => !s.activated)) return false;
        foreach (var d in here.OfType<ATDoor>())
            if (d._closed) d.open(1,null,null); else Close(d);              // ATDoor.toggle #25110
        seat.Timers.Add((nowMs+1000,() => seat.SanctuaryOpen = true));           // closure #34128, after 1000 ms
        return false;
    }
    static void PressTier(WorldSeat seat,string name)
    {
        seat.Focus();
        var b = seat.Get<BossRushTierButton>(name);
        b.setActivated(); b.onActivationSuccess(seat.Hero);
    }
    // LevelMap.getRoomAt #3179. GateC stands for the Cavern door of the Graveyard (TriggeredDoor #21396 ops 37-64).
    static readonly Dictionary<bool,Room> doorRooms = new();
    public static bool NativeRoomAt(int __0,ref Room __result)
    {
        if (!doorRooms.TryGetValue(__0 == 68,out __result))
        {
            __result = doorRooms[__0 == 68] = Blank<Room>();
            Set(__result,Text(__0 == 68 ? "CemCavernExit" : "OneWay2"),"rTemplate");
        }
        return false;
    }
    // CemeteryGraveCave.canBeActivated #23538 asks only this player's story, not the door. openDoor #23542 then sends the signal.
    static void UseCavernKey(WorldSeat seat) { seat.Focus(); Signal(seat,seat.Get<TriggeredDoor>("GateC"),Blank<CemeteryGraveCave>()); }
    static void PressSwitch(WorldSeat seat,string name)
    {
        seat.Focus();
        var s = seat.Get<ATSwitch>(name);
        s.setActivated(); s.onActivationSuccess(seat.Hero);
    }
    // PressurePlate.trigger #8011 and onCooldownEnd #8012: a single-use plate fires 0.3 s later, a repeat plate at once.
    // The plate itself never asks whether it was used before. Only the step on it (#8015) does.
    public static bool NativePlateTrigger(PressurePlate __instance,dc.Entity __0)
    {
        var seat = acting;
        acting.Hook<Hook_PressurePlate.hook_trigger>("ObservePlateTrigger")((p,_) =>
        {
            p.active = false;
            if (p.multiUse) Execute(seat,p); else seat.Timers.Add((nowMs+seat.PlateMs,() => Execute(seat,p)));
        },__instance,__0);
        return false;
    }
    // PressurePlate.executeOn #8014: the doors with the plate's id.
    static void Execute(WorldSeat seat,PressurePlate plate)
    {
        foreach (var d in seat.Things.Values.OfType<TriggeredDoor>().Where(d => Get<string>(d,"wires") == Get<string>(plate,"wires")).ToArray())
            Signal(seat,d,plate);
    }
    // TriggeredDoor.onDistantTrigger #21388. The door takes any number of signals (triggerability Always, #21396 op 16), and each
    // one flips it through openFast #6931 or closeFast #6932. The hooks on Door.open and Door.close see nothing of that.
    static void Signal(WorldSeat seat,TriggeredDoor door,Interactive source)
    {
        Hook_TriggeredDoor.orig_onDistantTrigger flip = (d,_,_) => Shift(d,!d._closed);
        var hook = seat.Hook<Hook_TriggeredDoor.hook_onDistantTrigger>("Hook_TriggeredDoor_onDistantTrigger");
        if (hook == null) flip(door,source,seat.Hero); else hook(flip,door,source,seat.Hero);
    }
    // HiddenTrigger.trigger #6891 ops 8-233: once, and only for the hero of this PC. In the shipped rooms the zone lies right
    // behind a door that starts open (ClockTowerEntrance, CryptBoss, OneWay2, OssBoss, RoofMiniBoss) and shuts it after him.
    static void Cross(WorldSeat seat,string zone)
    {
        seat.Focus();
        var z = seat.Get<HiddenTrigger>(zone);
        if (Get<bool>(z,"crossed")) return;
        Set(z,true,"crossed");
        Signal(seat,seat.Things.Values.OfType<TriggeredDoor>().Single(d => Get<string>(d,"wires") == Get<string>(z,"wires")),z);
    }
    // Door.openFast and Door.closeFast without a signal: an elite's death (#1061 op 2740), a timer and the NPCs.
    static void Fast(WorldSeat seat,string door,bool closed) { seat.Focus(); Shift(seat.Get<Door>(door),closed); }
    // PulleyAttachPoint.trigger #8026 runs the plate's trigger, then Pulley.trigger #7969. 0.3 s later execute #8028 drops the weight.
    // Both put game.hero on the rope, wherever he stands, when the one who pulled is a Hero.
    public static bool NativePulleyTrigger(PulleyAttachPoint __instance,dc.Entity __0)
    {
        var seat = acting;
        seat.Hook<Hook_PressurePlate.hook_trigger>("ObservePlateTrigger")((p,by) =>
        {
            p.active = false;
            seat.Timers.Add((nowMs+300,() => { seat.Weights++; if (by is Hero) seat.Pulled++; }));
        },__instance,__0);
        if (__0 is Hero) seat.Pulled++;
        return false;
    }
    // VineLadder.activate #19119 grows the ladder again when it is asked again. Teleport.open #7582 asks first.
    public static bool NativeGrow(VineLadder __instance)
    {
        acting.Hook<Hook_VineLadder.hook_activate>("Hook_VineLadder_activate")(v => { v.used = true; Count("grown"); },__instance);
        return false;
    }
    public static bool NativeTeleportOpen(Teleport __instance)
    {
        acting.Hook<Hook_Teleport.hook_open>("Hook_Teleport_open")(p => { if (!p.opened) { p.opened = true; Count("teleport"); } },__instance);
        return false;
    }
    // Portal.show #12659. Portal.initGfx #12653 never makes a sprite, so spr is null as in the game.
    public static bool NativePortalShow(Portal __instance)
    {
        acting.Hook<Hook_Portal.hook_show>("Hook_Portal_show")(p => { p.visible = true; Count("portal"); },__instance);
        return false;
    }
    public static bool NativePortalClose(Portal __instance)
    {
        acting.Hook<Hook_Portal.hook_close>("Hook_Portal_close")(p => { Count("closed"); p.destroy(); },__instance);
        return false;
    }
    // Entity.destroy #861. The level drops the entity after the frame.
    public static bool NativeDestroy(dc.Entity __instance)
    {
        if (__instance.destroyed) return false;
        __instance.destroyed = true;
        __instance._level.entities.remove(__instance);
        return false;
    }
    // SecretLever.onActivate #15301 and the end of cine.SecretExitOpening #15295: isUsed, 2 s later Portal.show and lever.destroy.
    static void PullRiftLever(WorldSeat seat)
    {
        seat.Focus();
        var lever = seat.Get<SecretLever>("RiftLever");
        if (lever.isUsed || lever.destroyed) return;
        var level = lever._level;
        level.game.curCine = Blank<dc.cine.SecretExitOpening>();
        seat.Timers.Add((nowMs+1200,() => { if (lever.destroyed) throw new Exception("the lever was taken out of its own scene"); lever.isUsed = true; }));
        seat.Timers.Add((nowMs+3000,() => { lever.portal.show(); lever.destroy(); level.game.curCine = null; }));
    }
    static void Count(string what) => acting.Toggles[what] = acting.Toggles.GetValueOrDefault(what)+1;
    static void Step(WorldSeat seat,string plate) { seat.Focus(); seat.Get<PressurePlate>(plate).trigger(seat.Hero); }
    // Hero.breakBreakableGround #2048: the floor one cell below, both ends included. Without the ram rune it only shakes.
    public static bool NativeBreakGround(Hero __instance,int __0,int __1)
    {
        var seat = acting;
        seat.Hook<Hook_Hero.hook_breakBreakableGround>("Hook_Hero_breakBreakableGround")((h,x,y) =>
        {
            foreach (var f in Floors(h._level).Where(f => f.cy == y+1 && f.cx <= x && x <= f.cx+f.cwid && f.life > 0).ToArray())
                if (seat.Rune) f.kill(); else seat.Refusals++;
        },__instance,__0,__1);
        return false;
    }
    static IEnumerable<BreakableGround> Floors(Level level) =>
        Enumerable.Range(0,level.entities.length).Select(i => level.entities.getDyn(i)).OfType<BreakableGround>();
    // Entity.kill #846, BreakableGround.onDie #19161. The dead floor leaves the level.
    public static bool NativeKill(dc.Entity __instance)
    {
        if (__instance.life <= 0) return false;
        __instance.life = 0;
        acting.Hook<Hook_Level.hook_unregisterEntity>("UnregisterFixture")((l,e) => l.entities.remove(e),__instance._level,__instance);
        return false;
    }
    static void Smash(WorldSeat seat,int x,int y) { seat.Focus(); seat.Hero.breakBreakableGround(x,y); }
    static void Break(WorldSeat seat,string door) { seat.Focus(); var d = seat.Get<Door>(door); d.life = 0; d.onDie(); }
    // MoneyDoor.onActivate #25213 charges before it opens and never asks whether the door was paid for.
    static void Pay(WorldSeat seat,string door)
    {
        seat.Focus();
        var d = seat.Get<Door>(door);
        d.locked = false; seat.Money -= 100; d.open(1,null,null);
    }
    // LockedDoorButton.onActivate #25188 writes the door's fields. Door.open is not called.
    static void UseKey(WorldSeat seat,string door)
    {
        seat.Focus();
        var d = seat.Get<Door>(door);
        if (seat.Keys-- <= 0) throw new Exception("no key");
        Shift(d,false); d.locked = false;
    }

    // ---- world ----
    static void InstallDoorWorld()
    {
        Install();
        IsolateNodes();
        Stub(typeof(NetNode),"HasAnyConnection",nameof(Connected));
        Stub(typeof(NetNode),"SendRaw",nameof(Carry));
        Properties(typeof(dc.Entity),"spr xr yr destroyed");
        Properties(typeof(dc.h2d.Object),"x y");
        Properties(typeof(Level),"isSubLevel isSecret __uid triggers game");
        Properties(typeof(Game),"bossRush");
        Properties(typeof(LevelMap),"rooms seed wid hei initDone");
        Properties(typeof(Room),"isZChild zLinks rTemplate");
        Stub(typeof(LevelMap),"getRoomAt",nameof(NativeRoomAt));
        Properties(typeof(Hashlink.Virtuals.virtual_contentClue_doorId_id_map_),"id");
        Properties(typeof(Door),"broken locked _closed autoClose _breakable");
        Properties(typeof(Button),"activated");
        Properties(typeof(PressurePlate),"active multiUse");
        Properties(typeof(BreakableGround),"cwid");
        Properties(typeof(VineLadder),"used");
        Properties(typeof(Teleport),"opened");
        Properties(typeof(dc.Entity),"visible hei");
        Properties(typeof(Portal),"isExit destMap");
        Properties(typeof(SecretLever),"portal isUsed");
        Properties(typeof(Game),"curCine");
        Properties(typeof(Level),"fx");
        Stub(typeof(Portal),"show",nameof(NativePortalShow));
        Stub(typeof(Portal),"close",nameof(NativePortalClose));
        Stub(typeof(dc.Entity),"destroy",nameof(NativeDestroy));
        Stub(typeof(Door),"open",nameof(NativeDoorOpen));
        foreach (var type in new[]{typeof(Door),typeof(MoneyDoor),typeof(BankMoneyCheckDoor),typeof(TriggeredDoor)})
            Stub(type.GetMethod("onDie",All|BindingFlags.DeclaredOnly),nameof(NativeDoorDie));
        foreach (var caller in new[]{"ApplyRemoteDoorEvents","CheckAndCloseDoorsWhenNoOneNearby","ApplyScriptedDoor"})
            if (typeof(InteractionSync).GetMethod(caller,All) is { } m)
                Hooks.Patch(m,transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(DoorCloseCalls)));
        Stub(typeof(BossRushTierButton).GetMethod("onActivationSuccess",All|BindingFlags.DeclaredOnly),nameof(NativeSwitchSuccess));
        foreach (var type in new[]{typeof(Button),typeof(ATSwitch)})
        {
            Stub(type.GetMethod("setActivated",All|BindingFlags.DeclaredOnly),nameof(NativeSetActivated));
            Stub(type.GetMethod("onActivationSuccess",All|BindingFlags.DeclaredOnly),nameof(NativeSwitchSuccess));
        }
        Stub(typeof(Button),"isActivated",nameof(NativeIsActivated));
        Stub(typeof(PressurePlate),"trigger",nameof(NativePlateTrigger));
        Stub(typeof(PulleyAttachPoint).GetMethod("trigger",All|BindingFlags.DeclaredOnly),nameof(NativePulleyTrigger));
        Stub(typeof(VineLadder),"activate",nameof(NativeGrow));
        Stub(typeof(Teleport),"open",nameof(NativeTeleportOpen));
        Stub(typeof(Hero),"breakBreakableGround",nameof(NativeBreakGround));
        Stub(typeof(dc.Entity),"kill",nameof(NativeKill));
        Stub(typeof(MobSync),"HasLivingTrackedBoss",nameof(LivingBoss));
        // As installed by part 19: the collision flag is the state on the wire.
        Hooks.Patch(typeof(InteractionSync).GetMethod("GetAuthoritativeDoorState",All),
            prefix:new HarmonyMethod(typeof(CoopSyncFixes).GetMethod("ReadNativeDoorState",All)));
        var ticks = typeof(Environment).GetProperty("TickCount64").GetMethod;
        foreach (var m in typeof(InteractionSync).GetMethods(All|BindingFlags.DeclaredOnly).Where(m => !m.IsGenericMethod && m.GetMethodBody() != null))
            if (PatchProcessor.GetOriginalInstructions(m).Any(op => op.Calls(ticks)))
                Hooks.Patch(m,transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(ClockReads)));
    }

    static void Furnish(WorldSeat s)
    {
        for (int i = 1; i <= 3; i++) s.Put<ATSwitch>("S"+i,i*10);
        s.PutDoor<ATDoor>("Blue1",40,false,true); s.PutDoor<ATDoor>("Blue2",44,false,true);
        s.PutDoor<ATDoor>("Orange1",50,true,true); s.PutDoor<ATDoor>("Orange2",54,true,true);
        void Plate(string name,int cx,string id,bool repeat = false)
        {
            var p = s.Put<PressurePlate>(name,cx); p.active = true; p.multiUse = repeat; Set(p,id,"wires");
        }
        Plate("PlateA",58,"a"); Set(s.PutDoor<TriggeredDoor>("GateA",60,true,true),"a","wires");
        Plate("PlateB",62,"b"); Set(s.PutDoor<TriggeredDoor>("GateB",64,false,true),"b","wires");
        s.PutDoor<TriggeredDoor>("GateC",68,!s.StoryDoor,true);               // no plate: a script or an elite's death opens it
        // Derelict Distillery: repeat plates (yellow) at a shut and at an open door.
        Plate("PlateR",130,"r",true); Set(s.PutDoor<TriggeredDoor>("GateR",132,true,true),"r","wires");
        Plate("PlateS",134,"s",true); Set(s.PutDoor<TriggeredDoor>("GateS",136,false,true),"s","wires");
        // Ossuary mini boss: the door falls shut behind the hero, and a plate at the far end opens it again.
        Set(s.PutDoor<TriggeredDoor>("GateT",140,false,true),"t","wires"); Set(s.Put<HiddenTrigger>("ZoneT",142),"t","wires"); Plate("PlateT",148,"t");
        s.Put<PulleyAttachPoint>("Rope",152).active = true;
        s.Put<VineLadder>("Vine",156); s.Put<Teleport>("Port",164);
        s.Put<BossRushTierButton>("Brutality",170); s.Put<BossRushTierButton>("Tactics",174); s.Put<BossRushTierButton>("Survival",178);
        Set(s.PutDoor<MoneyDoor>("Cursed",70,true,false),5,"penalty");         // breakable, so #25206 leaves it unlocked
        s.PutDoor<MoneyDoor>("Gold",74,true,true);
        s.PutDoor<LockedDoor>("Key",78,true,true);
        s.PutDoor<CardLockedDoor>("Card",82,true,true);
        Set(s.PutDoor<BankMoneyCheckDoor>("Bank",86,true,false),3,"penalty");  // breakable, and #25116 never locks it
        s.PutDoor<BankNpcDoor>("Deal",88,true,true);
        s.Get<Door>("Cursed")._breakable = s.Get<Door>("Bank")._breakable = true;
        s.PutDoor<TimedDoor>("Timed",90,true,true);
        s.PutDoor<BossDoor>("Boss",94,false,false);
        s.PutDoor<Door>("Wood",98,true,false);
        var rift = s.Put<Portal>("Rift",190); rift.spr = null; rift.xr = .5; rift.yr = 1; rift.visible = false; rift.hei = 120;
        var back = s.Put<Portal>("RiftBack",194); back.spr = null; back.xr = .5; back.yr = 1; back.visible = back.isExit = true;
        s.Put<SecretLever>("RiftLever",186).portal = rift;
        foreach (var (name,cx,cy) in new[]{("Floor1",100,20),("Floor2",100,30),("Floor3",120,25)})
            s.Put<BreakableGround>(name,cx,cy).cwid = 4;
    }

    static (WorldSeat Host,WorldSeat Guest) NewWorld()
    {
        int lag = lagMs;
        nowMs = 10000; bossAlive = false; lagMs = 0;
        var host = new WorldSeat(true); host.Link(); Furnish(host);
        var guest = Join(host);
        Run(host,guest,64);
        lagMs = lag;
        return (host,guest);
    }
    // A fresh copy of the floor for a player who arrives now. The host's room marker is replayed to him first.
    static WorldSeat Join(WorldSeat host,bool storyDoor = false)
    {
        var guest = new WorldSeat(false) { Peer = host, StoryDoor = storyDoor };
        host.Peer = guest;
        Furnish(guest);
        host.Announce(); guest.Announce();
        return guest;
    }
    static WorldSeat Rejoin(WorldSeat host)
    {
        host.Unlink(); host.Peer = null; host.Link();
        for (int i = 0; i < 100; i++, nowMs += 16) host.Tick();
        return Join(host);
    }
    // Frames of both seats. A line sent in one frame is read before the peer's next one. "perFrame" spreads them out.
    static void Run(WorldSeat host,WorldSeat guest,int ms,int perFrame = int.MaxValue)
    {
        for (long end = nowMs+ms; nowMs < end; nowMs += 16)
        {
            host.Read(perFrame); host.Tick();
            guest.Read(perFrame); guest.Tick();
        }
    }

    static int rowsFailed;
    static void Row(string name,Action body)
    {
        try { body(); Console.WriteLine("PASS door-world "+name); }
        catch (Exception ex) { rowsFailed++; Console.WriteLine("FAIL door-world "+name+": "+ex.GetBaseException().Message.ReplaceLineEndings(" ")); }
    }
    static void Need(bool yes,string what) { if (!yes) throw new Exception(what); }
    static void Same(WorldSeat a,WorldSeat b,params string[] except)
    {
        string[] Rows(WorldSeat s) => s.State().Split(' ').Where(r => !except.Contains(r.Split('=')[0])).ToArray();
        var wrong = Rows(a).Zip(Rows(b)).Where(p => p.First != p.Second).Select(p => $"host {p.First} guest {p.Second}").ToArray();
        Need(wrong.Length == 0,string.Join(", ",wrong));
    }
    static void Sanctuary(params WorldSeat[] seats)
    {
        foreach (var s in seats)
            Need(!s.Open("Blue1") && !s.Open("Blue2") && s.Open("Orange1") && s.Open("Orange2") && s.Toggles.Where(t => t.Key[0]=='B' && t.Key[1]=='l' || t.Key[0]=='O').All(t => t.Value == 1),
                (s.Host ? "host " : "guest ")+s.State()+" toggles "+string.Join(",",s.Toggles));
    }
    // Every case is played on both seats: "actor" acts, "other" is somewhere else.
    static void BothSeats(string name,Action<WorldSeat,WorldSeat,Action<int>> play)
    {
        foreach (bool hostActs in new[]{true,false})
            Row(name+(hostActs ? " [host acts]" : " [guest acts]"),() =>
            {
                var (h,g) = NewWorld();
                play(hostActs ? h : g,hostActs ? g : h,ms => Run(h,g,ms));
            });
    }

    public static void RunDoorWorld(string directory)
    {
        root = directory;
        InstallDoorWorld();
        CurseRows();
        ApartRows();
        foreach (int lag in new[]{0,250}) { lagMs = lag; ScriptRows($"C2 {2*lag} ms round trip: "); }
        lagMs = 0;
        MixedRows();
        SanctuaryRows();
        PaidRows();
        FloorRows();
        RiftRows();
        LateRows();
        GateRows();
        Console.WriteLine($"door-world failures={rowsFailed}");
        if (rowsFailed != 0) throw new Exception(rowsFailed+" door-world rows failed");
    }

    static void CurseRows()
    {
        foreach (string door in new[]{"Cursed","Bank"})
        {
            BothSeats($"C1 breaking the {door} door curses only the player who broke it",(actor,other,run) =>
            {
                int penalty = Get<int>(actor.Get<Door>(door),"penalty");
                Break(actor,door); run(2500);
                Need(other.Get<Door>(door).broken,"the partner still has the door");
                Need(actor.Hero.curseCounter == penalty,"actor curse "+actor.Hero.curseCounter);
                Need(other.Hero.curseCounter == 0,"partner curse "+other.Hero.curseCounter);
            });
            BothSeats($"C1 a player who was in a side room gets the broken {door} door without the curse",(actor,other,run) =>
            {
                other.Go(other.Side); run(100);
                Break(actor,door); run(5000);
                other.Go(other.Main); run(5000);
                Need(other.Get<Door>(door).broken,"the partner still has the door");
                Need(other.Hero.curseCounter == 0 && actor.Hero.curseCounter > 0,$"curses {actor.Hero.curseCounter}/{other.Hero.curseCounter}");
            });
        }
        Row("C1 a reconnecting guest is not cursed by a door that was already broken",() =>
        {
            var (h,g) = NewWorld();
            Break(h,"Cursed"); Run(h,g,100);
            g = Rejoin(h); Run(h,g,5000);
            Need(g.Get<Door>("Cursed").broken && g.Hero.curseCounter == 0,"curse "+g.Hero.curseCounter+" "+g.State());
        });
        Row("C1 the next curse of the partner's own still counts",() =>
        {
            var (h,g) = NewWorld();
            Break(h,"Cursed"); Run(h,g,100);
            g.Focus(); NativeCurse(g.Hero,7);
            Break(g,"Bank");
            Need(g.Hero.curseCounter == 10,"curse "+g.Hero.curseCounter);
        });
        Row("C1 a 'damage' line that reports the door broken does not curse either",() =>
        {
            var (h,g) = NewWorld();
            h.Focus(); h.Net.SendInterDoor(1,70*24,12*24,"damage",true,h.Net.AddressInteraction(h.Main));
            Run(h,g,100);
            Need(g.Get<Door>("Cursed").broken && g.Hero.curseCounter == 0,"curse "+g.Hero.curseCounter);
        });
    }

    static void ApartRows()
    {
        BothSeats("C2 a plate pressed while the partner is in a side room works for him when he returns",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            Step(actor,"PlateA"); Step(actor,"PlateB"); run(3000);
            Need(actor.Open("GateA") && !actor.Open("GateB"),"actor "+actor.State());
            other.Go(other.Main); run(6000);
            Need(actor.Open("GateA") && !actor.Open("GateB"),"the player who pressed the plates lost the doors: "+actor.State());
            Same(actor,other);
            int before = actor.Sent.Count(l => l.StartsWith("INTERPLATE"));
            run(10000);
            Same(actor,other);
            if (!actor.Host) Need(actor.Sent.Count(l => l.StartsWith("INTERPLATE")) == before,"the guest keeps repeating");
        });
        BothSeats("C2 the same after the player who acted takes a side room himself",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            Step(actor,"PlateA"); PressSwitch(actor,"S1"); run(1000);
            actor.Go(actor.Side); run(1000);
            other.Go(other.Main); run(1000);
            actor.Go(actor.Main); run(6000);
            Need(actor.Open("GateA") && other.Open("GateA") && other.Get<ATSwitch>("S1").activated,"actor "+actor.State()+" other "+other.State());
        });
        foreach (string door in new[]{"Wood","Cursed","Bank"})
            foreach (bool away in new[]{false,true})
                BothSeats($"a broken {door} door stuns the enemies behind it only from the side of the player who broke it, {(away ? "also when the partner comes later" : "together")}",(actor,other,run) =>
                {
                    if (away) { other.Go(other.Side); run(100); }
                    Break(actor,door); run(1000);
                    if (away) { other.Go(other.Main); run(3000); }
                    Need(actor.Strikes[actor.Get<Door>(door)],"the door did nothing to the enemies of the player who broke it");
                    Need(other.Get<Door>(door).broken && !other.Strikes[other.Get<Door>(door)],"the replayed door stuns the partner's enemies too");
                });
        BothSeats("C2 a door broken while the partner is away is broken for him as well",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            Break(actor,"Wood"); run(1000);
            other.Go(other.Main); run(3000);
            Need(actor.Get<Door>("Wood").broken && other.Get<Door>("Wood").broken,"actor "+actor.State()+" other "+other.State());
        });
        Row("C2 a boss seal still closes on the guest and stays closed",() =>
        {
            var (h,g) = NewWorld();
            bossAlive = true;
            h.Focus(); h.Get<Door>("Boss").locked = true; Close(h.Get<Door>("Boss"));
            g.Get<Door>("Boss").locked = true;
            Run(h,g,200);
            Need(!g.Open("Boss"),"the seal stayed open");
            h.Focus(); h.Net.SendInterDoor(1,94*24,12*24,"state_open",false,h.Net.AddressInteraction(h.Main));
            Run(h,g,5000);
            Need(!g.Open("Boss"),"the seal was opened from outside");
            g.Get<Door>("Boss")._closed = false;             // his own copy missed the close
            h.Go(h.Side); Run(h,g,200); h.Go(h.Main); Run(h,g,200);
            Need(!g.Open("Boss"),"the replayed seal was ignored");
        });
        Row("C2 together in one room a plate still opens and shuts both copies once",() =>
        {
            var (h,g) = NewWorld();
            Step(h,"PlateA"); Step(g,"PlateB"); Run(h,g,8000);
            Need(h.Open("GateA") && !h.Open("GateB"),h.State()); Same(h,g);
            foreach (var s in new[]{h,g}) Need(s.Toggles.GetValueOrDefault("GateA") == 1 && s.Toggles.GetValueOrDefault("GateB") == 1,"toggles "+string.Join(",",s.Toggles));
        });
        Row("C2 both players on one plate in the same moment fire it once per PC",() =>
        {
            var (h,g) = NewWorld();
            Step(h,"PlateA"); Step(g,"PlateA"); Run(h,g,3000);
            Need(h.Open("GateA") && h.Timers.Count == 0,h.State()); Same(h,g);
        });
    }

    static void ScriptRows(string link)
    {
        BothSeats(link+"a door that falls shut behind one player stays open for the partner",(actor,other,run) =>
        {
            Cross(actor,"ZoneT"); run(10000);
            Need(!actor.Open("GateT"),"the door behind the first player opened again: "+actor.State());
            Need(other.Open("GateT"),"the partner is locked out: "+other.State());
            foreach (var s in new[]{actor,other}) { s.Go(s.Side); run(300); s.Go(s.Main); run(5000); }
            Need(!actor.Open("GateT") && other.Open("GateT"),"after the side rooms: actor "+actor.State()+" other "+other.State());
            Cross(other,"ZoneT"); run(5000);
            Need(!actor.Open("GateT") && !other.Open("GateT"),"actor "+actor.State()+" other "+other.State());
            Step(actor,"PlateT"); run(5000);
            Need(actor.Open("GateT") && other.Open("GateT"),"the plate at the end: actor "+actor.State()+" other "+other.State());
        });
        BothSeats(link+"the plate at the end opens the door for both, also when only one player is inside",(actor,other,run) =>
        {
            Cross(actor,"ZoneT"); run(500);
            Step(actor,"PlateT"); run(6000);
            Need(actor.Open("GateT") && other.Open("GateT"),"actor "+actor.State()+" other "+other.State());
            run(10000); Same(actor,other);
            Need(actor.Toggles["GateT"] == 2,"the door flapped in front of the player who opened it");
            Cross(other,"ZoneT"); run(6000);
            Need(actor.Open("GateT") && other.Open("GateT"),"the second player is shut in: "+other.State());
        });
        foreach (bool hostActs in new[]{true,false})
            Row(link+$"the plate at the end, and the partner leaves the room at any moment after it [{(hostActs ? "host" : "guest")} acts]",() =>
            {
                foreach (int slow in new[]{300,480}) // the partner's game can run slower
                for (int leave = 0; leave < 4000; leave += 80)
                {
                    var (h,g) = NewWorld();
                    var (actor,other) = hostActs ? (h,g) : (g,h);
                    other.PlateMs = slow;
                    Cross(actor,"ZoneT"); Run(h,g,1000);
                    Step(actor,"PlateT"); Run(h,g,leave);
                    other.Go(other.Side); Run(h,g,5000); other.Go(other.Main); Run(h,g,6000);
                    Need(actor.Open("GateT") && other.Open("GateT"),$"left after {leave} ms: actor {actor.State()} other {other.State()}");
                }
            });
        BothSeats(link+"a repeat plate stepped on twice within a second leaves both doors alike",(actor,other,run) =>
        {
            foreach (string id in new[]{"R","S"})
            {
                bool before = actor.Open("Gate"+id);
                Step(actor,"Plate"+id); run(400); Step(actor,"Plate"+id); run(6000);
                Need(actor.Open("Gate"+id) == before,"actor "+actor.State()); Same(actor,other);
                Step(other,"Plate"+id); run(6000);
                Need(other.Open("Gate"+id) != before,"other "+other.State()); Same(actor,other);
            }
        });
        BothSeats(link+"a repeat plate used while the partner is in a side room",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            Step(actor,"PlateR"); Step(actor,"PlateS"); run(2000);
            other.Go(other.Main); run(6000);
            Need(actor.Open("GateR") && !actor.Open("GateS"),"the last action was undone: "+actor.State()); Same(actor,other);
            Need(actor.Toggles["GateR"] == 1 && actor.Toggles["GateS"] == 1,"the doors flapped: "+string.Join(",",actor.Toggles));
            Step(other,"PlateR"); run(6000);
            Need(!actor.Open("GateR"),"the next step "+actor.State()); Same(actor,other);
            Step(actor,"PlateR"); run(6000);
            Need(actor.Open("GateR"),"the step after that "+actor.State()); Same(actor,other);
        });
        BothSeats(link+"both players on one repeat plate in the same moment",(actor,other,run) =>
        {
            Step(actor,"PlateR"); Step(other,"PlateR"); run(10000);
            Same(actor,other);
        });
        Row(link+"the guest's old news does not undo what the host did later",() =>
        {
            var (h,g) = NewWorld();
            h.Go(h.Side); Run(h,g,100);
            Step(g,"PlateR"); Run(h,g,1500); Step(g,"PlateR"); Run(h,g,1500);
            h.Go(h.Main); Run(h,g,6000);
            g.Go(g.Side); Run(h,g,300);
            Step(h,"PlateR"); Run(h,g,2000);
            g.Go(g.Main); Run(h,g,8000);
            Need(h.Open("GateR"),h.State()); Same(h,g);
        });
        Row(link+"a scripted door that the guest's own story had opened stays open",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true); h.Link(); Furnish(h);
            var g = Join(h,true); Run(h,g,3000);
            for (int i = 0; i < 2; i++)
                foreach (var s in new[]{h,g}) { s.Go(s.Side); Run(h,g,300); s.Go(s.Main); Run(h,g,3000); }
            Need(g.Open("GateC") && g.Toggles.GetValueOrDefault("GateC") == 0,g.State());
        });
        foreach (int gap in new[]{0,200,3000})
            BothSeats(link+$"two Cavern keys, the second {gap} ms after the first, leave the door open for both",(actor,other,run) =>
            {
                UseCavernKey(actor); if (gap != 0) run(gap);
                UseCavernKey(other); run(8000);
                Need(actor.Open("GateC") && other.Open("GateC"),"actor "+actor.State()+" other "+other.State());
                foreach (var s in new[]{actor,other}) Need(s.Toggles["GateC"] == 1,(s.Host ? "host " : "guest ")+string.Join(",",s.Toggles));
            });
        Row(link+"the Cavern door that the host's own story had opened opens for a guest without that progress",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true) { StoryDoor = true }; h.Link(); Furnish(h);
            var g = Join(h); Run(h,g,5000);
            for (int i = 0; i < 2; i++)
                foreach (var s in new[]{h,g}) { s.Go(s.Side); Run(h,g,300); s.Go(s.Main); Run(h,g,3000); }
            Need(h.Open("GateC") && g.Open("GateC") && g.Toggles["GateC"] == 1,g.State());
        });
        Row(link+"late join: the doors of repeat plates and of the fallen door",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true); h.Link(); Furnish(h); h.Announce();
            void Alone(int ms) { for (long end = nowMs+ms; nowMs < end; nowMs += 16) h.Tick(); }
            Alone(300); Step(h,"PlateR"); Step(h,"PlateS"); Cross(h,"ZoneT"); Alone(3000);
            var g = Join(h); Run(h,g,6000);
            Need(g.Open("GateT") && !h.Open("GateT"),"locked out by the host's door: "+g.State()); Same(h,g,"GateT");
            Step(h,"PlateT"); Run(h,g,6000);
            Need(h.Open("GateT"),h.State()); Same(h,g);
        });
        BothSeats(link+"a pulley pulled by one player drops the weight for both and moves only his own hero",(actor,other,run) =>
        {
            actor.Focus(); actor.Get<PulleyAttachPoint>("Rope").trigger(actor.Hero); run(8000);
            Need(actor.Pulled == 2 && actor.Weights == 1 && other.Weights == 1,$"pulled {actor.Pulled} weights {actor.Weights}/{other.Weights}");
            Need(other.Pulled == 0,"the partner was put on the rope");
        });
        BothSeats(link+"a vine ladder and a teleporter used while the partner is away are there for him, once",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            actor.Focus(); actor.Get<VineLadder>("Vine").activate(); actor.Get<Teleport>("Port").open(); run(3000);
            other.Go(other.Main); run(6000);
            Need(other.Get<VineLadder>("Vine").used && other.Get<Teleport>("Port").opened,"other "+other.State());
            foreach (var s in new[]{actor,other}) { s.Go(s.Side); run(4000); s.Go(s.Main); run(6000); }
            foreach (var s in new[]{actor,other}) Need(s.Toggles["grown"] == 1 && s.Toggles["teleport"] == 1,(s.Host ? "host " : "guest ")+string.Join(",",s.Toggles));
        });
    }

    // Anything in any order, with side rooms and lag. In the end both floors are the same and nobody is locked out.
    static void MixedRows()
    {
        Row("mixed play on 60 floors ends alike for both",() =>
        {
            var wrong = new List<string>();
            foreach (int seed in Enumerable.Range(0,57).Concat(new[]{1418,2352,2728})) // the last three: a player leaves right after the plate
            {
                var dice = new Random(seed); lagMs = seed%4*120;
                var (h,g) = NewWorld();
                var log = new List<string>();
                for (int i = 0; i < 30; i++)
                {
                    var s = dice.Next(2) == 0 ? h : g;
                    bool main = ReferenceEquals(s.Hero._level,s.Main);
                    bool inside = Get<bool>(s.Get<HiddenTrigger>("ZoneT"),"crossed");
                    void Try(string name,Func<bool> can,Action act) { if (main && can()) { act(); log.Add((s.Host?"h.":"g.")+name); } }
                    void Plate(string name) => Try(name,() => s.Get<PressurePlate>(name).active || s.Get<PressurePlate>(name).multiUse,() => Step(s,name));
                    void Switch(string name) => Try(name,() => !s.Get<ATSwitch>(name).activated,() => PressSwitch(s,name));
                    switch (dice.Next(16))
                    {
                        case 0 or 1: s.Go(main ? s.Side : s.Main); log.Add((s.Host?"h.":"g.")+(main?"side":"main")); Run(h,g,500); break;
                        case 2: Plate("PlateA"); break;
                        case 3: Plate("PlateB"); break;
                        case 4 or 5: Plate("PlateR"); break;
                        case 6 or 7: Plate("PlateS"); break;
                        case 8: Try("cross",() => !inside,() => Cross(s,"ZoneT")); break;
                        case 9: if (inside) Plate("PlateT"); break;
                        case 10: Switch("S1"); break;
                        case 11: Switch("S2"); break;
                        case 12: Switch("S3"); break;
                        case 13: Try("smash",() => s.Whole("Floor1"),() => Smash(s,101,19)); break;
                        case 14: Try("vine",() => !s.Get<VineLadder>("Vine").used,() => { s.Focus(); s.Get<VineLadder>("Vine").activate(); }); break;
                        case 15: Try("break",() => !s.Get<Door>("Wood").broken,() => Break(s,"Wood")); break;
                    }
                    Run(h,g,dice.Next(4) == 0 ? 16 : dice.Next(100,2500));
                }
                foreach (var s in new[]{h,g}) if (!ReferenceEquals(s.Hero._level,s.Main)) s.Go(s.Main);
                Run(h,g,12000);
                try
                {
                    Same(h,g,"GateT");
                    foreach (var s in new[]{h,g})
                        Need(s.Open("GateT") == (!s.Get<PressurePlate>("PlateT").active || !Get<bool>(s.Get<HiddenTrigger>("ZoneT"),"crossed")),(s.Host?"host":"guest")+" GateT "+s.State());
                    if (h.Get<ATSwitch>("S1").activated && h.Get<ATSwitch>("S2").activated && h.Get<ATSwitch>("S3").activated) Sanctuary(h,g);
                }
                catch (Exception ex) { wrong.Add($"floor {seed} lag {lagMs}: {ex.Message} after {string.Join(' ',log)}"); }
            }
            lagMs = 0;
            Need(wrong.Count == 0,wrong.Count+" floors: "+string.Join(" || ",wrong.Take(3)));
        });
    }

    static void SanctuaryRows()
    {
        foreach (bool batch in new[]{true,false})
            foreach (bool hostLast in new[]{true,false})
                Row($"C6 last switch pressed by the {(hostLast?"host":"guest")}, {(batch?"one batch":"one line per frame")}",() =>
                {
                    var (h,g) = NewWorld();
                    var last = hostLast ? h : g;
                    PressSwitch(h,"S1"); Run(h,g,200); PressSwitch(g,"S2"); Run(h,g,200);
                    Need(h.Get<ATSwitch>("S2").activated && g.Get<ATSwitch>("S1").activated,"a partner's switch is not marked: host "+h.State()+" guest "+g.State());
                    PressSwitch(last,"S3"); Run(h,g,8000,batch ? int.MaxValue : 1);
                    Sanctuary(h,g);
                });
        Row("C6 the last two switches pressed in the same moment",() =>
        {
            var (h,g) = NewWorld();
            PressSwitch(h,"S1"); Run(h,g,200);
            PressSwitch(h,"S2"); PressSwitch(g,"S3"); Run(h,g,8000);
            Sanctuary(h,g);
        });
        foreach (bool all in new[]{false,true})
            BothSeats(all ? "C2+C6 every switch pressed while the partner is in a side room" : "C2+C6 the last switch pressed while the partner is in a side room",(actor,other,run) =>
            {
                if (!all) { PressSwitch(other,"S1"); run(100); PressSwitch(other,"S2"); run(100); }
                other.Go(other.Side); run(100);
                if (all) { PressSwitch(actor,"S1"); run(50); PressSwitch(actor,"S2"); run(50); }
                PressSwitch(actor,"S3"); run(3000);
                Sanctuary(actor);
                other.Go(other.Main); run(8000);
                Sanctuary(actor,other);
                actor.Go(actor.Side); run(500); actor.Go(actor.Main); run(3000);
                Sanctuary(actor,other);
            });
    }

    static void PaidRows()
    {
        (string Name,Action<WorldSeat> Open)[] doors =
        {
            ("Gold",s => Pay(s,"Gold")), ("Cursed",s => Pay(s,"Cursed")), ("Bank",s => Pay(s,"Bank")),
            ("Key",s => UseKey(s,"Key")), ("Card",s => UseKey(s,"Card")), ("Timed",s => Fast(s,"Timed",false))
        };
        foreach (var (name,open) in doors)
            BothSeats($"C5 the {name} door stays open for the player who opened it",(actor,other,run) =>
            {
                open(actor); run(500);
                Need(actor.Open(name),"did not open");
                int money = actor.Money, keys = actor.Keys, theirs = other.Money;
                for (int i = 0; i < 2; i++)
                {
                    foreach (var s in new[]{actor,other}) { s.Go(s.Side); run(300); s.Go(s.Main); run(3000); }
                    Need(actor.Open(name),"shut after the side room "+i);
                }
                Need(actor.Toggles[name] == 1 && actor.Money == money && actor.Keys == keys && other.Money == theirs,"toggles "+actor.Toggles[name]);
                // Decision (finding C5): each player opens a locked door himself, as when they stand together. The two bank
                // and curse doors have no lock, so there the partner's payment counts for both.
                if (name is "Cursed" or "Bank") Need(other.Open(name),"the unlocked door stayed shut for the partner");
                else Need(!other.Open(name) && other.Get<Door>(name).locked,"the partner was let in for free");
            });
        foreach (string name in new[]{"Key","Card","Deal"})
            Row($"C5 a {name} door that the guest's own save had opened stays open although it is still locked",() =>
            {
                var (h,g) = NewWorld();
                g.Get<Door>(name)._closed = false;             // LockedDoor #18983 op 90, Level.attachRoomLoots #2368 op 737
                for (int i = 0; i < 2; i++)
                    foreach (var s in new[]{h,g}) { s.Go(s.Side); Run(h,g,300); s.Go(s.Main); Run(h,g,3000); }
                Need(g.Open(name) && !h.Open(name),"guest "+g.State());
            });
        Row("C5 the guest does not repeat a door that the host's lock will refuse",() =>
        {
            var (h,g) = NewWorld();
            h.Go(h.Side); Run(h,g,100);
            Pay(g,"Gold"); UseKey(g,"Key"); Pay(g,"Cursed"); Pay(g,"Bank"); Run(h,g,500);
            g.Sent.Clear();
            h.Go(h.Main); Run(h,g,3000);
            var open = g.Sent.Where(l => l.Contains("|open|")).ToArray();
            Need(open.Length == 2 && h.Open("Cursed") && h.Open("Bank"),string.Join(" / ",open)+" host "+h.State());
        });
        foreach (string name in new[]{"Cursed","Bank"})
            BothSeats($"C5 a paid {name} door opened while the partner is away is open for both, paid once",(actor,other,run) =>
            {
                other.Go(other.Side); run(100);
                Pay(actor,name); run(500);
                other.Go(other.Main); run(3000);
                Need(actor.Open(name) && other.Open(name) && actor.Money == 900 && other.Money == 1000,"actor "+actor.State()+" other "+other.State());
            });
        Row("C5 a real close still shuts a paid door on the guest",() =>
        {
            var (h,g) = NewWorld();
            Pay(h,"Cursed"); Run(h,g,300);
            Need(g.Open("Cursed"),"not opened");
            h.Focus(); Close(h.Get<Door>("Cursed")); Run(h,g,300);
            Need(!g.Open("Cursed"),"the close was ignored");
        });
        Row("C5 an ordinary door still follows the host after a side room",() =>
        {
            var (h,g) = NewWorld();
            h.Go(h.Side); Run(h,g,100);
            g.Focus(); g.Get<Door>("Wood").open(1,null,null); Run(h,g,500);
            h.Go(h.Main); Run(h,g,500);
            Need(!g.Open("Wood") && !h.Open("Wood"),"host "+h.State()+" guest "+g.State());
        });
    }

    static void FloorRows()
    {
        BothSeats("C8 two floors smashed within one frame both break for the partner",(actor,other,run) =>
        {
            Smash(actor,101,19); Smash(actor,101,29); run(200);
            Need(!other.Whole("Floor1") && !other.Whole("Floor2") && other.Whole("Floor3"),other.State());
            Smash(actor,124,24); run(200);
            Need(!actor.Whole("Floor3") && !other.Whole("Floor3"),"the last cell of a floor "+other.State());
        });
        BothSeats("C8 an empty swing in the same frame hides nothing and sends nothing",(actor,other,run) =>
        {
            Smash(actor,96,19); Smash(actor,102,19); run(200);
            Need(!other.Whole("Floor1"),other.State());
            Need(actor.Sent.Count(l => l.StartsWith("INTERBREAK")) == 1,"lines "+string.Join(" / ",actor.Sent.Where(l => l.StartsWith("INTERBREAK"))));
        });
        BothSeats("C8 a floor broken while the partner is in a side room is open for him later",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            Smash(actor,101,19); Smash(actor,121,24); run(1000);
            other.Go(other.Main); run(1000);
            Need(!other.Whole("Floor1") && other.Whole("Floor2") && !other.Whole("Floor3"),other.State());
            int sent = actor.Sent.Count(l => l.StartsWith("INTERBREAK"));
            run(10000);
            Need(actor.Sent.Count(l => l.StartsWith("INTERBREAK")) == sent,"the floors are repeated for nothing");
        });
        Row("C8 the host sees the floor break even without the ram rune of the guest",() =>
        {
            var (h,g) = NewWorld();
            h.Rune = false;
            Smash(g,101,19); Run(h,g,200);
            Need(!h.Whole("Floor1"),h.State());
            Smash(h,121,24); Run(h,g,200);
            Need(h.Whole("Floor3") && g.Whole("Floor3"),"a swing without the rune broke a floor");
            g = Rejoin(h); Run(h,g,1000);
            Need(!g.Whole("Floor1") && g.Whole("Floor3"),"after a reconnect "+g.State());
        });
    }

    // NET13-GAMEFIX D2. The lever of the Challenge rift.
    static void Rift(string what,params WorldSeat[] seats)
    {
        foreach (var s in seats)
            Need(s.Get<Portal>("Rift").visible && s.Get<SecretLever>("RiftLever").destroyed && s.Toggles.GetValueOrDefault("portal") == 1,
                what+(s.Host ? ": host " : ": guest ")+s.State()+" shown "+s.Toggles.GetValueOrDefault("portal")+" times");
    }
    static void RiftRows()
    {
        BothSeats("D2 the rift lever opens the portal for both, once",(actor,other,run) =>
        {
            PullRiftLever(actor); run(3300);
            Rift("after the scene",actor,other);
            run(10000); Rift("10 s later",actor,other); Same(actor,other);
        });
        BothSeats("D2 the lever pulled while the partner is in a side room",(actor,other,run) =>
        {
            other.Go(other.Side); run(100);
            PullRiftLever(actor); run(5000);
            Need(!other.Get<Portal>("Rift").visible,"shown in the wrong room");
            other.Go(other.Main); run(3000);
            Rift("back in the room",actor,other);
        });
        foreach (int gap in new[]{0,400,1500,2900})
            BothSeats($"D2 both pull it, the second {gap} ms later, and each scene ends",(actor,other,run) =>
            {
                PullRiftLever(actor); if (gap != 0) run(gap);
                PullRiftLever(other); run(8000);
                foreach (var s in new[]{actor,other})
                    Need(s.Get<Portal>("Rift").visible && s.Get<SecretLever>("RiftLever").destroyed && s.Main.game.curCine == null,(s.Host ? "host " : "guest ")+s.State());
            });
        BothSeats("D2 the portal that closes after one player's challenge stays open for the other",(actor,other,run) =>
        {
            PullRiftLever(actor); run(4000);
            actor.Focus(); actor.Get<Portal>("Rift").close(); run(6000);
            Need(actor.Get<Portal>("Rift").destroyed && other.Get<Portal>("Rift") is { destroyed: false, visible: true },"other "+other.State());
        });
        Row("D2 late join: the portal that the host opened alone",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true); h.Link(); Furnish(h); h.Announce();
            void Alone(int ms) { for (long end = nowMs+ms; nowMs < end; nowMs += 16) h.Tick(); }
            Alone(100); PullRiftLever(h); Alone(6000);
            var g = Join(h); Run(h,g,4000);
            Rift("late join",h,g);
        });
        Row("D2 reconnect: the portal that the guest opened comes back to his fresh floor",() =>
        {
            var (h,g) = NewWorld();
            PullRiftLever(g); Run(h,g,4000);
            g = Rejoin(h); Run(h,g,4000);
            Rift("reconnect",h,g);
        });
        Row("D2 Continue: both load the open portal without the lever, and nothing opens again",() =>
        {
            var (h,g) = NewWorld();
            foreach (var s in new[]{h,g}) { s.Focus(); Set(s.Get<Portal>("Rift"),true,"visible"); s.Get<SecretLever>("RiftLever").destroy(); }
            Run(h,g,6000);
            foreach (var s in new[]{h,g}) Need(s.Toggles.GetValueOrDefault("portal") == 0 && s.Get<Portal>("Rift").visible,s.State());
        });
        Row("D2 Continue: a save in which only one of them had the portal is put right",() =>
        {
            foreach (bool hostHas in new[]{true,false})
            {
                var (h,g) = NewWorld();
                var s = hostHas ? h : g; s.Focus(); Set(s.Get<Portal>("Rift"),true,"visible"); s.Get<SecretLever>("RiftLever").destroy();
                if (!hostHas) { h.Go(h.Side); Run(h,g,200); h.Go(h.Main); }
                Run(h,g,4000);
                foreach (var seat in new[]{h,g}) Need(seat.Get<Portal>("Rift").visible && seat.Get<SecretLever>("RiftLever").destroyed,(hostHas ? "host had it: " : "guest had it: ")+seat.State());
            }
        });
    }

    static void LateRows()
    {
        Row("late join: everything the host did alone is there for the guest",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true); h.Link(); Furnish(h);
            void Alone(int ms) { for (long end = nowMs+ms; nowMs < end; nowMs += 16) h.Tick(); }
            h.Announce(); Alone(100);
            foreach (var s in new[]{"S1","S2","S3"}) { PressSwitch(h,s); Alone(50); }
            Step(h,"PlateA"); Step(h,"PlateB"); Break(h,"Cursed"); Break(h,"Wood");
            Smash(h,101,19); Smash(h,101,29); Pay(h,"Gold"); Alone(5000);
            var g = Join(h); Run(h,g,8000);
            Sanctuary(h,g);
            Same(h,g,"Gold");
            Need(g.Hero.curseCounter == 0 && g.Money == 1000 && !g.Open("Gold"),"curse "+g.Hero.curseCounter+" money "+g.Money+" "+g.State());
        });
        Row("reconnect: the guest's own work comes back to his fresh floor",() =>
        {
            var (h,g) = NewWorld();
            foreach (var s in new[]{"S1","S2","S3"}) { PressSwitch(g,s); Run(h,g,50); }
            Step(g,"PlateA"); Break(g,"Wood"); Smash(g,101,19); Run(h,g,3000);
            g = Rejoin(h); Run(h,g,8000);
            Sanctuary(h,g); Same(h,g);
        });
        Row("late join in a side room, then the main room",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true); h.Link(); Furnish(h); h.Announce();
            for (int i = 0; i < 20; i++, nowMs += 16) h.Tick();
            Step(h,"PlateA"); Smash(h,101,19);
            for (int i = 0; i < 100; i++, nowMs += 16) h.Tick();
            var g = Join(h); g.Go(g.Side); Run(h,g,3000);
            Need(g.Whole("Floor1") && !g.Open("GateA"),"applied in the wrong room");
            g.Go(g.Main); Run(h,g,5000);
            Same(h,g);
        });
        Row("late join: a trap door that the elite's death opened again ends open",() =>
        {
            nowMs = 10000; bossAlive = false;
            var h = new WorldSeat(true); h.Link(); Furnish(h); h.Announce();
            for (int i = 0; i < 20; i++, nowMs += 16) h.Tick();
            Step(h,"PlateB");
            for (int i = 0; i < 100; i++, nowMs += 16) h.Tick();
            Fast(h,"GateB",false);                             // Mob.onDie #1061 op 2740
            var g = Join(h); Run(h,g,6000);
            Need(g.Open("GateB") && !g.Get<PressurePlate>("PlateB").active,g.State());
            Run(h,g,10000);
            Same(h,g);
        });
    }

    static void GateRows()
    {
        Row("a scripted door that opened on the host alone opens for the guest too",() =>
        {
            var (h,g) = NewWorld();
            Fast(h,"GateC",false); Run(h,g,5000);
            Need(g.Open("GateC"),g.State());
        });
        BothSeats("Boss Rush: each player picks his own upgrade",(actor,other,run) =>
        {
            foreach (var s in new[]{actor,other}) s.Main.game.bossRush = Blank<dc.tool.bossRush.BossRushMode>();
            PressTier(actor,"Survival"); run(6000);
            Need(other.Upgrades.Count == 0 && !other.Get<Button>("Tactics").activated,"the partner got "+string.Join(",",other.Upgrades));
            other.Go(other.Side); run(300); other.Go(other.Main); run(6000);
            PressTier(other,"Tactics"); run(6000);
            Need(string.Join(",",actor.Upgrades) == "Survival" && string.Join(",",other.Upgrades) == "Tactics",string.Join(",",actor.Upgrades)+" / "+string.Join(",",other.Upgrades));
        });
        Row("a report about a scripted door is forgotten when the player leaves the room",() =>
        {
            var (h,g) = NewWorld();
            h.Focus(); h.Net.SendInterDoor(1,68*24,12*24,"state_open",false,h.Net.AddressInteraction(h.Main));
            Run(h,g,200);
            g.Go(g.Side); Run(h,g,2000); g.Go(g.Main); Run(h,g,5000);
            Need(!g.Open("GateC"),g.State());
        });
        Row("a living boss keeps a scripted door shut, and his death lets it open",() =>
        {
            var (h,g) = NewWorld();
            bossAlive = true;
            Fast(h,"GateC",false); Run(h,g,9000);
            Need(!g.Open("GateC"),g.State());
            bossAlive = false; Run(h,g,6000);
            Need(g.Open("GateC"),"after the fight "+g.State());
        });
        foreach (string gate in new[]{"mutation master","collector","Boss Rush"})
            Row($"the door of the {gate} stays each player's own",() =>
            {
                var (h,g) = NewWorld();
                foreach (var s in new[]{h,g})
                    if (gate == "mutation master") s.Put<PerkMaster>("npc",69);
                    else if (gate == "collector") s.Put<Collector>("npc",69);
                    else s.Main.game.bossRush = Blank<dc.tool.bossRush.BossRushMode>();
                h.Focus(); h.Get<Door>("GateC").open(1,null,null); Run(h,g,9000);
                Need(!g.Open("GateC"),"opened for a player who has not chosen yet");
                g.Focus(); g.Get<Door>("GateC").open(1,null,null); Run(h,g,100);
                Fast(h,"GateC",true); Run(h,g,3000);
                h.Go(h.Side); Run(h,g,300); h.Go(h.Main); Run(h,g,3000);
                Need(g.Open("GateC"),"shut by the host's NPC");
            });
        Row("a quiet guest frame costs no memory",() =>
        {
            var (h,g) = NewWorld();
            Step(g,"PlateA"); Smash(g,101,19); Run(h,g,3000);
            Step(h,"PlateR"); Run(h,g,3000);
            var repeat = g.Hook<Action<NetNode>>("RepeatToReturningHost"); var settle = g.Hook<Action>("SettleScriptedDoors");
            Need(repeat != null && settle != null,"no repeat in this build");
            g.Focus();
            int sent = g.Sent.Count;
            long bytes = Measure("guest-repeat-check",() => { nowMs += 100; settle(); repeat(g.Net); },1500);
            Need(bytes == 0 && g.Sent.Count == sent,"bytes "+bytes+" lines "+(g.Sent.Count-sent));
        });
    }
}
