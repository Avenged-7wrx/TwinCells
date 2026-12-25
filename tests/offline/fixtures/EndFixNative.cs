// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.cine;
using dc.cine.kf;
using dc.cine.queen;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.pr;
using dc.ui;
using dc.libs.misc;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.UI;
using TwinCells.Pairs;
using TwinCells.Modes.SharedLoot;
using static MenuScene;
using ArrayObj = dc.hl.types.ArrayObj;
using Scene = dc.GameCinematic;
using Proc = dc.libs.Process;
using Lobby = DeadCellsMultiplayerMod.LobbySession;

public static partial class EndFixChecks
{
    static HlCode code=null!;
    static readonly dc.Main main=New<dc.Main>();
    static readonly dc.Audio audio=New<dc.Audio>();
    static readonly dc._Main mains=New<dc._Main>();
    static readonly dc._Audio sounds=New<dc._Audio>();
    static readonly ModEntry entry=Blank<ModEntry>();
    static readonly HashSet<string> flags=new();
    static int continuations, updates, disposed, poolDisposals, visits, knight;
    static ArrayObj ArrayOf(params object[] entries)
    {
        var a=New<ArrayObj>();
        Put(a,"items",entries.ToList()); Put(a,"length",entries.Length);
        return a;
    }
    static void Push(ArrayObj a,object x) { Items(a).Add(x); Put(a,"length",Items(a).Count); }
    static bool Pool() { poolDisposals++; return false; }
    static int slowResets;
    static bool CancelSlow(dc.Boot __instance) { RunHL(6126,__instance); return false; }
    static object? removedListener;
    static bool RemoveListener(object __0) { removedListener=__0; return false; }
    static bool Counter(dc.String __0,object __1)
    {
        if (Convert.ToInt32(__1)==1) flags.Add(Words(__0));
        return false;
    }
    static bool Item(dc.String __0,ref bool __result) { __result=flags.Add(Words(__0)); return false; }
    static bool Progress(dc.NpcId __0,ref int? __result) { __result=__0 is dc.NpcId.Knight ? knight : 0; return false; }
    static void NativeSetup()
    {
        Static(typeof(Proc),"Class",roots); Fields(typeof(dc.libs._Process),"ROOTS");
        Static(typeof(dc.Main),"Class",mains); Fields(typeof(dc._Main),"ME"); Put(mains,"ME",main);
        Fields(typeof(dc.Main),"curProcess","loading","isLoading","waitToSave","mask","user");
        Fields(typeof(dc.UserStats),"bossRushData");
        Fields(typeof(dc.tool.bossRush.BossRushData),"newGameMode","unlockCustomMode");
        Fields(typeof(dc.Boot),"speed","delayer");
        Prefix(typeof(dc.Boot).GetMethod("cancelSlowMo"),nameof(CancelSlow),typeof(EndFixChecks));
        Fields(typeof(Loading),"text","w","h","loadingFlow");
        Fields(typeof(Tweenie),"tlist"); Fields(typeof(Tween),"done","onEnd");
        Fields(typeof(SmashCinem),"isEnding");
        Fields(typeof(dc.libs.Delayer),"delays"); Fields(typeof(dc.libs._Delayer.Task),"cb");
        Static(typeof(dc.Audio),"Class",sounds); Fields(typeof(dc._Audio),"ME"); Put(sounds,"ME",audio);
        Fields(typeof(dc.Audio),"keyFrameCineMute");
        Fields(typeof(KeyframesCinematic),"fxPool","mask");
        Fields(typeof(HeroDeathRespawn),"maskFront"); Fields(typeof(PurpleTeleport),"mask");
        Fields(typeof(Credits),"fg"); Fields(typeof(ExitToAdele),"blackScreen"); Fields(typeof(ExitToQueen),"blackScreen");
        foreach(var t in new[]{typeof(KillKingCinem),typeof(KillQueenCinem),typeof(CollectorTransform),
            typeof(SmashCinem),typeof(RevealedCinem),typeof(KillDookuBeastCinem)})
        {
            Fields(t,"endMask");
            if (t.GetProperty("music")!=null) Fields(t,"music");
        }
        Fields(typeof(KillDookuBeastCinem),"sfx");
        Fields(typeof(Game),"twitchVotes","hud","log","ctrap");
        Fields(typeof(HUD),"game"); Fields(typeof(dc.hxd.Window),"eventTargets");
        Fields(typeof(dc.haxe.ds.List),"q"); Fields(typeof(dc.haxe.ds._List.ListNode),"item");
        Prefix(typeof(dc.haxe.ds.List).GetMethod("remove"),nameof(RemoveListener),typeof(EndFixChecks));
        Fields(typeof(dc.tool.ControllerAccess),"onActPressed","parent","manualLock");
        Methods(typeof(dc.tool.ControllerAccess),nameof(Skip),"dispose");
        Methods(typeof(dc.ui.LogManager),nameof(Skip),"clearAll");

        Methods(typeof(dc.libs.Delayer),nameof(Skip),"destroy");
        Methods(typeof(dc.libs.Cooldown),nameof(Skip),"destroy");
        Methods(typeof(Tweenie),nameof(Skip),"destroy");
        Fields(typeof(dc.User),"story","itemMeta","userStats");
        Fields(typeof(dc.UserStats),"biomes","runs");
        Fields(typeof(dc.BiomeStat),"id","reached");
        Fields(typeof(dc.tool.StoryManager),"counters");
        Prefix(typeof(dc.NpcId.Knight).GetConstructors().Single(),nameof(Skip));
        Prefix(typeof(dc.tool.StoryManager).GetMethod("getNpcProgress"),nameof(Progress),typeof(EndFixChecks));
        Prefix(typeof(dc.tool.ItemMetaManager).GetMethod("hasPermanentItem"),nameof(Skip));
        Prefix(typeof(dc.tool.ItemMetaManager).GetMethod("addPermanentItem"),nameof(Item),typeof(EndFixChecks));
        Prefix(typeof(dc.haxe.ds.StringMap).GetMethod("set"),nameof(Counter),typeof(EndFixChecks));
        Prefix(typeof(dc.libs.heaps.ParticlePool).GetMethod("dispose"),nameof(Pool),typeof(EndFixChecks));
        Prefix(typeof(WorldWindows).GetMethod("EndWorld",All),nameof(Skip));
    }
    // A DLL without a handler receives the unmodified native operation. Dispatch by the actual
    // hook signature so the tests also run against the frozen, pre-review DLL.
    static void Dispatch(Delegate orig,params object?[] args)
    {
        var hook=new[]{typeof(WorldScenes),typeof(MultiplayerUI)}.SelectMany(t=>t.GetMethods(All))
            .SingleOrDefault(m=>m.IsStatic && m.GetParameters().FirstOrDefault()?.ParameterType==orig.GetType());
        if (hook==null) orig.DynamicInvoke(args);
        else hook.Invoke(null,new object?[]{orig}.Concat(args).ToArray());
    }
    static void DisposeGame(Game g) => Dispatch((dc.libs.Hook__Process.orig__dispose)(p=>RunHL(623,p)),g);
    static void Resources(Proc p)
    {
        Put(p,"delayer",New<dc.libs.Delayer>()); Put(p,"cd",New<dc.libs.Cooldown>());
        Put(p,"speedMod",1d); Put(p,"tw",New<Tweenie>()); Put(p.tw,"tlist",ArrayOf()); Put(p.tw,"baseFps",60d);
        Put(p,"children",ArrayOf());
    }
    static IEnumerable<string> Names(HlTypeWithObj type)
    {
        if (type.Obj.Super?.Value is HlTypeWithObj parent)
            foreach(var name in Names(parent)) yield return name;
        foreach(var field in type.Obj.Fields) yield return field.Name;
    }
    // Execute the selected paths from the pinned instructions. No game VM. Native field storage
    // is the same proxy bag as the DLL sees. Graphics, subsystem destructors and interpolation
    // are leaves. An unknown instruction or call fails the fixture, it never becomes a no-op.
    static object? RunHL(int id,object self,object? arg=null,int start=0,int stop=int.MaxValue,params object?[] more)
    {
        var fn=code.GetFunctionById(id);
        var r=new object?[fn.LocalVariables.Length];
        r[0]=self; r[1]=arg;
        more.CopyTo(r,2);
        string Field(int reg,int slot)=>fn.LocalVariables[reg].Value is HlTypeWithVirtual v
            ? v.Virtual.Fields[slot].Name : Names((HlTypeWithObj)fn.LocalVariables[reg].Value).ElementAt(slot);
        object? Read(int reg,int slot)
        {
            var name=Field(reg,slot);
            var o=r[reg]!;
            if (id==34529 && name=="t") return o; // language service
            if (o is ArrayObj a && name=="array") return Items(a);
            return Peek(o,name) ?? (name switch
            {
                "destroyed" or "paused" or "done" or "pixelSnap" or "prepareAssets"=>false,
                "curSaveId" or "delay"=>0, "from" or "ln"=>0d, "to"=>1d, "plays"=>1,
                "setter" or "onUpdate" or "onUpdateT" or "chainedEvent" or "interpolate"=>new object(),
                _=>null
            });
        }
        int steps=0;
        for (int pc=start;pc<Math.Min(stop,fn.Opcodes.Length);pc++)
        {
            if (++steps>4000) throw new Exception("HL step limit "+id);
            var op=fn.Opcodes[pc]; var p=op.Parameters.ToArray();
            int a=p.ElementAtOrDefault(0),b=p.ElementAtOrDefault(1),c=p.ElementAtOrDefault(2);
            switch(op.Kind.ToString())
            {
                case "Label": break;
                case "Int": r[a]=code.Ints[b]; break;
                case "Float": r[a]=code.Floats[b]; break;
                case "Bool": r[a]=b!=0; break;
                case "Null": r[a]=null; break;
                case "NullCheck": if (r[a]==null) throw new NullReferenceException($"HL #{id}:{pc}"); break;
                case "GetThis": r[a]=Read(0,b); break;
                case "SetThis": Put(self,Field(0,a),r[b]); break;
                case "GetGlobal": r[a]=b switch {458=>mains,429=>gameClass,454=>sounds,69=>roots,432=>rushClass,_=>b}; break;
                case "Field": r[a]=Read(b,c); break;
                case "SetField": Put(r[a]!,Field(a,b),r[c]); break;
                case "GetArray": r[a]=((List<object>)r[b]!)[(int)r[c]!]; break;
                case "Type": r[a]=b; break;
                case "SetArray": ((object[])r[a]!)[(int)r[b]!]=r[c]!; break;
                case "Shl": r[a]=(int)r[b]! << (int)r[c]!; break;
                case "SetMem": ((int[])r[a]!)[(int)r[b]!/4]=(int)r[c]!; break;
                case "ToVirtual": r[a]=r[b]; break;
                case "UnsafeCast": case "SafeCast": case "Mov": case "Ref": case "Unref": case "ToDyn": r[a]=r[b]; break;
                case "ToSFloat": r[a]=Convert.ToDouble(r[b]); break;
                case "Mul": r[a]=Convert.ToDouble(r[b])*Convert.ToDouble(r[c]); break;
                case "SDiv": r[a]=Convert.ToDouble(r[b])/Convert.ToDouble(r[c]); break;
                case "Add": r[a]=Convert.ToDouble(r[b])+Convert.ToDouble(r[c]); break;
                case "Sub": r[a]=Convert.ToDouble(r[b])-Convert.ToDouble(r[c]); break;
                case "Incr": r[a]=(int)r[a]!+1; break;
                case "JAlways": pc+=a; break;
                case "JNotNull": if(r[a]!=null) pc+=b; break;
                case "JNull": if(r[a]==null) pc+=b; break;
                case "JTrue": if(r[a] is true) pc+=b; break;
                case "JFalse": if(r[a] is false) pc+=b; break;
                case "JNotEq": if(!Equals(r[a],r[b])) pc+=c; break;
                case "JEq": if(Equals(r[a],r[b])) pc+=c; break;
                case "JULt": if((int)r[a]!<(int)r[b]!) pc+=c; break;
                case "JSLt": if((int)r[a]!<(int)r[b]!) pc+=c; break;
                case "JSGte": case "JNotLt": if(Convert.ToDouble(r[a])>=Convert.ToDouble(r[b])) pc+=c; break;
                case "Ret": return r[a];
                case "New": r[a]=id switch {
                    2884=>New<Tween>(), 3290 when a==15=>New<ControlLabel>(),
                    37559=>New<SaveWindow>(), 34933=>BlankInfo(), _=>new object() }; break;
                case "EnumAlloc": r[a]=new object?[2]; break;
                case "SetEnumField": ((object?[])r[a]!)[b]=r[c]; break;
                case "EnumField": r[a]=((object?[])r[b]!)[p[3]]; break;
                case "StaticClosure": case "InstanceClosure":
                    var target=r[c]!;
                    r[a]=b switch {
                        37557 or 37558 => new Func<bool>(()=>(bool)RunHL(b,target)!),
                        17434 => new HlAction(()=>RunHL(b,target,null,0,33)),
                        37559 => new HlAction(()=>RunHL(b,target,null,46,77)),
                        6276 or 6278 => target, // dynamic number adapters
                        8395 or 8407 or 8410 or 18005 or 18196 or 16947 or 17425 or 18081 =>
                            new Func<double>(()=>Convert.ToDouble(RunHL(b,target))),
                        8396 or 8408 or 8411 or 18006 or 18197 or 16948 or 17426 or 18082 =>
                            new Action<double>(x=>RunHL(b,target,x)),
                        8398 => new HlAction(()=>RunHL(b,target,null,0,19)), // through curProcess installation
                        34306 => new Action<Game>(world=>RunHL(b,target,world)),
                        _ => new HlAction(()=>RunHL(b,target))
                    }; break;
                case "CallClosure":
                    if (r[b] is HlAction cb) cb();
                    else if (r[b] is Action<Game> after) after((Game)r[p[3]]!);
                    else if (r[b] is Func<bool> test) r[a]=test();
                    else if (r[b] is HlFunc<Proc> factory) r[a]=factory();
                    else if (r[b] is Func<double> read) r[a]=read();
                    else if (r[b] is Action<double> write) write((double)r[p[3]]!);
                    else if(c==1) r[a]=r[p[3]]; // linear interpolation
                    break;
                case "CallMethod":
                    if (b==17 && id is 3290 or 34515 or 34525) ((dc.h2d.Flow)r[p[3]]!).reflow();
                    else if (b==1) { if(self is Game) updates++; }
                    else if (b==4 && self is Game g)
                        Call(typeof(ModEntry),"Hook_Game_onDispose",entry,(Hook_Game.orig_onDispose)(world=>{
                            disposed++; RunHL(677,world);
                        }),g);
                    else throw new Exception($"unexpected virtual call {id}:{pc}");
                    break;
                case "Call0": case "Call1": case "Call2": case "Call3": case "Call4": case "CallN":
                    switch(b)
                    {
                        case 5640: r[a]=((dc.Main)r[c]!).writeSave(); break;
                        case 5643 when id==2363:
                            Need(Equals(r[p[3]],2067) && r[p[4]]==null && r[p[5]]==null);
                            Lobby.OnMainLaunchGame((_,_,_,_)=>throw new Exception("local LoadSave"),
                                (dc.Main)r[c]!,New<dc.LaunchMode.LoadSave>(),null,null);
                            break;
                        case 2364: rushCallbacks++; RunHL(b,r[c]!,r[p[3]]); break;
                        case 339 when id==2364: r[a]=ArrayOf(); break; // no keeper on the main map
                        case 664: r[a]=((Game)r[c]!).curCine!=null; break;
                        case 5515: r[a]=RunHL(b,r[c]!,r[p[3]]); break;
                        case 5520: r[a]=true; break; // profile has seen enough bosses
                        case 5999: r[a]=new object[(int)r[p[3]]!]; break;
                        case 6000: r[a]=ArrayOf((object[])r[c]!); break;
                        case 6258: r[a]=new int[(int)r[c]!/4]; break;
                        case 44: r[a]=((int[])r[c]!)[0]; break;
                        case 6044: r[a]=r[p[3]]; break;
                        case 3290:
                            RunHL(b,self,r[p[3]],15,63); // native label list and captured conditions
                            RunHL(b,self,null,67,70); break;
                        case 4406:
                            Put(r[p[3]]!,"tfLabel",New<dc.ui.Text>());
                            Put(r[p[3]]!,"action",r[p[4]]); break;
                        case 1378: ((dc.h2d.Object)r[c]!).addChild((dc.h2d.Object)r[p[3]]!); break;
                        case 34933: r[a]=SlotList(); break;
                        case 34528: RunHL(b,r[p[3]]!,self,2,3,null,null,r[p[7]]); break;
                        case 1377 when id==17434: ((ControlLabel)r[c]!).set_visible((bool)r[p[3]]!); break;
                        case 4395: ((ControlLabel)r[c]!).reflow(); break;
                        case 623: DisposeGame((Game)r[c]!); break;
                        case 622: case 620: case 2887: case 2903: case 2902: case 2904: case 2893: case 2901:
                            r[a]=RunHL(b,r[c]!,p.Length>3?r[p[3]]:null); break;
                        case 52: Push((ArrayObj)r[c]!,r[p[3]]!); break;
                        case 61: r[a]=((ArrayObj)r[c]!).remove(r[p[3]]!); break;
                        case 2639: r[a]=dc.hxd.Window.Class.getInstance(); break;
                        case 1476:
                            Need(id==6126 && Equals(r[p[3]],1066)); // Boot's named slowMo reset
                            slowResets++; break;
                        case 2884: r[a]=RunHL(b,r[p[3]]!,r[p[4]],0,int.MaxValue,p.Skip(5).Select(i=>r[i]).ToArray()); break;
                        case 2883: RunHL(b,r[c]!,r[p[3]],0,int.MaxValue,r[p[4]],r[p[5]]); break;
                        case 2888: case 5651: case 5652: break; // interpolation curve / rendering
                        case 1480: nextFrame.Enqueue((HlAction)r[p[4]]!); break;
                        case 10364: continuations++; RunHL(10364,r[c]!,null,48,53); break;
                        case 18014: continuations++; break;
                        case 1473: case 1486: case 2885: case 1483: case 1489: case 603:
                        case 5738: case 5741: case 2612: case 34139: case 640: case 5286: case 2433: case 1377: break;
                        default: throw new Exception($"unexpected call {id}:{pc} -> {b}");
                    }
                    break;
                default: throw new Exception($"unexpected opcode {id}:{pc} {op.Kind}");
            }
        }
        return id==34933 ? r[19] : null;
    }
    static readonly dc.libs._Process roots=New<dc.libs._Process>();
    static readonly Queue<HlAction> nextFrame=new();

    static readonly object rushClass=new();
    static int rushWrites, rushCallbacks;
    static dc.tool.bossRush.BossRushData rushSlot=null!;
    // Snapshot the persisted fields at write time. #5644 reads a fresh User, not the live instance.
    static bool RushWrite(dc.Main __instance,ref bool __result)
    {
        Need(!Lobby.NetRef!.RestartPending && Peek(__instance,"onNextLoad")==null);
        var src=__instance.user.userStats.bossRushData;
        rushSlot=New<dc.tool.bossRush.BossRushData>();
        foreach(var name in new[]{"newGameMode","unlockCustomMode","basementUnlock"})
            Put(rushSlot,name,Peek(src,name));
        Put(rushSlot,"unlockedGameMode",ArrayOf(Items((ArrayObj)Peek(src,"unlockedGameMode")!).Select(x=>{
            var copy=new object(); Put(copy,"unlock",Peek(x,"unlock")); return copy;
        }).ToArray()));
        rushWrites++; __result=true; return false;
    }

    static void RushReturnRows()
    {
        Prefix(typeof(dc.Main).GetMethod("writeSave"),nameof(RushWrite),typeof(EndFixChecks));
        Prefix(typeof(Game).GetMethod("isBossRush"),nameof(Yes),typeof(EndFixChecks));
        Prefix(typeof(TwinCells.Story.ManualStoryRuntime).GetMethod("Barrier",All),nameof(Yes),typeof(EndFixChecks));
        Put(rushClass,"CUSTOM_BR_IDX",4);
        foreach(var (mode,custom) in new[]{(1,false),(3,true),(0,true),(0,false)})
        {
            var n=Node(true); Set(n,"_connectedClientCount",1);
            RunLaunchCoordinator.OnRoleChanged(NetRole.None,NetRole.Host);
            RunLaunchCoordinator.CreateOrReuseHostDescriptor(57,8,"dc.LaunchMode+BossRush","BossRushZone",3,0,0,0,1,2,0);
            World(New<GiantNoise>()); entry.game=game;
            typeof(ModEntry).GetProperty("Instance",All)!.SetValue(null,entry);
            var data=New<dc.tool.bossRush.BossRushData>();
            Put(game.user,"userStats",New<dc.UserStats>()); Put(game.user.userStats,"bossRushData",data);
            Put(main,"user",game.user);
            Put(data,"unlockedGameMode",ArrayOf(Enumerable.Range(0,5).Select(i=>{
                var item=new object(); Put(item,"unlock",i==0); return item;
            }).ToArray()));
            Put(data,"unlockCustomMode",false);
            if(mode!=0) RunHL(5514,data,mode); // chest #9788, including both calls at 139 and 143
            if(custom) RunHL(5514,data,4);
            Put(data,"basementUnlock",ArrayOf(true)); // previously collected statue part
            rushWrites=rushCallbacks=0;
            RunHL(2363,game.curLevel,mode==0 && !custom);
            Need(n.HostDeathLaunchDue && Peek(main,"onNextLoad")!=null && rushWrites>0);
            World(New<LevelTransition>());
            Put(main,"user",game.user); Put(game.user,"game",game);
            Put(game.user,"userStats",New<dc.UserStats>()); Put(game.user.userStats,"bossRushData",rushSlot);
            Put(game.curLevel,"entitiesByClass",New<dc.haxe.ds.IntMap>());
            RunHL(5644,main,null,67); // after initGame. #34306 invokes #2364 exactly once.
            var door=New<dc.en.inter.door.BossRushDoor>(); Put(door,"_level",game.curLevel);
            bool locked=(bool)RunHL(16655,door,mode)!;
            Check(rushCallbacks==1 && Peek(main,"onNextLoad")==null && !locked &&
                rushSlot.newGameMode==null && !rushSlot.unlockCustomMode && (!custom || RunHL(5515,rushSlot,4) is true) &&
                Items((ArrayObj)Peek(rushSlot,"basementUnlock")!)[0] is true && rushWrites==(mode!=0 || custom ? 2 : 1),
                $"FIX1.0 #2363/5644/2364 mode={mode} custom={custom} writes={rushWrites} locked={locked} pending={rushSlot.newGameMode}/{rushSlot.unlockCustomMode}");
        }
    }

    static void Arm(Scene scene)
    {
        World(scene); Resources(main); Put(main,"curProcess",game);
        Put(scene,"endMask",New<dc.h2d.Graphics>());
        Put(scene,"endCb",new HlAction(()=>continuations++));
        continuations=0;
        switch(scene)
        {
            case KillKingCinem s: Dispatch((Hook_KillKingCinem.orig_onEnd)(x=>RunHL(17994,x)),s); break;
            case KillQueenCinem s: Dispatch((Hook_KillQueenCinem.orig_onEnd)(x=>RunHL(18189,x)),s); break;
            case CollectorTransform s: Dispatch((Hook_CollectorTransform.orig_onEnd)(x=>RunHL(16942,x)),s); break;
            case SmashCinem s: Dispatch((Hook_SmashCinem.orig_update)(x=>RunHL(17124,x,null,316,345)),s); break;
            case RevealedCinem s: Dispatch((Hook_RevealedCinem.orig_onEnd)(x=>RunHL(18072,x)),s); break;
        }
        Need(main.tw.tlist.length==1);
    }
    static void Outro(bool host,Scene s,bool leave)
    {
        Node(host); Arm(s);
        int unrelated=0;
        var other=New<Tween>(); Put(other,"speed",0.5); Put(other,"onEnd",new HlAction(()=>unrelated++));
        Push(main.tw.tlist,other);
        void Frames(int count) { while(count-->0) RunHL(620,main,1d); }
        Frames(4); Need(continuations==0);
        if(leave)
        {
            game.destroyed=true;
            WorldScenes.Retire(game);
            Put(gameClass,"ME",null); Put(main,"curProcess",New<TitleScreen>());
        }
        string problem="";
        try { Frames(110); } catch(Exception ex) when(ex.GetBaseException() is NullReferenceException)
        { problem=ex.GetBaseException().Message; }
        Check(continuations==(leave?0:1) && problem=="" && unrelated==1 && main.tw.tlist.length==0,
            $"Main ticks {s.GetType().Name} {(leave?"title":"live")} callbacks={continuations} {problem}");
    }
    static void LoadingHint(Action ping)
    {
        var loading=New<Loading>(); var flow=New<dc.h2d.Flow>(); var label=New<dc.ui.Text>();
        Put(main,"loading",loading); Put(main,"isLoading",true); Put(loading,"loadingFlow",flow);
        Put(loading,"w",1280); Put(loading,"h",720);
        Put(loading,"text",label); Put(label,"text","Loading..."); flow.addChild(label);
        Put(hud,"isHidden",true);
        string Seen()
        {
            string s="";
            Dispatch((Hook_Loading.orig_sync)((l,_)=>{
                s=string.Join(" ",new[]{(dc.h2d.Object)l,flow}.SelectMany(Kids).Where(Visible).Select(x=>Peek(x,"text")));
            }),loading,null);
            return s;
        }
        Check(Seen().Contains("Waiting"),"restart loading sync shows silence without a hero update");
        ping();
        Check(!Seen().Contains("Waiting") && Seen().Contains("Loading..."),"PING restores native loading label");
        Put(hud,"isHidden",false); Put(main,"isLoading",false);
    }
    sealed class Capture : Serilog.Core.ILogEventSink
    {
        public Exception? Error;
        public void Emit(Serilog.Events.LogEvent e) { if(e.Exception!=null) Error=e.Exception; }
    }
    static void Orphan(bool host,int stage,bool attached,bool returned=false,bool failed=false)
    {
        World(New<GiantNoise>());
        var n=Load(host,1000);
        var before=game;
        var orphan=New<Game>(); Resources(orphan); Resources(main);
        Put(roots,"ROOTS",ArrayOf());
        Put(orphan,"twitchVotes",ArrayOf());
        var ctl=New<dc.tool.ControllerAccess>(); Put(ctl,"parent",Controller);
        var log=New<LogManager>();
        var err=new InvalidOperationException("generation",new Exception("real cause"));
        var sink=new Capture();
        var saved=Serilog.Log.Logger;
        Serilog.Log.Logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var type=typeof(Lobby).GetNestedType("PendingClientLoad",All)!;
        HlFunc<Proc> make=()=>{
            Put(gameClass,"ME",orphan);
            if(stage>=1) Put(orphan,"controller",ctl);
            if(stage>=2) Put(orphan,"log",log);
            if(stage>=3) Put(orphan,"hud",New<HUD>());
            if (attached) { Put(orphan,"parent",main); Push(main.children,orphan); }
            if (failed) Lobby.FailNativeRestart(n,"native-new-game");
            if (returned) return orphan;
            throw err;
        };
        var factory=Activator.CreateInstance(type,All,null,new object[]{n,make},null);
        string problem=""; updates=disposed=0;
        try
        {
            if (Call(type,"Create",factory)!=null) problem="installed orphan";
            RunHL(620,main,1d);
            RunHL(622,main.children);
        }
        catch(Exception ex) { problem=ex.GetBaseException().Message; }
        finally { Serilog.Log.Logger=saved; }
        Check(updates==0 && Game.Class.ME==null && main.children.length==0 && problem=="" &&
            !before.destroyed && (stage<2 || log.destroyed) && (stage!=3 || disposed==1),
            $"orphan init={stage} attached={attached} returned={returned} failed={failed} update={updates} #677={disposed} {problem}");
        if(stage==0 && attached) Check(sink.Error==err && err.StackTrace!=null,"factory preserves full exception in log");
    }
    static void BrokenInit(bool host)
    {
        Node(host); World(New<GiantNoise>()); Resources(main);
        var g=New<Game>(); Resources(g); Put(g,"twitchVotes",ArrayOf());
        var listeners=New<dc.haxe.ds.List>();
        var last=New<dc.haxe.ds._List.ListNode>();
        var listener=new HlAction<dc.hxd.Event>(_=>{});
        Put(last,"item",listener); Put(listeners,"q",last);
        var window=dc.hxd.Window.Class.getInstance();
        Put(window,"eventTargets",listeners);
        var error=new Exception("init between ME and controller");
        removedListener=null;
        bool original=false;
        try
        {
            Dispatch((Hook__Game.orig___constructor__)((s,_,_)=>entry.Hook_gameinit(x=>{
                Put(gameClass,"ME",x);
                Put(listeners,"q",New<dc.haxe.ds._List.ListNode>()); // a subsequent UI listener
                throw error;
            },s)),g,game.user,game.data);
        }
        catch(Exception ex) { original=ex.GetBaseException()==error; }
        finally { Put(window,"eventTargets",null); }
        Check(original && Game.Class.ME==null && g.destroyed && g.paused && removedListener==listener,
            "init before attachment rethrows and removes only its own window listener");
    }
    static void Transition(dc.Hook_Main.orig_transition orig,HlFunc<Proc> next) =>
        typeof(Lobby).GetMethod("OnClientLaunchTransition",All)!.CreateDelegate<dc.Hook_Main.hook_transition>()(
            orig,main,null,next,default,null,null!);

    // From #5648's mask fade through #8397, the one-frame delay and #8398.
    static void NativeFade(dc.Main m,int? color,HlFunc<Proc> next,Ref<bool> dispose,double? duration,
        Hashlink.Virtuals.virtual_bossRuneActivated_gameTimeS_level_ data) =>
        RunHL(5648,m,null,21,56,next,null,duration,data);
    static void Frames(int count)
    {
        while(count-->0)
        {
            if(nextFrame.TryDequeue(out var cb)) cb();
            RunHL(620,main,1d);
        }
    }
    static void Door(dc.Hook_Main.orig_fadeIn orig,HlAction next)
    {
        var method=typeof(WorldScenes).GetMethods(All).SingleOrDefault(m=>
            m.GetParameters().FirstOrDefault()?.ParameterType==typeof(dc.Hook_Main.orig_fadeIn));
        if(method==null) orig(main,null,null!,default,next);
        else method.CreateDelegate<dc.Hook_Main.hook_fadeIn>()(orig,main,null,null!,default,next);
    }
    // A Main frame still broadcasts IOnHeroUpdate while the Game is paused. Replay the
    // pinned #5648 -> #2884 -> #2883 mask through #8397 and #8398 on both seats.
    static void RefusedFade(bool host,string cause)
    {
        var n=Node(host); Lobby._inActualRun=false;
        World(New<LevelTransition>()); Resources(main); Put(main,"mask",New<dc.h2d.Bitmap>());
        var mod=Blank<ModEntry>(); mod.game=game; ModEntry._net=n; n.AwaitingReadyHero=true;
        PairMode.Request();
        int starts=0,frames=0;
        titleFade=(m,c,next,d,t,v)=>{ starts++; NativeFade(m,c,next,d,t,v); };
        try
        {
            var pair=PairMode.Bind(System.IO.Directory.CreateTempSubdirectory("endfix-").FullName,
                new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),host);
            // Missing verified decode inside an armed Continue forces the actual native guard.
            bool plain=cause=="plain EXIT", unbound=cause=="unbound";
            if (plain) Lobby.PairReturnToTitle();
            else if (unbound) PairMode.Release(pair);
            else F(typeof(PairSession),"loading").SetValue(pair,Blank<PairRevision>());
            if (cause=="partner") Lobby.PartnerLoadRefused(n);
            if (cause=="InitHook") Call(typeof(PairNativeIO),"InitHook",null,(dc.en.Hook_Hero.orig_init)(_=>{}),game.hero);
            for (int i=0;i<80;i++)
            {
                if (i==(cause=="Ready"?0:3)) game.curCine=null!;
                if (main.curProcess==game && game.curCine==null)
                {
                    frames++;
                    ((ModCore.Events.Interfaces.Game.Hero.IOnHeroUpdate)mod).OnHeroUpdate(1d/60);
                }
                using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
                MainThreadPump.ProcessMainThreadQueue();
                Frames(1);
            }
            Check((plain || unbound ? !pair.NativeLoadFailed && !Lobby.IsInActualRun() : pair.NativeLoadFailed) &&
                frames>=10 && starts==1 && main.curProcess is TitleScreen &&
                nextFrame.Count==0 && !n.AwaitingReadyHero,
                $"{(plain?"FIX1.1":unbound?"FIX1.2":"LAST1")} {cause} updates={frames} fades={starts} title={main.curProcess is TitleScreen}");
        }
        finally
        {
            titleFade=null; nextFrame.Clear(); ModEntry._net=null; PairMode.Leave();
            Lobby.ClearStorageNotice();
        }
    }

    static void MaskRace(bool host,string kind)
    {
        var net=Node(host); World(New<LevelTransition>()); Resources(main);
        Put(main,"mask",New<dc.h2d.Bitmap>());
        int first=0,second=0,door=0;
        bool loading=kind is "restart" or "immediate" or "handoff";
        var launch=F(typeof(Lobby),"_clientNativeLaunch");
        var pending=F(typeof(Lobby),"_pendingClientLoad");
        titleFade=NativeFade;
        try
        {
            if(loading) launch.SetValue(null,net);
            Transition(NativeFade,()=>{first++;return New<TitleScreen>();});
            launch.SetValue(null,null);
            Frames(3);
            var original=(Tween)main.tw.tlist.getDyn(0);
            Need(!original.done && Number(main.mask,"alpha")>0);
            if(kind=="handoff")
            {
                for(int i=0;i<20 && nextFrame.Count==0;i++) Frames(1);
                Need(nextFrame.Count==1 && main.curProcess==null);
                Lobby.ClosingClientWorld=true;
                Lobby.ForceExitToMainMenu();
                Frames(1);
            }
            else
            {
                if(kind=="door")
                    Door((m,_,_,_,cb)=>RunHL(5653,m,null,0,int.MaxValue,null,0.3d,cb),()=>door++);
                else if(loading) RunHL(5654,main,0.3d);
                else Transition(NativeFade,()=>{second++;return New<TitleScreen>();});
                if(kind!="overlap")
                {
                    Need(original.done && first==0 && !game.destroyed);
                    if(kind!="immediate") Frames(30);
                    if(loading)
                    {
                        if(kind=="restart")
                        {
                            Lobby.TickMenu(0);
                            Check(pending.GetValue(null)==null,"A replaced restart releases pending load without exit");
                        }
                        Lobby.ClosingClientWorld=true;
                        Lobby.ForceExitToMainMenu();
                    }
                    else Transition(NativeFade,()=>{second++;return New<TitleScreen>();});
                }
                Frames(32);
            }
            Check(first==0 && main.curProcess is TitleScreen && second==(loading?0:1) &&
                door==(kind=="door"?1:0) && pending.GetValue(null)==null && nextFrame.Count==0,
                $"A mask {kind} door={door} first={first} retry={second} title={main.curProcess is TitleScreen} pending={pending.GetValue(null)!=null}");
        }
        finally
        {
            // Frozen DLL may still own a dead transition. Do not mask the next independent case.
            typeof(WorldScenes).GetField("transition",All)?.SetValue(null,null);
            pending.SetValue(null,null); launch.SetValue(null,null); titleFade=null; nextFrame.Clear();
        }
    }
    static void HeldExit()
    {
        Node(false); var scene=New<LevelTransition>(); World(scene);
        var run=Blank<SharedLootRun>();
        var current=F(typeof(SharedLootRun),"current");
        var field=F(typeof(SharedLootRun),"departure");
        var d=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(field.FieldType);
        F(field.FieldType,"Pair").SetValue(d,Blank<TwinCells.Pairs.PairSession>());
        field.SetValue(run,d);
        current.SetValue(null,run);
        try
        {
            Lobby.ForceExitToMainMenu();
            Check(!title && !game.paused && !scene.destroyed && game.curCine==scene && children.Contains(scene),
                "B held Shared Loot departure stays playable");
            F(field.FieldType,"Released").SetValue(d,true);
            Lobby.ForceExitToMainMenu();
            Check(title && game.paused && scene.destroyed && game.curCine==null && !children.Contains(scene),
                "B released departure retires before title");
        }
        finally { current.SetValue(null,null); }
    }
    static void Countdown()
    {
        Node(false); var scene=New<LevelTransition>(); World(scene);
        Lobby.NetRef=null;
        Lobby.ClosingClientWorld=true;
        var active=F(typeof(Lobby),"_hostDisconnectCountdownActive");
        active.SetValue(null,true);
        int door=0,bars=0;
        try
        {
            Door((_,_,_,_,cb)=>cb(),()=>door++);
            Dispatch((dc.Hook_GameCinematic.orig_hideBars)((s,cb)=>cb()),scene,(HlAction)(()=>bars++));
            Check(door==1 && bars==1,"E countdown door and bars complete");
            active.SetValue(null,false);
            Lobby.ForceExitToMainMenu();
            Check(title && game.paused && scene.destroyed,"E countdown expiry retires scene");
        }
        finally { active.SetValue(null,false); }
    }

    static void LoadedRoot(bool host,int stage)
    {
        Node(host); World(New<GiantNoise>()); Resources(main);
        var g=New<Game>(); Resources(g);
        var list=ArrayOf(main,g); Put(roots,"ROOTS",list);
        Put(g,"twitchVotes",ArrayOf());
        if(stage>=1) Put(g,"controller",New<dc.tool.ControllerAccess>());
        if(stage>=2) Put(g,"log",New<LogManager>());
        if(stage>=3) Put(g,"hud",New<HUD>());
        var err=new Exception("reload init"); bool original=false; disposed=0;
        try { entry.Hook_gameinit(x=>{ Put(gameClass,"ME",x); throw err; },g); }
        catch(Exception ex) { original=ex.GetBaseException()==err; }
        string problem="";
        try { RunHL(622,list); } catch(Exception ex){ problem=ex.GetBaseException().Message; }
        Check(original && list.length==1 && list.getDyn(0)==main && disposed==(stage==3?1:0) &&
            Game.Class.ME==null && problem=="",$"F Continue ROOTS stage={stage} #677={disposed} {problem}");
    }

    static bool ThrowLaunch() => throw new InvalidOperationException("death launch");
    static void DeathFailure(bool solo)
    {
        World(New<GiantNoise>()); var n=Load(true,100);
        if(solo) Set(n,"_connectedClientCount",0);
        n.RestartPreviousWorld=game; n.HostDeathLaunchDue=true;
        F(typeof(Lobby),"_pendingRefusal").SetValue(null,null);
        bool threw=false;
        try { Call(typeof(Lobby),"AdvanceRestart",null,n); }
        catch(TargetInvocationException ex) when(ex.InnerException?.Message=="death launch"){ threw=true; }
        bool failed=n.HostRestartFailure=="native-launch" && !title;
        Call(typeof(Lobby),"AdvanceRestart",null,n);
        Check(!threw && failed && title && Lobby.NetRef==null && F(typeof(Lobby),"_pendingRefusal").GetValue(null)!=null,
            $"G death launch throw solo={solo} title next frame");
    }
    static void StaleConfirmation(bool host)
    {
        Node(host); var scene=New<HeroDeathContinue>(); World(scene); Resources(main);
        Put(main.delayer,"delays",ArrayOf());
        Put(gameClass,"ME",New<Game>());
        int calls=0;
        Dispatch((Hook_HeroDeathContinue.orig_continueGame)(_=>calls++),scene);
        Dispatch((Hook_HeroDeathContinue.orig_endGame)(_=>calls++),scene);
        Check(calls==0,"departed Continue confirmation cannot launch or end a replacement");
    }
    static void ScoreScreen(bool host,bool replaced)
    {
        Node(host); World(New<GiantNoise>()); Resources(main);
        Put(game,"parent",main); Put(main,"curProcess",game);
        var score=New<EndScoreMode>();
        Push(main.children,game); Push(main.children,score);
        if (replaced) Put(gameClass,"ME",New<Game>());
        WorldScenes.Retire(game);
        Check(score.destroyed!=replaced,$"EndScoreMode on Main retires with its own Game replaced={replaced}");
    }
    static void Solo(bool pending)
    {
        World(New<GiantNoise>()); var n=pending?Load(true,1000):Node(true);
        Set(n,"_connectedClientCount",0);
        var err=new InvalidOperationException("solo");
        var type=typeof(Lobby).GetNestedType("PendingClientLoad",All)!;
        HlFunc<Proc> make=()=>throw err;
        var factory=Activator.CreateInstance(type,All,null,new object[]{n,make},null);
        bool original=false;
        try { Call(type,"Create",factory); } catch(TargetInvocationException ex){ original=ex.InnerException==err; }
        Check(original && Lobby.NetRef==n && !title,$"solo host pending={pending} sees original exception");
    }
    static void Fade(bool host,Scene s,bool leave)
    {
        Node(host); World(s); Resources(main); Put(main,"curProcess",game);
        HlAction? later=null;
        int calls=0;
        Put(main,"mask",New<dc.h2d.Bitmap>());
        Door((m,_,_,_,cb)=>RunHL(5653,m,null,0,int.MaxValue,null,0.6d,cb),()=>calls++);
        if(leave) Transition(NativeFade,()=>New<TitleScreen>());
        Frames(45);
        Need(!leave || main.curProcess is TitleScreen);
        Check(calls==(leave?0:1),$"{s.GetType().Name} Main fade leave={leave}");
        Node(host); World(s); Put(main,"curProcess",game);
        Dispatch((dc.Hook_GameCinematic.orig_hideBars)((x,cb)=>later=cb),s,(HlAction)(()=>calls++));
        if(leave) Put(gameClass,"ME",New<Game>());
        later!();
        Check(calls==(leave?0:2),$"{s.GetType().Name} Main bars leave={leave}");
        World(s); Put(main,"curProcess",game);
        Dispatch((dc.Hook_GameCinematic.orig_checkForSpeedrun)((x,cb)=>later=cb),s,(HlAction)(()=>calls++));
        if(leave) Put(gameClass,"ME",New<Game>());
        later!();
        Check(calls==(leave?0:3),$"{s.GetType().Name} speedrun callback leave={leave}");
    }
    static void ContinueDelay(bool host,bool stale)
    {
        Node(host); var scene=New<HeroDeathContinue>(); World(scene); Resources(main); Put(main,"curProcess",game);
        var target=New<Game>(); var level=New<Level>(); Put(target,"curLevel",level);
        Put(level,"game",target); Put(target,"data",New<dc.tool.GameData>());
        var task=New<dc.libs._Delayer.Task>(); var earlier=New<dc.libs._Delayer.Task>();
        Put(main.delayer,"delays",ArrayOf(earlier));
        int calls=0,other=0;
        Put(earlier,"cb",new HlAction(()=>other++));
        HlFunc<Proc>? create=null;
        Dispatch((Hook_HeroDeathContinue.orig_continueGame)(_=>{
            typeof(Lobby).GetMethod("OnClientLaunchTransition",All)!.CreateDelegate<dc.Hook_Main.hook_transition>()(
                (m,c,next,b,d,v)=>create=next,main,null,()=>target,default,null,null!);
            Put(task,"cb",new HlAction(()=>calls++)); Push(main.delayer.delays,task);
        }),scene);
        Need(create!=null && create()==target);
        Put(gameClass,"ME",stale?New<Game>():target); Put(main,"curProcess",Game.Class.ME);
        task.cb(); earlier.cb();
        Check(calls==(stale?0:1) && other==1,$"Continue count only for exact destination stale={stale}");
    }
    static void Story(bool host, Scene scene,bool finished,bool parentFirst)
    {
        Node(host); World(scene); flags.Clear();
        var u=game.user; var stats=New<dc.UserStats>(); var biome=New<dc.BiomeStat>();
        Put(u,"story",New<dc.tool.StoryManager>()); Put(u.story,"counters",New<dc.haxe.ds.StringMap>());
        Put(u,"itemMeta",New<dc.tool.ItemMetaManager>()); Put(u,"userStats",stats);
        Put(stats,"runs",11); Put(stats,"biomes",ArrayOf(biome)); Put(biome,"id","PrisonCourtyard".AsHaxeString());
        Put(biome,"reached",visits);
        children.RemoveAt(1); Put(game.children,"length",2);
        scene.destroyed=finished;
        if(parentFirst)
        {
            game.destroyed=true;
            Dispatch((dc.libs.Hook__Process.orig__dispose)(_=>{
                // #623 marks every remaining sibling before it sweeps the level.
                RunHL(623,game,null,0,19);
            }),game);
        }
        else { Lobby.ClosingClientWorld=true; WorldScenes.Retire(game); }
        string key=scene switch {GiantNoise=>"heardGiantNoise",DLCPUnlock=>"DLCPUnlockCineDone",
            HomunculusAnal=>"TrainingUnlock",_=>"sawGiantDisapeared"};
        bool earned=finished && (scene is not HomunculusAnal || visits>1 && knight==4);
        Check(flags.Contains(key)==earned && !continued && !children.OfType<Scene>().Any(),
            $"{scene.GetType().Name} {(parentFirst?"parent":"forced")} finished={finished} {key} earned={earned}");
    }
    static void NativeRows(bool host)
    {
        if(host) { Solo(false); Solo(true); }
        for(int i=0;i<4;i++) Orphan(host,i,true);
        Orphan(host,0,false);
        Orphan(host,1,true,true);
        Orphan(host,3,true,true,true); // R2. All disposal fields exist, but User.newGame failed while loading the level.
        BrokenInit(host); StaleConfirmation(host);
        for(int i=0;i<4;i++) LoadedRoot(host,i);
        foreach(var kind in new[]{"overlap","door","restart","immediate","handoff"}) MaskRace(host,kind);
        if(!host) { HeldExit(); Countdown(); }
        else
        {
            Prefix(typeof(ModEntry).GetMethod("ResetDownedPlayersForRestart",All),nameof(ThrowLaunch),typeof(EndFixChecks));
            DeathFailure(true); DeathFailure(false);
        }
        ScoreScreen(host,false); ScoreScreen(host,true);
        foreach(bool stale in new[]{true,false})
            foreach(bool live in new[]{true,false})
            {
                Node(host); World(New<BeholderDeath>()); game.destroyed=!live;
                var boot=dc.Boot.Class.ME;
                Put(boot,"speed",.25d); Put(boot,"delayer",New<dc.libs.Delayer>()); slowResets=0;
                if(stale) Put(gameClass,"ME",New<Game>());
                WorldScenes.Retire(game);
                Check(Convert.ToDouble(Peek(boot,"speed"))==(stale ? .25d : 1d) && slowResets==(stale ? 0 : 1),
                    $"Boot speed and named slowMo reset live={live} stale={stale}");
                Put(boot,"speed",1d);
            }
        foreach(bool stale in new[]{true,false})
        {
            Fade(host,New<LevelTransition>(),stale); Fade(host,New<EntranceTeleportation>(),stale);
            ContinueDelay(host,stale);
        }
        foreach (bool leave in new[]{true,false})
            foreach(Scene scene in new Scene[]{New<KillKingCinem>(),New<KillQueenCinem>(),New<CollectorTransform>(),
                New<SmashCinem>(),New<RevealedCinem>()}) Outro(host,scene,leave);
        foreach(var scene in new KeyframesCinematic[]{New<KillQueenCinem>(),New<KillDookuBeastCinem>()})
        {
            Node(host); World(scene); poolDisposals=0;
            Put(scene,"fxPool",New<dc.libs.heaps.ParticlePool>());
            if(scene is KillQueenCinem) RunHL(18185,scene,null,36,41);
            else RunHL(17923,scene,null,44,49);
            Need(audio.keyFrameCineMute);
            Lobby.ClosingClientWorld=true; WorldScenes.Retire(game); WorldScenes.Retire(game);
            RunHL(5737,audio);
            Check(!audio.keyFrameCineMute && scene.fxPool==null && poolDisposals==1,
                scene.GetType().Name+" clears Audio and disposes pool once before next run");
        }
        foreach(Scene scene in new Scene[]{New<PurpleTeleport>(),New<HeroDeathRespawn>()})
        {
            Node(host); World(scene); Lobby.ClosingClientWorld=true;
            var root=New<dc.h2d.Layers>(); var mask=New<dc.h2d.Bitmap>(); root.addChild(mask);
            Put(scene,scene is PurpleTeleport?"mask":"maskFront",mask);
            WorldScenes.Retire(game); Check(!Kids(root).Contains(mask),scene.GetType().Name+" removes full-screen mask");
        }
        foreach (bool live in new[]{true,false})
            foreach(Scene scene in new Scene[]{New<Credits>(),New<ExitToAdele>(),New<ExitToQueen>()})
            {
                Node(host); World(scene); game.destroyed=!live;
                var root=New<dc.h2d.Layers>();
                dc.h2d.Object mask=scene is Credits?New<dc.h2d.Graphics>():New<dc.h2d.Bitmap>();
                root.addChild(mask);
                Put(scene,scene is Credits?"fg":"blackScreen",mask);
                WorldScenes.Retire(game);
                Check(!Kids(root).Contains(mask),$"{scene.GetType().Name} removes Main overlay live={live}");
            }
        visits=2; knight=4;
        foreach(bool parent in new[]{false,true})
            foreach(bool done in new[]{false,true})
                foreach(Scene scene in new Scene[]{New<GiantDisapeared>(),New<GiantEscape>(),New<GiantNoise>(),New<DLCPUnlock>(),New<HomunculusAnal>()})
                    Story(host,scene,done,parent);
        visits=1; Story(host,New<HomunculusAnal>(),true,false);
        visits=2; knight=3; Story(host,New<HomunculusAnal>(),true,false);
    }
}
