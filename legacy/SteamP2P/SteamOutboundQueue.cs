using System.Diagnostics;
using System.Runtime.CompilerServices;
using Steamworks;
using TwinCells.Diagnostics;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod;

internal static class SteamTelemetry
{
    private static readonly PerfCounters.Counter Bridge = new("bridge"), Worker = new("worker"),
        WorkerApi = new("workerApi"), WorkerNoHost = new("workerNoHost"), WorkerBusy = new("workerBusy"),
        WorkerLobby = new("workerLobby"), WorkerHostStart = new("workerHostStart"), WorkerClientStart = new("workerClientStart");
    internal static readonly PerfCounters.Counter Superseded = new("superseded"), PoseFailed = new("poseFailed");
    internal static readonly PerfCounters.Histogram FifoAge = new("fifoAgeMs"),
        PollWait = new("pollWaitMs"), SendWait = new("sendWaitMs");
    internal static readonly PerfCounters.Gauge Depth = new("fifo"), Oldest = new("oldestMs");
    internal static readonly PerfCounters.Counter RejectClosed = new("rejectClosed"), RejectClosing = new("rejectClosing"),
        RejectFailed = new("rejectFailed"), RejectSlots = new("rejectSlots"), RejectBytes = new("rejectBytes"),
        RejectInvalid = new("rejectInvalid"), RejectPeer = new("rejectPeer"), RejectWrite = new("rejectWrite"),
        RejectSdkU = new("rejectSdkU"), RejectSdkR = new("rejectSdkR"), RejectSdkError = new("rejectSdkError");
    private static readonly PerfCounters.Counter U256 = new("u256"), U512 = new("u512"), U768 = new("u768"),
        U1024 = new("u1024"), U1100 = new("u1100"), U1200 = new("u1200"), U1400 = new("u1400"),
        ULarger = new("uLarger"), UOver1100 = new("uOver1100");
    internal static readonly PerfCounters.Histogram Poll = new("pollMs"), Send = new("sendMs"), Callbacks = new("callbacksMs");
    internal static readonly PerfCounters.Counter PollBusy = new("pollBusy"), SendBusy = new("sendBusy"),
        CallbacksBusy = new("callbacksBusy"), StateSamples = new("stateSamples"), StateMiss = new("stateMiss");
    internal static readonly PerfCounters.Gauge Relay = new("relay"), QueuedBytes = new("queuedBytes");

    static SteamTelemetry() => PerfCounters.Register("STEAM",
        Bridge, Worker, WorkerApi, WorkerNoHost, WorkerBusy, WorkerLobby, WorkerHostStart, WorkerClientStart,
        Depth, Oldest, FifoAge, Superseded, PoseFailed, RejectClosed, RejectClosing, RejectFailed, RejectSlots, RejectBytes, RejectInvalid, RejectPeer,
        RejectWrite, RejectSdkU, RejectSdkR, RejectSdkError,
        U256, U512, U768, U1024, U1100, U1200, U1400, ULarger, UOver1100,
        Poll, PollBusy, PollWait, Send, SendBusy, SendWait, Callbacks, CallbacksBusy, StateSamples, StateMiss, Relay, QueuedBytes);

    // Called at publication, never per worker attempt, HELLO or peer. Do not copy SDK text or IDs into PERF.
    internal static string Started(ISteamP2PBridge bridge, NetRole role, string inProcessError)
    {
        if (bridge is SteamP2PInProcessBridge)
        {
            Bridge.Add();
            return "none";
        }
        Worker.Add();
        var reason = inProcessError switch
        {
            "SteamAPI is unavailable in the game process" => WorkerApi,
            "Steam host id is missing" => WorkerNoHost,
            "Another in-process Steam session is active" => WorkerBusy,
            "Steam callback timeout" => WorkerLobby,
            string s when s.StartsWith("Steam lobby creation failed", StringComparison.Ordinal) => WorkerLobby,
            _ => role == NetRole.Host ? WorkerHostStart : WorkerClientStart
        };
        reason.Add();
        return reason.Name;
    }

    // One disjoint bin per admitted unreliable packet, including the envelope, before worker Base64.
    internal static void Unreliable(int bytes)
    {
        var bin = bytes switch
        {
            <= 256 => U256, <= 512 => U512, <= 768 => U768, <= 1024 => U1024,
            <= 1100 => U1100, <= 1200 => U1200, <= 1400 => U1400, _ => ULarger
        };
        bin.Add();
        if (bytes > 1100) UOver1100.Add();
    }

    // The existing worker pipe carries terminal SDK failures as reliable events or unreliable warnings.
    internal static void WorkerFailure(string reason, bool reliable)
    {
        if (reason.StartsWith("Steam send failed to ", StringComparison.Ordinal))
            (reliable ? RejectSdkR : RejectSdkU).Add();
        else if (reason.StartsWith("Steam send error: ", StringComparison.Ordinal))
            RejectSdkError.Add();
        else if (reason.StartsWith("Steam client attempted send to unexpected peer ", StringComparison.Ordinal))
            RejectPeer.Add();
    }

    internal static void ObserveCallbacks(long ticks)
    {
        if (ticks < 0) CallbacksBusy.Add();
        else Callbacks.Observe(ticks * 1000.0 / Stopwatch.Frequency);
    }
}

// Immutable records share a FIFO so a final control write precedes its peer's close.
internal readonly record struct SteamWrite(ulong Peer, EP2PSend Mode, int Channel, byte[]? Packet, WorkerCommand? Control)
{
    public int Bytes => Packet?.Length ?? (Control?.Payload.Length ?? 0) * sizeof(char);
    public bool ClosePeer => Packet == null && (Control == null || Control.Type == WorkerCommandTypes.ClosePeer);
    public bool Realtime => Packet != null && Mode == EP2PSend.k_EP2PSendUnreliable;
}

internal sealed class SteamOutboundQueue(Action<SteamWrite> write, Action<string> warn)
{
    private sealed class PeerBudget
    {
        public int Count, Bytes;
        public bool Failed, Reported;
        public TaskCompletionSource<bool>? Close;
    }

    private readonly record struct Entry(SteamWrite Item, PeerBudget Budget, TaskCompletionSource<bool>? Receipt, long Enqueued);

    // Keep the Task<bool> bridge contract. Only a queued pose carries this state. A false result
    // with Superseded set is neither an SDK write nor a request to retry. Publish before completion.
    internal sealed class PoseReceipt
    {
        internal bool Superseded, Replaced;
        private readonly Range _actor, _level, _epoch;

        private PoseReceipt(Range actor, Range level, Range epoch) =>
            (_actor, _level, _epoch) = (actor, level, epoch);

        // BuildPosLine: actor|x|y|dir|level|seq|segment|slot|world[|clock]. The producer may
        // still be sampling the previous level. Use the actual encoded epoch, never the live one.
        internal static PoseReceipt? Create(ReadOnlySpan<byte> packet)
        {
            if (packet.IsEmpty || packet[^1] != '\n') return null;
            packet = packet[..^1];
            if (packet.Contains((byte)'\n')) return null;
            Span<Range> fields = stackalloc Range[9];
            int i = 0;
            foreach (var range in packet.Split((byte)'|'))
            {
                fields[i++] = range;
                if (i == fields.Length) break;
            }
            if (i != fields.Length || !int.TryParse(packet[fields[0]], out int actor) || actor <= 0 ||
                !long.TryParse(packet[fields[6]], out _) || !long.TryParse(packet[fields[7]], out _) ||
                !long.TryParse(packet[fields[8]], out _)) return null;
            return new(fields[0], fields[4], fields[6].Start..fields[8].End);
        }

        internal bool Matches(ReadOnlySpan<byte> packet, PoseReceipt other, ReadOnlySpan<byte> next) =>
            packet[_actor].SequenceEqual(next[other._actor]) && packet[_level].SequenceEqual(next[other._level]) &&
            packet[_epoch].SequenceEqual(next[other._epoch]);
    }

    // Indexed FIFO. Clear each consumed slot immediately and compact on the consumer only.
    private readonly List<Entry> _pending = new(64);
    private int _head;
    private int PendingCount => _pending.Count - _head;

    private bool TryDequeue(out Entry entry)
    {
        if (PendingCount == 0) { entry = default; return false; }
        entry = _pending[_head];
        _pending[_head++] = default;
        if (_head == _pending.Count || (_head >= 64 && _head >= PendingCount))
        {
            _pending.RemoveRange(0, _head);
            _head = 0;
        }
        return true;
    }

    private int FindPose(in SteamWrite item, PoseReceipt next)
    {
        for (int i = _pending.Count - 1; i >= _head; --i)
        {
            var entry = _pending[i];
            if (entry.Receipt?.Task.AsyncState is not PoseReceipt pose) break;
            if (entry.Item.Peer == item.Peer && entry.Item.Channel == item.Channel &&
                pose.Matches(entry.Item.Packet, next, item.Packet)) return i;
        }
        return -1;
    }

    private readonly Dictionary<ulong, PeerBudget> _peers = new(NetNode.MaxClientSlots + 1);
    private bool _draining, _closed, _sealed;
    private volatile bool _cancelled;
    private TaskCompletionSource? _finished;
    internal Action<ulong>? ReliableWriteFailed { get; set; }
    internal bool AwaitCloseAcknowledgement { get; init; }
    // Both live bridges bind their own writer. MenuExitPreparation uses a private no-op writer.
    internal bool Measured { get; init; } = write.Target is ISteamP2PBridge;

    // Retry only an explicit SDK rejection. The FIFO consumer retains the same record,
    // and the in-process bridge releases the SDK monitor between attempts.
    internal static bool RetryRejected(EP2PSend mode, int attempt, ref long deadline)
    {
        if (mode == EP2PSend.k_EP2PSendUnreliable || attempt >= 2) return false;
        if (attempt == 0) deadline = Environment.TickCount64 + 75;
        Thread.Sleep(5 << attempt);
        return Environment.TickCount64 < deadline;
    }

    internal static bool CloseSession(ulong peer)
    {
        var id = new CSteamID(peer);
        // A second close is safe even when the first rejection raced a disconnect.
        for (int attempt = 0; attempt < 2; attempt++)
            if (SteamNetworking.CloseP2PSessionWithUser(id) || !SteamNetworking.GetP2PSessionState(id, out _))
                return true;
        return false;
    }

    internal void FinishPeerClose(ulong peer, bool closed)
    {
        lock (_pending)
        {
            if (closed) _peers.Remove(peer);
            else if (_peers.TryGetValue(peer, out var budget))
            {
                budget.Failed = true; // Keep sends fenced, but allow the next close attempt.
                budget.Close = null;
            }
        }
    }

    public bool TryEnqueue(SteamWrite item, out string error) =>
        Admit(item, false, null, out _, out error);

    // Both bridges share this entry point for TrySendPosition and arbitrary tracked payloads.
    // The compile-time caller distinguishes the dedicated path even for byte-identical replay data.
    public bool TryEnqueueTracked(SteamWrite item, out Task<bool> completed, out string error,
        [CallerMemberName] string caller = "")
    {
        var pose = item.Realtime && item.Control == null && SwitchTable.SteamPose.Enabled &&
            caller == nameof(ISteamP2PBridge.TrySendPosition) ? PoseReceipt.Create(item.Packet) : null;
        return Admit(item, true, pose, out completed, out error);
    }

    private bool Admit(SteamWrite item, bool track, PoseReceipt? pose, out Task<bool> completed, out string error)
    {
        completed = Task.FromResult(false);
        bool report = false;
        lock (_pending)
        {
            var now = Measured ? Stopwatch.GetTimestamp() : 0;
            if (Measured && PendingCount > 0) ObserveOldest(now);
            if (_closed || _sealed)
            {
                if (Measured && item.Packet != null) SteamTelemetry.RejectClosed.Add();
                error = "Steam writer is closed";
                return false;
            }
            if (!_peers.TryGetValue(item.Peer, out var budget))
                _peers.Add(item.Peer, budget = new());
            if (budget.Close != null)
            {
                if (Measured && item.Packet != null) SteamTelemetry.RejectClosing.Add();
                if (item.ClosePeer) completed = budget.Close.Task;
                error = item.ClosePeer ? "" : "Steam peer is closing";
                return item.ClosePeer;
            }
            if (budget.Failed && !item.ClosePeer)
            {
                if (Measured && item.Packet != null) SteamTelemetry.RejectFailed.Add();
                error = "Steam peer write failed";
                return false;
            }
            // Each current peer has its own allowance, including one extra slot for its close.
            // The single record already in the writer is outside these pending limits.
            int slots = item.Realtime ? 384 : 512;
            int bytes = (item.Realtime ? 4 : 8) * 1024 * 1024;
            int replace = pose == null ? -1 : FindPose(item, pose);
            int credit = replace < 0 ? 0 : _pending[replace].Item.Bytes;
            bool full = replace < 0 && budget.Count >= slots;
            if (!item.ClosePeer && (full || item.Bytes > bytes - budget.Bytes + credit))
            {
                if (Measured && item.Packet != null)
                    (full ? SteamTelemetry.RejectSlots : SteamTelemetry.RejectBytes).Add();
                error = "Steam writer queue is full";
                if (!item.Realtime && !budget.Reported)
                    report = budget.Reported = true;
            }
            else
            {
                var receipt = track || item.ClosePeer
                    ? new TaskCompletionSource<bool>(pose, TaskCreationOptions.RunContinuationsAsynchronously) : null;
                if (item.ClosePeer) budget.Close = receipt;
                if (receipt != null) completed = receipt.Task;
                var entry = new Entry(item, budget, receipt, now);
                budget.Bytes += item.Bytes - credit;
                if (replace >= 0)
                {
                    var previous = _pending[replace].Receipt!;
                    pose!.Replaced = true;
                    _pending[replace] = entry;
                    ((PoseReceipt)previous.Task.AsyncState!).Superseded = true;
                    previous.TrySetResult(false);
                    if (Measured) SteamTelemetry.Superseded.Add();
                }
                else
                {
                    budget.Count++;
                    _pending.Add(entry);
                }
                if (Measured)
                {
                    SteamTelemetry.Depth.Set(PendingCount);
                    if (item.Realtime) SteamTelemetry.Unreliable(item.Bytes);
                }
                StartDrainLocked();
                error = "";
                return true;
            }
        }
        if (report) warn($"Steam reliable admission failed to {item.Peer}: {error}");
        return false;
    }

    // Sample depth with age even across a window of rejected offers, when the FIFO never changes.
    private void ObserveOldest(long now)
    {
        SteamTelemetry.Depth.Set(PendingCount);
        // An in-place refresh can move the oldest timestamp behind the head. Nothing after
        // the first untouched slot can be older than that slot, even across a barrier.
        long enqueued = _pending[_head].Enqueued;
        for (int i = _head; i + 1 < _pending.Count &&
            _pending[i].Receipt?.Task.AsyncState is PoseReceipt { Replaced: true }; i++)
            enqueued = Math.Min(enqueued, _pending[i + 1].Enqueued);
        double age = Stopwatch.GetElapsedTime(enqueued, now).TotalMilliseconds;
        SteamTelemetry.Oldest.Set((int)Math.Min(int.MaxValue, age));
        SteamTelemetry.FifoAge.Observe(age);
    }

    private void StartDrainLocked()
    {
        if (_draining) return;
        _draining = true;
        ThreadPool.UnsafeQueueUserWorkItem(static queue => queue.Drain(), this, preferLocal: false);
    }

    // A worker SDK rejection arrives on the event pipe after local command-pipe acceptance.
    // Suppress further sends to that session until close. A lost reliable record is terminal.
    internal void FailReliable(ulong peer, string reason)
    {
        if (Measured) SteamTelemetry.WorkerFailure(reason, reliable: true);
        FailPeer(peer, reason);
    }

    private void FailPeer(ulong peer, string reason)
    {
        bool report;
        lock (_pending)
        {
            if (_closed) return;
            if (!_peers.TryGetValue(peer, out var budget))
                _peers.Add(peer, budget = new());
            report = !budget.Failed;
            budget.Failed = true;
        }
        if (report) ReportFailure(peer, reason);
    }

    private void ReportFailure(ulong peer, string reason)
    {
        warn($"Steam reliable write failed to {peer}: {reason}");
        if (peer != 0) ReliableWriteFailed?.Invoke(peer);
    }

    private void Drain()
    {
        while (true)
        {
            Entry entry;
            bool dispatch;
            lock (_pending)
            {
                if (Measured && PendingCount > 0) ObserveOldest(Stopwatch.GetTimestamp());
                if (!TryDequeue(out entry))
                {
                    _draining = false;
                    _finished?.TrySetResult();
                    _finished = null;
                    return;
                }
                if (Measured)
                {
                    SteamTelemetry.Depth.Set(PendingCount);
                    if (PendingCount == 0) SteamTelemetry.Oldest.Set(0);
                }
                entry.Budget.Count--;
                entry.Budget.Bytes -= entry.Item.Bytes;
                dispatch = !entry.Budget.Failed || entry.Item.ClosePeer;
            }
            bool success = false;
            if (dispatch)
            {
                try { write(entry.Item); success = true; }
                catch (Exception ex)
                {
                    if (Measured && AwaitCloseAcknowledgement && entry.Item.Packet != null) SteamTelemetry.RejectWrite.Add();
                    if (entry.Item.Realtime) warn(ex.Message);
                    else FailPeer(entry.Item.Peer, ex.Message);
                }
            }
            else if (Measured && entry.Item.Packet != null) SteamTelemetry.RejectFailed.Add();
            if (entry.Item.ClosePeer && !AwaitCloseAcknowledgement)
                FinishPeerClose(entry.Item.Peer, success);
            entry.Receipt?.TrySetResult(success && !_cancelled);
        }
    }

    public Task WhenDrained()
    {
        lock (_pending)
        {
            if (!_draining) return Task.CompletedTask;
            _finished ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _finished.Task;
        }
    }

    public void SealWrites()
    {
        lock (_pending) _sealed = true;
    }

    public void Cancel()
    {
        lock (_pending)
        {
            _closed = true;
            _cancelled = true;
            if (Measured && PendingCount > 0)
            {
                ObserveOldest(Stopwatch.GetTimestamp());
                SteamTelemetry.Depth.Set(0);
                SteamTelemetry.Oldest.Set(0);
            }
            while (TryDequeue(out var entry))
                entry.Receipt?.TrySetResult(false);
            _peers.Clear();
        }
    }

    public Task Complete(SteamWrite? final = null)
    {
        lock (_pending)
        {
            if (!_closed && final.HasValue)
            {
                var budget = new PeerBudget { Count = 1, Bytes = final.Value.Bytes };
                _pending.Add(new Entry(final.Value, budget, null, Measured ? Stopwatch.GetTimestamp() : 0));
                if (Measured) SteamTelemetry.Depth.Set(PendingCount);
                StartDrainLocked();
            }
            _closed = true;
            return WhenDrained();
        }
    }
}
