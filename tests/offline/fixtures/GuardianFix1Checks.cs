using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.hl.types;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Mob = dc.en.Mob;
using Source = dc.level.Mob;
using Room = dc.level.Room;

public static class GuardianFix1Checks
{
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const int Token = 990752799;
    static readonly Type Fixture = typeof(GuardianChecks);
    static Type Sync => Field<Type>(Fixture, "Sync");
    static readonly Harmony Observer = new("TwinCells.Offline.GuardianFix1");
    static int checks, failures;
    static void Check(bool success, string name)
    {
        checks++;
        if(!success)failures++;
        Console.WriteLine((success?"PASS ":"FAIL ")+name);
    }
    static bool counting;
    static int identityChecks;
    public static void CountIdentity() { if (counting) identityChecks++; }

    static T Field<T>(Type type, string name) => (T)type.GetField(name, Flags)!.GetValue(null)!;
    static void Set(Type type, string name, object value) => type.GetField(name, Flags)!.SetValue(null, value);
    static object? Invoke(Type type, string method, params object?[] args) =>
        type.GetMethod(method, Flags)!.Invoke(null, args);
    static object? F(string method, params object?[] args) => Invoke(Fixture, method, args);
    static Level Level => Field<Level>(Fixture, "level");
    static Mob Intended => Field<Mob>(Fixture, "actor");
    static Mob Puppet => Field<Mob>(Fixture, "replica");
    static Source Plan => Field<Source>(Fixture, "source");
    static NetNode Net => Field<NetNode>(Fixture, "net");
    static List<NetNode.MobEventUpdate> Sent => Field<List<NetNode.MobEventUpdate>>(Fixture, "Sent");
    static bool Candidate => Sync.GetMethod("FlushClientBirthWork", Flags) != null;
    static IDictionary Map(string name) => Field<IDictionary>(Sync, name);
    static Mob NewActor() => (Mob)F("Actor")!;
    static ArrayObj Objects(params object[] entries) => (ArrayObj)F("Objects", (object)entries)!;
    static void Register(Mob mob) => Invoke(Sync, "Hook_Level_registerEntity", Field<Hook_Level.orig_registerEntity>(Fixture, "VanillaRegister"), Level, mob);
    static void Attach(Mob mob) => Field<Action<Level,Source,Mob>>(Fixture,"Attach")(Level,Plan,mob);
    static void Bind(Mob mob, int id) => Invoke(Sync,"TryRebindTrackedMobSyncIdLocked",mob,id);
    static void Flush() => Field<Action<NetNode>?>(Fixture,"Flush")?.Invoke(Net);
    static void Reset() => F("Reset","Archer");
    static int? Id(Mob mob) => Map("MobToId")[mob] as int?;
    static string Label(Mob mob) => Id(mob)?.ToString() ?? "none";
    static string Hit(Mob mob)
    {
        int count = Sent.Count;
        Field<Action<Hook_Mob.orig_onDamage,Mob,dc.tool.atk.AttackData>>(Fixture,"Damage")(
            Field<Hook_Mob.orig_onDamage>(Fixture,"Vanilla"), mob, Field<dc.tool.atk.AttackData>(Fixture,"Attack"));
        return Sent.Count > count ? Sent[^1].Index.ToString() : "none";
    }

    static void NeighborAlreadyRegistered()
    {
        Reset();
        Intended.elite=true;
        var neighbor = NewActor();
        neighbor.cx++;
        Register(neighbor);
        F("Manifest",501);
        Attach(Intended);
        Flush();
        Console.WriteLine($"NEIGHBOR before-snapshot ordinaryCell={neighbor.cx} eliteSourceCell={Plan.cx} ordinaryId={Label(neighbor)} guardianId={Label(Intended)} ordinaryHit={Hit(neighbor)} guardianHit={Hit(Intended)}");
        Check(Id(neighbor)==null && Id(Intended)==501 && Sent.Count==1 && Sent[0].Index==501,"pre-registered neighboring Archer cannot steal 501");
    }

    static void RuntimeArrivals()
    {
        Reset();
        Intended.elite=true;
        Field<Room>(Fixture,"room").mobs=Objects();
        F("Manifest",502);
        var ordinary=NewActor();
        Register(ordinary);
        Flush();
        Register(Intended);
        Flush();
        Console.WriteLine($"RUNTIME separate-frames sameClass={ordinary.GetType()==Intended.GetType()} sameCell={ordinary.cx==Intended.cx && ordinary.cy==Intended.cy} firstElite={ordinary.elite} secondElite={Intended.elite} ordinaryId={Label(ordinary)} guardianId={Label(Intended)} puppetDestroyed={Puppet.destroyed} ordinaryHit={Hit(ordinary)} guardianHit={Hit(Intended)}");
        Check(Id(ordinary)==null && Id(Intended)==502 && Sent.Count==1 && Sent[0].Index==502,"successive-frame source-less ordinary and elite births");
    }

    static void AliasCollision()
    {
        Reset();
        F("Manifest",503);
        var canonical=NewActor();
        Bind(canonical,777);
        // HaxeProxy may hand the attachment callback another wrapper for this native object.
        Field<Dictionary<object,nint>>(Fixture,"Pointers")[Intended]=canonical.HashlinkPointer;
        Register(Intended);
        object?[] lookup={Intended,0};
        var resolved=(bool)Invoke(Sync,"TryGetMobSyncId",lookup)!;
        Attach(Intended);
        Flush();
        Console.WriteLine($"ALIAS resolvedBefore={(resolved?lookup[1]:"none")} canonicalId={Label(canonical)} aliasId={Label(Intended)} sameNative={canonical.HashlinkPointer==Intended.HashlinkPointer} canonicalHit={Hit(canonical)} aliasHit={Hit(Intended)}");
        Check(resolved && Id(canonical)==777 && Id(Intended)==null && Sent.Count==2 && Sent.TrueForAll(u=>u.Index==777),"two wrappers resolve only the original native ID");
    }

    static bool culled;
    static int deathBodies;
    public static bool Visibility(ref bool __result) { __result=culled; return false; }
    public static bool ProxyDeath(Mob __instance)
    {
        Hook_Mob.orig_onDie vanilla=mob=>{ deathBodies++; mob.life=0; mob.onDieDone=true; mob.destroyed=true; };
        Invoke(Sync,"Hook_Mob_onDie",vanilla,__instance);
        return false;
    }
    static void InstallDeathPath()
    {
        var target=Sync.GetMethod("ApplyIncomingMobDies",Flags)!;
        Observer.Unpatch(target,HarmonyPatchType.Prefix,"TwinCells.Offline.Guardian");
        foreach (var fence in new[]{"FenceDeadDies","RememberDeathIntents","RetainUnresolvedDeaths"})
            Observer.Patch(target,prefix:new HarmonyMethod(typeof(CoopSyncFixes).GetMethod(fence,Flags)!));
        Observer.Patch(Sync.GetMethod("IsMobCulledLocally",Flags)!,prefix:new HarmonyMethod(typeof(GuardianFix1Checks),nameof(Visibility)));
        Observer.Patch(typeof(Mob).GetMethod("onDie",Flags)!,prefix:new HarmonyMethod(typeof(GuardianFix1Checks),nameof(ProxyDeath)));
    }

    static void ReceiveHostDie(int id)
    {
        var dies=new[]{new NetNode.MobDie(1,id,52.66*24,33d*24,Token,"Archer|Archer")};
        Invoke(Sync,"ApplyIncomingMobDies",(object)dies);
    }

    static void PendingDeathAndQueuedHit()
    {
        Reset();
        const int id=504;
        Bind(Intended,id);
        F("GateWire",true); F("SetWireOpen",false);
        var initial=Hit(Intended);
        F("SetWireOpen",true);
        culled=true;
        ReceiveHostDie(id);
        bool deferred=Field<HashSet<Mob>>(Sync,"s_pendingCulledMobDeaths").Contains(Intended);
        bool accepted=(bool)Invoke(typeof(CoopSyncFixes),"HasCurrentBuildDeathIntent",Token,id)!;
        bool finished=(bool)Invoke(typeof(CoopSyncFixes),"ConfirmedDead",Token,id)!;
        Flush(); Flush();
        Console.WriteLine($"DEFERRED-DEATH wireClosedImmediate={initial} acceptedHostDie={accepted} deferred={deferred} locallyCompleted={finished} hp={Intended.life} sendsAfterHostDie={Sent.Count} sentId={(Sent.Count>0?Sent[0].Index:0)}");
        Check(accepted && deferred && !finished && Intended.life==0 && Sent.Count==0 && Field<int>(Sync,"s_heldClientHitCount")==0,"accepted sleeping death immediately cancels queued hit");
        F("GateWire",false);
    }

    static void DeathBeforeNative()
    {
        Reset();
        const int id=505;
        F("Manifest",id);
        Intended.elite=true;
        culled=false;
        deathBodies=0;
        var old=Puppet;
        ReceiveHostDie(id);
        Attach(Intended);
        Flush();
        ReceiveHostDie(id);
        Console.WriteLine($"EARLY-DEATH hostConfirmed={Invoke(typeof(CoopSyncFixes),"ConfirmedDead",Token,id)} deathCallbacksAfterResend={deathBodies} puppetDestroyed={old.destroyed} guardianId={Label(Intended)} guardianHP={Intended.life} guardianDeathDone={Intended.onDieDone} guardianHit={Hit(Intended)}");
        Check(deathBodies==1 && Intended.onDieDone && Intended.life==0 && old.destroyed && Sent.Count==0,"early death completes native callback once across resend");
    }

    static void ClosedAdmission()
    {
        Reset();
        F("GateWire",true); F("SetWireOpen",false);
        F("Manifest",506);
        Hit(Puppet); Hit(Intended);  // two accepted intents, before the ownership change
        Attach(Intended);
        bool incoming=(bool)Invoke(typeof(CoopSyncFixes),"WireConsumeReady",Net)!;
        if(incoming) Flush();
        bool before=Puppet.destroyed;
        string hit=Hit(Puppet);
        F("SetWireOpen",true);
        Flush();
        int held=Field<int>(Sync,"s_heldClientHitCount");
        // The rejected old-target callback must never enter the queue.
        Flush();
        int afterExpiry=Field<int>(Sync,"s_heldClientHitCount");
        Console.WriteLine($"CLOSED-RETIRE incomingEligible={incoming} owner={Label(Intended)} puppetAliveBeforeOpen={!before} hitOnPuppetWhileClosed={hit} puppetDestroyedAfterOpen={Puppet.destroyed} heldAfterOpen={held} heldAfterExpiry={afterExpiry} sent={Sent.Count}");
        Check(before && held==0 && afterExpiry==0 && Sent.Count==2 && Sent.TrueForAll(u=>u.Index==506),"handoff while closed retires old input, relays both prior hits once");
        F("GateWire",false);
    }

    static void ReturnManifest(int id,int birthId,Mob moved)
    {
        var join=F("New","WorldJoin")!;
        var manifest=F("New","MobManifest")!;
        var birth=F("New","MobBirth")!;
        F("Put",join,"Header",F("New","WorldHeader")!);
        F("Put",join,"Manifest",manifest);
        F("Put",manifest,"Generation",Token); F("Put",manifest,"Level","PrisonCourtyard");
        F("Put",birth,"Id",id); F("Put",birth,"BirthId",birthId); F("Put",birth,"Type","Archer|Archer");
        F("Put",birth,"X",52.66*24); F("Put",birth,"Y",33d*24);
        F("Put",birth,"CurrentX",(moved.cx+moved.xr)*24d); F("Put",birth,"CurrentY",33d*24);
        F("Put",birth,"Life",1119); F("Put",birth,"MaxLife",1119);
        ((IList)manifest.GetType().GetField("Entries",Flags)!.GetValue(manifest)!).Add(birth);
        Invoke(typeof(CoopSyncFixes),"ApplyJoinManifest",join);
    }

    static void RetainedMapReturn()
    {
        Reset();
        const int birth=507, next=601;
        F("Manifest",birth);
        Attach(Intended); Flush();
        var previous=Puppet;
        var map=Invoke(typeof(CoopSyncFixes),"CurrentClientBirthMap")!;
        var history=(IDictionary)map.GetType().GetField("Births",Flags)!.GetValue(map)!;
        var record=history[birth]!;
        bool stale=ReferenceEquals(previous,record.GetType().GetField("Native",Flags)!.GetValue(record)) && previous.destroyed;
        Intended.cx+=18;
        Invoke(typeof(CoopSyncFixes),"SaveVerifiedClientBirths");
        bool saved=history.Contains(birth);
        var level=Level;
        Invoke(Sync,"ResetMobTrackingStateLocked");
        Set(Sync,"currentLevel",level);
        Invoke(Sync,"AssignHostNetIdsForRebuildLocked",new List<Mob>{Intended});
        Set(Sync,"s_levelIdentityToken",Token); Set(Sync,"s_levelIdentityReady",true);
        Set(Sync,"s_levelIdentityGeneration",Field<int>(Sync,"s_levelIdentityGeneration")+1);
        Set(Fixture,"replica",NewActor());
        ReturnManifest(next,birth,Intended);
        Flush();
        Console.WriteLine($"MAP-RETURN stalePuppetInBirthHistory={stale} retainedBirthAfterSave={saved} nativeCell={Intended.cx} birthCell={Plan.cx} retainedNativeId={Label(Intended)} newPuppetId={Label(Puppet)} nativeHit={Hit(Intended)}");
        Check(!stale && saved && Id(Intended)==601 && Id(Puppet)==null && Sent.Count==1,"retained birth follows native before a second manifest");
    }

    static void BusyAdmission(int original,int newborn)
    {
        Reset();
        for (int i=0;i<original;i++) {
            var owner=NewActor();
            owner.cx=300+i;
            Bind(owner,1000+i);
        }
        for (int i=0;i<newborn;i++) {
            var mob=NewActor();
            mob.cx=400+i;
            Register(mob);
        }
        var pending=Candidate ? Map("s_registeredNatives").Count : 0;
        identityChecks=0;
        counting=true;
        try { F("ReceiveRegistry",700,Token); }
        finally { counting=false; }
        Console.WriteLine($"BUSY trackedBefore={original} registrations={newborn} pending={pending} nativeIdentityCallsInsideSingleMOBREG={identityChecks}");
        Check(identityChecks<=original,"linear registry admission "+original+"+"+newborn);
    }

    static void RegistryUsesLivePosition()
    {
        Reset();
        typeof(NetNode).GetField("_role",Flags)!.SetValue(Net,NetRole.Host);
        var hostArcher=Intended;
        hostArcher.cx=45; hostArcher.xr=.66;
        Bind(hostArcher,509); Register(hostArcher);
        hostArcher.cx=52;
        var packet=new List<NetNode.MobRegistryEntry>();
        Invoke(Sync,"BuildHostMobRegistryEntriesLocked",Token,packet);
        var codec=Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec",true)!;
        var line=(string)Invoke(codec,"BuildMobRegistryLine",Token,packet)!;
        object?[] parsed={line.Substring(7).TrimEnd(),null};
        if(!(bool)Invoke(typeof(NetNode),"TryParseMobRegistryPayload",parsed)!)throw new Exception("MOBREG decode failed");
        packet=(List<NetNode.MobRegistryEntry>)parsed[1]!;
        var birth=packet[0].Spawn;
        int transmittedCell=(int)Math.Floor(packet[0].X/24);
        Reset();
        Level.isSubLevel=false;
        Intended.elite=true;
        Set(Fixture,"registry",packet);
        Invoke(Sync,"ConsumeIncomingMobRegistry",Net);
        Attach(Intended); Flush();
        Console.WriteLine($"REGISTRY-MOVED hostBirthCell=45 transmittedCell={transmittedCell} clientPlanCell={Plan.cx} ordinaryHostId=509 localEliteId={Label(Intended)} localEliteHit={Hit(Intended)}");
        Check(transmittedCell==52 && birth.X==45 && birth.Kind=="Archer" && Id(Intended)==null && Sent.Count==0,"MOBREG round-trip separates observed birth from moving ordinary Archer");
    }

    static void ResetControl(bool full)
    {
        Reset();
        F("GateWire",true); F("SetWireOpen",false);
        F("Manifest",510);
        Hit(Puppet); Hit(Intended);
        int before=Field<int>(Sync,"s_heldClientHitCount");
        if(full) Invoke(Sync,"ResetForFullGameDispose","offline full dispose");
        else Invoke(Sync,"ClearTrackingForLevelChange");
        int after=Field<int>(Sync,"s_heldClientHitCount");
        int plans=Map("s_plannedBirths").Count;
        var replacement=(Level)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Level));
        Set(Fixture,"level",replacement);
        replacement.isSubLevel=true;
        replacement.map=(dc.level.LevelMap)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.level.LevelMap));
        var next=NewActor();
        replacement.entities=Objects(next);
        Set(Sync,"currentLevel",replacement);
        Invoke(Sync,"AssignHostNetIdsForRebuildLocked",new List<Mob>{next});
        Set(Sync,"s_levelIdentityReady",true); Set(Sync,"s_levelIdentityToken",Token);
        Set(Sync,"s_levelIdentityGeneration",Field<int>(Sync,"s_levelIdentityGeneration")+1);
        Bind(next,610); F("SetWireOpen",true); Flush();
        Console.WriteLine($"RESET full={full} heldBefore={before} heldAfter={after} plansAfter={plans} replacementId={Label(next)} sendsOnReplacement={Sent.Count}");
        Check(before==2 && after==0 && plans==0 && Sent.Count==0,"level/dispose rejects same-token old input "+full);
        F("GateWire",false);
    }

    static void Roles()
    {
        Reset();
        typeof(NetNode).GetField("_role",Flags)!.SetValue(Net,NetRole.Host);
        typeof(NetNode).GetField("ID",Flags)!.SetValue(Net,1);
        Bind(Intended,701);
        Attach(Intended);
        var hostHit=Hit(Intended);
        var hostHeld=Candidate?Field<int>(Sync,"s_heldClientHitCount"):0;
        Console.WriteLine($"HOST id={Label(Intended)} sentId={hostHit} hp={Intended.life} held={hostHeld}");
        Check(hostHit=="701" && Intended.life==1096 && hostHeld==0,"host damage control");
        Reset();
        var lobby=Sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession")!;
        lobby.GetProperty("NetRef",Flags)!.SetValue(null,null);
        ModEntry._net=null;
        Attach(Intended);
        var soloHit=Hit(Intended);
        var soloHeld=Candidate?Field<int>(Sync,"s_heldClientHitCount"):0;
        Console.WriteLine($"SOLO nativeCalls={Field<int>(Fixture,"nativeCalls")} hp={Intended.life} sent={soloHit} held={soloHeld}");
        Check(soloHit=="none" && Intended.life==1096 && soloHeld==0,"solo damage control");
    }

    static void HealthDuringTransfer()
    {
        Reset(); F("Manifest",511);
        var hostHit=new NetNode.MobHit(1,511,250,52.66*24,33d*24,"Archer|Archer",Token);
        var apply=Sync.GetMethod("ApplyIncomingMobHits",Flags,null,new[]{typeof(IReadOnlyList<NetNode.MobHit>),typeof(bool)},null)!;
        apply.Invoke(null,new object[]{new[]{hostHit},false});
        int accepted=Puppet.life;
        Attach(Intended); Flush();
        Console.WriteLine($"LIVE-HEALTH acceptedPuppetHP={accepted} newOwner={Label(Intended)} newOwnerHP={Intended.life} puppetDestroyed={Puppet.destroyed}");
        Check(accepted==250 && Intended.life==250 && Id(Intended)==511 && Puppet.destroyed,"accepted host hit transfers 250 HP");
    }

    static void ReplacementAfterClientDespawn()
    {
        Reset();
        const int id=512;
        var old=Intended;
        Attach(old); // A retained bootstrap actor has an actual native attach before rebuild.
        Invoke(Sync,"AssignHostNetIdsForRebuildLocked",new List<Mob>{old});
        F("Manifest",id);
        bool ownedInitially=Id(old)==id;
        old.destroyed=true;
        Hook_Level.orig_unregisterEntity unregister=(level,entity)=>{};
        Invoke(Sync,"Hook_Level_unregisterEntity",unregister,Level,old);
        bool dormant=Map("s_clientMobTombstonesBySyncId").Contains(id);
        var liveState=new NetNode.MobStateSnapshot(id,52.66*24,33d*24,1,900,1119,"","Archer|Archer","",Token,1d);
        var recovered=Invoke(Sync,"ResolveTrackedMobForIncomingStateLocked",liveState,null);
        var replacement=NewActor();
        Register(replacement); Attach(replacement);
        F("ReceiveRegistry",id,Token); Flush();
        Console.WriteLine($"DESPAWN-REPLACE initiallyBound={ownedInitially} tombstone={dormant} recoveredPuppet={ReferenceEquals(recovered,Puppet)} puppetId={Label(Puppet)} replacementId={Label(replacement)} replacementHit={Hit(replacement)}");
        Check(ownedInitially && dormant && ReferenceEquals(recovered,Puppet) && Id(replacement)==512 && Sent.Count==1,"genuine dormant-ID recovery hands the host ID to the returning native");
    }

    static void TypedFlagsAndRoom()
    {
        Reset();
        var room=Field<Room>(Fixture,"room");
        room.id=12;
        Plan.elite=true; Plan.inShrine=true; Plan.disableEliteSkill=true;
        var item=(dc.LootType.InvItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.LootType.InvItem));
        var inventory=(dc.tool.InventItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.tool.InventItem));
        var meta=(dc.tool.InventItemKind.Meta)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.tool.InventItemKind.Meta));
        item.Param0=inventory; inventory.kind=meta;
        meta.Param0=(dc.String)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
        Plan.loots=Objects(item); // The VM string stub returns "Archer" for this synthetic Meta loot.
        typeof(NetNode).GetField("_role",Flags)!.SetValue(Net,NetRole.Host);
        Bind(Intended,810); Attach(Intended);
        var packet=new List<NetNode.MobRegistryEntry>();
        Invoke(Sync,"BuildHostMobRegistryEntriesLocked",Token,packet);
        var key=packet[0].Spawn;
        Check(key.Room==12 && key.Flags==31 && key.Rune=="Archer" && key.Kind=="Archer","host publishes actual room, source flags and native Meta loot");
        foreach(string variant in new[]{"room","elite","shrine","skill","rune","match"})
        {
            Reset(); room=Field<Room>(Fixture,"room"); room.id=variant=="room"?13:12;
            Plan.elite=variant!="elite"; Plan.inShrine=variant!="shrine"; Plan.disableEliteSkill=variant!="skill";
            if(variant!="rune")Plan.loots=Objects(item);
            Set(Fixture,"registry",new List<NetNode.MobRegistryEntry>{new(810,Token,"Archer|Archer",52.66*24,33d*24,key)});
            Invoke(Sync,"ConsumeIncomingMobRegistry",Net); Attach(Intended); Flush();
            Check((Id(Intended)==810)==(variant=="match"),"exact published flag comparison "+variant);
        }
    }

    static void LegacyAndAmbiguity()
    {
        Reset(); Register(Intended); Attach(Intended);
        Set(Fixture,"registry",new List<NetNode.MobRegistryEntry>{new(801,Token,"Archer|Archer",52.66*24,33d*24)});
        Invoke(Sync,"ConsumeIncomingMobRegistry",Net); Flush();
        Check(Id(Intended)==null && Id(Puppet)==801,"four-column protocol-102 registry refuses unproven native identity");
        F("Manifest",801); Flush();
        Check(Id(Intended)==801 && Puppet.destroyed,"later verified publication upgrades the existing provisional owner");

        Reset(); Field<Room>(Fixture,"room").mobs=Objects(); F("Manifest",802);
        Register(Intended); Flush();
        var other=NewActor(); Register(other); Flush();
        Check(Id(Intended)==null && Id(other)==null && Hit(Intended)=="none" && Hit(other)=="none",
            "indistinguishable same-flag runtime births on consecutive frames relinquish ownership");
    }

    static void CheckWireAndDeadSnapshot()
    {
        Reset(); F("Manifest",820); Attach(Intended);
        Hit(Intended);
        var outgoing=Sent[^1];
        var codec=Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec",true)!;
        var text=(string)Invoke(codec,"BuildMobEventsLine",(object)new[]{outgoing})!;
        var old=new NetNode.MobEventUpdate(outgoing.Index,outgoing.X,outgoing.Y,outgoing.Dir,
            new[]{outgoing.Events[0]},outgoing.Type,outgoing.Generation);
        var expected=(string)Invoke(codec,"BuildMobEventsLine",(object)new[]{old})!;
        Check(text==expected && text.Contains("hit|") && text.Contains("|28"),"typed hit serializes byte-for-byte as protocol 102 text");

        Reset(); F("GateWire",true);F("SetWireOpen",false); Hit(Intended);
        var join=F("New","WorldJoin")!;
        var manifest=F("New","MobManifest")!;
        var dead=F("New","MobBirth")!;
        F("Put",join,"Header",F("New","WorldHeader")!);
        F("Put",join,"Manifest",manifest); F("Put",manifest,"Generation",Token); F("Put",manifest,"Level","PrisonCourtyard");
        F("Put",dead,"Id",821);F("Put",dead,"BirthId",821);F("Put",dead,"Type","Archer|Archer");
        F("Put",dead,"Dead",true);F("Put",dead,"Spawn",new NetNode.MobSpawn(0,52,32,3,"Archer",null));
        ((IList)manifest.GetType().GetField("Entries",Flags)!.GetValue(manifest)!).Add(dead);
        culled=false;deathBodies=0;
        Invoke(typeof(CoopSyncFixes),"ApplyJoinManifest",join);
        Attach(Intended);F("SetWireOpen",true);Flush();ReceiveHostDie(821);
        Check(Intended.onDieDone && deathBodies==1 && Sent.Count==0 && Field<int>(Sync,"s_heldClientHitCount")==0,
            "dead-first manifest completes the late native once and cancels its unpublished input");
        F("GateWire",false);
    }

    public static void Run()
    {
        // GuardianChecks installed the shared VM fixture in this offline process.
        NeighborAlreadyRegistered();
        RuntimeArrivals();
        AliasCollision();
        if(Candidate) {
            InstallDeathPath();
            PendingDeathAndQueuedHit();
            DeathBeforeNative();
            ClosedAdmission();
            RetainedMapReturn();
        }
        Observer.Patch(Sync.GetMethod("AreLikelySameNativeMobProxy",Flags)!,
            prefix:new HarmonyMethod(typeof(GuardianFix1Checks).GetMethod(nameof(CountIdentity))!, Priority.First));
        BusyAdmission(32,32);
        BusyAdmission(64,64);
        RegistryUsesLivePosition();
        if(Candidate) {
            F("Fields",typeof(dc.level.LevelMap),"id");
            ResetControl(false);
            ResetControl(true);
        }
        Roles();
        if(Candidate) HealthDuringTransfer();
        ReplacementAfterClientDespawn();
        TypedFlagsAndRoom();
        LegacyAndAmbiguity();
        CheckWireAndDeadSnapshot();
        Console.WriteLine($"GUARDIAN FIX1 checks={checks} pass={checks-failures} fail={failures}");
        if(failures!=0)throw new Exception("Guardian fix 1 replay failed");
    }
}
