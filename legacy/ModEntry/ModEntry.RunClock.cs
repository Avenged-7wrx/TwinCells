using System.Diagnostics;
using dc.pr;
using ModCore.Utilities;
using TwinCells.Diagnostics;
using TwinCells.Network;

namespace DeadCellsMultiplayerMod
{
    // NET13-GAMEFIX D5. The guest's GameData.gameTimeS follows the host's (rules: src/Network/RunClock.cs). Only the malaise keeps to
    // the time that this PC has counted, so his own shop stops it as offline, and the host's shop does not.
    public partial class ModEntry
    {
        // Whether the clock of the followed host runs. The guest's own shop or scene would write "[Pause]" over a running clock.
        private static bool? s_hostClockRuns;
        private static bool s_drawingHud;
        private static bool s_runClockOff;

        private static class ClockLog
        {
            internal static readonly PerfCounters.Counter Cuts = new("cuts");
            internal static readonly PerfCounters.Histogram Behind = new("nativeOffMs");
            static ClockLog() => PerfCounters.Register("CLOCK", Cuts, Behind);
        }

        private static void InstallRunClockHooks()
        {
            dc.ui.Hook_HUD.postUpdate += Hook_HUD_postUpdate;
            Hook_Game.isGameTimeRunning += Hook_Game_isGameTimeRunning;
            Extensions113.MarkReady(Extension113.RunClock1);
        }

        private static void Hook_HUD_postUpdate(dc.ui.Hook_HUD.orig_postUpdate orig, dc.ui.HUD self)
        {
            s_drawingHud = true;
            try { orig(self); }
            finally { s_drawingHud = false; }
        }

        private static bool Hook_Game_isGameTimeRunning(Hook_Game.orig_isGameTimeRunning orig, Game self) =>
            s_drawingHud && s_hostClockRuns is { } runs ? runs : orig(self);

        private static void TickRunClock(NetNode? net)
        {
            s_hostClockRuns = null;
            if (s_runClockOff || net is not { IsAlive: true }) return;
            try
            {
                if (Game.Class.ME is not { destroyed: false, data: { } data } game) return;
                if (net.IsHost) TellRunClock(net, game, data);
                else FollowRunClock(net, game, data);
            }
            catch (Exception ex)
            {
                // The game's own clock goes on.
                s_runClockOff = true;
                Extensions113.Withdraw(Extension113.RunClock1);
                Serilog.Log.Warning(ex, "[NetMod][Clock] The guest no longer follows the host's run clock");
            }
        }

        private static void TellRunClock(NetNode net, Game game, dc.tool.GameData data)
        {
            if (game.curLevel == null) return;
            var clock = net.RunClock;
            long now = Stopwatch.GetTimestamp();
            double seconds = data.gameTimeS;
            // Only a clock that has not moved since the last frame is a question for the game.
            bool running = seconds > clock.Sent && clock.Sent >= 0 || clock.SentRunning && game.isGameTimeRunning();
            bool other = seconds < clock.Sent;      // a restart or a loaded save
            clock.Sent = seconds;
            int rows = data.gameTimePerLevel?.length ?? 0;
            bool news = clock.Served && (other || running != clock.SentRunning || rows != clock.TableRows);
            if (!news && now < clock.NextBeat) return;
            clock.NextBeat = now + Stopwatch.Frequency;
            clock.SentRunning = running;
            if (!net.WantsRunClock)
            {
                clock.Served = false;
                return;
            }
            bool full = !clock.Served || other || rows != clock.TableRows || --clock.TableBeat <= 0;
            net.SendRunClock(seconds, running, full ? ReadLevelTimes(data) : null);
            clock.Served = true;
            clock.TableRows = rows;
            if (full) clock.TableBeat = 10;
        }

        private static (string Level, double End)[]? ReadLevelTimes(dc.tool.GameData data)
        {
            if (data.gameTimePerLevel is not { length: > 0 } rows) return null;
            var table = new List<(string, double)>(rows.length);
            for (int i = 0; i < rows.length; i++)
                if (rows.getDyn(i) is Hashlink.Virtuals.virtual_id_t_ row && row.id?.ToString() is { } id && RunClockBeat.IsLevel(id))
                    table.Add((id, row.t));
            return table.Count == 0 ? null : table.ToArray();
        }

        private static void FollowRunClock(NetNode net, Game game, dc.tool.GameData data)
        {
            var clock = net.RunClock;
            if (!clock.Heard || net.RestartPending) return;
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            // The link outlives a run. What the host said about the last one is not the time of the next.
            if (!net.OwnRun(clock.Run, clock.Sequence, clock.Restart) || clock.Silent(now))
            {
                clock.Forget();
                return;
            }
            if (clock.World != data.HashlinkPointer) clock.Enter(data.HashlinkPointer);
            double native = data.gameTimeS;
            double seconds = clock.Step(now, native, out bool cut);
            ClockLog.Behind.Observe(Math.Abs(seconds - native) * 1000);
            var table = clock.TakeTable();
            if (cut)
            {
                ClockLog.Cuts.Add();
                Serilog.Log.Information("[NetMod][Clock] The run clock is the host's now: {Host} s, here it was {Own} s", Math.Round(seconds, 1), Math.Round(native, 1));
            }
            if (table != null) WriteLevelTimes(game, data, table, cut);
            data.gameTimeS = seconds;
            // The malaise takes what the clock has gained since its last look (Hero.updateInfection) and asks nothing else. So its mark
            // moves with the clock, and only the native count of this PC is between the two.
            if (game.hero is { oldTime: > 0 } hero) hero.oldTime += seconds - native;
            s_hostClockRuns = clock.Running;
        }

        // The game writes a row with the clock of the moment (GameData.saveLevelGameTime). The floor on which this player stands gets
        // its row when he leaves it.
        private static void WriteLevelTimes(Game game, dc.tool.GameData data, (string Level, double End)[] table, bool cut)
        {
            var here = game.curLevel?.map?.id?.ToString();
            double start = 0;
            foreach (var (level, end) in table)
            {
                if (level == here) continue;
                data.gameTimeS = end;
                data.saveLevelGameTime(level.AsHaxeString());
                start = Math.Max(start, end);
            }
            if (cut && here != null && table[^1].Level != here && game.user?.userStats?.speedrunData is { } speedrun)
                speedrun.previousLevelTime = start;
        }
    }
}
