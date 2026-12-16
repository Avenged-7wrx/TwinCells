using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using dc.cine;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.dooku;
using dc.en.mob.boss.giant;
using dc.libs.heaps.slib;
using dc.pr;
using Entity = dc.Entity;

public static partial class BossReplicaOwnerChecks
{
    static readonly Dictionary<Mob, (int Attack, int Life)> constructorTiers = new();
    static int initializations;

    public static void CaptureTiers(Mob __instance, int __3, int __4)
    {
        constructorTiers.Add(__instance, (__3, __4));
        __instance.brutalityTier = __instance.tacticTier = __instance.survivalTier = __3;
        __instance.trueLifeTier = __4;
    }

    public static bool RenderVisible(dc.h2d.Object __instance, bool __0, ref bool __result)
    {
        __instance.visible = __result = __0;
        return false;
    }

    public static void ObserveTentacleCtor(BeholderTtcl __instance, Level __0, int __1, int __2, int __3, int __4)
    {
        Roster("ConstructTentacle", (Hook__BeholderTtcl.orig___constructor__)((p,l,x,y,d,h) => CaptureTiers(p,d,h)),
            __instance,__0,__1,__2,__3,__4);
    }

    public static void ObserveEyeCtor(Eye __instance, int __1, int __2) => CaptureTiers(__instance,__1,__2);
    public static void ObserveHandCtor(HandBase __instance, int __2, int __3) => CaptureTiers(__instance,__2,__3);

    // Detached endpoints for the pinned native init and graphics writes. Production chooses
    // the actor, invokes init, controls admission and supplies the constructor arguments.
    public static void FinishNativeGraphics(Mob __instance)
    {
        initializations++;
        if (__instance is Dooku form && form.manager == null) form.manager = (DookuManager)Buckets[DraculaClass].getDyn(0);
        if (__instance is DookuBeast beast)
        {
            if (beast.manager == null) beast.manager = (DookuManager)Buckets[DraculaClass].getDyn(0);
            beast.head = Blank<DookuHead>();
            beast.sprite = Blank<DookuBeastSpr>();
        }
        __instance.spr = Blank<HSprite>();
        __instance.spr.alpha = 1;
        __instance.visible = __instance.spr.visible = __instance is not Dooku;
        __instance.isOnScreen = false;
        __instance.isOutOfGame = true;
    }

    static void InstallActivationFixture()
    {
        InstallLifecycleFixture();
        Fields(typeof(dc.h2d.Object), "visible", "alpha");
        var renderer = typeof(dc.h2d.Object).GetMethods(Any).Single(m => m.Name == "set_visible" && m.ReturnType == typeof(bool));
        Patch(renderer, nameof(RenderVisible));
        Fields(typeof(DookuBeast), "head", "sprite");
        Fields(typeof(EnterDookuBossRoom), "boss");
        Fields(typeof(SpawnTheBeast), "boss");
        Fields(typeof(EnterLighthouse), "servanteSurvival");
        var kinds = new[] { typeof(Dooku), typeof(DookuBeast), typeof(AmazonSurvival) };
        foreach (var t in kinds)
        {
            var ctor = t.GetConstructors(Any).Single(c => c.GetParameters()[0].ParameterType == typeof(Level));
            Hooks.Patch(ctor, prefix: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(CaptureTiers)) { priority = Priority.First });
            Hooks.Patch(Method(t, "init"), postfix: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(FinishNativeGraphics)));
        }
        foreach (var t in new[]{typeof(BeholderTtcl),typeof(Eye),typeof(Hand),typeof(SecondaryHand)})
        {
            var ctor=t.GetConstructors(Any).Single(c=>c.GetParameters()[0].ParameterType==(t==Tt?typeof(Level):typeof(Giant)));
            string observe=t==Tt?nameof(ObserveTentacleCtor):t==typeof(Eye)?nameof(ObserveEyeCtor):nameof(ObserveHandCtor);
            Hooks.Patch(ctor,prefix:new HarmonyMethod(typeof(BossReplicaOwnerChecks),observe){priority=Priority.First});
        }
    }

    static T LocalForm<T>(T actor, Entity manager) where T : Mob
    {
        // Entity.new registers with the pre-constructor defaults. The manager of each
        // Dracula form is still null when the factory invokes init.
        actor.__uid = ++nextFixtureUid;
        actor.initDone = actor.visible = false;
        actor._level = null;
        Call("Hook_Level_registerEntity", (Hook_Level.orig_registerEntity)((_, _) => {}), level, actor);
        actor._level = level;
        actor.visible = true;
        if (actor is AmazonSurvival sister) sister.manager = (AmazonManager)manager;
        if ((bool)Roster("AdmitInit", actor)!) actor.init();
        return actor;
    }

    static Mob CinematicFactory(Type kind, Entity manager, int attack, int life)
    {
        if (kind == typeof(Dooku))
            return (Mob)Roster("CreateDooku", (Hook__Dooku.orig_create)((l,x,y,d,h) => LocalForm(new Dooku(l,x,y,d,h), manager)), level, 4,6,attack,life)!;
        if (kind == typeof(DookuBeast))
            return (Mob)Roster("CreateBeast", (Hook__DookuBeast.orig_create)((l,x,y,d,h) => LocalForm(new DookuBeast(l,x,y,d,h), manager)), level, 4,6,attack,life)!;
        return (Mob)Roster("CreateCalliope", (Hook__AmazonSurvival.orig_create)((l,x,y,d,h,f) => LocalForm(new AmazonSurvival(l,x,y,d,h,f), manager)), level, 4,6,attack,life,false)!;
    }

    static IEnumerable<string> Orders(string remaining)
    {
        if (remaining.Length == 0) { yield return ""; yield break; }
        for (int i = 0; i < remaining.Length; i++)
            foreach (string tail in Orders(remaining.Remove(i, 1))) yield return remaining[i] + tail;
    }

    static void ManagedSchedule(Type kind, string order, bool join, bool hostVisible, int attack, int life)
    {
        BeginMode("existing client");
        initializations = 0;
        constructorTiers.Clear();
        bool sister = kind == typeof(AmazonSurvival);
        Entity manager = sister ? Actor<AmazonManager>() : Actor<DookuManager>();
        manager.initDone = false;
        Bucket(sister ? LighthouseClass : DraculaClass, manager);
        var row = HostEntry(2601, kind, Sig(kind)) with { Activation = new(attack, life, hostVisible) };
        var intro = Blank<EnterDookuBossRoom>();
        var transition = Blank<SpawnTheBeast>();
        var lighthouse = Blank<EnterLighthouse>();
        Mob? retained = null;
        bool published = false;
        int hp = sister ? 71 : 53;
        foreach (char e in order)
        {
            switch (e)
            {
                case 'N':
                    retained = CinematicFactory(kind, manager, attack, life);
                    if (retained is Dooku d) level.boss = intro.boss = d;
                    if (retained is DookuBeast b) level.boss = transition.boss = b;
                    if (retained is AmazonSurvival s) lighthouse.servanteSurvival = s;
                    Require(retained.initDone && retained.spr != null &&
                        (retained is not DookuBeast beast || (beast.head != null && beast.sprite != null)), "cinematic factory returned without graphics");
                    if (!published) Require(ById(2601) == null && retained.visible == sister && retained.spr.visible == sister, "native cinematic before admission");
                    break;
                case 'P':
                    if (join) Manifest(new[] { row }, hp: hp); else RegistryBatch(row);
                    published = true;
                    break;
                case 'O':
                    manager.initDone = true;
                    Roster("OwnerInitialized");
                    Roster("OwnerBindingsReady");
                    Call("RetryDeferredOwnedReplicas", net);
                    break;
                case 'H':
                    Snap(2601, row.Type, hp);
                    break;
            }
            if (published && manager.initDone)
            {
                var active = ById(2601);
                Require(active != null && active.initDone && Linked(active, manager) &&
                    (retained == null || ReferenceEquals(active, retained)), "cinematic/registry identity at " + e);
            }
        }
        for (int i=0; i<5; i++) RegistryBatch(row);
        Snap(2601, row.Type, hp);
        var actor = ById(2601)!;
        Mob scene = sister ? lighthouse.servanteSurvival : kind == typeof(Dooku) ? intro.boss : transition.boss;
        Require(ReferenceEquals(scene, actor) && (sister || ReferenceEquals(level.boss, actor)) && actor.life == hp &&
            constructorTiers.Count == 1 && constructorTiers[actor] == (attack, life) && initializations == 1 &&
            actor.visible == hostVisible && actor.isOutOfGame && !actor.isOnScreen, "wrong actor, render state, HP or tiers");
        if (actor is DookuBeast beastForm) Require(ReferenceEquals(((DookuManager)manager).dookuBeast, beastForm), "wrong beast manager slot");
        if (sister) Require(ReferenceEquals(((AmazonManager)manager).amazonSurvival, actor), "wrong Calliope manager slot");
        Console.WriteLine($"CELL\t{kind.Name}\t{order}\t{(join?"manifest":"registry")}\t{attack}\t{life}\t{hostVisible}\t{actor.visible}\t{actor.life}\t{initializations}\tcanonical");
        if (order is "OPNH" or "ONPH" && !join && attack == 27 && hostVisible)
            Console.WriteLine($"REPLAY {kind.Name} order={order} nativeFactories={constructorTiers.Count} inits={initializations} host=scene=levelOrManager graphics=ready hp={hp} visible={actor.visible} rosters=5 constructor={attack}/{life}");
    }

    static void WideSchedule(bool giant, string order, bool ownerFirst)
    {
        BeginMode("existing client");
        constructorTiers.Clear();
        var kinds = giant ? new[]{typeof(Hand),typeof(Hand),typeof(Eye),typeof(SecondaryHand),typeof(SecondaryHand)} : Enumerable.Repeat(Tt,5).ToArray();
        Mob body = giant ? Actor<Giant>() : Actor<Beholder>();
        AuthorizeBody(body);
        body.initDone = ownerFirst;
        var shells = giant ? GiantShells((Giant)body,kinds) : Array.Empty<Mob>();
        var hp = new[]{89,24,64,33,45};
        var rows = kinds.Select((t,i) => HostEntry(2700+i,t,Sig(t)) with { BossSlot=giant?Side(kinds,i):1, Activation=new(27,25,true) }).ToArray();
        foreach(char ch in order) RegistryBatch(rows[ch-'0']);
        if (!ownerFirst)
        {
            Require(rows.All(r=>ById(r.NetId)==null), "fifth part escaped an unready owner");
            body.initDone = true;
            if (giant) Roster("GiantReady",body); else Roster("OwnerInitialized");
            Roster("OwnerBindingsReady");
            Call("RetryDeferredOwnedReplicas",net);
        }
        for(int i=0;i<5;i++) Snap(rows[i].NetId,rows[i].Type,hp[i]);
        for(int i=0;i<5;i++) RegistryBatch(rows);
        var actors = rows.Select(r=>ById(r.NetId)!).ToArray();
        Require(actors.Distinct().Count()==5 && actors.Select((m,i)=>m.visible && m.life==hp[i] && Linked(m,body) &&
            (giant ? m==shells[i] : SweepSkills.Contains(m))).All(b=>b), "five live recipients or native visibility");
        if (!giant) Require(actors.All(m=>constructorTiers[m]==(27,25)),"native wave constructed with another owner's tiers");
        var last=rows[4];
        RegistryBatch(last with { Activation=new(27,25,false) });
        Require(!actors[4].visible && actors.Take(4).All(m=>m.visible), "host hide escaped its slot");
        RegistryBatch(last);
        Require(actors[4].visible, "host reveal lost");
        Terminal(last); Terminal(last);
        Require(onDies==1 && actors[4].onDieDone && actors.Take(4).All(m=>!m.onDieDone), "fifth callback wrong or duplicated");
        Console.WriteLine($"FIVE\t{(giant?"Giant":"Beholder")}\t{order}\t{ownerFirst}\t5\t5\t89,24,64,33,45\t1\t4");
        if(order=="43210" && !ownerFirst)
            Console.WriteLine($"REPLAY {(giant?"Giant":"Beholder")} parts=5 visible=5/5 hp=89/24/64/33/45 rosters=5 fifth=hidden,revealed,dead callbacks=1 survivors=4");
    }

    static void CheckNativeRenderState()
    {
        BeginMode("existing client");
        var giant = Actor<Giant>();
        AuthorizeBody(giant);
        Mob[] trio = {Actor<Hand>(),Actor<Hand>(),Actor<Eye>()};
        var hp = new[]{89,24,64};
        var rows = new NetNode.MobRegistryEntry[3];
        for (int i=0;i<3;i++)
        {
            var m = trio[i];
            m._level = null;
            m.__uid = ++nextFixtureUid;
            m.initDone = m.visible = false;
            Call("Hook_Level_registerEntity",(Hook_Level.orig_registerEntity)((_,_)=>{}),level,m);
            m._level = level;
            m.initDone = m.visible = true;
            m.spr = Blank<HSprite>();
            m.spr.alpha = 1;
            m.spr.visible = true;
            // Different local camera states must survive admission independently of host rendering.
            m.isOnScreen = i != 2;
            m.isOutOfGame = i == 2;
            if (m is Hand h) { h.giant=giant; h.right=i==1; if (h.right) giant.rightHand=h; else giant.leftHand=h; }
            if (m is Eye eye) { eye.giant=giant; giant.eye=eye; }
            rows[i]=HostEntry(2501+i,m.GetType(),Sig(m.GetType())) with {BossSlot=m is Hand?i+1:0};
        }
        Bucket(77,trio[0],trio[1]); giant.hands=Buckets[77];
        Roster("GiantReady",giant);
        Require(trio.All(m=>!m.visible && !m.spr.visible),"held rendered slot");
        for(int i=0;i<5;i++) RegistryBatch(rows);
        for(int i=0;i<3;i++) Snap(rows[i].NetId,rows[i].Type,hp[i]);
        Require(trio.Select((m,i)=>ById(rows[i].NetId)==m && m.life==hp[i] && m.visible && m.spr.visible &&
            m.isOnScreen==(i!=2) && m.isOutOfGame==(i==2)).All(x=>x),"native Giant render state");
        var left=rows[0];
        RegistryBatch(left with {Activation=new(27,25,false)});
        Require(!trio[0].visible && !trio[0].spr.visible && trio[1].spr.visible,"published hide did not reach renderer");
        RegistryBatch(left with {Activation=new(27,25,true)});
        Require(trio[0].visible && trio[0].spr.visible,"published reveal did not reach renderer");
        Console.WriteLine("REPLAY Giant registration before visible=true: original hands/eye hp=89/24/64 native entity+sprite visible=3/3 after 5 legacy rosters; local culling preserved, host hide/reveal changed only the left sprite");

        foreach (var kind in new[]{typeof(AmazonSurvival),typeof(Dooku)})
        {
            BeginMode("existing client");
            Entity owner = kind==typeof(Dooku) ? Actor<DookuManager>() : Actor<AmazonManager>();
            Bucket(kind==typeof(Dooku)?DraculaClass:LighthouseClass,owner);
            var m=CinematicFactory(kind,owner,27,25);
            Require(m.spr!=null && m.visible==(kind==typeof(AmazonSurvival)) && m.spr.visible==m.visible,"local cinematic presentation");
            var row=HostEntry(2510,kind,Sig(kind));
            for(int i=0;i<5;i++) RegistryBatch(row);
            Snap(2510,row.Type,71);
            bool expected=kind!=typeof(Dooku);
            Require(ById(2510)==m && m.visible==expected && m.spr.visible==expected && m.life==71,"native hidden form or Calliope sprite");
            Console.WriteLine($"REPLAY {kind.Name} no visibility trailer: original initialized with graphics, entity={m.visible} sprite={m.spr.visible} hp=71 rosters=5");
        }
    }

    public static void ActivationChecks()
    {
        InstallActivationFixture();
        CheckNativeRenderState();
        BeginMode("existing client");
        var giantOwner=Actor<Giant>();
        AuthorizeBody(giantOwner);
        foreach(var kind in new[]{typeof(Hand),typeof(Eye),typeof(SecondaryHand)})
        {
            var row=HostEntry(3100+constructorTiers.Count,kind,Sig(kind)) with {Activation=new(36,32,true)};
            RegistryBatch(row);
            Require(constructorTiers[ById(row.NetId)!]==(36,32),"replacement Giant part used provisional owner tiers");
        }
        Console.WriteLine("REPLAY Giant rebuilt hand, eye and secondary hand with host constructor tiers 36/32 on a provisional body");
        int managed=0, wide=0;
        foreach(var type in new[]{typeof(AmazonSurvival),typeof(Dooku),typeof(DookuBeast)})
            foreach(bool join in new[]{false,true})
                foreach(bool visible in new[]{false,true})
                    foreach(var tiers in new[]{(27,25),(36,32)})
                        foreach(string order in Orders("NOPH"))
                        {
                            try { ManagedSchedule(type,order,join,visible,tiers.Item1,tiers.Item2); }
                            catch(Exception ex) { throw new Exception($"{type.Name} order={order} join={join} visible={visible} tiers={tiers}",ex); }
                            managed++;
                        }
        foreach(bool giant in new[]{false,true})
            foreach(bool ready in new[]{false,true})
                foreach(string order in Orders("01234")) { WideSchedule(giant,order,ready); wide++; }
        Console.WriteLine($"VERIFIED activation model managed={managed} fivePart={wide} total={managed+wide} wrongRecipients=0 failures=0");
        CheckFivePartBoundaries(Orders("01234").ToArray());
    }
}
