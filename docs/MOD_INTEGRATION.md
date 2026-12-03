# Mod Integration Guide

External Blue Prince MelonLoader mods can integrate with **YggBp-QuickSave** in two ways:

1. **Declarative JSON Rules** — zero C# code required; ideal for content packs, room diff ignores, post-load FSM events, and `UserData/` side files.
2. **Optional C# API (`YggBpQuickSave.Api`)** — soft-dependency C# interfaces for custom rooms, custom items, arbitrary mod state, `CanSave` vetoes, and lifecycle hooks.

---

## 1. Declarative JSON Rules

On initialization, YggBp-QuickSave scans for rule manifests in two locations:
* `Mods/**/YggBp-QuickSave-integration-rules.json` (shipped directly inside your mod folder)
* `UserData/YggBp-QuickSave/rules/**/*.json` (user or pack overrides)

### Schema

```json
{
  "id": "MyMod.Rules",
  "ownerMod": "MyMod",
  "sideFiles": [
    "UserData/MyMod/saves/slot{slot}/unlocks.txt",
    "UserData/MyMod/saves/slot{slot}/*.json"
  ],
  "globalIgnorePaths": [
    "_MY_AMBIENT_FX"
  ],
  "rooms": {
    "MY CUSTOM ROOM": {
      "ignorePaths": [
        "_CULLABLE/AmbientParticles"
      ],
      "postLoadEvents": [
        { "path": "_GAMEPLAY/Mechanism", "fsm": "FSM", "event": "Refresh" }
      ]
    }
  }
}
```

### Fields

| Field | Description |
| --- | --- |
| `id` | Unique manifest identifier. |
| `ownerMod` | Mod name that owns these rules. |
| `sideFiles` | Relative paths under `UserData/` to snapshot during QuickSave and atomically restore during QuickLoad. Supports `{slot}` substitution (replaced with the active save slot number) and top-level filename wildcards (`*`). |
| `globalIgnorePaths` | Relative child path prefixes excluded from GameObject diffing across all rooms. |
| `rooms` | Map keyed by room **engine name** (case-insensitive, e.g. `"MY CUSTOM ROOM"`). |
| `rooms.<name>.ignorePaths` | Relative child path prefixes excluded from diffing for that room. |
| `rooms.<name>.postLoadEvents` | PlayMaker events fired after GameObject diffing is applied (`path: ""` targets the room root; `fsm` matches `PlayMakerFSM.FsmName`). |

> **Side-file security rules**: All `sideFiles` entries (whether declared via JSON or `QuickSaveApi.RegisterSideFile`) must be relative paths that resolve strictly inside `UserData/`.

---

## 2. Optional C# API (`YggBpQuickSave.Api`)

### Project Setup (Soft Dependency)

1. Reference `YggBp-QuickSave.dll` in your `.csproj` without copying it into your output:
   ```xml
   <Reference Include="YggBp-QuickSave">
     <HintPath>$(GameDir)\Mods\YggBp-QuickSave.dll</HintPath>
     <Private>false</Private>
   </Reference>
   ```
2. Declare YggBp-QuickSave as an optional MelonLoader dependency in your assembly attributes:
   ```csharp
   [assembly: MelonOptionalDependencies("YggBp-QuickSave")]
   ```
3. **Isolate all `YggBpQuickSave.Api` type references** in a separate helper class/method marked `[MethodImpl(MethodImplOptions.NoInlining)]`, and only invoke it after confirming `"YggBp-QuickSave"` is present in `MelonBase.RegisteredMelons`. This ensures the .NET JIT never attempts to resolve `YggBp-QuickSave.dll` when a player does not have YggBp-QuickSave installed.

```csharp
using System;
using System.Runtime.CompilerServices;
using MelonLoader;

public static class QuickSaveBridge
{
    public static void TryRegister()
    {
        bool installed = false;
        foreach (var melon in MelonBase.RegisteredMelons)
        {
            if (string.Equals(melon?.Info?.Name, "YggBp-QuickSave", StringComparison.OrdinalIgnoreCase))
            {
                installed = true;
                break;
            }
        }

        if (!installed)
            return;

        RegisterInternal();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterInternal()
    {
        YggBpQuickSave.Api.QuickSaveApi.RegisterRoomProvider(new MyRoomProvider());
        YggBpQuickSave.Api.QuickSaveApi.RegisterContributor(new MyModContributor());
        YggBpQuickSave.Api.QuickSaveApi.RegisterItemHook(new MyItemHook());
        YggBpQuickSave.Api.QuickSaveApi.RegisterSideFile("MyMod", "UserData/MyMod/saves/slot{slot}/state.json");

        YggBpQuickSave.Api.QuickSaveApi.OnDayCommitted += (slot, day) =>
        {
            // Fired once Blue Prince finishes a real "Call it a Day" save
        };
    }
}
```

---

### Core Interfaces

#### `IQuickSaveContributor` — Mod State & Save Vetoes

Register via `QuickSaveApi.RegisterContributor(contributor)` to persist custom mod state and optionally block QuickSave during unsafe mod-specific transitions (cutscenes, custom modals, animations).

```csharp
public interface IQuickSaveContributor
{
    string Id { get; }
    int SchemaVersion { get; }
    /// <summary>Lower values restore earlier (100=Pools, 200=Rooms, 300=State, 400=Player, 500=PostLoad).</summary>
    int LoadPriority { get; }

    bool CanSave(QuickSaveContext ctx, out string blockReason);
    string CaptureState(QuickSaveContext ctx);
    void RestoreState(string json, int savedSchemaVersion, QuickSaveContext ctx);
}
```

* Return `false` from `CanSave` with a concise player-facing `blockReason` to disable `QUICKSAVE & QUIT` and display a native popup if clicked.
* Return `null` from `CaptureState` if your mod has nothing to store for the current save.
* `RestoreState` receives the `savedSchemaVersion` that produced `json` so you can migrate older schemas cleanly.

#### `IRoomProvider` — Custom Rooms

Register via `QuickSaveApi.RegisterRoomProvider(provider)` if your mod adds custom draftable rooms.

```csharp
public interface IRoomProvider
{
    string OwnerModId { get; }
    bool CanHandleRoom(string engineName);
    int GetCurrentUpgradeLevel(string engineName);
    GameObject SpawnRoomForQuickLoad(SavedRoomInfo info, Transform roomSpawnPoolsParent);
    string CaptureRoomInstance(Transform roomRoot, SavedRoomInfo info);
    void RestoreRoomInstance(Transform roomRoot, string json, SavedRoomInfo info);
}
```

* **Important**: `OwnerModId` must match your mod's `[assembly: MelonInfo(..., "<Name>", ...)]` name. QuickSave records it in `Header.RequiredRoomMods` and checks `MelonBase.RegisteredMelons` on the Main Menu—if a player uninstalls your mod mid-day, QuickSave safely quarantines the incompatible quicksave to `.bak` instead of soft-locking the profile.
* `SpawnRoomForQuickLoad` should instantiate and return your room under `roomSpawnPoolsParent`; QuickSave then positions, rotates, activates it, triggers `Begin`, and syncs `THE GRID`, Map Tiles, and doors.
* `CaptureRoomInstance` / `RestoreRoomInstance` attach per-room JSON state alongside QuickSave's automatic Layer 3 hierarchy/FSM diff.

#### `IItemRestoreHook` — Custom Inventory Items

Register via `QuickSaveApi.RegisterItemHook(hook)` to restore custom items recorded in `Inventory.PickedUpItems`.

```csharp
public interface IItemRestoreHook
{
    string Id { get; }
    bool TryRestoreCustomItem(string itemName, QuickSaveContext ctx);
}
```

* QuickSave calls registered `IItemRestoreHook` handlers **before** attempting vanilla `Global Manager` pickup events or prefab lookups. Return `true` if your mod handled restoring `itemName`.

#### `QuickSaveApi.RegisterSideFile` & Lifecycle Events

* `QuickSaveApi.RegisterSideFile(string modId, string relativePathTemplate)` — programmatic equivalent of JSON `sideFiles` (subject to the same `UserData/` security rules).
* `QuickSaveApi.OnBeforeQuickSave` / `OnAfterQuickSave` (`Action<QuickSaveContext>`)
* `QuickSaveApi.OnBeforeQuickLoad` / `OnAfterQuickLoad` (`Action<QuickSaveContext>`)
* `QuickSaveApi.OnDayCommitted` (`Action<int slot, int day>`) — fired when Blue Prince commits a real Call-it-a-Day save and QuickSave deletes the consumed quicksave file.

---

### QuickLoad Execution Order

Understanding when QuickSave invokes each callback helps avoid race conditions:

1. **Phase 0**: Restore declared `SideFiles` → fire `OnBeforeQuickLoad`.
2. **Phase 1 (Layout)**: Call `IRoomProvider.SpawnRoomForQuickLoad` for custom rooms → place vanilla rooms → sync `THE GRID`, Map Tiles, `Rooms in House`, paintings/lights, and doors → capture fresh post-`Begin` baselines.
3. **Phase 2 (Systems & Inventory)**: Restore system FSMs/proxies → restore `Inventory` (calls `IItemRestoreHook.TryRestoreCustomItem`) → sync HUD display.
4. **Settle Window**: Wait `0.62s` behind the fullscreen fade curtain so delayed room spawners and pickup triggers settle.
5. **Phase 3 (World, Diffs & Mods)**: Restore world pickups → apply Layer 3 room/world diffs & run JSON `postLoadEvents` → run Layer 4 overrides → call `IRoomProvider.RestoreRoomInstance` → call `IQuickSaveContributor.RestoreState` (ascending by `LoadPriority`).
6. **Phase 4 (Player & Finalize)**: Stream terrain/underground `EnvironmentPart`s and place player safely on floor → final HUD/cursor sync → fire `OnAfterQuickLoad` → hide fade curtain.
