using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using Steamworks;
using TwinCells.Pairs;

// Only the managed bridge and packet queue exist. No transport constructor or Steam API is called.
public class PairSteamFixture : DispatchProxy
{
    const ulong Local=0x0110000100000000UL+39734273, Peer=Local+1, Other=Local+2;
    const BindingFlags Instance=BindingFlags.Instance|BindingFlags.NonPublic;
    readonly Queue<SteamP2PWorkerPacket> packets=new();
    protected override object Invoke(MethodInfo method,object[] arguments)
    {
        if (method.Name=="get_LocalSteamId") return Local;
        if (method.Name=="TryReadPacket")
        {
            if (!packets.TryDequeue(out var packet)) throw new EndOfStreamException("fixture packet queue drained");
            arguments[0]=packet;
            return true;
        }
        throw new Exception("Unexpected Steam fixture call "+method.Name);
    }
    static void Check(bool success,string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("PASS steam-pair "+label);
    }
    static bool Refused(Action operation)
    {
        try { operation(); return false; }
        catch (InvalidDataException) { return true; }
        catch (InvalidOperationException) { return true; }
    }
    public static void Run()
    {
        var bridge=Create<ISteamP2PBridge,PairSteamFixture>();
        var recorder=(PairSteamFixture)(object)bridge;
        var node=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        void Field(string name,object value) => typeof(NetNode).GetField(name,Instance).SetValue(node,value);
        void Packet(ulong source,int channel)
        {
            recorder.packets.Enqueue(new SteamP2PWorkerPacket(source,channel,""));
            var loop=typeof(NetNode).GetMethod("SteamBridgeLoopCore",Instance);
            var task=(Task)loop.Invoke(node,new object[]{CancellationToken.None});
            try { task.GetAwaiter().GetResult(); throw new Exception("fixture packet queue never drained"); }
            catch (EndOfStreamException) { }
        }
        Field("_role",NetRole.Client); Field("_useSteamTransport",true);
        Field("_steamHostId",new CSteamID(Peer)); Field("_steamBridge",bridge);
        LobbySession.NetRef=node;
        PairMode.Request();
        try
        {
            Packet(Other,1); Packet(Peer,0);
            Check(Refused(()=>node.VerifiedSteamPair(Peer,1,Peer,true)),"wrong P2P sender and wrong channel cannot establish host identity");
            Packet(Peer,1);
            var verified=node.VerifiedSteamPair(Peer,1,Peer,true);
            Check(verified.Local==PlayerId.Steam(Local) && verified.Peer==PlayerId.Steam(Peer),"actual P2P host packet establishes stable client pair");
            Check(Refused(()=>node.VerifiedSteamPair(Other,1,Peer,true)) && Refused(()=>node.VerifiedSteamPair(Peer,1,Other,true)) &&
                Refused(()=>node.VerifiedSteamPair(Peer,1,Peer,false)),"claim, lobby owner and membership independently checked");
            Field("_role",NetRole.Host); Field("_clientsLock",new object());
            using var remote=new NetNode.SteamClientConnection(new CSteamID(Peer),2);
            var registered=new Dictionary<int,NetNode.SteamClientConnection>{{2,remote}};
            Field("_steamClients",registered);
            Check(node.VerifiedSteamPair(Peer,2,Local,true).Key==verified.Key &&
                Refused(()=>node.VerifiedSteamPair(Other,2,Local,true)) && Refused(()=>node.VerifiedSteamPair(Peer,3,Local,true)),
                "host binds identity to registered transport connection and slot");
            LobbySession.NetRef=null;
            Check(Refused(()=>node.VerifiedSteamPair(Peer,2,Local,true)),"retired network session cannot prove a peer");
        }
        finally { LobbySession.NetRef=null; PairMode.Leave(); }
        // Real framed admission and send guards, prior to store binding, on the two network paths.
        PairMode.Request();
        try
        {
            LobbySession.NetRef = node;
            var guard = typeof(NetNode).GetMethod("PairWorldBlocked",Instance);
            var ingress = typeof(NetNode).GetMethod("DispatchTransportLine",Instance);
            foreach(var tcp in new[]{true,false})
            {
                Field("_role",NetRole.Client); Field("_useSteamTransport",!tcp);
                foreach(var tag in new[]{"COOPID","CGDATA","RUNEPROG","GEN"})
                {
                    var line=tag+"|previous-world";
                    ((ValueTask)ingress.Invoke(node,new object[]{line,1,null})).GetAwaiter().GetResult();
                    Check((bool)guard.Invoke(node,new object[]{null,line}) && node.RunOneReceive(false)==null,
                        (tcp?"TCP":"Steam")+" refuses cached "+tag+" before pair agreement");
                }
            }
        }
        finally { LobbySession.NetRef = null; PairMode.Leave(); }
        Console.WriteLine("PAIR STEAM FIXTURES PASS checks=13");
    }
}
