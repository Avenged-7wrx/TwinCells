using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.pr;
using DeadCellsMultiplayerMod;
using Newtonsoft.Json;
using Serilog;

public sealed partial class CoopSyncFixes
{
    private sealed class ActivationRequest
    {
        public string Token,Level;public double Seed;public int Generation;
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)] public string RestoredCheckpoint;
        public Guid SessionId;public long RunId,Number;public int Sequence;
    }
    private static readonly ConditionalWeakTable<object,ActivationRequest> ActivationRequests=new();
    private sealed class ClientBuildStamp {public int Value;}
    private static readonly ConditionalWeakTable<NetNode,ClientBuildStamp> ClientBuilds=new();
    private static int ClientBuild(NetNode net)=>ClientBuilds.GetValue(net,_=>new ClientBuildStamp()).Value;
    private static long NextActivationRequest;
    private static string TransferNonce(WorldHeader header,string nonce)=>header?.ActivationOnly==true?nonce+"."+header.RequestToken:nonce;
    private static JoinContext ActivationContext(JoinContext connection,ActivationRequest request)=>new JoinContext {
        Nonce=connection.Nonce,SessionId=request.SessionId,RunId=request.RunId,Sequence=request.Sequence};
    private static bool ActivationRunMatches(WorldJoin state,JoinContext connection,object descriptor)
    {
        if(state.ActivationOnly)return state.Request!=null && JoinContext.RequestMatches(connection,state.Request,descriptor);
        if(state.Header==null)return connection.Matches(descriptor);
        return JoinContext.SameRun(state.Header.SessionId,state.Header.RunId,state.Header.Sequence,descriptor);
    }
    private static void EnsureClientActivation(NetNode net)
    {
        if(Disabled("WORLD") || Disabled("ACTIVATION") || net==null || net.IsHost || !net.IsAlive ||
            !ClientConnections.TryGetValue(net,out var context))return;
        var level=ActiveBranch();
        if(level?.map==null || !WorldRegistryReady(level))return;
        var descriptor=Coordinator.GetMethod("GetCurrentRemoteDescriptor",Flags).Invoke(null,null);
        if(descriptor==null)return;
        var build=ClientBuild(net);
        if(WorldJoins.TryGetValue(net,out var prior))
        {
            if(ActivationRunMatches(prior,context,descriptor))
            {
                if(!prior.ActivationOnly && !prior.Complete)return;
                if(prior.LocalPointer==level.HashlinkPointer && prior.LocalBuild==build && !NeedsWireRefresh(net,prior,level))return;
            }
        }
        else if(context.LateJoin && context.Matches(descriptor))return;
        var request=new ActivationRequest {Token=Guid.NewGuid().ToString("N"),Number=System.Threading.Interlocked.Increment(ref NextActivationRequest),Level=level.map.id.ToString(),Seed=level.map.seed,
            Generation=CsfMobCalls.LevelToken(level),SessionId=(Guid)Property(descriptor,"SessionId"),
            RunId=(long)Property(descriptor,"RunId"),Sequence=(int)Property(descriptor,"Sequence")};
        BeginClientActivation(net,request,level.HashlinkPointer,build);
    }
    private static WorldJoin BeginClientActivation(NetNode net,ActivationRequest request,IntPtr pointer,int build)
    {
        var state=new WorldJoin {ActivationOnly=true,Request=request,LocalPointer=pointer,LocalBuild=build,Started=Environment.TickCount64};
        CaptureExpectedWire(net,state);
        WorldJoins.Remove(net);WorldJoins.Add(net,state);return state;
    }
    // Same map, new request. Its higher number also makes the host drop the join lease of the abandoned one.
    private static WorldJoin RepeatClientActivation(NetNode net,WorldJoin prior)
    {
        var old=prior.Request;
        return BeginClientActivation(net,new ActivationRequest {Token=Guid.NewGuid().ToString("N"),Number=System.Threading.Interlocked.Increment(ref NextActivationRequest),
            Level=old.Level,Seed=old.Seed,Generation=old.Generation,SessionId=old.SessionId,RunId=old.RunId,Sequence=old.Sequence},prior.LocalPointer,prior.LocalBuild);
    }
    // True while the host is announced in another room of the floor this guest stands on: behind a Z door, in the Challenge
    // rift, or on the main map seen from one of them. Nobody can answer the activation there. A level, a seed or a room that
    // this floor does not have is a real divergence. A header newer than the announcement means that the host is back.
    private static bool HostInOtherRoom(NetNode net,WorldJoin state)
    {
        if(!WireEnabled || !state.ActivationOnly || !WireStates.TryGetValue(net,out var wire))return false;
        WireAuthority host;lock(WireSync(net))host=wire.Expected;
        var own=state.Request;
        if(host==null || host.SessionId!=own.SessionId || host.RunId!=own.RunId || host.Sequence!=own.Sequence ||
            state.Header is {} header && header.Epoch>=host.Epoch)return false;
        // An announcement never changes after it is published: walk the floor once for each, not on every frame.
        if(!ReferenceEquals(state.Announced,host)){state.Announced=host;state.HostElsewhere=OtherRoomOfFloor(host,own);}
        return state.HostElsewhere;
    }
    private static bool OtherRoomOfFloor(WireAuthority host,ActivationRequest own)
    {
        var seed=BitConverter.DoubleToInt64Bits(host.Seed);
        if(host.Generation==own.Generation && host.Level==own.Level && seed==BitConverter.DoubleToInt64Bits(own.Seed))return false;
        try
        {
            // The native game keeps every room of the current floor in subLevels, visited or not. Its save restores the list.
            var game=Game.Class.ME;var here=game.hero._level.HashlinkPointer;var rooms=game.subLevels;
            for(int i=0;i<rooms.length;i++)
                if(rooms.getDyn(i) is Level room && room.HashlinkPointer!=here && room.map is {} map && map.id.ToString()==host.Level &&
                    // A secret level's seed counts the levels that one process has generated. It differs after a late join.
                    (room.isSecret || BitConverter.DoubleToInt64Bits(map.seed)==seed && CsfMobCalls.LevelToken(room)==host.Generation))return true;
        }
        catch { /* A floor that cannot be read proves nothing. The join keeps its limit. */ }
        return false;
    }
    private static bool LocalActivationCurrent(WorldJoin state)
    {
        if(!state.ActivationOnly)return true;
        var descriptor=CsfRun.RemoteDescriptor();
        if(!ClientConnections.TryGetValue(ModEntry._net,out var context) || !ActivationRunMatches(state,context,descriptor))return false;
        var level=Game.Class.ME?.hero?._level;
        return level!=null && level.HashlinkPointer==state.LocalPointer && WorldRegistryReady(level) &&
            ClientBuild(ModEntry._net)==state.LocalBuild;
    }
    private static bool ActivationTargetMatches(ActivationRequest request,WorldHeader header)=>request!=null && header!=null &&
        request.Level==header.Level && request.Generation==header.Generation &&
        BitConverter.DoubleToInt64Bits(request.Seed)==BitConverter.DoubleToInt64Bits(header.Seed);
    private static bool ActivationTargetsLevel(ActivationRequest request,Level level,int generation)=>
        request.Generation==generation && BitConverter.DoubleToInt64Bits(request.Seed)==BitConverter.DoubleToInt64Bits(level.map.seed) &&
        request.Level==level.map.id.ToString();
    private static string GetWorldRequest(JoinContext context,WorldJoin state)
    {
        if (!state.ActivationOnly) return $"CSFJGET|{context.Nonce}";
        // The native ready callback can finish after the activation request was created.
        state.Request.RestoredCheckpoint = TwinCells.Pairs.PairNativeIO.RestoredCheckpoint(Game.Class.ME?.hero?._level);
        return $"CSFJACT|{context.Nonce}|0|"+JsonConvert.SerializeObject(state.Request);
    }

    // Game thread only. Keep the validated fields of at most one declined
    // control per connection. Never put a line back in the receive queue.
    private static readonly ConditionalWeakTable<NetNode,List<WorldControl>> WorldRetries=new();
    private static void CancelWorldRetry(NetNode net,object connection,ActivationRequest acknowledged=null,bool finish=false)
    {
        if(!WorldRetries.TryGetValue(net,out var pending))return;
        for(int i=pending.Count-1;i>=0;i--)
            if(pending[i].Connection==connection && (!finish || pending[i].Activation==acknowledged))
                pending.RemoveAt(i);
    }
    private static void DeferWorldControl(NetNode net,WorldControl request,WorldTransferSlot slot)
    {
        // A silent peer may already be leaving. Only the guest's own resend
        // can start another interval, even if the first capture was slow.
        if(request.Expires!=0 || !net.IsAlive || !request.Context.Matches(CsfRun.HostDescriptor()))return;
        request.Expires=request.Received+1000;
        if(Environment.TickCount64>=request.Expires)return;
        var context=request.Context;
        request.Context=new JoinContext {Nonce=context.Nonce,SessionId=context.SessionId,RunId=context.RunId,Sequence=context.Sequence};
        request.PendingSlot=slot;
        CancelWorldRetry(net,request.Connection);
        WorldRetries.GetOrCreateValue(net).Add(request);
    }
    private static bool CurrentWorldRetry(NetNode net,WorldControl request)
    {
        var connection=request.Connection;
        WorldTransfers.TryGetValue(connection,out var slot);
        var now=Environment.TickCount64;
        return now<request.Expires && net.IsAlive && WorldConnection(net,request.Sender)==connection &&
            HostConnections.TryGetValue(connection,out var context) && context==request.ConnectionContext &&
            context.Nonce==request.Context.Nonce && request.Context.Matches(CsfRun.HostDescriptor()) &&
            (request.Activation==null ? context.LateJoin && context.Matches(CsfRun.HostDescriptor()) :
                ActivationRequests.TryGetValue(connection,out var current) && current==request.Activation) &&
            slot==request.PendingSlot && (slot==null || !slot.Cancelled &&
                (slot.LeaseUntil==0 || slot.FinishAcknowledged || now<slot.LeaseUntil));
    }
    private static bool CanRetryWorld(NetNode net,WorldControl request)
    {
        // World sends start on the game thread. Leave the retry cancellable
        // here instead of queuing stale bytes behind an in-flight send.
        if(WorldSendGates.TryGetValue(request.Connection,out var gate) && gate.CurrentCount==0)return false;
        if(!WorldSourceReady(request.Context,out _,out var level,out var generation))return false;
        if(request.Activation is {} target && !ActivationTargetsLevel(target,level,generation))return false;
        var id=level.map.id.ToString();bool generated;
        if(level.isSubLevel || level.isSecret)
            generated=NativeRoutes.TryGetValue(net,out var route) && route.Root!=null && route.Maps.ContainsKey(level.map.HashlinkPointer);
        else
        {
            ReadWorldLayout(net,id,out var graph,out var seed);
            generated=!string.IsNullOrEmpty(graph) && !string.IsNullOrEmpty(seed);
        }
        if(!generated && (request.Activation?.RestoredCheckpoint is not {} checkpoint ||
            checkpoint!=TwinCells.Pairs.PairNativeIO.RestoredCheckpoint(level)))return false;
        if(!HostEpochs.TryGetValue(net,out var epoch) || epoch.Pointer!=level.HashlinkPointer)return false;
        if(WireEnabled)lock(WireSync(net))
            if(!WireStates.TryGetValue(net,out var state) || state.Host?.Epoch!=epoch.Epoch || state.Host.Generation!=generation)return false;
        lock(Gate)
        {
            if(!HostManifests.TryGetValue(net,out var store) ||
                !CurrentWorldManifest(store,request.Context,epoch.Epoch,generation,id,level.map.seed))return false;
            return SnapshotOwnersReady(store);
        }
    }
    private static void TickWorldRetry(NetNode net)
    {
        if(net==null || !net.IsHost || !WorldRetries.TryGetValue(net,out var pending))return;
        for(int i=pending.Count-1;i>=0;i--)
        {
            var request=pending[i];
            try
            {
                if(!CurrentWorldRetry(net,request)){pending.RemoveAt(i);continue;}
                if(!CanRetryWorld(net,request))continue;
                pending.RemoveAt(i);
                ServeWorldControl(net,request);
            }
            catch(Exception error)
            {
                pending.Remove(request);
                Log.Warning(error,"[CoopSyncFixes] Rejecting world join");
            }
            return; // one wake per frame, still subject to the normal control budget
        }
    }
}
