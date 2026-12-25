using System;
using System.Runtime.InteropServices;
using dc.hxsl;
using HaxeProxy.Runtime;
using HaxeProxy.Runtime.Internals;
using HaxeProxy.Runtime.Internals.Cache;
using Hashlink.Marshaling;
using MonoMod.RuntimeDetour;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private sealed partial class ClientMobDraw
        {
            private static partial class MaterialCache
            {
                // Behind a collection of the game's memory the same native object can come under another managed wrapper for good (KnownReplica).
                // Compared by reference, the file cache or the driver would then be a new one on every floor, and all materials would start again.
                private static bool Same(HaxeProxyBase? a, HaxeProxyBase? b) => ReferenceEquals(a, b) ||
                    a != null && b != null && a.HashlinkPointer != 0 && a.HashlinkPointer == b.HashlinkPointer;

                // Cache.link on the pinned x64 VM takes two object pointers and returns one.
                // MonoMod binds the original once. Ordinary links never marshal an HL proxy.
                [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
                private delegate nint Link(nint cache, nint chain);
                private delegate nint GuardLink(Link original, nint cache, nint chain);
                private static NativeHook? adapter;
                private static nint bootCheck;
                private static int listShader, listNext, shaderSource, shaderInstance, shaderPriority, instanceId;

                private static int Offset(HaxeProxyBase sample, string field)
                {
                    ObjFieldInfoCache info = default;
                    HaxeProxyHelper.GetFieldById<object>(sample, field, ref info);
                    return info.offset > 0 ? checked((int)info.offset) : throw new InvalidOperationException(field);
                }

                private static nint LinkEntry() => HashlinkMarshal.FindFunction("hxsl.Cache", "link").EntryPointer;

                private static void InstallAdapter(Shader carrier, CacheFile cache, ShaderList stock, RuntimeShader resident)
                {
                    var node = new ShaderList(carrier, null);
                    listShader = Offset(node, "s");
                    listNext = Offset(node, "next");
                    shaderSource = Offset(carrier, "shader");
                    shaderInstance = Offset(carrier, "instance");
                    shaderPriority = Offset(carrier, "priority");

                    instanceId = Offset(carrier.instance, "id");
                    nint entry = LinkEntry();
                    var hook = new NativeHook(entry, (GuardLink)Select);
                    try
                    {
                    // Enter the real trampoline under loading cover on a known stock key.
                        var link = Marshal.GetDelegateForFunctionPointer<Link>(entry);
                        if (link(cache.HashlinkPointer, stock.HashlinkPointer) != resident.HashlinkPointer)
                            throw new InvalidOperationException("The resident shader changed during hook installation.");
                        adapter = hook;
                    }
                    catch { hook.Dispose(); throw; }
                }

                private static void CheckBootLink(Material material, Ready ready)
                {
                    var link = Marshal.GetDelegateForFunctionPointer<Link>(LinkEntry());
                    bootCheck = material.Chain.HashlinkPointer;
                    try
                    {
                        if (link(owner!.HashlinkPointer, bootCheck) != ready.Runtime.HashlinkPointer)
                            throw new InvalidOperationException("Boot shader did not return its resident program");
                    }
                    finally { bootCheck = 0; }
                }

                private static long ReadStage(ref nint node)
                {
                    if (node == 0) return -1;
                    nint s = Marshal.ReadIntPtr(node, listShader);
                    node = Marshal.ReadIntPtr(node, listNext);
                    if (s == 0) return -2;
                    var instance = Marshal.ReadIntPtr(s, shaderInstance);
                    return instance == 0 ? -2 : Stage(Marshal.ReadInt32(instance, instanceId), Marshal.ReadInt32(s, shaderPriority));
                }

                // Output + Base2d + carrier + at most eight effects in the pinned catalog.
                private readonly record struct Key(long Output, long Base, long C, long D, long E, long F,
                    long G, long H, long I, long J, long K)
                {
                    internal long At(int i) => i switch {
                        0 => Output, 1 => Base, 2 => C, 3 => D, 4 => E, 5 => F, 6 => G, 7 => H,
                        _ => throw new ArgumentOutOfRangeException(nameof(i))
                    };
                    internal Key Instances => new(Output >> 32, Base >> 32, C >> 32, D >> 32, E >> 32,
                        F >> 32, G >> 32, H >> 32, I >> 32, J >> 32, K >> 32);
                    internal Key Priorities => new((int)Output, (int)Base, (int)C, (int)D, (int)E,
                        (int)F, (int)G, (int)H, (int)I, (int)J, (int)K);
                }

                private static bool ReadKey(nint n, out Key key)
                {
                    key = new(ReadStage(ref n), ReadStage(ref n), ReadStage(ref n), ReadStage(ref n),
                        ReadStage(ref n), ReadStage(ref n), ReadStage(ref n), ReadStage(ref n),
                        ReadStage(ref n), ReadStage(ref n), ReadStage(ref n));
                    return n == 0;
                }

                private static nint Select(Link original, nint cache, nint chain)
                {
                    expectedDraw = null;
                    nint source = program!.HashlinkPointer;
                    nint previous = 0;
                    for (nint node = chain; node != 0;)
                    {
                        nint shader = Marshal.ReadIntPtr(node, listShader);
                        nint next = Marshal.ReadIntPtr(node, listNext);
                        if (shader == 0 || Marshal.ReadIntPtr(shader, shaderSource) != source) previous = node;
                        else
                        {
                            if ((applied != null || chain == bootCheck) && cache == owner?.HashlinkPointer)
                            {
                                if (ReadKey(chain, out var key) && prepared.TryGetValue(key, out var ready) &&
                                    Same(dc.h3d.Engine.Class.CURRENT.driver, ownerDriver))
                                {
                                    try
                                    {
                                        if (IsResident(ready))
                                        {
                                            hits++;
                                            if (ready.Witness is { } w && System.Threading.Volatile.Read(ref reporting)) RecordLink(ready, w, shader);
                                            return ready.Runtime.HashlinkPointer;
                                        }
                                    }
                                    catch { } // A retired driver or program must take the stock path.
                                }
                            }
                            // Unlink every rejected carrier before entering stock, even an orphan
                            // from a previous draw. The sprite head may alias a different list node.
                            if (previous == 0) chain = next;
                            else Marshal.WriteIntPtr(previous, listNext, next);
                            if (!DetachFrom(applied, shader)) DetachFrom(retryHead, shader);
                        }
                        node = next;
                    }
                    return original(cache, chain);
                }

                private static void RecordLink(Ready ready, Witness w, nint shader)
                {
                    w.Links++;
                    for (var draw = applied; draw != null; draw = draw.restoreNext)
                    {
                        if (draw.material?.s.HashlinkPointer != shader || draw.vertexOffset is not { } offset) continue;
                        double x = offset.x, y = offset.y;
                        if (double.IsFinite(x) && double.IsFinite(y) && (x != 0 || y != 0))
                        {
                            w.X = x;
                            w.Y = y;
                            System.Threading.Volatile.Write(ref w.Moving, w.Moving + 1);
                            if (actor != 0 && ReferenceEquals(primary, w) && draw.mob.HashlinkPointer == actor)
                            {
                                expectedDraw = ready;
                                candidateX = x;
                                candidateY = y;
                            }
                        }
                        return;
                    }
                }

                // Only the native story probe arms this witness and calls Selected after the
                // real GlDriver.selectShader. A uniform write alone cannot credit a draw.
                private static nint actor;
                private static Ready? expectedDraw;
                private static double candidateX, candidateY, drawnX, drawnY;
                private static long actorDraws;
                private static int drawnProgram, drawnHandle;
                internal static void Arm(nint target)
                {
                    actor = target;
                    expectedDraw = null;
                    actorDraws = drawnProgram = drawnHandle = 0;
                    drawnX = drawnY = 0;
                    reporting = true;
                }
                internal static void Selected(dc.h3d.impl.GlDriver driver, RuntimeShader runtime)
                {
                    var ready = expectedDraw;
                    expectedDraw = null;
                    if (ready == null || !ReferenceEquals(driver, ownerDriver) || !ReferenceEquals(ready.Runtime, runtime) ||
                        !ReferenceEquals(driver.curShader, ready.Program) || !IsResident(ready)) return;
                    drawnX = candidateX;
                    drawnY = candidateY;
                    drawnProgram = ready.Id;
                    drawnHandle = ready.Handle;
                    actorDraws++;
                }

                private static bool DetachFrom(ClientMobDraw? draw, nint shader)
                {
                    for (; draw != null; draw = draw.restoreNext)
                    {
                        var material = draw.material;
                        if (material == null || material.s.HashlinkPointer != shader) continue;
                        draw.Cut();
                        // End/RetryCleanup retains ownership if the sprite cannot yet be unlinked.
                        try
                        {
                            if (draw.materialOwner is { } sprite)
                            {
                                sprite.removeShader(material.s);
                                // A priority can change during native scene sync, and what is prepared for these effects can belong
                                // to another pass only. So ask for them, whether they are known or not.
                                if (Guarding && tails.Count != 0 && ReadKey(sprite.shaders?.HashlinkPointer ?? 0, out var key)) Met(key);
                            }
                        }
                        catch { }
                        return true;
                    }
                    return false;
                }
            }
        }
    }
}
