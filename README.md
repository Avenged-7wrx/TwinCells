# Twin Cells

**Two-player co-op for Dead Cells.** [Русская версия](README_ru.md)

**Beta 1 · 0.5.0-beta.1 · 16 December 2026 · Windows x64 · Build `3AA46F69` · Launcher 1.0.3.** Twin Cells runs on Dead Cells Core Modding 35.13.5.

## Install or update

Download **TwinCellsLauncher.exe** from the [latest release](https://github.com/Avenged-7wrx/TwinCells/releases/latest). For Beta 1 that is the [v0.5.0-beta.1 release](https://github.com/Avenged-7wrx/TwinCells/releases/tag/v0.5.0-beta.1). The launcher has the Beta 1 kit built in, so this is the only file you need from the release. The EXE has no publisher signature, so Windows SmartScreen may warn about it. Its SHA-256 is in **TwinCellsLauncher.exe.sha256** on the release page (Beta 1: `D035E0D7EDD0A9A332D26F195F07652D2BBE616FAAD7FBAE159B37236BFB0877`). If Windows Smart App Control is on, it may block the launcher and the DCCM mod loader because they have no publisher signature. The launcher shows a warning when Smart App Control is on.

You need:

- your own copy of Dead Cells on Steam, build 23762174 (not a beta branch). Setup stops if a Steam update has changed the game files;
- 64-bit Windows 10 or 11;
- .NET Framework 4.8 or later for the launcher (included in Windows 10 version 1903 and later), and the [Microsoft .NET Runtime 10 for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) for the mod loader. Install the runtime before you start;
- about 3 GB of free space for the co-op copy. Setup shows how much it needs;
- Steam running, signed in and online while you play.

### First install

1. Run TwinCellsLauncher.exe as a normal user, not as administrator. It offers to install itself for your Windows user; no admin rights are needed.
2. Select your Steam game folder and a separate, empty folder for the co-op copy. Use a short local path outside Steam and OneDrive.
3. Allow the download of Dead Cells Core Modding (DCCM) 35.13.5, or select the official [win-x64.zip](https://github.com/dead-cells-core-modding/core/releases/download/v35.13.5/win-x64.zip) you saved earlier. Keep it zipped.
4. Both players sign in to Steam with their own accounts and add each other as Steam friends. Check that both launchers show 0.5.0-beta.1 and the same build ID, 3AA46F69, then press **PLAY CO-OP**.
5. In the game's co-op menu, the host chooses **Host game → Steam → Friends only**. The partner chooses **Join game** and joins the host's lobby. When both players are ready, the host starts the run.

The co-op copy is a separate copy of the game with its own saves in its **save** folder. Your Steam game and its saves are not changed.

### Update an existing copy

Back up your co-op saves (the **save** folder in your co-op folder) on both PCs first. The launcher also backs them up before it replaces files. Beta 1 cannot connect to Alpha 3, Alpha 4 or older builds, so both players need to update.

- **Launcher 1.0.0–1.0.2.** Close the game. Open **UPDATES** (1.0.0) or **Tools → Updates** (1.0.1 and later), select **Check now** and choose **Update launcher to 1.0.3**. When 1.0.3 opens, go to **Tools → Updates** and select **Install update** for 0.5.0-beta.1. If the launcher update is unavailable or fails, close the old launcher and run the Beta 1 EXE; it replaces the installed launcher. Keep the same co-op folder.
- **Alpha 3 or Alpha 4 installed from a ZIP.** Run TwinCellsLauncher.exe from Beta 1, choose **I already have Twin Cells** on the **Set up Twin Cells** screen and select your co-op folder. Launcher 1.0.3 checks the copy against local data, so you do not need the old ZIP. If it asks for the loader, select the official DCCM 35.13.5 `win-x64.zip` without extracting it. Then install the update from **Tools → Updates**.
- **Alpha 1 or Alpha 2.** Keep the old folder and create a fresh copy in an empty folder.
- **Damaged alpha copy.** If an alpha copy is damaged or its loader archive is missing, choose **Re-create copy (keep saves)** when the launcher offers it. It installs Beta 1 as a new copy, copies your saves and LAN pairing into it and keeps the old folder.

To go back, use **Tools → Updates → Restore previous version**. It works only from local backup files; the launcher cannot download a missing backup.

The launcher checks for updates on its own and installs only releases signed with the Twin Cells release key. The [Beta 1 install guide](https://github.com/Avenged-7wrx/TwinCells/releases/download/v0.5.0-beta.1/INSTALL-EN.md) (it downloads as a Markdown file) covers recovery messages, updating from local files and a separate install from the ZIP without the launcher.

## What's in Beta 1

- **Shared Loot.** Both players select **Pair progress**, and the host chooses **Shared Loot** for a new run. Gold goes into one shared bank, each player gets the cells, and equipment goes to whoever picks it up.
- **Pair progress** lets the two players continue a run together with both heroes.
- **Difficulty.** The host chooses Easy, Normal or Hard for a new run.
- **DualSense.** The controller responds to running, jumping, doors, lifts, teleports and chests. Turn on Vibration in the game settings; a USB connection works best.
- **Twin Cells Launcher 1.0.3.** One download with the kit built in. It sets up and repairs the co-op copy, starts co-op, shows which build your partner needs, installs signed updates and can restore the previous version.

Known limitations:

- Scrolls, food and shop stock stay separate for each player. Take turns at shops so the same gold is not spent twice.
- Beta 1 cannot connect to Alpha 3, Alpha 4 or older builds. Both players need 0.5.0-beta.1, build 3AA46F69.
- Only the Steam version of Dead Cells, build 23762174, is supported. If a Steam update changes the game, you cannot set up a new copy; an existing co-op copy is not affected.
- Windows x64 only, and Steam must be online to play.

## What's next

Beta 1.1 is being worked on. It has not been tested in game yet, so the list below may change before release, and there is no release date yet. Both players will again need the same build.

- Lower network delay over Steam, and quicker joining and run start.
- Lighter enemy synchronization when there are many enemies, and smaller partner movement updates. When a partner goes down, the other player sees it at once.
- Smoother level changes for the joining player on slow connections, and less disk work when the pair restarts a run.
- Safer writing of Pair progress files in case of a power cut or sudden shutdown.
- A workaround for a memory bug in the mod loader's garbage-collection scan (DCCM 35.13.5). We suspect it causes rare crashes seen in automated tests but have not proven it. The loader project has since fixed the bug in its source code. Beta 1.1 still uses DCCM 35.13.5, so it keeps the workaround.
- A partner who goes down during a dialogue or cutscene stays visibly downed until revived.
- Enemies get the right co-op health when the host changes enemy synchronization during a run, and after a run saved with Beta 1.1 is continued.
- Smaller fixes from a full code audit: pair loads, equipment hand-back, the shared gold display after a reconnect, the lobby after a failed start, doors, HUD and flasks.
- Many more DualSense effects: pickups, the flask, falls and ground slams, burning, poison, freezing and shock, parries and shield blocks, finishing elites and bosses, a click when a skill is ready, traps, the shop and more. Some effects need a USB connection.

Shared Loot may later cover more of the game, such as scrolls, shop spending and other rewards. Nothing is scheduled yet.

## Source and building

This repository holds the Twin Cells mod source for **Beta 1** (0.5.0-beta.1, network protocol 110). It is a published snapshot of the release commit `80536b13da6aeeeeb25e54590597e478b904c309`, with internal notes and local paths removed, so its text differs from that commit in places. The Twin Cells Launcher source is not published. The installer and launch scripts in the release ZIP are plain PowerShell and CMD files. The "Source code" archives on the Beta 1 release page are generated from the tag v0.5.0-beta.1, which still points at the earlier Alpha 3 snapshot.

The snapshot includes the platform and product code in **src/** (including Shared Loot, Pair progress, difficulty and DualSense), the 30 ported parts in **parts/**, the Steam worker in **src.SteamWorker/**, code derived from DeadCellsMultiplayerMod 0.5.1 with Twin Cells changes in **legacy/**, and offline checks in **tests/**.

To build, use PowerShell 7.6.9 with its own Roslyn compiler (no .NET SDK or NuGet), DCCM 35.13.5 host assemblies, the GameProxy generated from your game (Dead Cells Steam build 23762174), and the files pinned in **build/inputs.tsv** and **build/refs-manifest.tsv**. Copy **build/local.example.json** to **build/local.json**, fill in RefDir, ResPak and SteamApi64 with your local paths, and run:

```powershell
pwsh -NoProfile -File build/build.ps1 -Label dev -NoCommitStamp
```

The release was built with `-NoCommitStamp`, which keeps the commit out of the version string. Its TwinCells.dll SHA-256 is `3AA46F6980C62F4A2789F26DB566FEA94446FE16CC908E7036EBF541CC6639A4`. Because this snapshot's text differs from the release commit, a build from it is not expected to match that DLL byte for byte. The release checks and parts of the offline tests need inputs that are not in this repository, such as earlier builds used for comparison.

## Credits and licence

Twin Cells builds on [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) 0.5.1 by vaiserYT (Alexey) and uses [Dead Cells Core Modding](https://github.com/dead-cells-core-modding/core). DCCM is not bundled: the launcher downloads it from its official release, or you supply the archive. Dead Cells belongs to Motion Twin, Evil Empire and its rights holders. Twin Cells is an independent fan project, not affiliated with or endorsed by them. [MIT licence](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

## Reporting problems

Open an issue in [Twin Cells issues](https://github.com/Avenged-7wrx/TwinCells/issues). Include the version and build ID (for example 0.5.0-beta.1, 3AA46F69), your role (host or joining player), the level, what you did and what happened, and any setup messages or log lines. Before posting, remove personal folder paths, player names, email addresses, Steam IDs, IP addresses and lobby codes from logs and screenshots. Keep saves and account data private.
