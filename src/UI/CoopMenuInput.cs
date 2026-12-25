// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gamepad and keyboard for the co-op menu pages. It uses the game's own menu controls: the actions of tool.Controller with
// the player's bindings, the fixed stick and D-pad codes of Controller.defaultInputsForDir, and an exclusive
// tool.ControllerAccess, as every native menu over the title screen has. Without the exclusive access the title screen
// under the page reads the same buttons: left and right open its news panel. Main thread only.
using System;
using System.Diagnostics;
using dc.hl.types;
using dc.hxd;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serilog;

namespace TwinCells.UI
{
    internal static class CoopMenuInput
    {
        // Menu actions of the game (pr.TitleScreen.update, ui.SaveChoice.update).
        private const int Up = 10, Left = 11, Down = 12, Right = 13, Confirm = 14, Cancel = 16;
        private const int KeyEnter = 13, KeyEscape = 27, KeyLeft = 37, KeyUp = 38, KeyRight = 39, KeyDown = 40;

        internal static readonly MenuFocus Focus = new(static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        private static readonly ArrayBytes_Int?[] pads = new ArrayBytes_Int?[3], keys = new ArrayBytes_Int?[3];
        private static ControllerAccess? access;
        private static bool failed;
        private static int mouseX, mouseY;

        /// <summary>A gamepad button was used since the pages opened. The text prompt then explains its gamepad keys.</summary>
        internal static bool PadUsed { get; private set; }

        /// <summary>The controls of this frame. padOnly: the text prompt has the keyboard.</summary>
        internal static MenuInput Read(bool padOnly)
        {
            var input = new MenuInput();
            RememberMouse();
            try
            {
                bool opened = access == null && !failed;
                if (opened)
                {
                    if (WindowOpen()) return default;
                    Open();
                    Focus.WaitForRelease(); // the press that opened the page
                }
                var controller = access?.parent;
                if (controller != null)
                {
                    var map = controller.get_bindings();
                    (pads[0], pads[1], pads[2]) = (map.padA, map.padB, map.padC);
                    (keys[0], keys[1], keys[2]) = (map.primary, map.secondary, map.third);
                    // Opened with the gamepad or the Enter key: the selection is visible at once, as in the title menu.
                    if (opened && (controller.mainMode?.Index == MainMode.Indexes.MM_Gamepad || Held(controller, Confirm, KeyEnter, false)))
                        Focus.Reveal();
                    if (!Owns(access!)) return default;
                }
                input.Up = Direction(controller, Up, 12, 21, KeyUp, padOnly);
                input.Left = Direction(controller, Left, 14, 17, KeyLeft, padOnly);
                input.Down = Direction(controller, Down, 13, 20, KeyDown, padOnly);
                input.Right = Direction(controller, Right, 15, 18, KeyRight, padOnly);
                input.ConfirmHeld = Held(controller, Confirm, KeyEnter, padOnly);
                input.CancelHeld = Held(controller, Cancel, KeyEscape, padOnly);
                input.Confirm = Pressed(controller, Confirm, KeyEnter, padOnly);
                input.Cancel = Pressed(controller, Cancel, KeyEscape, padOnly);
            }
            catch (Exception ex)
            {
                Log.Debug("[ConnectionUI] Menu controls unavailable: {Message}", ex.Message);
                return default;
            }
            return input;
        }

        internal static void Tick(in MenuInput input) => Play(Focus.Tick(input));

        /// <summary>
        /// A hover event of an item. False: the page was rebuilt under a mouse that has not moved since the last frame, so
        /// the gamepad keeps the selection.
        /// </summary>
        internal static bool Pointer(MenuItem item)
        {
            try
            {
                if (Focus.Shown && Window.Class.getInstance() is { } window && window.get_mouseX() == mouseX && window.get_mouseY() == mouseY)
                    return false;
            }
            catch
            {
            }
            Focus.Pointer(item);
            return true;
        }

        /// <summary>Gives the controls back to the game. Called when the pages are hidden or gone.</summary>
        internal static void Release()
        {
            failed = false;
            if (access is not { } held) return;
            access = null;
            PadUsed = false;
            Array.Clear(pads);
            Array.Clear(keys);
            try { held.dispose(Ref<bool>.Null); }
            catch (Exception ex) { Log.Warning("[ConnectionUI] Menu controls were not released: {Message}", ex.Message); }
        }

        /// <summary>Every frame, also in a run: a title screen that went away without its last update cannot keep the controls.</summary>
        internal static void Watch()
        {
            if (access != null && !ConnectionUI.MenuOpen) Release();
        }

        // The save chooser or Options was open before this page. An access of ours would be the newer one and lock that window
        // out, so the page waits until the window has closed.
        private static bool WindowOpen()
        {
            try { return dc.Boot.Class.ME?.controller?.exclusiveId != null; }
            catch { return false; }
        }

        private static void Open()
        {
            try { access = dc.Boot.Class.ME?.controller?.createAccess("coopMenu".AsHaxeString(), true); }
            catch (Exception ex) { Log.Warning("[ConnectionUI] Menu controls not available, keyboard only: {Message}", ex.Message); }
            failed = access == null;
        }

        /// <summary>The conditions of the game's own reads: no native menu over this one has the controls.</summary>
        internal static bool Owns(ControllerAccess menu) =>
            !menu.manualLock && menu.parent is { } controller && !controller.isLocked &&
            (controller.exclusiveId is not { } owner || owner.HashlinkPointer == menu.id.HashlinkPointer) &&
            LobbySession.GetCurrentUnixTimeSeconds() >= controller.suspendTimer;

        private static bool Direction(Controller? controller, int action, int pad, int stick, int key, bool padOnly) =>
            Held(controller, action, key, padOnly) ||
            controller != null && (controller.padIsDown(pad) || controller.padIsDown(stick)) && (PadUsed = true);

        private static bool Held(Controller? controller, int action, int key, bool padOnly)
        {
            if (controller != null)
            {
                foreach (var set in pads)
                    if (LobbySession.GetBinding(set, action) is >= 0 and var code && controller.padIsDown(code)) return PadUsed = true;
                if (!padOnly && (controller.mode & Controller.Class.ENABLE_KEY) != 0)
                    foreach (var set in keys)
                        if (LobbySession.GetBinding(set, action) is >= 0 and var code && Key.Class.isDown.Invoke(code)) return true;
            }
            return !padOnly && Key.Class.isDown.Invoke(key);
        }

        private static bool Pressed(Controller? controller, int action, int key, bool padOnly)
        {
            if (controller != null)
            {
                foreach (var set in pads)
                    if (LobbySession.GetBinding(set, action) is >= 0 and var code && controller.padIsPressed(code)) return PadUsed = true;
                if (!padOnly && (controller.mode & Controller.Class.ENABLE_KEY) != 0)
                    foreach (var set in keys)
                        if (LobbySession.GetBinding(set, action) is >= 0 and var code && Key.Class.isPressed.Invoke(code)) return true;
            }
            return !padOnly && Key.Class.isPressed.Invoke(key);
        }

        // Every frame. The game sends the hover events of a frame before this.
        private static void RememberMouse()
        {
            try
            {
                if (Window.Class.getInstance() is { } window) (mouseX, mouseY) = (window.get_mouseX(), window.get_mouseY());
            }
            catch
            {
            }
        }

        // The title menu's sounds.
        private static void Play(MenuEvent done)
        {
            if (done == MenuEvent.None) return;
            var file = done switch
            {
                MenuEvent.Move => "sfx/ui/menu_click1.wav",
                MenuEvent.Press => "sfx/ui/menu_select.wav",
                MenuEvent.Back => "sfx/ui/menu_back.wav",
                _ => "sfx/ui/menu_error2.wav"
            };
            try
            {
                if (dc.hxd.Res.Class.get_loader.Invoke().loadCache(file.AsHaxeString(), dc.hxd.res.Sound.Class) is dc.hxd.res.Sound sound)
                    dc.Audio.Class.ME?.playUIEvent(sound, done == MenuEvent.Move ? 0.5 : null);
            }
            catch
            {
            }
        }
    }
}
