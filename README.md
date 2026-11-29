# Twin Cells

**Two-player co-op for Dead Cells.** [Русская версия](README_ru.md)

**Alpha3 · 0.3.0-alpha · 29 November 2026 · Windows x64 · Build `BC4DAD40`.** Twin Cells runs on Dead Cells Core Modding 35.13.5.

## Install or update

Download **TwinCells-Alpha3-Full-Install-2026-11-29.zip** and its SHA-256 checksum from the [Alpha3 release](https://github.com/Avenged-7wrx/TwinCells/releases/tag/v0.3.0-alpha). The archive includes **INSTALL-EN.md** and **INSTALL-RU.md**.

1. Install Microsoft .NET Runtime 10 x64 and close Dead Cells. You need your own supported Steam copy of the game.
2. Extract the full kit outside Steam and OneDrive, then run **Install-TwinCells.cmd**. For Alpha1 or Alpha2, drag the existing co-op folder onto the same script to update it in place.
3. Open Steam and use **Start Dead Cells Coop.cmd** in the co-op folder. Both players need build **BC4DAD40**.

For an upgrade rollback, close the game and drag that folder onto **Undo-TwinCells.cmd**.

### What changed since Alpha2

- Twin Cells now runs as one co-op mod with its own core. It includes the fixes that previously ran through CoopPack. The full installer supports a fresh install and upgrades from Alpha1 or Alpha2.
- In our co-op frame-time comparison with Alpha2 (host and joining player; typical, slower and rarest frames), Alpha3 stays within the measurement tolerance.
- The Alpha2 fixes carry over. The Concierge can finish its death scene and switches to a surviving player when its target goes down. Combo stacks belong to the player who earned them. A revive uses one flask charge, and enemy death sounds play for both players without doubling on the finishing hit.
- Partner visibility and revival respect room boundaries. Lifts are steadier, dialogue and cutscenes keep the partner in the right position, and doors behind the Collector and Guillain wait for the pair.
- The partner panel shows health and stats, long names fit, and smaller overhead labels leave more room to see the fight. The D-pad moves the hero by default, DualSense uses PlayStation icons, and manual icon choices are kept.
- The lobby updates when players join, change readiness or leave. It can recover a stale Start button and explains a build mismatch when players try to connect.

### What's planned

- Smoother, more reliable run restarts and rejoining. Work is in progress.
- Combat and enemy synchronization fixes for issues found in play tests.
- Further work on performance and frame pacing, including the short pause (about 0.1 s) when a partner goes down.
- A custom co-op start screen with new artwork.
- Extended DualSense support, with adaptive triggers tied to skill cooldowns and haptics for hits and the bow.
- A shared-loot mode later on.

## Source and building

The release uses the source at commit `3645e4b484189730b14e08a3f56ac9a9a061a2ec`. This snapshot includes the platform and product code in **src/**, the 30 ported parts in **parts/**, the Steam worker in **src.SteamWorker/**, upstream-derived code in **legacy/**, and offline checks in **tests/**. The Windows installer scripts are supplied as plain PowerShell and CMD files in the release ZIP.

For local builds, use PowerShell 7.6.9, DCCM 35.13.5 host assemblies, the GameProxy generated from your game, and the resources pinned in **build/inputs.tsv** and **build/refs-manifest.tsv**. Copy **build/local.example.json** to the untracked **build/local.json**, fill in your local paths, and run:

```powershell
pwsh -NoProfile -File build/build.ps1 -Label dev
```

The release DLL's SHA-256 is `BC4DAD40592F0EB234CE26CFB00B28BEC67A8CD826973DC330F3BA70DAFCC3A7`. The [Alpha3 changelog](docs/Alpha3-changelog-en.md) lists changes and plans.

## Credits and licence

Twin Cells builds on [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) by vaiserYT (Alexey) and uses [Dead Cells Core Modding](https://github.com/dead-cells-core-modding/core). Dead Cells belongs to Motion Twin, Evil Empire and its rights holders. Twin Cells is an independent fan project. [MIT licence](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

## Reporting problems

Include the build ID, your role and reproduction steps. Review logs and screenshots for personal paths, player names, Steam IDs and IP addresses before posting. [Twin Cells issues](https://github.com/Avenged-7wrx/TwinCells/issues)
