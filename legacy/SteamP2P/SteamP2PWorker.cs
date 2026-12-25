
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using ModCore.Utilities;
using Newtonsoft.Json;
using Steamworks;

namespace DeadCellsMultiplayerMod
{
    internal static class SteamP2PWorkerEnvironment
    {
        public const string EnvWorkerMode = "DCCM_STEAM_WORKER_MODE";
        public const string WorkerModeP2P = "p2p";
        public const string EnvRole = "DCCM_STEAM_P2P_ROLE";
        public const string EnvHostSteamId = "DCCM_STEAM_P2P_HOST_STEAM_ID";
        public const string EnvCommandPipe = "DCCM_STEAM_P2P_COMMAND_PIPE";
        public const string EnvEventPipe = "DCCM_STEAM_P2P_EVENT_PIPE";
        public const string EnvHostPort = "DCCM_STEAM_P2P_HOST_PORT";
        public const string EnvHostIp = "DCCM_STEAM_P2P_HOST_IP";
        public const string EnvLobbyVisibility = "DCCM_STEAM_P2P_LOBBY_VISIBILITY";
        public const string EnvDebugP2P = "DCCM_STEAM_P2P_DEBUG";

        // Reuse SteamConnect bootstrap error path to capture startup failures before pipes are ready.
        public const string EnvBootstrapResponsePath = "DCCM_STEAM_CONNECT_RESPONSE_PATH";
    }

    internal readonly struct SteamP2PWorkerPacket
    {
        public readonly ulong RemoteSteamId;
        public readonly int Channel;
        public readonly string Payload;

        public SteamP2PWorkerPacket(ulong remoteSteamId, int channel, string payload)
        {
            RemoteSteamId = remoteSteamId;
            Channel = channel;
            Payload = payload ?? string.Empty;
        }
    }

    internal interface ISteamP2PBridge : IDisposable
    {
        bool IsRunning { get; }
        SteamConnect.HostLobbyResult? HostLobbyResult { get; }
        ulong LocalSteamId { get; }
        bool TrySend(ulong steamId, EP2PSend sendType, int channel, byte[] payload, out string error);
        bool TrySendPosition(ulong peer, int channel, byte[] payload, out Task<bool> written);
        Task<bool> SendTrackedAsync(ulong steamId, EP2PSend sendType, int channel, byte[] payload);
        void SetReliableFailureHandler(Action<ulong> handler);
        void SealWrites();
        bool TryClosePeer(ulong steamId);
        Task<bool> ClosePeerAsync(ulong steamId);
        bool TrySetRichPresence(string key, string value, out string error);
        bool TryClearRichPresence(out string error);
        bool TryReadPacket(out SteamP2PWorkerPacket packet);
        bool TryReadWarning(out string warning);
        bool TryReadSessionFail(out ulong steamId);
    }

    internal sealed class SteamP2PWorkerBridge : ISteamP2PBridge
    {
        private const int StartupTimeoutMs = 15000;
        private const int PipeConnectPollMs = 25;

        private readonly Process _process;
        private readonly NamedPipeServerStream _commandPipe;
        private readonly NamedPipeServerStream _eventPipe;
        private readonly StreamWriter _commandWriter;
        private readonly StreamReader _eventReader;
        private readonly string _bootstrapResponsePath;
        private readonly object _commandSync = new();
        private readonly Channel<SteamP2PWorkerPacket> _packets = Channel.CreateBounded<SteamP2PWorkerPacket>(
            new BoundedChannelOptions(4096)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });
        private readonly ConcurrentQueue<string> _warnings = new();
        private readonly ConcurrentQueue<ulong> _sessionFailSteamIds = new();
        private readonly CancellationTokenSource _readerCts = new();
        private readonly Task _readerTask;
        private volatile bool _disposed;

        public SteamConnect.HostLobbyResult? HostLobbyResult { get; }
        public ulong LocalSteamId { get; }

        private SteamP2PWorkerBridge(
            Process process,
            NamedPipeServerStream commandPipe,
            NamedPipeServerStream eventPipe,
            StreamWriter commandWriter,
            StreamReader eventReader,
            string bootstrapResponsePath,
            SteamConnect.HostLobbyResult? hostLobbyResult,
            ulong localSteamId)
        {
            _process = process;
            _commandPipe = commandPipe;
            _eventPipe = eventPipe;
            _commandWriter = commandWriter;
            _eventReader = eventReader;
            _bootstrapResponsePath = bootstrapResponsePath;
            HostLobbyResult = hostLobbyResult;
            LocalSteamId = localSteamId;
            _readerTask = Task.Run(() => EventReaderLoop(_readerCts.Token));
        }

        public bool IsRunning
        {
            get
            {
                if (_disposed)
                    return false;

                try
                {
                    return !_process.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }

        public static bool TryStart(
            NetRole role,
            CSteamID hostSteamId,
            int hostPort,
            string? hostIp,
            SteamConnect.SteamLobbyVisibility lobbyVisibility,
            out SteamP2PWorkerBridge? bridge,
            out string error)
        {
            bridge = null;
            error = "Steam P2P worker failed to start";

            var commandPipeName = $"dccm_steam_p2p_cmd_{Guid.NewGuid():N}";
            var eventPipeName = $"dccm_steam_p2p_evt_{Guid.NewGuid():N}";
            var responsePath = Path.Combine(Path.GetTempPath(), $"dccm_steam_p2p_resp_{Guid.NewGuid():N}.json");

            NamedPipeServerStream? commandPipe = null;
            NamedPipeServerStream? eventPipe = null;
            Process? process = null;
            StreamWriter? commandWriter = null;
            StreamReader? eventReader = null;

            try
            {
                commandPipe = new NamedPipeServerStream(
                    commandPipeName,
                    PipeDirection.Out,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                eventPipe = new NamedPipeServerStream(
                    eventPipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                var startInfo = SteamConnect.BuildWorkerStartInfoForRuntime();
                startInfo.Environment[SteamP2PWorkerEnvironment.EnvWorkerMode] = SteamP2PWorkerEnvironment.WorkerModeP2P;
                startInfo.Environment[SteamP2PWorkerEnvironment.EnvRole] = role == NetRole.Host ? "host" : "client";
                startInfo.Environment[SteamP2PWorkerEnvironment.EnvHostSteamId] = hostSteamId.m_SteamID.ToString(CultureInfo.InvariantCulture);
                startInfo.Environment[SteamP2PWorkerEnvironment.EnvCommandPipe] = commandPipeName;
                startInfo.Environment[SteamP2PWorkerEnvironment.EnvEventPipe] = eventPipeName;
                startInfo.Environment[SteamP2PWorkerEnvironment.EnvBootstrapResponsePath] = responsePath;
                startInfo.Environment["SteamAppId"] = "588650";
                startInfo.Environment["SteamGameId"] = "588650";
                if (role == NetRole.Host && hostPort > 0)
                {
                    startInfo.Environment[SteamP2PWorkerEnvironment.EnvHostPort] = hostPort.ToString(CultureInfo.InvariantCulture);
                    startInfo.Environment[SteamP2PWorkerEnvironment.EnvHostIp] = hostIp ?? string.Empty;
                    startInfo.Environment[SteamP2PWorkerEnvironment.EnvLobbyVisibility] = lobbyVisibility.ToString();
                }

                var assemblyPath = typeof(SteamP2PWorkerBridge).Assembly.Location;
                if (string.IsNullOrWhiteSpace(assemblyPath))
                {
                    error = "Steam P2P worker assembly path is unavailable";
                    return false;
                }

                var loadAssemblies = SteamConnect.BuildWorkerLoadAssembliesForRuntime(assemblyPath);
                process = WorkerProcessUtils.StartWorkerProcess(
                    typeof(SteamWorkerBootstrap).AssemblyQualifiedName!,
                    nameof(SteamWorkerBootstrap.WorkerEntry),
                    startInfo,
                    loadAssemblies);

                if (process == null)
                {
                    error = "Steam P2P worker process was not started";
                    return false;
                }

                var cmdConnectTask = commandPipe.WaitForConnectionAsync();
                var evtConnectTask = eventPipe.WaitForConnectionAsync();
                if (!WaitForPipeConnections(cmdConnectTask, evtConnectTask, process, StartupTimeoutMs))
                {
                    error = BuildStartupError("Steam P2P worker pipe connection timeout", process, responsePath);
                    return false;
                }

                commandWriter = new StreamWriter(commandPipe, new UTF8Encoding(false), 4096, leaveOpen: true)
                {
                    AutoFlush = true
                };
                eventReader = new StreamReader(eventPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                var ready = ReadReadyEvent(eventReader, process, responsePath, StartupTimeoutMs, out var readyError);
                if (ready == null || !ready.Success)
                {
                    error = string.IsNullOrWhiteSpace(readyError)
                        ? "Steam P2P worker startup did not return ready state"
                        : readyError;
                    return false;
                }

                SteamConnect.HostLobbyResult? hostLobbyResult = null;
                if (role == NetRole.Host && ready.LobbyId != 0UL)
                {
                    hostLobbyResult = new SteamConnect.HostLobbyResult
                    {
                        Success = true,
                        LobbyId = ready.LobbyId,
                        HostIp = ready.HostIp ?? string.Empty,
                        HostPort = ready.HostPort,
                        PersonaName = ready.PersonaName ?? string.Empty,
                        Visibility = lobbyVisibility
                    };
                }

                bridge = new SteamP2PWorkerBridge(process, commandPipe, eventPipe, commandWriter, eventReader, responsePath, hostLobbyResult, ready.SteamId);
                commandPipe = null;
                eventPipe = null;
                commandWriter = null;
                eventReader = null;
                process = null;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.ToString();
                return false;
            }
            finally
            {
                if (process != null)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(true);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        try { process.Dispose(); } catch { }
                    }
                }

                try { commandWriter?.Dispose(); } catch { }
                try { eventReader?.Dispose(); } catch { }
                try { commandPipe?.Dispose(); } catch { }
                try { eventPipe?.Dispose(); } catch { }

                if (bridge == null)
                {
                    try
                    {
                        if (File.Exists(responsePath))
                            File.Delete(responsePath);
                    }
                    catch
                    {
                    }
                }
            }
        }

        public bool TrySend(ulong steamId, EP2PSend sendType, int channel, byte[] payload, out string error)
        {
            error = string.Empty;

            if (_disposed || payload == null || payload.Length == 0)
            {
                SteamTelemetry.RejectInvalid.Add();
                error = "Steam P2P worker is not available";
                return false;
            }

            return Outbound.TryEnqueue(new SteamWrite(steamId, sendType, channel, payload, null), out error);
        }

        public Task<bool> SendTrackedAsync(ulong steamId, EP2PSend sendType, int channel, byte[] payload)
        {
            if (_disposed || steamId == 0 || payload.Length == 0)
            {
                SteamTelemetry.RejectInvalid.Add();
                return Task.FromResult(false);
            }
            WorkerCommand? tag = null;
            if (s_replay.Bridge == this && s_replay.Peer == steamId)
                tag = new WorkerCommand { Type = WorkerCommandTypes.Send, SteamId = steamId, Channel = channel,
                    SendType = sendType.ToString(), ReplayReceipt = s_replay.Receipt };
            Outbound.TryEnqueueTracked(new SteamWrite(steamId, sendType, channel, payload, tag), out var completed, out _);
            return completed;
        }

        public void SetReliableFailureHandler(Action<ulong> handler)
        {
            Outbound.ReliableWriteFailed = handler;
            if (_disposed) handler(0); // EOF can win the race with startup publication.
        }

        public bool TryClosePeer(ulong steamId)
        {
            var close = ClosePeerAsync(steamId);
            return !close.IsCompletedSuccessfully || close.Result;
        }

        // Keep one receipt per retiring account through both the command pipe and worker SDK.
        private Dictionary<ulong, TaskCompletionSource<bool>>? _closing;
        public Task<bool> ClosePeerAsync(ulong steamId)
        {
            lock (_commandSync)
            {
                if (_disposed || steamId == 0) return Task.FromResult(false);
                _closing ??= new();
                if (_closing.TryGetValue(steamId, out var existing)) return existing.Task;
                var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _closing.Add(steamId, receipt);
                var command = new WorkerCommand { Type = WorkerCommandTypes.ClosePeer, SteamId = steamId };
                var write = new SteamWrite(steamId, default, 0, null, command);
                if (Outbound.TryEnqueueTracked(write, out var written, out _))
                    _ = ObserveCloseWrite(steamId, receipt, written);
                else
                    FinishClose(steamId, false);
                return receipt.Task;
            }
        }

        private async Task ObserveCloseWrite(ulong steamId, TaskCompletionSource<bool> receipt, Task<bool> written)
        {
            if (await written.ConfigureAwait(false)) return;
            lock (_commandSync)
                if (_closing?.GetValueOrDefault(steamId) == receipt) FinishClose(steamId, false);
        }

        private void FinishClose(ulong steamId, bool success)
        {
            lock (_commandSync)
            {
                if (_closing == null || !_closing.TryGetValue(steamId, out var receipt)) return;
                Outbound.FinishPeerClose(steamId, success);
                _closing.Remove(steamId);
                receipt.TrySetResult(success);
            }
        }

        public bool TrySetRichPresence(string key, string value, out string error)
        {
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(key))
            {
                error = "Steam rich presence key is empty";
                return false;
            }

            var command = new WorkerCommand
            {
                Type = WorkerCommandTypes.SetRichPresence,
                SendType = key,
                Payload = value ?? string.Empty
            };

            return TryWriteCommand(command, out error);
        }

        public bool TryClearRichPresence(out string error)
        {
            var command = new WorkerCommand
            {
                Type = WorkerCommandTypes.ClearRichPresence
            };

            return TryWriteCommand(command, out error);
        }

        public bool TryReadPacket(out SteamP2PWorkerPacket packet)
        {
            return _packets.Reader.TryRead(out packet);
        }

        public bool TryReadWarning(out string warning)
        {
            return _warnings.TryDequeue(out warning!);
        }

        public bool TryReadSessionFail(out ulong steamId)
        {
            return _sessionFailSteamIds.TryDequeue(out steamId);
        }

        public void Dispose()
        {
            Task drained;
            lock (_commandSync)
            {
                if (_disposed) return;
                _disposed = true;
                if (_confirmations != null)
                    foreach (var pending in _confirmations.Values) pending.Receipt.TrySetResult(false);
                if (_closing != null)
                {
                    foreach (var receipt in _closing.Values) receipt.TrySetResult(false);
                    _closing.Clear();
                }
                drained = Outbound.Complete(new SteamWrite(0, default, 0, null,
                    new WorkerCommand { Type = WorkerCommandTypes.Stop }));
            }

            _ = Task.Run(() => FinishDisposal(drained));
        }

        private void FinishDisposal(Task drained)
        {
            try { _readerCts.Cancel(); } catch { }
            // Give accepted commands a bounded drain before interrupting a stuck pipe.
            try { drained.Wait(500); } catch { }
            try { _commandPipe.Dispose(); } catch { }
            _ = drained.ContinueWith(_ => { try { _commandWriter.Dispose(); } catch { } }, TaskScheduler.Default);
            try { _eventReader.Dispose(); } catch { }
            try { _eventPipe.Dispose(); } catch { }
            try { _readerTask.Wait(500); } catch { }

            try
            {
                if (!_process.HasExited && !_process.WaitForExit(1000))
                {
                    try { _process.Kill(true); } catch { }
                    try { _process.WaitForExit(1000); } catch { }
                }
            }
            catch
            {
            }
            finally
            {
                try { _process.Dispose(); } catch { }
            }

            try
            {
                if (File.Exists(_bootstrapResponsePath))
                    File.Delete(_bootstrapResponsePath);
            }
            catch
            {
            }
        }

        private async Task EventReaderLoop(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? line;
                    try
                    {
                        line = await _eventReader.ReadLineAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    if (line == null)
                        break;
                    if (line.Length == 0)
                        continue;

                    WorkerEvent? evt = null;
                    try
                    {
                        evt = JsonConvert.DeserializeObject<WorkerEvent>(line);
                    }
                    catch
                    {
                        break; // a damaged event could have been a reliable failure or close
                    }

                    if (evt == null || string.IsNullOrWhiteSpace(evt.Type))
                        break;

                    if (evt.Traffic != null) Network.NetTrafficDiagnostics.RecordWorker(evt.Traffic);
                    if (evt.Type == WorkerEventTypes.Traffic) continue;

                    if (string.Equals(evt.Type, WorkerEventTypes.Packet, StringComparison.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(evt.Payload))
                            continue;

                        byte[] bytes;
                        try
                        {
                            bytes = Convert.FromBase64String(evt.Payload);
                        }
                        catch
                        {
                            continue;
                        }

                        var payload = Encoding.UTF8.GetString(bytes);
                        await _packets.Writer.WriteAsync(
                            new SteamP2PWorkerPacket(evt.SteamId, evt.Channel, payload),
                            ct).ConfigureAwait(false);
                        continue;
                    }

                    if (evt.Type == WorkerEventTypes.WritesConfirmed)
                    {
                        lock (_commandSync)
                            if (_confirmations != null && _confirmations.TryGetValue(evt.Payload, out var pending) &&
                                pending.Peer == evt.SteamId) pending.Receipt.TrySetResult(evt.Success);
                        continue;
                    }

                    if (evt.Type == WorkerEventTypes.ReplayProgress)
                    {
                        if (long.TryParse(evt.Payload, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                            ReplayProgress?.Invoke(evt.SteamId, sequence);
                        continue;
                    }

                    if (string.Equals(evt.Type, WorkerEventTypes.PeerClosed, StringComparison.Ordinal))
                    {
                        FinishClose(evt.SteamId, evt.Success);
                        continue;
                    }

                    if (evt.Type == WorkerEventTypes.LobbyLost)
                    {
                        if (HostLobbyResult is { } lobby) lobby.Success = false; // ends invites and the published join string
                        LobbyLost = true;
                        continue;
                    }

                    if (string.Equals(evt.Type, WorkerEventTypes.SessionFail, StringComparison.Ordinal))
                    {
                        if (evt.SteamId != 0UL)
                            _sessionFailSteamIds.Enqueue(evt.SteamId);
                        continue;
                    }

                    if (evt.Type == WorkerEventTypes.ReliableWriteFailed)
                    {
                        Outbound.FailReliable(evt.SteamId, evt.Error ?? "SDK rejected reliable packet");
                        continue;
                    }

                    if (string.Equals(evt.Type, WorkerEventTypes.Warning, StringComparison.Ordinal) ||
                        string.Equals(evt.Type, WorkerEventTypes.Error, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrWhiteSpace(evt.Error))
                            _warnings.Enqueue(evt.Error);
                    }
                }
            }
            finally
            {
                lock (_commandSync)
                {
                    if (_closing != null)
                    {
                        foreach (var receipt in _closing.Values) receipt.TrySetResult(false);
                        _closing.Clear();
                    }
                }
                _packets.Writer.TryComplete();
                if (!_disposed)
                {
                    string msg;
                    try
                    {
                        msg = _process.HasExited
                            ? $"Steam P2P worker exited (exit={_process.ExitCode})"
                            : "Steam P2P worker event stream ended";
                    }
                    catch
                    {
                        msg = "Steam P2P worker event stream ended";
                    }

                    _warnings.Enqueue(msg);
                    Dispose();
                    // The lost event pipe carried SDK write failures and close receipts for
                    // every account. Its owner must retire all sessions on this bridge.
                    Outbound.ReliableWriteFailed?.Invoke(0);
                }
            }
        }

        internal Action<ulong, long>? ReplayProgress { get; set; }

        // The Harmony-targeted send stamps ID and world epochs before synchronous admission.
        // Scope the replay tag to that call only; async continuations never inherit it.
        [ThreadStatic] private static (SteamP2PWorkerBridge? Bridge, ulong Peer, long Receipt) s_replay;
        internal Task QueueReplayLine(NetNode node, NetNode.SteamClientConnection client, string line, long receipt)
        {
            var previous = s_replay;
            s_replay = (this, client.SteamId.m_SteamID, receipt);
            try { return node.SendLineToSteamClientSafe(client, line, EP2PSend.k_EP2PSendReliable); }
            finally { s_replay = previous; }
        }

        // Only a replay boundary or a final control needs an SDK receipt. Ordinary
        // packets keep the existing one-way command, with no extra JSON fields or events.
        private long _nextConfirmation;
        private Dictionary<string, (ulong Peer, TaskCompletionSource<bool> Receipt)>? _confirmations;
        internal async Task<bool> ConfirmWritesAsync(ulong peer, int timeoutMs, CancellationToken cancellation = default)
        {
            return await RequestReceiptAsync(peer, timeoutMs, cancellation, WorkerCommandTypes.ConfirmWrites, null).ConfigureAwait(false);
        }

        internal Task<bool> VerifyPairMember(ulong peer, ulong lobby, ulong owner)
            => RequestReceiptAsync(peer, 5000, default, "pairMember", $"{lobby}/{owner}");

        internal static bool IsPairMember(ulong peer, ulong lobby, ulong owner)
        {
            if (lobby == 0 || peer == 0 || owner == 0) return false;
            var id = new CSteamID(lobby);
            if (SteamMatchmaking.GetLobbyOwner(id).m_SteamID != owner) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(id);
            for (int i = 0; i < count; ++i)
                if (SteamMatchmaking.GetLobbyMemberByIndex(id, i).m_SteamID == peer) return true;
            return false;
        }

        private async Task<bool> RequestReceiptAsync(ulong peer, int timeoutMs, CancellationToken cancellation, string type, string? context)
        {
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string id;
            Task<bool> written;
            lock (_commandSync)
            {
                if (_disposed || (timeoutMs <= 0 && timeoutMs != Timeout.Infinite)) return false;
                id = (++_nextConfirmation).ToString(CultureInfo.InvariantCulture);
                var command = new WorkerCommand { Type = type, SteamId = peer, Payload = id, SendType = context ?? string.Empty };
                if (!Outbound.TryEnqueueTracked(new SteamWrite(peer, default, 0, null, command), out written, out _))
                    return false;
                (_confirmations ??= new()).Add(id, (peer, receipt));
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(timeoutMs);
            try
            {
                return await written.WaitAsync(timeout.Token).ConfigureAwait(false) &&
                    await receipt.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return false; }
            finally { lock (_commandSync) _confirmations!.Remove(id); }
        }

        private SteamOutboundQueue? _outbound;
        private SteamOutboundQueue Outbound
        {
            get
            {
                var queue = Volatile.Read(ref _outbound);
                if (queue != null) return queue;
                lock (_commandSync)
                {
                    queue = _outbound;
                    if (queue == null)
                        Volatile.Write(ref _outbound, queue = new SteamOutboundQueue(WriteCommand, _warnings.Enqueue)
                            { AwaitCloseAcknowledgement = true });
                    return queue;
                }
            }
        }

        private bool TryWriteCommand(WorkerCommand command, out string error)
        {
            return Outbound.TryEnqueue(new SteamWrite(command.SteamId, default, 0, null, command), out error);
        }

        private void WriteCommand(SteamWrite write)
        {
            var command = write.Control ?? new WorkerCommand
            {
                Type = WorkerCommandTypes.Send,
                SteamId = write.Peer,
                Channel = write.Channel,
                SendType = write.Mode.ToString()
            };
            if (write.Packet != null) command.Payload = Convert.ToBase64String(write.Packet);
            _commandWriter.WriteLine(JsonConvert.SerializeObject(command));
            _commandWriter.Flush();
        }

        private static WorkerEvent? ReadReadyEvent(StreamReader reader, Process process, string responsePath, int timeoutMs, out string error)
        {
            error = string.Empty;
            var readTask = reader.ReadLineAsync();
            var timeoutAt = Environment.TickCount64 + timeoutMs;
            while (!readTask.IsCompleted)
            {
                if (Environment.TickCount64 >= timeoutAt)
                {
                    error = BuildStartupError("Steam P2P worker startup timeout", process, responsePath);
                    return null;
                }

                try
                {
                    if (process.HasExited)
                    {
                        error = BuildStartupError("Steam P2P worker exited before ready", process, responsePath);
                        return null;
                    }
                }
                catch
                {
                }

                Thread.Sleep(20);
            }

            string? line;
            try
            {
                line = readTask.Result;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                // The child writes the real bootstrap exception to responsePath before exiting.
                // Surface it instead of hiding every failure behind the same empty-event message.
                error = BuildStartupError("Steam P2P worker returned empty startup event", process, responsePath);
                return null;
            }

            try
            {
                var evt = JsonConvert.DeserializeObject<WorkerEvent>(line);
                if (evt == null)
                {
                    error = "Steam P2P worker returned invalid startup event";
                    return null;
                }

                if (!string.Equals(evt.Type, WorkerEventTypes.Ready, StringComparison.Ordinal))
                {
                    error = "Steam P2P worker did not return ready event";
                    return null;
                }

                if (!evt.Success)
                    error = string.IsNullOrWhiteSpace(evt.Error) ? "Steam P2P worker reported startup failure" : evt.Error;
                return evt;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static bool WaitForPipeConnections(Task commandTask, Task eventTask, Process process, int timeoutMs)
        {
            var timeoutAt = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < timeoutAt)
            {
                if (commandTask.IsCompleted && eventTask.IsCompleted)
                    return !(commandTask.IsFaulted || eventTask.IsFaulted || commandTask.IsCanceled || eventTask.IsCanceled);

                try
                {
                    if (process.HasExited)
                        return false;
                }
                catch
                {
                    return false;
                }

                Thread.Sleep(PipeConnectPollMs);
            }

            return false;
        }

        public void SealWrites() => Outbound.SealWrites();

        private static string BuildStartupError(string prefix, Process process, string responsePath)
        {
            if (TryReadBootstrapError(responsePath, out var workerError) && !string.IsNullOrWhiteSpace(workerError))
                return $"{prefix}: {workerError}";

            int? exitCode = null;
            try
            {
                if (process.HasExited)
                    exitCode = process.ExitCode;
            }
            catch
            {
            }

            if (exitCode.HasValue)
                return $"{prefix} (exit={exitCode.Value})";

            return prefix;
        }

        private static bool TryReadBootstrapError(string responsePath, out string error)
        {
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(responsePath) || !File.Exists(responsePath))
                return false;

            try
            {
                var json = File.ReadAllText(responsePath);
                if (string.IsNullOrWhiteSpace(json))
                    return false;

                var parsed = JsonConvert.DeserializeObject<BootstrapResponse>(json);
                if (parsed == null)
                    return false;

                error = parsed.Error ?? string.Empty;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private sealed class BootstrapResponse
        {
            public bool Success { get; set; }
            public string Error { get; set; } = string.Empty;
        }


        public bool TrySendPosition(ulong peer, int channel, byte[] payload, out Task<bool> written)
        {
            if (_disposed || peer == 0 || payload.Length == 0)
            {
                SteamTelemetry.RejectInvalid.Add();
                written = Task.FromResult(false);
                return false;
            }
            return Outbound.TryEnqueueTracked(new SteamWrite(peer, EP2PSend.k_EP2PSendUnreliable, channel, payload, null), out written, out _);
        }

        // Wake directly on channel publication, including a write between TryRead and
        // this call. Bound silence for the watchdog, warnings and session-fail queue.
        // Cancel the actual channel wait so timeouts never leave a second reader.
        internal async Task<bool> WaitForPacketAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(100);
            try { return await _packets.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return true; }
        }

        internal volatile bool LobbyLost; // set by the event reader, taken by the packet reader
        internal void JoinLobby(ulong lobby) => TryWriteCommand(new WorkerCommand
            { Type = WorkerCommandTypes.JoinLobby, Payload = lobby.ToString(CultureInfo.InvariantCulture) }, out _);
    }

    internal static class SteamP2PWorker
    {
        private const int DeadCellsAppId = 588650;
        private const int PipeConnectTimeoutMs = 15000;
        private const int WorkerTickSleepMs = 5;
        private const int SteamP2PChannelClientToHost = 0;
        private const int SteamP2PChannelHostToClient = 1;
        private const uint SteamMaxPacketSizeBytes = 16u * 1024u * 1024u;
        private const int SteamMinReceiveBufferBytes = 64 * 1024;

        public static void WorkerEntry()
        {
            var bootstrapResponsePath = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvBootstrapResponsePath);

            try
            {
                var roleText = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvRole) ?? string.Empty;
                var commandPipeName = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvCommandPipe) ?? string.Empty;
                var eventPipeName = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvEventPipe) ?? string.Empty;
                var hostSteamIdRaw = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvHostSteamId) ?? "0";

                if (string.IsNullOrWhiteSpace(commandPipeName) || string.IsNullOrWhiteSpace(eventPipeName))
                    throw new InvalidOperationException("Steam P2P worker pipe names are missing");

                if (!ulong.TryParse(hostSteamIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostSteamId))
                    hostSteamId = 0UL;

                SteamConnect.PrepareSteamNativePathForRuntime();
                // This process is intentionally spawned by the already-running modded game. Calling
                // RestartAppIfNecessary here can terminate the worker before it writes its ready
                // event, producing the misleading "empty startup event" error.
                if (!SteamAPI.Init())
                    throw new InvalidOperationException("Steam API init failed in Steam P2P worker");

                var sessionFailQueue = new ConcurrentQueue<WorkerEvent>();
                using var p2pFailCallback = Callback<P2PSessionConnectFail_t>.Create(data =>
                {
                    sessionFailQueue.Enqueue(new WorkerEvent
                    {
                        Type = WorkerEventTypes.SessionFail,
                        Success = false,
                        SteamId = data.m_steamIDRemote.m_SteamID,
                        Error = ((EP2PSessionError)data.m_eP2PSessionError).ToString()
                    });
                });

                var p2pDebugQueue = new ConcurrentQueue<string>();
                var p2pDebug = string.Equals(Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvDebugP2P), "1", StringComparison.Ordinal);

                // Must accept P2P session requests before ReadP2PPacket can receive data.
                using var p2pSessionRequestCallback = Callback<P2PSessionRequest_t>.Create(data =>
                {
                    var remote = data.m_steamIDRemote;
                    var isHost = string.Equals(roleText, "host", StringComparison.OrdinalIgnoreCase);
                    var accepted = false;
                    if (isHost)
                    {
                        try { SteamNetworking.AcceptP2PSessionWithUser(remote); accepted = true; } catch { }
                    }
                    else if (hostSteamId != 0UL && remote.m_SteamID == hostSteamId)
                    {
                        try { SteamNetworking.AcceptP2PSessionWithUser(remote); accepted = true; } catch { }
                    }
                    if (accepted && p2pDebug)
                        p2pDebugQueue.Enqueue($"P2P accept: role={roleText} remote={remote.m_SteamID}");
                });

                try
                {
                    using var commandPipe = new NamedPipeClientStream(".", commandPipeName, PipeDirection.In, PipeOptions.Asynchronous);
                    using var eventPipe = new NamedPipeClientStream(".", eventPipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                    commandPipe.Connect(PipeConnectTimeoutMs);
                    eventPipe.Connect(PipeConnectTimeoutMs);

                    using var commandReader = new StreamReader(commandPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                    using var eventWriter = new StreamWriter(eventPipe, new UTF8Encoding(false), 4096, leaveOpen: true)
                    {
                        AutoFlush = true
                    };

                    // A parked SDK must backpressure the pipe reader instead of moving a
                    // bounded parent backlog into an unlimited buffer in the worker process.
                    var commands = new BlockingCollection<WorkerCommand>(16);
                    var commandDone = 0;
                    var commandThread = new Thread(() => ReadCommands(commandReader, commands, ref commandDone))
                    {
                        IsBackground = true,
                        Name = "DCCM-SteamP2P-CommandReader"
                    };
                    commandThread.Start();

                    var localSteamId = 0UL;
                    try { localSteamId = SteamUser.GetSteamID().m_SteamID; } catch { }

                    var readyEvt = new WorkerEvent
                    {
                        Type = WorkerEventTypes.Ready,
                        Success = true,
                        Error = string.Empty,
                        SteamId = localSteamId
                    };

                    ulong hostLobbyId = 0UL;
                    if (string.Equals(roleText, "host", StringComparison.OrdinalIgnoreCase))
                    {
                        var hostPortRaw = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvHostPort);
                        var hostIp = Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvHostIp) ?? string.Empty;
                        var lobbyVisibility = SteamConnect.ParseLobbyVisibility(
                            Environment.GetEnvironmentVariable(SteamP2PWorkerEnvironment.EnvLobbyVisibility));
                        if (!string.IsNullOrWhiteSpace(hostPortRaw) && int.TryParse(hostPortRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostPort) && hostPort > 0)
                        {
                            if (SteamConnect.TryCreateLobbyForP2PHost(hostPort, hostIp, lobbyVisibility, out var lobby))
                            {
                                hostLobbyId = lobby.LobbyId;
                                readyEvt.LobbyId = lobby.LobbyId;
                                readyEvt.LobbyCode = SteamConnect.BuildLobbyCodeFromLobbyId(lobby.LobbyId);
                                readyEvt.HostIp = lobby.HostIp;
                                readyEvt.HostPort = lobby.HostPort;
                                readyEvt.PersonaName = lobby.PersonaName;
                            }
                            else
                            {
                                readyEvt.Success = false;
                                readyEvt.Error = lobby.Error ?? "Lobby creation failed";
                            }
                        }
                    }

                    WriteEvent(eventWriter, readyEvt);

                    if (readyEvt.Success && !string.IsNullOrWhiteSpace(bootstrapResponsePath))
                        TryWriteBootstrapResponse(bootstrapResponsePath, true, string.Empty);

                    var receiveBuffer = readyEvt.Success ? new byte[SteamMinReceiveBufferBytes] : Array.Empty<byte>();
                    var running = readyEvt.Success;
                    var failedPeers = new HashSet<ulong>();
                    using var poll = new SteamPollTimer();
                    long nextTraffic = Environment.TickCount64 + 1000;
                    while (running)
                    {
                        var hadWork = false;

                        try
                        {
                            SteamAPI.RunCallbacks();
                        }
                        catch (Exception ex)
                        {
                            WriteEvent(eventWriter, new WorkerEvent
                            {
                                Type = WorkerEventTypes.Warning,
                                Error = $"Steam callbacks error: {ex.Message}"
                            });
                        }

                        while (commands.TryTake(out var command))
                        {
                            hadWork = true;
                            HandleOrderedCommand(command, eventWriter, roleText, hostSteamId, hostLobbyId, ref running, failedPeers);
                        }

                        while (sessionFailQueue.TryDequeue(out var failEvt))
                        {
                            hadWork = true;
                            WriteEvent(eventWriter, failEvt);
                        }

                        while (p2pDebugQueue.TryDequeue(out var dbg))
                        {
                            hadWork = true;
                            WriteEvent(eventWriter, new WorkerEvent { Type = WorkerEventTypes.Warning, Error = dbg });
                        }

                        if (DrainIncomingPackets(eventWriter, ref receiveBuffer, p2pDebug))
                        {
                            poll.Received();
                            hadWork = true;
                        }

                        try
                        {
                            SteamAPI.RunCallbacks();
                        }
                        catch (Exception ex)
                        {
                            WriteEvent(eventWriter, new WorkerEvent
                            {
                                Type = WorkerEventTypes.Warning,
                                Error = $"Steam callbacks error: {ex.Message}"
                            });
                        }

                        if (!hadWork)
                            poll.WaitForPoll(WorkerTickSleepMs);

                        if (Volatile.Read(ref commandDone) == 1 && commands.Count == 0)
                            running = false;
                        if (!running || Environment.TickCount64 >= nextTraffic)
                        {
                            if (TakeTraffic() is { } delta)
                                WriteEvent(eventWriter, new WorkerEvent { Type = WorkerEventTypes.Traffic, Traffic = delta });
                            nextTraffic = Environment.TickCount64 + 1000;
                        }
                        WatchLobby(eventWriter, hostLobbyId, localSteamId);
                    }
                }
                finally
                {
                    try { SteamAPI.Shutdown(); } catch { }
                }
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(bootstrapResponsePath))
                    TryWriteBootstrapResponse(bootstrapResponsePath, false, ex.ToString());

                Environment.Exit(1);
            }

            Environment.Exit(0);
        }

        private static void ReadCommands(StreamReader reader, BlockingCollection<WorkerCommand> commands, ref int doneFlag)
        {
            try
            {
                while (true)
                {
                    string? line;
                    try
                    {
                        line = reader.ReadLine();
                    }
                    catch
                    {
                        break;
                    }

                    if (line == null)
                        break;
                    if (line.Length == 0)
                        continue;

                    WorkerCommand? command = null;
                    try
                    {
                        command = JsonConvert.DeserializeObject<WorkerCommand>(line);
                    }
                    catch
                    {
                        break; // partial command-pipe write: retire the damaged stream
                    }

                    if (command == null || string.IsNullOrWhiteSpace(command.Type)) break;
                    commands.Add(command);
                }
            }
            finally
            {
                Volatile.Write(ref doneFlag, 1);
            }
        }

        // Only the SDK loop owns these totals. A successful command-pipe write
        // says nothing about retries, rejected sends or a retired recipient.
        private static WorkerTraffic _traffic = new();
        private static WorkerTraffic? TakeTraffic()
        {
            var delta = _traffic;
            if (delta.SentBytes == 0 && delta.ReceivedBytes == 0) return null;
            _traffic = new();
            return delta;
        }

        // Steam drops the lobby of a client that was offline for a while and reports nothing usable. A host that is
        // logged on but no longer owns its lobby twice in a row has lost it.
        internal static bool LobbyGone(ulong lobby, ulong local, ref int misses)
        {
            try
            {
                bool gone = local != 0 && SteamUser.BLoggedOn() && SteamMatchmaking.GetLobbyOwner(new CSteamID(lobby)).m_SteamID != local;
                misses = gone ? misses + 1 : 0;
                return misses >= 2;
            }
            catch (Exception) { return false; } // an optional observation must not fail the receive loop
        }

        private static long _nextLobbyCheck;
        private static int _lobbyMisses;
        private static void WatchLobby(StreamWriter output, ulong lobby, ulong local)
        {
            long now = Environment.TickCount64;
            if (lobby == 0 || now < _nextLobbyCheck) return;
            _nextLobbyCheck = now + 5000;
            if (!LobbyGone(lobby, local, ref _lobbyMisses)) return;
            _nextLobbyCheck = long.MaxValue;
            WriteEvent(output, new WorkerEvent { Type = WorkerEventTypes.LobbyLost, LobbyId = lobby });
        }

        private static ulong _joinedLobby;

        private static void HandleOrderedCommand(WorkerCommand command, StreamWriter output, string role,
            ulong host, ulong lobby, ref bool running, HashSet<ulong> failedPeers)
        {
            if (command.Type == WorkerCommandTypes.JoinLobby)
            {
                if (ulong.TryParse(command.Payload, out _joinedLobby))
                    try { SteamMatchmaking.JoinLobby(new CSteamID(_joinedLobby)); } catch { }
                return;
            }
            if (command.Type == WorkerCommandTypes.Stop && _joinedLobby != 0)
                try { SteamMatchmaking.LeaveLobby(new CSteamID(_joinedLobby)); } catch { }
            if (command.Type == "pairMember")
            {
                var fields = command.SendType.Split('/');
                bool member = fields.Length == 2 && ulong.TryParse(fields[0], out var lobbyId) &&
                    ulong.TryParse(fields[1], out var ownerId) && SteamP2PWorkerBridge.IsPairMember(command.SteamId, lobbyId, ownerId);
                WriteEvent(output, new WorkerEvent { Type = WorkerEventTypes.WritesConfirmed, SteamId = command.SteamId,
                    Payload = command.Payload, Success = member });
                return;
            }
            if (command.Type == WorkerCommandTypes.ConfirmWrites)
            {
                WriteEvent(output, new WorkerEvent { Type = WorkerEventTypes.WritesConfirmed, Traffic = TakeTraffic(),
                    SteamId = command.SteamId, Payload = command.Payload, Success = !failedPeers.Contains(command.SteamId) });
                return;
            }
            if (command.Type == WorkerCommandTypes.Send && failedPeers.Contains(command.SteamId)) return;
            bool handled = HandleCommand(command, output, role, host, lobby, ref running);
            if (handled && command.ReplayReceipt > 0 && command.Type == WorkerCommandTypes.Send)
                WriteEvent(output, new WorkerEvent { Type = WorkerEventTypes.ReplayProgress, SteamId = command.SteamId,
                    Payload = command.ReplayReceipt.ToString(CultureInfo.InvariantCulture) });
            if (command.Type == WorkerCommandTypes.ClosePeer && handled) failedPeers.Remove(command.SteamId);
            else if (command.Type == WorkerCommandTypes.Send && !handled) failedPeers.Add(command.SteamId);
        }

        private static bool HandleCommand(
            WorkerCommand command,
            StreamWriter eventWriter,
            string roleText,
            ulong hostSteamId,
            ulong hostLobbyId,
            ref bool running)
        {
            if (command == null || string.IsNullOrWhiteSpace(command.Type))
                return false;

            if (string.Equals(command.Type, WorkerCommandTypes.Stop, StringComparison.Ordinal))
            {
                try { SteamFriends.ClearRichPresence(); } catch { }
                if (hostLobbyId != 0UL)
                {
                    try { SteamMatchmaking.LeaveLobby(new CSteamID(hostLobbyId)); } catch { }
                }
                running = false;
                return true;
            }

            if (string.Equals(command.Type, WorkerCommandTypes.ClosePeer, StringComparison.Ordinal))
            {
                bool closed = false;
                if (command.SteamId != 0UL)
                {
                    try { closed = SteamOutboundQueue.CloseSession(command.SteamId); } catch { }
                    for (var i = 0; i < 3; i++)
                    {
                        try { SteamAPI.RunCallbacks(); } catch { }
                        Thread.Sleep(10);
                    }
                }
                WriteEvent(eventWriter, new WorkerEvent { Type = WorkerEventTypes.PeerClosed, SteamId = command.SteamId, Success = closed });
                return closed;
            }

            if (string.Equals(command.Type, WorkerCommandTypes.SetRichPresence, StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(command.SendType))
                    return false;

                try
                {
                    SteamFriends.SetRichPresence(command.SendType, command.Payload ?? string.Empty);
                }
                catch (Exception ex)
                {
                    WriteEvent(eventWriter, new WorkerEvent
                    {
                        Type = WorkerEventTypes.Warning,
                        Error = $"SetRichPresence failed: {ex.Message}"
                    });
                }
                return true;
            }

            if (string.Equals(command.Type, WorkerCommandTypes.ClearRichPresence, StringComparison.Ordinal))
            {
                try
                {
                    SteamFriends.ClearRichPresence();
                }
                catch (Exception ex)
                {
                    WriteEvent(eventWriter, new WorkerEvent
                    {
                        Type = WorkerEventTypes.Warning,
                        Error = $"ClearRichPresence failed: {ex.Message}"
                    });
                }
                return true;
            }

            if (!string.Equals(command.Type, WorkerCommandTypes.Send, StringComparison.Ordinal))
                return false;

            if (command.SteamId == 0UL || string.IsNullOrWhiteSpace(command.Payload))
                throw new InvalidDataException("Invalid Steam send command");

            byte[] payloadBytes = Convert.FromBase64String(command.Payload);

            if (!Enum.TryParse(command.SendType, out EP2PSend sendType))
                sendType = EP2PSend.k_EP2PSendReliable;

            var targetSteamId = command.SteamId;
            if (string.Equals(roleText, "client", StringComparison.OrdinalIgnoreCase) &&
                hostSteamId != 0UL &&
                targetSteamId != hostSteamId)
            {
                WriteEvent(eventWriter, new WorkerEvent
                {
                    Type = sendType == EP2PSend.k_EP2PSendUnreliable ? WorkerEventTypes.Warning : WorkerEventTypes.ReliableWriteFailed,
                    SteamId = targetSteamId,
                    Error = $"Steam client attempted send to unexpected peer {targetSteamId}"
                });
                return sendType == EP2PSend.k_EP2PSendUnreliable;
            }

            bool sent;
            try
            {
                int attempt = 0;
                long deadline = 0;
                do
                {
                    sent = SteamNetworking.SendP2PPacket(new CSteamID(targetSteamId), payloadBytes,
                        (uint)payloadBytes.Length, sendType, command.Channel);
                } while (!sent && SteamOutboundQueue.RetryRejected(sendType, attempt++, ref deadline));
            }
            catch (Exception ex)
            {
                WriteEvent(eventWriter, new WorkerEvent
                {
                    Type = sendType == EP2PSend.k_EP2PSendUnreliable ? WorkerEventTypes.Warning : WorkerEventTypes.ReliableWriteFailed,
                    SteamId = targetSteamId,
                    Error = $"Steam send error: {ex.Message}"
                });
                return sendType == EP2PSend.k_EP2PSendUnreliable;
            }

            if (!sent)
            {
                WriteEvent(eventWriter, new WorkerEvent
                {
                    Type = sendType == EP2PSend.k_EP2PSendUnreliable ? WorkerEventTypes.Warning : WorkerEventTypes.ReliableWriteFailed,
                    SteamId = targetSteamId,
                    Error = $"Steam send failed to {targetSteamId} ({sendType}, ch={command.Channel})"
                });
                return sendType == EP2PSend.k_EP2PSendUnreliable;
            }

            _traffic.SentLines += Network.NetTrafficDiagnostics.Lines(payloadBytes, true);
            _traffic.SentPackets++;
            _traffic.SentBytes += payloadBytes.Length;
            return true;
        }

        private static long _nextInvalidPacketWarning;

        // Single reader per bridge. Never size a buffer from a rejected length.
        // A failed read can leave the same packet at the head, so yield this channel
        // even if the SDK reports success. Keep the next poll and other channel live.
        internal static string? DiscardInvalidPacket(byte[] scratch, uint size, int channel, ref long nextWarning)
        {
            bool read;
            try { read = SteamNetworking.ReadP2PPacket(scratch, (uint)scratch.Length, out _, out _, channel); }
            catch (Exception) { read = false; }
            long now = Environment.TickCount64;
            if (now < nextWarning) return null;
            nextWarning = now + 5000;
            return $"Rejected invalid Steam P2P packet size {size} on channel {channel}, discarded={read}";
        }

        private static bool DrainIncomingPackets(StreamWriter eventWriter, ref byte[] receiveBuffer, bool debug = false)
        {
            var hadPackets = false;

            for (var channel = SteamP2PChannelClientToHost; channel <= SteamP2PChannelHostToClient; channel++)
            {
                try
                {
                    while (SteamNetworking.IsP2PPacketAvailable(out var packetSize, channel))
                    {
                        if (packetSize == 0 || packetSize > SteamMaxPacketSizeBytes)
                        {
                            var warning = DiscardInvalidPacket(receiveBuffer, packetSize, channel, ref _nextInvalidPacketWarning);
                            if (warning != null)
                                WriteEvent(eventWriter, new WorkerEvent { Type = WorkerEventTypes.Warning, Error = warning });
                            break;
                        }

                        var required = (int)Math.Max(packetSize, SteamMinReceiveBufferBytes);
                        if (receiveBuffer.Length < required)
                            Array.Resize(ref receiveBuffer, required);

                        if (!SteamNetworking.ReadP2PPacket(
                                receiveBuffer,
                                (uint)receiveBuffer.Length,
                                out var bytesRead,
                                out var remoteSteamId,
                                channel))
                        {
                            break;
                        }

                        if (bytesRead == 0 || bytesRead > receiveBuffer.Length)
                            break;
                        _traffic.ReceivedLines += Network.NetTrafficDiagnostics.Lines(receiveBuffer.AsSpan(0, (int)bytesRead), true);
                        _traffic.ReceivedBytes += bytesRead;
                        hadPackets = true;

                        try { SteamNetworking.AcceptP2PSessionWithUser(remoteSteamId); } catch { }

                        if (debug)
                            WriteEvent(eventWriter, new WorkerEvent { Type = WorkerEventTypes.Warning, Error = $"P2P packet: ch={channel} size={bytesRead} from={remoteSteamId.m_SteamID}" });

                        var payloadBase64 = Convert.ToBase64String(receiveBuffer, 0, (int)bytesRead);
                        WriteEvent(eventWriter, new WorkerEvent
                        {
                            Type = WorkerEventTypes.Packet,
                            SteamId = remoteSteamId.m_SteamID,
                            Channel = channel,
                            Payload = payloadBase64
                        });
                    }
                }
                catch (Exception ex)
                {
                    WriteEvent(eventWriter, new WorkerEvent
                    {
                        Type = WorkerEventTypes.Warning,
                        Error = $"Steam packet read error: {ex.Message}"
                    });
                }
            }

            return hadPackets;
        }

        private static void WriteEvent(StreamWriter writer, WorkerEvent evt)
        {
            // Event-pipe failure is terminal; Run's outer handler exits the worker and the
            // owner sees EOF. Swallowing it could hide a failed reliable send or close.
            writer.WriteLine(JsonConvert.SerializeObject(evt));
            writer.Flush();
        }

        private static void TryWriteBootstrapResponse(string responsePath, bool success, string error)
        {
            try
            {
                var payload = new
                {
                    Success = success,
                    Error = error ?? string.Empty,
                    LobbyId = 0UL,
                    HostIp = string.Empty,
                    HostPort = 0,
                    PersonaName = string.Empty
                };
                File.WriteAllText(responsePath, JsonConvert.SerializeObject(payload));
            }
            catch
            {
            }
        }
    }
}
