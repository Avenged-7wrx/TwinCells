using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

// Reviewer’s parked/failing command pipe, with the account recorded for each actual write.
public sealed class ReliablePipeWriter : StreamWriter
{
    public readonly ConcurrentQueue<string> Writes = new();
    public readonly ManualResetEventSlim Parked = new();
    public readonly ManualResetEventSlim Release = new();

    public ReliablePipeWriter() : base(Stream.Null) { }

    public readonly ConfirmationReader Events = new();
    public sealed class ConfirmationReader : StreamReader
    {
        readonly System.Threading.Channels.Channel<string> events = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public ConfirmationReader() : base(Stream.Null) { }
        public void Accept(string json) => events.Writer.TryWrite(json);
        public override async System.Threading.Tasks.Task<string?> ReadLineAsync() => await events.Reader.ReadAsync();
    }

    public override void WriteLine(string? json)
    {
        using var doc = JsonDocument.Parse(json!);
        var command = doc.RootElement;
        string kind = command.GetProperty("Type").GetString()!;
        ulong peer = command.GetProperty("SteamId").GetUInt64();
        string text = kind == "send" ? Encoding.UTF8.GetString(command.GetProperty("Payload").GetBytesFromBase64()).TrimEnd() : kind;
        if (kind == "confirmWrites")
        {
            Events.Accept(JsonSerializer.Serialize(new { Type = "writesConfirmed", SteamId = peer,
                Payload = command.GetProperty("Payload").GetString(), Success = true }));
        }
        bool fail = peer == 202 && text.EndsWith("|fail-once", StringComparison.Ordinal);
        if (text == "hold" || fail)
        {
            Parked.Set();
            if (!Release.Wait(12000)) throw new TimeoutException("parked offline writer timed out");
        }
        if (fail) throw new IOException("injected reliable pipe failure");
        Writes.Enqueue($"{peer} {text}");
    }
}
