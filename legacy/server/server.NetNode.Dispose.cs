using System.Reflection;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.Network;
using DeadCellsMultiplayerMod.Tools;

public sealed partial class NetNode
{
    // Prepare the game-thread half of a Steam menu exit on a worker during game initialization.
    // Only private managed data is exercised. Live queues, lobby handles and UI stay with their owner.
    internal static void WarmMenuExit() => MenuExitPreparation.Ensure();

    private static class MenuExitPreparation
    {
        internal static void Ensure() { }
        static MenuExitPreparation()
        {
            static void Prepare(Type type, string name)
            {
                const BindingFlags methods = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                var method = type.GetMethod(name, methods)!;
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                // Captures for the deferred cleanup are allocated on the menu thread.
                foreach (var local in method.GetMethodBody()!.LocalVariables)
                    if (local.LocalType.DeclaringType == type && local.LocalType.IsDefined(typeof(CompilerGeneratedAttribute), false))
                        foreach (var ctor in local.LocalType.GetConstructors(methods))
                            RuntimeHelpers.PrepareMethod(ctor.MethodHandle);
            }
            Prepare(typeof(NetNode), nameof(SendControlAndFlush));
            Prepare(typeof(NetNode), nameof(SendFinalSteamControl));
            Prepare(typeof(NetNode), nameof(SendFinal));
            Prepare(typeof(NetNode), nameof(Dispose));
            foreach (var bridge in new[] { typeof(SteamP2PInProcessBridge), typeof(SteamP2PWorkerBridge) })
            {
                Prepare(bridge, nameof(ISteamP2PBridge.SendTrackedAsync));
                Prepare(bridge, nameof(ISteamP2PBridge.SealWrites));
            }
            Prepare(typeof(LifecycleTracker), nameof(LifecycleTracker.TryBeginStop));
            Prepare(typeof(LifecycleTracker), nameof(LifecycleTracker.MarkDisposed));
            Prepare(typeof(NetTrafficDiagnostics), nameof(NetTrafficDiagnostics.RecordSent));
            Prepare(typeof(LobbySession), nameof(LobbySession.TakeSteamCleanup));
            Prepare(typeof(LobbySession), nameof(LobbySession.ResetSteamState));
            Prepare(typeof(SteamConnect), nameof(SteamConnect.TakeHostLobbyWorker));
            Prepare(typeof(ConnectionUI), nameof(ConnectionUI.NotifyConnectionsChanged));
            Prepare(typeof(_ConnectionUI), nameof(_ConnectionUI.InvalidateLobbyPlayerSlots));
            Prepare(typeof(ConnectionUI), "TryGetLiveInstance");
            Prepare(typeof(LobbySession), "get_" + nameof(LobbySession.NetRef));
            Prepare(typeof(SteamP2PInProcessBridge), "get_" + nameof(SteamP2PInProcessBridge.HostLobbyResult));
            Prepare(typeof(Dictionary<ulong, int>), nameof(Dictionary<ulong, int>.Clear));
            foreach (var type in new[] { typeof(SteamConnect), typeof(GameDataSync), typeof(_ConnectionUI), typeof(ConnectionUI) })
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);

            var queue = new SteamOutboundQueue(static _ => { }, static _ => { });
            var bytes = ProtocolWire.Encode("KICK\n", MaxProtocolLineChars).Bytes;
            queue.TryEnqueueTracked(new SteamWrite(1, Steamworks.EP2PSend.k_EP2PSendReliable, 1, bytes, null), out _, out _);
            queue.SealWrites();
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observation = AwaitFinalSteamWrites(new[] { receipt.Task }, null!, string.Empty);
            receipt.SetResult(true);
            observation.GetAwaiter().GetResult();

            // Exercise the CLR's first-use collection and task paths with a private
            // transportless node. It owns no socket, SDK session, lobby or UI state.
            var local = new NetNode();
            local.DisposeCore(resetPublishedSeed: false);
        }
    }

    private NetNode()
    {
        _log = Serilog.Log.Logger;
        _role = NetRole.Host;
        _useSteamTransport = true;
        _bindEp = _destEp = new System.Net.IPEndPoint(System.Net.IPAddress.None, 0);
        _cts = new CancellationTokenSource();
        _finalControlWrite = Task.CompletedTask;
        var peer = new SteamClientConnection(new Steamworks.CSteamID(1), 2);
        _steamClients.Add(2, peer);
        _steamClientIdsBySteam.Add(1, 2);
    }

    /// <summary>
    /// Idempotent, ordered teardown. Calling it twice (menu disconnect racing a receive-loop
    /// cleanup, or a process-exit hook racing either) must be a no-op the second time: on Linux the
    /// second pass used to re-enter Steam/socket disposal while background tasks were still
    /// unwinding, which is what surfaced as a crash report on a normal game exit.
    /// </summary>
    public void Dispose() => DisposeCore(resetPublishedSeed: true);

    private static readonly object RetirementGate = new();
    private static Task retiringTransports = Task.CompletedTask;
    internal static Task RetiringTransports { get { lock (RetirementGate) return retiringTransports; } }

    private void DisposeCore(bool resetPublishedSeed)
    {
        _lifecycle.TryBeginStop();
        TaskCompletionSource<Task> closed;
        lock (RetirementGate)
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
            closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var retirement = closed.Task.Unwrap();
            retiringTransports = retiringTransports.IsCompleted ? retirement : Task.WhenAll(retiringTransports, retirement);
        }
        try { closed.SetResult(RetireTransport(resetPublishedSeed)); }
        catch (Exception ex) { closed.TrySetException(ex); throw; }
    }

    private Task RetireTransport(bool resetPublishedSeed)
    {
        RetirePair(null, sessionEnding: true);
        // 1. Stop accepting new work first so nothing re-enters the structures torn down below.
        var cancellation = _cts;
        // The listening socket owns the bind, independently of accepted peer sockets.
        // Release it before StartHostCore can synchronously bind the replacement.
        try { Interlocked.Exchange(ref _listener, null)?.Stop(); } catch { }
        ISteamP2PBridge? bridge;
        Task? final;
        List<ClientConnection> clients;
        List<SteamClientConnection> steamClients;
        lock (_clientsLock)
        {
            final = _finalControlWrite;
            bridge = Interlocked.Exchange(ref _steamBridge, null);
            bridge?.SealWrites();
            clients = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
                clients.Add(c);
            steamClients = new List<SteamClientConnection>(_steamClients.Count);
            foreach (var c in _steamClients.Values)
                steamClients.Add(c);
            _clients.Clear();
            _steamClients.Clear();
            _steamClientIdsBySteam.Clear();
            _connectedClientCount = 0;
        }
        // Invalidate published game state now. Queue and cache contents belong only to
        // this node and can be released by its teardown after the final record.
        var stream = _stream;
        var socket = _client;
        var leaveLobby = final != null && ReferenceEquals(LobbySession.NetRef, this)
            ? LobbySession.TakeSteamCleanup((bridge as SteamP2PInProcessBridge)?.HostLobbyResult?.LobbyId ?? 0) : null;
        // An admitted TCP final write uses this node's cancellation token.
        var cancelled = final == null || _useSteamTransport ? cancellation?.CancelAsync() : null;
        var accept = _acceptTask;
        var receive = _recvTask;
        var steamReceive = _steamTransportTask;
        var keepAlive = _steamKeepAliveTask;
        _stream = null; _client = null;
        Volatile.Write(ref _hasRemote, false);
        if (resetPublishedSeed) GameDataSync.Seed = 0;
        _lifecycle.MarkDisposed();
        return Task.Run(async () =>
        {
            if (final != null)
            {
                bool late;
                do
                {
                    try { await final.WaitAsync(TimeSpan.FromMilliseconds(FinalDrainMs)).ConfigureAwait(false); }
                    catch (Exception ex) { _log.Warning("[NetNode] Final control drain ended: {Error}", ex.Message); }
                    late = !final.IsCompleted; // a record that goes out from here on needs a linger of its own
                    if (_finalLinger) await Task.Delay(FinalLingerMs).ConfigureAwait(false);
                }
                // The record waits behind another Steam call, here or in the fallback process. After a return to the title it is
                // given up. A quit has a limit of its own on the game thread, and until then the partner can still be told.
                while (late && bridge != null && ModEntry.ProcessExitStarted);
            }
            cancelled ??= cancellation?.CancelAsync() ?? Task.CompletedTask;
            try { bridge?.Dispose(); } catch { }
            try { leaveLobby?.Invoke(); } catch { }
            foreach (var client in clients)
                try { client.Dispose(); } catch { }
            foreach (var peer in steamClients)
                try { peer.Dispose(); } catch { }
            try { stream?.Close(); } catch { }
            try { socket?.Close(); } catch { }
            ClearRetiredState();
            try
            {
                await Task.WhenAll(cancelled, accept ?? Task.CompletedTask, receive ?? Task.CompletedTask,
                    steamReceive ?? Task.CompletedTask, keepAlive ?? Task.CompletedTask).ConfigureAwait(false);
            }
            catch { /* A cancelled or closed transport is expected during retirement. */ }
            _cts = null;
            try { cancellation?.Dispose(); } catch { }
        });
    }

    private void ClearRetiredState()
    {
        CloseRestartConnection();
        _clientReceive?.Retire();
        Interlocked.Exchange(ref _nextHostLevelSeedSequence, 0);
        lock (_hostCacheSync)
        {
            _cachedHostSeed = null;
            _cachedHostRunSeedSequence = null;
            _cachedHostLaunchKind = null;
            _cachedHostRunCommitPayload = null;
            _cachedHostRunExecutePayload = null;
            _cachedHostRunReadyPayload = null;
            _cachedHostRunLaunchSequence = null;
            _displacedHostRun = default;
            _cachedHostBossRune = null;
            _cachedHostSerializerSeq = null;
            _cachedHostSerializerUid = null;
            _cachedHostLevelDescPayload = null;
            _cachedHostLevelSeedsByLevelId.Clear();
            _cachedHostHeroSkin = null;
            _cachedHostHeroHeadSkin = null;
            _cachedHostLevelGraphsByLevelId.Clear();
            _cachedHostGeneratePayload = null;
            _cachedHostCustomGameDataPayload = null;
            _cachedHostRuneProgressPayload = null;
            _cachedHostCoopId = null;
            _cachedHostHasContinueSave = false;
            _cachedDifficultyMobSync = null;
        }
        lock (_sync)
        {
            _remotes.Clear();
            _primaryRemoteId = 0;
            _hasRemote = false;
            _connectedClientCount = 0;
            ClearOrderedWorldReceiveLocked();
            _pendingMobMoves.Clear();
            _hasLocalHpSnapshot = false;
        }
        lock (_usedClientIds)
        {
            _usedClientIds.Clear();
        }
        _acceptTask = null;
        _recvTask = null;
        _steamTransportTask = null;
        _steamKeepAliveTask = null;

        // Keep the cancelled source attached while the captured receive loops unwind.

        // _sendLock is deliberately NOT disposed. Its AsyncWaitHandle is never used, so disposal
        // buys nothing, while an in-flight socket write may still use it.
    }
}
