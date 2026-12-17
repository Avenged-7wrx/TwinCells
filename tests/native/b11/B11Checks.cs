using System;
using System.Collections.Generic;

public static class B11Checks
{
    static int checks;
    static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        checks++;
    }

    public static void Run()
    {
        var old = Environment.GetEnvironmentVariable("COOP_PROBE");
        try
        {
            foreach (string value in new[] { null, "0", "true", "01", " 1" })
            {
                Environment.SetEnvironmentVariable("COOP_PROBE", value);
                foreach (string action in B11.Actions)
                {
                    bool entered = false;
                    Check(!B11.Allow(action, "client", () => { entered = true; return "client"; }) && !entered,
                        "disabled actions must not even read the live seat");
                }
            }
            Environment.SetEnvironmentVariable("COOP_PROBE", "1");
            foreach (string action in B11.Actions)
            {
                Check(!B11.Allow(action, "host", () => "client") && !B11.Allow(action, "client", () => "host"),
                    "role mismatch");
                Check(!B11.Allow(action, "", () => ""), "no seat");
                Check(B11.Allow(action, "client", () => "client"), "client");
                Check(B11.Allow(action, "host", () => "host") == (action != "b11-drop"), "host");
            }
            Check(!B11.Allow("unknown", "client", () => "client"), "unknown");
            Console.WriteLine("PASS permission checks=" + checks);
            Door();
            Reconnect();
            Fight();
            Console.WriteLine("PASS B11 checks=" + checks);
        }
        finally { Environment.SetEnvironmentVariable("COOP_PROBE", old); }
    }

    static void Door()
    {
        var trace = new List<string>();
        var race = new DoorTrial("p1", "floor:1", "floor:2", trace.Add);
        var order = new List<string>();
        race.Touch(id => { order.Add(id); return true; }, () => order.Add("ready"));
        Check(string.Join(",",order) == "floor:1,floor:2,ready", "claims before ready");
        int deliveries = 0;
        Action deliver = () => deliveries++;
        Check(!race.Hold("floor:1","p:1",deliver) && !race.Hold("other:2","p:2",deliver), "only second exact id");
        Check(race.Hold("floor:2","p:2",deliver), "second accepted");
        Check(race.Hold("floor:2","p:2",deliver) && !race.Hold("floor:2","p:3",deliver), "only identical retry held");
        Check(!race.Release(false) && deliveries == 0, "before fence");
        Check(race.Release(true) && !race.Release(true) && deliveries == 1, "one release");
        Check(!race.Hold("floor:2","p:2",deliver), "normal idempotent replay after release");
        Check(!race.Denied("floor:2","p:2","closed","A"), "a denial alone is not P1");
        Check(!race.WitnessFence(0,"p:2") && !race.WitnessFence(1,"p:3") &&
            race.WitnessFence(1,"p:2") && !race.WitnessFence(1,"p:2"), "one matching guest fence");
        Check(!race.Denied("floor:2","p:3","closed","A") && !race.Denied("floor:2","p:2","busy","A"),
            "wrong terminal");
        Check(race.Denied("floor:2","p:2","closed","A") && !race.Denied("floor:2","p:2","closed","A"), "true closed A");
        Check(!race.Dispatch(100, 119, 1000, 20, () => order.Add("early")), "delay");
        Check(race.Dispatch(100, 120, 1000, 20, () => order.Add("host")) &&
            !race.Dispatch(100, 121, 1000, 20, () => order.Add("again")), "one host activation");
        Check(!DoorTrial.InWindow(10000,11000,12499,100000) && DoorTrial.InWindow(10000,11000,12500,100000)
            && DoorTrial.InWindow(10000,11000,13000,100000) && !DoorTrial.InWindow(10000,11000,13001,100000),
            "unrounded inclusive bounds");
        Check(!DoorTrial.InWindow(100,130,126,1000) && !DoorTrial.InWindow(0,0,26,1000), "reject missing or reversed");
        var window = new DoorTrial("window","f:1","f:2",trace.Add);
        Check(!window.Hold("f:2","p:2",deliver), "window has no delay injection");
        long clock = 103;
        int Drive(DoorTrial d, int ack) => d.DriveWindow(100,1000,()=>clock,
            ()=>clock >= ack && !DoorTrial.TooEarly(100,clock,1000),()=>clock++);
        Check(Drive(race,103) == 0, "no extra pumps for p1");
        Check(Drive(window,110) > 0 && clock == 125, "early positive rechecked at 25");
        Check(Drive(window,129) > 0 && clock == 129, "still require ACK");
        Check(Drive(window,155) > 0 && clock == 131 && Drive(window,155) == 0, "late ACK is a miss");
        Check(window.DriveWindow(100,1000,()=>101,()=>false,()=>{}) == 32, "work bound");
        bool pressed = false;
        try { window.Touch(id => id == "f:1", () => pressed = true); }
        catch (InvalidOperationException) { }
        Check(!pressed, "no press on rejected contact");
        var cancel = new DoorTrial("p1","f:1","f:2",trace.Add);
        cancel.Hold("f:2","p:2",deliver);
        cancel.Release(true);
        Check(deliveries == 2, "cancel returns pending claim");
        Console.WriteLine("PASS door contact order, one deferred delivery, matching denial, window ticks");
    }

    static void Reconnect()
    {
        foreach (var steam in new[]{ false, true })
        {
            var trace = new List<string>();
            int tcp = 0, p2p = 0, joins = 0;
            var old = new object();
            var before = new Wallet(old,"scope",4,22,22);
            var detached = new Wallet(null,"scope",4,22,22);
            Check(before.SameValues(detached) && !before.Kept(detached) && !before.Kept(before),
                "retained host ledger alone is not a successful rejoin");
            var test = new LinkTrial(before, steam, trace.Add);
            test.Drop(() => tcp++, () => p2p++, () => joins++);
            Check(tcp == (steam ? 0 : 1) && p2p == (steam ? 1 : 0), "one transport only");
            test.Poll(false, false);
            Check(joins == 0 && !test.Compare(before), "stale link is not reconnected");
            test.Poll(true, false);
            Check(joins == 0, "wait for previous session teardown and title");
            test.Poll(true, true);
            test.Poll(true, true);
            Check(joins == 1, "one reconnect");
            Check(!test.Compare(new Wallet(new object(),"other",4,22,22)), "different scope");
            Check(!test.Compare(new Wallet(new object(),"scope",3,22,22)), "lost revision");
            Check(!test.Compare(new Wallet(new object(),"scope",4,21,21)), "lost bank");
            Check(!test.Compare(new Wallet(new object(),"scope",4,22,0)), "projection mismatch");
            Check(test.Compare(new Wallet(new object(),"scope",4,22,22)), "same wallet new link");
            Console.WriteLine("PASS simulated " + (steam ? "steam" : "tcp") + " rev=4 bank=22 -> rev=4 bank=22");
        }
    }

    static void Fight()
    {
        foreach (var choice in new[]{("Behemoth","Bridge"),("TimeKeeper","TopClockTower"),("KingsHand","Throne")})
        {
            var entry = new BossTrial(choice.Item1,"host",_=>{});
            int presses = 0;
            entry.Enter("transition",choice.Item2,()=>presses++);
            entry.Enter(choice.Item2,choice.Item2,()=>presses++);
            try { entry.Enter("transition","other",()=>presses++); }
            catch (ArgumentException) { }
            Check(presses==1, "one activation for the selected destination");
        }
        foreach (string role in new[]{"host","client"})
        {
            var trace = new List<string>();
            var fight = new BossTrial("Behemoth",role,trace.Add);
            int moves = 0;
            fight.Sample(17,100,0,true,true,()=>moves++);
            Check(moves==0 && !fight.Started,"wait through intro");
            fight.Sample(17,100,0,false,false,()=>moves++);
            fight.Sample(17,100,0,false,false,()=>moves++);
            Check(moves == 1 && !fight.Started, "single approach, no fake start");
            fight.Sample(17,100,0,true,false,()=>moves++);
            fight.Sample(17,80,1,true,false,()=>moves++);
            fight.Sample(17,60,1,true,false,()=>moves++);
            Check(fight.Started && !fight.Ended && trace.FindAll(s=>s.Contains(" phase ")).Count == 2, "phase edges");
            Check(trace.FindAll(s=>s.Contains(" damage ")).Count == 1, "first observed loss of HP");
            fight.Sample(17,1,2,true,true,()=>moves++);
            Check(!fight.Ended, "death animation is not terminal");
            fight.Death(99);
            Check(!fight.Ended, "wrong actor");
            fight.Death(17);
            fight.Death(17);
            Check(fight.Ended && trace.FindAll(s=>s.Contains(" end ")).Count == 1, "one witnessed end");
            var next = new BossTrial("TimeKeeper",role,_=>{});
            next.Sample(20,100,0,true,false,()=>{});
            next.Sample(21,80,1,true,false,()=>{});
            next.Death(20);
            Check(!next.Ended,"a phase successor is still fighting");
            next.Death(21);
            Check(next.Ended,"successor can finish");
            Console.WriteLine("PASS simulated boss " + role + " phases=0,1,2 end=1");
        }
    }
}
