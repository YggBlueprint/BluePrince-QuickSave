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

                var saved = new SavedRoomSnapshot
                {
                    Key = rec.Key,
                    Name = rec.Name,
                    EngineName = rec.EngineName,
                    PrefabName = rec.PrefabName,
                    UpgradeLevelAtDraft = rec.UpgradeLevelAtDraft,
                    Column = rec.Column,
                    Rank = rec.Rank,
                    Rotation = rec.Rotation,
                    IsOuterRoom = rec.IsOuterRoom,
                    ExactPosition = rec.IsOuterRoom ? new Vec3Dto(rec.ExactPosition) : null,
                    ExactRotationY = rec.IsOuterRoom ? rec.ExactRotationY : (float?)null,
                    DraftOrderIndex = rec.DraftOrderIndex,
                    OwnerModId = rec.OwnerModId,
                    Doors = CaptureRoomDoors(rec.GameObject)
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
                if (saved.IsOuterRoom || go == null) continue;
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
            bool fromPool = false;
            if (roomGo == null && !string.IsNullOrEmpty(saved.PrefabName) &&
                existingPool.TryGetValue(saved.PrefabName, out var q) && q.Count > 0)
            {
                roomGo = q.Dequeue();
                fromPool = true;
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

            roomGo.transform.position = targetPos;
            roomGo.transform.rotation = Quaternion.Euler(0f, targetYaw, 0f);

            roomGo.SetActive(true);

            // Belt-and-suspenders: if a room came from the pre-warmed SpawnPool (or its ART/_Lights FSM ran
            // before RotatorTarget was bound), re-run its Tile Art / TileLayer initialization while RotatorTarget == tileGo.
            if (!saved.IsOuterRoom && tileGo != null)
                RefreshRoomArtAndLights(roomGo, tileGo, forceRefresh: fromPool);

            // Outer Rooms (Toolshed, Shrine, Shelter, Tomb, etc.) use EnvironmentPart for Addressables static meshes
            // and move _CULLABLE into /Standalone Rooms/Standalone Culling; stream meshes BEFORE TriggerRoomBegin!
            if (saved.IsOuterRoom)
            {
                try
                {
                    var envPart = roomGo.GetComponent<EnvironmentPart>() ?? roomGo.GetComponentInChildren<EnvironmentPart>(true);
                    if (envPart != null && !envPart.IsSet && !envPart.IsLoading)
                    {
                        var mgr = AddressablesManager.Instance;
                        if (mgr != null) mgr.SetEnvironmentMeshes(envPart);
                        else envPart.SetEnvironmentMeshes();
                    }
                    FsmHelper.SendEvent("/Standalone Rooms/Standalone Culling", "activate");
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Layout] Outer Room EnvironmentPart stream warning for '{saved.Name}': {ex.Message}");
                }
            }

            // Fire Begin so room light layers, Addressables meshes, and interior FSMs initialize
            RoomHelper.TriggerRoomBegin(roomGo);

            if (!saved.IsOuterRoom)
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
            Transform gp = roomGo.transform.Find("_GAMEPLAY") ?? roomGo.transform.Find("_GAMEPLAY ");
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

            // Prefer canonical Room Engine prefab whenever it matches the drafted prefab name (avoids wrong-orientation duplicate assets)
            if (enginePrefab != null && (string.IsNullOrEmpty(saved.PrefabName) ||
                string.Equals(enginePrefab.name, saved.PrefabName, StringComparison.OrdinalIgnoreCase)))
            {
                return enginePrefab;
            }

            // Fall back to exact prefab name lookup when a room was drafted pre-upgrade before an Upgrade Disk swapped the engine!
            if (!string.IsNullOrEmpty(saved.PrefabName))
            {
                var exact = FsmSnapshotter.ResolvePrefabByName(saved.PrefabName);
                if (exact != null) return exact;
            }

            return enginePrefab;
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
                if (saved.IsOuterRoom) continue;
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
                            string dirVar = saved.Rotation switch
                            {
                                Rotation.Rotate0 => "NORTH",
                                Rotation.Rotate90 => "EAST",
                                Rotation.Rotate180 => "SOUTH",
                                Rotation.Rotate270 => "WEST",
                                _ => "NORTH"
                            };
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

                var quads = doorCodeTf != null ? doorCodeTf.Find("Door Quads") : null;
                if (quads != null && Quaternion.Angle(quads.localRotation, Quaternion.identity) > 2.0f)
                    snap.DoorQuadsLocalRot = new QuatDto(quads.localRotation);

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
            var doorstlist = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/PLAN MANAGEMENT/doorlist");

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

                var vars = fsm.FsmVariables;
                if (vars != null)
                {
                    SetGoVar(vars, "Plan Management", planMgmt);
                    SetGoVar(vars, "THE GRID", theGrid);
                    SetGoVar(vars, "The Grid", theGrid);
                    SetGoVar(vars, "The Doors List", doorsList);
                    SetGoVar(vars, "doorstlist", doorstlist);
                    SetGoVar(vars, "me", doorCodeTf.gameObject);
                    var defTf = doorTf.Find("DeadEndFinder");
                    if (defTf != null) SetGoVar(vars, "DeadEndFinder", defTf.gameObject);

                    if (neighborTileIdx >= 1 && neighborTileIdx <= 46)
                    {
                        var targetTileGo = SceneCache.FindByPath($"/__SYSTEM/THE GRID/Tile {neighborTileIdx}");
                        SetGoVar(vars, "TargetTile", targetTileGo);
                        SetIntVar(vars, "target tile", neighborTileIdx);
                    }
                    if (myTileIdx >= 1 && myTileIdx <= 46)
                        SetIntVar(vars, "current tile", myTileIdx);

                    var cdVar = vars.FindFsmFloat("Cardinal Direction");
                    if (cdVar != null) cdVar.Value = doorCodeTf.eulerAngles.y;

                    var preVar = vars.FindFsmBool("precheck");
                    if (preVar != null) preVar.Value = true;

                    if (snap != null)
                    {
                        var lockVar = vars.FindFsmBool("LOCKED");
                        if (lockVar != null) lockVar.Value = snap.Locked;
                        var secVar = vars.FindFsmBool("Security");
                        if (secVar != null) secVar.Value = snap.Security;
                        var pickVar = vars.FindFsmBool("Pick Tried");
                        if (pickVar != null) pickVar.Value = snap.PickTried;
                        if (!string.IsNullOrEmpty(snap.LockedEnginePath))
                        {
                            var engGo = SceneCache.FindByPath(snap.LockedEnginePath);
                            if (engGo != null) SetGoVar(vars, "LOCKED DOORS ENGINE", engGo);
                        }
                    }
                }

                // Jump directly past State 2 (Wait 0.4s) into the saved resting state so Door Code NEVER
                // runs North/East/South/West -> CHECK DOORS -> Autodestruct against stale PLAN MANAGEMENT!
                string targetState = (snap != null && !string.IsNullOrEmpty(snap.ActiveState) &&
                    !string.Equals(snap.ActiveState, "State 2", StringComparison.Ordinal))
                    ? snap.ActiveState
                    : (snap != null && snap.Security ? "Wait Security" : "Wait 2");
                FsmSnapshotter.RestoreFsmStateSafe(fsm, targetState);

                if (snap?.DoorQuadsLocalRot != null)
                {
                    var quads = doorCodeTf.Find("Door Quads");
                    if (quads != null) quads.localRotation = snap.DoorQuadsLocalRot.ToQuaternion();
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
                    return d.ActiveSelf && (d.DoorQuadsLocalRot != null || string.Equals(d.ActiveState, "State 7", StringComparison.Ordinal));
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

                // Every drafted room enters from its local South threshold (even if _DOORS omits S Door because the entry wall is an open arch)
                int? entryDir = RoomHelper.GetDoorWorldDir("S Door", saved.Rotation.ToRotationY());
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
        }

        private static Transform FindDoorsContainer(Transform roomRoot)
        {
            return roomRoot.Find("_GAMEPLAY/_DOORS")
                ?? roomRoot.Find("_GAMEPLAY /_DOORS");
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
}
