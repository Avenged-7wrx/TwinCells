// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using static MenuScene;

public static partial class EndFixChecks
{
    // No listener or socket constructor runs. Substitute the transport boundary only.
    // AcceptLoop, ClientConnection, WELCOME writer, RecvLoop, EOF and retirement are in the DLL.
    sealed class Pipe : NetworkStream
    {
        private Pipe() : base(null!) {}
        internal TaskCompletionSource<int> Eof = null!;
        internal TaskCompletionSource<string> Line = null!;
        internal TaskCompletionSource Closed = null!;
        internal static Pipe Create()
        {
            var p=Blank<Pipe>();
            p.Eof=new(TaskCreationOptions.RunContinuationsAsynchronously);
            p.Line=new(TaskCreationOptions.RunContinuationsAsynchronously);
            p.Closed=new(TaskCreationOptions.RunContinuationsAsynchronously);
            return p;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancel=default) =>
            new(Eof.Task.WaitAsync(cancel));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancel=default)
        {
            Line.TrySetResult(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }
        protected override void Dispose(bool disposing) { Closed.TrySetResult(); Eof.TrySetResult(0); }
    }

    static readonly TcpClient first=Blank<TcpClient>(), second=Blank<TcpClient>();
    static readonly Pipe stream1=Pipe.Create(), stream2=Pipe.Create();
    static int accepts;
    static bool Accept(CancellationToken __0,ref ValueTask<TcpClient> __result)
    {
        __result=++accepts switch
        {
            1=>new(first), 2=>new(second),
            _=>new(new TaskCompletionSource<TcpClient>().Task.WaitAsync(__0))
        };
        return false;
    }
    static bool StreamFor(TcpClient __instance,ref NetworkStream __result)
    {
        __result=ReferenceEquals(__instance,first)?stream1:stream2;
        return false;
    }
    static void AcceptRows()
    {
        Prefix(typeof(TcpListener).GetMethod("AcceptTcpClientAsync",new[]{typeof(CancellationToken)}),nameof(Accept),typeof(EndFixChecks));
        Prefix(typeof(TcpClient).GetMethod("set_NoDelay"),nameof(Skip));
        Prefix(typeof(TcpClient).GetMethod("GetStream"),nameof(StreamFor),typeof(EndFixChecks));
        Prefix(typeof(TcpClient).GetMethod("Close"),nameof(Skip));
        var n=Load(true,100);
        Set(n,"_useSteamTransport",false);
        Set(n,"_listener",Blank<TcpListener>());
        using var cts=new CancellationTokenSource();
        var loop=(Task)Call(typeof(NetNode),"AcceptLoop",n,cts.Token)!;
        try
        {
            Need(stream1.Line.Task.Wait(3000) && stream1.Line.Task.Result.StartsWith("WELCOME"));
            stream1.Eof.TrySetResult(0);
            Need(stream1.Closed.Task.Wait(3000));
            Check(stream2.Line.Task.Wait(1500) && stream2.Line.Task.Result.StartsWith("WELCOME") &&
                n.RestartPending && !loop.IsCompleted, "EOF after WELCOME releases serial accept while host still loading");
        }
        finally
        {
            cts.Cancel();
            stream2.Eof.TrySetResult(0);
            Need(loop.Wait(3000));
        }
    }
}
