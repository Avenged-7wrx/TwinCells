using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.UI;

namespace TwinCells.Tests.Offline;

// The selection rules of the co-op pages. Test-MenuPad.ps1 runs the same code inside the real pages.
public static class MenuFocusTests
{
    private sealed class Page
    {
        internal double Now = 100;
        internal readonly MenuFocus Focus;
        internal readonly List<string> Pressed = new();
        internal readonly HashSet<string> Marked = new();
        internal Page() => Focus = new MenuFocus(() => Now);

        internal MenuItem Item(string site, double x, double y, string key = "", bool enabled = true, bool first = false) => new()
        {
            Site = site, Key = key, X = x, Y = y, W = 100, H = 30, Enabled = enabled, First = first,
            Press = () => Pressed.Add(site + key),
            Mark = on => { if (on) Marked.Add(site + key); else Marked.Remove(site + key); }
        };
        internal string At => Focus.Selected is { } item ? item.Site + item.Key : "-";
        internal MenuEvent Move(Action<MenuInputBox> set)
        {
            var box = new MenuInputBox();
            set(box);
            var done = Focus.Tick(box.Input);
            Now += 0.02;
            Focus.Tick(default);
            Now += 0.02;
            return done;
        }
    }
    private sealed class MenuInputBox { internal MenuInput Input; }

    private static List<MenuItem> Grid(Page p) => new()
    {
        p.Item("a", 0, 0), p.Item("b", 110, 0), p.Item("c", 220, 0),
        p.Item("d", 60, 50), p.Item("e", 170, 50),
        p.Item("back", 110, 100)
    };

    public static void TestNeighbours(TestContext context)
    {
        var p = new Page();
        var items = Grid(p);
        string Go(string from, MenuMove move) => MenuFocus.Next(items, items.Single(x => x.Site == from), move)?.Site ?? "-";
        TestContext.Equal("b", Go("a", MenuMove.Right), "right in the row");
        TestContext.Equal("-", Go("a", MenuMove.Left), "no wrap at the left end");
        TestContext.Equal("d", Go("a", MenuMove.Down), "down to the closest of the next row");
        TestContext.Equal("e", Go("c", MenuMove.Down), "down from the right end");
        TestContext.Equal("back", Go("d", MenuMove.Down), "down to the last row");
        TestContext.Equal("-", Go("back", MenuMove.Down), "no wrap at the bottom");
        TestContext.Equal("b", Go("d", MenuMove.Up), "up to the closest: b is 50 away, a 60");
        foreach (var start in items)
        {
            var seen = new HashSet<MenuItem> { start };
            var open = new Queue<MenuItem>(seen);
            while (open.TryDequeue(out var at))
                foreach (var move in new[] { MenuMove.Up, MenuMove.Down, MenuMove.Left, MenuMove.Right })
                    if (MenuFocus.Next(items, at, move) is { } next && seen.Add(next)) open.Enqueue(next);
            TestContext.Equal(items.Count, seen.Count, "every item reachable from " + start.Site);
        }
    }

    public static void TestRepeatLikeTheTitleMenu(TestContext context)
    {
        var repeat = new MenuRepeat();
        var steps = new List<double>();
        for (int ms = 0; ms <= 400; ms += 10)
            if (repeat.Step(MenuMove.Down, ms / 1000.0) == MenuMove.Down) steps.Add(ms);
        TestContext.SameItems(new[] { "0", "200", "260", "320", "380" }, steps.Select(x => x.ToString()), "0.2 s, then 0.06 s");
        TestContext.Equal(MenuMove.None, repeat.Step(MenuMove.None, 1), "released");
        TestContext.Equal(MenuMove.Down, repeat.Step(MenuMove.Down, 1.01), "a new press moves at once");
        TestContext.Equal(MenuMove.Up, repeat.Step(MenuMove.Up, 1.02), "another direction moves at once");
    }

    public static void TestFirstPressShowsTheSelection(TestContext context)
    {
        var p = new Page();
        p.Focus.SetBack(new MenuItem { Site = "back" }, false);
        p.Focus.Show(p, 0, Grid(p));
        TestContext.Equal(0, p.Marked.Count, "nothing is highlighted for the mouse");
        p.Move(i => i.Input.Confirm = true);
        TestContext.True(p.Pressed.Count == 0 && p.Marked.SetEquals(new[] { "a" }), "confirm shows the selection before it presses anything");
        p.Move(i => i.Input.Down = true);
        p.Move(i => i.Input.Confirm = true);
        TestContext.True(p.Pressed.SequenceEqual(new[] { "d" }) && p.Marked.SetEquals(new[] { "d" }), "then moves and presses");
        p.Move(i => i.Input.Cancel = true);
        TestContext.Equal("back", p.Pressed.Last(), "Cancel presses Back");
    }

    public static void TestRebuildsKeepTheSelection(TestContext context)
    {
        var p = new Page();
        List<MenuItem> List(params string[] names) =>
            names.Select((n, i) => p.Item("friend", 0, 40 * i, n)).Prepend(p.Item("lan", 0, -40)).Append(p.Item("back", 0, 400)).ToList();
        p.Focus.SetBack(new MenuItem { Site = "back" }, false);
        p.Focus.Reveal();
        p.Focus.Show(p, 0, List("Ada", "Ben", "Cid"));
        foreach (var _ in new int[2]) p.Move(i => i.Input.Down = true);
        TestContext.Equal("friendBen", p.At, "selected");
        p.Focus.Show(p, 0, List("Abe", "Ada", "Ben", "Cid"));
        TestContext.Equal("friendBen", p.At, "follows the entry");
        p.Focus.Show(p, 0, List("Abe", "Ada", "Cid"));
        TestContext.Equal("friendCid", p.At, "the entry left: the one in its place");
        p.Focus.Show(p, 0, List());
        TestContext.Equal("lan", p.At, "the list is empty: the first button, not Back");
        TestContext.True(p.Marked.SetEquals(new[] { "lan" }), "one mark after every rebuild");
        // The lobby layer shows its own rectangles for the same buttons.
        var top = new object();
        p.Focus.Show(top, 1, List("Ada"));
        TestContext.Equal("lan", p.At, "the layer on top keeps the selection");
        p.Focus.Hide(top);
        TestContext.Equal("lan", p.At, "and so does the panel under it");
    }

    public static void TestPagesThatOpenByThemselves(TestContext context)
    {
        var p = new Page();
        p.Focus.Reveal();
        p.Focus.SetBack(new MenuItem { Site = "back" }, false);
        p.Focus.Show(p, 0, new() { p.Item("back", 0, 0) });
        TestContext.Equal("back", p.At, "the only button");
        // The request finished. The lobby opens over the page with a launch button.
        p.Focus.SetBack(new MenuItem { Site = "exit" }, true);
        p.Focus.Show(p, 0, new() { p.Item("new", 0, 0), p.Item("ready", 0, 50, first: true), p.Item("exit", 0, 100) });
        TestContext.Equal("ready", p.At, "Ready first, never a launch button");
        p.Move(i => i.Input.Confirm = true);
        p.Move(i => i.Input.Cancel = true);
        TestContext.Equal(0, p.Pressed.Count, "a press meant for the page before does nothing");
        p.Now += MenuFocus.Settle;
        p.Move(i => i.Input.Confirm = true);
        TestContext.Equal("ready", p.Pressed.Single(), "the next one counts");
        // Another lobby page: the colours and the difficulty are on both, but Cancel does something else.
        List<MenuItem> Panel() => new() { p.Item("difficulty", 0, 0), p.Item("turnOn", 0, 50), p.Item("return", 0, 100), p.Item("color", 0, 150, "1") };
        List<MenuItem> Lobby() => new() { p.Item("difficulty", 0, 0), p.Item("ready", 0, 50, first: true), p.Item("exit", 0, 100), p.Item("color", 0, 150, "1") };
        p.Focus.SetBack(new MenuItem { Site = "return" }, false);
        p.Focus.Show(p, 0, Panel());
        p.Now += MenuFocus.Settle;
        p.Move(i => i.Input.Down = true);
        TestContext.Equal("turnOn", p.At, "a button that only the panel has");
        p.Focus.SetBack(new MenuItem { Site = "exit" }, true);
        p.Focus.Show(p, 0, Lobby());
        TestContext.Equal("ready", p.At, "the lobby came back by itself");
        p.Pressed.Clear();
        p.Move(i => i.Input.Confirm = true);
        TestContext.Equal(0, p.Pressed.Count, "and takes no press meant for the panel");
        p.Now += MenuFocus.Settle;
        // A rebuild of the same page asks for no pause.
        p.Focus.Show(p, 0, Lobby());
        p.Move(i => i.Input.Confirm = true);
        TestContext.Equal("ready", p.Pressed.Single(), "a refresh drops no press");
    }

    public static void TestPageOpenedByAPress(TestContext context)
    {
        var p = new Page();
        p.Focus.Reveal();
        p.Focus.SetBack(new MenuItem { Site = "exit" }, false);
        var open = p.Item("open", 0, 0);
        p.Focus.Show(p, 0, new() { open, p.Item("exit", 0, 50) });
        p.Focus.Tick(new MenuInput { Confirm = true, ConfirmHeld = true });
        // The lobby layer rebuilds its buttons after the click, still in the same frame.
        p.Focus.SetBack(new MenuItem { Site = "return" }, false);
        p.Focus.Show(p, 0, new() { p.Item("panel", 0, 0), p.Item("return", 0, 50) });
        p.Focus.Tick(default);
        p.Move(i => i.Input.Cancel = true);
        TestContext.True(p.Pressed.SequenceEqual(new[] { "open", "return" }), "the next press counts at once: " + string.Join(",", p.Pressed));
    }

    public static void TestBackThatBecomesDisconnect(TestContext context)
    {
        var p = new Page();
        List<MenuItem> Panel() => new() { p.Item("slots", 0, 0), p.Item("exit", 0, 50, first: true) };
        p.Focus.Reveal();
        p.Focus.SetBack(new MenuItem { Site = "exit" }, false);
        p.Focus.Show(p, 0, Panel());
        TestContext.Equal("exit", p.At, "Back is selected");
        // The partner links in this moment. Same button, other meaning.
        p.Focus.SetBack(new MenuItem { Site = "exit" }, true);
        p.Focus.Show(p, 0, Panel());
        p.Move(i => i.Input.Confirm = true);
        TestContext.True(p.Pressed.Count == 0 && p.At == "exit", "a confirm meant for Back does not disconnect");
        p.Now += 0.35;
        p.Focus.Show(p, 0, Panel());
        p.Move(i => i.Input.Confirm = true);
        TestContext.True(p.Pressed.SequenceEqual(new[] { "exit" }), "a rebuild alone starts no second pause, and the next confirm counts");
    }

    public static void TestLeavingASessionNeedsAHold(TestContext context)
    {
        var p = new Page();
        p.Focus.Reveal();
        p.Focus.SetBack(new MenuItem { Site = "exit" }, true);
        List<MenuItem> Lobby() => new() { p.Item("ready", 0, 0, first: true), p.Item("exit", 0, 50) };
        p.Focus.Show(p, 0, Lobby());
        p.Move(i => i.Input.Cancel = i.Input.CancelHeld = true);
        TestContext.True(p.At == "exit" && p.Pressed.Count == 0 && p.Focus.SelectedLeaves, "a short press selects the exit");
        p.Focus.Tick(new MenuInput { Cancel = true, CancelHeld = true });
        for (int i = 0; i < 7; i++)
        {
            p.Now += 0.1;
            p.Focus.Show(p, 0, Lobby());     // the page is rebuilt while the button is held
            p.Focus.Tick(new MenuInput { CancelHeld = true });
        }
        TestContext.Equal(0, p.Pressed.Count, "not before 0.8 s");
        p.Now += 0.11;
        p.Focus.Tick(new MenuInput { CancelHeld = true });
        p.Focus.Tick(new MenuInput { CancelHeld = true, ConfirmHeld = true, Confirm = true });
        TestContext.Equal("exit", p.Pressed.Single(), "once, and nothing more until the button is released");
        p.Focus.Tick(default);
        p.Move(i => i.Input.Confirm = true);
        TestContext.Equal(2, p.Pressed.Count, "confirm on the exit leaves too");
    }

    public static void TestDisabledItems(TestContext context)
    {
        var p = new Page();
        p.Focus.Reveal();
        p.Focus.Show(p, 0, new() { p.Item("continue", 0, 0, enabled: false), p.Item("new", 0, 50) });
        TestContext.Equal("new", p.At, "an enabled button first");
        p.Move(i => i.Input.Up = true);
        TestContext.Equal("continue", p.At, "a disabled button can be selected: its hint says why");
        TestContext.Equal(MenuEvent.Denied, p.Move(i => i.Input.Confirm = true), "but not pressed");
        TestContext.Equal(0, p.Pressed.Count, "nothing pressed");
    }

    public static void TestPadText(TestContext context)
    {
        TestContext.Equal("10.0.0.18", PadText.Cycle("10.0.0.17", 8, true, PadText.Address), "up");
        TestContext.Equal("10.0.0.16", PadText.Cycle("10.0.0.17", 8, false, PadText.Address), "down");
        TestContext.Equal("12340", PadText.Cycle("1234", 4, true, PadText.Digits), "a new place starts at 0");
        TestContext.Equal("123 ", PadText.Cycle("1230", 3, false, PadText.Digits), "a blank under 0");
        TestContext.Equal("123.", PadText.Cycle("123 ", 3, false, PadText.Address), "wraps");
        TestContext.Equal("x ", PadText.Cycle("xй", 1, true, PadText.Name)[..1] + " ", "a letter outside the set does not throw");
        foreach (var set in new[] { PadText.Digits, PadText.Address, PadText.Name })
        {
            var text = "7";
            var seen = new HashSet<char>();
            for (int i = 0; i < set.Length; i++) seen.Add((text = PadText.Cycle(text, 0, true, set))[0]);
            TestContext.Equal(set.Length, seen.Count, "every character of the set is reachable");
        }
    }
}
