using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Steamworks;

public sealed partial class NetNode
{
    internal sealed class ClientConnection : IDisposable
    {
        internal readonly TcpWriteQueue TcpWrites = new();
        internal readonly PeerWorldWrites WorldWrites = new();
        internal readonly TwinCells.Network.ReceiveInbox Receive = new();
        internal CancellationTokenSource? ReceiveCancellation;
        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public int AssignedId { get; }
        public EndPoint? RemoteEndPoint => Client.Client?.RemoteEndPoint;
        // Written and read under the host cache lock, scoped to this transport instance.
        internal long ReadyGeneration = -1;
        internal int ReadyRunSequence;
        internal volatile bool BranchSupport;
        // A lobby receipt belongs to this physical connection, even if a slot is reused.
        internal int DifficultyRevision; // _clientsLock
        internal bool DifficultyReady;
        private int _handshakeComplete;
        public bool HandshakeComplete => Volatile.Read(ref _handshakeComplete) != 0;

        public ClientConnection(TcpClient client, int assignedId)
        {
            Client = client;
            Stream = client.GetStream();
            AssignedId = assignedId;
        }

        public bool TryCompleteHandshake() => Interlocked.Exchange(ref _handshakeComplete, 1) == 0;

        // Twin Cells (review R2-1): set when the host refused this peer's HELLO; the socket lingers briefly, lines are dropped.
        private int _refused;
        public bool Refused => Volatile.Read(ref _refused) != 0;
        public bool TryMarkRefused() => Interlocked.Exchange(ref _refused, 1) == 0;

        public void Dispose()
        {
            try { Stream.Close(); } catch { }
            try { Client.Close(); } catch { }
            // An in-flight asynchronous socket write still owns this managed semaphore.
            // Closing the stream releases that write; its finally wakes the remaining waiter.
        }
    }

    internal sealed class SteamClientConnection : IDisposable
    {
        internal readonly PeerWorldWrites WorldWrites = new();
        internal readonly TwinCells.Network.ReceiveInbox Receive = new();
        public CSteamID SteamId { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public int AssignedId { get; }
        // Written and read under the host cache lock, scoped to this transport instance.
        internal long ReadyGeneration = -1;
        internal int ReadyRunSequence;
        internal volatile bool BranchSupport;
        // A lobby receipt belongs to this physical connection, even if a slot is reused.
        internal int DifficultyRevision; // _clientsLock
        internal bool DifficultyReady;
        private int _handshakeComplete;
        public bool HandshakeComplete => Volatile.Read(ref _handshakeComplete) != 0;
        private int _retired;
        private Task? _writeRetirement;
        public bool Retired => Volatile.Read(ref _retired) != 0;
        private readonly object _connectionSync = new();
        public void Retire() { lock (_connectionSync) Volatile.Write(ref _retired, 1); }

        // The account cannot be released or reused between this incarnation check and
        // queue admission. The transport worker writes after the peer monitor is released.
        internal Task<bool> SendTracked(DeadCellsMultiplayerMod.ISteamP2PBridge bridge, EP2PSend mode, int channel, byte[] bytes)
        {
            lock (_connectionSync)
                return Retired ? Task.FromResult(false) : bridge.SendTrackedAsync(SteamId.m_SteamID, mode, channel, bytes);
        }
        internal Task RetireAfterWriteFailure(NetNode node)
        {
            lock (_connectionSync)
                return _writeRetirement ??= Task.Run(() => node.CleanupHostSteamClient(this));
        }
        private DateTime _lastInitialStateSentUtc = DateTime.MinValue;
        private long _lastPacketReceivedTicks;

        public SteamClientConnection(CSteamID steamId, int assignedId)
        {
            SteamId = steamId;
            AssignedId = assignedId;
            _lastPacketReceivedTicks = Stopwatch.GetTimestamp();
        }

        public long LastPacketReceivedTicks => Interlocked.Read(ref _lastPacketReceivedTicks);
        public void MarkPacketReceived() => Interlocked.Exchange(ref _lastPacketReceivedTicks, Stopwatch.GetTimestamp());

        public bool TryCompleteHandshake() => Interlocked.Exchange(ref _handshakeComplete, 1) == 0;

        public bool TryReserveInitialStateSend(TimeSpan minInterval, bool force = false)
        {
            var now = DateTime.UtcNow;
            lock (_connectionSync)
            {
                if (!force &&
                    _lastInitialStateSentUtc != DateTime.MinValue &&
                    now - _lastInitialStateSentUtc < minInterval)
                {
                    return false;
                }

                _lastInitialStateSentUtc = now;
                return true;
            }
        }

        public void Dispose()
        {
            try { SendLock.Dispose(); } catch { }
        }
    }
}
