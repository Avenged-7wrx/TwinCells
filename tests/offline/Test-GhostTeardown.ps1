# Replay the PDB-matched teardown scan and door marker against managed game and network state.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
. "$PSScriptRoot/fixtures/Test-KingWeaponPose.ps1"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$source = Get-BuiltPoseSource 'legacy/ModEntry/ModEntry.GhostSync.cs'
$nodes = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source).GetRoot().DescendantNodes()
$methods = foreach ($name in 'LogProcessTeardownDiagnostics','WalkProcessDiagnostics','TryReadProcessDestroyed',
                              'TryReadProcessControllerNull','RegisterLocalDoorMarker') {
    $method = @($nodes | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.Text -ceq $name
    })
    if ($method.Count -ne 1) { throw "Expected one production method $name" }
    $method[0].ToString()
}
$fixture = @'
#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using dc.pr;
using TwinCells.Platform;

namespace TwinCells.Platform {
    static class SwitchTable {
        internal static class Partner { internal static bool Probe; }
    }
}
namespace dc {
    public class GameCinematic : HaxeProxyBase {}
    namespace cine { public class LevelTransition : GameCinematic {} }
    namespace pr {
        public class Game {
            public GameCinematic? curCine;
            public Hero hero = new();
            public object controller = new();
        }
        public class Hero { public object? controller = new(); }
        public class Level {
            public Level entitiesByClass => this;
            public hl.types.ArrayObj bucket = new() { array = new() };
            public object get(int id) => bucket;
        }
    }
    namespace hl.types {
        public class ArrayObj {
            private List<object>? backing;
            public List<object> array {
                get => backing ?? throw new InvalidOperationException("ArrayObj has no VM backing (#52:2)");
                init => backing = value;
            }
            public int length => backing?.Count ?? 0;
        }
    }
    namespace libs {
        public class Process : HaxeProxyBase {
            public static readonly Process Class = new();
            public readonly hl.types.ArrayObj ROOTS = new() { array = new() };
        }
    }
}
public class HaxeProxyBase {
    public bool destroyed, scanned;
    public object? controller = new();
}
static class HaxeProxyHelper {
    internal static object? GetFieldById<T>(HaxeProxyBase o, string name, ref int cache) {
        if (name == "destroyed") return o.destroyed;
        if (name == "controller") return o.controller;
        if (name == "children") o.scanned = true;
        return null;
    }
}
class NetNode {
    public bool IsHost { get; set; }
    public List<int> Queue = new();
    public void CutPositionHistory() {}
    public bool TryConsumeBossHeroTeleportEvents(out List<int> events) {
        events = Queue;
        Queue = new();
        return events.Count != 0;
    }
    public static void ReleaseConsumedList(List<int> events) => events.Clear();
}
public class ModEntry {
    const int HomunculusEntityClassId = 1;
    static int _cachedProcessChildrenField, _cachedProcessDestroyedField, _cachedProcessControllerReadField;
    static readonly ModEntry Instance = new();
    ModEntry Logger => this;
    readonly List<string> warnings = new();
    void Warning(string template, params object?[] args) => warnings.Add(template);

    readonly NetNode _net = new();
    string _localLastDoorMarkerLevelId = "";
    int _localLastDoorMarkerToken = -1;
    ModEntry _localTeleport => this;
    void Cut() {}
    // Model the consumer-owned placement present when the separate FIX3A change is integrated.
    private (NetNode Source,long World,string Arena,int Placement)? _heldBossHeroTeleport;

    /*production*/

    static int checks, failures;
    static void Check(bool ok, string row) {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + row);
    }

    static void Teardown(bool probe) {
        SwitchTable.Partner.Probe = probe;
        void Row(string name, int expected, dc.GameCinematic? cine = null,
                 bool homunculus = false, bool missingController = false, bool badProcess = false) {
            var game = new Game { curCine = cine };
            if (missingController) game.hero.controller = null;
            var level = new Level();
            if (homunculus) level.bucket.array.Add(new object());
            var root = new dc.libs.Process { destroyed = badProcess };
            if (badProcess) root.controller = null;
            var roots = dc.libs.Process.Class.ROOTS.array;
            roots.Clear();
            roots.Add(root);
            var lines = Instance.warnings;
            lines.Clear();
            LogProcessTeardownDiagnostics("level_dispose_before", game, level);
            bool header = lines.Exists(s => s.Contains("curCine="));
            bool summary = lines.Exists(s => s.Contains("process-tree scan done"));
            bool detail = lines.Exists(s => s.Contains("destroyed+null-controller"));
            Check(root.scanned && lines.Count == expected && header == (badProcess ? probe : expected > 0) &&
                  summary == (expected > 0) && detail == badProcess,
                  $"{name} probe={probe} warnings={lines.Count} expected={expected}");
        }
        Row("normal", probe ? 2 : 0);
        Row("door exit with LevelTransition cine", probe ? 2 : 0, new dc.cine.LevelTransition());
        Row("homunculus", 2, homunculus:true);
        Row("controller", 2, missingController:true);
        Row("cine", 2, new dc.GameCinematic());
        Row("abnormal-scan", probe ? 3 : 2, badProcess:true);
    }

    void Doors() {
        var held = (_net, 1L, "A", 17);
        _heldBossHeroTeleport = held;
        _net.Queue.Add(18);
        RegisterLocalDoorMarker("A", 1);
        Check(_heldBossHeroTeleport == held && _net.Queue.Count == 1, "first bind keeps both placements");
        RegisterLocalDoorMarker("A", 2);
        Check(_heldBossHeroTeleport == held && _net.Queue.Count == 1, "same-level branch keeps both placements");

        var queued = _net.Queue;
        RegisterLocalDoorMarker("B", 1);
        Check(_heldBossHeroTeleport == null && _net.Queue.Count == 0 && queued.Count == 0,
              "A to B clears held placement and releases queued placement");
        _heldBossHeroTeleport = (_net, 1L, "B", 19);
        RegisterLocalDoorMarker("A", 1);
        Check(_heldBossHeroTeleport == null && _net.Queue.Count == 0, "B to A clears held placement with empty queue");
    }
    public static void Run() {
        Teardown(false);
        Teardown(true);
        Instance.Doors();
        Console.WriteLine($"GHOST-TEARDOWN checks={checks} failed={failures}");
        if (failures != 0) throw new Exception($"{failures} ghost teardown failures");
    }
}
'@
Add-Type -TypeDefinition ($fixture.Replace('/*production*/', ($methods -join [Environment]::NewLine)))
[ModEntry]::Run()
Write-Output 'GHOST-TEARDOWN PASS'
