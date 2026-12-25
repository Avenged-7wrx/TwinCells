using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Newtonsoft.Json;
using Serilog;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using BossSyncHelpers=DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers;
public sealed partial class CoopSyncFixes
{
    private sealed class MobBirth
    {
        public NetNode.MobSpawn Spawn;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)] public int BossSlot;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)] public long BossOwner;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)] public double HurtParent;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)] public NetNode.BossPartActivation? Activation;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)] public char StoryReward;
        // RoomMob.Nth: which one of its kind was built at X, Y. Nearly always the first, so the line leaves that out.
        [System.ComponentModel.DefaultValue(1)] [JsonProperty(DefaultValueHandling=DefaultValueHandling.IgnoreAndPopulate)] public int Nth=1;
        public int Id,BirthId;public string Type;public double X,Y;public bool Bootstrap,Dead;
        public double CurrentX,CurrentY;public int Dir,Life,MaxLife;public string State;
    }
    private sealed class MobManifest
    {
        // Pre-extension 109 hosts omit this field. New hosts send both values, so
        // a missing owner on an extended live part is still an invalid snapshot.
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Populate)] public bool? MobSyncDisabled=false;
        public int V=2,Generation,HighWatermark;public string Level;public double Seed,Frame;public long Epoch,Revision;
        public List<MobBirth> Entries=new();

        // A guest receives a fresh object even when a replacement reuses the revision.
        // Publish its complete index only after validation. Host entries remain append-only
        // under Gate, including retained deaths, with the first match winning as before.
        [JsonIgnore] private Dictionary<int,MobBirth> byId;
        [JsonIgnore] private int indexed;
        internal void SetSnapshotIndex(Dictionary<int,MobBirth> index)
        {
            byId=index;
            indexed=Entries.Count;
        }
        // Locally constructed manifests can lack a validation pass. Use the same
        // first-match index builder for those as for the host's ordered entries.
        internal MobBirth FindSnapshotBirth(int id)=>byId==null ? FindHostBirth(id) : byId.GetValueOrDefault(id);
        internal MobBirth FindHostBirth(int id)
        {
            byId??=new Dictionary<int,MobBirth>(Entries.Count);
            while(indexed<Entries.Count)
            {
                var item=Entries[indexed];
                byId.TryAdd(item.Id,item);
                indexed++;
            }
            return byId.GetValueOrDefault(id);
        }
    }
    private sealed class HostManifestStore
    {
        public string RunKey;public MobManifest Active;public MapHistory Current;
        public readonly HashSet<int> BossParts=new();
        public readonly Dictionary<IntPtr,MapHistory> Maps=new();
    }
    private static readonly ConditionalWeakTable<NetNode,HostManifestStore> HostManifests=new();
    private static void InitializeManifests(Harmony harmony)
    {
        if(Disabled("WORLD"))return;
        Patch(harmony,typeof(MS),nameof(MS.TryGetMobSyncId),null,nameof(ObserveRuntimeBirth));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.RememberHostDeathTombstoneLocked),null,nameof(ObserveRecordedDeath));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.SendMobDie)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ObserveSentDeath)));// M1 TARGET + HOOK (migration design 1.4)
        Patch(harmony,typeof(MS),nameof(MS.RunClientIncomingFrameConsume),nameof(WaitForManifestBindings));
        Patch(harmony,typeof(MS),nameof(MS.ResetMobTrackingLocked),nameof(SaveVerifiedClientBirths));
        InitializeSnapshotFence(harmony);
        CineGate.Alpha1Rule=Disabled("CINEGATE");
        Log.Information("[CoopSyncFixes] Cinematic gate: {CineGateMode:l}",Disabled("ACTIVATION")?
            "off (COOP_SYNC_DISABLE_ACTIVATION=1): incoming mob sync is never held for a cinematic":CineGate.Alpha1Rule?
            "Alpha1 rule (COOP_SYNC_DISABLE_CINEGATE=1): incoming mob sync held during every cinematic":
            "incoming mob sync held during a cinematic only while a level change is in progress");
    }
    private static void CaptureBootstrapManifest(NetNode net,Level level)
    {
        var descriptor=Coordinator.GetMethod("GetCurrentHostDescriptor",Flags).Invoke(null,null);
        if(descriptor==null)return;
        var run=Property(descriptor,"SessionId")+":"+Property(descriptor,"RunId")+":"+Property(descriptor,"Sequence");
        lock(Gate)
        {
            var store=HostManifests.GetValue(net,_=>new HostManifestStore());
            if(store.RunKey!=run){store.Maps.Clear();store.Active=null;store.Current=null;store.RunKey=run;}
            var epoch=EnsureHostEpoch(net,level).Epoch;
            if(store.Active==null || store.Active.Epoch!=epoch)
            {
                var history=GetMapHistory(store,level.map);
                var previous=history.Manifest;
                store.Active=new MobManifest {Level=level.map.id.ToString(),Seed=level.map.seed,Epoch=epoch,Generation=(int)Field("s_levelIdentityToken")};
                store.BossParts.Clear();
                store.Current=history;
                foreach(DictionaryEntry pair in (IDictionary)Field("MobToId"))CaptureBirth(store.Active,pair.Key as Mob,(int)pair.Value,true,history);
                if(previous==null)AddUnseenDeaths(store.Active,level.map);
                if(!Disabled("HISTORY") && previous!=null)
                    foreach(var birth in previous.Entries)if(birth.Dead)
                    {
                        // Living bindings come first; old dead identities then consume only
                        // remaining bootstrap natives on a freshly generated joining peer.
                        store.Active.Entries.Add(birth);store.Active.Revision++;
                    }
                if(store.Active.Entries.Count>8192)throw new InvalidOperationException("Resumed world manifest capacity exceeded");
                history.Manifest=store.Active;
            }
            else foreach(DictionaryEntry pair in (IDictionary)Field("MobToId"))CaptureBirth(store.Active,pair.Key as Mob,(int)pair.Value,true,store.Current);
        }
    }
    private static void CaptureBirth(MobManifest manifest,Mob mob,int id,bool bootstrap,MapHistory history)
    {
        if(mob==null || id<=0)return;
        if(manifest.FindHostBirth(id) is { } old)
        {
            old.Bootstrap|=bootstrap;
            // Registration can precede native init. TryGetMobSyncId also visits here
            // before onDie, while the initialized actor still has its authored manager.
            if(old.BossOwner==0 && mob is dc.en.mob.AmazonBase sister) old.BossOwner=MS.BossPartRoster.ServantMarker(sister);
            return;
        }
        if(manifest.Entries.Count>=8192)throw new InvalidOperationException("World manifest enemy capacity exceeded");
        var type=(string)Invoke("BuildMobStateTypeSignature",mob);
        NativeBirth prior=null;
        if(!Disabled("HISTORY") && history!=null && history.Births.TryGetValue(mob.HashlinkPointer,out var found) &&
            found.Native!=null && !found.Native.destroyed && found.Uid==mob.__uid && found.Native.HashlinkPointer==mob.HashlinkPointer && !found.Birth.Dead && found.Birth.Type==type)prior=found;
        var (homeX,homeY,nth)=prior==null?RoomHome(mob):(prior.Birth.X,prior.Birth.Y,prior.Birth.Nth);
        var birth=new MobBirth {Spawn=prior?.Birth.Spawn ?? MS.PublishedSpawn(mob),Id=id,BirthId=prior?.Birth.BirthId ?? id,Type=type,X=homeX,
            Y=homeY,Nth=nth,Bootstrap=prior?.Birth.Bootstrap ?? bootstrap};
        if(mob is dc.en.mob.AmazonBase servant)birth.BossOwner=MS.BossPartRoster.ServantMarker(servant);
        manifest.Entries.Add(birth);manifest.Revision++;
        if(history!=null)history.Births[mob.HashlinkPointer]=new NativeBirth {Native=mob,Birth=birth,Uid=mob.__uid};
    }
    private static void ObserveRuntimeBirth(Mob mob,int syncId,bool __result)
    {
        var net=ModEntry._net;if(!__result || net==null || !net.IsHost || !HostManifests.TryGetValue(net,out var store))return;
        lock(Gate)
        {
            if(store.Active==null || store.Active.Generation!=CsfMobLive.LevelIdentityToken())return;
            CaptureBirth(store.Active,mob,syncId,false,store.Current);
        }
    }
    private static void RememberManifestDeath(NetNode net,int id,int generation)
    {
        if(net==null || !net.IsHost || !HostManifests.TryGetValue(net,out var store))return;
        lock(Gate)
        {
            var active=store.Active;if(active==null || active.Generation!=generation)return;
            if(active.FindHostBirth(id) is { } record)
            {
                var reward=MS.StoryFinisher(id,generation);
                if(!record.Dead || (reward!=0 && record.StoryReward!=reward))
                {
                    record.Dead=true;
                    if(reward!=0)record.StoryReward=reward;
                    active.Revision++;
                }
                return;
            }
        }
    }
    private static void ObserveSentDeath(NetNode __instance,int mobIndex,int generation)=>RememberManifestDeath(__instance,mobIndex,generation);
    private static void ObserveRecordedDeath(int syncId,int generation)=>RememberManifestDeath(ModEntry._net,syncId,generation);
    // Called under Gate. The enemy has no row any more, but a guest who is on his way here has asked for a snapshot in which it lives. His next
    // request gets a new one.
    private static void ObserveDeparture()
    {
        if(ModEntry._net is {IsHost:true} net && HostManifests.TryGetValue(net,out var store) && store.Active is {} active)active.Revision++;
    }
    // Called under Gate, on the host. True: his enemy has left the world without a death, so no MOBDIE has told the guest. One that lives can be without an
    // id for a moment.
    private static bool HasLeftWorld(NetNode net,int id)
    {
        if(!HostManifests.TryGetValue(net,out var store) || store.Active?.FindHostBirth(id) is not {Dead:false} birth ||
            MS.IsEncounterPart(birth.Type) || BossSyncHelpers.IsBossTypeSignature(birth.Type))return false;
        foreach(var born in store.Current.Births.Values)
            if(ReferenceEquals(born.Birth,birth))
                try{return born.Native.destroyed || born.Native.__uid!=born.Uid;}
                catch{return true;} // a released proxy
        return true; // a later enemy has its place in memory
    }
    // Called under Gate. A part can gain or lose its owner without a birth
    // or death. Recheck only previously observed parts, never the full roster.
    private static bool SnapshotOwnersReady(HostManifestStore store)
    {
        foreach(int id in store.BossParts)
        {
            if(store.Active.FindHostBirth(id) is not {Dead:false} ||
                !CsfMobs.IdToMob.TryGetValue(id,out var mob) || mob==null || mob.destroyed ||
                !CsfMobs.MobToId.TryGetValue(mob,out var reverse) || reverse!=id)continue;
            if(MS.BossPartRoster.IsPart(mob) && MS.BossPartRoster.Describe(default,mob).BossOwner==0)return false;
        }
        return true;
    }
    private static string? BuildManifestSnapshot(NetNode net,long epoch,out long revision)
    {
        revision=0;
        lock(Gate)
        {
            if(!HostManifests.TryGetValue(net,out var store) || store.Active?.Epoch!=epoch)return null;
            var active=store.Active;var forward=(IDictionary)Field("IdToMob");var reverse=(IDictionary)Field("MobToId");
            var snapshot=new MobManifest {MobSyncDisabled=!MultiplayerSettingsStorage.EnableMobsSync,Level=active.Level,Seed=active.Seed,Generation=active.Generation,Epoch=epoch,Revision=active.Revision,
                Frame=(double)Invoke("GetCurrentFrame",new object[] {null}),HighWatermark=(int)Field("nextRuntimeSyncId")-1};
            foreach(var birth in active.Entries)
            {
                var mob=forward.Contains(birth.Id)?forward[birth.Id] as Mob:null;
                if(!birth.Dead && (mob==null || mob.destroyed || !reverse.Contains(mob) || (int)reverse[mob]!=birth.Id))continue;
                if(!birth.Dead)
                {
                    var observed=MS.PublishedSpawn(mob);
                    if(observed.Flags!=0)birth.Spawn=observed;
                    if(MS.BossPartRoster.IsPart(mob))
                    {
                        store.BossParts.Add(birth.Id);
                        var row=MS.BossPartRoster.Describe(default,mob);
                        if(row.BossOwner==0)return null;
                        birth.BossOwner=row.BossOwner;birth.BossSlot=row.BossSlot;birth.HurtParent=row.HurtParent;birth.Activation=row.Activation;
                    }
                }
                var item=new MobBirth {Spawn=birth.Spawn,BossSlot=birth.BossSlot,BossOwner=birth.BossOwner,HurtParent=birth.HurtParent,Activation=birth.Activation,StoryReward=birth.StoryReward,Id=birth.Id,BirthId=birth.BirthId,Type=birth.Type,X=birth.X,Y=birth.Y,Nth=birth.Nth,Dead=birth.Dead,Bootstrap=birth.Bootstrap,
                    CurrentX=birth.X,CurrentY=birth.Y,Life=0,MaxLife=1,Dir=1,State=""};
                if(!birth.Dead)
                {
                    item.CurrentX=(double)Invoke("GetWorldX",mob);item.CurrentY=(double)Invoke("GetWorldY",mob);item.Life=mob.life;item.MaxLife=mob.maxLife;
                    item.Dir=mob.dir;item.State=(string)Invoke("BuildHostMobStatePayload",mob);
                }
                snapshot.Entries.Add(item);
            }
            revision=active.Revision;return JsonConvert.SerializeObject(snapshot);
        }
    }
    private static void ValidateManifest(MobManifest manifest,WorldHeader header)
    {
        if(manifest==null || manifest.V!=2 || manifest.Level!=header.Level || manifest.Epoch!=header.Epoch || manifest.Generation!=header.Generation ||
            manifest.Revision!=header.MobRevision || BitConverter.DoubleToInt64Bits(manifest.Seed)!=BitConverter.DoubleToInt64Bits(header.Seed) ||
            !double.IsFinite(manifest.Frame) || manifest.Entries==null || manifest.Entries.Count>8192)throw new InvalidOperationException("Invalid mob snapshot identity");
        var byId=new Dictionary<int,MobBirth>(manifest.Entries.Count);var births=new HashSet<int>();
        foreach(var item in manifest.Entries)
            if(item.Id<=0 || item.Id>manifest.HighWatermark || item.BirthId<=0 || !byId.TryAdd(item.Id,item) || !births.Add(item.BirthId) || string.IsNullOrEmpty(item.Type) || item.Type.Length>512 ||
                !double.IsFinite(item.X) || !double.IsFinite(item.Y) || !double.IsFinite(item.CurrentX) || !double.IsFinite(item.CurrentY) ||
                item.MaxLife<0 || item.Life<0 || (!item.Dead && MS.IsEncounterPart(item.Type) &&
                (manifest.MobSyncDisabled.HasValue || item.BossOwner!=0 || item.BossSlot!=0 || item.HurtParent!=0 || item.Activation!=null) &&
                (!MS.BossPartRoster.Valid(item.Type,item.BossOwner,item.BossSlot,item.HurtParent) || item.Activation is { Valid:false })))throw new InvalidOperationException("Invalid mob snapshot entry");
        manifest.SetSnapshotIndex(byId);
    }
    private static bool WaitForManifestBindings(NetNode net)
    {
        // Boot reuses this link's last decision. Only the late pass observes
        // the cinematic, advances activation or creates a pending world.
        if(net!=null)net.ManifestConsumeHeld=true;
        if(!Disabled("ACTIVATION") && net!=null && !net.IsHost && HoldConsumeForCinematic())return false;
        EnsureClientActivation(net);
        var ready=WireConsumeReady(net) && (!PendingWorld(net,out var state) || (!state.ActivationOnly && state.ManifestApplied));
        if(net!=null)net.ManifestConsumeHeld=!ready;
        return ready;
    }
    // Alpha2 U2 (PLAN-ALPHA2.md issues 12 and 10 step 1). Alpha1 skipped the client's whole incoming consume (host mob
    // states, moves, attacks, deaths, hits and the base mod's boss death watchdog) while ANY cinematic ran, so every dialog,
    // item, chest or boss scene froze the replicas, and a scene that waits for a boss death (the Behemoth outro) could
    // never receive it. The hold protects a level change, so it now applies only while one is in progress: a
    // LevelTransition, a level identity that is not ready, no live hero or level, or a hero whose native level is not the
    // tracked one (the Z-door, teleporter and sub-level window before ReconcileActiveBranch runs). Every other cinematic
    // falls through to the unchanged tail above (EnsureClientActivation does nothing during a cinematic: ActiveBranch() is
    // null). COOP_SYNC_DISABLE_CINEGATE=1 restores the Alpha1 rule; a fault in the reads holds that frame and, after
    // CineGateMonitor.FaultLimit faults, restores the Alpha1 rule until the game restarts; COOP_SYNC_DISABLE_ACTIVATION=1
    // still removes the hold altogether, as before.
    internal const int CineGateNone=0,CineGateOpen=1,CineGateHoldTransition=2,CineGateHoldIdentity=3,CineGateHoldNoLevel=4,
        CineGateHoldBranch=5,CineGateHoldAlpha1=6,CineGateVerdicts=7;
    internal static int CineGateVerdict(bool cine,bool alpha1Rule,bool levelTransition,bool identityReady,bool heroLive,IntPtr heroLevel,IntPtr trackedLevel)
    {
        if(!cine)return CineGateNone;
        if(alpha1Rule)return CineGateHoldAlpha1;
        if(levelTransition)return CineGateHoldTransition;
        if(!identityReady)return CineGateHoldIdentity;
        if(!heroLive || heroLevel==IntPtr.Zero || trackedLevel==IntPtr.Zero)return CineGateHoldNoLevel;
        return heroLevel==trackedLevel?CineGateOpen:CineGateHoldBranch;
    }
    internal static bool CineGateHolds(int verdict)=>verdict>=CineGateHoldTransition;
    internal static string CineGateReason(int verdict)=>verdict switch {CineGateNone=>"none",CineGateOpen=>"open",CineGateHoldTransition=>"level-transition",
        CineGateHoldIdentity=>"identity-not-ready",CineGateHoldNoLevel=>"no-hero-level",CineGateHoldBranch=>"branch-not-reconciled",CineGateHoldAlpha1=>"alpha1-rule",_=>"unknown"};
    internal static string CineGateName(int verdict)=>CineGateHolds(verdict)?"held:"+CineGateReason(verdict):CineGateReason(verdict);
    // Per-cinematic bookkeeping, the fault latch and the rate-limited lines of the gate. Plain instance state, touched only
    // on the game thread (the consume prefix), so the managed checks drive it without a game.
    internal sealed class CineGateMonitor
    {
        internal const int FaultLimit=3,LogBurst=12;
        internal const long LogWindowMs=60000;
        internal static readonly long[] LongMarksMs={20000,60000,180000};
        internal bool Alpha1Rule,Latched;internal int Faults;internal string LastFault;
        internal IntPtr Cine;internal string Type;internal long StartedMs;internal int Verdict=CineGateNone,LongMark;
        internal readonly long[] Frames=new long[CineGateVerdicts],Totals=new long[CineGateVerdicts];
        internal long Episodes,LinesWritten,LinesSuppressed;
        long windowStart,pendingSuppressed;int windowLines;bool windowOpen;
        internal bool UseAlpha1=>Alpha1Rule || Latched;
        // One call per client frame of the prefix (IntPtr.Zero: no cinematic). Returns a line to log, or null.
        internal string Observe(IntPtr cine,string type,int verdict,long nowMs)
        {
            if(verdict<CineGateNone || verdict>=CineGateVerdicts)throw new ArgumentOutOfRangeException(nameof(verdict));
            string line=null;
            if(cine!=Cine && Cine!=IntPtr.Zero)line=Close(nowMs);
            if(cine==IntPtr.Zero)return Limit(line,nowMs);
            if(cine!=Cine){Cine=cine;Type=type??"?";StartedMs=nowMs;Verdict=verdict;LongMark=0;Array.Clear(Frames,0,Frames.Length);Episodes++;}
            else if(verdict!=Verdict){line??=Type+" now "+CineGateName(verdict)+" after "+Seconds(nowMs)+" s (was "+CineGateName(Verdict)+")";Verdict=verdict;}
            Frames[verdict]++;Totals[verdict]++;
            if(LongMark<LongMarksMs.Length && nowMs-StartedMs>=LongMarksMs[LongMark]){LongMark++;line??=Type+" running for "+Seconds(nowMs)+" s; "+Counts();}
            return Limit(line,nowMs);
        }
        internal string Fault(Exception error,long nowMs)
        {
            Faults++;LastFault=error==null?"unknown":error.GetType().Name+": "+error.Message;
            if(!Latched && Faults>=FaultLimit){Latched=true;LinesWritten++;return "Cinematic gate: fault "+Faults+" ("+LastFault+"); fell back to the Alpha1 hold rule until the game restarts";}
            return Limit("fault "+Faults+" ("+LastFault+"); this frame held",nowMs);
        }
        string Close(long nowMs)
        {
            var line=Type+" ended after "+Seconds(nowMs)+" s; "+Counts();
            Cine=IntPtr.Zero;Type=null;Verdict=CineGateNone;return line;
        }
        string Counts()
        {
            long held=0;var reasons=new System.Text.StringBuilder();
            for(int v=CineGateHoldTransition;v<CineGateVerdicts;v++)if(Frames[v]>0)
            {held+=Frames[v];reasons.Append(reasons.Length==0?" (":", ").Append(CineGateReason(v)).Append(' ').Append(Frames[v]);}
            if(reasons.Length>0)reasons.Append(')');
            return "gate open on "+Frames[CineGateOpen]+" frames, held on "+held+" frames"+reasons;
        }
        string Seconds(long nowMs)=>((nowMs-StartedMs)/1000.0).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture);
        string Limit(string line,long nowMs)
        {
            if(line==null)return null;
            if(!windowOpen || nowMs<windowStart || nowMs-windowStart>=LogWindowMs){windowOpen=true;windowStart=nowMs;windowLines=0;}
            if(windowLines>=LogBurst){LinesSuppressed++;pendingSuppressed++;return null;}
            windowLines++;LinesWritten++;
            if(pendingSuppressed>0){line+=" (+"+pendingSuppressed+" gate lines suppressed)";pendingSuppressed=0;}
            return "Cinematic gate: "+line;
        }
    }
    private static readonly CineGateMonitor CineGate=new();
    private static FieldInfo CineGateReadyField,CineGateTrackedField;
    private static bool HoldConsumeForCinematic()
    {
        var game=dc.pr.Game.Class.ME;var cine=game?.curCine;   // the Alpha1 read, unchanged
        long now=Environment.TickCount64;
        if(cine==null)
        {
            if(CineGate.Cine!=IntPtr.Zero)
                try{LogCineGate(CineGate.Observe(IntPtr.Zero,null,CineGateNone,now),false);}
                catch(Exception error){try{LogCineGate(CineGate.Fault(error,now),true);}catch{}}
            return false;
        }
        try
        {
            bool alpha1=CineGate.UseAlpha1,transition=false,ready=false,heroLive=false;IntPtr heroLevel=IntPtr.Zero,trackedLevel=IntPtr.Zero;
            if(!alpha1)
            {
                var hero=game.hero;var level=hero?._level;
                var tracked=(CineGateTrackedField??=Mobs.GetField("currentLevel",Flags)).GetValue(null) as Level;
                ready=(bool)(CineGateReadyField??=Mobs.GetField("s_levelIdentityReady",Flags)).GetValue(null);
                transition=cine is dc.cine.LevelTransition;heroLive=hero!=null && !hero.destroyed && level!=null && !level.destroyed;
                heroLevel=level?.HashlinkPointer??IntPtr.Zero;trackedLevel=tracked?.HashlinkPointer??IntPtr.Zero;
            }
            var verdict=CineGateVerdict(true,alpha1,transition,ready,heroLive,heroLevel,trackedLevel);
            var pointer=cine.HashlinkPointer;
            LogCineGate(CineGate.Observe(pointer,pointer==CineGate.Cine?null:cine.GetType().FullName,verdict,now),false);
            return CineGateHolds(verdict);
        }
        catch(Exception error)
        {
            try{LogCineGate(CineGate.Fault(error,now),true);}catch{}
            return true;   // the Alpha1 hold for this frame
        }
    }
    private static void LogCineGate(string line,bool warning)
    {
        if(line==null)return;
        if(warning)Log.Warning("[CoopSyncFixes] {CineGateLine:l}",line);else Log.Information("[CoopSyncFixes] {CineGateLine:l}",line);
    }
    private sealed class SnapshotBindings
    {
        internal readonly List<NetNode.MobStateSnapshot> States=new();
        internal readonly List<NetNode.MobDie> Deaths=new();
        internal readonly List<Mob> TerminalSisters=new();
        internal readonly HashSet<Mob> Reserved=new();
        internal readonly List<(Mob Mob,double X,double Y)> Placements=new();
        internal readonly Dictionary<(long Owner,string Kind),int> ServantSlots=new();
        internal readonly Dictionary<(string Type,NetNode.MobSpawn Spawn),int> Conflicts=new();

        internal void Clear()
        {
            States.Clear(); Deaths.Clear(); TerminalSisters.Clear();
            Reserved.Clear(); Placements.Clear(); ServantSlots.Clear(); Conflicts.Clear();
        }
    }

    [ThreadStatic] private static SnapshotBindings? SpareSnapshotBindings;

    private static void ApplyJoinManifest(WorldJoin state)
    {
        var net=ModEntry._net;
        if(!AtWorldTarget(state.Header) || !ValidWireHeader(net,state.Header))return;
        var manifest=state.Manifest;
        if(!manifest.MobSyncDisabled.HasValue && !net.LegacyMobRegistry)
        {
            lock(Gate)MS.BossPartRoster.UseLegacyActors(net);
        }
        if(net.HostMobSyncDisabled!=(manifest.MobSyncDisabled==true))
        {
            net.HostMobSyncDisabled=manifest.MobSyncDisabled==true;
            MS.ClearTrackingForLevelChange();
            if(!net.HostMobSyncDisabled && MultiplayerSettingsStorage.EnableMobsSync)return;
        }
        if(!MS.MobSyncActive)
        {
            AdoptWireManifest(net,state);
            lock(Gate)
            {
                MS.SelectStoryRewardRun(net,state.Header?.HostRunNonce);
                foreach(var item in manifest.Entries)
                    if(item.Dead)MS.ReceiveStoryReward(item.Id,item.StoryReward);
            }
            state.ManifestApplied=true;
            return;
        }
        // A native callback may enter another snapshot. Only completed batches
        // return to this thread's cache, with every native reference released.
        var batch=SpareSnapshotBindings??new SnapshotBindings();
        SpareSnapshotBindings=null;
        try { BindJoinManifest(net,state,batch); }
        finally { batch.Clear(); SpareSnapshotBindings=batch; }
    }

    private static void BindJoinManifest(NetNode net,WorldJoin state,SnapshotBindings batch)
    {
        var manifest=state.Manifest;
        var states=batch.States;var dies=batch.Deaths;var reserved=batch.Reserved;
        var placements=batch.Placements;var servantSlots=batch.ServantSlots;
        int boundCount=0,deadCount=0,spatial=0,replicas=0,known=0;
        List<RoomRow> killedAlone;List<Mob> ghosts,corpses=null;
        lock(Gate)
        {
            MS.SelectStoryRewardRun(net,state.Header?.HostRunNonce);
            MS.RetirePublishedReplicasLocked();
            MS.BeginBirthBatchLocked();
            var forward=CsfMobs.IdToMob;var reverse=CsfMobs.MobToId;
            var history=CurrentClientBirthMap();
            killedAlone=CarryRoom(net,manifest,history);
            foreach(var item in manifest.Entries)
            {
                if(item.Spawn.Known)known++;
                bool part=MS.IsEncounterPart(item.Type);
                if(!part)
                {
                    // The guest's own mimic can stand where the host's one, which he could never see, has died.
                    if(!item.Dead || !MS.IsUnshown(item.Type,item.Spawn))MS.IndexPublishedSpawnLocked(item.Id,item.Type,item.Spawn);
                    // Count the host's colliding rows before consuming any of them.
                    // The guest may already have lost the entire origin index.
                    if(item.Spawn.Flags==32)
                    {
                        var key=(item.Type,item.Spawn);
                        batch.Conflicts[key]=batch.Conflicts.GetValueOrDefault(key)+1;
                    }
                }
                else if(item.BossOwner<0 && MS.BossPartRoster.ManagedSlotKind(item.Type) is { } kind)
                {
                    var slot=(item.BossOwner,kind);
                    servantSlots[slot]=Math.Max(item.Id,servantSlots.GetValueOrDefault(slot));
                }
                if(item.Dead)MS.ReceiveStoryReward(item.Id,item.StoryReward);
            }
            MS.LogJoinOriginsLocked(manifest.Entries.Count==0?0:manifest.Entries[0].Id,known);
            foreach(var item in manifest.Entries)
            {
                bool completed=ConfirmedDead(manifest.Generation,item.Id);
                var owned=!net.LegacyMobRegistry && MS.IsEncounterPart(item.Type);
                // W01 clears both ticket journals. Only the same run's explicit dead
                // row may restore a completed native callback. A live row always binds.
                if(!completed && item.Dead && !owned && !string.IsNullOrEmpty(state.Header.HostRunNonce))
                    completed=MS.RestoreCompletedStoryDeathLocked(manifest.Generation,item.Id,item.Type,item.Spawn);
                if(completed && !owned)
                {
                    MS.ReconcileCompletedBirthLocked(item.Id);
                    continue;
                }
                var entry=new NetNode.MobRegistryEntry(item.Id,manifest.Generation,item.Type,item.CurrentX,item.CurrentY,owned?default:item.Spawn)
                    {BossOwner=item.BossOwner,BossSlot=item.BossSlot,HurtParent=item.HurtParent,Activation=item.Activation};
                if(owned && (completed || item.Dead && (!forward.TryGetValue(item.Id,out var exact) || !MS.OwnsPublishedBirth(item.Id,exact))))
                {
                    if(MS.BossPartRoster.ManagedSlotKind(item.Type) is { } kind &&
                        MS.BossPartRoster.Valid(item.Type,item.BossOwner,item.BossSlot,item.HurtParent) &&
                        servantSlots.GetValueOrDefault((item.BossOwner,kind))==item.Id)
                    {
                        if(MS.BossPartRoster.BindServantDeath(net,entry,kind) is { } original)
                        {
                            batch.TerminalSisters.Add(original);
                            dies.Add(new NetNode.MobDie(1,item.Id,item.X,item.Y,manifest.Generation,item.Type));
                        }
                    }
                    else if(!completed)MS.BossPartRoster.Withdraw(item.Id);
                    deadCount++;
                    continue;
                }
                if(owned && !item.Dead)MS.BossPartRoster.Receive(net,entry);
                if(item.Dead && !forward.ContainsKey(item.Id) && HasCurrentBuildDeathIntent(manifest.Generation,item.Id))continue;
                Mob mob=owned?null:FindVerifiedClientBirth(history,item,reserved);
                if(mob!=null)Invoke("TryRebindTrackedMobSyncIdLocked",mob,item.Id);
                else forward.TryGetValue(item.Id,out mob);
                if(mob==null && !owned)
                    MS.TryBindUnboundMobByTypeAndSpawnLocked(item.Id,item.Type,item.X,item.Y,reserved,out mob,out _);
                if(mob==null && !owned && MS.TryBindJoinNativeLocked(item.Id,item.Type,item.Spawn,item.X,item.Y,reserved,
                    item.Spawn.Flags==32 && batch.Conflicts.GetValueOrDefault((item.Type,item.Spawn))>1,out mob))spatial++;
                // An older host cannot name an owner or a hand side. Keep the native
                // factory in charge and let a later state bind an existing actor.
                if(mob==null && net.LegacyMobRegistry && MS.IsEncounterPart(item.Type))continue;
                if(mob==null && !item.Dead && !owned)
                {
                    if(!MS.TryCreateOrDeferPublishedReplicaLocked(net,entry,item.CurrentX,item.CurrentY,out mob))
                    {
                        if(BossSyncHelpers.IsBossTypeSignature(item.Type))throw new InvalidOperationException("Cannot create live snapshot replica "+item.Type);
                        // The mod cannot build this class from a row: a crow, the mimic of a shop. The registry line of such an
                        // enemy brings none either. Nothing about it may be stored here, neither a state nor a birth.
                        MS.BindDecision(item.Id,item.Type,"no-native-or-replica");
                        continue;
                    }
                    if(mob!=null)replicas++;
                }
                if(mob!=null)
                {
                    if(!reverse.TryGetValue(mob,out int id) || id!=item.Id || !ReferenceEquals(forward.GetValueOrDefault(item.Id),mob))
                        throw new InvalidOperationException("Mob snapshot broke identity bijection");
                    reserved.Add(mob);boundCount++;
                }
                if(history!=null && (mob!=null || !item.Dead))RememberVerifiedClientBirth(history,item,mob);
                if(item.Dead)
                {
                    deadCount++;
                    if(mob==null)
                    {
                        if(!MS.AwaitPublishedDeathLocked(item.Id))
                        {
                            var ledger=Field("s_clientMobLifecycle");
                            ledger.GetType().GetMethod("MarkDead").Invoke(ledger,new object[] {manifest.Generation,item.Id});
                        }
                    }
                    // It died before this player came, and it sleeps here. Its death would wait until he walks up to it, and it
                    // would stand there without HP until then. An elite and a reward of the story have a death of their own to play.
                    else if(item.StoryReward=='\0' && DeadCellsMultiplayerMod.Mobs.MobsSynchronization.CombatRules.Ordinary(mob) && CsfMobCalls.MobCulledLocally(mob))(corpses??=new()).Add(mob);
                    else dies.Add(new NetNode.MobDie(1,item.Id,item.X,item.Y,manifest.Generation,item.Type));
                }
                else
                {
                    MS.RememberBirthHealth(item.Id,item.Life,item.MaxLife);
                    states.Add(new NetNode.MobStateSnapshot(item.Id,item.CurrentX,item.CurrentY,item.Dir,item.Life,Math.Max(1,item.MaxLife),"",item.Type,
                        item.State??"",manifest.Generation,manifest.Frame));
                    if(mob!=null)placements.Add((mob,item.CurrentX,item.CurrentY));
                }
            }
            MS.BossPartRoster.OwnerBindingsReady();
            ghosts=LeftoversOfRoom(manifest);
            // Finish every birth-coordinate match before moving any candidate. Off-screen
            // interpolation is intentionally gated by vanilla culling, so a fresh join must
            // also initialize physical coordinates from the authoritative snapshot.
            foreach(var placement in placements)
            {
                if(!Disabled("CULLED"))PlaceSleepingReplica(placement.Mob,placement.X,placement.Y);
            }
        }
        if(killedAlone!=null)SendRoomRows(net,null,CsfMobLive.CurrentLevel(),'+',killedAlone);
        if(ghosts!=null)foreach(var ghost in ghosts)MS.TakeAway(ghost,loot:false);
        if(corpses!=null)foreach(var corpse in corpses)MS.TakeAway(corpse,loot:true);
        SnapshotApplyDepth++;
        try
        {
            if(states.Count!=0)MS.ApplyIncomingHostMobStates(states);
            // These originals have passed the same slot binding and terminal admission
            // as a delayed factory. Complete them through its native callback path.
            // A mixed batch retains normal packet order and cascading boss deaths.
            if(batch.TerminalSisters.Count==dies.Count)
                foreach(var sister in batch.TerminalSisters)MS.ApplyBoundMobDeath(sister,wakeForReplay:false);
            else if(dies.Count!=0)MS.ApplyIncomingMobDies(dies);
            AdoptWireManifest(net,state);state.ManifestApplied=true;
        }
        finally {SnapshotApplyDepth--;}
        Log.Information("[CoopSyncFixes] Bound full mob snapshot level={Level} count={Count} bound={Bound} dead={Dead} revision={Revision} spatial={Spatial} replicas={Replicas}",
            manifest.Level,manifest.Entries.Count,boundCount,deadCount,manifest.Revision,spatial,replicas);
    }
}
