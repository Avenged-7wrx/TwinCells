# Twin Cells

**Two-player co-op for Dead Cells.** [Русская версия](README_ru.md)

**Beta 1.3 · 0.5.3-beta.1 · Windows x64 · Launcher 1.0.3.** Twin Cells runs on the mod loader Dead Cells Core Modding (DCCM) 35.13.5.

## Install or update

Download **TwinCellsLauncher.exe** from the [latest release](https://github.com/Avenged-7wrx/TwinCells/releases/latest). For Beta 1.3 that is the [v0.5.3-beta.1 release](https://github.com/Avenged-7wrx/TwinCells/releases/tag/v0.5.3-beta.1). The launcher has the Beta 1.3 kit built in, so this is the only file you need from the release. The EXE has no publisher signature, so Windows SmartScreen may warn about it. Its SHA-256 is in **TwinCellsLauncher.exe.sha256** on the release page. If Windows Smart App Control is on, it may block the launcher and the DCCM mod loader because they have no publisher signature. The launcher shows a warning when Smart App Control is on.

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
4. Both players sign in to Steam with their own accounts and add each other as Steam friends. Check that both launchers show 0.5.3-beta.1 and the same build ID, then press **PLAY CO-OP**.
5. In the game's co-op menu, the host (the player who creates the game) chooses **Host game → Steam → Friends only**. The guest (the player who joins) chooses **Join game** and joins the host's lobby. When both players are ready, the host starts the run.

The co-op copy is a separate copy of the game with its own saves in its **save** folder. Your Steam game and its saves are not changed.

### Update an existing copy

Back up your co-op saves (the **save** folder in your co-op folder) on both PCs first. The launcher also backs them up before it replaces files. Beta 1.3 cannot play with Beta 1.2 or with the test build 0.5.3-beta.0. Both players need to update.

- **Beta 1, Beta 1.1, Beta 1.2 or the test build 0.5.3-beta.0 with launcher 1.0.3.** Close the game and choose **Tools → Updates → Check now → Install update**. You do not have to remove the test build first.
- **Launcher 1.0.0–1.0.2.** Close the game. Open **UPDATES** (1.0.0) or **Tools → Updates** (1.0.1 and later), select **Check now** and choose **Update launcher to 1.0.3**. When 1.0.3 opens, go to **Tools → Updates** and select **Install update** for 0.5.3-beta.1. If the launcher update is unavailable or fails, close the old launcher and run the Beta 1.3 EXE; it replaces the installed launcher. Keep the same co-op folder.
- **Alpha 3 or Alpha 4 installed from a ZIP.** Run TwinCellsLauncher.exe from Beta 1.3, choose **I already have Twin Cells** on the **Set up Twin Cells** screen and select your co-op folder. Launcher 1.0.3 checks the copy against local data, so you do not need the old ZIP. If it asks for the loader, select the official DCCM 35.13.5 `win-x64.zip` without extracting it. Then install the update from **Tools → Updates**.
- **Alpha 1 or Alpha 2.** Keep the old folder and create a fresh copy in an empty folder.
- **Damaged alpha copy.** If an alpha copy is damaged or its loader archive is missing, choose **Re-create copy (keep saves)** when the launcher offers it. It installs Beta 1.3 as a new copy, copies your saves and LAN pairing into it and keeps the old folder.

To go back, use **Tools → Updates → Restore previous version**. It works only from local backup files; the launcher cannot download a missing backup.

The launcher checks for updates on its own and installs only releases signed with the Twin Cells release key. The [Beta 1.3 install guide](https://github.com/Avenged-7wrx/TwinCells/releases/download/v0.5.3-beta.1/INSTALL-EN.md) (it downloads as a Markdown file) covers recovery messages, updating from local files and a separate install from the ZIP without the launcher.

## What's in Beta 1.3

- **Pair progress** lets the two players continue a run together with both heroes. A run in a manual save slot (without this mode) can be continued only by the host alone.
- **Shared Loot.** Both players select **Pair progress**, and the host chooses **Shared Loot** for a new run. Gold goes into one shared bank, each player gets the cells, and equipment goes to whoever picks it up. It also works while you are in different rooms.
- **Difficulty.** The host chooses Easy, Normal or Hard for a new run.
- **Co-op guide.** A guide who looks like the Architect meets you in the first room and explains the rules of co-op. You can turn the guide off or bring them back in **Options → Multiplayer settings**.
- **DualSense.** The controller responds to running, jumping, doors, lifts, teleports, chests, parries, dive attacks, healing, traps, purchases and your partner going down. Turn on Vibration in the game settings; a USB connection works best.
- **Twin Cells Launcher 1.0.3.** One download with the kit built in. It sets up and repairs the co-op copy, starts co-op, shows which build your partner needs, installs signed updates and can restore the previous version.

Known limitations:

- Scrolls, food and shop stock stay separate for each player. With **Shared Loot**, take turns at shops so the shared gold is not spent twice.
- With **Shared Loot**, enter side rooms together. Otherwise each of you finds a separate copy of a weapon that lay there from the start.
- Endings play only on the host's screen.
- Beta 1.3 cannot connect to Beta 1.2, to earlier versions or to the test build 0.5.3-beta.0. Both players need 0.5.3-beta.1 with the same build ID.
- Only the Steam version of Dead Cells, build 23762174, is supported. If a Steam update changes the game, you cannot set up a new copy; an existing co-op copy is not affected.
- Windows x64 only, and Steam must be online to play.
- We are still confirming the fix for the rare crash during level changes. That crash has not happened again in our tests, but once another one closed the host's game while a new run was loading. If the game crashes during a level change or after you quit to the main menu, [let us know](https://github.com/Avenged-7wrx/TwinCells/issues).
- The [release notes](https://github.com/Avenged-7wrx/TwinCells/releases/tag/v0.5.3-beta.1) list the other main known problems.

## What's new in Beta 1.3

- The guest's damage is now exact. The number over an enemy shows how much health it really loses. Some bosses are an exception: they lose a few percent less than it shows, as in the solo game.
- The balance has changed. The guest now deals full damage: critical hits, bleeding, grenades and turrets all count. But one hit no longer counts a second time through the copy of your hero on your partner's screen. In co-op, the Giant's health is now raised as much as that of other bosses.
- You can split up now. The guest is no longer thrown back to the menu when you spend more than two minutes in different rooms of a floor. Enemies around a guest who is alone move, fight and die as usual.
- With **Shared Loot**, each of you can collect loot alone in a room. Gems and cells no longer stick to the guest, and a gem on the floor pays only once.
- The guest's lift starts at once, and new floors load for the guest almost as fast as for the host.
- In **Pair progress**, quitting now also saves the run when the host carries an item found on the same floor. A finished run leads both of you straight into the next one. If the guest drops out and the host plays on alone, you can return to your last shared save.
- The co-op menus now work with the keyboard.

[Full Beta 1.3 release notes](https://github.com/Avenged-7wrx/TwinCells/releases/tag/v0.5.3-beta.1)

## What's next

Shared Loot may later cover more of the game, such as scrolls, shop spending and other rewards. Nothing is scheduled yet.

## Source and building

This repository holds the cleaned source snapshot of the Twin Cells mod for **Beta 1.3** (0.5.3-beta.1, network protocol 113). Internal notes and local paths have been removed. The `v0.5.3-beta.1` tag and the "Source code" archives on the release page match this snapshot. The previous commit contains the Beta 1.2 snapshot. The Twin Cells Launcher source is not published. The installer and launch scripts in the release ZIP are plain PowerShell and CMD files.

The snapshot includes the platform and product code in **src/** (including Shared Loot, Pair progress, difficulty and DualSense), the 30 parts ported from Alpha 2 and the co-op guide (`31-CoopGuide`) in **parts/**, the Steam worker in **src.SteamWorker/**, code derived from DeadCellsMultiplayerMod 0.5.1 with Twin Cells changes in **legacy/**, and offline checks in **tests/**.

To build, use PowerShell 7.6.9 with its own Roslyn compiler (no .NET SDK or NuGet), DCCM 35.13.5 host assemblies, the GameProxy generated from your game (Dead Cells Steam build 23762174), and the files pinned in **build/inputs.tsv** and **build/refs-manifest.tsv**. Copy **build/local.example.json** to **build/local.json**, fill in RefDir, ResPak and SteamApi64 with your local paths, and run:

```powershell
pwsh -NoProfile -File build/build.ps1 -Label dev -NoCommitStamp
```

The release was built with `-NoCommitStamp`, which keeps the commit out of the version string. Because this snapshot's text differs from the release commit, a build from it is not expected to match that DLL byte for byte. The release checks and parts of the offline tests need inputs that are not in this repository, such as earlier builds used for comparison.

## Credits and licence

Twin Cells builds on [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) 0.5.1 by vaiserYT (Alexey) and uses [Dead Cells Core Modding](https://github.com/dead-cells-core-modding/core). DCCM is not bundled: the launcher downloads it from its official release, or you supply the archive. Dead Cells belongs to Motion Twin, Evil Empire and its rights holders. Twin Cells is an independent fan project, not affiliated with or endorsed by them. [MIT licence](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

## Reporting problems

Open an issue in [Twin Cells issues](https://github.com/Avenged-7wrx/TwinCells/issues). Include the version and build ID, your role (host or guest), the level, what you did and what happened, and any setup messages or log lines. Before posting, remove personal folder paths, player names, email addresses, Steam IDs, IP addresses and lobby codes from logs and screenshots. Keep saves and account data private.
