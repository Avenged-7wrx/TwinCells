# Third-party notices

Twin Cells' own code is released under the MIT licence in [LICENSE](LICENSE). This branch contains source code and
licence texts only; the binaries that the build packages (`res.pak`, `steam_api64.dll`) and the reference assemblies
it compiles against are not in the repository.

## 1. Portions derived from DeadCellsMultiplayerMod 57af5cf

- Project: <https://github.com/vaiserYT/DeadCellsMultiplayerMod>
- Author: vaiserYT (Alexey)
- Code taken: commit `57af5cfa16d8e5b5b11399b768f508008a127758` ("bump mod version to 0.5.1"), the code of the 0.5.1
  release, with its history
- Licence: MIT, (c) 2025 Alexey. The full notice is in [legacy/LICENSE](legacy/LICENSE) and in [LICENSE](LICENSE).

How Twin Cells uses it:
- The upstream tree lives in `legacy/` and is compiled into `TwinCells.dll`. Its namespaces
  (`DeadCellsMultiplayerMod.*`) are kept until each piece is retired.
- **Translation lookup name.** The gettext domain `DeadCellsMultiplayerModLang` is kept unchanged, for translation
  lookup only: DCCM finds `.mo` files only under the registered domain name, and the reused `res.pak` has that name as
  its only root directory. It does not mean that this mod is DeadCellsMultiplayerMod.
- **`res.pak`.** The packaged `res.pak` is the unchanged file from the DeadCellsMultiplayerMod 0.5.1 release (SHA-256
  `35901f6b8e0522cb152fdcba92f9c20182b8abb513521802d0f1d567d891a551`). Its 9 entries are the translation files of
  `legacy/Resourcefile/lang/` at 57af5cf, under the root `DeadCellsMultiplayerModLang/`. It carries the upstream MIT
  notice above.
- [CompatTests.cs](tests/offline/CompatTests.cs#L3) copies two functions for offline comparisons.
  `LegacyValidator` adapts `NetNode.TryValidateHandshakeLine` from `server/server.NetNode.Handshake.cs`.
  `IsTransient` copies `SteamConnect.IsTransientJoinWorkerError` from `SteamP2P/SteamConnect.cs`.
  The same [upstream MIT notice](legacy/LICENSE) applies to both functions.

## 2. Dead Cells Core Modding (DCCM)

- Project: <https://github.com/dead-cells-core-modding/core>
- Version built against: 35.13.5
- Licence: [MIT](licenses/third-party/DCCM.txt), (c) 2025-2026 Dead Cells Core Modding

DCCM is the mod loader Twin Cells runs on. The sources are compiled against DCCM's host assemblies and against the
`GameProxy.dll` that DCCM generates from the player's own game, as reference assemblies only. None of them is in this
repository or in the build output. The build checks them against `build/refs-manifest.tsv`.

## 3. Native libraries

### Valve Steamworks API

- File: `steam_api64.dll`, Valve Steamworks API ("Steam Client API"), file version 10.51.08.25
- SHA-256: `eb17909a76668cf9ae0b92a618a34a50f6c73d3a6787cb4dd8ce36a8b10bfb75`
- Origin: the same file that the DeadCellsMultiplayerMod 0.5.1 release ships next to its DLL. The identical file is
  also in the DCCM 35.13.5 release archive (`core/native/win-x64/steam_api64.dll`).
- Terms: Valve's Steamworks SDK Access Agreement (redistributable files, shipped unchanged with the mod).

The build copies it unchanged into the mod folder after checking its hash (`build/inputs.tsv`).

### DualSense and SDL

Twin Cells implements DualSense support in `src/Platform/Dccm/`, `src/Platform/Haptics/` and `parts/27-Pad/`.
[DualSenseSdl.cs](src/Platform/Dccm/DualSenseSdl.cs#L149) calls native exports of the SDL 3.4.14
`SDL3.dll` loaded by DCCM after verifying its [SHA-256](src/Startup/EnvironmentPins.cs#L36).
The mod build does not distribute SDL. Its [Zlib licence](licenses/third-party/SDL3.txt) is accompanied
by the [yuv2rgb](licenses/third-party/SDL3-yuv2rgb.txt) and [Sun math](licenses/third-party/SDL3-libm-Sun.txt)
notices. The [HIDAPI licence options](licenses/third-party/SDL3-hidapi-LICENSE.txt) are
[BSD](licenses/third-party/SDL3-hidapi-LICENSE-bsd.txt), the
[original HIDAPI licence](licenses/third-party/SDL3-hidapi-LICENSE-orig.txt) and
[GPL 3.0](licenses/third-party/GPL-3.0.txt).

## 4. Compiler references supplied by DCCM 35.13.5

The [reference manifest](build/refs-manifest.tsv) pins each compiler input by size and SHA-256.
DCCM supplies ModCore, ModCore.Common, ModCore.Native, HaxeProxy, HashlinkSharp and GameRes.Core
under the licence in section 2. The following libraries also come from the DCCM host directory.

| Library | Version | Use | Licence |
|---|---|---|---|
| [HarmonyX](https://github.com/BepInEx/HarmonyX) (`0Harmony.dll`) | 2.16.1 | Runtime patches | [MIT](licenses/third-party/HarmonyX.txt) |
| [Mono.Cecil and Mono.Cecil.Rocks](https://github.com/jbevain/cecil) | 0.11.6 | GameProxy checks and IL edits | [MIT](licenses/third-party/Mono.Cecil.txt) |
| [MonoMod.Core](https://github.com/MonoMod/MonoMod), MonoMod.RuntimeDetour, MonoMod.Utils | 1.3.6, 25.3.6, 25.0.14 respectively | Detours and IL instrumentation in the mob alias cache and shader link | [MIT](licenses/third-party/MonoMod.txt) |
| MonoMod.Backports and MonoMod.ILHelpers | 1.1.2 and 1.1.0 respectively | Compiler references | [MIT](licenses/third-party/MonoMod.txt) |
| [Json.NET](https://github.com/JamesNK/Newtonsoft.Json) | 13.0.4 | JSON serialization and settings import | [MIT](licenses/third-party/Newtonsoft.Json.txt) |
| [Serilog](https://github.com/serilog/serilog) | 4.4.0 | Logging | [Apache-2.0](licenses/third-party/Serilog-Apache-2.0.txt) |
| [Steamworks.NET](https://github.com/rlabrecque/Steamworks.NET) | 2025.164.1 | Managed wrapper for the Valve API in section 3 | [MIT](licenses/third-party/Steamworks.NET.txt) |
| [SDL3-CS](https://github.com/edwardgushchin/SDL3-CS) | 3.4.14 | Compiler reference only | [Zlib](licenses/third-party/SDL3-CS.txt) |
| StbImageSharp and StbImageWriteSharp | 2.30.16 and 1.16.7 respectively | Compiler references only | [MIT or Unlicense](licenses/third-party/stb.txt) |

## 5. Dead Cells

Dead Cells and its assets belong to their rights holders (Motion Twin / Evil Empire). Twin Cells is not affiliated with
or endorsed by them.
