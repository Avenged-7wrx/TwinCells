using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using dc.en;
using dc.en.ltrap;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
// Decide from the lethal feet position before the mod creates its corpse or publishes
// PDOWN. Read the current LevelMap arrays instead of calling the unsafe native
// LevelMap.getGroundYr bridge. Only the lift support probe runs at history cadence.
public static class DownedAnchorPatch
{
    // M1 PIN (migration design 2.1 row 5): the base-release pin 378BE6B0 is deleted (TwinCells.dll is the base now).
    // M1 PIN: the hlboot pin A37869A3 is deleted (src/Startup/EnvironmentPins.cs checks hlboot once, at start-up).
    public const string Owner="CoopDownedAnchorFix.SupportedAnchor.20261109";
    static readonly object Gate=new();
    static volatile bool Published;
    static long Calls,Unsupported,Replaced,Unknown,Faults;
    static int GridUnavailableLogged,NoSafeGroundLogged;
    static readonly HashSet<Type> LoggedFaultTypes = new();
    static volatile string Last="";
    public static bool Ready=>Published;
    public static bool Disabled{get;private set;}
    public static string InitializationError{get;private set;}
    public static long Resolves=>Interlocked.Read(ref Calls);
    public static long UnsupportedAnchors=>Interlocked.Read(ref Unsupported);
    public static long Replacements=>Interlocked.Read(ref Replaced);
    public static long UnknownGrids=>Interlocked.Read(ref Unknown);
    public static long Errors=>Interlocked.Read(ref Faults);
    // One line describing the latest decision, for logs and tests.
    public static string LastDecision=>Last;

    // M1 PIN: the Hash helper (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.
    public static void Install()
    {
        lock(Gate)
        {
            if(Published)return;
            if(InitializationError!=null)throw new InvalidOperationException("Earlier downed anchor initialization failed: "+InitializationError);
            Harmony harmony=null;MethodInfo target=null;
            try
            {
                // M1 PIN (migration design 2.1 row 5, port review 5.3): the base-release check (assembly version
                // 0.5.1.0 and SHA-256 378BE6B0 of typeof(ModEntry).Assembly) is deleted: TwinCells.dll is the base now.
                // M1 PIN: the hlboot.dat check (A37869A3) is deleted: src/Startup/EnvironmentPins.cs checks it once.
                // (the three lines of that check and its throw are replaced by these comment lines, so lines keep SRC numbers)
                var mod=typeof(ModEntry);
                var byRef=typeof(double).MakeByRefType();
                target=(MethodInfo)HookHub.Method(mod,nameof(ModEntry.ResolveLocalDownedAnchor),typeof(Hero),typeof(double),typeof(double),byRef,byRef);
                if(target?.ReturnType!=typeof(void)||target.IsStatic)throw new InvalidOperationException("Pinned anchor resolver signature changed");
                Disabled=Environment.GetEnvironmentVariable("COOP_DOWNED_ANCHOR_DISABLE")=="1";
                harmony=new Harmony(Owner);
                HookHub.Patch(ModuleId.DownedAnchor,harmony,target,
                    prefix:HookHub.Prefix(typeof(DownedAnchorPatch),nameof(BeforeResolve)),
                    postfix:HookHub.Postfix(typeof(DownedAnchorPatch),nameof(AfterResolve)));
                var installed=Harmony.GetPatchInfo(target);
                if(installed==null||installed.Postfixes.Count(p=>p.owner==Owner)!=1||installed.Prefixes.Count(p=>p.owner==Owner)!=1)
                    throw new InvalidOperationException("Downed anchor patch was not installed exactly once");
                Published=true;
            }
            catch(Exception error)
            {
                Published=false;InitializationError=error.Message;
                if(harmony!=null&&target!=null)try{HookHub.Unpatch(ModuleId.DownedAnchor,harmony,target,HarmonyPatchType.All,Owner);}
                    catch(Exception rollback){InitializationError+="; rollback: "+rollback.Message;}
                throw;
            }
        }
    }

    // The original clears its damage context before returning, so read it first.
    // Never skips the original.
    static void BeforeResolve(ModEntry __instance,out bool __state)
    {
        __state=false;
        try
        {
            if(!Published||__instance==null)return;
            __state = __instance.HasRecentEnvironmentalDownedDamage;
        }
        catch{__state=false;}
    }

    readonly struct Grid
    {
        public readonly IntPtr Flags, Ground;
        public readonly int Width, Height;

        public Grid(IntPtr flags, IntPtr ground, int width, int height)
        {
            Flags = flags;
            Ground = ground;
            Width = width;
            Height = height;
        }

        public bool Read(int cx,int cy,out int flags,out double groundYr)
        {
            flags=0;groundYr=double.NaN;
            if(cx<0||cy<0||cx>=Width||cy>=Height)return false;
            int index=cx+cy*Width;
            flags=Marshal.ReadInt32(Flags,index*4);
            groundYr=BitConverter.Int64BitsToDouble(Marshal.ReadInt64(Ground,index*8));
            return true;
        }
    }
    static bool TryCapture(Hero hero, out Grid grid)
    {
        grid = default;
        if(hero==null||hero.HashlinkPointer==IntPtr.Zero||hero.destroyed)return false;
        var level=hero._level;if(level==null||level.HashlinkPointer==IntPtr.Zero||level.destroyed)return false;
        var map=level.map;if(map==null||map.HashlinkPointer==IntPtr.Zero)return false;
        var flags=map.collisions;var ground=map.groundYr;if(flags==null||ground==null)return false;
        int width=map.wid,height=map.hei;long cells=(long)width*height;
        if(width<=0||height<=0||cells>int.MaxValue/8||flags.length<cells||ground.length<cells)return false;
        var flagBytes = flags.bytes;
        var groundBytes = ground.bytes;
        if (flagBytes == IntPtr.Zero || groundBytes == IntPtr.Zero) return false;
        grid = new Grid(flagBytes, groundBytes, width, height);
        return true;
    }

    internal static bool HasLiftSupport(Hero hero, double x, double y)
    {
        try
        {
            return TryCapture(hero, out var grid) &&
                DownedAnchorRules.TryFeetCell(x, y, out int cx, out int cy, out double yr) &&
                grid.Read(cx, cy, out _, out double ground) &&
                grid.Read(cx, cy + 1, out int flags, out _) &&
                DownedAnchorRules.IsLiftSupport(flags, yr, ground);
        }
        catch { return false; }
    }
    static string F(double v)=>v.ToString("0.0",CultureInfo.InvariantCulture);

    // Trap geometry is separate from the tile collision grid. Treat an inactive spike
    // strip as hazardous too, since it can extend again before the player is revived.
    static List<DownedAnchorRules.TrapArea> CaptureTraps(Hero hero)
    {
        var traps = new List<DownedAnchorRules.TrapArea>();
        var entries = hero._level.entities;
        if (entries == null) throw new InvalidOperationException("Level trap list unavailable");
        int count = entries.length;
        for (int i = 0; i < count; i++)
        {
            if (entries.getDyn(i) is not LevelTrap trap || trap.destroyed) continue;
            double x = (trap.cx + trap.xr) * DownedAnchorRules.CellPx;
            double y = (trap.cy + trap.yr) * DownedAnchorRules.CellPx;
            double radius = trap is Spikes ? 0.0 : trap.radius;
            if (double.IsFinite(x) && double.IsFinite(y))
                traps.Add(new DownedAnchorRules.TrapArea(x, y, radius > 0.0 ? trap.hei : 0.0, radius));
        }
        return traps;
    }

    private sealed class HazardContext
    {
        private readonly ModEntry _mod;
        private readonly IntPtr _level;
        private readonly long _now;
        private readonly List<DownedAnchorRules.TrapArea> _traps;

        public HazardContext(ModEntry mod, Hero hero)
        {
            _mod = mod;
            _level = hero._level.HashlinkPointer;
            _now = Stopwatch.GetTimestamp();
            _traps = CaptureTraps(hero);
        }

        public bool Contains(double x, double y)
        {
            if (_mod.IsNearEnvironmentalDownedDamage(_level, _now, x, y)) return true;
            foreach (var trap in _traps)
                if (trap.Contains(x, y)) return true;
            return false;
        }
    }

    static string Describe(double legacyX, double legacyY, double deathX, double deathY,
        bool environmental, int samples, DownedAnchorRules.Decision decision) =>
        "original=" + F(legacyX) + "," + F(legacyY) + " support=" + decision.Original +
        " death=" + F(deathX) + "," + F(deathY) + " environmental=" + environmental +
        " samples=" + samples + " action=" + decision.Action + " final=" + F(decision.X) + "," + F(decision.Y) +
        " disabled=" + Disabled;

    static void AfterResolve(ModEntry __instance,Hero hero,double deathX,double deathY,ref double downedX,ref double downedY,bool __state)
    {
        if(!Published||__instance==null)return;
        Interlocked.Increment(ref Calls);
        var support = DownedAnchorRules.Support.Unknown;
        int sampleCount = 0;
        try
        {
            if(!ReferenceEquals(__instance,ModEntry.Instance)||!ReferenceEquals(hero,ModEntry.me))return;
            if(!TryCapture(hero, out var grid))
            {
                Interlocked.Increment(ref Unknown);
                var failure = new DownedAnchorRules.Decision(DownedAnchorRules.Action.NoSafeGround, downedX, downedY, support);
                string unavailable = Describe(downedX, downedY, deathX, deathY, __state, sampleCount, failure) + " failure=GridUnavailable";
                Last = unavailable;
                if (Interlocked.Exchange(ref GridUnavailableLogged, 1) == 0)
                    try { Serilog.Log.Warning("[CoopDownedAnchorFix] Preserved original anchor; level grid unavailable: {Decision}", unavailable); } catch { }
                return;
            }
            DownedAnchorRules.CellReader read = grid.Read;
            if (Disabled)
            {
                support = DownedAnchorRules.Classify(downedX, downedY, grid.Width, grid.Height, read);
                var legacy = new DownedAnchorRules.Decision(DownedAnchorRules.Action.Keep, downedX, downedY, support);
                string observed = Describe(downedX, downedY, deathX, deathY, __state, sampleCount, legacy);
                Last = observed;
                if (support == DownedAnchorRules.Support.Unsupported)
                {
                    Interlocked.Increment(ref Unsupported);
                    try { Serilog.Log.Warning("[CoopDownedAnchorFix] Unsupported downed anchor left unchanged: {Decision}", observed); } catch { }
                }
                else
                {
                    if (support == DownedAnchorRules.Support.Unknown)
                        Interlocked.Increment(ref Unknown);
                    try { Serilog.Log.Information("[CoopDownedAnchorFix] Downed anchor kept: {Decision}", observed); } catch { }
                }
                return;
            }

            bool unsafeDeath = hero.isOutOfGame;
            support = DownedAnchorRules.Classify(deathX, deathY, grid.Width, grid.Height, read);
            Func<double, double, bool> hazardous = new HazardContext(__instance, hero).Contains;
            DownedAnchorRules.Decision decision;
            if (DownedAnchorRules.CanKeep(support, deathX, deathY, unsafeDeath, hazardous))
                decision = new DownedAnchorRules.Decision(DownedAnchorRules.Action.Keep, deathX, deathY, support);
            else
            {
                var samples = __instance.DownedAnchorHistory(hero, deathX, deathY);
                sampleCount = samples.Count;
                decision = DownedAnchorRules.Recover(deathX, deathY, unsafeDeath, support, samples,
                    grid.Width, grid.Height, read, hazardous);
            }
            if (support == DownedAnchorRules.Support.Unknown) Interlocked.Increment(ref Unknown);
            if (support == DownedAnchorRules.Support.Unsupported) Interlocked.Increment(ref Unsupported);
            if (decision.Action == DownedAnchorRules.Action.NoSafeGround)
            {
                var fallback = new DownedAnchorRules.Decision(decision.Action, downedX, downedY, support);
                string exhausted = Describe(downedX, downedY, deathX, deathY, __state, sampleCount, fallback);
                Last = exhausted;
                if (Interlocked.Exchange(ref NoSafeGroundLogged, 1) == 0)
                    try { Serilog.Log.Warning("[CoopDownedAnchorFix] No safe downed ground found: {Decision}", exhausted); } catch { }
                return;
            }

            string line = Describe(downedX, downedY, deathX, deathY, __state, sampleCount, decision);
            bool recovered = decision.Action != DownedAnchorRules.Action.Keep;
            __instance.SetDownedAnchorRecovery(recovered);
            downedX = decision.X;
            downedY = decision.Y;
            Last = line;
            if (recovered) Interlocked.Increment(ref Replaced);
            try
            {
                if (!recovered)
                    Serilog.Log.Information("[CoopDownedAnchorFix] Downed anchor kept: {Decision}", line);
                else if (support == DownedAnchorRules.Support.Unsupported)
                    Serilog.Log.Information("[CoopDownedAnchorFix] Replaced unsupported downed anchor: {Decision}", line);
                else
                    Serilog.Log.Information("[CoopDownedAnchorFix] Selected safe downed anchor: {Decision}", line);
            }
            catch { }
        }
        catch(Exception error)
        {
            Type kind = error.GetBaseException().GetType();
            var failure = new DownedAnchorRules.Decision(DownedAnchorRules.Action.NoSafeGround, downedX, downedY, support);
            string failed = Describe(downedX, downedY, deathX, deathY, __state, sampleCount, failure) + " failure=" + kind.Name;
            Last = failed;
            Interlocked.Increment(ref Faults);
            bool first;
            lock (Gate) first = LoggedFaultTypes.Add(kind);
            if (first)
                try { Serilog.Log.Warning("[CoopDownedAnchorFix] Preserved original anchor; check failed: {Error} {Decision}",
                    error.GetBaseException().Message, failed); } catch { }
        }
    }
}
