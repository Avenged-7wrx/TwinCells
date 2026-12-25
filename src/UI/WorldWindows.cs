// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The windows of a world that ends. Each of them is a child of Main and not of its world, because the game stops that world
// behind it. A co-op world goes on: the partner restarts the run or stands at the exit, and both players can die. The window
// then outlives its hero, its item and its shop, and the next key reads them (ReplaceItem.update #18959: Null access, and the
// game closes).
using System;
using dc.cine;
using dc.en;
using dc.en.hero;
using dc.en.inter;
using dc.pr;
using dc.tool;
using dc.ui;
using dc.ui.pause;
using dc.ui.sel;
using HaxeProxy.Runtime;
using Serilog;
using Process = dc.ui.Process;

namespace TwinCells.UI
{
    internal static class WorldWindows
    {
        private const string Goggles = "flaskGoggles", Castle = "RichterCastle";
        private const int Backpack = 2; // the place that Inventory.putInBackpack #423 gives

        // Game.onDispose, which every way out of a world passes: a restart, two deaths, the title, a lost line. The heroes and
        // rooms are gone already, so a window can only vanish. An offer was never paid or picked up. A scroll choice went into the
        // save with the highlighted colour (CountScroll), and a new run begins without scrolls.
        internal static void EndWorld(Game world)
        {
            try
            {
                if (Game.Class.ME is { } live && live.HashlinkPointer != world.HashlinkPointer) return; // the next world has its own
                swapped = null;
                var open = Process.Class.ALL;
                int closed = 0;
                bool options = false;
                for (int i = (open?.length ?? 0) - 1; i >= 0; i--)
                {
                    if (open!.getDyn(i) is not Process window || !BelongsToWorld(window)) continue;
                    closed++;
                    try
                    {
                        options |= window is OptionsBase;
                        // Their ends would go on in the old run: with its closing scene, and with the weapon out of the backpack.
                        if (window is SpeedrunPopUp times) times.onEndDone = true;
                        if (window is DefaultPause pause) ForgetSwap(pause);
                        bool goggles = window is FlaskGogglesUI;
                        Dispose(window);
                        if (goggles) ReleaseGoggles();
                    }
                    catch (Exception ex) { Log.Warning("[NetMod][Windows] A window of the old world did not close: {Message}", ex.Message); }
                }
                // Their Back writes the settings to the disk (OptionsBase.onQuit #34456), and nothing else would.
                if (options) dc.Main.Class.ME.options.save();
                if (closed != 0) Log.Information("[NetMod][Windows] world end closed={Count}", closed);
            }
            catch (Exception ex) { Log.Warning("[NetMod][Windows] world end: {Message}", ex.Message); }
        }

        internal static void BeforeFloor(Hook_Game.orig_loadMainLevel orig, Game world, LevelTransition cine, dc.String level,
            Ref<bool> save, int? seed)
        {
            LeaveFloor(world, level?.ToString() ?? "");
            orig(world, cine, level, save, seed);
        }

        // Another floor, or another room (null) under the same hero, who keeps his things. Each choice ends as its own Back ends it, before
        // the game writes the hero down and disposes the floor. The pause menu and its pages show the hero and stay.
        internal static void LeaveFloor(Game world, string? floor)
        {
            try
            {
                var open = Process.Class.ALL;
                int closed = 0;
                for (int i = (open?.length ?? 0) - 1; i >= 0; i--)
                {
                    if (open!.getDyn(i) is not Process { destroyed: false } window) continue;
                    try { if (Leave(window, world, floor)) closed++; }
                    catch (Exception ex) { Log.Warning("[NetMod][Windows] A window of the old floor did not close: {Message}", ex.Message); }
                }
                if (world.hud is { minimap.isFullscreen: true } hud) hud.fullscreenMap(false, Ref<bool>.Null);
                if (closed == 0) return;
                world.resume();
                Log.Information("[NetMod][Windows] floor change closed={Count}", closed);
            }
            catch (Exception ex) { Log.Warning("[NetMod][Windows] floor change: {Message}", ex.Message); }
        }

        // The Back of the three replacement windows (ReplaceItem.update #18959 ops 3697-3865): the hero keeps what he holds, the
        // offered item stays where it lies.
        internal static void Decline(dc.libs.Process menu)
        {
            var declined = menu switch
            {
                ReplaceItem m => m.endCb,
                ReplaceSingleItem m => m.endCb,
                ReplaceItemWithDual m => m.endCb,
                _ => null
            };
            menu.destroy();
            Game.Class.ME?.resume();
            declined?.Invoke(false);
        }

        // False: the window stays, or it is on its way out by itself (it has given its controls back).
        private static bool Leave(Process window, Game world, string? floor)
        {
            switch (window)
            {
                // The scroll is off the floor and in no pocket yet, and this window has no Back. The hero chooses on the next
                // floor. The window asks its source only for a place on the screen. Richter's castle has a hero of its own (#656 ops 481-539), so
                // there the highlighted colour counts for the one who has found the scroll.
                case TierSelect scroll:
                    scroll.sourceEnt = world.hero;
                    if (floor != null && scroll.controller != null && (floor == Castle) != world.hero is Richter) scroll.validate();
                    return false;
                case ReplaceItem { controller: null } or ReplaceSingleItem { controller: null } or ReplaceItemWithDual { controller: null }:
                    return false;
                case ReplaceItem or ReplaceSingleItem or ReplaceItemWithDual:
                    Decline(window);
                    if (floor != null && Offers(window, swapped)) PutBack(world);
                    break;
                // The wardrobe and the head shop dress the hero again in what he owns. No scene of the shop follows.
                case GridSelector { controller: not null } shop:
                    if (shop is SkinSelector tailor) tailor.skinner = null!;
                    if (shop is BossRushStatueSelector statue) statue.architect = null!;
                    shop.onClose = null!;
                    shop.close();
                    break;
                case FlaskGogglesUI:
                    TakeGogglesOff(world);
                    break;
                // It fades out behind "swap the backpack weapon", and its end would offer that weapon, which lies on the old floor.
                case DefaultPause { showHUDonClose: false } pause:
                    ForgetSwap(pause);
                    if (floor != null) PutBack(world);
                    return false;
                case PerkSelect or AspectSelect or ForgeLegendary or ForgeUnderground or CollectorPanel or RewardPopup or StatsPanel or LineSelector:
                    break;
                case Confirmation question when question.from is not (Pause or OptionsBase) && !IsPadNote(question):
                    break;
                default:
                    return false;
            }
            Dispose(window);
            return true;
        }

        private static bool BelongsToWorld(Process window) => window is ReplaceItem or ReplaceSingleItem or ReplaceItemWithDual or
            TierSelect or PerkSelect or AspectSelect or ForgeLegendary or ForgeUnderground or CollectorPanel or RewardPopup or StatsPanel or
            GridSelector or LineSelector or FlaskGogglesUI or SpeedrunPopUp or Pause or GameInfos or OptionsBase ||
            window is Confirmation question && !IsPadNote(question);

        // "Controller disconnected" (Boot.onPadDisabled #6127) belongs to no world.
        private static bool IsPadNote(Confirmation question) => question.from is null && question.onCancel is null;

        // DefaultPause.startSwapBackpack #34264 lays the weapon on the floor before it asks where to put it. After Back it lies there, as offline. A floor
        // that ends under the question would take the player's own weapon with it.
        private static ItemDrop? swapped;

        internal static void SwapBackpack(Hook_DefaultPause.orig_startSwapBackpack orig, DefaultPause menu)
        {
            var things = Game.Class.ME?.curLevel?.entities;
            int before = things?.length ?? 0;
            orig(menu);
            swapped = null;
            for (int i = before; i < (things?.length ?? 0); i++)
                if (things!.getDyn(i) is ItemDrop weapon) swapped = weapon;
        }

        private static bool Offers(Process window, ItemDrop? weapon) => weapon != null && (window switch
        {
            ReplaceItem m => m.source,
            ReplaceSingleItem m => m.source,
            ReplaceItemWithDual m => m.source,
            _ => null
        })?.HashlinkPointer == weapon.HashlinkPointer;

        // The game's own way into the backpack (#2011 ops 243-260). If the partner has taken the weapon, its drop is gone.
        private static void PutBack(Game world)
        {
            if (swapped is not { destroyed: false } drop || world.hero is not { } hero || hero.inventory.hasWeaponInBackpack()) return;
            swapped = null;
            var weapon = drop.item;
            weapon.posID = Backpack;
            hero.applyItemPickEffect(drop, weapon);
            drop.destroy();
        }

        // True while the player chooses the colour of a scroll.
        internal static bool Choosing => OpenScroll() != null;

        private static TierSelect? OpenScroll()
        {
            try
            {
                var open = Process.Class.ALL;
                for (int i = (open?.length ?? 0) - 1; i >= 0; i--)
                    if (open!.getDyn(i) is TierSelect { destroyed: false, controller: not null } scroll) return scroll;
            }
            catch (Exception) { /* between two worlds */ }
            return null;
        }

        // A save that is written while the player still chooses. The scroll is off the floor and in no pocket, so the save counts the
        // highlighted colour, which Confirm would take (#2011 ops 598-1124). In the running game nothing changes, and he goes on choosing.
        internal static IDisposable? CountScroll(Hero? hero)
        {
            if (hero == null || counting || OpenScroll() is not { } scroll || scroll.hero?.HashlinkPointer != hero.HashlinkPointer) return null;
            return scroll.tiers.getDyn(scroll.curTierId) is TierInfo { ii: { } colour } ? new CountedScroll(hero, colour) : null;
        }
        private static bool counting;

        private sealed class CountedScroll : IDisposable
        {
            private readonly Hero hero;
            private readonly InventItem colour;
            private readonly (int Life, int Old, int Max, int Bonus, double Rally) health;

            internal CountedScroll(Hero hero, InventItem colour)
            {
                (this.hero, this.colour) = (hero, colour);
                health = (hero.life, hero.oldLife, hero.maxLife, hero.bonusLife, hero.curRally);
                counting = true;
                hero.inventory.items.push(colour);
                hero.computeTiers();
            }

            public void Dispose()
            {
                counting = false;
                hero.inventory.items.remove(colour);
                hero.computeTiers();
                (hero.life, hero.oldLife, hero.maxLife, hero.bonusLife, hero.curRally) = health; // the ratio is rounded each time
            }
        }

        // The window for the weapon opens when the menu is gone (#37862), and that window would have brought the HUD back.
        private static void ForgetSwap(DefaultPause pause)
        {
            pause.uponClosing = new HlAction(static () => { });
            pause.showHUDonClose = true;
        }

        private static void Dispose(Process window)
        {
            window.destroy();
            window.disposeImmediately();
        }

        private static void TakeGogglesOff(Game world)
        {
            var entities = world.curLevel?.entities;
            for (int i = 0; i < (entities?.length ?? 0); i++)
                if (entities!.getDyn(i) is FlaskGoggles { isActivated: true } goggles)
                {
                    goggles.leaveGoggles();
                    world.hero?.unlockControls(); // the goggles do it 0.2 s later, and their floor is gone then
                }
        }

        // FlaskGoggles has no dispose. Its exclusive access would keep every button from the next hero.
        private static void ReleaseGoggles()
        {
            var held = dc.Boot.Class.ME?.controller?.exclusiveList;
            for (int i = (held?.length ?? 0) - 1; i >= 0; i--)
                if (held!.getDyn(i) is ControllerAccess access && access.id?.ToString().StartsWith(Goggles, StringComparison.Ordinal) == true)
                    access.dispose(Ref<bool>.Null);
        }
    }
}
