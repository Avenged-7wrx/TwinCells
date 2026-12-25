using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // A regular member here would renumber the IsSyncMobByType lambda pinned by OptClient.
    // The static extension keeps the call on MobsSynchronization without moving that pin.
    internal static class EarlyMoveConsume
    {
        extension(MobsSynchronization)
        {
            // Moves are published by the reader. Leave the ordered inbox and the late
            // pass alone so moves received during the native update still get picked up.
            internal static void ConsumeEarlyHostMobMoves(NetNode net)
            {
                if (net.IsHost || !net.IsAlive || !MobsSynchronization.MobSyncActive || net.ManifestConsumeHeld ||
                    IsSyncQuiescedForTransition(null) || !IsIncomingMobIdentityReady(null) ||
                    !net.TryConsumeEarlyMobMoves(out var moves))
                    return;

                // Match the late consumer's lifetime and transition recheck.
                var start = RuntimeHitchWatch.Start();
                try
                {
                    MobSyncTrace.LogRecvMoves("hostMovesFromHost", moves);
                    if (!IsSyncQuiescedForTransition(null))
                        MobsSynchronization.ApplyIncomingHostMobMoves(moves);
                }
                finally
                {
                    NetNode.ReleaseConsumedList(moves);
                    FrameCounters.EarlyMobMoves(RuntimeHitchWatch.GetElapsedMilliseconds(start));
                }
            }
        }

        // Static accessors bind to the existing private methods. The first parameter
        // identifies the declaring type and is ignored at runtime.
        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
        private static extern bool IsSyncQuiescedForTransition(MobsSynchronization? owner);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
        private static extern bool IsIncomingMobIdentityReady(MobsSynchronization? owner);
    }

    /// <summary>
    /// Per-frame incoming network consume for mob sync. Keep this synchronous: async state machines and
    /// <c>Task.Yield()</c> in the frame path create avoidable scheduler churn and sync-over-async stalls.
    /// </summary>
    public partial class MobsSynchronization
    {
        private static void RunHostIncomingFrameConsume(NetNode net)
        {
            if (!IsIncomingMobIdentityReady())
                return;

            ConsumeIncomingClientMobStates(net);
            ConsumeIncomingMobDraws(net);
            ConsumeIncomingMobDies(net);
            ConsumeIncomingMobHits(net);
        }

        // The definition of an animation came after its row. The row's pose is long applied, so only the animation is
        // left: for the same birth, in the same world, unless something newer has been shown since.
        private static void ConsumeLateMobAnims(NetNode net)
        {
            s_lateMobAnimsScratch.Clear();
            if (!net.TryConsumeLateMobAnims(s_lateMobAnimsScratch) || IsSyncQuiescedForTransition())
                return;

            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                foreach (var row in s_lateMobAnimsScratch)
                    if (row.Generation == s_levelIdentityToken && !BirthIsDead(row.Index) &&
                        ResolveTrackedMobBySyncIdLocked(row.Index) is { } mob &&
                        clientMobTargets.TryGetValue(mob, out var target) &&
                        AcceptClientAnimLocked(row.Index, row.AnimPayload, row.AnimTime, reliable: false, row.AnimFlags, row.AnimFrame))
                        clientMobTargets[mob] = target.WithAnim(row.AnimPayload);
            }
        }

        internal static void RunClientIncomingFrameConsume(NetNode net)
        {
            if (!IsIncomingMobIdentityReady())
                return;

            // Bind NetIds from the host spawn table before applying state/move/die packets.
            if (s_runtimeCandidates)
                lock (Sync) RetirePublishedReplicasLocked();
            FinishEncounterRegistrations();
            BossPartRoster.OwnerBindingsReady();
            ConsumeIncomingMobRegistry(net);
            try
            {
                // Takes the verdicts too and settles the guest's own strikes, before any HP or death of this frame.
                ConsumeIncomingHostMobStates(net);
                ConsumeLateMobAnims(net);
                ConsumeIncomingHostMobMoves(net);
                RetryPendingClientBossAttacks();
                ReplayWaitingCues();
                ConsumeIncomingHostMobAttacks(net);
                ConsumeIncomingMobDies(net);
                ConsumeIncomingMobHits(net);
            }
            finally { ReleaseClientHits(); }
            RetryDeferredOwnedReplicas(net);
            FlushClientBirthWork(net);

            // After all authoritative packets for this frame have been applied, complete any boss
            // death the packets alone could not finish (unresolved MOBDIE, stranded zero-life boss).
            ProcessClientBossDeathWatchdog();
            if (s_reconcileCompletedDoors) ReconcileCompletedBossDoors();

            if (MobSyncTrace.ClientDiagProbeEnabled)
            {
                lock (Sync) FlushClientDiagPerfLocked();
            }
        }
    }
}
