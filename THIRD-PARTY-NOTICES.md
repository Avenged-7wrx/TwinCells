# Third-party notices

Twin Cells' own code is released under the MIT licence in [LICENSE](LICENSE). The public source snapshot includes the source and licence texts. Build inputs and DCCM reference assemblies are obtained separately.

## 1. Portions derived from DeadCellsMultiplayerMod 57af5cf

- Project: <https://github.com/vaiserYT/DeadCellsMultiplayerMod>
- Author: vaiserYT (Alexey)
- Code taken: commit `57af5cfa16d8e5b5b11399b768f508008a127758` ("bump mod version to 0.5.1"), the code of the 0.5.1
  release.
- Licence: MIT, (c) 2025 Alexey. The full notice is in [legacy/LICENSE](legacy/LICENSE) and in [LICENSE](LICENSE).

How Twin Cells uses it:
- The upstream tree lives in `legacy/` and is compiled into `TwinCells.dll`. It retains the `DeadCellsMultiplayerMod.*` namespaces used by that code.
- **Translation lookup name.** The mod keeps the `DeadCellsMultiplayerModLang` gettext domain to load translations from the original `res.pak`.
- **`res.pak`.** The packaged `res.pak` is the unchanged file from the DeadCellsMultiplayerMod 0.5.1 release (SHA-256
  `35901f6b8e0522cb152fdcba92f9c20182b8abb513521802d0f1d567d891a551`). Its 9 entries are the translation files of
  `legacy/Resourcefile/lang/` at 57af5cf, under the root `DeadCellsMultiplayerModLang/`. It carries the upstream MIT
  notice above.
- `tests/offline/CompatTests.cs` copies two upstream functions (`TryValidateHandshakeLine` and `IsTransientJoinWorkerError`) so that the offline tests can compare against them. The file marks them and the same MIT notice applies.


## 2. Dead Cells Core Modding (DCCM)

- Project: <https://github.com/dead-cells-core-modding/core>
- Version built against: 35.13.5
- Licence: MIT, (c) 2025-2026 Dead Cells Core Modding

DCCM is the mod loader Twin Cells runs on. The sources are compiled against DCCM's host assemblies and against the
`GameProxy.dll` that DCCM generates from the player's own game, as reference assemblies only. The source tree and mod DLL build output use references supplied separately. The build checks them against `build/refs-manifest.tsv`.

Fresh installation uses the official archive, supplied by the player or downloaded with their consent. Setup requires exactly 52,122,393 bytes and SHA-256 58989CACD4CE7580D1001C39194BC631FB68331ABD7AF2643373D45FD909D08D. Upgrades verify the loader files in the existing copy. [DCCM 35.13.5 Windows x64 archive](https://github.com/dead-cells-core-modding/core/releases/download/v35.13.5/win-x64.zip)

The DCCM archive is distributed by the DCCM project. Its [upstream licence](licenses/third-party/DCCM.txt) is included here for reference.

## 3. Valve Steamworks API and SDL

The Twin Cells Steam worker uses Valve's Steam Client API. The installer copies the native DLL from the verified DCCM tree at coremod/core/native/win-x64/steam_api64.dll. Its SHA-256 is EB17909A76668CF9AE0B92A618A34A50F6C73D3A6787CB4DD8CE36A8B10BFB75. Valve's [Steamworks SDK terms](https://partner.steamgames.com/documentation/sdk_access) apply to that DLL.

The DualSense support (`src/Platform/Dccm/`, `src/Platform/Haptics/` and `parts/27-Pad/`) is Twin Cells code. It calls functions exported by the `SDL3.dll` (SDL 3.4.14) that DCCM loads into the game, and checks that file's SHA-256 (`src/Startup/EnvironmentPins.cs`). SDL is not included in this repository or in the Twin Cells kit. SDL is under the Zlib licence: see [SDL3.txt](licenses/third-party/SDL3.txt) and the HIDAPI texts next to it.

## 4. Compiler references and earlier Twin Cells code

The sources in `src/`, `parts/` and `legacy/` use the libraries below through the reference set of a DCCM 35.13.5 installation (see `build/refs-manifest.tsv`). They come with DCCM. None of them is included in this repository.

| Library | Used for | Version in DCCM 35.13.5 | Licence | Project |
|---|---|---|---|---|
| HarmonyX (`0Harmony.dll`) | Patching game and base-mod methods at run time | 2.16.1 | MIT | <https://github.com/BepInEx/HarmonyX> |
| Mono.Cecil | Reading `GameProxy.dll` for the fingerprint checks; IL edits in `legacy/Mobs/` | 0.11.6 | MIT | <https://github.com/jbevain/cecil> |
| MonoMod (`MonoMod.Core`, `MonoMod.RuntimeDetour`, `MonoMod.Utils`) | Detour bookkeeping and IL instrumentation for the mob alias cache and shader link in `legacy/Mobs/` | 1.3.6, 25.3.6, 25.0.14 | MIT | <https://github.com/MonoMod/MonoMod> |
| Json.NET (`Newtonsoft.Json.dll`) | JSON data, for example in CoopSyncFixes and the settings import | 13.0.4 | MIT | <https://github.com/JamesNK/Newtonsoft.Json> |
| Serilog | Logging | 4.4.0 | Apache-2.0 | <https://github.com/serilog/serilog> |
| Steamworks.NET | Steam lobby calls in CoopLobby | 2025.164.1 | MIT | <https://github.com/rlabrecque/Steamworks.NET> |

Steamworks.NET wraps Valve's Steamworks API, which is covered by Valve's Steamworks SDK terms.

The build also passes DCCM's own assemblies (ModCore, ModCore.Common, ModCore.Native, HaxeProxy, HashlinkSharp, GameRes.Core; section 2), Mono.Cecil.Rocks (part of Mono.Cecil 0.11.6), MonoMod.Backports 1.1.2, MonoMod.ILHelpers, SDL3-CS 3.4.14 (Zlib), StbImageSharp 2.30.16 and StbImageWriteSharp 1.16.7 (MIT or Unlicense) to the compiler. The Twin Cells sources do not call SDL3-CS or the Stb libraries. The licence texts of all these libraries are in [licenses/third-party/](licenses/third-party/README.md).

### Earlier Twin Cells releases

Before the pack, most of its parts were released by this project as separate DCCM mods. They were released under the MIT licence, with this copyright line:

```
Copyright (c) 2026 Local Dead Cells Sync Fixes contributors
```

The permission notice and disclaimer are the same MIT text as in [LICENSE](LICENSE).

## 5. Dead Cells

Dead Cells and its assets belong to their rights holders (Motion Twin / Evil Empire). Twin Cells is not affiliated with or endorsed by them.

This repository contains no game files, game executables, extracted game bytecode or saves. Each player needs their own copy of Dead Cells on Steam. The sources refer to some of the game's types and methods by name, for example in the GameProxy fingerprint lists in `build/`, to check that they run against the expected game version. `docs/story-route-pins.tsv` lists game function indexes and opcode numbers with SHA-256 hashes of the decoded instructions; the decoded text is not included.

## 6. Beta 1 installer payload

- Twin Cells (`TwinCells.dll`) and its Steam worker (`TwinCells.SteamWorker.dll`) are built from this project's source. The mod also includes the translation archive credited in section 1.
- LocalSaveIsolation 1.0.0 is the local-save guard from the Alpha1 installer. Copyright (c) 2026 Local Dead Cells Sync Fixes contributors. The [guard source](licenses/LocalSaveIsolation/LocalSaveIsolation.cs) and [original MIT notice](licenses/LocalSaveIsolation/LICENSE) accompany the release.
- The kit uses the player's copy of Dead Cells and separately obtained DCCM 35.13.5. All of the native Steamworks files and SDL come from that DCCM installation. The [licence index](licenses/third-party/README.md) lists relevant upstream notices.
- The Twin Cells Launcher, which carries the kit, is a separate program. Its source is not in this repository.
