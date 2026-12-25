using dc.en;
using dc.pr;
using ModCore.Utilities;
using Serilog;
using dc;
using HaxeProxy.Runtime;
using dc.shader;
using dc.hl.types;
using Hashlink.Virtuals;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
namespace DeadCellsMultiplayerMod
{
    public class GhostHero
    {
        internal sealed class LabelState
        {
            public dc.ui.Text Label { get; }
            public string TextValue { get; set; }
            public int TextLength { get; set; }

            private IntPtr _sprite, _parent, _font, _text, _fontChoice;
            private bool _highRes;
            private double _scale, _pixels, _scaleX, _scaleY, _x, _y, _alpha, _maxWidth;
            private int _displayMode, _fullscreen, _width, _height, _left;
            private bool _facingLeft;
            internal bool LayoutValid, NeedsPlacement;

            internal bool LayoutCurrent(IntPtr sprite, IntPtr parent, bool left, double scale, double pixels, IntPtr fontChoice)
            {
                var t = Label;
                return LayoutValid && _sprite == sprite && _parent == parent && _facingLeft == left &&
                    _displayMode == _cachedDisplayMode && _fullscreen == _cachedFullScreenMode &&
                    _pixels == pixels && _scale == scale && t.customScale == scale &&
                    _scaleX == t.scaleX && _scaleY == t.scaleY && _x == t.x && _y == t.y && _alpha == t.alpha &&
                    _highRes == t.highResFont && _fontChoice == fontChoice &&
                    _font == (t.font?.HashlinkPointer ?? IntPtr.Zero) && _text == (t.text?.HashlinkPointer ?? IntPtr.Zero) &&
                    t.calcDone && _maxWidth == t.realMaxWidth && _width == t.calcWidth &&
                    _height == t.calcHeight && _left == t.calcXMin;
            }

            internal void RememberLayout(IntPtr sprite, IntPtr parent, bool left, double scale, double pixels, IntPtr fontChoice)
            {
                _sprite = sprite;
                _parent = parent;
                _facingLeft = left;
                _displayMode = _cachedDisplayMode;
                _fullscreen = _cachedFullScreenMode;
                _pixels = pixels;
                _scale = scale;
                _scaleX = Label.scaleX;
                _scaleY = Label.scaleY;
                _highRes = Label.highResFont;
                _fontChoice = fontChoice;
                _font = Label.font?.HashlinkPointer ?? IntPtr.Zero;
                _text = Label.text?.HashlinkPointer ?? IntPtr.Zero;
                RememberPlacement();
                NeedsPlacement = true;
            }

            // The optional nameplate postfix can change both the output and the glyph metrics.
            internal void RememberPlacement()
            {
                _x = Label.x;
                _y = Label.y;
                _alpha = Label.alpha;
                _maxWidth = Label.realMaxWidth;
                _width = Label.calcWidth;
                _height = Label.calcHeight;
                _left = Label.calcXMin;
                NeedsPlacement = false;
                LayoutValid = true;
            }

            public LabelState(dc.ui.Text label, string textValue)
            {
                Label = label;
                TextValue = textValue;
                TextLength = textValue.Length;
            }
        }

        private const double NickScaleWindowed = 0.8;
        private const double NickScaleFullscreen = 0.5;
        private const int WindowedDisplayMode = 0;
        private const int FullscreenDisplayMode = 1;
        private const int BorderlessDisplayMode = 2;

        private readonly Hero _me;
        private static ILogger? _log;
        private readonly Dictionary<Entity, LabelState> _labels = new();
        private readonly List<Entity> _staleLabels = new();
        private static int _cachedDisplayMode = int.MinValue;
        private static int _cachedFullScreenMode = int.MinValue;
        private static double _cachedNicknameScale = NickScaleWindowed;

        private const double RestartFrameIndex = 0;

        public int PlayerId { get; }

        public GhostKing king = null!;
        public KingHead.Kinghead kinghead = null!;


        public GhostHero(
        int playerId,
        dc.pr.Game game,
        Hero me,
        ILogger logger,
        ModEntry entry)
        {
            PlayerId = playerId;
            _ = game;
            _ = entry;
            _me = me;
            _log = logger;
        }


        // These optional proxy operations are bound once, only on the experimental path.
        // On the pinned VM disableAllPhysics also changes collisionMode. Keep the shell's
        // mode, team and targeting intact, and restore the actual pre-pose values on exit.
        internal sealed class PosedBody
        {
            private delegate void DisablePhysics(Entity body, ref bool touch);
            private static readonly DisablePhysics? Disable = typeof(Entity)
                .GetMethod("disableAllPhysics", new[] { typeof(bool).MakeByRefType() })?.CreateDelegate<DisablePhysics>();
            private static readonly System.Reflection.PropertyInfo? Weight = typeof(Entity).GetProperty("baseWeight");
            private static readonly System.Reflection.PropertyInfo? Touch = typeof(Entity).GetProperty("hasEntityTouchChecks");
            private static readonly System.Reflection.PropertyInfo? Repel = typeof(Entity).GetProperty("hasRepelling");
            private static readonly System.Reflection.PropertyInfo? Mode = typeof(Entity).GetProperty("collisionMode");

            internal readonly GhostKing Shell;
            private readonly bool _touch, _repel, _gravity;
            private readonly double _weight;

            private PosedBody(GhostKing shell)
            {
                Shell = shell;
                _touch = (bool)Touch!.GetValue(shell)!;
                _repel = (bool)Repel!.GetValue(shell)!;
                _gravity = shell.hasGravity;
                _weight = (double)Weight!.GetValue(shell)!;
            }

            internal static bool CanDisable => Disable != null;

            internal static void DisableMotion(GhostKing body)
            {
                bool touch = false;
                Disable!(body, ref touch);
                body.hasRepelling = false;
                body.hasEntityTouchChecks = false;
            }

            internal static PosedBody? Begin(GhostKing shell)
            {
                if (Disable == null || Weight?.CanWrite != true || Touch == null || Repel == null || Mode == null)
                    return null;
                var before = new PosedBody(shell);
                var mode = Mode.GetValue(shell);
                try
                {
                    DisableMotion(shell);
                    Mode.SetValue(shell, mode);
                    return before;
                }
                catch
                {
                    Mode.SetValue(shell, mode);
                    before.Restore();
                    throw;
                }
            }

            internal void Restore()
            {
                if (Shell.destroyed || Shell._level == null || Shell._level.destroyed) return;
                Weight!.SetValue(Shell, _weight);
                Shell.hasGravity = _gravity;
                Shell.hasRepelling = _repel;
                Shell.hasEntityTouchChecks = _touch;
            }
        }

        public GhostKing CreateGhostKing(Level level, string? label = null)
        {

            king = new GhostKing(level, (int)-1000, (int)-1000);
            king.init();
            king.set_level(level);
            king.set_team(level.teamHero);
            king._targetable = true;
            king.hasWineGlass = false;
            king.lifeBarAbove = true;
            king.initLife(100, 100);
            king.hasRepelling = true;
            king.collisionMode = new CollisionMode.Normal();
            king.hasEntityTouchChecks = true;
            king.onActivate(_me, true);
            king.canBeActivated(_me);
            king.needsLongPress = true;
            king.hasEntityTouchChecks = true;


            bool sics = false;
            king.enableAllPhysics(Ref<bool>.From(ref sics));
            king.visible = true;
            var miniMap = ModEntry.miniMap;
            if (miniMap != null && _me._level == king._level)
            {
                miniMap.track(king, 14888237, "minimapHero".AsHaxeString(), null, true, null, null, null);
            }
            if (!string.IsNullOrWhiteSpace(label))
                SetLabel(king, label);
            king.spr._animManager.play("idle".AsHaxeString(), null, null).loop(null);
            return king;
        }

        public void disposeKing(GhostKing k)
        {
            if (k == null)
                return;

            if (ReferenceEquals(king, k))
                king = null!;

            try
            {
                if (_labels.ContainsKey(k))
                    _labels.Remove(k);
            }
            catch
            {
            }

            DisposeKingRuntime(k);
        }

        public static void DisposeKingRuntime(GhostKing k)
        {
            if (k == null)
                return;

            List<Exception>? failures = null;
            try
            {
                Level? level = null;
                try { level = k._level; } catch { }

                try
                {
                    if (k.spr != null)
                    {
                        ColorMap shader = (ColorMap)k.spr.getShader(ColorMap.Class);
                        if (shader != null)
                        {
                            k.spr.removeShader(shader);
                            k.spr.lib = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures ??= new List<Exception>();
                    failures.Add(ex);
                }

                try
                {
                    if (!k.destroyed)
                        k.destroy();
                }
                catch (Exception ex)
                {
                    failures ??= new List<Exception>();
                    failures.Add(ex);
                }

                if (level != null)
                {
                    try { level.runEntitiesGC(); } catch { }
                    try { RemoveKingFromLevelCollections(level, k); } catch { }
                }
                else
                {
                    try { k.dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                failures ??= new List<Exception>();
                failures.Add(ex);
            }

            if (failures != null && failures.Count > 0)
                _log?.Warning("[NetMod] GhostKing dispose reported {Count} step failure(s)", failures.Count);
        }

        private static void RemoveKingFromLevelCollections(Level level, GhostKing k)
        {
            level.entities?.remove(k);
            level.qTreeEntities?.remove(k);
            level.savedEntities?.remove(k);
            level.entitiesGC?.remove(k);

            ArrayBytes_Int? clids = null;
            try { clids = k.getEntityCLIDS(); } catch { }
            if (clids == null || level.entitiesByClass == null)
                return;

            for (var i = 0; i < clids.length; i++)
            {
                var entries = level.entitiesByClass.get(clids.getDyn(i)) as ArrayObj;
                entries?.remove(k);
            }
        }

        /// <summary>
        /// Strip any GhostKing instances from a level's entity collections so they cannot leak into
        /// MSave / Continue. Safe to call during level create and immediately before writeSave.
        /// </summary>
        public static int PurgeGhostKingsFromLevel(Level? level)
        {
            if (level == null)
                return 0;

            var ghosts = new HashSet<GhostKing>();
            CollectGhostKings(level.entities, ghosts);
            CollectGhostKings(level.qTreeEntities, ghosts);
            CollectGhostKings(level.savedEntities, ghosts);
            CollectGhostKings(level.entitiesGC, ghosts);

            foreach (var ghost in ghosts)
                DisposeKingRuntime(ghost);

            return ghosts.Count;
        }

        public static int PurgeGhostKingsFromCurrentGame()
        {
            // Non-PAIR saves write viewport.tracked directly. Do this before the best-effort
            // purge so a failed detach reaches SaveWorld instead of serializing a camera proxy.
            if (ModEntry.Instance?.ReleaseCameraFollower() == false)
                throw new InvalidOperationException("Could not detach the spectate camera before save");
            try
            {
                Level? level = null;
                try { level = ModEntry.me?._level; } catch { }
                if (level == null)
                {
                    try { level = ModEntry.Instance?.game?.curLevel; } catch { }
                }

                return PurgeGhostKingsFromLevel(level);
            }
            catch
            {
                return 0;
            }
        }

        private static void CollectGhostKings(ArrayObj? entries, HashSet<GhostKing> ghosts)
        {
            if (entries == null)
                return;

            for (var i = 0; i < entries.length; i++)
            {
                if (entries.getDyn(i) is GhostKing ghost)
                    ghosts.Add(ghost);
            }
        }

        public void SetLabel(Entity entity, string? text)
        {
            if (entity == null) return;
            var normalizedText = string.IsNullOrWhiteSpace(text) ? "Guest" : text;
            if (_labels.TryGetValue(entity, out var existing))
            {
                // An outfit change leaves the label under the removed sprite.
                if (existing.Label.parent is { } parent && parent.HashlinkPointer == entity.spr?.HashlinkPointer)
                {
                    if (!string.Equals(existing.TextValue, normalizedText, StringComparison.Ordinal))
                    {
                        existing.LayoutValid = false;
                        try { existing.Label.set_text(normalizedText.AsHaxeString()); } catch { return; }
                        existing.TextValue = normalizedText;
                        existing.TextLength = normalizedText.Length;
                    }
                    return;
                }

                try { existing.Label.remove(); } catch { }
                _labels.Remove(entity);
            }
            _Assets _Assets = Assets.Class;
            var nicknameColor = dc.ui.Text.Class.COLORS.get("ST".AsHaxeString());
            dc.ui.Text text_h2d = _Assets.makeText(normalizedText.AsHaxeString(), nicknameColor, null, entity.spr);
            var targetScale = GetNicknameScale();
            text_h2d.y -= 80;
            text_h2d.x -= 2.5 * normalizedText.Length;
            text_h2d.alpha = 0.8;
            text_h2d.customScale = targetScale;
            text_h2d.onResize();
            text_h2d.textColor = nicknameColor;
            _labels[entity] = new LabelState(text_h2d, normalizedText);
        }

        public void UpdateLabels()
        {
            if (_labels.Count == 0) 
            {
                return;
            } 
            var targetScale = GetNicknameScale();
            var main = dc.Main.Class.ME;
            var pixels = main?.pixelScale ?? double.NaN;
            var font = main?.options?.font?.HashlinkPointer ?? IntPtr.Zero;
            _staleLabels.Clear();
            foreach (var pair in _labels)
            {
                var entity = pair.Key;
                var state = pair.Value;
                var label = state.Label;
                var sprite = entity?.spr;
                var parent = label?.parent;
                if (entity == null || label == null || sprite == null || parent == null)
                {
                    if (entity != null)
                        _staleLabels.Add(entity);
                    continue;
                }

                // Presence writes dir after the native sprite update. Follow the sprite
                // that is drawn, or the text is mirrored for the first frame of a turn.
                bool left = sprite.scaleX < 0;
                var fontChoice = label.customFont?.font?.HashlinkPointer ?? font;
                if (state.LayoutCurrent(sprite.HashlinkPointer, parent.HashlinkPointer, left, targetScale, pixels, fontChoice))
                    continue;

                state.LayoutValid = false;
                label.customScale = targetScale;
                label.onResize();
                var magnitude = System.Math.Abs(label.scaleX);
                label.scaleX = left ? -magnitude : magnitude;
                label.x = (left ? 2.5 : -2.5) * state.TextLength;
                label.y = -80;
                state.RememberLayout(sprite.HashlinkPointer, parent.HashlinkPointer, left, targetScale, pixels, fontChoice);
            }

            if (_staleLabels.Count == 0) return;
            for (int i = 0; i < _staleLabels.Count; i++)
            {
                _labels.Remove(_staleLabels[i]);
            }
        }

        internal static double GetNicknameScale()
        {
            try
            {
                var win = dc.hxd.Window.Class.getInstance();
                if (win != null)
                {
                    var displayMode = int.MinValue;
                    var sdlWin = win.window;
                    if (sdlWin != null)
                        displayMode = sdlWin.displayMode;

                    var mode = win.fullScreenMode;
                    if (_cachedDisplayMode == displayMode && _cachedFullScreenMode == mode)
                        return _cachedNicknameScale;

                    _cachedDisplayMode = displayMode;
                    _cachedFullScreenMode = mode;
                    _cachedNicknameScale = ResolveNicknameScale(displayMode, mode);
                    return _cachedNicknameScale;
                }
            }
            catch
            {
            }

            return _cachedNicknameScale;
        }

        private static double ResolveNicknameScale(int displayMode, int fullScreenMode)
        {
            if (displayMode == FullscreenDisplayMode || displayMode == BorderlessDisplayMode)
                return NickScaleFullscreen;
            if (displayMode == WindowedDisplayMode)
                return NickScaleWindowed;

            if (fullScreenMode == FullscreenDisplayMode || fullScreenMode == BorderlessDisplayMode)
                return NickScaleFullscreen;
            if (fullScreenMode == WindowedDisplayMode)
                return NickScaleWindowed;

            return NickScaleWindowed;
        }

    }
}
