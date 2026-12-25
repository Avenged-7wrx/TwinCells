using System;
using System.Collections.Generic;
using System.Globalization;
using dc.en;
using dc.tool.atk;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// The guest's strikes from the native hit to the host's verdict (docs/design/combat-authority.md, B56). Game thread only.
internal static partial class GuestStrikes
{
    // An expired strike no longer predicts HP. It is still sent, and a late verdict may still correct its number.
    private enum State : byte { Closed, Recorded, Open, Expired }

    private struct Strike
    {
        internal State State;
        internal uint Seq;
        internal Mob Owner;
        internal int Id, Generation;
        internal double X, Y;
        internal string Type;
        internal StrikeTerms Terms;
        // The level clock of its native frame, and what the item did to the enemy in that frame.
        internal double Frame;
        internal bool Lethal;
        internal Shove Shove;
        // The enemy has died or lost its binding. The strike still counts, but nothing here waits for its answer.
        internal bool Forgotten;
        // A boss or a part of one. It is not controlled here before the host's keyframe says so.
        internal bool Firm;
        // What this strike took from the enemy as far as MobsSynchronization.clientOpenDamage still counts it.
        internal int Removed;
        internal long Tick;
        // The printed value, with the plus sign that the game gives to a bonus, and the native text once it exists. Taken is what
        // the enemy has lost here by it: a boss has a soft cap, and offline the game prints the number in front of the cap.
        internal int Shown, Taken;
        internal bool Plus;
        internal PopDamage? Number;
        // The control effects that wait for the answer to this strike.
        internal readonly int Held => State is State.Recorded or State.Open && !Forgotten && !Firm ? Shove.Hold.Ids : 0;
    }

    private const int Capacity = 256;
    private static readonly Strike[] s_ring = new Strike[Capacity];
    // Local numbers of the strikes: [s_first, s_next) are in the ring, those from s_unsent on still wait for the wire.
    private static long s_first = 1, s_unsent = 1, s_next = 1;
    // The wire number belongs to one ticket of one connection.
    private static NetNode? s_net;
    private static ulong s_ticket;
    private static uint s_seq;
    private static bool s_draining;
    // The strike whose native feedback runs now.
    private static (long Number, nint Attack) s_showing;

    private static ref Strike At(long number) => ref s_ring[number % Capacity];

    // Tests replace the sample.
    internal static Func<NetNode, double?>? RttMilliseconds = static net => net.GuestRttMilliseconds();

    // The verdict is reliable, so the time only covers a lost line. Predicted HP and the kill mask share it.
    internal static double TimeoutMs(NetNode net) =>
        RttMilliseconds?.Invoke(net) is double rtt && double.IsFinite(rtt) ? Math.Clamp(3 * rtt, 1000, 3000) : 1000;

    // False while the wire cannot take a strike. A new ticket starts with an empty ring and number 1.
    internal static bool Ready(NetNode net)
    {
        ulong ticket = MobsSynchronization.StrikeTicket(net);
        if (ticket == 0) return false;
        if (ReferenceEquals(net, s_net) && ticket == s_ticket) return true;
        Clear();
        s_net = net;
        s_ticket = ticket;
        s_seq = 0;
        return true;
    }

    // The strikes lose their world. The numbers go on with the ticket, because the host refuses a repeated one.
    internal static void Cut(NetNode? net = null)
    {
        DropSlots();
        if (net == null || ReferenceEquals(net, s_net)) Clear();
    }

    private static void Clear()
    {
        MobsSynchronization.CutPushes();
        s_applied.Clear();
        if (s_first == s_next) return;
        // The first full keyframe of the new world takes away what the host has never confirmed.
        for (long number = s_first; number < s_next; number++)
            if (At(number).Held != 0) MobsSynchronization.ForgetAppliedAffects(At(number).Id);
        Array.Clear(s_ring);
        s_first = s_unsent = s_next;
        MobsSynchronization.CutOpenDamage();
    }

    // Returns the local number that the kill mask waits for.
    internal static long Record(Mob owner, int id, int generation, double x, double y, string type, in StrikeTerms terms,
        int removed, AttackData? attack)
    {
        while (s_first < s_next && At(s_first).State == State.Closed) s_first++;
        // Nobody answers a full ring. The oldest strike gives up its prediction.
        if (s_next - s_first == Capacity)
        {
            if (At(s_first).State != State.Expired) CombatCounters.StrikeExpired.Add();
            Close(s_first++, HitOutcome.Legacy, 0);
        }
        s_unsent = Math.Max(s_unsent, s_first);
        CombatCounters.Strikes.Add();
        At(s_next) = new()
        {
            State = State.Recorded, Owner = owner, Id = id, Generation = generation, X = x, Y = y, Type = type, Terms = terms,
            Removed = removed, Tick = Stopwatch.GetTimestamp(), Shown = attack?.finalDmg ?? terms.Dmg
        };
        if (removed > 0) MobsSynchronization.AddOpenDamage(owner, removed);
        return s_next++;
    }

    internal static long TickOf(long number) => At(number).Tick;

    internal static void Took(long number, int life) => At(number).Taken = life;

    // Called by every flush in front of an ordered line, so a strike never falls behind what the guest did later.
    internal static void Drain(NetNode net)
    {
        if (s_draining) return;
        if (s_sends) SendSlots(all: true);
        if (s_unsent == s_next || !ReferenceEquals(net, s_net)) return;
        ulong ticket = MobsSynchronization.StrikeTicket(net);
        if (ticket == 0) return; // a restart. The next ticket cuts them.
        if (ticket != s_ticket)
        {
            Ready(net);
            return;
        }
        s_draining = true;
        try
        {
            while (s_unsent < s_next)
            {
                long number = s_unsent++;
                ref var strike = ref At(number);
                if (strike.State == State.Closed) continue;
                var terms = strike.Shove.Into(strike.Terms);
                if (terms.Dmg == 0 && !terms.HasEffect)
                {
                    // The bumps of a strike without damage have cancelled each other.
                    Close(number, HitOutcome.Legacy, 0);
                    continue;
                }
                uint seq = s_seq + 1;
                var row = new NetNode.MobEventUpdate(strike.Id, strike.X, strike.Y, terms.Side,
                    NetNode.HitEvent.Strike(seq, terms), strike.Type, strike.Generation);
                if (MobSyncTrace.EntityDebug) MobSyncTrace.LogSendMobEvents("client", [row]);
                if (seq != 0 && net.SendCombatRow(row))
                {
                    s_seq = strike.Seq = seq;
                    if (strike.State == State.Recorded) strike.State = State.Open;
                    if ((terms.Kx | terms.Ky) != 0) CombatCounters.Push.Add();
                    if (terms.HasControl) CombatCounters.Cc.Add();
                    continue;
                }
                CombatCounters.Lost.Add();
                Close(number, HitOutcome.Legacy, 0);
            }
        }
        finally { s_draining = false; }
    }

    // The verdicts of this frame, before the states that already contain them.
    internal static void Settle(NetNode net, List<NetNode.MobHit> rows)
    {
        if (MobsSynchronization.StrikeTicket(net) != 0) Ready(net);
        int seat = net.id;
        var places = MobsSynchronization.GuestOrder.Hits;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Outcome == HitOutcome.Legacy) continue;
            if (row.UserId != seat) MobsSynchronization.ShowPartnerHit(row);
            else if (ReferenceEquals(net, s_net)) SettleOwn(row, i < places.Count ? places[i] : 0);
        }
    }

    // Place is the row's position in the reliable stream, or 0 if nobody has counted.
    private static void SettleOwn(in NetNode.MobHit row, long place)
    {
        while (s_first < s_unsent)
        {
            ref var strike = ref At(s_first);
            if (strike.State != State.Closed && strike.Seq > row.Seq) return; // its strike left the ring before
            if (strike.State != State.Closed && strike.Seq == row.Seq)
            {
                (row.Outcome switch
                {
                    HitOutcome.Hit => CombatCounters.Hits, HitOutcome.None => CombatCounters.None, _ => CombatCounters.Gone
                }).Add();
                CombatCounters.VerdictMs.Observe(Stopwatch.GetElapsedTime(strike.Tick).TotalMilliseconds);
                Correct(ref strike, row);
                Close(s_first++, row.Outcome, row.Hp, row.Time, place);
                return;
            }
            // The host answers in order, so nothing older will be answered any more.
            if (strike.State == State.Open) CombatCounters.Lost.Add();
            Close(s_first++, HitOutcome.Legacy, 0);
        }
    }

    // Legacy stands for no answer. Time is the host's clock of the strike.
    private static void Close(long number, HitOutcome outcome, int life, ulong time = 0, long place = 0)
    {
        ref var strike = ref At(number);
        var (state, owner, id, removed, held) = (strike.State, strike.Owner, strike.Id, strike.Removed, strike.Held);
        strike = default;
        if (state == State.Closed) return;
        if (held != 0) EndHold(owner, id, held, outcome == HitOutcome.Hit, place);
        MobsSynchronization.SettlePush(number, outcome == HitOutcome.Hit && life > 0, time);
        MobsSynchronization.CloseStrike(owner, id, number, removed, outcome, life);
    }

    // The mask of a killed enemy runs on the same clock and checks itself.
    internal static void Sweep(long now)
    {
        if (s_applied.Count != 0) DropTold();
        if (s_first == s_next && s_applied.Count == 0 || LobbySession.NetRef is not { IsHost: false } net) return;
        // Another link or ticket cuts them, even if nobody fights.
        if (!ReferenceEquals(net, s_net) || MobsSynchronization.StrikeTicket(net) is var ticket && ticket != 0 && ticket != s_ticket)
        {
            Clear();
            return;
        }
        double timeout = TimeoutMs(net);
        for (long number = s_first; number < s_next; number++)
        {
            ref var strike = ref At(number);
            if (strike.State is State.Closed or State.Expired) continue;
            if (Stopwatch.GetElapsedTime(strike.Tick, now).TotalMilliseconds < timeout) return;
            CombatCounters.StrikeExpired.Add();
            int removed = strike.Removed, held = strike.Held;
            strike.Removed = 0;
            strike.State = State.Expired;
            if (held != 0) EndHold(strike.Owner, strike.Id, held, applied: false, 0);
            MobsSynchronization.SettlePush(number, false, 0);
            if (removed > 0) MobsSynchronization.ReleaseOpenDamage(strike.Owner, removed);
        }
    }

    // The enemy died or lost its binding. Its strikes keep their place for the numbers.
    internal static void Forget(Mob owner)
    {
        s_applied.Remove(owner);
        for (long number = s_first; number < s_next; number++)
            if (ReferenceEquals(At(number).Owner, owner)) (At(number).Removed, At(number).Forgotten) = (0, true);
    }

    // The oldest strike on this enemy that the host can still answer, or 0.
    internal static long OldestOpen(Mob owner)
    {
        for (long number = s_first; number < s_next; number++)
            if (At(number).State is State.Recorded or State.Open && ReferenceEquals(At(number).Owner, owner)) return number;
        return 0;
    }

    // A strike without tag 13 breaks the ice of its enemy (#21278). The host has not answered this one yet.
    internal static bool BreaksIce(Mob owner)
    {
        for (long number = s_first; number < s_next; number++)
            if (At(number).State is State.Recorded or State.Open && ReferenceEquals(At(number).Owner, owner) &&
                At(number).Terms is { Dmg: > 0 } terms && !terms.Has(13)) return true;
        return false;
    }

    // ---- the number over the enemy ----

    internal static (long Number, nint Attack) Show(long number, AttackData attack)
    {
        var outer = s_showing;
        s_showing = (number, attack.HashlinkPointer);
        return outer;
    }

    internal static void EndShow((long Number, nint Attack) outer) => s_showing = outer;

    // Entity.popDamage prints finalDmg and gives every number an object of its own. Numbers are never merged.
    private static PopDamage Hook__PopDamage_create(Hook__PopDamage.orig_create orig, dc.Entity e, AttackData attack, int index,
        Ref<bool> critical, Hashlink.Virtuals.virtual_chars_font_ font)
    {
        var text = orig(e, attack, index, critical, font);
        long number = s_showing.Number;
        if (number < s_first || number >= s_next || text == null || attack == null || attack.HashlinkPointer != s_showing.Attack)
            return text!;
        ref var strike = ref At(number);
        strike.Number = text;
        strike.Plus = attack.dmgBonusMul > 1 || attack.dmgScaledAdd > 0;
        return text;
    }

    // A killing blow and an enemy that is gone keep their number.
    private static void Correct(ref Strike strike, in NetNode.MobHit row)
    {
        int damage = row.Terms.Dmg;
        // The verdict names what the host's enemy has lost. If it is the same here, the number is the one of the offline game.
        if (row.Outcome == HitOutcome.Gone || row.Outcome == HitOutcome.Hit && row.Hp <= 0 || damage == strike.Shown ||
            damage > 0 && damage == strike.Taken) return;
        if (row.Outcome == HitOutcome.Hit) CombatCounters.Mismatch.Add();
        try
        {
            if (strike.Number is { destroyed: false, text: { } text })
            {
                text.set_text((damage.ToString(CultureInfo.InvariantCulture) + (strike.Plus && damage > 0 ? "+" : "")).AsHaxeString());
                return;
            }
        }
        catch (Exception) { /* A retired text must never stop a verdict. */ }
        CombatCounters.NumberSkipped.Add();
    }
}
