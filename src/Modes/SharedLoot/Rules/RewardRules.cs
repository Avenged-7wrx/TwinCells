// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
namespace TwinCells.Modes.SharedLoot;

internal static class RewardRules
{
    // Native enum fidelity matters: QuarterUp is BagItem (Hero.pickItem #2008), not Consumable.
    public static bool IsScroll(string? itemClass, string? kind) =>
        itemClass == "BagItem" && kind is ("QuarterUp" or "BrutalityUp" or "TacticUp" or "SurvivalUp") ||
        itemClass == "Consumable" && kind != "QuarterUp" && ScrollRules.Scroll(kind);

    public static bool IsKey(string? itemClass, string? kind) => itemClass == "BagItem" && !IsScroll(itemClass, kind) && LootLedger.ValidKey(kind);
    public static bool IsSharedItem(string? itemClass, string? kind) => IsScroll(itemClass, kind) || itemClass == "Meta" || IsKey(itemClass, kind);
}
