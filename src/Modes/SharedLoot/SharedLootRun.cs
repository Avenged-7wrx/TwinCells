using System.Runtime.CompilerServices;
using dc.pr;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;

namespace TwinCells.Modes.SharedLoot;

internal interface ILootWorldSource
{
    bool TryRead(out LootWorld world);
}

internal sealed class PairLootWorld(NetNode net, string coop) : ILootWorldSource
{
    public bool TryRead(out LootWorld world)
    {
        world = default;
        if (net.RestartPending || !CoopSyncFixes.TryReadLootEpoch(net, out var ticket)) return false;
        world = new(coop, net.LootRestartGeneration, ticket);
        return true;
    }
}

internal sealed partial class SharedLootRun
{
    private static volatile SharedLootRun? current;
    private static NetNode? pendingNet;
    private static NetNode.PairLink? pendingLink;
    private static string? pendingCoop;
    private readonly NetNode net;
    private readonly ILootWorldSource source;
    private readonly LootChannel channel;
    private readonly NativeLoot native;
    private readonly string coop;
    private readonly System.Text.StringBuilder packet = new();
    private string? singlePacket;
    private LootWorld world;
    private NetNode.PairLink? connection;
    private Level? level;
    private volatile string? ending;
    private bool quiesced;
    private bool closed, exitCommitted;
    private System.Collections.Immutable.ImmutableDictionary<long,string>? restartOrigins;

    private SharedLootRun(NetNode net, string coop)
    {
        this.net = net;
        this.coop = coop;
        source = new PairLootWorld(net, coop);
        native = new NativeLoot(net.IsHost, Author, Retire, Fail, Log);
        channel = new LootChannel(net.IsHost, coop, Send, (id, item) => native.Materialize(level!, id, item), Log)
        {
            FlushPickupPacket = FlushPacket, TracePickups = QaProbe, OnDeparture = ReceiveDeparture,
            BeforeSnapshot = () => native.Lend(level!),
            AdvanceSnapshot = native.AdvanceScan,
            HasActor = native.HasActor, Despawn = native.Despawn, OnFault = CloseFaultedLink,
            BeginClientCut = native.BeginClientCut, FinishClientCut = native.FinishClientCut, Relocate = native.Relocate
        };
        native.PublishedId = channel.Occurrence;
        native.Moved = channel.UpdatePosition;
        native.Admitted = () => channel.Operable;
        native.ChestOpened = ReportChest;
        native.FixtureGone = ReportFixture;
        native.MadeWay = CountRoll;
        native.Taken = ReportTaken;
        native.ChestWasEmptied = NotifyEmptyChest;
    }

    internal static void Begin(NetNode net)
    {
        if (!LobbySession.SharedLootOptionsEnabled || net.LootLink is not { LootOff: false } link ||
            PairMode.Bound?.CoopId is not { } coop || !RunIdentity.Valid(coop)) return;
        if (current is { ending: null } prior && prior.net == net && prior.coop == coop) return;
        if (current != null)
        {
            End("replaced-run");
            pendingNet = net;
            pendingLink = link;
            pendingCoop = coop;
            return;
        }
        var run = new SharedLootRun(net, coop);
        current = run;
        run.connection = link;
        net.LootEffectsPending = net.HasEarlierLootEffects;
        try
        {
            run.native.Hooks.Install(deferRollback:true);
            run.ActivateTransactions();
            run.Log("begin hooks=" + (run.native.Hooks.Count + (run.ChoiceHooks?.Count ?? 0)));
        }
        catch (Exception ex) { run.Fail(ex); }
    }

    // Some end points run inside a native callback. Quiesce immediately. Only the outer game frame
    // releases subscriptions and installs any replacement accepted during a title callback.
    internal static void End(string reason)
    {
        pendingNet = null;
        pendingLink = null;
        pendingCoop = null;
        CheckQuitSaved();
        offRun = null;
        if (current is not { ending:null } run) return;
        run.ending = reason;
        run.Quiesce();
    }

    // Reader-thread retirement before a hero exists cannot rely on a later
    // world-exit callback. Never walk native objects or a channel on the reader.
    internal static void RetireLink(NetNode net,NetNode.PairLink link,bool sessionEnding)
    {
        if (current is not { ending:null } run || run.net != net || run.connection != link ||
            !sessionEnding && run.boundLink != null) return;
        run.ending = "pair-disconnected";
        run.gatewayReleased = true;
        run.native.Enabled = false;
        net.LootEffectsPending = null;
    }

    private void Quiesce()
    {
        if (quiesced) return;
        DisableAdmission();
        channel.Disconnect();
        native.DiscardChildren();
        native.Quiesce();
        quiesced = true;
    }

    private void DisableAdmission()
    {
        gatewayReleased = true;
        native.Enabled = false;
        net.LootEffectsPending = null;
        saveRequested = retrying = fullSave = false;
        capturing = null;
        component = null;
        permission = null;
        choiceContext = null;
        packet.Clear();
        singlePacket = null;
    }

    private void DrainEnd()
    {
        if (departure != null) AdvanceDeparture();
        Quiesce();
        if (!RemoveSubscriptions()) return;
        Finish();
        var next = pendingNet;
        var link = pendingLink;
        var coop = pendingCoop;
        pendingNet = null;
        pendingLink = null;
        pendingCoop = null;
        if (next != null && link != null && next.LootLink == link && PairMode.Bound?.CoopId == coop) Begin(next);
        else if (ending is "pair-disconnected" or "new-pair-world")
            Difficulty.CoopDifficultyHooks.EndRun(ending);
    }

    internal static void Frame()
    {
        if (current is not { } run)
        {
            if (offRun != null) RepeatOff();
            return;
        }
        try
        {
            if (run.ending != null) { run.DrainEnd(); return; }
            if (run.departure != null && run.AdvanceDeparture()) return;
            // Ejections and their onAfterPickItem witness are synchronous within
            // choice validation. Never attach an earlier frame's orphan to a pick.
            run.ejectCount = 0;
            run.ejectArmed = IntPtr.Zero;
            if (run.channel.Faulted)
            {
                // Keep the run's OFF latch through a physical reconnect, even
                // after all subscriptions have drained. A new accepted PLAY
                // still has to pass through End before it can install hooks.
                if (run.connection != run.net.LootLink) run.SyncWorld();
                if (run.ending != null) { run.DrainEnd(); return; }
                if (run.connection != null && run.connection == run.net.LootLink && run.channel.NeedsFrame)
                {
                    run.channel.FlushUntil(LootWire.Deadline());
                    run.FlushPacket();
                }
                if (!run.faultDrained) run.faultDrained = run.RemoveSubscriptions();
                // A failed installation never admitted a floor. No reconnect
                // belongs to this run and rollback must leave no active owner.
                if (run.faultDrained && run.boundLink == null)
                {
                    run.ending = "off";
                    run.Finish();
                    offRun = run.coop;
                    offRepeated = false;
                }
                return;
            }
            run.native.NextFrame();
            run.SyncWorld();
            if (run.ending != null) { run.DrainEnd(); return; }
            run.SyncRooms();
            if (run.pickups is { Count:>0 } && !run.net.IsHost) run.AdvancePickupCues();
            if (run.guestMenus is { Count:>0 }) run.ReturnDeclinedDrops();
            if (run.native.Leftovers.Count != 0) run.OfferLeftovers();
            if (run.channel.ShareDue) run.channel.PayShare(run.giveShare ??= run.GiveShare);
            // A checkpoint needs the partner's receipt. While he is away the cut would only hold back the host's pickups.
            if (run.saveRequested && !run.channel.Alone) run.AdvanceSave();
            if (run.hostQuit is { } pending) run.AdvanceHostQuit(pending);
            bool nativeWork = run.native.NeedsFrame;
            if (!nativeWork && !run.channel.NeedsFrame && !run.channel.Faulted) return;
            long deadline = LootWire.Deadline();
            if (nativeWork && !run.channel.Faulted)
            {
                run.native.AdvanceDisposal(deadline);
                if (run.native.Enabled && !LootWire.Expired(deadline)) run.native.AdvanceCreates(deadline);
                if (run.native.Enabled && !run.net.IsHost && !LootWire.Expired(deadline)) run.native.AdvanceScan(deadline);
            }
            if (run.connection != null)
            {
                run.channel.FlushUntil(deadline);
                run.FlushPacket();
            }
        }
        catch (Exception ex) { run.Fail(ex); }
    }

    private bool RemoveSubscriptions()
    {
        // The optional enemy collector was installed last. Keep its guard and
        // the gem pickup guard until the bounded 32 + 8/frame disarm completes.
        bool drained = native.AdvanceDisposal(LootWire.Deadline());
        if (!native.ReleaseCollector()) return false;
        ChoiceHooks?.Remove();
        native.RemoveHooks();
        return drained;
    }

    private void Finish()
    {
        native.Enabled = false;
        net.LootEffectsPending = null;
        Log("end reason=" + ending + " hooks=" + native.Hooks.Count);
        current = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Receive(NetNode net, NetNode.PairLink link, int seat, string line, int framedTagLength = 0)
    {
        if (current is not { ending: null } run || run.net != net) return;
        try
        {
            run.SyncWorld();
            if (run.ending != null || !ReferenceEquals(run.connection, link)) return;
            if (link.LootOff) return;
            if (line.StartsWith("LOOT_OFF|",StringComparison.Ordinal) && line.AsSpan(9).SequenceEqual(run.coop)) run.channel.Fault("peer", false);
            else if (run.ReceiveRoomLine(seat, line)) { }
            else if (run.native.LiveLevel != null) run.channel.Receive(link, seat, line, framedTagLength);
            else if (net.IsHost && seat is >= 2 and <= 4) run.candidate?.ReplayClosed(line,2);
            else if (!net.IsHost && seat == 1 && run.candidate?.ReadClosed(line) is { } taken) run.native.HostTook(taken);
            if (run.channel.Faulted) run.native.Enabled = false;
        }
        catch (Exception ex) { run.Fail(ex); }
    }

    internal static string ReplayReady()
    {
        var run = ProbeRun(false);
        run.channel.ReplayReady();
        return run.channel.Scope!;
    }

    internal static string OverflowBurst(int count)
    {
        if (count is not (2 or 256 or 257)) throw new ArgumentOutOfRangeException(nameof(count));
        var run = ProbeRun(true);
        if (!run.channel.IdleSender) throw new InvalidOperationException("loot sender busy");
        var hero = run.level!.game.hero ?? throw new InvalidOperationException("hero missing");
        bool combo = false;
        int x = hero.cx + 4, y = hero.cy;
        for (int i = 0; i < count; i++)
            new dc.en.loot.GoldOre(run.level, x, y, 1, HaxeProxy.Runtime.Ref<bool>.From(ref combo)).init();
        return FormattableString.Invariant($"{run.channel.Scope} Gold {x} {y} 1 {count}");
    }

    // The audit probe deliberately injects one already-in-flight READY after OFF.
    // It uses the same physical socket and cannot re-enable the channel.
    internal static string ReplayLateReady()
    {
        if (!QaProbe || !LobbySession.SharedLootOptionsEnabled || LobbySession.NetRef is not { IsHost:false } net ||
            net.LootLink is not { LootOff:true, LateReadyScope:{ } scope } link)
            throw new InvalidOperationException("faulted shared loot QA client required");
        link.LateReadyScope = null;
        _ = net.SendLootPacket(link,"LOOT_READY|" + scope + "\n");
        return scope;
    }

    internal static bool TryOccurrence(dc.Entity actor, out string? id)
    {
        id = null;
        return current is { ending: null } run && run.native.Enabled && run.native.TryOccurrence(actor, out id);
    }
    internal static LootLedger? HostLedger => current is { ending: null } run && run.native.Enabled ? run.channel.Ledger : null;
    internal static bool Quarantined(dc.Entity actor) => current?.native.Quarantined(actor) == true;
    internal static bool HasEarnedCell(NetNode net) => current is { ending: null } run &&
        run.net == net && run.native.Enabled && (run.native.HasBoundPickup || run.pendingCells != 0) &&
        run.channel.Settled && !run.exitCommitted;
    internal static bool BeforeMoneyPickup(dc.Entity actor)
    {
        if (current is not { } run) return true;
        if (run.ending == null && !run.channel.Faulted) run.SyncWorld();
        if (run.HostKeepsLocalPickup(actor)) return true;
        // Before the first ticket of this attempt the opening wallet would erase a guest's reserve.
        if (!run.net.IsHost && run.ending == null && !run.channel.Faulted && run.connection is { LootOff:false } &&
            (!run.world.Valid || run.world.Restart != run.net.LootRestartGeneration) && PairNativeDrops.OwnsActor(actor))
        {
            run.native.HoldContact(actor); // pickUpdate also calls destroy after a veto
            return false;
        }
        return run.native.BeforeMoneyPickup(actor);
    }

    internal static bool BeforeCellPickup(dc.en.loot.GenericCell actor, dc.en.Hero hero)
    {
        if (current is not { } run) return true;
        if (run.channel.Faulted && run.net.IsHost && !run.exitCommitted) return true;
        if (run.ending == null) run.SyncWorld();
        if (run.HostKeepsLocalPickup(actor)) return true;
        return run.native.BeforeCellPickup(actor,hero);
    }

    // Every branch change raises the CSF epoch, so a host who plays on alone comes back from a side room to the captured
    // Level under a newer ticket. Only a restart ends his claim to the loot on it.
    private bool HostKeepsLocalPickup(dc.Entity actor) =>
        net.IsHost && connection == null && !exitCommitted && world.Valid &&
        level?.HashlinkPointer == actor._level.HashlinkPointer && source.TryRead(out var floor) && floor.Restart == world.Restart;

    // M2 BETA1 B4: the mode no longer needs COOP_PROBE, but the audit probe's actions (ReplayReady, OverflowBurst,
    // ReplayLateReady, ObserveFloor) stay QA-only.
    private static bool QaProbe => TwinCells.Platform.ModuleHost.ActiveSwitches?.Probe == true;

    private static SharedLootRun ProbeRun(bool host)
    {
        if (!QaProbe || !LobbySession.SharedLootOptionsEnabled || current is not { ending: null } run || run.net.IsHost != host)
            throw new InvalidOperationException("shared loot QA role required");
        run.SyncWorld();
        if (!run.native.Enabled || !run.channel.Settled) throw new InvalidOperationException("loot cut not settled");
        return run;
    }

    internal readonly struct SharedSource : IDisposable
    {
        private readonly NativeLoot? owner;
        private readonly string? previous;
        internal SharedSource(NativeLoot owner, string? value) { this.owner = owner; previous = owner.Source; owner.Source = value; }
        public void Dispose() { if (owner != null) owner.Source = previous; }
    }
    internal static SharedSource Chest(dc.en.inter.TreasureChest chest)
    {
        if (current is not { ending:null } run || run.native is var owner && !(owner.Enabled || owner.PartnerAway || owner.CaptureLevel != null)) return default;
        try { owner.Opens(chest); }
        catch (Exception ex) { run.Fail(ex); }
        return new(owner,NativeLoot.ChestSource(chest));
    }
    internal static SharedSource Mob(int id) => current is { ending:null } run && run.native is var owner && (owner.Enabled || owner.CaptureLevel != null)
        ? new(owner,NativeLoot.MobSource(id)) : default;
    // The guest is alone with this enemy. He may never have had a loot world in its room.
    internal static SharedSource KilledAlone() => current is { ending:null } run && !run.net.IsHost ? new(run.native,NativeLoot.AloneKill) : default;

    internal static void CommitExit(NetNode net, long sequence = 0)
    {
        if (current is not { ending: null } run || run.net != net) return;
        if (!run.exitCommitted)
        {
            run.candidate?.FenceExit();
        }
        run.exitCommitted = true;
        run.exitRoom = Game.Class.ME?.curLevel?.HashlinkPointer ?? IntPtr.Zero;
        run.native.PartnerAway = run.native.HostElsewhere = false;
        run.CloseWorld();
        if (run.candidate != null) run.native.DiscardChildren();
        run.native.Depart();
        if (run.aloneNotified || !run.PartnerGone) return;
        run.aloneNotified = true;
        DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
            SharedLootLobby.AloneNotice(TwinCells.UI.GameLanguage.IsRussian()));
    }

    // A checkpoint needs both players (SafeFloor). Say it once, when the host starts to leave floors without the partner.
    private bool aloneNotified;

    // M2 BETA1 B4: the player learns once per run, on each PC, that the mode fell back to Ordinary. Only the fault path
    // reaches this (a local OFF, a received LOOT_OFF, a reconnect after OFF); a later call of the same run is silent.
    private bool offNotified, faultDrained;
    private void CloseFaultedLink()
    {
        DisableAdmission();
        if (candidate != null) native.DiscardChildren();
        native.Quiesce(net.IsHost);
        net.LootEffectsPending = null;
        if (connection != null)
        {
            if (!net.IsHost) connection.LateReadyScope = channel.Scope;
            connection.LootOff = true;
        }
        if (offNotified) return;
        offNotified = true;
        DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
            SharedLootLobby.OffNotice(TwinCells.UI.GameLanguage.IsRussian()));
        Tell(SharedLootLobby.UnsavedNotice(TwinCells.UI.GameLanguage.IsRussian()));
    }

    private void CloseWorld()
    {
        native.Close();
        if (closed) return;
        closed = true;
        if (!net.RestartPending) channel.SendReceipts();
        channel.Disconnect();
        packet.Clear();
        singlePacket = null;
    }

    private void SyncWorld()
    {
        var link = net.LootLink;
        if (PairMode.Bound is { } pair && !pair.SameWorld(coop)) { End("new-pair-world"); return; }
        if (connection != link)
        {
            partnerAtTitle = null;
            partnerRoom = null;
            toldRoom = IntPtr.Zero;
            candidate?.ForgetExitReceipts();
            packet.Clear();
            singlePacket = null;
            if (link != null && PairMode.Bound?.CoopId != coop) { End("new-pair-world"); return; }
            connection = link;
            if (world.Valid && link != null && PairMode.Bound is { AwaitingLootHero:true } live) live.ResumeLiveHero(coop);
            if (candidate != null) orderedInbox = link == null ? null : net.LootInbox(link);
            channel.Disconnect();
            if (link is { LootOff: false } && channel.Faulted) { CloseFaultedLink(); channel.AnnounceFault(); }
        }
        if (channel.Faulted) { native.Enabled = false; return; }
        if (link == null || candidate != null && !world.Valid && PairMode.Bound?.AwaitingLootHero == true || !source.TryRead(out var next))
        {
            if (net.RestartPending && (candidate != null || net.IsHost))
            {
                if (net.IsHost) restartOrigins ??= native.AllOrigins();
                if (candidate != null) RetireAttempt();
            }
            CloseWorld();
            // Without a link no new floor is entered below. The exit is over once the host stands on another floor or room.
            if (exitCommitted && link == null && net.IsHost && source.TryRead(out next) && next != world) exitCommitted = false;
            return;
        }
        bool restarted = next.Restart != world.Restart && world.Valid;
        if (candidate != null && restarted)
        {
            saveRequested = fullSave = false;
            // A guest who was alone on the new floor before this ticket has begun the new attempt already.
            if (!channel.Runs(next.Restart)) RetireAttempt();
        }
        var active = Game.Class.ME?.curLevel;
        // A guest who took a rescue door comes back to the host's room under the epoch he already knows.
        if (exitCommitted && next == world && active != null && active.HashlinkPointer != exitRoom && SameLevel(active,level)) exitCommitted = false;
        if (active == null || active.destroyed || exitCommitted && next == world) { CloseWorld(); return; }
        if (next != world || !SameLevel(active,level))
        {
            if (net.IsHost && !restarted && !SameLevel(active,level)) candidate?.HostMoves();
            if (!next.Valid || active.map?.id?.ToString() != next.Ticket.Level ||
                BitConverter.DoubleToInt64Bits(active.map.seed) != BitConverter.DoubleToInt64Bits(next.Ticket.Seed))
            { CloseWorld(); return; }
            // A replacement native Level requires a fresh CSF epoch; never mint a second
            // set of occurrence ids under the previous ticket while publication catches up.
            if (next == world && level != null) { CloseWorld(); return; }
            if (candidate != null && (restarted && level?.HashlinkPointer == active.HashlinkPointer || !channel.PrepareAttempt(next)))
            { CloseWorld(); return; }
            var origins = restarted && world.Coop == next.Coop && world.Ticket.Level == next.Ticket.Level &&
                world.Ticket.Seed == next.Ticket.Seed ? restartOrigins ?? native.FloorOrigins : null;
            native.Restoring = LoadedOrigins(active,next.Ticket.Level) ?? origins;
            unsafeFloor = false;
            world = next;
            level = active;
            channel.Enter(next, link);
            native.Enabled = true;
            exitCommitted = false;
            native.Enter(active);
            SyncRooms();
            Log("world scope=" + channel.Scope);
        }
        else if (closed || boundLink != link)
        {
            if (closed && boundLink == link) channel.Reopen(next, link);
            else channel.Enter(next, link);
            native.Return(active);
            native.LiveLevel = active;
            native.Enabled = true;
            if (!net.IsHost) native.StartScan(active);
        }
        closed = false;
        restartOrigins = null;
        boundLink = link;
        native.LiveLevel = active;
    }

    // Origins of a loaded checkpoint. They name the main map of the floor, but a Continue can start in a room with another id.
    private static System.Collections.Immutable.ImmutableDictionary<long,string>? LoadedOrigins(Level active,string id)
    {
        if (PairMode.Bound is not { } pair) return null;
        if (pair.LoadedLootOrigins(id) == null && active.game?.subLevels is { } rooms)
            for (int i = 0; i < rooms.length; i++)
                if ((rooms.getDyn(i) as Level)?.map?.id?.ToString() is { } other && pair.LoadedLootOrigins(other) != null) { id = other; break; }
        return pair.TakeLoadedLootOrigins(id);
    }

    private static bool SameLevel(Level? a,Level? b) =>
        ReferenceEquals(a,b) || a != null && b != null && a.HashlinkPointer == b.HashlinkPointer;

    internal static System.Collections.Immutable.ImmutableDictionary<long,string>? SaveOrigins(string map)
    {
        if (current is not { ending:null } run || !run.net.IsHost) return null;
        if (run.world.Ticket.Level == null && PairMode.Bound is { } pair && pair.CoopId == run.coop)
            return pair.LoadedLootOrigins(map);
        if (run.world.Ticket.Level != map && !run.native.Remembers(map)) return null;
        var origins = run.native.AllOrigins();
        return origins.IsEmpty ? null : origins;
    }

    private NetNode.PairLink? boundLink;
    private int Author(LootSpawn item)
    {
        int id = channel.Author(item);
        if (channel.Faulted) native.Enabled = false;
        return id;
    }
    private void Retire(int id) => channel.Retire(id);
    private void Send(string line)
    {
        if (ending != null || connection == null || net.LootLink != connection) return;
        // Every emitted field is ASCII. Keep each reliable write inside the line byte ceiling as well.
        bool framed = line[^1] == '\n';
        int length = line.Length + (framed ? 0 : 1);
        if ((singlePacket?.Length ?? packet.Length) + length > LootWire.LineBytes) FlushPacket();
        if (framed && singlePacket == null && packet.Length == 0) { singlePacket = line; return; }
        if (singlePacket != null) { packet.Append(singlePacket); singlePacket = null; }
        packet.Append(line);
        if (!framed) packet.Append('\n');
        if (candidate == null && channel.TracePickups) Log("send tag=" + line[..line.IndexOf('|')]);
    }
    private void FlushPacket()
    {
        if (singlePacket == null && packet.Length == 0) return;
        if (ending == null && connection != null && net.LootLink == connection)
        {
            string body = singlePacket ?? packet.ToString();
            _ = candidate == null ? net.SendLineSafe(body) : net.SendLootPacket(connection,body);
        }
        singlePacket = null;
        packet.Clear();
    }
    private void Fail(Exception ex)
    {
        native.Enabled = false;
        channel.Fault(ex.GetType().Name + " " + ex.Message);
    }
    private void Log(string message) => ModEntry.Instance?.Logger.Information("[SharedLoot] {Receipt:l}", message);
}
