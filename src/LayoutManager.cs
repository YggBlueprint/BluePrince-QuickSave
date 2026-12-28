using System;
using System.Collections;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave
{
    /// <summary>
    /// Layer 1: Direct room placement with full native Blue Prince sync (THE GRID, Map Tiles,
    /// Rooms in House, LIGHTS FSM, WINDOW SWAP, native Door Code CHECK DOORS 2, Garage/Secret Garden
    /// exterior links, Outer Room, duplicates, Foundation, and pre/post-upgrade variants).
    /// </summary>
    public static class LayoutManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static LayoutSnapshot Capture(QuickSaveContext ctx, Dictionary<string, GameObject> outLiveRoomsByKey)
        {
            DraftVariantTracker.SyncNow(isLiveDraft: false);

            var layout = new LayoutSnapshot
            {
                FoundationTile = FsmHelper.GetFsmInt("/Global Persitent Manager", "foundaiton tile", logError: false) ?? 0,
                FoundationRotation = GetPersistentFloat("FoundationRotation"),
                FoundationElevatorDown = FsmHelper.GetFsmBool("/Global Persitent Manager", "Foundation Elevator Down") ?? false
            };

            var records = DraftVariantTracker.OrderedRecords;
            for (int i = 0; i < records.Count; i++)
            {
                var rec = records[i];
                if (rec.GameObject == null || !rec.GameObject.activeInHierarchy) continue;

                bool isGarage = GarageOrientationPolicy.IsGarageEngine(rec.EngineName);
                var saved = new SavedRoomSnapshot
                {
                    Key = rec.Key,
                    Name = rec.Name,
                    EngineName = rec.EngineName,
                    PrefabName = rec.PrefabName,
                    UpgradeLevelAtDraft = rec.UpgradeLevelAtDraft,
                    Column = rec.Column,
                    Rank = rec.Rank,
                    Rotation = isGarage ? ManorExtensions.ToRotation(rec.GameObject.transform.eulerAngles.y) : rec.Rotation,
                    IsOuterRoom = rec.IsOuterRoom,
                    ExactPosition = rec.IsOuterRoom ? new Vec3Dto(rec.ExactPosition) : null,
                    ExactRotationY = rec.IsOuterRoom ? rec.GameObject.transform.eulerAngles.y : (float?)null,
                    DraftOrderIndex = rec.DraftOrderIndex,
                    OwnerModId = rec.OwnerModId,
                    Doors = CaptureRoomDoors(rec.GameObject),
                    GaragePierce = isGarage && IsGarageInPierceMode(rec.GameObject)
                };

                var provider = QuickSaveApi.FindRoomProvider(rec.EngineName);
                if (provider != null)
                {
                    try
                    {
                        var info = ToSavedRoomInfo(saved);
                        saved.ModRoomStateJson = provider.CaptureRoomInstance(rec.GameObject.transform, info);
                        saved.OwnerModId = provider.OwnerModId;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[Layout] IRoomProvider.CaptureRoomInstance failed for '{rec.EngineName}': {ex}");
                    }
                }

                if (rec.IsOuterRoom)
                {
                    layout.OuterRoom = saved;
                    layout.DraftOrder.Add($"{saved.Name} (Outer)");
                }
                else
                {
                    layout.Rooms.Add(saved);
                    layout.DraftOrder.Add($"{saved.Name} ({new ManorPosition(saved.Rank, saved.Column)})");
                }

                outLiveRoomsByKey[saved.Key] = rec.GameObject;
            }

            // Always ensure Entrance Hall (C1) is tracked in Rooms if not already present
            bool hasEntrance = false;
            for (int i = 0; i < layout.Rooms.Count; i++)
            {
                if (string.Equals(layout.Rooms[i].Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase))
                {
                    hasEntrance = true;
                    break;
                }
            }
            if (!hasEntrance)
            {
                layout.Rooms.Insert(0, new SavedRoomSnapshot
                {
                    Key = "C1#0",
                    Name = "Entrance Hall",
                    EngineName = "ENTRANCE HALL",
                    PrefabName = "Entrance Hall",
                    Column = Column.C,
                    Rank = Rank.R1,
                    Rotation = Rotation.Rotate0,
                    DraftOrderIndex = -1
                });
            }

            return layout;
        }

        public static IEnumerator RestoreLayoutCoroutine(
            LayoutSnapshot layout,
            QuickSaveContext ctx,
            Dictionary<string, GameObject> outPlacedByKey)
        {
            if (layout == null) yield break;

            var roomContainer = SceneCache.RoomSpawnPoolsGo;
            if (roomContainer == null)
            {
                Logger.Error("[Layout] __SYSTEM/Room Spawn Pools not found.");
                yield break;
            }

            DraftVariantTracker.SuppressTracking = true;
            DraftVariantTracker.Reset();
            DraftVariantTracker.SuppressTracking = true;

            // Index and park all existing pooled rooms under Room Spawn Pools
            var existingPool = new Dictionary<string, Queue<GameObject>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < roomContainer.transform.childCount; i++)
            {
                var childGo = roomContainer.transform.GetChild(i).gameObject;
                string clean = DraftVariantTracker.StripCloneSuffix(childGo.name);
                if (!existingPool.TryGetValue(clean, out var q))
                {
                    q = new Queue<GameObject>();
                    existingPool[clean] = q;
                }
                q.Enqueue(childGo);

                if (!string.Equals(clean, "Entrance Hall", StringComparison.OrdinalIgnoreCase))
                {
                    childGo.transform.position = new Vector3(-1000f, -1000f, -1000f);
                    childGo.SetActive(false);
                }
            }

            bool[,] occupancy = new bool[5, 9];
            occupancy[Column.C.ToX(), Rank.R1.ToZ()] = true; // Entrance Hall
            occupancy[Column.C.ToX(), Rank.R9.ToZ()] = true; // Antechamber

            var placedList = new List<(SavedRoomSnapshot saved, GameObject go)>(layout.Rooms.Count + 1);

            // Sort by DraftOrderIndex so rooms instantiate in original sequence
            var orderedRooms = new List<SavedRoomSnapshot>(layout.Rooms);
            orderedRooms.Sort((a, b) => a.DraftOrderIndex.CompareTo(b.DraftOrderIndex));

            // Pre-populate full grid occupancy BEFORE placing rooms so Door Code setup knows every neighbor immediately
            for (int i = 0; i < orderedRooms.Count; i++)
            {
                var r = orderedRooms[i];
                if (!r.IsOuterRoom && r.Column != Column.Unspecified && r.Rank != Rank.Unspecified)
                    occupancy[r.Column.ToX(), r.Rank.ToZ()] = true;
            }

            for (int i = 0; i < orderedRooms.Count; i++)
            {
                var saved = orderedRooms[i];
                GameObject placed = PlaceSingleRoom(saved, roomContainer.transform, existingPool, occupancy, ctx);
                if (placed != null)
                {
                    outPlacedByKey[saved.Key] = placed;
                    placedList.Add((saved, placed));
                    DraftVariantTracker.RegisterRestoredRoom(placed, saved);
                }
            }

            // Always clear stale Standalone Culling children unconditionally (covers both replacing an
            // existing Outer Room and in-place QuickLoading back to an earlier save with OuterRoom == null).
            ClearStaleStandaloneCullingChildren();

            // Restore Outer Room if drafted
            if (layout.OuterRoom != null)
            {
                GameObject outerGo = PlaceSingleRoom(layout.OuterRoom, roomContainer.transform, existingPool, occupancy, ctx);
                if (outerGo != null)
                {
                    outPlacedByKey[layout.OuterRoom.Key] = outerGo;
                    placedList.Add((layout.OuterRoom, outerGo));
                    DraftVariantTracker.RegisterRestoredRoom(outerGo, layout.OuterRoom);
                }
            }

            // Sync Map Tiles, THE GRID tile occupancy, and Rooms in House BEFORE firing Door Code checks
            SyncGridAndMap(layout, placedList);

            // Wait 1 frame so all room Begin FSMs + Awake/Start + Window Swaps settle
            yield return null;

            // Re-run each room's _GAMEPLAY/*ART* (letter-pair paintings) and _CULLABLE/_Lights (TileLayer)
            // synchronously with PLAN MANAGEMENT.RotatorTarget set to THAT room's exact Tile N so deferred
            // Unity Start() frames can never cross-contaminate paintings or light layers between rooms!
            for (int i = 0; i < placedList.Count; i++)
            {
                var (saved, go) = placedList[i];
                if (go == null) continue;
                if (GarageOrientationPolicy.IsGarageEngine(saved.EngineName))
                    EnsureGarageOrientation(go, saved);
                if (saved.IsOuterRoom) continue;
                if (string.Equals(saved.Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase)) continue;
                var tileGo = SetTargetTileContext(saved);
                if (tileGo != null)
                    RefreshRoomArtAndLights(go, tileGo, forceRefresh: true);
            }

            // Native Door Sync + Bidirectional Door Cleanup (eliminates rotated double-door bug)
            SyncAllDoors(placedList, occupancy);

            yield return null;

            // Capture clean post-Begin baselines for QuickLoaded rooms BEFORE Phase 3 applies saved diffs,
            // so subsequent QuickSave #2+ cycles retain full DestroySelf tombstone & minimal-diff accuracy!
            for (int i = 0; i < placedList.Count; i++)
            {
                var (saved, go) = placedList[i];
                if (go == null || string.Equals(saved.Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase)) continue;
                string bKey = SceneBaselineTracker.MakeRoomBaselineKey(saved.PrefabName, saved.UpgradeLevelAtDraft);
                SceneBaselineTracker.GetOrCaptureBaselineNow(go.transform, bKey, saved.EngineName, isWorld: false);
            }

            DraftVariantTracker.SuppressTracking = false;
            Logger.Msg($"[Layout] Restored {placedList.Count} room(s) (outer={(layout.OuterRoom != null ? layout.OuterRoom.Name : "none")}).");
        }

        private static GameObject PlaceSingleRoom(
            SavedRoomSnapshot saved,
            Transform container,
            Dictionary<string, Queue<GameObject>> existingPool,
            bool[,] occupancy,
            QuickSaveContext ctx)
        {
            bool isEntrance = string.Equals(saved.Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase);
            if (isEntrance)
            {
                return SceneCache.FindByPath("/ROOMS/Entrance Hall")
                    ?? SceneCache.FindByPath("/__SYSTEM/Room Spawn Pools/Entrance Hall");
            }

            // Set PLAN MANAGEMENT.RotatorTarget & THE GRID target tile context BEFORE Instantiate/SetActive(true)
            // so room Awake/OnEnable FSMs (_GAMEPLAY/ART letter-pair paintings & _CULLABLE/_Lights TileLayer)
            // read the exact Tile Art material and TileLayer instead of null (which makes paintings solid pink!).
            GameObject tileGo = null;
            if (!saved.IsOuterRoom)
                tileGo = SetTargetTileContext(saved);

            // Temporarily apply this room's exact UpgradeLevelAtDraft on /Global Persitent Manager BEFORE
            // Instantiate/SetActive/Begin so pre-upgrade vs. post-upgrade variants initialize accurately!
            ApplyDraftTimeUpgradeLevel(saved);

            GameObject roomGo = null;

            // 1. Custom mod room via IRoomProvider
            var provider = QuickSaveApi.FindRoomProvider(saved.EngineName);
            if (provider != null)
            {
                try
                {
                    roomGo = provider.SpawnRoomForQuickLoad(ToSavedRoomInfo(saved), container);
                }
                catch (Exception ex)
                {
                    Logger.Error($"[Layout] IRoomProvider.SpawnRoomForQuickLoad failed for '{saved.EngineName}': {ex}");
                }
            }

            // 2. Pooled instance matching exact PrefabName (preserves pre-upgrade vs post-upgrade variant!)
            // For Outer Rooms, never reuse a gutted childCount == 0 pooled shell whose _CULLABLE was reparented
            // into /Standalone Rooms/Standalone Culling during an earlier draft in the same session.
            bool fromPool = false;
            if (roomGo == null && !string.IsNullOrEmpty(saved.PrefabName) &&
                existingPool.TryGetValue(saved.PrefabName, out var q) && q.Count > 0)
            {
                while (q.Count > 0)
                {
                    var candidate = q.Dequeue();
                    if (candidate == null) continue;
                    if (saved.IsOuterRoom && candidate.transform.childCount == 0) continue;
                    roomGo = candidate;
                    fromPool = true;
                    break;
                }
            }

            // 3. Instantiate from Room Engine or canonical sharedassets2 prefab matching exact PrefabName
            if (roomGo == null)
            {
                GameObject prefab = ResolveRoomPrefab(saved);
                if (prefab != null)
                {
                    roomGo = UnityEngine.Object.Instantiate(prefab, container);
                    string baseName = saved.PrefabName ?? saved.Name;
                    // Give duplicate rooms (e.g. Chamber of Mirrors) unique names so scene path lookups never collide
                    int dupIndex = CountActiveRoomsWithBaseName(container, baseName);
                    roomGo.name = dupIndex == 0 ? baseName : $"{baseName}(Clone){(dupIndex + 1):D3}";
                }
            }

            if (roomGo == null)
            {
                Logger.Warning($"[Layout] Could not resolve prefab for room '{saved.Name}' (engine='{saved.EngineName}', prefab='{saved.PrefabName}').");
                return null;
            }

            Vector3 targetPos = saved.IsOuterRoom
                ? (saved.ExactPosition != null ? saved.ExactPosition.ToVector3() : DraftVariantTracker.OuterRoomAnchor)
                : ManorExtensions.GetWorldPosition(saved.Rank, saved.Column);
            float targetYaw = saved.IsOuterRoom
                ? (saved.ExactRotationY ?? 124.23f)
                : saved.Rotation.ToRotationY();
            float spawnYaw = GarageOrientationPolicy.ResolvePreBeginSpawnYaw(
                saved.EngineName, targetYaw, saved.IsOuterRoom, saved.GaragePierce, fromPool);

            roomGo.transform.position = targetPos;
            roomGo.transform.rotation = Quaternion.Euler(0f, spawnYaw, 0f);

            roomGo.SetActive(true);

            // Belt-and-suspenders: if a room came from the pre-warmed SpawnPool (or its ART/_Lights FSM ran
            // before RotatorTarget was bound), re-run its Tile Art / TileLayer initialization while RotatorTarget == tileGo.
            if (!saved.IsOuterRoom && tileGo != null)
                RefreshRoomArtAndLights(roomGo, tileGo, forceRefresh: fromPool);

            // Outer Rooms (Toolshed, Shrine, Shelter, Tomb, Monk rooms, etc.) use EnvironmentPart for Addressables static meshes
            // and move _CULLABLE into /Standalone Rooms/Standalone Culling; stream meshes BEFORE TriggerRoomBegin!
            if (saved.IsOuterRoom)
            {
                try
                {
                    var envParts = roomGo.GetComponentsInChildren<EnvironmentPart>(true);
                    if (envParts != null && envParts.Length > 0)
                    {
                        var mgr = AddressablesManager.Instance;
                        for (int epIdx = 0; epIdx < envParts.Length; epIdx++)
                        {
                            var ep = envParts[epIdx];
                            if (ep == null || ep.IsSet || ep.IsLoading) continue;
                            if (mgr != null) mgr.SetEnvironmentMeshes(ep);
                            else ep.SetEnvironmentMeshes();
                        }
                    }
                    FsmHelper.SendEvent("/Standalone Rooms/Standalone Culling", "activate");

                    // Clear the pre-draft West Path dead-end blocker behind Rustic Door
                    var outerDeadEnd = SceneCache.FindByPath("/TERRAIN/WEST SECTOR/N DeadEnd", useCache: false);
                    if (outerDeadEnd != null && outerDeadEnd.activeSelf)
                        outerDeadEnd.SetActive(false);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Layout] Outer Room EnvironmentPart stream warning for '{saved.Name}': {ex.Message}");
                }
            }

            // Fire Begin so room light layers, Addressables meshes, and interior FSMs initialize.
            // For fresh Monk Outer Garage, set Global Manager.outerdraft = true around Begin so
            // Garage's Outerdraft state runs natively (destroying Manor facade breakers & firing Rotate 2).
            bool toggleOuterGarageFlag = saved.IsOuterRoom && !fromPool && GarageOrientationPolicy.IsGarageEngine(saved.EngineName);
            bool prevOuterDraft = false;
            if (toggleOuterGarageFlag)
            {
                prevOuterDraft = FsmHelper.GetFsmBool("/Global Manager", "outerdraft") ?? false;
                FsmHelper.SetFsmBool("/Global Manager", "outerdraft", true);
            }
            try
            {
                RoomHelper.TriggerRoomBegin(roomGo);
            }
            finally
            {
                if (toggleOuterGarageFlag)
                    FsmHelper.SetFsmBool("/Global Manager", "outerdraft", prevOuterDraft);
            }

            if (saved.IsOuterRoom)
            {
                // Register Monk-blessed standard Manor rooms with GridManager's outer-room registry
                try
                {
                    var roomComp = roomGo.GetComponent<Room>();
                    if (roomComp != null)
                        GridManager.Instance?.RegisterOuterNormalRoom(roomComp);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Layout] RegisterOuterNormalRoom warning for '{saved.Name}': {ex.Message}");
                }

                // Neutralize interior Door Code 0.4s Wait timers on Monk-blessed Standard Outer Rooms
                // so fresh prefabs don't run Manor CHECK DOORS against out-of-bounds West Path coordinates.
                InitializeOuterRoomDoorsImmediate(saved, roomGo);
            }
            else
            {
                // Immediately neutralize Door Code's 0.4s autodestruct race and populate exact TargetTile / lock state
                InitializeRoomDoorsImmediate(saved, roomGo, occupancy);
            }

            // Handle Garage exterior link cleanly
            if (string.Equals(saved.EngineName, "GARAGE", StringComparison.OrdinalIgnoreCase))
                SyncGarageExterior(roomGo, saved);

            return roomGo;
        }

        private static GameObject SetTargetTileContext(SavedRoomSnapshot saved)
        {
            int tileIdx = new ManorPosition(saved.Rank, saved.Column).TileIndex;
            if (tileIdx < 1 || tileIdx > 46) return null;

            string tileName = $"Tile {tileIdx}";
            var tileGo = SceneCache.FindByPath($"__SYSTEM/THE GRID/{tileName}");
            var mapTileGo = tileGo != null ? tileGo.transform.Find($"Map Tile {tileIdx}")?.gameObject : null;

            var gridFsm = FsmHelper.FindFsm(SceneCache.TheGridGo);
            if (gridFsm?.FsmVariables != null)
            {
                SetIntVar(gridFsm.FsmVariables, "Target Tile", tileIdx);
                SetIntVar(gridFsm.FsmVariables, "Taret Rank", (int)saved.Rank);
                SetGoVar(gridFsm.FsmVariables, "TargetTile-Gameobject", tileGo);
                SetGoVar(gridFsm.FsmVariables, "TargetTileChild", mapTileGo);
                var ts = gridFsm.FsmVariables.FindFsmString("TargetTile-String");
                if (ts != null) ts.Value = tileName;
            }

            var pmGo = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/PLAN MANAGEMENT");
            var pmFsm = FsmHelper.FindFsm(pmGo);
            if (pmFsm?.FsmVariables != null)
            {
                SetGoVar(pmFsm.FsmVariables, "RotatorTarget", tileGo);
                SetIntVar(pmFsm.FsmVariables, "TargetTile", tileIdx);
                SetIntVar(pmFsm.FsmVariables, "TargetRank", (int)saved.Rank);
                SetGoVar(pmFsm.FsmVariables, "MapTile", mapTileGo);
                SetGoVar(pmFsm.FsmVariables, "TargetTileChild", mapTileGo);
            }

            return tileGo;
        }

        private static void RefreshRoomArtAndLights(GameObject roomGo, GameObject tileGo, bool forceRefresh)
        {
            if (roomGo == null || tileGo == null) return;

            var tileFsm = FsmHelper.FindFsm(tileGo);
            var expectedArt = tileFsm?.FsmVariables?.FindFsmMaterial("Tile Art")?.Value;
            int expectedLayer = tileFsm?.FsmVariables?.FindFsmInt("TileLayer")?.Value ?? 0;

            // 1. Refresh letter-pair painting puzzle FSMs (_GAMEPLAY/ART, ART L1, L1 - ART, L3 ART, etc.)
            Transform gp = roomGo.transform.Find("_GAMEPLAY")
                ?? roomGo.transform.Find("_GAMEPLAY ")
                ?? roomGo.transform.Find("GamePlay");
            if (gp != null)
            {
                for (int i = 0; i < gp.childCount; i++)
                {
                    var child = gp.GetChild(i);
                    if (child == null || child.name.IndexOf("ART", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    var artFsm = FsmHelper.FindFsm(child.gameObject);
                    if (artFsm?.FsmVariables == null) continue;

                    var roomArtVar = artFsm.FsmVariables.FindFsmMaterial("This Room's Art");
                    if (roomArtVar == null) continue;

                    bool needsArt = forceRefresh ||
                                    roomArtVar.Value == null ||
                                    (expectedArt != null && roomArtVar.Value != expectedArt);
                    if (needsArt && artFsm.Fsm != null)
                    {
                        try { artFsm.Fsm.SetState("State 1"); } catch { }
                    }
                }
            }

            // 2. Refresh room lighting layer FSMs (_CULLABLE/_Lights, _Lights (basic), LIGHTS FSM)
            Transform cull = roomGo.transform.Find("_CULLABLE");
            if (cull != null && expectedLayer > 0)
            {
                for (int i = 0; i < cull.childCount; i++)
                {
                    var child = cull.GetChild(i);
                    if (child == null || child.name.IndexOf("Light", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    var lightsFsm = FsmHelper.FindFsm(child.gameObject);
                    var layerVar = lightsFsm?.FsmVariables?.FindFsmInt("TileLayer");
                    if (layerVar == null) continue;

                    if (forceRefresh || layerVar.Value != expectedLayer)
                    {
                        try { lightsFsm.Fsm.SetState("State 1"); } catch { }
                    }
                }
            }
        }

        private static int CountActiveRoomsWithBaseName(Transform container, string baseName)
        {
            if (container == null || string.IsNullOrEmpty(baseName)) return 0;
            int count = 0;
            for (int i = 0; i < container.childCount; i++)
            {
                var c = container.GetChild(i);
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                if (string.Equals(DraftVariantTracker.StripCloneSuffix(c.name), baseName, StringComparison.OrdinalIgnoreCase))
                    count++;
            }
            return count;
        }

        private static void ApplyDraftTimeUpgradeLevel(SavedRoomSnapshot saved)
        {
            if (saved == null || saved.IsOuterRoom) return;
            var gpm = SceneCache.GlobalPersistentGo;
            var fsm = FsmHelper.FindFsm(gpm);
            if (fsm == null || fsm.FsmVariables == null) return;

            string canonicalVar = RoomUpgradePolicy.ResolveUpgradeIntVarName(saved.EngineName)
                ?? RoomUpgradePolicy.ResolveUpgradeIntVarName(saved.Name)
                ?? RoomUpgradePolicy.ResolveUpgradeIntVarName(saved.PrefabName);
            if (!string.IsNullOrEmpty(canonicalVar))
            {
                var exact = fsm.FsmVariables.FindFsmInt(canonicalVar);
                if (exact != null)
                {
                    exact.Value = saved.UpgradeLevelAtDraft;
                    return;
                }
            }

            string[] candidates =
            {
                "Upgrade " + (saved.Name ?? string.Empty),
                "Upgrade " + (saved.PrefabName ?? string.Empty),
                "Upgrade " + (saved.EngineName ?? string.Empty)
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                string varName = candidates[i];
                if (string.IsNullOrWhiteSpace(varName)) continue;
                var ints = fsm.FsmVariables.IntVariables;
                if (ints == null) break;
                for (int j = 0; j < ints.Length; j++)
                {
                    var iv = ints[j];
                    if (iv != null && string.Equals(iv.Name, varName, StringComparison.OrdinalIgnoreCase))
                    {
                        iv.Value = saved.UpgradeLevelAtDraft;
                        return;
                    }
                }
            }
        }

        private static GameObject ResolveRoomPrefab(SavedRoomSnapshot saved)
        {
            var engines = SceneCache.RoomEnginesGo;
            GameObject enginePrefab = null;
            if (engines != null)
            {
                string engName = !string.IsNullOrEmpty(saved.EngineName)
                    ? saved.EngineName.ToUpperInvariant()
                    : saved.Name.ToUpperInvariant();

                var engTf = engines.transform.Find(engName);
                var fsm = engTf != null ? FsmHelper.FindFsm(engTf.gameObject) : null;
                if (fsm != null)
                {
                    enginePrefab = fsm.FsmVariables.FindFsmGameObject("Room Prefab")?.Value
                        ?? fsm.FsmVariables.FindFsmGameObject("RoomPrefabRef")?.Value;
                }
            }

            // Prefer canonical Room Engine prefab whenever it is a valid room prefab and matches the drafted prefab name
            // (avoids wrong-orientation duplicate assets and rejects corrupted nested child references).
            if (enginePrefab != null && FsmSnapshotter.IsValidRoomPrefab(enginePrefab) &&
                (string.IsNullOrEmpty(saved.PrefabName) ||
                 string.Equals(enginePrefab.name, saved.PrefabName, StringComparison.OrdinalIgnoreCase)))
            {
                return enginePrefab;
            }

            // Fall back to strict room prefab lookup (root asset with Room component / child hierarchy;
            // never a nested child inside another prefab such as Guess Bedroom Effects/Bedroom).
            if (!string.IsNullOrEmpty(saved.PrefabName))
            {
                var exact = FsmSnapshotter.ResolveRoomPrefabByName(saved.PrefabName);
                if (exact != null) return exact;
            }

            return FsmSnapshotter.IsValidRoomPrefab(enginePrefab) ? enginePrefab : null;
        }

        private static bool IsGarageInPierceMode(GameObject garageGo)
        {
            if (garageGo == null) return false;
            var pierceTf = garageGo.transform.Find("_NONSTATIC/PIERCE");
            if (pierceTf != null && pierceTf.gameObject.activeSelf)
                return true;
            var creepTf = garageGo.transform.Find("_NONSTATIC/CREEP");
            if (creepTf != null && creepTf.gameObject.activeSelf)
                return false;
            var roomComp = garageGo.GetComponent<Room>();
            return roomComp != null && roomComp.WallEast == WallType.Door && roomComp.WallSouth != WallType.Door;
        }

        private static void EnsureGarageOrientation(GameObject garageGo, SavedRoomSnapshot saved)
        {
            if (garageGo == null || saved == null) return;
            try
            {
                bool wantPierce = saved.IsOuterRoom || saved.GaragePierce;
                var pierceTf = garageGo.transform.Find("_NONSTATIC/PIERCE");
                var creepTf = garageGo.transform.Find("_NONSTATIC/CREEP");
                if (pierceTf != null && pierceTf.gameObject.activeSelf != wantPierce)
                    pierceTf.gameObject.SetActive(wantPierce);
                if (creepTf != null && creepTf.gameObject.activeSelf != !wantPierce)
                    creepTf.gameObject.SetActive(!wantPierce);

                float finalYaw = saved.IsOuterRoom
                    ? (saved.ExactRotationY ?? 124.23f)
                    : saved.Rotation.ToRotationY();
                if (Mathf.Abs(Mathf.DeltaAngle(garageGo.transform.eulerAngles.y, finalYaw)) > 1f)
                    garageGo.transform.rotation = Quaternion.Euler(0f, finalYaw, 0f);

                var roomComp = garageGo.GetComponent<Room>();
                if (roomComp != null)
                {
                    roomComp.WallSouth = wantPierce ? WallType.Closed : WallType.Door;
                    roomComp.WallEast = wantPierce ? WallType.Door : WallType.Closed;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Layout] EnsureGarageOrientation warning: {ex.Message}");
            }
        }

        private static void SyncGarageExterior(GameObject garageGo, SavedRoomSnapshot saved)
        {
            try
            {
                int tileIdx = new ManorPosition(saved.Rank, saved.Column).TileIndex;
                FsmHelper.SetFsmInt("/Global Manager", "Garage Position", tileIdx);
                var fsm = FsmHelper.FindFsm(garageGo);
                if (fsm != null)
                {
                    var tt = fsm.FsmVariables.FindFsmInt("TargetTile");
                    if (tt != null) tt.Value = tileIdx;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Layout] SyncGarageExterior error: {ex.Message}");
            }
        }

        private static void SyncGridAndMap(LayoutSnapshot layout, List<(SavedRoomSnapshot saved, GameObject go)> placedList)
        {
            var gridGo = SceneCache.TheGridGo;
            var enginesGo = SceneCache.RoomEnginesGo;
            if (gridGo == null || enginesGo == null) return;

            var roomsInHouseGo = SceneCache.FindByPath("/__SYSTEM/Room Lists/Rooms in House");
            var roomsInHouseProxy = roomsInHouseGo != null ? roomsInHouseGo.GetComponent<PlayMakerArrayListProxy>() : null;

            for (int i = 0; i < placedList.Count; i++)
            {
                var (saved, go) = placedList[i];
                if (saved.IsOuterRoom)
                {
                    SyncOuterRoomMapTile(saved, go, enginesGo, roomsInHouseProxy);
                    continue;
                }
                if (string.Equals(saved.Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase)) continue;

                var mp = new ManorPosition(saved.Rank, saved.Column);
                int tileIndex = mp.TileIndex;
                if (tileIndex < 1 || tileIndex > 46) continue;

                var tile = gridGo.transform.Find($"Tile {tileIndex}");
                if (tile != null)
                {
                    var tileFsm = FsmHelper.FindFsm(tile.gameObject);
                    if (tileFsm != null)
                    {
                        var roomNameVar = tileFsm.FsmVariables.FindFsmString("TILE ROOM NAME")
                            ?? tileFsm.FsmVariables.FindFsmString("Room Name")
                            ?? tileFsm.FsmVariables.FindFsmString("ROOM NAME");
                        if (roomNameVar != null) roomNameVar.Value = saved.Name;

                        var filledVar = tileFsm.FsmVariables.FindFsmBool("Filled")
                            ?? tileFsm.FsmVariables.FindFsmBool("Occupied");
                        if (filledVar != null) filledVar.Value = true;
                    }

                    var mapTile = tile.Find($"Map Tile {tileIndex}");
                    var renderer = mapTile != null ? mapTile.GetComponent<MeshRenderer>() : null;
                    if (renderer != null)
                    {
                        var engTf = enginesGo.transform.Find((saved.EngineName ?? saved.Name).ToUpperInvariant());
                        var engFsm = engTf != null ? FsmHelper.FindFsm(engTf.gameObject) : null;
                        if (engFsm != null)
                        {
                            string dirVar = GarageOrientationPolicy.ResolveMapTileDirectionVar(
                                saved.EngineName, saved.Rotation, saved.GaragePierce);
                            var tex = engFsm.FsmVariables.FindFsmTexture(dirVar)?.Value;
                            if (tex != null)
                            {
                                renderer.material.mainTexture = tex;
                                mapTile.gameObject.SetActive(true);
                            }
                        }
                    }
                }

                // Add engine to Rooms in House if not already present
                if (roomsInHouseProxy != null && roomsInHouseProxy.arrayList != null)
                {
                    var engTf = enginesGo.transform.Find((saved.EngineName ?? saved.Name).ToUpperInvariant());
                    if (engTf != null && !roomsInHouseProxy.arrayList.Contains(engTf.gameObject))
                        roomsInHouseProxy.arrayList.Add(engTf.gameObject);
                }
            }
        }

        /// <summary>
        /// Retroactive recovery for pre-fix QuickSaves where DraftVariantTracker's old 3 m radius missed
        /// Shrine (7.9 m), Tomb (29.2 m), or Monk-blessed Standard Outer Rooms (6.6 m), leaving
        /// doc.Layout.OuterRoom null even though WorldDiffs["/Standalone Rooms"] recorded Standalone Door Code.
        /// </summary>
        public static void TryRecoverOuterRoomFromWorldDiffs(QuickSaveDocument doc)
        {
            if (doc?.Layout == null || doc.Layout.OuterRoom != null) return;
            if (doc.WorldDiffs == null || !doc.WorldDiffs.TryGetValue("/Standalone Rooms", out var standaloneDiff) || standaloneDiff?.Nodes == null)
                return;

            for (int i = 0; i < standaloneDiff.Nodes.Count; i++)
            {
                var nd = standaloneDiff.Nodes[i];
                if (nd == null || !string.Equals(nd.RelPath, "Rustic Door/Rustic Door/Standalone Door Code", StringComparison.Ordinal))
                    continue;
                if (nd.FsmDiffs == null || nd.FsmDiffs.Count == 0)
                    break;

                var vars = nd.FsmDiffs[0]?.Variables;
                if (vars == null) break;

                bool outerDrafted = vars.TryGetValue("outer drafted", out var odVar) && odVar?.B == true;
                if (!outerDrafted) break;

                string roomName = vars.TryGetValue("Room Name", out var rnVar) ? rnVar?.S : null;
                string enginePath = vars.TryGetValue("Room Engine", out var reVar) ? reVar?.S : null;
                string engineName = null;
                if (!string.IsNullOrEmpty(enginePath))
                {
                    int slash = enginePath.LastIndexOf('/');
                    engineName = slash >= 0 ? enginePath.Substring(slash + 1) : enginePath;
                }
                if (string.IsNullOrEmpty(engineName) && !string.IsNullOrEmpty(roomName))
                    engineName = DraftVariantTracker.ResolveEngineName(roomName);
                if (string.IsNullOrEmpty(roomName) && !string.IsNullOrEmpty(engineName))
                    roomName = engineName;
                if (string.IsNullOrEmpty(roomName)) break;

                string prefabName = roomName;
                var engGo = SceneCache.FindByPath($"/__SYSTEM/The Room Engines/{engineName.ToUpperInvariant()}", useCache: false);
                var engFsm = FsmHelper.FindFsm(engGo);
                var engPrefab = engFsm?.FsmVariables?.FindFsmGameObject("Room Prefab")?.Value;
                if (engPrefab != null && !string.IsNullOrEmpty(engPrefab.name))
                    prefabName = DraftVariantTracker.StripCloneSuffix(engPrefab.name);

                string anchorName = OuterRoomPolicy.ResolveSpawnAnchorName(engineName);
                var anchorGo = SceneCache.FindByPath($"/Standalone Rooms/{anchorName}", useCache: false);
                Vector3 pos = anchorGo != null ? anchorGo.transform.position : DraftVariantTracker.OuterRoomAnchor;
                float yaw = anchorGo != null ? anchorGo.transform.eulerAngles.y : 124.2323f;

                doc.Layout.OuterRoom = new SavedRoomSnapshot
                {
                    Key = "OUTER",
                    Name = prefabName,
                    EngineName = engineName.ToUpperInvariant(),
                    PrefabName = prefabName,
                    Column = Column.Unspecified,
                    Rank = Rank.Unspecified,
                    Rotation = ManorExtensions.ToRotation(yaw),
                    IsOuterRoom = true,
                    ExactPosition = new Vec3Dto(pos),
                    ExactRotationY = yaw,
                    DraftOrderIndex = doc.Layout.Rooms.Count
                };

                Logger.Msg($"[Layout] Recovered missing Outer Room '{prefabName}' (engine='{engineName}', anchor='{anchorName}') from Standalone Door Code diff.");
                break;
            }
        }

        /// <summary>
        /// Post-Phase-3 Outer Room integrity pass: guarantees the West Path dead-end wall is cleared,
        /// Rustic Door is swung open, Standalone Door Code references the live room, and the Blueprint
        /// OUTER ROOM map tile displays the restored Outer Room's texture, hover metadata, and color tag.
        /// </summary>
        public static void EnsureOuterRoomPostLoad(SavedRoomSnapshot outerSaved, GameObject outerGo)
        {
            if (outerSaved == null || outerGo == null) return;

            try
            {
                var outerDeadEnd = SceneCache.FindByPath("/TERRAIN/WEST SECTOR/N DeadEnd", useCache: false);
                if (outerDeadEnd != null && outerDeadEnd.activeSelf)
                    outerDeadEnd.SetActive(false);

                // Ensure Rustic Door is swung open so the doorway into the restored Outer Room is always accessible
                var rusticDoor = SceneCache.FindByPath("/Standalone Rooms/Rustic Door/Rustic Door", useCache: false);
                if (rusticDoor != null && Quaternion.Angle(rusticDoor.transform.localRotation, Quaternion.identity) < 5.0f)
                    rusticDoor.transform.localRotation = Quaternion.Euler(0f, 249f, 0f);

                var enginesGo = SceneCache.RoomEnginesGo;
                var roomsInHouseGo = SceneCache.FindByPath("/__SYSTEM/Room Lists/Rooms in House");
                var roomsInHouseProxy = roomsInHouseGo != null ? roomsInHouseGo.GetComponent<PlayMakerArrayListProxy>() : null;
                SyncOuterRoomMapTile(outerSaved, outerGo, enginesGo, roomsInHouseProxy);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Layout] EnsureOuterRoomPostLoad warning for '{outerSaved.Name}': {ex.Message}");
            }
        }

        private static void ClearStaleStandaloneCullingChildren()
        {
            var scGo = SceneCache.FindByPath("/Standalone Rooms/Standalone Culling", useCache: false);
            if (scGo == null) return;
            var scTf = scGo.transform;
            for (int i = scTf.childCount - 1; i >= 0; i--)
            {
                var ch = scTf.GetChild(i);
                if (ch == null) continue;
                // Detach immediately because Unity Object.Destroy is deferred to end-of-frame;
                // otherwise same-frame Find("_CULLABLE") or Standalone Culling 'activate' hits the stale child.
                ch.gameObject.SetActive(false);
                ch.SetParent(null, false);
                UnityEngine.Object.Destroy(ch.gameObject);
            }
        }

        private static void SyncOuterRoomMapTile(
            SavedRoomSnapshot outerSaved,
            GameObject outerGo,
            GameObject enginesGo,
            PlayMakerArrayListProxy roomsInHouseProxy)
        {
            if (outerSaved == null || enginesGo == null) return;

            string engKey = (!string.IsNullOrEmpty(outerSaved.EngineName)
                ? outerSaved.EngineName
                : DraftVariantTracker.ResolveEngineName(outerSaved.Name)).ToUpperInvariant();
            var engTf = enginesGo.transform.Find(engKey);
            if (engTf == null && !string.IsNullOrEmpty(outerSaved.Name))
            {
                string fallbackKey = DraftVariantTracker.ResolveEngineName(outerSaved.Name).ToUpperInvariant();
                engTf = enginesGo.transform.Find(fallbackKey);
            }

            var engFsm = engTf != null ? FsmHelper.FindFsm(engTf.gameObject) : null;
            string displayName = engFsm?.FsmVariables?.FindFsmString("ROOM NAME")?.Value;
            if (string.IsNullOrEmpty(displayName))
                displayName = outerSaved.Name ?? string.Empty;

            // 1. Update Blueprint Map OUTER ROOM tile (/UI OVERLAY CAM/MENU/Blue Print /Tile Hovers/OUTER ROOM)
            var outerTileGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /Tile Hovers/OUTER ROOM", useCache: false);
            if (outerTileGo != null)
            {
                var renderer = outerTileGo.GetComponent<MeshRenderer>();
                if (renderer != null && engFsm?.FsmVariables != null)
                {
                    var tex = engFsm.FsmVariables.FindFsmTexture("NORTH")?.Value
                        ?? engFsm.FsmVariables.FindFsmTexture("SOUTH")?.Value
                        ?? engFsm.FsmVariables.FindFsmTexture("EAST")?.Value
                        ?? engFsm.FsmVariables.FindFsmTexture("WEST")?.Value;
                    if (tex != null)
                        renderer.material.mainTexture = tex;
                }

                var tileFsm = FsmHelper.FindFsm(outerTileGo);
                if (tileFsm?.FsmVariables != null)
                {
                    var rnVar = tileFsm.FsmVariables.FindFsmString("Room NAME")
                        ?? tileFsm.FsmVariables.FindFsmString("ROOM NAME");
                    if (rnVar != null) rnVar.Value = displayName;

                    if (engTf != null)
                        SetGoVar(tileFsm.FsmVariables, "Room Engine", engTf.gameObject);

                    var outerFlag = tileFsm.FsmVariables.FindFsmBool("Outer Room");
                    if (outerFlag != null) outerFlag.Value = true;
                }

                var outerSignTf = outerTileGo.transform.Find("OUTER SIGN");
                if (outerSignTf != null && !outerSignTf.gameObject.activeSelf)
                    outerSignTf.gameObject.SetActive(true);

                // Sync room color badge under Mag Color/Color 2 (Blueprint/Blackprint/Green/Red/Gold/Violet/Orange)
                var colorRoot = outerTileGo.transform.Find("Mag Color/Color 2");
                if (colorRoot != null)
                {
                    string typeText = engFsm?.FsmVariables?.FindFsmString("TYPE")?.Value
                        ?? engFsm?.FsmVariables?.FindFsmString("Type")?.Value
                        ?? engFsm?.FsmVariables?.FindFsmString("type")?.Value;
                    string targetLabel = OuterRoomPolicy.ResolveOuterColorLabelChildName(typeText);
                    for (int c = 0; c < colorRoot.childCount; c++)
                    {
                        var ch = colorRoot.GetChild(c);
                        if (ch == null) continue;
                        bool match = string.Equals(ch.name, targetLabel, StringComparison.OrdinalIgnoreCase);
                        if (ch.gameObject.activeSelf != match)
                            ch.gameObject.SetActive(match);
                    }
                }
            }

            // 2. Keep Standalone Door Code bound to the live restored Outer Room instance
            var doorCodeGo = SceneCache.FindByPath("/Standalone Rooms/Rustic Door/Rustic Door/Standalone Door Code", useCache: false);
            var doorCodeFsm = FsmHelper.FindFsm(doorCodeGo);
            if (doorCodeFsm?.FsmVariables != null)
            {
                if (outerGo != null) SetGoVar(doorCodeFsm.FsmVariables, "Room", outerGo);
                if (engTf != null)
                {
                    SetGoVar(doorCodeFsm.FsmVariables, "Room Engine", engTf.gameObject);
                    SetGoVar(doorCodeFsm.FsmVariables, "Engine to Check", engTf.gameObject);
                }
                var rn = doorCodeFsm.FsmVariables.FindFsmString("Room Name");
                if (rn != null) rn.Value = displayName;
                var od = doorCodeFsm.FsmVariables.FindFsmBool("outer drafted");
                if (od != null) od.Value = true;
            }

            // 3. Add engine to Rooms in House if not already present
            if (roomsInHouseProxy != null && roomsInHouseProxy.arrayList != null && engTf != null)
            {
                if (!roomsInHouseProxy.arrayList.Contains(engTf.gameObject))
                    roomsInHouseProxy.arrayList.Add(engTf.gameObject);
            }
        }

        private static List<DoorSnapshot> CaptureRoomDoors(GameObject roomGo)
        {
            if (roomGo == null) return null;
            var doorsContainer = FindDoorsContainer(roomGo.transform);
            if (doorsContainer == null || doorsContainer.childCount == 0) return null;

            var list = new List<DoorSnapshot>(doorsContainer.childCount);
            for (int i = 0; i < doorsContainer.childCount; i++)
            {
                var doorTf = doorsContainer.GetChild(i);
                if (doorTf == null) continue;

                var snap = new DoorSnapshot
                {
                    Name = doorTf.name ?? string.Empty,
                    ActiveSelf = doorTf.gameObject.activeSelf
                };

                var doorCodeTf = doorTf.Find("Door Code");
                var fsm = doorCodeTf != null ? FsmHelper.FindFsm(doorCodeTf.gameObject) : null;
                if (fsm != null)
                {
                    snap.ActiveState = fsm.ActiveStateName ?? string.Empty;
                    snap.Locked = fsm.FsmVariables.FindFsmBool("LOCKED")?.Value ?? false;
                    snap.Security = fsm.FsmVariables.FindFsmBool("Security")?.Value ?? false;
                    snap.PickTried = fsm.FsmVariables.FindFsmBool("Pick Tried")?.Value ?? false;
                    var engGo = fsm.FsmVariables.FindFsmGameObject("LOCKED DOORS ENGINE")?.Value;
                    if (engGo != null)
                        snap.LockedEnginePath = SceneCache.GetCanonicalPath(engGo.transform);
                }

                // Belt-and-suspenders: if the Security Door child is live on this Door Code, always mark Security = true
                // even if a special room (e.g. Closed Exhibit) or timing window left the FSM bool false.
                var secDoorTf = FindSecurityDoorChild(doorCodeTf);
                if (secDoorTf != null && secDoorTf.gameObject.activeSelf)
                    snap.Security = true;

                var leafTf = FindDoorLeafChild(doorCodeTf, preferredName: null);
                if (leafTf != null && Quaternion.Angle(leafTf.localRotation, Quaternion.identity) > 2.0f)
                {
                    snap.DoorQuadsLocalRot = new QuatDto(leafTf.localRotation);
                    snap.DoorLeafName = leafTf.name;
                }

                list.Add(snap);
            }

            return list;
        }

        private static void InitializeRoomDoorsImmediate(SavedRoomSnapshot saved, GameObject roomGo, bool[,] occupancy)
        {
            var doorsContainer = FindDoorsContainer(roomGo.transform);
            if (doorsContainer == null || doorsContainer.childCount == 0) return;

            var myPos = new ManorPosition(saved.Rank, saved.Column);
            int myTileIdx = myPos.TileIndex;
            Vector3 roomCenter = ManorExtensions.GetWorldPosition(saved.Rank, saved.Column);

            // Index saved door snapshots by name (null means legacy save without explicit door list)
            Dictionary<string, DoorSnapshot> savedByName = null;
            if (saved.Doors != null)
            {
                savedByName = new Dictionary<string, DoorSnapshot>(saved.Doors.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < saved.Doors.Count; i++)
                    if (saved.Doors[i] != null && !string.IsNullOrEmpty(saved.Doors[i].Name))
                        savedByName[saved.Doors[i].Name] = saved.Doors[i];
            }

            var planMgmt = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/PLAN MANAGEMENT");
            var theGrid = SceneCache.TheGridGo;
            var doorsList = SceneCache.FindByPath("/__SYSTEM/Room Lists/THE DOORS LIST");
            var securityList = SceneCache.FindByPath("/__SYSTEM/Room Lists/SECURITY LIST");
            var doorstlist = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/PLAN MANAGEMENT/doorlist");
            var digEngine = SceneCache.FindByPath("/__SYSTEM/Utility/Dig Engine");

            for (int i = 0; i < doorsContainer.childCount; i++)
            {
                var doorTf = doorsContainer.GetChild(i);
                if (doorTf == null) continue;

                int? worldDir = GetDoorWorldDirFromPosition(doorTf, roomCenter)
                    ?? RoomHelper.GetDoorWorldDir(doorTf.name, saved.Rotation.ToRotationY());

                DoorSnapshot snap = null;
                bool hasSnap = savedByName != null && savedByName.TryGetValue(doorTf.name, out snap);

                // If the original live room had destroyed or deactivated this door, deactivate immediately
                // BEFORE Door Code's 0.4s Wait timer can fire Autodestruct against a stale PLAN MANAGEMENT!
                if (savedByName != null && (!hasSnap || !snap.ActiveSelf))
                {
                    doorTf.gameObject.SetActive(false);
                    continue;
                }

                int neighborTileIdx = 0;
                bool neighborOccupied = false;
                if (worldDir.HasValue)
                {
                    var (dx, dz) = RoomHelper.DirectionToDelta(worldDir.Value);
                    Column ncol = ManorExtensions.ToColumn(saved.Column.ToX() + dx);
                    Rank nrank = ManorExtensions.ToRank(saved.Rank.ToZ() + dz);
                    neighborOccupied = RoomHelper.GetOccupancy(occupancy, ncol, nrank);
                    if (ncol != Column.Unspecified && nrank != Rank.Unspecified)
                        neighborTileIdx = new ManorPosition(nrank, ncol).TileIndex;
                }

                if (savedByName == null && neighborOccupied)
                {
                    doorTf.gameObject.SetActive(false);
                    continue;
                }

                var doorCodeTf = doorTf.Find("Door Code");
                var fsm = doorCodeTf != null ? FsmHelper.FindFsm(doorCodeTf.gameObject) : null;
                if (fsm == null) continue;

                bool isSecurity = DoorRestorePolicy.IsSecurityDoor(snap);
                var securityDoorTf = FindSecurityDoorChild(doorCodeTf);

                var vars = fsm.FsmVariables;
                if (vars != null)
                {
                    SetGoVar(vars, "Plan Management", planMgmt);
                    SetGoVar(vars, "THE GRID", theGrid);
                    SetGoVar(vars, "The Grid", theGrid);
                    SetGoVar(vars, "The Doors List", isSecurity && securityList != null ? securityList : doorsList);
                    SetGoVar(vars, "doorstlist", doorstlist);
                    SetGoVar(vars, "Dig Engine", digEngine);
                    SetGoVar(vars, "me", doorCodeTf.gameObject);
                    var defTf = doorTf.Find("DeadEndFinder");
                    if (defTf != null) SetGoVar(vars, "DeadEndFinder", defTf.gameObject);
                    if (securityDoorTf != null) SetGoVar(vars, "Security Door", securityDoorTf.gameObject);

                    if (neighborTileIdx >= 1 && neighborTileIdx <= 46)
                    {
                        var targetTileGo = SceneCache.FindByPath($"/__SYSTEM/THE GRID/Tile {neighborTileIdx}");
                        SetGoVar(vars, "TargetTile", targetTileGo);
                    }
                    // Vanilla Door Code convention: TargetTile (GameObject) = neighbor tile for CHECK DOORS 2,
                    // while 'target tile' (int) & 'current tile' (int) = this room's own tile index.
                    if (myTileIdx >= 1 && myTileIdx <= 46)
                    {
                        SetIntVar(vars, "target tile", myTileIdx);
                        SetIntVar(vars, "current tile", myTileIdx);
                    }

                    var curRoomVar = vars.FindFsmString("CURRENT ROOM");
                    if (curRoomVar != null && !string.IsNullOrEmpty(saved.Name))
                        curRoomVar.Value = saved.Name;

                    var cdVar = vars.FindFsmFloat("Cardinal Direction");
                    if (cdVar != null) cdVar.Value = doorCodeTf.eulerAngles.y;

                    var preVar = vars.FindFsmBool("precheck");
                    if (preVar != null) preVar.Value = true;

                    if (snap != null)
                    {
                        var lockVar = vars.FindFsmBool("LOCKED");
                        if (lockVar != null) lockVar.Value = snap.Locked;
                        var secVar = vars.FindFsmBool("Security");
                        if (secVar != null) secVar.Value = isSecurity;
                        var pickVar = vars.FindFsmBool("Pick Tried");
                        if (pickVar != null) pickVar.Value = snap.PickTried;
                        if (!string.IsNullOrEmpty(snap.LockedEnginePath))
                        {
                            var engGo = SceneCache.FindByPath(snap.LockedEnginePath);
                            if (engGo != null) SetGoVar(vars, "LOCKED DOORS ENGINE", engGo);
                        }
                    }
                }

                // Mirror vanilla Door Code State 38 (Security Switch): because we jump directly past
                // State 2 -> Lock it up -> Security Switch (and room baselines captured at t+0.9s already
                // had Security Door active, so Layer 3 sees zero diff), we must explicitly toggle
                // Door Code's children here so Security Door + Key Reader activate and regular door leaves hide!
                SyncSecurityDoorVisuals(doorCodeTf, securityDoorTf, isSecurity);

                // Jump directly past State 2 (Wait 0.4s) into the saved resting state so Door Code NEVER
                // runs North/East/South/West -> CHECK DOORS -> Autodestruct against stale PLAN MANAGEMENT!
                string targetState = DoorRestorePolicy.ResolveTargetState(snap, isSecurity);
                FsmSnapshotter.RestoreFsmStateSafe(fsm, targetState);

                if (!isSecurity && snap?.DoorQuadsLocalRot != null)
                {
                    var leafTf = FindDoorLeafChild(doorCodeTf, snap.DoorLeafName);
                    if (leafTf != null) leafTf.localRotation = snap.DoorQuadsLocalRot.ToQuaternion();
                }
            }
        }

        private static void InitializeOuterRoomDoorsImmediate(SavedRoomSnapshot saved, GameObject roomGo)
        {
            var doorsContainer = FindDoorsContainer(roomGo.transform);
            if (doorsContainer == null || doorsContainer.childCount == 0) return;

            Dictionary<string, DoorSnapshot> savedByName = null;
            if (saved?.Doors != null)
            {
                savedByName = new Dictionary<string, DoorSnapshot>(saved.Doors.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < saved.Doors.Count; i++)
                    if (saved.Doors[i] != null && !string.IsNullOrEmpty(saved.Doors[i].Name))
                        savedByName[saved.Doors[i].Name] = saved.Doors[i];
            }

            for (int i = 0; i < doorsContainer.childCount; i++)
            {
                var doorTf = doorsContainer.GetChild(i);
                if (doorTf == null) continue;

                DoorSnapshot snap = null;
                bool hasSnap = savedByName != null && savedByName.TryGetValue(doorTf.name, out snap);

                if (savedByName != null && (!hasSnap || !snap.ActiveSelf))
                {
                    doorTf.gameObject.SetActive(false);
                    continue;
                }

                var doorCodeTf = doorTf.Find("Door Code");
                var fsm = doorCodeTf != null ? FsmHelper.FindFsm(doorCodeTf.gameObject) : null;
                if (fsm == null) continue;

                bool isSecurity = DoorRestorePolicy.IsSecurityDoor(snap);
                var secDoorTf = FindSecurityDoorChild(doorCodeTf);
                SyncSecurityDoorVisuals(doorCodeTf, secDoorTf, isSecurity);

                string targetState = DoorRestorePolicy.ResolveTargetState(snap, isSecurity);
                FsmSnapshotter.RestoreFsmStateSafe(fsm, targetState);

                if (!isSecurity && snap?.DoorQuadsLocalRot != null)
                {
                    var leafTf = FindDoorLeafChild(doorCodeTf, snap.DoorLeafName);
                    if (leafTf != null) leafTf.localRotation = snap.DoorQuadsLocalRot.ToQuaternion();
                }
            }
        }

        private static int? GetDoorWorldDirFromPosition(Transform doorTf, Vector3 roomCenter)
        {
            if (doorTf == null) return null;
            float dx = doorTf.position.x - roomCenter.x;
            float dz = doorTf.position.z - roomCenter.z;
            if (Mathf.Abs(dx) < 1.0f && Mathf.Abs(dz) < 1.0f) return null;
            if (Mathf.Abs(dz) >= Mathf.Abs(dx))
                return dz > 0f ? 0 : 2; // North (+Z) or South (-Z)
            return dx > 0f ? 1 : 3; // East (+X) or West (-X)
        }

        private static void SetGoVar(Il2CppHutongGames.PlayMaker.FsmVariables vars, string name, GameObject val)
        {
            var v = vars.FindFsmGameObject(name);
            if (v != null && val != null) v.Value = val;
        }

        private static void SetIntVar(Il2CppHutongGames.PlayMaker.FsmVariables vars, string name, int val)
        {
            var v = vars.FindFsmInt(name);
            if (v != null) v.Value = val;
        }

        private static bool IsSavedOpenDoor(SavedRoomSnapshot saved, string doorName)
        {
            if (saved?.Doors == null) return false;
            for (int i = 0; i < saved.Doors.Count; i++)
            {
                var d = saved.Doors[i];
                if (d != null && string.Equals(d.Name, doorName, StringComparison.OrdinalIgnoreCase))
                    return DoorRestorePolicy.IsSavedOpenDoor(d);
            }
            return false;
        }

        private static void SyncAllDoors(List<(SavedRoomSnapshot saved, GameObject go)> placedRooms, bool[,] occupancy)
        {
            // Map every tile to its world-space door directions AND actual door GameObjects
            var doorDirsByTile = new Dictionary<(Column c, Rank r), HashSet<int>>();
            var doorObjectsByTile = new Dictionary<(Column c, Rank r), Dictionary<int, GameObject>>();

            doorDirsByTile[(Column.C, Rank.R1)] = new HashSet<int> { 0, 1, 3 }; // Entrance Hall: N, E, W
            doorDirsByTile[(Column.C, Rank.R9)] = new HashSet<int> { 0, 1, 2, 3 }; // Antechamber: N, E, S, W

            for (int i = 0; i < placedRooms.Count; i++)
            {
                var (saved, go) = placedRooms[i];
                if (saved.IsOuterRoom || go == null) continue;

                Vector3 roomCenter = ManorExtensions.GetWorldPosition(saved.Rank, saved.Column);
                Transform doorsContainer = FindDoorsContainer(go.transform);
                var dirs = new HashSet<int>();
                var dirGos = new Dictionary<int, GameObject>();

                if (doorsContainer != null)
                {
                    for (int d = 0; d < doorsContainer.childCount; d++)
                    {
                        var doorTf = doorsContainer.GetChild(d);
                        int? worldDir = GetDoorWorldDirFromPosition(doorTf, roomCenter)
                            ?? RoomHelper.GetDoorWorldDir(doorTf.name, saved.Rotation.ToRotationY());
                        if (!worldDir.HasValue) continue;
                        dirs.Add(worldDir.Value);
                        dirGos[worldDir.Value] = doorTf.gameObject;
                    }
                }

                // Every drafted room enters from its local South threshold (except Garage PIERCE mode, which
                // rotates back to yaw 0° with its doorway on local East instead of South).
                string entryDoorName = GarageOrientationPolicy.ResolveEntryDoorLocalName(saved.EngineName, saved.GaragePierce);
                int? entryDir = RoomHelper.GetDoorWorldDir(entryDoorName, saved.Rotation.ToRotationY());
                if (entryDir.HasValue) dirs.Add(entryDir.Value);

                // Merge (UnionWith) instead of replacing so Entrance Hall (C1) and Antechamber (C9)
                // never lose hardcoded cardinal exits whose door GameObject was reparented on draft!
                if (doorDirsByTile.TryGetValue((saved.Column, saved.Rank), out var existingDirs))
                    existingDirs.UnionWith(dirs);
                else
                    doorDirsByTile[(saved.Column, saved.Rank)] = dirs;

                doorObjectsByTile[(saved.Column, saved.Rank)] = dirGos;
            }

            // Track which shared edges already have a single active passage or DeadEnd so we never double-spawn doors!
            var handledEdges = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < placedRooms.Count; i++)
            {
                var (saved, go) = placedRooms[i];
                if (saved.IsOuterRoom || go == null) continue;

                if (!doorObjectsByTile.TryGetValue((saved.Column, saved.Rank), out var dirGos))
                    continue;

                foreach (var kv in dirGos)
                {
                    int worldDir = kv.Key;
                    GameObject doorGo = kv.Value;
                    var (dx, dz) = RoomHelper.DirectionToDelta(worldDir);
                    Column ncol = ManorExtensions.ToColumn(saved.Column.ToX() + dx);
                    Rank nrank = ManorExtensions.ToRank(saved.Rank.ToZ() + dz);

                    bool neighborOccupied = RoomHelper.GetOccupancy(occupancy, ncol, nrank);
                    if (!neighborOccupied) continue;

                    int oppDir = (worldDir + 2) % 4;
                    bool neighborHasDoorBack = doorDirsByTile.TryGetValue((ncol, nrank), out var nDirs) && nDirs.Contains(oppDir);

                    // Preserve an already swung-open door leaf (State 7), while always removing closed duplicate doors
                    bool keepOpen = neighborHasDoorBack && IsSavedOpenDoor(saved, doorGo.name);
                    if (!keepOpen)
                        doorGo.SetActive(false);

                    if (doorObjectsByTile.TryGetValue((ncol, nrank), out var nGos) && nGos.TryGetValue(oppDir, out var oppDoorGo) && oppDoorGo != null)
                    {
                        if (keepOpen || !oppDoorGo.activeSelf)
                            oppDoorGo.SetActive(false);
                    }

                    // If the neighbor has NO doorway back (wall), place a single DeadEnd seal on the shared edge
                    string edgeKey = MakeCanonicalEdgeKey(saved.Column, saved.Rank, ncol, nrank);
                    if (!neighborHasDoorBack && handledEdges.Add(edgeKey))
                    {
                        Vector3 edgePos = ManorExtensions.GetWorldPosition(saved.Rank, saved.Column);
                        edgePos.x += dx * 5f;
                        edgePos.z += dz * 5f;
                        RoomHelper.PlaceDeadEnd(edgePos, worldDir);
                    }
                }
            }

            // Register all remaining active restored Door Code objects in PLAN MANAGEMENT/doorlist (so drafting
            // into their adjacent tile later broadcasts 'checkdoors') and pin each active Key Reader's tile/room
            // context after its 1-frame FsmTemplate Start() has settled.
            var doorlistGo = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/PLAN MANAGEMENT/doorlist");
            var doorlistProxy = doorlistGo != null ? doorlistGo.GetComponent<PlayMakerArrayListProxy>() : null;
            var planMgmt = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/PLAN MANAGEMENT");
            var theGrid = SceneCache.TheGridGo;
            var digEngine = SceneCache.FindByPath("/__SYSTEM/Utility/Dig Engine");

            for (int i = 0; i < placedRooms.Count; i++)
            {
                var (saved, go) = placedRooms[i];
                if (saved.IsOuterRoom || go == null) continue;
                if (string.Equals(saved.Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase)) continue;

                int myTileIdx = new ManorPosition(saved.Rank, saved.Column).TileIndex;
                var doorsContainer = FindDoorsContainer(go.transform);
                if (doorsContainer == null) continue;

                for (int d = 0; d < doorsContainer.childCount; d++)
                {
                    var doorTf = doorsContainer.GetChild(d);
                    if (doorTf == null || !doorTf.gameObject.activeSelf) continue;

                    var doorCodeTf = doorTf.Find("Door Code");
                    if (doorCodeTf == null) continue;

                    if (doorlistProxy != null && doorlistProxy.arrayList != null &&
                        !doorlistProxy.arrayList.Contains(doorCodeTf.gameObject))
                    {
                        doorlistProxy.arrayList.Add(doorCodeTf.gameObject);
                    }

                    var secDoorTf = FindSecurityDoorChild(doorCodeTf);
                    if (secDoorTf != null && secDoorTf.gameObject.activeSelf)
                        SyncKeyReaderContext(secDoorTf, myTileIdx, saved.Name, planMgmt, theGrid, digEngine);
                }
            }
        }

        private static Transform FindSecurityDoorChild(Transform doorCodeTf)
        {
            if (doorCodeTf == null) return null;
            var exact = doorCodeTf.Find("Security Door");
            if (exact != null) return exact;
            for (int i = 0; i < doorCodeTf.childCount; i++)
            {
                var ch = doorCodeTf.GetChild(i);
                if (ch != null && string.Equals(ch.name, "Security Door", StringComparison.OrdinalIgnoreCase))
                    return ch;
            }
            return null;
        }

        private static void SyncSecurityDoorVisuals(Transform doorCodeTf, Transform securityDoorTf, bool isSecurity)
        {
            if (doorCodeTf == null || securityDoorTf == null) return;

            if (isSecurity)
            {
                for (int i = 0; i < doorCodeTf.childCount; i++)
                {
                    var child = doorCodeTf.GetChild(i);
                    if (child == null) continue;
                    bool shouldBeActive = DoorRestorePolicy.ShouldActivateDoorCodeChild(child.name, isSecurity: true, hasSecurityDoorChild: true);
                    if (child.gameObject.activeSelf != shouldBeActive)
                        child.gameObject.SetActive(shouldBeActive);
                }
            }
            else if (securityDoorTf.gameObject.activeSelf)
            {
                // Pooled room reuse: previously switched to Security Door, now restored as a regular door
                for (int i = 0; i < doorCodeTf.childCount; i++)
                {
                    var child = doorCodeTf.GetChild(i);
                    if (child == null) continue;
                    bool shouldBeActive = DoorRestorePolicy.ShouldActivateDoorCodeChild(child.name, isSecurity: false, hasSecurityDoorChild: true);
                    if (child.gameObject.activeSelf != shouldBeActive)
                        child.gameObject.SetActive(shouldBeActive);
                }
            }
        }

        private static void SyncKeyReaderContext(
            Transform securityDoorTf,
            int myTileIdx,
            string roomName,
            GameObject planMgmt,
            GameObject theGrid,
            GameObject digEngine)
        {
            var keyReaderTf = FindDescendantByName(securityDoorTf, "Key Reader", maxDepth: 3);
            if (keyReaderTf == null) return;
            var krFsm = FsmHelper.FindFsm(keyReaderTf.gameObject);
            var vars = krFsm?.FsmVariables;
            if (vars == null) return;

            if (myTileIdx >= 1 && myTileIdx <= 46)
                SetIntVar(vars, "target tile", myTileIdx);
            var curRoomVar = vars.FindFsmString("CURRENT ROOM");
            if (curRoomVar != null && !string.IsNullOrEmpty(roomName))
                curRoomVar.Value = roomName;
            SetGoVar(vars, "Plan Management", planMgmt);
            SetGoVar(vars, "THE GRID", theGrid);
            SetGoVar(vars, "grid", theGrid);
            SetGoVar(vars, "Dig Engine", digEngine);
        }

        private static Transform FindDescendantByName(Transform root, string targetName, int maxDepth)
        {
            if (root == null || maxDepth <= 0) return null;
            for (int i = 0; i < root.childCount; i++)
            {
                var ch = root.GetChild(i);
                if (ch == null) continue;
                if (string.Equals(ch.name, targetName, StringComparison.OrdinalIgnoreCase))
                    return ch;
                var nested = FindDescendantByName(ch, targetName, maxDepth - 1);
                if (nested != null) return nested;
            }
            return null;
        }

        private static Transform FindDoorLeafChild(Transform doorCodeTf, string preferredName)
        {
            if (doorCodeTf == null) return null;
            if (!string.IsNullOrEmpty(preferredName))
            {
                var exact = doorCodeTf.Find(preferredName);
                if (exact != null) return exact;
            }

            // Check all known vanilla non-Security door leaf child names before falling back
            for (int i = 0; i < DoorRestorePolicy.KnownDoorLeafChildNames.Length; i++)
            {
                var ch = doorCodeTf.Find(DoorRestorePolicy.KnownDoorLeafChildNames[i]);
                if (ch != null) return ch;
            }

            for (int i = 0; i < doorCodeTf.childCount; i++)
            {
                var ch = doorCodeTf.GetChild(i);
                if (ch != null && DoorRestorePolicy.IsDoorLeafCandidateName(ch.name))
                    return ch;
            }
            return null;
        }

        private static Transform FindDoorsContainer(Transform roomRoot)
        {
            if (roomRoot == null) return null;

            for (int i = 0; i < DoorRestorePolicy.DoorContainerCandidates.Length; i++)
            {
                var found = roomRoot.Find(DoorRestorePolicy.DoorContainerCandidates[i]);
                if (found != null) return found;
            }

            // Fallback scan for any room with a non-standard gameplay/doors container holding Door Code children
            Transform gp = roomRoot.Find("_GAMEPLAY")
                ?? roomRoot.Find("_GAMEPLAY ")
                ?? roomRoot.Find("GamePlay");
            if (gp != null)
            {
                for (int i = 0; i < gp.childCount; i++)
                {
                    var ch = gp.GetChild(i);
                    if (ch == null) continue;
                    if (ch.name.IndexOf("door", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (ch.childCount > 0 && ch.GetChild(0)?.Find("Door Code") != null)
                        return ch;
                }
            }

            return null;
        }

        private static string MakeCanonicalEdgeKey(Column c1, Rank r1, Column c2, Rank r2)
        {
            int a = ((int)r1 * 10) + (int)c1;
            int b = ((int)r2 * 10) + (int)c2;
            return a <= b ? $"{a}-{b}" : $"{b}-{a}";
        }

        private static float GetPersistentFloat(string varName)
        {
            var fsm = FsmHelper.FindFsm(SceneCache.GlobalPersistentGo);
            var fv = fsm?.FsmVariables.FindFsmFloat(varName);
            return fv != null ? fv.Value : 0f;
        }

        internal static SavedRoomInfo ToSavedRoomInfo(SavedRoomSnapshot s)
        {
            return new SavedRoomInfo
            {
                Key = s.Key,
                Name = s.Name,
                EngineName = s.EngineName,
                PrefabName = s.PrefabName,
                UpgradeLevelAtDraft = s.UpgradeLevelAtDraft,
                Column = (int)s.Column,
                Rank = (int)s.Rank,
                RotationSteps = (int)s.Rotation,
                IsOuterRoom = s.IsOuterRoom,
                DraftOrderIndex = s.DraftOrderIndex
            };
        }
    }

    /// <summary>
    /// Pure, unit-testable restoration policy for Door Code FSM resting states, non-standard door
    /// container paths (Vestibule, Room 8, Dovecote), open door leaf matching, and Security Door visibility.
    /// </summary>
    public static class DoorRestorePolicy
    {
        public static readonly string[] DoorContainerCandidates =
        {
            "_GAMEPLAY/_DOORS",
            "_GAMEPLAY /_DOORS",
            "_GAMEPLAY/_Doors",    // Dovecote
            "_GAMEPLAY/Y DOORS B", // Vestibule
            "GamePlay/DOORS"       // Room 8
        };

        public static readonly string[] KnownDoorLeafChildNames =
        {
            "Door Quads",
            "Basic Door A",
            "Basic Door C",
            "Industrial Door",
            "Industrial Door B",
            "PumpRoom Door",
            "Door Oval",
            "Door Y A"
        };

        public static bool IsDoorLeafCandidateName(string childName)
        {
            if (string.IsNullOrWhiteSpace(childName)) return false;
            return !string.Equals(childName, "Security Door", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsSavedOpenDoor(DoorSnapshot snap)
        {
            if (snap == null || !snap.ActiveSelf) return false;
            if (snap.DoorQuadsLocalRot != null) return true;
            if (string.IsNullOrEmpty(snap.ActiveState)) return false;

            return string.Equals(snap.ActiveState, "State 7", StringComparison.Ordinal)
                || string.Equals(snap.ActiveState, "State 9", StringComparison.Ordinal)
                || (!snap.Locked && string.Equals(snap.ActiveState, "Unfreeze", StringComparison.Ordinal));
        }

        public static bool IsSecurityDoor(DoorSnapshot snap)
        {
            if (snap == null) return false;
            if (snap.Security) return true;
            if (string.IsNullOrEmpty(snap.ActiveState)) return false;

            return string.Equals(snap.ActiveState, "Wait Security", StringComparison.Ordinal)
                || string.Equals(snap.ActiveState, "Security Switch", StringComparison.Ordinal)
                || string.Equals(snap.ActiveState, "Security List Add", StringComparison.Ordinal)
                || string.Equals(snap.ActiveState, "Security List Add 2", StringComparison.Ordinal)
                || string.Equals(snap.ActiveState, "Closed Exhibit", StringComparison.Ordinal);
        }

        public static string ResolveTargetState(DoorSnapshot snap, bool isSecurity)
        {
            string savedState = snap?.ActiveState;
            if (!string.IsNullOrEmpty(savedState) && !IsTransientInitState(savedState))
                return savedState;

            return isSecurity ? "Wait Security" : "Wait 2";
        }

        public static bool ShouldActivateDoorCodeChild(string childName, bool isSecurity, bool hasSecurityDoorChild)
        {
            bool isSecurityChild = string.Equals(childName, "Security Door", StringComparison.OrdinalIgnoreCase);
            if (isSecurity && hasSecurityDoorChild)
                return isSecurityChild;
            return !isSecurityChild;
        }

        private static bool IsTransientInitState(string stateName)
        {
            return string.Equals(stateName, "State 1", StringComparison.Ordinal)
                || string.Equals(stateName, "Direction", StringComparison.Ordinal)
                || string.Equals(stateName, "State 2", StringComparison.Ordinal)
                || string.Equals(stateName, "Lock it up", StringComparison.Ordinal)
                || string.Equals(stateName, "Lock it up 2", StringComparison.Ordinal)
                || string.Equals(stateName, "Security List Add", StringComparison.Ordinal)
                || string.Equals(stateName, "Security List Add 2", StringComparison.Ordinal)
                || string.Equals(stateName, "Security Switch", StringComparison.Ordinal)
                || string.Equals(stateName, "Closed Exhibit", StringComparison.Ordinal);
        }
    }
}
