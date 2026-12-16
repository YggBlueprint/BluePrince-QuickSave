using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Engine
{
    public sealed class NodeBaseline
    {
        public bool ActiveSelf;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        public Vector3 LocalScale;
        public bool[] ColliderEnabled;
        public bool HasAnimator;
        public int AnimatorStateHash;
        public float AnimatorNormalizedTime;
        public bool AnimatorLoop;
        public List<FsmComponentSnapshot> Fsms;
        public List<ArrayListProxySnapshot> ArrayLists;
        public List<HashTableProxySnapshot> HashTables;
    }

    public sealed class HierarchyBaseline
    {
        public string Key;
        public Dictionary<string, NodeBaseline> Nodes = new Dictionary<string, NodeBaseline>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Captures compact in-memory baselines for newly drafted rooms (settled 1.0s after Begin)
    /// and visited fixed world zones (/ROOMS/*, /UNDERGROUND/*, interactive /TERRAIN) so Layer 3
    /// only serializes the minimal diff of what actually changed during the day.
    /// </summary>
    public static class SceneBaselineTracker
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private sealed class PendingBaseline
        {
            public string BaselineKey;
            public string EngineName;
            public GameObject TargetGo;
            public float CaptureAt;
        }

        private static readonly Dictionary<string, HierarchyBaseline> _roomBaselines = new Dictionary<string, HierarchyBaseline>(StringComparer.Ordinal);
        private static readonly Dictionary<string, HierarchyBaseline> _worldBaselines = new Dictionary<string, HierarchyBaseline>(StringComparer.Ordinal);
        private static readonly List<PendingBaseline> _pending = new List<PendingBaseline>();

        private static readonly string[] AlwaysBaselinedWorldPaths =
        {
            "/ROOMS/Entrance Hall",
            "/ROOMS/Antechamber",
            // Full exterior gameplay root (covers Garage TerrainCode, GAS FLAMES, Satellite Dish sdish,
            // Court Cliff Plan / Throne Room, Conservatory Find, New Clue Dig / Microchip 1, Bird Baths, Tent)
            "/TERRAIN/_GAMEPLAY (terrain)",
            "/TERRAIN/WEST SECTOR/_WEST SECTOR GAMEPLAY",
            "/TERRAIN/WEST SECTOR/Terrain - Cavern Floor/Shrine Statue",
            "/TERRAIN/SOUTH SECTOR/_CLIFF AREA/_CLIFF TO CULL/_GAMEPLAY",
            // Full Drive Tunnel (covers GAMEPLAY crates + DRIVE TUNNEL 3 progression, Room 8 Parlor Boxes, CABINET KEY 5)
            "/TERRAIN/SOUTH SECTOR/_CLIFF AREA/_CLIFF TO CULL/DRIVE TUNNEL",
            "/TERRAIN/SOUTH SECTOR/_SOUTH GAMEPLAY",
            "/TERRAIN/EAST SECTOR/_CAMPSITE/CAMPSITE SOUTH CULL/Orchard Gameplay",
            "/TERRAIN/EAST SECTOR/_CAMPSITE/CAMPSITE SOUTH CULL/_GAMEPLAY",
            "/TERRAIN/EAST SECTOR/_APPLE ORCHARD/Back Orchard (cull)/BAKE LAYERS/Water - Just cast",
            "/TERRAIN/EAST SECTOR/_APPLE ORCHARD/Back Orchard (cull)/BAKE LAYERS/Gas Switch A",
            "/TERRAIN/EAST SECTOR/_GEM CAVE/_STATIC/Gas Switch A",
            "/TERRAIN/EAST SECTOR/_GEM CAVE/JACKHAMMER",
            "/TERRAIN/EAST SECTOR/_GROTTO/_GROTTO GAMEPLAY",
            "/TERRAIN/DRIVE SECTOR/HIDE FROM HOUSE/_GAMEPLAY",
            // Underground zones with above-ground / pre-entry external influence (Pump Room, Cliff Elevator, Global Manager, UI menus)
            "/UNDERGROUND/Below Foundation (Cullable)",
            "/UNDERGROUND/Basement/_CULLABLE - basement/_GAMEPLAY",
            "/UNDERGROUND/Rail Joint/_CULLABLE - railjoint/_GAMEPLAY",
            "/UNDERGROUND/Reservoir/_GAMEPLAY",
            "/UNDERGROUND/Well Joint/_GAMEPLAY",
            "/UNDERGROUND/Candle Room/_CULLABLE - gas joint",
            "/UNDERGROUND/Candle Room/_CULLABLE - candle room/_GAMEPLAY",
            "/UNDERGROUND/Candle Room/_CULLABLE - candle room/_STATIC/cullabe - PRECiPICE/Chess Room/Big Pieces",
            "/UNDERGROUND/Catacomb/_CULLABLE - catacomb/_GAMEPLAY",
            "/UNDERGROUND/Foremans Room/CULLABLE - Foremans Room/_GAMEPLAY",
            "/UNDERGROUND/Gear Room/_CULLABLE - gear room/_GAMEPLAY",
            "/UNDERGROUND/Sanctum Tunnel/_CULLABLE - sanctum tunnel/_GAMEPLAY",
            "/UNDERGROUND/Inner Sanctum/_CULLABLE - inner sanctum/_GAMEPLAY",
            "/UNDERGROUND/Inner Sanctum/_CULLABLE - inner sanctum/SIGIL ROOMS",
            "/UNDERGROUND/WATCH TOWERS/_CULLABLE Watch Tower/_GAMEPLAY",
            "/UNDERGROUND/Safe House/_CULLABLE - Safehouse/_ GAMEPLAY",
            "/Standalone Rooms",
            "/__SYSTEM/GRID GROUNDS",
            "/UI OVERLAY CAM/Commissary Menu",
            "/UI OVERLAY CAM/Kitchen Menu",
            "/UI OVERLAY CAM/Giftshop Menu",
            "/UI OVERLAY CAM/Locksmith Menu",
            "/UI OVERLAY CAM/Bookshop Menu",
            "/UI OVERLAY CAM/Showroom Menu",
            "/UI OVERLAY CAM/Armory Menu",
            "/UI OVERLAY CAM/Trading Post Menu",
            "/UI OVERLAY CAM/Laundry Menu",
            "/UI OVERLAY CAM/Coatcheck Menu",
            "/UI OVERLAY CAM/Workshop Menu",
            "/UI OVERLAY CAM/Dining Room Menu",
            "/UI OVERLAY CAM/FEAST Menu",
            "/UI OVERLAY CAM/SHRINE MENU",
            "/UI OVERLAY CAM/Star Field",
            "/UI OVERLAY CAM/Planet Field",
            "/UI OVERLAY CAM/Freezer Overlay",
            "/UI OVERLAY CAM/Clock Adjust Menu",
            "/UI OVERLAY CAM/Drafting Studio UI",
            "/UI OVERLAY CAM/CONSERVATORY UI"
        };

        // Underground roots baselined lazily when the player goes underground (Y < -2)
        private static readonly string[] LazyWorldRoots =
        {
            "/UNDERGROUND/Basement",
            "/UNDERGROUND/Cliff Joint",
            "/UNDERGROUND/Ramp Joint (Cullable)",
            "/UNDERGROUND/Reservoir",
            "/UNDERGROUND/Well Joint",
            "/UNDERGROUND/Rail Joint",
            "/UNDERGROUND/Catacomb",
            "/UNDERGROUND/Mine Joint",
            "/UNDERGROUND/Candle Room",
            "/UNDERGROUND/Foremans Room",
            "/UNDERGROUND/Gear Room",
            "/UNDERGROUND/Sanctum Tunnel",
            "/UNDERGROUND/Inner Sanctum",
            "/UNDERGROUND/WATCH TOWERS",
            "/UNDERGROUND/SANCTUM CAVERN",
            "/UNDERGROUND/White Sands",
            "/UNDERGROUND/Safe House"
        };

        private static float _nextWorldCheckAt;
        private static bool _initialWorldBaselinesCaptured;

        public static IReadOnlyDictionary<string, HierarchyBaseline> WorldBaselines => _worldBaselines;

        public static void Reset()
        {
            _roomBaselines.Clear();
            _worldBaselines.Clear();
            _pending.Clear();
            _nextWorldCheckAt = 0f;
            _initialWorldBaselinesCaptured = false;
        }

        public static void CaptureInitialWorldBaselines()
        {
            if (_initialWorldBaselinesCaptured) return;
            _initialWorldBaselinesCaptured = true;

            for (int i = 0; i < AlwaysBaselinedWorldPaths.Length; i++)
            {
                string path = AlwaysBaselinedWorldPaths[i];
                if (_worldBaselines.ContainsKey(path)) continue;
                var go = SceneCache.FindByPath(path);
                if (go != null)
                {
                    _worldBaselines[path] = CaptureBaseline(go.transform, path, engineName: null);
                }
            }
            Logger.Msg($"[Baselines] Captured {_worldBaselines.Count} initial world baseline(s).");
        }

        public static string MakeRoomBaselineKey(string prefabName, int upgradeLevel)
            => $"{prefabName ?? "Unknown"}#u{upgradeLevel}";

        public static void ScheduleRoomBaseline(PlacedRoomRecord rec)
        {
            if (rec == null || rec.GameObject == null) return;
            string bKey = MakeRoomBaselineKey(rec.PrefabName, rec.UpgradeLevelAtDraft);
            if (_roomBaselines.ContainsKey(bKey)) return;

            for (int i = 0; i < _pending.Count; i++)
                if (_pending[i].BaselineKey == bKey) return;

            _pending.Add(new PendingBaseline
            {
                BaselineKey = bKey,
                EngineName = rec.EngineName,
                TargetGo = rec.GameObject,
                CaptureAt = Time.unscaledTime + 0.9f
            });
        }

        public static HierarchyBaseline GetRoomBaseline(string prefabName, int upgradeLevel)
        {
            string bKey = MakeRoomBaselineKey(prefabName, upgradeLevel);
            return _roomBaselines.TryGetValue(bKey, out var b) ? b : null;
        }

        public static HierarchyBaseline GetOrCaptureBaselineNow(Transform root, string key, string engineName, bool isWorld)
        {
            var dict = isWorld ? _worldBaselines : _roomBaselines;
            if (dict.TryGetValue(key, out var existing)) return existing;
            var captured = CaptureBaseline(root, key, engineName);
            dict[key] = captured;
            return captured;
        }

        public static void Tick()
        {
            float now = Time.unscaledTime;

            // Process pending room baseline captures (usually empty -> zero cost)
            if (_pending.Count > 0)
            {
                for (int i = _pending.Count - 1; i >= 0; i--)
                {
                    var p = _pending[i];
                    if (now < p.CaptureAt) continue;
                    _pending.RemoveAt(i);

                    if (p.TargetGo != null && p.TargetGo.activeInHierarchy && !_roomBaselines.ContainsKey(p.BaselineKey))
                    {
                        _roomBaselines[p.BaselineKey] = CaptureBaseline(p.TargetGo.transform, p.BaselineKey, p.EngineName);
                    }
                }
            }

            // Lazily baseline full underground roots when player is underground (Y < -2).
            // Use a 0.25s cadence while underground (vs 2.0s above ground) so newly activated zones
            // are baselined immediately before the player can interact with levers/doors inside them.
            if (now >= _nextWorldCheckAt)
            {
                var player = SceneCache.PlayerGo;
                bool isUnderground = player != null && player.transform.position.y < -2.0f;
                _nextWorldCheckAt = now + (isUnderground ? 0.25f : 2.0f);
                if (isUnderground)
                {
                    for (int i = 0; i < LazyWorldRoots.Length; i++)
                    {
                        string path = LazyWorldRoots[i];
                        if (_worldBaselines.ContainsKey(path)) continue;
                        var go = SceneCache.FindByPath(path);
                        if (go != null && go.activeInHierarchy)
                            _worldBaselines[path] = CaptureBaseline(go.transform, path, engineName: null);
                    }
                }
            }
        }

        public static HierarchyBaseline CaptureBaseline(Transform root, string key, string engineName)
        {
            var baseline = new HierarchyBaseline { Key = key };
            if (root == null) return baseline;

            var ignorePrefixes = RuleLoader.GetIgnorePaths(engineName);
            CaptureSubtree(root, root, string.Empty, baseline, ignorePrefixes, depth: 0);
            return baseline;
        }

        private static void CaptureSubtree(
            Transform root,
            Transform cur,
            string relPath,
            HierarchyBaseline baseline,
            IReadOnlyList<string> ignorePrefixes,
            int depth)
        {
            if (cur == null || depth > 14) return;
            if (!string.IsNullOrEmpty(relPath) && IsIgnored(relPath, cur.name, ignorePrefixes))
                return;

            var node = CaptureNode(cur);
            baseline.Nodes[relPath] = node;

            int count = cur.childCount;
            // Disambiguate duplicate sibling names with #index suffix so diff lookup is deterministic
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
                CaptureSubtree(root, ch, childPath, baseline, ignorePrefixes, depth + 1);
            }
        }

        public static NodeBaseline CaptureNode(Transform t)
        {
            var go = t.gameObject;
            var node = new NodeBaseline
            {
                ActiveSelf = go.activeSelf,
                LocalPosition = t.localPosition,
                LocalRotation = t.localRotation,
                LocalScale = t.localScale
            };

            var cols = go.GetComponents<Collider>();
            if (cols != null && cols.Length > 0)
            {
                node.ColliderEnabled = new bool[cols.Length];
                for (int i = 0; i < cols.Length; i++)
                    node.ColliderEnabled[i] = cols[i] != null && cols[i].enabled;
            }

            var anim = go.GetComponent<Animator>();
            if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null && anim.layerCount > 0)
            {
                var st = anim.GetCurrentAnimatorStateInfo(0);
                node.HasAnimator = true;
                node.AnimatorStateHash = st.fullPathHash;
                node.AnimatorNormalizedTime = AnimatorDiffPolicy.NormalizeTime(st.normalizedTime, st.loop);
                node.AnimatorLoop = st.loop;
            }

            var fsms = go.GetComponents<PlayMakerFSM>();
            if (fsms != null && fsms.Length > 0)
            {
                node.Fsms = new List<FsmComponentSnapshot>(fsms.Length);
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fSnap = FsmSnapshotter.CaptureFsm(fsms[i]);
                    if (fSnap != null) node.Fsms.Add(fSnap);
                }
            }

            var arrays = new List<ArrayListProxySnapshot>();
            var hashes = new List<HashTableProxySnapshot>();
            FsmSnapshotter.CaptureProxies(go, arrays, hashes);
            if (arrays.Count > 0) node.ArrayLists = arrays;
            if (hashes.Count > 0) node.HashTables = hashes;

            return node;
        }

        public static bool IsIgnored(string relPath, string nodeName, IReadOnlyList<string> ruleIgnores)
        {
            // Skip static lighting/visual-only containers to keep baselines fast and diffs noise-free
            if (nodeName == "_LIGHTING" || nodeName == "AUDIO" || nodeName == "_AUDIO" ||
                nodeName == "PARTICLES" || nodeName == "Dust" || nodeName == "Reflection Probe")
                return true;

            if (ruleIgnores != null)
            {
                for (int i = 0; i < ruleIgnores.Count; i++)
                {
                    string pat = ruleIgnores[i];
                    if (!string.IsNullOrEmpty(pat) && relPath.StartsWith(pat, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }
    }
}
