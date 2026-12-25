using System;
using System.Collections.Concurrent;
using System.Text;
using Steamworks;

namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// Preferred transport using the SteamAPI already owned and callback-pumped by the game.
    /// </summary>
    internal sealed class SteamP2PInProcessBridge : ISteamP2PBridge
    {
        private const uint SteamMaxPacketSizeBytes = 16u * 1024u * 1024u;
        private const int SteamMinReceiveBufferBytes = 64 * 1024;

        private readonly NetRole _role;
        private readonly ulong _hostSteamId;
        private readonly Callback<P2PSessionRequest_t> _sessionRequestCallback;
        private readonly Callback<P2PSessionConnectFail_t> _sessionFailCallback;
        private readonly ConcurrentQueue<string> _warnings = new();
        private readonly ConcurrentQueue<ulong> _sessionFails = new();
        private readonly ConcurrentDictionary<ulong, byte> _acceptedPeers = new();
        private byte[] _receiveBuffer = new byte[SteamMinReceiveBufferBytes];
        private int _nextReadChannel;
        private long _nextInvalidPacketWarning;
        private int _disposeState;
        private volatile bool _retiring;
        private bool _disposed => Volatile.Read(ref _disposeState) != 0;
        private static SteamP2PInProcessBridge? s_sdkOwner;
        internal static bool HasSdkOwner => Volatile.Read(ref s_sdkOwner) != null;
        private TaskCompletionSource? _closed;
        private TaskCompletionSource Closed => LazyInitializer.EnsureInitialized(ref _closed,
            static () => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        internal static Task PendingRetirement
        {
            get
            {
                var owner = Volatile.Read(ref s_sdkOwner);
                return owner != null && (owner._retiring || owner._disposed) ? owner.Closed.Task : Task.CompletedTask;
            }
        }
        private readonly SteamOutboundQueue _outbound;

        public SteamConnect.HostLobbyResult? HostLobbyResult { get; private set; }
        public ulong LocalSteamId { get; }
        public bool IsRunning => !_disposed;

        private SteamP2PInProcessBridge(
            NetRole role,
            ulong hostSteamId,
            SteamConnect.HostLobbyResult? hostLobbyResult)
        {
            _role = role;
            _hostSteamId = hostSteamId;
            HostLobbyResult = hostLobbyResult;
            LocalSteamId = ModEntry.RunSteamNetworkingSerialized(() => SteamUser.GetSteamID().m_SteamID);

            _sessionRequestCallback = Callback<P2PSessionRequest_t>.Create(OnSessionRequest);
            _sessionFailCallback = Callback<P2PSessionConnectFail_t>.Create(OnSessionFail);
            _outbound = new SteamOutboundQueue(WritePacketOrClose, _warnings.Enqueue);
            ModEntry.RunSteamNetworkingSerialized(() =>
            {
                if (Interlocked.CompareExchange(ref s_sdkOwner, this, null) == null) return;
                _sessionRequestCallback.Dispose();
                _sessionFailCallback.Dispose();
                throw new InvalidOperationException("Another in-process Steam session is active");
            });
        }

        internal static bool TryStartHost(
            int hostPort,
            string hostIp,
            SteamConnect.SteamLobbyVisibility visibility,
            out ISteamP2PBridge? bridge,
            out string error)
        {
            bridge = null;
            error = string.Empty;
            // This synchronous factory also serves direct callers. Wait outside the SDK
            // monitor and before publishing a joinable lobby. The menu defers pending starts.
            PendingRetirement.GetAwaiter().GetResult();
            if (!ModEntry.EnsureSteamApiForNetworking("in-process P2P host fallback"))
            {
                error = "SteamAPI is unavailable in the game process";
                return false;
            }

            SteamConnect.HostLobbyResult? createdLobby = null;
            try
            {
                var lobby = new SteamConnect.HostLobbyResult
                {
                    Success = false,
                    Error = "Steam lobby creation failed"
                };
                var created = ModEntry.RunSteamNetworkingSerialized(() =>
                    SteamConnect.TryCreateLobbyForP2PHost(hostPort, hostIp, visibility, out lobby));
                if (!created || !lobby.Success)
                {
                    error = string.IsNullOrWhiteSpace(lobby.Error) ? "Steam lobby creation failed" : lobby.Error;
                    return false;
                }

                createdLobby = lobby;
                bridge = new SteamP2PInProcessBridge(NetRole.Host, 0UL, lobby);
                return true;
            }
            catch (Exception ex)
            {
                if (createdLobby?.LobbyId > 0UL)
                {
                    try { SteamConnect.LeaveLobby(createdLobby.LobbyId); } catch { }
                }
                error = ex.Message;
                return false;
            }
        }

        internal static bool TryStartClient(
            CSteamID hostSteamId,
            out ISteamP2PBridge? bridge,
            out string error)
        {
            bridge = null;
            error = string.Empty;
            if (hostSteamId.m_SteamID == 0UL)
            {
                error = "Steam host id is missing";
                return false;
            }
            PendingRetirement.GetAwaiter().GetResult();
            if (!ModEntry.EnsureSteamApiForNetworking("in-process P2P client fallback"))
            {
                error = "SteamAPI is unavailable in the game process";
                return false;
            }

            try
            {
                bridge = new SteamP2PInProcessBridge(NetRole.Client, hostSteamId.m_SteamID, null);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TrySend(ulong steamId, EP2PSend sendType, int channel, byte[] payload, out string error)
        {
            error = string.Empty;
            if (_disposed || steamId == 0UL || payload == null || payload.Length == 0)
            {
                SteamTelemetry.RejectInvalid.Add();
                error = "Steam P2P fallback is not available";
                return false;
            }
            if (_role == NetRole.Client && steamId != _hostSteamId)
            {
                SteamTelemetry.RejectPeer.Add();
                error = "Steam client attempted to send to an unexpected peer";
                return false;
            }

            return _outbound.TryEnqueue(new SteamWrite(steamId, sendType, channel, payload, null), out error);
        }

        public bool TrySendPosition(ulong peer, int channel, byte[] payload, out Task<bool> written)
        {
            if (_disposed || peer == 0 || payload.Length == 0 || (_role == NetRole.Client && peer != _hostSteamId))
            {
                CountRejectedSend(peer);
                written = Task.FromResult(false);
                return false;
            }
            return _outbound.TryEnqueueTracked(new SteamWrite(peer, EP2PSend.k_EP2PSendUnreliable, channel, payload, null), out written, out _);
        }

        public Task<bool> SendTrackedAsync(ulong steamId, EP2PSend sendType, int channel, byte[] payload)
        {
            if (_disposed || steamId == 0 || payload.Length == 0 || (_role == NetRole.Client && steamId != _hostSteamId))
            {
                CountRejectedSend(steamId);
                return Task.FromResult(false);
            }
            _outbound.TryEnqueueTracked(new SteamWrite(steamId, sendType, channel, payload, null), out var completed, out _);
            return completed;
        }

        private void CountRejectedSend(ulong peer) =>
            (_role == NetRole.Client && peer != 0 && peer != _hostSteamId
                ? SteamTelemetry.RejectPeer : SteamTelemetry.RejectInvalid).Add();

        public void SetReliableFailureHandler(Action<ulong> handler) => _outbound.ReliableWriteFailed = handler;

        public bool TryClosePeer(ulong steamId)
        {
            return !_disposed && steamId != 0UL &&
                _outbound.TryEnqueue(new SteamWrite(steamId, default, 0, null, null), out _);
        }

        public Task<bool> ClosePeerAsync(ulong steamId)
        {
            if (_disposed || steamId == 0) return Task.FromResult(false);
            _outbound.TryEnqueueTracked(new SteamWrite(steamId, default, 0, null, null), out var completed, out _);
            return completed;
        }

        private void WritePacketOrClose(SteamWrite item)
        {
            long deadline = 0;
            for (int attempt = 0; ; attempt++)
            {
                if (Send(this, in item))
                {
                    if (item.Packet != null) Network.NetTrafficDiagnostics.RecordSent(item.Packet);
                    return;
                }
                if (item.Packet == null)
                    throw new IOException($"Steam close failed for {item.Peer}");
                if (!SteamOutboundQueue.RetryRejected(item.Mode, attempt, ref deadline))
                {
                    (item.Realtime ? SteamTelemetry.RejectSdkU : SteamTelemetry.RejectSdkR).Add();
                    throw new IOException($"Steam send failed to {item.Peer} ({item.Mode}, ch={item.Channel})");
                }
            }
        }

        // SteamWrite already contains the complete immutable send state. Retry and reporting stay outside.
        private static bool Send(SteamP2PInProcessBridge bridge, in SteamWrite item)
        {
            using var monitor = new ModEntry.SteamIoLock(SteamTelemetry.Send, SteamTelemetry.SendBusy, SteamTelemetry.SendWait);
            if (item.Packet == null)
            {
                if (!bridge.IsSdkOwner || !SteamOutboundQueue.CloseSession(item.Peer)) return false;
                bridge._acceptedPeers.TryRemove(item.Peer, out _);
                return true;
            }
            if (!bridge.IsSdkOwner)
            {
                SteamTelemetry.RejectWrite.Add();
                throw new ObjectDisposedException(nameof(SteamP2PInProcessBridge));
            }
            bool accepted;
            try
            {
                accepted = SteamNetworking.SendP2PPacket(new CSteamID(item.Peer), item.Packet,
                    (uint)item.Packet.Length, item.Mode, item.Channel);
            }
            catch
            {
                SteamTelemetry.RejectSdkError.Add();
                throw;
            }
            if (accepted) bridge.RememberHostPeer(item.Peer);
            return accepted;
        }

        // Called with the SDK monitor held.
        private void RememberHostPeer(ulong peer)
        {
            if (_role == NetRole.Host && !_acceptedPeers.ContainsKey(peer)) _acceptedPeers.TryAdd(peer, 0);
        }

        private bool IsSdkOwner => !_disposed && !ModEntry.SteamGone && ReferenceEquals(s_sdkOwner, this);

        public bool TrySetRichPresence(string key, string value, out string error)
        {
            error = string.Empty;
            if (_disposed || string.IsNullOrWhiteSpace(key))
                return false;
            try
            {
                var ok = ModEntry.RunSteamNetworkingSerialized(() =>
                    SteamFriends.SetRichPresence(key, value ?? string.Empty));
                if (!ok)
                    error = "Steam rich presence update failed";
                return ok;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TryClearRichPresence(out string error)
        {
            error = string.Empty;
            if (_disposed)
                return false;
            try
            {
                ModEntry.RunSteamNetworkingSerialized(SteamFriends.ClearRichPresence);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private struct ReadState
        {
            internal uint Bytes;
            internal CSteamID Remote;
            internal string? Warning;
        }

        // Single reader. The size check and read consume one turn on the SDK monitor.
        private static bool Poll(SteamP2PInProcessBridge bridge, int channel, out ReadState state)
        {
            state = default;
            using var monitor = new ModEntry.SteamIoLock(SteamTelemetry.Poll, SteamTelemetry.PollBusy, SteamTelemetry.PollWait);
            if (!bridge.IsSdkOwner || bridge._retiring ||
                !SteamNetworking.IsP2PPacketAvailable(out uint size, channel)) return false;
            // Dispose and SealWrites can publish their flags while availability is in progress.
            if (bridge._disposed || bridge._retiring) return false;
            if (size == 0 || size > SteamMaxPacketSizeBytes)
            {
                state.Warning = SteamP2PWorker.DiscardInvalidPacket(bridge._receiveBuffer, size, channel,
                    ref bridge._nextInvalidPacketWarning);
                return false;
            }
            // No previous datagram needs copying when this scratch buffer grows.
            if (bridge._receiveBuffer.Length < size)
            {
                bridge._receiveBuffer = new byte[Math.Max(size, SteamMinReceiveBufferBytes)];
                if (bridge._disposed || bridge._retiring) return false;
            }
            var buffer = bridge._receiveBuffer;
            if (!SteamNetworking.ReadP2PPacket(buffer, (uint)buffer.Length, out state.Bytes, out state.Remote, channel)
                || state.Bytes == 0) return false;
            // A surviving SDK session may deliver data before a fresh request callback.
            bridge.RememberHostPeer(state.Remote.m_SteamID);
            return state.Bytes <= buffer.Length;
        }

        // Only the packet reader calls this, outside the host's slot lock.
        internal void SampleSessionState(ulong peer)
        {
            if (peer == 0) return;
            using var monitor = new ModEntry.SteamIoLock(SteamTelemetry.Poll, SteamTelemetry.PollBusy, SteamTelemetry.PollWait);
            if (!IsSdkOwner || _retiring) return;
            try
            {
                if (SteamNetworking.GetP2PSessionState(new CSteamID(peer), out var state) &&
                    state.m_bConnectionActive != 0 && state.m_bConnecting == 0 && state.m_eP2PSessionError == 0)
                {
                    SteamTelemetry.StateSamples.Add();
                    SteamTelemetry.Relay.Set(state.m_bUsingRelay == 0 ? 0 : 1);
                    SteamTelemetry.QueuedBytes.Set(state.m_nBytesQueuedForSend);
                    return;
                }
            }
            catch (Exception)
            {
                // An optional observation must not fail the receive loop.
                SteamTelemetry.StateMiss.Add();
                return;
            }
            SteamTelemetry.StateMiss.Add();
        }

        // The packet reader samples, the game thread acts.
        private int _lobbyMisses;
        internal volatile bool LobbyLost;
        internal void SampleLobby()
        {
            if (LobbyLost || HostLobbyResult?.LobbyId is not (> 0UL and var lobby)) return;
            using var monitor = new ModEntry.SteamIoLock(SteamTelemetry.Poll, SteamTelemetry.PollBusy, SteamTelemetry.PollWait);
            if (!IsSdkOwner || _retiring) return;
            LobbyLost = SteamP2PWorker.LobbyGone(lobby, LocalSteamId, ref _lobbyMisses);
        }

        internal void ReplaceLobby(SteamConnect.HostLobbyResult lobby)
        {
            HostLobbyResult = lobby;
            _lobbyMisses = 0;
            LobbyLost = false;
        }

        public bool TryReadPacket(out SteamP2PWorkerPacket packet)
        {
            packet = default;
            if (_disposed || _retiring)
                return false;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var channel = (_nextReadChannel + attempt) & 1;
                try
                {
                    if (!Poll(this, channel, out var state))
                    {
                        if (state.Warning != null) _warnings.Enqueue(state.Warning);
                        continue;
                    }
                    var bytesRead = state.Bytes;
                    var remote = state.Remote;
                    Network.NetTrafficDiagnostics.RecordReceived(_receiveBuffer.AsSpan(0, (int)bytesRead), datagram: true);
                    if (_role == NetRole.Client && remote.m_SteamID != _hostSteamId)
                        continue;

                    _nextReadChannel = (channel + 1) & 1;
                    packet = new SteamP2PWorkerPacket(
                        remote.m_SteamID,
                        channel,
                        Encoding.UTF8.GetString(_receiveBuffer, 0, (int)bytesRead));
                    return true;
                }
                catch (Exception ex)
                {
                    _warnings.Enqueue($"Steam receive error: {ex.Message}");
                }
            }

            _nextReadChannel = (_nextReadChannel + 1) & 1;
            return false;
        }

        public bool TryReadWarning(out string warning) => _warnings.TryDequeue(out warning!);
        public bool TryReadSessionFail(out ulong steamId) => _sessionFails.TryDequeue(out steamId);

        private void OnSessionRequest(P2PSessionRequest_t data)
        {
            if (_disposed)
                return;
            var remote = data.m_steamIDRemote;
            if (_role == NetRole.Client && remote.m_SteamID != _hostSteamId)
                return;

            try
            {
                ModEntry.RunSteamNetworkingSerialized(() =>
                {
                    if (!_disposed && !_retiring && ReferenceEquals(s_sdkOwner, this) && SteamNetworking.AcceptP2PSessionWithUser(remote))
                        RememberHostPeer(remote.m_SteamID);
                });
            }
            catch (Exception ex)
            {
                _warnings.Enqueue($"Steam session accept failed: {ex.Message}");
            }
        }

        private void OnSessionFail(P2PSessionConnectFail_t data)
        {
            if (!_disposed && data.m_steamIDRemote.m_SteamID != 0UL)
                _sessionFails.Enqueue(data.m_steamIDRemote.m_SteamID);
        }

        public void SealWrites()
        {
            _retiring = true;
            _outbound.SealWrites();
        }

        internal Task WhenDrained() => _outbound.WhenDrained();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
            _ = Task.Run(FinishDisposal);
        }

        private async Task FinishDisposal()
        {
            _outbound.Cancel();
            ModEntry.RunSteamNetworkingSerialized(() =>
            {
                bool ownsSessions = ReferenceEquals(s_sdkOwner, this);
                if (_role == NetRole.Client && _hostSteamId != 0) _acceptedPeers.TryAdd(_hostSteamId, 0);
                CloseRetiringPeers();
                if (ownsSessions && _role == NetRole.Host)
                    try { SteamFriends.ClearRichPresence(); } catch { }
                if (HostLobbyResult?.LobbyId > 0UL && (ownsSessions || s_sdkOwner?.HostLobbyResult?.LobbyId != HostLobbyResult.LobbyId))
                    try { SteamConnect.LeaveLobby(HostLobbyResult.LobbyId); } catch { }
                try { _sessionRequestCallback.Dispose(); } catch { }
                try { _sessionFailCallback.Dispose(); } catch { }
            });

            // The SDK packet queues are process-wide. An unread control still belongs to
            // this owner while its account has an unconfirmed close.
            int retryMs = 1000;
            while (!_acceptedPeers.IsEmpty && !ModEntry.SteamGone)
            {
                await Task.Delay(retryMs).ConfigureAwait(false);
                ModEntry.RunSteamNetworkingSerialized(CloseRetiringPeers);
                retryMs = Math.Min(8000, retryMs * 2);
            }
            Interlocked.CompareExchange(ref s_sdkOwner, null, this);
            Closed.TrySetResult();
        }

        // Called under the SDK monitor. A failed close or state query retains the account.
        private void CloseRetiringPeers()
        {
            if (!ReferenceEquals(s_sdkOwner, this))
            {
                _acceptedPeers.Clear();
                return;
            }
            foreach (var peer in _acceptedPeers)
            {
                try
                {
                    if (SteamOutboundQueue.CloseSession(peer.Key)) _acceptedPeers.TryRemove(peer.Key, out _);
                }
                catch { /* Retry this account after releasing the SDK monitor. */ }
            }
        }
    }
}
