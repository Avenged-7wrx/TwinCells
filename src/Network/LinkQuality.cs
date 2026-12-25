// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using TwinCells.Diagnostics;
using TwinCells.Network;

namespace TwinCells.Network
{
    internal static partial class ReceiveLog
    {
        internal static readonly PerfCounters.Histogram Age = new("rxage");
        internal static readonly PerfCounters.Gauge Backlog = new("rxbacklog");
        internal static readonly PerfCounters.Counter Cap = new("rxcap");
        private static readonly PerfCounters.Counter Fences = new("rxfence");
        private static readonly PerfCounters.Gauge Left = new("rxfenceLeft");
        internal static readonly PerfCounters.Histogram Hold = new("rxfencems");
        internal static readonly PerfCounters.Counter DeferredMobMoves = new("rxmobdefer");
        internal static readonly PerfCounters.Counter Contention = new("rxcontention");

        static ReceiveLog() => PerfCounters.Register("RX", Age, Backlog, Cap, Fences, Left, Hold, DeferredMobMoves, Contention);

        // A host may skip a blocked seat and drain another seat or a critical UI action.
        // Only a null result from the whole turn ends the pass on the fence.
        [ThreadStatic] internal static int BlockedItems;
        internal static void EndTurn()
        {
            if (BlockedItems == 0) return;
            Fences.Add();
            Left.Set(BlockedItems);
        }
    }

    internal static class LinkQuality
    {
        internal static readonly PerfCounters.Gauge Transport = new("transport");
        internal static readonly PerfCounters.Counter Poses = new("poses");
        internal static readonly PerfCounters.Counter Lost = new("lost");
        internal static readonly PerfCounters.Counter Holes = new("holes");
        internal static readonly PerfCounters.Counter Refused = new("txRefused");
        internal static readonly PerfCounters.Counter Injected = new("qaDrop");

        internal static readonly RttWindow Rtt = new();
        internal static readonly PerfCounters.Counter Missing = new("rttMiss"), EchoRefused = new("echoRefused");

        static LinkQuality() => PerfCounters.Register("LINK", Transport, Poses, Lost, Holes, Refused, Injected,
            Rtt, Missing, EchoRefused);

        // A 5 s window normally has at most 5 samples per link. Keep exact microseconds
        // instead of quantizing these sparse observations into the generic latency bins.
        internal sealed class RttWindow() : PerfCounters.Field("rtt")
        {
            private readonly List<int> _all = new(32);
            private readonly List<EchoLink> _links = new(16);

            internal void Observe(EchoLink link, int us)
            {
                lock (this)
                {
                    if (link.Window.Count == 0) _links.Add(link);
                    link.Window.Add(us);
                    _all.Add(us);
                }
            }

            internal override bool Drain(System.Text.StringBuilder line)
            {
                int count, p50, p95;
                lock (this)
                {
                    count = _all.Count;
                    Append(line, "N", count);
                    if (count == 0) return false;
                    _all.Sort();
                    p50 = _all[(count - 1) / 2];
                    p95 = _all[count - 1 - count / 20];
                    long now = Stopwatch.GetTimestamp();
                    foreach (var link in _links)
                    {
                        var values = link.Window;
                        values.Sort();
                        link.P95 = values[values.Count - 1 - values.Count / 20];
                        link.Published = now;
                        values.Clear();
                    }
                    _links.Clear();
                    _all.Clear();
                }
                line.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $" rttP50={p50 / 1000.0:0.###} rttP95={p95 / 1000.0:0.###}");
                return true;
            }
        }

        // TickSend consumes a sequence even if the local writer refuses it.
        internal static bool Admission(bool accepted)
        {
            if (!accepted) Refused.Add();
            return accepted;
        }
    }

    // Owned by one physical receive inbox, never by a reusable actor id.
    internal sealed class EchoLink
    {
        private const long Second = 1_000_000;
        private readonly long[] _pending = new long[5];
        private int _count;
        private long _lastProbe = -1, _lastRequest = -1, _first = -Second, _second = -Second;
        private volatile bool _retired;
        internal int Started;

        internal void Retire()
        {
            lock (this)
            {
                _retired = true;
                _count = 0;
            }
        }

        // Only the LINK drain publishes presentation data. Its lock does not take
        // any NetNode, receive, mob or writer lock.
        internal readonly List<int> Window = new(10);
        internal int P95;
        internal long Published = -1;
        internal double? ReadP95(long ticks)
        {
            lock (LinkQuality.Rtt)
                return !_retired && Published >= 0 && ticks >= Published && ticks - Published < 5 * Stopwatch.Frequency
                    ? P95 / 1000.0 : null;
        }

        // Requests are from an unrelated clock. Compare only to earlier requests,
        // and use the local clock for the two replies per rolling second limit.
        internal bool AcceptRequest(long stamp, long now)
        {
            lock (this)
            {
                if (_retired || stamp <= _lastRequest || now < 0) return false;
                _lastRequest = stamp;
                if (now - _first < Second) return false;
                _first = _second;
                _second = now;
                return true;
            }
        }

        internal void Expire(long now)
        {
            lock (this) ExpireLocked(now);
        }

        private void ExpireLocked(long now)
        {
            for (int i = _count - 1; i >= 0; --i)
                if (now - _pending[i] >= 5 * Second)
                {
                    _pending[i] = _pending[--_count];
                    LinkQuality.Missing.Add();
                }
        }

        internal bool TryProbe(long stamp)
        {
            lock (this)
            {
                if (_retired || stamp <= _lastProbe) return false;
                ExpireLocked(stamp);
                if (_count == _pending.Length) return false;
                _pending[_count++] = _lastProbe = stamp;
                return true;
            }
        }

        internal void Cancel(long stamp)
        {
            lock (this)
            {
                int i = Array.IndexOf(_pending, stamp, 0, _count);
                if (i >= 0) _pending[i] = _pending[--_count];
            }
        }

        internal bool AcceptReply(long stamp, long now)
        {
            if (stamp < 0 || now < stamp) return false;
            lock (this)
            {
                ExpireLocked(now);
                int i = Array.IndexOf(_pending, stamp, 0, _count);
                if (i < 0) return false;
                _pending[i] = _pending[--_count];
                LinkQuality.Rtt.Observe(this, (int)(now - stamp));
                return true;
            }
        }
    }

    internal sealed partial class ReceiveInbox
    {
        internal readonly EchoLink Echo = new();
        internal bool EchoOpen => !Volatile.Read(ref _closed) && Volatile.Read(ref _finished) == null;

        partial void SampleDepth() => ReceiveLog.Backlog.Set(Depth);

        // Game thread. A successful prerequisite does not end a continuous hold.
        private Item? _blockedHead;
        private long _blockedSince;
        internal string? Blocked(Item head)
        {
            if (!ReferenceEquals(_blockedHead, head))
            {
                _blockedHead = head;
                _blockedSince = Stopwatch.GetTimestamp();
            }
            int depth = Count;
            ReceiveLog.Backlog.Set(depth);
            ReceiveLog.BlockedItems += depth;
            return null;
        }

        internal void Released(Item item)
        {
            if (!ReferenceEquals(_blockedHead, item)) return;
            ReceiveLog.Hold.Observe(Stopwatch.GetElapsedTime(_blockedSince).TotalMilliseconds);
            _blockedHead = null;
        }

        // Separate phases keep interleaved pose/animation traffic from biasing pose loss.
        private int _posePhase, _otherPhase;
        internal bool DropRealtime(int percent, bool pose)
        {
            ref int phase = ref (pose ? ref _posePhase : ref _otherPhase);
            if (percent == -1)
            {
                phase = (phase + 1) % 100;
                if (phase is < 50 or > 52) return false;
            }
            else
            {
                phase += percent;
                if (phase < 100) return false;
                phase -= 100;
            }
            LinkQuality.Injected.Add();
            return true;
        }
    }
}

namespace TwinCells.Presence
{
    internal sealed partial class PositionHistory
    {
        private long _lastSequence, _lastPoseArrival, _lastSenderMs;
        partial void ObserveSequence(long sequence, long arrival, long stamp)
        {
            // Positive Int64 sequence space. Zero is unsequenced or an explicit cut.
            if (sequence <= 0) { _lastSequence = 0; return; }
            if (_lastSequence != 0)
            {
                long distance = sequence - _lastSequence;
                if (distance < 0) distance += long.MaxValue;
                if (distance == 0 || distance > long.MaxValue / 2) return;
                if (distance > 1) LinkQuality.Lost.Add(distance - 1);

                // Arrival is in local ticks, the sender clock in ms. Only compare
                // full, monotonic stamps. A narrow legacy stamp can wrap during idle.
                if (_lastSenderMs >= 0 && stamp >= _lastSenderMs &&
                    (arrival - _lastPoseArrival) * 1000.0 / Hz - (stamp - _lastSenderMs) > 150)
                    LinkQuality.Holes.Add();
            }
            _lastSequence = sequence;
            _lastPoseArrival = arrival;
            _lastSenderMs = stamp;
            LinkQuality.Poses.Add();
        }
    }
}
