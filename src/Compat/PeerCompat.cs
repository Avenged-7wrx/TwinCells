// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Compatibility decisions against older peers (project plan section 6: hard break with Alpha2 and 0.5.1) and the texts the
// refusal shows. Pure: no game, DCCM or Steam types; tests/offline/CompatTests.cs runs these functions directly.
//
// Wire facts this file relies on (VERIFIED in 57af5cf and the Alpha2 pack sources):
//   * HELLO/WELCOME are "TAG|<protocol>|<build>"; the legacy validator needs exactly 3 fields, equal protocol and an
//     exactly equal build (server.NetNode.Handshake.cs). On failure it calls LobbySession.NotifyProtocolMismatch with
//     the remote protocol (0 when the field is not a number) and the build field.
//   * 0.5.1 sends protocol 19, build "0.8.91".
//   * Alpha2 sends protocol 19, build "0.8.91+TwinCells-Alpha2+csf1.3a..." (token "+TwinCells-Alpha2", exact-token rule:
//     followed by '+' or the end, once). Its CAP "lobby is full" reject has protocol 0 and "[dccoop-cap2]" in the build.
//   * Steam lobbies of 0.5.1 and Alpha2 carry dccm_mod=DeadCellsMultiplayerMod, dccm_protocol=19, dccm_build=0.8.91 and
//     no tc_proto / tc_build.
using System;
using System.Globalization;
using TwinCells.Identity;

namespace TwinCells.Compat
{
    public enum PeerKind
    {
        /// <summary>Same protocol and same build: compatible.</summary>
        Same = 0,
        /// <summary>An incompatible Twin Cells build or protocol revision.</summary>
        OtherTwinCellsBuild = 1,
        /// <summary>Twin Cells Alpha2 (protocol 19 with the +TwinCells-Alpha2 token).</summary>
        Alpha2 = 2,
        /// <summary>The original mod (DeadCellsMultiplayerMod 0.5.1 or older; protocol 1-99 without the Alpha2 token).</summary>
        OriginalMod = 3,
        /// <summary>A malformed or otherwise unknown line.</summary>
        Unknown = 4,
        /// <summary>A Steam lobby of Alpha2 or the original mod (no tc_proto; the two look the same there).</summary>
        LegacyLobby = 5,
        /// <summary>A peer of this protocol whose co-op core (part 19) is switched off or did not start.</summary>
        CoreUnavailable = 6,
    }

    public enum LobbyVerdict
    {
        /// <summary>Lobby data has not arrived yet: keep pumping callbacks.</summary>
        Wait = 0,
        Ok = 1,
        /// <summary>A lobby of Alpha2 or the original mod (no tc_proto).</summary>
        RefuseLegacy = 2,
        /// <summary>A Twin Cells lobby with another tc_proto / protocol / build.</summary>
        RefuseOtherBuild = 3,
        /// <summary>A lobby that is not a Twin Cells lobby at all.</summary>
        RefuseForeign = 4,
        RefuseNotJoinable = 5,
    }

    public static class PeerCompat
    {
        public const string Alpha2Token = "+TwinCells-Alpha2";
        public const string Alpha2CapMarker = "[dccoop-cap2]";

        // A host without its wire core sends the lobby cap's reject form in place of WELCOME: protocol 0 and the reason
        // in the build field. Plain ASCII without '|' or '+', because the validators split on both.
        public const string CoreMarker = "[tc-core-off]";
        public const string CoreReason = "CO-OP CORE OFF ON HOST " + CoreMarker;

        // Steam lobby keys. dccm_* are the legacy keys (still written, project plan section 3); tc_* are ours.
        public const string LobbyMarkerKey = "dccm_mod";
        public const string LobbyMarkerValue = Product.Name;
        public const string LobbyProtocolKey = "dccm_protocol";
        public const string LobbyBuildKey = "dccm_build";
        public const string LobbyTcProtoKey = "tc_proto";
        public const string LobbyTcBuildKey = "tc_build";

        /// <summary>
        /// Tag that starts every Steam lobby refusal error this file produces. The error string crosses the Steam worker
        /// process boundary as text; the menu recognises the refusal by this tag (<see cref="TryParseLobbyRefusal"/>).
        /// </summary>
        public const string LobbyRefusalTag = "[TwinCells.Compat] lobby refused: ";

        public static string ProtocolText => Product.Protocol.ToString(CultureInfo.InvariantCulture);

        // ------------------------------------------------------------------ handshake

        /// <summary>The exact-token rule of the Alpha2 pack (LobbyVersionRules.TokenIndex): one complete occurrence.</summary>
        public static bool HasAlpha2Token(string? build)
        {
            if (build == null)
                return false;
            var at = build.IndexOf(Alpha2Token, StringComparison.Ordinal);
            if (at < 0)
                return false;
            var end = at + Alpha2Token.Length;
            if (end < build.Length && build[end] != '+')
                return false;
            return build.IndexOf(Alpha2Token, end, StringComparison.Ordinal) < 0;
        }

        /// <summary>
        /// Classifies the peer from the values the legacy validator reports (remote protocol and build field). The local
        /// identity is <see cref="Product"/>. Build comparison is OrdinalIgnoreCase, as in the legacy validator.
        /// </summary>
        public static PeerKind Classify(int remoteProtocol, string? remoteBuild)
        {
            var build = string.IsNullOrWhiteSpace(remoteBuild) ? string.Empty : remoteBuild.Trim();
            if (remoteProtocol == Product.Protocol)
            {
                return string.Equals(build, TwinCells.Story.StoryProtocol.Build, StringComparison.OrdinalIgnoreCase)
                    ? PeerKind.Same
                    : PeerKind.OtherTwinCellsBuild;
            }

            if (remoteProtocol == 0 && build.StartsWith(CoreReason, StringComparison.Ordinal))
                return PeerKind.CoreUnavailable;

            // The Alpha2 CoopLobby "lobby is full" reject (protocol 0, CAP marker) also comes from an Alpha2 host.
            if (HasAlpha2Token(build) || (remoteProtocol == 0 && build.IndexOf(Alpha2CapMarker, StringComparison.Ordinal) >= 0))
                return PeerKind.Alpha2;
            if (remoteProtocol >= 100 && build.StartsWith(Product.Name + "-", StringComparison.OrdinalIgnoreCase))
                return PeerKind.OtherTwinCellsBuild;
            if (remoteProtocol > 0 && remoteProtocol < 100)
                return PeerKind.OriginalMod;
            return PeerKind.Unknown;
        }

        /// <summary>
        /// Splits a raw HELLO/WELCOME line the way the legacy validator does and classifies it. Returns
        /// <see cref="PeerKind.Unknown"/> for anything that is not "TAG|n|build" with the expected tag.
        /// </summary>
        public static PeerKind ClassifyLine(string? line, string expectedTag)
        {
            if (string.IsNullOrWhiteSpace(line))
                return PeerKind.Unknown;
            var parts = line.TrimEnd('\r', '\n').Split('|');
            if (parts.Length != 3 || !string.Equals(parts[0], expectedTag, StringComparison.OrdinalIgnoreCase))
                return PeerKind.Unknown;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var protocol))
                return PeerKind.Unknown;
            return Classify(protocol, parts[2]);
        }

        /// <summary>
        /// The reject for a guest of a host without its wire core, built from that host's own WELCOME. A capability suffix
        /// stays, so the guest's base validator reports protocol 0 and the reason. Without part 19 there is none, and the
        /// guest's capability check reports the same two.
        /// </summary>
        public static string CoreRejectLine(string welcome)
        {
            var build = welcome.TrimEnd('\r', '\n').Split('|') is [_, _, var field] ? field : string.Empty;
            var suffix = build.IndexOf('+');
            return "WELCOME|0|" + CoreReason + (suffix < 0 ? string.Empty : build.Substring(suffix)) + "\n";
        }

        /// <summary>Longest WELCOME line kept for the refusal backstop (<see cref="IsRecordableWelcome"/>).</summary>
        public const int MaxRecordedWelcomeChars = 512;

        /// <summary>
        /// True for a line the client may keep as "the first WELCOME it received" (review R2-1): when the host closes
        /// the connection before the queued WELCOME action runs, the disconnect path uses the kept line to still show
        /// the refusal. Only "WELCOME|..." lines of at most 512 printable ASCII characters qualify; an Alpha2
        /// "lobby is full" CAP reject is never taken as evidence of a version refusal.
        /// </summary>
        public static bool IsRecordableWelcome(string? line)
        {
            if (string.IsNullOrEmpty(line) || line.Length > MaxRecordedWelcomeChars)
                return false;
            if (!line.StartsWith("WELCOME|", StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (var c in line)
            {
                if (c < 0x20 || c > 0x7E)
                    return false;
            }

            return line.IndexOf(Alpha2CapMarker, StringComparison.Ordinal) < 0;
        }

        /// <summary>HELLO with the build identity selected at startup (without the newline).</summary>
        public static string HelloLine => "HELLO|" + ProtocolText + "|" + TwinCells.Story.StoryProtocol.Build;

        public static string WelcomeLine => "WELCOME|" + ProtocolText + "|" + TwinCells.Story.StoryProtocol.Build;

        // ------------------------------------------------------------------ Steam lobby

        /// <summary>
        /// Join-side decision for a Steam lobby (replaces the body of SteamConnect.TryValidateLobbyCompatibility).
        /// Null values count as empty. <paramref name="error"/> is empty unless the verdict is a refusal.
        /// </summary>
        public static LobbyVerdict DecideLobby(
            string? marker,
            string? protocolRaw,
            string? build,
            string? tcProto,
            string? tcBuild,
            string? joinable,
            out string error)
        {
            error = string.Empty;
            marker ??= string.Empty;
            protocolRaw ??= string.Empty;
            build ??= string.Empty;
            tcProto ??= string.Empty;
            tcBuild ??= string.Empty;
            joinable ??= string.Empty;

            // The base mod's marker without tc_proto is an Alpha2 or 0.5.1 lobby (and pre-v0.4.3 lobbies have no
            // protocol/build keys at all): refuse at once instead of waiting for keys that may never come (review R2-4).
            if (string.IsNullOrWhiteSpace(tcProto) && string.Equals(marker.Trim(), LegacyNames.BaseMod, StringComparison.Ordinal))
            {
                error = LobbyRefusalTag + "kind=legacy marker=" + marker + " protocol=" + protocolRaw + " build=" + build;
                return LobbyVerdict.RefuseLegacy;
            }

            // Legacy rule: the three legacy keys are written by every mod version; until all three are visible the
            // lobby data is still propagating.
            if (string.IsNullOrWhiteSpace(marker) || string.IsNullOrWhiteSpace(protocolRaw) || string.IsNullOrWhiteSpace(build))
                return LobbyVerdict.Wait;

            var ours = string.Equals(marker, LobbyMarkerValue, StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(tcProto))
            {
                if (ours)
                    return LobbyVerdict.Wait; // our own lobby, tc_* not visible yet (written in the same batch)
                error = LobbyRefusalTag + "kind=legacy marker=" + marker + " protocol=" + protocolRaw + " build=" + build;
                return LobbyVerdict.RefuseLegacy;
            }

            if (!ours)
            {
                error = LobbyRefusalTag + "kind=foreign marker=" + marker + " tc_proto=" + tcProto;
                return LobbyVerdict.RefuseForeign;
            }

            if (!string.Equals(tcProto.Trim(), ProtocolText, StringComparison.Ordinal) ||
                !int.TryParse(protocolRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var protocol) ||
                protocol != Product.Protocol ||
                !string.Equals(build, TwinCells.Story.StoryProtocol.Build, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(tcBuild) && !string.Equals(tcBuild, TwinCells.Story.StoryProtocol.Build, StringComparison.OrdinalIgnoreCase)))
            {
                error = LobbyRefusalTag + "kind=other-build tc_proto=" + tcProto + " tc_build=" + tcBuild +
                        " protocol=" + protocolRaw + " build=" + build + " local=" + TwinCells.Story.StoryProtocol.Build;
                return LobbyVerdict.RefuseOtherBuild;
            }

            if (string.IsNullOrWhiteSpace(tcBuild))
                return LobbyVerdict.Wait;

            if (string.Equals(joinable, "0", StringComparison.Ordinal))
            {
                error = "Steam lobby is no longer joinable";
                return LobbyVerdict.RefuseNotJoinable;
            }

            return LobbyVerdict.Ok;
        }

        /// <summary>
        /// Join by lobby code (review R2-4): the code search filters on our marker, so an Alpha2 / 0.5.1 lobby code is
        /// "not found". When a second search with the base mod's marker finds the code, this tagged refusal is the error.
        /// </summary>
        // (string.Concat with separate arguments: a "+" chain of constants would be folded into one new string literal
        // containing the old mod name, which gate G6 does not allow.)
        public static string LegacyLobbyCodeRefusal(string code) =>
            string.Concat(LobbyRefusalTag, "kind=legacy marker=", LegacyNames.BaseMod, " code=", code);

        /// <summary>Recognises a refusal produced by <see cref="DecideLobby"/> in a join error string.</summary>
        public static bool TryParseLobbyRefusal(string? error, out PeerKind kind)
        {
            kind = PeerKind.Unknown;
            if (string.IsNullOrEmpty(error))
                return false;
            var at = error.IndexOf(LobbyRefusalTag, StringComparison.Ordinal);
            if (at < 0)
                return false;
            var rest = error.Substring(at + LobbyRefusalTag.Length);
            if (rest.StartsWith("kind=legacy", StringComparison.Ordinal))
                kind = PeerKind.LegacyLobby; // Alpha2 and 0.5.1 lobbies look the same; the text names both
            else if (rest.StartsWith("kind=other-build", StringComparison.Ordinal))
                kind = PeerKind.OtherTwinCellsBuild;
            else
                kind = PeerKind.Unknown;
            return true;
        }

        // ------------------------------------------------------------------ texts

        /// <summary>
        /// The game language id is dc.Lang.LANG ("ru", "en", ... ; workshop languages look like "code:item"). Only
        /// Russian has its own text; every other language uses English, as the Alpha2 LobbyText does.
        /// </summary>
        public static bool IsRussianLanguageId(string? langId)
        {
            if (string.IsNullOrEmpty(langId))
                return false;
            var colon = langId.IndexOf(':');
            if (colon > 0)
                langId = langId.Substring(0, colon);
            return string.Equals(langId.Trim(), "ru", StringComparison.OrdinalIgnoreCase);
        }

        // Inside the game fonts' glyph sets: no em dash, ellipsis, NBSP or typographic quotes. The release the legacy and
        // unknown texts ask for is Product.Version itself (a constant expression, folded at compile time), so an identity
        // bump cannot leave an older release name in a refusal.
        public const string LegacyPeerRu = "Партнёр использует Twin Cells Alpha2 или исходный мод. Обоим игрокам нужна Twin Cells " + Product.Version + ".";
        public const string LegacyPeerEn = "The partner has Twin Cells Alpha2 or the original mod. Both players need Twin Cells " + Product.Version + ".";
        public const string OtherBuildRu = "У партнёра другая сборка Twin Cells. Обоим игрокам нужна одна и та же сборка Twin Cells.";
        public const string OtherBuildEn = "The partner has another Twin Cells build. Both players need the same Twin Cells build.";
        public const string UnknownPeerRu = "Игра партнёра несовместима. Обоим игрокам нужна Twin Cells " + Product.Version + ".";
        public const string UnknownPeerEn = "The partner's game is not compatible. Both players need Twin Cells " + Product.Version + ".";

        public const string TitleRu = "Другая версия Twin Cells";
        public const string TitleEn = "Different Twin Cells version";

        public const string CoreTitleRu = "Совместная игра недоступна";
        public const string CoreTitleEn = "Co-op is unavailable";
        public const string PeerCoreRu = "У другого игрока выключено или не запустилось ядро совместной игры. Ему нужно перезапустить игру и проверить журнал.";
        public const string PeerCoreEn = "The other player's co-op core is off or did not start. They need to restart the game and check the log.";

        // A switch stays set across a restart, so the text has to ask for more than one.
        public static string LocalCoreBody(bool russian, bool switchedOff) => switchedOff
            ? (russian
                ? "В этой игре выключено ядро совместной игры. Уберите этот параметр и перезапустите игру."
                : "The co-op core of this game is switched off. Remove that setting and restart the game.")
            : russian
                ? "В этой игре не запустилось ядро совместной игры. Перезапустите игру."
                : "The co-op core of this game did not start. Restart the game.";

        public static string CoreNotStarted(bool russian) => russian
            ? "часть синхронизации не запустилась, подробности в журнале"
            : "the synchronization part did not start, see the log";

        public static string Title(PeerKind kind, bool russian) => kind == PeerKind.CoreUnavailable
            ? (russian ? CoreTitleRu : CoreTitleEn)
            : russian ? TitleRu : TitleEn;

        /// <summary>The refusal body text for the menu popup, the host notice and the Steam join popup.</summary>
        public static string Body(PeerKind kind, bool russian)
        {
            switch (kind)
            {
                case PeerKind.Alpha2:
                case PeerKind.OriginalMod:
                case PeerKind.LegacyLobby:
                    return russian ? LegacyPeerRu : LegacyPeerEn;
                case PeerKind.OtherTwinCellsBuild:
                    return russian ? OtherBuildRu : OtherBuildEn;
                case PeerKind.CoreUnavailable:
                    return russian ? PeerCoreRu : PeerCoreEn;

                default:
                    return russian ? UnknownPeerRu : UnknownPeerEn;
            }
        }

        /// <summary>Stable lower-case name of a kind for log lines.</summary>
        public static string LogName(PeerKind kind)
        {
            switch (kind)
            {
                case PeerKind.Same: return "same";
                case PeerKind.OtherTwinCellsBuild: return "other-twincells-build";
                case PeerKind.Alpha2: return "alpha2";
                case PeerKind.OriginalMod: return "original-mod";
                case PeerKind.LegacyLobby: return "alpha2-or-original-mod-lobby";
                case PeerKind.CoreUnavailable: return "core-unavailable";

                default: return "unknown";
            }
        }
    }
}
