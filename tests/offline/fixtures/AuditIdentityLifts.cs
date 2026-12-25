using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.elevator;
using dc.hl.types;
using dc.hxd.res;
using dc.level;
using dc.level._LevelAudio;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using HaxeProxy.Runtime;

// NET13 LIFTA (audit C7). The bank lift and the castle lift on two seats. Every line between them is the product's own, with a delay.
// The game's side is transcribed from the pinned bytecode: MultiFloorElevator.onDistantTrigger f@23330 with onArrival f@23331,
// PurpleElevatorButton.onActivate f@24441, and onStep only while the platform moves (Entity.updatePositionXY f@949).
public static partial class PairNativeFixture
{
    const double StepPx = 10;
    static readonly int[] BankRows = { 9, 19, 29 };
    static int nativeSteps;
    static readonly List<string> liftFailures = new();
    public static bool NativeStep() { nativeSteps++; return false; }
    public static bool CallBank(MultiFloorElevator __instance, Interactive __0)
    {
        var door = (ElevatorDoor)__0;
        Set(__instance, Get<int>(__instance, "calls") + 1, "calls");
        Head(__instance, (door.cy + 1) * 24);
        return false;
    }
    // LevelAudio.playEventAt f@2914, playEventOn f@2915 and Event.holdWhile f@2933, as SimpleElevator.onActivate f@17642 calls them.
    static readonly List<string> liftSounds = new();
    static HlFunc<bool> chainsHeld;
    public static bool SoundAt(Sound __0, double __1, double __2) { liftSounds.Add(Get<string>(__0, "name") + $" at {__1:0},{__2:0}"); return false; }
    public static bool SoundOn(Sound __0, dc.Entity __1, ref Event __result)
    {
        liftSounds.Add(Get<string>(__0, "name") + $" on column {__1.cx}");
        __result = Blank<Event>();
        return false;
    }
    // Harmony cannot patch a method with a Ref parameter, so the call in the product is redirected.
    public static void HoldSound(Event chains, HlFunc<bool> held, Ref<bool> loop, Ref<double> fadeOut, HlAction<dc.hxd.snd.Channel> update)
    {
        liftSounds.Add($"held loop={loop.value} fade={chains.fadeInTime:0.0}".Replace(',', '.'));
        chainsHeld = held;
    }
    public static IEnumerable<CodeInstruction> HoldCall(IEnumerable<CodeInstruction> body)
    {
        foreach (var op in body)
        {
            if (op.operand is System.Reflection.MethodInfo { Name: "holdWhile" }) { op.opcode = OpCodes.Call; op.operand = typeof(PairNativeFixture).GetMethod(nameof(HoldSound)); }
            yield return op;
        }
    }
    public static bool Moves(Elevator __instance, ref bool __result) { __result = Foot(__instance) != __instance.ty; return false; }
    static Sound Named(string name) { var sound = Blank<Sound>(); Set(sound, name, "name"); return sound; }
    public static bool RaiseTop(Elevator __instance, int __0, ref int __result) { __instance.yTop = __0; __result = __0; return false; }
    static double Foot(Elevator lift) => (lift.cy + lift.yr) * 24;
    static void Head(Elevator lift, double end) { lift.ty = end; lift.moveDir = Foot(lift) < end ? 1 : -1; }
    static void Stand(Elevator lift, double foot)
    {
        // A lift that rests keeps yr=1 on the row of its floor.
        int row = (int)Math.Ceiling(foot / 24) - 1;
        lift.cy = row; lift.yr = foot / 24 - row;
    }

    sealed class LiftSeat
    {
        internal NetNode Net;
        internal InteractionSync Sync;
        internal int Id;
        internal Hero Hero;
        internal Level Level;
        internal MultiFloorElevator Bank;
        internal PurpleElevator Castle;
        internal PurpleElevatorButton Button;
        internal Hook_Elevator.hook_onStep Step;
        internal Action<List<InterElevatorEvent>> Rides;
        internal Action<List<InterElevatorStateEvent>> States;
        internal readonly List<(double At, string Line)> Inbox = new();
        internal int Sent, SentStates;
        // The largest move of a platform within one tick. A ride makes StepPx, a written position makes more.
        internal double Jump;
    }
    static LiftSeat Seat(bool host)
    {
        var seat = new LiftSeat { Id = host ? 1 : 2, Net = Node(host), Hero = Blank<Hero>(), Level = FixtureLevel(false) };
        typeof(NetNode).GetField("ID", All).SetValue(seat.Net, seat.Id);
        seat.Hero._level = seat.Level;
        T Lift<T>(int column, int top, int bottom, int row) where T : Elevator
        {
            var lift = AtFixture<T>(seat.Level);
            lift.cx = column; lift.yTop = top; lift.yBottom = bottom; lift.cWid = 4; lift.speed = 2;
            Stand(lift, (row + 1) * 24); lift.ty = (row + 1) * 24; lift.spr.x = column * 24; lift.spr.y = lift.ty;
            return lift;
        }
        seat.Bank = Lift<MultiFloorElevator>(60, BankRows[0], BankRows[^1], BankRows[0]);
        seat.Bank.elevatorDoors = VmList();
        foreach (int row in BankRows) { var door = AtFixture<ElevatorDoor>(seat.Level); door.cx = 55; door.cy = row; seat.Bank.elevatorDoors.push(door); }
        seat.Castle = Lift<PurpleElevator>(90, 20, 44, 44);
        seat.Button = AtFixture<PurpleElevatorButton>(seat.Level); seat.Button.cx = 94; seat.Button.cy = 12;
        seat.Level.lAudio = Blank<LevelAudio>();
        seat.Castle.sfxElevatorStart = Named("start"); seat.Castle.sfxElevatorLoop = Named("chains");
        var sync = seat.Sync = new InteractionSync(Blank<ModEntry>());
        var type = typeof(InteractionSync);
        type.GetField("_log", All).SetValue(sync, Serilog.Log.Logger);
        seat.Step = type.GetMethod("Hook_Elevator_onStep", All).CreateDelegate<Hook_Elevator.hook_onStep>(sync);
        seat.Rides = type.GetMethod("ApplyRemoteElevatorEvents", All).CreateDelegate<Action<List<InterElevatorEvent>>>(sync);
        seat.States = type.GetMethod("ApplyRemoteElevatorStateEvents", All).CreateDelegate<Action<List<InterElevatorStateEvent>>>(sync);
        return seat;
    }
    static void Enter(LiftSeat seat) { LobbySession.NetRef = seat.Net; ModEntry.me = seat.Hero; }

    // One game tick of a seat: its messages, then the lifts, then what it said about them.
    static void LiftTick(LiftSeat seat, LiftSeat other, double now, double delay)
    {
        Enter(seat);
        sentLines = new();
        double bank = Foot(seat.Bank), castle = Foot(seat.Castle);
        while (seat.Inbox.Count > 0 && seat.Inbox[0].At <= now)
        {
            seat.Net.HandleLine(seat.Inbox[0].Line, other.Id, out _);
            seat.Inbox.RemoveAt(0);
        }
        if (seat.Net.TryConsumeInterElevatorEvents(out var rides)) try { seat.Rides(rides); } finally { NetNode.ReleaseConsumedList(rides); }
        if (seat.Net.TryConsumeInterElevatorStateEvents(out var states)) try { seat.States(states); } finally { NetNode.ReleaseConsumedList(states); }
        foreach (var lift in new Elevator[] { seat.Bank, seat.Castle })
        {
            double foot = Foot(lift), rest = lift.ty - foot;
            if (rest == 0) continue;
            Stand(lift, foot + Math.Sign(rest) * Math.Min(StepPx, Math.Abs(rest)));
            lift.spr.y = Foot(lift);
            seat.Step(_ => { }, lift);
        }
        seat.Jump = Math.Max(seat.Jump, Math.Max(Math.Abs(Foot(seat.Bank) - bank), Math.Abs(Foot(seat.Castle) - castle)));
        foreach (var line in sentLines)
        {
            if (line.StartsWith("INTERELEVSTATE|", StringComparison.Ordinal)) seat.SentStates++; else if (line.StartsWith("INTERELEV|", StringComparison.Ordinal)) seat.Sent++;
            other.Inbox.Add((now + delay, line));
        }
        sentLines = null;
    }
    static void Note(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) liftFailures.Add(what);
    }

    static void AuditLifts()
    {
        Interactions();
        ModEntry.me = Blank<Hero>();
        Properties(typeof(dc.Entity), "cx cy xr yr destroyed");
        Properties(typeof(Elevator), "ty moveDir yTop yBottom xLeft xRight cWid speed sfxElevatorStart sfxElevatorLoop");
        Properties(typeof(MultiFloorElevator), "elevatorDoors");
        Properties(typeof(Level), "lAudio");
        Properties(typeof(Event), "fadeInTime");
        Stub(typeof(LevelAudio), "playEventAt", nameof(SoundAt));
        Stub(typeof(LevelAudio), "playEventOn", nameof(SoundOn));
        if (typeof(InteractionSync).GetMethod("PlayLiftStart", All) is { } sounds) Hooks.Patch(sounds, transpiler: new HarmonyMethod(typeof(PairNativeFixture), nameof(HoldCall)));
        Stub(typeof(Elevator), "isMoving", nameof(Moves));
        Stub(typeof(Elevator), "onStep", nameof(NativeStep));
        Stub(typeof(Elevator), "setYTop", nameof(RaiseTop));
        Stub(typeof(MultiFloorElevator).GetMethod("onDistantTrigger", All | System.Reflection.BindingFlags.DeclaredOnly), nameof(CallBank));

        LiftSeat host = null, guest = null;
        double clock = 0;
        void Fresh() { host = Seat(true); guest = Seat(false); clock = 0; nativeSteps = 0; liftSounds.Clear(); chainsHeld = null; }
        void Run(double delay, int ticks, Action<int> act = null)
        {
            for (int i = 0; i < ticks; i++, clock += 1000 / 30.0) { act?.Invoke(i); LiftTick(host, guest, clock, delay); LiftTick(guest, host, clock, delay); }
        }
        string Where(Func<LiftSeat, Elevator> lift) => $"host {Foot(lift(host)):0}, guest {Foot(lift(guest)):0}";

        foreach (int rtt in new[] { 30, 80, 200 })
        {
            double delay = rtt / 2.0;
            foreach (bool hostRides in new[] { false, true })
            {
                Fresh();
                var rider = hostRides ? host : guest;
                var partner = hostRides ? guest : host;
                string who = (hostRides ? "host" : "guest") + " rides, rtt=" + rtt;
                Run(delay, 5);
                Head(rider.Bank, (BankRows[2] + 1) * 24);
                double apart = 0;
                Run(delay, 60, _ => apart = Math.Max(apart, Math.Abs(Foot(host.Bank) - Foot(guest.Bank))));
                // The partner's lift makes the ride one way of the link and one tick later.
                Note(Foot(partner.Bank) == 720 && partner.Bank.ty == 720 && Get<int>(partner.Bank, "calls") == 1 && Get<int>(rider.Bank, "calls") == 0 &&
                     apart <= StepPx * (Math.Ceiling(delay / (1000 / 30.0)) + 1),
                    $"bank, {who}: the partner's lift makes the same ride once ({Where(s => s.Bank)}, at most {apart:0} px apart)");
                Note(host.Jump <= StepPx && guest.Jump <= StepPx && nativeSteps == 0 && host.SentStates + guest.SentStates == 0,
                    $"bank, {who}: nobody writes a platform position (largest move in a tick host {host.Jump:0}, guest {guest.Jump:0} px, {host.SentStates + guest.SentStates} positions sent)");
                Note(rider.Sent == 1 && partner.Sent == (hostRides ? 0 : 1), $"bank, {who}: one message for the ride, and one answer of the host ({rider.Sent}, {partner.Sent})");
                Head(partner.Bank, (BankRows[1] + 1) * 24);
                Run(delay, 60);
                Note(Foot(host.Bank) == 480 && Foot(guest.Bank) == 480, $"bank, {who}, the partner rides back one floor ({Where(s => s.Bank)})");

                Head(rider.Castle, 504);
                Run(delay, 20);
                double middle = Foot(partner.Castle);
                Head(rider.Castle, 1080);
                Run(delay, 60);
                Note(middle < 1080 && middle > 504 && Foot(partner.Castle) == 1080 && partner.Castle.ty == 1080, $"castle, {who}: the partner's lift turns round in the shaft as well (from {middle:0}, {Where(s => s.Castle)})");
                rider.Castle.yTop = 12; Head(rider.Castle, 312);
                Run(delay, 100);
                Note(Foot(partner.Castle) == 312 && partner.Castle.yTop == 12, $"castle, {who}: a button above the shaft raises the partner's lift too ({Where(s => s.Castle)}, top row {partner.Castle.yTop})");
                Note(host.Jump <= StepPx && guest.Jump <= StepPx && host.SentStates + guest.SentStates == 0, $"castle, {who}: nobody writes a platform position (largest move in a tick host {host.Jump:0}, guest {guest.Jump:0} px)");
            }
            // Both start in the same tick, to different floors.
            foreach (bool hostUp in new[] { false, true })
            {
                Fresh();
                Head(host.Bank, (BankRows[1] + 1) * 24); Head(guest.Bank, (BankRows[1] + 1) * 24);
                Run(delay, 40);
                Head(host.Bank, (BankRows[hostUp ? 0 : 2] + 1) * 24); Head(guest.Bank, (BankRows[hostUp ? 2 : 0] + 1) * 24);
                Run(delay, 80);
                Note(Foot(host.Bank) == Foot(guest.Bank) && Foot(host.Bank) != 480 && host.Sent + guest.Sent <= 6, $"bank, both press at once, rtt={rtt}: one floor for both ({Where(s => s.Bank)}, {host.Sent + guest.Sent} messages)");
            }
            // PurpleElevator.isReady f@17648 is always true, so the castle lift takes a new press in the shaft, before the host has
            // answered the one before.
            foreach (bool shaft in new[] { true, false })
            {
                int turned = 0, apart = 0, presses = 0;
                foreach (int count in new[] { 2, 3 })
                    for (int gap = 1; gap <= 9; gap++)
                    {
                        Fresh();
                        Head(guest.Castle, 504); Run(delay, shaft ? 20 : 90);
                        double end = 504; int last = (count - 1) * gap;
                        Run(delay, 100, i =>
                        {
                            if (i <= last && i % gap == 0) { end = end == 504 ? 1080 : 504; Head(guest.Castle, end); presses++; }
                            else if (guest.Castle.ty != end) { turned++; end = guest.Castle.ty; }
                        });
                        if (Foot(host.Castle) != Foot(guest.Castle) || Foot(guest.Castle) != (count == 2 ? 504 : 1080)) apart++;
                    }
                Note(turned == 0 && apart == 0 && presses == 45, $"castle, the guest presses again within 33 to 300 ms {(shaft ? "in the shaft" : "at the upper floor")}, rtt={rtt}: his platform turns only for him ({turned} other turns, {apart} rides ended apart)");
            }
            // The host presses into the guest's two presses. His own ride can turn the guest once more, but both end on one floor.
            int split = 0;
            for (int at = 0; at <= 12; at++)
            {
                Fresh();
                Head(guest.Castle, 504); Run(delay, 20);
                Run(delay, 120, i => { if (i == 0) Head(guest.Castle, 1080); if (i == 4) Head(guest.Castle, 504); if (i == at) Head(host.Castle, host.Castle.ty == 504 ? 1080 : 504); });
                if (Foot(host.Castle) != Foot(guest.Castle)) split++;
            }
            Note(split == 0, $"castle, the host presses in between, rtt={rtt}: one floor for both ({split} of 13 apart)");
        }

        // The bank door plays its own sounds. The castle lift has no native call that names a floor.
        Fresh();
        Head(host.Castle, 504); Run(100, 10);
        Note(liftSounds.SequenceEqual(new[] { "start at 2160,1080", "chains on column 90", "held loop=True fade=1.5" }) && chainsHeld?.Invoke() == true, "castle, the partner hears the start and the chains: " + string.Join(", ", liftSounds));
        Run(100, 120);
        Note(chainsHeld?.Invoke() == false && liftSounds.Count == 3, "castle, the chains end with the ride");

        // Rides from the time when the host was in another room are never answered. They must not hide what he does later.
        Fresh();
        Head(guest.Castle, 504); Run(1e9, 10); Head(guest.Castle, 1080); Run(1e9, 60);
        host.Inbox.Clear();
        if (typeof(InteractionSync).GetField("_openLiftEnds", All)?.GetValue(guest.Sync) is List<(Elevator Lift, double End, long At)> open)
        {
            Note(open.Count == 2, "two rides without an answer");
            for (int i = 0; i < open.Count; i++) open[i] = open[i] with { At = open[i].At - 1501 };
        }
        Head(host.Castle, 504); Run(0, 90);
        Note(Foot(guest.Castle) == 504 && Foot(host.Castle) == 504, $"a ride that nobody answered hides the host's next one for 1.5 s only ({Where(s => s.Castle)})");

        // What must not start a ride.
        Fresh();
        void Hear(LiftSeat seat, string line) { seat.Inbox.Add((clock, line)); Run(0, 3); }
        long sequence = 100;
        string Ride(double x, double y, string level = "Castle", int from = 1) => FormattableString.Invariant($"INTERELEV|{from}|{x}|{y}|{++sequence}|{level}");
        foreach (var (what, line) in new[] {
            ("a floor without a door", Ride(1440, 600)), ("a point between two floors", Ride(1440, 485)), ("another column", Ride(1500, 480)),
            ("another level", Ride(1440, 480, "Bank")), ("a castle floor under the shaft", Ride(2160, 1200)), ("a castle floor above the shaft without a button", Ride(2160, 240)) })
        {
            Hear(guest, line);
            Note(Get<int>(guest.Bank, "calls") == 0 && guest.Bank.ty == 240 && guest.Castle.ty == 1080 && guest.Castle.yTop == 20, "no ride to " + what);
        }
        string first = Ride(1440, 480);
        Hear(guest, first); Hear(guest, first);
        Run(0, 40);
        Head(guest.Bank, 240); Run(0, 40); Hear(guest, first);
        Note(Get<int>(guest.Bank, "calls") == 1 && Foot(guest.Bank) == 240, "a repeated message does not start a second ride");

        // The host's old position message, for a rider on another floor.
        Fresh();
        Head(guest.Bank, 720); Run(1e9, 60); guest.Jump = 0;
        guest.Inbox.Clear();
        Hear(guest, "INTERELEVSTATE|1|1440|240|900|1440|250|1|Castle"); Hear(guest, "INTERELEVSTATE|1|2160|1080|901|2160|1000|1|Castle");
        Note(Foot(guest.Bank) == 720 && Foot(guest.Castle) == 1080 && guest.Jump == 0, $"a position message does not pull the lift under the guest ({Foot(guest.Bank):0}, {Foot(guest.Castle):0})");

        // An ordinary lift outside part 19 keeps the old messages.
        Fresh();
        var plain = AtFixture<SimpleElevator>(host.Level);
        plain.cx = 20; plain.speed = 2; plain.yTop = 5; plain.yBottom = 20; plain.xLeft = 18; plain.xRight = 21; Stand(plain, 200);
        Enter(host); sentLines = new();
        host.Step(_ => { }, plain); host.Step(_ => { }, plain);
        Note(sentLines.Count == 2 && sentLines[0].StartsWith("INTERELEV|1|480|200|", StringComparison.Ordinal) && sentLines[1].StartsWith("INTERELEVSTATE|1|480|200|", StringComparison.Ordinal),
            "an ordinary lift sends what it sent before: " + string.Join(" ", sentLines));
        sentLines = null;
        // ... and hears them as before. With part 19 on, its prefix skips both calls for this type.
        Fresh();
        plain = AtFixture<SimpleElevator>(guest.Level);
        plain.cx = 20; plain.speed = 2; plain.yTop = 5; plain.yBottom = 20; plain.xLeft = 18; plain.xRight = 21; Stand(plain, 200); plain.spr.x = 480; plain.spr.y = 200;
        string ride = Ride(480, 200), later = Ride(480, 200);
        Hear(guest, ride); int one = nativeSteps;
        Hear(guest, ride); int same = nativeSteps;
        Hear(guest, later); Hear(guest, ride); int two = nativeSteps;
        Hear(guest, Ride(480, 200, "Bank")); Hear(guest, Ride(480, 200, from: 2));
        Note(one == 1 && same == 1 && two == 2 && nativeSteps == 2 && guest.Bank.ty == 240 && guest.Castle.ty == 1080, $"an ordinary lift steps once for each new message ({one}, {same}, {two}, {nativeSteps})");
        Hear(guest, "INTERELEVSTATE|1|480|200|950|480|260|1|Castle");
        double moved = Foot(plain);
        Hear(guest, "INTERELEVSTATE|1|480|260|949|480|300|1|Castle");
        Note(Math.Abs(moved - 260) < 1e-6 && Math.Abs(Foot(plain) - 260) < 1e-6, $"the host's position still moves an ordinary lift, an older one does not ({moved:0}, {Foot(plain):0})");

        Fresh();
        Enter(host); sentLines = new();
        Head(host.Bank, 720); host.Step(_ => { }, host.Bank);
        long bytes = Measure("lift-ride-step", () => host.Step(_ => { }, host.Bank), 20000);
        Note(sentLines.Count == 1 && bytes == 0, $"the steps of a ride after the first send nothing and allocate nothing ({sentLines.Count} sent, {bytes} bytes)");
        sentLines = null;
        if (liftFailures.Count > 0) throw new Exception($"{liftFailures.Count} lift checks failed");
    }
}
