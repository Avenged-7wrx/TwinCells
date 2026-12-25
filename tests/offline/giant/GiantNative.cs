// Detached HashLink slices. Branch destinations, constants, registers and calls come from
// the pinned game. Cooldown storage, rendering, sound and the scheduler are local endpoints.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.tool.atk;
using dc.hl.types;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using Entity = dc.Entity;

public static partial class BossReplicaOwnerChecks
{
    static HlCode boot = null!;
    static readonly object point = new(), skill = new(), cold = new(), fx = new();
    static readonly object[] points = { point, point, point };
    static readonly Queue<Action> delayed = new();
    static readonly Dictionary<HandBase,int> knocks = new();
    static readonly HashSet<Entity> protectedParts = new();
    static readonly GHAction idle = Blank<GHAction.GH_Idle>(), ground = Blank<GHAction.GH_Grounded>();
    static int sounds, resets, renders, bursts, peak, opened, exits, floors, awards;
    static int cells, scene, notices, locks;
    static int storyWins, jingles, removedBodies, bossDeaths;
    static readonly object doors=new(), bodySprite=new();
    sealed record Ending(Giant Owner);
    static readonly Dictionary<Giant,double> weakX=new();
    static readonly Dictionary<HandBase,int> landedCell=new();
    sealed class Cooldown { public double Frames; public int Key; }
    static readonly Dictionary<HandBase,Cooldown> cooldowns=new();
    static Hook_Hand.hook_doSuperCharge? charge;
    static Hook_Giant.hook_updateSuperCharges? slots;

    public static bool CaptureCharge(Hook_Hand.hook_doSuperCharge __0) { charge = __0; return false; }
    public static bool CaptureSlots(Hook_Giant.hook_updateSuperCharges __0) { slots = __0; return false; }

    static void Paint(Giant g, bool right, int count, Ref<bool> effects)
    {
        Hook_Giant.orig_updateSuperCharges raw = (owner, side, n, play) =>
            Vm(7839, owner, side, n, play.IsNull ? null : (object)play.value);
        if (slots == null) raw(g,right,count,effects);
        else slots(raw,g,right,count,effects);
    }

    static void Release(Hand h)
    {
        Hook_Hand.orig_doSuperCharge raw = (self, _, _) => Vm(7867,self,skill,skill);
        if (charge == null) raw(h,null!,null!);
        else charge(raw,h,null!,null!);
    }

    static void Flush() { while (delayed.TryDequeue(out var callback)) callback(); }

    // #7837 uses the stored value, even in the delayed callback. Zero has a separate empty
    // texture. No unrecognised group, null point, fourth slot or out-of-range frame is accepted.
    static void Draw(Giant g, bool right)
    {
        var ops = boot.GetFunctionById(7837).Opcodes;
        int pc = ops[0].Parameters.ToArray()[1] * (right ? 0 : 1) + 1;
        int n = Slot(g,ops[pc].Parameters.ToArray()[1]);
        var branch = ops[pc+2];
        Require(branch.Kind==HlOpcodeKind.JNotEq && boot.Ints[ops[pc+1].Parameters.ToArray()[1]]==0, "empty branch");
        if (n != 0)
        {
            pc += 3 + branch.Parameters.ToArray()[2];
            string side = right ? "right" : "left";
            foreach (int start in new[]{pc+6, pc+204})
            {
                Require(ops[start].Kind == HlOpcodeKind.GetGlobal && ops[start].Parameters.ToArray()[1] == (right?10082:10084)
                    && ops[start+5].Parameters.ToArray()[1] == 20, "atlas name");
                int value = Slot(g,ops[start+1].Parameters.ToArray()[1]);
                if (value is <1 or >3) throw new Exception($"Unknown frame: {side}ShoulderCharge{value}(0)");
            }
        }
        renders++;
    }

    static int Slot(Giant g, int key) => key switch { 240=>g.leftSuperCharges,241=>g.rightSuperCharges,_=>throw new Exception("slot "+key) };
    static object? Read(object o, int k) => (o,k) switch
    {
        (Hand h,248) => h.superCharges, (HandBase h,222) => h.right, (HandBase h,223) => h.giant,
        (HandBase h,227) => idleTime.GetValueOrDefault(h), (Boss b,227) => b.ready, (Giant,254) => noRush, (Mob,143) => point,
        (HandBase h,228) => h.curAction, (Giant g,233) => g.leftHand, (Giant g,234) => g.rightHand,
        (Giant g,235) => g.hands, (Giant g,236) => g.eye, (Giant g,237) => g.lastGroundedHand,
        (Giant g,240 or 241) => Slot(g,k), (Giant,258 or 260) => fx, (Giant,279 or 280) => points,
        (Giant,255) => bodySprite, (Eye e,223) => e.poppedOut, (Eye e,222) => e.giant,
        (Giant g,290) => g.leftEyePoint, (Giant g,291) => g.rightEyePoint,
        (Giant g,243) => weakX[g], (Giant,292) => 40, (Giant,294) => 76,
        (HandBase h,226) => landedCell[h], (HandBase,140) => fx,
        (dc.h2d.col.Point,0 or 1) => 0d, (Ending end,28) => end.Owner,
        (Cooldown c,1) => c.Frames, (Cooldown c,0) => c.Key, (Scene s,0 or 28 or 29 or 128) => s.Boss,
        (dc.pr.Level,31) => doors, (int global,5) when global is 454 or 427 => fx, (Entity e,91) => e.destroyed,
        _ when ReferenceEquals(o,bodySprite) && k==2 => fx,
        (Entity e,51) => e.life, (Entity e,53) => e.maxLife, (Entity e,25) => e._level,
        (Entity e,26) => e.cx, (Entity e,27) => e.cy, (Entity e,28) => e.xr, (Entity e,29) => e.yr,
        (Entity,48) => 64d, (Entity,20) => cold, (Entity,21) => fx,
        (ArrayObj a,0)=>a.length, (ArrayObj a,1)=>Arrays[a],
        (object[] a,0)=>a.Length, (object[] a,1)=>a,
        (dc.pr.Level,17 or 53 or 62)=>fx, (AttackData,7)=>null,
        _ when ReferenceEquals(o,fx) && k is 17 or 8 or 20 or 163 or 7 or 0 => fx,
        _ when ReferenceEquals(o,noRush) && k==0 => false,
        _ when ReferenceEquals(o,skill) && k==14 => .5,
        _ when ReferenceEquals(o,cold) && k==1 => 60d,
        _ when ReferenceEquals(o,cold) && k is 3 or 0 => cold,
        _=>throw new Exception("missing field "+o.GetType()+"#"+k)
    };

    static void Write(object o, int k, object? v)
    {
        switch(o,k)
        {
            case (Hand h,248): h.superCharges=(int)v!; peak=Math.Max(peak,h.superCharges); break;
            case (Giant g,240): g.leftSuperCharges=(int)v!; break;
            case (Giant g,241): g.rightSuperCharges=(int)v!; break;
            case (Giant g,237): g.lastGroundedHand=(Hand)v!; break;
            case (Giant g,243): weakX[g]=Convert.ToDouble(v); break;
            case (HandBase h,226): landedCell[h]=Convert.ToInt32(v); break;
            case (HandBase h,228): h.curAction=(GHAction)v!; break;
            case (HandBase h,227): idleTime[h]=Convert.ToDouble(v); break;
            case (Boss b,227): b.ready=(bool)v!; break;
            case (HandBase,69): break;
            case (HandBase h,26): h.cx=(int)v!; break;
            case (HandBase h,28): h.xr=(double)v!; break;
            case (Eye e,223): e.poppedOut=(bool)v!; break;
            case (Eye e,226): e.right=(bool)v!; break;
            case (Eye,224 or 225 or 229): break;
            case (Cooldown c,1): c.Frames=(double)v!; break;
            case (_,198) when ReferenceEquals(o,fx): Require(v is null or true,"no damage flag"); break;
            case (HandBase h,229): h.landed=(bool)v!; break;
            case (HandBase h,238): h.justGotKilled=(bool)v!; break;
            case (Entity e,51): e.life=(int)v!; break;
            case (Entity,100): break;
            default: throw new Exception("missing write "+k);
        }
    }

    // Called at the native virtual dispatch, both by the product and the separate host actor.
    public static bool Knock(HandBase __instance, AttackData __0, double __1, ref bool __result)
    {
        Require(__0 != null && __1>0, "#1070 requires an attack and a living target");
        __result=(bool)Vm(__instance is Hand ? 7866 : 12055,__instance,__0,__1)!;
        return false;
    }

    static object? Vm(int id, params object?[] args) => Run(id,0,int.MaxValue,args);
    // The opcodes from..to of one function, for a step inside a long body.
    static object? Run(int id, int from, int to, params object?[] args)
    {
        var ops=boot.GetFunctionById(id).Opcodes;
        object?[] r=new object?[64]; Array.Copy(args,r,args.Length);
        for (int pc=from,steps=0; pc<ops.Length && ++steps<3000; pc++)
        {
            if (pc>to) return null;
            var op=ops[pc]; var a=op.Parameters.ToArray(); int d=a.Length==0?0:a[0];
            int I(int i)=>Convert.ToInt32(r[a[i]]);
            double D(int i)=>Convert.ToDouble(r[a[i]]);
            // The actual visual attack after the reset is left to the game.
            if ((id==7869 && pc==9) || (id==7868 && pc==8)) return null;
            switch(op.Kind.ToString())
            {
                case "Label": break;
                case "NullCheck": Require(r[d]!=null,$"null at #{id}:{pc}"); break;
                case "Null": r[d]=null; break;
                case "Mov": case "Unref": case "ToDyn": case "UnsafeCast": case "SafeCast": r[d]=r[a[1]]; break;
                case "ToSFloat": r[d]=D(1); break;
                case "Int": r[d]=boot.Ints[a[1]]; break;
                case "Float": r[d]=boot.Floats[a[1]]; break;
                case "Bool": r[d]=a[1]!=0; break;
                case "GetThis": r[d]=Read(r[0]!,a[1]); break;
                case "Field": r[d]=Read(r[a[1]]!,a[2]); break;
                case "SetThis": Write(r[0]!,d,r[a[1]]); break;
                case "SetField": Write(r[d]!,a[1],r[a[2]]); break;
                case "GetArray": r[d]=((object[])r[a[1]]!)[I(2)]; break;
                case "Incr": r[d]=I(0)+1; break;
                case "Sub": r[d]=r[a[1]] is int ? (object)(I(1)-I(2)) : D(1)-D(2); break;
                case "Add": r[d]=D(1)+D(2); break;
                case "Mul": r[d]=D(1)*D(2); break;
                case "SDiv": r[d]=D(1)/D(2); break;
                case "JAlways": pc+=d; break;
                case "JEq": if(Equals(r[d],r[a[1]])) pc+=a[2]; break;
                case "JNotEq": if(!Equals(r[d],r[a[1]])) pc+=a[2]; break;
                case "JNull": if(r[d]==null) pc+=a[1]; break;
                case "JNotNull": if(r[d]!=null) pc+=a[1]; break;
                case "JTrue": if((bool)r[d]!) pc+=a[1]; break;
                case "JFalse": if(!(bool)r[d]!) pc+=a[1]; break;
                case "JULt": if((uint)I(0)<(uint)I(1)) pc+=a[2]; break;
                case "JSGte": if(D(0)>=D(1)) pc+=a[2]; break;
                case "JSLt": case "JNotGte": if(D(0)<D(1)) pc+=a[2]; break;
                case "JNotLt": if(!(D(0)<D(1))) pc+=a[2]; break;
                case "GetGlobal": r[d]=a[1] switch {10080=>ground,10545=>idle,_=>a[1]}; break;
                case "EnumIndex": r[d]=(int)((GHAction)r[a[1]]!).Index; break;
                case "Switch": if((uint)I(0)<(uint)a[1]) pc+=a[3+I(0)]; break;
                case "EnumAlloc": r[d]=new object?[5]; break;
                case "SetEnumField": ((object?[])r[d]!)[a[1]]=r[a[2]]; break;
                case "EnumField": r[d]=((object?[])r[a[1]]!)[a[3]]; break;
                case "InstanceClosure": r[d]=(a[1],r[a[2]]); break;
                case "New": r[d]=new object(); break;
                case "CallThis" when a[1]==162: r[d]=Vm(1097,r[0]); break;
                case "CallThis" when a[1]==170: Think((Mob)r[0]!); break;
                case "CallThis" when a[1]==183: r[d]=Vm(7856,r[0]); break;
                case "CallThis" when a[1]==185: Choose((HandBase)r[0]!); break;
                case "CallMethod" when a[1]==179: SetReady((Boss)r[a[3]]!); break;
                case "CallThis" when a[1]==158: ((HandBase)r[0]!).curAction=idle; break;
                case "CallThis" when a[1]==190: Vm(r[0] is Hand?7870:12057,r[0],r[a[3]]); break;
                case "CallThis" when a[1]==182: Vm(7858,r[0]); break;
                case "CallMethod" when id==7770 && a[1]==2: break;
                case "CallMethod" when id==7840 && a[1]==6: removedBodies++; break;
                case "CallThis" when a[1]==66: ((Mob)r[0]!).onDie(); break;
                case "Call0": case "Call1": case "Call2": case "Call3": case "Call4": case "CallN":
                    int z=op.Kind.ToString()=="CallN"?3:2;
                    object A(int n)=>r[a[z+n]]!;
                    switch(a[1])
                    {
                        case 1070: case 7764: r[d]=Vm(a[1],A(0),A(1),A(2)); break;
                        case 340: r[d]=Brain(A(1)) && brains.ContainsKey((Mob)r[0]!); break; // no survival cooldown
                        case 341 when Brain(A(1)): brains.Remove((Mob)r[0]!); break;
                        case 339 when Brain(A(1)): r[d]=brains.GetValueOrDefault((Mob)r[0]!); break;
                        case 1912 when Brain(A(1)): brains[(Mob)r[0]!]=new Cooldown{Frames=(double)A(2),Key=BrainLock}; break;
                        case 339:
                            if(ReferenceEquals(A(0),doors))
                            {
                                Require((int)A(1)==30847,"BossDoor class");
                                r[d]=new object[]{fx};
                            }
                            else
                            {
                                Require((int)A(1)==20971520,"charge cooldown lookup");
                                r[d]=cooldowns.GetValueOrDefault((HandBase)r[0]!);
                            }
                            break;
                        case 6304: r[d]=Math.Floor((double)A(0)); break;
                        case 1912:
                            Require((int)A(1)==20971520,"charge cooldown key");
                            cooldowns[(HandBase)r[0]!]=new Cooldown{Frames=(double)A(2)};
                            break;
                        case 338: case 52: case 61: case 5312: case 5313: case 889: case 3958: case 7761: case 7744: break;
                        case 5973: case 5860: r[d]=fx; break;
                        case 2913: knocks[(HandBase)r[0]!]=knocks.GetValueOrDefault((HandBase)r[0]!)+1; break;
                        case 7739: case 7770: case 7822: case 7823: Vm(a[1],A(0),A(1)); break;
                        case 7855: r[d]=Vm(7855,A(0)); break;
                        case 12045: case 12046: r[d]=100d; break;
                        case 7736: Require((double)A(3)==.5,"secondary movement"); break;
                        case 7797: case 7798: r[d]=100; break;
                        case 7803: case 7815: case 7865: case 860: break;
                        case 758: ((Eye)A(0))._targetable=(bool)A(1); r[d]=A(1); break;
                        case 883: Require((int)A(1)==5,"protection"); protectedParts.Remove((Entity)A(0)); break;
                        case 7740: Vm(7740,A(0)); break;
                        case 1081: Require((int)A(1)==5 && (double)A(2)==99999,"native lock"); protectedParts.Add((Entity)A(0)); break;
                        case 7839: Paint((Giant)A(0),(bool)A(1),(int)A(2),Ref<bool>.Null); break;
                        case 7837: Draw((Giant)A(0),(bool)A(1)); break;
                        case 7838: Require(ReferenceEquals(A(1),point),"invalid slot effect"); bursts++; break;
                        case 1479:
                            var closure=((int fn,object target))A(2);
                            if(closure.fn==29633) delayed.Enqueue(()=>Vm(29633,closure.target));
                            if(closure.fn==30349) delayed.Enqueue(()=>Vm(30349,closure.target));
                            if(closure.fn==7740 && id==12057) Require((double)A(3)==8,"secondary lock");
                            if(closure.fn==7740) resets++;
                            break;
                        case 1512: sounds++; break;
                        case 7888: ((Eye)A(0)).popOut((bool)A(1)); break;
                        case 7889: ((Eye)A(0)).popIn(); break;
                        case 1100: Require((double)A(1)==99999,"hand lock"); locks++; Vm(1100,A(0),A(1)); break;
                        case 1097: case 4443: case 7745: case 7746: r[d]=Vm(a[1],A(0)); break;
                        case 1101: Vm(1101,A(0)); break;
                        case 976: r[d]=1d; break; // 60 frames per second
                        case 4442: BaseReady((Boss)A(0)); break;
                        case 7647: case 7807: case 8700: case 10712: case 11645: case 12279: SetReady((Boss)A(0),a[1]); break;
                        case 7801: Require((int)A(1)==5 && (double)A(2)==99999,"Giant's protection"); protectedParts.Add((Entity)A(0)); break;
                        case 223: r[d]=cells; break;
                        case 5559: case 432: case 625: case 628: r[d]=false; break;
                        case 13643: case 13475: scene=a[1]; break;
                        case 1062: notices++; break;
                        case 846: Vm(846,A(0)); break;
                        case 626: case 627: r[d]=false; break; // story, outside training
                        case 4453: ((Giant)A(0)).onDieDone=true; bossDeaths++; break;
                        case 5749: jingles++; break;
                        case 294: Require((int)A(1)==10091 && (int)A(2)==1,"giantKilled"); storyWins++; break;
                        case 4460: awards++; break;
                        case 7842: case 7843: Require((bool)A(1),"floor off"); floors++; break;
                        case 8873: exits++; break;
                        default: throw new Exception($"call #{a[1]} in #{id}:{pc}");
                    }
                    break;
                case "Ret": return r[d];
                default: throw new Exception($"#{id}:{pc} {op.Kind}");
            }
        }
        throw new Exception("unterminated #"+id);
    }
}
