from pathlib import Path
import sys
repo,story,stage=map(Path,sys.argv[1:4])
stage.mkdir(parents=True,exist_ok=True)
def changed(src,edits):
    text=src.read_text(encoding='utf-8-sig')
    for before,after in edits:
        assert text.count(before)==1, (src.name,before)
        text=text.replace(before,after)
    (stage/src.name).write_text(text,encoding='utf-8')
f=repo/'tests/offline/fixtures'
changed(f/'BossReplicaOwnerChecks.cs',[('const int Generation = 952','const int Generation = 75043644')])
changed(f/'BossPartFactoryOrderingChecks.cs',[('private static bool mobsEnabled = true;', 'private static bool mobsEnabled { get => PhysicalSetting; set => PhysicalSetting=value; }')])
changed(f/'BossPartModelReceiver.cs',[('InsertContext("ClientConnections", context);','// This receiver negotiates a connection through the ID record.'), ('(Hook_Level.orig_registerEntity)((_, _) => {}), level, m','(Hook_Level.orig_registerEntity)((map,native) => map.entities.push(native)), level, m')])
r=story/'review-giant-fix11'
changed(r/'PlayerCases.cs',[('Patch(option.GetMethod!,nameof(ReadLighthouseOption));',''),('Patch(option.SetMethod!,nameof(WriteLighthouseOption));',''),('Patch(Sync,"ComputeLevelIdentityToken",nameof(PinnedRoomIdentity));','')])
changed(r/'WireHistory.cs',[('static readonly dc.pr.Game ReviewGame=', 'static dc.pr.Game ReviewGame='),('Hooks.Unpatch(Method(Fixes,name),Method(typeof(BossReplicaOwnerChecks),nameof(SyncMob)));','Hooks.Unpatch(Method(Fixes,name),Method(typeof(BossReplicaOwnerChecks),nameof(SyncMob)));\n        PhysicalHooks();'),('var context=NewJoinType("JoinContext");\n        WriteValue(context,"Nonce",Guid.NewGuid().ToString("N"));\n        InsertContext("ClientConnections",context);','PhysicalHandshake();'),('var join=PrepareReviewJoin(json,run);\n        Fix("ApplyJoinManifest",join);\n        Require((bool)Field(join.GetType(),"ManifestApplied").GetValue(join)! && (bool)Fix("OpenClientWire",net,join)!,"world snapshot acceptance");','PhysicalReceive(json,run);')])
# Exercise the re-enabled receipt before the disabled receipt. Each iteration has
# a fresh world and run. This also exposes the older duplicated native list entry
# on revisions whose disabled receiver cannot reach the award handler.
changed(story/'review-giant-fix12/ReviewCases.cs',[('foreach(bool enableAfter in new[]{false,true})','foreach(bool enableAfter in new[]{true,false})')])

changed(f/"BossPartActivationChecks.cs", [('(Hook_Level.orig_registerEntity)((_, _) => {}), level, actor','(Hook_Level.orig_registerEntity)((map,native) => map.entities.push(native)), level, actor')])
# Beta 1 P04 receives the replicated action when checking a script-sealed door.
changed(story/'review-giant-fix14/controls/LateClone.cs', [
    ('check.Invoke(platform,new object[]{reviewDoor})',
     'check.Invoke(platform,new object[]{reviewDoor,new DeadCellsMultiplayerMod.Interaction.InterDoorEvent(1,96,144,"state_open",false,"offline-story")})')])
print('Physical-world fixture uses real settings, the computed seed/map generation and a fresh negotiated wire for each receiver.')
