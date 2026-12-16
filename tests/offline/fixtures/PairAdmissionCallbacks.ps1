# Compile the game-facing predicates and button actions from the matching source.
# Level and TitleScreen are opaque doubles. Door ownership and boundaries use the built NetNode.
function Read-PairSource([string]$path) {
    if (!$Revision) { return [IO.File]::ReadAllText((Join-Path $repo $path)) }
    $lines = git --no-pager -C $repo show "${Revision}:$path"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read ${Revision}:$path" }
    $lines -join "`n"
}

function Read-PairSyntax([string]$path) {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText((Read-PairSource $path)).GetRoot().DescendantNodes()
}

$exitSyntax = @(Read-PairSyntax 'legacy/UI/LevelExitSync.cs')
$exitMethods = @($exitSyntax | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] })
function Read-DoorPredicate([string]$method, [string]$marker) {
    $owner = $exitMethods | Where-Object { $_.Identifier.Text -eq $method }
    $found = @($owner.DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax] -and
        ($_.Condition.ToString().Contains($marker) -or $_.Statement.ToString().Contains($marker))
    } | Select-Object -Last 1)
    if ($found.Count -ne 1) { throw "Missing $marker in $method" }
    $found[0].ToString()
}
$fields = @($exitSyntax | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax] -and $_.ToString().Contains('_pairDoor') })
$commit = ($exitMethods | Where-Object { $_.Identifier.Text -eq 'CommitPairDoor' }).ToString()
$dispose = Read-DoorPredicate 'Hook_Level_onDispose' '_pairDoor.Disposed('
$reset = Read-DoorPredicate 'OnHeroUpdate' '_pairDoor.Reset()'
$close = Read-DoorPredicate 'OnHeroUpdate' '_pairDoor.Update('
$door = (Read-PairSyntax 'src/Pairs/PairExchange.cs' | Where-Object {
    $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax] -and $_.Identifier.Text -eq 'PairDoorWindow'
}).ToString()

$menuMethods = @(Read-PairSyntax 'legacy/UI/ConnectionUI/LobbySession.Connection.cs' | Where-Object {
    $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax]
})
function Read-SaveButtons([string]$method) {
    $owner = $menuMethods | Where-Object { $_.Identifier.Text -eq $method }
    $body = $owner.Body.Statements | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.TryStatementSyntax] }
    $selected = @($body.Block.Statements | Where-Object {
        $_.ToString() -match 'GetMultiplayerSaveButtonLabel\(|ShowPairOptions\(screen\)|OpenMultiplayerSlotMenu\(screen\)'
    })
    if (!$selected.Count) { throw "No save actions in $method" }
    $selected -join "`n"
}
$hostButtons = Read-SaveButtons 'ShowHostStatusMenu'
$clientButtons = Read-SaveButtons 'ShowClientWaitingMenu'

Add-Type -TypeDefinition @"
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
namespace TwinCells.Pairs {
    internal static class PairMode { public static bool Enabled; }
    $door
}
namespace TwinCells.Modes.SharedLoot {
    internal static class SharedLootRun {
        internal static void CommitExit(PairAdmissionCallbacks.NetNode net, long sequence = 0) => net.CommitLootExit(sequence);
    }
}
namespace PairAdmissionCallbacks {
    public sealed class Level {}
    public sealed class NetNode(object node) {
        internal sealed record PairLink(object Identity);
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        public bool PairPlaying => (bool)node.GetType().GetProperty("PairPlaying", Flags)!.GetValue(node)!;
        public bool PairCheckpointReady => (bool)node.GetType().GetProperty("PairCheckpointReady", Flags)!.GetValue(node)!;
        internal PairLink? CapturePairDoorLink() => Call("CapturePairDoorLink") is { } link ? new(link) : null;
        internal bool OwnsPairDoor(PairLink link) => (bool)Call("OwnsPairDoor", link.Identity)!;
        internal void PairOpenDoor(PairLink link, string window) => Call("PairOpenDoor", link.Identity, window);
        internal void PairCloseBoundary(PairLink link, string boundary) => Call("PairCloseBoundary", link.Identity, boundary);
        public void PairBoundary(string boundary) => Call("PairBoundary", boundary);
        public void PairCloseBoundary(string boundary) => Call("PairCloseBoundary", boundary);
        internal void CommitLootExit(long sequence) {
            var run = node.GetType().Assembly.GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true)!;
            var commit = run.GetMethod("CommitExit", BindingFlags.Static | BindingFlags.NonPublic)!;
            commit.Invoke(null, commit.GetParameters().Length == 1 ? new[] { node } : new object[] { node, sequence });
        }
        private object? Call(string method, params object?[] args) => node.GetType().GetMethod(method, Flags)!.Invoke(node, args);
    }
    static class LobbySession { public static NetNode? NetRef; }
    public sealed class Doors {
        $($fields -join "`n")
        public Doors(NetNode node) { LobbySession.NetRef = node; TwinCells.Pairs.PairMode.Enabled = true; }
        $commit
        public void Commit(long seq, Level level) => CommitPairDoor(LobbySession.NetRef!, seq, level);
        public void DisposeLevel(Level self) {
            var localLevel = self;
            $dispose
        }
        public void Update(Level currentLevel) {
            var net = LobbySession.NetRef;
            $reset
            if (net == null) return;
            $close
        }
    }
    public static class Probe {
        public static void WaitForTcpWriter(SemaphoreSlim semaphore) {
            var head = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("SemaphoreSlim has no async waiter field");
            if (!SpinWait.SpinUntil(() => head.GetValue(semaphore) != null, 5000))
                throw new TimeoutException("TCP writer did not reach the socket semaphore");
        }
    }
    public sealed class Menus {
        private sealed record TitleScreen(bool Steam);
        private const string PairMenuLabel = "Pair progress";
        private readonly Dictionary<string, Action> actions = new();
        private string page = "";
        private static string Localize(string text) => text;
        private static string GetMultiplayerSaveButtonLabel() => "Save: Slot 1";
        private void OpenMultiplayerSlotMenu(TitleScreen screen) => page = "slots";
        private void ShowPairOptions(TitleScreen screen) => page = "pair";
        private void UiButton(string label, Action click, string help) => actions.Add(label, click);
        public static string Replay(bool host, bool steam) {
            var menu = new Menus();
            var screen = new TitleScreen(steam);
            TwinCells.Pairs.PairMode.Enabled = false;
            if (host) menu.ShowHostStatusMenu(screen); else menu.ShowClientWaitingMenu(screen);
            menu.actions[GetMultiplayerSaveButtonLabel()]();
            string savePage = menu.page;
            menu.page = "missing";
            if (menu.actions.TryGetValue(PairMenuLabel, out var pair)) pair();
            return savePage + "," + menu.page;
        }
        private void ShowHostStatusMenu(TitleScreen screen) {
            $hostButtons
        }
        private void ShowClientWaitingMenu(TitleScreen screen) {
            $clientButtons
        }
    }
}
"@
