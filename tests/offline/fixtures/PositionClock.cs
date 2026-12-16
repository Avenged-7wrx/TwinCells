using System;
using System.Threading;

public sealed class PositionClock
{
    public long Ticks;
    public Func<long> Read => () => Interlocked.Read(ref Ticks);
}
