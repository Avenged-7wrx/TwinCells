using System.Text.Json;

namespace TwinCells.Pairs;

// Inventory is one pinned hxbit stream of ordered InventItem roots. A single reference table
// preserves paired and alternate item aliases, positional equipment slots and backpack contents.
internal sealed record SavedInventory(int Roots, int Weapons, int Actives, byte[] Hxbit);
internal sealed record WorldRef(int Uid,string Kind,string? Level = null,string? Type = null,int EntityId = 0,
    int? MapSeed = null,string? Branch = null,int? LevelUid = null,int? ActorUid = null,int? CellX = null,int? CellY = null);
internal sealed record SavedHeroBody(byte[] Hxbit,WorldRef[] Anchors);
internal sealed record RunCounters(int InfectionTier,int TrapHitCount,int KillCount,int MaxKillCount,
    int CorruptedHealingKillCount,int Debt,int PerkResetCount);
internal sealed record HeroFields(SavedInventory Inventory, string[] Blueprints, int Cells, int Money,
    int Healings, int Life, int MaxLife, int TacticTier, int BrutalityTier, int SurvivalTier, int CurseCounter,
    double HeroInfection,int GoldCombo,RunCounters Counters,SavedHeroBody Body);
internal sealed record PersonalProfile(int UserId,int DeathMoney,int DeathCells,string? DeathItem,string? Skin,string? HeadSkin);
internal sealed record HeroRecord(int Format, string Player, HeroFields? Fields, PersonalProfile? Profile = null,
    DeathTickets? Tickets = null)
{
    internal static HeroRecord Starter(PlayerId id) => new(1, id.Value, null);
    internal byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);
    internal static HeroRecord Read(byte[] bytes, PlayerId expected)
    {
        if (bytes.Length > PairStore.HeroLimit) throw new InvalidDataException("Hero record exceeds limit");
        var r = PairFiles.Decode<HeroRecord>(bytes);
        if (r.Format != 1 || r.Player != expected.Value) throw new InvalidDataException("Wrong hero record owner or format");
        if (r.Profile is { } p && (p.DeathMoney < 0 || p.DeathCells < 0 || p.DeathItem?.Length > 256))
            throw new InvalidDataException("Invalid owner carryover");
        if (r.Fields is { } f && (f.Inventory == null || f.Inventory.Roots is < 0 or > 256 ||
            f.Inventory.Weapons is < 0 or > 99999 || f.Inventory.Actives is < 0 or > 99999 ||
            f.Inventory.Hxbit == null || f.Inventory.Hxbit.Length is < 1 or > 1048576 ||
            f.Blueprints == null || f.Blueprints.Length > 2048 || f.Blueprints.Any(b => string.IsNullOrEmpty(b) || b.Length > 128) ||
            f.Body?.Hxbit == null || f.Body.Hxbit.Length is < 1 or > PairStore.HeroLimit || f.Body.Anchors == null ||
            f.Body.Anchors.Length > 2048 || f.Body.Anchors.Any(a=>a == null || a.Uid == 0 ||
                a.Kind is not ("self" or "game" or "user" or "data" or "level" or "actor" or "team" or "component") ||
                a.Kind == "component" && string.IsNullOrEmpty(a.Type) ||
                a.Kind == "team" && (a.Type is not ("hero" or "mob" or "prop") || string.IsNullOrEmpty(a.Level)) ||
                a.Level?.Length > 256 || a.Type?.Length > 256 || a.Branch?.Length > 2048 ||
                a.CellX.HasValue != a.CellY.HasValue || a.MapSeed.HasValue != (a.Branch != null) ||
                a.CellX.HasValue && a.Kind != "actor") || f.Counters == null || !double.IsFinite(f.HeroInfection) ||
            f.Cells < 0 || f.Money < 0 || f.Healings < 0 || f.MaxLife < 1 || f.Life < 0 || f.Life > f.MaxLife ||
            f.TacticTier < 0 || f.BrutalityTier < 0 || f.SurvivalTier < 0 || f.CurseCounter < 0))
            throw new InvalidDataException("Invalid personal run fields");
        return r;
    }
}
