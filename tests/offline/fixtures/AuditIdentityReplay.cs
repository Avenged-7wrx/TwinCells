using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.elevator;
using dc.hl.types;
using HarmonyLib;
using TwinCells.Platform;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using Steamworks;

public static partial class PairNativeFixture
{
    static int liftSteps;
    static bool departBeforeUpdate;
    static void AuditP1Depart() { departBeforeUpdate=true; AuditP1(); }
    public static bool RecordStep() { liftSteps++; return false; }
    static void AuditP1()
    {
        var sync=Interactions();
        CheckActivationWire();
        var apply=typeof(InteractionSync).GetMethod("ApplyRemotePressurePlateEvents",All)
            .CreateDelegate<Action<List<InterPressurePlateEvent>>>(sync);
        var host=Node(true);
        var level=FixtureLevel(false);ModEntry.me=Blank<Hero>();ModEntry.me._level=level;
        AtFixture<PressurePlate>(level);
        Properties(typeof(dc.Entity),"cx cy xr yr");
        var elevator=AtFixture<MultiFloorElevator>(level);
        elevator.cx=10;elevator.cy=8;
        // INTERELEV names the floor row 7 of this lift. The counted call never moves it, so every accepted message calls again.
        Properties(typeof(Elevator),"ty");Properties(typeof(MultiFloorElevator),"elevatorDoors");
        elevator.elevatorDoors=VmList();
        var door=AtFixture<ElevatorDoor>(level);door.cy=7;elevator.elevatorDoors.push(door);
        Stub(typeof(MultiFloorElevator).GetMethod("onDistantTrigger",All|BindingFlags.DeclaredOnly),nameof(RecordStep));
        using var rows=new System.IO.StreamReader(typeof(NetNode).Assembly.GetManifestResourceStream("TwinCells.PatchMethods.tsv"));
        PatchCounters.Configure(PatchCounterLayout.Parse(rows.ReadToEnd().Split('\n')),false);
        HookHub.Begin(ModuleId.SyncFixes);
        HookHub.Patch(ModuleId.SyncFixes,Hooks,typeof(InteractionSync).GetMethod("TryApplyElevatorRemoteActivation",All),
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),"SkipLegacySimpleElevator"));
        HookHub.Commit(ModuleId.SyncFixes);
        typeof(CoopSyncFixes).GetField("ElevatorModuleInitialized",All).SetValue(null,true);
        var lift=typeof(InteractionSync).GetMethod("ApplyRemoteElevatorEvents",All)
            .CreateDelegate<Action<List<InterElevatorEvent>>>(sync);
        var take=typeof(NetNode).GetMethod("TryTakeNextUnusedClientId",All);
        var peers=(IDictionary)typeof(NetNode).GetField("_steamClients",All).GetValue(host);
        var ids=(IDictionary)typeof(NetNode).GetField("_steamClientIdsBySteam",All).GetValue(host);
        var peerType=typeof(NetNode).GetNestedType("SteamClientConnection",All);
        object Join(ulong identity)
        {
            var args=new object[]{0};
            Check((bool)take.Invoke(host,args) && (int)args[0]==2,"slot 2 assigned");
            var connection=Activator.CreateInstance(peerType,new object[]{new CSteamID(identity),2});
            peers[2]=connection;ids[identity]=2;
            return connection;
        }
        var relayed=new List<(string plate,string lift)>();
        void Pulse(long sequence)
        {
            host.HandleLine($"INTERPLATE|2|320|192|{sequence}|Castle",2,out var forward);
            if(host.TryConsumeInterPressurePlateEvents(out var batch))
                try{apply(batch);}finally{NetNode.ReleaseConsumedList(batch);}
            Console.WriteLine($"OBS plate raw={sequence} relay={forward?.TrimEnd()} edges={plateEdges}");
            host.HandleLine($"INTERELEV|2|240|192|{sequence}|Castle",2,out var liftLine);
            if(host.TryConsumeInterElevatorEvents(out var lifts))
                try{lift(lifts);}finally{NetNode.ReleaseConsumedList(lifts);}
            Console.WriteLine($"OBS lift raw={sequence} relay={liftLine?.TrimEnd()} steps={liftSteps}");
            relayed.Add((forward.TrimEnd(),liftLine.TrimEnd()));
        }
        var previous=Join(31);
        if (departBeforeUpdate) { CheckDepartedActivations(host,previous,apply,lift); return; }
        Pulse(7); Pulse(7);
        Check(plateEdges==1 && liftSteps==1,"first sender activates the native plate and the bank lift once");
        Measure("plate-packet-and-apply",()=>{
            host.HandleLine("INTERPLATE|2|320|192|7|Castle",2,out _);
            if(host.TryConsumeInterPressurePlateEvents(out var batch))
                try{apply(batch);}finally{NetNode.ReleaseConsumedList(batch);}
        },10000);
        Measure("elevator-packet-and-apply",()=>{
            host.HandleLine("INTERELEV|2|240|192|7|Castle",2,out _);
            if(host.TryConsumeInterElevatorEvents(out var batch))
                try{lift(batch);}finally{NetNode.ReleaseConsumedList(batch);}
        },10000);
        typeof(NetNode).GetMethod("CleanupHostSteamClient",All).Invoke(host,new[]{previous});
        Join(32);
        var guard=(long)Convert.ToInt64(typeof(InteractionSync).GetField("RemotePlateRetriggerGuardMs",All).GetRawConstantValue());
        Thread.Sleep((int)guard+20);
        Pulse(1);Pulse(1);
        Check(plateEdges==2 && liftSteps==2,"replacement activates the same host plate and bank lift once");
        var observer=Node(false);
        var receiveSync=new InteractionSync(Blank<ModEntry>());
        typeof(InteractionSync).GetField("_log",All).SetValue(receiveSync,Serilog.Log.Logger);
        var receivePlate=typeof(InteractionSync).GetMethod("ApplyRemotePressurePlateEvents",All)
            .CreateDelegate<Action<List<InterPressurePlateEvent>>>(receiveSync);
        var receiveLift=typeof(InteractionSync).GetMethod("ApplyRemoteElevatorEvents",All)
            .CreateDelegate<Action<List<InterElevatorEvent>>>(receiveSync);
        void Observe((string plate,string lift) frames)
        {
            observer.HandleLine(frames.plate,1,out _);
            if(observer.TryConsumeInterPressurePlateEvents(out var ps))
                try{receivePlate(ps);}finally{NetNode.ReleaseConsumedList(ps);}
            observer.HandleLine(frames.lift,1,out _);
            if(observer.TryConsumeInterElevatorEvents(out var es))
                try{receiveLift(es);}finally{NetNode.ReleaseConsumedList(es);}
        }
        Observe(relayed[0]);Observe(relayed[1]);
        Thread.Sleep((int)guard+20);
        Observe(relayed[2]);Observe(relayed[3]);
        Check(plateEdges==4 && liftSteps==4,"an independent observer accepts both connections and suppresses both replays");
        Thread.Sleep((int)guard+20);
        Observe(relayed[0]);Observe(relayed[2]);
        Check(plateEdges==4 && liftSteps==4,"delayed old and replacement replays produce no native edges");
        observer=Node(false);
        Thread.Sleep((int)guard+20);
        Observe(relayed[0]);Observe(relayed[0]);
        Check(plateEdges==5 && liftSteps==5,"same observer accepts a new host starting lower on the same fixtures");
    }

    static void CheckActivationWire()
    {
        // Protocol-102 canonical fields and legacy X|Y, with the B16 HOST-04 coordinate bounds.
        var cases=new (string wire,string body,int? client,int? anonymous)[]{
            ("320|192","320|192|0|",2,0),("3|320|192","320|192|0|",3,3),
            ("bad|0|3|no|Castle","0|3|0|Castle",2,null),
            ("-2|-0|1e2|-4| Castle ","-0|100|-4|Castle",null,null),
            ("3|1.5|-0.25|+8| Cas\rt\nle |tail","1.5|-0.25|8|Castle",3,3),
            ("2|NaN|Infinity|9223372036854775807|L",null,null,null),
            ("2|10000000|-10000000|9223372036854775807|L","10000000|-10000000|9223372036854775807|L",2,2),
            ("2|1|2|9223372036854775807|L","1|2|9223372036854775807|L",2,2),
            ("2|1|2|9223372036854775808|L|tail","1|2|0|L",2,2),
            (" 2 | -1.25e1 | 2.50 | 8 | L ","-12.5|2.5|8|L",2,2),
            ("2|1|2||","1|2|0|",2,2),("3|1|2|0||tail","1|2|0|",3,3),
            ("",null,null,null),("|",null,null,null),("2|bad|3|9|L",null,null,null),
            ("2|3||9|L",null,null,null),("1,5|2",null,null,null)
        };
        var original=System.Globalization.CultureInfo.CurrentCulture;
        int checkedCount=0;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture=System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
            foreach(bool host in new[]{true,false})
            {
                var node=Node(host);
                foreach(bool known in new[]{true,false})
                    foreach(bool plate in new[]{true,false})
                        foreach(var example in cases)
                        {
                            var verb=plate?"INTERPLATE":"INTERELEV";
                            int? id=known?(host && example.body!=null?2:example.client):example.anonymous;
                            var expected=id.HasValue?FormattableString.Invariant($"{id}|{example.body}"):null;
                            bool handled=node.HandleLine(verb+"|"+example.wire,known?2:null,out var forward);
                            string queued=null;
                            if(plate && node.TryConsumeInterPressurePlateEvents(out var plates))
                                try { var e=plates[0];queued=FormattableString.Invariant($"{e.UserId}|{e.X}|{e.Y}|{e.Sequence}|{e.LevelId}"); }
                                finally { NetNode.ReleaseConsumedList(plates); }
                            if(!plate && node.TryConsumeInterElevatorEvents(out var lifts))
                                try { var e=lifts[0];queued=FormattableString.Invariant($"{e.UserId}|{e.X}|{e.Y}|{e.Sequence}|{e.LevelId}"); }
                                finally { NetNode.ReleaseConsumedList(lifts); }
                            var relay=host && known && expected!=null?verb+"|"+expected+"\n":null;
                            if(!handled || queued!=expected || forward!=relay)
                                throw new Exception($"Activation compatibility: {verb} host={host} sender={known} wire=[{example.wire}] queued=[{queued}] expected=[{expected}] relay=[{forward}]");
                            checkedCount++;
                        }
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture=original; }
        Check(checkedCount==136,"136 activation vectors check rejection, queued fields and exact relay bytes under a non-invariant culture");
    }

}
