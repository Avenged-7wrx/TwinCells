using System;
using System.Reflection;
using dc.en.mob;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Game = dc.pr.Game;
using Sync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public sealed partial class CoreQaExtras
{
    sealed class FightSession(string role, Action<string> log) : B11Session(role,log,1200)
    {
        readonly Harmony hooks = new("TwinCells.QA.B11.Boss");
        readonly MethodInfo lastPhase = typeof(BossStateSync).GetMethod("TryGetLastAppliedBossPhase",S);
        readonly MethodInfo phase = typeof(BossStateSync).GetMethod("GetBossPhase",S);
        string arena, type;
        IntPtr origin, floor;
        BossTrial fight;
        long arrival;
        int? dead;

        internal override void Begin(JObject r)
        {
            type = (string)r["boss"];
            fight = new BossTrial(type,Role,Log);
            arena = fight.Arena;
            var hero = Game.Class.ME.hero;
            var level = hero._level;
            if (level.map.id.ToString() != (string)r["level"]) throw new InvalidOperationException("Origin changed");
            origin = level.HashlinkPointer;
            arrival = Environment.TickCount64 + 120000;
            // Observe the completed native override, not a despawn, an HP
            // threshold, a blocked client onDie or a cinematic setting life=1.
            hooks.Patch(typeof(Sync).GetMethod("RunStoryDeath",S),
                postfix:new HarmonyMethod(typeof(FightSession),nameof(Died)));
            fight.Enter(level.map.id.ToString(),(string)r["destination"],() => {
                var exit = ExitAt(level,r);
                if (!AtExit(exit,hero)) throw new InvalidOperationException("Place the local hero at the selected exit");
                exit.onActivate(hero,false);
            });
            Log($"boss armed role={Role} type={type} destination={arena}");
        }

        static void Died(dc.en.Mob __0)
        {
            if (active is not FightSession f || !B11.Enabled || __0 is not Boss boss || boss.GetType().Name != f.type)
                return;
            try
            {
                if (f.Allowed && (boss.destroyed || boss.onDieDone)) f.dead = boss.__uid;
            }
            catch (Exception ex) { f.Log("boss death unreadable " + ex.GetType().Name); }
        }

        void Approach(dc.en.Hero hero, Boss boss)
        {
            // Use the entry side of a real walkable platform inside the boss
            // room. Do not alter invulnerability, AI, cinematic or damage state.
            var map = hero._level.map;
            int side = hero.cx <= boss.cx ? -1 : 1;
            var room = map.getRoomAt(boss.cx,boss.cy);
            if (room != null)
            {
                foreach (int distance in Host ? new[]{3,4,5,-3,-4,-5} : new[]{5,4,3,-5,-4,-3})
                {
                    int x = boss.cx + side*distance;
                    if (x < 1 || x >= map.wid-1) continue;
                    int y = map.getGroundY(x,boss.cy);
                    // Native getGroundY scans from the next row. Scanning
                    // from y-2 also checks clearance at the head and feet.
                    if (y < 2 || y >= map.hei-1 || Math.Abs(y-boss.cy)>3 ||
                        map.getRoomAt(x,y)?.HashlinkPointer != room.HashlinkPointer ||
                        map.getGroundY(x,y-2) != y) continue;
                    hero.setPosCase(x,y,0.5,1.0);
                    hero.dx = hero.dy = hero.bdx = hero.bdy = 0;
                    typeof(ModEntry).GetMethod("RequestLocalCameraRefollow",I)?.Invoke(ModEntry.Instance,new object[]{"b11-boss"});
                    Log($"boss approach role={Role} x={x} y={y}");
                    return;
                }
            }
            Log($"boss approach role={Role} manual=True reason=no-checked-platform");
        }

        Boss Find(dc.pr.Level level)
        {
            bool Matches(Boss b) => b is { destroyed:false, onDieDone:false } && b.GetType().Name == type &&
                b._level?.HashlinkPointer == floor;
            if (Matches(level.boss)) return level.boss;
            Boss found = null;
            for (int i=0; i<level.entities.length; i++)
                if (level.entities.getDyn(i) is Boss b && Matches(b))
                {
                    if (found != null) return null;
                    found = b;
                }
            return found;
        }

        internal override bool Frame()
        {
            var game = Game.Class.ME;
            var level = game?.curLevel;
            if (level == null || level.destroyed || level.map?.initDone != true || level.map.id?.ToString() != arena)
            {
                if (floor != IntPtr.Zero || Environment.TickCount64 >= arrival ||
                    level is { destroyed:false, map.initDone:true } && level.HashlinkPointer != origin)
                    throw new InvalidOperationException("Unexpected arena");
                return false;
            }
            if (floor == IntPtr.Zero) floor = level.HashlinkPointer;
            if (floor != level.HashlinkPointer) throw new InvalidOperationException("Arena replaced");
            Boss boss = Find(level);
            if (boss == null)
            {
                if (dead.HasValue) fight.Death(dead.Value);
                if (!fight.Ended && !fight.Started && Environment.TickCount64 >= arrival)
                    throw new InvalidOperationException("Boss unavailable");
                return fight.Ended;
            }
            dead = null; // a live phase successor takes precedence over a retired actor
            int hp = boss.life;
            // Only some replicas follow the host's bossLevel (FollowBossLevel), and a scene can hold that up.
            // Read the last consumed host phase when there is one.
            object[] args = { boss,0 };
            int stage = !Host && (bool)lastPhase.Invoke(null,args)
                ? (int)args[1] : (int)(phase.Invoke(null,new object[]{boss}) ?? boss.bossLevel);
            bool cine = game.curCine != null || !Living(game.hero);
            fight.Sample(boss.__uid,hp,stage,boss.combatStarted(),cine,() => Approach(game.hero,boss));
            return false;
        }

        internal override void Close() => hooks.UnpatchSelf();
    }
}
