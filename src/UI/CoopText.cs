// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Russian texts for messages that the packaged res.pak does not have. That pak is the one of the 0.5.1 release (pinned in
// build/inputs.tsv), so an entry added to legacy/Resourcefile/lang/main.ru.po never reaches a player. New code writes both
// languages with LobbySession.PairText. This table covers the older GetText messages. tests/offline/Test-CoopTexts.ps1
// checks that every message has a Russian text.
using System.Collections.Generic;

namespace TwinCells.UI
{
    internal static class CoopText
    {
        internal static readonly Dictionary<string, string> Russian = new()
        {
            // in a run
            ["All players are down."] = "Все игроки пали.",
            ["Teammate reached the exit. Following in {0} seconds..."] = "Напарник дошёл до выхода. Переход за ним через {0} с...",
            ["Still waiting for your friend at this exit."] = "Напарник ещё не подошёл к этому выходу.",
            ["The exit stays sealed until the boss falls."] = "Выход закрыт, пока босс не побеждён.",
            ["Boss Rush could not synchronize with your friend. Approach the door again to retry."] =
                "Не удалось начать Boss Rush вместе с напарником. Подойдите к двери ещё раз.",
            ["Run failed to synchronize with your friend. Please return to the menu and retry."] =
                "Не удалось синхронизировать забег с напарником. Вернитесь в меню и попробуйте снова.",
            // session
            ["Co-op restart failed ({0}). Rejoin from the menu."] = "Совместный перезапуск не удался ({0}). Подключитесь заново из меню.",
            ["Host cancelled the co-op run launch."] = "Хост отменил запуск совместного забега.",
            // lobby buttons and lines
            ["Not all players ready"] = "Не все игроки готовы",
            ["Toggle your ready state"] = "Переключить свою готовность",
            ["Continue the selected multiplayer save"] = "Продолжить выбранное сохранение кооператива",
            ["Configure and launch multiplayer custom mode"] = "Настроить и запустить особый режим",
            ["Connected — ready up and wait for the host to launch."] = "Подключено. Отметьте готовность и ждите запуска.",
            ["LAN lobby — waiting for players. Launch unlocks when everyone is Ready."] =
                "Лобби LAN. Запуск откроется, когда все будут готовы.",
            ["Steam lobby — invite friends, then launch when everyone is Ready."] =
                "Лобби Steam. Пригласите друга. Запуск откроется, когда все будут готовы.",
            // options
            ["Boss sync trace logging"] = "Журнал синхронизации боссов",
            ["Show perf logs"] = "Журнал производительности",
            ["Controls threshold-based [Perf] hitch and slowdown logging."] = "Записывать подтормаживания в журнал.",
            // guest lobby
            ["Transport: Steam"] = "Подключение: Steam",
            ["Transport: LAN"] = "Подключение: LAN",
        };

        /// <summary>localized is what the game's text table returned: the message itself when it has no entry.</summary>
        internal static string Local(string message, string? localized)
        {
            if (!string.IsNullOrEmpty(localized) && localized != message)
                return localized;
            return Russian.TryGetValue(message, out var text) && GameLanguage.IsRussian() ? text : message;
        }
    }
}
