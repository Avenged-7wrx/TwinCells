using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using dc.hxsl;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private sealed partial class ClientMobDraw
        {
            private static partial class MaterialCache
            {
                private readonly record struct Effect(string Name, int Bits);
                private sealed record Recipe(string Pass, int Bits, Effect[] Effects, bool Guardian, bool Ordinary);
                private sealed record Variant(Shader Stock, Shader Evaluated);

                private static Recipe[] ReadCatalog()
                {
                    using var stream = typeof(MaterialCache).Assembly.GetManifestResourceStream("TwinCells.MobShaderKeys.tsv")!;
                    using var reader = new StreamReader(stream);
                    var rows = new List<Recipe>();
                    while (reader.ReadLine() is { } line)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        var fields = line.Split('\t');
                        var effects = fields[1] == "-" ? Array.Empty<Effect>() : Array.ConvertAll(fields[1].Split(','), text => {
                            int bracket = text.IndexOf('[');
                            return new Effect(text[..bracket].Replace("s.", "shader."), int.Parse(text.AsSpan(bracket+1, text.Length-bracket-2)));
                        });
                        bool ordinary = Array.TrueForAll(effects, e => e.Name is "shader.NormalMap" or "shader.DirLighted" or "shader.DefLighted" or "shader.Outline");
                        foreach (var context in fields[0].Split(','))
                        {
                            var parts = context.Split('/');
                            int bits = int.Parse(parts[1]);
                            bool guardian = bits == 7 && parts[0] is ("ad70e08c" or "fa790cec") &&
                                fields[1] == "s.NormalMap[0],s.DirLighted[0],s.GlowKey[0]";
                            rows.Add(new Recipe(parts[0], bits, effects, guardian, ordinary));
                        }
                    }
                    // Restore the two guardian passes and the ordinary body control first on a new backend.
                    static int Rank(Recipe r) => r.Guardian ? (r.Pass == "ad70e08c" ? 0 : 1) :
                        r.Bits == 7 && r.Pass == "ad70e08c" && r.Effects is
                            [{ Name: "shader.NormalMap", Bits: 0 }, { Name: "shader.DirLighted", Bits: 0 }] ? 2 : r.Ordinary ? 3 : 4;
                    rows.Sort((a,b) => Rank(a).CompareTo(Rank(b)));
                    return rows.ToArray();
                }

                // CacheFile.resolveShader creates an empty proxy. Use the actual pinned constructor priorities.
                private static int Priority(string name) => name switch {
                    "shader.ColorMap" => 40, "shader.ColorSwapping" => 28, "shader.Consume" => 30,
                    "shader.DefLighted" => 20, "shader.DirLighted" => 25, "shader.Glitch" or "shader.Intengible" => 90,
                    "shader.GlowKey" => 29, "shader.GradientMap" => 3, "shader.LScatContrib" => 1,
                    "shader.NormalMap" => 10, "shader.Outline" => -1, "shader.Reflected" => 2, _ => 0
                };

                // The effects of a recipe as the list of a sprite shows them (ReadKey). This builds and links nothing.
                private static readonly Dictionary<Effect, long> stages = new();
                private static Key TailOf(Recipe recipe)
                {
                    long At(int i)
                    {
                        if (i >= recipe.Effects.Length) return -1;
                        var effect = recipe.Effects[i];
                        if (stages.TryGetValue(effect, out long stage)) return stage;
                        var stock = effect.Name == "shader.Fallback" ? null : owner!.resolveShader(effect.Name.AsHaxeString());
                        return stages[effect] = stock?.shader.instanceCache.get(effect.Bits) is ShaderInstance known ?
                            Stage(known.id, Priority(effect.Name)) : -2;
                    }
                    return new Key(At(0), At(1), At(2), At(3), At(4), At(5), At(6), At(7), At(8), At(9), At(10));
                }

                private static readonly Dictionary<Effect, Variant?> variants = new();
                private static readonly Dictionary<string, SharedShader> sources = new();
                private static readonly Dictionary<string, Shader> outputs = new();
                private static Variant? Resolve(Effect effect)
                {
                    if (variants.TryGetValue(effect, out var saved)) return saved;
                    // Fallback is the packaged reporter's pseudo-stage and has no shader class.
                    if (effect.Name == "shader.Fallback") return null;
                    var stock = owner!.resolveShader(effect.Name.AsHaxeString());
                    if (stock == null || stock.shader.instanceCache.get(effect.Bits) is not ShaderInstance original)
                        return variants[effect] = null;
                    if (!sources.TryGetValue(effect.Name, out var source))
                    {
                        var cls = stock.GetType().GetProperty("Class", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)?.GetValue(null);
                        if (cls?.GetType().GetProperty("SRC")?.GetValue(cls) is not dc.String src ||
                            !ReferenceEquals(cls.GetType().GetProperty("_SHADER")?.GetValue(cls), stock.shader))
                            return variants[effect] = null;
                        sources.Add(effect.Name, source = new SharedShader(src));
                    }
                    stock.constBits = effect.Bits;
                    stock.instance = original;
                    stock.priority = effect.Name == "shader.Base2d" ? basePriority : Priority(effect.Name);
                    var evaluated = source.instanceCache.get(effect.Bits) as ShaderInstance ?? source.makeInstance(effect.Bits);
                    return variants[effect] = new Variant(stock, new DynamicShader(source) {
                        instance = evaluated, constBits = effect.Bits, priority = stock.priority
                    });
                }

                // A custom priority belongs to this recipe only. The resolved prototypes are
                // shared with the rest of the catalog, including the stock-priority variant.
                private static Shader WithPriority(Shader shader, int priority) =>
                    shader.priority == priority ? shader : new DynamicShader(shader.shader) {
                        instance = shader.instance, constBits = shader.constBits, priority = priority
                    };

                private static Material? BuildMaterial(Recipe recipe, Key? priorities)
                {
                    if (!outputs.TryGetValue(recipe.Pass, out var output) ||
                        Resolve(new Effect("shader.Base2d", recipe.Bits)) is not { } basis) return null;
                    ShaderList? stock = null, evaluated = null;
                    int insertion = 0;
                    int At(int i) => priorities is { } p ? (int)p.At(i) : Priority(recipe.Effects[i].Name);
                    while (insertion < recipe.Effects.Length && At(insertion) < 0) insertion++;
                    for (int i = recipe.Effects.Length - 1; i >= 0; i--)
                    {
                        if (Resolve(recipe.Effects[i]) is not { } stage) return null;
                        stock = new ShaderList(WithPriority(stage.Stock, At(i)), stock);
                        evaluated = new ShaderList(WithPriority(stage.Evaluated, At(i)), evaluated);
                    }
                    var stockBase = new ShaderList(basis.Stock, stock);
                    var chain = new ShaderList(output, stockBase);
                    if (Resident(owner!, chain) is not { } resident) return null;
                    if (adapter == null) InstallAdapter(carrier!, owner!, chain, resident);
                    if (!ReadKey(stock?.HashlinkPointer ?? 0, out var tail)) return null;
                    var evaluatedBase = new ShaderList(basis.Evaluated, evaluated);
                    var a = stockBase;
                    var b = evaluatedBase;
                    for (int i = 0; i < insertion; i++) { a = a.next; b = b.next; }
                    a.next = new ShaderList(carrier!, a.next);
                    b.next = new ShaderList(carrier!, b.next);
                    return ReadKey(chain.HashlinkPointer, out var key) ?
                        new Material(chain, new ShaderList(output, evaluatedBase), key, tail) : null;
                }
            }
        }
    }
}
