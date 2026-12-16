using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TwinCells.Loading;

// Vanilla reads these same archive ranges on its own handle. Only the OS file cache
// is warmed. The worker never sees a HashLink object or retains an asset payload.
internal sealed class LevelAssetReadAhead(Action<Exception>? reportFailure = null)
{
    internal const int MaxRanges = 40;
    internal const int MaxBytes = 12 * 1024 * 1024;
    internal const int ChunkBytes = 64 * 1024;
    private const int BudgetMs = 3000;

    internal readonly record struct Range(long Offset, int Size);

    internal sealed class Job(string path, IReadOnlyList<Range> ranges)
    {
        private readonly long _deadline = Environment.TickCount64 + BudgetMs;
        private int _cancelled;
        private long _start, _end;
        private int _bytes;
        private string _status = "queued";

        internal long Start => Volatile.Read(ref _start);
        internal long End => Volatile.Read(ref _end);
        internal int Bytes => Volatile.Read(ref _bytes);
        internal string Status => Volatile.Read(ref _status);
        internal void Cancel() => Volatile.Write(ref _cancelled, 1);
        private bool Cancelled => Volatile.Read(ref _cancelled) != 0;
        private bool Expired => Environment.TickCount64 >= _deadline;

        internal void Read(Action<Exception>? reportFailure)
        {
            var status = "done";
            try
            {
                if (Cancelled || Expired) return;
                Volatile.Write(ref _start, Environment.TickCount64);
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
                var fileLength = RandomAccess.GetLength(handle);
                var buffer = new byte[ChunkBytes];
                var total = 0;
                foreach (var range in ranges)
                {
                    if (Cancelled || Expired || total >= MaxBytes) break;
                    if (range.Offset < 0 || range.Size <= 0 || range.Offset > fileLength - range.Size) continue;

                    var remaining = Math.Min(range.Size, MaxBytes - total);
                    var offset = range.Offset;
                    while (remaining > 0 && !Cancelled && !Expired)
                    {
                        var read = RandomAccess.Read(handle, buffer.AsSpan(0, Math.Min(remaining, buffer.Length)), offset);
                        if (read == 0) break;
                        offset += read;
                        remaining -= read;
                        total += read;
                    }
                    Volatile.Write(ref _bytes, total);
                }
                if (total == 0) status = "empty";
                else if (total == MaxBytes) status = "limit";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                status = "io-error";
            }
            catch (Exception ex)
            {
                Cancel();
                // A failed read or diagnostic must never escape the ThreadPool callback.
                try { reportFailure?.Invoke(ex); } catch { }
            }
            finally
            {
                Volatile.Write(ref _status, Cancelled ? "cancelled" : Expired ? "budget" : status);
                Volatile.Write(ref _end, Environment.TickCount64);
            }
        }
    }

    private readonly object _gate = new();
    private Job? _running, _pending;
    private bool _workerQueued;

    internal void Enqueue(Job job)
    {
        lock (_gate)
        {
            _running?.Cancel();
            _pending?.Cancel();
            _pending = job;
            if (_workerQueued) return;
            _workerQueued = true;
            ThreadPool.UnsafeQueueUserWorkItem(static owner => owner.Drain(), this, preferLocal: false);
        }
    }

    private void Drain()
    {
        while (true)
        {
            Job job;
            lock (_gate)
            {
                _running = _pending;
                _pending = null;
                if (_running is null)
                {
                    _workerQueued = false;
                    return;
                }
                job = _running;
            }
            job.Read(reportFailure);
        }
    }
}
