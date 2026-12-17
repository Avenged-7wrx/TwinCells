using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using DeadCellsMultiplayerMod;
using ModCore.Utilities;
using Newtonsoft.Json.Linq;
using Game = dc.pr.Game;

public sealed partial class CoreQaExtras
{
    static B11Session active;
    static Type LootRun => typeof(NetNode).Assembly.GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true);
    static Type LobbyType => typeof(NetNode).Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true);
    static string Seat() => ModEntry._net is { IsAlive:true, HasRemote:true } n ? n.IsHost ? "host" : "client" : null;

    static object Read(object owner, string name)
    {
        var type = owner.GetType();
        if (type.GetField(name,I) is { } field) return field.GetValue(owner);
        if (type.GetProperty(name,I) is { } property) return property.GetValue(owner);
        throw new MissingMemberException(type.Name, name);
    }

    static object Settled(bool host) => LootRun.GetMethod("ProbeRun",S).Invoke(null,new object[]{ host });
    static bool Living(dc.en.Hero hero) => hero is { destroyed:false, life:>0 } &&
        hero._level is { destroyed:false, map.initDone:true } level &&
        level.HashlinkPointer == Game.Class.ME.curLevel?.HashlinkPointer &&
        !(bool)typeof(ModEntry).GetMethod("IsLocalPlayerDowned",S).Invoke(null,null);

    static bool AtExit(dc.en.inter.Exit exit, dc.en.Hero hero)
    {
        double dx = (hero.spr?.x ?? hero.cx * 24.0) - (exit.spr?.x ?? exit.cx * 24.0);
        double dy = (hero.spr?.y ?? hero.cy * 24.0) - (exit.spr?.y ?? exit.cy * 24.0);
        return dx*dx + dy*dy <= 80*80 && exit.canBeActivated(hero);
    }

    static dc.en.inter.Exit ExitAt(dc.pr.Level floor, JObject r)
    {
        string dest = (string)r["destination"];
        if (string.IsNullOrWhiteSpace(dest) || dc.Data.Class.level?.byId?.get(dest.AsHaxeString()) == null)
            throw new ArgumentException("Expected a valid exit destination");
        dc.en.inter.Exit match = null;
        for (int i=0; i<floor.entities.length; i++)
            if (floor.entities.getDyn(i) is dc.en.inter.Exit e && !e.destroyed && e.visible &&
                e.cx == (int)r["cx"] && e.cy == (int)r["cy"] && e.destLevel?.ToString() == dest)
            {
                if (match != null) throw new InvalidOperationException("Ambiguous exit");
                match = e;
            }
        return match ?? throw new InvalidOperationException("No matching live exit");
    }

    void B11Log(string line) => Logger.Information("[B11] {Line:l}", line);
    static string ScopeHash(Wallet w) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(w.Scope)));

    partial void RequestB11(JObject request, JObject result)
    {
        string action = (string)request["action"], role = (string)request["role"];
        if (Array.IndexOf(B11.Actions,action) < 0) return;
        RequireOwnedAuditCopy();
        bool host = role == "host";
        string copy = Path.GetFileName(Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory));
        if (copy != (host ? "Fixture-Audit-Host" : "Fixture-Audit-Client") ||
            !B11.Allow(action,role,() => action == "b11-stop" ? active?.Role : Seat()))
            throw new InvalidOperationException("Expected the matching live QA seat");
        if (action is not ("b11-stop" or "b11-boss") && !LootPermission())
            throw new InvalidOperationException("Shared loot QA permission required");

        var answer = new JObject { ["action"]=action, ["role"]=role };
        if (action == "b11-stop") StopB11("cancelled");
        else if (action == "b11-wallet")
        {
            var w = Snapshot(host);
            answer["rev"]=w.Revision;
            answer["bank"]=w.Bank;
            answer["money"]=w.Money;
            answer["scopeHash"]=ScopeHash(w);
            B11Log($"wallet role={role} {w.Values} scopeHash={answer["scopeHash"]}");
            if ((bool?)request["watch"] == true)
            {
                if (!host || active != null || doorMap != null || w.Money != w.Bank)
                    throw new InvalidOperationException("Expected a settled host without another action");
                var watch = new WalletWatch(w,B11Log);
                watch.Begin(request);
                active = watch;
                answer["armed"]=true;
            }
        }
        else
        {
            if (active != null || doorMap != null || !Living(Game.Class.ME?.hero) || Game.Class.ME.curCine != null)
                throw new InvalidOperationException("Expected an idle probe and a live hero outside cinematics");
            active = action switch {
                "b11-door" => new DoorSession(role,B11Log),
                "b11-drop" => new DropSession(role,B11Log),
                "b11-boss" => new FightSession(role,B11Log),
                _ => throw new ArgumentException("Unknown action")
            };
            try { active.Begin(request); }
            catch { StopB11("arm-failed"); throw; }
            answer["armed"]=true;
        }
        result["fixture"]=answer;
    }

    partial void TickB11()
    {
        if (active == null) return;
        try
        {
            if (!active.Allowed || Environment.TickCount64 >= active.Deadline) StopB11("expired-or-disabled");
            else if (active.Frame()) StopB11("finished");
        }
        catch (Exception ex) { StopB11("FIXTURE_UNMET " + ex.GetBaseException().GetType().Name); }
    }

    void StopB11(string why)
    {
        var old = active;
        active = null;
        if (old == null) return;
        try { old.Close(); }
        catch (Exception ex) { B11Log("cleanup failed " + ex.GetBaseException().GetType().Name); }
        B11Log($"stop role={old.Role} action={old.GetType().Name} reason={why}");
    }

    abstract class B11Session(string role, Action<string> log, int seconds)
    {
        internal readonly string Role = role;
        protected readonly Action<string> Log = log;
        protected readonly NetNode Node = ModEntry._net;
        protected bool Host => Role == "host";
        internal readonly long Deadline = Environment.TickCount64 + 1000L*seconds;
        internal virtual bool Allowed => B11.Enabled && Node == ModEntry._net && Seat() == Role;
        internal abstract void Begin(JObject request);
        internal abstract bool Frame();
        internal virtual void Close() {}
    }

    static Wallet Snapshot(bool host)
    {
        object run = Settled(host), channel = Read(run,"channel"), economy = Read(channel,"economy");
        object ledger = host ? Read(channel,"Ledger") : Read(economy,"last");
        long rev = (long)Read(ledger,host ? "WalletRevision" : "Revision");
        if (!(bool)Read(channel,"IdleSender") || (bool)Read(economy,"NeedsFrame") ||
            !host && !(bool)economy.GetType().GetMethod("Applied",I).Invoke(economy,new object[]{ rev }))
            throw new InvalidOperationException("Wallet has unacknowledged changes");
        object link = Read(run,"connection");
        if (link == null || !ReferenceEquals(link,Read(ModEntry._net,"LootLink")))
            throw new InvalidOperationException("Wallet connection changed");
        return new Wallet(link,(string)Read(channel,"Scope"),rev,(int)Read(ledger,"Balance"),Game.Class.ME.data.money);
    }

    // Transport reconnection is observable even if the new PAIR exchange
    // never reaches PLAY. A retained host ledger alone is not a two-peer pass.
    sealed class WalletWatch(Wallet before, Action<string> log) : B11Session("host",log,210)
    {
        object run, channel, ledger;
        bool detached, connected, compared;
        internal override bool Allowed => LootPermission() && Node == ModEntry._net &&
            Node is { IsHost:true, IsAlive:true };

        internal override void Begin(JObject r)
        {
            run = LootRun.GetField("current",S).GetValue(null);
            channel = Read(run,"channel");
            ledger = Read(channel,"Ledger");
            Log("wallet watch role=host before " + before.Values);
        }

        void Observe(string stage)
        {
            if (LootRun.GetField("current",S).GetValue(null) != run || Read(channel,"Ledger") != ledger ||
                !Living(Game.Class.ME?.hero))
            {
                Log($"wallet role=host stage={stage} ledger=unavailable");
                return;
            }
            var sample = new Wallet(null,(string)Read(channel,"Scope"),(long)Read(ledger,"WalletRevision"),
                (int)Read(ledger,"Balance"),Game.Class.ME.data.money);
            Log($"wallet role=host stage={stage} {sample.Values} retained={before.SameValues(sample)}");
        }

        internal override bool Frame()
        {
            object link = Read(Node,"LootLink");
            if (link == before.Link) return false;
            if (!detached) { detached = true; Observe("detached"); }
            if (!Node.HasRemote || Read(Node,"CurrentPairLink") is not { } pair || pair == before.Link) return false;
            if (!connected) { connected = true; Observe("transport"); }
            if (link == null || !Living(Game.Class.ME?.hero)) return false;
            Wallet w;
            try { w = Snapshot(true); }
            catch (Exception ex) when (ex.GetBaseException() is InvalidOperationException) { return false; }
            Log($"wallet role=host stage=after {w.Values} sameScope={before.Scope==w.Scope} kept={before.Kept(w)}");
            compared = true;
            return true;
        }

        internal override void Close()
        {
            if (!compared) Log($"wallet role=host stage=incomplete detached={detached} transport={connected}");
        }
    }

    sealed class DropSession(string role, Action<string> log) : B11Session(role,log,180)
    {
        LinkTrial trial;
        bool connected, compared;
        long next;
        // A detached guest has no NetNode until the normal title join. Never
        // take over a replacement role or send a second connection request.
        internal override bool Allowed => LootPermission() && ModEntry._net is not { IsHost:true };

        internal override void Begin(JObject r)
        {
            bool steam = (bool)Read(Node,"_useSteamTransport");
            var before = Snapshot(false);
            if (before.Bank != before.Money) throw new InvalidOperationException("Unsettled projection");
            if (r["scopeHash"] != null && ((string)r["scopeHash"] != ScopeHash(before) ||
                (long?)r["rev"] != before.Revision || (int?)r["bank"] != before.Bank))
                throw new InvalidOperationException("Wallet changed before drop");
            trial = new LinkTrial(before,steam,Log);
            if (trial.Transport != (string)r["transport"]) throw new ArgumentException("Transport mismatch");
            // Resolve the current route only. No addresses, lobby codes or identifiers in the mailbox.
            var ep = steam ? null : (IPEndPoint)Read(Node,"_destEp");
            if (!steam && ep is not { Port:>0 }) throw new InvalidOperationException("No live TCP destination");
            ulong lobby = steam ? (ulong)LobbyType.GetField("_steamLobbyId",S).GetValue(null) : 0;
            ulong peer = steam ? ((Steamworks.CSteamID)Read(Node,"_steamHostId")).m_SteamID : 0;
            if (steam && (peer == 0 || Read(Node,"_steamBridge") == null))
                throw new InvalidOperationException("No live Steam peer");
            DropNative(Node,trial,() => {
                if (!steam) ModEntry.Instance.StartClientFromMenu(ep.Address.ToString(),ep.Port);
                else if (lobby == 0) ModEntry.Instance.StartSteamClientFromMenu(peer);
                else LobbyType.GetMethod("HandleSteamOverlayJoinRequest",S).Invoke(null,new object[]{lobby});
            });
        }

        static void DropNative(NetNode node, LinkTrial trial, Action reconnect)
        {
            if (!LootPermission() || node.IsHost || node != ModEntry._net ||
                (bool)Read(node,"_useSteamTransport") != (trial.Transport == "steam"))
                throw new InvalidOperationException("Guest transport changed");
            trial.Drop(
                () => ((TcpClient)Read(node,"_client")).Close(),
                // NetNode's own Steam failure path closes the peer through the
                // active bridge (worker or in-process), then queues normal cleanup.
                () => typeof(NetNode).GetMethod("CleanupClient",I).Invoke(node,null),
                reconnect);
        }

        internal override bool Frame()
        {
            if (Environment.TickCount64 < next) return false;
            next = Environment.TickCount64 + 200;
            var current = ModEntry._net;
            if (!trial.Requested)
            {
                if (current != null && current != Node) throw new InvalidOperationException("Session replaced");
                trial.Poll(current == null, current == null && LobbyType.GetMethod("GetTitleScreen",S).Invoke(null,null) != null);
                return false;
            }
            if (current == null || current == Node || Seat() != "client") return false;
            if ((bool)Read(current,"_useSteamTransport") != (trial.Transport == "steam"))
                throw new InvalidOperationException("Unexpected transport");
            if (!connected) { connected = true; Log("connected transport=" + trial.Transport + " wallet=pending"); }
            if (Read(current,"LootLink") == null || !Living(Game.Class.ME?.hero)) return false;
            Wallet w;
            try { w = Snapshot(false); }
            catch (Exception ex) when (ex.GetBaseException() is InvalidOperationException) { return false; }
            Log($"after transport={trial.Transport} {w.Values} sameScope={trial.Before.Scope == w.Scope} kept={trial.Compare(w)}");
            compared = true;
            return true;
        }

        internal override void Close()
        {
            if (trial != null && !compared)
                Log($"reconnect incomplete transport={trial.Transport} joined={connected} wallet=unavailable");
        }
    }
}
