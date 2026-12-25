"""Connect the archived engine slices to the generated hook entry points."""
from pathlib import Path
import sys

repo, story, stage = map(Path, sys.argv[1:4])
review = story / "review-giant-fix14" / "controls"
stage.mkdir(parents=True, exist_ok=True)


def bridge(source, *edits):
    target = stage / source.name
    text = (target if target.exists() else source).read_text(encoding="utf-8-sig")
    for before, after in edits:
        if text.count(before) != 1:
            raise ValueError(f"{source.name}: expected one engine boundary: {before}")
        text = text.replace(before, after)
    target.write_text(text, encoding="utf-8")


def door_guard(method):
    call = method + ".Invoke(receiver,new object[]{reviewDoor"
    return (call + "})", call + ',new DeadCellsMultiplayerMod.Interaction.InterDoorEvent(1,96,144,"state_open",false,"offline-story")})')


if "--direct" in sys.argv[4:]:
    # Fix13's direct joins use the same detached transfer boundary as Manifest().
    # The physical variants still deliver the actual ticket through ReadWireTicket.
    bridge(story / "review-giant-fix11/WireHistory.cs",
           ('        var join=PrepareReviewJoin(json,run);\n        Fix("ApplyJoinManifest",join);',
            '        var join=PrepareReviewJoin(json,run);\n'
            '        long transfer=++sequence;\n'
            '        WriteValue(Header(join),"TransferId",transfer);\n'
            '        Fix("ApplyJoinManifest",join);\n'
            '        BindFixtureTicket(transfer);'))
bridge(repo / "tests/offline/fixtures/BossReplicaOwnerChecks.cs",
       ("timedHeap ? timedActor : Arrays[__instance][__0]",
        "timedHeap ? timedActor : ReferenceEquals(__instance, reviewAwardList) ? reviewAwardValues[__0] : Arrays[__instance][__0]"))
bridge(story / "review-giant-fix12/ReviewCases.cs",
       door_guard("guard"),
       ("        DrawSlice(8872,62,63,door);", "        BindStoryDoors();\n        NativeBossDoorSeal(door);"),
       ("        DrawSlice(8873,7,8,reviewDoor);", "        NativeBossDoorOpen(reviewDoor);"),
       ("    public static void ReviewLocalReward()\n    {\n        SetUpValidatedReview();",
        "    public static void ReviewLocalReward()\n    {\n        SetUpValidatedReview();\n        BindStoryAchievement();"))
if "--historical" in sys.argv[4:]:
    if "--rebuild" in sys.argv[4:]:
        # A second native room on this ticket can still see the first death.
        # A new connection or host epoch must forget it (W01).
        bridge(story / "review-giant-fix12/ReviewCases.cs",
               ("RecreateClientRoom(false,false);\n                    manager=", "RebuildOnTicket();\n                    manager="),
               ("RecreateClientRoom(false,false);\n            var successor=", "RebuildOnTicket();\n            var successor="))
        bridge(repo / "tests/offline/giant/NativeOrderChecks.cs",
               ("RecreateClientRoom(false,false);OrderRoom();", "RebuildOnTicket();OrderRoom();"))
        bridge(stage / "WireHistory.cs",
               ("PhysicalReceive(json,run);", "PhysicalReceive(json,run,sameTicket:true);"))
    sys.exit(0)


def host_descriptor(seed, sequence):
    return (f'CoordinatorCall("CreateOrReuseHostDescriptor",{seed},{sequence},"new","offline-story",'
            '0d,0,0,(ulong)0,0,0,0,0,null,null,(ulong)0,null)', f"HostDescriptor({seed},{sequence})")


bridge(story / "review-giant-fix13/ConnectedOptions.cs",
       host_descriptor(4091, 1), host_descriptor(4092, 2),
       ('"ActivationContext",hostContext,captureRequest),null,null', '"ActivationContext",hostContext,captureRequest),captureRequest,null,null'),
       ("graph={capture[2]!=null} manifest={capture[3]!=null}", "graph={capture[3]!=null} manifest={capture[4]!=null}"),
       ("(string)capture[3]!", "(string)capture[4]!"),
       ("(string)capture[2]!", "(string)capture[3]!"),
       ("acceptRun={physicalDescriptor,null,false}", "acceptRun={physicalDescriptor,null,true,null,false,false}"),
       ("(bool)acceptRun[2]!", "(bool)acceptRun[4]!"),
       ('GameFrame();Ingest("CSFJFINISH"+data);', 'GameFrame();DeliverTicket(header,nonce);Ingest("CSFJFINISH"+data);'))
bridge(story / "review-giant-fix13/WireTransitions.cs",
       host_descriptor(4091, 1),
       ("descriptorArgs = {physicalDescriptor, null, false}", "descriptorArgs = {physicalDescriptor, null, true, null, false, false}"))

# #7547:38 is allocation only. The review already replays the constructor's
# #790 -> #2357 below it. The shared proxy constructor (Spawn) also registers.
bridge(story / "review-giant-fix13/RegisteredWaves.cs",
       ("            var part = new BeholderTtcl(boss._level, boss.cx, 6, 0, 0);\n"
        "            part._level = null!;",
        "            var part = Blank<BeholderTtcl>();"))

# Keep the original sync-off/on GC control. Check per-ID identity with sync
# active before that teardown, and after the other three repeat operations.
bridge(review / "ActorOrders.cs",
       ('        foreach(bool alternate in new[]{false,true})',
        '        int missingWaves=0;\n        foreach(bool alternate in new[]{false,true})'),
       ('            SetMenu(true);string run=Guid.NewGuid().ToString("N");PhysicalReceive(manifest,run);',
        '            int beforeWave=registrations;\n'
        '            SetMenu(true);string run=Guid.NewGuid().ToString("N");PhysicalReceive(manifest,run);'),
       ('            var sibling=OrderArcher(10);NativeOps(861,0,15,sibling);',
        '            int bound=canonical.Count(m=>m!=null);\n'
        '            if(bound!=3){\n'
        '                Console.WriteLine($"WAVE-REPEAT order={timing} alias={alternate} bound={bound}/3");\n'
        '                missingWaves++;continue;\n'
        '            }\n'
        '            Require(registrations-beforeWave==3 && canonical.Distinct().Count()==3,"expected three distinct host births");\n'
        '            var sibling=OrderArcher(10);NativeOps(861,0,15,sibling);'),
       ('            switch(timing){',
        '            int same=0;\n            switch(timing){'),
       ('case "registry":for(int i=0;i<3;i++)RegistryBatch(WireRoundTrip(bodyRow));break;',
        'case "registry":for(int i=0;i<3;i++){RegistryBatch(WireRoundTrip(bodyRow));RegistryBatch(WireRoundTrip(sent.Rows));}break;'),
       ('case "option":SetMenu(false);',
        'case "option":\n'
        '                    ToggleWavePosition();\n'
        '                    same=RetainedHostParts(sent.Rows,canonical,boss);\n'
        '                    Require(registrations==adds && disposed==collections,"menu rebuilt an active wave");\n'
        '                    SetMenu(false);'),
       ('            var now=sent.Rows.Select(r=>ById(r.NetId)).ToArray();',
        '            if(timing!="option")same=RetainedHostParts(sent.Rows,canonical,boss);\n'
        '            var now=sent.Rows.Select(r=>ById(r.NetId)).ToArray();'),
       ('alias={alternate} nativeIdConfirmed=', 'alias={alternate} bound={bound}/3 activeSame={same}/3 nativeIdConfirmed='),
       ('            returnThin=false;\n        }\n    }',
        '            returnThin=false;\n        }\n'
        '        Require(missingWaves==0,$"host tentacles missing in {missingWaves}/8 waves");\n    }'))
bridge(story / "review-giant-fix13/IndependentOrders.cs",
       door_guard('Method(it,"ShouldRejectRemoteDoorOpen")'),
       ("static void AwardHooks()\n    {", "static void AwardHooks()\n    {\n        BindStoryAchievement();"))
bridge(story / "review-giant-fix13/MoreOrders.cs",
       door_guard('Method(obj,"ShouldRejectRemoteDoorOpen")'),
       door_guard('Method(it,"ShouldRejectRemoteDoorOpen")'),
       ("void Seal(){DrawSlice(8872,62,63,reviewDoor);",
        "void Seal(){BindStoryDoors();NativeBossDoorSeal(reviewDoor);"))
bridge(repo / "tests/offline/giant/ToggleBackChecks.cs",
       ("if (lockFirst) DrawSlice(8872, 62, 63, reviewDoor);", "if (lockFirst) NativeBossDoorSeal(reviewDoor);"),
       ("if (!lockFirst) DrawSlice(8872, 62, 63, reviewDoor);", "if (!lockFirst) NativeBossDoorSeal(reviewDoor);"),
       ("            DrawSlice(8872, 62, 63, reviewDoor);\n            RunFrames(3);",
        "            NativeBossDoorSeal(reviewDoor);\n            RunFrames(3);"),
       ("            DrawSlice(8872, 62, 63, reviewDoor);\n            RunFrames(180);",
        "            NativeBossDoorSeal(reviewDoor);\n            RunFrames(180);"))
bridge(review / "DoorOrders.cs",
       ("        reviewDoor._closed=true; // closeFast / set_closed\n"
        "        DrawSlice(8872,62,63,reviewDoor);\n"
        "        if(purple)reviewDoor.bgFx=Blank<dc.libs.heaps.slib.HSprite>(); // #8872/66..73; no renderer",
        "        NativeBossDoorSeal(reviewDoor,purple);"))
bridge(review / "LateClone.cs",
       ("            reviewDoor.open(1,null,null);\n            DrawSlice(8873,7,8,reviewDoor);",
        "            NativeBossDoorOpen(reviewDoor);"))
bridge(review / "RewardOrders.cs",
       ("                    calls++; break;",
        "                    calls+=NativeAchievementRequests((EAchievement)registers[a[2]]!, HaxeProxy.Runtime.Ref<bool>.Null); break;"),
       ("                SetMenu(true);\n                BeginMode(\"existing client\");",
        "                Call(\"ResetForFullGameDispose\",\"independent notice history\");\n"
        "                SetMenu(true);\n                BeginMode(\"existing client\");"),
       ("            SetMenu(true);\n            BeginMode(\"existing client\");",
        "            Call(\"ResetForFullGameDispose\",\"independent credits history\");\n"
        "            SetMenu(true);\n            BeginMode(\"existing client\");"))
bridge(review / "RestoredAwards.cs",
       ("            SetMenu(true);\n            BeginMode(\"existing client\");",
        "            Call(\"ResetForFullGameDispose\",\"independent save history\");\n"
        "            SetMenu(true);\n            BeginMode(\"existing client\");"))
bridge(review / "NativeLocalRewards.cs",
       ("                SetMenu(true);BeginMode(\"existing client\");PhysicalHandshake();SetMenu(!hostEnabled);",
        "                Call(\"ResetForFullGameDispose\",\"independent native finish history\");\n"
        "                SetMenu(true);BeginMode(\"existing client\");PhysicalHandshake();SetMenu(!hostEnabled);"),
       ("                SetMenu(true);BeginMode(\"existing client\");PhysicalHandshake();SetMenu(guestOn);",
        "                Call(\"ResetForFullGameDispose\",\"independent cinematic history\");\n"
        "                SetMenu(true);BeginMode(\"existing client\");PhysicalHandshake();SetMenu(guestOn);"))
bridge(repo / "tests/offline/giant/StoryReceiptEffects.cs",
       ("        catRequests++;", "        catRequests += NativeAchievementRequests(feat, display);"),
       ("                BeginMode(\"existing client\");",
        "                Call(\"ResetForFullGameDispose\",\"independent reward history\");\n"
        "                BeginMode(\"existing client\");"))
