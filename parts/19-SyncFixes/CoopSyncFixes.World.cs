using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dc.pr;
using dc.cine;
using HarmonyLib;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using DeadCellsMultiplayerMod;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes : IOnFrameUpdate
{
    private const BindingFlags InstanceFlags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    private static readonly Type WorldData=typeof(GameDataSync);// M1 NAME (D-M1-05)
    private static readonly ConditionalWeakTable<NetNode,HostEpoch> HostEpochs=new();
    private static readonly ConditionalWeakTable<NetNode,WorldJoin> WorldJoins=new();
    private static readonly ConditionalWeakTable<object,SemaphoreSlim> WorldSendGates=new();
    private sealed class HostEpoch {public long Epoch;public IntPtr Pointer;public int BuildGeneration;}
    private sealed class WorldHeader
    {
        public string Nonce,Level,GraphHash,SeedPayload,MobHash,RequestToken,HostRunNonce;public bool ActivationOnly;public int Floor;
        public Guid SessionId;public long RunId;public int Sequence;
        public long Epoch,GraphSequence,MobRevision,TransferId;public double Seed;public int Generation,Cx,Cy;public bool SubLevel;
        public int RouteVersion;public string RouteHash;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)] public bool CheckpointLayout;
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)] public int? LevelCounter;// late join only
        [JsonIgnore] internal HostCapture Source;
    }
    private sealed class WorldJoin
    {
        public WorldHeader Header;public string Graph;public MobManifest Manifest;public long NextRequest,Started;
        internal long LoadSyncHeaderTick,Seen;internal bool HostBusy;
        public bool Routed,GraphApplied,ManifestApplied,Accepted,SpawnApplied,Complete,Finalizing;
        public int AnchorX,AnchorY;
        public bool ActivationOnly;public ActivationRequest Request;public IntPtr LocalPointer;public int LocalBuild;
        public long ExpectedWireEpoch;public string ExpectedWireRun;
        public WireAuthority Announced;public bool HostElsewhere;// the last verdict of HostInOtherRoom and the announcement it belongs to
        public readonly Dictionary<int,byte[]> MobParts=new();public int MobPartCount,MobPartBytes;
        public RouteBundle Route;public int RouteCursor=-1;public IntPtr RouteExpected;public bool RouteRootApplied;
        public RoutePortalProgress RoutePortal;
        public int RouteLoadingSlot;public readonly HashSet<int> RouteAppliedSlots=new();
        public readonly Dictionary<int,byte[]> GraphParts=new();public int GraphPartCount,GraphPartBytes;
    }
    private static object WorldField(string name)=>WorldData.GetField(name,Flags).GetValue(null);
    private static object NetField(NetNode net,string name)=>typeof(NetNode).GetField(name,InstanceFlags).GetValue(net);
    private static string HashText(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static void InitializeWorldJoin(Harmony harmony)
    {
        if(Disabled("WORLD")){InitializeJoinLease(harmony);return;}
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.HandleLine)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ReadWorldLine)));// M1 TARGET + HOOK (migration design 1.4)
        Patch(harmony,typeof(LobbySession),nameof(LobbySession.TryClaimClientAutoStartLocked),nameof(WaitForWorldSnapshot));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(LobbySession),nameof(LobbySession.SendRunReadyFromHero),nameof(WaitForFinalWorld));
        Patch(harmony,typeof(GameDataSync),nameof(GameDataSync.TryApplyRemoteLevelGraph),nameof(PinRouteImport),nameof(ObserveJoinGraph));
        Patch(harmony,typeof(MS),nameof(MS.RebuildMobArray),null,nameof(AdvanceHostEpoch));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(ModEntry),nameof(ModEntry.ArmJoinSpawnForCurrentLevel)),// M1 TARGET + HOOK
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(WaitForApprovedSpawn)));
        RegisterJoinLevelSeedHook();
        InitializeJoinLease(harmony);
        TwinCells.Network.Extensions113.MarkReady(TwinCells.Network.Extension113.JoinWait1);
    }
    // Not a failing join, so its clock stands still. A pair run takes nobody in after its start: the guest who comes back waits in the
    // lobby for as long as the run lasts, and none of his requests may leave the lobby. The same goes for one who declined the pair.
    private static bool WorldEntryClosed(NetNode net,WorldJoin state)=>!state.ActivationOnly && net.PairEntryClosed;
    // True while a guest stands in the lobby of a host who plays. He joins as soon as the host's world can take him in.
    internal static bool WaitsForHostWorld(NetNode net)=>PendingWorld(net,out var state) && !state.ActivationOnly && !WorldEntryClosed(net,state);
    // True while the host plays on in the run that was already going on when this guest connected, and the guest may not enter it.
    internal static bool OutsideHostRun(NetNode net)=>PendingWorld(net,out var state) && WorldEntryClosed(net,state) && !net.HostMadeNewOffer;
    // The host answers every request that he cannot serve yet: he watches a scene, lies down, loads a level or stands in the lobby
    // himself. Silence still means a failing join.
    private static void SayWorldWait(NetNode net,WorldControl request)
    {
        if(!net.PeerSupports(request.Sender,TwinCells.Network.Extension113.JoinWait1))return;
        var nonce=request.ConnectionContext.Nonce;
        if(request.Activation is {} activation)nonce+="."+activation.Token;
        _=SendWorld(net,request.Connection,$"CSFJWAIT|{nonce}|0|");
    }
    private static bool PendingWorld(NetNode net,out WorldJoin state)
    {
        state=null;
        if(Disabled("WORLD") || net==null || net.IsHost || !ClientConnections.TryGetValue(net,out var context))return false;
        if(WorldJoins.TryGetValue(net,out state) && state.ActivationOnly)return !state.Complete;
        if(!context.LateJoin)return false;
        var descriptor=Coordinator.GetMethod("GetCurrentRemoteDescriptor",Flags).Invoke(null,null);
        if(descriptor!=null && !context.Matches(descriptor))return false;
        state=WorldJoins.GetValue(net,_=>new WorldJoin {Started=Environment.TickCount64});
        return !state.Complete;
    }

    // The local guide must still recognize a late join after its one-use lobby
    // spawn flag has been consumed. An ordinary branch activation is not a join.
    internal static bool BlocksPrisonStartGuide(NetNode net, DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor? launch)
    {
        if (net.IsHost || !ClientConnections.TryGetValue(net, out var context))
            return false;
        if (context.LateJoin && (launch == null || context.Matches(launch)))
            return true;
        return WorldJoins.TryGetValue(net, out var world) && TwinCells.CoopGuide.CoopGuideRules.BlocksWorldJoin(
            !world.ActivationOnly && (launch == null || ActivationRunMatches(world, context, launch)), world.Complete, world.Routed);
    }

    private static bool WaitForWorldSnapshot(ref bool __result)
    {
        if(!PendingWorld(ModEntry._net,out var state) || state.ActivationOnly ||
            state.Header!=null && state.Graph!=null && state.Manifest!=null && ModeOf(state)==LobbySession.HostMode.Run)return true;
        __result=false;return false;
    }
    // LevelStruct.get #31791 takes BossRushHUB only in Boss Rush. The launch line has no length, no list of bosses and no stage
    // of the host's rush, so a guest cannot start one like it. Training and the Daily Challenge are for one player. The arenas
    // are also ordinary floors. Only a live Boss Rush launch distinguishes them in the reported world.
    private static LobbySession.HostMode ModeOf(WorldJoin state)
    {
        var level=state.Route?.Root.Level??state.Header.Level;
        if(level=="BossRushHUB" || RunLaunchCoordinator.GetCurrentRemoteDescriptor() is {BossRush:true} && level is "BeholderPit" or "Bridge" or
            "DeathArena" or "DookuArena" or "GardenerStage" or "Giant" or "Lighthouse" or "QueenArena" or "SwampHeart" or "Throne" or "TopClockTower")
            return LobbySession.HostMode.BossRush;
        if(level=="TrainingDojo")return LobbySession.HostMode.Training;
        return level.StartsWith("S_",StringComparison.Ordinal)?LobbySession.HostMode.Daily:LobbySession.HostMode.Run;
    }
    private static bool WaitForFinalWorld()=>!PendingWorld(ModEntry._net,out var state) || state.ActivationOnly;
    private static bool WaitForApprovedSpawn()=>!PendingWorld(ModEntry._net,out var state) || state.ActivationOnly || state.Accepted;
    private static void ObserveJoinGraph(string levelId,bool __result)
    {
        if(__result && PendingWorld(ModEntry._net,out var routing) && routing.Route!=null)
        {
            // A committed child can be generated synchronously inside its root load.
            // Its native scope identifies that exact bundle slot without advancing
            // the route cursor/loading slot while the parent still owns generation.
            var slot=TryGetGeneratedRouteGraph(levelId,out var generated)?generated:routing.Route.Graphs[routing.RouteLoadingSlot];
            if(slot.Map.Level==levelId)lock(WorldField("_levelGraphLock"))
            {
                var applied=(IDictionary)WorldField("_lastAppliedLevelGraphSequenceByLevelId");
                if(applied.Contains(levelId) && (long)applied[levelId]==slot.Sequence)
                {routing.RouteAppliedSlots.Add(slot.Slot);if(slot.Slot==0)routing.RouteRootApplied=true;RecordGeneratedRouteImport(routing,slot);}
            }
            return;
        }
        if(__result && PendingWorld(ModEntry._net,out var state) && state.Header?.Level==levelId)
            lock(WorldField("_levelGraphLock"))
            {
                var applied=(IDictionary)WorldField("_lastAppliedLevelGraphSequenceByLevelId");
                state.GraphApplied=applied.Contains(levelId) && (long)applied[levelId]==state.Header.GraphSequence;
            }
    }
    private static void AdvanceHostEpoch(Level level,bool __result)
    {
        var net=ModEntry._net;if(!__result || net==null)return;
        if(RoomsReady && !net.IsHost)EnterRoom(level);
        if(!net.IsHost){ClientBuilds.GetValue(net,_=>new ClientBuildStamp()).Value++;return;}
        if(WireEnabled){CaptureBootstrapManifest(net,level);return;}
        // Native tracking generation is reset by several lifecycle paths; an
        // accepted rebuild is still a new host allocation epoch on the same map.
        var epoch=HostEpochs.GetValue(net,_=>new HostEpoch());epoch.Epoch++;
        epoch.Pointer=level.HashlinkPointer;epoch.BuildGeneration=(int)Field("s_levelIdentityGeneration");
        CaptureBootstrapManifest(net,level);
    }
    private static HostEpoch EnsureHostEpoch(NetNode net,Level level)
    {
        var epoch=HostEpochs.GetValue(net,_=>new HostEpoch());var build=(int)Field("s_levelIdentityGeneration");
        if(epoch.Pointer!=level.HashlinkPointer || epoch.BuildGeneration!=build)
        {epoch.Epoch++;epoch.Pointer=level.HashlinkPointer;epoch.BuildGeneration=build;}
        return epoch;
    }
    // Both approval and capture need the live safety checks. A frozen transfer is
    // never permission to join during a transition or after a descriptor change.
    private static bool WorldSourceReady(JoinContext context,out dc.en.Hero hero,out Level level,out int generation)
    {
        hero=null;level=null;generation=0;
        if(!context.Matches(CsfRun.HostDescriptor()))return false;
        var game=Game.Class.ME;hero=game?.hero;level=hero?._level;
        if(hero==null || level?.map==null || hero.destroyed || hero.life<=0 || !SecretSnapshotSafe(game,level.map))return false;
        if(game.curCine is {} cine && !HoldJoiningTransition(cine) || CsfMobs.SyncQuiesced())return false;
        lock(Gate)
        {
            generation=CsfMobLive.LevelIdentityToken();
            return generation>0 && CsfMobCalls.LevelToken(level)==generation;
        }
    }
    private static void ReadWorldLayout(NetNode net,string id,out string graph,out string seedPayload)
    {
        lock(NetField(net,"_hostCacheSync"))
        {
            graph=((IDictionary)NetField(net,"_cachedHostLevelGraphsByLevelId"))[id] as string;
            seedPayload=((IDictionary)NetField(net,"_cachedHostLevelSeedsByLevelId"))[id] as string;
        }
    }
    // Called under Gate. During a restart a new descriptor can be visible
    // before the replacement registry has been published.
    private static bool CurrentWorldManifest(HostManifestStore store,JoinContext context,long epoch,int generation,string id,double seed)=>
        store.Active is {} active && active.Epoch==epoch && active.Generation==generation && active.Level==id &&
        BitConverter.DoubleToInt64Bits(active.Seed)==BitConverter.DoubleToInt64Bits(seed) &&
        store.RunKey==context.SessionId+":"+context.RunId+":"+context.Sequence;
    private static WorldHeader CaptureWorld(NetNode net,JoinContext context,ActivationRequest activation,out string graph,out string mobs)
    {
        graph=null;mobs=null;
        if(!WorldSourceReady(context,out var hero,out var level,out var generation))return null;
        var id=level.map.id.ToString();var seed=level.map.seed;
        string seedPayload=null;RouteBundle capturedRoute=null;
        if(level.isSubLevel || level.isSecret)
        {
            graph=CaptureRouteBundle(net,level);
            if(graph!=null){capturedRoute=JsonConvert.DeserializeObject<RouteBundle>(graph);seedPayload=capturedRoute.Graphs[capturedRoute.Graphs.Count-1].SeedPayload;}
        }
        else ReadWorldLayout(net,id,out graph,out seedPayload);
        long graphSequence=0;
        string layoutHash;
        bool checkpointLayout=string.IsNullOrEmpty(graph) || string.IsNullOrEmpty(seedPayload);
        if (checkpointLayout)
        {
            // A full mid-floor save restores every room of the floor without running graph generation, so there
            // is no route bundle behind a Z door or a portal either. Level, seed and room token still have to match.
            // Only already-loaded partners can substitute their common verified checkpoint.
            if (activation?.RestoredCheckpoint is not { } checkpoint ||
                checkpoint != TwinCells.Pairs.PairNativeIO.RestoredCheckpoint(level)) return null;
            layoutHash=checkpoint;
        }
        else
        {
            var graphInfo=JObject.Parse(capturedRoute==null?graph:capturedRoute.Graphs[capturedRoute.Graphs.Count-1].Json);
            if((string)graphInfo["LevelId"]!=id)return null;
            graphSequence=(long)graphInfo["Seq"];
            layoutHash=HashText(graph);
        }
        var epoch=EnsureHostEpoch(net,level);
        var source=new HostCapture {Net=net,Pointer=epoch.Pointer,Build=epoch.BuildGeneration,Graph=graph,Number=activation?.Number??0};
        lock(Gate)
        {
            if(!HostManifests.TryGetValue(net,out var store) || !CurrentWorldManifest(store,context,epoch.Epoch,generation,id,seed))return null;
            source.Manifest=store.Active;
            source.NextId=CsfMobLive.NextRuntimeSyncId();
            source.Enabled=MultiplayerSettingsStorage.EnableMobsSync;
        }
        mobs=BuildManifestSnapshot(net,epoch.Epoch,out var revision);
        if(mobs==null)return null;
        var header=new WorldHeader {Source=source,Nonce=context.Nonce,SessionId=context.SessionId,RunId=context.RunId,Sequence=context.Sequence,
            Level=id,Seed=seed,Generation=generation,Epoch=epoch.Epoch,GraphSequence=graphSequence,
            GraphHash=layoutHash,CheckpointLayout=checkpointLayout,SeedPayload=seedPayload,MobHash=HashText(mobs),MobRevision=revision,Cx=hero.cx,Cy=hero.cy,SubLevel=level.isSubLevel};
        if(activation==null && NativeRoutes.TryGetValue(net,out var routes))header.LevelCounter=routes.LevelCounter;
        if(capturedRoute!=null)
        {
            header.RouteVersion=1;header.RouteHash=HashText(JsonConvert.SerializeObject(capturedRoute.Steps));
        }
        return FillWireWorldHeader(net,header) && LiveWorldAuthority(net,header)?header:null;
    }
    private static Task SendWorld(NetNode net,object connection,params string[] lines)=>SendWorldCore(net,connection,null,lines);
    private static async Task SendWorldCore(NetNode net,object connection,WorldHeader expected,string[] lines)
    {
        var gate=WorldSendGates.GetValue(connection,_=>new SemaphoreSlim(1,1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if(expected!=null && !IsTransferStillCurrent(net,connection,expected))return;
            var steam=(bool)NetField(net,"_useSteamTransport");
            var method=typeof(NetNode).GetMethod(steam?"SendLineToSteamClientSafe":"SendLineToClientSafe",InstanceFlags);
            foreach(var line in lines)
                await ((Task)method.Invoke(net,steam?new object[] {connection,line+"\n",null}:new object[] {connection,line+"\n"})).ConfigureAwait(false);
        }
        catch(Exception error){Log.Warning(error,"[CoopSyncFixes] World snapshot send failed");}
        finally {gate.Release();}
    }
    private static string[] BuildWorldTransfer(JoinContext context,WorldHeader header,string graph,string mobs)
    {
        var bytes=Encoding.UTF8.GetBytes(mobs);
        if(bytes.Length>16*1024*1024)throw new InvalidOperationException("Mob snapshot exceeds transfer capacity");
        const int chunkSize=96000;var count=(bytes.Length+chunkSize-1)/chunkSize;
        var nonce=TransferNonce(header,context.Nonce);
        var lines=new List<string> {$"CSFJLEVEL|{nonce}|{header.Epoch}|"+JsonConvert.SerializeObject(header)};
        if(header.RouteVersion==0 && !header.CheckpointLayout)lines.Add($"CSFJGRAPH|{nonce}|{header.Epoch}|"+graph);
        else if(header.RouteVersion!=0)
        {
            var graphs=Encoding.UTF8.GetBytes(graph);if(graphs.Length>16*1024*1024)throw new InvalidOperationException("Route bundle capacity exceeded");
            var blocks=(graphs.Length+chunkSize-1)/chunkSize;
            for(int i=0;i<blocks;i++)lines.Add($"CSFJGRAPHPART|{nonce}|{header.Epoch}|"+new JObject { ["hash"]=header.GraphHash,["transfer"]=header.TransferId,["i"]=i,["n"]=blocks,
                ["data"]=Convert.ToBase64String(graphs,i*chunkSize,Math.Min(chunkSize,graphs.Length-i*chunkSize)) }.ToString(Formatting.None));
        }
        for(int i=0;i<count;i++)
            lines.Add($"CSFJMOBPART|{nonce}|{header.Epoch}|"+
                new JObject { ["hash"]=header.MobHash,["revision"]=header.MobRevision,["i"]=i,["n"]=count,
                    ["transfer"]=header.TransferId,["data"]=Convert.ToBase64String(bytes,i*chunkSize,Math.Min(chunkSize,bytes.Length-i*chunkSize)) }.ToString(Formatting.None));
        return lines.ToArray();
    }
    private static void SendRequest(NetNode net,string line)
        =>typeof(NetNode).GetMethod("SendRaw",InstanceFlags).Invoke(net,new object[] {line});
    // HOST-07: a guest sends one world control per second (NextRequest=now+1000 below) plus one at each stage change.
    // CaptureWorld and the frozen resend are game-thread and bandwidth work, so each connection gets a burst of 10
    // controls and then one per 500 ms; a control over the budget is dropped and the guest's own retry repeats it.
    private sealed class WorldControlGate {public long RefillTick;public int Tokens=10;}
    private static readonly ConditionalWeakTable<object,WorldControlGate> WorldControlGates=new();
    private static bool ThrottleWorldControl(object connection)
    {
        var gate=WorldControlGates.GetValue(connection,_=>new WorldControlGate());var now=Environment.TickCount64;
        lock(gate)
        {
            if(gate.Tokens==10)gate.RefillTick=now;
            var refill=(now-gate.RefillTick)/500;
            if(refill>0){gate.Tokens=(int)Math.Min(10,gate.Tokens+refill);gate.RefillTick+=refill*500;}
            if(gate.Tokens==0)return true;
            gate.Tokens--;return false;
        }
    }
    // Host-only inputs that have no representation on protocol 112. Keep them
    // with the exact frozen header, never in a cache shared by different peers.
    private sealed class HostCapture
    {
        public NetNode Net;
        public JoinContext Connection;
        public MobManifest Manifest;
        public IntPtr Pointer;
        public int Build,NextId;
        public bool Enabled;
        public string Graph;
        public long Number,LeaseUntil;
    }
    private static bool SameCaptureOwner(WorldHeader a,WorldHeader b)=>
        a?.Source!=null && b?.Source!=null && a.Source.Net==b.Source.Net && a.Source.Connection==b.Source.Connection &&
        a.SessionId==b.SessionId && a.RunId==b.RunId && a.Sequence==b.Sequence && a.Nonce==b.Nonce &&
        a.RequestToken==b.RequestToken && a.Source.Number==b.Source.Number;
    private static bool LiveWorldAuthority(NetNode net,WorldHeader header)
    {
        if(!WireEnabled)return header.HostRunNonce==null && header.Floor==0;
        lock(WireSync(net))
            return WireStates.TryGetValue(net,out var state) && state.Host is {} host &&
                host.RunNonce==header.HostRunNonce && host.Epoch==header.Epoch && host.Generation==header.Generation &&
                host.Floor==header.Floor && host.SessionId==header.SessionId && host.RunId==header.RunId &&
                host.Sequence==header.Sequence && host.Level==header.Level &&
                BitConverter.DoubleToInt64Bits(host.Seed)==BitConverter.DoubleToInt64Bits(header.Seed);
    }
    private static bool ReuseWorldTransfer(NetNode net,WorldControl request,WorldTransferSlot slot,out int x,out int y)
    {
        x=y=0;
        if(Disabled("TRANSFERS") || slot?.Header is not {} header || header.Source is not {} source ||
            !request.Matches(header) || slot.Serial!=header.TransferId || slot.Cancelled || slot.FinishAcknowledged ||
            slot.LeaseUntil!=source.LeaseUntil || slot.LeaseUntil!=0 && Environment.TickCount64>=slot.LeaseUntil)return false;
        var context=request.Context;var activation=request.Activation;
        if(net!=source.Net || request.ConnectionContext!=source.Connection || context.Nonce!=header.Nonce ||
            context.SessionId!=header.SessionId || context.RunId!=header.RunId || context.Sequence!=header.Sequence ||
            header.ActivationOnly!=(activation!=null) || activation?.Token!=header.RequestToken ||
            activation!=null && (activation.Number!=source.Number || !ActivationTargetMatches(activation,header)))return false;
        if(!WorldSourceReady(context,out var hero,out var level,out var generation) ||
            generation!=header.Generation || level.HashlinkPointer!=source.Pointer || level.isSubLevel!=header.SubLevel ||
            level.map.id.ToString()!=header.Level || BitConverter.DoubleToInt64Bits(level.map.seed)!=BitConverter.DoubleToInt64Bits(header.Seed) ||
            !HostEpochs.TryGetValue(net,out var epoch) || epoch.Epoch!=header.Epoch || epoch.Pointer!=source.Pointer ||
            epoch.BuildGeneration!=source.Build || !LiveWorldAuthority(net,header))return false;
        lock(Gate)
        {
            if(CsfMobLive.LevelIdentityGeneration()!=source.Build || !HostManifests.TryGetValue(net,out var store) ||
                store.Active!=source.Manifest || !CurrentWorldManifest(store,context,header.Epoch,generation,header.Level,header.Seed) ||
                store.Active.Revision!=header.MobRevision || CsfMobLive.NextRuntimeSyncId()!=source.NextId ||
                MultiplayerSettingsStorage.EnableMobsSync!=source.Enabled || !SnapshotOwnersReady(store))return false;
        }
        // Graphs are immutable strings. A route can change independently of the
        // mob epoch, so compare the entire bundle, including intermediate steps.
        bool room=level.isSubLevel || level.isSecret;
        if(room && !header.CheckpointLayout)
        {
            if(header.RouteVersion!=1 || CaptureRouteBundle(net,level)!=source.Graph)return false;
        }
        else
        {
            string graph=null,seed=null;
            if(!room)ReadWorldLayout(net,header.Level,out graph,out seed);
            if(header.RouteVersion!=0 || graph!=source.Graph || seed!=header.SeedPayload)return false;
            if(header.CheckpointLayout && (activation?.RestoredCheckpoint!=header.GraphHash ||
                TwinCells.Pairs.PairNativeIO.RestoredCheckpoint(level)!=header.GraphHash))return false;
        }
        x=hero.cx;y=hero.cy;
        return true;
    }
    private sealed class WorldControl
    {
        public int Sender,Generation;
        public long Epoch,Revision,Transfer,Received,Expires;
        public object Connection;
        public JoinContext ConnectionContext,Context;
        public ActivationRequest Activation;
        public string Kind;
        public WorldTransferSlot PendingSlot;
        public bool Matches(WorldHeader header)=>(Kind=="CSFJREADY" || Kind=="CSFJDONE") && Epoch==header.Epoch &&
            MatchesWorldTransfer(header,Generation,Revision,Transfer);
    }
    private static object WorldConnection(NetNode net,int sender)
    {
        lock(CsfWire.ClientsLock(net))return CsfWire.Clients(net,CsfWire.Steam(net))[sender];
    }
    private static WorldTransferSlot PublishWorldCapture(WorldControl request,WorldTransferSlot previous,WorldHeader captured,string graph,string mobs)
    {
        var old=previous?.Header;
        var sameOwner=SameCaptureOwner(old,captured);
        var connection=request.Connection;
        // FreezeWorldTransfer compares wire revisions. A colliding host key
        // needs fresh bytes even when all those wire fields are unchanged.
        WorldTransferSlot slot;
        if(SameWorldRevision(old,captured) && (!sameOwner || previous.Serial!=old.TransferId || old.SeedPayload!=captured.SeedPayload ||
            old.CheckpointLayout!=captured.CheckpointLayout || old.Source.Manifest!=captured.Source.Manifest ||
            old.Source.Pointer!=captured.Source.Pointer || old.Source.Build!=captured.Source.Build ||
            old.Source.NextId!=captured.Source.NextId || old.Source.Enabled!=captured.Source.Enabled))
        {
            captured.TransferId=previous.Serial+1;
            slot=new WorldTransferSlot {Serial=captured.TransferId,Header=captured,
                Lines=BuildWorldTransfer(request.Context,captured,graph,mobs)};
            previous.Cancelled=true;WorldTransfers.AddOrUpdate(connection,slot);
        }
        else slot=FreezeWorldTransfer(connection,request.Context,captured,graph,mobs);
        if(slot!=previous)
        {
            if(!sameOwner)IssuedFinishes.Remove(connection);
            slot.LeaseUntil=sameOwner && !previous.FinishAcknowledged?previous.LeaseUntil:0;
            if(slot.LeaseUntil!=0)BeginHostJoinLease(captured.Source.Net,connection,slot);
        }
        return slot;
    }
    private static void ServeWorldControl(NetNode net,WorldControl request)
    {
        var connection=request.Connection;
        WorldTransfers.TryGetValue(connection,out var slot);
        if(request.Kind=="CSFJGET" && slot!=null && Volatile.Read(ref slot.Sending)!=0)
        {Interlocked.Increment(ref slot.Coalesced);return;}
        if(ThrottleWorldControl(connection))return;
        if(!ReuseWorldTransfer(net,request,slot,out var x,out var y))
        {
            var activation=request.Activation;
            // A guest in another room repeats its request every second for as long as the players are apart.
            // Decline it from the live level, without a full capture each time.
            if(activation!=null && WorldSourceReady(request.Context,out _,out var level,out var generation) &&
                !ActivationTargetsLevel(activation,level,generation))
            {
                DeferWorldControl(net,request,slot);
                return;
            }
            var captured=CaptureWorld(net,request.Context,activation,out var graph,out var mobs);
            if(captured==null || activation!=null && !ActivationTargetMatches(activation,captured))
            {
                bool first=request.Expires==0;
                DeferWorldControl(net,request,slot);
                if(!first || captured!=null)return;
                bool busy=!WorldSourceReady(request.Context,out _,out _,out _);
                if(busy)HoldHostJoinLease(slot);
                // A late join waits in the lobby, so any reason will do. A guest who stands in the world must not play on without
                // his partner's enemies when only the capture fails.
                if(busy || activation==null)SayWorldWait(net,request);
                return;
            }
            if(activation!=null)
            {
                captured.ActivationOnly=true;captured.RequestToken=activation.Token;
            }
            captured.Source.Connection=request.ConnectionContext;
            if(request.Expires!=0 && Environment.TickCount64>=request.Expires)return;
            if(slot!=null && (slot.Cancelled || slot.LeaseUntil!=0 && !slot.FinishAcknowledged &&
                Environment.TickCount64>=slot.LeaseUntil))return;
            x=captured.Cx;y=captured.Cy;
            slot=PublishWorldCapture(request,slot,captured,graph,mobs);
        }
        if(request.Expires!=0 && Environment.TickCount64>=request.Expires)return;
        var header=slot.Header;
        if(!request.Matches(header))
        {
            _=QueueFrozenWorld(net,connection,slot);
            return;
        }
        var approval=new JObject { ["generation"]=header.Generation,["revision"]=header.MobRevision,["transfer"]=header.TransferId,
            ["hash"]=header.MobHash,["x"]=x,["y"]=y,["level"]=header.Level }.ToString(Formatting.None);
        bool done=request.Kind=="CSFJDONE";
        if(done)GrantPeerWire(net,request.Sender,connection,header,true);
        BeginHostJoinLease(net,connection,slot);
        _=QueueWorldControl(net,connection,slot,$"{(done?"CSFJFINISH":"CSFJACCEPT")}|{TransferNonce(header,header.Nonce)}|{header.Epoch}|"+approval);
    }
    private static bool ReadWorldLine(NetNode __instance,string line,int? senderId,ref bool __result,ref string forwardLine)
    {
        if(ReadRoomNotice(__instance,line,senderId)){__result=true;forwardLine=null;return false;}
        if(line==null || !line.StartsWith("CSFJ",StringComparison.Ordinal))return true;
        __result=true;forwardLine=null;
        try
        {
            var parts=line.Split(new[] {'|'},4);
            if(parts.Length<2)throw new InvalidOperationException("Malformed world control");
            if(__instance.IsHost)
            {
                if(!senderId.HasValue)return false;
                var received=Environment.TickCount64;
                var connection=WorldConnection(__instance,senderId.Value);
                if(connection==null || !HostConnections.TryGetValue(connection,out var context))return false;
                ActivationRequest activation=null;var requestNonce=parts[1].Split('.');
                if(requestNonce[0]!=context.Nonce || requestNonce.Length>2)return false;
                if(parts[0]=="CSFJACT")
                {
                    if(parts.Length!=4 || parts[3].Length>4096)return false;
                    activation=JsonConvert.DeserializeObject<ActivationRequest>(parts[3]);
                    if(activation==null || activation.Number<=0 || !Guid.TryParseExact(activation.Token,"N",out _) || string.IsNullOrEmpty(activation.Level) ||
                        activation.Level.Length>128 || activation.Generation<=0 || !double.IsFinite(activation.Seed) ||
                        !ActivationContext(context,activation).Matches(Coordinator.GetMethod("GetCurrentHostDescriptor",Flags).Invoke(null,null)))return false;
                    if(ActivationRequests.TryGetValue(connection,out var previousActivation))
                    {
                        if(activation.Number<previousActivation.Number || activation.Number==previousActivation.Number && activation.Token!=previousActivation.Token)return false;
                        if(activation.Number>previousActivation.Number)ReleaseActivationLease(__instance,connection,previousActivation);
                    }
                    ActivationRequests.Remove(connection);ActivationRequests.Add(connection,activation);
                }
                else if(requestNonce.Length==2)
                {
                    if(!ActivationRequests.TryGetValue(connection,out activation) || activation.Token!=requestNonce[1])return false;
                }
                else if(!context.LateJoin)return false;
                if(parts[0]=="CSFJFINISHACK")
                {
                    if(AcknowledgeIssuedFinish(__instance,connection,parts))CancelWorldRetry(__instance,connection,activation,true);
                    return false;
                }
                if(parts[0] is not ("CSFJGET" or "CSFJACT" or "CSFJREADY" or "CSFJDONE"))return false;
                var request=new WorldControl {Sender=senderId.Value,Connection=connection,ConnectionContext=context,Received=received,
                    Context=activation==null?context:ActivationContext(context,activation),Activation=activation,Kind=parts[0]};
                if(parts[0] is "CSFJREADY" or "CSFJDONE")
                {
                    if(parts.Length!=4)return false;
                    var readiness=parts[3].Split(',');
                    if(readiness.Length!=3)return false;
                    request.Epoch=long.Parse(parts[2],CultureInfo.InvariantCulture);
                    request.Generation=int.Parse(readiness[0],CultureInfo.InvariantCulture);
                    request.Revision=long.Parse(readiness[1],CultureInfo.InvariantCulture);
                    request.Transfer=long.Parse(readiness[2],CultureInfo.InvariantCulture);
                }
                CancelWorldRetry(__instance,connection);
                ServeWorldControl(__instance,request);
                return false;
            }
            if(!PendingWorld(__instance,out var state) || !ClientConnections.TryGetValue(__instance,out var client) ||
                (state.ActivationOnly?client.Nonce+"."+state.Request.Token:client.Nonce)!=parts[1] || !LocalActivationCurrent(state))return false;
            if(parts.Length!=4)throw new InvalidOperationException("Incomplete world control");
            if(parts[0]=="CSFJWAIT")
            {
                if(!__instance.PeerSupports(1,TwinCells.Network.Extension113.JoinWait1))return false;
                state.Started=Environment.TickCount64;
                if(!state.HostBusy){state.HostBusy=true;Log.Information("[CoopSyncFixes] The host cannot take this join in yet, waiting");}
                return false;
            }
            var epochValue=long.Parse(parts[2],CultureInfo.InvariantCulture);
            if(parts[0]=="CSFJLEVEL")
            {
                var headerTick=ModEntry.TraceLevelLoads?Environment.TickCount64:0;
                var header=JsonConvert.DeserializeObject<WorldHeader>(parts[3]);
                var identity=state.ActivationOnly?ActivationContext(client,state.Request):client;
                if(header==null || header.Nonce!=client.Nonce || header.ActivationOnly!=state.ActivationOnly ||
                    state.ActivationOnly && (header.RequestToken!=state.Request.Token || !ActivationTargetMatches(state.Request,header)) ||
                    header.SessionId!=identity.SessionId || header.RunId!=identity.RunId ||
                    header.Sequence!=identity.Sequence || header.Epoch!=epochValue || string.IsNullOrWhiteSpace(header.Level) || header.Level.Length>128 ||
                    header.Generation<=0 || header.Epoch<=0 || header.TransferId<=0 || !double.IsFinite(header.Seed))throw new InvalidOperationException("Invalid world identity");
                if(!ValidWireHeader(__instance,header))return false;
                if (header.CheckpointLayout && (!state.ActivationOnly || header.RouteVersion!=0 ||
                    header.GraphHash==null || header.GraphHash!=state.Request.RestoredCheckpoint ||
                    header.GraphHash!=TwinCells.Pairs.PairNativeIO.RestoredCheckpoint(Game.Class.ME?.hero?._level))) return false;
                if(header.RouteVersion!=0 && header.RouteVersion!=1 || header.SubLevel && header.RouteVersion!=1 && !header.CheckpointLayout || header.RouteVersion==1 && (header.RouteHash?.Length!=64))throw new InvalidOperationException("Missing supported sublevel route");
                if(state.Header!=null && state.Header.Epoch>header.Epoch)return false;
                if(!Disabled("TRANSFERS") && state.Header?.Epoch==header.Epoch && (state.Header.MobRevision>header.MobRevision || state.Header.GraphSequence>header.GraphSequence || state.Header.TransferId>header.TransferId))return false;
                if(!Disabled("TRANSFERS") && state.Header?.Epoch==header.Epoch && state.Header.TransferId==header.TransferId &&
                    (!SameWorldRevision(state.Header,header) || state.Header.MobHash!=header.MobHash))throw new InvalidOperationException("Snapshot transfer identity changed");
                if(state.Header==null || state.Header.Epoch!=header.Epoch || state.Header.GraphHash!=header.GraphHash)
                {
                    state.Header=header;state.Graph=null;state.Route=null;state.RouteCursor=-1;state.RouteExpected=IntPtr.Zero;state.RoutePortal=null;state.RouteRootApplied=false;state.RouteLoadingSlot=0;state.RouteAppliedSlots.Clear();state.GraphParts.Clear();state.GraphPartCount=state.GraphPartBytes=0;
                    state.Manifest=null;state.MobParts.Clear();state.MobPartCount=0;state.MobPartBytes=0;state.ManifestApplied=false;state.Routed=false;state.GraphApplied=header.CheckpointLayout;state.Accepted=false;state.SpawnApplied=false;
                    Log.Information("[CoopSyncFixes] Join target level={Level} seed={Seed} epoch={Epoch}",header.Level,header.Seed,header.Epoch);
                }
                else if(Disabled("TRANSFERS")?state.Header.MobRevision!=header.MobRevision:state.Header.TransferId!=header.TransferId)
                {state.Header=header;state.GraphParts.Clear();state.GraphPartCount=state.GraphPartBytes=0;state.Manifest=null;state.MobParts.Clear();state.MobPartCount=0;state.MobPartBytes=0;state.ManifestApplied=false;state.Accepted=false;state.SpawnApplied=false;}
                if(headerTick!=0 && ReferenceEquals(state.Header,header))state.LoadSyncHeaderTick=headerTick;
            }
            else if(parts[0]=="CSFJGRAPHPART" && state.Header?.Epoch==epochValue && state.Header.RouteVersion==1)
            {
                var part=JObject.Parse(parts[3]);
                if((long?)part["transfer"]!=state.Header.TransferId || (string)part["hash"]!=state.Header.GraphHash)return false;
                if(state.Graph!=null && state.Route!=null)return false;
                var index=(int)part["i"];var count=(int)part["n"];var data=(string)part["data"];
                if(count<1 || count>175 || index<0 || index>=count || data==null || data.Length>128000 || state.GraphPartCount!=0 && state.GraphPartCount!=count)throw new InvalidOperationException("Invalid route bundle chunk");
                var block=Convert.FromBase64String(data);
                if(state.GraphParts.TryGetValue(index,out var prior)){if(!CryptographicOperations.FixedTimeEquals(prior,block))throw new InvalidOperationException("Route bundle chunk changed");}
                else {state.GraphParts[index]=block;state.GraphPartBytes+=block.Length;}
                state.GraphPartCount=count;if(state.GraphPartBytes>16*1024*1024)throw new InvalidOperationException("Route bundle capacity exceeded");
                if(state.GraphParts.Count==count)
                {
                    var joined=new byte[state.GraphPartBytes];var offset=0;for(int i=0;i<count;i++){var item=state.GraphParts[i];Buffer.BlockCopy(item,0,joined,offset,item.Length);offset+=item.Length;}
                    if(Convert.ToHexString(SHA256.HashData(joined))!=state.Header.GraphHash)throw new InvalidOperationException("Route bundle checksum mismatch");
                    var text=Encoding.UTF8.GetString(joined);state.Route=ValidateRouteBundle(text,state.Header);state.Graph=text;
                    state.GraphParts.Clear();state.GraphPartBytes=0;
                    if(state.ActivationOnly){state.GraphApplied=true;state.RouteCursor=state.Route.Steps.Count;}else PinRouteSlot(state,0);
                }
            }
            else if(parts[0]=="CSFJGRAPH" && state.Header?.Epoch==epochValue)
            {
                if(parts[3].Length>1000000 || HashText(parts[3])!=state.Header.GraphHash)throw new InvalidOperationException("World graph checksum mismatch");
                var info=JObject.Parse(parts[3]);
                if((string)info["LevelId"]!=state.Header.Level || (long)info["Seq"]!=state.Header.GraphSequence)throw new InvalidOperationException("World graph identity mismatch");
                state.Graph=parts[3];if(state.ActivationOnly)state.GraphApplied=true;else PinWorldCaches(state);
            }
            else if(parts[0]=="CSFJMOBPART" && state.Header?.Epoch==epochValue && !state.ManifestApplied && state.Manifest==null)
            {
                var part=JObject.Parse(parts[3]);
                if((string)part["hash"]!=state.Header.MobHash || (long)part["revision"]!=state.Header.MobRevision || (long?)part["transfer"]!=state.Header.TransferId)return false;
                var index=(int)part["i"];var count=(int)part["n"];var text=(string)part["data"];
                if(count<1 || count>175 || index<0 || index>=count || text==null || text.Length>128000 ||
                    state.MobPartCount!=0 && state.MobPartCount!=count)throw new InvalidOperationException("Invalid mob snapshot chunk");
                var chunk=Convert.FromBase64String(text);
                if(state.MobParts.TryGetValue(index,out var previous))
                {if(!CryptographicOperations.FixedTimeEquals(previous,chunk))throw new InvalidOperationException("Mob snapshot chunk changed");}
                else {state.MobParts.Add(index,chunk);state.MobPartBytes+=chunk.Length;}
                state.MobPartCount=count;
                if(state.MobPartBytes>16*1024*1024)throw new InvalidOperationException("Mob snapshot transfer exceeded capacity");
                if(state.MobParts.Count==count)
                {
                    var assembled=new byte[state.MobPartBytes];var offset=0;
                    for(int i=0;i<count;i++){var block=state.MobParts[i];Buffer.BlockCopy(block,0,assembled,offset,block.Length);offset+=block.Length;}
                    if(Convert.ToHexString(SHA256.HashData(assembled))!=state.Header.MobHash)throw new InvalidOperationException("Mob snapshot checksum mismatch");
                    var manifest=JsonConvert.DeserializeObject<MobManifest>(Encoding.UTF8.GetString(assembled));
                    ValidateManifest(manifest,state.Header);state.Manifest=manifest;state.MobParts.Clear();state.MobPartBytes=0;
                }
            }
            else if(parts[0]=="CSFJACCEPT" && state.Header?.Epoch==epochValue && state.GraphApplied && state.ManifestApplied && AtWorldTarget(state.Header))
            {
                var accepted=JObject.Parse(parts[3]);
                if(!MatchesWorldTransfer(state.Header,(int)accepted["generation"],(long)accepted["revision"],(long)accepted["transfer"],(string)accepted["hash"]))return false;
                if((string)accepted["level"]!=state.Header.Level)throw new InvalidOperationException("Approved spawn world mismatch");
                state.AnchorX=(int)accepted["x"];state.AnchorY=(int)accepted["y"];
                if(!state.Accepted)state.NextRequest=0;
                state.Accepted=true;state.Finalizing=true;
            }
            else if(parts[0]=="CSFJFINISH" && state.Header?.Epoch==epochValue && state.SpawnApplied && AtWorldTarget(state.Header))
            {
                var finished=JObject.Parse(parts[3]);
                if(!MatchesWorldTransfer(state.Header,(int)finished["generation"],(long)finished["revision"],(long)finished["transfer"],(string)finished["hash"]))return false;
                if(!OpenClientWire(__instance,state))return false;
                state.Complete=true;state.LocalPointer=dc.pr.Game.Class.ME.hero._level.HashlinkPointer;state.LocalBuild=ClientBuild(__instance);
                if(ModEntry.TraceLevelLoads && state.LoadSyncHeaderTick!=0)
                {
                    var headerTick=state.LoadSyncHeaderTick;
                    state.LoadSyncHeaderTick=0;
                    ModEntry.RecordLevelSnapshot(__instance,state.Header.Level,state.Header.TransferId,headerTick);
                }
                if(!state.ActivationOnly)
                {
                    __instance.LevelAssetReadAheadAllowed=true;
                    Lobby.GetMethod("SendRunReadyFromHero",Flags).Invoke(null,null);
                }
                SendRequest(__instance,$"CSFJFINISHACK|{TransferNonce(state.Header,client.Nonce)}|{state.Header.Epoch}|{state.Header.Generation},{state.Header.MobRevision},{state.Header.TransferId}");
                Log.Information("[CoopSyncFixes] World join completed level={Level} epoch={Epoch}",state.Header.Level,state.Header.Epoch);
            }
        }
        catch(Exception error)
        {
            // Tested here, not before the work: the reader can frame the restart in between.
            // The connection stays for the world that the restart opens.
            if(__instance.OldWorldCut){Log.Information("[CoopSyncFixes] Ignoring a world line cut by a restart: {Reason}",error.Message);return false;}
            Log.Warning(error,"[CoopSyncFixes] Rejecting world join");
            RejectedConnections.GetValue(__instance,_=>new object());__result=false;
        }
        return false;
    }
    private static void PinWorldCaches(WorldJoin state)
    {
        var header=state.Header;
        if(state.Route!=null){PinRouteSlot(state,state.RouteLoadingSlot);return;}
        PinOneWorldGraph(header.Level,header.SeedPayload,state.Graph);
    }
    private static void PinOneWorldGraph(string level,string seedPayload,string graphText)
    {
        var seedParts=seedPayload.Split('|');
        if(seedParts.Length!=3 || seedParts[0]!=level)throw new InvalidOperationException("World seed identity mismatch");
        var seed = new GameDataSync.RemoteLevelSeedSync
        {
            Seed = double.Parse(seedParts[2], CultureInfo.InvariantCulture),
            Seq = long.Parse(seedParts[1], CultureInfo.InvariantCulture)
        };
        var graph = JsonConvert.DeserializeObject<GameDataSync.LevelGraphSync>(graphText);
        if (graph == null || graph.LevelId != level)
            throw new InvalidOperationException("World graph identity mismatch");
        graph.ReceivedAtTick = Environment.TickCount64;
        GameDataSync.PinWorldLevelPair(level, seed, graph);
    }
    private static bool AtWorldTarget(WorldHeader header)
    {
        WorldJoin routed=null;
        if(header.RouteVersion==1 && (!WorldJoins.TryGetValue(ModEntry._net,out routed) || routed.Header!=header || routed.Route==null ||
            !routed.ActivationOnly && (routed.RouteCursor!=routed.Route.Steps.Count || routed.RouteExpected!=IntPtr.Zero)))return false;
        var level=dc.pr.Game.Class.ME?.hero?._level;
        return level?.map!=null && SecretSnapshotSafe(dc.pr.Game.Class.ME,level.map) && level.isSubLevel==header.SubLevel &&
            (header.RouteVersion!=1 || SameRouteMap(DescribeRouteMap(level.map),routed.Route.Target)) &&
            level.map.id?.ToString()==header.Level && BitConverter.DoubleToInt64Bits(level.map.seed)==BitConverter.DoubleToInt64Bits(header.Seed) &&
            CsfMobCalls.LevelToken(level)==header.Generation &&
            (CsfMobLive.LevelIdentityReady() && CsfMobLive.CurrentLevel()?.HashlinkPointer==level.HashlinkPointer &&
                CsfMobLive.LevelIdentityToken()==header.Generation || !MS.MobSyncActive);
    }
    // The local option clears the mob registry. World joins still authenticate the
    // physical hero branch, map seed, generation and run ticket before applying rewards.
    private static bool WorldRegistryReady(Level level)=>CsfMobLive.LevelIdentityReady() &&
        CsfMobLive.CurrentLevel()?.HashlinkPointer==level.HashlinkPointer || !MS.MobSyncActive;
    private static Delegate WorldLoadHook;
    private static void RegisterJoinLevelSeedHook()
    {
        // Generated native hook delegates reference runtime CoreLib directly. Build the adapter
        // from their actual runtime signature instead of mixing CoreLib and reference facades.
        var hookType=typeof(dc.pr.Hook_Game);// M1 NAME (D-M1-05): the hook type by typeof
        var eventInfo=HookHub.Event(hookType,nameof(dc.pr.Hook_Game.loadMainLevel));var signature=eventInfo.EventHandlerType.GetMethod("Invoke");// M1 TARGET: the event designator
        var parameters=signature.GetParameters();var types=new Type[parameters.Length];
        for(int i=0;i<types.Length;i++)types[i]=parameters[i].ParameterType;
        var method=new DynamicMethod("CoopSyncJoinLoad",signature.ReturnType,types,typeof(CoopSyncFixes),true);
        var il=method.GetILGenerator();
        var loadScope=il.DeclareLocal(typeof(GeneratedRouteLoadScope));
        var result=signature.ReturnType==typeof(void)?null:il.DeclareLocal(signature.ReturnType);
        il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldarg_3);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(BeginGeneratedRouteLoad),Flags));il.Emit(OpCodes.Stloc,loadScope);
        il.BeginExceptionBlock();
        // Ref<bool> is a ref struct and MUST remain on the stack; boxing it is invalid IL.
        for(int i=0;i<types.Length;i++)
        {
            if(i==5)
            {il.Emit(OpCodes.Ldarg,(short)3);il.Emit(OpCodes.Ldarg,(short)5);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(JoinForcedSeed),Flags));}
            else il.Emit(OpCodes.Ldarg,(short)i);
        }
        il.Emit(OpCodes.Callvirt,types[0].GetMethod("Invoke"));if(result!=null)il.Emit(OpCodes.Stloc,result);
        il.BeginFinallyBlock();il.Emit(OpCodes.Ldloc,loadScope);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(EndGeneratedRouteLoad),Flags));il.EndExceptionBlock();
        if(result!=null)il.Emit(OpCodes.Ldloc,result);il.Emit(OpCodes.Ret);
        WorldLoadHook=method.CreateDelegate(eventInfo.EventHandlerType);
        RuntimeHelpers.PrepareDelegate(WorldLoadHook);
        HookHub.AddEvent(ModuleId.SyncFixes,eventInfo,WorldLoadHook,HookHub.Method(typeof(CoopSyncFixes),nameof(BeginGeneratedRouteLoad)));// M1 HOOK (migration design 1.4 item 6): the adapter calls BeginGeneratedRouteLoad first (build/partspass-rules.tsv addevent-probe)
    }
    private static int? JoinForcedSeed(dc.String id,int? forcedSeed)
    {
        if(PendingWorld(ModEntry._net,out var state) && state.Routed && (state.Route==null?state.Header?.Level:state.Route.Graphs[state.RouteLoadingSlot].Map.Level)==id?.ToString())
        {
            var seed=state.Route==null?state.Header.Seed:state.Route.Graphs[state.RouteLoadingSlot].Map.Seed;
            if(seed!=Math.Truncate(seed) || seed<int.MinValue || seed>int.MaxValue)throw new InvalidOperationException("Host map seed cannot be represented by native forcedSeed");
            forcedSeed=(int)seed;PinWorldCaches(state);
            AlignLevelCounter(Game.Class.ME,state.Header.LevelCounter);
        }
        return forcedSeed;
    }
    public void OnFrameUpdate(double dt)
    {
        RefreshPlayerColors();
        var net=ModEntry._net;
        ObserveCommittedSecretRoot();
        TickNativeRoutes(net);
        TickWireNotices(net);
        if(net!=null && !net.IsHost && net.IsAlive && WireStates.TryGetValue(net,out var wire))
        {
            bool off=!MS.MobSyncActive;
            if(Volatile.Read(ref wire.RetiredStoryReceipts)!=null || off && Volatile.Read(ref wire.ClientOpen))
                ConsumeStoryReceipts(net,wire,close:false,includeOpen:off);
        }
        EnsureClientActivation(net);
        TickRooms(net);
        TickHostJoinLeases(net);
        TickNativeTransitionGates();
        TickWorldRetry(net);
        if(!PendingWorld(net,out var state) || !net.IsAlive || !net.HasRemote)return;
        try
        {
            var now=Environment.TickCount64;
            if(!LocalActivationCurrent(state))return;
            // The host's lines wait in the queue while this game loads a level or stands still, so that time does not count either.
            if(state.Seen!=0 && now-state.Seen>1000)state.Started+=now-state.Seen;
            state.Seen=now;
            if(WorldEntryClosed(net,state)){state.Started=now;return;}
            if(!state.ActivationOnly && state.Header!=null && ModeOf(state) is var mode and not LobbySession.HostMode.Run)
            {LobbySession.LeaveHostMode(mode);return;}
            // The host's world is here, and only this player's own save slots hold the start (TryClaimClientAutoStartLocked).
            if(!state.ActivationOnly && state.Header!=null && state.Graph!=null && state.Manifest!=null && LobbySession.IsMultiplayerSaveMenuOpen)state.Started=now;
            // In a scene of his own, or downed, this player cannot finish a join, and an approved one holds the host's doors and ends
            // after 30 s. So he says that he is ready afterwards, and gives back an approval that came just before.
            bool ownScene=dc.pr.Game.Class.ME?.curCine is {} own && own is not LevelTransition;
            if(ownScene)
            {
                state.Started=now;
                if(state.ActivationOnly && state.Accepted && !state.SpawnApplied)state=RepeatClientActivation(net,state);
            }
            TickClientRoute(state);
            if(HostInOtherRoom(net,state))
            {
                // Players may stay in separate rooms of a floor for as long as they like, so this time is not a failing join.
                // The host has left the epoch of any earlier snapshot. Drop it, or its handshake keeps holding the doors of both.
                if(state.Header!=null)state=RepeatClientActivation(net,state);
                state.Started=now;
            }
            if(now-state.Started>120000)throw new InvalidOperationException("World join timed out");
            if(state.Accepted)
            {
                if(!state.SpawnApplied && AtWorldTarget(state.Header) && (dc.pr.Game.Class.ME.curCine==null || HoldJoiningTransition(dc.pr.Game.Class.ME.curCine)))
                {
                    if(state.ActivationOnly){state.SpawnApplied=true;}
                    else {
                    var entry=ModEntry.Instance;
                    if((bool)typeof(ModEntry).GetMethod("IsLocalBossIntroCineActive",Flags).Invoke(null,null) ||
                        (bool)typeof(ModEntry).GetMethod("IsLocalPlayerDowned",Flags).Invoke(null,null))return;
                    var joining=dc.pr.Game.Class.ME.hero;
                    if(joining._level.map.getRoomAt(state.AnchorX,state.AnchorY)==null)throw new InvalidOperationException("Approved spawn has no room in joined map");
                    joining.GetType().GetMethod("setPosCase").Invoke(joining,new object[] {state.AnchorX,state.AnchorY,null,null});
                    if(joining.cx!=state.AnchorX || joining.cy!=state.AnchorY)throw new InvalidOperationException("Native placement did not reach approved cell");
                    state.SpawnApplied=true;Lobby.GetField("_midRunJoinSpawnPending",Flags).SetValue(null,false);
                    typeof(ModEntry).GetMethod("MarkDiveNetGuardAfterSpawnOrRoomChange",InstanceFlags).Invoke(entry,null);
                    typeof(ModEntry).GetMethod("SendCurrentRoomTarget",InstanceFlags).Invoke(entry,new object[] {true});
                    Log.Information("[CoopSyncFixes] Applied epoch-approved join spawn at {X}:{Y} in {Level}",state.AnchorX,state.AnchorY,state.Header.Level);
                    }
                }
                if(state.SpawnApplied && now>=state.NextRequest)
                {
                    state.NextRequest=now+1000;
                    var context=ClientConnections.GetValue(net,_=>throw new InvalidOperationException("Missing connection context"));
                    SendRequest(net,$"CSFJDONE|{TransferNonce(state.Header,context.Nonce)}|{state.Header.Epoch}|{state.Header.Generation},{state.Header.MobRevision},{state.Header.TransferId}");
                }
                return;
            }
            if(state.Header!=null && state.GraphApplied && state.Manifest!=null && !state.ManifestApplied &&
                AtWorldTarget(state.Header) && ValidWireHeader(net,state.Header))
            {
                lock(Gate)CurrentIntents().BeforeManifest(state.Header);
                ApplyJoinManifest(state);
                if(state.ManifestApplied)state.NextRequest=0;
            }
            if(now>=state.NextRequest)
            {
                var ready=!ownScene && state.GraphApplied && state.ManifestApplied && state.Header!=null && AtWorldTarget(state.Header)
                    ?state.Header:null;
                if(ready!=null || state.Header==null || state.Graph==null && !state.GraphApplied || state.Manifest==null)
                {
                    state.NextRequest=now+1000;
                    var context=ClientConnections.GetValue(net,_=>throw new InvalidOperationException("Missing connection context"));
                    SendRequest(net,ready!=null
                        ?$"CSFJREADY|{TransferNonce(ready,context.Nonce)}|{ready.Epoch}|{ready.Generation},{ready.MobRevision},{ready.TransferId}"
                        :GetWorldRequest(context,state));
                }
            }
            if(state.ActivationOnly)return;
            var game=dc.pr.Game.Class.ME;var hero=game?.hero;
            if(state.Header==null || state.Graph==null || state.Routed || hero?._level?.map==null || hero.destroyed || hero.life<=0 || game.curCine!=null)return;
            if(AtWorldTarget(state.Header) && state.GraphApplied)return;
            if(game.isBossRush() || game.isTraining() || game.isScoring()){LobbySession.LeaveHostMode(LobbySession.HostMode.Other);return;}
            PinWorldCaches(state);state.Routed=true;
            Invoke("QuiesceForLevelTransition");
            var root=state.Route?.Root;Log.Information("[CoopSyncFixes] Routing late join to {Level} seed={Seed}",root?.Level??state.Header.Level,root?.Seed??state.Header.Seed);
            _=LevelTransition.Class.@goto((root?.Level??state.Header.Level).AsHaxeString());
        }
        catch(Exception error)
        {
            // Each transfer aborts once: a level activation is retired, a late join starts over. A pending
            // restart replaces the departing world: the guarded exit declines, the connection keeps its next world.
            if(state.ActivationOnly)state.Complete=true;else WorldJoins.Remove(net);
            Log.Warning(error,"[CoopSyncFixes] Aborting incomplete world join");
            LobbySession.AbortClientWorldSync(error.Message, net,
                static retired => RejectedConnections.GetValue(retired, static _ => new object()));
        }
    }
}
