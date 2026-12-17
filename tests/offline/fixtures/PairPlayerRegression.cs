using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using dc.en;
using dc.en.inter;
using dc.pr;
using HarmonyLib;
using TwinCells.Difficulty;
using TwinCells.Pairs;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// Compile beside PairNativeFixture. All storage is private, transport starts are stubbed,
// and the queue test stops at HostDeathLaunchDue, before any menu or native launch.
public static partial class PairNativeFixture
{
    static long nowMs;
    public static long FixtureMs() => nowMs;
    public static long FixtureTicks() => nowMs * Stopwatch.Frequency / 1000;

    // Change the clock reads only inside these methods. Keep real elapsed time for the benchmark.
    public static IEnumerable<CodeInstruction> ClockReads(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.Calls(typeof(Environment).GetProperty("TickCount64").GetMethod))
                op.operand=typeof(PairNativeFixture).GetMethod(nameof(FixtureMs));
            if (op.Calls(typeof(Stopwatch).GetMethod("GetTimestamp")))
                op.operand=typeof(PairNativeFixture).GetMethod(nameof(FixtureTicks));
            yield return op;
        }
    }

    static void Clock(Type owner, params string[] methods)
    {
        foreach (string method in methods)
            Hooks.Patch(owner.GetMethod(method,All),transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(ClockReads)));
    }

    public static void RunPairPlayer(string directory)
    {
        root=directory;
        var errors=new List<string>();
        var log=new SmokeLog();
        Serilog.Log.Logger=new Serilog.LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
        int rows=0;
        void Row(string name, Action body)
        {
            rows++;
            try { body(); Console.WriteLine("PASS "+name); }
            catch(Exception e) { errors.Add(name); Console.WriteLine("FAIL "+name+" "+e.GetBaseException()); }
            finally { PairMode.Leave(); LobbySession.NetRef=null; }
        }
        try
        {
            Install();
            Stub(typeof(LobbySession),"TickSteamFriendLobbyRefresh",nameof(Skip));
            Row("LOOT-O05",()=>ComboStats(log));
            foreach (bool guestFirst in new[]{false,true})
            foreach (int mode in new[]{0,1})
                Row($"LOOT-L05 guestFirst={guestFirst} mode={mode}",()=>LiveRewards(guestFirst,mode,null));
            foreach (string guard in new[]{"game","user","id","world","run","seed","money","cells","item"})
                Row("LOOT-L05 guard="+guard,()=>LiveRewards(false,0,guard));

            Interactions(); // no sockets, capture the product SendRaw output
            Properties(typeof(dc.Entity),"xr yr _targetable destroyed");
            Properties(typeof(Door),"broken locked _closed");
            Stub(typeof(Teleport),"open",nameof(RecordTeleportOpen));
            Stub(typeof(VineLadder),"activate",nameof(CountVine));
            Stub(typeof(Door),"open",nameof(CountDoor));
            Stub(typeof(MobSync),"HasLivingTrackedBoss",nameof(LivingBoss));
            Clock(typeof(InteractionSync),"TryClaimPersistentInteractionApply","BroadcastAuthoritativePersistentInteractions",
                "ShouldRejectRemoteDoorOpen");
            foreach (bool guestFirst in new[]{false,true})
            {
                foreach (bool vine in new[]{true,false})
                    Row($"PLAYER-P09 guestFirst={guestFirst} vine={vine}",()=>Heartbeats(guestFirst,vine));
                Row("PLAYER-P04 bossFirst="+guestFirst,()=>LockedDoor(log,guestFirst));
            }
            InstallDowned();
            foreach (bool host in new[]{false,true})
                Row("PLAYER-O04 host="+host,()=>DownReports(host));
            foreach (bool hostFirst in new[]{false,true})
            foreach (string mode in new[]{"split","same","drag","revive","age"})
                Row("PLAYER-P01 "+mode+" hostFirst="+hostFirst,()=>DoubleDown(hostFirst,mode));
        }
        finally { foreach(var p in Buffers) Marshal.FreeHGlobal(p); }
        Console.WriteLine($"PAIR-PLAYER passed={rows-errors.Count}/{rows} checks={checks}");
        if (errors.Count!=0) throw new Exception(string.Join(", ",errors));
    }

    // One unchanged live profile, two independent stores. Cross the real SAFE windows, including
    // the guest's game-thread confirmation, the host's writer notification and the HEAD transfer.
    static void LiveRewards(bool guestFirst,int mode,string guard)
    {
        string path=Path.Combine(root,Guid.NewGuid().ToString("N"));
        var a=PlayerId.Steam(0x0110000100000000UL+39734273);
        var b=PlayerId.Steam(0x0110000100000000UL+39734274);
        if (mode==1) (a,b)=(b,a);
        var summary=new PairSummary("PrisonCourtyard",17,4,0,false,DateTimeOffset.UnixEpoch.ToString("O"),2,mode);
        var game=nativeGame=Player(5);
        var profile=FixtureProfile(5) with { DeathMoney=31,DeathCells=9,DeathItem="BossBlade" };
        NativeProjection.ApplyProfile(game.user,profile);
        var clean=FixtureProfile(2) with {DeathMoney=0,DeathCells=0,DeathItem=null};
        var own=NativeHero.Capture(a,Player(2)) with { Profile=clean };
        var wire=new Queue<(bool ToHost,string Line)>();
        var spawned=new List<WorldDrop>();
        PairSession host=null, guest=null;
        int captured=0,notify=0;
        PairMode.Request();
        PairExchange End(bool left,PlayerId local)
        {
            var end=new PairExchange(left,new(left,local,p=>new(local,p)),
                p=>left ? host??=new PairSession(new PairStore(Path.Combine(path,"host"),p,TwinCells.Startup.EnvironmentPins.HlbootSha256),true)
                        : guest??=PairMode.Bind(Path.Combine(path,"guest"),p,false),
                line=>wire.Enqueue((!left,line)),_=>{},
                (ask,reply)=>MainThreadPump.EnqueueMainThreadCoalesced("pair:hero",()=>{
                    captured++;
                    reply(PairNativeIO.CaptureConfirmation(ask));
                }),(_,_)=>{},_=>{});
            end.LaunchOptions=()=>new(17,mode,CoopDifficulty.Normal,mode,CoopDifficulty.Normal);
            end.CanStartLoot=_=>true;
            return end;
        }
        using var originalHost=End(true,a);
        using var originalGuest=End(false,b);
        var h=originalHost;
        var g=originalGuest;
        void Order(Action<PairExchange> f) { f(guestFirst?g:h); f(guestFirst?h:g); }
        void Drain()
        {
            for (int i=0;wire.TryDequeue(out var frame);i++)
            {
                if (i>=2000) throw new Exception("PAIR did not quiesce");
                (frame.ToHost?h:g).Receive(frame.Line);
            }
        }
        Order(x=>x.Start()); Drain();
        using var lease=host;
        h.Play(false); Drain();
        if (!h.Playing || !g.Playing || !PairNativeIO.Ready(game,game.hero)) throw new Exception("launch agreement");
        host.RewardsChanged=()=>Interlocked.Exchange(ref notify,1);
        for (int n=1;n<=3;n++)
        {
            if (mode==1)
            {
                var cut=Guid.NewGuid();
                var digest=guest.FreezeHero(cut,17,4,NativeHero.Capture(b,game));
                captured++;
                host.Save([(byte)n],summary,own,loot:new(1,17,100+n),proof:new(cut,digest));
            }
            else host.Save([(byte)n],summary,own);
            h.Refresh(); Drain();
            Order(x=>x.Boundary(true,"door"+n)); Drain();
            if (captured<n) { MainThreadPump.ProcessMainThreadQueue(); Drain(); }
            if (captured!=n || guest.Revision!=host.Revision || h.View.Status!=PairCopy.Ready ||
                g.View.Status!=PairCopy.Ready || Interlocked.Exchange(ref notify,0)!=1) throw new Exception("checkpoint "+n);
            host.DeliverDrops(clean,summary.Level,d=>{
                if (d.Actor!=0) return d.Actor;
                spawned.Add(d);
                return spawned.Count;
            });
            var saved=HeroRecord.Read(guest.Store.Head.Files[b.HeroFile],b);
            if (n==2)
            {
                Check(saved.Tickets==null && saved.Profile.DeathCells==0 && NativeProjection.Profile(game.user)==profile,
                    "reduced HEAD is durable before live guest write");
                switch(guard)
                {
                    case "game": nativeGame=Player(5); nativeGame.user=game.user; break;
                    case "user": game.user=Player(5).user; NativeProjection.ApplyProfile(game.user,profile); break;
                    case "id": game.user.userId++; break;
                    case "world": guest.SetWorld(Guid.NewGuid().ToString("N")); break;
                    case "run": game.data.curRunId++; break;
                    case "seed": game.data.gameSeed++; break;
                    case "money": game.user.deathMoney++; break;
                    case "cells": game.user.deathCells++; break;
                    case "item": game.user.deathItem=Text("NewItem"); break;
                }
            }
            var before=NativeProjection.Profile(game.user);
            MainThreadPump.ProcessMainThreadQueue();
            var live=NativeProjection.Profile(game.user);
            Console.WriteLine($"L05 checkpoint={n} savedCells={saved.Profile.DeathCells} liveCells={live.DeathCells} actors={spawned.Count}");
            if (n==2 && guard!=null) { Check(live==before,"preserved changed "+guard); return; }
            Order(x=>x.Boundary(false)); Drain();
        }
        Check(spawned.Count==3 && spawned.Single(x=>x.Kind==DeathReward.Money).Amount==31 &&
            spawned.Single(x=>x.Kind==DeathReward.Cells).Amount==9 && spawned.Single(x=>x.Kind==DeathReward.Item).Item=="BossBlade" &&
            NativeProjection.Profile(game.user)==(profile with { DeathMoney=0,DeathCells=0,DeathItem=null }),
            "exactly one set of rewards, only death fields reduced");

        // The link is replaced while both session leases survive. Re-advertise the same HEAD,
        // agree on Continue and restore a new game/user from the personal record.
        h.Abandon(); g.Abandon();
        host.PeerDisconnected(); guest.PeerDisconnected();
        using var rejoinedHost=End(true,a);
        using var rejoinedGuest=End(false,b);
        h=rejoinedHost; g=rejoinedGuest;
        Order(x=>x.Start()); Drain(); h.Play(true); Drain();
        Check(h.Playing && g.Playing && host.Revision==guest.Revision,"fresh link agrees to Continue");
        host.DeliverDrops(clean,summary.Level,d=>d.Actor!=0?d.Actor:throw new Exception("reissued on reconnect"));
        guest.BeginContinue();
        var restored=nativeGame=Player(5);
        NativeProjection.ApplyProfile(restored.user,guest.LoadingHero().Profile);
        PairNativeDrops.Loaded(guest,null);
        int projected=-1;
        guest.RestoreLocal(17,4,(_,_)=>{},v=>projected=v);
        Check(projected==(mode==1?103:-1),"Continue projects only the saved shared bank");
        PairNativeDrops.Ready(restored,restored.hero);
        MainThreadPump.ProcessMainThreadQueue();
        Check(NativeProjection.Profile(restored.user)==NativeProjection.Profile(game.user),"reconnect and Continue use reduced HEAD");
        NativeProjection.ApplyProfile(restored.user,profile);
        var next=NativeHero.Capture(b,restored);
        Check(next.Tickets!=null && spawned.All(x=>x.Ticket!=next.Tickets.Get(x.Kind)),
            "identical reward on next death has fresh tickets");
    }

    static int vines,doorOpens;
    static bool bossAlive;
    public static bool CountVine() { vines++; return false; }
    public static bool CountDoor() { doorOpens++; return false; }
    public static bool LivingBoss(ref bool __result) { __result=bossAlive; return false; }

    sealed class InteractionSeat
    {
        internal readonly NetNode Net;
        internal readonly Level Floor=FixtureLevel(false);
        internal readonly InteractionSync Sync=new(Blank<ModEntry>());
        internal InteractionSeat(bool host)
        {
            Net=Node(host);
            Field(Net,"ID",host?1:2);
            Field(Sync,"_log",Serilog.Log.Logger);
            RetainRooms(Floor);
        }
        internal void Focus()
        {
            LobbySession.NetRef=Net;
            ModEntry.me=Blank<Hero>(); ModEntry.me._level=Floor;
            sentInteraction=null;
        }
        internal T Method<T>(string name) where T:Delegate =>
            typeof(InteractionSync).GetMethod(name,All).CreateDelegate<T>(Sync);
        internal void Receive(string line)
        {
            Focus();
            if (line==null || !Net.HandleLine(line,Net.IsHost?2:1,out _)) throw new Exception("missing interaction");
            if (Net.TryConsumeInterDoorEvents(out var d))
                try { Sync.ApplyRemoteDoorEvents(d); } finally { NetNode.ReleaseConsumedList(d); }
            if (Net.TryConsumeInterVineLadderEvents(out var v))
                try { Method<Action<List<InterVineLadderEvent>>>("ApplyRemoteVineLadderEvents")(v); }
                finally { NetNode.ReleaseConsumedList(v); }
            if (Net.TryConsumeInterTeleportEvents(out var t))
                try { Method<Action<List<InterTeleportEvent>>>("ApplyRemoteTeleportEvents")(t); }
                finally { NetNode.ReleaseConsumedList(t); }
        }
    }

    static void Heartbeats(bool guestFirst,bool vine)
    {
        var host=new InteractionSeat(true);
        var guest=new InteractionSeat(false);
        vines=teleportOpens=0;
        int Count()=>vine?vines:teleportOpens;
        dc.Entity Add(InteractionSeat seat)=>vine?AtFixture<VineLadder>(seat.Floor):AtFixture<Teleport>(seat.Floor);
        var source=Add(host);
        var target=Add(guest);
        void Activate(InteractionSeat seat,dc.Entity e)
        {
            seat.Focus();
            if (vine) seat.Method<Hook_VineLadder.hook_activate>("Hook_VineLadder_activate")(_=>{},(VineLadder)e);
            else seat.Method<Hook_Teleport.hook_open>("Hook_Teleport_open")(_=>{},(Teleport)e);
        }
        nowMs=10000;
        if (guestFirst)
        {
            Activate(guest,target);
            host.Receive(sentInteraction);
            if (Count()!=1) throw new Exception("guest request missed");
            vines=teleportOpens=0;
        }
        // Native activation calls the host hook, including when a guest originated it.
        Activate(host,source);
        if (!guestFirst) guest.Receive(sentInteraction); // the other order misses the first event
        var beat=host.Method<Action<NetNode>>("BroadcastAuthoritativePersistentInteractions");
        string line=null;
        for (int i=0;i<=10;i++,nowMs+=2000)
        {
            host.Focus(); beat(host.Net);
            guest.Receive(line=sentInteraction);
        }
        int steady=Count();
        nowMs+=999; guest.Receive(line);
        int near=Count();
        nowMs+=3000; guest.Receive(line);
        int gap=Count();
        guest.Method<Action>("ClearPersistentInteractionStateForLevel")();
        guest.Receive(line);
        Console.WriteLine($"P09 vine={vine} steady={steady} gap2999={near} gap3000={gap} reset={Count()}");
        Check(steady==1 && near==1 && gap==2 && Count()==3,"20 s latch, sliding gap and level reset");
    }

    static void LockedDoor(SmokeLog log,bool bossFirst)
    {
        var host=new InteractionSeat(true);
        var guest=new InteractionSeat(false);
        var door=AtFixture<Door>(guest.Floor);
        door.cx=20; door.cy=12; door.locked=true; door._closed=true;
        nowMs=10000; doorOpens=0;
        int offset=log.Lines.Count;
        int Lines()=>log.Lines.Skip(offset).Count(x=>x.Contains("state_open rejected: locked, no boss alive"));
        void Send(string action="state_open")
        {
            host.Focus();
            host.Net.SendInterDoor(1,320,192,action,false,host.Net.AddressInteraction(host.Floor));
            guest.Receive(sentInteraction);
        }
        bossAlive=bossFirst;
        if (bossFirst) Send();
        bossAlive=false;
        Send("open");
        door.broken=true; Send(); door.broken=false;
        if (Lines()!=0 || doorOpens!=0) throw new Exception("unexpected log or unlock");
        // A script can open the door without clearing its lock. Such heartbeats must
        // neither log nor consume the cooldown for a subsequent closed door.
        door._closed=false; Send();
        int steady=Lines();
        door._closed=true;
        Send();
        for (int n=0;n<10;n++) { nowMs+=2000; Send(); }
        int burst=Lines();
        nowMs+=60000; bossAlive=true; Send(); door.locked=false; Send();
        if (Lines()!=burst || doorOpens!=0) throw new Exception("boss seal");
        bossAlive=false; door.locked=true; Send(); door.locked=false; Send();
        int typed=log.Lines.Skip(offset).Count(x=>x.Contains("state_open rejected: locked, no boss alive") &&
            x.Contains("type=\""+door.GetType().Name+"\""));
        Console.WriteLine($"P04 steady={steady} burst={burst} afterCooldown={Lines()} typed={typed} opens={doorOpens}");
        Check(steady==0 && burst==1 && Lines()==2 && typed==2 && doorOpens==1,
            "closed locked state only, door type, throttle, boss and unlock preserved");
    }

    static readonly Queue<string> downLines=new();
    public static bool RecordDownLine(string __0,ref Task __result)
    {
        downLines.Enqueue(__0.TrimEnd());
        __result=Task.CompletedTask;
        return false;
    }

    static void InstallDowned()
    {
        Stub(typeof(DeadBase),"TryGetCorpsePixelPosition",nameof(ReportHead));
        Clock(typeof(ModEntry),"ConsumeRemoteDownedStates","PruneRemoteDownedStates","EnterLocalFakeDeath",
            "HasAliveRemoteTeammate","MaintainLocalFakeDeath","HandleAllPlayersDowned","SendLocalDownedState");
        foreach (var m in new[]{"AbortLocalDiveStateForFakeDeath","ResolveLocalDownedAnchor","StartLocalDeadCine",
            "CaptureAndFreezeLocalHeroPhysics","SnapHeroToDownedPosition","NotifyRemotePlayerDowned",
            "BeginRemoteReviveVisibilityRecovery","DisposeRemoteDownedCine"})
            Stub(typeof(ModEntry),m,nameof(Skip));
        Stub(typeof(Hero),"lockControlsS",nameof(Skip));
        Stub(typeof(Hero),"cancelSkillControlLock",nameof(Skip));
        Stub(typeof(MobSync),"NotifyPlayerCombatStateChanged",nameof(Skip));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PushSystemMessage",nameof(Skip));
        Stub(typeof(NetNode),"SendLineSafe",nameof(RecordDownLine));
        Stub(typeof(LobbySession),"BeginHostWorld",nameof(FixtureTrue));
        LaunchRole(NetRole.Host);
        RunLaunchCoordinator.CreateOrReuseHostDescriptor(777,1,LiveKind,"PrisonStart",null,0,0,0,1,
            coopDifficulty:2,coopMode:0);
    }

    sealed class DownSeat
    {
        internal readonly NetNode Net;
        readonly ModEntry entry=Blank<ModEntry>();
        readonly Action<NetNode> prune,maintain;
        internal DownSeat(bool host,string map)
        {
            Net=Node(host); Field(Net,"ID",host?1:2);
            entry.game=Player(2); LinkWorld(entry.game); entry.game.curLevel.map.id=Text(map);
            Field(entry,"_netRole",host?NetRole.Host:NetRole.Client);
            foreach (var name in new[]{"_remoteDowned","_scratchRemoteActiveIds","_scratchStaleRemoteIds",
                "_remoteReviveVisibilityGraceUntilTicks","_downedAnnouncements"})
            {
                var field=typeof(ModEntry).GetField(name,All);
                field.SetValue(entry,Activator.CreateInstance(field.FieldType));
            }
            prune=typeof(ModEntry).GetMethod("PruneRemoteDownedStates",All).CreateDelegate<Action<NetNode>>(entry);
            maintain=typeof(ModEntry).GetMethod("MaintainLocalFakeDeath",All).CreateDelegate<Action<NetNode>>(entry);
        }
        void Focus()
        {
            LobbySession.NetRef=Net;
            typeof(ModEntry).GetProperty("Instance",All).SetValue(null,entry);
            ModEntry.me=entry.game.hero; ModEntry.clientIds[0]=Net.IsHost?2:1;
        }
        internal void Fall()
        {
            Focus();
            typeof(ModEntry).GetMethod("EnterLocalFakeDeath",All).Invoke(entry,new object[]{ModEntry.me,Net});
            if (downLines.Count==0) throw new Exception("missing initial PDOWN");
        }
        internal void Tick()
        {
            Focus();
            entry.ConsumeRemoteDownedStates(Net);
            prune(Net);
            maintain(Net);
        }
        internal bool Shown=>(bool)typeof(ModEntry).GetField("_allDownedGameOverShown",All).GetValue(entry);
        internal bool HasSurvivor()
        {
            Focus();
            return (bool)typeof(ModEntry).GetMethod("HasAliveRemoteTeammate",All).Invoke(entry,new object[]{Net});
        }
    }

    static double headOffset;
    public static bool ReportHead(ref double __0,ref double __1,ref bool __result)
    {
        __0=500+headOffset; __1=300; __result=true; return false;
    }

    static void DownReports(bool host)
    {
        downLines.Clear();
        var net=Node(host);
        int id=host?1:2;
        Field(net,"ID",id);
        LobbySession.NetRef=net;
        var entry=Blank<ModEntry>();
        Field(entry,"_localDownedX",500d); Field(entry,"_localDownedY",300d);
        Field(entry,"_localDownedLevelId","A"); Field(entry,"_localDeadCine",Blank<DeadBase>());
        var send=typeof(ModEntry).GetMethod("SendLocalDownedState",All).CreateDelegate<Action<NetNode,bool,bool>>(entry);
        headOffset=0;
        nowMs=20000;
        send(net,true,true);
        string first=downLines.Dequeue(); // lose this one
        nowMs+=399;
        send(net,true,false);
        Check(downLines.Count==0,"no unchanged body before 400 ms");
        nowMs++;
        send(net,true,false);
        Check(downLines.Count==1 && downLines.Dequeue()==first,"retry the lost body at 400 ms");
        headOffset++;
        send(net,true,false);
        Field(entry,"_localDownedX",501d);
        send(net,true,false);
        Field(entry,"_localDownedLevelId","B");
        send(net,true,false);
        net.ForceNextPosition();
        send(net,true,false);
        send(net,true,false);
        var lines=downLines.ToArray();
        Console.WriteLine($"O04 first={first} updates={string.Join(",",lines)}");
        Check(lines.Length==4 && lines[0]!=first && lines[1]!=lines[0] && lines[2].Contains("|B|") &&
            lines[3]==lines[2],"immediate head, body, level and rebind, then quiet");
    }

    static void DoubleDown(bool hostFirst,string mode)
    {
        downLines.Clear();
        LobbySession._deathRestartCooldownUntil=DateTime.MinValue;
        var host=new DownSeat(true,"PrisonCourtyard");
        var guest=new DownSeat(false,mode=="same"?"PrisonCourtyard":"Challenge");
        var first=hostFirst?host:guest;
        var second=hostFirst?guest:host;
        void Forward()
        {
            while(downLines.TryDequeue(out var line))
            {
                int id=line[6]-'0';
                if (!line.StartsWith("PDOWN|") || !(id==1?guest:host).Net.HandleLine(line,id,out _))
                    throw new Exception("invalid PDOWN");
            }
        }
        nowMs=20000;
        first.Fall(); Forward();
        first.Tick(); second.Tick(); Forward();
        if (mode=="age")
        {
            nowMs+=1500;
            bool fresh=second.HasSurvivor();
            nowMs++;
            bool stale=second.HasSurvivor();
            Check(!fresh && stale,"split PDOWN fresh through 1500 ms, stale at 1501 ms");
            return;
        }
        // A dragged partner stops sending on exit, with no UP. The other seat keeps the old observation.
        bool drag=mode=="drag", revive=mode=="revive";
        nowMs+=200;
        second.Fall(); Forward();
        bool before=false;
        for (int t=0;t<=2100;t+=50,nowMs+=50)
        {
            if (revive && t==1350)
            {
                before=host.Shown && !host.Net.HostDeathLaunchDue;
                guest.Net.SendPlayerDownState(false,0,0,"Challenge"); Forward();
            }
            if (!drag || first!=host) host.Tick();
            if ((!drag || first!=guest) && (!revive || t<1350)) guest.Tick();
            Forward();
        }
        Console.WriteLine($"P01 mode={mode} hostFirst={hostFirst} hostQueued={host.Net.HostDeathLaunchDue} hostDown={host.Shown} guestDown={guest.Shown} preRevive={before}");
        Check(!guest.Net.HostDeathLaunchDue && (revive ? before && !host.Shown && !host.Net.HostDeathLaunchDue :
            drag ? !second.Shown && !host.Net.HostDeathLaunchDue :
            host.Net.HostDeathLaunchDue && host.Shown && guest.Shown),"host-only restart and cancellation");
    }

    [DllImport("kernel32.dll")]
    static extern bool GetSystemTimes(out long idle,out long kernel,out long user);

    static bool MeasureStats(Action<long> stats,string state,long now)
    {
        const int n=100000;
        for (int i=0;i<5000;i++) stats(now);
        var samples=new List<double>();
        long bytes=0;
        if (!GetSystemTimes(out var idle,out var kernel,out var user)) throw new Exception("system CPU unavailable");
        long start=Stopwatch.GetTimestamp();
        do
        {
            long baseline=GC.GetAllocatedBytesForCurrentThread();
            long begin=Stopwatch.GetTimestamp();
            for (int i=0;i<n;i++) stats(now);
            double cost=Stopwatch.GetElapsedTime(begin).TotalNanoseconds/n;
            bytes+=GC.GetAllocatedBytesForCurrentThread()-baseline;
            samples.Add(cost);
        } while (samples.Count<9 || Stopwatch.GetElapsedTime(start).TotalMilliseconds<200);
        if (!GetSystemTimes(out var idle2,out var kernel2,out var user2)) throw new Exception("system CPU unavailable");
        double cpu=100.0*(1.0-(idle2-idle)/(double)(kernel2-kernel+user2-user));
        samples.Sort();
        Console.WriteLine(FormattableString.Invariant($"O05 {state} median_ns={samples[samples.Count/2]:F2} B/frame={bytes/(double)(n*samples.Count):F2} system_cpu={cpu:F1}% batches={samples.Count} n={n}"));
        return bytes==0;
    }

    static void ComboStats(SmokeLog log)
    {
        var t=typeof(ComboFixPatch);
        var stats=t.GetMethod("Stats",All).CreateDelegate<Action<long>>();
        void Counter(string name,object value)=>t.GetField(name,All).SetValue(null,value);
        int start=log.Lines.Count;
        bool idle=MeasureStats(stats,"idle",100);
        Counter("_hintsNoStacks",1L); stats(200);
        Check(log.Lines.Count==start,"no first stats for idle or no-stacks alone");
        Counter("_directPassed",141L); Counter("_perStackKnown",true); Counter("_perStack",0.15);
        Counter("_kSeen",42L); Counter("_hintsScaled",31L);
        stats(300);
        const string first="[CoopComboFix] stats replaySkipped=0 bossSkipped=0 kingSkipped=0 ownDirectHits=141 "+
            "perStackSeen=42(k=0.15) hintsScaled=31 hintsNoStacks=1 hintsUnsupported=0 hostTermRemoved=0 "+
            "hostNoStacks=0 unknownK=0 faults=0";
        Check(log.Lines.Skip(start).Single()==first,"first meaningful Combo line");
        Counter("_directPassed",142L);
        bool active=MeasureStats(stats,"active",60299);
        Check(log.Lines.Count==start+1,"suppress through 59999 ms");
        stats(60300);
        string second=first.Replace("ownDirectHits=141","ownDirectHits=142");
        Check(log.Lines.Count==start+2 && log.Lines.Last()==second,"60 s inclusive");
        bool quiet=MeasureStats(stats,"unchanged-after-period",120300);
        Counter("_hintsUnsupported",3L); stats(120301);
        Check(log.Lines.Count==start+3 && log.Lines.Last()==second.Replace("hintsUnsupported=0","hintsUnsupported=3"),
            "change after a quiet period is immediate");
        Counter("_perStack",0.125); stats(1);
        Check(log.Lines.Count==start+4 && log.Lines.Last().Contains("(k=0.125)"),"clock rollback");
        var breaker=(TwinCells.Platform.FaultGate)t.GetField("Breaker",All).GetValue(null);
        for (int i=0;i<8;i++) breaker.Fail();
        stats(60001);
        Check(log.Lines.Count==start+5 && log.Lines.Last().EndsWith("faults=8 OFF"),"disabled stats suffix");
        Check(idle && active && quiet,"zero per-frame Combo allocations");
    }
}
