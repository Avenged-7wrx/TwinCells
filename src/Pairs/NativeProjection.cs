using dc.en;
using dc.hxbit;
using dc.pr;
using dc.tool;
using dc.hl.types;
using ModCore.Utilities;

namespace TwinCells.Pairs;

// Only the native save call can enter this projection. The paired reader knows that the
// Hero object ID and class are present in the world stream, with an empty instance body.
internal static class NativeProjection
{
    [ThreadStatic] internal static Game? Source;
    [ThreadStatic] internal static bool Writing, Reading, SawHero;
    [ThreadStatic] internal static int DataCount, UserCount;

    internal static void WriteHero(Hook_Hero.orig_serialize orig, Hero hero, Serializer writer)
    {
        if (!Writing) { orig(hero,writer); return; }
        if (hero.HashlinkPointer != Source?.hero?.HashlinkPointer) throw NativeHeroBody.Refusal("Foreign native hero in pair world",hero,hero.__uid);
        SawHero = true;
    }

    internal static void ReadHero(Hook_Hero.orig_unserialize orig, Hero hero, Serializer reader)
    {
        if (!Reading) orig(hero,reader);
    }

    internal static RunCounters Counters(GameData d) => new(d.infectionTier,
        d.trapHitCount,d.killCount,d.maxKillCount,d.corruptedHealingKillCount,d.debt,d.perkResetCount);
    private static readonly RunCounters ZeroCounters = new(0,0,0,0,0,0,0);

    internal static void Apply(GameData d, RunCounters c)
    {
        d.infectionTier=c.InfectionTier;
        d.trapHitCount=c.TrapHitCount; d.killCount=c.KillCount; d.maxKillCount=c.MaxKillCount;
        d.corruptedHealingKillCount=c.CorruptedHealingKillCount; d.debt=c.Debt; d.perkResetCount=c.PerkResetCount;
    }

    private sealed record DataFields(Inventory? Inventory,ArrayObj? Blueprints,int Cells,int Money,int Healings,
        int Life,int MaxLife,int Tactic,int Brutality,int Survival,int Curse,double Infection,RunCounters Counters)
    {
        internal void Put(GameData d)
        {
            d.inventory=Inventory!; d.blueprints=Blueprints!; d.cells=Cells; d.money=Money; d.healings=Healings;
            d.life=Life; d.maxLife=MaxLife; d.tacticTier=Tactic; d.brutalityTier=Brutality;
            d.survivalTier=Survival; d.curseCounter=Curse; d.heroInfection=Infection; Apply(d,Counters);
        }
    }

    internal static void WriteData(Hook_GameData.orig_serialize orig,GameData data,Serializer writer)
    {
        if (!Writing) { orig(data,writer); return; }
        var original = new DataFields(data.inventory,data.blueprints,data.cells,data.money,data.healings,data.life,
            data.maxLife,data.tacticTier,data.brutalityTier,data.survivalTier,data.curseCounter,data.heroInfection,Counters(data));
        try
        {
            // Save.readSave calls User.onReload -> GameData.onReload before returning
            // the User. Its unconditional Inventory.onReload needs a valid empty items array.
            new DataFields(new Inventory(),NativeHero.Strings(Array.Empty<string>()),0,0,0,0,0,0,0,0,0,0,ZeroCounters).Put(data);
            orig(data,writer);
            DataCount++;
        }
        finally { original.Put(data); }
    }

    internal static PersonalProfile Profile(dc.User u) => new(u.userId,u.deathMoney,u.deathCells,u.deathItem?.ToString(),
        u.heroSkin?.ToString(),u.heroHeadSkin?.ToString());

    internal static void ApplyProfile(dc.User u,PersonalProfile? p)
    {
        u.userId=p?.UserId ?? 0; u.deathMoney=p?.DeathMoney ?? 0; u.deathCells=p?.DeathCells ?? 0;
        u.deathItem=p?.DeathItem?.AsHaxeString()!; u.heroSkin=p?.Skin?.AsHaxeString()!; u.heroHeadSkin=p?.HeadSkin?.AsHaxeString()!;
    }

    internal static void WriteUser(dc.Hook_User.orig_serialize orig,dc.User u,Serializer writer)
    {
        if (!Writing) { orig(u,writer); return; }
        var id=u.userId; var money=u.deathMoney; var cells=u.deathCells;
        var item=u.deathItem; var skin=u.heroSkin; var head=u.heroHeadSkin;
        try { ApplyProfile(u,null); orig(u,writer); UserCount++; }
        finally { u.userId=id; u.deathMoney=money; u.deathCells=cells; u.deathItem=item; u.heroSkin=skin; u.heroHeadSkin=head; }
    }
}
