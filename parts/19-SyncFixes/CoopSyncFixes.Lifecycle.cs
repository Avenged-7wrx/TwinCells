using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    private static void InitializeLifecycleFence(Harmony harmony)
    {
        if(Disabled("LIFECYCLE")) return;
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
        var run=descriptor==null?"":Property(descriptor,"SessionId")+":"+Property(descriptor,"RunId")+":"+Property(descriptor,"Sequence");
        if(ledger.Run!=run)
        {
            lock(Gate){ledger.Reset();ledger.Run=run;}
        }
        ledger.Key=CsfIntentRun.Of(descriptor);
        return ledger;
    }
    private static bool HasDeathIntent(int generation,int id)
    {
        var ledger=CurrentIntents();return ledger!=null && ledger.Ids.ContainsKey(((long)generation<<32)^(uint)id);
    }
    internal static bool HasCurrentBuildDeathIntent(int generation,int id)// M1 (migration design 2.3 R3, D-M1-21): internal, part 16 reads it typed
    {
        var ledger=CurrentIntents();return ledger!=null && ledger.Ids.TryGetValue(((long)generation<<32)^(uint)id,out var stamp) &&
            stamp.ClientBuild==(int)Field("s_levelIdentityGeneration");
    }
    internal static bool DeadOnClient(int generation,int id) => ModEntry._net != null && !ModEntry._net.IsHost &&// M1 (migration design 2.3 R1, R3; D-M1-21): internal, parts 16 and 17 read it typed
        Current(generation) && (ConfirmedDead(generation,id) || HasDeathIntent(generation,id));
    private static void RememberDeathIntents(IReadOnlyList<NetNode.MobDie> dies)
    {
        if(dies==null || ModEntry._net==null || ModEntry._net.IsHost)return;
        lock(Gate)
        {
            var ledger=CurrentIntents();var forward=(IDictionary)Field("IdToMob");
            foreach(var die in dies)
            {
                if(die.UserId!=1 || die.MobIndex<=0 || !Current(die.Generation))continue;
                MS.AcceptClientDeathLocked(die.MobIndex);
                var key=((long)die.Generation<<32)^(uint)die.MobIndex;
                if(!ledger.Ids.TryGetValue(key,out var stamp))
                {stamp=new DeathStamp {Generation=die.Generation,Id=die.MobIndex};ledger.Ids.Add(key,stamp);}
                stamp.ClientBuild=(int)Field("s_levelIdentityGeneration");
                if(forward.Contains(die.MobIndex) && forward[die.MobIndex] is Mob mob)
                {
                    ledger.Pointers[mob.HashlinkPointer]=stamp;
                    var targets=(IDictionary)Field("clientMobTargets");
                    if(targets.Contains(mob))
                    {
                        var old=targets[mob];var type=old.GetType();object Get(string name)=>type.GetField(name).GetValue(old);
                        targets[mob]=Activator.CreateInstance(type,new object[] {Get("X"),Get("Y"),Get("Dir"),0,Get("MaxLife"),
                            Get("AnimPayload"),Get("StatePayload"),Get("Time"),Get("Dx"),Get("Dy"),Get("ReceivedFrame"),Get("ForcePositionSnap"),Get("ForceVerticalPositionSnap")});
                    }
                    ((IDictionary)Field("clientLastReportedMobLife"))[mob]=0;
                }
            }
        }
    }
    private static bool KeepDeferredDeathUntilAwake()
    {
        if(ModEntry._net==null || ModEntry._net.IsHost)return true;
        if((bool)Invoke("IsSyncQuiescedForTransition"))return false;
        List<Mob> pending=null;
        lock(Gate)
        {
            // An empty pending set (the usual frame) leaves the loop below with nothing to do: no copy is made then.
            var set=CsfMobExtras.PendingCulledMobDeaths;
            if(set.Count>0){pending=new List<Mob>();foreach(var mob in set)pending.Add(mob);}
        }
        if(pending==null)return false;
        foreach(var mob in pending)
        {
            if(mob==null)continue;
            try
            {
                if(mob.destroyed){Invoke("ClearPendingClientAuthoritativeDeath",mob);continue;}
                // Hiding then abandoning a culled death loses native completion and loot callbacks.
                // Keep its zero-HP intent until normal room simulation makes onDie safe.
                if((bool)Invoke("IsMobCulledLocally",mob))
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
                Invoke("RunAuthoritativeClientDeathNow",mob);
                if(mob.destroyed || mob.onDieDone)Invoke("ClearPendingClientAuthoritativeDeath",mob);
            }
            catch { /* A transient native failure must not discard the pending death. */ }
        }
        return false;
    }
    private static void ObserveDeathIdentity(Mob self,out DeathStamp __state)
    {
        __state=null;
        if(self==null || ModEntry._net==null || ModEntry._net.IsHost || (int)Field("authoritativeClientMobDieDepth")<=0)return;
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
                var ledger=Field("s_clientMobLifecycle");ledger.GetType().GetMethod("MarkDead").Invoke(ledger,new object[] {__state.Generation,__state.Id});
            }
        }
        catch { }
    }
    private static IReadOnlyList<T> WithoutDead<T>(IReadOnlyList<T> input,Func<T,int> generation,Func<T,int> id)
    {
        if(input==null || ModEntry._net==null || ModEntry._net.IsHost) return input;
        lock(Gate)
        {
            List<T> filtered=null;
            for(int i=0;i<input.Count;i++)
            {
                var item=input[i];
                if(DeadOnClient(generation(item),id(item)))
                {
                    if(filtered==null) {filtered=new List<T>(input.Count-1);for(int j=0;j<i;j++)filtered.Add(input[j]);}
                }
                else filtered?.Add(item);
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
            List<NetNode.MobDie> filtered=null;
            for(int i=0;i<dies.Count;i++)
            {
                var item=dies[i];
                if(Current(item.Generation) && ConfirmedDead(item.Generation,item.MobIndex))
                {if(filtered==null){filtered=new List<NetNode.MobDie>();for(int j=0;j<i;j++)filtered.Add(dies[j]);}}
                else filtered?.Add(item);
            }
            if(filtered!=null)dies=filtered;
        }
    }
    private static void FencePendingAttacks()
    {
        if(ModEntry._net==null || ModEntry._net.IsHost)return;
        lock(Gate)
        {
            var pending=(IList)Field("clientPendingBossAttacks");
            for(int i=pending.Count-1;i>=0;i--)
            {
                var item=pending[i];
                var attack=(NetNode.MobAttack)item.GetType().GetField("Attack").GetValue(item);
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
            if(!DeadOnClient((int)Field("s_levelIdentityToken"),syncId))return true;
            recovered=null;__result=false;return false;
        }
    }
}
