// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The selection of the co-op menu pages: one selected item, moved by the gamepad or the keyboard as in the game's own
// title menu (pr.TitleScreen.update). No game types here. CoopMenuInput reads the controls and plays the sounds; the page
// that draws the buttons supplies their rectangles and draws the selected one.
using System;
using System.Collections.Generic;
using System.Linq;

namespace TwinCells.UI
{
    internal enum MenuMove { None, Up, Left, Down, Right }

    internal enum MenuEvent { None, Move, Press, Denied, Back }

    /// <summary>One frame of the menu controls. The four directions and the Held fields are levels, the rest are presses.</summary>
    internal struct MenuInput
    {
        internal bool Up, Left, Down, Right, Confirm, ConfirmHeld, Cancel, CancelHeld;

        internal readonly bool Any => Up || Left || Down || Right || Confirm || ConfirmHeld || Cancel || CancelHeld;

        // One direction per frame, vertical first, like the title menu.
        internal readonly MenuMove Move =>
            Down ? MenuMove.Down : Up ? MenuMove.Up : Right ? MenuMove.Right : Left ? MenuMove.Left : MenuMove.None;
    }

    internal sealed class MenuItem
    {
        // The place in the code that adds the item. A page is rebuilt about once a second with new closures, but the
        // method behind a closure stays the same, also when the label changes ("Ready: Off" becomes "Ready: On").
        internal string Site = string.Empty;
        // Tells the entries of a list apart (friend lobbies, colours): they share one site. Unique on a page.
        internal string Key = string.Empty;
        internal double X, Y, W, H;
        internal bool Enabled = true;
        internal bool First;
        internal Action Press = static () => { };
        internal Action<bool> Mark = static _ => { };

        internal double CenterX => X + W / 2;
        internal double CenterY => Y + H / 2;
        internal bool Same(MenuItem? other) => other != null && Site == other.Site && Key == other.Key;

        internal static string SiteOf(Delegate? action) => action?.Method.Name ?? string.Empty;
    }

    /// <summary>The title menu's repeat: the second step after 0.2 s, then one every 0.06 s while the direction is held.</summary>
    internal struct MenuRepeat
    {
        internal const double First = 0.2, Next = 0.06;
        private MenuMove held;
        private double due;

        internal MenuMove Step(MenuMove move, double now)
        {
            if (move == held && (move == MenuMove.None || now < due))
                return MenuMove.None;
            due = now + (move == held ? Next : First);
            held = move;
            return move;
        }
    }

    internal sealed class MenuFocus(Func<double> clock)
    {
        // Leaving a lobby ends the session for both players, so one press of Cancel only selects the exit.
        internal const double HoldToLeave = 0.8;
        // A page that opened by itself (a connection result, a finished request) does not take a press meant for the last one.
        internal const double Settle = 0.35;
        private const int VisitedMax = 24;

        private readonly List<(object Owner, int Rank, List<MenuItem> Items)> pages = new();
        private readonly List<MenuItem> visited = new();
        private MenuItem? selected, back;
        private MenuRepeat repeat;
        private bool backNeedsHold, shownHold, pressed, waitRelease;
        private string shownBack = string.Empty;
        private double quietUntil;
        private double? holdSince;

        /// <summary>The last input came from the gamepad or the keyboard, so the selection is drawn.</summary>
        internal bool Shown { get; private set; }
        internal MenuItem? Selected => selected;
        internal bool Holding => holdSince != null;
        internal bool SelectedLeaves => backNeedsHold && back != null && back.Same(selected);

        /// <summary>What Cancel does on this page. needsHold: the item ends the session.</summary>
        internal void SetBack(MenuItem? item, bool needsHold)
        {
            back = item;
            backNeedsHold = needsHold;
        }

        /// <summary>The items of a page, on every rebuild. The highest rank is the page on the screen.</summary>
        internal void Show(object owner, int rank, List<MenuItem> items)
        {
            var before = Active;
            int at = pages.FindIndex(p => ReferenceEquals(p.Owner, owner));
            if (at >= 0) pages.RemoveAt(at);
            pages.Add((owner, rank, items));
            Refresh(before);
        }

        internal void Hide(object owner)
        {
            var before = Active;
            if (pages.RemoveAll(p => ReferenceEquals(p.Owner, owner)) == 0) return;
            if (pages.Count == 0) visited.Clear();
            Refresh(before);
        }

        private List<MenuItem>? Active
        {
            get
            {
                List<MenuItem>? top = null;
                int rank = int.MinValue;
                foreach (var page in pages)
                    if (page.Items.Count > 0 && page.Rank >= rank) (top, rank) = (page.Items, page.Rank);
                return top;
            }
        }

        private void Refresh(List<MenuItem>? before)
        {
            var items = Active;
            if (ReferenceEquals(items, before)) return;
            if (items == null)
            {
                selected = null;
                holdSince = null;
                return;
            }
            var next = items.Find(x => x.Same(selected));
            // The colours, the lobby code and the difficulty are on several pages. What Cancel does tells those pages apart.
            string exit = back?.Site ?? string.Empty;
            bool samePage = next != null ||
                before != null && exit == shownBack && items.Exists(x => before.Exists(y => y.Site == x.Site));
            shownBack = exit;
            // The same button can turn from Back into Disconnect when the partner links. A press meant for Back must not end the session.
            if (backNeedsHold && !shownHold && before != null && !pressed) quietUntil = clock() + Settle;
            shownHold = backNeedsHold;
            if (next == null && samePage) next = Sibling(before!, items);
            if (next == null && !samePage)
            {
                holdSince = null;
                if (before != null && !pressed) quietUntil = clock() + Settle;
                // Coming back to a page selects what was selected there.
                next = items.Find(x => x.First) ??
                    visited.Select(v => items.Find(x => x.Enabled && x.Same(v) && !x.Same(back))).FirstOrDefault(x => x != null);
            }
            Select(next ?? Default(items));
        }

        // The selected entry of a list went away or changed its name: take the one in its place.
        private MenuItem? Sibling(List<MenuItem> before, List<MenuItem> items)
        {
            if (selected == null) return null;
            var now = items.FindAll(x => x.Site == selected.Site);
            if (now.Count == 0) return null;
            int at = before.FindAll(x => x.Site == selected.Site).IndexOf(selected);
            return now[Math.Clamp(at, 0, now.Count - 1)];
        }

        private MenuItem Default(List<MenuItem> items) => items.Find(x => x.First) ??
            items.Find(x => x.Enabled && !x.Same(back)) ?? items.Find(x => x.Enabled) ?? items[0];

        private void Select(MenuItem item)
        {
            if (Shown && !item.Same(selected)) selected?.Mark(false);
            selected = item;
            if (Shown) item.Mark(true);
            visited.RemoveAll(x => x.Same(item));
            visited.Insert(0, new MenuItem { Site = item.Site, Key = item.Key });
            if (visited.Count > VisitedMax) visited.RemoveAt(VisitedMax);
        }

        /// <summary>The mouse moved onto an item: it takes the selection, and only the mouse highlight stays.</summary>
        internal void Pointer(MenuItem item)
        {
            if (Shown) selected?.Mark(false);
            Shown = false;
            holdSince = null;
            Select(item);
        }

        internal void Reveal()
        {
            if (Shown) return;
            // The highlight under the mouse goes: one selection at a time.
            if (Active is { } items)
                foreach (var item in items) item.Mark(false);
            Shown = true;
            selected?.Mark(true);
        }

        /// <summary>The key that closed the text prompt must not press the item behind it.</summary>
        internal void WaitForRelease() => waitRelease = true;

        internal MenuEvent Tick(in MenuInput input)
        {
            double now = clock();
            pressed = false;
            if (waitRelease)
            {
                if (input.Any) return MenuEvent.None;
                waitRelease = false;
            }
            var move = repeat.Step(input.Move, now);
            if (selected == null || Active is not { } items) return MenuEvent.None;

            if (holdSince is { } since)
            {
                if (!input.CancelHeld) holdSince = null;
                else if (now - since < HoldToLeave) return MenuEvent.None;
                else
                {
                    waitRelease = true;
                    return Press(selected, MenuEvent.Back);
                }
            }
            bool settled = now >= quietUntil;
            if (settled && input.Cancel && BackOf(items) is { } exit)
            {
                if (!backNeedsHold) return Press(exit, MenuEvent.Back);
                Reveal();
                Select(exit);
                holdSince = now;
                return MenuEvent.Move;
            }
            if (move != MenuMove.None)
            {
                // The first press after the mouse shows where the selection is.
                if (!Shown)
                {
                    Reveal();
                    return MenuEvent.Move;
                }
                if (Next(items, selected, move) is not { } next) return MenuEvent.None;
                Select(next);
                return MenuEvent.Move;
            }
            if (!input.Confirm || !settled) return MenuEvent.None;
            if (!Shown)
            {
                Reveal();
                return MenuEvent.Move;
            }
            // As in the title menu, a disabled item can be selected (its hint says why) but not pressed.
            return selected.Enabled ? Press(selected, MenuEvent.Press) : MenuEvent.Denied;
        }

        private MenuItem? BackOf(List<MenuItem> items) =>
            back is { } exit ? items.Find(x => x.Enabled && x.Same(exit)) : items.Count == 1 && items[0].Enabled ? items[0] : null;

        private MenuEvent Press(MenuItem item, MenuEvent kind)
        {
            holdSince = null;
            // Until the next tick: the lobby layer draws the page that this press opens later in the frame.
            pressed = true;
            item.Press();
            return kind;
        }

        /// <summary>
        /// The neighbour in a direction. Up and down go to the nearest row and there to the closest item. Left and right stay
        /// in the row. No wrap, like the title menu.
        /// </summary>
        internal static MenuItem? Next(List<MenuItem> items, MenuItem from, MenuMove move)
        {
            MenuItem? best = null;
            if (move is MenuMove.Left or MenuMove.Right)
            {
                int side = move == MenuMove.Right ? 1 : -1;
                foreach (var x in items)
                    if (x.Y < from.Y + from.H && from.Y < x.Y + x.H && (x.CenterX - from.CenterX) * side > 0 &&
                        (best == null || (best.CenterX - x.CenterX) * side > 0))
                        best = x;
                return best;
            }
            int way = move == MenuMove.Down ? 1 : -1;
            foreach (var x in items)
                if ((x.CenterY - from.CenterY) * way > Math.Min(x.H, from.H) / 2 &&
                    (best == null || (best.CenterY - x.CenterY) * way > 0))
                    best = x;
            if (best == null) return null;
            var row = best;
            foreach (var x in items)
                if (Math.Abs(x.CenterY - row.CenterY) < Math.Min(x.H, row.H) / 2 && Distance(x, from) < Distance(best, from))
                    best = x;
            return best;
        }

        private static double Distance(MenuItem x, MenuItem from) => Math.Abs(x.CenterX - from.CenterX);
    }

    /// <summary>
    /// Text entry without a keyboard: up and down change one character. The first character of a set is a space, which the
    /// address, port and name prompts drop, so it also deletes.
    /// </summary>
    internal static class PadText
    {
        internal const string Digits = " 0123456789", Address = " 0123456789.",
            Name = " abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_";

        internal static string Cycle(string text, int cell, bool up, string set)
        {
            int at = cell < text.Length ? set.IndexOf(text[cell]) : 0;
            char next = set[at < 0 ? 0 : (at + (up ? 1 : set.Length - 1)) % set.Length];
            return cell < text.Length ? string.Concat(text.AsSpan(0, cell), next.ToString(), text.AsSpan(cell + 1)) : text + next;
        }
    }
}
