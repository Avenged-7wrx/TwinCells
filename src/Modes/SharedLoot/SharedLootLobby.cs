// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M2 BETA1 B4: Shared Loot is a player beta mode. The PAIR host may offer it unless TC_SHARED_LOOT_DISABLE=1 on that PC
// (SwitchTable); every gate reads LobbySession.SharedLootOptionsEnabled. The texts below are the player-facing ones.
// Pure: no game or platform type (the offline suite compiles this file alone).
namespace TwinCells.Modes.SharedLoot;

internal static class SharedLootLobby
{
    internal static bool CanStart(int mode, bool enabled) => mode == (int)LootMode.Ordinary ||
        mode == (int)LootMode.SharedLoot && enabled;

    internal static string Name(int mode, bool russian) => mode == (int)LootMode.SharedLoot
        ? (russian ? "Общая добыча" : "Shared Loot")
        : (russian ? "Обычный" : "Ordinary");

    // The hint of the host's mode button on the PAIR panel.
    internal static string Help(bool russian) => russian
        ? "Бета. Золото общее. Клетки получают оба. Вещи получает тот, кто их поднял."
        : "Beta. Shared gold. Both get cells. Gear goes to whoever picks it up.";

    // Why this PC cannot start, continue or accept a Shared Loot run. offBy is the switch whose value 1 turned the mode
    // off (SwitchSnapshot.SharedLootOffBy); null when something else did (no switch table, a missing GameProxy member).
    internal static string Unavailable(bool russian, string? offBy) => offBy != null
        ? (russian ? "Общая добыча выключена на этом ПК (" : "Shared Loot is off on this PC (") + offBy + "=1)."
        : russian ? "Общая добыча недоступна на этом ПК (подробности в журнале)." : "Shared Loot is unavailable on this PC (see the log).";

    // Shown once per run on each PC when the loot channel goes off (LOOT_OFF, sent or received): the fault path only.
    internal static string OffNotice(bool russian) => russian
        ? "Общая добыча отключена до конца забега из-за ошибки. Игра продолжается в обычном режиме."
        : "Shared Loot is off for the rest of this run after an error. Play continues as Ordinary.";

    // Shown once per chest when the partner opened his copy of it while the two players were in different rooms.
    internal static string EmptyChestNotice(bool russian) => russian
        ? "Напарник уже открыл этот сундук."
        : "Your partner already opened this chest.";

    // Follows the notice above, and repeats when a player quits such a run: no later shared save can be proven any more.
    internal static string UnsavedNotice(bool russian) => russian
        ? "Прогресс этого забега больше не сохраняется. Продолжение начнётся с последнего общего сохранения."
        : "Progress is no longer saved in this run. Continue returns to the last shared save.";

    // Save and Quit while the partner stands in another room: the first press stays in the run, the next one leaves.
    internal static string ApartNotice(bool russian) => russian
        ? "Для сохранения встретьтесь с напарником в одной комнате. Выйдите ещё раз, чтобы уйти без сохранения."
        : "Meet your partner in the same room to save. Quit again to leave without saving.";

    internal static string CutNotice(bool russian) => russian
        ? "Сохранение не готово. Завершите выбор предмета или выйдите ещё раз без сохранения."
        : "Save pending. Finish any item swap or quit again to leave without saving.";

    // Save and Quit while a scene, a dialog or a popup is open, on this PC or on the host's: the same two steps.
    internal static string SceneNotice(bool russian, bool partner) => partner
        ? russian ? "Дождитесь конца сцены или выбора предмета у напарника. Выйдите ещё раз, чтобы уйти без сохранения."
            : "Wait for your partner to finish the scene or item swap. Quit again to leave without saving."
        : russian ? "Идёт сцена. Дождитесь её конца, чтобы сохраниться, или выйдите ещё раз без сохранения."
            : "A scene is open. Wait for its end to save, or quit again to leave without saving.";

    // Shown to the host once per run, when he first leaves a floor after the partner's connection was lost.
    internal static string AloneNotice(bool russian) => russian
        ? "Напарника нет: общий прогресс не сохраняется. Продолжение начнётся с последнего общего сохранения."
        : "Your partner is gone: shared progress is not saved. Continue returns to the last shared save.";
}
