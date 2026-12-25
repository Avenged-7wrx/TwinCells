// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace TwinCells.Tests.Offline;

internal sealed class CounterAllocationFixture
{
    private const string RunId = "00000000000000000000000000000001";
    private const string PeerId = "00000000000000000000000000000002";
    private const string WireLine = "MOBEPOCH|0000000000000007|MOBMOVE|1,4,5,1,1,,0,0,0\n";
    private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private readonly ParameterInfo[] _parameters;
    private readonly object?[] _args;
    private readonly object? _receiver;
    private readonly object? _result;

    public bool UseOriginal { get; }
    public object?[] TargetArgs { get; }

    public CounterAllocationFixture(Assembly mod, MethodBase target, string patch)
    {
        _parameters = target.GetParameters();
        _args = new object?[_parameters.Length];
        // Keep original bodies for the reviewed managed calls and null-guarded queries.
        // Other originals are replaced during the test so their native or transport code cannot run.
        UseOriginal = (target.DeclaringType?.FullName, target.Name) switch
        {
            ("NetNode", "BuildHelloLine" or "BuildWelcomeLine" or "IsDroppableTcpRealtimeLine" or "IsRealtimeSteamLine" or "ResolveSteamSendType") => true,
            ("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", "IsBossMob" or "IsBossEncounterCombatant") => true,
            ("DeadCellsMultiplayerMod.Interaction.InteractionSync", "TryApplyElevatorRemoteActivation" or "TryApplyElevatorRemoteState") => true,
            _ => false
        };

        if (patch.StartsWith("Advertise", StringComparison.Ordinal))
        {
            var fixes = mod.GetType("CoopSyncFixes", true)!;
            // Exercise the allocating string path in each advertisement. Only these managed flags are set.
            foreach (string field in new[] { "CineModuleInitialized", "ElevatorModuleInitialized", "ElevatorRideInitialized" })
                SetField(fixes, null, field, true);
            _result = target.Invoke(null, null);
        }
        else if (patch == "ClassifyWireInner")
        {
            _args[0] = WireLine;
        }
        else if (patch is "AddressWireToPeer" or "RetireWirePeer" or "StampConnectionId")
        {
            _receiver = MakePeer(mod, target.DeclaringType!, _parameters[0].ParameterType,
                address: patch == "AddressWireToPeer", out var connection);
            _args[0] = connection;
            if (_args.Length > 1)
                _args[1] = patch == "StampConnectionId" ? "ID|2\n" : WireLine;
        }
        TargetArgs = target.IsStatic ? _args : new[] { _receiver }.Concat(_args).ToArray();
    }

    public object?[] PatchArgs(MethodInfo entry) => entry.GetParameters().Select(p => p.Name switch
    {
        "__instance" => _receiver,
        "__result" => _result,
        "__state" or "__originalMethod" or "__exception" => null,
        "__0" => _args[0],
        _ => _args[Array.FindIndex(_parameters, a => a.Name == p.Name)]
    }).ToArray();

    private static object MakePeer(Assembly mod, Type netType, Type connectionType, bool address, out object connection)
    {
        // Managed stand-ins with no constructor, sockets or Steam bridge. The real patch reads these fields.
        object net = RuntimeHelpers.GetUninitializedObject(netType);
        SetField(netType, net, "_role", Enum.Parse(mod.GetType("NetRole", true)!, "Host"));
        SetField(netType, net, "_sync", new object());
        connection = RuntimeHelpers.GetUninitializedObject(connectionType);

        var fixes = mod.GetType("CoopSyncFixes", true)!;
        object New(string nested) => Activator.CreateInstance(fixes.GetNestedType(nested, BindingFlags.NonPublic)!, nonPublic: true)!;
        void Add(string field, object key, object value)
        {
            object table = fixes.GetField(field, Fields)!.GetValue(null)!;
            table.GetType().GetMethod("Add")!.Invoke(table, new[] { key, value });
        }

        object context = New("JoinContext");
        SetField(context.GetType(), context, "Nonce", PeerId);
        Add("HostConnections", connection, context);

        object state = New("WireState");
        Add("WireStates", net, state);
        if (address)
        {
            object host = New("WireAuthority");
            SetField(host.GetType(), host, "RunNonce", RunId);
            SetField(host.GetType(), host, "Epoch", 1L);
            SetField(host.GetType(), host, "Generation", 1);
            SetField(host.GetType(), host, "Floor", 1);
            SetField(state.GetType(), state, "Host", host);
            object peer = New("WirePeer");
            var ticket = host.GetType().GetMethod("Ticket")!.Invoke(host, new[] { PeerId });
            SetField(ticket!.GetType(), ticket, "Index", 7UL);
            SetField(ticket.GetType(), ticket, "Transfer", 5L);
            SetField(peer.GetType(), peer, "Connection", connection);
            SetField(peer.GetType(), peer, "Ticket", ticket);
            SetField(peer.GetType(), peer, "Open", true);
            ((IDictionary)state.GetType().GetField("Peers", Fields)!.GetValue(state)!).Add(2, peer);
        }
        return net;
    }

    private static void SetField(Type type, object? instance, string field, object? value) =>
        type.GetField(field, Fields)!.SetValue(instance, value);
}
