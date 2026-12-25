using System.Globalization;
using System.Text;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    internal static bool IsWireCoord(double value) => double.IsFinite(value) && Math.Abs(value) <= 1e7;

    private static bool TryParseCoord(ReadOnlySpan<char> text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && IsWireCoord(value);

    private static bool TryParseCell(ReadOnlySpan<char> text, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && IsWireCoord(value);

    // Older mob records omit the motion tail. A present, invalid component rejects the batch.
    private static bool TryParseMobMotion(string[] fields, int start, out double time, out double dx, out double dy)
    {
        time = dx = dy = 0;
        return (fields.Length <= start || TryParseCoord(fields[start], out time)) &&
               (fields.Length <= start + 1 || TryParseCoord(fields[start + 1], out dx)) &&
               (fields.Length <= start + 2 || TryParseCoord(fields[start + 2], out dy));
    }

    private static void ParseAnimPayload(ReadOnlySpan<char> payload, out int? parsedId, out ReadOnlySpan<char> animName, out int? queue, out bool? gFlag)
    {
        parsedId = null;
        queue = null;
        gFlag = null;

        // Keep the ignored tail in the fifth range. Only an admitted name becomes a string.
        Span<Range> parts = stackalloc Range[5];
        int count = payload.Split(parts, '|');
        var startIndex = 0;
        if (count >= 2 &&
            int.TryParse(payload[parts[0]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        animName = payload[parts[startIndex]];

        if (count > startIndex + 1 &&
            int.TryParse(payload[parts[startIndex + 1]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedQ))
            queue = parsedQ;

        if (count > startIndex + 2 && TryParseBoolToken(payload[parts[startIndex + 2]], out var parsedBool))
            gFlag = parsedBool;
    }

    private static void ParseRoomPayload(string payload, out int? parsedId, out string levelId, out int roomId, out int? branch)
    {
        parsedId = null;
        levelId = string.Empty;
        roomId = -1;
        branch = null;

        if (string.IsNullOrWhiteSpace(payload))
            return;

        var parts = payload.Split('|');
        if (parts.Length >= 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRemoteId))
        {
            parsedId = parsedRemoteId;
            levelId = parts[1];
            if (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out roomId) &&
                !string.IsNullOrWhiteSpace(levelId) && parts.Length == 4)
                branch = InteractionRoom.ReadBranch(parts[3]);
            return;
        }

        if (parts.Length >= 2)
        {
            levelId = parts[0];
            _ = int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out roomId);
        }
    }


    private static void ParseHeadAnimPayload(string payload, out int? parsedId, out string animName)
    {
        parsedId = null;
        animName = string.Empty;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            animName = parts[startIndex];
    }

    private static void ParseWeaponPayload(string payload, out int? parsedId, out string kind, out int slot, out int permanentId, out int? ammo)
    {
        parsedId = null;
        kind = string.Empty;
        slot = -1;
        permanentId = 0;
        ammo = null;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            kind = parts[startIndex];

        if (parts.Length > startIndex + 1 &&
            int.TryParse(parts[startIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSlot))
            slot = parsedSlot;

        if (parts.Length > startIndex + 2 &&
            int.TryParse(parts[startIndex + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPermanent))
            permanentId = parsedPermanent;

        if (parts.Length > startIndex + 3 &&
            int.TryParse(parts[startIndex + 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAmmo))
            ammo = parsedAmmo;
    }

    private static void ParseAttackPayload(
        string payload,
        out int? parsedId,
        out string kind,
        out int slot,
        out int permanentId,
        out int? ammo,
        out RemoteAttackAction action)
    {
        ParseWeaponPayload(payload, out parsedId, out kind, out slot, out permanentId, out ammo);
        action = RemoteAttackAction.Attack;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            startIndex = 1;
        }

        var firstOptionalIndex = startIndex + 3;
        var actionIndex = -1;
        if (parts.Length > firstOptionalIndex)
        {
            if (int.TryParse(parts[firstOptionalIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                actionIndex = firstOptionalIndex + 1;
            else
                actionIndex = firstOptionalIndex;
        }

        if (actionIndex >= 0 && parts.Length > actionIndex)
            action = ParseAttackActionToken(parts[actionIndex]);
    }

    private static RemoteAttackAction ParseAttackActionToken(string? rawAction)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            return RemoteAttackAction.Attack;

        var action = rawAction.Trim();
        if (action.Equals("INT", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("INTERRUPT", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("I", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("1", StringComparison.OrdinalIgnoreCase))
        {
            return RemoteAttackAction.Interrupt;
        }

        return RemoteAttackAction.Attack;
    }

    private static void ParseHpPayload(string payload, out int? parsedId, out int life, out int maxLife, out int lif, out int bonusLife, out int recover)
    {
        parsedId = null;
        life = 0;
        maxLife = 0;
        lif = 0;
        bonusLife = 0;
        recover = 0;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 6 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex &&
            int.TryParse(parts[startIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLife))
            life = parsedLife;
        if (parts.Length > startIndex + 1 &&
            int.TryParse(parts[startIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMaxLife))
            maxLife = parsedMaxLife;
        if (parts.Length > startIndex + 2 &&
            int.TryParse(parts[startIndex + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLif))
            lif = parsedLif;
        if (parts.Length > startIndex + 3 &&
            int.TryParse(parts[startIndex + 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBonusLife))
            bonusLife = parsedBonusLife;
        if (parts.Length > startIndex + 4 &&
            int.TryParse(parts[startIndex + 4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRecover))
            recover = parsedRecover;
    }

    private static void ParseCoopStatePayload(string payload, out string coopId, out bool hasContinueSave)
    {
        coopId = string.Empty;
        hasContinueSave = false;
        if (string.IsNullOrWhiteSpace(payload))
            return;

        var parts = payload.Split(new[] { '|' }, 2);
        coopId = SanitizeProtocolToken(parts[0], 128);
        if (parts.Length >= 2)
            hasContinueSave = string.Equals(parts[1], "1", StringComparison.Ordinal) ||
                              string.Equals(parts[1], "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// MOBREG payload: generation|netId,escapedType,x,y;...
    /// </summary>
    private static bool TryParseMobRegistryPayload(string payload, out List<MobRegistryEntry> entries)
    {
        entries = new List<MobRegistryEntry>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var genSep = payload.IndexOf('|');
        if (genSep <= 0)
            return false;

        if (!int.TryParse(payload.AsSpan(0, genSep), NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
            return false;

        var table = payload[(genSep + 1)..];
        if (string.IsNullOrWhiteSpace(table))
            return true;

        var chunks = table.Split(';', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < chunks.Length; i++)
        {
            var parts = chunks[i].Split(',');
            int columns = parts.Length;
            if (columns < 4)
                continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var netId))
                continue;
            if (!TryParseCoord(parts[2], out var x) || !TryParseCoord(parts[3], out var y))
            {
                entries.Clear();
                return false;
            }

            string type;
            try
            {
                type = Uri.UnescapeDataString(parts[1] ?? string.Empty);
            }
            catch
            {
                type = parts[1] ?? string.Empty;
            }

            MobSpawn spawn = default;
            if (columns != 4 && MobsSynchronization.IsEncounterPart(type))
            {
                int mode = 0;
                double damage = 0;
                if (columns is < 5 or > 7 || !long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var owner) ||
                    columns >= 6 && !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out mode) ||
                    columns == 7 && !double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out damage) ||
                    !MobsSynchronization.BossPartRoster.Valid(type, owner, mode, damage)) continue;
                BossPartActivation? activation = null;
                if (i + 1 < chunks.Length && chunks[i + 1].StartsWith("A,", StringComparison.Ordinal))
                {
                    var fields = chunks[++i].Split(',');
                    if (fields.Length != 4 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int attack) ||
                        !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int life) ||
                        fields[3] is not ("0" or "1") || attack < 1 || life < 1) continue;
                    activation = new(attack, life, fields[3] == "1");
                }
                entries.Add(new MobRegistryEntry(netId, generation, type, x, y)
                    { BossOwner = owner, BossSlot = mode, HurtParent = damage, Activation = activation });
                continue;
            }
            if (columns == 10 &&
                int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int room) &&
                int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cx) &&
                int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cy) &&
                int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int flags))
            {
                spawn = new(room, cx, cy, flags, Uri.UnescapeDataString(parts[8]),
                    parts[9].Length == 0 ? null : Uri.UnescapeDataString(parts[9]));
            }
            entries.Add(new MobRegistryEntry(netId, generation, type, x, y, spawn));
        }
        return true;
    }

    // The epoch prefix sees the sender but not the transport object. Use the same
    // physical inbox on both sides of the ordered handoff, even after slot reuse.
    internal TwinCells.Network.ReceiveInbox? OrderedMobInbox(string line, int? sender, out long generation)
    {
        generation = Volatile.Read(ref _pairAdmissionGeneration);
        if (!line.StartsWith("MOBEPOCH|", StringComparison.Ordinal)) return null;
        var body = InnerMobLine(line);
        if (IsMoveBody(body) || body.StartsWith("MOBREG|", StringComparison.OrdinalIgnoreCase)) return null;
        if (!IsHost) return sender is 1 ? _clientReceive : null;
        if (sender is not int id || _clientsLock == null) return null;
        lock (_clientsLock)
        {
            if (_clients != null && _clients.TryGetValue(id, out var tcp)) return tcp.Receive;
            if (_steamClients != null && _steamClients.TryGetValue(id, out var steam)) return steam.Receive;
            return null;
        }
    }


    // Keep both original Harmony entry points. Short rows and malformed integer
    // fields are skipped. Invalid coordinates or present motion fields abort all
    // rows. The last range absorbs extensions after the three optional values.
    private static void ParseMobRows(ReadOnlySpan<char> payload, List<MobStateSnapshot>? states, List<MobMoveSnapshot>? moves)
    {
        var integer = NumberStyles.Integer;
        var inv = CultureInfo.InvariantCulture;
        int tail = states != null ? 10 : 6;
        Span<Range> fields = stackalloc Range[14];
        foreach (var range in payload.Split(';'))
        {
            var row = payload[range];
            int count = row.Split(fields, ',');
            if (count < tail || !int.TryParse(row[fields[0]], integer, inv, out var index)) continue;
            if (!TryParseCoord(row[fields[1]], out var x) || !TryParseCoord(row[fields[2]], out var y))
            {
                states?.Clear();
                moves?.Clear();
                return;
            }
            if (!int.TryParse(row[fields[3]], integer, inv, out var dir)) continue;
            int life = 0, maxLife = 0;
            if (states != null && (!int.TryParse(row[fields[4]], integer, inv, out life) ||
                !int.TryParse(row[fields[5]], integer, inv, out maxLife))) continue;
            if (!int.TryParse(row[fields[states != null ? 6 : 4]], integer, inv, out var generation)) continue;
            double time = 0, dx = 0, dy = 0;
            if ((count > tail && !TryParseCoord(row[fields[tail]], out time)) ||
                (count > tail + 1 && !TryParseCoord(row[fields[tail + 1]], out dx)) ||
                (count > tail + 2 && !TryParseCoord(row[fields[tail + 2]], out dy)))
            {
                states?.Clear();
                moves?.Clear();
                return;
            }
            if (states != null)
                states.Add(new(index, x, y, dir, life, maxLife, row[fields[7]].ToString(), row[fields[8]].ToString(),
                    row[fields[9]].ToString(), generation, time, dx, dy));
            else
                moves!.Add(new(index, x, y, dir, row[fields[5]].ToString(), generation, time, dx, dy));
        }
    }

    private static List<MobStateSnapshot> ParseMobStatesPayload(string payload)
    {
        var states = new List<MobStateSnapshot>();
        if (TwinCells.Platform.SwitchTable.Receive.DecodeOutsideLock)
        {
            ParseMobRows(payload, states, null);
            return states;
        }
        if (string.IsNullOrWhiteSpace(payload))
            return states;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length < 10)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!TryParseCoord(parts[1], out var x) || !TryParseCoord(parts[2], out var y))
            {
                states.Clear();
                return states;
            }
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var life))
                continue;
            if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLife))
                continue;
            if (!int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
                continue;

            var animPayload = parts[7];
            var type = parts.Length > 8 ? parts[8] : string.Empty;
            var statePayload = parts.Length > 9 ? parts[9] : string.Empty;
            if (!TryParseMobMotion(parts, 10, out var time, out var dx, out var dy))
            {
                states.Clear();
                return states;
            }

            states.Add(new MobStateSnapshot(index, x, y, dir, life, maxLife, animPayload, type, statePayload, generation, time, dx, dy));
        }

        return states;
    }

    private static List<MobMoveSnapshot> ParseMobMovesPayload(string payload)
    {
        var moves = new List<MobMoveSnapshot>();
        if (TwinCells.Platform.SwitchTable.Receive.DecodeOutsideLock)
        {
            ParseMobRows(payload, null, moves);
            return moves;
        }
        if (string.IsNullOrWhiteSpace(payload))
            return moves;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length < 6)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!TryParseCoord(parts[1], out var x) || !TryParseCoord(parts[2], out var y))
            {
                moves.Clear();
                return moves;
            }
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
                continue;

            var animPayload = parts[5];
            if (!TryParseMobMotion(parts, 6, out var time, out var dx, out var dy))
            {
                moves.Clear();
                return moves;
            }

            moves.Add(new MobMoveSnapshot(index, x, y, dir, animPayload, generation, time, dx, dy));
        }

        return moves;
    }

    private static bool TryParseMobHitPayload(string payload, int? senderId, bool forceSenderId, out MobHit hit)
    {
        hit = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp))
            return false;
        if (!TryParseCoord(parts[3], out var x))
            return false;
        if (!TryParseCoord(parts[4], out var y))
            return false;

        var generation = 0;
        var typeIndex = 5;
        if (parts.Length > 5 &&
            int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGeneration))
        {
            generation = parsedGeneration;
            typeIndex = 6;
        }

        var type = parts.Length > typeIndex ? parts[typeIndex] : string.Empty;
        hit = new MobHit(parsedUserId, mobIndex, hp, x, y, type, generation);
        return true;
    }

    private static bool TryParseMobDiePayload(string payload, int? senderId, bool forceSenderId, out MobDie die)
    {
        die = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!TryParseCoord(parts[2], out var x))
            return false;
        if (!TryParseCoord(parts[3], out var y))
            return false;

        var generation = 0;
        if (parts.Length > 4)
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        var type = string.Empty;
        if (parts.Length > 5 && !string.IsNullOrWhiteSpace(parts[5]))
        {
            try
            {
                type = Encoding.UTF8.GetString(Convert.FromBase64String(parts[5]));
            }
            catch
            {
                type = string.Empty;
            }
        }

        var reward = parts.Length > 6 && parts[6] is "T" or "W" or "C" or "V" ? parts[6][0] : '\0';
        die = new MobDie(parsedUserId, mobIndex, x, y, generation, type, reward);
        return true;
    }

    private static bool TryParseMobAttackPayload(string payload, out MobAttack attack)
    {
        attack = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split(',');
        if (parts.Length < 7)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;

        string skillId;
        try
        {
            skillId = Uri.UnescapeDataString(parts[1]);
        }
        catch
        {
            skillId = parts[1];
        }

        if (string.IsNullOrWhiteSpace(skillId))
            return false;

        var requiresTargetInArea = parts[2] == "1";
        var hasData = parts[3] == "1";

        int? data = null;
        if (hasData)
        {
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedData))
                return false;
            data = parsedData;
        }

        if (!TryParseCoord(parts[5], out var x))
            return false;
        if (!TryParseCoord(parts[6], out var y))
            return false;

        var targetUserId = 0;
        if (parts.Length > 7)
            int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetUserId);

        var dir = 0;
        if (parts.Length > 8)
            int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out dir);

        var generation = 0;
        if (parts.Length > 9)
            int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        attack = new MobAttack(mobIndex, skillId, requiresTargetInArea, data, x, y, targetUserId, dir, generation: generation);
        return true;
    }

    /// <summary>Parse attack event: attack|skillId|blockSec|forcedDirSec|reqTarget|data|targetUid|dir[|attackSeq] (8-9 parts)</summary>
    private static bool TryParseMobAttackEvent(string ev, int index, double x, double y, int dir, string type, int generation, out MobAttack attack)
    {
        attack = default;
        if (string.IsNullOrEmpty(ev) || !ev.StartsWith("attack|", StringComparison.Ordinal))
            return false;

        var parts = ev.Split('|');
        if (parts.Length < 8)
            return false;

        string skillId;
        try
        {
            skillId = Uri.UnescapeDataString(parts[1]);
        }
        catch
        {
            skillId = parts[1];
        }

        if (string.IsNullOrWhiteSpace(skillId))
            return false;

        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var blockSec))
            blockSec = 0;
        if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var forcedDirSec))
            forcedDirSec = 0;
        var requiresTargetInArea = parts[4] == "1";
        var dataVal = 0;
        int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out dataVal);
        int? data = dataVal != 0 ? dataVal : null;
        var targetUserId = 0;
        int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetUserId);
        var attackDir = 0;
        if (parts.Length > 7)
            int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out attackDir);

        // Phase 3 (optional): per-boss monotonic attack sequence for deterministic replay/reorder drop.
        var attackSeq = 0;
        if (parts.Length > 8)
            int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out attackSeq);

        attack = new MobAttack(index, skillId, requiresTargetInArea, data, x, y, targetUserId, attackDir != 0 ? attackDir : dir, blockSec, forcedDirSec, type ?? string.Empty, generation, attackSeq,
            parts.Length > 9 ? parts[9] : null);
        return true;
    }

    /// <summary>
    /// The MOBEVENT payload of a live link (docs/protocol-113.md, B56). Each row holds one event, and one bad row refuses
    /// the line. A host reads the strikes of one seat. A guest reads verdicts and attack cues.
    /// </summary>
    internal static bool TryParseCombatEvents(ReadOnlySpan<char> payload, bool host, int seat,
        out List<MobHit>? hits, out List<MobAttack>? attacks)
    {
        hits = null;
        attacks = null;
        if (payload.IsEmpty || payload.IndexOfAny('\r', '\n', '\0') >= 0 || Encoding.UTF8.GetByteCount(payload) +
            MobWireBinary.EnvelopeBytes + "MOBEVENT|\n".Length > CombatRecord.LineBytes) return false;
        string type = string.Empty;
        while (true)
        {
            int cut = payload.IndexOf(';');
            if (!TryParseCombatEvent(cut < 0 ? payload : payload[..cut], host, seat, ref type, ref hits, ref attacks)) return false;
            if (cut < 0) return true;
            payload = payload[(cut + 1)..];
        }
    }

    private static bool TryParseCombatEvent(ReadOnlySpan<char> row, bool host, int seat, ref string type,
        ref List<MobHit>? hits, ref List<MobAttack>? attacks)
    {
        int mark = row.IndexOf('\u00A7');
        if (mark < 0) return false;
        ReadOnlySpan<char> head = row[..mark], text = row[(mark + 1)..];
        // The last range keeps the whole signature, with any comma of its own.
        Span<Range> h = stackalloc Range[6];
        if (text.IndexOf('\u00A7') >= 0 || head.Split(h, ',') != 6 ||
            !CombatRecord.Number(head[h[0]], 1, int.MaxValue, out long id) ||
            !CombatRecord.Coordinate(head[h[1]], out double x) || !CombatRecord.Coordinate(head[h[2]], out double y) ||
            !CombatRecord.Number(head[h[3]], -1, 1, out long dir) ||
            !CombatRecord.Number(head[h[4]], 1, int.MaxValue, out long generation) ||
            !CombatRecord.ValidType(head[h[5]], out _)) return false;
        // The rows of a fight against one enemy repeat its signature.
        if (!head[h[5]].SequenceEqual(type)) type = head[h[5]].ToString();

        if (!host && text.StartsWith("attack|"))
        {
            if (!TryParseMobAttackEvent(text.ToString(), (int)id, x, y, (int)dir, type, (int)generation, out var attack)) return false;
            (attacks ??= new()).Add(attack);
            return true;
        }

        Span<Range> f = stackalloc Range[14];
        int count = text.Split(f, '|');
        if (Encoding.UTF8.GetByteCount(row) > CombatRecord.EntryBytes) return false;
        if (host)
        {
            if (count != 13 || text[f[0]] is not "hit2" ||
                !CombatRecord.Number(text[f[1]], 1, uint.MaxValue, out long strike) ||
                !CombatRecord.Number(text[f[2]], 0, CombatRecord.MaxDamage, out long dmg) ||
                !CombatRecord.Number(text[f[3]], 0, uint.MaxValue, out long tags) || !CombatRecord.ValidTags((uint)tags, dmg) ||
                !CombatRecord.Number(text[f[4]], 0, 11, out long kind) ||
                !CombatRecord.Number(text[f[5]], short.MinValue, short.MaxValue, out long breach) ||
                !CombatRecord.Source(text[f[6]], out var source) ||
                !CombatRecord.Number(text[f[7]], -4096, 4096, out long kx) ||
                !CombatRecord.Number(text[f[8]], -4096, 4096, out long ky) ||
                !CombatRecord.Number(text[f[9]], 0, 10000, out long stun) ||
                !CombatRecord.Number(text[f[10]], 0, 10000, out long freeze) ||
                !CombatRecord.Number(text[f[11]], 0, 10000, out long root) ||
                !CombatRecord.Number(text[f[12]], 0, 10000, out long stone)) return false;
            var terms = new StrikeTerms((int)dmg, (uint)tags, (byte)kind, (short)breach, (sbyte)dir, source)
            {
                Kx = (short)kx, Ky = (short)ky, Stun = (ushort)stun, Freeze = (ushort)freeze, Root = (ushort)root, Stone = (ushort)stone
            };
            if (dmg == 0 && !terms.HasEffect) return false;
            (hits ??= new()).Add(new MobHit(seat, (int)id, 0, x, y, type, (int)generation, dmg, source)
                { Seq = (uint)strike, Terms = terms });
            return true;
        }

        if (count != 8 || text[f[0]] is not "hitres" || !CombatRecord.Number(text[f[1]], 1, 4, out long actor) ||
            !CombatRecord.Number(text[f[2]], 0, uint.MaxValue, out long seq) || seq == 0 != (actor == 1) ||
            !CombatRecord.Number(text[f[4]], 0, int.MaxValue, out long taken) ||
            !CombatRecord.Number(text[f[5]], 0, 11, out long type5) ||
            !CombatRecord.Number(text[f[7]], 0, CombatRecord.MaxTime, out long time)) return false;
        var outcome = text[f[3]] switch
        {
            "hit" => HitOutcome.Hit, "none" => HitOutcome.None, "gone" => HitOutcome.Gone, _ => HitOutcome.Legacy
        };
        long life = -1;
        if (outcome == HitOutcome.Legacy || (outcome == HitOutcome.Hit
                ? !CombatRecord.Number(text[f[6]], 0, int.MaxValue, out life)
                : taken != 0 || type5 != 0 || text[f[6]] is not "-")) return false;
        (hits ??= new()).Add(new MobHit((int)actor, (int)id, (int)life, x, y, type, (int)generation, taken)
        {
            Seq = (uint)seq, Outcome = outcome, Time = (ulong)time, Terms = new((int)taken, 0, (byte)type5, 0, 0)
        });
        return true;
    }

    /// <summary>The 112 record hit|life or hit|life|damageHint. Only offline replays without an epoch gate still read it.</summary>
    private static bool TryParseMobHitEvent(string ev, int index, double x, double y, int userId, string? mobType, int generation, out MobHit hit)
    {
        hit = default;
        if (string.IsNullOrEmpty(ev) || !ev.StartsWith("hit|", StringComparison.Ordinal))
            return false;

        var parts = ev.Split('|');
        if (parts.Length < 2)
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var life))
            return false;

        var damageHint = 0.0;
        if (parts.Length > 2)
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out damageHint);

        hit = new MobHit(userId, index, life, x, y, mobType ?? string.Empty, generation, damageHint,
            parts.Length > 3 && parts[3].Length <= 12 ? parts[3] : null);
        return true;
    }

    /// <summary>Parse MOBEVENT payload. Format: idx,x,y,dir[,type]§event1§event2;idx2,x2,y2,dir2[,type2]§event1. Events use § separator (they contain |).</summary>
    private static List<MobEventUpdate> ParseMobEventsPayload(string payload)
    {
        const char EventSep = '\u00A7';
        var result = new List<MobEventUpdate>();
        if (string.IsNullOrWhiteSpace(payload))
            return result;

        var mobEntries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in mobEntries)
        {
            var sepIndex = entry.IndexOf(EventSep);
            var basePart = sepIndex >= 0 ? entry[..sepIndex] : entry;
            var eventsPart = sepIndex >= 0 && sepIndex + 1 < entry.Length ? entry[(sepIndex + 1)..] : string.Empty;

            var baseParts = basePart.Split(',');
            if (baseParts.Length < 4)
                continue;

            if (!int.TryParse(baseParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!TryParseCoord(baseParts[1], out var x) || !TryParseCoord(baseParts[2], out var y))
            {
                result.Clear();
                return result;
            }
            if (!int.TryParse(baseParts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;

            var generation = 0;
            var typeStart = 4;
            if (baseParts.Length >= 5 &&
                int.TryParse(baseParts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGeneration))
            {
                generation = parsedGeneration;
                typeStart = 5;
            }

            var type = baseParts.Length > typeStart ? string.Join(",", baseParts.Skip(typeStart)) : string.Empty;

            var events = new List<string>();
            foreach (var ev in eventsPart.Split(EventSep, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrEmpty(ev))
                    events.Add(ev);
            }

            result.Add(new MobEventUpdate(index, x, y, dir, events, type, generation));
        }

        return result;
    }

    // The 112 rows that recorded replays hold. A live line has passed TryParseCombatEvents instead.
    private static void ReplayMobEvents(string payload, bool host, int seat, out List<MobHit>? hits, out List<MobAttack>? attacks)
    {
        hits = null;
        attacks = null;
        foreach (var row in ParseMobEventsPayload(payload))
            foreach (var ev in row.Events)
                if (TryParseMobHitEvent(ev, row.Index, row.X, row.Y, seat, row.Type, row.Generation, out var hit))
                    (hits ??= new()).Add(hit);
                else if (!host && TryParseMobAttackEvent(ev, row.Index, row.X, row.Y, row.Dir, row.Type, row.Generation, out var attack))
                    (attacks ??= new()).Add(attack);
    }

    private static bool TryParseMobDrawPayload(string payload, int? senderId, bool forceSenderId, out List<MobDraw> draws)
    {
        draws = new List<MobDraw>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length == 0)
            entries = new[] { payload };

        for (int i = 0; i < entries.Length; i++)
        {
            if (!TryParseSingleMobDrawPayload(entries[i], senderId, forceSenderId, out var draw))
                continue;

            draws.Add(draw);
        }

        return draws.Count > 0;
    }

    private static bool TryParseSingleMobDrawPayload(string payload, int? senderId, bool forceSenderId, out MobDraw draw)
    {
        draw = default;
        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!TryParseBool(parts[2], out var isOutOfGame))
            return false;
        if (!TryParseBool(parts[3], out var isOnScreen))
            return false;

        var generation = 0;
        if (parts.Length > 4)
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        draw = new MobDraw(parsedUserId, mobIndex, isOutOfGame, isOnScreen, generation);
        return true;
    }

    private static bool TryParseExitCommitPayload(string payload, out ExitTransitionCommit commit)
    {
        commit = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) || sequence <= 0)
            return false;
        if (!TryParseCell(parts[1], out var doorCx))
            return false;
        if (!TryParseCell(parts[2], out var doorCy))
            return false;

        // payload = sequence | doorCx | doorCy | fromLevelId | destinationLevelId
        var fromLevelId = ClampProtocolText(parts[3], MaxIdentityFieldChars);
        var destLevelId = ClampProtocolText(parts[4], MaxIdentityFieldChars);

        commit = new ExitTransitionCommit(sequence, doorCx, doorCy, fromLevelId, destLevelId)
        {
            ReceivedAtTick = Environment.TickCount64,
            Branch = InteractionRoom.ReadBranch(parts, 5),
        };
        return true;
    }

    private static bool TryParseExitReadyPayload(string payload, int? senderId, bool forceSenderId, out ExitReadyState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 7)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var claimed) ||
            ResolvePlayerId(claimed, senderId, forceSenderId) is not int parsedUserId)
            return false;

        if (!TryParseCell(parts[1], out var doorCx))
            return false;
        if (!TryParseCell(parts[2], out var doorCy))
            return false;
        if (!TryParseBool(parts[3], out var pressed))
            return false;
        if (!TryParseBool(parts[4], out var insideCircle))
            return false;
        if (!TryParseBool(parts[5], out var isOutOfGame))
            return false;
        if (!TryParseBool(parts[6], out var isOnScreen))
            return false;

        // Field 7 (level id) is optional so a peer that omits it still parses; the consumer treats
        // an empty level id as "unknown, assume current".
        var levelId = parts.Length >= 8 ? ClampProtocolText(parts[7], MaxIdentityFieldChars) : string.Empty;

        state = new ExitReadyState(parsedUserId, doorCx, doorCy, pressed, insideCircle, isOutOfGame, isOnScreen, levelId)
            { Branch = InteractionRoom.ReadBranch(parts, 8) };
        return true;
    }

    private static bool TryParsePlayerDownPayload(string payload, int? senderId, bool forceSenderId, out PlayerDownState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var claimed) ||
            ResolvePlayerId(claimed, senderId, forceSenderId) is not int parsedUserId)
            return false;

        if (!TryParseBool(parts[1], out var isDowned))
            return false;
        if (!TryParseCoord(parts[2], out var x))
            return false;
        if (!TryParseCoord(parts[3], out var y))
            return false;

        var levelId = parts[4] ?? string.Empty;
        levelId = levelId.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        if (levelId.Length == 0)
            levelId = string.Empty;

        var hasHeadPosition = false;
        var headX = 0d;
        var headY = 0d;
        var hasHeadAnim = false;
        string? headAnim = null;
        if (parts.Length >= 6)
        {
            if (parts.Length < 7 || !TryParseCoord(parts[5], out headX) || !TryParseCoord(parts[6], out headY))
                return false;
            hasHeadPosition = true;

            if (parts.Length >= 8)
            {
                var parsedAnim = (parts[7] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(parsedAnim))
                {
                    hasHeadAnim = true;
                    headAnim = parsedAnim;
                }
            }
        }

        state = new PlayerDownState(parsedUserId, isDowned, x, y, levelId, hasHeadPosition, headX, headY, hasHeadAnim, headAnim);
        return true;
    }

    private static bool TryParsePlayerRevivePayload(string payload, int? senderId, bool forceSenderId, out PlayerReviveRequest request)
    {
        request = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        int reviverId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out reviverId))
            reviverId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            reviverId = senderId.Value;
        if (reviverId <= 0)
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetId))
            return false;
        if (targetId <= 0)
            return false;

        request = new PlayerReviveRequest(reviverId, targetId);
        return true;
    }

    private static bool TryParseInterDoorPayload(string payload, int? senderId, bool forceSenderId, out InterDoorEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int userId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryParseCoord(parts[1], out var x))
            return false;
        if (!TryParseCoord(parts[2], out var y))
            return false;

        var action = (parts[3] ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(action))
            return false;

        if (!TryParseBool(parts[4], out var broken))
            return false;

        var levelId = parts.Length >= 6
            ? (parts[5] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        ev = new InterDoorEvent(userId, x, y, action, broken, levelId) { Branch=InteractionRoom.ReadBranch(parts,6) };
        return true;
    }

    // Plate and elevator activations share both the original X|Y form and the sender/sequence form.
    private static bool TryParseInterActivation(
        ReadOnlySpan<char> payload, int? senderId, bool forceSenderId,
        out (int UserId, double X, double Y, long Sequence, string LevelId, int? Branch) activation)
    {
        activation = default;
        Span<Range> fields = stackalloc Range[6]; // The sixth range holds any ignored extension.
        int count = payload.Split(fields, '|');
        if (count < 2) return false;

        bool legacy = count == 2;
        int userId = senderId ?? 0;
        if (!legacy)
        {
            if (!(forceSenderId && senderId.HasValue) &&
                int.TryParse(payload[fields[0]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var claimedId))
                userId = claimedId;
            if (userId <= 0) return false;
        }

        int first = legacy ? 0 : 1;
        if (!TryParseCoord(payload[fields[first]], out var x) ||
            !TryParseCoord(payload[fields[first + 1]], out var y))
            return false;

        long sequence = 0;
        if (count >= 4)
            long.TryParse(payload[fields[3]], NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence);
        string levelId = count >= 5
            ? payload[fields[4]].ToString().Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;
        activation = (userId, x, y, sequence, levelId, count == 6 ? InteractionRoom.ReadBranch(payload[fields[5]]) : null);
        return true;
    }

    private static bool TryParseInterElevatorPayload(
        string payload, int? senderId, bool forceSenderId, out InterElevatorEvent ev)
    {
        ev = default;
        if (!TryParseInterActivation(payload, senderId, forceSenderId, out var fields)) return false;
        ev = new InterElevatorEvent(fields.UserId, fields.X, fields.Y, fields.Sequence, fields.LevelId) { Branch=fields.Branch };
        return true;
    }

    private static bool TryParseInterElevatorStatePayload(
        string payload,
        int? senderId,
        bool forceSenderId,
        out InterElevatorStateEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 7)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryParseCoord(parts[1], out var anchorX) ||
            !TryParseCoord(parts[2], out var anchorY) ||
            !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) ||
            !TryParseCoord(parts[4], out var platformX) ||
            !TryParseCoord(parts[5], out var platformY) ||
            !TryParseBool(parts[6], out var moving))
        {
            return false;
        }

        var levelId = parts.Length >= 8
            ? (parts[7] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        ev = new InterElevatorStateEvent(userId, anchorX, anchorY, sequence, platformX, platformY, moving, levelId) { Branch=InteractionRoom.ReadBranch(parts,8) };
        return true;
    }

    private static bool TryParseInterPressurePlatePayload(
        string payload, int? senderId, bool forceSenderId, out InterPressurePlateEvent ev)
    {
        ev = default;
        if (!TryParseInterActivation(payload, senderId, forceSenderId, out var fields)) return false;
        ev = new InterPressurePlateEvent(fields.UserId, fields.X, fields.Y, fields.Sequence, fields.LevelId) { Branch=fields.Branch };
        return true;
    }

    [ThreadStatic] private static string? _lastChestLevelId;

    private static bool TryParseInterTreasureChestPayload(ReadOnlySpan<char> payload, out InterTreasureChestEvent ev)
    {
        ev = default;
        Span<Range> fields = stackalloc Range[4];
        int count = payload.Split(fields, '|');
        if (count < 2 || !TryParseCoord(payload[fields[0]], out var x))
            return false;
        if (!TryParseCoord(payload[fields[1]], out var y))
            return false;
        var id = count >= 3 ? payload[fields[2]] : default;
        string levelId = id.IsEmpty ? string.Empty : id.SequenceEqual(_lastChestLevelId) ? _lastChestLevelId! : (_lastChestLevelId = id.ToString());
        var tail = count == 4 ? payload[fields[3]] : default;
        int? branch = tail.Contains('|')
            ? (tail.StartsWith("b=", StringComparison.Ordinal) || tail.Contains("|b=", StringComparison.Ordinal) ? -1 : null)
            : InteractionRoom.ReadBranch(tail);
        ev = new InterTreasureChestEvent(x, y, levelId) { Branch = branch };
        return true;
    }

    private static bool TryParseInterVineLadderPayload(string payload, out InterVineLadderEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryParseCoord(parts[0], out var x))
            return false;
        if (!TryParseCoord(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterVineLadderEvent(x, y, levelId) { Branch=InteractionRoom.ReadBranch(parts,3) };
        return true;
    }

    private static bool TryParseInterTeleportPayload(string payload, out InterTeleportEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryParseCoord(parts[0], out var x))
            return false;
        if (!TryParseCoord(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterTeleportEvent(x, y, levelId) { Branch=InteractionRoom.ReadBranch(parts,3) };
        return true;
    }

    private static bool TryParseBossHeroTeleportPayload(string payload, int? senderId, bool forceSenderId, out BossHeroTeleportEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int userId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryParseCoord(parts[1], out var x))
            return false;
        if (!TryParseCoord(parts[2], out var y))
            return false;
        if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
            return false;

        ev = new BossHeroTeleportEvent(userId, x, y, dir);
        return true;
    }

    private static bool TryParseInterBreakableGroundPayload(string payload, out InterBreakableGroundEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryParseCoord(parts[0], out var x))
            return false;
        if (!TryParseCoord(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterBreakableGroundEvent(x, y, levelId) { Branch=InteractionRoom.ReadBranch(parts,3) };
        return true;
    }

    private static bool TryParseInterPortalPayload(string payload, out InterPortalEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 3)
            return false;

        var action = parts[0]?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(action) || (action != "show" && action != "close"))
            return false;

        if (!TryParseCoord(parts[1], out var x))
            return false;
        if (!TryParseCoord(parts[2], out var y))
            return false;

        var levelId = parts.Length >= 4 ? (parts[3] ?? string.Empty) : string.Empty;
        ev = new InterPortalEvent(x, y, action, levelId) { Branch=InteractionRoom.ReadBranch(parts,4) };
        return true;
    }

    private static bool TryParseInterBossRuneUpdateCellsPayload(string payload, out InterBossRuneUpdateCellsEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 3)
            return false;

        if (!TryParseCoord(parts[0], out var x))
            return false;
        if (!TryParseCoord(parts[1], out var y))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var addInt))
            return false;

        var levelId = parts.Length >= 4 ? (parts[3] ?? string.Empty) : string.Empty;
        ev = new InterBossRuneUpdateCellsEvent(x, y, addInt != 0, levelId) { Branch=InteractionRoom.ReadBranch(parts,4) };
        return true;
    }

    private static bool TryParsePositionLine(
        string line,
        int? senderId,
        out int remoteId,
        out double rx,
        out double ry,
        out int dir,
        out bool hasDir,
        out string? levelId,
        out long positionSequence,
        out long segment,
        out long slotBase,
        out long? generation, out long stamp)
    {
        remoteId = 0;
        rx = 0;
        ry = 0;
        dir = 0;
        hasDir = false;
        levelId = null;
        positionSequence = segment = slotBase = 0;
        generation = null;
        stamp = -1;

        var parts = line.Split('|');
        if (parts.Length >= 4 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRemoteIdWithDir) &&
            TryParseCoord(parts[1], out var cxWithDir) &&
            TryParseCoord(parts[2], out var cyWithDir) &&
            int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDir))
        {
            remoteId = parsedRemoteIdWithDir;
            rx = cxWithDir;
            ry = cyWithDir;
            dir = parsedDir < 0 ? -1 : parsedDir > 0 ? 1 : 0;
            hasDir = true;
            if (parts.Length >= 5 && !string.IsNullOrWhiteSpace(parts[4]))
                levelId = parts[4].Trim();
            if (parts.Length >= 6)
                long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out positionSequence);
            if (parts.Length >= 7 && !long.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out segment)) return false;
            if (parts.Length >= 8 && (!long.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out slotBase) || slotBase >= positionSequence)) return false;
            if (parts.Length >= 9)
            {
                if (!long.TryParse(parts[8], NumberStyles.None, CultureInfo.InvariantCulture, out var world)) return false;
                generation = world;
                if (parts.Length >= 10 && !TwinCells.Presence.PositionHistory.TryClock(parts[9],
                    parts.Length >= 11 ? parts[10] : null, out stamp)) return false;
            }
            return true;
        }

        // A malformed tagged pose cannot fall back to the historical id/x/y grammar.
        if (parts.Length is >= 3 and < 9 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRemoteId) &&
            TryParseCoord(parts[1], out var cx) &&
            TryParseCoord(parts[2], out var cy))
        {
            remoteId = parsedRemoteId;
            rx = cx;
            ry = cy;
            return true;
        }

        if (parts.Length == 2 &&
            TryParseCoord(parts[0], out var cxFallback) &&
            TryParseCoord(parts[1], out var cyFallback) &&
            senderId.HasValue)
        {
            remoteId = senderId.Value;
            rx = cxFallback;
            ry = cyFallback;
            return true;
        }

        return false;
    }
    private static bool TryParseBool(string text, out bool value) => TryParseBoolToken(text.AsSpan(), out value);

    private static bool TryParseBoolToken(ReadOnlySpan<char> text, out bool value)
    {
        if (text.SequenceEqual("1") || text.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }
        if (text.SequenceEqual("0") || text.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }
}

namespace TwinCells.Network
{
    internal sealed partial class ReceiveInbox
    {
        // Only queried on a mismatch. A boss prerequisite can park a whole
        // prefix, and an exit can then take the next row from the live FIFO.
        // No decoder, callback or NetNode lock runs under the inbox gate.
        internal bool PendingMobLine(string line, long beforeAdmission, out bool parked)
        {
            lock (_gate)
            {
                parked = false;
                if (_barrier == beforeAdmission) return true; // reader has not yet published this row
                if (_heldForBoss != null)
                    foreach (var item in _heldForBoss)
                        if (ReferenceEquals(item.Line, line)) { parked = true; return true; }
                foreach (var item in _mustKeep)
                    if (ReferenceEquals(item.Line, line)) return true;
                return false;
            }
        }
    }
}
