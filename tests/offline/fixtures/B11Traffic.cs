using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Steamworks;

public static partial class SteamLifecycleProbe
{
    // No SDK, socket or process. Use the existing managed Steam replacements,
    // production writer/reader and a fresh set of counters for each boundary.
    public static void Traffic(object client, object host, object first, object second)
    {
        var assembly = host.GetType().Assembly;
        var stats = assembly.GetType("DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics", true)!;
        var fields = new[] { "_sentLines", "_sentBytes", "_receivedLines", "_receivedBytes", "_sentPackets" }
            .Select(name => stats.GetField(name, Static)!).ToArray();
        int failed = 0;
        void Reset()
        {
            foreach (var f in fields) f.SetValue(null, 0L);
            stats.GetField("_lastFlushTicks", Static)!.SetValue(null, Stopwatch.GetTimestamp());
        }
        void Expect(string name, params long[] expected)
        {
            var actual = fields.Select(f => (long)f.GetValue(null)!).ToArray();
            bool ok = expected.SequenceEqual(actual);
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} NET-08 {name} sent/received lines,bytes,sent packets={string.Join(",", actual)} expected={string.Join(",", expected)}");
            if (!ok) failed++;
        }
        const string text = "USER|2|ёж\nPING\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        Reset();
        var stream = TcpFixtureStream.Create();
        using var gate = new SemaphoreSlim(1,1);
        bool Write(string line, long generation=0) =>
            ((Task<bool>)Call(client, "WriteTcpLine", stream, gate, line, null, generation, true, null, null)!)
                .GetAwaiter().GetResult();
        gate.Wait();
        Check(Write(text), "busy realtime write was not discarded");
        gate.Release();
        Check(Write("MOBDIE|old", -1) && stream.Writes==0, "retired generation reached the stream");
        stream.Fail=true;
        Check(!Write(text), "failed write reported success");
        stream.Fail=false;
        Check(Write(text) && stream.LastLine==text.TrimEnd(), "wrong TCP payload");
        using (var input=new MemoryStream(bytes))
            ((Task)Call(client,"ReadIncomingLinesLoop",input,1,null,CancellationToken.None)!).GetAwaiter().GetResult();
        Expect("TCP UTF8 batch, busy, retired, failed", 2,bytes.Length,2,bytes.Length,1);

        Reset();
        var native=Native4(host);
        Register(host,first);
        Register(host,second);
        int calls=0;
        sdkSend=(_,_,_) => Interlocked.Increment(ref calls)>1; // one reliable retry
        ((Task)Call(host,"BroadcastLineSafe",text)!).GetAwaiter().GetResult();
        // A tracked write behind the fan-out proves both have reached the SDK.
        bool SendTracked(EP2PSend mode) =>
            ((Task<bool>)Call(native,"SendTrackedAsync",202UL,mode,1,bytes)!)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check(SendTracked(EP2PSend.k_EP2PSendReliable) && calls==4,"Steam broadcast or retry");
        sdkSend=(_,_,_) => false;
        Check(!SendTracked(EP2PSend.k_EP2PSendUnreliable),"SDK rejected write");
        Set(native,"_receiveBuffer",new byte[65536]);
        incomingControl=bytes;
        Check((bool)Call(native,"TryReadPacket",new object?[]{null})!,"missing Steam input");
        Expect("Steam two recipients, retry, tracked, rejected",6,3*bytes.Length,2,bytes.Length,3);

        Reset();
        var bridge=EmptyBridge(host,"SteamP2PWorkerBridge");
        using var events=new Events();
        Set(bridge,"_commandSync",new object());
        Set(bridge,"_warnings",new System.Collections.Concurrent.ConcurrentQueue<string>());
        Set(bridge,"_eventReader",events);
        var packet=assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerPacket")!;
        var channel=typeof(Channel).GetMethods().Single(m=>m.Name=="CreateUnbounded" && m.GetParameters().Length==0);
        Set(bridge,"_packets",channel.MakeGenericMethod(packet).Invoke(null,null)!);
        var reader=(Task)Call(bridge,"EventReaderLoop",CancellationToken.None)!;
        var worker=assembly.GetType("DeadCellsMultiplayerMod.SteamP2PWorker")!;
        var ordered=worker.GetMethod("HandleOrderedCommand",Static)!;
        var command=assembly.GetType("DeadCellsMultiplayerMod.WorkerCommand")!;
        var failures=new HashSet<ulong>();
        void Process(string type)
        {
            var cmd=JsonSerializer.Deserialize(JsonSerializer.Serialize(new {
                Type=type, SteamId=202UL, Channel=1, SendType="k_EP2PSendReliable",
                Payload=Convert.ToBase64String(bytes) }), command)!;
            using var memory=new MemoryStream();
            using var output=new StreamWriter(memory,new UTF8Encoding(false),leaveOpen:true);
            ordered.Invoke(null,new object[]{cmd,output,"host",0UL,0UL,true,failures});
            output.Flush();
            foreach (var line in Encoding.UTF8.GetString(memory.ToArray()).Split('\n',StringSplitOptions.RemoveEmptyEntries))
                if (!string.IsNullOrWhiteSpace(line)) events.Deliver(line);
        }
        try
        {
            calls=0;
            sdkSend=(_,_,_)=>++calls>1;
            Process("send");
            Check(calls==2,"worker retry missing");
            new HarmonyLib.Harmony("TwinCells.Offline.Traffic").Patch(
                typeof(SteamNetworking).GetMethod("AcceptP2PSessionWithUser",Static)!,
                prefix:new HarmonyLib.HarmonyMethod(typeof(SteamLifecycleProbe),nameof(Skip)));
            incomingControl=bytes;
            using var packets=new StreamWriter(Stream.Null);
            Check((bool)worker.GetMethod("DrainIncomingPackets",Static)!.Invoke(null,
                new object[]{packets,new byte[65536],false})!,"missing worker input");
            Expect("worker before receipt",0,0,0,0,0);
            Process("confirmWrites");
            sdkSend=(_,_,_)=>false;
            Process("send");
            Process("confirmWrites");
            Expect("worker accepted once, rejected retries and empty receipt",2,bytes.Length,2,bytes.Length,1);
        }
        finally
        {
            Set(bridge,"_disposed",true);
            events.Lines.Writer.TryComplete();
            reader.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        Check(failed==0,$"NET-08 mismatched boundaries={failed}");
    }
}
