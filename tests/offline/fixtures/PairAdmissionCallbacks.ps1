# Compile the button actions from the matching source. TitleScreen is an opaque double.
function Read-PairSource([string]$path) {
    if (!$Revision) { return [IO.File]::ReadAllText((Join-Path $repo $path)) }
    $lines = git --no-pager -C $repo show "${Revision}:$path"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read ${Revision}:$path" }
    $lines -join "`n"
}

function Read-PairSyntax([string]$path) {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText((Read-PairSource $path)).GetRoot().DescendantNodes()
}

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
using System.Reflection;
using System.Threading;
namespace TwinCells.Pairs {
    internal static class PairMode { public static bool Enabled; }
}
namespace PairAdmissionCallbacks {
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
