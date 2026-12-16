using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using ModCore.Events.Interfaces.Game;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using dc.en;
using dc.pr;

public static partial class BossReplicaOwnerChecks
{
    static IOnFrameUpdate? mobFrames;
    static IOnFrameUpdate? worldFrames;

    static void InstallGameFrames()
    {
        Hooks.Patch(Method(Sync, "OnFrameUpdateCore"), prefix: new HarmonyMethod(Method(Fixes, "ReconcileActiveBranch")));
        mobFrames = (IOnFrameUpdate)Activator.CreateInstance(Sync, new[] { RuntimeHelpers.GetUninitializedObject(Mod) })!;
        worldFrames = (IOnFrameUpdate)Activator.CreateInstance(Fixes)!;
    }

    static void GameFrame()
    {
        const double dt = 1d / 60;
        mobFrames!.OnFrameUpdate(dt);
        worldFrames!.OnFrameUpdate(dt);
    }

    static object? Lookup(string table)
    {
        var weak=Field(Fixes,table).GetValue(null)!;
        object?[] args={net,null};
        return (bool)Method(weak.GetType(),"TryGetValue").Invoke(weak,args)!?args[1]:null;
    }
    static void DropFixtureContext()
    {
        var weak=Field(Fixes,"ClientConnections").GetValue(null)!;
        weak.GetType().GetMethod("Remove",Any,null,new[]{typeof(NetNode)},null)!.Invoke(weak,new object[]{net});
        Require(Lookup("ClientConnections")==null && Lookup("WorldJoins")==null,"receiver already negotiated");
    }
    public static IEnumerable<CodeInstruction> ColdWorldFields(IEnumerable<CodeInstruction> body)
    {
        foreach(var op in DetachWorldGlobals(body)){
            if(op.operand is System.Reflection.MethodInfo method && !method.IsStatic && method.Name.StartsWith("get_") &&
               method.DeclaringType!.Assembly==typeof(Game).Assembly && method.Name!="get_ME"){
                var storage=typeof(MobDrawNative).GetNestedType("Fields\u00601",Any)!.MakeGenericType(method.ReturnType);
                var field=new CodeInstruction(System.Reflection.Emit.OpCodes.Ldstr,method.Name.Substring(4));
                field.labels.AddRange(op.labels);field.blocks.AddRange(op.blocks);yield return field;
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,storage.GetMethod("Get")!);
            }else yield return op;
        }
    }

    public static void CheckColdAdmission()
    {
        SetUpValidatedReview();
        var storage=Sync.Assembly.GetType("DeadCellsMultiplayerMod.MultiplayerSettingsStorage",true)!;
        var option=storage.GetProperty("EnableMobsSync",Any)!;
        foreach(var (getter,prefix) in new[]{(option.GetMethod!,nameof(ReadLighthouseOption)),(option.SetMethod!,nameof(WriteLighthouseOption))})
            Hooks.Unpatch(getter,Method(typeof(BossReplicaOwnerChecks),prefix));
        Hooks.Unpatch(Method(Sync,"IsSyncMob"),Method(typeof(BossReplicaOwnerChecks),nameof(SyncMob)));
        Hooks.Unpatch(Method(Sync,"ComputeLevelIdentityToken"),Method(typeof(BossReplicaOwnerChecks),nameof(PinnedRoomIdentity)));
        foreach(string name in new[]{"ActiveBranch","OnFrameUpdate","LocalActivationCurrent","ObserveCommittedSecretRoot"})
            Hooks.Patch(Method(Fixes,name),transpiler:new HarmonyMethod(typeof(BossReplicaOwnerChecks),nameof(ColdWorldFields)));
        InstallGameFrames();
        Fields(typeof(dc.libs.Process),"destroyed");Fields(typeof(Game),"curCine");Fields(typeof(Level),"isSecret");
        Patch(typeof(NetNode),"SendRaw",nameof(Skip)); // Detached transport boundary.
        var coord=Sync.Assembly.GetTypes().Single(t=>t.Name=="RunLaunchCoordinator");
        var lobby=Sync.Assembly.GetTypes().Single(t=>t.Name=="LobbySession");
        object? Coord(string name,params object?[] args)=>Method(coord,name).Invoke(null,args);
        void SetMap(){level.map.id=ReviewMap;level.map.seed=0;Hero.life=100;Hero.destroyed=false;Bucket(55054);level.entities=Buckets[55054];}
        object Prop(object o,string n)=>o.GetType().GetProperty(n,Any)!.GetValue(o)!;
        bool hostOff=Environment.GetEnvironmentVariable("GIANT13_HOST_OFF")=="1"; int nCase=0;
        foreach(var (type,marker) in Earned){
            option.SetValue(null,true);
            BeginMode("existing client");Role("host");SetMap();Coord("OnRoleChanged",NetRole.Client,NetRole.Host);
            object descriptor=Coord("CreateOrReuseHostDescriptor",4091,1,"new","offline-story",0d,0,0,(ulong)0,0,2,0,0,0,0,null,null,(ulong)0,null)!;
            int gen=(int)Call("ComputeLevelIdentityToken",level)!;
            int id=6101+nCase++;
            Set("s_levelIdentityToken",gen);Set("nextRuntimeSyncId",id+100);
            var doc=NewJoinType("MobManifest");WriteValue(doc,"Generation",gen);WriteValue(doc,"Epoch",1L);WriteValue(doc,"Level","offline-story");AttachStore(doc);
            var boss=ReviewNativeBody(type);
            if(boss is dc.en.mob.boss.DookuBeast last){var owner=Actor<DookuManager>();Bucket(DraculaClass,owner);last.manager=owner;owner.dookuBeast=last;}
            HostTrack(doc,boss,id);Call("RecordStoryFinisher",boss,marker,false);Fix("ObserveRecordedDeath",id,gen);
            boss.life=0;boss.onDieDone=true;if(hostOff)Require(!MenuSwitch(),"host menu off");string snapshot=Snapshot();
            var payload=JObject.Parse(snapshot);
            Require((string)payload["Entries"]!.Single()!["StoryReward"]! ==marker.ToString(),"host did not publish earned reward");
            option.SetValue(null,true);BeginMode("existing client");DropFixtureContext();SetMap();Call("ClearTrackingForLevelChange");
            Field(typeof(NetNode),"_hasRemote").SetValue(net,true);
            Coord("OnRoleChanged",NetRole.Host,NetRole.Client);
            object?[] accept={descriptor,null,true,null,false,false}; // Established in-run guest.
            Require(Coord("TryAcceptRemoteDescriptor",accept) is true,"run descriptor refused "+accept[3]);
            Method(lobby,"MarkInRun").Invoke(null,null);
            string nonce=Guid.NewGuid().ToString("N");var hello=new JObject{["v"]=1,["late"]=false,["nonce"]=nonce,["session"]=(Guid)Prop(descriptor,"SessionId"),["run"]=(long)Prop(descriptor,"RunId"),["seq"]=(int)Prop(descriptor,"Sequence")};
            object?[] handshake={net,"ID|2|CSFJOIN1|"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(hello.ToString(Formatting.None))),false,null};
            Require(Fix("ReadConnectionId",handshake) is true && (string)handshake[1]! =="ID|2","invalid connection handshake");
            if(hostOff){var local=ReviewNativeBody(typeof(dc.en.mob.Archer));Bucket(55055,local);level.entities=Buckets[55055];Require(Call("RebuildMobArray",level) is true,"actual guest room could not rebuild");}else Require(!MenuSwitch() && !(bool)option.GetValue(null)!,"menu disable did not persist");
            for(int i=0;i<60;i++)GameFrame();
            var join=Lookup("WorldJoins");bool hasRegistry=(bool)Field(Sync,"s_levelIdentityReady").GetValue(null)!;
            Console.WriteLine($"COLD reward={marker} ticks=60 actualRegistry={hasRegistry} activationRequested={join!=null}");
            Require(join!=null && hasRegistry==hostOff,"cold menu receiver failed to request snapshot");
            var request=Field(join.GetType(),"Request").GetValue(join)!;
            var header=NewJoinType("WorldHeader");const string graph="{\"LevelId\":\"offline-story\",\"Seq\":1}";
            foreach(var pair in new Dictionary<string,object>{["SessionId"]=Prop(descriptor,"SessionId"),["RunId"]=Prop(descriptor,"RunId"),["Sequence"]=Prop(descriptor,"Sequence"),["Generation"]=gen,["Epoch"]=1L,["Level"]="offline-story",["Seed"]=0d,["Nonce"]=nonce,["GraphHash"]=Fix("HashText",graph)!,["MobHash"]=Fix("HashText",snapshot)!,["GraphSequence"]=1L,["MobRevision"]=(long)payload["Revision"]!,["TransferId"]=4L,["ActivationOnly"]=true,["RequestToken"]=Field(request.GetType(),"Token").GetValue(request)!,["Floor"]=800,["HostRunNonce"]=Guid.NewGuid().ToString("N")})WriteValue(header,pair.Key,pair.Value);
            var lines=(string[])Fix("BuildWorldTransfer",Lookup("ClientConnections"),header,graph,snapshot)!;
            void Ingest(string line){object?[] args={net,line,null,false,null};Fix("ReadWorldLine",args);}
            Ingest(lines[0].Replace(nonce,"wrong"));Require(Field(join.GetType(),"Header").GetValue(join)==null,"foreign nonce accepted");
            foreach(string line in lines)Ingest(line);
            Require((bool)Field(join.GetType(),"GraphApplied").GetValue(join)! && Field(join.GetType(),"Manifest").GetValue(join)!=null,"transfer did not validate");
            Console.WriteLine($"PRE sameJoin={ReferenceEquals(join,Lookup("WorldJoins"))} at={Fix("AtWorldTarget",Header(join))} current={Fix("LocalActivationCurrent",join)} valid={Fix("ValidWireHeader",net,Header(join))} remote={net.HasRemote} branch={ReferenceEquals(Fix("ActiveBranch"),level)}");
            GameFrame();Console.WriteLine($"POST sameJoin={ReferenceEquals(join,Lookup("WorldJoins"))}");foreach(string line in lines)Ingest(line);GameFrame();
            Console.WriteLine($"COLD-GRANT reward={marker} applied={Admitted(join)} count={grants.Count(v=>v==marker)} extraDeathPackets=0 wireLines={lines.Length} wrongNonceRejected=True");
            Require(Admitted(join) && grants.Count(v=>v==marker)==1,"qualified reward was lost or repeated");
        }
    }
}
