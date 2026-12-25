using System.Diagnostics;
using System.Globalization;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal const string ContinueReasonOk = "OK";
        // The host lobby shows this one with the way out: pair progress.
        internal const string ContinueReasonGuest = "Client has no continue save";
        internal static readonly Dictionary<int, RemoteCoopState> _remoteCoopStates = new();
        internal static bool _receivedLaunchPayload;
        internal static bool _receivedNewCoopWorldPrepared;
        internal static bool _pendingNewCoopWorldIdAssigned;
        internal static string? _storedPendingNewCoopWorldCoopId;
        internal static int? _storedPendingNewCoopWorldSeed;
        internal static int _continueSaveCacheSlot = -1;
        internal static long _continueSaveCacheTicks;
        internal static bool _continueSaveCacheValid;
        internal static bool _continueSaveCacheHasSave;
        internal static string _continueSaveCacheReason = ContinueReasonOk;
        internal static string _lastLoggedClientContinueBlockReason = string.Empty;
        internal const double ContinueSaveCacheSeconds = 1.0;

        public static void ReceiveRemoteCoopState(int userId, string? coopId, bool hasContinueSave)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return;
            if (userId <= 0)
                return;

            var normalized = MUser.NormalizeCoopId(coopId);
            lock (Sync)
            {
                _remoteCoopStates[userId] = new RemoteCoopState(normalized, hasContinueSave);
            }

            TryStoreRemoteCoopIdForPendingNewGame();
            RequestLobbyMenuRefresh();
        }

        internal static void ResetRemoteCoopStateLocked()
        {
            _remoteCoopStates.Clear();
            _receivedLaunchPayload = false;
            _receivedNewCoopWorldPrepared = false;
            _pendingNewCoopWorldIdAssigned = false;
            _storedPendingNewCoopWorldCoopId = null;
            _storedPendingNewCoopWorldSeed = null;
            _lastLoggedClientContinueBlockReason = string.Empty;
        }

        internal static void SendCoopStateToRemote()
        {
            if (TwinCells.Pairs.PairMode.Enabled) return;
            var net = NetRef;
            if (net == null || !net.IsAlive)
                return;

            var localCoopId = MUser.GetCurrentCoopId() ?? string.Empty;
            var hasContinueSave = HasLocalContinueSaveState(out _);

            try
            {
                net.SendCoopState(localCoopId, hasContinueSave);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send coop id: {Message}", ex.Message);
            }
        }

        internal static void NotifyMultiplayerSaveSlotChanged()
        {
            InvalidateLocalContinueSaveStateCache();
            _ConnectionUI.RefreshLocalHeroCosmeticsForSaveSlot();
            PublishLobbyDifficulty(resend: true);
            SendCoopStateToRemote();
            SendLocalCosmeticsToRemote();
            RequestLobbyMenuRefresh();
        }

        internal static void PrepareCoopIdentityForPendingLaunch(PendingLaunchAction action)
        {
            if (_role != NetRole.Host || TwinCells.Pairs.PairMode.Enabled)
                return;

            if (action != PendingLaunchAction.NewGame)
            {
                lock (Sync)
                {
                    _pendingNewCoopWorldIdAssigned = false;
                }

                SendCoopStateToRemote();
                return;
            }

            var shouldCreate = false;
            lock (Sync)
            {
                if (!_pendingNewCoopWorldIdAssigned ||
                    RunLaunchCoordinator.GetPendingLaunchIntent().Action != PendingLaunchAction.NewGame)
                {
                    _pendingNewCoopWorldIdAssigned = true;
                    shouldCreate = true;
                }
            }

            if (!shouldCreate)
            {
                SendCoopStateToRemote();
                return;
            }

            int? seed;
            lock (Sync)
            {
                seed = _serverSeed;
            }

            var coopId = MUser.EnsureCoopIdForNewCoopWorld(_playerId, seed);
            _log?.Information("[NetMod] Created coop id {CoopId} for new coop world", coopId);
            SendCoopStateToRemote();
        }

        internal static void TryStoreRemoteCoopIdForPendingNewGame()
        {
            if (TwinCells.Pairs.PairMode.Enabled) return;
            string? remoteCoopId;
            int? seed;
            lock (Sync)
            {
                if (_role != NetRole.Client ||
                    !_receivedLaunchPayload ||
                    !_receivedNewCoopWorldPrepared ||
                    RunLaunchCoordinator.GetPendingLaunchIntent().Action != PendingLaunchAction.NewGame)
                {
                    return;
                }

                if (!_remoteCoopStates.TryGetValue(1, out var hostState) ||
                    string.IsNullOrWhiteSpace(hostState.CoopId))
                {
                    return;
                }

                remoteCoopId = hostState.CoopId;
                seed = _remoteSeed;
                if (string.Equals(_storedPendingNewCoopWorldCoopId, remoteCoopId, StringComparison.Ordinal) &&
                    _storedPendingNewCoopWorldSeed == seed)
                {
                    return;
                }
            }

            if (!MUser.SetCoopId(remoteCoopId, GetRemoteHostIdentity(), seed))
            {
                _log?.Warning("[NetMod] Failed to store host coop id for new coop world");
                return;
            }

            lock (Sync)
            {
                _storedPendingNewCoopWorldCoopId = remoteCoopId;
                _storedPendingNewCoopWorldSeed = seed;
            }

            _log?.Information("[NetMod] Stored host coop id {CoopId} for new coop world", remoteCoopId);
            SendCoopStateToRemote();
        }

        internal static bool CanHostStartContinue(out string reason)
        {
            if (!AllPlayersReady())
            {
                reason = "Not all players ready";
                return false;
            }

            return IsHostContinueCompatible(out reason);
        }

        internal static bool IsHostContinueCompatible(out string reason)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return TwinCells.Pairs.PairMode.CanContinue(out reason);
            if (!TryGetLocalContinueReadiness(out _, out reason))
                return false;

            // A guest never writes a run file. A file in its slot is another run, whatever its co-op id says,
            // and the restored floor could not be synchronized either. Only a host alone continues a manual slot.
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.TryGetRemoteUserSnapshots(out var snapshots))
                return true;

            try
            {
                foreach (var remote in snapshots)
                {
                    if (remote.Id <= 0)
                        continue;
                    reason = ContinueReasonGuest;
                    return false;
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(snapshots);
            }

            return true;
        }

        internal static bool CanClientAcceptContinueLaunchLocked(out string reason)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return TwinCells.Pairs.PairMode.CanContinue(out reason);
            // The guest's own slot file is never the host's run (see IsHostContinueCompatible).
            reason = "The host continues a manual slot save";
            return false;
        }

        internal static bool TryGetLocalContinueReadiness(out string localCoopId, out string reason)
        {
            localCoopId = string.Empty;

            if (!HasLocalContinueSaveState(out reason))
                return false;

            var coopId = MUser.GetCurrentCoopId();
            if (string.IsNullOrWhiteSpace(coopId))
            {
                reason = "No local coop id";
                return false;
            }

            localCoopId = coopId;
            reason = ContinueReasonOk;
            return true;
        }

        // The reasons above are for the log. The disabled Continue button says what to do instead.
        private static string ContinueReasonText(string reason) => reason switch
        {
            "No local coop id" => PairText("Start a new run first. An imported save cannot be continued in co-op.",
                "Сначала начните новый забег. Импортированное сохранение нельзя продолжить вдвоём."),
            "No continue save" => PairText("This slot has no saved run. Start a new one.",
                "В этом слоте нет сохранённого забега. Начните новый."),
            "This co-op campaign has ended" => PairText("This co-op campaign is over. Start a new run.",
                "Эта совместная кампания завершена. Начните новый забег."),
            _ => reason
        };

        internal static bool HasLocalContinueSaveState(out string reason)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return TwinCells.Pairs.PairMode.CanContinue(out reason);
            var slot = ResolveCurrentSaveSlotForCache();
            var now = Stopwatch.GetTimestamp();
            lock (Sync)
            {
                if (_continueSaveCacheValid &&
                    _continueSaveCacheSlot == slot &&
                    Stopwatch.GetElapsedTime(_continueSaveCacheTicks, now).TotalSeconds < ContinueSaveCacheSeconds)
                {
                    reason = _continueSaveCacheReason;
                    return _continueSaveCacheHasSave;
                }
            }

            var hasSave = ReadLocalContinueSaveState(out reason);
            lock (Sync)
            {
                _continueSaveCacheSlot = slot;
                _continueSaveCacheTicks = now;
                _continueSaveCacheValid = true;
                _continueSaveCacheHasSave = hasSave;
                _continueSaveCacheReason = reason;
            }

            return hasSave;
        }

        internal static bool ReadLocalContinueSaveState(out string reason)
        {
            try
            {
                if (TwinCells.Story.ManualStoryRuntime.Retired(ResolveCurrentSaveSlotForCache(), MUser.GetCurrentCoopId()))
                {
                    reason = "This co-op campaign has ended";
                    return false;
                }
                var relativePath = GetMultiplayerSaveRelativeFilePath(null);
                if (!dc.tool.File.Class.exists.Invoke(MakeHLString(relativePath)))
                {
                    reason = "No continue save";
                    return false;
                }

                // Lobby readiness only needs to know whether a local continue file exists.
                // Do NOT deserialize the live Dead Cells save here. Repeated Save.readSave calls
                // from the lobby can instantiate engine-owned cooldown/reference graphs and, on
                // some saves, fatally cross-cast CdInst/Cooldown before the player even presses
                // Continue. Vanilla remains responsible for the real load when Continue is chosen.
                reason = ContinueReasonOk;
                return true;
            }
            catch (Exception ex)
            {
                reason = "No continue save";
                _log?.Warning("[NetMod] Failed to check multiplayer continue save presence: {Message}", ex.Message);
                return false;
            }
        }

        internal static void InvalidateLocalContinueSaveStateCache()
        {
            lock (Sync)
            {
                _continueSaveCacheValid = false;
                _continueSaveCacheSlot = -1;
                _continueSaveCacheTicks = 0;
                _continueSaveCacheHasSave = false;
                _continueSaveCacheReason = ContinueReasonOk;
            }
        }

        internal static int ResolveCurrentSaveSlotForCache()
        {
            try
            {
                var current = dc.Main.Class.ME?.options?.curSlot;
                if (current.HasValue && current.Value >= 0)
                    return current.Value;
            }
            catch
            {
            }

            return 0;
        }

        internal static void LogClientContinueBlockReasonLocked(string reason)
        {
            if (string.Equals(_lastLoggedClientContinueBlockReason, reason, StringComparison.Ordinal))
                return;

            _lastLoggedClientContinueBlockReason = reason;
            _log?.Warning("[NetMod] Continue Coop blocked on client: {Reason}", reason);
        }

        internal static string GetRemoteHostIdentity()
        {
            if (_steamHostSteamId != 0UL)
                return _steamHostSteamId.ToString(CultureInfo.InvariantCulture);

            return string.IsNullOrWhiteSpace(_remoteUsername)
                ? "host"
                : _remoteUsername.Trim();
        }

        internal readonly struct RemoteCoopState
        {
            public readonly string? CoopId;
            public readonly bool HasContinueSave;

            public RemoteCoopState(string? coopId, bool hasContinueSave)
            {
                CoopId = coopId;
                HasContinueSave = hasContinueSave;
            }
        }
    }
}
