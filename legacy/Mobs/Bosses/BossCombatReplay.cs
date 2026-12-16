using System;
using dc.en;
using dc.tool.atk;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static void ApplyIncomingDamageIntent(Mob mob, PendingMobHitApply update, bool isHost)
    {
        // A positive hint is an attack input. Only the native target can accept it,
        // interrupt a skill, reject it in this phase, or start its death cinematic.
        // An earlier hit may have just started a phase. Acknowledge current life without
        // writing the batch snapshot. A positive hit on an already charging boss still goes native.
        if (isHost && update.IsBoss && (update.IdleAtBatchStart || update.DamageHint <= 0.0) &&
            HasLocalQueuedOrChargingSkill(mob))
            return;

        if (isHost)
            ReplayPeerHit(mob, update, legacyFinish: false);
        else
        {
            TryWakeMobForForcedSimulation(mob);
            TryReplayIncomingSpecialHitReaction(mob, update.DamageHint);
        }
    }

    internal static bool ClientDeathAuthorized(Mob? target)
    {
        var owner = s_confirmedClientDeath;
        if (owner == null || target == null)
            return false;
        if (SameActor(owner, target))
            return true;
        // Only a native owner can retire its own attached parts. A part never authorizes its parent.
        return (owner, target) switch
        {
            (dc.en.mob.boss.Giant, dc.en.mob.boss.giant.HandBase hand) => SameActor(owner, hand.giant),
            (dc.en.mob.boss.Giant, dc.en.mob.boss.giant.Eye eye) => SameActor(owner, eye.giant),
            (dc.en.mob.boss.Beholder, dc.en.mob.boss.BeholderTtcl tentacle) => SameActor(owner, tentacle.bldr),
            _ => false
        };
    }

    private static bool SameActor(dc.Entity actor, dc.Entity? other) => ReferenceEquals(actor, other) ||
        (other != null && actor.HashlinkPointer != IntPtr.Zero && actor.HashlinkPointer == other.HashlinkPointer);

    private static dc.en.mob.boss.giant.ShootGridPattern SelectLocalGrid(dc.en.mob.boss.giant.HandBase hand)
    {
        // Older senders have no pattern field. Use the same deck setup and virtual pattern
        // builder as HandBase.init (including SecondaryHand's override).
        var deck = hand.shootGridPatterns;
        if (deck == null || deck.size == 0)
        {
            deck = new dc.libs.RandDeck(null, HaxeProxy.Runtime.Ref<int>.Null);
            hand.shootGridPatterns = deck;
            hand.initGridPatterns();
            deck.shuffle();
        }
        return (dc.en.mob.boss.giant.ShootGridPattern)deck.pop();
    }

    private static string EncodeGiantGrid(dc.en.mob.boss.giant.ShootGridPattern grid)
    {
        int width = grid.wid, height = grid.hei;
        if (width is < 1 or > 64 || height is < 1 or > 64) return "";
        var text = new System.Text.StringBuilder(width * height + 3);
        text.Append(width.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':');
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                text.Append(grid.get(x, y) ? '1' : '0');
        return text.ToString();
    }

    private static dc.en.mob.boss.giant.ShootGridPattern? DecodeGiantGrid(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int split = text.IndexOf(':');
        if (split is < 1 or > 2 || !int.TryParse(text.AsSpan(0, split), out int width) || width is < 1 or > 64)
            return null;
        var bits = text.AsSpan(split + 1);
        if (bits.Length == 0 || bits.Length > width * 64 || bits.Length % width != 0) return null;
        var cells = new dc.hl.types.ArrayBytes_Int();
        foreach (char bit in bits) cells.push(bit == '1' ? 1 : 0);
        return new dc.en.mob.boss.giant.ShootGridPattern(cells, width, bits.Length / width);
    }

    private static void ReplayReceivedAttack(Mob mob, NetNode.MobAttack attack)
    {
        if (mob is dc.en.mob.boss.giant.HandBase hand && IsGiantGridSkill(attack.SkillId) &&
            DecodeGiantGrid(attack.GridPattern) is { } grid)
            hand.shootGrid = grid;
        TryQueueClientMobAttack(mob, attack.SkillId, attack.RequiresTargetInArea, attack.Data, attack.TargetUserId, attack.Dir);
    }

    private static bool IsGiantGridSkill(string skillId)
    {
        var name = skillId.AsSpan();
        if (name.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
            name = name[OldSkillPreparePacketPrefix.Length..];
        else if (name.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
            name = name[OldSkillExecutePacketPrefix.Length..];
        else if (name.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
            name = name[OldSkillChargeCompletePacketPrefix.Length..];
        return name.Trim().SequenceEqual("shootGrid");
    }

    private void Hook_Mob_beforeTryToPreventDeath(Hook_Mob.orig_beforeTryToPreventDeath orig,
        Mob self, AttackData attack, double previousLife)
    {
        orig(self, attack, previousLife);
        if (self.life > 0 || previousLife <= 0 || !IsClient(LobbySession.NetRef) ||
            ClientDeathAuthorized(self) || !OwnsStoryDeath(self) || !IsSyncMob(self))
            return;

        // Entity.applyAttackResult checks life immediately after this callback and
        // before dispatching the concrete boss's tryToPreventDeath, then calls onDamage.
        self.life = Math.Max(1, GetClientAuthoritativeLifeFallback(self, (int)previousLife));
        if (IsDamageFromLocalPlayer(attack))
            MarkSuppressedClientBossDie(self);
    }
}
