// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootRewardRulesTests
{
    public static void TestNativeBagItemQuarterUpIsASharedFragmentAndNeverADoorKey(TestContext t)
    {
        Need(RewardRules.IsScroll("BagItem", "QuarterUp") && RewardRules.IsSharedItem("BagItem", "QuarterUp") && !RewardRules.IsKey("BagItem", "QuarterUp"));
        Need(!RewardRules.IsScroll("Consumable", "QuarterUp") && !RewardRules.IsSharedItem("Consumable", "QuarterUp"));
    }

    public static void TestNativeBagItemSingleStatUpgradesAreScrollEntitlementsAndNeverQuestKeys(TestContext t)
    {
        foreach (var kind in new[]
        {
            "BrutalityUp",
            "TacticUp",
            "SurvivalUp"
        }

        )
        {
            Need(RewardRules.IsScroll("BagItem", kind) && RewardRules.IsSharedItem("BagItem", kind), kind + " must follow actual Hero.pickItem stat-upgrade branch");
            Need(!RewardRules.IsKey("BagItem", kind), kind + " must not enter shared key resources");
            Need(!RewardRules.IsScroll("bagitem", kind) && !RewardRules.IsScroll("Weapon", kind), kind + " native class must remain exact");
        }
    }

    public static void TestActualFullScrollConsumablesShareIndependentlyOfFragmentNativeClass(TestContext t)
    {
        foreach (var kind in new[]
        {
            "AnyUp",
            "AllUp",
            "BrutalityUp",
            "TacticUp",
            "SurvivalUp",
            "BTUp",
            "BSUp",
            "TSUp"
        }

        )
        {
            Need(RewardRules.IsScroll("Consumable", kind) && RewardRules.IsSharedItem("Consumable", kind), kind);
            Need(!RewardRules.IsKey("Consumable", kind) && !RewardRules.IsScroll("Meta", kind));
        }
    }

    public static void TestMetaPermanentProgressionItemsAreSharedButNeverStatChoicesOrKeys(TestContext t)
    {
        foreach (var kind in new[]
        {
            "VineRune",
            "TeleportRune",
            "RamRune",
            "SpiderRune"
        }

        )
            Need(RewardRules.IsSharedItem("Meta", kind) && !RewardRules.IsScroll("Meta", kind) && !RewardRules.IsKey("Meta", kind));
    }

    public static void TestNativeKeyBagsUseSharedResourcePathWithoutFragmentCollision(TestContext t)
    {
        foreach (var key in new[]
        {
            "PrisonKey",
            "VillageKey",
            "ClockTowerKey",
            "BossKey"
        }

        )
            Need(RewardRules.IsKey("BagItem", key) && RewardRules.IsSharedItem("BagItem", key) && !RewardRules.IsScroll("BagItem", key));
        foreach (var key in new[]
        {
            null,
            "",
            "bad key",
            "bad-key",
            new string ('A', 97)
        }

        )
            Need(!RewardRules.IsKey("BagItem", key));
    }

    public static void TestOrdinaryWeaponsSkillsFoodAndUnknownClassesDoNotEnterSharedProgression(TestContext t)
    {
        foreach (var sample in new[]
        {
            ("Weapon", "StartSword"),
            ("Skill", "IceGrenade"),
            ("Consumable", "Food"),
            ("Consumable", "Flask"),
            ("Unknown", "QuarterUp"),
            ("bagitem", "QuarterUp"),
            ("meta", "VineRune")
        }

        )
            Need(!RewardRules.IsSharedItem(sample.Item1, sample.Item2), sample.ToString());
        Need(!RewardRules.IsSharedItem(null, null));
    }
}
