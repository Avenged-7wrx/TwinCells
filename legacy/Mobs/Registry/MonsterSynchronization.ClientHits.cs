using System;
using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        internal static bool MobSyncActive => MultiplayerSettingsStorage.EnableMobsSync && LobbySession.NetRef?.HostMobSyncDisabled != true;

        private readonly record struct HeldClientHit(NetNode Net, Mob Mob, int Id, int Life,
            double Hint, double X, double Y, long Deadline)
        {
            public string? Source { get; init; }
        }

        private static readonly HeldClientHit[] s_heldClientHits = new HeldClientHit[256];
        private static readonly HeldClientHit[] s_readyClientHits = new HeldClientHit[s_heldClientHits.Length];
        private static bool s_sendingClientHits;
        private static int s_heldClientHitCount;
        private static bool s_retryClientHits;
        private static bool s_waitForHitWire;
        internal static Func<NetNode, bool>? ClientHitWireAdmission;
        private static int s_bindFailureId;
        private static string? s_bindFailure;
        private static string s_bindFailureType = "";
        private static int s_bindFailureCount;

        private static bool ClientHitWireReady(NetNode net) => ClientHitWireAdmission?.Invoke(net) != false;

        // The normal hit has already passed source/suppression checks. Store scalars only:
        // AttackData is recycled and running orig again would apply a second native hit.
        private static void HoldClientHit(NetNode net, Mob mob, int id, int life, double hint, double x, double y) =>
            HoldClientHitWithSource(net, mob, id, life, hint, x, y, null);

        private static void HoldClientHitWithSource(NetNode net, Mob mob, int id, int life, double hint, double x, double y, string? source)
        {
            lock (Sync)
            {
                if (!IsLevelIdentityReadyLocked(mob._level) || !ReferenceEquals(net, LobbySession.NetRef))
                {
                    RecordBindFailure(id, "hit-outside-active-level");
                    return;
                }
                if (id > 0 && BirthIsDead(id)) return;
                if (s_heldClientHitCount == s_heldClientHits.Length)
                {
                    RecordBindFailure(id, "hit-buffer-full");
                    return;
                }
                s_heldClientHits[s_heldClientHitCount++] = new HeldClientHit(net, mob, id, life,
                    hint, x, y, Environment.TickCount64 + 15000) { Source = source };
                if (id > 0) s_retryClientHits = true;
            }
        }

        private static void MoveHeldBirthHits(Mob old, Mob native, int id)
        {
            for (int i = 0; i < s_heldClientHitCount; i++)
            {
                var hit = s_heldClientHits[i];
                if (hit.Id == id || hit.Mob.HashlinkPointer == old.HashlinkPointer || hit.Mob.HashlinkPointer == native.HashlinkPointer)
                    s_heldClientHits[i] = hit with { Mob = native, Id = id };
            }
        }

        // The level token can repeat on Continue. Clear per-ID death evidence together
        // with the lifecycle ledger, independently of the run-scoped story award ledger.
        internal static void ResetClientDeathEvidenceLocked()
        {
            s_acceptedDeaths.Clear();
            s_finishedRuntimeBirths.Clear();
            ResetBossDeathWatchdogStateLocked();
        }

        internal static void AcceptClientDeathLocked(int id)
        {
            if (id <= 0) return;
            s_acceptedDeaths.Add(id);
            DropHeldBirthHits(id, null);
        }

        private static void DropHeldBirthHits(int id, Mob? prior)
        {
            if (s_heldClientHitCount == 0) return;
            int kept = 0;
            for (int i = 0; i < s_heldClientHitCount; i++)
            {
                var hit = s_heldClientHits[i];
                if (hit.Id == id || prior != null && hit.Mob.HashlinkPointer == prior.HashlinkPointer ||
                    OwnsPublishedBirth(id, hit.Mob)) continue;
                s_heldClientHits[kept++] = hit;
            }
            Array.Clear(s_heldClientHits, kept, s_heldClientHitCount - kept);
            s_heldClientHitCount = kept;
            if (kept == 0) s_waitForHitWire = false;
        }

        private static bool BirthIsDead(int id) => s_acceptedDeaths.Contains(id) || s_clientMobLifecycle.IsDead(s_levelIdentityToken, id);

        private static void RecordBindFailure(int id, string reason, string type = "")
        {
            s_bindFailure = reason;
            s_bindFailureId = id;
            s_bindFailureType = type;
            s_bindFailureCount++;
        }

        private static void FlushClientBirthWork(NetNode net)
        {
            if (s_sendingClientHits) return;
            if (s_waitForHitWire && ClientHitWireReady(net)) s_retryClientHits = true;
            if (!s_runtimeCandidates && s_failedRetirements.Count == 0 && (s_bindFailure == null || Environment.TickCount64 < s_nextBindDiagnostic) &&
                (s_heldClientHitCount == 0 || (!s_retryClientHits && Environment.TickCount64 < s_heldClientHits[0].Deadline)))
                return;
            int sendCount = 0, token, build;
            lock (Sync)
            {
                RetirePublishedReplicasLocked();
                if (s_bindFailure != null && Environment.TickCount64 >= s_nextBindDiagnostic)
                {
                    BindDecision(s_bindFailureId, s_bindFailureType, s_bindFailure + " count=" + s_bindFailureCount);
                    s_bindFailure = null;
                    s_bindFailureCount = 0;
                }
                long now = Environment.TickCount64;
                if (s_heldClientHitCount == 0 || (!s_retryClientHits && now < s_heldClientHits[0].Deadline)) return;
                bool ready = ClientHitWireReady(net);
                token = s_levelIdentityToken;
                build = s_levelIdentityGeneration;
                s_retryClientHits = false;
                s_waitForHitWire = !ready;
                int kept = 0;
                for (int i = 0; i < s_heldClientHitCount; i++)
                {
                    var hit = s_heldClientHits[i];
                    if (now >= hit.Deadline || !ReferenceEquals(hit.Net, net))
                    {
                        RecordBindFailure(hit.Id, "hit-expired", hit.Mob.GetType().Name);
                        continue;
                    }
                    int id = hit.Id;
                    if (id <= 0 && !MobToId.TryGetValue(hit.Mob, out id)) TryClientPointerOwner(hit.Mob, out id);
                    if (id > 0 && BirthIsDead(id))
                    {
                        RecordBindFailure(id, "host-confirmed-dead");
                        continue;
                    }
                    if (ready && id > 0 && IdToMob.TryGetValue(id, out var owner))
                    {
                        // Consume before crossing the send boundary, including if the writer faults.
                        // Never resubmit an intent whose transmission may already have started.
                        s_readyClientHits[sendCount++] = hit with { Mob = owner, Id = id };
                        continue;
                    }
                    s_heldClientHits[kept++] = hit;
                }
                Array.Clear(s_heldClientHits, kept, s_heldClientHitCount - kept);
                s_heldClientHitCount = kept;
                if (kept == 0) s_waitForHitWire = false;
                s_sendingClientHits = sendCount > 0;
            }
            // The producer takes the transport lock. Do not nest it under the registry lock.
            try
            {
                for (int i = 0; i < sendCount; i++)
                {
                    var hit = s_readyClientHits[i];
                    if (build != s_levelIdentityGeneration || !ReferenceEquals(net, LobbySession.NetRef))
                    {
                        RecordBindFailure(hit.Id, "hit-session-changed");
                        continue;
                    }
                    if (BirthIsDead(hit.Id)) continue;
                    try { SendClientHit(net, hit.Id, hit.Life, hit.Hint, hit.X, hit.Y, ClientHitType(hit.Mob, hit.Id), token, hit.Source); }
                    catch (Exception) { RecordBindFailure(hit.Id, "hit-send-failed"); }
                }
            }
            finally { Array.Clear(s_readyClientHits, 0, sendCount); s_sendingClientHits = false; }
        }

        private static string ClientHitType(Mob mob, int id)
        {
            // Use the host signature for its reciprocal owner. A class-changing phase publishes
            // a new signature; until then the normal native signature handles the replacement.
            if (s_birthById.TryGetValue(id, out var birth) && !birth.Ambiguous &&
                (ReferenceEquals(mob, birth.Replica) || ReferenceEquals(mob, birth.BoundNative)) &&
                birth.Type.AsSpan(birth.Type.LastIndexOf('|') + 1).SequenceEqual(mob.GetType().Name))
                return birth.Type;
            return BuildMobStateTypeSignature(mob);
        }

        private static void SendClientHit(NetNode net, int id, int life, double hint, double x, double y, string type, int token, string? source = null)
        {
            var update = new NetNode.MobEventUpdate(id, x, y, 0, MobWireCodec.ClientHitEvent.Borrow(life, hint, source), type, token);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(update));
            net.SendMobEvents(SingleUpdate(update));
        }

        private static void ResetClientBirthsLocked()
        {
            if (s_heldClientHitCount > 0)
            {
                RecordBindFailure(s_heldClientHits[0].Id, "level-reset");
                s_bindFailureCount += s_heldClientHitCount - 1;
                if (Environment.TickCount64 >= s_nextBindDiagnostic)
                {
                    BindDecision(s_bindFailureId, "", "level-reset held=" + s_bindFailureCount);
                    s_bindFailure = null;
                    s_bindFailureCount = 0;
                }
            }
            Array.Clear(s_heldClientHits, 0, s_heldClientHitCount);
            s_heldClientHitCount = 0;
            s_retryClientHits = false;
            s_waitForHitWire = false;
            s_runtimeCandidates = false;
            BeginBirthBatchLocked();
            s_failedRetirements.Clear();
            s_registryOrphans.Clear();
            s_readyBirths.Clear();
            s_plannedBirths.Clear();
            ClearPublishedBirthsLocked();
            s_pointerOwners.Clear();
            s_acceptedDeaths.Clear();
        }
    }
}
