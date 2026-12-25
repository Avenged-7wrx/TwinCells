using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Hashlink.Proxy.Objects;
using System.Security.Cryptography;
using dc.en;
using dc.en.mob.boss;
using dc.hl.types;
using dc.level.disp;
using dc.tool.skill;
using dc.tool._Cooldown;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using Entity = dc.Entity;
using IntMap = dc.haxe.ds.IntMap;

// The two machines and transport below SendLineSafe are PetDamage's. Only native endpoints
// are simulated. The old DLL must compile this fixture too, including the missing fire hook.
public static partial class PetDamageChecks
{
    static readonly Dictionary<Mob,OldSkill> winds = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object,string> words = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<Collector,int> releases = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<Collector,List<int>> spawns = new(ReferenceEqualityComparer.Instance);
    static int fallen;
    static Peer? reading;
    static bool InScene(ref bool __result) { __result = reading != null && current == reading; return false; }
    static bool IsEncounter(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.Boss; return false; }
    static bool TrueResult(ref bool __result) { __result = true; return false; }
    static bool FromText(string __0, ref dc.String __result)
    {
        __result = Blank<dc.String>(); words.Add(__result, __0); return false;
    }
    static bool AsText(object __instance, ref string __result) => !words.TryGetValue(__instance, out __result!);
    static bool ChargingNow(Mob __instance, ref OldSkill? __result)
    {
        __result = winds.TryGetValue(__instance, out var s) && s.chargeF > 0 ? s : null;
        return false;
    }
    static bool FindSkill(Mob __instance, ref OldSkill __result) { __result = winds[__instance]; return false; }
    static bool SetAim(Mob __instance, Entity? __0) { __instance.aTarget = __0!; return false; }
    static bool Detect(Mob __instance, Entity __0, ref bool __result)
    {
        __result = Math.Abs(__instance.cy - __0.cy) <= 1 && Math.Abs(__instance.cx - __0.cx) < 6;
        return false;
    }
    static bool Down(Entity __0, ref bool __result)
    {
        int mine = current!.Host ? 1 : 2;
        __result = fallen == (ReferenceEquals(__0, current.Hero) ? mine : 3 - mine);
        return false;
    }
    static bool Begin(OldSkill __instance, int? __0, ref bool __result)
    {
        __result = (bool)Ms("Hook_OldSkill_prepare", (Hook_OldSkill.orig_prepare)((s, data) =>
        {
            if (s.chargeF > 0) return false;
            s.data = data;                         // #1504:4,32,44
            s.chargeF = s.chargeMaxF;
            if (words[s.id] == "switchRoom") AffectsOf(s.owner).Add(28); // #29184
            else _ = ((Mob)s.owner).aTarget.cx;    // #29164 charge start
            return true;
        }), __instance, __0)!;
        return false;
    }
    static void Finish(Collector c)
    {
        var s = winds[c];
        if (s.chargeF <= 0) return;
        s.chargeF = 0;                            // #1527:193-197, then #1505:22-25
        Ms("Hook_OldSkill_execute", (Hook_OldSkill.orig_execute)((skill, _) =>
        {
            if (words[skill.id] != "switchRoom") return;
            if (++c.phase > 3) c.phase = 1;      // #29186:56-70
            if (c.drinkPhase >= 4) c.phase = 4;
            spawns[c].Add(c.phase);               // battleZone, spawnHero, setPosCase :94-221
            AffectsOf(c).Remove(28);              // :380-381, before the branch on room
            if (c.phase != 2) return;
            Protect(c);                           // :455-457,586,588
        }), s, null);
    }
    static bool Back(Collector __instance)
    {
        releases[__instance]++;
        __instance.isSafe = false;                // #7681:138 before removeAllAffects :575
        __instance.cameraTrackingDisabled = false; // :166
        AffectsOf(__instance).Remove(5);
        return false;
    }
    static void Protect(Collector c)
    {
        c.stepPhase2++;
        AffectsOf(c).Add(5);
        c.isSafe = true;
    }
    // Invoke the subscribed overrides around their native bodies. On the old build only
    // the base Boss hook exists. It runs *before* the Collector establishes protection.
    static Type Entrance => ms.GetNestedType("BossEntrance",Any)!;
    static MethodInfo? readyHook, timerHook;
    static int Ready(Collector c)
    {
        int nativeStep = -1;
        Hook_Collector.orig_setReady native = boss =>
        {
            Invoke(Entrance.GetMethod("Ready",Any)!,null,(dc.en.mob.Hook_Boss.orig_setReady)(b =>
            {
                if (b.ready) return;
                b.ready = true;
                AffectsOf(b).Remove(5);           // #7647:0 calls #4442:0-6
            }),boss);
            AffectsOf(boss).Remove(28);           // #7647:615-616
            if (boss.phase == 2) Protect(boss);   // :622-623,690-692,815-823
            nativeStep = boss.stepPhase2;
        };
        if (readyHook == null) native(c);
        else Invoke(readyHook,null,native,c);
        return nativeStep;
    }
    static bool Cooldown(Collector c, string name)
    {
        var id = Blank<dc.String>(); words[id] = name;
        bool ran = false;
        Hook_Collector.orig_onCooldownEnd native = (boss,key,_) =>
        {
            ran = true;
            if (words[key] == "disableCameraTracking") boss.cameraTrackingDisabled = true; // #7648:13-16
        };
        if (timerHook == null) native(c,id,0);
        else Invoke(timerHook,null,native,c,id,0);
        return ran;
    }
    static OldSkill Arm(Collector c, string id)
    {
        var s = Blank<OldSkill>();
        s.owner = c; s.id = Blank<dc.String>(); words[s.id] = id;
        s.chargeMaxF = id == "switchRoom" ? 60 : 30; s.chargeMul = 1;
        winds[c] = s;
        return s;
    }
    static Collector Boss(Peer p)
    {
        p.Hero._targetable = p.Partner._targetable = true;
        p.Partner.life = 100;
        p.Hero.cx = p.Partner.cx = EnemyCx + 30;
        p.Hero.cy = p.Partner.cy = EnemyCy + 10;
        var c = (Collector)NewMob(typeof(Collector), p, p.TeamMob);
        c.phase = c.drinkPhase = 1; p.Level.boss = c;
        c.nemesisTarget = c.aTarget = p.Hero;
        releases[c] = 0; spawns[c] = new();
        Arm(c, "switchRoom");
        return c;
    }
    static (World w, Collector h, Collector g) Fight()
    {
        fallen = 0;
        reading = null;
        Collector h = null!, g = null!;
        var w = NewWorld(p => new object[]{g = Boss(p)}, p => new object[]{h = Boss(p)});
        return (w,h,g);
    }
    static string Payload(Collector c) => (string)Ms("BuildHostMobStatePayload", c)!;
    static void Receive(Collector c, string body) => Ms("ApplyAuthoritativeAffectState", NetIdOf(c), c, body);
    static void Attack(World w)
    {
        Deliver(w.Host, w.Client);
        Frame(w.Client);
    }

    // One ordinary wind-up and one whose state line backs up or overtakes it in the guest drain.
    // In all cases the host actually finishes the two seconds before publishing the new room.
    static void Rooms(int rtt, int order, int down)
    {
        var (w,h,g) = Fight();
        string row = $"rtt={rtt} order={order} down={down}";
        double now = 0;
        void At(Peer p, double ms) { Use(p); p.Level.ftime = 100 + (now + ms) * 0.030; }
        void Switch(int drink)
        {
            At(w.Host, 0);
            h.drinkPhase = drink;                 // #7671 only runs on the host
            h.aTarget = down == 2 ? w.Host.Partner : w.Host.Hero;
            string previous = Payload(h);
            winds[h].prepare(null);
            fallen = down;                        // the named player can fall in flight
            double delay = rtt / 2.0;
            if (order != 0) { At(w.Client, delay); Attack(w); }
            At(w.Host, 2000); Finish(h);
            string next = Payload(h);
            At(w.Client, 2000 + delay);
            if (order != 2) Receive(g, next);
            Attack(w);                            // queued prepare, if any, then @oldexec
            At(w.Client, (order == 0 ? 4000 : 2000) + delay + 16);
            Finish(g);
            if (order == 2) Receive(g, next);
            if (h.isSafe)
            {
                Receive(g, previous);             // false from the previous room
                if (h.stepPhase2 > 1) Receive(g, "bb:1.bp:2.bcs:1:0");
                Check(g.isSafe && releases[g] == releases[h], "CO-1 stale", row);
                foreach (string bad in new[]{ "bb:1.bp:2", "bb:1.bp:2.bcs:1:", "bb:1.bp:2.bcs:1:0.bcs:1:1",
                           "bb:1.bp:2.bcs:1:0.bb:1.bp:2.bcs:1:0", "bb:1.bp:2.bcs:1:00", "bb:1.bp:2.bcs:2147483648:0" })
                    Receive(g,bad);
                Check(g.isSafe && AffectsOf(g).Contains(5), "CO-1 malformed", row);
                At(w.Host, 6000); h.backToFight();
                var open = Payload(h);
                At(w.Client, 6000 + delay); Receive(g,open); Receive(g,open);
                Check(!g.isSafe && !AffectsOf(g).Contains(5) && releases[g] == releases[h],
                    "CO-1 release", row + $" host={next} -> {open} guest={releases[g]}");
            }
            now += 22000;
            fallen = 0;
        }
        Switch(1); Switch(2); Switch(3); Switch(3); Switch(4);
        Check(spawns[h].SequenceEqual(new[]{2,3,1,2,4}) && spawns[g].SequenceEqual(spawns[h]) && g.drinkPhase == 4,
            "CO-2 spawn", row + " guest=" + string.Join(",",spawns[g]));
    }
    static void FinalRoom(int rtt, int from, int down)
    {
        var (w,h,g) = Fight();
        double delay = rtt * .015;
        Use(w.Host);
        h.phase = g.phase = from;
        h.stepPhase2 = g.stepPhase2 = from == 1 ? 0 : 1;
        h.drinkPhase = 4;
        // The survivor is already the target before prepare, or the named player falls
        // after prepare while the guest is in the middle of #29184.
        fallen = from == 1 ? down : 0;
        h.aTarget = (fallen == 1 || (fallen == 0 && down == 2)) ? w.Host.Partner : w.Host.Hero;
        winds[h].prepare(null);
        var repeat = w.Host.Sent.Skip(w.Host.Delivered).ToArray();
        w.Client.Level.ftime += delay;
        Attack(w);
        bool ordered = winds[g].chargeF > 0 && g.phase == from;
        fallen = down;
        Use(w.Host);
        w.Host.Level.ftime += 60;
        Finish(h);
        string state = Payload(h);
        Use(w.Client);
        w.Client.Level.ftime += 59.5;
        Receive(g,state);
        ordered &= g.phase == from;
        w.Client.Level.ftime += .5;
        Finish(g);
        w.Host.Sent.AddRange(repeat);
        Attack(w);
        Finish(g);
        bool autonomous = winds[g].prepare(null); // payload and skill leases are both open
        Check(ordered && !autonomous && repeat.Length > 0 && h.phase == 4 && g.phase == 4 &&
              spawns[g].SequenceEqual(new[]{4}) && !AffectsOf(g).Contains(28), "CO-2 final",
            $"rtt={rtt} from={from} down={down} guest={string.Join(",",spawns[g])} auto={autonomous}");
        fallen = 0;
    }

    static void Dirty()
    {
        var (w,h,_) = Fight();
        Use(w.Host);
        int id = NetIdOf(h);
        Ms("SetHostClientInterestLocked",id,2,true);
        h.phase = 2; h.stepPhase2 = 1; h.isSafe = true;
        h.isOutOfGame = true;
        Ms("ObserveHostMobForDirtyQueue",h);
        var seen = (System.Collections.IDictionary)FieldOf(ms,"hostObservedMobStatesBySyncId").GetValue(null)!;
        string Read()
        {
            object row = seen[id]!;
            return (string)FieldOf(row.GetType(),"StatePayload").GetValue(row)!;
        }
        string before = Read();
        w.Host.Level.ftime += .5;
        h.backToFight();
        Ms("ObserveHostMobForDirtyQueue",h);
        Check(before.Contains("bcs:1:1") && Read().Contains("bcs:1:0"), "CO-1 dirty", before+" -> "+Read());
    }
    static void BufferedRelease(int rtt, bool coalesced, bool inScene = false)
    {
        var (w,h,g) = Fight();
        Use(w.Host);
        Ready(h);
        if (inScene) reading = w.Client;
        else { Use(w.Client); Ready(g); Use(w.Host); }
        winds[h].prepare(null);
        w.Host.Level.ftime += 60;
        Finish(h);
        string safe = Payload(h);
        w.Host.Level.ftime += 120;
        h.backToFight();
        string open = Payload(h);
        // The latest state may replace the whole wave before the guest drains the cue.
        Use(w.Client);
        w.Client.Level.ftime += 180 + rtt * .015;
        if (!coalesced) Receive(g,safe);
        Receive(g,open);
        bool held = releases[g] == 0 && g.phase == 1 && spawns[g].Count == 0;
        Attack(w);
        w.Client.Level.ftime += 60;
        Finish(g);
        bool immediate = Open(g) && releases[g] == 1;
        if (inScene)
        {
            reading = null;
            // #7647 protects the boss all over again. Still no further host state.
            immediate &= Ready(g) == 2 && g.stepPhase2 == 1 && Open(g) && releases[g] == 2;
        }
        w.Client.Level.ftime += rtt * .015;
        Receive(g,open);
        Check(held && immediate && releases[g] == (inScene ? 2 : 1) && Open(g) && spawns[g].SequenceEqual(new[]{2}),
            "CO-1 buffered", $"rtt={rtt} coalesced={coalesced} scene={inScene} immediate={immediate}");
    }
    static bool Open(Collector c) => !c.isSafe && !AffectsOf(c).Contains(5) && !c.cameraTrackingDisabled;
    static bool Cached(Collector c, string payload) =>
        ((System.Collections.IDictionary)FieldOf(ms,"clientLastAppliedHostAffectPayloadBySyncId")
            .GetValue(null)!)[NetIdOf(c)] as string == payload;

    // Both seats run a real prepare and native execute. A cinematic gives mobs affect 9
    // (#1130:1052-58) but this boss resists it (#7710:225-27, #888:39-58, #1527:79-94).
    static void SwitchRoom(World w, Collector h, Collector g, int rtt, int drink = 1)
    {
        Use(w.Host);
        h.drinkPhase = drink;
        w.Host.Level.ftime += 600;
        winds[h].prepare(null);
        w.Client.Level.ftime = w.Host.Level.ftime + rtt * .015;
        Attack(w);
        Use(w.Host);
        w.Host.Level.ftime += 60;
        Finish(h);
        w.Client.Level.ftime += 60;
        Attack(w);
        Finish(g);
    }
    static bool FirstVisit(Collector g) => g.phase == 2 && g.stepPhase2 == 1 && g.isSafe &&
        AffectsOf(g).Contains(5) && releases[g] == 0 && spawns[g].SequenceEqual(new[]{2});

    static void EntranceOrder(int rtt, int hostRoom)
    {
        var (w,h,g) = Fight();
        reading = w.Client;
        Use(w.Host); Ready(h);
        SwitchRoom(w,h,g,rtt);
        bool entered = winds[g].data == 112 && FirstVisit(g);
        Use(w.Host);
        string safe = Payload(h);
        Use(w.Client);
        Receive(g,safe); Receive(g,safe);
        bool refused = !Cached(g,safe) && FirstVisit(g);
        // 0 means the host keeps the wave alive until the guest has finished reading.
        // For 3, 1 and 4 only the newest state survives. The later cues are still queued.
        string open = "";
        if (hostRoom != 0)
        {
            Use(w.Host); w.Host.Level.ftime += 120; h.backToFight();
            while (h.phase != hostRoom)
            {
                h.drinkPhase = hostRoom == 4 ? 4 : 1;
                w.Host.Level.ftime += 600; winds[h].prepare(null);
                w.Host.Level.ftime += 60; Finish(h);
                if (spawns[h].Count > 3) throw new InvalidOperationException("unexpected host route");
            }
            open = Payload(h);
            Use(w.Client); w.Client.Level.ftime = w.Host.Level.ftime + rtt * .015;
            Receive(g,open);
            refused &= !Cached(g,open) && FirstVisit(g);
        }
        reading = null;
        int nativeStep = Ready(g);
        string row = $"rtt={rtt} host={(hostRoom == 0 ? "safe" : hostRoom)} raw={nativeStep} step={g.stepPhase2}";
        Check(entered && refused && safe.Contains("bp:2.bcs:1:1") && nativeStep == 2 && g.ready,
            "CO-1 scene order",row);
        if (hostRoom == 0)
        {
            // #7689:1424-29 must still skip the extra bomb branch after #7647.
            bool held = FirstVisit(g);
            Receive(g,safe);
            w.Client.Level.ftime += 30;
            held &= Cooldown(g,"disableCameraTracking") && g.cameraTrackingDisabled;
            w.Client.Level.ftime += 30;
            held &= Cooldown(g,"spawnMob") && Cached(g,safe) && FirstVisit(g);
            Check(held,"CO-1 first wave",row);
            Use(w.Host); w.Host.Level.ftime += 120; h.backToFight(); open = Payload(h);
            Use(w.Client); w.Client.Level.ftime = w.Host.Level.ftime + rtt * .015;
            Receive(g,open);
        }
        bool immediate = Open(g) && releases[g] == 1 && g.stepPhase2 == 1;
        if (hostRoom != 0)
        {
            w.Client.Level.ftime += 30;
            bool camera = Cooldown(g,"disableCameraTracking");
            w.Client.Level.ftime += 30;
            bool doors = Cooldown(g,"spawnMob");
            Check(!camera && !doors && Cooldown(g,"drink") && !g.cameraTrackingDisabled,
                "CO-1 late timers",row);
        }
        Receive(g,open); Receive(g,open);
        Check(immediate && Open(g) && releases[g] == 1 && Cached(g,open) && g.phase == 2 &&
            spawns[g].SequenceEqual(new[]{2}) && open.Contains($"bp:{h.phase}.bcs:1:0"),
            "CO-1 scene release",row + " " + open);
    }
    static void SafeJoin(int rtt)
    {
        var (w,h,g) = Fight();
        Use(w.Host);
        Ready(h);
        string previous = Payload(h);
        reading = w.Client;
        SwitchRoom(w,h,g,rtt);
        // Re-admission with an existing local wave. Derive the marks from the two
        // native calls. No state was available until after the scene ended.
        reading = null;
        int nativeStep = Ready(g);
        Use(w.Host);
        string safe = Payload(h);
        w.Host.Level.ftime += 120;
        h.backToFight();
        string open = Payload(h);
        Use(w.Client);
        w.Client.Level.ftime += rtt * .015;
        Receive(g,previous);
        bool held = nativeStep == 2 && FirstVisit(g);
        Receive(g,safe);
        held &= FirstVisit(g);
        w.Client.Level.ftime += 120;
        Receive(g,open); Receive(g,safe); Receive(g,open);
        Check(held && releases[g] == 1 && Open(g) && spawns[g].SequenceEqual(new[]{2}),
            "CO-1 safe join", $"rtt={rtt} raw={nativeStep} step={g.stepPhase2} released={releases[g]}");
        var fresh = Boss(w.Client);
        BossStateSync.ApplyBossStateFromPayload(fresh,safe);
        BossStateSync.ApplyBossStateFromPayload(fresh,open);
        Check(releases[fresh] == 0 && fresh.phase == 1, "CO-1 no local entry", $"rtt={rtt}");
    }
    static void LaterCue(int rtt, int drink)
    {
        var (w,h,g) = Fight();
        Use(w.Host); Ready(h); Use(w.Client); Ready(g);
        SwitchRoom(w,h,g,rtt);
        Use(w.Host); string safe = Payload(h);
        Use(w.Client); Receive(g,safe);
        bool held = FirstVisit(g);
        Use(w.Host); w.Host.Level.ftime += 120; h.backToFight();
        string lost = Payload(h);
        SwitchRoom(w,h,g,rtt,drink);             // no open snapshot reaches the guest
        int next = drink == 4 ? 4 : 3;
        Check(held && g.phase == next && g.stepPhase2 == 1 && Open(g) && releases[g] == 1 &&
            spawns[g].SequenceEqual(new[]{2,next}), "CO-1 later cue",$"rtt={rtt} to={next}");
        if (drink == 4) return;
        SwitchRoom(w,h,g,rtt);
        SwitchRoom(w,h,g,rtt);
        Receive(g,lost);                          // even before the new true arrives
        Check(g.phase == 2 && g.stepPhase2 == 2 && g.isSafe && AffectsOf(g).Contains(5) &&
            releases[g] == 1 && spawns[g].SequenceEqual(new[]{2,3,1,2}), "CO-1 later visit",$"rtt={rtt}");
    }
    static void GuestFirst(int rtt)
    {
        var (w,h,g) = Fight();
        reading = w.Host;
        Use(w.Host); AffectsOf(h).Add(5);
        string idle = Payload(h);
        Use(w.Client); Ready(g);
        w.Client.Level.ftime += 900 + rtt * .015;
        Receive(g,idle);
        bool waiting = g.ready && !h.ready && AffectsOf(h).Contains(5) && g.phase == 1 &&
            idle.Contains("bp:1.bcs:0:0") && !winds[g].prepare(null) && spawns[g].Count == 0 && releases[g] == 0;
        reading = null;
        Use(w.Host); w.Host.Level.ftime += 900; Ready(h);
        SwitchRoom(w,h,g,rtt);
        Use(w.Host); string safe = Payload(h);
        Use(w.Client); Receive(g,safe);
        waiting &= FirstVisit(g);
        Use(w.Host); w.Host.Level.ftime += 120; h.backToFight(); string open = Payload(h);
        Use(w.Client); w.Client.Level.ftime += 120; Receive(g,open);
        Check(waiting && Open(g) && releases[g] == 1 && spawns[g].SequenceEqual(new[]{2}),
            "CO-1 guest first",$"rtt={rtt}");
    }
    static void NewestVisit(int rtt)
    {
        var (w,h,g) = Fight();
        reading = w.Client;
        Use(w.Host); Ready(h);
        SwitchRoom(w,h,g,rtt);
        Use(w.Host); w.Host.Level.ftime += 120; h.backToFight();
        string old = Payload(h);
        // The guest missed the rest of the circuit. Only host states reach the scene.
        foreach (int room in new[]{3,1,2})
        {
            w.Host.Level.ftime += 600; winds[h].prepare(null);
            w.Host.Level.ftime += 60; Finish(h);
            if (h.phase != room) throw new InvalidOperationException("unexpected host route");
        }
        string newest = Payload(h);
        Use(w.Client); w.Client.Level.ftime = w.Host.Level.ftime + rtt * .015;
        Receive(g,newest); Receive(g,old);
        reading = null;
        int step = Ready(g);
        Receive(g,old);
        bool held = step == 2 && newest.Contains("bcs:2:1") && g.stepPhase2 == 2 && g.isSafe &&
            AffectsOf(g).Contains(5) && releases[g] == 0;
        Use(w.Host); w.Host.Level.ftime += 120; h.backToFight(); string open = Payload(h);
        Use(w.Client); w.Client.Level.ftime += 120; Receive(g,open);
        Check(held && Open(g) && releases[g] == 1 && spawns[g].SequenceEqual(new[]{2}),
            "CO-1 newest visit",$"rtt={rtt} held={held} step={g.stepPhase2} released={releases[g]}");
    }

    static void Bomb(int rtt, bool host, bool local, bool before)
    {
        var (w,h,g) = Fight();
        int down = host == local ? 1 : 2;
        Use(w.Host);
        h.aTarget = down == 1 ? w.Host.Hero : w.Host.Partner;
        var hs = Arm(h,"throwBomb");
        Arm(g,"throwBomb");
        h.phase = g.phase = 2;
        h.stepPhase2 = g.stepPhase2 = 1;
        h.isSafe = g.isSafe = true;
        AffectsOf(h).Add(5); AffectsOf(g).Add(5);
        if (before)
        {
            fallen = down;
            h.aTarget = down == 1 ? w.Host.Partner : w.Host.Hero;
        }
        hs.prepare(null);
        w.Client.Level.ftime += rtt * .015;
        Attack(w);
        var c = host ? h : g;
        var p = host ? w.Host : w.Client;
        Use(p);
        var victim = local ? (Entity)p.Hero : p.Partner;
        victim.life = 1; victim._targetable = false;
        fallen = down;
        var s = winds[c];
        bool started = s.chargeF > 0;
        // A wind-up following a down aims at the survivor. For a local down the
        // next #1130:138-189 restores the still living nemesis, even on a replica.
        if (local) c.aTarget = c.nemesisTarget;
        if (!host) Ms("TryRepairClientMobAttackTarget",c); // postUpdate
        bool kept = true;
        if (host)
        {
            Ms("TryRepairHostMobAfterPlayerCombatStateChange", c);
            kept = c.aTarget != null;
        }
        for (int tick = 0; tick < 59; ++tick)
        {
            if ((tick & 1) != 0 && local) c.aTarget = c.nemesisTarget;
            p.Level.ftime += .5;
            Ms(host ? "TryMaintainHostBossSurvivorTarget" : "TryRepairClientMobAttackTarget", c);
            s.chargeF -= .5;                      // #1527:180-182, including frames without #1130
            if (s.chargeF > 9.6) kept &= c.aTarget is { destroyed:false, life: >0 }; // #29165:61-63
            else kept &= c.aTarget != null;        // aim frozen, charge still running
        }
        string row = $"rtt={rtt} seat={p.Name} down={down} before={before} charge={s.chargeF}";
        Check(started && kept && victim.life == 1 && !victim._targetable, "CD-3 aim", row);
        s.chargeF = 0;
        (local ? (Entity)p.Partner : p.Hero).cx = c.cx;
        (local ? (Entity)p.Partner : p.Hero).cy = c.cy;
        Ms(host ? "TryMaintainHostBossSurvivorTarget" : "TryRepairClientMobAttackTarget", c);
        Check(ReferenceEquals(c.aTarget,local ? (Entity)p.Partner : p.Hero), "CD-3 survivor", row);
        fallen = 0;
    }

    static int creations;
    static bool NewAvatar(dc.pr.Level __0, ref GhostKing __result)
    {
        creations++;
        __result = Blank<GhostKing>(); __result._level = __0; __result.isOutOfGame = true; // #783
        __result.life = 100;
        return false;
    }
    static bool LoggerForSeat(ref Serilog.ILogger __result) { __result = Serilog.Log.Logger; return false; }
    static ModEntry Entry(Peer p)
    {
        Use(p);
        var entry = Blank<ModEntry>();
        foreach (var f in entryType.GetFields(Inst))
            if (f.GetValue(entry) == null && f.FieldType.IsGenericType &&
                f.FieldType.Namespace == "System.Collections.Generic" && f.FieldType.GetConstructor(Type.EmptyTypes) != null)
                f.SetValue(entry,Activator.CreateInstance(f.FieldType));
        var anchors = FieldOf(entryType,"_safeReviveAnchors");
        anchors.SetValue(entry,Array.CreateInstance(anchors.FieldType.GetElementType()!,24));
        FieldOf(entryType,"_netRole").SetValue(entry,Enum.Parse(roleType,p.Host ? "Host" : "Client"));
        return entry;
    }
    static bool installed;
    static void Fire(int rtt, bool host)
    {
        var p = NewPeer(host ? "host" : "guest",host);
        var entry = Entry(p);
        ModEntry._ghost = Blank<GhostHero>();
        int partner = ModEntry.clientIds[0], calls = 0;
        var fire = Blank<Lighthouse>();
        var hook = entryType.GetMethod("LighthouseCanDestroy",Any)?.CreateDelegate<Hook_Lighthouse.hook_canBeDestroy>();
        Hook_Lighthouse.orig_canBeDestroy native = (_,e) =>
        {
            calls++;
            return e is not (AmazonManager or Hero or Mob or dc.en.inter.VineLadder);
        };
        bool Burns(Entity e) => hook == null ? native(fire,e) : hook(native,fire,e);
        GhostKing? Ensure() => (GhostKing?)Invoke(entryType.GetMethod("EnsureClientKingSlot",Any)!,entry,0);
        p.Hero.cy = 100; p.Partner.cy = 119;
        double fireY = 109 * 24;
        const double avatarHeight = 32;
        p.Level.ftime += 121 + rtt * .015;
        p.Partner.isOutOfGame = true;
        if (!p.Partner.destroyed && p.Partner.isOutOfGame && Burns(p.Partner) &&
            (p.Partner.cy + p.Partner.yr) * 24 - avatarHeight * .5 > fireY)
            p.Partner.destroyed = true;           // #15826:379-399, GC then clears spr
        string row = $"rtt={rtt} leader={p.Name}";
        Check(installed && !p.Partner.destroyed && calls == 0 && Burns(Blank<KingSkin>()) && !Burns(p.Hero) &&
            calls == 2 && ReferenceEquals(Ensure(),p.Partner), "A-1 fire",row);
        p.Partner.destroyed = true;              // unrelated retirement after a rejoin
        creations = 0;
        var replacement = Ensure();
        bool repaired = replacement is { destroyed:false } && !ReferenceEquals(replacement,p.Partner) &&
            ModEntry.clientIds[0] == partner && creations == 1 && !Burns(replacement);
        if (replacement != null) replacement.destroyed = true;
        bool limited = true;
        for (int i = 0; i < 10; ++i) limited &= Ensure() == null;
        bool one = creations == 1;
        if (entryType.GetField("_nextKingRepair",Inst)?.GetValue(entry) is long[] clock)
            clock[0] = System.Diagnostics.Stopwatch.GetTimestamp() - 1;
        Check(repaired && limited && one && Ensure() is { destroyed:false } && creations == 2,
            "A-1 slot", row + $" creations={creations}");
    }

    const int ContinueMark = 767557632;
    static readonly Dictionary<int,object> timers = new();
    static readonly List<object> ticking = new();
    static bool Timer(int __0, ref object? __result) { __result = timers.GetValueOrDefault(__0); return false; }
    static bool DropTimer(int __0, ref bool __result) { __result = timers.Remove(__0); return false; }
    static bool DropTick(object __0, ref bool __result) { __result = ticking.Remove(__0); return false; }
    static void Revive(int rtt, bool host, bool reset)
    {
        var p = NewPeer(host ? "host" : "guest",host);
        var entry = Entry(p);
        var hero = p.Hero;
        var backing = AccessTools.Field(typeof(HaxeProxyBase), "<HashlinkObj>k__BackingField");
        backing.SetValue(hero,Blank<HashlinkObject>());
        hero.cd = Blank<dc.tool.Cooldown>();
        hero.cd.fastCheck = Blank<IntMap>(); hero.cd.cdList = Blank<ArrayObj>();
        // #2036:16 onHeroDie returns into checkContinueMode. The two writes are
        // AFTER the mod has entered fake death. #852:223 sees onDieDone in the lethal hit.
        FieldOf(entryType,"_localFakeDead").SetValue(entry,true);
        hero.life = 0;
        var mark = Blank<CdInst>(); mark.frames = 99999;
        var keep = Blank<CdInst>(); keep.frames = 123;
        timers.Clear(); ticking.Clear();
        ticking.Add(keep); timers[123] = keep;
        ticking.Add(mark); timers[ContinueMark] = mark;
        hero.onDieDone = true;
        p.Level.ftime += 30 + .03*rtt;
        hero.life = 1;
        if (reset) Invoke(entryType.GetMethod("ResetFakeDeathState",Any)!,entry,true,false,true,true);
        else Invoke(entryType.GetMethod("ReviveLocalPlayer",Any)!,entry,p.Net);
        string row = $"rtt={rtt} raised={p.Name} reset={reset}";
        Check(!hero.onDieDone, "F4 Keeper", row);
        // #2056:51 branches on map membership, not on the number of frames left.
        Check(!timers.ContainsKey(ContinueMark) && mark.frames == 0 && ticking.SequenceEqual(new[]{keep}) &&
            timers[123] == keep && keep.frames == 123, "F4 pit", row);
        hero.onDieDone = true;
        Invoke(entryType.GetMethod("ResetFakeDeathState",Any)!,entry,false,false,true,true);
        Check(hero.onDieDone,"F4 ordinary teardown",row);
    }

    static void NativePins(string path, string dll)
    {
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != "A37869A3C91443B50322B2CDF29595C9644AB8FC1280342F1F17C6F616A15534")
            throw new InvalidDataException("wrong hlboot");
        var code = HlCode.FromBytes(bytes);
        void Pin(int id, int at, string opcode, int operand)
        {
            var op = code.GetFunctionById(id).Opcodes.ElementAt(at);
            if (op.Kind.ToString() != opcode || !op.Parameters.Contains(operand))
                throw new InvalidDataException($"#{id}:{at} {op.Kind} expected {opcode} {operand}");
        }
        Pin(7671,254,"SetField",248); Pin(7677,486,"GetThis",247); Pin(7677,488,"Null",37);
        Pin(1504,4,"SetThis",38); Pin(1505,25,"CallClosure",7);
        Pin(29186,58,"SetField",235); Pin(29186,66,"Field",248); Pin(29186,221,"CallN",2012);
        Pin(29186,381,"Call2",883); Pin(7647,692,"SetField",239); Pin(7647,823,"SetThis",241);
        Pin(29186,457,"SetField",239); Pin(29186,586,"CallN",1081); Pin(29186,588,"SetField",241);
        Pin(15988,3,"Call1",7647); Pin(16125,3,"Call1",7647); Pin(7647,0,"Call1",4442);
        Pin(4442,6,"Call2",883); Pin(7647,622,"GetThis",235); Pin(7647,691,"Incr",6);
        Pin(7647,821,"CallN",1081); Pin(7674,16,"GetThis",241); Pin(7652,2,"GetThis",241);
        Pin(7689,1427,"GetThis",239); Pin(7689,1429,"JSGte",84); Pin(7689,1513,"Call1",7679);
        Pin(7710,227,"Call3",891); Pin(1130,1052,"Call1",664); Pin(1527,94,"JSLt",103);
        Pin(7648,12,"Call1",7678); Pin(7648,16,"SetThis",226); Pin(7681,166,"SetThis",226);
        Pin(4470,19,"CallThis",75); Pin(6802,22,"Call1",664); Pin(920,4,"Int",6);
        Pin(38002,16736,"GetGlobal",9475); Pin(38002,16739,"GetGlobal",9476);
        Pin(7681,138,"SetThis",241); Pin(7681,575,"Call2",883);
        Pin(1028,19,"Field",18); Pin(4976,16,"Call1",1506); Pin(4976,40,"Call1",1527);
        Pin(1130,188,"GetThis",144); Pin(1527,180,"GetThis",42); Pin(29165,62,"NullCheck",16);
        Pin(15826,383,"Call2",15827); Pin(15826,399,"CallMethod",51);
        Pin(2036,18,"SetThis",51); Pin(2036,70,"Call3",338); Pin(2036,73,"Call2",52);
        Pin(2036,16,"CallClosure",7); Pin(2036,75,"SetThis",122); Pin(852,223,"GetThis",122);
        Pin(7465,308,"Field",122); Pin(2056,51,"Call2",340); Pin(2109,119,"Call3",2057);
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(dll);
        installed = module.GetType(ms.FullName).Methods.Single(m => m.Name=="OnAdvancedModuleInitializing")
            .Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference method &&
                method.DeclaringType.Name == "Hook_Lighthouse" && method.Name=="add_canBeDestroy");
        var hooks = module.GetType(ms.FullName).NestedTypes.Single(t => t.Name=="BossEntrance")
            .Methods.Single(m => m.Name=="Install").Body.Instructions;
        MethodInfo? Bound(string name)
        {
            var add = hooks.SingleOrDefault(i => i.Operand is Mono.Cecil.MethodReference m &&
                m.DeclaringType.Name=="Hook_Collector" && m.Name=="add_"+name);
            if (add == null) return null;
            var target = hooks.TakeWhile(i => i != add).Last(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldftn);
            return Entrance.GetMethod(((Mono.Cecil.MethodReference)target.Operand).Name,Any)!;
        }
        readyHook = Bound("setReady");
        timerHook = Bound("onCooldownEnd");
    }
    static void InstallBossState()
    {
        Install();
        patches.Unpatch(typeof(BossSyncHelpers).GetMethod("IsBossMob",Any),HarmonyPatchType.Prefix,patches.Id);
        Replace(typeof(BossSyncHelpers).GetMethod("IsBossMob",Any),nameof(IsEncounter));
        patches.Unpatch(typeof(Mob).GetMethod("getChargingOldSkill",Any),HarmonyPatchType.Prefix,patches.Id);
        FieldsOn(typeof(Entity),"_targetable cd");
        FieldsOn(typeof(dc.pr.Level),"boss");
        FieldsOn(typeof(dc.en.mob.Boss),"ready cameraTrackingDisabled");
        FieldsOn(typeof(Collector),"phase drinkPhase stepPhase2 isSafe");
        FieldsOn(typeof(OldSkill),"owner id data chargeF chargeMaxF chargeMul coolDownF");
        FieldsOn(typeof(dc.tool.Cooldown),"fastCheck cdList");
        FieldsOn(typeof(CdInst),"frames");
        void Stub(Type t,string name,string prefix = nameof(Skip))
        {
            var method = t.GetMethod(name,Any) ?? throw new MissingMethodException(t.Name,name);
            Replace(method.DeclaringType!.GetMethod(name,Any|BindingFlags.DeclaredOnly),prefix);
        }
        Stub(typeof(ModCore.Module),"get_Logger",nameof(LoggerForSeat));
        Stub(typeof(IntMap),"get",nameof(Timer)); Stub(typeof(IntMap),"remove",nameof(DropTimer));
        Replace(typeof(ArrayObj).GetMethod("remove",new[]{typeof(object)}),nameof(DropTick));
        Stub(typeof(GhostHero),"CreateGhostKing",nameof(NewAvatar));
        Stub(typeof(NetNode),"ReofferBody");
        Stub(entryType,"IsLocalBossIntroCineActive",nameof(InScene));
        foreach (string name in new[]{"RecreateClientHead","ApplyArrivalCombat","ApplyCachedRemoteDiveSkillInfoIfAny",
            "StopLocalDeadCine","RestoreLocalHeroPhysics","SnapHeroToDownedPosition","SendLocalDownedState","ClearReviveHints","ClearReviveHold"})
            Stub(entryType,name);
        Stub(typeof(Entity),"get_targetSprPosX"); Stub(typeof(Entity),"get_targetSprPosY");
        foreach (string name in new[]{"cancelVelocities","cancelSkillControlLock","unlockControls","heal","get_targetSprPosX","get_targetSprPosY"})
            if (typeof(Hero).GetMethod(name,Any) is { } own && (!name.StartsWith("get_") || own.DeclaringType == typeof(Hero))) Stub(typeof(Hero),name);
        Stub(entryType,"IsEntityDownedForCombat",nameof(Down)); Stub(entryType,"HasAnyPlayerDownedForCombat",nameof(TrueResult));
        Stub(ms,"TryWakeMobForForcedSimulation");
        Stub(ms,"IsEntityOnCurrentCombatIdentity",nameof(TrueResult));
        Stub(typeof(Mob),"setAttackTarget",nameof(SetAim)); Stub(typeof(Mob),"setNemesisTarget");
        Stub(typeof(Mob),"getAllAffects"); Stub(typeof(Mob),"inDetectArea",nameof(Detect));
        Stub(typeof(Mob),"isOpponent",nameof(TrueResult));
        Stub(typeof(Hero),"canBeDetected",nameof(TrueResult)); Stub(typeof(Hero),"canBeHitBy",nameof(TrueResult));
        Stub(typeof(Mob),"hasOldSkill",nameof(TrueResult)); Stub(typeof(Mob),"getOldSkill",nameof(FindSkill));
        Stub(typeof(Mob),"getChargingOldSkill",nameof(ChargingNow));
        Stub(typeof(OldSkill),"prepare",nameof(Begin)); Stub(typeof(Collector),"backToFight",nameof(Back));
        Replace(typeof(HaxeProxyBase).GetMethod("ToString",Type.EmptyTypes),nameof(AsText));
        Stub(typeof(ModCore.Utilities.StringUtils),"AsHaxeString",nameof(FromText));
    }
    public static int BossStateTests(string path, string dll)
    {
        NativePins(path,dll);
        InstallBossState();
        Dirty();
        foreach (int rtt in new[]{30,86,250})
        {
            foreach (bool host in new[]{true,false})
            {
                foreach (bool reset in new[]{true,false}) Revive(rtt,host,reset);
                Fire(rtt,host);
                foreach (bool local in new[]{true,false})
                    foreach (bool before in new[]{false,true}) Bomb(rtt,host,local,before);
            }
            SafeJoin(rtt);
            foreach (int room in new[]{0,2,3,1,4}) EntranceOrder(rtt,room);
            BufferedRelease(rtt,false); BufferedRelease(rtt,true); BufferedRelease(rtt,true,true);
            LaterCue(rtt,1); LaterCue(rtt,4);
            GuestFirst(rtt); NewestVisit(rtt);
            foreach (int from in new[]{1,2,3})
                foreach (int down in new[]{0,1,2}) FinalRoom(rtt,from,down);
            foreach (int order in new[]{0,1,2})
                foreach (int down in new[]{0,1,2}) Rooms(rtt,order,down);
        }
        Console.WriteLine($"BOSSSTATE pass={passed} fail={failed}");
        return failed;
    }
}
