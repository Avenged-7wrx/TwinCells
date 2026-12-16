// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using TwinCells.Difficulty;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class CoopDifficultyTests
{
    public static void TestR1Presets(TestContext test)
    {
        foreach (var (level, mobHp, bossHp, damage, en, ru) in new[]
        {
            (CoopDifficulty.Easy, 1.0, 1.0, 1.0, "Easy", "Лёгкая"),
            (CoopDifficulty.Normal, 1.5, 2.0, 1.0, "Normal", "Нормальная"),
            (CoopDifficulty.Hard, 1.5, 3.0, 1.5, "Hard", "Сложная"),
        })
        {
            True(CoopDifficultyRules.IsLevel(level), en);
            Equal(mobHp, CoopDifficultyRules.Hp(level), en + " mob HP");
            Equal(bossHp, CoopDifficultyRules.Hp(level, boss: true), en + " boss HP");
            Equal(damage, CoopDifficultyRules.Damage(level), en + " damage");
            Equal(en, CoopDifficultyRules.Name(level, russian: false), "English name");
            Equal(ru, CoopDifficultyRules.Name(level, russian: true), "Russian name");
        }
        foreach (int bad in new[] { -1, 0, 4 })
            True(!CoopDifficultyRules.IsLevel((CoopDifficulty)bad), "reject level " + bad);
        Equal(CoopDifficulty.Normal, new CoopDifficultySession().Options.Level, "default preference");
        Equal("Difficulty: Hard (enemy health x1.5, enemy damage x1.5)",
            CoopDifficultyRules.Text("diffRun", false, "Hard", 1.5, 1.5), "English format");
        Equal("Сложность: Сложная (здоровье врагов x1,5, урон врагов x1,5)",
            CoopDifficultyRules.Text("diffRun", true, "Сложная", 1.5, 1.5), "Russian format");
    }

    public static void TestR2LifeArithmetic(TestContext test)
    {
        Equal((150, 45), CoopDifficultyRules.ScaleLife(100, 30, 1.5), "preserve life ratio");
        Equal((5, 2), CoopDifficultyRules.ScaleLife(3, 1, 1.5), "3 x 1.5 rounds up");
        Equal((15, 8), CoopDifficultyRules.ScaleLife(10, 5, 1.5), "half life rounds up");
        Equal((1, 1), CoopDifficultyRules.ScaleLife(1, 1, 1.5), "one-HP exception");
        Equal((0, 0), CoopDifficultyRules.ScaleLife(0, 0, 1.5), "zero maximum unchanged");
        Equal((15, 0), CoopDifficultyRules.ScaleLife(10, 0, 1.5), "dead stays dead");
        Equal((int.MaxValue, int.MaxValue), CoopDifficultyRules.ScaleLife(int.MaxValue, int.MaxValue, 1.5), "no overflow");
    }

    public static void TestR2TrackedLife(TestContext test)
    {
        CoopDifficultyRules.LifeScaleState state = default;
        True(CoopDifficultyRules.TryScaleLife(40, 20, 1.5, ref state, out var first), "scale");
        Equal((60, 30), first, "initial scale");
        True(!CoopDifficultyRules.TryScaleLife(60, 15, 1.5, ref state, out var repeated), "apply twice");
        Equal((60, 15), repeated, "repeat preserves damage already taken");
        state = default;
        True(CoopDifficultyRules.TryScaleLife(60, 30, 1.5, ref state, out var reinitialized), "vanilla re-init at previous applied max");
        Equal((90, 45), reinitialized, "fresh baseline after initLife");
        True(CoopDifficultyRules.TryScaleLife(30, 45, 1.5, ref state, out var rewritten), "writer changed maximum");
        Equal((45, 45), rewritten, "life capped at rewritten maximum");
        True(CoopDifficultyRules.TryScaleLife(45, 30, 1, ref state, out var easy), "reuse baseline for factor 1");
        Equal((30, 20), easy, "transition preserves ratio");
    }

    public static void TestR3OptionsCodec(TestContext test)
    {
        var options = new DifficultyOptions(12, 0, CoopDifficulty.Hard, 0, CoopDifficulty.Easy);
        Equal("COPTS|12|0|3|0|1", CoopDifficultyRules.EncodeOptions(options), "options wire shape");
        True(CoopDifficultyRules.TryParseOptions(CoopDifficultyRules.EncodeOptions(options), out var decoded), "options round trip");
        Equal(options, decoded, "options values");
        True(CoopDifficultyRules.TryParseOptions("COPTS|1|0|2|0|0", out var noSave), "missing continue");
        Equal(CoopDifficulty.Unset, noSave.ContinueLevel, "absent saved level");
        var sharedLoot = options with { Mode = 1, ContinueMode = 1 };
        Equal("COPTS|12|1|3|1|1", CoopDifficultyRules.EncodeOptions(sharedLoot), "both mode fields on the existing wire");
        True(CoopDifficultyRules.TryParseOptions("COPTS|12|1|3|1|1", out var decodedMode), "read both mode fields");
        Equal(sharedLoot, decodedMode, "mode options round trip");
        foreach (var bad in new[] { null, "COPTS|1|0|3|0", "COPTS|1|0|3|0|1|", "COPTS|0|0|3|0|1", "COPTS|-1|0|3|0|1",
            "COPTS|+1|0|3|0|1", "COPTS| 1|0|3|0|1", "COPTS|2147483648|0|3|0|1", "COPTS|1|0|0|0|1", "COPTS|1|0|4|0|1",
            "COPTS|1|2|3|0|1", "COPTS|1|0|3|1|0", "COPTS|1|0|3|0|4", "COPTS|1|0|3|0|1\r", "COPTS|1|0|3|0|1\n",
            "COPTS|1|0|3|0|1\0", "COPTS|" + new string('0', 60) + "1|0|3|0|1" })
            True(!CoopDifficultyRules.TryParseOptions(bad, out _), "invalid options: " + bad);

        Equal("COPTACK|12", CoopDifficultyRules.EncodeAck(12), "ack wire shape");
        True(CoopDifficultyRules.TryParseAck(CoopDifficultyRules.EncodeAck(12), out int revision), "ack round trip");
        Equal(12, revision, "ack value");
        foreach (var bad in new[] { null, "COPTS|1", "COPTACK|0", "COPTACK|-1", "COPTACK|1|2", "COPTACK|1\r\n",
            "COPTACK|1\0", "COPTACK|" + new string('0', 60) + "1" })
            True(!CoopDifficultyRules.TryParseAck(bad, out _), "invalid ack: " + bad);
    }

    public static void TestR3RoleAndStaleOptions(TestContext test)
    {
        var client = new CoopDifficultySession();
        True(!client.TryReceiveOptions(true, "COPTS|3|0|2|0|0"), "host drops options");
        Equal<DifficultyOptions?>(null, client.RemoteOptions, "host leaves options empty");
        True(client.TryReceiveOptions(false, "COPTS|3|0|2|0|0"), "client accepts new revision");
        True(!client.TryReceiveOptions(false, "COPTS|2|0|3|0|0"), "older revision ignored");
        True(!client.TryReceiveOptions(false, "COPTS|3|0|1|0|0"), "same-revision change ignored");
        Equal(CoopDifficulty.Normal, client.RemoteOptions!.Value.Level, "accepted options immutable at revision 3");
        True(!client.TryAcknowledgeRemote(2), "earlier UI selection cannot accept unseen options");
        True(client.AcknowledgedOptions == null, "stale Ready leaves consent empty");
    }

    public static void TestR4Consent(TestContext test)
    {
        var host = new CoopDifficultySession();
        var client = new CoopDifficultySession();
        True(client.AcknowledgedOptions == null, "new client needs consent");
        True(client.TryReceiveOptions(false, CoopDifficultyRules.EncodeOptions(host.Options)), "initial offer");
        True(client.TryAcknowledgeRemote(1), "Ready accepts displayed offer");
        True(host.IsCurrentAck("COPTACK|1", out _), "initial ack");
        True(!host.TrySelect(CoopDifficulty.Normal, 2), "unassigned mode refused");
        True(host.TrySelect(CoopDifficulty.Hard, 0), "preference changes");
        Equal(2, host.Revision, "revision advances");
        True(!host.IsCurrentAck("COPTACK|1", out _), "stale consent");
        var offer = CoopDifficultyRules.EncodeOptions(host.Options);
        True(client.TryReceiveOptions(false, offer), "change arrives");
        True(client.AcknowledgedOptions == null, "new revision clears consent");
        True(client.TryAcknowledgeRemote(2), "new Ready");
        True(host.IsCurrentAck("COPTACK|2", out _), "ack current revision");
        True(!client.TryReceiveOptions(false, offer), "same offer during pair start");
        True(new CoopDifficultySession().TryReceiveOptions(false, offer), "same offer on a new connection");
        True(host.TrySetContinue(CoopDifficulty.Easy, 0), "saved profile changes");
        True(!host.IsCurrentAck("COPTACK|2", out _), "saved profile needs fresh consent");
    }

    public static void TestSharedLootOptionsRevisionAndFreeze(TestContext test)
    {
        var host = new CoopDifficultySession();
        var client = new CoopDifficultySession();
        True(host.TrySetContinue(CoopDifficulty.Hard, 0), "saved profile");
        True(host.TrySelect(CoopDifficulty.Normal, 1), "mode only advances the shared revision");
        var offer = host.Options;
        Equal(3, offer.Revision, "current options revision");
        Equal(0, offer.ModeFor(resume: true), "Continue uses saved mode");
        Equal(1, offer.ModeFor(resume: false), "New uses chosen mode");
        True(client.TryReceiveOptions(false, CoopDifficultyRules.EncodeOptions(offer)), "mode offer arrives");
        True(client.TryAcknowledgeRemote(offer.Revision), "consent to current mode and difficulty");
        client.RevokeRemoteAck();
        True(host.TryReviseSharedLootOffer(offer.Revision), "withdrawal replaces the proposal");
        True(!host.TryReviseSharedLootOffer(offer.Revision), "duplicate withdrawal ignored");
        True(!host.IsCurrentAck("COPTACK|3", out _), "cached consent is stale");
        Equal(offer with { Revision = 4 }, host.Options, "withdrawal keeps both profiles");
        True(host.BeginRun(offer.ContinueLevel, offer.ContinueMode, "continue"), "freeze accepted Continue");
        True(!host.TrySelect(CoopDifficulty.Easy, 0), "in-run selection cannot replace the frozen options");
        True(!host.TrySetContinue(CoopDifficulty.Easy, 1), "in-run HEAD cannot replace the frozen offer");
        True(!host.TryReviseSharedLootOffer(4), "frozen offer cannot be withdrawn");
        Equal((CoopDifficulty.Hard, 0), (host.Run, host.RunMode), "run profile remained frozen");
    }

    public static void TestR6LevelSources(TestContext test)
    {
        foreach (var (source, candidate, expected) in new[]
        {
            (DifficultySource.New, CoopDifficulty.Easy, CoopDifficulty.Easy),
            (DifficultySource.New, CoopDifficulty.Unset, CoopDifficulty.Normal),
            (DifficultySource.ContinueOrdinary, CoopDifficulty.Hard, CoopDifficulty.Hard),
            (DifficultySource.ContinueOrdinary, CoopDifficulty.Unset, CoopDifficulty.Easy),
            (DifficultySource.ContinueOrdinary, CoopDifficulty.Normal, CoopDifficulty.Normal),
            (DifficultySource.ContinuePair, CoopDifficulty.Easy, CoopDifficulty.Easy),
            (DifficultySource.ContinuePair, CoopDifficulty.Unset, CoopDifficulty.Easy),
            (DifficultySource.ContinuePair, CoopDifficulty.Normal, CoopDifficulty.Normal),
            (DifficultySource.Restart, CoopDifficulty.Easy, CoopDifficulty.Easy),
            (DifficultySource.Join, CoopDifficulty.Hard, CoopDifficulty.Hard),
            (DifficultySource.Join, CoopDifficulty.Unset, CoopDifficulty.Unset),
        })
            Equal(expected, CoopDifficultyRules.ResolveLevel(source, candidate), source.ToString());
    }

    public static void TestAlpha4ContinueOffer(TestContext test)
    {
        Equal("Easy (old save)", CoopDifficultyRules.SavedName(CoopDifficulty.Unset, false), "English old save");
        Equal("Лёгкая (старое сохранение)", CoopDifficultyRules.SavedName(CoopDifficulty.Unset, true), "Russian old save");
        var host = new CoopDifficultySession();
        var level = CoopDifficultyRules.ResolveLevel(DifficultySource.ContinuePair, CoopDifficulty.Unset);
        True(host.TrySetContinue(level, 0), "Alpha 4 HEAD offers Ordinary");
        True(CoopDifficultyRules.TryParseOptions(CoopDifficultyRules.EncodeOptions(host.Options), out var received),
            "guest understands the host offer");
        Equal((CoopDifficulty.Normal, CoopDifficulty.Easy, 0),
            (received.Level, received.ContinueLevel, received.ContinueMode), "separate new and continued profiles");
        Equal((1.0, 1.0, 1.0), (CoopDifficultyRules.Hp(received.ContinueLevel),
            CoopDifficultyRules.Hp(received.ContinueLevel, true), CoopDifficultyRules.Damage(received.ContinueLevel)),
            "Alpha 4 mob HP, boss HP and damage");
    }

    public static void TestR14LocalHero(TestContext test)
    {
        var liveHero = new object();
        var cachedHero = new object();
        True(CoopDifficultyRules.IsLocalHeroTarget(liveHero, liveHero, cachedHero), "live hero");
        foreach (string other in new[] { "partner shell", "pet", "turret", "mob" })
            True(!CoopDifficultyRules.IsLocalHeroTarget(new object(), liveHero, cachedHero), other);
        True(CoopDifficultyRules.IsLocalHeroTarget(cachedHero, null, cachedHero), "fallback when live hero absent");
        True(!CoopDifficultyRules.IsLocalHeroTarget(cachedHero, liveHero, cachedHero), "stale cached hero ignored");
        True(!CoopDifficultyRules.IsLocalHeroTarget(null, null, null), "no target");
    }

    public static void TestR15SessionLifecycle(TestContext test)
    {
        var session = new CoopDifficultySession();
        foreach (string end in new[] { "title", "stop-network", "start-network", "start-host" })
        {
            True(session.BeginRun(CoopDifficulty.Hard, 0, "new"), "new run");
            True(!session.BeginRun(CoopDifficulty.Easy, 0, "restart"), "duplicate or restart does not replace level");
            True(!session.TrySelect(CoopDifficulty.Easy, 0), "cannot select in run");
            session.RevokeRemoteAck();
            Equal(CoopDifficulty.Hard, session.Run, "lobby reset keeps the run");
            True(session.EndRun(end), end);
            Equal(CoopDifficulty.Unset, session.Run, end + " clears active level");
            True(!session.EndRun(end), end + " is idempotent");
        }
    }
}
