// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 suite "replay": runs every [Fact] method of the compiled ProtocolReplay test assembly the way xUnit 2 does for a
// plain fact (one new instance of the test class per test, Dispose when it is IDisposable). Returns one line per test:
// "PASS <Class>.<Method>", "FAIL <Class>.<Method>: <why>" or "SKIP <Class>.<Method>: <reason>". build/gates/G9.ps1
// compiles this file with XunitShim.cs, ImplicitUsings.cs and the pinned test file under the exact assembly name
// TwinCells.ProtocolReplay.Tests (the InternalsVisibleTo name of TwinCells.dll) and calls Run through reflection.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace TwinCells.Tests.Replay
{
    public static class ReplayRunner
    {
        public static List<string> Run(Assembly assembly)
        {
            var lines = new List<string>();
            var tests = assembly.GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract && (t.IsPublic || t.IsNestedPublic))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                .Where(m => m.GetCustomAttribute<Xunit.FactAttribute>() != null)
                .OrderBy(m => m.DeclaringType!.FullName + "." + m.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var m in tests)
            {
                var name = m.DeclaringType!.Name + "." + m.Name;
                var fact = m.GetCustomAttribute<Xunit.FactAttribute>()!;
                if (fact.Skip != null)
                {
                    lines.Add("SKIP " + name + ": " + fact.Skip);
                    continue;
                }

                if (m.GetParameters().Length != 0 || m.ReturnType != typeof(void) || m.IsGenericMethodDefinition)
                {
                    lines.Add("FAIL " + name + ": not a plain [Fact] method (parameters, a return value or generic)");
                    continue;
                }

                try
                {
                    var instance = m.IsStatic ? null : Activator.CreateInstance(m.DeclaringType!);
                    try
                    {
                        m.Invoke(instance, null);
                    }
                    finally
                    {
                        (instance as IDisposable)?.Dispose();
                    }

                    lines.Add("PASS " + name);
                }
                catch (TargetInvocationException ex)
                {
                    var inner = ex.InnerException ?? ex;
                    lines.Add("FAIL " + name + ": " + (inner is Xunit.Sdk.XunitException ? inner.Message : inner.ToString()));
                }
                catch (Exception ex)
                {
                    lines.Add("FAIL " + name + ": " + ex);
                }
            }

            return lines;
        }
    }
}
