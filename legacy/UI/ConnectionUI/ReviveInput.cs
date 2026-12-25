using System.Diagnostics;
using System.Runtime.InteropServices;
using dc.en;
using dc.hl.types;
using dc.hxd;
using dc.pr;
using dc.tool;
using dc.ui;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    internal const int ReviveInteractKeyCode = 82; // R (keyboard)

    // Interact in the action table of the pinned game. LightTip.addActivate draws the icon of this
    // action beside the revive label, for the keyboard or the pad, whichever is in use.
    internal const int InteractActionCode = 6;

    /// <summary>Hold-to-revive: keyboard R, or the key or pad button bound to interact.</summary>
    internal static bool IsReviveHoldInputDown(Hero? hero)
    {
        if (hero == null)
            return false;

#pragma warning disable CS8602
        try
        {
            if (hero.controller is not ControllerAccess)
                return dc.hxd.Key.Class.isDown(ReviveInteractKeyCode);
            if (ReadableController(hero) is not { } controller)
                return false;
            return dc.hxd.Key.Class.isDown(ReviveInteractKeyCode) || IsInteractDown(controller);
        }
        catch
        {
        }
#pragma warning restore CS8602

        return false;
    }

    // The hero's own four tests. A menu or an item popup takes the buttons with exclusiveId,
    // and in a live session the world keeps running behind it.
    private static Controller? ReadableController(Hero? hero) =>
        hero?.controller is { manualLock: false, parent: { isLocked: false } controller } access &&
        (controller.exclusiveId == null || controller.exclusiveId == access.id) &&
        GetCurrentUnixTimeSeconds() >= controller.suspendTimer ? controller : null;

    private static bool IsInteractDown(Controller controller)
    {
        var bindings = controller.get_bindings();

        // Each table has one entry per game action. The others are attack, shield, heal and
        // movement, which a player holds beside a body all the time in a fight.
        bool Held(ArrayBytes_Int? bind, bool pad)
        {
            if (bind == null || InteractActionCode >= bind.length)
                return false;
            try
            {
                var code = Marshal.ReadInt32(bind.bytes, InteractActionCode << 2);
                // Zero is a real code: the first pad button or the left mouse button.
                return code >= 0 && (pad ? controller.padIsDown(code) : dc.hxd.Key.Class.isDown(code));
            }
            catch
            {
                return false;
            }
        }

        return Held(bindings.padA, pad: true) ||
               Held(bindings.padB, pad: true) ||
               Held(bindings.padC, pad: true) ||
               Held(bindings.primary, pad: false) ||
               Held(bindings.secondary, pad: false) ||
               Held(bindings.third, pad: false);
    }

    private static bool _interactArmed;     // The game waits for a release, and the button was up.
    private static long _interactHeldBack;  // Start of the press that the game did not get, 0 without one.
    private static nint _interactTarget;    // What the hero stood before then.

    /// <summary>
    /// Runs every frame beside a body that this player can raise. The game has its own hold on interact: it recycles the
    /// drop in front of the hero, or throws away the weapon in the backpack. Mark that hold as spent until the release.
    /// Everything else (a text, a door, a chest, a lever, a shop) already answers the press itself, before anyone can tell
    /// a hold from a short press. needReleaseActivate keeps the hero from acting until the release (Hero.hx:3282).
    /// </summary>
    internal static void KeepInteractHoldForRevive(Hero? hero)
    {
        try
        {
            if (ReadableController(hero) is not { } controller)
                return;
            if (!IsInteractDown(controller))
            {
                hero!.needReleaseActivate = true;
                _interactArmed = true;
            }
            else if (controller.longPressLock is { } spent && !spent.exists(InteractActionCode))
                spent.set(InteractActionCode, true);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Runs every frame before the one above, also away from the body. A press that ends before it is long enough to raise
    /// anyone goes back to the game, for the object it was made at. The game does that itself for what it can also hold, up
    /// to its own border of 0.25 s (Hero.hx:3312). Null forgets the press: a scene, a fall, the raise, the end of the world.
    /// </summary>
    internal static void ReleaseInteractAfterRevive(Hero? hero)
    {
        if (!_interactArmed && _interactHeldBack == 0)
            return;
        var armed = _interactArmed;
        _interactArmed = false;
        try
        {
            var controller = ReadableController(hero);
            if (controller != null && IsInteractDown(controller))
            {
                var now = Stopwatch.GetTimestamp();
                if (armed)
                {
                    // The hero may have cleared the flag after the last frame of KeepInteractHoldForRevive.
                    hero!.needReleaseActivate = true;
                    _interactHeldBack = now;
                    _interactTarget = hero.focused?.HashlinkPointer ?? 0;
                }
                else if (now - _interactHeldBack >= (long)(Stopwatch.Frequency * ModEntry.ReviveHoldSeconds))
                    _interactHeldBack = 0;
                return;
            }
            var pressed = _interactHeldBack;
            _interactHeldBack = 0;
            if (controller != null && pressed != 0 &&
                hero!.focused is { needsLongPress: false } thing && thing.HashlinkPointer == _interactTarget)
                hero.activateFocus(false);
        }
        catch
        {
            _interactHeldBack = 0;
        }
    }
}
