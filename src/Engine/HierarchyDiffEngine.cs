using System;
using System.Collections.Generic;
using System.Text.Json;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Engine
{
    /// <summary>
    /// Layer 3: Computes minimal hierarchy & PlayMaker FSM diffs against clean baselines
    /// and applies them safely during QuickLoad.
    /// </summary>
    public static class HierarchyDiffEngine
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private const float PosEpsSq = 1e-6f;
        private const float ScaleEpsSq = 1e-6f;
        private const float RotDotEps = 0.99999f;

        public static void CaptureAllDiffs(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            doc.RoomDiffs.Clear();
            doc.WorldDiffs.Clear();

            int totalRoomNodes = 0;
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                var r = doc.Layout.Rooms[i];
                if (string.Equals(r.Name, "Entrance Hall", StringComparison.OrdinalIgnoreCase)) continue;
                if (!liveRoomsByKey.TryGetValue(r.Key, out var go) || go == null) continue;

                var baseline = SceneBaselineTracker.GetRoomBaseline(r.PrefabName, r.UpgradeLevelAtDraft);
                var diff = ComputeDiff(go.transform, baseline, r.EngineName);
                if (diff != null && diff.Nodes.Count > 0)
                {
                    doc.RoomDiffs[r.Key] = diff;
                    totalRoomNodes += diff.Nodes.Count;
                }
            }

            if (doc.Layout.OuterRoom != null && liveRoomsByKey.TryGetValue(doc.Layout.OuterRoom.Key, out var outerGo) && outerGo != null)
            {
                var baseline = SceneBaselineTracker.GetRoomBaseline(doc.Layout.OuterRoom.PrefabName, doc.Layout.OuterRoom.UpgradeLevelAtDraft);
                var diff = ComputeDiff(outerGo.transform, baseline, doc.Layout.OuterRoom.EngineName);
                if (diff != null && diff.Nodes.Count > 0)
                {
                    doc.RoomDiffs[doc.Layout.OuterRoom.Key] = diff;
                    totalRoomNodes += diff.Nodes.Count;
                }
            }

            int totalWorldNodes = 0;
            foreach (var kv in SceneBaselineTracker.WorldBaselines)
            {
                var go = SceneCache.FindByPath(kv.Key);
                if (go == null) continue;
                var diff = ComputeDiff(go.transform, kv.Value, engineName: null, allowRootTransformDiff: true);
                if (diff != null && diff.Nodes.Count > 0)
                {
                    doc.WorldDiffs[kv.Key] = diff;
                    totalWorldNodes += diff.Nodes.Count;
                }
            }

            Logger.Msg($"[HierarchyDiff] Captured {totalRoomNodes} diffed room node(s) across {doc.RoomDiffs.Count} room(s) + {totalWorldNodes} world node(s) across {doc.WorldDiffs.Count} zone(s).");
        }

        public static void RestoreAllDiffs(QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            int appliedRooms = 0;
            foreach (var kv in doc.RoomDiffs)
            {
                if (!placedRoomsByKey.TryGetValue(kv.Key, out var go) || go == null) continue;
                ApplyDiff(go.transform, kv.Value);
                appliedRooms++;
            }

            int appliedWorlds = 0;
            // Apply parent world zones before deeper child zones so clean ZERO STAR child baselines
            // always settle last and parent activeSelf toggles precede descendant diffs.
            var sortedWorldDiffs = new List<KeyValuePair<string, HierarchyDiffSnapshot>>(doc.WorldDiffs);
            sortedWorldDiffs.Sort((a, b) => CountPathDepth(a.Key).CompareTo(CountPathDepth(b.Key)));
            for (int i = 0; i < sortedWorldDiffs.Count; i++)
            {
                var kv = sortedWorldDiffs[i];
                var go = SceneCache.FindByPath(kv.Key, useCache: false);
                if (go == null) continue;
                ApplyDiff(go.transform, kv.Value);
                appliedWorlds++;
            }

            // Fire any declarative postLoadEvents from JSON rules for placed rooms
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                var r = doc.Layout.Rooms[i];
                if (placedRoomsByKey.TryGetValue(r.Key, out var go) && go != null)
                    RuleLoader.RunPostLoadEvents(r.EngineName, go.transform);
            }
            if (doc.Layout.OuterRoom != null && placedRoomsByKey.TryGetValue(doc.Layout.OuterRoom.Key, out var ogo) && ogo != null)
                RuleLoader.RunPostLoadEvents(doc.Layout.OuterRoom.EngineName, ogo.transform);

            Logger.Msg($"[HierarchyDiff] Applied diffs to {appliedRooms} room(s) and {appliedWorlds} world zone(s).");
        }

        public static HierarchyDiffSnapshot ComputeDiff(
            Transform root,
            HierarchyBaseline baseline,
            string engineName,
            bool allowRootTransformDiff = false)
        {
            var result = new HierarchyDiffSnapshot { RootPath = SceneCache.GetCanonicalPath(root) };
            if (root == null) return result;

            var current = SceneBaselineTracker.CaptureBaseline(root, result.RootPath, engineName);
            foreach (var kv in current.Nodes)
            {
                string relPath = kv.Key;
                // Skip root transform position/rotation for Layer 1 drafted rooms (managed by LayoutManager),
                // but allow root transform/active diffs on world zones (e.g. /UNDERGROUND/Candle Room).
                bool skipTransform = string.IsNullOrEmpty(relPath) && !allowRootTransformDiff;
                NodeBaseline cur = kv.Value;

                NodeBaseline baseNode = null;
                if (baseline != null) baseline.Nodes.TryGetValue(relPath, out baseNode);

                // If we have no baseline (e.g. room existed before tracker ran), only capture interactive/FSM/inactive nodes
                if (baseNode == null)
                {
                    if (skipTransform) continue;
                    bool hasInterestingFsm = cur.Fsms != null && cur.Fsms.Count > 0;
                    if (!hasInterestingFsm && cur.ActiveSelf && cur.ArrayLists == null && cur.HashTables == null)
                        continue;

                    result.Nodes.Add(new NodeDiff
                    {
                        RelPath = relPath,
                        ActiveSelf = cur.ActiveSelf,
                        LocalPosition = new Vec3Dto(cur.LocalPosition),
                        LocalRotation = new QuatDto(cur.LocalRotation),
                        LocalScale = new Vec3Dto(cur.LocalScale),
                        ColliderEnabled = cur.ColliderEnabled != null ? new List<bool>(cur.ColliderEnabled) : null,
                        FsmDiffs = cur.Fsms,
                        ArrayListDiffs = cur.ArrayLists,
                        HashTableDiffs = cur.HashTables
                    });
                    continue;
                }

                var diff = DiffSingleNode(relPath, skipTransform, baseNode, cur);
                if (diff != null) result.Nodes.Add(diff);
            }

            // Capture tombstones for baseline nodes that were destroyed at runtime (e.g. PlayMaker DestroySelf
            // / DestroyObject on Entrance Hall's Allowance Envelope, one-shot tokens, breakable props, etc.).
            if (baseline != null)
            {
                foreach (var kv in baseline.Nodes)
                {
                    string relPath = kv.Key;
                    if (string.IsNullOrEmpty(relPath)) continue;
                    if (current.Nodes.ContainsKey(relPath)) continue;
                    if (ShouldSkipMissingNodeTombstone(relPath)) continue;
                    if (HasMissingAncestor(relPath, baseline.Nodes, current.Nodes)) continue;

                    result.Nodes.Add(new NodeDiff
                    {
                        RelPath = relPath,
                        ActiveSelf = false
                    });
                }
            }

            return result;
        }

        private static bool ShouldSkipMissingNodeTombstone(string relPath)
        {
            // Doors are managed authoritatively by LayoutManager DoorSnapshot; _CULLABLE / A&A Culling may reparent.
            if (relPath.Equals("_CULLABLE", StringComparison.Ordinal))
                return true;

            if (relPath.Contains("_DOORS/") || relPath.EndsWith("/_DOORS", StringComparison.Ordinal) ||
                relPath.Equals("_DOORS", StringComparison.Ordinal) ||
                relPath.Contains("_Doors/") || relPath.EndsWith("/_Doors", StringComparison.Ordinal) ||
                relPath.Contains("Y DOORS B/") || relPath.EndsWith("/Y DOORS B", StringComparison.Ordinal) ||
                relPath.Contains("GamePlay/DOORS/") || relPath.EndsWith("GamePlay/DOORS", StringComparison.Ordinal))
                return true;

            if (relPath.StartsWith("A&A Culling", StringComparison.Ordinal))
                return true;

            return false;
        }

        private static bool HasMissingAncestor(
            string relPath,
            Dictionary<string, NodeBaseline> baselineNodes,
            Dictionary<string, NodeBaseline> currentNodes)
        {
            int slash = relPath.LastIndexOf('/');
            while (slash > 0)
            {
                string parent = relPath.Substring(0, slash);
                if (baselineNodes.ContainsKey(parent) && !currentNodes.ContainsKey(parent))
                    return true;
                slash = parent.LastIndexOf('/');
            }
            return false;
        }

        public static void ApplyDiff(Transform root, HierarchyDiffSnapshot diff)
        {
            if (root == null || diff == null || diff.Nodes == null) return;

            for (int i = 0; i < diff.Nodes.Count; i++)
            {
                var nd = diff.Nodes[i];
                var target = ResolveIndexedChildPath(root, nd.RelPath);
                if (target == null) continue;

                var go = target.gameObject;
                if (nd.ActiveSelf.HasValue && go.activeSelf != nd.ActiveSelf.Value)
                    go.SetActive(nd.ActiveSelf.Value);

                if (nd.LocalPosition != null) target.localPosition = nd.LocalPosition.ToVector3();
                if (nd.LocalRotation != null) target.localRotation = nd.LocalRotation.ToQuaternion();
                if (nd.LocalScale != null) target.localScale = nd.LocalScale.ToVector3();

                if (nd.ColliderEnabled != null && nd.ColliderEnabled.Count > 0)
                {
                    var cols = go.GetComponents<Collider>();
                    for (int c = 0; c < cols.Length && c < nd.ColliderEnabled.Count; c++)
                    {
                        if (cols[c] != null && cols[c].enabled != nd.ColliderEnabled[c])
                            cols[c].enabled = nd.ColliderEnabled[c];
                    }
                }

                if (nd.AnimatorStateHash.HasValue)
                {
                    var anim = go.GetComponent<Animator>();
                    if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null && anim.layerCount > 0)
                    {
                        anim.Play(nd.AnimatorStateHash.Value, 0, nd.AnimatorNormalizedTime ?? 1f);
                        anim.Update(0f);
                    }
                }

                if (nd.FsmDiffs != null && nd.FsmDiffs.Count > 0)
                {
                    var fsms = go.GetComponents<PlayMakerFSM>();
                    for (int f = 0; f < nd.FsmDiffs.Count; f++)
                    {
                        var fSnap = nd.FsmDiffs[f];
                        PlayMakerFSM match = null;
                        for (int k = 0; k < fsms.Length; k++)
                        {
                            if (fsms[k] != null && string.Equals(fsms[k].FsmName, fSnap.FsmName, StringComparison.Ordinal))
                            {
                                match = fsms[k];
                                break;
                            }
                        }
                        if (match == null && f < fsms.Length) match = fsms[f];
                        if (match != null) FsmSnapshotter.RestoreFsm(match, fSnap, restoreActiveState: true);
                    }
                }

                if (nd.ArrayListDiffs != null || nd.HashTableDiffs != null)
                    FsmSnapshotter.RestoreProxies(go, nd.ArrayListDiffs, nd.HashTableDiffs);
            }
        }

        private static NodeDiff DiffSingleNode(string relPath, bool isRoot, NodeBaseline b, NodeBaseline c)
        {
            NodeDiff diff = null;

            if (!isRoot)
            {
                if (b.ActiveSelf != c.ActiveSelf)
                    (diff ??= new NodeDiff { RelPath = relPath }).ActiveSelf = c.ActiveSelf;

                if ((b.LocalPosition - c.LocalPosition).sqrMagnitude > PosEpsSq)
                    (diff ??= new NodeDiff { RelPath = relPath }).LocalPosition = new Vec3Dto(c.LocalPosition);

                if (Mathf.Abs(Quaternion.Dot(b.LocalRotation, c.LocalRotation)) < RotDotEps)
                    (diff ??= new NodeDiff { RelPath = relPath }).LocalRotation = new QuatDto(c.LocalRotation);

                if ((b.LocalScale - c.LocalScale).sqrMagnitude > ScaleEpsSq)
                    (diff ??= new NodeDiff { RelPath = relPath }).LocalScale = new Vec3Dto(c.LocalScale);
            }

            if (c.ColliderEnabled != null && (b.ColliderEnabled == null || !BoolArrayEquals(b.ColliderEnabled, c.ColliderEnabled)))
                (diff ??= new NodeDiff { RelPath = relPath }).ColliderEnabled = new List<bool>(c.ColliderEnabled);

            if (AnimatorDiffPolicy.ShouldEmitDiff(
                b.HasAnimator, b.AnimatorStateHash, b.AnimatorNormalizedTime,
                c.HasAnimator, c.AnimatorStateHash, c.AnimatorNormalizedTime, c.AnimatorLoop))
            {
                diff ??= new NodeDiff { RelPath = relPath };
                diff.AnimatorStateHash = c.AnimatorStateHash;
                diff.AnimatorNormalizedTime = c.AnimatorNormalizedTime;
            }

            if (c.Fsms != null && c.Fsms.Count > 0)
            {
                List<FsmComponentSnapshot> changedFsms = null;
                for (int i = 0; i < c.Fsms.Count; i++)
                {
                    var cf = c.Fsms[i];
                    var bf = (b.Fsms != null && i < b.Fsms.Count) ? b.Fsms[i] : null;
                    var fDiff = DiffFsm(bf, cf);
                    if (fDiff != null)
                    {
                        changedFsms ??= new List<FsmComponentSnapshot>();
                        changedFsms.Add(fDiff);
                    }
                }
                if (changedFsms != null)
                    (diff ??= new NodeDiff { RelPath = relPath }).FsmDiffs = changedFsms;
            }

            if (c.ArrayLists != null && !JsonEquals(b.ArrayLists, c.ArrayLists))
                (diff ??= new NodeDiff { RelPath = relPath }).ArrayListDiffs = c.ArrayLists;

            if (c.HashTables != null && !JsonEquals(b.HashTables, c.HashTables))
                (diff ??= new NodeDiff { RelPath = relPath }).HashTableDiffs = c.HashTables;

            return diff;
        }

        private static FsmComponentSnapshot DiffFsm(FsmComponentSnapshot b, FsmComponentSnapshot c)
        {
            if (b == null) return c;

            bool stateChanged = !string.Equals(b.ActiveState, c.ActiveState, StringComparison.Ordinal);
            bool enabledChanged = b.Enabled != c.Enabled;

            Dictionary<string, FsmVarDto> changedVars = null;
            foreach (var kv in c.Variables)
            {
                if (!b.Variables.TryGetValue(kv.Key, out var bv) || !VarEquals(bv, kv.Value))
                {
                    changedVars ??= new Dictionary<string, FsmVarDto>();
                    changedVars[kv.Key] = kv.Value;
                }
            }

            if (!stateChanged && !enabledChanged && changedVars == null) return null;

            return new FsmComponentSnapshot
            {
                FsmName = c.FsmName,
                Enabled = c.Enabled,
                ActiveState = c.ActiveState,
                Variables = changedVars ?? new Dictionary<string, FsmVarDto>()
            };
        }

        public static Transform ResolveIndexedChildPath(Transform root, string relPath)
        {
            if (root == null) return null;
            if (string.IsNullOrEmpty(relPath)) return root;

            string[] segs = relPath.Split('/');
            Transform cur = root;
            for (int s = 0; s < segs.Length; s++)
            {
                string raw = segs[s];
                string targetName = raw;
                int targetIndex = 0;

                int open = raw.LastIndexOf('[');
                if (open > 0 && raw.EndsWith("]"))
                {
                    if (int.TryParse(raw.Substring(open + 1, raw.Length - open - 2), out int parsed))
                    {
                        targetName = raw.Substring(0, open);
                        targetIndex = parsed;
                    }
                }

                Transform found = null;
                int seen = 0;
                int cc = cur.childCount;
                for (int i = 0; i < cc; i++)
                {
                    var ch = cur.GetChild(i);
                    if (ch != null && string.Equals(ch.name, targetName, StringComparison.Ordinal))
                    {
                        if (seen == targetIndex) { found = ch; break; }
                        seen++;
                    }
                }

                if (found == null) return null;
                cur = found;
            }
            return cur;
        }

        private static int CountPathDepth(string path)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            int depth = 0;
            for (int i = 0; i < path.Length; i++)
                if (path[i] == '/') depth++;
            return depth;
        }

        private static bool BoolArrayEquals(bool[] a, bool[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static bool VarEquals(FsmVarDto a, FsmVarDto b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.T != b.T) return false;

            return a.T switch
            {
                "bool" => a.B == b.B,
                "int" => a.I == b.I,
                "float" => Mathf.Abs((a.F ?? 0f) - (b.F ?? 0f)) < 1e-4f,
                "string" => string.Equals(a.S, b.S, StringComparison.Ordinal),
                "go" => string.Equals(a.S, b.S, StringComparison.Ordinal),
                "intArrayB64" or "floatArrayB64" => string.Equals(a.B64, b.B64, StringComparison.Ordinal),
                _ => JsonEquals(a, b)
            };
        }

        private static bool JsonEquals<T>(T a, T b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return string.Equals(
                JsonSerializer.Serialize(a, QuickSaveJson.Options),
                JsonSerializer.Serialize(b, QuickSaveJson.Options),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Pure, unit-testable policy for capturing and diffing Unity Animator layer-0 state
    /// (e.g. Garage Door L1 "Open Garage", animated safes, trunks, levers, and gates)
    /// without emitting noisy per-frame diffs on looping idle clips.
    /// </summary>
    public static class AnimatorDiffPolicy
    {
        public const float NonLoopTimeEpsilon = 0.05f;

        public static float NormalizeTime(float rawNormalizedTime, bool isLoop)
        {
            if (float.IsNaN(rawNormalizedTime) || float.IsInfinity(rawNormalizedTime))
                return 0f;
            if (isLoop)
            {
                float r = rawNormalizedTime % 1f;
                return r < 0f ? r + 1f : r;
            }
            if (rawNormalizedTime < 0f) return 0f;
            if (rawNormalizedTime > 1f) return 1f;
            return rawNormalizedTime;
        }

        public static bool ShouldEmitDiff(
            bool baselineHasAnimator,
            int baselineHash,
            float baselineNormTime,
            bool currentHasAnimator,
            int currentHash,
            float currentNormTime,
            bool currentIsLoop)
        {
            if (!currentHasAnimator || currentHash == 0)
                return false;
            if (!baselineHasAnimator)
                return true;
            if (currentHash != baselineHash)
                return true;
            if (!currentIsLoop && MathF.Abs(currentNormTime - baselineNormTime) > NonLoopTimeEpsilon)
                return true;
            return false;
        }
    }
}
