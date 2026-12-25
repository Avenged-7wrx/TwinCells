using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod.PortableCore;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    // A holder binds once. Run its initializer before the first patch of that feature,
    // so a missing member leaves the feature off instead of surfacing during a frame.
    private static bool PrepareMobBindings(params Type[] holders)
    {
        try
        {
            foreach(var holder in holders)RuntimeHelpers.RunClassConstructor(holder.TypeHandle);
            return true;
        }
        catch(TypeInitializationException){return false;}
    }

    private static class CsfDeathCalls
    {
        // Use the entry points, not saved method bodies. Later Harmony prefixes on Run
        // and Clear must see these calls, including the native fault and shrine fences.
        internal static readonly Func<Mob,bool> Run=CsfStubs.Typed<Func<Mob,bool>>(typeof(MS),nameof(MS.RunAuthoritativeClientDeathNow));
        internal static readonly Action<Mob> Clear=CsfStubs.Typed<Action<Mob>>(typeof(MS),nameof(MS.ClearPendingClientAuthoritativeDeath));
        internal static readonly Func<RunLaunchDescriptor> Remote=CsfStubs.StaticGetter<RunLaunchDescriptor>(typeof(RunLaunchCoordinator),"_remoteDescriptor");
        internal static readonly MobLifecycleLedger Ledger=CsfStubs.Fixed<MobLifecycleLedger>(typeof(MS),"s_clientMobLifecycle");
        internal static readonly Func<int,NetNode.MobAttack> AttackAt=BindAttack(CsfMobExtras.ClientPendingBossAttacks);

        // List<private PendingClientBossAttack>[i].Attack. IList would box both structs.
        private static Func<int,NetNode.MobAttack> BindAttack(IList pending)
        {
            var list=pending.GetType();
            if(!list.IsGenericType || list.GetGenericTypeDefinition()!=typeof(List<>) ||
                list.GetDefaultMembers() is not [System.Reflection.PropertyInfo indexer] ||
                indexer.GetMethod is not {} get || !get.ReturnType.IsValueType)
                throw new InvalidOperationException("Expected a list of pending attack records");
            var field=get.ReturnType.GetField("Attack");
            if(field?.FieldType!=typeof(NetNode.MobAttack) || field.IsStatic)
                throw new MissingFieldException(list.FullName,"Attack");
            var stub=new DynamicMethod("Csf_PendingAttack",typeof(NetNode.MobAttack),new[]{list,typeof(int)},typeof(CoopSyncFixes),true);
            var il=stub.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Callvirt,get);
            il.Emit(OpCodes.Ldfld,field);il.Emit(OpCodes.Ret);
            return (Func<int,NetNode.MobAttack>)stub.CreateDelegate(typeof(Func<int,NetNode.MobAttack>),pending);
        }
    }

    // Only the snapshot is under Gate. Each prefix observes the set anew, including
    // removals during the earlier prefix. A reentrant native callback gets its own lease.
    [ThreadStatic] private static Stack<List<Mob>>? pendingBuffers;
    private static List<Mob>? TakePendingDeaths()
    {
        lock(Gate)
        {
            var set=CsfMobExtras.PendingCulledMobDeaths;
            if(set.Count==0)return null;
            var buffers=pendingBuffers??=new Stack<List<Mob>>();
            if(!buffers.TryPop(out var list))list=new List<Mob>(set.Count);
            list.AddRange(set);
            return list;
        }
    }
    private static void ReturnPendingDeaths(List<Mob> list)
    {
        list.Clear();
        pendingBuffers!.Push(list);
    }

    // Each live consume owns its source until all prefixes, the body and postfixes
    // finish. Keep indices with that lease, never overwrite the caller's payload:
    // GuestOrder needs the original state ordinals. Nested batches have distinct
    // leases and the next filter can select from this view in turn.
    private sealed class DeathSelection<T> : IReadOnlyList<T>
    {
        private static readonly ConditionalWeakTable<IReadOnlyList<T>,DeathSelection<T>> Views=new();
        private readonly IReadOnlyList<T> source;
        private readonly List<int> tail=new();
        private int prefix;
        private DeathSelection(IReadOnlyList<T> source){this.source=source;}
        internal static DeathSelection<T> Begin(IReadOnlyList<T> source,int rejected)
        {
            var view=Views.GetValue(source,static rows=>new DeathSelection<T>(rows));
            view.prefix=rejected;
            view.tail.Clear();
            return view;
        }
        internal void Keep(int index)=>tail.Add(index);
        public int Count=>prefix+tail.Count;
        public T this[int index]=>source[index<prefix?index:tail[index-prefix]];
        public IEnumerator<T> GetEnumerator()
        {
            for(int i=0;i<Count;i++)yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
    }

    private static void InitializeLifecycleFence(Harmony harmony)
    {
        if(Disabled("LIFECYCLE") || !PrepareMobBindings(typeof(CsfGate),typeof(CsfMobs),typeof(CsfMobLive),
            typeof(CsfMobExtras),typeof(CsfMobCalls),typeof(CsfRun),typeof(CsfDeathCalls)))return;
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobStates),nameof(FenceDeadStates));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobMoves),nameof(FenceDeadMoves));
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobAttacks),nameof(FenceDeadAttacks));
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingMobDies),nameof(FenceDeadDies));
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingMobDies),nameof(RememberDeathIntents));
        Patch(harmony,typeof(MS),nameof(MS.Hook_Mob_onDie),nameof(ObserveDeathIdentity),nameof(CompleteDeathIdentity));
        Patch(harmony,typeof(MS),nameof(MS.FlushPendingClientAuthoritativeDeaths),nameof(KeepDeferredDeathUntilAwake));
        Patch(harmony,typeof(MS),nameof(MS.RetryPendingClientBossAttacks),nameof(FencePendingAttacks));
        Patch(harmony,typeof(MS),nameof(MS.ResolveMobFromHitLocked),nameof(FenceDeadHit));
        Patch(harmony,typeof(MS),nameof(MS.TryRecoverTombstonedSyncIdLocked),nameof(FenceDeadRecovery));
    }
    private sealed class DeathStamp {public int Generation,Id,ClientBuild;}
    private sealed class IntentLedger
    {
        public string Run;public readonly Dictionary<long,DeathStamp> Ids=new();public readonly Dictionary<IntPtr,DeathStamp> Pointers=new();
        // The descriptor values Run was last built from (gc-opt call sites), replaced as one object, never changed in place.
        internal CsfIntentRun Key;
        private WireTicket? ticket;

        // Both journals protect the same IDs. Parts 16, 19 and 25 keep the original ledger reference.
        internal void Reset()
        {
            Ids.Clear();Pointers.Clear();ticket=null;
            ((DeadCellsMultiplayerMod.PortableCore.MobLifecycleLedger)Field("s_clientMobLifecycle")).Clear();
            MS.ResetClientDeathEvidenceLocked();
            MS.DeathReceipts.ResetLocked();
        }

        // AdoptWireManifest publishes the ticket only AFTER binding. Compare the validated incoming
        // values here, excluding the transfer/revision so a re-send cannot resurrect a dead ID.
        internal void BeforeManifest(WorldHeader header)
        {
            if(!WireEnabled)return;
            var incoming=new WireTicket(header.HostRunNonce,header.Epoch,header.Generation,header.Floor,header.Nonce);
            if(ticket!=null && SameWire(ticket,incoming) && ticket.ConnectionNonce==incoming.ConnectionNonce)return;
            Reset();
            ticket=incoming;
        }
    }
    // Values of one run descriptor (or of none). Equal values build an equal run text "SessionId:RunId:Sequence", and a
    // different triple builds a different text (a Guid text has a fixed form and no ':'), so CurrentIntents may compare these
    // instead of building the text. The three properties are pure getters of an immutable record. Only a run id and a
    // sequence that are not negative are compared: their text is the same in every culture (a negative number's text
    // carries the current culture's NegativeSign), so for them the text is built again, as before.
    private sealed class CsfIntentRun
    {
        private readonly bool none;private readonly Guid session;private readonly long run;private readonly int sequence;
        private CsfIntentRun(bool none,Guid session,long run,int sequence){this.none=none;this.session=session;this.run=run;this.sequence=sequence;}
        internal static CsfIntentRun Of(object descriptor)=>descriptor==null?new CsfIntentRun(true,Guid.Empty,0,0):
            new CsfIntentRun(false,CsfRun.SessionId(descriptor),CsfRun.RunId(descriptor),CsfRun.Sequence(descriptor));
        internal bool Same(object descriptor)=>descriptor==null?none:
            !none && run>=0 && sequence>=0 && session==CsfRun.SessionId(descriptor) && run==CsfRun.RunId(descriptor) && sequence==CsfRun.Sequence(descriptor);
    }
    private static readonly ConditionalWeakTable<NetNode,IntentLedger> DeathIntents=new();
    private static IntentLedger CurrentIntents()
    {
        var net=ModEntry._net;if(net==null || net.IsHost)return null;
        var ledger=DeathIntents.GetValue(net,_=>new IntentLedger());
        var descriptor=CsfRun.RemoteDescriptor();
        // While the descriptor has the values Run was built from, the text below would equal Run: nothing to build or clear.
        var key=ledger.Key;
        if(key!=null && key.Same(descriptor))return ledger;
        var run=DeathRunText(descriptor);
        if(ledger.Run!=run)
        {
            lock(Gate){ledger.Reset();ledger.Run=run;}
        }
        ledger.Key=CsfIntentRun.Of(descriptor);
        return ledger;
    }
    private static string DeathRunText(object descriptor)=>descriptor==null?"":
        CsfRun.SessionId(descriptor)+":"+CsfRun.RunId(descriptor)+":"+CsfRun.Sequence(descriptor);

    private static bool HasDeathIntent(int generation,int id)
    {
        var ledger=CurrentIntents();return ledger!=null && ledger.Ids.ContainsKey(((long)generation<<32)^(uint)id);
    }
    internal static bool HasCurrentBuildDeathIntent(int generation,int id)// M1 (migration design 2.3 R3, D-M1-21): internal, part 16 reads it typed
    {
        var ledger=CurrentIntents();return ledger!=null && ledger.Ids.TryGetValue(((long)generation<<32)^(uint)id,out var stamp) &&
            stamp.ClientBuild==CsfMobLive.LevelIdentityGeneration();
    }
    internal static bool DeadOnClient(int generation,int id) => ModEntry._net != null && !ModEntry._net.IsHost &&// M1 (migration design 2.3 R1, R3; D-M1-21): internal, parts 16 and 17 read it typed
        Current(generation) && (ConfirmedDead(generation,id) || HasDeathIntent(generation,id));
    private static void RememberDeathIntents(IReadOnlyList<NetNode.MobDie> dies)
    {
        if(dies==null || ModEntry._net==null || ModEntry._net.IsHost)return;
        lock(Gate)
        {
            var ledger=CurrentIntents();var forward=CsfMobs.IdToMob;
            for(int i=0;i<dies.Count;i++)
            {
                var die=dies[i];
                if(die.UserId!=1 || die.MobIndex<=0 || !Current(die.Generation))continue;
                MS.AcceptClientDeathLocked(die.MobIndex);
                var key=((long)die.Generation<<32)^(uint)die.MobIndex;
                if(!ledger.Ids.TryGetValue(key,out var stamp))
                {stamp=new DeathStamp {Generation=die.Generation,Id=die.MobIndex};ledger.Ids.Add(key,stamp);}
                stamp.ClientBuild=CsfMobLive.LevelIdentityGeneration();
                if(forward.TryGetValue(die.MobIndex,out var mob) && mob!=null)
                {
                    ledger.Pointers[mob.HashlinkPointer]=stamp;
                    SetDeathLifeLocked(mob);
                }
            }
        }
    }

    private static void SetDeathLifeLocked(Mob mob)
    {
        if(CsfMobs.TargetState(mob,out var life,out var maxLife,out _,out _) && life!=0)
            CsfMobs.SetTargetLife(mob,0,maxLife);
        var reported=CsfMobs.ClientLastReportedMobLife;
        if(!reported.TryGetValue(mob,out var previous) || previous!=0)reported[mob]=0;
    }

    private static bool KeepDeferredDeathUntilAwake()
    {
        if(ModEntry._net==null || ModEntry._net.IsHost)return true;
        if(CsfMobs.SyncQuiesced())return false;
        var pending=TakePendingDeaths();
        if(pending==null)return false;
        try
        {
            foreach(var mob in pending)
            {
                if(mob==null)continue;
                try
                {
                    if(mob.destroyed){CsfDeathCalls.Clear(mob);continue;}
                    // Hiding then abandoning a culled death loses native completion and loot callbacks.
                    // Keep its zero-HP intent until normal room simulation makes onDie safe.
                    if(CsfMobCalls.MobCulledLocally(mob))
                    {
                        if(!mob.initDone)continue;
                        // A zero-HP culled entity may stop receiving the vanilla update that refreshes
                        // these cached flags. Ask the native visibility predicates, then use its normal
                        // activation callback only when the engine now considers this room awake.
                        var outOfGame=mob._isOutOfGame();var onScreen=mob._isOnScreen();
                        if(outOfGame && !onScreen)continue;
                        mob.isOnScreen=onScreen;mob.isOutOfGame=outOfGame;
                        mob.onOutOfGameChange();mob.lastOutOfGame=outOfGame;
                    }
                    CsfDeathCalls.Run(mob);
                    if(mob.destroyed || mob.onDieDone)CsfDeathCalls.Clear(mob);
                }
                catch { /* A transient native failure must not discard the pending death. */ }
            }
        }
        finally {ReturnPendingDeaths(pending);}
        return false;
    }
    private static void ObserveDeathIdentity(Mob self,out DeathStamp __state)
    {
        __state=null;
        if(self==null || ModEntry._net==null || ModEntry._net.IsHost || CsfMobLive.AuthoritativeClientMobDieDepth()<=0)return;
        lock(Gate)
        {
            var ledger=CurrentIntents();
            if(ledger!=null && ledger.Pointers.TryGetValue(self.HashlinkPointer,out var stamp) && Current(stamp.Generation))__state=stamp;
        }
    }
    private static void CompleteDeathIdentity(Mob self,DeathStamp __state)
    {
        if(__state==null || self==null)return;
        try
        {
            if(!self.destroyed && !self.onDieDone)return;
            lock(Gate)
            {
                if(!Current(__state.Generation))return;
                CsfDeathCalls.Ledger.MarkDead(__state.Generation,__state.Id);
            }
        }
        catch { }
    }
    private static IReadOnlyList<T> WithoutDead<T>(IReadOnlyList<T> input,Func<T,int> generation,Func<T,int> id)
    {
        if(input==null || ModEntry._net==null || ModEntry._net.IsHost) return input;
        lock(Gate)
        {
            DeathSelection<T>? filtered=null;
            for(int i=0;i<input.Count;i++)
            {
                var item=input[i];
                if(DeadOnClient(generation(item),id(item)))
                {
                    filtered??=DeathSelection<T>.Begin(input,i);
                }
                else filtered?.Keep(i);
            }
            return filtered==null ? input : filtered.Count==0 ? Array.Empty<T>() : filtered;
        }
    }
    private static void FenceDeadStates(ref IReadOnlyList<NetNode.MobStateSnapshot> states)
        => states=WithoutDead(states,s=>s.Generation,s=>s.Index);
    private static void FenceDeadMoves(ref IReadOnlyList<NetNode.MobMoveSnapshot> moves)
        => moves=WithoutDead(moves,s=>s.Generation,s=>s.Index);
    private static void FenceDeadAttacks(ref IReadOnlyList<NetNode.MobAttack> attacks)
        => attacks=WithoutDead(attacks,s=>s.Generation,s=>s.Index);
    private static void FenceDeadDies(ref IReadOnlyList<NetNode.MobDie> dies)
    {
        if(dies==null || ModEntry._net==null || ModEntry._net.IsHost)return;
        lock(Gate)
        {
            DeathSelection<NetNode.MobDie>? filtered=null;
            for(int i=0;i<dies.Count;i++)
            {
                var item=dies[i];
                if(Current(item.Generation) && ConfirmedDead(item.Generation,item.MobIndex))
                    filtered??=DeathSelection<NetNode.MobDie>.Begin(dies,i);
                else filtered?.Keep(i);
            }
            if(filtered!=null)dies=filtered;
        }
    }
    private static void FencePendingAttacks()
    {
        if(ModEntry._net==null || ModEntry._net.IsHost)return;
        lock(Gate)
        {
            var pending=CsfMobExtras.ClientPendingBossAttacks;
            for(int i=pending.Count-1;i>=0;i--)
            {
                var attack=CsfDeathCalls.AttackAt(i);
                if(DeadOnClient(attack.Generation,attack.Index))pending.RemoveAt(i);
            }
        }
    }
    private static bool FenceDeadHit(NetNode.MobHit hit,ref Mob __result)
    {
        lock(Gate)
        {
            if(!DeadOnClient(hit.Generation,hit.MobIndex))return true;
            __result=null;return false;
        }
    }
    private static bool FenceDeadRecovery(int syncId,ref Mob recovered,ref bool __result)
    {
        lock(Gate)
        {
            if(!DeadOnClient(CsfMobLive.LevelIdentityToken(),syncId))return true;
            recovered=null;__result=false;return false;
        }
    }
}
