// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Type = System.Type;
using Entity = dc.Entity;
using Boot = dc.Boot;
using Hook_Boot = dc.Hook_Boot;
using dc.en;
using dc.tool.atk;
using LifeBar = dc.ui.LifeBar;
using HarmonyLib;
using TwinCells.Diagnostics;

// Reuse PetDamage's MOBREG pair and proxy fields. Intercept the DCCM subscription boundary,
// never call a native endpoint. Exercise the delegates actually added by the product.
public static partial class PetDamageChecks
{
    static readonly Type? Pending = ms.GetNestedType("KillPending", Any);
    static readonly Dictionary<string, Delegate> Routes = new();
    static bool enabled;
    static World world = null!;
    static int id, generation, replay, deaths;
    static Mob actor => world.Replica;
    static NetNode net => world.Client.Net;
    static Hero hero => world.Client.Hero;

    static bool Subscribe(MethodBase __originalMethod, Delegate __0)
    {
        if (__originalMethod.Name.StartsWith("remove_")) Routes.Remove(__originalMethod.Name.Substring(7));
        else Routes.Add(__originalMethod.Name.Substring(4), __0);
        return false;
    }
    // Entity.destroyed is read once per mark, after the sweep's own link check.
    static Action? duringSweep;
    static void ReadDestroyed() { var act = duringSweep; duringSweep = null; act?.Invoke(); }
    static bool Dispatched() { replay++; return false; }
    static bool Die(Mob __instance)
    {
        Hook_Mob.orig_onDie body = m => { deaths++; m.onDieDone = true; };
        Ms("Hook_Mob_onDie", body, __instance);
        return false;
    }
    static void CheckKill(bool ok, string detail)
    {
        if (ok) passed++; else failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
    }
    static void Setup()
    {
        Install();
        FieldsOn(typeof(Entity), "_targetable lifeBar oldLife");
        FieldsOn(typeof(dc.pr.Level), "boss");
        FieldsOn(typeof(LifeBar), "visible bg bar lastMax outline lines");
        FieldsOn(typeof(dc.h2d.BatchElement), "visible");
        Replace(typeof(Entity).GetProperty("destroyed", Any)!.GetMethod, nameof(ReadDestroyed));
        Replace(typeof(Mob).GetMethod("onDie", Any), nameof(Die));
        Replace(ms.GetMethod("DescribeStorySource", Any), nameof(Skip));
        Replace(ms.GetMethod("ReplayReceivedAttack", Any), nameof(Dispatched));
        Replace(ms.GetMethod("TryWakeMobForForcedSimulation", Any), nameof(Skip));
        foreach (var (type,name) in new[] {
            (typeof(Hook_Mob),"contactAttack"),(typeof(Hook_Mob),"onTouch"),(typeof(Hook_Mob),"destroy"),
            (typeof(Hook_Hero),"canBeHitBy"),(typeof(Hook_Hero),"onDamage"),(typeof(dc.pr.Hook_Level),"onDispose"),(typeof(Hook_Boot),"update") })
        {
            Replace(type.GetEvent(name, Static)!.AddMethod, nameof(Subscribe));
            Replace(type.GetEvent(name, Static)!.RemoveMethod, nameof(Subscribe));
        }
        patches.Patch(ms.GetMethod("ApplyIncomingHostMobStates", Any)!,
            postfix: new HarmonyMethod(typeof(CoopSyncFixes), "MergeReliableHealth"));
    }
    static void Input(string line)
    {
        if (!(bool)Invoke(typeof(NetNode).GetMethod("ApplyMobTraffic", Inst)!, net, line, 1, false, null, null)!)
            throw new InvalidOperationException(line);
    }
    static void State(int hp, int time = 20) => Input($"MOBSTATE|{id},252,168,1,{hp},100,{generation},,,,{time},0,0");
    // The host's verdicts, in the wire form of B56. Test-HitVerdict lets a real host write them.
    static void Combat(string record) => Input($"MOBEVENT|{id},252,168,1,{generation},Zombie|Zombie§{record}");
    static int Written() { FlushStrikes(world.Client); return Strikes().Length; }
    static string[] Strikes() => Records(world.Client.Sent).Where(r => r.StartsWith("hit2|")).ToArray();
    // The answer to the newest own strike.
    static void Answer(int hp, string outcome = "hit")
    {
        int seq = Written();
        Combat(outcome == "hit" ? $"hitres|2|{seq}|hit|5|0|{hp}|1024" : $"hitres|2|{seq}|{outcome}|0|0|-|1024");
    }
    static void Partner(int hp) => Combat($"hitres|1|0|hit|5|0|{hp}|1024");
    static void Drain() => Frame(world.Client);
    static void StartKill(bool initial = true)
    {
        Routes.Clear(); // PetDamage swaps the whole static registry with each world.
        world = NewWorld();
        id = world.NetId;
        generation = (int)FieldOf(ms,"s_levelIdentityToken").GetValue(null)!;
        FieldOf(ms,"s_hooksInstalled").SetValue(null,true);
        net.ClearMobSyncQueues();
        if (initial) State(83, 10);
        Drain();
        actor._targetable = true;
        var bar = actor.lifeBar = Blank<LifeBar>();
        bar.bg = Blank<dc.libs.heaps.slib.HSpriteBE>();
        bar.bar = Blank<dc.libs.heaps.slib.HSpriteBE>();
        bar.outline = Blank<dc.libs.heaps.slib.HSpriteBE>();
        bar.lastMax = Blank<dc.libs.heaps.slib.HSpriteBE>();
        bar.lines = Blank<dc.hl.types.ArrayObj>();
        Fields<List<object>>.Set(bar.lines, new List<object>{ Blank<dc.libs.heaps.slib.HSpriteBE>() }, "items");
        Fields<int>.Set(bar.lines, 1, "length");
        Paint(true);
        deaths = replay = 0;
    }
    static void Paint(bool visible)
    {
        var b = actor.lifeBar;
        b.visible = b.bg.visible = b.bar.visible = b.outline.visible = b.lastMax.visible =
            ((dc.h2d.BatchElement)b.lines.getDyn(0)).visible = visible;
    }
    static bool Painted(bool visible)
    {
        var b = actor.lifeBar;
        return b.visible == visible && b.bg.visible == visible && b.bar.visible == visible &&
            b.outline.visible == visible && b.lastMax.visible == visible &&
            ((dc.h2d.BatchElement)b.lines.getDyn(0)).visible == visible;
    }
    static bool Predicted() => actor.life == 1 && !actor._targetable && Painted(false);
    static bool Live(int hp) => actor.life == hp && actor._targetable && Painted(true);
    // Without the mask a killed replica only waits at one HP until its strike is answered.
    static bool Waiting() => Live(1) && Open();
    static bool Open() => ((System.Collections.IDictionary)FieldOf(ms,"clientOpenDamage").GetValue(null)!).Contains(actor);
    static void Lethal() => Hit(CreateFromHero(hero, 120), actor);
    static bool Contact(Mob m, Entity target, bool touch = false)
    {
        bool called = false;
        if (touch && Routes.TryGetValue("onTouch",out var a))
            ((Hook_Mob.hook_onTouch)a)((_,_) => called = true, m, target);
        else if (!touch && Routes.TryGetValue("contactAttack",out var b))
            ((Hook_Mob.hook_contactAttack)b)((_,_) => called = true, m, target);
        else called = true;
        return called;
    }
    static void Cue() => Ms("ApplyIncomingHostMobAttacks", (object)new[] {
        new NetNode.MobAttack(id,"@newexec:shoot",false,null,252,168,1,1,type:"",generation:generation) });
    static void DiePacket() => Ms("ApplyIncomingMobDies", (object)new[] {
        new NetNode.MobDie(1,id,252,168,generation,"") });
    static void SweepAt(long ticks) => Ms("SweepClientStrikes", ticks);
    static void Expiry(int? sample, int expected)
    {
        StartKill();
        var rtt = FieldOf(Mod.GetType(ms.Namespace + ".GuestStrikes")!, "RttMilliseconds");
        rtt.SetValue(null, sample.HasValue ? (Func<NetNode,double?>)(_ => sample) : null);
        long before = Stopwatch.GetTimestamp();
        Lethal();
        long after = Stopwatch.GetTimestamp();
        SweepAt(before + (expected - 1L)*Stopwatch.Frequency/1000);
        CheckKill(Predicted() && Open(), $"still pending before {expected}ms (RTT {sample})");
        actor.life = 23; // A native heal between postUpdate and timeout is not a host verdict.
        SweepAt(after + expected*(long)Stopwatch.Frequency/1000);
        rtt.SetValue(null, null);
        CheckKill(Live(83) && !Open() && Contact(actor,hero), $"restore at {expected}ms (RTT {sample})");
    }
    static void Excluded(Type kind, bool elite = false, bool culled = false, bool deferred = false)
    {
        StartKill();
        var m = actor;
        if (m.GetType()!=kind)
        {
            m = NewMob(kind,world.Client,world.Client.TeamMob);
            // The replacement is the test's reciprocal native owner, independent of the old type.
            ((IDictionary)FieldOf(ms,"s_birthById").GetValue(null)!).Remove(id);
            Ms("TryRebindTrackedMobSyncIdLocked",m,id);
            if (NetIdOf(m) != id) throw new Exception("unbound exclusion " + kind.Name);
        }
        m.elite = elite;
        m._targetable = true;
        if (culled) { m.isOutOfGame = true; m.isOnScreen = false; }
        if (deferred) ((HashSet<Mob>)FieldOf(ms,"s_pendingCulledMobDeaths").GetValue(null)!).Add(m);
        Hit(CreateFromHero(hero,120),m);
        CheckKill(m._targetable && Contact(m,hero) && !nativeDies.Contains(m),
            $"excluded {kind.Name} elite={elite} culled={culled} deferred={deferred}");
    }

    static bool Allowed(Hero victim, Entity source) => !Routes.TryGetValue("canBeHitBy",out var a) ||
        ((Hook_Hero.hook_canBeHitBy)a)((_,_) => true, victim, source);
    static long flush = Stopwatch.GetTimestamp();
    static string ReadPerf()
    {
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add,"Client",flush += 10*Stopwatch.Frequency);
        var row = lines.FirstOrDefault(l=>l.Contains(" g=MOB_KILL ")) ?? "";
        Console.WriteLine(row);
        return row;
    }
    public static int KillPendingTests()
    {
        enabled = Environment.GetEnvironmentVariable("TC_MOB_KILL_PENDING") != "0";
        Setup();
        StartKill();
        CheckKill(Live(83),"actual guest snapshot and binding");
        Lethal();
        CheckKill(Written() == 1 && Strikes()[0].Split('|')[2] == "120" && nativeDies.Count == 0 && deaths == 0,
            "guest sends the lethal strike without native death");
        CheckKill(enabled ? Predicted() : Waiting(), "suppressed lethal presentation");
        Cue();
        CheckKill(replay == (enabled ? 0 : 1), "host attack replay gate");
        CheckKill(Contact(actor,hero) != enabled && Contact(actor,hero,true) != enabled, "contact and touch");
        CheckKill(Allowed(hero,actor) != enabled, "derived contact through Hero.canBeHitBy");
        CheckKill(Allowed(hero,world.HostEnemy) && Contact(world.HostEnemy,hero) &&
            Allowed(Blank<Hero>(),actor) && Contact(actor,world.Client.Partner), "other mobs and targets remain live");
        // A stunned or frozen enemy needs the contact hooks too (B58). The switch decides about the marks alone.
        CheckKill(Routes.Count > 0,"the hooks do not depend on the switch");
        if (enabled)
        {
            DeadCellsMultiplayerMod.ModEntry.me = null!;
            try { CheckKill(!Contact(actor,hero) && !Allowed(hero,actor), "combat fallback to game hero"); }
            finally { DeadCellsMultiplayerMod.ModEntry.me = hero; }
            Paint(true);
            actor._targetable = true;
            Ms("ApplyClientAnimationStateBeforeUpdate",actor);
            CheckKill(Predicted(),"postUpdate hides all freshly painted bar elements");
        }
        Ms("ApplyAuthoritativeLifeState",actor,83,100);
        CheckKill(enabled ? Predicted() : Waiting(),"fixed step reapplying cached host HP");
        DiePacket();
        CheckKill(deaths == 1 && actor.life == 0 && !Open() && actor.onDieDone,"MOBDIE runs the normal original once");
        DiePacket();
        CheckKill(deaths == 1, "duplicate death stays idempotent");
        StartKill();
        preventDeath = m => m.life = 1;
        Lethal();
        preventDeath = null;
        CheckKill(Waiting() && Contact(actor,hero) && Written() == 1 && nativeDies.Count==0,
            "a class that prevents its own death is not a kill");
        StartKill();
        Lethal();
        CheckKill((enabled ? Predicted() : Waiting()) && deaths==0 && nativeDies.Count==0,
            "native ordering with no nested onDie");
        Answer(59); Drain();
        CheckKill(Live(59) && !Open() && Contact(actor,hero) && Allowed(hero,actor),"the verdict of a survivor ends the wait");
        Cue();
        CheckKill(replay == 1,"future cue resumes without replaying skipped cues");
        // B48 let any newer row end the mask. Only the answer to the strike proves anything, because every keyframe and
        // every hit of the partner can be older than the kill.
        StartKill();
        State(80); Partner(76);
        Lethal(); Drain();
        CheckKill(enabled ? Predicted() : Waiting(),"already admitted state and partner row cannot undo a later kill");
        State(47,30); Partner(45); Drain();
        CheckKill(enabled ? Predicted() : Waiting(),"neither can newer ones");
        Answer(41); Drain();
        CheckKill(Live(41) && Contact(actor,hero) && !Open(), "the own verdict shows the host's life");
        StartKill();
        Lethal(); State(77); Answer(0,"none"); Drain();
        CheckKill(Live(77) && !Open(), "a refused strike shows the last host life");
        StartKill();
        Lethal(); Answer(0,"gone"); Drain();
        Ms("ApplyAuthoritativeLifeState",actor,83,100); // the next fixed step
        CheckKill(enabled ? Predicted() : Live(83), "gone waits for MOBDIE");
        StartKill();
        Lethal();
        var snapshot = new NetNode.MobStateSnapshot(id,252,168,1,69,100,"","","",generation,21,0,0);
        Ms("ApplyIncomingHostMobStates", (object)new[]{snapshot});
        CheckKill(enabled ? Predicted() : Waiting(), "unstamped join catch-up is not an acknowledgement");
        StartKill();
        Hit(CreateFromHero(hero,10),actor);
        CheckKill(Live(73) && Open(),"nonlethal prediction unchanged");
        FieldOf(ms,"ClientHitWireAdmission").SetValue(null,(Func<NetNode,bool>)(_=>false));
        try { Lethal(); } finally { FieldOf(ms,"ClientHitWireAdmission").SetValue(null,null); }
        CheckKill(Live(73) && Contact(actor,hero) && Open(),"held lethal never marks or drops a prediction");
        StartKill();
        var sewer = NewMob(typeof(dc.en.mob.SewerTtcl),world.Client,world.Client.TeamMob);
        ((IDictionary)FieldOf(ms,"s_birthById").GetValue(null)!).Remove(id);
        Ms("TryRebindTrackedMobSyncIdLocked",sewer,id);
        sewer._targetable = true;
        Hit(CreateFromHero(hero,120),sewer);
        CheckKill(NetIdOf(sewer)==id && sewer._targetable != enabled && Allowed(hero,sewer) != enabled,
            "ordinary SewerTtcl shares no authority with Beholder tentacles");
        Excluded(typeof(dc.en.mob.boss.Behemoth));
        Excluded(typeof(dc.en.mob.boss.giant.Eye));
        Excluded(typeof(dc.en.mob.boss.BeholderTtcl));
        Excluded(typeof(dc.en.mob.boss.Collector));
        Excluded(typeof(dc.en.mob.Zombie),culled:true);
        Excluded(typeof(dc.en.mob.Zombie),deferred:true);
        StartKill();
        actor.elite = true;
        Lethal();
        CheckKill(Live(1) && Contact(actor,hero) != enabled && Allowed(hero,actor) != enabled && nativeDies.Count == 0,
            "an elite waits at one HP with body and bar, but hurts nobody");
        Answer(30); Drain();
        CheckKill(Live(30) && Contact(actor,hero), "and fights on if it lives");
        if (enabled)
        {
            StartKill();
            Lethal();
            if (Routes.TryGetValue("update", out var boot))
                ((Hook_Boot.hook_update)boot)((_,_)=>System.Threading.Thread.Sleep(1030),Blank<Boot>(),.016);
            CheckKill(Live(83) && !Open(), "timeout without any incoming state or fixed step");
            Expiry(null,1000);
            Expiry(80,1000);
            Expiry(375,1125);
            Expiry(1200,3000);
            StartKill();
            Lethal(); State(80); Partner(76); Lethal(); Drain();
            CheckKill(Written() == 2 && Predicted(), "a second strike on the dead enemy is sent too");
            Combat("hitres|2|1|hit|50|0|33|1024"); Drain();
            CheckKill(actor.life == 1 && Predicted(), "the first verdict leaves less than the second strike took, the mask goes on");
            Combat("hitres|2|2|hit|3|0|30|1024"); Drain();
            CheckKill(Live(30), "until the second verdict");
            StartKill();
            Lethal(); State(80); Partner(76); Drain();
            net.ClearMobSyncQueues(); Drain();
            CheckKill(Live(1) && Allowed(hero,actor),"a same-node queue cut ends the mask, not the prediction");
            SweepAt(Stopwatch.GetTimestamp() + 2*Stopwatch.Frequency);
            Ms("ApplyAuthoritativeLifeState",actor,76,100);
            CheckKill(Live(76) && !Open(),"which ends with its own time");
            StartKill();
            Lethal();
            Ms("TryRebindTrackedMobSyncIdLocked",actor,id);
            Ms("ApplyAuthoritativeLifeState",actor,83,100);
            Drain();
            CheckKill(Live(83) && Allowed(hero,actor) && !Open(), "same-id binding revision cannot repin the old life");
            StartKill();
            Lethal();
            var fresh = NewMob(typeof(dc.en.mob.Zombie),world.Client,world.Client.TeamMob);
            fresh._targetable = true;
            Ms("TryRebindTrackedMobSyncIdLocked",fresh,id);
            Drain();
            CheckKill(Live(83) && Allowed(hero,actor) && !Open(), "old owner released after id rebind");
            CheckKill(fresh._targetable && fresh.life==100 && Allowed(hero,fresh),"reused syncId stays independent");
            StartKill();
            Lethal();
            if (Routes.TryGetValue("destroy",out var destroy))
                ((Hook_Mob.hook_destroy)destroy)(m=>m.destroyed=true, actor);
            CheckKill(actor.destroyed && actor._targetable && Painted(true),"dispose releases before destroy");
            StartKill();
            Lethal();
            if (Routes.TryGetValue("onDispose",out var dispose))
                ((dc.pr.Hook_Level.hook_onDispose)dispose)(_=>{},world.Client.Level);
            CheckKill(Live(1),"level disposal releases live actor");
            StartKill();
            Lethal();
            session.GetProperty("NetRef", Any)!.SetValue(null,NewNode(false));
            if (Routes.TryGetValue("update",out var update))
                ((Hook_Boot.hook_update)update)((_,_)=>{},Blank<Boot>(),.016);
            SweepAt(Stopwatch.GetTimestamp());
            CheckKill(Live(1) && !Open(),"replacement session without a receive");
            StartKill();
            Lethal();
            actor.isOutOfGame = true; actor.isOnScreen = false;
            DiePacket();
            CheckKill(actor.life == 0 && deaths == 0 && !Open() && actor._targetable &&
                ((HashSet<Mob>)FieldOf(ms,"s_pendingCulledMobDeaths").GetValue(null)!).Contains(actor),
                "cull after a mark transfers to existing deferred death");
            actor.isOutOfGame = false; actor.isOnScreen = true;
            Ms("TryRunPendingCulledMobDeath",actor);
            CheckKill(deaths == 1, "deferred MOBDIE completes on wake");
            StartKill();
            actor._targetable = false;
            Paint(false);
            Lethal(); Answer(25); Drain();
            CheckKill(!actor._targetable && Painted(false) && actor.life == 25, "preserve pre-existing disabled flags");
            StartKill();
            Lethal(); net.ClearMobSyncQueues(); Lethal(); Answer(25); Drain();
            CheckKill(Live(25), "cut and lethal again before sweep restore original flags");
            StartKill();
            actor.lifeBar.lastMax.visible = ((dc.h2d.BatchElement)actor.lifeBar.lines.getDyn(0)).visible = false;
            Lethal(); Paint(true);
            Ms("ApplyClientAnimationStateBeforeUpdate",actor);
            Answer(82); Drain();
            CheckKill(actor.lifeBar.visible && actor.lifeBar.bg.visible && !actor.lifeBar.lastMax.visible &&
                !((dc.h2d.BatchElement)actor.lifeBar.lines.getDyn(0)).visible, "mixed pre-mask visibility restored");
            StartKill();
            Lethal(); State(0); Answer(0); Drain();
            CheckKill(Predicted() && deaths==0,"zero without MOBDIE cannot call onDie while pending");
            DiePacket();
            CheckKill(deaths == 1,"terminal after provisional zero");
            var perf = ReadPerf();
            CheckKill(perf.Contains("marks=") && !perf.Contains("marks=0 ") && perf.Contains("damage=0") &&
                perf.Contains("timeout=5") && perf.Contains(" hit=7 ") && perf.Contains(" refused=1 ") &&
                perf.Contains("onDieMs"),"MOB_KILL counts causes, real deaths and damage");
            StartKill();
            Lethal();
            int original = 0;
            if (Routes.TryGetValue("onDamage", out var observer))
            {
                var damage = (Hook_Hero.hook_onDamage)observer;
                var incoming = Blank<AttackData>();
                incoming.inflictedDmg = 7;
                incoming.source = actor;
                damage((_,_)=>original++,hero,incoming);
                damage((_,_)=>original++,Blank<Hero>(),incoming);
                incoming.source = world.HostEnemy;
                damage((_,_)=>original++,hero,incoming);
            }
            CheckKill(original==3 && ReadPerf().Contains("damage=7"), "injected damage detects only marked source on local hero");
            session.GetProperty("NetRef", Any)!.SetValue(null,null);
            int boots = 0;
            if (Routes.TryGetValue("update",out var stop))
                ((Hook_Boot.hook_update)stop)((_,_)=>boots++,Blank<Boot>(),.016);
            CheckKill(boots == 1 && Routes.Count == 0 && Live(83), "disconnect unhooks and continues vanilla boot");
            StartKill();
            Lethal();
            bool masked = Predicted(), released = false;
            // The reader drops the link after the sweep has found this mark current.
            duringSweep = () => session.GetProperty("NetRef", Any)!.SetValue(null,null);
            if (Routes.TryGetValue("update",out var lost))
                ((Hook_Boot.hook_update)lost)((_,_)=>released = Routes.Count == 0 && actor._targetable && Painted(true) && !Open(),Blank<Boot>(),.016);
            CheckKill(masked && duringSweep == null && released, "link lost inside the sweep releases every mark before the hooks go");
            StartKill(false);
            Lethal(); net.ClearMobSyncQueues();
            SweepAt(Stopwatch.GetTimestamp());
            CheckKill(actor._targetable && Painted(true), "wire cut before any admission retires the mark");
            StartKill(false);
            Lethal(); State(0); Drain();
            SweepAt(Stopwatch.GetTimestamp()+2*Stopwatch.Frequency);
            actor.isOutOfGame = true; actor.isOnScreen = false;
            Ms("ApplyInterpolatedState",actor);
            CheckKill(actor.life == 100 && !Open(), "no first state cannot cache provisional 1 HP");
        }
        Console.WriteLine($"KILL-PENDING {(enabled?"on":"off")}: {passed}/{passed+failed} failed={failed}");
        return failed;
    }
}
