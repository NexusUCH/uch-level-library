# UCH Level Library 1.2.5

Search, filter and sort for your local levels on the treehouse computer in Ultimate Chicken Horse, plus an optional **LVLNet 2.0** view of LevelNET. Requires **BepInEx 5**; Harmony is already included with BepInEx.

## Which version do I need?

| Your setup | Version | Where |
|---|---|---|
| BepInEx 5 without Barnyard | 1.2.5 | This page. |
| Barnyard client ([compuch.gg](https://compuch.gg)) | 1.3.0 | [`barnyard/`](barnyard/README.md). Switches on Barnyard's Mods page. |

Use only one of them. Each needs its own setup: Barnyard does not load the plain version, and the Barnyard version does not load without Barnyard. Both have the same features: local level search, the LVLNet 2.0 view, and Random 4 / Revert for the host.

## Install

1. Close UCH.
2. Download `LevelLibrary-1.2.5.zip` from [Releases](../../releases) and unzip it.
3. Put the `Level Library` folder into `BepInEx/plugins/`.

Delete the folder to uninstall.

## Features

**Local levels tab**
- Search by name: several words must all match, `-word` excludes a word.
- Level ID search; every local level card shows its ID (`#108`) and the hover tip lists it too.
- Filters: type (all / challenge / party), saved within (day / week / month / year), modifiers (any / with / without), stage.
- Sort: newest, oldest, name A-Z, name Z-A.
- Cards, paging, loading, rename and delete stay the game's own.

**LevelNET page**
- LVLNet 2.0 mode (on by default, switch with its button on the LevelNET page): levels from lvlnet.compuch.com with a tournament-legal filter, better search and more sort options.
- Legal party maps get an **L** badge.

**Portals (host only)**
- **Random 4** fills the level portals with random tournament-legal party maps.
- **Revert** puts your previous portal setup back. The old setup is saved to `BepInEx/cache/LevelLibrary_portal_backup.xml` before the first change.

## Files the mod writes

- `BepInEx/config/com.nexus.uch.levellibrary.cfg`: `Start with LVLNet 2.0`.
- `BepInEx/config/com.nexus.uch.levellibrary.state.cfg`: last used filters (hidden from config menus).
- `BepInEx/cache/LevelLibrary_*.tsv`: level index, level IDs and LVLNet data.

Coming from an older download: the config file names changed, so your last used filters and the LVLNet 2.0 switch (on by default) start fresh once. Remove the old `Level Library` folder before installing.

## Network

Local search and filters never go online. LVLNet 2.0 mode downloads the level list from `https://lvlnet.compuch.com` (cached 30 minutes) and level info through the game's own servers.

## Large libraries

Up to 1.2.4 the Local levels tab could make the game lag with very large local libraries (about 2000 levels or more). 1.2.5 fixes this: the level index no longer allocates a new 8 MB decoder per level and no longer re-reads unreadable level files on every open.

**Updating from 1.2.4 or older:** remove the old `Level Library` folder first. The plugin ID changed in 1.2.5, so your last used filters and the LVLNet 2.0 switch start fresh once.

## Build from source

You need Windows (the built-in .NET Framework C# compiler) and your own UCH install with BepInEx 5:

```powershell
.\build.ps1                                   # default Steam path
.\build.ps1 -GameDirectory "D:\Games\Ultimate Chicken Horse"
```

Output: `build\Level Library\`. No game files are stored in this repo.

## License

MIT, see [LICENSE](LICENSE). Not affiliated with Clever Endeavour Games.
