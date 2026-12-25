using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Newtonsoft.Json;
using dc.pr;
using TwinCells.Platform;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using CombatWire=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.CombatWire;
public sealed partial class CoopSyncFixes
{
    private const string EpochTag="MOBEPOCH|";
    private static bool WireEnabled=>!Disabled("WIREEPOCH");
    private static bool WireCoreReady => WireEnabled && !Disabled("WORLD") && !Disabled("TRANSFERS") && !Disabled("ACTIVATION");
    // Both ends compare equal offers. A required extension that failed to install on both would pass, so ask here too.
    private static bool Move2Installed;
    private static bool WireOperational() => RepairInitializationComplete && WireCoreReady && Move2Installed && CombatWire.Ready && CombatWire.PushReady && CombatWire.ControlReady;
    private sealed class WireTicket
    {
        public readonly string RunNonce,ConnectionNonce;public readonly long Epoch;public readonly int Generation,Floor;
        public WireTicket(string run,long epoch,int generation,int floor,string connection)
        {RunNonce=run;Epoch=epoch;Generation=generation;Floor=floor;ConnectionNonce=connection;}
        // Written only before publication. Parsed short headers carry syntax (Index) alone.
        public ulong Index;
        public long Transfer,Restart,Admission;
        // Immutable once published; two threads that race publish equal objects.
        internal CsfWireText Text;
    }
    // Published on the game thread, then treated as immutable. No native objects
    // or mutable WorldJoin state are ever read by the socket/parser threads.
    private sealed class WireAuthority
    {
        public string RunNonce,Level;public Guid SessionId;public long RunId,Epoch;public int Sequence,Generation,Floor;public double Seed;
        public WireTicket Ticket(string connection)=>new(RunNonce,Epoch,Generation,Floor,connection);
    }
    private sealed class WirePeer
    {
        public WireTicket Ticket;
        public string RequestToken;
        public bool Open;
        public object Connection;
        public WorldTransferSlot Slot;
    }
    // GrantPeerWire records every DONE. A repeat can arrive while QueueWorldControl
    // is still sending the first FINISH and decline to start a second write.
    // Preserve that grant only while its exact frozen slot is still current.
    private sealed class WireGrants : Dictionary<int,WirePeer>
    {
        public new WirePeer this[int id]
        {
            get => base[id];
            set
            {
                if(value.Open && TryGetValue(id,out var prior) && prior.Open && prior.Slot is {Cancelled:false} &&
                    prior.RequestToken==value.RequestToken && SameWire(prior.Ticket,value.Ticket) &&
                    prior.Ticket.ConnectionNonce==value.Ticket.ConnectionNonce &&
                    WorldTransfers.TryGetValue(prior.Connection,out var current) && current==prior.Slot)return;
                base[id]=value;
            }
        }
    }
    private readonly record struct StoryReceipt(WireTicket Ticket,WorldJoin Join,List<NetNode.MobDie> Deaths);
    private sealed class WireState
    {
        public WireAuthority Host,Expected;public WireTicket ClientTicket;public bool ClientOpen;public long NextNotice;
        public IntPtr DeferredLevel; public int DeferredGeneration,DeferredFloor;
        public ulong LastIndex;
        public WorldJoin BoundJoin;
        public NetNode BoundNode;
        // OpenClientWire publishes the adopted join before opening consumption.
        // Fail through ReadWorldLine's existing rejected-connection path if an
        // otherwise valid FINISH skipped the reliable ticket or crossed a cut.
        public WorldJoin StoryJoin
        {
            get;
            set
            {
                if(value!=null && (ClientTicket is not {Index:>0,Transfer:>0} ||
                    value.Header?.TransferId!=ClientTicket.Transfer ||
                    BoundJoin!=null && (BoundJoin!=value || !LiveClientTicket(BoundNode,this))))
                    throw new InvalidOperationException("FINISH without a matching CSFTICKET");
                field=value;
                if(value==null){BoundJoin=null;BoundNode=null;}
            }
        }
        public List<StoryReceipt> RetiredStoryReceipts;
        public readonly WireGrants Peers;
        // Host.Ticket("-") of the current Host values, kept between lines (CsfWire.HostStamp). Read and written under WireSync only.
        public WireTicket CsfStamp;

        public WireState():this(host:true){}
        // Guest admission needs a single ticket and has no host peer table.
        public WireState(bool host){if(host)Peers=new();}
    }
    private static readonly ConditionalWeakTable<NetNode,WireState> WireStates=new();internal static bool TryGetClientTicket(NetNode net,out object ticket,out bool open){if(!WireStates.TryGetValue(net,out var state)||state==null){ticket=null;open=false;return false;}ticket=state.ClientTicket;open=state.ClientOpen;return true;}// M1 (migration design 2.3 R1): the one internal accessor part 17 reads typed in place of WireStates' TryGetValue and WireState.ClientTicket/ClientOpen by reflection (no widening of the nested wire types); the ticket stays an opaque reference
    // Expose the published world values. The physical connection nonce remains private to CSF.
    internal static bool TryReadLootEpoch(NetNode net, out TwinCells.Modes.SharedLoot.CsfLootEpoch epoch)
    {
        epoch = default;
        if (!WireStates.TryGetValue(net, out var state)) return false;
        lock (WireSync(net))
        {
            if (net.IsHost && state.Host is { } host)
                epoch = new(host.RunNonce, host.Epoch, host.Generation, host.Floor, host.Level, host.Seed);
            else if (!net.IsHost && state.ClientOpen && state.ClientTicket is { } ticket && state.Expected is { } expected)
                epoch = new(ticket.RunNonce, ticket.Epoch, ticket.Generation, ticket.Floor, expected.Level, expected.Seed);
            else return false;
        }
        return true;
    }
    private sealed class RebuildWireScope {public RebuildWireScope Previous;public int Floor;}
    [ThreadStatic] private static RebuildWireScope RebuildWire;
    private sealed class WireReceiveScope
    {
        public object Sync;public WireTicket Ticket;
        internal readonly NetNode.DecodedMobTraffic Payload=new();
        internal List<NetNode.MobStateSnapshot> Binary;
        internal WireOrdered? BinaryOwner;
    }
    private static long WireAccepted,WireRejected,WireUnstamped,WireSent;
    private static object WireSync(NetNode net)=>CsfWire.Sync(net);
    // Managed snapshot for the story reducer. Never expose a mutable ticket or
    // synthesize one from a seat, seed or level name. No work on the mob path.
    internal static bool TryStoryTicket(NetNode net, int seat, Guid session, long run, int launch,
        out string level, out TwinCells.Story.StoryTicket snapshot)
    {
        level = null;
        snapshot = null;
        lock (WireSync(net))
        {
            if (!WireStates.TryGetValue(net, out var state)) return false;
            var authority = net.IsHost ? state.Host : state.Expected;
            if (authority == null || authority.SessionId != session || authority.RunId != run ||
                authority.Sequence != launch) return false;
            var ticket = net.IsHost
                ? (state.Peers.TryGetValue(seat, out var peer) && peer.Open && peer.Ticket.Index!=0 ? peer.Ticket : null)
                : (state.ClientOpen ? state.ClientTicket : null);
            if (!CsfWire.SameHost(authority, ticket) || !Guid.TryParseExact(ticket.RunNonce, "N", out var nonce) ||
                !Guid.TryParseExact(ticket.ConnectionNonce, "N", out var connection)) return false;
            level = authority.Level;
            snapshot = new TwinCells.Story.StoryTicket(nonce, ticket.Epoch, ticket.Generation, ticket.Floor, connection);
            return snapshot.Valid;
        }
    }
    private static bool SameWire(WireTicket a,WireTicket b)=>a!=null && b!=null && a.RunNonce==b.RunNonce &&
        a.Epoch==b.Epoch && a.Generation==b.Generation && a.Floor==b.Floor;
    // Indices belong to this process, not to an actor id. Keep the high-water mark
    // through reconnects, run replacements and world cuts. Never roll over to zero.
    private static readonly object WireIndexLock=new();
    private static ulong LastWireIndex=BitConverter.ToUInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
    private static bool AdvanceWireIndex(ref ulong last)
    {
        if(last==ulong.MaxValue)return false;
        ++last;return true;
    }
    private static ulong ReserveWireIndex()
    {
        lock(WireIndexLock)return AdvanceWireIndex(ref LastWireIndex)?LastWireIndex:0;
    }
    private static bool WireHex(ReadOnlySpan<char> digits,int count) =>
        digits.Length==count && digits.IndexOfAnyExcept("0123456789abcdef".AsSpan())<0;
    private static bool ReadWireIndex(ReadOnlySpan<char> digits,out ulong index)
    {
        index=0;
        return WireHex(digits,16) && ulong.TryParse(digits,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out index) && index!=0;
    }
    private static string AnnounceWire(WireTicket ticket) =>
        FormattableString.Invariant($"CSFTICKET|{ticket.Index:x16}|{ticket.RunNonce}|{ticket.Epoch}|{ticket.Generation}|{ticket.Floor}|{ticket.ConnectionNonce}|{ticket.Transfer}\n");

    private static bool ParseWireAnnouncement(string line,out WireTicket ticket)
    {
        ticket=null;
        if(line==null || line.Length>191)return false;
        var p=line.Split('|');
        if(p.Length!=8 || p[0]!="CSFTICKET" || !ReadWireIndex(p[1],out var index) ||
            !WireHex(p[2],32) || !WireHex(p[6],32) ||
            !long.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out var epoch) || epoch<=0 ||
            !int.TryParse(p[4],NumberStyles.None,CultureInfo.InvariantCulture,out var generation) || generation<=0 ||
            !int.TryParse(p[5],NumberStyles.None,CultureInfo.InvariantCulture,out var floor) || floor<=0 ||
            !long.TryParse(p[7],NumberStyles.None,CultureInfo.InvariantCulture,out var transfer) || transfer<=0)return false;
        var candidate=new WireTicket(p[2],epoch,generation,floor,p[6]){Index=index,Transfer=transfer};
        if(AnnounceWire(candidate)!=line+"\n")return false;
        ticket=candidate;return true;
    }

    // Admission changes even when the actor id and PT3R generation are reused.
    // Read these fences again under the enqueue monitor, including after B50 decode.
    private static bool CurrentWireLink(NetNode net,object connection,WireTicket ticket) =>
        ticket is {Index:>0,Transfer:>0} && ticket.Restart==net.LootRestartGeneration &&
        ticket.Admission==net.WireAdmission && !net.RestartPending && !net.RestartBarrierPending &&
        net.PairWorldOpen && (net.CurrentPairLink is not {} link || ReferenceEquals(link.Peer,connection));

    private static bool LiveHostPeer(NetNode net,WireState state,WirePeer peer) =>
        peer is {Open:true,Connection:not null} && CsfWire.SameHost(state.Host,peer.Ticket) &&
        HostConnections.TryGetValue(peer.Connection,out var link) && link.Nonce==peer.Ticket.ConnectionNonce &&
        CurrentWireLink(net,peer.Connection,peer.Ticket) &&
        (peer.Slot==null || IssuedWireCurrent(peer));

    // A retry can refresh the manifest between FINISH and its ACK. Keep the
    // issued grant only where AcknowledgeIssuedFinish would accept that ACK.
    // A new ACT can invalidate it even before the next capture is ready.
    private static bool IssuedWireCurrent(WirePeer peer)
    {
        if(!IssuedFinishes.TryGetValue(peer.Connection,out var issued) || issued.Slot!=peer.Slot ||
            !WorldTransfers.TryGetValue(peer.Connection,out var slot) || slot.Cancelled ||
            slot!=peer.Slot && !SameCaptureOwner(peer.Slot.Header,slot.Header))return false;
        if(!ActivationRequests.TryGetValue(peer.Connection,out var active))return peer.RequestToken==null;
        return active.Token==peer.RequestToken && active.Number==peer.Slot.Header.Source?.Number;
    }

    private static bool LiveClientTicket(NetNode net,WireState state) => LiveClientTicket(net,state,state.ClientTicket);
    private static bool LiveClientTicket(NetNode net,WireState state,WireTicket ticket) =>
        CsfWire.SameHost(state.Expected,ticket) && CurrentWireLink(net,null,ticket) &&
        ClientConnections.TryGetValue(net,out var link) && link.Nonce==ticket.ConnectionNonce &&
        (state.BoundJoin==null || WorldJoins.TryGetValue(net,out var current) && current==state.BoundJoin &&
            current.Header?.TransferId==ticket.Transfer && current.ManifestApplied);

    // Ordered HandleLine dispatch. Only a frozen, adopted manifest can bind a new
    // index. Keep a high-water mark on the physical guest even across world cuts.
    internal static bool ReadWireTicket(NetNode net,string line)
    {
        if(net.IsHost || !WireCoreReady || !ParseWireAnnouncement(line,out var ticket) ||
            !ClientConnections.TryGetValue(net,out var context) || context.Nonce!=ticket.ConnectionNonce ||
            !WorldJoins.TryGetValue(net,out var join) || !join.ManifestApplied || join.Header is not {} header ||
            header.TransferId!=ticket.Transfer || header.Nonce!=context.Nonce || !ActivationRunMatches(join,context,CsfRun.RemoteDescriptor()) ||
            !LocalActivationCurrent(join) || !WireStates.TryGetValue(net,out var state))return true;
        lock(WireSync(net))
        {
            var current=state.ClientTicket;
            var expected=state.Expected;
            if(!SameWire(current,ticket) || current.ConnectionNonce!=ticket.ConnectionNonce ||
                !CsfWire.SameHost(expected,ticket) || expected.SessionId!=header.SessionId ||
                expected.RunId!=header.RunId || expected.Sequence!=header.Sequence ||
                header.HostRunNonce!=ticket.RunNonce || header.Epoch!=ticket.Epoch ||
                header.Generation!=ticket.Generation || header.Floor!=ticket.Floor ||
                !WorldJoins.TryGetValue(net,out var live) || live!=join || live.Header!=header)return true;
            if(current.Index!=0)
            {
                if(current.Index==ticket.Index && current.Transfer==ticket.Transfer && LiveClientTicket(net,state))return true;
                if(net.OldWorldCut)return true;
                // Two bindings for the same adopted transfer are a setup failure.
                net.ClearMobSyncQueues();state.ClientTicket=null;state.ClientOpen=false;state.StoryJoin=null;
                RejectedConnections.GetValue(net,static _=>new object());
                return false;
            }
            if(ticket.Index<=state.LastIndex || state.ClientOpen)return true;
            ticket.Restart=net.LootRestartGeneration;ticket.Admission=net.WireAdmission;
            if(!CurrentWireLink(net,null,ticket))return true;
            state.LastIndex=ticket.Index;state.BoundJoin=join;state.BoundNode=net;state.ClientTicket=ticket;
            return true;
        }
    }

    private static readonly ConditionalWeakTable<WorldTransferSlot,WireTicket> AnnouncedTickets=new();

    // QueueWorldControl has set IssuedFinishes and SendWorldCore holds this
    // connection's WorldSendGate. GrantPeerWire records DONE, but no traffic
    // is eligible until this prefix has admitted CSFTICKET to the same writer.
    // The returned Task is never waited on while holding a mob or receive lock.
    private static bool AddressWireFinish(NetNode net,object connection,string finish,ref Task result)
    {
        result=Task.CompletedTask;
        if(!WireCoreReady || !HostConnections.TryGetValue(connection,out var context) ||
            !IssuedFinishes.TryGetValue(connection,out var issued) || issued.Slot is not {} slot ||
            slot.Header is not {} header || header.Nonce!=context.Nonce || header.TransferId<=0 ||
            slot.Serial!=header.TransferId || !IsTransferStillCurrent(net,connection,header) ||
            !finish.StartsWith($"CSFJFINISH|{TransferNonce(header,context.Nonce)}|{header.Epoch}|",StringComparison.Ordinal) ||
            !WireStates.TryGetValue(net,out var state))return false;
        int id=0;WirePeer pending=null;WireTicket binding;bool fresh;
        lock(WireSync(net))
        {
            foreach(var pair in state.Peers)
                if(pair.Value.Open && pair.Value.Ticket.ConnectionNonce==context.Nonce &&
                    pair.Value.RequestToken==header.RequestToken){id=pair.Key;pending=pair.Value;break;}
            if(pending==null || !CsfWire.SameHost(state.Host,pending.Ticket) ||
                state.Host.SessionId!=header.SessionId || state.Host.RunId!=header.RunId ||
                state.Host.Sequence!=header.Sequence || header.HostRunNonce!=pending.Ticket.RunNonce || header.Epoch!=pending.Ticket.Epoch ||
                header.Generation!=pending.Ticket.Generation || header.Floor!=pending.Ticket.Floor)return false;
            fresh=!AnnouncedTickets.TryGetValue(slot,out binding);
            if(fresh)
            {
                binding=new WireTicket(header.HostRunNonce,header.Epoch,header.Generation,header.Floor,context.Nonce) {
                    Index=ReserveWireIndex(),Transfer=header.TransferId,Restart=net.LootRestartGeneration,Admission=net.WireAdmission};
                if(binding.Index==0)return false;
                AnnouncedTickets.Add(slot,binding);
            }
            if(!CurrentWireLink(net,connection,binding))return false;
            pending.Slot=slot;pending.Connection=connection;
        }
        if(WorldConnection(net,id)!=connection)return false;
        var steam=CsfWire.Steam(net);
        string announcement=AnnounceWire(binding);
        var write=(Task)CsfWire.Sender(steam).Invoke(net,steam?new object[]{connection,announcement,null}:new object[]{connection,announcement});
        if(write.IsCanceled || write.IsFaulted){result=write;return false;}
        lock(WireSync(net))
        {
            if(slot.Cancelled || !state.Peers.TryGetValue(id,out var live) || live!=pending ||
                !CsfWire.SameHost(state.Host,binding) || !CurrentWireLink(net,connection,binding))return false;
            pending.Ticket=binding;
        }
        // Every animation name so far goes ahead of each FINISH on this writer. A name that
        // the game thread adds from here on finds the published ticket. The guest treats
        // one that comes twice as a repeat.
        foreach(var definition in net.MobAnimDefinitions(binding.Generation))
        {
            var line=EncodeWire(binding,definition);
            CsfWire.Sender(steam).Invoke(net,steam?new object[]{connection,line,null}:new object[]{connection,line});
        }
        // A deferred send may cross a registry flush. Rearm after opening and
        // outside _sync. Duplicate DONE for the same slot must not rearm it.
        if(fresh && ModEntry._net==net)MS.MarkHostMobRegistryDirtyForRuntimeSpawn();
        return true;
    }

    private static bool MobLine(string line)=>line!=null && line.StartsWith("MOB",StringComparison.OrdinalIgnoreCase);
    private static void InitializeWireEpoch(Harmony harmony)
    {
        NetNode.WireCoreUnavailable=true;
        if(!WireEnabled)return;
        LobbySession.ContinuedRunCommitted+=ContinueWireWorld;
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(MS),nameof(MS.RebuildMobArray)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(BeginWireRebuild)),// M1 TARGET + HOOK (migration design 1.4)
            finalizer:HookHub.Finalizer(typeof(CoopSyncFixes),nameof(EndWireRebuild)));
        Patch(harmony,typeof(MS),nameof(MS.AssignHostNetIdsForRebuildLocked),nameof(CaptureWireFloor));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.QueueHostMobRegistryAfterRebuild),nameof(PublishHostWireEpoch));
        Patch(harmony,typeof(MS),nameof(MS.ResetMobTrackingLocked),nameof(CloseClientWireForReset));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.SendLineSafe)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(StampProducedMobLine)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.BroadcastLineSafe)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(FanoutWireBroadcast)));
        foreach(var method in new[] {nameof(NetNode.SendLineToClientSafe),nameof(NetNode.SendLineToSteamClientSafe)})// M1 TARGET (D-M1-23 c, accepted superset: an inline array of constants that the foreach iterates)
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),method),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(AddressWireToPeer)));
        foreach(var method in new[] {nameof(NetNode.ResolveSteamSendType),nameof(NetNode.IsDroppableTcpRealtimeLine),nameof(NetNode.IsRealtimeSteamLine)})
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),method),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ClassifyWireInner)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.TryHandleMobTrafficFastPath)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(KeepWireEventOrdered)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.TryHandleMobTrafficLineCore)),
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ValidateWireReceive)),
            postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(PreserveWireRelay)),
            finalizer:HookHub.Finalizer(typeof(CoopSyncFixes),nameof(ReleaseWireReceive)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.HandleLine)),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ReadWireNotice),HarmonyLib.Priority.First));
        foreach(var method in new[] {nameof(NetNode.CleanupHostClient),nameof(NetNode.CleanupHostSteamClient)})
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),method),prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(RetireWirePeer)));
        MS.ClientHitWireAdmission=new Func<NetNode,bool>(ClientHitMaySend);
        MS.ClientWireIndex=new Func<NetNode,ulong>(ClientWireIndex);
        NetNode.WireTicketReader=ReadWireTicket;
        NetNode.WireMobFloor=HostMobFloor;
        NetNode.WireOperational=WireOperational;
        NetNode.WireCoreUnavailable=!WireCoreReady;
        // Classification, validation, dictionary and floor of MOBMOVE2 all hang on the hooks above.
        Move2Installed=true;
        TwinCells.Network.Extensions113.MarkReady(TwinCells.Network.Extension113.Move2);
        CombatWire.Installed(CombatWire.Frames);
    }
    // The producer runs on the game thread, which is also the only one that publishes the authority.
    private static int HostMobFloor(NetNode net,int generation) =>
        WireStates.TryGetValue(net,out var state) && state.Host is {} host && host.Generation==generation ? host.Floor : 0;
    private static bool ClientHitMaySend(NetNode net) => ClientWireIndex(net)!=0;
    // The live ticket that numbers the guest's strikes, or 0. The game thread asks under the registry lock, so this
    // reads the ticket once and never takes WireSync. A strike during a restart waits instead of getting lost.
    private static ulong ClientWireIndex(NetNode net) => WireStates.TryGetValue(net,out var state) &&
        System.Threading.Volatile.Read(ref state.ClientOpen) && System.Threading.Volatile.Read(ref state.ClientTicket) is {} ticket &&
        LiveClientTicket(net,state,ticket) ? ticket.Index : 0;
    // ResetMobTrackingLocked already owns Gate and its prefix retires the ticket.
    // Send only at game-thread boundaries outside both locks. FlushMobHits itself
    // discards stale worlds and admissions. Never carry the batch across a close.
    private static void FlushGuestBranchHits()
    {
        if(ModEntry._net is { IsHost:false, IsAlive:true } net &&
            !Monitor.IsEntered(Gate) && !Monitor.IsEntered(WireSync(net)))
            net.FlushMobHits();
    }
    private static void BeginWireRebuild(out RebuildWireScope __state)
    {
        // Fresh entitiesPostCreate enters here directly. The cached branch path
        // already flushed before taking Gate and calling RebuildMobArray.
        FlushGuestBranchHits();
        __state=new RebuildWireScope {Previous=RebuildWire};RebuildWire=__state;
    }
    private static Exception EndWireRebuild(Exception __exception,RebuildWireScope __state)
    {if(__state!=null)RebuildWire=__state.Previous;return __exception;}
    private static void CaptureWireFloor()
    {if(RebuildWire!=null)RebuildWire.Floor=Math.Max(1,(int)Field("nextRuntimeSyncId"));}
    // LoadSave can build the mob registry before the host knows its loaded run identity.
    // Reuse the pinned registry once the Continue commit supplies that identity.
    private static void ContinueWireWorld(NetNode net)
    {
        if (!WireEnabled || net != ModEntry._net || !net.IsHost || dc.pr.Game.Class.ME?.curLevel is not { } level ||
            Field("currentLevel") is not Level tracked || tracked.HashlinkPointer != level.HashlinkPointer ||
            (int)Field("s_levelIdentityToken") <= 0) return;
        if (!WireStates.TryGetValue(net,out var state) || state.DeferredLevel != level.HashlinkPointer ||
            state.DeferredGeneration!=(int)Field("s_levelIdentityToken") || state.DeferredFloor<=0) return;
        PublishHostWireEpoch();
    }
    private static void PublishHostWireEpoch()
    {
        var net=ModEntry._net;var level=Field("currentLevel") as Level;
        if(net==null || !net.IsHost || level?.map==null)return;
        var epoch=HostEpochs.GetValue(net,_=>new HostEpoch());
        var state=WireStates.GetValue(net,_=>new WireState());
        var descriptor=Coordinator.GetMethod("GetCurrentHostDescriptor",Flags).Invoke(null,null);
        int generation=(int)Field("s_levelIdentityToken");
        int floor=RebuildWire?.Floor>0 ? RebuildWire.Floor :
            state.DeferredLevel==level.HashlinkPointer && state.DeferredGeneration==generation && state.DeferredFloor>0
                ? state.DeferredFloor : Math.Max(1,(int)Field("nextRuntimeSyncId"));
        if(descriptor==null)
        {
            state.DeferredLevel=level.HashlinkPointer; state.DeferredGeneration=generation; state.DeferredFloor=floor;
            return;
        }
        state.DeferredLevel=IntPtr.Zero; state.DeferredFloor=0;
        var session=(Guid)Property(descriptor,"SessionId");var run=(long)Property(descriptor,"RunId");var sequence=(int)Property(descriptor,"Sequence");
        epoch.Epoch++;
        epoch.Pointer=level.HashlinkPointer;epoch.BuildGeneration=(int)Field("s_levelIdentityGeneration");
        var old=state.Host;
        var authority=new WireAuthority {SessionId=session,RunId=run,Sequence=sequence,Epoch=epoch.Epoch,
            RunNonce=old!=null && old.SessionId==session && old.RunId==run && old.Sequence==sequence?old.RunNonce:Guid.NewGuid().ToString("N"),
            Generation=generation,Floor=floor,
            Level=level.map.id.ToString(),Seed=level.map.seed};
        lock(WireSync(net)){net.ClearMobSyncQueues();state.Host=authority;state.NextNotice=0;state.Peers.Clear();}
        if(RoomsReady)EnterRoom(level); // the manifest names the enemies by their places
        CaptureBootstrapManifest(net,level);
    }
    private static void CloseClientWireForReset()
    {
        var net=ModEntry._net;if(net==null || net.IsHost || !WireStates.TryGetValue(net,out var state))return;
        ConsumeStoryReceipts(net,state,close:true,includeOpen:true);
    }

    // The parser can close a ticket before the next game callback. Move only earned
    // receipts across that handoff, with the original admission and no native work.
    private static void RetireStoryReceipts(NetNode net,WireState state)
    {
        if(!state.ClientOpen || state.StoryJoin==null || !net.TryConsumeMobDies(out var deaths))return;
        deaths.RemoveAll(static death=>death.UserId!=1 || death.StoryReward is not ('W' or 'T' or 'C' or 'V'));
        if(deaths.Count==0){NetNode.ReleaseConsumedList(deaths);return;}
        var retired=state.RetiredStoryReceipts??new List<StoryReceipt>(1);
        retired.Add(new StoryReceipt(state.ClientTicket,state.StoryJoin,deaths));
        Volatile.Write(ref state.RetiredStoryReceipts,retired);
    }

    private static void DiscardRetiredStoryReceipts(WireState state)
    {
        if(state.RetiredStoryReceipts is not {} retired)return;
        Volatile.Write(ref state.RetiredStoryReceipts,null);
        foreach(var receipt in retired)NetNode.ReleaseConsumedList(receipt.Deaths);
    }

    private static void ConsumeStoryReceipts(NetNode net,WireState state,bool close,bool includeOpen)
    {
        StoryReceipt live=default;
        List<StoryReceipt> retired;
        lock(WireSync(net))
        {
            retired=state.RetiredStoryReceipts;
            Volatile.Write(ref state.RetiredStoryReceipts,null);
            if(includeOpen && state.ClientOpen && state.StoryJoin!=null && net.TryConsumeMobDies(out var deaths))
                live=new StoryReceipt(state.ClientTicket,state.StoryJoin,deaths);
            if(close){net.ClearMobSyncQueues();state.ClientTicket=null;state.ClientOpen=false;state.StoryJoin=null;}
        }
        try
        {
            if(retired!=null)foreach(var receipt in retired)ApplyStoryReceipts(net,receipt);
            if(live.Deaths!=null)ApplyStoryReceipts(net,live);
        }
        finally
        {
            if(retired!=null)foreach(var receipt in retired)NetNode.ReleaseConsumedList(receipt.Deaths);
            NetNode.ReleaseConsumedList(live.Deaths);
        }
    }

    private static void ApplyStoryReceipts(NetNode net,StoryReceipt receipt)
    {
        var (ticket,join,deaths)=receipt;
        if(!join.ManifestApplied || join.Header is not {} header ||
            ticket.RunNonce!=header.HostRunNonce || ticket.Generation!=header.Generation || ticket.Epoch!=header.Epoch ||
            !ClientConnections.TryGetValue(net,out var context) || context.Nonce!=ticket.ConnectionNonce ||
            !ActivationRunMatches(join,context,Coordinator.GetMethod("GetCurrentRemoteDescriptor",Flags).Invoke(null,null)))return;
        // A menu reset can unbuild the registry during credits. Use the same
        // admitted physical branch without requiring it to be a playing frame.
        var game=Game.Class.ME;
        var level=game?.hero?._level;
        if(level?.map==null || level.HashlinkPointer!=join.LocalPointer ||
            !SecretSnapshotSafe(game,level.map) || level.isSubLevel!=header.SubLevel ||
            level.map.id?.ToString()!=header.Level || BitConverter.DoubleToInt64Bits(level.map.seed)!=BitConverter.DoubleToInt64Bits(header.Seed) ||
            CsfMobCalls.LevelToken(level)!=header.Generation)return;
        foreach(var death in deaths)
            if(death.UserId==1 && death.Generation==ticket.Generation &&
                death.StoryReward is 'W' or 'T' or 'C' or 'V' && RewardMatchesManifest(join.Manifest,death))
                MS.ReceiveStoryReward(death.MobIndex,death.StoryReward);
    }
    private static bool RewardMatchesManifest(MobManifest manifest,NetNode.MobDie death)
    {
        if(death.MobIndex>manifest.HighWatermark)return true;
        foreach(var item in manifest.Entries)
            if(item.Id==death.MobIndex)
                return item.Type==death.Type && (!item.Dead || item.StoryReward==0 || item.StoryReward==death.StoryReward);
        return false;
    }
    private static string NormalizeMobWireLine(string inner)
    {
        // Only a MOBATTACK| line can come out different, so only such a line reads the switch (per call, as before).
        // A null line stays on the original expression: it throws or returns null exactly as it did.
        if(inner!=null && !inner.StartsWith("MOBATTACK|",StringComparison.OrdinalIgnoreCase))return inner;
        return !Disabled("ATTACKALIAS") && inner.StartsWith("MOBATTACK|",StringComparison.OrdinalIgnoreCase)?"MOBATK|"+inner.Substring(10):inner;
    }
    // A single-peer send resolves back to the full live ticket by index on
    // addressing. Multi-peer fan-out keeps its private full-world placeholder.
    private static string EncodeWire(WireTicket ticket,string inner)
    {
        var text=CsfWireText.Of(ticket);var body=NormalizeMobWireLine(inner);
        var line=string.Concat(text.Header,body);
        if(text.Decoded!=null && body!=null)CsfWireLocal.Get().Keep(line,text.Decoded,body,CsfWire.InnerFits(body));
        return line;
    }

    private static bool DecodeWire(string line,out WireTicket ticket,out string inner)
    {
        ticket=null;inner=null;
        if(line==null || line.Length<=26 || line[25]!='|' || !line.StartsWith(EpochTag,StringComparison.Ordinal))return false;
        var local=CsfWireLocal.Get();
        if(!local.Find(line,out var decoded,out var raw,out var fits))
        {
            decoded=local.Header(line,25);if(decoded==null)return false;
            raw=line.Substring(26);fits=CsfWire.InnerFits(raw);local.Keep(line,decoded,raw,fits);
        }
        if(!fits)return false;
        inner=NormalizeMobWireLine(raw);ticket=decoded;return true;
    }
    private static bool StampProducedMobLine(NetNode __instance,ref string line,ref Task __result)
    {
        if(!MobLine(line))return true;
        if(line.StartsWith(EpochTag,StringComparison.Ordinal))
        {
            if(__instance.IsHost)return true; // relays still require per-peer addressing
            __result=Task.CompletedTask;return false;
        }
        lock(WireSync(__instance))
        {
            var state=WireStates.GetValue(__instance,static net=>new WireState(net.IsHost));
            var ticket=__instance.IsHost?CsfWire.HostProducerStamp(state):state.ClientOpen && LiveClientTicket(__instance,state)?state.ClientTicket:null;
            if(ticket!=null){line=EncodeWire(ticket,line);Interlocked.Increment(ref WireSent);return true;}
        }
        __result=Task.CompletedTask;return false;
    }
    private static bool FanoutWireBroadcast(NetNode __instance,string line,ref Task __result)
    {
        // Steam's normal broadcast sends bytes directly. Route the 1 Hz anchor through
        // per-connection addressing on both transports, just like the epoch fanout.
        if(!line.StartsWith(EpochTag,StringComparison.Ordinal) && !line.StartsWith("SPAWNANCHOR|",StringComparison.Ordinal))return true;
        __result=SendWireFanout(__instance,line);return false;
    }
    // Same steps in the same order: transport flag, client snapshot under _clientsLock (table order), the send method,
    // one MethodInfo.Invoke per client with the same arguments. The call stays MethodInfo.Invoke on purpose:
    // it reaches the Harmony prefixes of the send method whenever they were installed, and it wraps an exception of the
    // send in TargetInvocationException. (Measured on .NET 10: a System.Reflection.MethodInvoker or an emitted direct call
    // that was first used while the send method was unpatched does NOT reach a prefix installed later.)
    // The buffers are this thread's and are out of their slot while in use.
    private static Task SendWireFanout(NetNode net,string line)
    {
        var local=CsfWireLocal.Get();var scratch=local.TakeFanout();
        try
        {
            var steam=CsfWire.Steam(net);int count;
            lock(CsfWire.ClientsLock(net))
            {
                var values=CsfWire.Clients(net,steam).Values;count=values.Count;
                if(scratch.Clients.Length<count)scratch.Clients=new object[count];
                values.CopyTo(scratch.Clients,0);
            }
            var send=CsfWire.Sender(steam);var arguments=steam?scratch.Triple:scratch.Pair;
            for(var index=0;index<count;index++)
            {
                // Invoke copies the arguments before the call and keeps nothing; the array is filled again for every client.
                arguments[0]=scratch.Clients[index];arguments[1]=line;if(steam)arguments[2]=null;
                var task=(Task)send.Invoke(net,arguments)!;
                if(count==1)return task;
                if(!task.IsCompletedSuccessfully)scratch.Tasks.Add(task);
            }
            if(scratch.Tasks.Count==0)return Task.CompletedTask;
            if(scratch.Tasks.Count==1)return scratch.Tasks[0];
            return Task.WhenAll(scratch.Tasks);
        }
        finally{scratch.Clear();local.GiveFanout(scratch);}
    }
    private static bool AddressWireToPeer(NetNode __instance,object client,ref string line,ref Task __result)
    {
        if(!MobLine(line))
        {
            if(line!=null && line.StartsWith("CSFJFINISH|",StringComparison.Ordinal))
                return AddressWireFinish(__instance,client,line,ref __result);
            // Only a matching DONE opens the peer. Unknown/replaced connections, a new
            // level and an unconfirmed late join still receive the legacy fallback.
            if(line!=null && line.StartsWith("SPAWNANCHOR|",StringComparison.Ordinal) &&
                HostConnections.TryGetValue(client,out var anchor))
            {
                lock(WireSync(__instance))if(WireStates.TryGetValue(__instance,out var current))
                    foreach(var peer in current.Peers.Values)
                        if(peer.Connection==client && peer.Ticket.ConnectionNonce==anchor.Nonce && LiveHostPeer(__instance,current,peer))
                        {__result=Task.CompletedTask;return false;}
            }
            return true;
        }
        // No unaddressed packet can reach the writer. Recheck both the
        // original world and this exact destination, even on a syntax hit.
        if(HostConnections.TryGetValue(client,out _) && WireStates.TryGetValue(__instance,out var state))
        lock(WireSync(__instance))
        {
            if(DecodeWire(line,out var syntax,out var inner))
            {
                bool source=false;
                foreach(var candidate in state.Peers.Values)
                    if(candidate.Ticket.Index==syntax.Index && LiveHostPeer(__instance,state,candidate))
                    {source=true;break;}
                if(!source){__result=Task.CompletedTask;return false;}
            }
            else
            {
                var stamp=CsfWire.HostStamp(state);
                if(stamp==null){__result=Task.CompletedTask;return false;}
                var header=CsfWireText.Of(stamp).Header;
                if(!line.StartsWith(header,StringComparison.Ordinal) || !CsfWire.InnerFits(inner=line.Substring(header.Length)))
                {__result=Task.CompletedTask;return false;}
            }
            foreach(var peer in state.Peers.Values)
                if(peer.Connection==client && LiveHostPeer(__instance,state,peer))
                {
                    if(syntax?.Index!=peer.Ticket.Index || !line.AsSpan(26).SequenceEqual(inner))
                        line=EncodeWire(peer.Ticket,inner);
                    return true;
                }
        }
        __result=Task.CompletedTask;return false;
    }
    private static void ClassifyWireInner(ref string line)
    {
        if(DecodeWire(line,out _,out var inner)){line=inner;return;}
        // SendLineSafe charges the realtime limiter before multi-peer fan-out.
        // Recognize only the private producer marker here. It cannot grant
        // admission in DecodeWire or replace AddressWireToPeer validation.
        if(line==null || !line.StartsWith(EpochTag,StringComparison.Ordinal))return;
        int end=line.IndexOf('|',EpochTag.Length);
        if(end>EpochTag.Length+32 && line[end-2]==',' && line[end-1]=='-' &&
            CsfWire.InnerFits(inner=line.Substring(end+1)))line=inner;
    }
    private static bool KeepWireEventOrdered(NetNode __instance,string line,int? senderId,ref bool __result)
    {
        if(SwitchTable.Receive.DecodeOutsideLock && TwinCells.Network.ReceiveLog.ReaderArrival.HasValue && MobLine(line))
            WireOrdered.Read(__instance,line,senderId);
        if(__instance.IsHost && DecodeWire(line,out _,out var inner) && inner.StartsWith("MOBEVENT|",StringComparison.OrdinalIgnoreCase))
        {__result=false;return false;}return true;
    }
    private static bool ValidateWireReceive(NetNode __instance,ref string line,int? senderId,ref string forwardLine,ref bool __result,out WireReceiveScope __state)
    {
        __state=null;if(!MobLine(line))return true;
        __result=true;forwardLine=null;
        // The scope object is this thread's reusable one (a fresh one if that is in use). It is taken before the lock, so
        // nothing that can fail sits between Monitor.Enter and __state: the finalizer always sees the entered object.
        WireReceiveScope scope;WireTicket ticket;string inner;int kind=0;
        if(SwitchTable.Receive.DecodeOutsideLock)
        {
            if(!WireOrdered.Prepare(__instance,line,senderId,out ticket,out inner,out scope,out kind))
            {Interlocked.Increment(ref WireUnstamped);return false;}
        }
        else
        {
            if(!DecodeWire(line,out ticket,out inner)){Interlocked.Increment(ref WireUnstamped);return false;}
            scope=CsfWireLocal.Get().TakeScope();
        }
        bool moveFits=scope.Payload.Moves==null || MobMoveBinary.FitsFrame(inner,CsfWire.Steam(__instance));
        // The socket may have been replaced during decode. Snapshot the physical
        // sender before entering _sync. Never nest the client-table lock in it.
        object source=__instance.IsHost && senderId.HasValue?__instance.WireSender(senderId.Value):null;
        var sync=WireSync(__instance);
        if(TwinCells.Network.ReceiveLog.ReaderArrival.HasValue)
        {
            if(!Monitor.TryEnter(sync))
            {
                TwinCells.Network.ReceiveLog.Contention.Add();
                Monitor.Enter(sync);
            }
        }
        else Monitor.Enter(sync);
        scope.Sync=sync;__state=scope;
        var index=ticket.Index;
        var state=WireStates.GetValue(__instance,static net=>new WireState(net.IsHost));
        if(__instance.IsHost)
            ticket=senderId.HasValue && state.Peers.TryGetValue(senderId.Value,out var peer) &&
                ReferenceEquals(peer.Connection,source) && LiveHostPeer(__instance,state,peer)?peer.Ticket:null;
        else ticket=(senderId is null or 1) && LiveClientTicket(__instance,state)?state.ClientTicket:null;
        if(ticket==null || ticket.Index!=index || !moveFits || !(SwitchTable.Receive.DecodeOutsideLock
            ? WireDecoded.Fits(kind,inner,ticket,scope)
            : ValidateWirePayload(inner,ticket,senderId,__instance.IsHost,scope)) ||
            (!SwitchTable.Receive.DecodeOutsideLock && scope.Payload.Moves!=null &&
                !MobMoveBinary.FitsFrame(inner,CsfWire.Steam(__instance))))
        {Interlocked.Increment(ref WireRejected);return false;}
        if(scope.Payload.States is {} rows)
        {
            foreach(var row in rows)
                if(MobWireBinary.IsGuestAffect(row)!=__instance.IsHost)
                {Interlocked.Increment(ref WireRejected);return false;}
            if(__instance.IsHost)return false; // B23 retired affect reports never mutate the host.
        }
        scope.Ticket=ticket;scope.Payload.Wire=ticket.Index;
        line=inner;Interlocked.Increment(ref WireAccepted);
        // Same monitor through enqueue and relay. Queue-full exceptions must escape validation.
        __result=__instance.ApplyMobTraffic(inner,senderId,__instance.IsHost && senderId.HasValue,out forwardLine,scope.Payload);
        return false;
    }
    private static void PreserveWireRelay(ref string forwardLine,WireReceiveScope __state)
    {if(__state!=null && MobLine(forwardLine))forwardLine=EncodeWire(__state.Ticket,forwardLine);}
    private static Exception ReleaseWireReceive(Exception __exception,WireReceiveScope __state)
    {
        var sync=__state?.Sync;
        if(sync!=null)
        {
            // Leave the monitor that the prefix entered, then hand the emptied scope back to this thread (prefix, original
            // and finalizer run on one thread).
            __state.Sync=null;__state.Ticket=null;Monitor.Exit(sync);
            var local=CsfWireLocal.Get();
            if(__state.Binary!=null)
            {
                if(__state.BinaryOwner!=null){__state.BinaryOwner.Return(__state.Binary);__state.BinaryOwner=null;}
                else local.GiveStates(__state.Binary);
                __state.Binary=null;
            }
            // Only MOBMOVE2 fills this list, and it never waits in the ordered inbox. The queue holds copies.
            if(__state.Payload.Moves!=null)local.GiveMoves(__state.Payload.Moves);
            __state.Payload.Clear();
            local.GiveScope(__state);
        }
        return __exception;
    }
    private static void RetireWirePeer(NetNode __instance,object __0)
    {
        if(!HostConnections.TryGetValue(__0,out var context) || !WireStates.TryGetValue(__instance,out var state))return;
        lock(WireSync(__instance))
        {var ids=new List<int>();foreach(var pair in state.Peers)if(pair.Value.Ticket.ConnectionNonce==context.Nonce)ids.Add(pair.Key);foreach(var id in ids)state.Peers.Remove(id);}
    }

    // Helpers of the per-line wire path. No state of their own except looked-up reflection handles of the base mod.
    private static class CsfWire
    {
        // Direct reads of three private NetNode fields. A null node goes through the reflective read, as before.
        [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_sync")] private static extern ref object SyncField(NetNode net);
        [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_clientsLock")] private static extern ref object ClientsLockField(NetNode net);
        [UnsafeAccessor(UnsafeAccessorKind.Field,Name="_useSteamTransport")] private static extern ref bool SteamField(NetNode net);
        internal static object Sync(NetNode net)=>net==null?NetField(net,"_sync"):SyncField(net);
        internal static object ClientsLock(NetNode net)=>net==null?NetField(net,"_clientsLock"):ClientsLockField(net);
        internal static bool Steam(NetNode net)=>net==null?(bool)NetField(net,"_useSteamTransport"):SteamField(net);
        // The client tables have a private element type, so they stay a reflective read; only the field lookup is kept.
        private static FieldInfo TcpClients,SteamClients;
        internal static IDictionary Clients(NetNode net,bool steam)
        {
            var field=steam?(SteamClients??=typeof(NetNode).GetField("_steamClients",InstanceFlags)):
                (TcpClients??=typeof(NetNode).GetField("_clients",InstanceFlags));
            return (IDictionary)field.GetValue(net);
        }
        // The two per-client send methods, looked up once instead of per line.
        private static MethodInfo TcpSend,SteamSend;
        internal static MethodInfo Sender(bool steam)=>steam?
            (SteamSend??=typeof(NetNode).GetMethod("SendLineToSteamClientSafe",InstanceFlags)):
            (TcpSend??=typeof(NetNode).GetMethod("SendLineToClientSafe",InstanceFlags));

        // SameWire(host?.Ticket(null),ticket) without the temporary ticket.
        internal static bool SameHost(WireAuthority host,WireTicket ticket)=>host!=null && ticket!=null && host.RunNonce==ticket.RunNonce &&
            host.Epoch==ticket.Epoch && host.Generation==ticket.Generation && host.Floor==ticket.Floor;
        // Caller holds WireSync. Fan-out still validates the live authority and peer for each send.
        internal static WireTicket HostProducerStamp(WireState state)
        {
            WireTicket single=null;
            foreach(var peer in state.Peers.Values)
            {
                if(!peer.Open || peer.Ticket.Index==0)continue;
                if(single!=null)return HostStamp(state);
                single=peer.Ticket;
            }
            return SameHost(state.Host,single)?single:HostStamp(state);
        }
        // state.Host?.Ticket("-"), made again only when one of the four Host values is another one. Caller holds WireSync.
        internal static WireTicket HostStamp(WireState state)
        {
            var host=state.Host;if(host==null)return null;
            var stamp=state.CsfStamp;
            if(stamp==null || !ReferenceEquals(stamp.RunNonce,host.RunNonce) || stamp.Epoch!=host.Epoch || stamp.Generation!=host.Generation || stamp.Floor!=host.Floor)
                state.CsfStamp=stamp=host.Ticket("-");
            return stamp;
        }
        internal static bool InnerFits(string inner)
        {
            if(!MobLine(inner) || inner.StartsWith(EpochTag,StringComparison.OrdinalIgnoreCase) ||
                inner.StartsWith("MOBSTATE|",StringComparison.OrdinalIgnoreCase) ||
                inner.Length>4070 && (inner.StartsWith(MobMoveBinary.MoveTag,StringComparison.OrdinalIgnoreCase) ||
                    inner.StartsWith("MOBMOVE|",StringComparison.OrdinalIgnoreCase)) ||
                inner.Length>8166 && (inner.StartsWith("MOBSTATE2|",StringComparison.OrdinalIgnoreCase) ||
                    inner.StartsWith("MOBEVENT|",StringComparison.OrdinalIgnoreCase)))return false;
            var feed=inner.IndexOf('\n');
            return (feed<0 || feed==inner.Length-1) && inner.AsSpan().IndexOfAny('\r','\0')<0;
        }
        internal static WireTicket ReadHeader(string line,int end) =>
            end==25 && ReadWireIndex(line.AsSpan(EpochTag.Length,16),out var index)
                ?new WireTicket(null,0,0,0,null){Index=index}:null;
    }
    private sealed class CsfWireText
    {
        public readonly string Header;
        public readonly WireTicket Decoded;
        private CsfWireText(string header,WireTicket decoded){Header=header;Decoded=decoded;}
        public static CsfWireText Of(WireTicket ticket)
        {
            var text=Volatile.Read(ref ticket.Text);if(text!=null)return text;
            var header=ticket.Index!=0
                ?FormattableString.Invariant($"MOBEPOCH|{ticket.Index:x16}|")
                :FormattableString.Invariant($"MOBEPOCH|{ticket.RunNonce},{ticket.Epoch},{ticket.Generation},{ticket.Floor},-|");
            text=new CsfWireText(header,ticket.Index==0?null:CsfWire.ReadHeader(header,25));
            Volatile.Write(ref ticket.Text,text);return text;
        }
    }
    // Scratch of the wire path, one instance per thread; only the owner thread reads or writes it.
    private sealed class CsfWireLocal
    {
        [ThreadStatic] private static CsfWireLocal Slot;
        public static CsfWireLocal Get(){var local=Slot;if(local==null)Slot=local=new CsfWireLocal();return local;}

        // What DecodeWire returns for the two stamped lines this thread handled last, by string OBJECT (a string never
        // changes, so the same object always decodes the same): the ticket, the inner line before the attack alias, and
        // the verdict of the inner-line test. Entries come from DecodeWire itself and from EncodeWire for the line it
        // just built. The alias is applied on every use, so the ATTACKALIAS switch is read as often as before.
        private string LineA,RawA,LineB,RawB;private WireTicket TicketA,TicketB;private bool FitsA,FitsB,ReplaceB;
        public bool Find(string line,out WireTicket ticket,out string raw,out bool fits)
        {
            if(line!=null && ReferenceEquals(line,LineA)){ticket=TicketA;raw=RawA;fits=FitsA;ReplaceB=true;return true;}
            if(line!=null && ReferenceEquals(line,LineB)){ticket=TicketB;raw=RawB;fits=FitsB;ReplaceB=false;return true;}
            ticket=null;raw=null;fits=false;return false;
        }
        // Replaces the entry that was used longer ago (the broadcast line stays while its per-peer copies come and go).
        // A line of more than MemoLimit chars is not remembered: an entry stays reachable for as long as this thread
        // lives, and the transport accepts lines of more than a million chars. DecodeWire then works such a line out
        // from its text on every call, as it always did (an entry is only a shortcut to that same answer).
        private const int MemoLimit=16384;
        public void Keep(string line,WireTicket ticket,string raw,bool fits)
        {
            if(line.Length>MemoLimit)return;
            if(ReplaceB){LineB=line;TicketB=ticket;RawB=raw;FitsB=fits;ReplaceB=false;}
            else{LineA=line;TicketA=ticket;RawA=raw;FitsA=fits;ReplaceB=true;}
        }
        // The last header this thread decoded successfully, as text (tag to '|') and as ticket: lines of one epoch and
        // one connection all start with the same text.
        private string Head;private WireTicket HeadTicket;
        public WireTicket Header(string line,int end)
        {
            var head=Head;
            if(head!=null && head.Length==end+1 && string.CompareOrdinal(line,0,head,0,end+1)==0)return HeadTicket;
            var ticket=CsfWire.ReadHeader(line,end);
            if(ticket!=null){Head=line.Substring(0,end+1);HeadTicket=ticket;}
            return ticket;
        }
        // Reusable objects. Each is taken out of its slot while in use, so a nested use on the same thread gets a fresh one.
        private WireReceiveScope Scope;private CsfWireFanout Fanout;private List<NetNode.MobStateSnapshot> States;private List<NetNode.MobMoveSnapshot> Moves;
        public WireReceiveScope TakeScope(){var scope=Scope;Scope=null;return scope??new WireReceiveScope();}
        public void GiveScope(WireReceiveScope scope){Scope=scope;}
        public CsfWireFanout TakeFanout(){var fanout=Fanout;Fanout=null;return fanout??new CsfWireFanout();}
        public void GiveFanout(CsfWireFanout fanout){Fanout=fanout;}
        public List<NetNode.MobStateSnapshot> TakeStates(){var states=States;States=null;return states??new List<NetNode.MobStateSnapshot>();}
        // A list that one very large line made big is dropped instead of kept for the life of the thread.
        public void GiveStates(List<NetNode.MobStateSnapshot> states){states.Clear();if(states.Capacity<=256)States=states;}
        public List<NetNode.MobMoveSnapshot> TakeMoves(){var moves=Moves;Moves=null;return moves??new List<NetNode.MobMoveSnapshot>();}
        public void GiveMoves(List<NetNode.MobMoveSnapshot> moves){moves.Clear();if(moves.Capacity<=256)Moves=moves;}
    }
    // Buffers of one SendWireFanout call: the client snapshot, the per-client tasks and the argument arrays of the send.
    private sealed class CsfWireFanout
    {
        public object[] Clients=new object[4];public readonly List<Task> Tasks=new(4);public readonly object[] Pair=new object[2],Triple=new object[3];
        public void Clear(){Array.Clear(Clients,0,Clients.Length);Tasks.Clear();Array.Clear(Pair,0,Pair.Length);Array.Clear(Triple,0,Triple.Length);}
    }
}
