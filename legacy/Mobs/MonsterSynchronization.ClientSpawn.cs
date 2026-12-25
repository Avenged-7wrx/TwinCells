using System;
using System.Collections.Generic;
using System.Reflection;
using dc;
using dc.en;
using dc.pr;
using ModCore.Utilities;

// The dc namespace exposes a Haxe `Type` class, which collides with System.Type on every
// reflection declaration in this file. An alias binds the name explicitly and takes precedence
// over both namespace imports, so `using dc;` can stay for Level.
using Type = System.Type;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Client-side replica creation for mobs that exist only on the host.
    /// </summary>
    /// <remarks>
    /// MOBREG can only ever BIND a NetId to a mob the client already has. Level-bootstrap mobs are
    /// fine because both peers generate the same level, but anything the host spawns at runtime —
    /// malaise waves, summons, elite replacements — has no local counterpart, so the registration is
    /// dropped and the enemy is invisible to the second player.
    ///
    /// This builds the missing replica by runtime class name. The host's type signature is
    /// "typeId|RuntimeClass"; the runtime class is a real Haxe-backed type in the generated
    /// GameProxy assembly, so it can be resolved by name and constructed the same way the mod
    /// already constructs a GhostKing: (Level, int x, int y) then init().
    ///
    /// The spawned replica is a puppet like every other client mob — client AI stays locked and the
    /// host remains authoritative for position, HP, state and death. Resolution is cached per type.
    /// The registry, manifest and tombstone share a construction failure budget per host ID.
    /// </remarks>
    public partial class MobsSynchronization
    {
        private static readonly Dictionary<string, Type?> s_clientSpawnTypeCache = new(StringComparer.Ordinal);
        private static long s_clientSpawnAttempts;
        private static long s_clientSpawnSucceeded;

        // Keep both helpers here. OptClient binds the later IsSyncMobByType lambda by its ordinal.
        // Propagate init and attachment errors to the factory that owns the partial actor.
        private static void InitClientReplica(Mob actor, Level level)
        {
            actor.GetType().GetMethod("init", Type.EmptyTypes)!.Invoke(actor, null);
            actor.set_level(level); // #790 is a no-op if the constructor already attached it.
            RequireReplicaInit(actor, level);
        }

        private static void RequireReplicaInit(Mob actor, Level level)
        {
            if (!IsInitializedReplica(actor, level))
                throw new InvalidOperationException("Incomplete replica");
        }

        /// <summary>
        /// Extracts the runtime class portion of a host type signature ("typeId|RuntimeClass").
        /// </summary>
        private static string ExtractRuntimeClassKey(string? typeSignature)
        {
            if (string.IsNullOrWhiteSpace(typeSignature))
                return string.Empty;

            var pipe = typeSignature.LastIndexOf('|');
            if (pipe >= 0 && pipe + 1 < typeSignature.Length)
                return typeSignature[(pipe + 1)..].Trim();

            return typeSignature.Trim();
        }

        private static Type? ResolveMobRuntimeType(string runtimeClass)
        {
            if (string.IsNullOrWhiteSpace(runtimeClass))
                return null;

            lock (s_clientSpawnTypeCache)
            {
                if (s_clientSpawnTypeCache.TryGetValue(runtimeClass, out var cached))
                    return cached;
            }

            Type? found = null;
            try
            {
                // Scoped to the assembly that already provided the Mob base type. A full
                // AppDomain scan with GetTypes() would force every type in every loaded assembly
                // to resolve, which is both slow and risky next to a Hashlink-backed proxy.
                found = FindMobTypeInAssembly(typeof(Mob).Assembly, runtimeClass);
            }
            catch
            {
                found = null;
            }

            lock (s_clientSpawnTypeCache)
            {
                s_clientSpawnTypeCache[runtimeClass] = found;
            }

            return found;
        }

        private static Type? FindMobTypeInAssembly(Assembly assembly, string runtimeClass)
        {
            try
            {
                foreach (var type in assembly.GetTypes())
                {
                    if (type.IsAbstract || !typeof(Mob).IsAssignableFrom(type))
                        continue;
                    if (!string.Equals(type.Name, runtimeClass, StringComparison.Ordinal))
                        continue;

                    return type;
                }
            }
            catch
            {
                // A partially-loaded assembly can throw on GetTypes; treat as no match.
            }

            return null;
        }

        /// <summary>
        /// Finds a usable replica constructor.
        /// </summary>
        /// <remarks>
        /// Concrete mobs do NOT expose <c>dc.Entity</c>'s <c>(Level, int, int)</c> shape. The real
        /// signatures are <c>dc.en.Mob(Level, int x, int y, string kind, int dmgTier, int lifeTier)</c>
        /// and, for typical subclasses such as Zombie or MamaTick,
        /// <c>(Level, int x, int y, int dmgTier, int lifeTier)</c>. Only the base Entity declares the
        /// three-argument form, so demanding it matched essentially no real mob type and every
        /// dynamic spawn failed with "no_ctor" - which is why malaise/summoned enemies existed on the
        /// host only. Accept any constructor that begins with (Level, int, int) and whose remaining
        /// parameters can be defaulted, preferring the one with fewest extras. A Haxe string among them is the kind
        /// (the worms of a WormZombie, #20897). An owner or an item is refused: such an actor belongs to somebody.
        /// </remarks>
        private static ConstructorInfo? ResolveMobReplicaConstructor(Type mobType)
        {
            ConstructorInfo? best = null;
            var bestExtraCount = int.MaxValue;

            ConstructorInfo[] ctors;
            try
            {
                ctors = mobType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch
            {
                return null;
            }

            foreach (var ctor in ctors)
            {
                var parameters = ctor.GetParameters();
                if (parameters.Length < 3)
                    continue;
                if (parameters[0].ParameterType != typeof(Level))
                    continue;
                if (parameters[1].ParameterType != typeof(int) || parameters[2].ParameterType != typeof(int))
                    continue;

                var usable = true;
                for (var i = 3; i < parameters.Length; i++)
                {
                    var parameterType = parameters[i].ParameterType;
                    if (parameterType.IsValueType || parameterType == typeof(string) || parameterType == typeof(dc.String))
                        continue;

                    usable = false;
                    break;
                }

                if (!usable)
                    continue;

                var extraCount = parameters.Length - 3;
                if (extraCount >= bestExtraCount)
                    continue;

                bestExtraCount = extraCount;
                best = ctor;
            }

            return best;
        }

        private static object?[] BuildMobReplicaConstructorArgs(ConstructorInfo ctor, Level level, int cx, int cy, string kind)
        {
            var parameters = ctor.GetParameters();
            var args = new object?[parameters.Length];
            args[0] = level;
            args[1] = cx;
            args[2] = cy;
            // Every constructor asks for the damage tier and the life tier, in this order, and for no other integer
            // behind the cell. The replica's own blow hurts the guest's hero, and it counts with the damage tier
            // (AttackData.init #1802, Const.scaleMobValueToTier #5962): with tier 1 it is a tenth of the real one in a
            // late level. The row does not name the tiers. The game bears its enemies with those of the level or of
            // the parent, so take the level's, as BossPartBindings does.
            var tiers = level.map is { } map ? new[] { map.mobDmgTier, map.mobLifeTier } : new int[2];
            var tier = 0;

            for (var i = 3; i < parameters.Length; i++)
            {
                // The flags only seed local visuals. The replica's AI is locked
                // and the host overwrites life/maxLife on the first authoritative state, so defaults
                // never decide anything the second player can observe. The kind is the entry of the mob
                // table: Mob.init reads the skills and the sprite of the enemy there.
                var parameter = parameters[i];
                if (parameter.HasDefaultValue)
                {
                    args[i] = parameter.DefaultValue;
                    continue;
                }

                var parameterType = parameter.ParameterType;
                args[i] = parameterType == typeof(int) && tier < tiers.Length ? tiers[tier++] :
                    parameterType.IsValueType ? Activator.CreateInstance(parameterType) :
                    parameterType == typeof(dc.String) ? kind.AsHaxeString() : null;
            }

            return args;
        }

        /// <summary>
        /// Creates a client replica for a host-only mob. Returns null when the type cannot be built.
        /// </summary>
        /// <param name="x">Host world position in PIXELS, as carried by MOBREG.</param>
        /// <param name="y">Host world position in PIXELS, as carried by MOBREG.</param>
        private static Mob? TryCreateClientMobReplica(string? typeSignature, double x, double y)
            => CreateClientMobReplica(typeSignature, x, y, out _);
    }
}
