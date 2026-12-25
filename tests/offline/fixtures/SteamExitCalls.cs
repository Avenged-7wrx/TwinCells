using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Reads the built mod. Every call of the Steam SDK is followed back to where it starts. On the way there must be the
// guard: the SDK lock together with a look at the "gone" flag. Only the entry of the separate worker process may be
// reached without one, because that process has a Steam client of its own.
public static class SteamExitCalls
{
    const string Entry = "DeadCellsMultiplayerMod.ModEntry", WorkerRoot = "DeadCellsMultiplayerMod.SteamWorkerBootstrap::WorkerEntry";
    static readonly string[] Facades = { "SteamAPI", "SteamNetworking", "SteamMatchmaking", "SteamFriends", "SteamUser", "SteamApps", "SteamUtils",
        "SteamClient", "SteamInput", "SteamUserStats", "SteamNetworkingUtils", "SteamNetworkingMessages", "SteamNetworkingSockets", "SteamRemoteStorage", "SteamScreenshots", "SteamUGC" };
    static readonly List<string> failures = new();

    static void Check(bool ok, string detail)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add(detail);
    }
    static string Name(MethodReference m) => m.DeclaringType.FullName + "::" + m.Name;
    static bool Sdk(MethodReference m) => m.DeclaringType.Namespace == "Steamworks" && Facades.Contains(m.DeclaringType.Name);

    // A lock and the type that holds its flag. The pad worker has a pair of its own.
    sealed record Guard(string Lock, string Owner);
    static readonly Guard Client = new("s_steamCallbackPumpLock", Entry), PadWorker = new("SteamGate", "TwinCells.Platform.DualSenseSdl");

    // "Gone" when the value is true (or not 0), or "alive" when it is true.
    static bool? GoneWhenTrue(Instruction i, Guard guard) => i.Operand switch
    {
        FieldReference { Name: "s_steamGone" } f when f.DeclaringType.FullName == guard.Owner => true,
        FieldReference { Name: "s_steamCallbackShutdown" } when guard == Client => true,
        MethodReference { Name: "get_SteamGone" } when guard == Client => true,
        MethodReference { Name: "get_IsSdkOwner" } when guard == Client => false,
        _ => null
    };
    static bool IsMonitor(Instruction i, params string[] names) =>
        i.Operand is MethodReference { DeclaringType.FullName: "System.Threading.Monitor" } m && names.Contains(m.Name);
    static bool OnLock(Instruction i, Guard guard)
    {
        while (i != null && i.OpCode != OpCodes.Ldsfld) i = i.Previous;
        return i?.Operand is FieldReference f && f.Name == guard.Lock;
    }
    // Whatever gives back a lock counts, so that nobody has to work out which one it was.
    static bool Releases(Instruction i) => IsMonitor(i, "Exit") || i.Operand is MethodReference { Name: "Dispose", DeclaringType.Name: "SteamIoLock" };
    // The two ways on from a value that is tested at once.
    static bool Tested(Instruction i, out Instruction whenTrue, out Instruction whenFalse)
    {
        var branch = i.Next;
        while (branch?.Operand is MethodReference { DeclaringType.FullName: "System.Threading.Volatile", Name: "Read" }) branch = branch.Next;
        whenTrue = whenFalse = null;
        if (branch?.OpCode.Code is Code.Brtrue or Code.Brtrue_S) (whenTrue, whenFalse) = ((Instruction)branch.Operand, branch.Next);
        else if (branch?.OpCode.Code is Code.Brfalse or Code.Brfalse_S) (whenTrue, whenFalse) = (branch.Next, (Instruction)branch.Operand);
        return whenTrue != null;
    }
    static bool Within(Instruction i, Instruction start, Instruction end) => i.Offset >= start.Offset && (end == null || i.Offset < end.Offset);

    // Follows every way through one body. The call must only be reached with the lock still held and after the flag, read
    // under that same hold, has answered "alive".
    static bool GuardedHere(MethodDefinition body, Instruction call, Guard guard = null)
    {
        // A delegate that is only made here can run anywhere.
        if (call.OpCode.FlowControl != FlowControl.Call) return false;
        guard ??= Client;
        const int open = 0, locked = 1, alive = 2;
        var blocks = body.Body.ExceptionHandlers;
        var seen = new HashSet<(Instruction, int)>();
        var next = new Stack<(Instruction At, int State)>();
        void Go(Instruction to, int state) { if (to != null && seen.Add((to, state))) next.Push((to, state)); }
        Go(body.Body.Instructions[0], open);
        while (next.TryPop(out var step))
        {
            var (i, state) = step;
            if (i == call && state != alive) return false;
            foreach (var block in blocks.Where(b => Within(i, b.TryStart, b.TryEnd)))
            {
                Go(block.FilterStart, state);
                Go(block.HandlerStart, state);
            }
            if (IsMonitor(i, "Enter") && OnLock(i, guard) || guard == Client && i.Operand is MethodReference { Name: ".ctor", DeclaringType.Name: "SteamIoLock" })
                state = locked;
            else if (IsMonitor(i, "TryEnter") && OnLock(i, guard) && Tested(i, out var taken, out var busy))
            {
                Go(taken, locked);
                Go(busy, open);
                continue;
            }
            else if (Releases(i)) state = open;
            else if (state == locked && GoneWhenTrue(i, guard) is { } gone && Tested(i, out var yes, out var no))
            {
                Go(gone ? no : yes, alive);
                Go(gone ? yes : no, locked);
                continue;
            }
            switch (i.OpCode.FlowControl)
            {
                case FlowControl.Return: case FlowControl.Throw: break; // endfinally and endfilter too
                case FlowControl.Branch:
                    var target = (Instruction)i.Operand;
                    // Leaving a block runs its finally first.
                    if (i.OpCode.Code is Code.Leave or Code.Leave_S && blocks.Any(b => b.HandlerType == ExceptionHandlerType.Finally &&
                        Within(i, b.TryStart, b.TryEnd) && !Within(target, b.TryStart, b.TryEnd) &&
                        body.Body.Instructions.Any(x => Within(x, b.HandlerStart, b.HandlerEnd) && Releases(x)))) state = open;
                    Go(target, state);
                    break;
                case FlowControl.Cond_Branch:
                    foreach (var way in i.Operand as Instruction[] ?? new[] { (Instruction)i.Operand }) Go(way, state);
                    Go(i.Next, state);
                    break;
                default: Go(i.Next, state); break;
            }
        }
        return seen.Contains((call, alive));
    }

    // The proof that GuardedHere can say no, on the real code of each place: once with the lock given back right before the
    // call, once with nobody looking at the flag.
    static bool Notices(ModuleDefinition mod, MethodDefinition body, Instruction call, Guard guard)
    {
        var edit = body.Body.GetILProcessor();
        var monitor = new TypeReference("System.Threading", "Monitor", mod, mod.TypeSystem.CoreLibrary);
        // The release takes the place of the call, so that a jump to the call meets it too.
        var later = Instruction.Create(call.OpCode, (MethodReference)call.Operand);
        later.Offset = call.Offset;
        edit.InsertAfter(call, later);
        (call.OpCode, call.Operand) = (OpCodes.Call, new MethodReference("Exit", mod.TypeSystem.Void, monitor));
        bool early = GuardedHere(body, later, guard);
        (call.OpCode, call.Operand) = (later.OpCode, later.Operand);
        edit.Remove(later);
        var flags = body.Body.Instructions.Where(i => GoneWhenTrue(i, guard) != null).Select(i => (At: i, i.OpCode, i.Operand)).ToArray();
        foreach (var flag in flags) (flag.At.OpCode, flag.At.Operand) = (OpCodes.Nop, null);
        bool blind = GuardedHere(body, call, guard);
        foreach (var flag in flags) (flag.At.OpCode, flag.At.Operand) = (flag.OpCode, flag.Operand);
        return !early && !blind && GuardedHere(body, call, guard);
    }
    // A lambda or a method group that goes straight into RunSteamNetworkingSerialized.
    static bool Serialized(Instruction ldftn)
    {
        for (var i = ldftn.Next; i != null; i = i.Next)
            if (i.OpCode.FlowControl == FlowControl.Call && i.OpCode != OpCodes.Newobj)
                return i.Operand is MethodReference { Name: "RunSteamNetworkingSerialized" };
            else if (i.OpCode.FlowControl is FlowControl.Return or FlowControl.Throw) return false;
        return false;
    }

    public static int Run(string dll, string workerDll)
    {
        using var mod = ModuleDefinition.ReadModule(dll);
        var bodies = mod.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        MethodDefinition One(string type, string name) => mod.GetType(type)?.Methods.SingleOrDefault(m => m.Name == name);

        // The hook and the two serialized entries themselves.
        var install = bodies.Where(m => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "add_shutdown", DeclaringType.FullName: "dc.steam.Hook__Api" })).ToArray();
        var handler = install.Length == 1 ? install[0].Body.Instructions.Where(i => i.OpCode == OpCodes.Ldftn && i.Operand is MethodReference { Parameters.Count: 1 } m &&
            m.Parameters[0].ParameterType.FullName == "dc.steam.Hook__Api/orig_shutdown").Select(i => Name((MethodReference)i.Operand)).SingleOrDefault() : null;
        Check(install.Length == 1 && install[0].Name.EndsWith("OnAdvancedModuleInitializing") && handler != null,
            $"steam.Api.shutdown is hooked once, with the other game hooks (by {string.Join(",", install.Select(Name))}, handler {handler ?? "none"})");
        var gates = bodies.Where(m => m.DeclaringType.FullName == Entry && m.Name == "RunSteamNetworkingSerialized").ToArray();
        foreach (var gate in gates)
        {
            var run = gate.Body.Instructions.SingleOrDefault(i => i.Operand is MethodReference { Name: "Invoke" });
            Check(run != null && GuardedHere(gate, run) && Notices(mod, gate, run, Client), $"RunSteamNetworkingSerialized({gate.Parameters[0].ParameterType.Name}) looks at the flag and runs the action under one hold of the lock");
        }
        Check(gates.Length == 2, "both overloads were read");
        var owner = One("DeadCellsMultiplayerMod.SteamP2PInProcessBridge", "get_IsSdkOwner");
        Check(owner.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "get_SteamGone" } or FieldReference { Name: "s_steamGone" }), "IsSdkOwner is false once the SDK is gone");
        var pad = mod.GetType(PadWorker.Owner).Methods.Single(m => m.Name.EndsWith("get_SteamOwnsPlayStation"));
        var asks = pad.Body.Instructions.Where(i => i.Operand is MethodReference { Name: "Invoke" }).ToArray();
        Check(asks.Length == 3 && asks.All(i => GuardedHere(pad, i, PadWorker) && Notices(mod, pad, i, PadWorker)),
            $"Steam Input is asked under the pad's lock and flag ({asks.Count(i => GuardedHere(pad, i, PadWorker))} of {asks.Length} calls)");
        Check(!mod.ModuleReferences.Any(r => r.Name.Contains("steam", StringComparison.OrdinalIgnoreCase)), "the mod imports no Steam library by itself");

        // Who calls whom. A delegate counts as a call at the place where it is made, and an async body as its method.
        var callers = new Dictionary<string, List<(MethodDefinition From, Instruction At, bool Guarded)>>();
        void Edge(string to, MethodDefinition from, Instruction at, bool guarded)
        {
            if (!callers.TryGetValue(to, out var list)) callers.Add(to, list = new());
            list.Add((from, at, guarded));
        }
        foreach (var body in bodies)
        {
            foreach (var i in body.Body.Instructions)
                if (i.Operand is MethodReference m && m.DeclaringType.Scope == mod)
                    Edge(m.Resolve()?.FullName ?? m.FullName, body, i, (i.OpCode == OpCodes.Ldftn || i.OpCode == OpCodes.Ldvirtftn) && Serialized(i));
            if (body.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name is "AsyncStateMachineAttribute" or "IteratorStateMachineAttribute") is { } state)
                foreach (var step in ((TypeReference)state.ConstructorArguments[0].Value).Resolve().Methods.Where(m => m.Name == "MoveNext"))
                    Edge(step.FullName, body, body.Body.Instructions[0], false);
        }

        var open = new SortedSet<string>(StringComparer.Ordinal);
        int sites = 0, inGame = 0, direct = 0, unnoticed = 0;
        foreach (var body in bodies)
        foreach (var call in body.Body.Instructions.Where(i => i.Operand is MethodReference m && Sdk(m)).ToArray())
        {
            sites++;
            // RunSteamNetworkingSerialized(SteamFriends.ClearRichPresence)
            if (call.OpCode == OpCodes.Ldftn && Serialized(call)) { inGame++; continue; }
            if (GuardedHere(body, call))
            {
                inGame++;
                direct++;
                if (!Notices(mod, body, call, Client)) unnoticed++;
                continue;
            }
            var seen = new HashSet<string> { body.FullName };
            var next = new Queue<(MethodDefinition At, string Path)>();
            next.Enqueue((body, Name(body).Split('.')[^1]));
            bool elsewhere = false;
            while (next.TryDequeue(out var step))
            {
                if (!callers.TryGetValue(step.At.FullName, out var from))
                {
                    if (Name(step.At) == WorkerRoot) { elsewhere = true; continue; }
                    // The nearest start is enough for the report.
                    open.Add($"{Name((MethodReference)call.Operand)[11..]} in {string.Join(" < ", step.Path.Split(" < ").Take(5))}");
                    break;
                }
                foreach (var (caller, place, serialized) in from)
                    if (!serialized && !GuardedHere(caller, place) && seen.Add(caller.FullName))
                        next.Enqueue((caller, step.Path + " < " + Name(caller).Split('.')[^1]));
            }
            if (!elsewhere) inGame++;
        }
        Console.WriteLine($"SDK call sites={sites}, reached by the worker process={sites - inGame}, only by the game={inGame}");
        foreach (var path in open) Console.WriteLine("  open: " + path);
        Check(sites > 100 && inGame > 15 && open.Count == 0, $"every SDK call of the game process is behind the guard ({open.Count} are not)");
        Check(direct > 5 && unnoticed == 0, $"the check notices an early release and an unread flag at each of the {direct} places that hold the lock themselves");
        // A quit that the game still refuses must not end the session, so nothing earlier may start the teardown.
        var starts = callers.Where(c => c.Key.Contains(Entry + "::ShutdownMultiplayerForProcessExit(")).SelectMany(c => c.Value).Select(c => c.From.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check(starts.SequenceEqual(new[] { "Hook__Api_shutdown", "OnSteamProcessExit" }), $"only the Steam shutdown and the process exit end the session for good ({string.Join(",", starts)})");
        // The invite runtime lives in the worker assembly and also runs in the game, on the game thread only. ActiveAppId is
        // its first SDK call on each way, and it answers 0 once the SDK is gone.
        using var worker = ModuleDefinition.ReadModule(workerDll);
        var runtime = worker.GetType("CoopSteamPresenceProposal.SteamInviteRuntime");
        var app = runtime.Methods.Single(m => m.Name == "ActiveAppId").Body.Instructions;
        int flag = app.ToList().FindIndex(i => i.Operand is "s_steamGone");
        Check(flag >= 0 && flag < app.ToList().FindIndex(i => i.Operand is MethodReference m && Sdk(m)) && mod.GetType(Entry).Fields.Any(f => f.Name == "s_steamGone"),
            "the invite runtime reads the flag before its first SDK call");
        var own = worker.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference r && Sdk(r))).Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        // LeaveFailedLobby, the three Checked setters and SetupPrefix run inside TryCreateLobbyForP2PHost, CheckedInviteDialog
        // inside TryOpenInviteOverlay: both hold the lock. WorkerCommandPrefix belongs to the worker process.
        Check(own.SequenceEqual(new[] { "<CheckedData>b__0", "<CheckedJoinable>b__0", "<CheckedType>b__0", "ActiveAppId", "CheckedInviteDialog", "LeaveFailedLobby", "WorkerCommandPrefix" }),
            $"the invite runtime has no other SDK call ({string.Join(",", own)})");

        // The handlers of the process exit are still there.
        foreach (var (type, name, target) in new[] { (Entry, "EnsureSteamProcessExitHook", "OnSteamProcessExit"), ("TwinCells.Pairs.PairNativeIO", "Select", "ProcessClosing"),
            ("DeadCellsMultiplayerMod.LobbySession/PartnerExit", "Advance", "DrainExitWrite") })
        {
            var code = One(type, name).Body.Instructions;
            Check(code.Any(i => i.Operand is MethodReference { Name: "add_ProcessExit" }) && code.Any(i => i.OpCode == OpCodes.Ldftn && ((MethodReference)i.Operand).Name == target),
                $"{target} is subscribed to ProcessExit");
        }
        Console.WriteLine($"static: {(failures.Count == 0 ? "PASS" : "FAIL " + failures.Count)}");
        return failures.Count;
    }
}
