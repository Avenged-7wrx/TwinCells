using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using HashlinkNET.Bytecode;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Startup;

// The partner's weapon as the other PC draws it. One seat takes a weapon and strikes, the other has never held it. The
// real sender, parser, consumers, weapon manager and the two part 19 patches run on the managed heap. The inventory and
// the item numbers follow the pinned game: Inventory.hx:57 (add), :191 (equip), :249 (slot), :559 (id), InventItem.hx:66.
public static partial class PairNativeFixture
{
    static WeaponSeat numbering; // the seat whose GameData numbers a new item
    static readonly List<string> drawn = new();
    static readonly List<string> weaponLines = new();

    sealed class WeaponSeat
    {
        internal readonly NetNode Net;
        internal readonly ModEntry Entry = Blank<ModEntry>();
        internal readonly Hero Hero = Blank<Hero>();
        internal readonly GhostKing Avatar = Blank<GhostKing>();
        internal int LastId;

        internal WeaponSeat(bool host, int lastId)
        {
            Net = Node(host);
            Field(Net, "ID", host ? 1 : 2);
            Field(Net, "_clientBaselineReceived", 1);
            LastId = lastId;
            Field(Entry, "_netRole", host ? NetRole.Host : NetRole.Client);
            Field(Entry, "_lastLocalAttackKey", string.Empty);
            Field(Entry, "_lastLocalInterruptKey", string.Empty);
            Field(Entry, "_visualOnlyLocalWeaponNotices", new HashSet<string>());
            Hero.inventory = Bag();
            Hero._level = Blank<Level>();
            Hero._level.game = Blank<Game>();
            Hero._level.game.data = Blank<GameData>();
            Avatar.inventory = Bag();
            var manager = Blank<KingWeaponsManager>();
            foreach (var (name, value) in new (string, object)[] { ("king", Avatar), ("inventory", Avatar.inventory),
                ("queuedActions", new Queue<(int, bool)>()), ("pendingSlot", -1), ("_activeKindId", string.Empty),
                ("_quarantinedKinds", new HashSet<string>()), ("_visualOnlyNoticeKinds", new HashSet<string>()) })
                Field(manager, name, value);
            manager.hero = Hero;
            Avatar.kingWeaponsManager = manager;
        }
        static Inventory Bag()
        {
            var bag = Blank<Inventory>();
            bag.items = VmList();
            bag.nbWeapons = 2;
            return bag;
        }
        internal void Focus()
        {
            numbering = this;
            typeof(LobbySession).GetField("<NetRef>k__BackingField", All).SetValue(null, Net);
            ModEntry._net = Net;
            typeof(ModEntry).GetProperty("Instance", All).SetValue(null, Entry);
            ModEntry.me = Hero;
            ModEntry.clients[0] = Avatar;
            ModEntry.clientIds[0] = Net.IsHost ? 2 : 1;
        }

        // A starting weapon is made before the run has its data (InventItem.hx:66), everything else takes the next number.
        internal InventItem Take(string kind, int slot, bool start = false)
        {
            Focus();
            var item = new InventItem(new InventItemKind.Weapon(Text(kind)));
            if (start) { item.permanentId = -1; LastId--; }
            if (Hero.inventory.getEquippedWeaponOn(slot) is { } old) Hero.inventory.remove(old);
            Hero.inventory.items.push(item);
            item.posID = slot;
            Entry.NotifyInventoryEquipFromKingWeaponHooks((_, _) => true, Hero.inventory, item);
            return item;
        }
        internal void Strike(InventItem item)
        {
            Focus();
            Field(Entry, "_lastLocalAttackSendTicks", 0L);
            var weapon = Blank<Weapon>();
            weapon.owner = Hero;
            weapon.item = item;
            Entry.NotifyLocalWeaponPrepareFromKingWeaponHooks(weapon);
        }
        // What the other seat wrote goes through this one's parser and its hero update.
        internal void Hear(WeaponSeat other)
        {
            Focus();
            var lines = weaponLines.ToArray();
            weaponLines.Clear();
            foreach (var line in lines)
            {
                int sender = other.Net.IsHost ? 1 : 2;
                if (!Net.HandleLine(line, sender, out _)) throw new Exception("line was refused: " + line);
                var remotes = (IDictionary)typeof(NetNode).GetField("_remotes", All).GetValue(Net);
                Field(remotes[sender], "HasPosition", true);
                Entry.ReceiveGhostWeapons();
                Entry.ReceiveGhostAttacks();
                typeof(ModEntry).GetMethod("UpdateGhostWeapons", All).Invoke(Entry, null);
            }
        }
        internal string Shown(int slot) => KindOf(Avatar.inventory.getEquippedWeaponOn(slot));
    }

    static string KindOf(InventItem item) => item?.kind is InventItemKind.Weapon kind ? kind.Param0.ToString() : "-";

    public static bool RecordWeaponLine(string __0) { weaponLines.Add(__0.TrimEnd()); return false; }
    public static bool NameKind(InventItemKind.Weapon __instance, dc.String __0) { Set(__instance, __0, "Param0"); return false; }
    public static bool KindName(InventItemKind.Weapon __instance, ref dc.String __result) { __result = Get<dc.String>(__instance, "Param0"); return false; }
    public static bool NumberItem(InventItem __instance, InventItemKind __0)
    {
        Set(__instance, __0, "kind");
        __instance.permanentId = ++numbering.LastId;
        __instance.posID = -1;
        return false;
    }
    static IEnumerable<InventItem> Items(Inventory bag)
    {
        for (int i = 0; i < bag.items.length; i++) yield return (InventItem)bag.items.getDyn(i);
    }
    public static bool BagSlot(Inventory __instance, int __0, ref InventItem __result)
    { __result = Items(__instance).FirstOrDefault(i => i.posID == __0); return false; }
    public static bool BagId(Inventory __instance, int __0, ref InventItem __result)
    { __result = Items(__instance).FirstOrDefault(i => i.permanentId == __0); return false; }
    public static bool BagEquip(Inventory __instance, InventItem __0, ref bool __result)
    {
        for (int slot = 0; slot < __instance.nbWeapons; slot++)
            if (Items(__instance).All(i => i.posID != slot)) { __0.posID = slot; __result = true; return false; }
        throw new Exception("You can't stock Weapon : " + KindOf(__0));
    }
    public static bool BagAdd(Inventory __instance, InventItem __0, ref InventItem __result)
    {
        __0.posID = -1;
        __instance.items.push(__0);
        __instance.equip(__0);
        __result = __0;
        return false;
    }
    public static bool BagRemove(Inventory __instance, InventItem __0) { __instance.items.remove(__0); return false; }
    public static bool NoAmmo(ref int __result) { __result = 0; return false; }
    public static bool ReadyWeapon(ref bool __result) { __result = true; return false; }
    public static bool DrawWeapon(Hero __0, InventItem __1, ref Weapon __result)
    {
        var kind = KindOf(__1);
        drawn.Add(kind);
        __result = kind.StartsWith("GoldDigger") ? Blank<GoldDigger>() : Blank<Weapon>();
        __result.owner = __0;
        __result.item = __1;
        if (__result is GoldDigger digger) digger.evolved = kind != "GoldDigger"; // Weapon.hx:139 and GoldDigger.hx:22
        return false;
    }
    public static bool BagReplace(Inventory __instance, InventItem __0, InventItem __1)
    {
        int slot = __0.posID;
        __instance.remove(__0);
        __instance.add(__1);
        __1.posID = slot;
        return false;
    }

    const double DiggerPrice = 5000;
    static readonly Hashlink.Virtuals.virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_ diggerInfo =
        Blank<Hashlink.Virtuals.virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_>();
    static readonly Hashlink.Virtuals.virtual_ang_aoeDuration_bonus_buff_bump_castTime_chance_color_color2_cooldown_count_debuff_distance_dotDps_dps_dps2_duration_duration2_duration3_effectCD_effectCharge_frict_height_item2_life_limit_lock_max_maxNumberOfMarks_min_mob_offsetX_offsetY_power_power2_power3_prct_prct2_prct3_range_size_speed_speed2_tick_triggerOnHit_uses_width_ diggerProps =
        Blank<Hashlink.Virtuals.virtual_ang_aoeDuration_bonus_buff_bump_castTime_chance_color_color2_cooldown_count_debuff_distance_dotDps_dps_dps2_duration_duration2_duration3_effectCD_effectCharge_frict_height_item2_life_limit_lock_max_maxNumberOfMarks_min_mob_offsetX_offsetY_power_power2_power3_prct_prct2_prct3_range_size_speed_speed2_tick_triggerOnHit_uses_width_>();
    // GoldDigger.fixedUpdate and replaceItem (f@35445, f@35451): the wallet and the bag are the ones of the weapon's owner.
    public static bool DiggerStep(GoldDigger __instance)
    {
        double price = __instance.itemInf.props.bonus.Value;
        int money = __instance.owner._level.game.data.money;
        if (__instance.evolved ? money < price : price < money)
        {
            __instance.evolved = !__instance.evolved;
            var other = new InventItem(new InventItemKind.Weapon(Text(__instance.evolved ? "GoldDiggerEvolved" : "GoldDigger")));
            other.permanentId = __instance.item.permanentId;
            __instance.owner.inventory.replace(__instance.item, other);
            __instance.item = other;
        }
        return false;
    }
    public static bool DiggerInfo(ref Hashlink.Virtuals.virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_ __result) { __result = diggerInfo; return false; }
    // ClubBroken.fixedUpdate (f@35300 ops 130 to 159): without its key the club is whole again, bag or not.
    static dc.haxe.ds.IntMap clubKeys;
    static readonly Dictionary<int, object> keys = new();
    static int dust, clubSteps, shots, lights;
    static int ClubKey(ClubBroken club) => 1304428544 | (club.item.permanentId & 0x1FFFFF);
    public static bool ClubStep(ClubBroken __instance) { clubSteps++; if (!__instance.owner.cd.fastCheck.exists(ClubKey(__instance))) dust++; return false; }
    public static bool KeyThere(dc.haxe.ds.IntMap __instance, int __0, ref bool __result) { if (!ReferenceEquals(__instance, clubKeys)) return true; __result = keys.ContainsKey(__0); return false; }
    public static bool KeyGet(dc.haxe.ds.IntMap __instance, int __0, ref object __result) { if (!ReferenceEquals(__instance, clubKeys)) return true; __result = keys.GetValueOrDefault(__0); return false; }
    public static bool KeySet(dc.haxe.ds.IntMap __instance, int __0, object __1) { if (!ReferenceEquals(__instance, clubKeys)) return true; keys[__0] = __1; return false; }
    public static bool KeyGone(dc.haxe.ds.IntMap __instance, int __0, ref bool __result) { if (!ReferenceEquals(__instance, clubKeys)) return true; __result = keys.Remove(__0); return false; }
    // MoneyShooter.fixedUpdate and onExecute (f@35622, f@35626): the flag follows the wallet and lights the hero's head, and the
    // shot asks once more.
    public static bool ShooterStep(MoneyShooter __instance)
    {
        bool rich = __instance.owner._level.game.data.money >= 50;
        if (rich) shots++;
        if (rich != __instance.hasEnoughGold) { __instance.hasEnoughGold = rich; lights++; }
        return false;
    }
    static string Held(Inventory bag) => string.Join(",", Items(bag).Select(i => $"{KindOf(i)}@{i.posID}"));

    public static bool SceneContext(ref bool __result) { __result = true; return false; }
    public static bool SceneRun(ref object __result) { __result = root; return false; }
    delegate void Purchase(Hook_Hero.orig_substractMoney orig, Hero hero, int amount, HaxeProxy.Runtime.Ref<bool> noStats);
    static GhostKing sceneGhost;
    public static bool SceneGhost(ref GhostKing __result) { __result = sceneGhost; return false; }
    public static bool ScenePeers(ref List<(int Id, object Connection, bool Steam, string Nonce)> __result)
    { __result = new() { (2, null, false, null) }; return false; }

    static void InstallPartnerWeapon()
    {
        Install();
        IsolateNodes();
        Properties(typeof(InventItem), "kind");
        Stub(typeof(InventItemKind.Weapon).GetProperty("Param0")!.GetMethod, nameof(KindName));
        Properties(typeof(Weapon), "owner item");
        Properties(typeof(GoldDigger), "evolved");
        Properties(diggerInfo.GetType(), "props");
        Properties(diggerProps.GetType(), "bonus");
        diggerInfo.props = diggerProps;
        diggerProps.bonus = DiggerPrice;
        Stub(typeof(Weapon), "get_itemInf", nameof(DiggerInfo));
        Stub(typeof(GoldDigger), "fixedUpdate", nameof(DiggerStep));
        Properties(typeof(dc.libs.heaps.slib.HSprite), "_animManager");
        Properties(typeof(dc.libs.heaps.slib.AnimManager), "stack");
        Properties(typeof(dc.libs.heaps.slib._AnimManager.AnimInstance), "plays paused isStateAnim");
        Stub(typeof(InventItemKind.Weapon).GetConstructors().Single(), nameof(NameKind));
        Stub(typeof(InventItem).GetConstructor(new[] { typeof(InventItemKind) }), nameof(NumberItem));
        Stub(typeof(InventItem), "getMaxAmmo", nameof(NoAmmo));
        foreach (var (name, model) in new[] { ("getEquippedWeaponOn", nameof(BagSlot)), ("getByPermanentId", nameof(BagId)),
            ("equip", nameof(BagEquip)), ("add", nameof(BagAdd)), ("remove", nameof(BagRemove)), ("replace", nameof(BagReplace)) })
            Stub(typeof(Inventory), name, model);
        Stub(typeof(NetNode), "HasAnyConnection", nameof(FixtureTrue));
        Stub(typeof(NetNode), "SendRaw", nameof(RecordWeaponLine));
        Stub(typeof(ModEntry), "GetCurrentLevelId", nameof(Skip));
        Stub(typeof(ModEntry), "FaceWeapon", nameof(Skip));
        Stub(typeof(KingWeaponSupport), "CreateWeaponCandidate", nameof(DrawWeapon));
        foreach (var name in new[] { "ActivateRemoteWeapon", "RetireRemoteWeapon", "SyncSource" }) Stub(typeof(KingWeaponSupport), name, nameof(Skip));
        Stub(typeof(Weapon), "isReady", nameof(ReadyWeapon));
        foreach (var name in new[] { "prepare", "isCharging", "fixedUpdate", "postUpdate", "get_destroyed", "get_cd" }) Stub(typeof(Weapon), name, nameof(Skip));
        Stub(typeof(dc.tool.hero.HeroWeaponsManager), "getWeaponAttackSpeed", nameof(Skip));
        Properties(typeof(HeroManager), "hero");
        Stub(typeof(dc.Entity), "removeAllAffects", nameof(Skip));
        Stub(typeof(dc.Entity), "get_affects", nameof(Skip));
        Stub(typeof(dc.Entity), "get_spr", nameof(Skip));

        // Part 19 as shipped: the -1 of a starting weapon and the equip that must not move an item.
        var assembly = typeof(ModEntry).Assembly;
        ModuleHost.ReadBuildData(name =>
        {
            using var reader = new System.IO.StreamReader(assembly.GetManifestResourceStream(name)!);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        }, out var transpilers, out var layout, out _);
        PatchCounters.Configure(layout, false);
        HookHub.Configure(transpilers, _ => { });
        HookHub.Begin(ModuleId.SyncFixes);
        var parts = new Harmony("local.deadcells.syncfixes.1");
        foreach (var name in new[] { "InitializeRemoteWeaponIdentity", "InitializeRemoteWeaponEquip" })
            typeof(CoopSyncFixes).GetMethod(name, All).Invoke(null, new object[] { parts });
        HookHub.Commit(ModuleId.SyncFixes);
    }

    // tool.$Weapon.create compares the item with the name of every weapon that the pinned game can make.
    static string[] WeaponKinds(string hlboot)
    {
        byte[] binary = System.IO.File.ReadAllBytes(hlboot);
        if (Convert.ToHexString(SHA256.HashData(binary)) != EnvironmentPins.HlbootSha256) throw new Exception("Unpinned HL input");
        var code = HlCode.FromBytes(binary);
        bool Makes(HlFunction f, string name) => f.LocalVariables.Any(v => v.Value is HlTypeWithObj t && t.Name == name);
        var create = code.Functions.Single(f => Makes(f, "tool.weap.BroadSword") && Makes(f, "tool.weap.WreckingBall") && f.LocalVariables.Length > 100);
        return create.Opcodes.Where(o => o.Kind == HlOpcodeKind.String).Select(o => code.Strings[o.Parameters[1]]).Distinct().ToArray();
    }

    public static void RunPartnerWeapon(string directory, string hlboot)
    {
        root = directory;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().CreateLogger();
        var kinds = WeaponKinds(hlboot);
        InstallPartnerWeapon();
        var errors = new List<string>();
        int rows = 0, first = 0;
        void Row(string name, Func<string> body)
        {
            rows++;
            string wrong;
            try { wrong = body(); }
            catch (Exception e) { wrong = (e.InnerException ?? e).ToString(); }
            if (wrong != null) errors.Add(name);
            Console.WriteLine((wrong == null ? "PASS " : "FAIL ") + name + (wrong == null ? "" : ": " + wrong));
        }
        // Both games number the items of one seed alike. The gap is what one player has made more than the other.
        (WeaponSeat Own, WeaponSeat Mirror) Meet(bool host, int gap)
        {
            weaponLines.Clear();
            drawn.Clear();
            var own = new WeaponSeat(host, 900 + gap);
            var mirror = new WeaponSeat(!host, 900);
            own.Strike(own.Take("StartSword", 0, start: true));
            mirror.Hear(own);
            if (!drawn.SequenceEqual(new[] { "StartSword" })) throw new Exception("start weapon drawn as " + string.Join(",", drawn));
            drawn.Clear();
            return (own, mirror);
        }

        Check(kinds.Length > 140 && kinds.Contains("BroadSword") && kinds.Contains("StartSword") && kinds.Contains("WreckingBall"),
            $"the pinned game makes {kinds.Length} weapons");
        foreach (bool host in new[] { false, true })
            foreach (int slot in new[] { 0, 1 })
                Row($"FIRST every weapon, partner is {(host ? "the host" : "the guest")}, slot {slot}", () =>
                {
                    var wrong = new List<string>();
                    foreach (var kind in kinds)
                        for (int gap = -2; gap <= 3; gap++)
                        {
                            var (own, mirror) = Meet(host, gap);
                            var item = own.Take(kind, slot);
                            own.Strike(item);
                            mirror.Hear(own);
                            first++;
                            if (mirror.Shown(slot) != kind || drawn.LastOrDefault() != kind || mirror.Shown(1 - slot) != (slot == 0 ? "-" : "StartSword"))
                                wrong.Add($"{kind}(gap {gap}) shown={mirror.Shown(0)}/{mirror.Shown(1)} drawn={string.Join(",", drawn)}");
                        }
                    return wrong.Count == 0 ? null : $"{wrong.Count} of {kinds.Length * 6}, first {string.Join("; ", wrong.Take(3))}";
                });

        // One run through the whole list. Every weapon is new to the seat that draws it.
        Row("CHAIN one weapon after another in both slots", () =>
        {
            var (own, mirror) = Meet(false, 0);
            var held = new[] { "StartSword", "-" };
            for (int i = 0; i < kinds.Length; i++)
            {
                held[i % 2] = kinds[i];
                drawn.Clear();
                own.Strike(own.Take(kinds[i], i % 2));
                mirror.Hear(own);
                if (mirror.Shown(0) != held[0] || mirror.Shown(1) != held[1] || drawn.LastOrDefault() != kinds[i])
                    return $"{kinds[i]} shown={mirror.Shown(0)}/{mirror.Shown(1)} drawn={string.Join(",", drawn)}";
                if (mirror.Avatar.inventory.items.length > 2) return "the avatar keeps old weapons";
            }
            return null;
        });

        Row("TWICE a second weapon of the starting kind leaves the first in its slot", () =>
        {
            for (int gap = -2; gap <= 3; gap++)
            {
                var (own, mirror) = Meet(false, gap);
                own.Take("StartSword", 1);
                mirror.Hear(own);
                if (mirror.Shown(0) != "StartSword" || mirror.Shown(1) != "StartSword") return $"gap {gap} shown={mirror.Shown(0)}/{mirror.Shown(1)}";
            }
            return null;
        });

        // A custom run can start with a weapon in both hands. Neither has a number.
        Row("START two starting weapons keep their own slots", () =>
        {
            var (own, mirror) = Meet(false, 0);
            var bow = own.Take("StartBow", 1, start: true);
            var sword = own.Hero.inventory.getEquippedWeaponOn(0);
            foreach (var item in new[] { bow, sword, bow })
            {
                drawn.Clear();
                own.Strike(item);
                mirror.Hear(own);
                if (mirror.Shown(0) != "StartSword" || mirror.Shown(1) != "StartBow" || drawn.LastOrDefault() != KindOf(item))
                    return $"{KindOf(item)} shown={mirror.Shown(0)}/{mirror.Shown(1)} drawn={string.Join(",", drawn)}";
            }
            return null;
        });

        // Weapon.hx:885 and :460 keep the combo in the hero's cooldowns, by the low 21 bits of the item's number. The
        // hero's own starting weapon has -1, his other items count up from 1.
        Row("NUMBER no mirrored weapon shares its number with an item of this seat", () =>
        {
            for (int gap = -2; gap <= 3; gap++)
            {
                var (own, mirror) = Meet(false, gap);
                own.Strike(own.Take("Spear", 1));
                mirror.Hear(own);
                var ids = Items(mirror.Avatar.inventory).Select(i => i.permanentId & 0x1FFFFF).ToArray();
                if (ids.Length != 2 || ids[0] == ids[1] || ids.Any(id => id == 0x1FFFFF || id <= mirror.LastId + 100000))
                    return $"gap {gap} ids {string.Join(",", ids)}, this seat counts at {mirror.LastId}";
            }
            return null;
        });

        // The avatar's weapon belongs to this seat's hero. What it does to its owner must not reach his bag or his wallet.
        foreach (bool host in new[] { false, true })
            Row($"OWNER a mirrored Gold Digger leaves this seat's bag alone, partner is {(host ? "the host" : "the guest")}", () =>
            {
                foreach (var kind in new[] { "GoldDigger", "GoldDiggerEvolved" })
                    foreach (bool full in new[] { false, true })
                        foreach (int money in new[] { 0, (int)DiggerPrice - 1, (int)DiggerPrice, (int)DiggerPrice + 1, 90000 })
                        {
                            var (own, mirror) = Meet(host, 0);
                            mirror.Take("BroadSword", 0);
                            if (full) mirror.Take("StartBow", 1);
                            weaponLines.Clear();
                            mirror.Hero._level.game.data.money = money;
                            var before = Held(mirror.Hero.inventory);
                            var item = own.Take(kind, 1);
                            own.Strike(item);
                            mirror.Hear(own);
                            for (int i = 0; i < 3; i++) typeof(ModEntry).GetMethod("UpdateGhostWeapons", All).Invoke(mirror.Entry, null);
                            var weapon = typeof(KingWeaponsManager).GetField("weapon", All).GetValue(mirror.Avatar.kingWeaponsManager) as GoldDigger;
                            if (Held(mirror.Hero.inventory) != before || mirror.Shown(1) != kind || weapon == null ||
                                KindOf(weapon.item) != kind || weapon.evolved != (kind != "GoldDigger"))
                                return $"{kind} money={money} full={full}: bag {before} -> {Held(mirror.Hero.inventory)}, avatar {mirror.Shown(1)}, drawn as {KindOf(weapon?.item)} evolved={weapon?.evolved}";
                        }
                return null;
            });

        // MoneyShooter.onExecute (f@35626) takes the price of the shot from the weapon's owner.
        Row("OWNER a mirrored shot costs this seat nothing", () =>
        {
            var hooks = typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks", true);
            if (hooks.GetMethod("Hook_Hero_substractMoney", All) is not { } guard) return "this build does not ask who shoots";
            if (!PatchProcessor.GetOriginalInstructions(hooks.GetMethod("Install", All)).Any(i => (i.operand as MethodInfo)?.Name == "add_substractMoney"))
                return "the guard is not installed";
            int paid = 0;
            void Pay() => guard.CreateDelegate<Purchase>()((_, amount, _) => paid += amount, ModEntry.me, 7, default);
            var depth = typeof(KingWeaponSupport).GetField("_contextDepth", All);
            depth.SetValue(null, 1);
            try { Pay(); }
            finally { depth.SetValue(null, 0); }
            if (paid != 0) return "the avatar's shot was paid here";
            Pay();
            return paid == 7 ? null : "the hero's own purchase did not go through";
        });

        Row("OWNER a mirrored broken Club leaves this seat's hero in peace", () =>
        {
            if (typeof(KingWeaponSupport).GetMethod("FixedStep", All) is not { } step) return "this build does not ask which weapon";
            Properties(typeof(dc.Entity), "cd");
            Properties(typeof(dc.tool.Cooldown), "fastCheck");
            Properties(typeof(ClubBroken), "woodRechargeFXDone");
            Stub(typeof(ClubBroken), "fixedUpdate", nameof(ClubStep));
            foreach (var (name, model) in new[] { ("exists", nameof(KeyThere)), ("get", nameof(KeyGet)), ("set", nameof(KeySet)), ("remove", nameof(KeyGone)) })
                Hooks.Patch(typeof(dc.haxe.ds.IntMap).GetMethod(name, All), prefix: new HarmonyMethod(typeof(PairNativeFixture), model) { priority = Priority.First });
            var hero = Blank<Hero>(); hero.cd = Blank<dc.tool.Cooldown>(); hero.cd.fastCheck = clubKeys = Blank<dc.haxe.ds.IntMap>();
            var club = Blank<ClubBroken>(); club.owner = hero; club.item = Blank<InventItem>(); club.item.permanentId = -21;
            keys.Clear(); dust = clubSteps = 0;
            for (int i = 0; i < 5; i++) step.Invoke(null, new object[] { club });
            if (clubSteps != 5 || dust != 0 || !club.woodRechargeFXDone || keys.Count != 0) return $"steps={clubSteps} clouds={dust} silent={club.woodRechargeFXDone} keys left={keys.Count}";
            // A strike of the avatar has started the recharge natively. Its key stays.
            keys[ClubKey(club)] = Blank<dc.tool._Cooldown.CdInst>();
            step.Invoke(null, new object[] { club });
            return dust == 0 && keys.Count == 1 ? null : $"a running recharge: clouds={dust} keys={keys.Count}";
        });

        Row("OWNER a poor seat draws the partner's shot", () =>
        {
            if (typeof(KingWeaponSupport).GetMethod("FixedStep", All) is not { } step) return "this build does not ask which weapon";
            var hero = Blank<Hero>(); hero._level = Blank<Level>(); hero._level.game = Blank<Game>(); hero._level.game.data = Blank<GameData>();
            Properties(typeof(MoneyShooter), "hasEnoughGold");
            Stub(typeof(MoneyShooter), "fixedUpdate", nameof(ShooterStep));
            hero._level.game.data.money = 3;
            var shooter = Blank<MoneyShooter>(); shooter.owner = hero;
            typeof(KingWeaponSupport).GetMethod("LetShoot", All)?.Invoke(null, new object[] { shooter });
            bool ready = shooter.hasEnoughGold; shots = lights = 0;
            for (int i = 0; i < 3; i++) step.Invoke(null, new object[] { shooter });
            return ready && shots == 3 && lights == 0 && shooter.hasEnoughGold && hero._level.game.data.money == 3 ? null :
                $"ready={ready} shots={shots} of 3, head lights={lights}, wallet={hero._level.game.data.money}";
        });

        // A scene drops the strikes that it would show too late, but only of the weapon that the avatar holds.
        Row("SCENE a strike during a scene is matched with the avatar's weapon", () =>
        {
            var (own, mirror) = Meet(false, 0);
            var spear = own.Take("Spear", 1);
            own.Strike(spear);
            mirror.Hear(own);
            sceneGhost = mirror.Avatar;
            var parts = typeof(CoopSyncFixes);
            foreach (var (name, model) in new[] { ("CinematicPresentationContext", nameof(SceneContext)), ("FreshCineAttackReceipt", nameof(SceneContext)),
                ("CinematicPeers", nameof(ScenePeers)), ("PresentationGhost", nameof(SceneGhost)), ("CineRun", nameof(SceneRun)) })
                Stub(parts, name, model);
            foreach (var flag in new[] { "CineModuleInitialized", "CineAttackExpiryInitialized" }) parts.GetField(flag, All).SetValue(null, true);
            try
            {
                object Match(int id) => parts.GetMethod("BuildCineAttackAppend", All).Invoke(null, new object[] { mirror.Net, $"ATK|2|Spear|1|{id}|ATK", 2 });
                return Match(spear.permanentId) == null ? "his own strike is not recognised" : Match(spear.permanentId + 1) != null ? "another weapon counts as his" : null;
            }
            finally { foreach (var flag in new[] { "CineModuleInitialized", "CineAttackExpiryInitialized" }) parts.GetField(flag, All).SetValue(null, false); }
        });

        Row("CHANGE the same number with another weapon", () =>
        {
            var (own, mirror) = Meet(true, 0);
            var club = own.Take("Club", 0);
            own.Strike(club);
            mirror.Hear(own);
            var broken = own.Take("ClubBroken", 0);
            broken.permanentId = club.permanentId;
            weaponLines.Clear();
            typeof(ModEntry).GetMethod("SendEquippedWeapons", All).Invoke(own.Entry, new object[] { own.Hero.inventory });
            drawn.Clear();
            own.Strike(broken);
            mirror.Hear(own);
            return mirror.Shown(0) == "ClubBroken" && drawn.LastOrDefault() == "ClubBroken" ? null : $"shown={mirror.Shown(0)} drawn={string.Join(",", drawn)}";
        });

        // What tells a running swing from everything else on the sprite (AnimManager.hx:246, :291, :551 and :644).
        Row("POSE only a one-shot that still runs counts as a swing", () =>
        {
            var read = typeof(KingWeaponSupport).GetMethod("PlayingOnce", All);
            if (read == null) return "this build does not ask the sprite";
            var sprite = Blank<dc.libs.heaps.slib.HSprite>();
            nint Playing() => (nint)read.Invoke(null, new object[] { sprite })!;
            if (Playing() != 0) return "a sprite without animations";
            var anims = Blank<dc.libs.heaps.slib.AnimManager>();
            sprite._animManager = anims;
            anims.stack = VmList();
            anims.stack.length = 0;
            if (Playing() != 0) return "a pose that is over";
            foreach (var (plays, paused, state, counts) in new[] { (1, false, false, true), (999999, false, false, false), (1, true, false, false), (999999, false, true, false), (1, false, true, false) })
            {
                var pose = Blank<dc.libs.heaps.slib._AnimManager.AnimInstance>();
                (pose.plays, pose.paused, pose.isStateAnim) = (plays, paused, state);
                anims.stack = VmList();
                anims.stack.push(pose);
                if (Playing() != (counts ? pose.HashlinkPointer : 0)) return $"plays={plays} paused={paused} state={state}";
            }
            return null;
        });

        Console.WriteLine($"PARTNER-WEAPON kinds={kinds.Length} firstEquips={first} passed={rows - errors.Count}/{rows}");
        if (errors.Count != 0) throw new Exception(string.Join(", ", errors));
    }
}
