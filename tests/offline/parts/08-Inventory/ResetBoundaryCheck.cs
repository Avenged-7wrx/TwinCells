using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

// Standalone regression used on the preserved first candidate before its fix.
public static class ResetBoundaryCheck
{
    public static Action? Install;public static object Run(bool patch)// M1 B6a (derived): Install = the bound driver's install
    {
        if(patch)Install?.Invoke();// M1 B6a (derived): where Alpha2 called InventorySlotPatch.Install(), the bound driver installs the module through ModuleHost.InstallForTest
        const BindingFlags f=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        var node=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        var remotes=typeof(NetNode).GetField("_remotes",f);
        remotes.SetValue(node,Activator.CreateInstance(remotes.FieldType));
        typeof(NetNode).GetField("_sync",f).SetValue(node,new object());typeof(NetNode).GetField("_role",f).SetValue(node,NetRole.Client);
        var handle=typeof(NetNode).GetMethod("HandleLine",f);
        void Line(string text){if(!(bool)handle.Invoke(node,new object[]{text,null,null}))throw new Exception("Original parser rejected test");}
        Line("2|10|20|1|PrisonStart|0");Line("INV|2|Old0|0|100");Line("INV|2|Old1|1|101");
        node.ClearRemoteRoomMarkers();Line("INV|2|New1|1|102");
        bool early=node.TryConsumeRemoteWeaponSnapshots(out var gated);int earlyCount=gated.Count;NetNode.ReleaseConsumedList(gated);
        Line("2|10|20|1|PrisonCourtyard|0");bool received=node.TryConsumeRemoteWeaponSnapshots(out var list);
        string[] snapshots=list.Select(s=>s.Slot+":"+s.Kind+":"+s.PermanentId).ToArray();NetNode.ReleaseConsumedList(list);
        bool pass=!early && earlyCount==0 && received && snapshots.SequenceEqual(new[]{"1:New1:102"});
        return new{result=pass?"PASS":"FAIL",early,earlyCount,snapshots,expected=new[]{"1:New1:102"},
            scope="Actual pinned parser, ClearRemoteRoomMarkers and consumer in isolated managed process; no native VM or transport"};
    }
}
