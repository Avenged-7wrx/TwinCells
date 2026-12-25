// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// Fresh process. Substitute proxy accessors, keep real HaxeProxyBase backing identities,
// render guards, layout, colour publication, disposal boundary and the animation hook.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using dc.en;
using dc.haxe.ds;
using dc.hl.types;
using dc.level;
using dc.libs.heaps.slib;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.KingHead;
using HarmonyLib;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using Mono.Cecil;
using Obj = dc.h2d.Object;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static class RenderDietChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.RenderDiet");
    static readonly ModEntry Entry = Blank<ModEntry>();
    static readonly GhostKing King = Blank<GhostKing>();
    static readonly Hero Hero = Blank<Hero>();
    static readonly HeroHead Head = Blank<HeroHead>();
    static readonly HSprite Face = Proxy<HSprite>(2);
    static HSprite body = Proxy<HSprite>(1);
    static readonly AnimManager BodyManager = Blank<AnimManager>(), HeadManager = Blank<AnimManager>(),
        MobManager = Blank<AnimManager>();
    static readonly dc.String Play = Proxy<dc.String>(3), Key = Proxy<dc.String>(4);
    static dc.String group = Proxy<dc.String>(5);
    static dc.String? id = Proxy<dc.String>(6);
    static LevelMap? map = Proxy<LevelMap>(7);
    static Level level = Proxy<Level>(8);
    static readonly StringMap Tracks = Proxy<StringMap>(9);
    static ArrayBytes_Int? bone = Proxy<ArrayBytes_Int>(10);
    static int checks, failures, orig, plays, groups, lookups, ids, bodies, heads;
    static bool visible, beforeOrig, malformed, failRead;
    static string name = "idle", levelText = " PrisonStart ";
    static T Blank<T>() where T : class
    {
        var o = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(o);
        return o;
    }
    static T Wrap<T>(HashlinkObj source) where T : HaxeProxyBase
    {
        var o = Blank<T>();
        AccessTools.Field(typeof(HaxeProxyBase), "<HashlinkObj>k__BackingField").SetValue(o, source);
        return o;
    }
    static T Proxy<T>(nint address) where T : HaxeProxyBase
    {
        var o = Blank<HashlinkObject>();
        AccessTools.Field(typeof(HashlinkObj), "<HashlinkPointer>k__BackingField").SetValue(o, address);
        return Wrap<T>(o);
    }
    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
    }
    static void Patch(Type type, string method, string prefix, Type[]? args = null) =>
        Hooks.Patch(AccessTools.Method(type, method, args), new HarmonyMethod(typeof(RenderDietChecks), prefix));
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool OnScreen(ref bool __result) { __result = visible; return false; }
    static bool Sprite(ref HSprite __result) { __result = body; return false; }
    static bool GetHead(ref HeroHead __result) { __result = Head; return false; }
    static bool GetFace(ref HSprite __result) { __result = Face; return false; }
    static bool Manager(HSprite __instance, ref AnimManager __result)
    {
        __result = malformed ? null! : ReferenceEquals(__instance, Face) ? HeadManager : BodyManager;
        return false;
    }
    static bool Group(ref dc.String __result)
    {
        if (failRead) throw new InvalidOperationException("detached");
        __result = group;
        return false;
    }
    static bool GetLevel(ref Level __result) { __result = level; return false; }
    static bool GetMap(ref LevelMap? __result) { __result = map; return false; }
    static bool GetId(ref dc.String? __result) { __result = id; return false; }
    static bool Text(HaxeProxyBase __instance, ref string __result)
    {
        if (ReferenceEquals(__instance, Play)) { plays++; beforeOrig |= orig == 0; __result = new string('a', 8); }
        else if (ReferenceEquals(__instance, id)) { ids++; __result = new string(levelText.AsSpan()); }
        else { groups++; __result = new string(name.AsSpan()); }
        return false;
    }
    static bool Encode(ref dc.String __result) { __result = Key; return false; }
    static bool Lookup(dc.String __0, ref object? __result)
    {
        lookups++;
        __result = labels ? 0xFFFFFF : ReferenceEquals(__0, Key) ? bone : Tracks;
        return false;
    }
    static bool SendBody() { bodies++; return false; }
    static bool SendHead() { heads++; return false; }
    static void Install()
    {
        Patch(typeof(HaxeProxyBase), "ToString", nameof(Text), Type.EmptyTypes);
        Patch(typeof(dc.Entity), "get_spr", nameof(Sprite));
        Patch(typeof(dc.Entity), "get_spriteClones", nameof(Skip));
        Patch(typeof(dc.Entity), "get_visible", nameof(Yes));
        Patch(typeof(dc.Entity), "set_visible", nameof(Skip));
        Patch(typeof(ModEntry), "HideAndDetachSprite", nameof(Skip));
        Patch(typeof(ModEntry), "LogKingSkinGuard", nameof(Skip));
        Patch(typeof(HSprite), "get_lib", nameof(Skip));
        Patch(typeof(dc.Entity), "get_isOnScreen", nameof(OnScreen));
        Patch(typeof(dc.Entity), "get_isOutOfGame", nameof(Skip));
        Patch(typeof(Hero), "get_heroHead", nameof(GetHead));
        Patch(typeof(HeroHead), "get_customHeadSpr", nameof(GetFace));
        Patch(typeof(HSprite), "get__animManager", nameof(Manager));
        Patch(typeof(HSprite), "get_groupName", nameof(Group));
        Patch(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(Encode));
        Patch(typeof(StringMap), "get", nameof(Lookup));
        Patch(typeof(dc.Entity), "get__level", nameof(GetLevel));
        Patch(typeof(Level), "get_map", nameof(GetMap));
        Patch(typeof(LevelMap), "get_id", nameof(GetId));
        Patch(typeof(ModEntry), "SendHeroAnim", nameof(SendBody));
        Patch(typeof(ModEntry), "SendHeadAnim", nameof(SendHead));
        ModEntry.me = Hero;
    }
    static AnimManager Original(AnimManager self, dc.String text, int? queue, bool? g) { orig++; return HeadManager; }
    static AnimManager Animate(AnimManager manager) => Entry.Hook_AnimManager_play(Original, manager, Play, null, null);
    static void Animation()
    {
        Check(ReferenceEquals(Animate(MobManager), HeadManager) && orig == 1 && !beforeOrig, "orig first and result preserved");
        Check(plays == 0 && heads == 0 && bodies == 0, "non-hero play skips conversion");
        int start = plays;
        Animate(BodyManager);
        Animate(HeadManager);
        Check(plays == start + 2 && orig == 3 && heads == 1 && bodies == 1, "body and head convert and dispatch once each");
        ModEntry.me = null!;
        Animate(BodyManager);
        Check(orig == 4 && plays == start + 2, "absent hero still runs orig only");
        ModEntry.me = Hero;
    }

    static bool Guard() => ModEntry.EnsureGhostKingRenderSafe(King, "offline", false);
    static void Skin(TypeDefinition king)
    {
        groups = 0;
        Check(Guard() && Guard() && groups == 1, "one validation across stable frames");
        int count = groups;
        body = Wrap<HSprite>(body.HashlinkObj);
        group = Wrap<dc.String>(group.HashlinkObj);
        Check(Guard() && groups == count, "alias wrappers keep sprite and group identity");
        group = Proxy<dc.String>(5);
        Check(Guard() && groups == count + 1, "new group at old address revalidated");
        count = groups;
        body = Proxy<HSprite>(1);
        Check(Guard() && groups == count + 1, "new sprite at old address revalidated");
        count = groups;
        King.RemoteSkinId = "skin2";
        Guard();
        King.RemoteHeadSkinId = "head2";
        Guard();
        Check(groups == count + 2, "body and head skin changes revalidate");
        malformed = true;
        name = "  ";
        group = Proxy<dc.String>(5);
        Check(!Guard() && !Guard(), "whitespace group fails closed on every attempt");
        name = "idle";
        Check(Guard(), "invalid group was not cached");
        failRead = true;
        Check(!Guard(), "failed native read invalidates successful validation");
        failRead = false;
        count = groups;
        Check(Guard() && groups > count, "same group revalidated after failed read");
        malformed = false;
        count = groups;
        Check(ModEntry.EnsureGhostKingRenderSafe(King, "transition", true) && Guard() && groups == count + 2,
            "transition checks on detach and reveal");

        var resolve = AccessTools.Method(typeof(GhostKing), "ResolveHeadSkeleton").CreateDelegate<Func<ArrayBytes_Int?>>(King);
        King.animationTracks = Proxy<StringMap>(11);
        Check(ReferenceEquals(resolve(), bone) && ReferenceEquals(resolve(), bone) && lookups == 2, "X and Y share a headBone lookup");
        count = lookups;
        King.animationTracks = Wrap<StringMap>(King.animationTracks.HashlinkObj);
        group = Wrap<dc.String>(group.HashlinkObj);
        Check(ReferenceEquals(resolve(), bone) && lookups == count, "skeleton and group aliases hit");
        bone = Proxy<ArrayBytes_Int>(12);
        group = Proxy<dc.String>(5);
        Check(ReferenceEquals(resolve(), bone), "new group same address misses headBone");
        bone = Proxy<ArrayBytes_Int>(13);
        King.animationTracks = Proxy<StringMap>(11);
        Check(ReferenceEquals(resolve(), bone), "new skeleton same address misses headBone");
        group = Proxy<dc.String>(14);
        bone = null;
        Check(resolve() == null, "missing bone falls back");
        bone = Proxy<ArrayBytes_Int>(15);
        Check(ReferenceEquals(resolve(), bone), "missing bone retried");

        var invalidate = typeof(GhostKing).GetMethod("InvalidateRenderCaches", AccessTools.all);
        foreach (var method in new[] { "initGfx", "ApplyRemoteSkin", "disposeGfx" })
        {
            Check(Calls(king, method).Any(m => m.Name == "InvalidateRenderCaches"), method + " invalidates render caches");
            Guard(); resolve();
            int old = groups;
            count = lookups;
            invalidate?.Invoke(King, null);
            Check(Guard() && ReferenceEquals(resolve(), bone) && groups == old + 1 && lookups == count + 2,
                method + " invalidation forces validation and track lookup");
        }
    }

    // C53. The camera poll once read comma, period, Delete and two pad bindings every frame and moved a living player's view.
    static int inputReads;
    static bool ReadInput() { inputReads++; return false; }
    static readonly dc._Main MainClass = Blank<dc._Main>();
    static readonly dc.Main MainInstance = Blank<dc.Main>();
    static bool MainProxy(ref dc._Main __result) { __result = MainClass; return ReadInput(); }
    static bool Current(ref dc.Main __result) { __result = MainInstance; return false; }
    static readonly dc.Options options = Proxy<dc.Options>(21);
    static bool Options(ref dc.Options __result) { __result = options; return false; }
    static void Camera()
    {
        var entry = typeof(ModEntry);
        foreach (var method in new[] { "MaintainAutomaticDownedSpectate", "EnsureSpectatedRemoteCameraStillValid", "MaintainLocalCameraRefollow" })
            Patch(entry, method, nameof(Skip));
        Patch(typeof(dc.hxd.Key), "get_Class", nameof(ReadInput));
        Patch(typeof(dc.hxd.Window), "get_Class", nameof(ReadInput));
        Patch(typeof(Hero), "get_controller", nameof(ReadInput));
        Patch(typeof(dc.Main), "get_Class", nameof(MainProxy));
        Patch(typeof(dc._Main), "get_ME", nameof(Current));
        Patch(typeof(dc.Main), "get_options", nameof(Options));
        AccessTools.Field(entry, "_netRole").SetValue(Entry, NetRole.Client);
        var poll = AccessTools.Method(entry, "ProcessCameraSpectateInput").CreateDelegate<Action>(Entry);
        for (int i = 0; i < 3; i++)
            try { poll(); } catch (NullReferenceException) { }
        Check(inputReads == 0, "the camera poll reads no key, pad button or binding");
    }
    static double x, y;
    static int writes, measures, width = 40, dir = 1;
    static bool calculated = true;
    static Obj? parent;
    static bool labels;
    static double spriteScale = 1, labelScale = 1;
    static readonly Dictionary<object, Obj?> Parents = new(ReferenceEqualityComparer.Instance);
    static bool Parent(Obj __instance, ref Obj? __result)
    {
        __result = Parents.TryGetValue(__instance, out var own) ? own : parent ?? body;
        return false;
    }
    static bool ScaleX(Obj __instance, ref double __result)
    { __result = __instance is HSprite ? spriteScale : labelScale; return false; }
    static bool SetScaleX(double __0) { labelScale = __0; return false; }
    static bool GetX(ref double __result) { __result = x; return false; }
    static bool GetY(ref double __result) { __result = y; return false; }
    static bool SetX(double __0) { x = __0; return false; }
    static bool SetY(double __0) { y = __0; return false; }
    static bool Scale(ref double __result) { __result = 1; return false; }
    static bool Alpha(ref double __result) { __result = NameplateRules.DefaultAlpha; return false; }
    static bool Dirty(bool __0) { if (__0) writes++; return false; }
    static bool Width(ref int __result) { __result = width; return false; }
    static bool Height(ref int __result) { __result = 10; return false; }
    static bool Done(ref bool __result) { __result = calculated; return false; }
    static bool Max(ref double __result) { __result = -1; return false; }
    static bool Direction(ref int __result) { __result = dir; return false; }
    static void Label()
    {
        Patch(typeof(dc.Entity), "get_dir", nameof(Direction));
        Patch(typeof(Obj), "get_parent", nameof(Parent));
        Patch(typeof(Obj), "get_x", nameof(GetX));
        Patch(typeof(Obj), "get_y", nameof(GetY));
        Patch(typeof(Obj), "set_x", nameof(SetX));
        Patch(typeof(Obj), "set_y", nameof(SetY));
        Patch(typeof(Obj), "get_scaleX", nameof(ScaleX));
        Patch(typeof(Obj), "get_scaleY", nameof(Scale));
        Patch(typeof(Obj), "get_alpha", nameof(Alpha));
        Patch(typeof(Obj), "set_posChanged", nameof(Dirty));
        Patch(typeof(dc.h2d.Text), "get_calcDone", nameof(Done));
        Patch(typeof(dc.h2d.Text), "get_calcWidth", nameof(Width));
        Patch(typeof(dc.h2d.Text), "get_calcHeight", nameof(Height));
        Patch(typeof(dc.h2d.Text), "get_calcXMin", nameof(Skip));
        Patch(typeof(dc.h2d.Text), "get_realMaxWidth", nameof(Max));
        var label = Proxy<dc.ui.Text>(16);
        var state = new GhostHero.LabelState(label, "team");
        AccessTools.Field(typeof(NameplatePatch), "_textWidth").SetValue(null,
            (Func<dc.h2d.Text,int>)(_ => { measures++; return width; }));
        AccessTools.Field(typeof(NameplatePatch), "_textHeight").SetValue(null,
            (Func<dc.h2d.Text,int>)(_ => { measures++; return 10; }));
        var place = AccessTools.Method(typeof(NameplatePatch), "Apply")
            .CreateDelegate<Action<dc.Entity,dc.ui.Text,GhostHero.LabelState>>();
        place(King, label, state);
        Check(x == -20 && y == -70 && writes == 1, "initial placement");
        int count = measures;
        place(King, label, state);
        Check(measures == count && writes == 1, "unchanged placement skips measure and posChanged");
        count = writes;
        x = 1;
        place(King, label, state);
        Check(x == -20 && writes == count + 1, "external displacement repaired");
        dir = -1;
        labelScale = -1;
        place(King, label, state);
        Check(x == 20 && writes == count + 2, "facing mirrors placement");
        dir = 1; // presence sets the next dir before the sprite has turned
        x = 0;
        place(King, label, state);
        Check(x == 20, "placement follows the mirrored text, not the next dir");
        dir = -1;
        calculated = false;
        width = 60;
        count = measures;
        place(King, label, state);
        Check(measures > count && x == 30 && !state.NeedsPlacement, "invalidated glyphs remeasured");
        parent = Proxy<HSprite>(1);
        x = 5;
        count = writes;
        place(King, label, state);
        Check(x == 5 && writes == count, "different parent at same address keeps native placement");
    }

    static T At<T>(object? o, string field) => (T)AccessTools.Field(o as Type ?? o!.GetType(), field).GetValue(o is Type ? null : o)!;
    static void Put(object o, string field, object? value) => AccessTools.Field(o.GetType(), field).SetValue(o, value);
    static readonly dc._Assets AssetsClass = Blank<dc._Assets>();
    static readonly dc.ui._Text TextClass = Blank<dc.ui._Text>();
    static readonly List<dc.ui.Text> Made = new();
    static int outfits, renamed;
    static bool ReadAssets(ref dc._Assets __result) { __result = AssetsClass; return false; }
    static bool ReadText(ref dc.ui._Text __result) { __result = TextClass; return false; }
    static bool Colours(ref StringMap __result) { __result = Tracks; return false; }
    static bool Maker(ref HlFunc<dc.ui.Text,dc.String,int?,bool?,Obj> __result)
    {
        __result = (_, _, _, under) =>
        {
            var text = Proxy<dc.ui.Text>(200 + Made.Count);
            Parents[text] = under;
            Made.Add(text);
            return text;
        };
        return false;
    }
    static bool Detach(Obj __instance) { Parents[__instance] = null; return false; }
    static bool Rename() { renamed++; return false; }
    static int skins;
    static bool SendSkin() { skins++; return false; }
    // ApplyRemoteSkin is real. Only the native teardown and construction of the sprite are replaced.
    static bool DropSprite() { body = null!; return false; }
    static bool NewSprite()
    {
        body = Proxy<HSprite>(100 + ++outfits);
        group = Proxy<dc.String>(120 + outfits);
        name = "idle";
        return false;
    }
    // Presence and head rebuilds are real. Only the native parts of a head are replaced.
    static Game? live;
    static dc.GameCinematic? scene;
    static Action? present;
    static readonly dc.User User = Blank<dc.User>();
    static readonly List<(Kinghead Head, Obj Root)> Heads = new();
    static readonly List<Kinghead> Dropped = new();
    static bool ReadGame(ref Game? __result) { __result = live; return false; }
    static bool ReadCine(ref dc.GameCinematic? __result) { __result = scene; return false; }
    static bool ReadHero(ref Hero __result) { __result = Hero; return false; }
    static bool ReadUser(ref dc.User __result) { __result = User; return false; }
    static bool NoScene(ref bool __result) { __result = scene == null; return false; }
    static bool Present() { present?.Invoke(); return false; }
    static bool Attach(Obj __instance, Obj __0) { GC.SuppressFinalize(__instance); Parents[__instance] = __0; return false; }
    static bool Bare(object __instance) { GC.SuppressFinalize(__instance); return false; }
    static bool BuildHead(Kinghead __instance, Obj __1) { Heads.Add((__instance, __1)); return false; }
    static bool DropHead(HeroHead __instance) { Dropped.Add((Kinghead)__instance); return false; }
    static void Declared(Type type, string method, string prefix)
    {
        for (; ; type = type.BaseType!)
            if (AccessTools.GetDeclaredMethods(type).Find(m => m.Name == method && m.ReturnType != typeof(object)) is { } found)
            {
                Hooks.Patch(found, new HarmonyMethod(typeof(RenderDietChecks), prefix));
                return;
            }
    }
    static void Outfit()
    {
        labels = true;
        live = Blank<Game>();
        Declared(typeof(Level), "get_game", nameof(ReadGame));
        Declared(typeof(Game), "get_curCine", nameof(ReadCine));
        Declared(typeof(Game), "get_hero", nameof(ReadHero));
        Declared(typeof(Game), "get_ftime", nameof(Skip));
        Declared(typeof(dc.Main), "get_user", nameof(ReadUser));
        Patch(typeof(ModEntry), "IsHeroRuntimeReadyForCoop", nameof(NoScene));
        Patch(typeof(ModEntry), "ReceiveGhostCoords", nameof(Present));
        Hooks.Patch(AccessTools.Constructor(typeof(Obj), new[] { typeof(Obj) }), new HarmonyMethod(typeof(RenderDietChecks), nameof(Attach)));
        Hooks.Patch(AccessTools.Constructor(typeof(Kinghead), new[] { typeof(Hero), typeof(GhostKing), typeof(Level) }),
            new HarmonyMethod(typeof(RenderDietChecks), nameof(Bare)));
        Declared(typeof(Kinghead), "init", nameof(BuildHead));
        Declared(typeof(Kinghead), "updateHeadFx", nameof(Skip));
        Declared(typeof(Kinghead), "dispose", nameof(DropHead));
        Declared(typeof(HeroHead), "get_customBackSpr", nameof(Skip));
        Patch(typeof(dc.Assets), "get_Class", nameof(ReadAssets));
        Patch(typeof(dc._Assets), "get_makeText", nameof(Maker));
        Patch(typeof(dc.ui.Text), "get_Class", nameof(ReadText));
        Patch(typeof(dc.ui._Text), "get_COLORS", nameof(Colours));
        Patch(typeof(GhostHero), "GetNicknameScale", nameof(Scale));
        Patch(typeof(dc.ui.Text), "get_customScale", nameof(Scale));
        Patch(typeof(dc.Main), "get_pixelScale", nameof(Scale));
        Patch(typeof(Obj), "set_scaleX", nameof(SetScaleX));
        Patch(typeof(Obj), "remove", nameof(Detach));
        foreach (var method in new[] { "set_customScale", "onResize", "get_customFont", "get_highResFont" })
            Patch(typeof(dc.ui.Text), method, nameof(Skip));
        foreach (var method in new[] { "get_font", "get_text" })
            Patch(typeof(dc.h2d.Text), method, nameof(Skip));
        Patch(typeof(Obj), "set_alpha", nameof(Skip));
        Patch(typeof(dc.Options), "get_font", nameof(Skip));
        Hooks.Patch(AccessTools.GetDeclaredMethods(typeof(dc.h2d.Text)).Single(m => m.Name == "set_textColor" && m.ReturnType == typeof(void)),
            new HarmonyMethod(typeof(RenderDietChecks), nameof(Skip)));
        Patch(typeof(dc.ui.Text), "set_text", nameof(Rename));
        Patch(typeof(GhostKing), "disposeGfx", nameof(DropSprite));
        Patch(typeof(GhostKing), "initGfx", nameof(NewSprite));
        Patch(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.Connection.ConnectionUI), "NotifyConnectionsChanged", nameof(Skip));

        var ghost = Blank<GhostHero>();
        Put(ghost, "_labels", new Dictionary<dc.Entity,GhostHero.LabelState>(ReferenceEqualityComparer.Instance));
        Put(ghost, "_staleLabels", new List<dc.Entity>());
        var net = Blank<NetNode>();
        long now = System.Diagnostics.Stopwatch.Frequency;
        Put(net, "_role", NetRole.Client);
        Put(net, "ID", 2);
        Put(net, "_sync", new object());
        Put(net, "_remotes", Activator.CreateInstance(AccessTools.Field(typeof(NetNode), "_remotes").FieldType));
        net.MotionClock = () => now;
        var state = AccessTools.Method(typeof(NetNode), "GetOrCreateRemoteLocked").Invoke(net, new object[] { 1 })!;
        Put(state, "HasRemote", true);
        Put(state, "HasDisplayPosition", true);
        Dictionary<dc.Entity,GhostHero.LabelState> Labels() => At<Dictionary<dc.Entity,GhostHero.LabelState>>(ghost, "_labels");
        GhostHero.LabelState Label() => Labels()[King];
        string? Loop()
        {
            net.TryConsumeRemoteSnapshot(out var frames);
            try { if (frames[0].HasAnim) net.AckAnimation(1); return frames[0].Anim; }
            finally { NetNode.ReleaseConsumedList(frames); }
        }

        ModEntry._net = net;
        ModEntry._ghost = ghost;
        AccessTools.Property(typeof(ModEntry), "Instance").SetValue(null, Entry);
        ModEntry.clients[0] = King;
        ModEntry.clientIds[0] = 1;
        ModEntry.clientSkins[0] = King.RemoteSkinId = "Old";
        ModEntry.clientHeadSkins[0] = King.RemoteHeadSkinId = "Flame";
        ModEntry.clientLabels[0] = "Ann";
        body = Proxy<HSprite>(100);
        var first = Blank<Kinghead>();
        ModEntry.clientHeads[0] = first;
        King.head = first;
        var pending = At<bool[]>(typeof(ModEntry), "pendingClientHeadRecreate");
        string? shown = null;
        present = () => shown = Loop();
        // The pump that applies SKIN runs before presence in every frame.
        string? Frame()
        {
            shown = null;
            Entry.PresentRemotePresence();
            return shown;
        }
        // Everything the partner wears hangs under the sprite that is drawn now.
        bool Dressed(int built, string label) =>
            Heads.Count == built && ReferenceEquals(ModEntry.clientHeads[0], built == 0 ? first : Heads[^1].Head) &&
            ReferenceEquals(King.head, ModEntry.clientHeads[0]) && Dropped.Count == built &&
            (built == 0 || ReferenceEquals(Parents[Heads[^1].Root], body)) && !pending[0] &&
            Made.Count == built + 1 && ReferenceEquals(Label().Label, Made[^1]) && ReferenceEquals(Parents[Made[^1]], body) &&
            Label().TextValue == label;
        ghost.SetLabel(King, "Ann");
        ghost.SetLabel(King, "Ann");
        Check(Made.Count == 1 && ReferenceEquals(Parents[Made[0]], body), "one label under the live sprite");
        net.HandleLine("ANIM|1|run|3|1", 1, out _);
        Check(Frame() == "run" && Frame() == null && Dressed(0, "Ann"), "loop shown before the change");

        // SKIN alone. The sender omits a head id that did not change.
        var old = body;
        ModEntry.SetClientSkin(1, "New");
        var loop = Frame();
        Check(outfits == 1 && !ReferenceEquals(old, body), "outfit change swaps the sprite in the same frame");
        Check(Heads.Count == 1 && ReferenceEquals(Dropped.SingleOrDefault(), first) && ReferenceEquals(Parents[Heads[0].Root], body) &&
            ReferenceEquals(ModEntry.clientHeads[0], Heads[0].Head) && !pending[0], "head moves to the new sprite with the same head id");
        Check(Made.Count == 2 && ReferenceEquals(Parents[Made[1]], body) && Parents[Made[0]] == null &&
            ReferenceEquals(Label().Label, Made[1]) && Label().TextValue == "Ann", "nickname moves to the new sprite");
        Check(loop == "run" && Frame() == null, "body loop offered once to the new sprite");
        old = body;
        ModEntry.SetClientSkin(1, "New");
        ModEntry.SetClientSkin(1, " New ");
        Check(Frame() == null && outfits == 1 && ReferenceEquals(old, body) && Dressed(1, "Ann"), "same outfit rebuilds nothing");
        ghost.SetLabel(King, "Ann [KO]");
        Check(Made.Count == 2 && renamed == 1, "text change keeps the label");

        // Heads cannot be rebuilt during a local scene. The old outfit stays complete until it ends.
        scene = Blank<dc.GameCinematic>();
        ModEntry.SetClientSkin(1, "Third");
        Frame();
        Frame();
        Check(outfits == 1 && ReferenceEquals(old, body) && Dressed(1, "Ann [KO]") && ModEntry.clientSkins[0] == "Third",
            "outfit change in a scene keeps the whole old outfit");
        scene = null;
        loop = Frame();
        Check(outfits == 2 && !ReferenceEquals(old, body) && Dressed(2, "Ann") && loop == "run",
            "whole new outfit on the first frame after the scene");
        old = body;
        Check(Frame() == null && outfits == 2 && Dressed(2, "Ann"), "waiting outfit is applied once");
        scene = Blank<dc.GameCinematic>();
        ModEntry.SetClientSkin(1, "Fourth");
        Frame();
        ModEntry.SetClientSkin(1, "Third");
        scene = null;
        Check(Frame() == null && outfits == 2 && ReferenceEquals(old, body) && Dressed(2, "Ann"), "outfit tried on and off in a scene rebuilds nothing");
        scene = Blank<dc.GameCinematic>();
        ModEntry.SetClientSkin(1, "Fifth");
        ModEntry.clients[0] = null!; // the shell went away during the scene
        scene = null;
        Check(Frame() == null && outfits == 2, "waiting outfit without a shell is left to the next shell");
        ModEntry.clients[0] = King;
        Check(Frame() == null && outfits == 2 && Dressed(2, "Ann"), "waiting outfit does not outlive its shell");

        // Presence writes dir after the native sprite update. Only the next frame turns the sprite.
        var layout = Label();
        dir = 1;
        spriteScale = labelScale = 1;
        ghost.UpdateLabels();
        double right = x;
        dir = -1;
        ghost.UpdateLabels();
        Check(right < 0 && labelScale == 1 && x == right, "nickname stays readable on the frame of a turn");
        spriteScale = -1;
        ghost.UpdateLabels();
        Check(labelScale == -1 && x == -right, "nickname turns with the sprite");
        calculated = true;
        labelScale = 7;
        x = 3;
        layout.RememberLayout(body.HashlinkPointer, body.HashlinkPointer, true, 1, 1, IntPtr.Zero);
        layout.RememberPlacement();
        ghost.UpdateLabels();
        Check(labelScale == 7 && x == 3, "stable layout is not written again");

        // The local player's own outfit. Hero.applySkin (pinned hlboot.dat #1966) always runs disposeGfx and initGfx.
        Patch(typeof(NetNode), "get_IsAlive", nameof(Yes));
        Patch(typeof(NetNode), "SendHeroSkin", nameof(SendSkin));
        Patch(typeof(Hero), "getSkinInfo", nameof(Skip));
        Declared(typeof(dc.User), "get_heroSkin", nameof(Skip));
        Patch(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.Connection._ConnectionUI), "RememberLocalHeroSkin", nameof(Skip));
        Patch(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.Connection._ConnectionUI), "RememberLocalHeroSkinFromUser", nameof(Skip));
        var hook = AccessTools.Method(typeof(ModEntry), "Hook_Hero_applySkin");
        int changes = 0;
        void Wear(Hero hero) => hook.Invoke(Entry, new object?[] { (Hook_Hero.orig_applySkin)((_, _) => body = Proxy<HSprite>(180 + ++changes)), hero, null });
        ModEntry.me = Hero;
        Put(Entry, "_netRole", NetRole.Client);
        Put(Entry, "_ghostOwnerHero", Hero);
        ghost.SetLabel(Hero, LobbySession.Username); // as both bootstraps do
        var own = Made[^1];
        int made = Made.Count;
        foreach (string outfit in new[] { "new outfit", "the same outfit again" })
        {
            Wear(Hero);
            Check(Made.Count == ++made && ReferenceEquals(Parents[Made[^1]], body) && !ReferenceEquals(Made[^1], own) &&
                Labels()[Hero].TextValue == (LobbySession.Username ?? "Guest"), $"own nickname moves to the new sprite, {outfit}: made={Made.Count}/{made}");
            own = Made[^1];
        }
        Check(skins == 1, "outfit is sent once: " + skins);
        Wear(Blank<Hero>());
        Put(Entry, "_ghostOwnerHero", null);
        Wear(Hero);
        Put(Entry, "_netRole", NetRole.None);
        Wear(Hero);
        Check(Made.Count == made, "no label for another hero, before the bootstrap or offline");
        ModEntry.me = null!;

        labels = false;
        live = null;
        ModEntry._net = null;
        ModEntry._ghost = null!;
        ModEntry.clients[0] = null!;
        ModEntry.clientHeads[0] = null;
        King.head = null;
        spriteScale = labelScale = dir = 1;
        AccessTools.Property(typeof(ModEntry), "Instance").SetValue(null, null);
    }

    static readonly Action Refresh = AccessTools.Method(typeof(CoopSyncFixes), "RefreshPlayerColors").CreateDelegate<Action>();
    static readonly _Game GameClass = Blank<_Game>();
    static bool ReadGameClass(ref _Game __result) { __result = GameClass; return false; }
    static void Tint()
    {
        Patch(typeof(Game), "get_Class", nameof(ReadGameClass));
        Patch(typeof(_Game), "get_ME", nameof(ReadGame)); // null: local sprite temporarily unavailable
        ModEntry._net = null;
        Refresh();
        var empty = CoopSyncFixes.BodyTints;
        Refresh();
        Check(empty.Count == 0 && ReferenceEquals(empty, CoopSyncFixes.BodyTints), "shared empty snapshot offline");
        var net = ModEntry._net = Blank<NetNode>();
        AccessTools.Field(typeof(NetNode), "_useSteamTransport").SetValue(net, true);
        var cancel = new System.Threading.CancellationTokenSource();
        AccessTools.Field(typeof(NetNode), "_cts").SetValue(net, cancel);
        ModEntry.clients[0] = King;
        ModEntry.clientIds[0] = 2;
        Refresh();
        var previous = CoopSyncFixes.BodyTints;
        Check(previous.Count == 1 && previous.GetValueOrDefault(1) == 2, "active partner tint");
        ModEntry.clients[0] = null!;
        ModEntry.clients[1] = King;
        ModEntry.clientIds[1] = 2;
        Refresh();
        Check(ReferenceEquals(previous, CoopSyncFixes.BodyTints), "same set in another slot retains instance");
        ModEntry.clientIds[1] = 3;
        Refresh();
        var changed = CoopSyncFixes.BodyTints;
        Check(!ReferenceEquals(previous, changed) && changed.GetValueOrDefault(1) == 3 && previous[1] == 2, "new id replaces, never mutates snapshot");
        ModEntry.clients[0] = King;
        Refresh();
        Check(ReferenceEquals(changed, CoopSyncFixes.BodyTints), "duplicate pointer preserves last slot's colour");
        ModEntry.clients[0] = null!;
        body = Proxy<HSprite>(17);
        Refresh();
        Check(CoopSyncFixes.BodyTints.GetValueOrDefault(17) == 3 && !CoopSyncFixes.BodyTints.ContainsKey(1), "changed sprite drops old tint");
        cancel.Cancel();
        Refresh();
        Check(ReferenceEquals(empty, CoopSyncFixes.BodyTints) && empty.Count == 0, "ended session releases tints");
        ModEntry._net = null;
        ModEntry.clients[1] = null!;
    }

    static Func<Level?,string?> read = l => l?.map?.id?.ToString();
    static void Levels(ModuleDefinition module, TypeDefinition entry)
    {
        var cache = typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.Tools.LevelIdCache");
        if (cache != null)
            read = AccessTools.Method(cache, "Get").CreateDelegate<Func<Level?,string?>>();
        Check(Calls(entry, "SendHeroCoords").Any(m => m.DeclaringType.Name == "LevelIdCache") &&
              Calls(entry, "SendHeroCoords").Any(m => m.Name == "GetCurrentLevelId"), "TickSend uses cache with original fallback");
        ids = 0;
        var raw = read(level);
        Check(raw == levelText && ReferenceEquals(raw, read(level)) && ids == 1, "level hit preserves whitespace and reference");
        map = Wrap<LevelMap>(map!.HashlinkObj);
        level = Wrap<Level>(level.HashlinkObj);
        Check(ReferenceEquals(raw, read(level)), "level and map aliases hit");
        levelText = "PrisonStart";
        level = Proxy<Level>(8);
        Check(read(level) == levelText && raw?.Trim() == levelText && raw != levelText, "level transition preserves raw and trimmed comparisons");
        map = Proxy<LevelMap>(7);
        levelText = "T_PrisonStart";
        Check(read(level) == levelText && read(level) != raw?.Trim(), "sub-level map replacement at recycled address");
        map = null;
        Check(read(null) == null && read(level) == null, "null level/map still allow fallback");
        map = Proxy<LevelMap>(18);
        id = null;
        Check(read(level) == null, "missing id allows fallback");
        id = Proxy<dc.String>(19);
        Check(read(level) == levelText, "uninitialized id retried");
        var presence = (typeof(ModEntry).GetMethod("GetPresenceLevelId", AccessTools.all) ??
            AccessTools.Method(typeof(ModEntry), "GetCurrentLevelId")).CreateDelegate<Func<string>>(Entry);
        Entry.levelId = " fallback ";
        map = Proxy<LevelMap>(24);
        levelText = "  T_Door  ";
        Check(presence() == "T_Door" && read(level) == levelText, "presence trims, pose preserves raw sub-level id");
        map = Proxy<LevelMap>(25);
        levelText = "  ";
        Check(presence() == "fallback" && read(level) == levelText, "blank live id falls back only in presence");
        var dispose = Calls(module.GetType(typeof(MS).FullName), "Hook_Level_onDispose");
        int clear = Array.FindIndex(dispose, m => m.DeclaringType.Name == "LevelIdCache" && m.Name == "Clear");
        Check(clear >= 0 && clear < Array.FindIndex(dispose, m => m.Name == "Invoke"), "dispose clears before original");
        int count = ids;
        cache?.GetMethod("Clear", AccessTools.all)?.Invoke(null, null);
        Check(read(level) == levelText && ids == count + 1 && cache != null, "first read after clear misses");
        var noKey = Proxy<Level>(0);
        count = ids;
        read(noKey);
        read(noKey);
        Check(ids == count + 2, "zero address bypasses cache");
    }

    static MethodReference[] Calls(TypeDefinition type, string name) =>
        type.Methods.Single(m => m.Name == name).Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
    static void Cadence(TypeDefinition entry)
    {
        var due = AccessTools.Method(typeof(ModEntry), "ShouldUpdateGhostHead").CreateDelegate<Func<int,GhostKing,long,bool>>();
        var dirty = (bool[])AccessTools.Field(typeof(ModEntry), "clientHeadDirty").GetValue(null)!;
        var next = (long[])AccessTools.Field(typeof(ModEntry), "clientNextHeadFxTick").GetValue(null)!;
        next[0] = 200;
        Check(!due(0, King, 10) && due(0, King, 200), "offscreen waits until due");
        dirty[0] = true;
        Check(due(0, King, 11), "dirty forces update offscreen");
        dirty[0] = false;
        visible = true;
        Check(due(0, King, 12), "reveal forces update");
        var motion = entry.Methods.Single(m => m.Name == "ReceiveGhostCoords").Body.Instructions;
        Check(!motion.Any(i => i.Operand is FieldReference f && (f.Name == "rLastX" || f.Name == "rLastY") &&
              i.Next?.Next?.OpCode == Mono.Cecil.Cil.OpCodes.Ldelem_R8), "movement alone no longer forces dormant head");
        Check(Calls(entry, "OnFrameUpdate")[0].FullName.Contains("ModuleHost::Frame"), "module frame first");
    }

    // Same 96 unrelated plays, a stable body guard, a level read and an offline
    // colour refresh. Use the same non-interned conversion stub in both arms.
    static void Allocation()
    {
        const int frames = 1000;
        long Cost(bool old)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < frames; i++)
            {
                for (int n = 0; n < 96; n++)
                {
                    if (old) { Original(MobManager, Play, null, null); GC.KeepAlive(Play.ToString()); }
                    else Animate(MobManager);
                }
                if (old)
                {
                    GC.KeepAlive(group.ToString());
                    GC.KeepAlive(group.ToString());
                    GC.KeepAlive(level.map?.id?.ToString());
                    GC.KeepAlive(new Dictionary<IntPtr,int>());
                }
                else { Guard(); read(level); Refresh(); }
            }
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        Cost(true); Cost(false);
        long baseline = Cost(true), actual = Cost(false);
        Console.WriteLine($"MODELED frames={frames} plays=96 baseline={baseline} candidate={actual} bytes");
        Check(actual < baseline, "modeled frame allocation lower");
    }
    public static void Run()
    {
        using var module = ModuleDefinition.ReadModule(typeof(ModEntry).Assembly.Location);
        var entry = module.GetType(typeof(ModEntry).FullName);
        Install();
        Animation();
        Skin(module.GetType(typeof(GhostKing).FullName));
        Label();
        Tint();
        Levels(module, entry);
        Cadence(entry);
        Camera();
        Outfit();
        Allocation();
        Console.WriteLine($"RENDER-DIET checks={checks} passed={checks-failures} failed={failures}");
        if (failures != 0) throw new Exception("render diet regression");
    }
}
