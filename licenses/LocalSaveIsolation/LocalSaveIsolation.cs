using System;
using System.IO;
using ModCore.Mods;
using ModCore.Storage;
using ModCore.Events.Interfaces.Game;
using dc.steam;
using dc.tool;
using Serilog;
using Path = System.IO.Path;
using ModCore.Modules;
using Hashlink.Proxy.Clousre;

// Only for the independent workspace copy. Steam networking remains available.
public sealed class LocalSaveIsolation : ModBase, IOnGameInit
{
    private bool active;
    public LocalSaveIsolation(ModInfo info) : base(info) { }
    public override void Initialize()
    {
        if (!System.IO.File.Exists(Path.Combine(FolderInfo.GameRoot.FullPath, "local-saves-only.flag")))
            throw new InvalidOperationException("LocalSaveIsolation requires the independent game-copy marker.");
        var hooks = HashlinkHooks.Instance;
        hooks.CreateHook("steam.$Cloud", "isEnabled", (Func<HashlinkClosure, bool>)(orig => false));
        hooks.CreateHook("steam.$Cloud", "isEnabledForApp", (Func<HashlinkClosure, bool>)(orig => false));
        hooks.CreateHook("steam.$Cloud", "enable", (Action<HashlinkClosure, bool>)((orig, enabled) => { }));
        hooks.CreateHook("steam.$Cloud", "exists", (Func<HashlinkClosure, dc.String, bool>)((orig, name) => false));
        hooks.CreateHook("steam.$Cloud", "read", (Func<HashlinkClosure, dc.String, dc.haxe.io.Bytes>)((orig, name) => null));
        hooks.CreateHook("steam.$Cloud", "write", (Func<HashlinkClosure, dc.String, dc.haxe.io.Bytes, bool>)((orig, name, data) => false));
        hooks.CreateHook("steam.$Cloud", "delete", (Func<HashlinkClosure, dc.String, bool>)((orig, name) => false));
        hooks.CreateHook("tool.$File", "getSteamCloudStatus", (Func<HashlinkClosure, bool?>)(orig => false));
        hooks.CreateHook("tool.$File", "canTransfer", (Func<HashlinkClosure, bool>)(orig => false));
        hooks.CreateHook("tool.$File", "transferCloudToLocal", (Func<HashlinkClosure, bool>)(orig => false));
        hooks.CreateHook("tool.$File", "transferLocalToCloud", (Func<HashlinkClosure, bool>)(orig => false));
        active = true;
        Log.Information("[LocalSaveIsolation] Cloud access and transfer disabled inside this game process.");
    }
    public void OnGameInit()
    {
        if (!active || Cloud.Class.isEnabled.Invoke() || Cloud.Class.isEnabledForApp.Invoke())
            throw new InvalidOperationException("LocalSaveIsolation cloud guard failed.");
        var actual = Path.GetFullPath(dc.tool.File.Class.PATH.ToString());
        var expected = Path.GetFullPath(FolderInfo.SaveRoot.FullPath);
        if (!string.Equals(actual.TrimEnd(Path.DirectorySeparatorChar), expected.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("LocalSaveIsolation save directory mismatch.");
        Log.Information("[LocalSaveIsolation] Verified local save directory and disabled cloud API.");
    }
}
