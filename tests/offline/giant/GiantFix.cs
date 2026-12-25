using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.tool.atk;
using HaxeProxy.Runtime;
using HashlinkNET.Bytecode;

public static partial class BossReplicaOwnerChecks
{
    static bool intro;
    public static bool InIntro(ref bool __result) { __result=intro; return false; }
    public static bool OpenEye(Eye __instance,bool __0)
    {
        Vm(7888,__instance,__0); opened++; return false;
    }
    public static bool CloseEye(Eye __instance)
    {
        Vm(7889,__instance); return false;
    }
    public static bool EndGiant(Giant __instance)
    {
        if(ReferenceEquals(__instance,ById(38)))
            Call("RunStoryDeath",__instance,(Action)(() => Vm(7840,__instance)));
        else Vm(7840,__instance);
        return false;
    }

    static void InstallGiant()
    {
        InstallLifecycleFixture();
        Fields(typeof(Boss),"ready","bossLevel");
        Fields(typeof(Hand),"superCharges");
        Fields(typeof(HandBase),"curAction","landed","justGotKilled");
        Fields(typeof(Giant),"leftSuperCharges","rightSuperCharges","lastGroundedHand","leftEyePoint","rightEyePoint");
        Fields(typeof(Eye),"poppedOut","right");
        Fields(typeof(dc.Entity),"_targetable");
        Fields(typeof(Collector),"phase");
        Fields(typeof(GardenerBoss),"phase");
        Require(ground.Index==GHAction.Indexes.GH_Grounded,"native enum index");
        Patch(typeof(AttackData).GetConstructor(Type.EmptyTypes)!,nameof(Skip));
        Patch(typeof(Hand),"tryToPreventDeath",nameof(Knock));
        Patch(typeof(SecondaryHand),"tryToPreventDeath",nameof(Knock));
        Patch(typeof(Mob),"getAllAffects",nameof(Skip)); // no other effects on the idle hand
        Patch(typeof(Eye),"popOut",nameof(OpenEye));
        Patch(typeof(Eye),"popIn",nameof(CloseEye));
        Patch(typeof(Giant),"onDie",nameof(EndGiant));
        Patch(typeof(DeadCellsMultiplayerMod.ModEntry),"IsLocalBossIntroCineActive",nameof(InIntro));
        Patch(typeof(Hook_Hand),"add_doSuperCharge",nameof(CaptureCharge));
        Patch(typeof(Hook_Giant),"add_updateSuperCharges",nameof(CaptureSlots));
        // Base loads the same fixture without installing either hook.
        var module=Sync.GetNestedType("GiantHands",Any);
        if(module!=null)
        {
            Method(module,"Install").Invoke(null,null);
            Require(charge!=null && slots!=null,"native increment and slot callbacks installed");
        }
    }

    static Giant Body()
    {
        var g=Actor<Giant>(); g.ready=true; g.bossLevel=1; g.cx=58;
        g.leftEyePoint=Blank<dc.h2d.col.Point>(); g.rightEyePoint=Blank<dc.h2d.col.Point>();
        g.leftHand=Actor<Hand>(); g.rightHand=Actor<Hand>(); g.eye=Actor<Eye>();
        g.eye.giant=g; g.eye.popIn();
        g.rightHand.right=true;
        g.hands=NativeList(new dc.Entity[]{g.leftHand,g.rightHand});
        foreach(var h in new[]{g.leftHand,g.rightHand})
        {
            h.giant=g; h.cx=h.right?65:51; h.curAction=idle; h.visible=h.isOnScreen=true;
        }
        return g;
    }

    static (Giant host,Giant guest) Seats(string mode="fight")
    {
        BeginMode("host");
        Field(typeof(NetNode),"_role").SetValue(net,NetRole.Host);
        Field(typeof(NetNode),"ID").SetValue(net,1);
        var host=Body(); AuthorizeBody(host,38);
        var actors=new Mob[]{host.leftHand,host.rightHand,host.eye};
        var rows=actors.Select((actor,i)=>(NetNode.MobRegistryEntry)Roster("Describe",
            new NetNode.MobRegistryEntry(39+i,Generation,Sig(actor.GetType()),96,144),actor)!).ToArray();
        Require(rows.All(r=>r.BossOwner==38) && rows[0].BossSlot==1 && rows[1].BossSlot==2,"host part ownership");
        var storage=Arrays[host.hands];
        BeginMode(mode);
        Arrays[host.hands]=storage;
        var guest=Body(); Track(guest,38);
        RegistryBatch(rows);
        Require(ById(39)==guest.leftHand && ById(40)==guest.rightHand && ById(41)==guest.eye,"guest part binding");
        return (host,guest);
    }

    static void HP(Hand hand,int life,int max=100)
    {
        int id=hand.right?40:39;
        var wire=Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireBinary")!;
        object?[] encoded={new[]{new NetNode.MobStateSnapshot(id,hand.cx*24,144,1,life,max,"",Sig(typeof(Hand)),"",Generation,++frame)},null};
        Require((bool)Method(wire,"TryBuildMobStatesBinary").Invoke(null,encoded)!,"encode");
        var received=new List<NetNode.MobStateSnapshot>();
        Require((bool)Method(wire,"TryParseMobStatesBase64").Invoke(null,new object[]{
            Convert.ToBase64String((byte[])encoded[1]!),received})! && received.Count==1,"decode");
        Call("ApplyIncomingHostMobStates",(object)received.ToArray());
        Require(hand.life==life && hand.maxLife==max,$"HP {hand.life}/{hand.maxLife} expected {life}/{max}");
    }
    static void TakeDown(Hand h)
    {
        int before=h.life; h.life=0;
        h.tryToPreventDeath(new AttackData(),before);
        Require(h.life==h.maxLife && h.justGotKilled,"#7764 refill and ammo flag");
    }
    static void Recover(Hand h)
    {
        // Expire the grounded timer, then run the native recovery and eye decision.
        Vm(7740,h); h.justGotKilled=false;
    }
    static bool EqualSides(Giant host,Giant guest) =>
        host.leftHand.superCharges==guest.leftHand.superCharges && host.rightHand.superCharges==guest.rightHand.superCharges &&
        guest.leftSuperCharges==guest.leftHand.superCharges && guest.rightSuperCharges==guest.rightHand.superCharges;
    static void Row(string title,Action test)
    {
        delayed.Clear(); peak=0; intro=false;
        try {test(); Flush(); Check(peak<=3,title+" peak="+peak);}
        catch(Exception e) {Check(false,title+" "+e.GetBaseException());}
    }
    static void Cases()
    {
        foreach(bool right in new[]{false,true})
        {
            Row("held knockout "+right,()=>{
                var (a,b)=Seats(); var x=right?a.rightHand:a.leftHand; var y=right?b.rightHand:b.leftHand;
                HP(y,7); Release(x); Release(y); TakeDown(x);
                Require(y.superCharges==1,"held row changed the guest early");
                HP(y,100); HP(y,100);
                Require(EqualSides(a,b) && knocks.GetValueOrDefault(y)==1 && protectedParts.Contains(b.leftHand) &&
                    protectedParts.Contains(b.rightHand) && ReferenceEquals(b.lastGroundedHand,y),"missing or repeated #7866");
                Vm(7827,a,10079); Vm(7827,b,10079);
                Require(a.eye.poppedOut && b.eye.poppedOut && b.eye.right==right,"weakPosition");
                Recover(y); HP(y,100);
                Require(knocks[y]==1 && !protectedParts.Contains(y),"repeated refill after recovery");
            });
            Row("duplicate charge "+right,()=>{
                var (_,b)=Seats(); var y=right?b.rightHand:b.leftHand;
                int s=sounds, r=resets;
                for(int i=0;i<5;i++){Release(y);Flush();}
                Flush();
                Require(y.superCharges==3 && sounds==s+5 && resets==r+5,"saturated execution lost sound/reset");
            });
        }
        Row("both hands and a charge in the same step",()=>{
            var (a,b)=Seats();
            foreach(var h in new[]{a.leftHand,b.leftHand,a.rightHand,b.rightHand}) Release(h);
            HP(b.leftHand,2); HP(b.rightHand,3);
            TakeDown(a.leftHand); HP(b.leftHand,100);
            Release(a.rightHand); Release(b.rightHand);
            TakeDown(a.rightHand); HP(b.rightHand,100);
            Require(EqualSides(a,b) && b.leftHand.superCharges==0 && b.rightHand.superCharges==1,"two independent debits");
        });
        foreach(bool chargeFirst in new[]{true,false}) Row("same hand same step, charge first "+chargeFirst,()=>{
            var (a,b)=Seats(); HP(b.rightHand,3);
            Release(a.rightHand); Release(b.rightHand);
            if(chargeFirst){Release(a.rightHand); Release(b.rightHand);}
            TakeDown(a.rightHand); HP(b.rightHand,100);
            if(!chargeFirst){Release(a.rightHand); Release(b.rightHand);}
            Require(EqualSides(a,b) && b.rightSuperCharges==1,"same hand order");
        });
        Row("secondary charges primary, only secondary falls",()=>{
            var (a,b)=Seats();
            SecondaryHand Part(Giant owner)
            {
                var part=Actor<SecondaryHand>(); part.giant=owner; part.right=true;
                part.cx=65; part.curAction=idle; part.visible=part.isOnScreen=true;
                return part;
            }
            var x=Part(a); var y=Part(b);
            for(int i=0;i<5;i++){ Vm(12052,x,skill,skill); Vm(12052,y,skill,skill); Flush(); }
            Call("ApplyAuthoritativeLifeState",y,5,100);
            x.life=0; x.tryToPreventDeath(new AttackData(),5);
            Call("ApplyAuthoritativeLifeState",y,100,100);
            Flush();
            Require(EqualSides(a,b) && b.rightSuperCharges==3 && y.curAction.Index==GHAction.Indexes.GH_Grounded &&
                knocks[y]==1 && b.lastGroundedHand==null && !b.eye.poppedOut,"secondary must not debit or expose");
        });
        foreach (bool late in new[]{false,true}) Row("guest lethal, confirmation after recovery "+late,()=>{
            var (a,b)=Seats(); HP(b.leftHand,6);
            for(int i=0;i<2;i++){Release(a.leftHand);Release(b.leftHand);}
            TakeDown(b.leftHand); HP(b.leftHand,6);
            if(late) Recover(b.leftHand);
            TakeDown(a.leftHand); HP(b.leftHand,100);
            Require(EqualSides(a,b) && knocks[b.leftHand]==1,"double debit");
        });
        Row("HP prediction and changed max are not knockouts",()=>{
            var (_,b)=Seats(); HP(b.rightHand,100); b.rightHand.life=7; HP(b.rightHand,100);
            HP(b.rightHand,18); HP(b.rightHand,170,170);
            Require(!knocks.ContainsKey(b.rightHand),"spurious knock");
        });
        Row("charge burst queued before spend, then late cue",()=>{
            var (a,b)=Seats();
            for(int i=0;i<3;i++){Release(a.rightHand); Release(b.rightHand);}
            Require(cooldowns[b.rightHand].Frames==30 && delayed.Count>0,"cooldown or delayed paint missing");
            Vm(7869,a.rightHand); Vm(7869,b.rightHand);
            Flush();
            Require(EqualSides(a,b) && b.rightSuperCharges==0,"stale paint restored a charge");
            Release(a.rightHand); Flush();
            Require(!EqualSides(a,b),"held execution already consumed");
            Release(b.rightHand);
            Require(EqualSides(a,b),"late execution");
        });
        Row("late or missing charge, then super reset",()=>{
            var (a,b)=Seats();
            for(int i=0;i<3;i++){Release(a.leftHand); if(i!=1)Release(b.leftHand);}
            Require(!EqualSides(a,b),"fixture secretly supplied a missing cue");
            Vm(7868,a.leftHand); Vm(7868,b.leftHand);
            Require(EqualSides(a,b),"super did not reset");
            Console.WriteLine("LIMIT missing execution indistinguishable until a reset");
        });
        foreach(string mode in new[]{"late join","Continue"}) Row(mode+" at unchanged full HP",()=>{
            var (a,b)=Seats(mode);
            string State()=> (string)Call("BuildHostMobStatePayload",a.leftHand)!;
            string empty=State();
            Release(a.leftHand); Release(a.leftHand); Flush();
            Require(State()==empty && a.leftHand.superCharges==2,"host state now transmits charges, revise test");
            HP(b.leftHand,100);
            Console.WriteLine($"LIMIT {mode} identical hand state for 0 and 2, actual guest={b.leftHand.superCharges}");
            Vm(7868,a.leftHand); Vm(7868,b.leftHand);
            Require(EqualSides(a,b),"post-join spend");
        });
        Row("Continue with invalid previous and requested slot",()=>{
            var (_,b)=Seats("Continue");
            foreach(int n in new[]{int.MinValue,-1,0,1,3,4,int.MaxValue})
            {
                b.rightSuperCharges=4; b.rightHand.superCharges=n;
                Paint(b,true,n,Ref<bool>.Null); Flush();
                Require(b.rightSuperCharges==Math.Clamp(n,0,3) && b.rightHand.superCharges==b.rightSuperCharges,"slot outside atlas");
            }
        });
        Row("late join during open eye",()=>{
            var (_,b)=Seats("late join");
            intro=true; Call("ApplyAuthoritativeAffectState",41,b.eye,"~"); Require(!b.eye.poppedOut,"intro");
            intro=false; Call("ApplyAuthoritativeAffectState",41,b.eye,"~");
            Require(b.eye.poppedOut && b.eye._targetable,"#7885/7886 still reject hits");
            Call("ApplyAuthoritativeAffectState",41,b.eye,"5");
            Require(!b.eye.poppedOut && !b.eye._targetable,"eye did not close");
        });
        foreach(bool right in new[]{false,true}) Row("eye row while the fallen hand lies across, right "+right,()=>{
            var (a,b)=Seats(); var x=right?a.rightHand:a.leftHand; var y=right?b.rightHand:b.leftHand;
            x.cx=y.cx=right?51:65;
            HP(y,7); TakeDown(x); HP(y,100);
            Vm(7827,a,10079);
            Call("ApplyAuthoritativeAffectState",41,b.eye,"~");
            Require(a.eye.poppedOut && b.eye.poppedOut && a.eye.right==!right && b.eye.right==a.eye.right,
                $"socket host={a.eye.right} guest={b.eye.right}");
        });
        foreach(var kind in new[]{typeof(Collector),typeof(GardenerBoss)})
            Row("native phase domain "+kind.Name,()=>{
                var actor=(Mob)Make(kind);
                var phase=kind.GetProperty("phase")!;
                var apply=Method(Sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossStateSync")!,"ApplyBossStateFromPayload");
                // #7710 starts in room 1. A bare Collector snapshot must leave the
                // input of #29186 alone even when it names a valid later room.
                if (actor is Collector) phase.SetValue(actor,1);
                foreach(int n in new[]{1,4,0,-1,int.MaxValue,int.MinValue,5})
                {
                    apply.Invoke(null,new object[]{actor,"bp:"+n});
                    Require((int)phase.GetValue(actor)! ==(actor is Collector || n==1 ? 1 : 4),"unsafe phase "+n);
                }
            });
        foreach(int count in new[]{0,4}) Row("eye lethal, scene, retirement and exit "+count,()=>{
            var (a,b)=Seats(); cells=count; scene=0; int ai=locks, killed=notices;
            int before=exits, decks=floors, rewards=awards, wins=storyWins, audio=jingles, removed=removedBodies, deaths=bossDeaths;
            a.eye.life=0;
            Vm(7880,a.eye,new AttackData(),9d);
            Require(scene==(count==4?13643:13475) && locks==ai+2 && notices==killed+1 && a.eye.life==1 &&
                protectedParts.Contains(a.leftHand) && protectedParts.Contains(a.rightHand),"terminal scene selection");
            Vm(count==4?13762:13586,new Ending(a));
            Require(a.life==0 && a.onDieDone && a.eye.onDieDone && a.leftHand.onDieDone && a.rightHand.onDieDone,"host retirement");
            Die(38,Sig(typeof(Giant)));
            Require(b.onDieDone && b.leftHand.onDieDone && b.rightHand.onDieDone && b.eye.onDieDone &&
                storyWins==wins+2 && jingles==audio+2 && removedBodies==removed+2 && bossDeaths==deaths+2 &&
                exits==before+2 && floors==decks+4 && awards==rewards+2,"terminal callbacks or door");
            Die(38,Sig(typeof(Giant)));
            Require(exits==before+2,"duplicate exit");
        });
    }

    public static void GiantFix(string bytecode,string timers)
    {
        using(var file=File.OpenRead(bytecode)) boot=HlCode.FromStream(file);
        InstallGiant();
        Cases();
        if(!string.IsNullOrEmpty(timers)) Row("giant3 through last sample",()=>Trace(timers));
        BrainCases();
        Console.WriteLine($"GIANTFIX {passed}/{passed+failed} renders={renders} bursts={bursts} sounds={sounds}");
        if(failed!=0) throw new Exception($"{failed} Giant rows failed");
    }
}

public static partial class BossReplicaOwnerChecks
{
    // SC is an observation, never a state field. Match executions using their sign,
    // part and time. Only feed host HP, native attacks and the recorded local hit.
    private sealed record Sample(long Tick,int Frame,int Side,int Life,int Count,string Action,int Change);
    static List<Sample> ReadTrace(string dir,string seat,out int last)
    {
        last=0;
        var list=new List<Sample>();
        int[] hp={0,0}, charges={0,0};
        foreach(string line in File.ReadLines(Path.Combine(dir,"giant3-"+seat+".tsv")))
        {
            string[] p=line.Split(new[]{' ','\t'},StringSplitOptions.RemoveEmptyEntries);
            if(p.Length<5 || !long.TryParse(p[0],out long t) || !int.TryParse(p[1],out int f)) continue;
            last=f;
            if(p[2]!="SC" && p[3]!="39" && p[3]!="40") continue;
            int side=p[2]=="SC" ? (p[4]=="left" ? 0 : 1) : int.Parse(p[3])-39;
            if(p[2]=="M" && seat=="Host" && hp[side]!=int.Parse(p[4]))
                list.Add(new(t,f,side,hp[side]=int.Parse(p[4]),-1,"",0));
            if(p[2]!="SC") continue;
            int n=int.Parse(p[5].Split('=')[1]);
            string action=p[6].Split('=')[1];
            list.Add(new(t,f,side,int.Parse(p[7].Split('=')[1]),n,action,
                action=="GH_Grounded"?2:Math.Sign(n-charges[side])));
            charges[side]=n;
        }
        return list;
    }

    static void Trace(string dir)
    {
        var host=ReadTrace(dir,"Host",out int end);
        var client=ReadTrace(dir,"Client",out int stop);
        var cues=client.Where(e=>e.Change!=0).ToList();
        var (a,b)=Seats();
        Hand[] h={a.leftHand,a.rightHand}, g={b.leftHand,b.rightHand};
        int hp=0, matched=0, wrong=0, tail=0, total=0;
        Console.WriteLine("CHECKPOINT\ttick\thost_frame\tside\taction\thp\thost_left\thost_right\tguest_left\tguest_right");
        foreach(var e in host)
        {
            Hand x=h[e.Side], y=g[e.Side];
            if(e.Count<0)
            {
                if(e.Life>x.maxLife) x.life=x.maxLife=e.Life;
                if(e.Life>x.life)
                {
                    Require(e.Life==x.maxLife && host.Any(s=>s.Frame==e.Frame && s.Side==e.Side && s.Change==2),"unexpected heal");
                    var local=cues.SingleOrDefault(s=>s.Side==e.Side && s.Change==2 && Math.Abs(e.Tick-s.Tick)<2500000);
                    if(local!=null){ TakeDown(y); cues.Remove(local); matched++; }
                    TakeDown(x);
                    Console.WriteLine($"KO host={e.Frame} client={local?.Frame} hp={y.life}->{e.Life}");
                }
                x.life=e.Life;
                HP(y,e.Life,x.maxLife);
                hp++; continue;
            }
            total++;
            if(e.Action!="GH_Grounded" && x.curAction.Index==GHAction.Indexes.GH_Grounded)
            {
                Recover(x);
                if(y.curAction.Index==GHAction.Indexes.GH_Grounded) Recover(y);
            }
            if(Math.Abs(e.Change)==1)
            {
                var cue=cues.SingleOrDefault(s=>s.Side==e.Side && s.Change==e.Change && Math.Abs(s.Tick-e.Tick)<2500000);
                if(cue!=null){cues.Remove(cue); matched++;}
                else {Require(e.Tick>client[^1].Tick && e.Action=="GH_BulletHell","missing execution"); tail++;}
                if(e.Change>0){Release(x);Release(y);}
                else
                {
                    int fn=e.Action switch {"GH_BulletHell"=>7868,"GH_StompHell"=>7869,_=>throw new Exception(e.Action)};
                    Vm(fn,x); Vm(fn,y);
                }
                if(cue?.Count==4 || cue==null)
                    Console.WriteLine($"SC host={e.Frame} client={cue?.Frame} recorded={cue?.Count} replay={x.superCharges}/{y.superCharges} action={e.Action}");
            }
            Console.WriteLine($"CHECKPOINT\t{e.Tick}\t{e.Frame}\t{e.Side}\t{e.Action}\t{e.Life}\t{a.leftSuperCharges}\t{a.rightSuperCharges}\t{b.leftSuperCharges}\t{b.rightSuperCharges}");
            Flush();
            Require(x.superCharges==e.Count && x.life==e.Life,"host trace mismatch "+e.Frame);
            if(!EqualSides(a,b)) wrong++;
        }
        Console.WriteLine($"TRACE SC={total}/{client.Count} HP={hp} paired={matched} tail={tail} clientEnd={stop} hostEnd={end} mismatches={wrong} L/R={b.leftSuperCharges}/{b.rightSuperCharges}");
        Require(total==162 && client.Count==28 && end==38047 && stop==29727 && hp==235 &&
            cues.Count==0 && wrong==0 && tail==1 && knocks[g[0]]==2,"incomplete or divergent replay");
    }
}
