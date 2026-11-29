using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using dc.tool;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
public sealed partial class CoopSyncFixes
{
    internal static bool RemoteWeaponEquipReady;
    internal static long RemoteWeaponEquipAlreadyCorrect, RemoteWeaponEquipForwarded;
    private static readonly MethodInfo RemoteNativeEquip = typeof(Inventory).GetMethod("equip",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(InventItem) }, null)
        ?? throw new MissingMethodException(typeof(Inventory).FullName, "equip");

    private static void InitializeRemoteWeaponEquip(Harmony harmony)
    {
        if (RemoteWeaponEquipReady) return;
        var target = HookHub.Method(typeof(ModEntry), nameof(ModEntry.ApplyRemoteWeaponUpdate),// M1 TARGET (migration design 1.4 item 2): the five-argument overload by its exact parameter types
            typeof(int), typeof(string), typeof(int), typeof(int), typeof(int?));
            // (the designator throws itself for a missing method: the ?? throw goes with SRC's lookup)
            //
        HookHub.Patch(ModuleId.SyncFixes, harmony, target, transpiler: HookHub.Transpiler(typeof(CoopSyncFixes), nameof(RewriteRemoteWeaponEquip)));// M1 HOOK (migration design 1.4)
        RemoteWeaponEquipReady = true;
    }

    private static IEnumerable<CodeInstruction> RewriteRemoteWeaponEquip(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        var replacement = typeof(CoopSyncFixes).GetMethod(nameof(EquipRemoteWeaponOnce), Flags);
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(RemoteNativeEquip))
            {
                // Stack: inventory, item. The third instance-method argument is
                // the sender's requested slot. Keep all labels/exception boundaries.
                var slot = new CodeInstruction(OpCodes.Ldarg_3);
                slot.labels.AddRange(instruction.labels); instruction.labels.Clear();
                slot.blocks.AddRange(instruction.blocks); instruction.blocks.Clear();
                yield return slot;
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                replaced++;
            }
            yield return instruction;
        }
        HookHub.Matched(replaced); if (replaced != 1) throw new InvalidOperationException("Pinned remote weapon equip callsite changed");// M1 REPORT (D-M1-22): the Inventory.equip calls the matching replaced, build/transpilers.tsv slot 11
    }

    private static bool EquipRemoteWeaponOnce(Inventory inventory, InventItem item, int requestedSlot)
    {
        // Native Inventory.add already calls equip. In the pinned receiver the
        // subsequent posID assignment puts the item in its intended remote slot.
        // Calling equip again searches for another empty slot, moving the item.
        // Skip only the exact native item that is already in the requested slot.
        if (!Disabled("REMOTE_WEAPON_SLOT") && inventory != null && item != null &&
            (requestedSlot == 0 || requestedSlot == 1) && item.posID == requestedSlot)
        {
            var equipped = inventory.getEquippedWeaponOn(requestedSlot);
            if (equipped != null && item.HashlinkPointer != IntPtr.Zero &&
                equipped.HashlinkPointer == item.HashlinkPointer)
            {
                Interlocked.Increment(ref RemoteWeaponEquipAlreadyCorrect);
                return true;
            }
        }
        Interlocked.Increment(ref RemoteWeaponEquipForwarded);
        return inventory.equip(item);
    }
}
