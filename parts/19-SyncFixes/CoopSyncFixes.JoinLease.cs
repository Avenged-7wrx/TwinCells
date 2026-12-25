using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using dc;
using dc.cine;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Serilog;
using TwinCells.Platform;using LES=DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    private sealed class HostLeaseSet {public readonly List<(object Connection,WorldTransferSlot Slot)> Entries=new();}
    private static readonly ConditionalWeakTable<NetNode,HostLeaseSet> HostJoinLeases=new();
    private static readonly List<Delegate> TransitionPhaseHooks=new();
    private sealed class NativeTransitionGate
    {
        public NetNode Net;
        public LevelTransition Cine;
        public Delegate Original;
        public GameDataSync.LevelPairWait Pair;
    }
    private static readonly List<NativeTransitionGate> NativeTransitionGates=new();
    private static long HeldTransitionFrames;
    private static void InitializeJoinLease(Harmony harmony)
    {
        var exits=typeof(LES);// M1 NAME (D-M1-05)
        if(!Disabled("LEASE") && !Disabled("WORLD"))
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(exits,nameof(LES.TryBeginCoordinatedTransition)),// M1 TARGET + HOOK (migration design 1.4)
                prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(WaitForJoiningPlayers)));
        // LevelTransition schedules loadNewLevel through its native delayer, before its
        // presentation script has any queues. Hold that single void callback, then invoke
        // the original once. Returning from goto itself must still return a real transition.
        var entry=HookHub.Event(typeof(dc.cine.Hook_LevelTransition),nameof(dc.cine.Hook_LevelTransition.loadNewLevel));// M1 NAME + TARGET (D-M1-05): the hook type by typeof, the event designator
        var p=entry.EventHandlerType.GetMethod("Invoke").GetParameters();
        if(p.Length!=2)throw new InvalidOperationException("Unexpected level-load callback signature");
        var types=new[] {p[0].ParameterType,p[1].ParameterType};
        var method=new DynamicMethod("CoopJoinHoldNativeLoad",typeof(void),types,typeof(CoopSyncFixes),true);
        var il=method.GetILGenerator();var run=il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(DeferNativeTransitionLoad),Flags));
        il.Emit(OpCodes.Brfalse,run);il.Emit(OpCodes.Ret);il.MarkLabel(run);
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Callvirt,types[0].GetMethod("Invoke"));il.Emit(OpCodes.Ret);
        var hook=method.CreateDelegate(entry.EventHandlerType);RuntimeHelpers.PrepareDelegate(hook);TransitionPhaseHooks.Add(hook);HookHub.AddEvent(ModuleId.SyncFixes,entry,hook,HookHub.Method(typeof(CoopSyncFixes),nameof(DeferNativeTransitionLoad)));// M1 HOOK (migration design 1.4 item 6): the adapter calls DeferNativeTransitionLoad first (build/partspass-rules.tsv addevent-probe)
    }
    private static void BeginHostJoinLease(NetNode net,object connection,WorldTransferSlot slot)
    {
        if(Disabled("LEASE") || slot.FinishAcknowledged || slot.Cancelled)return;
        if(slot.LeaseUntil==0)slot.LeaseUntil=Environment.TickCount64+30000;
        if(slot.Header?.Source is {} source)source.LeaseUntil=slot.LeaseUntil;
        var set=HostJoinLeases.GetValue(net,_=>new HostLeaseSet());
        if(!set.Entries.Exists(e=>ReferenceEquals(e.Slot,slot)))set.Entries.Add((connection,slot));
    }
    // The host cannot read the guest's last word while he is busy himself, so the guest keeps his place. He asks about once a second,
    // and one who has gone silent still loses it after 30 s. Not while a level load of this PC waits for the join: each would wait
    // for the other.
    private static void HoldHostJoinLease(WorldTransferSlot slot)
    {
        if(slot?.Header?.Source is not {} source || slot.LeaseUntil==0 || slot.FinishAcknowledged || slot.Cancelled ||
            dc.pr.Game.Class.ME?.curCine is LevelTransition)return;
        slot.LeaseUntil=source.LeaseUntil=Environment.TickCount64+30000;
    }
    private static void ReleaseActivationLease(NetNode net,object connection,ActivationRequest previous)
    {
        if(!WorldTransfers.TryGetValue(connection,out var slot) || slot.FinishAcknowledged ||
            slot.Header is not {ActivationOnly:true} header || header.RequestToken!=previous.Token ||
            header.Source?.Number!=previous.Number)return;
        // A different target may defer without replacing this slot. Keep its
        // serial usable, but never let its deadline block or evict the peer.
        if(HostJoinLeases.TryGetValue(net,out var set))
            for(int i=set.Entries.Count-1;i>=0;i--)
                if(set.Entries[i].Connection==connection && set.Entries[i].Slot==slot)set.Entries.RemoveAt(i);
        slot.LeaseUntil=header.Source.LeaseUntil=0;
        IssuedFinishes.Remove(connection);
    }
    private static void TickHostJoinLeases(NetNode net)
    {
        if(net==null || !net.IsHost || !HostJoinLeases.TryGetValue(net,out var set))return;
        // A restart ends every join of the old world: its guest drops the FINISH and never acknowledges it. A lease kept
        // here would hold the first load of the new Game, and its deadline would close the guest during the restart.
        // Tested on each call, not once at the boundary: a control sent before it can still arrive and begin a lease.
        if(net.RestartPending)
        {
            foreach(var (_,slot) in set.Entries)
            {
                slot.LeaseUntil=0;
                if(slot.Header?.Source is {} source)source.LeaseUntil=0;
            }
            set.Entries.Clear();return;
        }
        // The set is kept between calls (gc-opt call sites): taken out of its slot while in use, so a nested call makes its
        // own, and put back empty at the end. The connections are read from the same table, under the same lock, in the
        // same order (its values), and the transport flag and the lock object directly (the fields NetField read).
        var live=System.Threading.Interlocked.Exchange(ref CsfLeaseScratch.Live,null)??new HashSet<object>();
        if(net.IsAlive)lock(CsfWire.ClientsLock(net))
            foreach(var connection in CsfWire.Clients(net,CsfWire.Steam(net)).Values)live.Add(connection);
        var now=Environment.TickCount64;
        for(int i=set.Entries.Count-1;i>=0;i--)
        {
            var entry=set.Entries[i];var slot=entry.Slot;
            if(slot.FinishAcknowledged || slot.Cancelled || !live.Contains(entry.Connection)){set.Entries.RemoveAt(i);continue;}
            if(now<slot.LeaseUntil)continue;
            // A timed-out join loses its transport authority before transitions are released.
            slot.Cancelled=true;set.Entries.RemoveAt(i);
            var method=CsfWire.Steam(net)?"CleanupHostSteamClient":"CleanupHostClient";
            typeof(NetNode).GetMethod(method,InstanceFlags).Invoke(net,new[] {entry.Connection});
            Log.Warning("[CoopSyncFixes] Joining peer timed out before final acknowledgement; connection closed");
        }
        live.Clear();CsfLeaseScratch.Live=live;
    }
    private static class CsfLeaseScratch
    {
        internal static HashSet<object> Live=new HashSet<object>();   // TickHostJoinLeases only (see there)
    }
    private static bool HostJoinLeasePending(NetNode net)
    {
        if(Disabled("LEASE") || net==null || !net.IsHost || !net.IsAlive)return false;
        TickHostJoinLeases(net);
        return HostJoinLeases.TryGetValue(net,out var set) && set.Entries.Exists(e=>!e.Slot.FinishAcknowledged && !e.Slot.Cancelled);
    }
    private static bool WaitForJoiningPlayers(NetNode net,ref bool __result)
    {if(!HostJoinLeasePending(net))return true;__result=false;return false;}
    private static bool HoldJoiningTransition(GameCinematic cine)
    {
        if(cine is not LevelTransition)return false;
        var net=ModEntry._net;
        var hold=HostJoinLeasePending(net) || net!=null && !net.IsHost && PendingWorld(net,out var state) && state.Finalizing;
        return hold;
    }
    // Ending the leases must not release a load of the world that the host restarts. It waits until the restart
    // destroys its cinematic. The new Game has no level at its own first load.
    private static bool DepartingWorldLoad(NetNode net,LevelTransition cine)=>
        net is {IsHost:true,RestartPending:true} && cine.parent is dc.pr.Game {curLevel:not null};
    private static bool DeferNativeTransitionLoad(Delegate original,LevelTransition cine)
    {
        var net = ModEntry._net;
        foreach (var queued in NativeTransitionGates)
            if (queued.Net == net && queued.Cine.HashlinkPointer == cine.HashlinkPointer) return true;
        if (Disabled("LEASE") || !DepartingWorldLoad(net, cine) && !HoldJoiningTransition(cine))
        {
            var pair = BeginTransitionPair(net, cine);
            if (pair == null) return false;
            NativeTransitionGates.Add(new NativeTransitionGate {Net=net, Cine=cine, Original=original, Pair=pair});
            return true;
        }
        // The replacement Game of a restart has no level yet. LevelTransition.hx:127 loads its first level inline so
        // Game.update can read curLevel.entitiesByClass on this same tick. The host has no lease left (TickHostJoinLeases).
        // On the client, Loading starts only after the restart seed and graph are claimed.
        // The departing world's join may still be finalizing when the replacement loads.
        if (net is { IsHost: false, IsAlive: true, RestartPending: true } &&
            cine.parent is dc.pr.Game { destroyed: false, curLevel: null } replacement)
        {
            long generation;
            lock (net.RestartSync)
                generation = net.Restart.Phase == TwinCells.Restart.RestartPhase.Loading &&
                    net.RestartPreviousWorld is { } previous && previous.HashlinkPointer != replacement.HashlinkPointer
                    ? net.Restart.Generation : 0;
            if (generation > 0)
            {
                Log.Information("[CoopSyncFixes] Loading first level synchronously during client restart g={Generation} with a finalizing join", generation);
                return false;
            }
        }
        NativeTransitionGates.Add(new NativeTransitionGate {Net=net,Cine=cine,Original=original});
        return true;
    }

    // loadNewLevel is the last void callback before the synchronous generator.
    // A sub-level already owns its map. First worlds and restarts have separate barriers.
    private static GameDataSync.LevelPairWait BeginTransitionPair(NetNode net, LevelTransition cine)
    {
        if (net == null || !net.IsLiveClientOwner() || net.RestartPending ||
            cine.parent is not dc.pr.Game { destroyed: false, curLevel: not null }) return null;
        if (GameDataSync.PendingChallenge is { Current: true } proof) return proof;
        if (cine.map != null) return null;
        var target = cine.mainId?.ToString();
        if (string.IsNullOrWhiteSpace(target) || GameDataSync.HasPendingRemoteLevelGraph(target)) return null;
        long now = Environment.TickCount64;
        var wait = new GameDataSync.LevelPairWait(net, target, now);
        return wait.Poll(now) == GameDataSync.PairStatus.Waiting ? wait : null;
    }

    private static void TickNativeTransitionGates()
    {
        if (GameDataSync.PendingChallenge is { } proof)
            GameDataSync.TickChallengeProof(proof, ModEntry._net);
        for(int i=NativeTransitionGates.Count-1;i>=0;i--)
        {
            var gate=NativeTransitionGates[i];
            bool live = gate.Net == ModEntry._net && gate.Net?.IsAlive == true;
            if ((!live && gate.Pair != null) || gate.Cine.destroyed)
            {
                NativeTransitionGates.RemoveAt(i);
                continue;
            }
            if (gate.Pair != null)
            {
                var cine = gate.Cine;
                if (cine.parent is not dc.pr.Game { destroyed: false, curLevel: not null } game ||
                    (game.curCine is { } active && active.HashlinkPointer != cine.HashlinkPointer) ||
                    (gate.Pair.Local == null && (cine.map != null || cine.mainId?.ToString() != gate.Pair.Level)))
                {
                    NativeTransitionGates.RemoveAt(i);
                    continue;
                }
                var status = gate.Pair.Local == null ? gate.Pair.Poll(Environment.TickCount64)
                    : GameDataSync.PendingChallenge == gate.Pair ? GameDataSync.PairStatus.Waiting : gate.Pair.Result;
                if (gate.Pair.Local != null && status != GameDataSync.PairStatus.Ready &&
                    GameDataSync.PendingChallenge != gate.Pair)
                {
                    NativeTransitionGates.RemoveAt(i);
                    continue;
                }
                if (status == GameDataSync.PairStatus.Waiting) { HeldTransitionFrames++; MS.PrepareWhileWaiting(); continue; }
                if (status != GameDataSync.PairStatus.Ready)
                {
                    NativeTransitionGates.RemoveAt(i);
                    if (status == GameDataSync.PairStatus.Expired)
                        GameDataSync.AbortMissingLevelPair(gate.Net, gate.Pair.Level);
                    continue;
                }
            }
            if (live && !Disabled("LEASE") && (DepartingWorldLoad(gate.Net, gate.Cine) || HoldJoiningTransition(gate.Cine))) { HeldTransitionFrames++; MS.PrepareWhileWaiting(); continue; }
            if (live && (gate.Pair == null || gate.Pair.Local != null))
            {
                gate.Pair = BeginTransitionPair(gate.Net, gate.Cine);
                if (gate.Pair != null) continue;
            }
            NativeTransitionGates.RemoveAt(i);gate.Original.DynamicInvoke(gate.Cine);
        }
    }
}
