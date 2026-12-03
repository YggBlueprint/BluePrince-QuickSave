# (BETA) QuickSave for Blue Prince

**QuickSave** adds a single-slot **"Take a Break"** mid-day suspend-and-resume system to **Blue Prince**, built on the MelonLoader framework.  

**SPOILERS**: Note that the code files of this project make no effort to hide the inner workings of the game. Don't read the code if you care about spoilers (or your sanity). 

## Features

- **"Take a Break" Lifecycle (Day 2+)**: Starting on **Day 2**, Pause Menu `SAVE & QUIT` becomes `QUICKSAVE & QUIT` (leaving `CALL IT A DAY` intact). On Day 1—before Blue Prince has created a vanilla save file for the profile—QuickSave/QuickLoad stay disabled and `SAVE & QUIT` retains its normal vanilla behavior. Quicksaves are stored in `UserData/YggBp-QuickSave/slot<N>.json` (obfuscated/compressed in `Release` builds to avoid accidental spoilers, or human-readable JSON in `Debug` builds—both builds can read each other's save files), kept across reloads for crash safety, and automatically deleted once you **Call it a Day** and Blue Prince completes its real save.
- **Main Menu Recovery**: On Day 2+ profiles, `Continue` becomes `CONTINUE (QUICKSAVE)` after validating profile slot, day, format version, and required room mods. Corrupt or mod-mismatched files are automatically quarantined to `.bak` so profiles are never soft-locked.
- **Full Restoration**: The mod is meant to completely snapshot your in-game day. If you've played a lot of Blue Prince, you'll know that means there's a lot of things that need to be restored. I've done some basic testing that this works for rooms, inventory, items, etc. but did not have time to test every single unlock and outside-of-manor save states. Please report bugs if you find any so I can fix them for others :)

## Installation & Configuration

### Installation
1. Download [MelonLoader](https://melonwiki.xyz/) and install it for **Blue Prince**, if you do not already have it.
2. Download the latest release ZIP from the [Releases](https://github.com/YggBlueprint/BluePrince-QuickSave/releases) page.
3. Extract the ZIP directly into your Blue Prince game folder (typically `C:\Program Files (x86)\Steam\steamapps\common\Blue Prince`) so that `YggBp-QuickSave.dll` is placed in `Mods/YggBp-QuickSave.dll`.
4. Launch the game. From Day 2 onwards, `SAVE & QUIT` in the in-game Pause Menu appears as `QUICKSAVE & QUIT`, and the Main Menu shows `CONTINUE (QUICKSAVE)` whenever a valid quicksave exists for your active profile and day.

## For Mod Authors
See [docs/MOD_INTEGRATION.md](docs/MOD_INTEGRATION.md) for how external mods can integrate with YggBp-QuickSave via declarative `YggBp-QuickSave-integration-rules.json` rules or the optional `YggBpQuickSave.Api` C# interfaces.

Please provide feedback on the integration points - I'm curious to know if there's a cleaner way to do this or APIs I should add to support whatever your mod is trying to do.

## Developer Tools (Debug Builds Only)
In `Debug` builds (excluded from `Release` DLLs), set `DevMode = true` in `MelonPreferences.cfg` to enable:
- `Ctrl + Shift + D`: Dump current room hierarchy/FSM diff to `UserData/YggBp-QuickSave/debug_diffs/`.
- `Ctrl + 1/2/3` and `Ctrl + Shift + 1/2/3`: Save/load manual test slots (`slot<N>_Manual.json`).
- `YggBpQuickSave.DebugUtils.QuickSaveTestHooks`: Single-expression static helpers callable from runtime C# consoles or test harnesses (`QuickSaveNow`, `QuickLoadNow`, `CheckCanSave`, `VerifySavedFileSummary`, `DumpCurrentRoomDiff`, `GetQuickSaveStatus`).

## Credits

Vibe-coded with Gemini Neon.