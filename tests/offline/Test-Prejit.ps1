# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# Fresh pwsh, no game runtime. The mod under test is always loaded byte for byte.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "PREJIT SHA256=$((Get-FileHash $dll).Hash)"
$refs = foreach ($name in 'Mono.Cecil','Serilog') {
    $path = "$RefDir/$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    $path
}
Add-Type -ReferencedAssemblies ($refs + @(Get-ChildItem "$PSHOME/ref/*.dll" -Name | ForEach-Object {"$PSHOME/ref/$_"})) -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Serilog;
using Serilog.Core;
using Serilog.Events;

public sealed class PrejitChecks : AssemblyLoadContext, ILogEventSink
{
    const string Entry = "DeadCellsMultiplayerMod.ModEntry";
    const string Worker = "DeadCellsMultiplayerMod.SessionPrejit";
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    readonly string host;
    readonly List<string> lines = new();
    readonly List<string> guards = new();
    static readonly List<string> hits = new();
    int checks, probes;
    Type control;
    public PrejitChecks(string dir) : base("prejit-offline") { host = dir; }
    void Check(bool ok, string row)
    {
        if (!ok) throw new Exception("FAIL " + row);
        checks++;
        Console.WriteLine("PASS " + row);
    }

    // Keep interop signatures and beforefieldinit flags. Replace *each existing* initializer with a
    // tripwire in memory before the runtime sees that assembly. This also catches swallowed exceptions.
    public static void Hit(string type) { lock (hits) hits.Add(type); }
    protected override Assembly Load(AssemblyName name)
    {
        string id = name.Name;
        if (id == typeof(PrejitChecks).Assembly.GetName().Name) return typeof(PrejitChecks).Assembly;
        if (id == "Serilog") return typeof(Log).Assembly;
        string path = Path.Combine(host, id + ".dll");
        if (!File.Exists(path)) return null;
        if (!(id == "GameProxy" || id == "HaxeProxy" || id.StartsWith("Hashlink", StringComparison.OrdinalIgnoreCase) ||
              id.StartsWith("ModCore") || id.StartsWith("DCCM") || id == "BytecodeMapping"))
            return LoadFromAssemblyPath(path);
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(host);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location));
        using var m = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver });
        var probe = m.ImportReference(typeof(PrejitChecks).GetMethod(nameof(Hit)));
        string example = null;
        int n = 0;
        foreach (var t in m.GetTypes())
        foreach (var method in t.Methods.Where(x => x.Name == ".cctor"))
        {
            if (!method.HasBody) throw new Exception("Uninstrumented " + method.FullName);
            method.Body = new Mono.Cecil.Cil.MethodBody(method);
            var il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Ldstr, t.FullName);
            il.Emit(OpCodes.Call, probe);
            il.Emit(OpCodes.Ret);
            if (id == "HashlinkSharp" && !t.IsNested && !t.HasGenericParameters && t.Name != "<Module>") example ??= t.FullName;
            n++;
        }
        probes += n;
        guards.Add(id + "=" + n);
        using var stream = new MemoryStream();
        m.Write(stream);
        stream.Position = 0;
        var asm = LoadFromStream(stream);
        if (example != null) control = asm.GetType(example, true);
        return asm;
    }

    // Follow the actual worker, including its type initializers, helper methods and the log sink.
    // Type tokens in the table are metadata. A call, function pointer or field access is different.
    void Scan(ModuleDefinition m)
    {
        var seen = new HashSet<MethodDefinition>();
        int prepares = 0;
        void Walk(MethodDefinition method)
        {
            if (!seen.Add(method)) return;
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Calli) throw new Exception("indirect worker call");
                if (!(ins.Operand is MemberReference member) || member is TypeReference) continue;
                string type = member.DeclaringType.FullName;
                if (type.StartsWith("System."))
                {
                    if (member.Name == "Invoke" || member.Name.StartsWith("RunClassConstructor") ||
                        member.Name == "CreateInstance" || member.Name == "GetValue" || member.Name == "SetValue")
                        throw new Exception("worker execution via " + member);
                    if (member.Name == "PrepareMethod") prepares++;
                    continue;
                }
                if (type == "Serilog.Log" && (member.Name == "Information" || member.Name == "Warning")) continue;
                if (type == Entry && (member.Name == "_net" || member.Name == "s_multiplayerShutdownStarted") &&
                    (ins.OpCode == OpCodes.Ldsflda || ins.OpCode == OpCodes.Ldsfld)) continue;
                if (type != Worker && !type.StartsWith(Worker + "/") && type != "CoopDiagLog" && type != "TwinCells.Diagnostics.FrameLog" &&
                    !(type == "CoopDiagTimers" && member.Name == "LiftMethodOwner") &&
                    type != "DeadCellsMultiplayerMod.Tools.RuntimeHitchWatch" && !(type == Entry && member.Name == "get_ProcessExitStarted"))
                    throw new Exception("worker dependency " + member.FullName);
                if (member is MethodReference call) Walk(call.Resolve());
            }
        }
        var worker = m.GetType(Worker) ?? throw new Exception("missing SessionPrejit in built DLL");
        foreach (var t in m.GetTypes().Where(t => t == worker || t.FullName.StartsWith(Worker + "/")))
            foreach (var method in t.Methods) Walk(method);
        Check(prepares == 1, "worker IL closed over managed helpers and one PrepareMethod site");
        var entry = m.GetType(Entry);
        Instruction[] Body(TypeDefinition t, string name) =>
            t.Methods.Single(x => x.Name == name).Body.Instructions.ToArray();
        var frame = Body(entry, "OnFrameUpdate");
        Check(Calls(frame.First(i => i.Operand is MethodReference), "TwinCells.Platform.ModuleHost", "Frame"), "D-M1-02");
        var after = Body(m.GetType("CoopDiagHooks"), "AfterFrame");
        int session = Array.FindIndex(after, i => Calls(i, "DeadCellsMultiplayerMod.Tools.RuntimeHitchWatch", "Session"));
        int start = Array.FindIndex(after, i => Calls(i, Worker, "Start"));
        Check(session >= 0 && start > session && after.Skip(session).Take(start-session).Any(i =>
            i.OpCode.FlowControl == FlowControl.Cond_Branch && i.Operand is Instruction target && target.Offset > after[start].Offset),
            "start gated on the existing session edge");
        var lazy = Body(entry, "ReceiveGhostCoords");
        Check(lazy.Count(i => Calls(i, Entry, "EnsureClientKingSlot")) == 1, "lazy slot retained");
    }

    static bool Calls(Instruction i, string t, string name) =>
        i.Operand is MethodReference c && c.DeclaringType.FullName == t && c.Name == name;

    void CheckForwarders(ModuleDefinition module, MethodInfo[] entries)
    {
        // Use the exact in-module definitions, including private nested types like AnimPayloadKey.
        var active = entries.Select(e => (MethodDefinition)module.LookupToken(e.MetadataToken)).ToHashSet();
        foreach (var method in active)
        {
            // Straight-line argument setup followed by a single call and return. The parts
            // pass adds a counter call before the actual work in instrumented wrappers.
            var il = method.Body.Instructions;
            if (method.Body.HasExceptionHandlers || il.Count < 2 || il[^1].OpCode != OpCodes.Ret) continue;
            var call = il[^2];
            if ((call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) ||
                call.Operand is not MethodDefinition target) continue;
            if (il.Take(il.Count - 2).Any(i => i.OpCode.FlowControl != FlowControl.Next &&
                !Calls(i, "TwinCells.Platform.PatchCounters", "Hit"))) continue;
            Check(active.Contains(target), $"forwarder {method.DeclaringType.Name}.{method.Name} -> " +
                  $"{target.DeclaringType.Name}.{target.Name} in prepare queue");
        }
    }

    public void Emit(LogEvent e) { lines.Add(e.RenderMessage(CultureInfo.InvariantCulture)); }

    public string Run(string dll, string targets)
    {
        using var module = ModuleDefinition.ReadModule(dll);
        Scan(module);
        var mod = LoadFromAssemblyPath(dll);
        var worker = mod.GetType(Worker,true);
        var entry = mod.GetType(Entry,true);
        var owner = RuntimeHelpers.GetUninitializedObject(mod.GetType("NetNode",true));
        GC.SuppressFinalize(owner);
        var net = entry.GetField("_net",Flags);
        var exiting = entry.GetField("s_multiplayerShutdownStarted",Flags);
        var gate = worker.GetField("Gate",Flags).GetValue(null);
        var thread = worker.GetField("thread",Flags);
        var start = worker.GetMethod("Start",Flags);
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(this).CreateLogger();
        Thread Launch(bool cancel, bool exit)
        {
            // Hold the launch lock until ownership changes. No race against a fast, warm JIT.
            lock (gate)
            {
                net.SetValue(null, owner);
                start.Invoke(null,new[]{owner});
                var child = (Thread)thread.GetValue(null);
                if (child != null) Check(child.IsBackground && child.Priority == ThreadPriority.BelowNormal,
                                         "low priority background thread");
                if (cancel) net.SetValue(null,null);
                if (exit) exiting.SetValue(null,1);
                return child;
            }
        }
        foreach (bool exit in new[]{false,true})
        {
            var stopped = Launch(!exit,exit);
            Check(stopped != null && stopped.Join(3000) && thread.GetValue(null) == null &&
                  (int)worker.GetField("next",Flags).GetValue(null) == 0,
                  exit ? "shutdown cancels before first prepare" : "session retirement cancels before first prepare");
            exiting.SetValue(null,0);
        }
        lines.Clear();
        var run = Launch(false,false);
        Check(run != null && run.Join(30000) && thread.GetValue(null) == null, "worker exits");
        foreach (var line in lines) Console.WriteLine(line);
        Console.WriteLine("Guarded initializers " + string.Join(" ",guards));
        Check(probes > 0 && control != null && hits.Count == 0 &&
              new[]{"ModCore","ModCore.Common","GameProxy","HaxeProxy","HashlinkSharp"}.All(id => guards.Any(g => g.StartsWith(id+"="))),
              "zero interop initializers during worker pass " + string.Join(",",hits));
        var plan = worker.GetNestedType("Plan",Flags);
        // One row per method. The combat rows name whole types, or methods with several overloads.
        var rows = ((Type,string,MethodInfo)[])plan.GetField("Methods",Flags).GetValue(null);
        Check(rows.All(r => r.Item3 != null), "every name is still there, missing=[" + string.Join(", ", rows.Where(r => r.Item3 == null).Select(r => r.Item1.Name + "." + r.Item2)) + "]");
        var detoured = (ValueTuple<Type,string>[])plan.GetField("Detoured",Flags)?.GetValue(null)
            ?? Array.Empty<(Type,string)>();
        var seen = new HashSet<MethodInfo>();
        foreach (var (type,name,method) in rows.Concat(detoured.Select(d => (d.Item1,d.Item2,d.Item1.GetMethod(d.Item2,Flags)))))
            Check(type.Assembly == mod && !type.IsGenericType && method != null && method.GetMethodBody() != null &&
                  !method.IsGenericMethod && !method.ContainsGenericParameters && seen.Add(method),
                  "resolved " + type.Name + "." + name);

        // The rows of the fight have a test of their own that runs them.
        var lobby = ((Type,string)[])plan.GetField("Entries",Flags).GetValue(null);
        CheckForwarders(module, lobby.Select(e => e.Item1.GetMethod(e.Item2,Flags)).ToArray());

        // Use the independent build registry to reject detoured originals and require the
        // actual timing, sleep and arrival-weapon patch bodies, including shared prefixes.
        var hooks = File.ReadLines(targets).Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split('\t')).ToArray();
        var originals = hooks.Select(h => h[2].Split('(')[0]).ToHashSet();
        string Key((Type type,string name) e) => e.type.FullName + "::" + e.name;
        var active = rows.Select(r => Key((r.Item1,r.Item2))).ToHashSet();
        var skipped = detoured.Select(Key).ToHashSet();
        const string king = "DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing::";
        const string mobType = "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization";
        const string mobs = mobType + "::";
        const string animKey = mobType + "+AnimPayloadKey::";
        const string wire = "DeadCellsMultiplayerMod.MobWireBinary::";
        var expected = new[]{Entry+"::EnsureClientKingSlot", "DeadCellsMultiplayerMod.GhostHero::CreateGhostKing",
            king+"init", king+"EnsureRuntimeDependencies", king+"initGfx", king+"ApplyRemoteSkin",
            Entry+"::RecreateClientHead", mobs+"FlushHostDirtyMobQueue", mobs+"TryBuildHostMobDeltaSnapshot"};
        Check(skipped.SetEquals(expected) && skipped.IsSubsetOf(originals), "nine default detours classified as skipped");
        Check(!active.Overlaps(originals), "no Harmony originals in prepare queue");
        foreach (var body in hooks.Where(h => h[3].StartsWith("CoopDiagTimers::") ||
                  h[2].StartsWith(mobs+"TryBuildHostMobDeltaSnapshot(") || h[2].StartsWith(Entry+"::TryApplyRemoteWeaponUpdate("))
                  .Select(h => h[3]).Distinct())
            Check(active.Contains(body), "patch body " + body);
        foreach (var required in new[]{"CoopDiagTimers::Part","CoopDiagTimers::Step",
            king+"IsUnsafePersistedInstance", king+"ResolveLocalHero", king+"CreateDetachedInventory",
            king+"NormalizeBodySkinId", king+"ResolveBodySkinInfo", king+"disposeGfx",
            "DeadCellsMultiplayerMod.Ghost.KingWeaponsManager::init", Entry+"::ApplyArrivalCombat",
            Entry+"::EnsureGhostKingRenderSafe", Entry+"::GuardSingleKingSprite", Entry+"::EnsureSpriteAnimationGroup",
            mobs+"TryDequeuePendingHostDirtyMob", mobs+"TrySendHostStatesBatchAsync", mobs+"TrySendHostMovesBatchAsync",
            mobs+"BuildAnimPayload", mobs+"BuildMobStateTypeSignature", mobs+"GetHostMobSyncPriority",
            wire+"TryBuildMobStatesBinary", wire+"TryBuildMobStatesLine", wire+"TryEncodeStates",
            "NetNode::TryPrepareMobMove", "DeadCellsMultiplayerMod.MobMoveBinary::TryBuildMovesLine"})
            Check(active.Contains(required), "callee " + required);
        foreach (string required in new[]{"ConsumeReviveRequests","PumpElevatorRide","SendElevatorAct","CanPredictElevator",
                                          "GuideElevator","StepElevatorPrediction","TryTriggerBossCinematic",
                                          "UpdateCore","CreateWeaponCandidate","ActivateRemoteWeapon"})
            Check(active.Any(e => e.EndsWith("::" + required)), "includes " + required);
        // Both seats of a strike, its verdict, push, control, kill and death, and an enemy's attack. Test-FirstFight finds what is new.
        const string combat = "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.";
        foreach (string required in new[]{"GuestStrikes::Run","GuestStrikes::Record","GuestStrikes::Drain","GuestStrikes::Settle","GuestStrikes::Bump",
            "GuestStrikes::TakeControl","HostStrikes::Prepare","HostStrikes::Answer","HostStrikes::Push","HostStrikes::Control",
            "MobsSynchronization::SendStrike","MobsSynchronization::ConsumeIncomingMobHits","MobsSynchronization::ApplyIncomingMobHits",
            "MobsSynchronization::ApplyIncomingDamageIntent","MobsSynchronization::SendVerdict","MobsSynchronization::ShowPartnerHit",
            "MobsSynchronization::ApplyBoundMobDeath","MobsSynchronization+KillPending::Strike","MobsSynchronization::TrySendHostMobAttack",
            "MobsSynchronization::ReplayReceivedAttack","AttackPresentation::Begin"})
            Check(active.Contains(combat + required), "fight " + required);
        Check(lobby.Length == 87 && rows.Length > 400, $"{rows.Length} pre-JIT methods, {lobby.Length} of them of the lobby");
        Check(lines.Count == 1 && lines[0].StartsWith($"[CoopDiag] PREJIT prepared={rows.Length} skipped={expected.Length} failed=0 ms="),
              "one full summary excluding detoured originals");
        Check(Launch(false,false) == null && lines.Count == 1, "completed table stays retired across reconnect");
        RuntimeHelpers.RunClassConstructor(control.TypeHandle);
        Check(hits.Contains(control.FullName), "positive interop initializer control " + control.FullName);
        // BuildAnimPayload only forwards to Read. Preparing the entry does not warm its callees.
        var missing = new[]{animKey+"Read", animKey+"Pointer"}.Except(active).ToArray();
        Check(missing.Length == 0, "animation payload bodies, missing=[" + string.Join(", ", missing) + "]");
        return lines[0];
    }
    public int Checks => checks;
}
'@
$test = [PrejitChecks]::new((Resolve-Path $RefDir).Path)
$line = $test.Run($dll, "$root/build/patch-targets.txt")
Add-Type -Path "$root/build/lib/LogGrammar.cs" -CompilerOptions '/nullable:enable'
$errorsFound = $null
$rows = [TwinCells.Build.LogGrammar]::Parse([IO.File]::ReadAllLines("$root/docs/log-grammar.tsv"), [ref]$errorsFound)
$row = $rows | Where-Object Id -eq diag.prejit
$prefix = [TwinCells.Build.LogGrammar]::ChannelText('diag')
if ($errorsFound.Count -or !$row -or $row.Channel -cne 'diag' -or !$line.StartsWith($prefix) -or
    ![TwinCells.Build.LogGrammar]::LineRegex($row,[TwinCells.Build.LogGrammar]::DefaultClasses([string[]]@())).IsMatch($line.Substring($prefix.Length)) -or
    $line -cnotmatch ' ms=\d+\.\d{2}$') { throw "PREJIT grammar mismatch $line" }
Write-Output "PREJIT PASS checks=$($test.Checks+1)"
