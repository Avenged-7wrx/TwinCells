using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
public sealed partial class CoopSyncFixes
{
    private static void InitializeSleepingTransforms(Harmony harmony)
    {
        if(Disabled("CULLED") || !PrepareMobBindings(typeof(CsfGate),typeof(CsfMobs),typeof(CsfMobCalls),
            typeof(CsfEntityCalls),typeof(CsfRun)))return;
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobStates),null,nameof(PlaceSleepingStates));// M1 HELPER (D-M1-23 b)
        Patch(harmony,typeof(MS),nameof(MS.ApplyIncomingHostMobMoves),null,nameof(PlaceSleepingMoves));
    }
    private static void PlaceSleepingStates(IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        if(states==null)return;
        for(int i=0;i<states.Count;i++)
        {
            var row=states[i];
            PlaceAcceptedSleepingTarget(row.Generation,row.Index);
        }
    }
    private static void PlaceSleepingMoves(IReadOnlyList<NetNode.MobMoveSnapshot> moves)
    {
        if(moves==null)return;
        for(int i=0;i<moves.Count;i++)
        {
            var row=moves[i];
            PlaceAcceptedSleepingTarget(row.Generation,row.Index);
        }
    }
    private static void PlaceAcceptedSleepingTarget(int generation,int id)
    {
        if(ModEntry._net==null || ModEntry._net.IsHost)return;
        lock(Gate)
        {
            if(!Current(generation) || DeadOnClient(generation,id))return;
            // The base mod's typed registry and accepted targets (the objects Field returned), read without boxing.
            CsfMobs.IdToMob.TryGetValue(id,out var mob);
            if(mob==null || !CsfMobs.MobToId.TryGetValue(mob,out var bound) || bound!=id ||
                !CsfMobs.TargetState(mob,out var life,out _,out var targetX,out var targetY))return;
            // The accepted interpolation target already resolves stale/out-of-order packets.
            if(life<=0)return;
            PlaceSleepingReplica(mob,targetX,targetY);
        }
    }
    private static void PlaceSleepingReplica(Mob mob,double worldX,double worldY)
    {
        if(mob==null || mob.destroyed || mob.life<=0 || !double.IsFinite(worldX) || !double.IsFinite(worldY) ||
            CsfMobCalls.IsBossMob(mob) || !CsfMobCalls.MobCulledLocally(mob))return;
        // Its own update does not run while it sleeps. When it wakes, it must not go back to where this player has stopped it.
        MS.EndRest(mob);
        MS.DropAmbush(mob,worldY);
        // The feet of a standing enemy are on the edge between two cells. It belongs to the upper one.
        if(mob.hasGravity)worldY=MS.FootY(worldY);
        if(Math.Abs(CsfMobCalls.WorldX(mob)-worldX)<.01 && Math.Abs(CsfMobCalls.WorldY(mob)-worldY)<.02)return;
        const double cellSize=MS.PixelsPerCase;var x=worldX/cellSize;var y=worldY/cellSize;
        var cx=(int)Math.Floor(x);var cy=(int)Math.Floor(y);
        // Coordinate placement does not unlock AI, force native visibility or run animations. The same virtual method with
        // the same four values (two non-null fractions) as the reflective call; its exception leaves inside a
        // TargetInvocationException, as from MethodInfo.Invoke.
        try{CsfEntityCalls.SetPosCase(mob,cx,cy,x-cx,y-cy);}
        catch(Exception error){throw new TargetInvocationException(error);}
    }
    // Entity.setPosCase(int, int, double?, double?) as an open-instance delegate: it dispatches virtually on the mob, as
    // mob.GetType().GetMethod("setPosCase").Invoke(mob, ...) did (every declaration of the name overrides this one slot).
    private static class CsfEntityCalls
    {
        internal static readonly Action<Mob,int,int,double?,double?> SetPosCase=(Action<Mob,int,int,double?,double?>)Delegate.CreateDelegate(
            typeof(Action<Mob,int,int,double?,double?>),typeof(dc.Entity).GetMethod("setPosCase",BindingFlags.Instance|BindingFlags.Public,null,
                new[]{typeof(int),typeof(int),typeof(double?),typeof(double?)},null)??throw new MissingMethodException("dc.Entity","setPosCase"));
    }
}
