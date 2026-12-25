using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TwinCells.Network;

public static class Extensions113Probe
{
    // The support queries run once per outgoing batch, so they must not allocate.
    public static long Bytes(NetNode net)
    {
        int hits = Ask(net, 2000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        hits += Ask(net, 20000);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (hits == 0) throw new InvalidOperationException("no query matched");
        return bytes;
    }

    private static int Ask(NetNode net, int count)
    {
        int hits = 0;
        for (int i = 0; i < count; i++)
        {
            if (net.PeerSupports(net.IsHost ? 2 : 1, Extension113.Vel1)) hits++;
            if (net.AllPeersSupport(Extension113.Vel1)) hits++;
            if (net.AllPeersSupport(Extension113.Pose60, except: 2)) hits++;
        }
        return hits;
    }

    // Every use of MarkReady in the built mod, whichever module installs it: the constant it passes, then the method.
    // An argument that is not a constant, or a delegate to MarkReady, reports -1 and matches no extension.
    public static string[] ReadyCalls(string path)
    {
        var calls = new List<string>();
        using var module = ModuleDefinition.ReadModule(path);
        foreach (var type in module.GetTypes())
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var step in method.Body.Instructions)
                    if (step.Operand is MethodReference { Name: "MarkReady", DeclaringType.FullName: "TwinCells.Network.Extensions113" })
                        calls.Add(Constant(step) + " " + method.FullName);
            }
        return calls.ToArray();
    }

    private static int Constant(Instruction call)
    {
        if (call.OpCode.Code != Code.Call || call.Previous is not { } load) return -1;
        return load.OpCode.Code switch
        {
            >= Code.Ldc_I4_0 and <= Code.Ldc_I4_8 => load.OpCode.Code - Code.Ldc_I4_0,
            Code.Ldc_I4_S => (sbyte)load.Operand,
            Code.Ldc_I4 => (int)load.Operand,
            _ => -1
        };
    }
}
