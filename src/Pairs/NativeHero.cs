using System.Runtime.InteropServices;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.tool.mainSkills.blackboards;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;
using Bytes = dc.haxe.io.Bytes;
using Serializer = dc.hxbit.Serializer;

namespace TwinCells.Pairs;

internal static class NativeHero
{
    // ArrayObj's proxy constructor leaves its native backing array unset. CreateDyn
    // allocates the VM object array even for an empty list that the game may grow later.
    internal static ArrayObj Strings(string[] values)
    {
        var array = (ArrayObj)ArrayUtils.CreateDyn().array;
        foreach (var value in values) array.push(value.AsHaxeString());
        return array;
    }

    internal static byte[] CopyBytes(Bytes bytes, int limit)
    {
        if (bytes == null || bytes.length is < 1 || bytes.length > limit) throw new InvalidDataException("Invalid native byte count");
        var result = new byte[bytes.length];
        Marshal.Copy(bytes.b, result, 0, result.Length);
        return result;
    }

    internal static Bytes NativeBytes(byte[] bytes)
    {
        var native = Bytes.Class.alloc.Invoke(bytes.Length);
        Marshal.Copy(bytes,0,native.b,bytes.Length);
        return native;
    }

    internal static SavedInventory Pack(Inventory inventory)
    {
        var items = inventory.items;
        if (items == null || items.length is < 0 or > 256) throw new InvalidDataException("Invalid native inventory");
        var writer = new Serializer();
        writer.beginSave();
        for (int i=0; i<items.length; i++)
            writer.addKnownRef(((InventItem)items.getDyn(i)).ToVirtual<Serializable>());
        return new(items.length, inventory.nbWeapons, inventory.nbActives, CopyBytes(writer.endSave(Ref<int>.Null), 1048576));
    }

    private static Inventory Unpack(SavedInventory saved, GameData data)
    {
        var reader = new Serializer();
        var bytes = NativeBytes(saved.Hxbit);
        var inventory = new Inventory { nbWeapons = saved.Weapons, nbActives = saved.Actives };
        reader.beginLoad(bytes,Ref<int>.Null);
        try
        {
            for (int i=0;i<saved.Roots;i++) inventory.items.push((InventItem)reader.getRef(InventItem.Class, InventItem.Class.__clid));
            if (reader.inPos != bytes.length) throw new InvalidDataException("Trailing inventory data");
        }
        finally { reader.endLoad(); }

        // Serialized identifiers belong to the previous machine. Retain the graph and its slots,
        // reallocate identities in this world's namespace before attaching anything to the Hero.
        var remap = new Serializer {remapObjs = new dc.haxe.ds.ObjectMap()};
        var roots = new InventItem[Math.Max(0, saved.Roots)];
        for (int i=0;i<roots.Length;i++) roots[i] = (InventItem)inventory.items.getDyn(i);
        ItemRoots.Reidentify(ItemRoots.Walk(roots, 2048, "Inventory graph too large"), data, remap);
        return inventory;
    }

    private static HealBlackBoard Healing(Hero h) => h.mainSkillsManager?.getBlackBoard(HealBlackBoard.Class) as HealBlackBoard
        ?? throw new InvalidDataException("Missing native hero healing state");

    private static string[] BlueprintIds(ArrayObj input)
    {
        if (input == null || input.length is < 0 or > 2048) throw new InvalidDataException("Invalid native blueprint list");
        var ids = new string[input.length];
        for (int i=0;i<ids.Length;i++) ids[i] = ((dc.String)input.getDyn(i)).ToString();
        return ids;
    }

    internal static HeroRecord Capture(PlayerId owner, Game game,HashSet<IntPtr>? privateObjects = null)
    {
        var h = game.hero ?? throw new InvalidDataException("Missing native local hero");
        if (PairMode.Bound is { Host:false }) PairNativeDrops.ObserveClaims();
        using var scroll = UI.WorldWindows.CountScroll(h);
        var record = new HeroRecord(1, owner.Value, new(Pack(h.inventory), BlueprintIds(h.blueprints), h.cells, game.data.money,
            Healing(h).healings, h.life, h.maxLife, h.tacticTier, h.brutalityTier, h.survivalTier, h.curseCounter,
            game.data.heroInfection,h.goldCombo,NativeProjection.Counters(game.data),NativeHeroBody.Pack(game,privateObjects ?? new())),
            NativeProjection.Profile(game.user));
        return PairMode.Bound?.TagLocal(record) ?? record;
    }

    internal static void ApplyData(HeroFields f,GameData data,Inventory? inventory=null, ArrayObj? plans=null)
    {
        data.inventory=inventory ?? Unpack(f.Inventory,data);
        plans ??= Strings(f.Blueprints);
        data.blueprints=plans; data.cells=f.Cells; data.money=f.Money; data.healings=f.Healings;
        data.life=f.Life; data.maxLife=f.MaxLife; data.tacticTier=f.TacticTier; data.brutalityTier=f.BrutalityTier;
        data.survivalTier=f.SurvivalTier; data.curseCounter=f.CurseCounter; data.heroInfection=f.HeroInfection;
        NativeProjection.Apply(data,f.Counters);
    }

    internal static void Hydrate(HeroRecord record,Game game)
    {
        var f = record.Fields ?? throw new InvalidDataException("Published run has no confirmed native hero");
        NativeHeroBody.Unpack(game,f.Body);
        var hero = game.hero;
        hero.inventory.nbWeapons=f.Inventory.Weapons; hero.inventory.nbActives=f.Inventory.Actives;
        ApplyData(f,game.data,hero.inventory,hero.blueprints);
    }

    // Hydrate ran before native Hero.init (including its equipment/skills initialization).
    // Only reapply the explicit run values after init. Re-equipping here would reset loaded skills.
    internal static void FinishRestore(PlayerId owner, HeroRecord record, Game game, Hero hero)
    {
        if (owner.Value != record.Player || hero.HashlinkPointer != game.hero.HashlinkPointer)
            throw new InvalidDataException("Hero does not belong to this local player");
        var f = record.Fields ?? throw new InvalidDataException("A fresh hero must start via native NewGame");
        var data = game.data;
        var healing = Healing(hero);
        hero.cells = f.Cells;
        hero.goldCombo = f.GoldCombo;
        hero.curseCounter = f.CurseCounter;
        healing.healings = f.Healings;
        data.money = f.Money; data.heroInfection=f.HeroInfection; NativeProjection.Apply(data,f.Counters);
        hero.tacticTier = f.TacticTier; hero.brutalityTier = f.BrutalityTier; hero.survivalTier = f.SurvivalTier;
        hero.maxLife = f.MaxLife; hero.life = f.Life;
        hero.updateLifeBar();
        // This is the game's own clone/copy pipeline. No acquisition, banking, kill or reward callback.
        data.sync(game, data.mainLevel);
    }
}
