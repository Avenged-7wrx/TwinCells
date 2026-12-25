using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.mob;
using dc.hl.types;
using dc.pr;

public static partial class BossReplicaOwnerChecks
{
    static readonly Dictionary<int,(int Pc,string Instruction,int[] Args)[]> orderIl = new();
    static readonly Dictionary<Entity,int> dispatches = new();
    static int disposed, registrations;
    static readonly int[] classIds = { 119001 };
    // #19693 reads the three __eclids from #38002:39695-39713 on register and unregister.
    static readonly int[] tentacleClassIds = { TentacleClass, 32068, 38538 };
    static object? NativeField(object source, int index) => (source,index) switch {
        (Entity e,65) => e.isAlwaysUpdated, (Entity e,85) => e.isOutOfGame, (Entity e,115) => e.isFreeze,
        (Mob m,143) => m.aTarget, (Entity e,25) => e._level, (Entity e,51) => e.life, (Entity e,91) => e.destroyed, (Entity,21) => null,
        (Level l,25) => l.entities, (Level l,27) => l.savedEntities, (Level l,44) => l.entitiesGC,
        (Level l,31) => l.entitiesByClass, (ArrayObj a,0) => a.length, (ArrayObj a,1) => Arrays[a],
        (int[] a,0) => a.Length,(int[] a,1) => a, _ => throw new Exception("native field "+source.GetType()+" "+index)
    };
    static bool RemoveFrom(ArrayObj array, Entity entity)
    {
        var items=Arrays[array];
        int i=Array.IndexOf(items,entity,0,array.length);
        if(i<0)return false;
        Array.Copy(items,i+1,items,i,array.length-i-1);
        items[--array.length]=null!;
        return true;
    }
    static object? NativeOps(int id,int first,int end,object self,object? arg=null,object? second=null)
    {
        if(!orderIl.TryGetValue(id,out var code))orderIl[id]=code=LighthouseOps(id).ToArray();
        object?[] r=new object?[125];r[0]=self;r[1]=arg;r[2]=second;
        for(int pc=first,steps=0;pc<end && steps++<20000;pc++)
        {
            var (_,op,a)=code[pc];int d=a.Length==0?0:a[0];
            int I(int k)=>Convert.ToInt32(r[a[k]]);
            switch(op){
                case "Label":break;
                case "Int":r[d]=a[1] switch {1=>0,13=>1,14=>2,2420=>13045,_=>throw new Exception("constant "+a[1])};break;
                case "Mov":r[d]=r[a[1]];break;
                case "Type" when a[1]==1854:r[d]=typeof(dc.en.mob.boss.Behemoth);break;
                case "Bool":r[d]=a[1]!=0;break;
                case "Null":r[d]=null;break;
                case "NullCheck":Require(r[d]!=null,"native null "+id+":"+pc);break;
                case "GetThis":r[d]=NativeField(self,a[1]);break;
                case "Field":r[d]=NativeField(r[a[1]]!,a[2]);break;
                case "SetThis":
                    if(d==25)((Entity)self)._level=(Level)r[a[1]]!;
                    else if(d==26)((Entity)self).cx=I(1);
                    else if(d==27)((Entity)self).cy=I(1);
                    else if(d==91)((Entity)self).destroyed=(bool)r[a[1]]!;
                    else throw new Exception("native write "+d);
                    break;
                case "UnsafeCast":case "SafeCast":r[d]=r[a[1]];break;
                case "JNull":if(r[d]==null)pc+=a[1];break;
                case "JNotEq":if(!Equals(r[d],r[a[1]]))pc+=a[2];break;
                case "JEq":if(Equals(r[d],r[a[1]]))pc+=a[2];break;
                case "JTrue":if((bool)r[d]!)pc+=a[1];break;
                case "JFalse":if(!(bool)r[d]!)pc+=a[1];break;
                case "JSGte":if(I(0)>=I(1))pc+=a[2];break;
                case "JULt":if((uint)I(0)<(uint)I(1))pc+=a[2];break;
                case "JAlways":pc+=d;break;
                case "Incr":r[d]=I(0)+1;break;
                case "Not":r[d]=!(bool)r[a[1]]!;break;
                case "GetArray":r[d]=((Entity[])r[a[1]]!)[I(2)];break;
                case "Shl":r[d]=I(1)<<I(2);break;
                case "GetMem":r[d]=((int[])r[a[1]]!)[I(2)/4];break;
                case "CallMethod":{
                    var entity=(Entity)r[a[3]]!;
                    switch(a[1]){
                        case 18:r[d]=NativeOps(1124,0,11,entity);break;
                        case 20:r[d]=NativeOps(776,0,2,entity);break;
                        case 21:r[d]=NativeOps(777,0,2,entity);break;
                        case 116:r[d]=entity is dc.en.mob.boss.BeholderTtcl ? tentacleClassIds : classIds;break;
                        case 71:NativeOps(866,14,20,entity);disposed++;break;
                        case 84: case 113: case 81: case 83:case 105:
                            dispatches[entity]=dispatches.GetValueOrDefault(entity)+1;break;
                        default:throw new Exception("native slot "+a[1]);
                    }break;
                }
                case "Call1":
                    if(a[1]==769)r[d]=NativeOps(769,0,11,r[a[2]]!);
                    else if(a[1]==6000 && id==11625)r[d]=NativeList();
                    else { Require(a[1]==2356,"native call1");NativeOps(2356,0,21,r[a[2]]!); }
                    break;
                case "Call2":{
                    var recv=r[a[2]]!;var value=r[a[3]]!;
                    switch(a[1]){
                        case 5999 when id==11625:r[d]=recv;break; // typed array allocation for isLast
                        case 52:r[d]=((ArrayObj)recv).push(value);break;
                        case 61:r[d]=RemoveFrom((ArrayObj)recv,(Entity)value);break;
                        case 339:r[d]=((dc.haxe.ds.IntMap)recv).get((int)value);break;
                        case 2357:
                            Call("Hook_Level_registerEntity",(Hook_Level.orig_registerEntity)((l,e)=>{
                                Require(e._level==null,"registration after level assignment");
                                NativeOps(2357,0,43,l,e);registrations++;
                            }),(Level)recv,(Entity)value);break;
                        case 2358:
                            Call("Hook_Level_unregisterEntity",(Hook_Level.orig_unregisterEntity)((l,e)=>NativeOps(2358,0,37,l,e)),(Level)recv,(Entity)value);break;
                        default:throw new Exception("native call2 "+a[1]);
                    }break;
                }
                case "Ret":return r[d];
                default:throw new Exception("unsupported executed opcode "+id+":"+pc+" "+op);
            }
        }
        return null;
    }
    public static bool QueueOrderDestroy(Mob __instance){NativeOps(861,0,15,__instance);return false;}
    static void AdvanceNative()
    {
        NativeOps(2386,229,248,level);
        NativeOps(2386,275,296,level);
        NativeOps(2387,70,94,level);
        NativeOps(2387,187,188,level);
    }
    static void OrderRoom()
    {
        Bucket(119002);level.entities=Buckets[119002];Bucket(119003);level.entitiesGC=Buckets[119003];
        Bucket(119004);level.savedEntities=Buckets[119004];Bucket(classIds[0]);
    }
    static Mob OrderArcher(int x=4)
    {
        var actor=Blank<Archer>();actor.__uid=++nextFixtureUid;NativeOps(859,0,2,actor,x,6);
        NativeOps(790,0,16,actor,level);
        itemKind=Kind(typeof(Archer));actor.type=ItemName;
        actor.life=actor.maxLife=100;actor.initDone=actor.visible=actor.isOnScreen=true;
        actor.spr=Blank<dc.libs.heaps.slib.HSprite>();actor.spr.visible=true;
        return actor;
    }
    public static void CheckRegisteredSuccessor()
    {
        SetUpValidatedReview();PatchBody(typeof(Archer));
        Fields(typeof(Level),"entitiesGC","savedEntities");
        Fields(typeof(Entity),"isAlwaysUpdated","isFreeze");Fields(typeof(Mob),"aTarget");
        var constructor=LighthouseOps(963).ToArray();
        Require(constructor[52].Instruction=="CallThis" && constructor[52].Args[1]==67 && constructor[53].Args[1]==790,"position/register constructor order");
        Hooks.Unpatch(Method(Sync,"IsSyncMob"),Method(typeof(BossReplicaOwnerChecks),nameof(SyncMob)));
        var nativeDestroy=Method(typeof(Archer),"destroy"); var destroy=Method(nativeDestroy.DeclaringType!,"destroy");
        Hooks.Unpatch(destroy,Method(typeof(BossReplicaOwnerChecks),nameof(Destroy)));
        Patch(destroy,nameof(QueueOrderDestroy));
        var nativeDeath=Method(typeof(Archer),"onDie"); var onDie=Method(nativeDeath.DeclaringType!,"onDie");
        Hooks.Unpatch(onDie,Method(typeof(BossReplicaOwnerChecks),nameof(ReviewDeath)));
        Patch(onDie,nameof(RecordBaseDeath));
        BeginMode("existing client");Role("host");OrderRoom();Set("nextRuntimeSyncId",5001);
        var doc=NewJoinType("MobManifest");WriteValue(doc,"Generation",Generation);WriteValue(doc,"Epoch",1L);WriteValue(doc,"Level","offline-story");AttachStore(doc);
        Hooks.Patch(Method(Sync,"TryGetMobSyncId"),postfix:new HarmonyMethod(Method(Fixes,"ObserveRuntimeBirth")));
        Hooks.Patch(Method(Sync,"RememberHostDeathTombstoneLocked"),postfix:new HarmonyMethod(Method(Fixes,"ObserveRecordedDeath")));
        Patch(typeof(NetNode),"HasAnyConnection",nameof(Skip));
        var first=OrderArcher();object?[] args={first,-1};
        Require(Call("TryGetMobSyncId",args) is true && (int)args[1]! ==5001,"first allocation");
        var old=HostRegistry().Single(r=>r.NetId==5001);string live=Snapshot();
        DeathHook(m=>{m.life=0;m.onDieDone=true;NativeOps(861,0,15,m);},first);AdvanceNative();string dead=Snapshot();
        var later=OrderArcher();later.life=71;args=new object?[]{later,-1};
        Require(Call("TryGetMobSyncId",args) is true && (int)args[1]! ==5002,"second allocation");
        var next=HostRegistry().Single(r=>r.NetId==5002);string both=Snapshot();
        bool keyed=old.Spawn==next.Spawn && old.Spawn.Flags!=0;
        Console.WriteLine($"REGISTER beforeLevel={registrations} distinctIDs={old.NetId}/{next.NetId} sameKnownKey={keyed} hostGC={disposed}");
        Require(keyed && disposed==1,"native register-before-level lost host spawn identity");
        foreach(bool together in new[]{false,true}){
            BeginMode("existing client");OrderRoom();SetJoinConnection();string run=Guid.NewGuid().ToString("N");
            var former=OrderArcher();Call("RebuildMobArray",level);ValidatedJoin(live,run);bool witnessedOriginal=ReferenceEquals(former,ById(5001));Terminal(old);Terminal(old);
            Console.WriteLine($"NATIVE-WITNESS callbacks={onDies} hp={former.life} key={Call("PublishedSpawn",former)} witnessedOriginal={witnessedOriginal}");
            Require(witnessedOriginal && onDies==1 && former.life==0,"missing witnessed first death");
            RecreateClientRoom(false,false);OrderRoom();
            var target=OrderArcher();var gcControl=OrderArcher(9);
            NativeOps(861,0,15,gcControl);int previous=disposed;
            Call("RebuildMobArray",level);ValidatedJoin(together?both:dead,run);AdvanceNative();
            bool presentAfterGc=!target.destroyed && !Arrays[level.entitiesGC].Take(level.entitiesGC.length).Contains(target);
            int heldCalls=dispatches.GetValueOrDefault(target);
            ValidatedJoin(both,run);RegistryBatch(WireRoundTrip(next));Snap(5002,next.Type,71);AdvanceNative();
            Console.WriteLine($"ORDER-ARCHER together={together} survivor={presentAfterGc} same={ReferenceEquals(ById(5002),target)} hp={target.life} heldDispatches={heldCalls} activeDispatches={dispatches.GetValueOrDefault(target)-heldCalls} collectedControl={disposed==previous+1 && !Arrays[level.entities].Take(level.entities.length).Contains(gcControl)}");
            Require(presentAfterGc && ReferenceEquals(ById(5002),target) && target.life==71 && disposed==previous+1 &&
                dispatches.GetValueOrDefault(target)>heldCalls && (together || heldCalls==0),"native frame/GC lost or updated dormant successor");
        }
    }
}
