// Assembly identity of TwinCells.dll. This replaces the MSBuild-generated AssemblyInfo of the
// DeadCellsMultiplayerMod 0.5.1 release (same attribute set, Twin Cells identity).
// AssemblyInformationalVersion is not here: build/build.ps1 generates it as "<version>+<commit>" and
// embeds that generated source in the PDB.
// M0b: the release's InternalsVisibleTo for its ProtocolReplay test assembly is renamed to the TwinCells name (no IL effect;
// it also keeps the compiler's warning set equal to the release: CS0649 is not reported for internal fields while a friend
// assembly exists).
// M1 B3b (migration design 1.3 and section 10 item 12): the second and last InternalsVisibleTo, for TwinCells.Tests.Parts (the
// G10 harness, build/gates/G10, in its own process; G9's bound suites from B5): they reach ModuleHost.InstallForTest.
using System;
using System.Reflection;

[assembly: System.Reflection.AssemblyCompanyAttribute("Twin Cells contributors")]
[assembly: System.Reflection.AssemblyConfigurationAttribute("Debug")]
[assembly: System.Reflection.AssemblyFileVersionAttribute("0.3.0.0")]
[assembly: System.Reflection.AssemblyProductAttribute("TwinCells")]
[assembly: System.Reflection.AssemblyTitleAttribute("TwinCells")]
[assembly: System.Reflection.AssemblyVersionAttribute("0.3.0.0")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TwinCells.ProtocolReplay.Tests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TwinCells.Tests.Parts")]
