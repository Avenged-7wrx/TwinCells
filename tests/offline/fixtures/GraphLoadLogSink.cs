using System.Threading;
using Serilog.Core;
using Serilog.Events;

public sealed class GraphLoadLogSink(object graphLock) : ILogEventSink
{
    public int DuplicateLogs { get; private set; }
    public int UnderGraphLock { get; private set; }

    public void Emit(LogEvent entry)
    {
        if (!entry.MessageTemplate.Text.StartsWith("[NetMod] Ignored ", System.StringComparison.Ordinal))
            return;
        DuplicateLogs++;
        if (Monitor.IsEntered(graphLock))
            UnderGraphLock++;
    }
}
