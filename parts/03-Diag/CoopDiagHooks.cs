using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Tools;
using HarmonyLib;
using R=CoopDiagRules;
using TwinCells.Diagnostics;using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;using GK=DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing;using KWM=DeadCellsMultiplayerMod.Ghost.KingWeaponsManager;
// CoopDiag (Alpha2 unit U13). Observation only:
//   - heartbeat: a postfix on the base mod's ungated per-frame callback ModEntry.OnFrameUpdate (Priority.Last; the same
//     anchor CoopDialogPresenceFix uses) writes one "[CoopDiag] HB" line every 5 s while a session or run is active
//     (once a minute otherwise): role, frames and hero-tick-ready frames, the longest frame gap, level / sub-level /
//     level identity token / ROOM marker, Game.curCine type, uniqId and age, downed state, age and count of received
//     lines, the DLC install mask (issue 13), the gamepad name and, on boss levels, boss life and targets;
//   - received lines: a prefix on NetNode.TryHandleFastPathLine (every received line of both transports passes it
//     first, on the network thread) stores only a timestamp and a count;
//   - hero tick: a postfix on ModEntry.IsHeroRuntimeReadyForCoop counts the frames in which it answered true;
//   - watchdog: CoopDiagWatchdog (timer thread);
//   - boss trace (host): one "[CoopDiag] BOSS" line per second while a player is downed on a boss level (issue 9);
//   - issue 16 / 15 stopwatches: CoopDiagTimers.
// It writes nothing into the game, the base mod, the settings or the wire.
public static class CoopDiagHooks
{
    static readonly object InstallGate=new();
    static readonly double TickMs=1000.0/Stopwatch.Frequency;
    static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    public static readonly FaultGate FrameGate=new("heartbeat",FaultPolicies.Diag),ReadyGate=new("ready",FaultPolicies.Diag),BossGate=new("boss",FaultPolicies.Diag);
    static volatile bool Published;
    public static bool Ready=>Published;
    public static bool Disabled{get;private set;}
    public static string InitializationError{get;private set;}
    public static string ProxySymbolic{get;private set;}
    public static string ProxyRaw{get;private set;}
    public static int Period{get;private set;}=R.DefaultHeartbeatSeconds;
    public static bool TimingOn{get;private set;}
    public static bool WatchdogOn{get;private set;}
    public static bool BossOn{get;private set;}
    public static readonly List<string> PatchedKeys=new();

    public static void Install()
    {
        lock(InstallGate)
        {
            if(Published)return;
            if(InitializationError!=null)throw new InvalidOperationException("Earlier CoopDiag initialization failed: "+InitializationError);
            if(R.IsOn(Environment.GetEnvironmentVariable(R.DisableSwitch))){Disabled=true;return;}
            Harmony harmony=null;
            try
            {
                CoopDiagPins.Verify(typeof(ModEntry).Assembly,typeof(HaxeProxy.Runtime.HaxeProxyBase).Assembly,
                    Path.Combine(Path.GetDirectoryName(typeof(dc.en.Hero).Assembly.Location),"hlboot.dat"));
                ProxySymbolic="core";ProxyRaw="core";   // M1 PROXYV + D-M1-12: CoopDiagProxyCheck.Validate is deleted (one GameProxy verifier, migration design 1.7); its two fields print the constant core
                CoopDiagSnapshot.Bind();
                Period=R.ParseHeartbeatSeconds(Environment.GetEnvironmentVariable(R.PeriodSetting));
                TimingOn=!R.IsOn(Environment.GetEnvironmentVariable(R.TimingSwitch));
                WatchdogOn=!R.IsOn(Environment.GetEnvironmentVariable(R.WatchdogSwitch));
                BossOn=!R.IsOn(Environment.GetEnvironmentVariable(R.BossSwitch));
                harmony=new Harmony(R.HarmonyId);
                PatchedKeys.Clear();
                Patch(harmony,"frame",HookHub.Method(typeof(ModEntry),nameof(ModEntry.OnFrameUpdate),typeof(double)),post:nameof(AfterFrame),postPriority:Priority.Last);
                Patch(harmony,"rx",HookHub.Method(typeof(NetNode),nameof(NetNode.TryHandleFastPathLine),typeof(string),typeof(int?)),pre:nameof(BeforeRx),prePriority:Priority.First);
                Patch(harmony,"ready",HookHub.Method(typeof(ModEntry),nameof(ModEntry.IsHeroRuntimeReadyForCoop),typeof(dc.pr.Game),typeof(dc.en.Hero)),post:nameof(AfterReady));
                if(TimingOn)
                {
                    var t=typeof(CoopDiagTimers);
                    Patch(harmony,"frameCore",HookHub.Method(typeof(MS),nameof(MS.OnFrameUpdateCore),typeof(double)),t,pre:nameof(CoopDiagTimers.FrameCorePre),fin:nameof(CoopDiagTimers.FrameCoreFinal));
                    Patch(harmony,"dirty",HookHub.Method(typeof(MS),nameof(MS.FlushHostDirtyMobQueue),typeof(NetNode)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.DirtyFinal));
                    Patch(harmony,"bossScan",HookHub.Method(typeof(MS),nameof(MS.ScanHostBossPartDespawns),typeof(NetNode)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.BossScanFinal));
                    Patch(harmony,"registry",HookHub.Method(typeof(MS),nameof(MS.FlushHostMobRegistry),typeof(NetNode)),t,pre:nameof(CoopDiagTimers.RegistryPre),fin:nameof(CoopDiagTimers.RegistryFinal));
                    Patch(harmony,"priority",HookHub.Method(typeof(MS),nameof(MS.FlushHostPriorityResync),typeof(NetNode)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.PriorityFinal));
                    Patch(harmony,"pass",HookHub.Method(typeof(MS),nameof(MS.FlushHostPriorityResyncPass),typeof(NetNode),typeof(bool),typeof(bool),typeof(bool)),t,pre:nameof(CoopDiagTimers.PassPre),fin:nameof(CoopDiagTimers.PassFinal));
                    Patch(harmony,"tombstone",HookHub.Method(typeof(MS),nameof(MS.FlushHostDeathTombstoneResends),typeof(NetNode)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.TombstoneFinal));
                    Patch(harmony,"activation",HookHub.Method(typeof(MS),nameof(MS.RunHostRemotePlayerActivationPass),typeof(NetNode)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.ActivationFinal));
                    Patch(harmony,"slot",HookHub.Method(typeof(ModEntry),nameof(ModEntry.EnsureClientKingSlot),typeof(int)),t,pre:nameof(CoopDiagTimers.SlotPre),fin:nameof(CoopDiagTimers.SlotFinal));
                    Patch(harmony,"create",HookHub.Method(typeof(GhostHero),nameof(GhostHero.CreateGhostKing),typeof(dc.pr.Level),typeof(string)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.CreateFinal));
                    Patch(harmony,"check",HookHub.Dccm("HaxeProxy.Runtime.Internals.Inheritance.InheritanceManager","Check","System.Type,Hashlink.Reflection.Types.HashlinkObjectType,HaxeProxy.Runtime.Internals.Inheritance.CustomHaxeType&"),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.CheckFinal));
                    Patch(harmony,"init",HookHub.Method(typeof(GK),nameof(GK.init),typeof(void)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.InitFinal));
                    Patch(harmony,"initGfx",HookHub.Method(typeof(GK),nameof(GK.initGfx),typeof(void)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.GfxFinal));
                    Patch(harmony,"deps",HookHub.Method(typeof(GK),nameof(GK.EnsureRuntimeDependencies),typeof(void)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.DepsFinal));
                    Patch(harmony,"weapons",HookHub.Ctor(typeof(KWM),typeof(dc.en.Hero),typeof(GK)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.WeaponsFinal));
                    Patch(harmony,"skin",HookHub.Method(typeof(GK),nameof(GK.ApplyRemoteSkin),typeof(string)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.SkinFinal));
                    Patch(harmony,"head",HookHub.Method(typeof(ModEntry),nameof(ModEntry.RecreateClientHead),typeof(int)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.HeadFinal));
                    Patch(harmony,"label",HookHub.Method(typeof(GhostHero),nameof(GhostHero.SetLabel),typeof(dc.Entity),typeof(string)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.LabelFinal));
                    Patch(harmony,"dive",HookHub.Method(typeof(ModEntry),nameof(ModEntry.ApplyCachedRemoteDiveSkillInfoIfAny),typeof(int),typeof(GK)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.DiveFinal));
                    Patch(harmony,"notify",HookHub.Method(typeof(MS),nameof(MS.NotifyPlayerCombatStateChanged),typeof(string)),t,pre:nameof(CoopDiagTimers.TimePre),fin:nameof(CoopDiagTimers.NotifyFinal));
                    CoopDiagTimers.Enabled=true;
                }
                if(WatchdogOn)CoopDiagWatchdog.Start();
                StartTicks=Stopwatch.GetTimestamp();
                Published=true;
            }
            catch(Exception error)
            {
                Stop();InitializationError=error.Message;
                if(harmony!=null)try{HookHub.Unpatch(ModuleId.Diag,harmony);}catch(Exception rollback){InitializationError+="; rollback: "+rollback.Message;}
                throw;
            }
        }
    }
    internal static void Stop()
    {
        Published=false;CoopDiagTimers.Enabled=false;CoopDiagWatchdog.Stop();
    }
    static void Patch(Harmony harmony,string key,MethodBase original,Type owner=null,string pre=null,string post=null,string fin=null,int prePriority=Priority.Normal,int postPriority=Priority.Normal)
    {
        var type=owner??typeof(CoopDiagHooks);   // M1 (D-M1-23 b): the parameter is not assigned (`owner??=` was), a local with one initializer
        // M1 HELPER (D-M1-23 b; gap G-B5-2 of engineering review): the target comes typed from the call site (HookHub.Method,
        // HookHub.Ctor or HookHub.Dccm of the row's type and member) in place of the pin-table lookup CoopDiagPins.Methods[key].
        // M1 HOOK: the local function M (owner.GetMethod(name, Public|NonPublic|Static) ?? throw "Missing patch body " + name;
        // new HarmonyMethod(m){priority=priority}) becomes the HookHub patch designators below: a local function cannot be a
        // D-M1-23 helper; a designator refuses a missing or non-static body too (MissingMemberException) and keeps the
        // priority; "no patch method" stays null (src/Platform/HookHub.cs header).
        // M1 HOOK: harmony.Patch(original, prefix, postfix, finalizer) -> HookHub.Patch(ModuleId.Diag, harmony, ...), same order.
        HookHub.Patch(ModuleId.Diag,harmony,original,prefix:pre==null?null:HookHub.Prefix(type,pre,prePriority),postfix:post==null?null:HookHub.Postfix(type,post,postPriority),finalizer:fin==null?null:HookHub.Finalizer(type,fin,Priority.Normal));
        var info=Harmony.GetPatchInfo(original);
        int Mine(IEnumerable<HarmonyLib.Patch> list)=>list?.Count(p=>p.owner==R.HarmonyId)??0;
        if(info==null||Mine(info.Prefixes)!=(pre==null?0:1)||Mine(info.Postfixes)!=(post==null?0:1)||Mine(info.Finalizers)!=(fin==null?0:1))
            throw new InvalidOperationException("CoopDiag patch not installed exactly once: "+key);
        PatchedKeys.Add(key);
    }

    // ---------------- per-frame state (game thread) ----------------
    static int gameThread;static long StartTicks,frameNo,lastBeatTicks,nextBeatTicks,winFrames,winReady,lastReadyFrame=-1,rxAtLastBeat;
    static double winMaxGap;static bool contentLogged,configLogged;static int lastMask=int.MinValue;static bool lastDirty;
    public static long Heartbeats,Frames,ReadyFramesTotal,StallEnds,BossLines,BossEpisodes;public static double MaxGapMsEver,LastStallGapMs=-1;
    public static CoopDiagBeat LastBeat;
    static long lastRxTicks,rxTotal;
    static bool bossEpisode;static long bossEpisodeStart,bossLast;static int bossEpisodeLines;

    static void AfterFrame(ModEntry __instance)
    {
        if(!Published||FrameGate.Tripped)return;
        try
        {
            int thread=Environment.CurrentManagedThreadId;
            if(gameThread==0){gameThread=thread;CoopDiagTimers.SetGameThread(thread);lastBeatTicks=Stopwatch.GetTimestamp();nextBeatTicks=lastBeatTicks+(long)(Period*(double)Stopwatch.Frequency);}
            else if(thread!=gameThread)return;
            long now=Stopwatch.GetTimestamp();
            CoopDiagWatchdog.Tracker.Frame(now,out long gap,out bool ended);
            bool online=ModEntry._net is { IsAlive:true };
            if(ModEntry.TraceLevelLoads)CoopDiagTimers.CaptureModTime(now);
            var hitch=RuntimeHitchWatch.Frame(now,gap,online);
            if(hitch!=null)CoopDiagLog.Info(hitch);
            if(online)PerfCounters.Tick(now);
            double gapMs=gap*TickMs;
            frameNo++;Frames++;winFrames++;Interlocked.Exchange(ref CoopDiagWatchdog.LastFrameNumber,frameNo);
            if(gapMs>winMaxGap)winMaxGap=gapMs;if(gapMs>MaxGapMsEver)MaxGapMsEver=gapMs;
            if(ended)
            {
                StallEnds++;LastStallGapMs=gapMs;
                CoopDiagLog.Warn(string.Concat(R.Prefix+"STALL ended: frame gap "+R.Sec(gapMs/1000.0)+" s role="+CoopDiagSnapshot.Role+" lvl="+R.Clean(CoopDiagSnapshot.Level,48)+" cine="+R.Clean(CoopDiagSnapshot.CineType,64)," ",LastStep.Tail()));   // M1 BREADCRUMB tail (migration design 2.2 row 3)
            }
            if(frameNo%6==1)
            {
                CoopDiagSnapshot.Sample();
                var info=RuntimeHitchWatch.Session(CoopDiagSnapshot.SessionActive
                    ? CoopDiagSnapshot.Role=="solo" ? (object)__instance : ModEntry._net
                    : null);
                if(info!=null)
                {
                    CoopDiagLog.Info(info);
                    // Only the existing new-session edge, after the last end-init patch transaction.
                    if(online && ModEntry._net is { } owner && ReferenceEquals(owner,LobbySession.NetRef))
                        SessionPrejit.Start(owner);
                }
                CoopDiagWatchdog.LastLevel=CoopDiagSnapshot.Level;CoopDiagWatchdog.LastCine=CoopDiagSnapshot.CineType??"-";CoopDiagWatchdog.LastRole=CoopDiagSnapshot.Role;
                // A session or run just started: do not wait out the idle (one-minute) period.
                long soon=now+(long)(Period*(double)Stopwatch.Frequency);
                if(CoopDiagSnapshot.SessionActive&&nextBeatTicks>soon)nextBeatTicks=soon;
                if(BossOn&&!BossGate.Tripped)BossTick(now);
            }
            if(now>=nextBeatTicks)Beat(now);
            FrameGate.Ok();
        }
        catch(Exception error)
        {
            if(FrameGate.FaultEdge())try{CoopDiagLog.Warn(R.Prefix+"heartbeat switched off after "+((int)FrameGate.Faults).ToString(Inv)+" faults: "+error.GetBaseException().Message);}catch{}
        }
    }
    static void Beat(long now)
    {
        double window=(now-lastBeatTicks)/(double)Stopwatch.Frequency;
        long rx=Interlocked.Read(ref rxTotal),rxLast=Volatile.Read(ref lastRxTicks);
        var b=new CoopDiagBeat{Seq=++Heartbeats,UpSeconds=(now-StartTicks)/(double)Stopwatch.Frequency,WindowSeconds=window,Frames=winFrames,ReadyFrames=winReady,
            MaxGapMs=winMaxGap,RxCount=rx-rxAtLastBeat,RxAgeSeconds=rxLast==0?-1:(now-rxLast)/(double)Stopwatch.Frequency,
            Faults=(int)FrameGate.Faults+(int)ReadyGate.Faults+(int)BossGate.Faults+(int)CoopDiagTimers.Gate.Faults+(int)CoopDiagWatchdog.Gate.Faults};
        CoopDiagSnapshot.Fill(b);
        LastBeat=b;
        CoopDiagLog.Info(TwinCells.Network.ReceiveLog.Heartbeat(R.FormatHeartbeat(b)));
        if(TimingOn){var flush=CoopDiagTimers.TakeFlushWindow(window);if(flush!=null)CoopDiagLog.Info(flush);}
        if(!contentLogged||b.DlcMask!=lastMask||b.DlcDirty!=lastDirty)
        {
            contentLogged=true;lastMask=b.DlcMask;lastDirty=b.DlcDirty;
            CoopDiagLog.Info(CoopDiagSnapshot.ContentLine());
        }
        if(!configLogged&&CoopDiagSnapshot.SessionActive){configLogged=true;CoopDiagLog.Info(CoopDiagSnapshot.ConfigLine(Period,TimingOn,WatchdogOn,BossOn));}
        rxAtLastBeat=rx;winFrames=0;winReady=0;winMaxGap=0;lastBeatTicks=now;
        nextBeatTicks=now+(long)(R.PeriodSeconds(CoopDiagSnapshot.SessionActive,Period)*Stopwatch.Frequency);
    }
    // Issue 9 / 19: while a player is downed on a boss level, the host writes the boss's life, aTarget and nemesis owner
    // and aiLocked once per second (bounded per episode), plus one line when the episode starts and ends.
    static void BossTick(long now)
    {
        try
        {
            bool active=CoopDiagSnapshot.IsHost&&CoopDiagSnapshot.AnyDowned&&CoopDiagSnapshot.OnBossLevel;
            if(active&&!bossEpisode)
            {
                bossEpisode=true;bossEpisodeStart=now;bossLast=0;bossEpisodeLines=0;BossEpisodes++;
                CoopDiagLog.Info(R.Prefix+"BOSS episode start lvl="+R.Clean(CoopDiagSnapshot.Level,48)+" down="+CoopDiagSnapshot.LocalDowned.ToString(Inv)+" rdown="+CoopDiagSnapshot.RemoteDowned.ToString(Inv));
            }
            else if(!active&&bossEpisode)
            {
                bossEpisode=false;
                CoopDiagLog.Info(R.Prefix+"BOSS episode end after "+R.Sec((now-bossEpisodeStart)/(double)Stopwatch.Frequency)+" s lines="+bossEpisodeLines.ToString(Inv)+" boss="+CoopDiagSnapshot.BossSummary(true));
            }
            if(!active)return;
            double since=bossLast==0?double.MaxValue:(now-bossLast)/(double)Stopwatch.Frequency;
            if(!R.ShouldTraceBoss(CoopDiagSnapshot.IsHost,CoopDiagSnapshot.AnyDowned,CoopDiagSnapshot.OnBossLevel,since,bossEpisodeLines))return;
            bossLast=now;bossEpisodeLines++;BossLines++;
            CoopDiagLog.Info(R.Prefix+"BOSS t="+R.Sec((now-bossEpisodeStart)/(double)Stopwatch.Frequency)+" down="+CoopDiagSnapshot.LocalDowned.ToString(Inv)+" rdown="+CoopDiagSnapshot.RemoteDowned.ToString(Inv)
                +" cine="+R.Clean(CoopDiagSnapshot.CineType,64)+" boss="+CoopDiagSnapshot.BossSummary(true));
            BossGate.Ok();
        }
        catch(Exception error)
        {
            if(BossGate.FaultEdge())try{CoopDiagLog.Warn(R.Prefix+"boss trace switched off after "+((int)BossGate.Faults).ToString(Inv)+" faults: "+error.GetBaseException().Message);}catch{}
        }
    }
    // Network thread: a timestamp and a count, nothing else (the line itself is not read).
    static void BeforeRx(){Volatile.Write(ref lastRxTicks,Stopwatch.GetTimestamp());Interlocked.Increment(ref rxTotal);}
    // Frames in which the base mod's hero tick readiness answered true (deduplicated per frame; game thread only).
    static void AfterReady(bool __result)
    {
        if(!__result||!Published||ReadyGate.Tripped)return;
        try
        {
            if(Environment.CurrentManagedThreadId!=gameThread||lastReadyFrame==frameNo)return;
            lastReadyFrame=frameNo;winReady++;ReadyFramesTotal++;
        }
        catch{if(ReadyGate.FaultEdge())try{CoopDiagLog.Warn(R.Prefix+"ready counter switched off");}catch{}}
    }

    // For the test-only probe (CoopDiagProbe reads it by reflection). Values only, no game objects.
    public static Dictionary<string,object> Counters()
    {
        var b=LastBeat;long now=Stopwatch.GetTimestamp();long rxLast=Volatile.Read(ref lastRxTicks);
        return new Dictionary<string,object>(StringComparer.Ordinal)
        {
            ["installed"]=Published,["disabled"]=Disabled,["error"]=InitializationError,["harmonyId"]=R.HarmonyId,["version"]=R.Version,
            ["patched"]=PatchedKeys.ToArray(),["period"]=Period,["timing"]=TimingOn,["watchdog"]=WatchdogOn,["boss"]=BossOn,
            ["proxySymbolic"]=ProxySymbolic,["proxyRaw"]=ProxyRaw,
            ["heartbeats"]=Heartbeats,["frames"]=Frames,["readyFrames"]=ReadyFramesTotal,["maxGapMs"]=MaxGapMsEver,
            ["rxTotal"]=Interlocked.Read(ref rxTotal),["rxAgeSeconds"]=rxLast==0?-1.0:(now-rxLast)/(double)Stopwatch.Frequency,
            ["stallReports"]=Interlocked.Read(ref CoopDiagWatchdog.Reports),["stallEnds"]=StallEnds,["lastStallGapMs"]=LastStallGapMs,["watchdogPolls"]=Interlocked.Read(ref CoopDiagWatchdog.Polls),
            ["faults"]=new Dictionary<string,int>{["heartbeat"]=(int)FrameGate.Faults,["ready"]=(int)ReadyGate.Faults,["boss"]=(int)BossGate.Faults,["timing"]=(int)CoopDiagTimers.Gate.Faults,["watchdog"]=(int)CoopDiagWatchdog.Gate.Faults},
            ["tripped"]=new[]{FrameGate,ReadyGate,BossGate,CoopDiagTimers.Gate,CoopDiagWatchdog.Gate}.Where(g=>g.Tripped).Select(g=>g.Owner).ToArray(),
            ["avatars"]=Interlocked.Read(ref CoopDiagTimers.Avatars),["lastAvatarTotalMs"]=CoopDiagTimers.LastAvatarTotalMs,["lastAvatarCreateMs"]=CoopDiagTimers.LastAvatarCreateMs,["maxAvatarTotalMs"]=CoopDiagTimers.MaxAvatarTotalMs,
            ["avatarParts"]=CoopDiagTimers.AvatarParts,["lastAvatarCounts"]=CoopDiagTimers.LastAvatarCounts,
            ["flushFrames"]=CoopDiagTimers.FlushFrames,["flushWindows"]=CoopDiagTimers.FlushWindows,["flushSpikes"]=CoopDiagTimers.FlushSpikes,
            ["bossLines"]=BossLines,["bossEpisodes"]=BossEpisodes,
            ["lastRole"]=b?.Role,["lastLevel"]=b?.Level,["lastSub"]=b?.SubLevel??-1,["lastCine"]=b?.Cine,["lastDlcMask"]=b?.DlcMask??-1,["lastDlcDirty"]=b?.DlcDirty??false,
            ["lastPad"]=b?.Pad,["lastReady"]=b?.ReadyFrames??-1,["lastFrames"]=b?.Frames??-1,["lastRxCount"]=b?.RxCount??-1,
        };
    }
}

// Serilog wrapper: pre-formatted text (braces escaped so Serilog renders it literally); never throws.
public static class CoopDiagLog
{
    static string Esc(string s)=>s==null?"":s.Replace("{","{{").Replace("}","}}");
    public static void Info(string line){try{RuntimeHitchWatch.CountLine();Serilog.Log.Information(Esc(line));}catch{}}
    public static void Warn(string line){try{RuntimeHitchWatch.CountLine();Serilog.Log.Warning(Esc(line));}catch{}}
    public static void Error(string line){try{RuntimeHitchWatch.CountLine();Serilog.Log.Error(Esc(line));}catch{}}
}
