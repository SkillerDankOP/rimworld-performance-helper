Big colonies and long mod lists slow RimWorld down in a few known places. Performance Helper fixes those places, one measured change at a time, and every change gives the same result as the game would.

> **Still in active development.** This mod is new, so bugs can slip through. If something breaks, a comment saying what happened (with your Player.log from the RimWorld Logs folder) helps most. Replies can take a little while, thanks for your patience.

## Features
- **Faster starts**: Harmony's TypeByName becomes an index lookup (about 4.6 s saved on a 650-mod start), and Humanoid Alien Races skips about 1.8 s of IL reading.
- **Shorter autosaves**: planet data compresses through the native deflate, 120 to 260 ms faster per autosave. The game's own loader reads it back, and that is checked before it turns on.
- **No more world stalls**: the generated-location count every 90,000 ticks no longer scans every tile (115 to 240 ms on a large world).
- **Mod fixes**: Mod Settings Framework lookups (an 11.7 s freeze with ReGrowth), Researchable Stat Upgrades and Dual Wield melee verbs.
- **Smaller wins everywhere**: a lock-free sealed type check in every GetComp.
- **Switch any of it live**: each fix has its own switch in the mod settings, so you can compare with and without.
- **Recorder**: writes TPS, frame time, memory and colony size to a CSV in your save data folder, for your own measurements.

## Requirements
- RimWorld 1.7 and [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077).
- Load it after Harmony. Fixes for other mods only switch on when those mods are active.

## Notes
- Every fix keeps the game's results the same; a fix that fails its own check turns itself off and says so in the log.
- Safe to add or remove at any time; saves stay readable without it.

## More mods by SkillerDankOP
- [Mod Fixes](https://steamcommunity.com/sharedfiles/filedetails/?id=3848549353)
- [Minds](https://steamcommunity.com/sharedfiles/filedetails/?id=3848547369)

## Source and issues
[github.com/SkillerDankOP/rimworld-performance-helper](https://github.com/SkillerDankOP/rimworld-performance-helper)

## Building
- .NET 10 SDK and RimWorld 1.7 with Harmony. `dotnet build Source/WaylithPerf.csproj -c Release` writes the assembly to Mod/1.7/Assemblies.
- `python tools/check.py` checks About.xml; CI runs it on every push.

## Repository layout
- `Mod/`: the mod folder as it ships.
- `Source/`: the optimizations, the recorder and the profiler.
- `tools/`: benchmark, recording and analysis scripts for your own measurements, and the CI check.

## Steam Workshop
[Performance Helper](https://steamcommunity.com/sharedfiles/filedetails/?id=3848549396)
