// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The production rows of HookHub's two breadcrumb patches (migration design 1.4 rule 4, 2.2 rows 1 and 2; batch M1 B5a). They
// name legacy members (DeadBase) by typed designators, so they live apart from src/Platform/HookHub.Breadcrumbs.cs, in the
// folder the platform suites do not compile (as ModuleTable.Parts.cs, handover G3-P-2): there the partial method has no
// body and HookHub has no production row. Each resolver runs only when its own module patches that target (inside
// HookHub.InstallPatch), so a missing member fails that module, never HookHub's type initialisation (JIT isolation).
//   row 1 CorpseRotation: prefix p1.pin.target on DeadBase.PinAnchoredGroundedCorpse(HeroDeadCorpse), the target of part 1's
//   postfix CorpseRotationPatch.AfterPin (port review 3.8: before the legacy pin body).
//   row 2 DeadCamera: prefix p2.ensure.enter and finalizer p2.ensure.exit on DeadBase.EnsureViewportTracksHero(Boolean), the
//   target of part 2's transpiler DeadCameraPatch.ReplaceTarget (port review 4.8: around the legacy body and its
//   native viewport.track call).
using System.Collections.Generic;

namespace TwinCells.Platform
{
    public static partial class HookHub
    {
        static partial void ProductionBreadcrumbs(List<BreadcrumbRow> rows)
        {
            rows.Add(new BreadcrumbRow(ModuleId.CorpseRotation,
                () => Method(typeof(DeadCellsMultiplayerMod.DeadBase), nameof(DeadCellsMultiplayerMod.DeadBase.PinAnchoredGroundedCorpse), typeof(dc.en.HeroDeadCorpse)),
                "p1.pin.target", null));
            rows.Add(new BreadcrumbRow(ModuleId.DeadCamera,
                () => Method(typeof(DeadCellsMultiplayerMod.DeadBase), nameof(DeadCellsMultiplayerMod.DeadBase.EnsureViewportTracksHero), typeof(bool)),
                "p2.ensure.enter", "p2.ensure.exit"));
        }
    }
}
