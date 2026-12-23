# UCH Level Library 1.3.0 for Barnyard

Search, filters and sorting for your local levels on the treehouse computer in Ultimate Chicken Horse, an **LVLNet 2.0** view of the LevelNET page, and random tournament-legal levels for the portals. This is the version for the **Barnyard client** ([compuch.gg](https://compuch.gg)). It is built on Barnyard's mod framework and does not load without it. For BepInEx without Barnyard, use the plain version in the [root of this repository](../README.md).

## Install

1. Install the Barnyard client, 1.0.3 or newer.
2. Put `LevelLibrary.dll` into `Ultimate Chicken Horse\BepInEx\plugins\mods\Level Library\`.
3. Start the game and open the treehouse computer.

Barnyard's window (**Shift+C**) shows the switches below on the Mods page. If the config file of plain version 1.2.5 is still there, its settings, filters and caches are kept.

While a build is not on Barnyard's approved list, its badge says "Casual only" and Barnyard switches it off in competitive matches.

## Features

| Switch | Default | What it does | Whom it affects |
|---|---|---|---|
| Local level search | On | Local Levels tab: search by name (`-word` excludes a word) or level ID, filters for type, saved date, modifiers and stage, four ways to sort. Every card shows its level ID. | Only you |
| LVLNet 2.0 view | On | A button on the LevelNET page that shows the LVLNet 2.0 list: tournament-legal filter, better search, more ways to sort, and an **L** on legal levels. | Only you |
| Random 4 and Revert | On | For the host: **Random 4** fills the level portals with random tournament-legal party levels. **Revert** puts the previous levels back. | The whole lobby, because everyone sees the host's portals. Guests do not need the mod. |

Setting for the LVLNet 2.0 view: `Start with LVLNet 2.0` (on). The button on the LevelNET page switches between the two lists at any time.

Every switch applies without a restart. In a lobby, a change to "Random 4 and Revert" can wait for the next loading screen. Cards, paging, loading, renaming and deleting stay the game's own. The mod changes nothing during a round.

In Barnyard's terms the mod is declared `Scope.Host`, `Effect.Tool`, `MatchPolicy.Allowed`, after its widest feature. The first two features narrow the scope to `Local`. "Random 4 and Revert" is `OffInMatch`.

## Together with Barnyard's own lists

Barnyard fills the level page itself for "Following", "For my skill" and levels opened from its bell tab. The mod leaves those pages alone.

- "Following" is an entry in the game's own main filter, and the LVLNet 2.0 list replaces that filter with its own Sort. To pick "Following", switch LVLNet 2.0 off with its button first.
- While "For my skill" is picked, the order comes from Barnyard. The LVLNet 2.0 Sort does nothing there.

## Internet

| Where | Why | When |
|---|---|---|
| `lvlnet.compuch.com` | The level list: names, codes, creators and which levels are tournament legal. Loaded with Barnyard's own LVLNet client. | Once per game start while the LVLNet 2.0 view is on, or on the first Random 4. Not at all if the saved copy is younger than 30 minutes. |
| The game's own server | Plays, ratings and difficulty of those levels, level lists, and the levels for the portals. These are the same requests the game makes. | While the LVLNet 2.0 view is on, and for Random 4 and Revert. |

The mod sends nothing about you or your levels. Its Internet switch on the Mods page stops the requests to `lvlnet.compuch.com` and the background refresh of level info. The saved list still works then. Local level search never goes online.

## Files the mod writes

- `BepInEx/config/com.nexus.uch.levellibrary.cfg`: the switches and the setting above.
- `BepInEx/config/com.nexus.uch.levellibrary.state.cfg`: your last used filters.
- `BepInEx/cache/LevelLibrary_*.tsv`: level index, level IDs and the LVLNet data.
- `BepInEx/cache/LevelLibrary_portal_backup.xml`: the portals before the first Random 4.

## For reviewers

- **What Barnyard cannot switch off:** one place starts a thread, `Background.Run` in `Source/Runtime.cs`. The framework has no replacement for it. It does two jobs:
  - The local level index reads and unpacks the saved level files, which takes several seconds with thousands of levels. It stops at the next file when "Local level search" goes off, and nothing starts while it is off.
  - Reading and writing the mod's own cache files. Each job handles one file and ends. A job that is already running finishes.
- Threads never touch game objects or the network.
- There are no own `Update`, `LateUpdate` or `OnGUI` methods, coroutines, own web requests, key reads or changes to game time or physics.
- **Patches:** all go through `Feature.Patch` and are listed in `Source/Hooks.cs`. Each hook reads its feature's switch before it changes anything.
- **Portals:** Random 4 and Revert only work with the host's authority. They use the game's own download and portal code.

## Build

You need Windows, the game, and the Barnyard client installed in it. In PowerShell:

```powershell
.\build.ps1
```

The result is `build\Level Library\LevelLibrary.dll`. The script finds the game through Steam. If it does not, or if Barnyard is not installed in that folder:

```powershell
.\build.ps1 -GamePath "D:\Games\Ultimate Chicken Horse" -CompUchPath "D:\Downloads\CompUCH.dll"
```

It uses the C# compiler that ships with Windows (.NET Framework 4, C# 5). Two builds of the same source have different hashes, because the compiler stamps each one.

| File | What is in it |
|---|---|
| `Source/LevelLibrary.cs` | Registration, features, local search and filters |
| `Source/Hooks.cs` | All patches |
| `Source/Runtime.cs` | Switches, step-by-step jobs, the thread start |
| `Source/LibraryIndex.cs` | Local level index and level IDs |
| `Source/LibraryUi.cs` | Controls on the treehouse computer |
| `Source/LvlNetCatalog.cs`, `LvlNetInfo.cs`, `LvlNetView.cs` | LVLNet 2.0 list, level info and page |
| `Source/PortalActions.cs`, `PortalLogic.cs` | Random 4 and Revert |
| `Source/PortalActionUi.cs`, `ActionLayout.cs` | Their two buttons |

## Licence

MIT, see [LICENSE](../LICENSE). Author: nexus. Not affiliated with Clever Endeavour Games.
