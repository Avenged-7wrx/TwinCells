using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using dc;
using dc.achievements;
using dc.cine;
using dc.en.inter;
using dc.en.inter.door;
using dc.hl.types;
using HaxeProxy.Runtime;

public static partial class BossReplicaOwnerChecks
{
    static Hook__Achievements.hook_setAchievement? storyAchievement;
    static Hook_Credits.hook_stop? storyCreditsStop;
    static Hook_BossDoor.hook_closeAndLock? storyDoorSeal;
    static Hook_BossDoor.hook_openAndUnlock? storyDoorOpen;
    static Hook_Door.hook_unserialize? storyDoorRestore;
    static bool storyDoorsBound;
    static dc.pr.Game? storyBossRushGame;
    static dc.pr.Game? storyTrainingGame;

    public static bool DetachedStoryBossRush(dc.pr.Game __instance, ref bool __result)
    {
        __result = ReferenceEquals(__instance, storyBossRushGame);
        return false;
    }

    public static bool DetachedStoryTraining(dc.pr.Game __instance, ref bool __result)
    {
        __result = ReferenceEquals(__instance, storyTrainingGame);
        return false;
    }

    static void BindStoryAchievement()
    {
        Patch(typeof(ArrayObj), "pop", nameof(NativeAwardPop));
        Fields(typeof(dc.pr.Game), "data", "user");
        Fields(typeof(dc.tool.GameData), "curRunId", "gameSeed");
        Fields(typeof(dc.User), "userId");
        Patch(typeof(dc.pr.Game), "isBossRush", nameof(DetachedStoryBossRush));
        Patch(typeof(dc.pr.Game), "isTraining", nameof(DetachedStoryTraining));
        if (Sync.GetMethod("Hook_StoryAchievement", Any) is { } hook)
        {
            Hooks.Patch(hook, transpiler: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(DetachWorldGlobals)));
            storyAchievement = hook.CreateDelegate<Hook__Achievements.hook_setAchievement>();
        }
        if (Sync.GetMethod("ReconcileVampireKiller", Any) is { } reconcile)
            Hooks.Patch(reconcile, transpiler: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(DetachVampireKillerPayout)));
        if (Sync.GetMethod("Hook_StoryCreditsStop", Any) is { } stop)
        {
            Hooks.Patch(stop, transpiler: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(DetachWorldGlobals)));
            storyCreditsStop = stop.CreateDelegate<Hook_Credits.hook_stop>();
        }
    }

    public static bool NativeAwardPop(ArrayObj __instance, ref object? __result)
    {
        if (!ReferenceEquals(__instance, reviewAwardList)) return true;
        // Pinned #51 shrinks length and clears the vacated backing-array slot.
        __result = null;
        if (__instance.length > 0)
        {
            int last = --__instance.length;
            __result = reviewAwardValues[last];
            reviewAwardValues[last] = null;
        }
        return false;
    }

    static int NativeAchievementRequests(EAchievement feat, Ref<bool> display)
    {
        int requests = 0;
        void Set(EAchievement _, Ref<bool> __) => requests++;
        if (storyAchievement != null) storyAchievement(Set, feat, display);
        else Set(feat, display);
        return requests;
    }

    public static IEnumerable<CodeInstruction> DetachVampireKillerPayout(IEnumerable<CodeInstruction> body)
    {
        foreach (var instruction in DetachAwardFields(body))
        {
            if (instruction.Calls(Method(typeof(Achievements), "get_Class")))
            {
                instruction.opcode = OpCodes.Ldnull;
                instruction.operand = null;
            }
            else if (instruction.Calls(Method(typeof(dc._Achievements), "get_setAchievement")))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = Method(typeof(BossReplicaOwnerChecks), nameof(DetachedAchievementFunction));
            }
            else if (instruction.Calls(Method(typeof(HlAction<EAchievement, Ref<bool>>), "Invoke")))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = Method(typeof(BossReplicaOwnerChecks), nameof(NativeVampireKillerRequest));
            }
            yield return instruction;
        }
    }

    static HlAction<EAchievement, Ref<bool>> DetachedAchievementFunction(dc._Achievements _) => null!;

    static void NativeVampireKillerRequest(HlAction<EAchievement, Ref<bool>> _, EAchievement feat, Ref<bool> display)
    {
        Require(feat is EAchievement.FEAT_VKILLER_KILL_DOOKU, "wrong native achievement");
        NativeAchievementRequests(feat, display);
    }

    static void NativeCreditsStop(Credits credits, Hook_Credits.orig_stop native)
    {
        if (storyCreditsStop != null) storyCreditsStop(native, credits);
        else native(credits);
    }

    static void BindStoryDoors()
    {
        if (storyDoorsBound) return;
        storyDoorsBound = true;
        Fields(typeof(Door), "locked", "_closed", "broken");
        Fields(typeof(BossDoor), "bgFx");
        storyDoorSeal = Sync.GetMethod("Hook_BossDoor_closeAndLock", Any)?.CreateDelegate<Hook_BossDoor.hook_closeAndLock>();
        storyDoorOpen = Sync.GetMethod("Hook_BossDoor_openAndUnlock", Any)?.CreateDelegate<Hook_BossDoor.hook_openAndUnlock>();
        storyDoorRestore = Sync.GetMethod("Hook_Door_unserialize", Any)?.CreateDelegate<Hook_Door.hook_unserialize>();
        if (Sync.GetMethod("UnlockCompletedDoor", Any) is { } unlock)
            Hooks.Patch(unlock, transpiler: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(BindDoorOpenEndpoint)));
    }

    static void NativeBossDoorRestore(BossDoor door, Hook_Door.orig_unserialize native)
    {
        if (storyDoorRestore != null) storyDoorRestore(native, door, null!);
        else native(door, null!);
    }

    static void NativeBossDoorSeal(BossDoor door, bool purple = false)
    {
        door._level = level;
        void Close(BossDoor target, HlAction _)
        {
            // #8872 calls closeFast, writes the lock, and attaches the Purple FX.
            target._closed = true;
            DrawSlice(8872, 62, 63, target);
            if (purple) target.bgFx = Blank<dc.libs.heaps.slib.HSprite>();
        }
        if (storyDoorSeal != null) storyDoorSeal(Close, door, null!);
        else Close(door, null!);
    }

    public static IEnumerable<CodeInstruction> BindDoorOpenEndpoint(IEnumerable<CodeInstruction> body)
    {
        var target = typeof(BossDoor).GetMethod("openAndUnlock", Any, null, new[] { typeof(Ref<int>) }, null)!;
        foreach (var instruction in body)
        {
            if (instruction.Calls(target))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = Method(typeof(BossReplicaOwnerChecks), nameof(DetachedBossDoorOpen));
            }
            yield return instruction;
        }
    }

    static void NativeBossDoorOpen(BossDoor door) => DetachedBossDoorOpen(door, Ref<int>.Null);

    public static void DetachedBossDoorOpen(BossDoor door, Ref<int> duration)
    {
        door._level = level;
        void Open(BossDoor target, Ref<int> _)
        {
            // #8873 delegates to Door.open before clearing locked and removing the FX.
            if (Harmony.GetPatchInfo(Method(typeof(Door), "open")) is { Prefixes.Count: > 0 })
                target.open(1, null, null);
            else if (!target.broken)
                target._closed = false;
            DrawSlice(8873, 7, 8, target);
            target.bgFx = null;
        }
        if (storyDoorOpen != null) storyDoorOpen(Open, door, duration);
        else Open(door, duration);
    }
}
