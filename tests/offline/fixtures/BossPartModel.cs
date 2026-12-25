using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.pr;
using Entity = dc.Entity;

// Explicit-state exploration of all individual records for two owners and five independently scheduled
// local/network events. A fresh detached receiver executes each outgoing edge from a
// shortest representative prefix. The oracle is a separate host ID -> (owner,HP) map.
public static partial class BossReplicaOwnerChecks
{
    static readonly Dictionary<Mob, (int Id, Entity Owner)> factoryStamp = new();
    static readonly List<Mob> physicalDeaths = new();
    public static void ModelSpawn(NetNode.MobRegistryEntry __1, BeholderTtcl? __result)
    {
        if (__result != null)
            factoryStamp.Add(__result, (__1.NetId, __result.bldr));
    }

    static bool modelRunning;
    static long wrongRecipients, modelFailures, prefixChecks;
    static readonly string[] modelModes =
    {
        "wave",
        "late-owner",
        "body-replacement",
        "join-gap",
        "reconnect",
        "PT3R",
        "level-return"
    };
    sealed class PartWorld
    {
        readonly string scenario;
        readonly bool giant;
        readonly Type? managerClass;
        readonly List<Mob> managerShells = new();
        readonly int width;
        readonly int[] consumed =
        {
            0,
            0
        }; // per-owner bitsets; row order is unconstrained
        readonly Dictionary<(int Side, int Slot), NetNode.MobRegistryEntry> sentRows = new();
        readonly Dictionary<int, NetNode.MobRegistryEntry> issued = new();
        readonly Entity[] bodies = new Entity[2];
        readonly bool[] ready =
        {
            true,
            true
        };
        readonly Dictionary<int, (NetNode.MobRegistryEntry Row, int Hp, int Owner)> host = new();
        readonly HashSet<int> terminal = new();
        readonly Dictionary<int, Mob> physical = new();
        readonly Dictionary<Mob, int> label = new();
        readonly List<Mob> discarded = new();
        int flags, offset, callbacks;
        bool owedGiant;
        int verifiedCallbacks;
        int expectedTerminal = -1;
        HashSet<int> allowedWaveDeaths = new();
        bool Was(int bit) => (flags & (1 << bit)) != 0;
        int Index(int side, int slot) => 400 + side * 16 + slot + offset;
        Type KindAt(int slot) => managerClass == typeof(AmazonManager) ? slot switch
        {
            0 => typeof(AmazonBrutal),
            1 => typeof(AmazonSurvival),
            _ => typeof(AmazonTactic)} : managerClass == typeof(DookuManager) ? (slot == 0 ? typeof(Dooku) : typeof(DookuBeast)) : !giant ? Tt : slot switch
        {
            0 or 1 => typeof(Hand),
            2 => typeof(Eye),
            _ => typeof(SecondaryHand)};
        NetNode.MobRegistryEntry Record(int side, int slot)
        {
            var k = KindAt(slot);
            if (managerClass != null)
                return HostEntry(Index(side, slot), k, Sig(k))with
                {
                    BossOwner = ~(((long)(side + 3) << 32) | (managerClass == typeof(AmazonManager) ? 0U : 5U))
                };
            return HostEntry(Index(side, slot), k, Sig(k))with
            {
                BossOwner = 80 + side,
                BossSlot = giant ? (k == typeof(Eye) ? 0 : slot is 1 or 4 ? 2 : 1) : 1,
                HurtParent = giant ? 0 : 12.5
            };
        }

        void Body(int side)
        {
            if (managerClass != null)
            {
                Entity manager = managerClass == typeof(AmazonManager) ? Actor<AmazonManager>() : Actor<DookuManager>();
                manager.__uid = ++nextFixtureUid;
                manager.cx = side + 3;
                manager.cy = managerClass == typeof(AmazonManager) ? 130 + side : 5;
                manager.initDone = ready[side];
                bodies[side] = manager;
                Bucket(managerClass == typeof(AmazonManager) ? LighthouseClass : DraculaClass, bodies.Where(b => b != null && ReferenceEquals(b._level, level) && !b.destroyed).ToArray());
                return;
            }

            Mob body = giant ? Actor<Giant>() : Actor<Beholder>();
            body.__uid = ++nextFixtureUid;
            bodies[side] = body;
            body.initDone = ready[side];
            AuthorizeBody(body, 80 + side);
            if (body is Giant g)
                GiantShells(g, Enumerable.Range(0, width).Select(KindAt).ToArray());
        }

        public PartWorld(string scenario, bool giant, int width, Type? managerClass = null)
        {
            this.scenario = scenario;
            this.giant = giant;
            this.width = width;
            this.managerClass = managerClass;
            BeginMode("existing client");
            factoryStamp.Clear();
            physicalDeaths.Clear();
            if (scenario == "late-owner")
                ready[0] = false;
            Body(0);
            Body(1);
        }

        void Wrong(string why)
        {
            wrongRecipients++;
            throw new Exception("wrong physical recipient: " + why);
        }

        void Verify()
        {
            prefixChecks++;
            for (int i = verifiedCallbacks; i < physicalDeaths.Count; i++)
            {
                var recipient = physicalDeaths[i];
                if (label.TryGetValue(recipient, out int previous))
                {
                    if (previous != expectedTerminal && !allowedWaveDeaths.Contains(previous))
                        Wrong("callback on another physical host ID " + previous);
                }
                else if (owedGiant && giant && Linked(recipient, bodies[0]) && recipient is Hand { right: false } && !Active(recipient))
                {
                    // Must be a fresh callback actor. Even the hidden constructor slots of this body remain untouched.
                    if (((Giant)bodies[0]).leftHand == recipient)
                        Wrong("delayed death consumed constructor slot");
                    owedGiant = false;
                    callbacks++;
                }
                else
                    Wrong("callback without an admitted host birth");
            }

            verifiedCallbacks = physicalDeaths.Count;
            expectedTerminal = -1;
            allowedWaveDeaths.Clear();
            if (owedGiant && ready[0])
                throw new Exception("missing owed Giant callback");
            var live = new HashSet<Mob>();
            foreach (var(id, entry)in host)
            {
                if (terminal.Contains(id) || !ready[entry.Owner])
                    continue;
                var m = ById(id);
                Require(m != null && !m.destroyed && !m.onDieDone, "missing live part " + id);
                if (!Linked(m!, bodies[entry.Owner]) || !live.Add(m!) || (label.TryGetValue(m!, out int other) && other != id))
                    Wrong("bijection " + id);
                if (physical.TryGetValue(id, out var before) && m != before)
                    Wrong("unsolicited physical replacement " + id);
                if (m is BeholderTtcl t && (!factoryStamp.TryGetValue(t, out var f) || f.Id != id || f.Owner != bodies[entry.Owner]))
                    Wrong("factory argument " + id);
                if (m is HandBase hand && hand.right != (entry.Row.BossSlot == 2))
                    Wrong("side " + id);
                if (m!.life != entry.Hp || m.isOutOfGame || (m is HandBase or Eye && !m.visible))
                    throw new Exception($"wrong HP/presence {id} expected={entry.Hp} got={m.life} outOfGame={m.isOutOfGame} visible={m.visible} uid={m.__uid} address={m.HashlinkPointer}");
                if (managerClass != null && m.GetType() != KindAt((id - 400 - entry.Owner * 16) % 100))
                    Wrong("manager slot class");
                physical[id] = m;
                label[m] = id;
            }

            foreach (var pair in factoryStamp)
                if (!pair.Key.destroyed && !pair.Key.onDieDone && !live.Contains(pair.Key))
                    Wrong("visible unowned tentacle");
            foreach (var body in bodies.OfType<Giant>())
            {
                if (body.hands != null)
                    for (int i = 0; i < body.hands.length; i++)
                        if (body.hands.getDyn(i)is Mob m && Active(m) && !live.Contains(m))
                            Wrong("unpublished hand");
                if (body.eye is { } eye && Active(eye) && !live.Contains(eye))
                    Wrong("unpublished eye");
            }

            foreach (var m in managerShells)
                if (Active(m) && !live.Contains(m))
                    Wrong("unpublished manager shell");
            Require(discarded.All(m => m.destroyed || m.onDieDone), "retired part survived boundary");
        }

        void Publish(int side, int slot)
        {
            consumed[side] |= 1 << slot;
            var row = Record(side, slot);
            sentRows[(side, slot)] = row;
            issued[row.NetId] = row;
            int hp = 37 + side * 23 + slot;
            RegistryBatch(row);
            Snap(row.NetId, row.Type, hp);
            if (!terminal.Contains(row.NetId))
                host[row.NetId] = (row, hp, side);
        }

        void Kill(int id)
        {
            // Terminal before the row is legitimate. In particular it must never be
            // assigned to a later constructor native just because its arguments coincide.
            var e = Record(0, 0);
            issued[id] = e;
            var m = physical.GetValueOrDefault(id);
            int n = physicalDeaths.Count;
            expectedTerminal = id;
            if (giant && !ready[0] && m == null && host.ContainsKey(id))
                owedGiant = true;
            Die(id, e.Type);
            Die(id, e.Type);
            if (!terminal.Add(id))
            {
                if (physicalDeaths.Count != n)
                    Wrong("duplicate terminal");
                return;
            }

            if (m != null && ready[0])
            {
                if (physicalDeaths.Count != n + 1 || physicalDeaths[n] != m)
                    Wrong("MOBDIE " + id);
                callbacks++;
            }
            else if (physicalDeaths.Count != n)
                Wrong("terminal reached unrelated native");
        }

        void Resend()
        {
            for (int side = 1; side >= 0; side--)
                for (int slot = width - 1; slot >= 0; slot--)
                {
                    if ((consumed[side] & (1 << slot)) == 0)
                        continue;
                    var r = sentRows[(side, slot)];
                    if ((scenario == "PT3R" || scenario == "level-return") && Was(1) && r.NetId != Index(side, slot))
                    {
                        Require(!OldEnvelopeAdmitted(r), "old ticket admitted on repeat");
                        continue;
                    }

                    RegistryBatch(r);
                    RegistryBatch(r);
                    RegistryBatch(r);
                    if (host.TryGetValue(r.NetId, out var e) && !terminal.Contains(r.NetId))
                        HDelta(r, e.Hp);
                    else
                    {
                        Snap(r.NetId, r.Type, 97);
                        Die(r.NetId, r.Type);
                    }
                }
        }

        bool OldEnvelopeAdmitted(NetNode.MobRegistryEntry r)
        {
            string run = new Guid(1, 0, 0, new byte[8]).ToString("N");
            var peers = Field(Fixes, "ClientConnections").GetValue(null)!;
            var context = Method(peers.GetType(), "GetOrCreateValue").Invoke(peers, new[] { net })!;
            var conn = (string)Field(context.GetType(), "Nonce").GetValue(context)!;
            object Ticket(int epoch)
            {
                var ticket = Activator.CreateInstance(Fixes.GetNestedType("WireTicket", Any)!, Any, null, new object[] { run, (long)epoch, Generation, 1, conn }, null)!;
                WriteValue(ticket, "Index", (ulong)epoch);
                WriteValue(ticket, "Transfer", (long)epoch);
                return ticket;
            }
            var state = NewJoinType("WireState");
            var authority = NewJoinType("WireAuthority");
            WriteValue(authority, "RunNonce", run);
            WriteValue(authority, "Epoch", 2L);
            WriteValue(authority, "Generation", Generation);
            WriteValue(authority, "Floor", 1);
            WriteValue(state, "Expected", authority);
            WriteValue(net, "_clientBaselineReceived", 1);
            WriteValue(state, "ClientTicket", Ticket(2));
            WriteValue(state, "ClientOpen", true);
            InsertContext("WireStates", state);
            var codec = Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec", true)!;
            string body = (string)Method(codec, "BuildMobRegistryLine").Invoke(null, new object[] { Generation, new[] { r } })!;
            object? [] args =
            {
                net,
                Fix("EncodeWire", Ticket(1), body.TrimEnd()),
                null,
                null,
                false,
                null
            };
            try
            {
                // A handled frame returns false for accepted and refused input alike.
                var counter = Field(Fixes, "WireRejected");
                long before = (long)counter.GetValue(null)!;
                bool passthrough = (bool)Method(Fixes, "ValidateWireReceive").Invoke(null, args)!;
                return passthrough || (long)counter.GetValue(null)! != before + 1;
            }
            finally
            {
                Fix("ReleaseWireReceive", null, args[5]);
            }
        }

        void Replace()
        {
            var old = bodies[0];
            foreach (int id in physical.Keys.Where(id => host[id].Owner == 0).ToArray())
            {
                discarded.Add(physical[id]);
                physical.Remove(id);
            }

            old.destroyed = true;
            Call("Hook_Level_unregisterEntity", (Hook_Level.orig_unregisterEntity)((_, _) =>
            {
            }), level, old);
            ready[0] = true;
            Body(0);
            Roster("OwnerChanged");
            Roster("OwnerBindingsReady");
            Later();
        }

        void Boundary()
        {
            if (scenario == "late-owner")
            {
                ready[0] = true;
                bodies[0].initDone = true;
                Roster("OwnerChanged");
                Roster("OwnerBindingsReady");
                Later();
                return;
            }

            if (scenario == "body-replacement")
            {
                Replace();
                return;
            }

            if (scenario == "wave" || scenario == "join-gap")
            {
                foreach (var e in host.Values)
                {
                    if (!terminal.Add(e.Row.NetId))
                        continue;
                    var m = physical[e.Row.NetId];
                    int n = physicalDeaths.Count;
                    allowedWaveDeaths.Add(e.Row.NetId);
                    Terminal(e.Row);
                    if (physicalDeaths.Count != n + 1 || physicalDeaths[n] != m)
                        Wrong("wave terminal");
                    callbacks++;
                    discarded.Add(m);
                }

                host.Clear();
                physical.Clear();
                offset = 100;
                if (scenario == "wave")
                {
                    for (int i = 0; i < 2; i++)
                        for (int slot = 0; slot < width; slot++)
                        {
                            if ((consumed[i] & (1 << slot)) == 0)
                                continue;
                            var r = Record(i, slot);
                            sentRows[(i, slot)] = r;
                            RegistryBatch(r);
                            Snap(r.NetId, r.Type, 63);
                            host[r.NetId] = (r, 63, i);
                        }

                    return;
                }
            }

            var oldEntries = host.Values.Where(e => !terminal.Contains(e.Row.NetId)).ToArray();
            var oldLevel = level;
            var oldNet = net;
            foreach (var m in physical.Values)
                discarded.Add(m);
            if (scenario == "level-return")
            {
                BeginMode("existing client");
                Set("s_levelIdentityToken", Generation + 1);
            }

            BeginMode("existing client");
            if (scenario == "PT3R")
            {
                net = oldNet;
                Field(Mod, "_net").SetValue(null, net);
                Sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!.GetProperty("NetRef", Any)!.SetValue(null, net);
            }

            if (scenario == "reconnect")
            {
                level = oldLevel;
                Hero._level = level;
                Set("currentLevel", level);
            }

            physical.Clear();
            if (scenario == "PT3R" || scenario == "level-return")
            {
                offset = 100;
                host.Clear();
                terminal.Clear();
            }

            Body(0);
            Body(1);
            // The join manifest can contain dead IDs below the live ones, in either order.
            var frameRows = new List<NetNode.MobRegistryEntry>();
            if (scenario != "join-gap")
            {
                foreach (var e in oldEntries)
                {
                    var r = Record(e.Owner, (e.Row.NetId - 400 - e.Owner * 16) % 100);
                    host[r.NetId] = (r, 80, e.Owner);
                    sentRows[(e.Owner, (e.Row.NetId - 400 - e.Owner * 16) % 100)] = r;
                    frameRows.Add(r);
                }
            }

            foreach (int id in terminal)
                frameRows.Add(issued[id]);
            Manifest(frameRows.ToArray(), deadIds: terminal);
        }

        public void Step(char action)
        {
            if (action >= 'a' && action < 'a' + 2 * width)
                Publish((action - 'a') / width, (action - 'a') % width);
            else
            {
                flags |= 1 << "FHKRG".IndexOf(action);
                if (action == 'F' || action == 'G')
                {
                    if (managerClass == null)
                    {
                        var body = bodies[action == 'F' ? 0 : 1];
                        if (body is Giant g)
                            Roster("GiantReady", g);
                        else
                            LocalFactory(body, width);
                    }
                    else
                    {
                        var manager = bodies[action == 'F' ? 0 : 1];
                        for (int i = 0; i < width; i++)
                        {
                            var shell = Make(KindAt(i));
                            shell.__uid = ++nextFixtureUid;
                            shell.initDone = false;
                            shell.visible = shell.isOnScreen = true;
                            shell.isOutOfGame = false;
                            if (shell is AmazonBase sister)
                                sister.manager = (AmazonManager)manager;
                            if (shell is Dooku form)
                                form.manager = (DookuManager)manager;
                            if (shell is DookuBeast beast)
                                beast.manager = (DookuManager)manager;
                            Require(!(bool)Roster("AdmitInit", shell)! && !Active(shell), "autonomous manager init admitted");
                            managerShells.Add(shell);
                        }
                    }
                }

                if (action == 'H')
                    Boundary();
                if (action == 'K')
                    Kill(Index(0, 0));
                if (action == 'R')
                    Resend();
            }

            Later();
            Verify();
        }

        public string Key() => string.Join(";",
            consumed[0], consumed[1], flags, offset, callbacks,
            string.Join(",", terminal.Order()),
            string.Join(",", host.OrderBy(x => x.Key).Select(x => x.Key + "/" + x.Value.Hp)),
            string.Join(",", physical.Keys.Order()),
            string.Join(",", sentRows.Values.Select(r => r.NetId).Order()),
            discarded.Count, physicalDeaths.Count, owedGiant,
            string.Join(",", managerShells.Select(m =>
                (m.destroyed ? "d" : m.onDieDone ? "k" : Active(m) ? "a" : "h") +
                (Linked(m, bodies[0]) ? "0" : Linked(m, bodies[1]) ? "1" : "x") + m.GetType().Name).Order()));
    }

    sealed class Node(string path, BigInteger paths)
    {
        public readonly string Path = path;
        public BigInteger Paths = paths;
    }

    // A managed identity hash can collide while both proxy wrappers are alive.
    // HashLink addresses cannot. Give every detached wrapper its own address.
    private sealed class ModelAddress
    {
        public readonly nint Value = (nint)System.Threading.Interlocked.Increment(ref nextModelAddress);
    }

    private static long nextModelAddress;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ModelAddress> modelAddresses = new();

    public static bool UniqueModelPointer(object __instance, ref nint __result)
    {
        __result = modelAddresses.GetValue(__instance, static _ => new ModelAddress()).Value;
        return false;
    }

    private static void InstallModelPointers()
    {
        var getter = Method(typeof(HaxeProxy.Runtime.HaxeProxyBase), "get_HashlinkPointer");
        Hooks.Unpatch(getter, Method(typeof(BossReplicaOwnerChecks), nameof(Pointer)));
        Patch(getter, nameof(UniqueModelPointer));
    }

    // Both owners retain five distinct IDs. Vary the position of the lifecycle boundary
    // and focal death across permutations instead of claiming every 15-event order.
    static void CheckFivePartBoundaries(IEnumerable<string> orders)
    {
        InstallModelPointers();
        modelRunning = true;
        Hooks.Patch(Method(RosterType, "SpawnTentacle"), postfix: new HarmonyLib.HarmonyMethod(Method(typeof(BossReplicaOwnerChecks), nameof(ModelSpawn))));
        int schedules=0, bounds=0;
        foreach (bool giant in new[]{false,true})
            foreach (string mode in modelModes)
            {
                int at=0;
                foreach(string order in orders)
                    foreach(bool secondFirst in new[]{false,true})
                    {
                        var trace=new List<char>(15);
                        for(int i=0;i<5;i++)
                        {
                            char first=(char)('a'+order[i]-'0'), second=(char)('f'+order[4-i]-'0');
                            trace.Add(secondFirst ? second : first);
                            trace.Add(secondFirst ? first : second);
                        }
                        foreach(char e in "FHKRG") trace.Insert((at+e)%(trace.Count+1),e);
                        var world=new PartWorld(mode,giant,5);
                        try { foreach(char action in trace) world.Step(action); }
                        catch(Exception ex) { throw new Exception($"width-five {mode} giant={giant} trace={new string(trace.ToArray())}",ex); }
                        at++; schedules++;
                    }
                Console.WriteLine($"BOUND5\t{(giant?"Giant":"Beholder")}\t{mode}\t{at}\t{at*15}");
                bounds++;
            }
        var control=new PartWorld("wave",true,1);
        control.Step('a');
        var hand=ById(400)!;
        hand.visible=false;
        bool rejected=false;
        try { control.Step('G'); }
        catch(Exception ex) when (ex.Message.StartsWith("wrong HP/presence 400")) { rejected=true; }
        Require(rejected,"live-hand model accepted a hidden hand with correct HP");
        Console.WriteLine($"VERIFIED width-five two-owner bounds={bounds} schedules={schedules} checkedPrefixes={schedules*15} failures=0 wrongRecipients=0; invisible live-hand mutation rejected");
        modelRunning=false;
    }

    public static void Model()
    {
        InstallLifecycleFixture();
        InstallModelPointers();
        modelRunning = true;
        Hooks.Patch(Method(RosterType, "SpawnTentacle"), postfix: new HarmonyLib.HarmonyMethod(Method(typeof(BossReplicaOwnerChecks), nameof(ModelSpawn))));
        long nodes = 0, edges = 0;
        BigInteger schedules = 0;
        foreach (string encounter in new[]
        {
            "Beholder",
            "Giant",
            // Two owners at a time: the Lighthouse never has two managers. BossPartFactoryOrderingChecks covers the Servants.
            "Dracula"
        }

        )
            foreach (string mode in modelModes)
                for (int width = 1; width <= (encounter == "Dracula" ? 2 :
                    Environment.GetEnvironmentVariable("GIANT_MODEL_WIDTH") == "5" ? 5 : 4); width++)
                {
                    bool giant = encounter == "Giant";
                    Type? managerClass = encounter == "Dracula" ? typeof(DookuManager) : null;
                    if (Environment.GetEnvironmentVariable("GIANT_MODEL_FAMILY")is { } family && !family.Split(',').Contains(encounter))
                        continue;
                    if (Environment.GetEnvironmentVariable("GIANT_MODEL_WIDTH")is { } bound && width != int.Parse(bound))
                        continue;
                    if (Environment.GetEnvironmentVariable("GIANT_MODEL_MODE")is { } selected && !selected.Split(',').Contains(mode))
                        continue;
                    var frontier = new Dictionary<string, Node>
                    {
                        {
                            "",
                            new("", 1)
                        }
                    };
                    long nc = 0, ec = 0;
                    BigInteger paths = 0;
                    while (frontier.Count != 0)
                    {
                        var next = new Dictionary<string, Node>();
                        foreach (var node in frontier.Values)
                        {
                            nc++;
                            string alphabet = String.Concat(Enumerable.Range(0, 2 * width).Select(i => (char)('a' + i))) + "FHKRG";
                            string events = String.Concat(alphabet.Where(c => !node.Path.Contains(c)));
                            if (events.Length == 0)
                            {
                                paths += node.Paths;
                                continue;
                            }

                            foreach (char op in events)
                            {
                                string trace = node.Path + op;
                                ec++;
                                try
                                {
                                    var world = new PartWorld(mode, giant, width, managerClass);
                                    foreach (char c in trace)
                                        world.Step(c);
                                    string key = world.Key();
                                    if (next.TryGetValue(key, out var existing))
                                        existing.Paths += node.Paths;
                                    else
                                        next.Add(key, new(trace, node.Paths));
                                }
                                catch (Exception ex)
                                {
                                    modelFailures++;
                                    throw new Exception($"model {mode} encounter={encounter} width={width} prefix={trace}", ex);
                                }
                            }
                        }

                        frontier = next;
                    }

                    BigInteger factorial(int n) => Enumerable.Range(1, n).Aggregate(BigInteger.One, (x, y) => x * y);
                    Require(paths == factorial(2 * width + 5), "lost or duplicated interleavings");
                    nodes += nc;
                    edges += ec;
                    schedules += paths;
                    Console.WriteLine($"MODEL {mode} encounter={encounter} width={width} states={nc} edges={ec} schedules={paths}");
                }

        Require(nodes > 0 && edges > 0 && schedules > 0, "empty model selection");
        Console.WriteLine($"VERIFIED MODEL states={nodes} edges={edges} schedules={schedules} checkedPrefixes={prefixChecks} failures={modelFailures} wrongRecipients={wrongRecipients}");
    }
}
