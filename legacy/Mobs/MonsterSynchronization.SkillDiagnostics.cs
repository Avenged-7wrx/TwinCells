// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using dc;
using dc.tool.skill;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // Keep new members after RegistryCore in compile order. OptClient
        // binds the compiler-generated IsSyncMobByType lambda by its name.
        private static readonly HashSet<(IntPtr Body, int Uid, string Skill)> reportedPrepareFailures = new();

        private static void ReportPrepareFailure(OldSkill skill, Entity? owner, Exception error)
        {
            if (reportedPrepareFailures.Count >= 64) return;
            string id;
            try
            {
                owner ??= skill?.owner;
                id = skill?.id?.ToString() ?? "(missing)";
            }
            catch (Exception) { id = "(unreadable)"; }
            int uid = owner?.__uid ?? 0;
            if (reportedPrepareFailures.Add((owner?.HashlinkPointer ?? IntPtr.Zero, uid, id)))
                Log.Warning("[NetMod] Native prepare refused skill={Skill} owner={Owner} uid={Uid} error={Error} {Reason}",
                    id, owner?.GetType().Name ?? "(missing)", uid, error.GetType().Name,
                    error.Message.Replace('\r', ' ').Replace('\n', ' '));
        }
    }
}
