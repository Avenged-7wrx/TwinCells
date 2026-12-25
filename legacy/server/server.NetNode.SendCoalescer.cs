// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Net.Sockets;
using System.Text;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Network;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using Steamworks;
using TwinCells.Platform;
using Reason = DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics.FlushReason;

public sealed partial class NetNode
{
    // A standalone transport (including a failed startup guard) has no frame to
    // complete its sends. Only arm after AddReceiver has actually succeeded.
    internal sealed class FrameSender : IEventReceiver, IOnFrameUpdate
    {
        internal static readonly FrameSender Instance = new();
        int IEventReceiver.Priority => int.MaxValue;
        internal static void Activate() => _batchSends = SwitchTable.SendCoalesce.Enabled;
        public void OnFrameUpdate(double dt)
        {
            Volatile.Write(ref _lastFrameTail, Environment.TickCount64);
            LobbySession.NetRef?.FlushFrame(Reason.Frame);
        }
    }

    private static volatile bool _batchSends;
    private static long _lastFrameTail;
    private volatile SendPeer?[]? _sendPeers;

    // A blocking level load stops the frame pump for seconds. The partner can be waiting
    // on a receipt from just before it, so the keep-alive loop empties the frame instead.
    private const int StalledFramePollMs = 50;
    private void FlushStalledFrame()
    {
        if (_batchSends && Environment.TickCount64 - Volatile.Read(ref _lastFrameTail) > 2 * StalledFramePollMs)
            FlushFrame(Reason.Bypass);
    }

    // _clientsLock serializes admission, slot reuse and the final control. Neither a
    // continuation nor a socket wait runs under this lock. A flushed packet takes the
    // same TCP writer, realtime buffer or bridge as a single line without batching.
    private sealed class SendPeer(object? peer, NetworkStream? stream, SemaphoreSlim? gate,
        ISteamP2PBridge? bridge, ulong account, int channel)
    {
        internal readonly object? Peer = peer;
        internal readonly NetworkStream? Stream = stream;
        internal readonly SemaphoreSlim? Gate = gate;
        internal readonly ISteamP2PBridge? Bridge = bridge;
        internal readonly ulong Account = account;
        internal readonly int Channel = channel;
        internal readonly FrameLines Reliable = new();
        internal readonly FrameLines Realtime = new();
        internal bool Closed;
        internal bool MoveFirst;

        internal bool Current(NetNode owner)
        {
            if (owner._disposed || owner._cts?.IsCancellationRequested == true ||
                (Bridge != null && !ReferenceEquals(Bridge, owner._steamBridge))) return false;
            if (Peer != null)
                return owner.IsCurrentPeerLocked(Peer) && Peer is not SteamClientConnection { Retired: true } &&
                    owner.InboxFor(Peer)?.SendClosed != true;
            return Volatile.Read(ref owner._receiveClientClosed) == 0 && owner._clientReceive?.SendClosed != true &&
                (Bridge != null ? Account == owner._steamHostId.m_SteamID : ReferenceEquals(Stream, owner._stream));
        }

        internal void Drop()
        {
            Reliable.Discard();
            Realtime.Discard();
        }
    }

    // One completion per packet, shared by every caller contributing a line. It completes
    // normally even for a dropped line, as the direct senders do. A failed reliable write
    // retires its peer instead of reaching callers such as the accept loop.
    // The pair admission is the only check a waiting line adds to its peer. A new mob epoch,
    // world or restart must not retire it: without batching the line is already on the
    // wire by then, and the receiver rejects the mob index of a retired ticket itself.
    private sealed class FrameReceipt(long admission)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly long Admission = admission;
        internal bool Valid(NetNode node, object? peer) =>
            Admission == Volatile.Read(ref node._pairAdmissionGeneration) && node.PairWorldAllowed(peer);
    }

    private sealed class FrameLines
    {
        private string? _first;
        private StringBuilder? _joined;
        internal int Bytes;
        internal FrameReceipt? Fence;

        internal Task Append(long admission, string line, int size)
        {
            if (Fence == null)
            {
                Fence = new(admission);
                _first = line;
            }
            else
            {
                if (_first != null)
                {
                    _joined ??= new StringBuilder();
                    AppendLine(_first);
                    _first = null;
                }
                AppendLine(line);
            }
            Bytes += size;
            return Fence.Task;
        }

        private void AppendLine(string line)
        {
            _joined!.Append(line);
            if (!line.EndsWith('\n')) _joined.Append('\n');
        }

        internal string Take()
        {
            var line = _first ?? _joined!.ToString();
            Clear();
            return line;
        }

        internal void Discard()
        {
            Fence?.TrySetResult();
            Clear();
        }

        private void Clear()
        {
            _first = null;
            _joined?.Clear();
            Bytes = 0;
            Fence = null;
        }
    }

    private void CancelSends()
    {
        lock (_clientsLock)
            if (_sendPeers != null)
                foreach (var destination in _sendPeers) destination?.Drop();
    }

    private void FlushFrame(Reason reason)
    {
        if (_sendPeers == null) return;
        lock (_clientsLock)
        {
            for (int i = 1; i < _sendPeers.Length; i++)
            {
                var destination = _sendPeers[i];
                if (destination == null) continue;
                if (destination.Current(this)) FlushPeer(destination, reason);
                else
                {
                    destination.Drop();
                    _sendPeers[i] = null;
                }
            }
        }
    }

    private static bool Urgent(string line)
    {
        if (PairLobbyControl(line) || IsReplayWorldLine(line)) return true;
        var tag = line.AsSpan().TrimStart();
        int end = tag.IndexOfAny('|', '\r', '\n');
        if (end >= 0) tag = tag[..end];
        return tag is "BYE" or "KICK" or "PING" or "PONG" or "RESTART" or "LAUNCHMODE" or "LEVEL" or
            "LEVELEPOCH" or "REFUSE" or "DISCONNECT" or "CONTROL" or "CTRL" or "LSEEDREQ" or
            "LGRAPHREQ" or "LOBBYSTATE" or "DIED" or "STORY1" ||
            tag.StartsWith("RUN", StringComparison.Ordinal) || tag.StartsWith("CSF", StringComparison.Ordinal) ||
            tag.StartsWith("EXIT", StringComparison.Ordinal) || tag.StartsWith("PAIR_", StringComparison.Ordinal);
    }

    private Task OfferFrameLine(object? peer, string line, bool realtime, long admission, bool tracked,
        NetworkStream? stream = null, SemaphoreSlim? gate = null, ISteamP2PBridge? bridge = null,
        ulong account = 0, int channel = 0)
    {
        int slot = peer switch { ClientConnection tcp => tcp.AssignedId, SteamClientConnection steam => steam.AssignedId, _ => 1 };
        int size = Encoding.UTF8.GetByteCount(line) + (line.EndsWith('\n') ? 0 : 1);
        int limit = bridge == null ? 8192 : realtime ? 1100 : 16 * 1024;
        bool urgent = Urgent(line);
        lock (_clientsLock)
        {
            if (IsSupersededNetworkSession() || _finalControlWrite != null || _cts?.IsCancellationRequested == true ||
                (peer != null && !IsCurrentPeerLocked(peer)) || (bridge != null && !ReferenceEquals(bridge, _steamBridge)) ||
                (stream != null && !ReferenceEquals(stream, (peer as ClientConnection)?.Stream ?? _stream)))
                return Task.CompletedTask;
            if (_sendPeers == null)
            {
                _sendPeers = new SendPeer[ClientIds.Length + 2];
                _cts?.Token.UnsafeRegister(static state => ((NetNode)state!).CancelSends(), this);
            }
            ref var entry = ref _sendPeers[slot];
            if (entry == null || !ReferenceEquals(entry.Peer, peer) || !ReferenceEquals(stream, entry.Stream) ||
                !ReferenceEquals(bridge, entry.Bridge) || account != entry.Account || channel != entry.Channel)
            {
                entry?.Drop();
                entry = new(peer, stream, gate, bridge, account, channel);
            }
            var dest = entry;
            if (dest.Closed || !dest.Current(this))
            {
                dest.Drop();
                return Task.CompletedTask;
            }
            // A relayed pose drains the peer and leaves at once. ECHO and ECHOR are listed only as
            // a guard: SendEcho already writes both directly, because they carry send timestamps.
            bool direct = IsPositionLine(line) || IsEchoLine(line);
            if (!urgent && !tracked &&
                (admission != Volatile.Read(ref _pairAdmissionGeneration) || !PairWorldAllowed(peer)))
                return Task.CompletedTask;
            // The worker tags replay writes in a thread-static scope. During
            // replay, do not park unrelated records to be sent in that scope.
            if (bridge is SteamP2PWorkerBridge && peer != null)
                lock (_hostCacheSync)
                    tracked |= _replayingWorld.ContainsKey(peer);
            if (urgent || tracked || direct || size > limit)
            {
                // A valid oversize protocol record cannot be split. Send it alone.
                FlushPeer(dest, urgent ? Reason.Urgent : Reason.Bypass);
                if (IsTerminal(line.TrimEnd()))
                {
                    dest.Closed = true;
                    dest.Drop();
                }
                return SendPacket(dest, line, realtime && (bridge != null || !urgent), admission);
            }

            var batch = realtime ? dest.Realtime : dest.Reliable;
            var other = realtime ? dest.Reliable : dest.Realtime;
            if (batch.Fence != null && !batch.Fence.Valid(this, peer)) batch.Discard();
            if (other.Fence != null && !other.Fence.Valid(this, peer)) other.Discard();

            // A, B, A must not become AA, B.
            if (batch.Fence != null && other.Fence != null && dest.MoveFirst == realtime)
                FlushPeer(dest, Reason.Bypass);
            if (batch.Bytes + size > limit) FlushPeer(dest, Reason.Cap);
            if (batch.Fence == null) dest.MoveFirst = other.Fence == null ? realtime : !realtime;
            return batch.Append(admission, line, size);
        }
    }

    // The dedicated pose writers call this under _clientsLock. A pose must not overtake
    // the lines this peer is still owed, nor follow its final control.
    private bool DrainForPosition(object? peer)
    {
        if (_finalControlWrite != null || IsSupersededNetworkSession() ||
            (peer != null && !IsCurrentPeerLocked(peer)) || InboxFor(peer)?.SendClosed == true) return false;
        var dest = _sendPeers?[peer switch { ClientConnection tcp => tcp.AssignedId, SteamClientConnection steam => steam.AssignedId, _ => 1 }];
        if (dest == null) return true;
        FlushPeer(dest, Reason.Bypass);
        return !dest.Closed || !dest.Current(this);
    }

    private void FlushPeer(SendPeer dest, Reason reason)
    {
        if (dest.Realtime.Fence == null && dest.Reliable.Fence == null) return;
        if (_finalControlWrite != null || IsSupersededNetworkSession() || !dest.Current(this) || dest.Closed)
        {
            dest.Drop();
            return;
        }
        FlushClass(dest, dest.MoveFirst, reason);
        FlushClass(dest, !dest.MoveFirst, reason);
    }

    private void FlushClass(SendPeer dest, bool realtime, Reason reason)
    {
        var batch = realtime ? dest.Realtime : dest.Reliable;
        var receipt = batch.Fence;
        if (receipt == null) return;
        if (!receipt.Valid(this, dest.Peer))
        {
            batch.Discard();
            return;
        }
        var line = batch.Take();
        NetTrafficDiagnostics.RecordFlush(reason, line.AsSpan().Count('\n') + (line.EndsWith('\n') ? 0 : 1));
        _ = CompleteFrame(SendPacket(dest, line, realtime, receipt.Admission), receipt);
    }

    private static async Task CompleteFrame(Task write, FrameReceipt receipt)
    {
        try { await write.ConfigureAwait(false); }
        catch (Exception) { } // The writer has already reported it and retired the peer.
        receipt.TrySetResult();
    }

    private Task SendPacket(SendPeer dest, string line, bool realtime, long admission)
    {
        if (dest.Bridge != null) return SendSteamPacket(dest, dest.Bridge, line, realtime);
        var tcp = dest.Peer as ClientConnection;
        return realtime ? WriteTcpLine(dest.Stream!, dest.Gate!, line, tcp, admission, realtime: true)
            : EnqueueReliableTcp(dest.Stream!, dest.Gate!, line, tcp, admission, default);
    }

    private Task SendSteamPacket(SendPeer dest, ISteamP2PBridge bridge, string line, bool realtime)
    {
        var peer = dest.Peer as SteamClientConnection;
        var mode = realtime ? EP2PSend.k_EP2PSendUnreliable : EP2PSend.k_EP2PSendReliable;
        var encoded = ProtocolWire.EncodeLine(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected Steam payload for {SteamId}: {Error}", dest.Account, encoded.Error);
            return peer?.RetireAfterWriteFailure(this) ?? Task.CompletedTask;
        }
        try
        {
            var write = peer != null ? peer.SendTracked(bridge, mode, dest.Channel, encoded.Bytes)
                : bridge.SendTrackedAsync(dest.Account, mode, dest.Channel, encoded.Bytes);
            return realtime ? write : peer != null ? FinishSteamClientWrite(peer, write) : FinishSteamHostWrite(dest.Account, write);
        }
        catch (Exception ex)
        {
            NetTrafficDiagnostics.RecordSendError();
            if (!realtime) RetireFailedSteamWrite(dest.Account, peer);
            return Task.FromException(ex);
        }
    }

    private async Task FinishSteamHostWrite(ulong account, Task<bool> written)
    {
        if (!await written.ConfigureAwait(false)) RetireFailedSteamWrite(account, null);
    }
}

namespace TwinCells.Network
{
    internal sealed partial class ReceiveInbox
    {
        // A terminal record closes output as soon as the reader accepts it, even
        // while the game thread still owes the peer its last receive callback.
        internal bool SendClosed => Volatile.Read(ref _closed) || Volatile.Read(ref _finished) != null;
    }
}
