using Steamworks;

namespace DeadCellsMultiplayerMod;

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

    private readonly record struct Entry(SteamWrite Item, PeerBudget Budget, TaskCompletionSource<bool>? Receipt);
    private readonly Queue<Entry> _pending = new(64);
    private readonly Dictionary<ulong, PeerBudget> _peers = new(NetNode.MaxClientSlots + 1);
    private bool _draining, _closed, _sealed;
    private volatile bool _cancelled;
    private TaskCompletionSource? _finished;
    internal Action<ulong>? ReliableWriteFailed { get; set; }
    internal bool AwaitCloseAcknowledgement { get; init; }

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
        Admit(item, false, out _, out error);

    public bool TryEnqueueTracked(SteamWrite item, out Task<bool> completed, out string error) =>
        Admit(item, true, out completed, out error);

    private bool Admit(SteamWrite item, bool track, out Task<bool> completed, out string error)
    {
        completed = Task.FromResult(false);
        bool report = false;
        lock (_pending)
        {
            if (_closed || _sealed)
            {
                error = "Steam writer is closed";
                return false;
            }
            if (!_peers.TryGetValue(item.Peer, out var budget))
                _peers.Add(item.Peer, budget = new());
            if (budget.Close != null)
            {
                if (item.ClosePeer) completed = budget.Close.Task;
                error = item.ClosePeer ? "" : "Steam peer is closing";
                return item.ClosePeer;
            }
            if (budget.Failed && !item.ClosePeer)
            {
                error = "Steam peer write failed";
                return false;
            }
            // Each current peer has its own allowance, including one extra slot for its close.
            // The single record already in the writer is outside these pending limits.
            int slots = item.Realtime ? 384 : 512;
            int bytes = (item.Realtime ? 4 : 8) * 1024 * 1024;
            if (!item.ClosePeer && (budget.Count >= slots || item.Bytes > bytes - budget.Bytes))
            {
                error = "Steam writer queue is full";
                if (!item.Realtime && !budget.Reported)
                    report = budget.Reported = true;
            }
            else
            {
                var receipt = track || item.ClosePeer
                    ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                if (item.ClosePeer) budget.Close = receipt;
                if (receipt != null) completed = receipt.Task;
                budget.Count++;
                budget.Bytes += item.Bytes;
                _pending.Enqueue(new Entry(item, budget, receipt));
                StartDrainLocked();
                error = "";
                return true;
            }
        }
        if (report) warn($"Steam reliable admission failed to {item.Peer}: {error}");
        return false;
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
                if (!_pending.TryDequeue(out entry))
                {
                    _draining = false;
                    _finished?.TrySetResult();
                    _finished = null;
                    return;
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
                    if (entry.Item.Realtime) warn(ex.Message);
                    else FailReliable(entry.Item.Peer, ex.Message);
                }
            }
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
            while (_pending.TryDequeue(out var entry))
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
                _pending.Enqueue(new Entry(final.Value, budget, null));
                StartDrainLocked();
            }
            _closed = true;
            return WhenDrained();
        }
    }
}
