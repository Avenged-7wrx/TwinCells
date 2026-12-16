using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using ModCore.Mods;

// CoopPadFix (Alpha2 unit U5; PLAN-ALPHA2.md issue 7; owner decisions OD5 and Q6): the D-pad moves the hero (the game's
// own "D-Pad function" option set to Movement on new copies and switched once on existing ones) and a DualSense is
// auto-detected for PlayStation glyphs. The manual override is the game's own Settings > Video > Icons > "Icons used".
// Add-on only: no base-mod method is patched; three DCCM native hooks (PadFixHooks.cs). GameProxy members are pinned
// symbolically (PadProxyFingerprint.cs), the native game by its hlboot.dat.
// Switches: COOP_PAD_DISABLE=1 (nothing installed), COOP_PAD_DPAD_DISABLE=1 (no D-pad change),
// COOP_PAD_GLYPHS_DISABLE=1 (pad names unchanged); the pack row switch COOP_PACK_PAD_DISABLE comes with integration.
// Log prefix [CoopPadFix]; one "... ready" line at install, "Initialization failed: <reason>" (ERR) when it cannot install.
public sealed class CoopPadFix : TwinCells.Platform.IRollbackAware
{
    // M1 PIN (migration design 2.1 row 27): the hlboot pin A37869A3 is deleted (src/Startup/EnvironmentPins.cs checks hlboot once, at start-up).
    static readonly object InitGate=new object();
    static bool InstallAttempted;
    internal static TwinCells.Platform.ModuleContext Context;// M1 ENTRY + CTX (migration design 1.3; D-M1-16): no ModBase and no (ModInfo) constructor; ModuleTable row 27 creates the entry, sets this context and ModuleHost calls Initialize

    public void Initialize()
    {
        lock(InitGate)
        {
            if(!PadFixStatus.Ready)
                TwinCells.Platform.ModuleHost.SetFrameEnabled(TwinCells.Platform.ModuleId.Pad, false);
            if(PadFixStatus.Ready||PadFixStatus.Disabled)return;
            if(InstallAttempted)throw new InvalidOperationException("CoopPadFix initialization previously failed");
            InstallAttempted=true;
            if(PadFixRules.SwitchSet(Environment.GetEnvironmentVariable(PadFixRules.PartSwitch)))
            {PadFixStatus.Disabled=true;PadFixLog.Info("Disabled by "+PadFixRules.PartSwitch);return;}
            bool dpad=!PadFixRules.SwitchSet(Environment.GetEnvironmentVariable(PadFixRules.DpadSwitch));
            bool glyphs=!PadFixRules.SwitchSet(Environment.GetEnvironmentVariable(PadFixRules.GlyphSwitch));
            try
            {
                PadFixStatus.ProxyCheck="core";// M1 PIN + PROXYV + D-M1-12: VerifyPinnedFiles (hlboot pin, PadProxyCompatibility.ValidateLoaded, which set ProxyCheck raw/symbolic) is deleted; the ready line's proxy= prints core
                string probe=Environment.GetEnvironmentVariable("COOP_PROBE");
                string statePath=PadFixRules.StatePath(probe=="1"?null:Context.DataRoot,Environment.CurrentDirectory,probe,Environment.GetEnvironmentVariable(PadFixRules.QaStateVariable));
                PadFixStatus.StatePath=statePath;
                PadFixHooks.Install(statePath,dpad,glyphs);
                DualSenseHooks.Install();
                PadFixStatus.Ready=true;
                PadFixLog.Info("D-pad default and DualSense glyph detection ready: dpad="+(dpad?"on":"off by "+PadFixRules.DpadSwitch)
                    +" glyphs="+(glyphs?"on":"off by "+PadFixRules.GlyphSwitch)+" padLog=on proxy="+PadFixStatus.ProxyCheck+" state="+statePath);
            }
            catch(Exception ex)
            {
                PadFixStatus.InitError=ex.ToString();
                DualSenseHooks.Uninstall();
                try{PadFixHooks.Uninstall();}catch{}
                PadFixLog.Error("Initialization failed: "+Innermost(ex));
                throw;
            }
        }
    }
    // M1 PIN (migration design 2.1 row 27, port review 2.3): VerifyPinnedFiles is deleted. It checked hlboot.dat (A37869A3,
    // checked once at start-up by src/Startup/EnvironmentPins.cs) and threw "CoopPadFix requires the pinned 35.13.5 native
    // game (hlboot.dat A37869A3)"; M1 PROXYV: its PadProxyCompatibility.ValidateLoaded(proxy) call goes with the per-part
    // GameProxy verifier (1.7). These comment lines keep the SRC line numbers.
    //
    //
    //
    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    // M1 CTX (migration design 1.3, D-M1-16): DataRoot(ModInfo), the reflective read of ModInfo.ModDataRoot.FullPath (throwing
    // "ModInfo.ModDataRoot unavailable" when empty), is deleted: Initialize reads Context.DataRoot, TwinCells' data root
    // that ModuleHost hands over (or the old CoopPack / CoopPadFix folder that holds the marker, D-M1-16).
    //
    //
    //
    //
    //
    //
    public void OnFrameUpdate(double dt) => DualSenseHooks.Frame(dt);

    void TwinCells.Platform.IRollbackAware.AfterRollback() => DualSenseHooks.Uninstall();

    static string Innermost(Exception e)
    {
        while((e is TargetInvocationException||e is TypeInitializationException)&&e.InnerException!=null)e=e.InnerException;
        return e.Message;
    }
}
