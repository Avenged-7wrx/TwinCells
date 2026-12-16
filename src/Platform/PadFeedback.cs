// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Platform;

[Flags]
internal enum PadFeedback : byte { None = 0, Triggers = 1, Motors = 2 }
