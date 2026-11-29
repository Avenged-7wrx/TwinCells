using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

public static class InventorySlotChecks
{
    const BindingFlags I=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly Type Remote=typeof(NetNode).Assembly.GetType("NetNode+RemotePlayerState",true);
    static readonly MethodInfo Handle=typeof(NetNode).GetMethod("HandleLine",I),Remove=typeof(NetNode).GetMethod("RemoveRemoteLocked",I);
    static readonly FieldInfo Remotes=typeof(NetNode).GetField("_remotes",I),Sync=typeof(NetNode).GetField("_sync",I);
    static readonly Dictionary<string,bool> Checks=new();
    static readonly List<string> RepairOracles=new();
    static readonly Dictionary<string,string> Errors=new();
    static bool Fixed;
    sealed class Receiver
    {
        internal readonly NetNode Node;
        internal Receiver(NetRole role=NetRole.Client)
        {
            // No constructor: both real constructors start network transports.
            // Only these pure managed fields are read by the selected INV/POS path.
            Node=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
            Sync.SetValue(Node,new object());Remotes.SetValue(Node,Activator.CreateInstance(Remotes.FieldType));
            typeof(NetNode).GetField("_role",I).SetValue(Node,role);
        }
        internal object State(int id)=>((IDictionary)Remotes.GetValue(Node))[id];
        internal string Line(string line,int? sender=null)
        {var args=new object[]{line,sender,null};if(!(bool)Handle.Invoke(Node,args))throw new Exception("Original HandleLine rejected fixture");return (string)args[2];}
        internal void Position(int id)=>Line(id+"|10|20|1|PrisonStart|0");
        internal void Inv(int id,string kind,int slot,int permanent,int? ammo=null)=>Line("INV|"+id+"|"+kind+"|"+slot+"|"+permanent+(ammo.HasValue?"|"+ammo.Value:""));
        internal NetNode.RemoteWeaponSnapshot[] Consume()
        {
            bool result=Node.TryConsumeRemoteWeaponSnapshots(out var list);
            try {if(result!=(list.Count>0))throw new Exception("Original consumer return/list mismatch");return list.ToArray();}
            finally {NetNode.ReleaseConsumedList(list);}
        }
        internal void Drop(int id){lock(Sync.GetValue(Node))Remove.Invoke(Node,new object[]{id});}
        internal void Clear(){lock(Sync.GetValue(Node))((IDictionary)Remotes.GetValue(Node)).Clear();}
    }
    static void Check(string name,Action action,bool repair=false)
    {if(repair)RepairOracles.Add(name);try{action();Checks.Add(name,true);}catch(Exception e){Checks.Add(name,false);Errors.Add(name,e.ToString());}}
    static void Need(bool condition,string reason){if(!condition)throw new Exception(reason);}
    static string Text(NetNode.RemoteWeaponSnapshot s)=>s.Id+":"+s.Slot+":"+s.Kind+":"+s.PermanentId+":"+(s.Ammo.HasValue?s.Ammo.Value.ToString():"null");
    static void Equal(NetNode.RemoteWeaponSnapshot[] values,params string[] expected)
    {Need(values.Select(Text).SequenceEqual(expected),"Expected "+string.Join(",",expected)+"; actual "+string.Join(",",values.Select(Text)));}
    static Receiver Ready(int id=2){var r=new Receiver();r.Position(id);return r;}
    static object Pending(object state)
    {
        var table=typeof(InventorySlotPatch).GetField("PendingByState",S).GetValue(null);
        var args=new object[]{state,null};return (bool)table.GetType().GetMethod("TryGetValue").Invoke(table,args)?args[1]:null;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference AbandonedState(bool clear)
    {var r=Ready();r.Inv(2,"Old0",0,1);r.Inv(2,"Old1",1,2);var weak=new WeakReference(r.State(2));if(clear)r.Clear();else r.Drop(2);return weak;}
    public static Action<string>? Install;public static object Run(string mode)// M1 B6a (derived): Install = the bound driver's install
    {
        Checks.Clear();RepairOracles.Clear();Errors.Clear();Fixed=mode=="fixed";
        Install?.Invoke(mode);// M1 B6a (derived): where Alpha2 called InventorySlotPatch.Install() (modes fixed and disabled), the bound driver installs the module through ModuleHost.InstallForTest, or switches it off (baseline: TC_INVENTORY_DISABLE, so nothing is installed, as Alpha2's baseline installed nothing)
        Check("exact-mode",()=>Need(mode=="baseline"?!InventorySlotPatch.Ready:InventorySlotPatch.Ready && InventorySlotPatch.Disabled==(mode=="disabled"),"Mode mismatch"));
        Check("both-slots-before-one-frame",()=>{var r=Ready();r.Inv(2,"Hammer",0,81);r.Inv(2,"Bow",1,82,7);Equal(r.Consume(),"2:0:Hammer:81:null","2:1:Bow:82:7");},true);
        Check("reverse-slot-arrival-order",()=>{var r=Ready();r.Inv(2,"Bow",1,82);r.Inv(2,"Hammer",0,81);Equal(r.Consume(),"2:1:Bow:82:null","2:0:Hammer:81:null");},true);
        Check("latest-per-slot-preserves-last-arrival-order",()=>{var r=Ready();r.Inv(2,"Old",0,80);r.Inv(2,"Bow",1,82);r.Inv(2,"New",0,83);Equal(r.Consume(),"2:1:Bow:82:null","2:0:New:83:null");},true);
        Check("same-slot-latest-value-only",()=>{var r=Ready();r.Inv(2,"Old",0,80,3);r.Inv(2,"New",0,81,4);Equal(r.Consume(),"2:0:New:81:4");Need(r.Consume().Length==0,"Duplicate after drain");});
        Check("position-gate-remains-closed",()=>{var r=new Receiver();r.Inv(2,"Hammer",0,81);r.Inv(2,"Bow",1,82);Need(r.Consume().Length==0,"Consumed before position");});
        Check("position-gate-preserves-both-pending-slots",()=>{var r=new Receiver();r.Inv(2,"Hammer",0,81);r.Inv(2,"Bow",1,82);r.Consume();r.Position(2);Equal(r.Consume(),"2:0:Hammer:81:null","2:1:Bow:82:null");},true);
        Check("hasRemote-gate-preserved",()=>{var r=Ready();r.Inv(2,"Sword",0,21);Remote.GetField("HasRemote",I).SetValue(r.State(2),false);Need(r.Consume().Length==0,"Bypassed HasRemote");Remote.GetField("HasRemote",I).SetValue(r.State(2),true);Equal(r.Consume(),"2:0:Sword:21:null");});
        Check("two-peer-state-isolation",()=>{var r=Ready();r.Position(3);r.Inv(2,"A0",0,20);r.Inv(3,"B1",1,31);r.Inv(2,"A1",1,21);r.Inv(3,"B0",0,30);Equal(r.Consume(),"2:0:A0:20:null","2:1:A1:21:null","3:1:B1:31:null","3:0:B0:30:null");},true);
        Check("two-NetNode-incarnations-isolated",()=>{var a=Ready();var b=Ready();a.Inv(2,"A",0,1);b.Inv(2,"B",1,2);Equal(a.Consume(),"2:0:A:1:null");Equal(b.Consume(),"2:1:B:2:null");});
        Check("same-permanent-item-arrival-order",()=>{var r=Ready();r.Inv(2,"Sword",1,91);r.Inv(2,"Sword",0,91);Equal(r.Consume(),"2:1:Sword:91:null","2:0:Sword:91:null");},true);
        Check("host-sender-identity-is-authoritative",()=>{var r=new Receiver(NetRole.Host);r.Position(2);var f=r.Line("INV|3|Sword|0|71|5",2);Equal(r.Consume(),"2:0:Sword:71:5");Need(r.State(3)==null && f.StartsWith("INV|2|Sword|0|71|5",StringComparison.Ordinal),"Forged identity forwarded");});
        Check("client-keeps-host-forwarded-peer-id",()=>{var r=Ready(3);r.Line("INV|3|Bow|1|31",1);Equal(r.Consume(),"3:1:Bow:31:null");});
        Check("missing-id-and-sender-remain-ignored",()=>{var r=new Receiver();r.Line("INV|Sword|0|21");Need(r.Consume().Length==0 && ((IDictionary)Remotes.GetValue(r.Node)).Count==0,"Fabricated peer");});
        Check("legacy-idless-packet-and-negative-slot",()=>{var r=new Receiver(NetRole.Host);r.Position(2);r.Line("INV|Sword|-1|71|9",2);Equal(r.Consume(),"2:-1:Sword:71:9");});
        Check("legacy-unknown-slot-is-original-barrier",()=>{var r=Ready();r.Inv(2,"A",0,1);r.Inv(2,"B",1,2);r.Inv(2,"Legacy",-1,3);Equal(r.Consume(),"2:-1:Legacy:3:null");});
        Check("explicit-slot-after-legacy-starts-new-window",()=>{var r=Ready();r.Inv(2,"A",0,1);r.Inv(2,"Legacy",-1,3);r.Inv(2,"B",1,2);Equal(r.Consume(),"2:1:B:2:null");});
        Check("out-of-range-slot-keeps-original-output",()=>{var r=Ready();r.Inv(2,"A",0,1);r.Inv(2,"Invalid",99,3);Equal(r.Consume(),"2:99:Invalid:3:null");});
        Check("invalid-fields-not-reinterpreted",()=>{var r=Ready();r.Line("INV|2||0|-4|oops");Equal(r.Consume(),"2:0::-4:null");});
        Check("malformed-slot-keeps-parser-default",()=>{var r=Ready();r.Inv(2,"A",0,1);r.Line("INV|2|Legacy|notInt|notInt|notInt");Equal(r.Consume(),"2:-1:Legacy:0:null");});
        Check("ammo-sentinel-preserved",()=>{var r=Ready();r.Inv(2,"Sword",0,12,int.MinValue);Equal(r.Consume(),"2:0:Sword:12:null");});
        Check("invalid-kind-still-goes-to-original-validation",()=>{var r=Ready();string kind=new string('X',170);r.Inv(2,kind,1,4);Equal(r.Consume(),"2:1:"+kind+":4:null");});
        Check("non-inventory-line-does-not-commit",()=>{var r=Ready();long before=InventorySlotPatch.CommittedUpdates;r.Line("ANIM|2|idle|0|1");Need(r.Consume().Length==0 && InventorySlotPatch.CommittedUpdates==before,"Non-INV queued");});
        Check("marker-clear-keeps-original-position-gate",()=>{var r=Ready();r.Inv(2,"A",0,1);r.Node.ClearRemoteRoomMarkers();Need(r.Consume().Length==0,"Marker clear gate bypassed");r.Position(2);Equal(r.Consume(),"2:0:A:1:null");});
        Check("marker-clear-new-INV-cannot-replay-extra-old-slot",()=>{var r=Ready();r.Inv(2,"Old0",0,100);r.Inv(2,"Old1",1,101);r.Node.ClearRemoteRoomMarkers();r.Inv(2,"New1",1,102);Need(r.Consume().Length==0,"Reset gate bypassed");r.Position(2);Equal(r.Consume(),"2:1:New1:102:null");});
        Check("marker-clear-no-new-INV-keeps-original-last-fallback",()=>{var r=Ready();r.Inv(2,"Old0",0,100);r.Inv(2,"Old1",1,101);r.Node.ClearRemoteRoomMarkers();r.Position(2);Equal(r.Consume(),"2:1:Old1:101:null");});
        Check("marker-clear-is-local-to-its-NetNode",()=>{var a=Ready();var b=Ready(3);a.Inv(2,"A",0,1);b.Inv(3,"B0",0,30);b.Inv(3,"B1",1,31);a.Node.ClearRemoteRoomMarkers();var values=b.Consume();if(Fixed)Equal(values,"3:0:B0:30:null","3:1:B1:31:null");else Equal(values,"3:1:B1:31:null");});
        Check("real-remove-does-not-replay-old-incarnation",()=>{var r=Ready();r.Inv(2,"Old0",0,1);r.Inv(2,"Old1",1,2);var old=r.State(2);r.Drop(2);Need(r.Consume().Length==0,"Removed peer consumed");r.Position(2);r.Inv(2,"New1",1,3);Need(!ReferenceEquals(old,r.State(2)),"Incarnation reused");Equal(r.Consume(),"2:1:New1:3:null");});
        Check("dictionary-clear-does-not-replay-old-incarnation",()=>{var r=Ready();r.Inv(2,"Old0",0,1);r.Inv(2,"Old1",1,2);var old=r.State(2);r.Clear();Need(r.Consume().Length==0,"Cleared peer consumed");r.Position(2);r.Inv(2,"New0",0,3);Need(!ReferenceEquals(old,r.State(2)),"Incarnation reused");Equal(r.Consume(),"2:0:New0:3:null");});
        Check("removing-one-peer-keeps-another-pending-window",()=>{var r=Ready();r.Position(3);r.Inv(2,"A",0,20);r.Inv(3,"B0",0,30);r.Inv(3,"B1",1,31);r.Drop(2);var values=r.Consume();if(Fixed)Equal(values,"3:0:B0:30:null","3:1:B1:31:null");else Equal(values,"3:1:B1:31:null");});
        Check("transition-drain-has-no-history",()=>{var r=Ready();r.Inv(2,"Old0",0,1);r.Inv(2,"Old1",1,2);r.Consume();Need(Pending(r.State(2))==null,"Sidecar retains consumed history");r.Inv(2,"New1",1,3);Equal(r.Consume(),"2:1:New1:3:null");});
        Check("original-list-pool-ownership-preserved",()=>{var r=Ready();r.Inv(2,"Sword",0,12);Need(r.Node.TryConsumeRemoteWeaponSnapshots(out var list) && list.Count==1,"Missing actual list");NetNode.ReleaseConsumedList(list);Need(list.Count==0,"Original release did not clear list");Need(!r.Node.TryConsumeRemoteWeaponSnapshots(out var empty) && empty.Count==0,"False/empty changed");NetNode.ReleaseConsumedList(empty);});
        Check("ten-thousand-commits-stay-two-bounded-values",()=>{var r=Ready();for(int n=0;n<10000;n++)r.Inv(2,"K"+(n%2),n%2,n);var pending=Pending(r.State(2));if(Fixed)Need(pending!=null && (bool)pending.GetType().GetField("Has0",I).GetValue(pending) && (bool)pending.GetType().GetField("Has1",I).GetValue(pending),"Missing two-slot window");else Need(pending==null,"Disabled allocated sidecar state");var values=r.Consume();Need(values.Length==(Fixed?2:1) && Pending(r.State(2))==null,"Bound/drain changed");});
        Check("weak-key-does-not-retain-removed-peer",()=>{var weak=AbandonedState(false);for(int i=0;i<3 && weak.IsAlive;i++){GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();}Need(!weak.IsAlive,"CWT retained removed state");});
        Check("weak-key-does-not-retain-cleared-peer",()=>{var weak=AbandonedState(true);for(int i=0;i<3 && weak.IsAlive;i++){GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();}Need(!weak.IsAlive,"CWT retained cleared state");});
        Check("concurrent-parser-and-consumer-preserve-lock-and-pool",()=>{
            var r=Ready();int done=0;var seen=new HashSet<string>();var last=new[]{-1,-1};var gate=new ManualResetEventSlim(false);
            var producers=Enumerable.Range(0,2).Select(slot=>Task.Run(()=>{gate.Wait();try{for(int n=0;n<1000;n++)r.Inv(2,"Concurrent"+slot,slot,n);}finally{Interlocked.Increment(ref done);}})).ToArray();
            gate.Set();var timer=Stopwatch.StartNew();
            do{foreach(var v in r.Consume()){Need(v.PermanentId>=last[v.Slot],"Per-slot order regressed");last[v.Slot]=v.PermanentId;Need(seen.Add(Text(v)),"Duplicate drain");}if(timer.Elapsed.TotalSeconds>12)throw new Exception("Concurrent fixture timeout");Thread.Yield();}while(Volatile.Read(ref done)!=2);
            Need(Task.WaitAll(producers,2000),"Producer timeout");foreach(var v in r.Consume())Need(seen.Add(Text(v)),"Final duplicate");Need(r.Consume().Length==0,"Unconsumed tail");
        });
        var failed=Checks.Where(p=>!p.Value).Select(p=>p.Key).ToArray();
        bool expected=Fixed?failed.Length==0:failed.OrderBy(x=>x).SequenceEqual(RepairOracles.OrderBy(x=>x));
        return new{mode,result=failed.Length==0?"PASS":"FAIL",controlExpectation=expected?"PASS":"FAIL",checks=Checks,failed,errors=Errors,repairOracles=RepairOracles,
            counters=new{InventorySlotPatch.CommittedUpdates,InventorySlotPatch.AdditionalConsumedSlots,InventorySlotPatch.LegacyBarriers,InventorySlotPatch.MarkerResetWindows},
            scope="Actual pinned HandleLine INV/POS/ANIM and original consumer/pool in an isolated managed process. Uninitialized NetNode avoids constructors/transports. No native VM, game, Steam, deployment or native weapon application."};
    }
}
