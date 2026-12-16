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
}
