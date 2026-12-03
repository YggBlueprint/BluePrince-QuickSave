using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppFluffyUnderware.Curvy.Controllers;
using MelonLoader;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Engine
{
    public enum CullerRestoreAction
    {
        LeavePassiveAuto = 0,
        ForceTurnOn = 1,
        ForceTurnOff = 2
    }

    /// <summary>
    /// Pure restore-action policy for Il2Cpp.Culler / ExternalObjects / Room components.
    /// CullingState integer values: 0 = Auto, 1 = Forced_off, 2 = Forced_on.
    /// </summary>
    public static class CullerRestorePolicy
    {
        public const int CullingAuto = 0;
        public const int CullingForcedOff = 1;
        public const int CullingForcedOn = 2;

        public static CullerRestoreAction Decide(int cullingType, bool savedIsDrawing, bool isDynamicCuller)
        {
            if (cullingType == CullingForcedOn)
                return CullerRestoreAction.ForceTurnOn;
            if (cullingType == CullingForcedOff)
                return CullerRestoreAction.ForceTurnOff;

            // CullingState.Auto:
            // - Dynamic cullers (Room / ExternalObjects) are actively driven by GridManager, so _last_enabled
            //   (savedIsDrawing) accurately records whether GridManager last turned them ON or OFF.
            // - Plain base Culler components (e.g. /ROOMS, /TERRAIN/WEST SECTOR/_NORTH RIVER, GROUND PANELS)
            //   have a no-op AutoBehaviour() and start with _last_enabled=false while leaving child rooms and
            //   renderers untouched. Never force TurnOff() on a passive base Culler in Auto — doing so turns
            //   off every child renderer (including /ROOMS/Entrance Hall) while Entrance Hall's own Room
            //   keeps _last_enabled=true so GridManager will not re-enable it until the player exits & re-enters.
            if (isDynamicCuller)
                return savedIsDrawing ? CullerRestoreAction.ForceTurnOn : CullerRestoreAction.ForceTurnOff;

            return savedIsDrawing ? CullerRestoreAction.ForceTurnOn : CullerRestoreAction.LeavePassiveAuto;
        }
    }

    /// <summary>
    /// Generic scene-wide streaming & visibility capture/restore covering ALL outdoor sectors
    /// (Orchard, Campsite, Grotto, Gem Cave, Court Cliff, Driveway, West Path, Outer Room),
    /// Precipice / Chess Room / Cliff Elevator, all Basement / Underground zones (Inner Sanctum,
    /// Gear Room, Reservoir, Catacombs, etc.), Room 46, and Atelier:
    ///   1. All loaded Il2Cpp.EnvironmentPart Addressables mesh zones
    ///   2. All active Il2Cpp.AddressablesTrigger states (CollisionTrigger + GridManager._activeTriggers)
    ///   3. All world Il2Cpp.Culler & Il2Cpp.ExternalObjects states (CullingType + IsDrawing)
    ///   4. Minimal activeSelf visibility diffs vs. ZERO STAR baseline across fixed world roots
    ///   5. GridManager CurrentState, room colliders, and exterior mask refresh
    /// </summary>
    public static class WorldStreamingManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private sealed class RootSpec
        {
            public string Path;
            public int MaxDepth;
        }

        private static readonly RootSpec[] VisibilityRoots =
        {
            new RootSpec { Path = "/TERRAIN", MaxDepth = 6 },
            new RootSpec { Path = "/THE MANSION", MaxDepth = 5 },
            new RootSpec { Path = "/UNDERGROUND", MaxDepth = 6 },
            new RootSpec { Path = "/Standalone Rooms", MaxDepth = 5 },
            new RootSpec { Path = "/ROOMS/Antechamber", MaxDepth = 2 },
            new RootSpec { Path = "/ROOMS/Room 46 Terrain", MaxDepth = 2 },
            new RootSpec { Path = "/ROOMS/Border Buster", MaxDepth = 2 },
            new RootSpec { Path = "/DAY/Outdoor Lights", MaxDepth = 1 }
        };

        private static readonly string[] EnvironmentPartRoots =
        {
            "/TERRAIN",
            "/UNDERGROUND",
            "/Standalone Rooms",
            "/ROOMS"
        };

        private static readonly string[] WorldCullerRoots =
        {
            "/TERRAIN",
            "/THE MANSION",
            "/UNDERGROUND",
            "/Standalone Rooms"
        };

        private static readonly string[] SpecificRoomsCullerPaths =
        {
            "/ROOMS",
            "/ROOMS/Door Faders",
            "/ROOMS/Antechamber"
        };

        private static readonly HashSet<string> SkipSubtreeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Dirt Pile Spwns",
            "Dove Pile Spwns",
            "Terrain COLLIDERS",
            "_AUDIO",
            "AUDIO",
            "PARTICLES",
            "Dust",
            "Reflection Probe"
        };

        private struct TransformBaseline
        {
            public Vector3 LocalPosition;
            public Quaternion LocalRotation;
        }

        private static readonly Dictionary<string, Dictionary<string, bool>> _baselineByRoot =
            new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal);

        // Day-start local transforms of every direct child under /UNDERGROUND (e.g. Candle Room, which
        // relocates to candle room target move (-16, -9, 10) while on the Cliff Elevator / Gas Joint side!)
        private static readonly Dictionary<string, TransformBaseline> _undergroundRootTransformBaselines =
            new Dictionary<string, TransformBaseline>(StringComparer.Ordinal);

        public static void Reset()
        {
            _baselineByRoot.Clear();
            _undergroundRootTransformBaselines.Clear();
        }

        /// <summary>
        /// Captures lightweight activeSelf baselines and /UNDERGROUND/* root transforms once at ZERO STAR
        /// (before QuickLoad runs). Guarded so duplicate ZERO STAR entries never overwrite clean baselines.
        /// </summary>
        public static void CaptureBaseline()
        {
            if (_baselineByRoot.Count > 0) return;
            int totalNodes = 0;

            for (int i = 0; i < VisibilityRoots.Length; i++)
            {
                var spec = VisibilityRoots[i];
                var go = SceneCache.FindByPath(spec.Path, useCache: false);
                if (go == null) continue;

                var map = new Dictionary<string, bool>(StringComparer.Ordinal);
                CollectActiveSelf(go.transform, string.Empty, 0, spec.MaxDepth, map, skipDynamicRooms: spec.Path == "/Standalone Rooms");
                _baselineByRoot[spec.Path] = map;
                totalNodes += map.Count;
            }

            var ugGo = SceneCache.UndergroundRoot;
            if (ugGo != null)
            {
                Transform ugTf = ugGo.transform;
                for (int i = 0; i < ugTf.childCount; i++)
                {
                    var ch = ugTf.GetChild(i);
                    if (ch == null) continue;
                    string path = SceneCache.GetCanonicalPath(ch);
                    if (!string.IsNullOrEmpty(path))
                    {
                        _undergroundRootTransformBaselines[path] = new TransformBaseline
                        {
                            LocalPosition = ch.localPosition,
                            LocalRotation = ch.localRotation
                        };
                    }
                }
            }

            Logger.Msg($"[WorldStreaming] Captured visibility baseline across {_baselineByRoot.Count} world root(s) ({totalNodes} node(s)) + {_undergroundRootTransformBaselines.Count} underground root transform(s).");
        }

        public static WorldStreamingSnapshot Capture()
        {
            var snap = new WorldStreamingSnapshot();

            // 1. GridManager state
            var gm = GridManager.Instance;
            if (gm != null)
            {
                snap.GridState = (int)gm.CurrentState;
                snap.IsPlayerOutside = gm.IsPlayerOutside || gm.IsPlayerActuallyOutside;
            }

            // 2. All currently loaded EnvironmentPart Addressables zones across the world
            var loadedParts = new HashSet<string>(StringComparer.Ordinal);
            for (int r = 0; r < EnvironmentPartRoots.Length; r++)
            {
                var rootGo = SceneCache.FindByPath(EnvironmentPartRoots[r], useCache: false);
                if (rootGo == null) continue;

                var parts = rootGo.GetComponentsInChildren<EnvironmentPart>(true);
                if (parts == null) continue;

                for (int i = 0; i < parts.Length; i++)
                {
                    var ep = parts[i];
                    if (ep == null || ep.gameObject == null) continue;
                    if (!ep.IsSet && !ep.IsLoading) continue;

                    string path = SceneCache.GetCanonicalPath(ep.transform);
                    if (!string.IsNullOrEmpty(path) && loadedParts.Add(path))
                        snap.LoadedEnvironmentParts.Add(path);
                }
            }

            // 3. All active AddressablesTriggers (from /Addressables Triggers/* and GridManager._activeTriggers)
            // Note: ct._shouldActivate is an inspector config flag (always true on activating triggers), NOT live state;
            // only check ct._isActive and gm._activeTriggers.
            var activeTriggers = new HashSet<int>();
            var triggersRoot = SceneCache.FindByPath("/Addressables Triggers", useCache: false);
            if (triggersRoot != null)
            {
                var cts = triggersRoot.GetComponentsInChildren<CollisionTrigger>(true);
                if (cts != null)
                {
                    for (int i = 0; i < cts.Length; i++)
                    {
                        var ct = cts[i];
                        if (ct == null) continue;
                        int tid = (int)ct._trigger;
                        if (tid != 0 && ct._isActive && activeTriggers.Add(tid))
                            snap.ActiveAddressablesTriggers.Add(tid);
                    }
                }
            }

            if (gm != null && gm._activeTriggers != null)
            {
                var gmTrigs = gm._activeTriggers;
                for (int i = 0; i < gmTrigs.Count; i++)
                {
                    int tid = (int)gmTrigs[i];
                    if (tid != 0 && activeTriggers.Add(tid))
                        snap.ActiveAddressablesTriggers.Add(tid);
                }
            }

            // 4. All world Culler & ExternalObjects components (excluding drafted Room instances except Antechamber).
            // Note: Some GameObjects (e.g. /UNDERGROUND/Reservoir) carry BOTH a disabled ExternalObjects and an enabled Culler,
            // so we track per-(path, componentIndex) and capture Culler._last_enabled (actual draw state, not IsDrawing).
            var seenCullerPtrs = new HashSet<IntPtr>();
            for (int r = 0; r < WorldCullerRoots.Length; r++)
            {
                var rootGo = SceneCache.FindByPath(WorldCullerRoots[r], useCache: false);
                if (rootGo == null) continue;

                var cullers = rootGo.GetComponentsInChildren<Culler>(true);
                if (cullers == null) continue;

                for (int i = 0; i < cullers.Length; i++)
                {
                    var c = cullers[i];
                    if (c == null || c.gameObject == null) continue;
                    // Room subclasses Culler; drafted rooms are managed by LayoutManager/GridManager
                    if (c.TryCast<Room>() != null) continue;
                    if (!seenCullerPtrs.Add(c.Pointer)) continue;

                    CaptureCullerComponent(c, snap.WorldCullers);
                }
            }

            for (int i = 0; i < SpecificRoomsCullerPaths.Length; i++)
            {
                var go = SceneCache.FindByPath(SpecificRoomsCullerPaths[i], useCache: false);
                if (go == null) continue;
                var comps = go.GetComponents<Culler>();
                if (comps == null) continue;

                for (int j = 0; j < comps.Length; j++)
                {
                    var c = comps[j];
                    if (c == null || !seenCullerPtrs.Add(c.Pointer)) continue;
                    CaptureCullerComponent(c, snap.WorldCullers);
                }
            }

            // 5. Minimal activeSelf diffs across fixed world roots vs. ZERO STAR baseline
            int totalVisDiffs = 0;
            for (int i = 0; i < VisibilityRoots.Length; i++)
            {
                var spec = VisibilityRoots[i];
                var go = SceneCache.FindByPath(spec.Path, useCache: false);
                if (go == null) continue;

                var current = new Dictionary<string, bool>(StringComparer.Ordinal);
                CollectActiveSelf(go.transform, string.Empty, 0, spec.MaxDepth, current, skipDynamicRooms: spec.Path == "/Standalone Rooms");

                _baselineByRoot.TryGetValue(spec.Path, out var baseline);
                Dictionary<string, bool> diffs = null;

                foreach (var kv in current)
                {
                    if (baseline != null && baseline.TryGetValue(kv.Key, out bool baseVal) && baseVal == kv.Value)
                        continue;
                    if (baseline == null && !kv.Value)
                        continue;

                    diffs ??= new Dictionary<string, bool>(StringComparer.Ordinal);
                    diffs[kv.Key] = kv.Value;
                }

                if (diffs != null && diffs.Count > 0)
                {
                    snap.VisibilityDiffsByRoot[spec.Path] = diffs;
                    totalVisDiffs += diffs.Count;
                }
            }

            // 6. Moved /UNDERGROUND/* root transforms (e.g. Candle Room relocating to candle room target move (-16, -9, 10))
            var ugGo = SceneCache.UndergroundRoot;
            if (ugGo != null)
            {
                Transform ugTf = ugGo.transform;
                for (int i = 0; i < ugTf.childCount; i++)
                {
                    var ch = ugTf.GetChild(i);
                    if (ch == null) continue;
                    string path = SceneCache.GetCanonicalPath(ch);
                    if (string.IsNullOrEmpty(path)) continue;

                    bool posMoved = true;
                    bool rotMoved = true;
                    if (_undergroundRootTransformBaselines.TryGetValue(path, out var baseTf))
                    {
                        posMoved = (ch.localPosition - baseTf.LocalPosition).sqrMagnitude > 1e-5f;
                        rotMoved = Mathf.Abs(Quaternion.Dot(ch.localRotation, baseTf.LocalRotation)) < 0.99999f;
                    }
                    else
                    {
                        posMoved = ch.localPosition.sqrMagnitude > 1e-5f;
                        rotMoved = Mathf.Abs(Quaternion.Dot(ch.localRotation, Quaternion.identity)) < 0.99999f;
                    }

                    if (posMoved || rotMoved)
                    {
                        snap.WorldTransformDiffs.Add(new WorldTransformDiff
                        {
                            Path = path,
                            LocalPosition = posMoved ? new Vec3Dto(ch.localPosition) : null,
                            LocalRotation = rotMoved ? new QuatDto(ch.localRotation) : null
                        });
                    }
                }
            }

            // 7. Curvy SplineControllers under /UNDERGROUND (all Basement pushable carts/lifters, Rail Joint MineCart, Reservoir boats)
            if (ugGo != null)
            {
                var splines = ugGo.GetComponentsInChildren<SplineController>(true);
                if (splines != null)
                {
                    for (int i = 0; i < splines.Length; i++)
                    {
                        var sc = splines[i];
                        if (sc == null || sc.gameObject == null) continue;
                        string path = SceneCache.GetCanonicalPath(sc.transform);
                        if (string.IsNullOrEmpty(path)) continue;

                        snap.SplineControllers.Add(new SplineControllerSnapshot
                        {
                            Path = path,
                            Position = sc.Position,
                            Direction = (int)sc.MovementDirection,
                            Enabled = sc.enabled
                        });
                    }
                }
            }

            Logger.Msg(
                $"[WorldStreaming] Captured envParts={snap.LoadedEnvironmentParts.Count}, " +
                $"triggers={snap.ActiveAddressablesTriggers.Count}, cullers={snap.WorldCullers.Count}, " +
                $"visDiffs={totalVisDiffs}, xformDiffs={snap.WorldTransformDiffs.Count}, " +
                $"splines={snap.SplineControllers.Count}, " +
                $"gridState={(GridState)snap.GridState}, outside={snap.IsPlayerOutside}.");

            return snap;
        }

        private static void CaptureCullerComponent(Culler c, List<CullerStateSnapshot> outList)
        {
            string path = SceneCache.GetCanonicalPath(c.transform);
            if (string.IsNullOrEmpty(path)) return;

            int compIndex = 0;
            var allOnGo = c.gameObject.GetComponents<Culler>();
            if (allOnGo != null)
            {
                for (int k = 0; k < allOnGo.Length; k++)
                {
                    if (allOnGo[k] != null && allOnGo[k].Pointer == c.Pointer)
                    {
                        compIndex = k;
                        break;
                    }
                }
            }

            outList.Add(new CullerStateSnapshot
            {
                Path = path,
                ComponentIndex = compIndex,
                CullingType = (int)c.CullingType,
                // _last_enabled tracks whether EnableRoom(true/false) was last applied; IsDrawing can remain true even when Forced_off.
                IsDrawing = c._last_enabled,
                Enabled = c.enabled
            });
        }

        /// <summary>
        /// Phase A (pre-warp): Restores moved world root transforms, visibility diffs, kicks off Addressables
        /// EnvironmentPart mesh loads & collision triggers, and restores GridManager + Culler/ExternalObjects states.
        /// Populates <paramref name="outLoadingParts"/> with active EnvironmentParts to await before unfreezing.
        /// </summary>
        public static void BeginRestore(WorldStreamingSnapshot snap, List<EnvironmentPart> outLoadingParts)
        {
            if (snap == null) return;

            // 0. Restore moved /UNDERGROUND/* root transforms FIRST so colliders align before floor raycast
            int appliedXforms = 0;
            if (snap.WorldTransformDiffs != null)
            {
                for (int i = 0; i < snap.WorldTransformDiffs.Count; i++)
                {
                    var td = snap.WorldTransformDiffs[i];
                    if (td == null || string.IsNullOrEmpty(td.Path)) continue;
                    var go = SceneCache.FindByPath(td.Path, useCache: false);
                    if (go == null) continue;

                    if (td.LocalPosition != null) go.transform.localPosition = td.LocalPosition.ToVector3();
                    if (td.LocalRotation != null) go.transform.localRotation = td.LocalRotation.ToQuaternion();
                    appliedXforms++;
                }
            }

            // 1. Apply exact activeSelf visibility diffs across fixed world roots (parents before children)
            int appliedVis = 0;
            if (snap.VisibilityDiffsByRoot != null)
            {
                foreach (var rootKv in snap.VisibilityDiffsByRoot)
                {
                    var rootGo = SceneCache.FindByPath(rootKv.Key, useCache: false);
                    if (rootGo == null || rootKv.Value == null) continue;

                    // Sort by path depth ascending so parent toggles apply before children
                    var entries = new List<KeyValuePair<string, bool>>(rootKv.Value);
                    entries.Sort((a, b) => CountSlashes(a.Key).CompareTo(CountSlashes(b.Key)));

                    for (int i = 0; i < entries.Count; i++)
                    {
                        var kv = entries[i];
                        Transform target = string.IsNullOrEmpty(kv.Key)
                            ? rootGo.transform
                            : HierarchyDiffEngine.ResolveIndexedChildPath(rootGo.transform, kv.Key);
                        if (target == null) continue;

                        if (target.gameObject.activeSelf != kv.Value)
                        {
                            target.gameObject.SetActive(kv.Value);
                            appliedVis++;
                        }
                    }
                }
            }

            // 2. Restore GridManager state & room colliders
            var gm = GridManager.Instance;
            if (gm != null)
            {
                try
                {
                    var desired = (GridState)snap.GridState;
                    gm.CurrentState = desired;
                    if (desired == GridState.ALL_OFF)
                        gm.DisableRoomColliders();
                    else
                        gm.EnableRoomColliders();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[WorldStreaming] GridManager restore warning: {ex.Message}");
                }
            }

            // 3. Fire saved AddressablesTriggers on EnvironmentManager & GridManager
            var envMgr = EnvironmentManager.Instance;
            int firedTriggers = 0;
            if (snap.ActiveAddressablesTriggers != null)
            {
                for (int i = 0; i < snap.ActiveAddressablesTriggers.Count; i++)
                {
                    int tid = snap.ActiveAddressablesTriggers[i];
                    if (tid <= 0) continue;
                    var trig = (AddressablesTrigger)tid;

                    try
                    {
                        if (trig == AddressablesTrigger.TRIGGER_ATELIER)
                            envMgr?.ActivateAtelierTrigger(true);
                        else
                            envMgr?.ActivateCollisionTrigger(trig, true);

                        gm?.ActivateCollisionTrigger(trig, true);
                        firedTriggers++;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"[WorldStreaming] ActivateCollisionTrigger({trig}) warning: {ex.Message}");
                    }
                }
            }

            // 4. Directly request mesh loads for every saved EnvironmentPart (handles parts loaded outside triggers too)
            var addrMgr = AddressablesManager.Instance;
            var seenParts = new HashSet<IntPtr>();
            int requestedParts = 0;
            if (snap.LoadedEnvironmentParts != null)
            {
                for (int i = 0; i < snap.LoadedEnvironmentParts.Count; i++)
                {
                    string path = snap.LoadedEnvironmentParts[i];
                    if (string.IsNullOrEmpty(path)) continue;

                    var go = SceneCache.FindByPath(path, useCache: false);
                    if (go == null) continue;

                    var ep = go.GetComponent<EnvironmentPart>();
                    if (ep == null) continue;

                    try
                    {
                        if (!ep.IsSet && !ep.IsLoading)
                        {
                            if (addrMgr != null) addrMgr.SetEnvironmentMeshes(ep);
                            else ep.SetEnvironmentMeshes();
                            requestedParts++;
                        }

                        if (outLoadingParts != null && ep.gameObject.activeInHierarchy && seenParts.Add(ep.Pointer))
                            outLoadingParts.Add(ep);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"[WorldStreaming] SetEnvironmentMeshes('{path}') warning: {ex.Message}");
                    }
                }
            }

            // Also include any EnvironmentPart currently loading from ActivateCollisionTrigger above
            if (outLoadingParts != null)
            {
                for (int r = 0; r < EnvironmentPartRoots.Length; r++)
                {
                    var rootGo = SceneCache.FindByPath(EnvironmentPartRoots[r], useCache: false);
                    if (rootGo == null) continue;
                    var parts = rootGo.GetComponentsInChildren<EnvironmentPart>(true);
                    if (parts == null) continue;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var ep = parts[i];
                        if (ep != null && ep.IsLoading && ep.gameObject.activeInHierarchy && seenParts.Add(ep.Pointer))
                            outLoadingParts.Add(ep);
                    }
                }
            }

            // 5. Restore world Culler & ExternalObjects states + SplineController positions
            ApplyCullers(snap);
            ApplySplineControllers(snap);

            Logger.Msg(
                $"[WorldStreaming] BeginRestore: xformsApplied={appliedXforms}, visApplied={appliedVis}, " +
                $"triggers={firedTriggers}, envPartsRequested={requestedParts}, awaitingParts={outLoadingParts?.Count ?? 0}, " +
                $"splines={snap.SplineControllers?.Count ?? 0}.");
        }

        /// <summary>
        /// Phase B (post-warp): Once the player stands at the restored coordinates and Addressables
        /// EnvironmentParts have finished loading, refresh GridManager's exterior mask and re-pin
        /// Culler / ExternalObjects states & SplineControllers so nothing gets re-culled or reset by Start().
        /// </summary>
        public static void FinishPostWarpRestore(WorldStreamingSnapshot snap)
        {
            if (snap == null) return;

            var gm = GridManager.Instance;
            if (gm != null)
            {
                try
                {
                    var desired = (GridState)snap.GridState;
                    if (gm.CurrentState != desired)
                        gm.CurrentState = desired;

                    if (desired == GridState.ALL_OFF)
                        gm.DisableRoomColliders();
                    else
                        gm.EnableRoomColliders();

                    if (snap.IsPlayerOutside && desired != GridState.ALL_OFF)
                    {
                        gm.EnableAllExterior(true);
                        gm.RefreshExteriorMask();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[WorldStreaming] Post-warp GridManager sync warning: {ex.Message}");
                }
            }

            ApplyCullers(snap);
            ApplySplineControllers(snap);
        }

        private static void ApplyCullers(WorldStreamingSnapshot snap)
        {
            if (snap?.WorldCullers == null || snap.WorldCullers.Count == 0) return;

            // Two-pass ordering:
            // Pass 1 (shallowest path first): apply Auto and Forced_on cullers parent-before-child
            //   so a parent Forced_on (like /TERRAIN when outdoors) never re-enables a child Auto
            //   sector (like /TERRAIN/WEST SECTOR) that should be culled off.
            // Pass 2 (all Forced_off cullers LAST): parent Forced_off cullers (like /TERRAIN and
            //   /UNDERGROUND/Reservoir when underground) ALWAYS win over any child Auto cullers!
            var nonForcedOff = new List<CullerStateSnapshot>(snap.WorldCullers.Count);
            var forcedOff = new List<CullerStateSnapshot>();

            for (int i = 0; i < snap.WorldCullers.Count; i++)
            {
                var entry = snap.WorldCullers[i];
                if (entry == null || string.IsNullOrEmpty(entry.Path)) continue;
                if ((CullingState)entry.CullingType == CullingState.Forced_off)
                    forcedOff.Add(entry);
                else
                    nonForcedOff.Add(entry);
            }

            nonForcedOff.Sort((a, b) => CountSlashes(a.Path).CompareTo(CountSlashes(b.Path)));
            forcedOff.Sort((a, b) => CountSlashes(a.Path).CompareTo(CountSlashes(b.Path)));

            bool releasedForcedOff = false;
            for (int i = 0; i < nonForcedOff.Count; i++)
            {
                if (ApplySingleCuller(nonForcedOff[i]))
                    releasedForcedOff = true;
            }

            for (int i = 0; i < forcedOff.Count; i++)
                ApplySingleCuller(forcedOff[i]);

            if (releasedForcedOff)
                RefreshActiveGridRooms();
        }

        private static bool ApplySingleCuller(CullerStateSnapshot entry)
        {
            var go = SceneCache.FindByPath(entry.Path, useCache: false);
            if (go == null) return false;

            var comps = go.GetComponents<Culler>();
            if (comps == null || comps.Length == 0) return false;
            int idx = (entry.ComponentIndex >= 0 && entry.ComponentIndex < comps.Length) ? entry.ComponentIndex : 0;
            var c = comps[idx];
            if (c == null) return false;

            try
            {
                if (c.enabled != entry.Enabled)
                    c.enabled = entry.Enabled;

                // Never call TurnOn/TurnOff on a disabled Culler/ExternalObjects (e.g. disabled ExternalObjects on /UNDERGROUND/Reservoir)
                if (!entry.Enabled) return false;

                if (!c._isInitialized)
                    c.Initialize();

                bool wasForcedOff = c.CullingType == CullingState.Forced_off;
                var state = (CullingState)entry.CullingType;
                c.CullingType = state;

                bool isDynamicCuller = c.TryCast<ExternalObjects>() != null || c.TryCast<Room>() != null;
                var action = CullerRestorePolicy.Decide(entry.CullingType, entry.IsDrawing, isDynamicCuller);

                // Il2Cpp.Culler.TurnOn()/TurnOff() -> EnableRoom(bool) early-returns whenever _last_enabled
                // already equals the requested state. At ZERO STAR day boot, cullers like /UNDERGROUND/Reservoir[1]
                // start with CullingType=Forced_off and _last_enabled=false while all 470 child MeshRenderers
                // (WATER LEVEL 14, Rocks Cave, Cave, Upstairs to Well, etc.) still have enabled=true because
                // _CULLABLE - reservoir started inactive. Flipping _last_enabled to !wantOn guarantees TurnOn()/TurnOff()
                // unconditionally updates all child renderers, lights, containers, and colliders.
                if (action == CullerRestoreAction.ForceTurnOn)
                {
                    if (c._last_enabled)
                        c._last_enabled = false;
                    c.TurnOn();
                }
                else if (action == CullerRestoreAction.ForceTurnOff)
                {
                    if (!c._last_enabled)
                        c._last_enabled = true;
                    c.TurnOff();
                }
                else if (wasForcedOff)
                {
                    // Plain base Culler transitioned from Forced_off -> passive Auto (e.g. in-place QuickLoad
                    // from Underground back into the Manor): signal caller to re-enable active GridManager rooms.
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[WorldStreaming] Restore Culler '{entry.Path}'[{entry.ComponentIndex}] warning: {ex.Message}");
            }

            return false;
        }

        private static void RefreshActiveGridRooms()
        {
            var gm = GridManager.Instance;
            if (gm == null || gm.CurrentState == GridState.ALL_OFF) return;

            var seen = new HashSet<IntPtr>();
            var activeList = gm.ActiveRoomList;
            if (activeList != null)
            {
                for (int i = 0; i < activeList.Count; i++)
                {
                    var room = activeList[i];
                    if (room == null || !room.enabled || room.CullingType == CullingState.Forced_off) continue;
                    if (!seen.Add(room.Pointer)) continue;
                    if (room._last_enabled)
                    {
                        room._last_enabled = false;
                        room.TurnOn();
                    }
                }
            }

            var lastRoom = gm.LastRoom;
            if (lastRoom != null && lastRoom.enabled && lastRoom.CullingType != CullingState.Forced_off &&
                seen.Add(lastRoom.Pointer) && lastRoom._last_enabled)
            {
                lastRoom._last_enabled = false;
                lastRoom.TurnOn();
            }
        }

        private static void ApplySplineControllers(WorldStreamingSnapshot snap)
        {
            if (snap?.SplineControllers == null || snap.SplineControllers.Count == 0) return;

            for (int i = 0; i < snap.SplineControllers.Count; i++)
            {
                var entry = snap.SplineControllers[i];
                if (entry == null || string.IsNullOrEmpty(entry.Path)) continue;

                var go = SceneCache.FindByPath(entry.Path, useCache: false);
                if (go == null) continue;

                var sc = go.GetComponent<SplineController>();
                if (sc == null) continue;

                try
                {
                    if (sc.enabled != entry.Enabled)
                        sc.enabled = entry.Enabled;

                    sc.Speed = 0f;
                    sc.MovementDirection = (MovementDirection)entry.Direction;
                    sc.m_Position = entry.Position;
                    sc.PrePlayPosition = entry.Position;
                    sc.Position = entry.Position;
                    if (sc.isInitialized)
                        sc.Refresh();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[WorldStreaming] Restore SplineController '{entry.Path}' warning: {ex.Message}");
                }
            }
        }

        private static void CollectActiveSelf(
            Transform cur,
            string relPath,
            int depth,
            int maxDepth,
            Dictionary<string, bool> outMap,
            bool skipDynamicRooms)
        {
            if (cur == null) return;

            string nodeName = cur.name ?? string.Empty;
            if (depth > 0)
            {
                if (SkipSubtreeNames.Contains(nodeName))
                    return;

                if (skipDynamicRooms)
                {
                    if (nodeName.EndsWith("(Clone)", StringComparison.Ordinal) || cur.GetComponent<Room>() != null)
                        return;
                }
            }

            outMap[relPath] = cur.gameObject.activeSelf;
            if (depth >= maxDepth) return;

            int count = cur.childCount;
            Dictionary<string, int> nameCounts = null;
            for (int i = 0; i < count; i++)
            {
                var ch = cur.GetChild(i);
                if (ch == null) continue;

                string seg = ch.name ?? "unnamed";
                if (count > 1)
                {
                    nameCounts ??= new Dictionary<string, int>(count, StringComparer.Ordinal);
                    nameCounts.TryGetValue(seg, out int seen);
                    nameCounts[seg] = seen + 1;
                    if (seen > 0) seg = $"{seg}[{seen}]";
                }

                string childPath = string.IsNullOrEmpty(relPath) ? seg : $"{relPath}/{seg}";
                CollectActiveSelf(ch, childPath, depth + 1, maxDepth, outMap, skipDynamicRooms);
            }
        }

        private static int CountSlashes(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0;
            for (int i = 0; i < s.Length; i++)
                if (s[i] == '/') n++;
            return n;
        }
    }
}
