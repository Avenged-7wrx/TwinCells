// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using TwinCells.Platform;

public static class CoopSyncFixesWireEpochChecks
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string RunNonce = new('a', 32), Nonce1 = new('b', 32), Nonce2 = new('c', 32);
    private static readonly Type Csf = typeof(CoopSyncFixes);
    private static readonly (string Kind, int Bytes)[] AllocationLines = { ("MOBSTATE2", 635), ("MOBMOVE", 360), ("MOBREG", 4520) };

    private delegate bool StampPrefix(NetNode node, ref string line, ref Task result);
    private delegate bool AddressPrefix(NetNode node, object peer, ref string line, ref Task result);
    private delegate bool OriginalAddressPrefix(NetNode node, object peer, ref string line, ref Task result, MethodBase original);

    private static AddressPrefix BindAddress(string targetName)
    {
        var target = typeof(NetNode).GetMethod(targetName, Instance);
        var body = Csf.GetMethod("AddressWireToPeer", Static);
        if (body.GetParameters()[^1].ParameterType == typeof(MethodBase))
        {
            // The m2-int comparison build supplies Harmony's original method to the shared prefix.
            var original = body.CreateDelegate<OriginalAddressPrefix>();
            return (NetNode node, object peer, ref string line, ref Task result) => original(node, peer, ref line, ref result, target);
        }
        // PERF installs a separate four-argument entry for each transport. Use the same embedded layout and binder.
        using var reader = new StreamReader(Csf.Assembly.GetManifestResourceStream("TwinCells.PatchMethods.tsv"));
        var layout = PatchCounterLayout.Parse(reader.ReadToEnd().Split('\n'));
        var key = layout.Find("19-SyncFixes", "prefix", HookHub.MethodKey(body), HookHub.TargetKey(target));
        if (key == null || key.Sub <= 0) throw new InvalidOperationException("Missing address counter entry for " + targetName);
        var entry = (MethodInfo)typeof(HookHub).GetMethod("CounterEntry", Static).Invoke(null, new object[] { body, key.Sub });
        return entry.CreateDelegate<AddressPrefix>();
    }

    private sealed class Fixture
    {
        private readonly StampPrefix producer = Csf.GetMethod("StampProducedMobLine", Static).CreateDelegate<StampPrefix>();
        private readonly AddressPrefix address;
        private readonly object state;
        private readonly IDictionary peers;
        private readonly NetNode net = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        public readonly object First = new(), Second = new();

        public Fixture(bool steam = false)
        {
            address = BindAddress(steam ? "SendLineToSteamClientSafe" : "SendLineToClientSafe");
            Set(net, "_role", NetRole.Host);
            Set(net, "_sync", new object());
            state = New("WireState");
            AddWeak("WireStates", net, state);
            peers = (IDictionary)state.GetType().GetField("Peers", Instance).GetValue(state);
            SetEpoch(12);
            AddPeer(2, First, Nonce1, true);
            AddPeer(3, Second, Nonce2, false);
        }

        public void SetEpoch(long epoch)
        {
            var host = New("WireAuthority");
            Set(host, "RunNonce", RunNonce);
            Set(host, "Epoch", epoch);
            Set(host, "Generation", 7);
            Set(host, "Floor", 29);
            Set(state, "Host", host);
        }

        public void Open(int id, bool open) => Set(peers[id], "Open", open);

        public string Produce(string line)
        {
            Task result = null;
            if (!producer(net, ref line, ref result)) throw new InvalidOperationException("Fixture production refused");
            return line;
        }

        public bool TryAddress(object peer, ref string line)
        {
            Task result = null;
            return address(net, peer, ref line, ref result);
        }

        public string Deliver(string line, object peer)
        {
            if (!TryAddress(peer, ref line)) throw new InvalidOperationException("Fixture addressing refused");
            return line;
        }

        private void AddPeer(int id, object connection, string nonce, bool open)
        {
            var context = New("JoinContext");
            Set(context, "Nonce", nonce);
            AddWeak("HostConnections", connection, context);
            var peer = New("WirePeer");
            var ticketType = Csf.GetNestedType("WireTicket", BindingFlags.NonPublic);
            var ticket = Activator.CreateInstance(ticketType, RunNonce, 12L, 7, 29, nonce);
            Set(ticket, "Index", (ulong)id);
            Set(ticket, "Transfer", 5L);
            Set(peer, "Ticket", ticket);
            Set(peer, "Connection", connection);
            Set(peer, "Open", open);
            peers.Add(id, peer);
        }

        private static object New(string name) => Activator.CreateInstance(Csf.GetNestedType(name, BindingFlags.NonPublic), true);
        private static void Set(object owner, string name, object value) => owner.GetType().GetField(name, Instance).SetValue(owner, value);
        private static void AddWeak(string name, object key, object value)
        {
            var table = Csf.GetField(name, Static).GetValue(null);
            table.GetType().GetMethod("Add").Invoke(table, new[] { key, value });
        }
    }

    private static string Header(string nonce) => nonce == "-" ? $"MOBEPOCH|{RunNonce},12,7,29,-|"
        : nonce == Nonce1 ? "MOBEPOCH|0000000000000002|" : "MOBEPOCH|0000000000000003|";
    private static bool SameBytes(string actual, string expected) => Encoding.UTF8.GetBytes(actual).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(expected));

    public static List<string> Run()
    {
        var lines = new List<string>();
        void Check(bool ok, string name) => lines.Add((ok ? "PASS " : "FAIL ") + "wire epoch: " + name);

        var f = new Fixture();
        var steam = new Fixture(steam: true);
        foreach (var kind in new[] { "MOBATK", "MOBDIE", "MOBDRAW", "MOBEVENT", "MOBHIT", "MOBMOVE", "MOBREG", "MOBSTATE2" })
        {
            var inner = kind + "|7,12,é\n";
            var produced = f.Produce(inner);
            var delivered = f.Deliver(produced, f.First);
            var steamProduced = steam.Produce(inner);
            var steamDelivered = steam.Deliver(steamProduced, steam.First);
            Check(ReferenceEquals(produced, delivered) && ReferenceEquals(steamProduced, steamDelivered) &&
                SameBytes(delivered, Header(Nonce1) + inner) && SameBytes(steamDelivered, delivered),
                kind + " addressed once on TCP and Steam with protocol 113 bytes");
        }

        const string state = "MOBSTATE2|1,2,3\n";
        var preaddressed = f.Produce(state);
        Check(!f.TryAddress(f.Second, ref preaddressed), "closed peer is still rejected");
        f.Open(3, true);
        Check(SameBytes(f.Deliver(preaddressed, f.Second), Header(Nonce2) + state), "newly opened peer receives the right header during fan-out");
        var broadcast = f.Produce(state);
        Check(SameBytes(broadcast, Header("-") + state), "two open peers retain the internal placeholder");
        Check(SameBytes(f.Deliver(broadcast, f.First), Header(Nonce1) + state), "first multi-peer output uses its own index");
        Check(SameBytes(f.Deliver(broadcast, f.Second), Header(Nonce2) + state), "second multi-peer output uses its own index");
        var noncanonical = "MOBEPOCH|2|" + state;
        Check(!f.TryAddress(f.First, ref noncanonical), "short index rejected even for a known peer");
        var old = $"MOBEPOCH|{RunNonce},12,7,29,{Nonce1}|" + state;
        Check(!f.TryAddress(f.First, ref old), "five-field peer header cannot authorize a 113 send");
        var bad = Header(Nonce1) + "MOBSTATE2|bad\r\n";
        Check(!f.TryAddress(f.First, ref bad), "invalid body is rejected even with the correct header");
        f.Open(2, false);
        f.Open(3, false);
        Check(SameBytes(f.Produce(state), Header("-") + state), "no open peers retain the internal placeholder");
        f.Open(2, true);
        f.SetEpoch(13);
        Check(!f.TryAddress(f.First, ref preaddressed), "stale preaddressed epoch is rejected");

        f = new Fixture();
        const string attack = "MOBATTACK|1,2\n", alias = "MOBATK|1,2\n";
        Check(SameBytes(f.Deliver(f.Produce(attack), f.First), Header(Nonce1) + alias), "produced attack uses the old alias bytes");
        Check(SameBytes(f.Deliver(Header(Nonce1) + attack, f.First), Header(Nonce1) + alias), "matching relay header still normalizes the attack alias");

        foreach (var (kind, bytes) in AllocationLines)
        {
            string payload = MakePayload(kind, bytes);
            f.Open(3, true);  // m2-int's two-stamp flow for the measured destination
            long before = Measure(f, payload);
            f.Open(3, false);
            long after = Measure(f, payload);
            Check(before - after >= 2L * (Header("-").Length + payload.Length),
                $"{kind} stamping allocations before={before} B/line after={after} B/line");
        }
        return lines;
    }

    // Also used in isolated pwsh processes against the m2-int and candidate binaries.
    public static string[] MeasureSinglePeer()
    {
        var f = new Fixture();
        var results = new List<string>();
        foreach (var (kind, bytes) in AllocationLines)
        {
            string payload = MakePayload(kind, bytes);
            string line = f.Deliver(f.Produce(payload), f.First);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)));
            results.Add($"{kind} wireBytes={bytes} SHA256={hash} allocation={Measure(f, payload)} B/line");
        }
        var attack = f.Deliver(f.Produce("MOBATTACK|1,2\n"), f.First);
        results.Add("MOBATTACK SHA256=" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attack))));
        return results.ToArray();
    }

    private static string MakePayload(string kind, int bytes) => kind + "|" + new string('x', bytes - Header(Nonce1).Length - kind.Length - 2) + "\n";

    private static long Measure(Fixture f, string payload)
    {
        for (int i = 0; i < 4096; i++) f.Deliver(f.Produce(payload), f.First);
        long start = GC.GetAllocatedBytesForCurrentThread();
        const int lines = 12000;
        for (int i = 0; i < lines; i++) f.Deliver(f.Produce(payload), f.First);
        return (GC.GetAllocatedBytesForCurrentThread() - start) / lines;
    }
}
