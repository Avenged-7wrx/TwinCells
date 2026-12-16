using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using Steamworks;

public static partial class PairNativeFixture
{
    static void DispatchFixtureLine(NetNode node,string line,int sender,object endpoint=null)
    {
        var route=typeof(NetNode).GetMethod("DispatchTransportLine",All);
        ((ValueTask)route.Invoke(node,new object[]{line,(int?)sender,endpoint})).GetAwaiter().GetResult();
    }
    static void DrainFixtureInbox(NetNode node)
    {
        int count=0;
        while(node.RunOneReceive(false)!=null)
            if(++count>40) throw new Exception("inbox did not empty");
    }
    static readonly List<string> departRelays=new();
    public static bool CaptureDepartRelay(string __1,ref Task __result)
    {
        if(__1.StartsWith("INTER",StringComparison.Ordinal)) departRelays.Add(__1.TrimEnd());
        __result=Task.CompletedTask;
        return false;
    }
    static void CheckDepartedActivations(NetNode host,object sender,
        Action<List<InterPressurePlateEvent>> plate,Action<List<InterElevatorEvent>> lift)
    {
        var second=(NetNode.SteamClientConnection)sender;
        second.TryCompleteHandshake();
        var third=new NetNode.SteamClientConnection(new CSteamID(73),3);
        third.TryCompleteHandshake();
        var peers=(IDictionary)typeof(NetNode).GetField("_steamClients",All).GetValue(host);
        peers[3]=third;
        typeof(NetNode).GetField("ID",All).SetValue(host,1);
        Stub(typeof(NetNode),"SendLineToSteamClientSafe",nameof(CaptureDepartRelay));
        DispatchFixtureLine(host,"INTERPLATE|2|320|192|7|Castle",2,second);
        DispatchFixtureLine(host,"INTERELEV|2|240|192|7|Castle",2,second);
        DrainFixtureInbox(host);
        Check(departRelays.Count==2,"host forwarded the admitted plate and lift to the third peer");
        DispatchFixtureLine(host,"BYE",2,second);
        DrainFixtureInbox(host);
        var used=(HashSet<int>)typeof(NetNode).GetField("_usedClientIds",All).GetValue(host);
        Check(SpinWait.SpinUntil(()=>{lock(used)return !used.Contains(2);},3000),"real BYE releases sender before next hero update");
        static void Apply(NetNode n,Action<List<InterPressurePlateEvent>> p,Action<List<InterElevatorEvent>> l)
        {
            if(n.TryConsumeInterPressurePlateEvents(out var ps))
                try{p(ps);}finally{NetNode.ReleaseConsumedList(ps);}
            if(n.TryConsumeInterElevatorEvents(out var es))
                try{l(es);}finally{NetNode.ReleaseConsumedList(es);}
        }
        Apply(host,plate,lift);
        Apply(host,plate,lift);
        int hostPlate=plateEdges,hostLift=liftSteps;
        var observer=Node(false);
        typeof(NetNode).GetField("ID",All).SetValue(observer,3);
        var view=new InteractionSync(Blank<ModEntry>());
        typeof(InteractionSync).GetField("_log",All).SetValue(view,Serilog.Log.Logger);
        var p=typeof(InteractionSync).GetMethod("ApplyRemotePressurePlateEvents",All).CreateDelegate<Action<List<InterPressurePlateEvent>>>(view);
        var l=typeof(InteractionSync).GetMethod("ApplyRemoteElevatorEvents",All).CreateDelegate<Action<List<InterElevatorEvent>>>(view);
        foreach(var line in departRelays) observer.HandleLine(line,1,out _);
        Apply(observer,p,l);
        Apply(observer,p,l);
        int remotePlate=plateEdges-hostPlate,remoteLift=liftSteps-hostLift;
        Console.WriteLine($"DISCONNECT host-plate={hostPlate} host-lift={hostLift} observer-plate={remotePlate} observer-lift={remoteLift} forwarded={departRelays.Count}");
        Check(remotePlate==1 && remoteLift==1,"observer applied exactly one of each relayed interaction");
        Check(hostPlate==1 && hostLift==1,"host applied the same two accepted activations after the sender disconnected");
    }
}
