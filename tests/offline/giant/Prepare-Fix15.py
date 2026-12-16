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


bridge(repo / "tests/offline/fixtures/BossReplicaOwnerChecks.cs",
       ("timedHeap ? timedActor : Arrays[__instance][__0]",
        "timedHeap ? timedActor : ReferenceEquals(__instance, reviewAwardList) ? reviewAwardValues[__0] : Arrays[__instance][__0]"))
bridge(story / "review-giant-fix12/ReviewCases.cs",
       ("        DrawSlice(8872,62,63,door);", "        BindStoryDoors();\n        NativeBossDoorSeal(door);"),
       ("        DrawSlice(8873,7,8,reviewDoor);", "        NativeBossDoorOpen(reviewDoor);"),
       ("    public static void ReviewLocalReward()\n    {\n        SetUpValidatedReview();",
        "    public static void ReviewLocalReward()\n    {\n        SetUpValidatedReview();\n        BindStoryAchievement();"))
if "--historical" in sys.argv[4:]:
    sys.exit(0)
bridge(story / "review-giant-fix13/IndependentOrders.cs",
       ("static void AwardHooks()\n    {", "static void AwardHooks()\n    {\n        BindStoryAchievement();"))
bridge(story / "review-giant-fix13/MoreOrders.cs",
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
