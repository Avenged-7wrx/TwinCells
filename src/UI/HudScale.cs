// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Size of our HUD plates against the game's text. ui.Text.onResize picks 12, 18, 24 or 36 px for Main.pixelScale below 3,
// 4, 6 and from 6. Main.onResize makes that scale 3 at 1920x1080, 4 at 2560x1440 and 6 at 3840x2160 (3 times the smaller
// window ratio, in quarter steps). The plates were drawn for the 18 px text of 1080p.
// The optional pixel font has other steps: 16, 24 and 40 px. It fits as well, but at 4K it is 11 % larger than the plate
// was drawn for.
namespace TwinCells.UI
{
    internal static class HudScale
    {
        /// <summary>A plate never gets smaller than its own size: smaller text still fits.</summary>
        internal static double For(double pixelScale) => pixelScale < 4 ? 1.0 : pixelScale < 6 ? 24.0 / 18.0 : 36.0 / 18.0;

        internal static double Current()
        {
            try { return For(dc.Main.Class.ME.pixelScale); }
            catch { return 1.0; }
        }
    }
}
