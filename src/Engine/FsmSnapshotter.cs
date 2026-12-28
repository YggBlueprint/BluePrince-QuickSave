using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppHutongGames.PlayMaker;
using Il2CppInterop.Runtime;
using MelonLoader;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Engine
{
    /// <summary>
    /// Generic, zero-foreach IL2CPP serializer/restorer for PlayMakerFSM components,
    /// PlayMakerArrayListProxy, and PlayMakerHashTableProxy, plus Safe Resting-State FSM restoration.
    /// </summary>
    public static class FsmSnapshotter
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private const int Base64ArrayThreshold = 64;

        // One-shot prefab caches for resolving non-scene sharedassets2 prefabs during QuickLoad.
        // Scored so root prefab assets always beat nested children (e.g. Guest Bedroom/.../Bedroom).
        private static Dictionary<string, (GameObject Go, int Score)> _prefabCache;
        private static Dictionary<string, (GameObject Go, int Score)> _roomPrefabCache;

        // Action type substrings considered one-shot side-effects (unsafe to re-run OnEnter during restore)
        private static readonly string[] SideEffectActionTokens =
        {
            "SendEvent", "BroadcastEvent", "IntAdd", "FloatAdd", "IntOperator", "FloatOperator",
            "PlaySound", "AudioPlay", "iTween", "Spawn", "CreateObject", "DestroyObject",
            "ActivateGameObject", "SetProperty", "CallMethod", "SendMessage", "SaveAll", "LoadAll",
            "LoadScene", "ArrayListAdd", "ArrayListRemove", "ArrayListClear", "HashTableSet",
            "HashTableRemove", "SetFsmInt", "SetFsmFloat", "SetFsmBool", "SetFsmString",
            "EnableFSM", "SetScale", "ScaleTo", "MoveTo", "RotateBy", "RotateTo"
        };

        // Action types known to be safe passive/listening actions on resting states
        private static readonly string[] SafePassiveActionTokens =
        {
            "MousePickEvent", "GetKeyDown", "GetKeyUp", "GetKey", "GetButtonDown", "GetButtonUp",
            "GetMouseButtonDown", "TriggerEvent", "CollisionEvent", "Wait", "NextFrameEvent",
            "BoolTest", "IntCompare", "FloatCompare", "StringCompare"
        };

        public static void ClearPrefabCache()
        {
            _prefabCache = null;
            _roomPrefabCache = null;
        }

        private static void EnsurePrefabCaches()
        {
            if (_prefabCache != null && _roomPrefabCache != null) return;

            _prefabCache = new Dictionary<string, (GameObject, int)>(StringComparer.Ordinal);
            _roomPrefabCache = new Dictionary<string, (GameObject, int)>(StringComparer.Ordinal);

            var all = Resources.FindObjectsOfTypeAll<GameObject>();
            for (int i = 0; i < all.Length; i++)
            {
                var go = all[i];
                if (go == null) continue;
                if (go.scene.IsValid()) continue;

                string name = go.name;
                if (string.IsNullOrEmpty(name)) continue;

                Transform tf = go.transform;
                bool isRoot = tf.parent == null;
                int childCount = tf.childCount;
                // Only inspect Room component on root prefab assets (~few hundred objects) to keep cache build sub-ms.
                bool hasRoom = isRoot && go.GetComponent<Room>() != null;

                int genericScore = PrefabResolutionPolicy.ScoreGenericPrefabCandidate(
                    isAsset: true, isRoot: isRoot, hasRoomComponent: hasRoom, childCount: childCount);
                if (genericScore >= 0 && (!_prefabCache.TryGetValue(name, out var prevGen) || genericScore > prevGen.Score))
                    _prefabCache[name] = (go, genericScore);

                int roomScore = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                    isAsset: true, isRoot: isRoot, hasRoomComponent: hasRoom, childCount: childCount, isActiveInScene: false);
                if (roomScore >= 0 && (!_roomPrefabCache.TryGetValue(name, out var prevRoom) || roomScore > prevRoom.Score))
                    _roomPrefabCache[name] = (go, roomScore);
            }
        }

        public static GameObject ResolvePrefabByName(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return null;
            EnsurePrefabCaches();

            if (_prefabCache.TryGetValue(prefabName, out var found) && found.Go != null)
                return found.Go;
            return null;
        }

        /// <summary>
        /// Resolves a Room prefab strictly preferring root prefab assets with a <see cref="Room"/> component,
        /// never returning nested child objects inside unrelated room prefabs (such as
        /// "Guest Bedroom/_GAMEPLAY/Guess Bedroom Effects/Bedroom").
        /// </summary>
        public static GameObject ResolveRoomPrefabByName(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return null;
            EnsurePrefabCaches();

            if (_roomPrefabCache.TryGetValue(prefabName, out var found) && found.Go != null)
                return found.Go;

            // Fallback for custom mod room templates kept inactive in-scene under a template holder
            var all = Resources.FindObjectsOfTypeAll<GameObject>();
            GameObject best = null;
            int bestScore = -1;
            for (int i = 0; i < all.Length; i++)
            {
                var go = all[i];
                if (go == null || !go.scene.IsValid() || go.activeInHierarchy) continue;
                if (!string.Equals(go.name, prefabName, StringComparison.OrdinalIgnoreCase)) continue;
                int childCount = go.transform.childCount;
                if (childCount == 0) continue;
                bool hasRoom = go.GetComponent<Room>() != null;
                int score = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                    isAsset: false, isRoot: go.transform.parent == null, hasRoomComponent: hasRoom,
                    childCount: childCount, isActiveInScene: false);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = go;
                }
            }

            if (best != null)
                _roomPrefabCache[prefabName] = (best, bestScore);
            return best;
        }

        public static bool IsValidRoomPrefab(GameObject go)
        {
            if (go == null) return false;
            bool isAsset = !go.scene.IsValid();
            bool isRoot = go.transform.parent == null;
            int childCount = go.transform.childCount;
            bool hasRoom = (isRoot || !isAsset) && go.GetComponent<Room>() != null;
            bool isActiveInScene = go.scene.IsValid() && go.activeInHierarchy;
            return PrefabResolutionPolicy.ScoreRoomPrefabCandidate(isAsset, isRoot, hasRoom, childCount, isActiveInScene) >= 0;
        }

        public static FsmObjectSnapshot CaptureGameObject(GameObject go, bool captureActiveSelf = true)
        {
            if (go == null) return null;
            var snap = new FsmObjectSnapshot
            {
                Path = SceneCache.GetCanonicalPath(go.transform),
                ActiveSelf = captureActiveSelf ? go.activeSelf : (bool?)null
            };

            var fsms = go.GetComponents<PlayMakerFSM>();
            if (fsms != null)
            {
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fSnap = CaptureFsm(fsms[i]);
                    if (fSnap != null) snap.Fsms.Add(fSnap);
                }
            }

            CaptureProxies(go, snap.ArrayLists, snap.HashTables);
            return snap;
        }

        public static void RestoreGameObject(GameObject go, FsmObjectSnapshot snap, bool restoreActiveState = false, bool restoreFsmActiveState = false)
        {
            if (go == null || snap == null) return;
            if (restoreActiveState && snap.ActiveSelf.HasValue && go.activeSelf != snap.ActiveSelf.Value)
                go.SetActive(snap.ActiveSelf.Value);

            if (snap.Fsms != null && snap.Fsms.Count > 0)
            {
                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < snap.Fsms.Count; i++)
                {
                    var fSnap = snap.Fsms[i];
                    var target = FindMatchingFsm(fsms, fSnap.FsmName, i);
                    if (target != null)
                        RestoreFsm(target, fSnap, restoreFsmActiveState);
                }
            }

            RestoreProxies(go, snap.ArrayLists, snap.HashTables);
        }

        public static FsmComponentSnapshot CaptureFsm(PlayMakerFSM fsm)
        {
            if (fsm == null || fsm.Fsm == null) return null;

            var snap = new FsmComponentSnapshot
            {
                FsmName = fsm.FsmName ?? "FSM",
                Enabled = fsm.enabled,
                ActiveState = fsm.ActiveStateName ?? string.Empty
            };

            var vars = fsm.FsmVariables;
            if (vars == null) return snap;

            var bools = vars.BoolVariables;
            if (bools != null)
                for (int i = 0; i < bools.Length; i++)
                    if (bools[i] != null && !string.IsNullOrEmpty(bools[i].Name))
                        snap.Variables[bools[i].Name] = new FsmVarDto { T = "bool", B = bools[i].Value };

            var ints = vars.IntVariables;
            if (ints != null)
                for (int i = 0; i < ints.Length; i++)
                    if (ints[i] != null && !string.IsNullOrEmpty(ints[i].Name))
                        snap.Variables[ints[i].Name] = new FsmVarDto { T = "int", I = ints[i].Value };

            var floats = vars.FloatVariables;
            if (floats != null)
                for (int i = 0; i < floats.Length; i++)
                    if (floats[i] != null && !string.IsNullOrEmpty(floats[i].Name))
                        snap.Variables[floats[i].Name] = new FsmVarDto { T = "float", F = float.IsNaN(floats[i].Value) || float.IsInfinity(floats[i].Value) ? 0f : floats[i].Value };

            var strings = vars.StringVariables;
            if (strings != null)
                for (int i = 0; i < strings.Length; i++)
                    if (strings[i] != null && !string.IsNullOrEmpty(strings[i].Name))
                        snap.Variables[strings[i].Name] = new FsmVarDto { T = "string", S = strings[i].Value ?? string.Empty };

            var vec2s = vars.Vector2Variables;
            if (vec2s != null)
                for (int i = 0; i < vec2s.Length; i++)
                    if (vec2s[i] != null && !string.IsNullOrEmpty(vec2s[i].Name))
                    {
                        var v = vec2s[i].Value;
                        snap.Variables[vec2s[i].Name] = new FsmVarDto { T = "vec2", V = new[] { v.x, v.y } };
                    }

            var vec3s = vars.Vector3Variables;
            if (vec3s != null)
                for (int i = 0; i < vec3s.Length; i++)
                    if (vec3s[i] != null && !string.IsNullOrEmpty(vec3s[i].Name))
                    {
                        var v = vec3s[i].Value;
                        snap.Variables[vec3s[i].Name] = new FsmVarDto { T = "vec3", V = new[] { v.x, v.y, v.z } };
                    }

            var quats = vars.QuaternionVariables;
            if (quats != null)
                for (int i = 0; i < quats.Length; i++)
                    if (quats[i] != null && !string.IsNullOrEmpty(quats[i].Name))
                    {
                        var q = quats[i].Value;
                        snap.Variables[quats[i].Name] = new FsmVarDto { T = "quat", V = new[] { q.x, q.y, q.z, q.w } };
                    }

            var colors = vars.ColorVariables;
            if (colors != null)
                for (int i = 0; i < colors.Length; i++)
                    if (colors[i] != null && !string.IsNullOrEmpty(colors[i].Name))
                    {
                        var c = colors[i].Value;
                        snap.Variables[colors[i].Name] = new FsmVarDto { T = "color", V = new[] { c.r, c.g, c.b, c.a } };
                    }

            var gos = vars.GameObjectVariables;
            if (gos != null)
                for (int i = 0; i < gos.Length; i++)
                    if (gos[i] != null && !string.IsNullOrEmpty(gos[i].Name))
                        snap.Variables[gos[i].Name] = EncodeGameObject(gos[i].Value);

            var arrs = vars.ArrayVariables;
            if (arrs != null)
                for (int i = 0; i < arrs.Length; i++)
                    if (arrs[i] != null && !string.IsNullOrEmpty(arrs[i].Name))
                    {
                        var encoded = EncodeFsmArray(arrs[i]);
                        if (encoded != null)
                            snap.Variables[arrs[i].Name] = encoded;
                    }

            return snap;
        }

        public static void RestoreFsm(PlayMakerFSM fsm, FsmComponentSnapshot snap, bool restoreActiveState)
        {
            if (fsm == null || fsm.Fsm == null || snap == null) return;
            var vars = fsm.FsmVariables;

            if (vars != null && snap.Variables != null)
            {
                foreach (var kv in snap.Variables)
                {
                    string name = kv.Key;
                    var dto = kv.Value;
                    if (dto == null) continue;

                    try
                    {
                        switch (dto.T)
                        {
                            case "bool":
                                var bv = vars.FindFsmBool(name);
                                if (bv != null && dto.B.HasValue) bv.Value = dto.B.Value;
                                break;
                            case "int":
                                var iv = vars.FindFsmInt(name);
                                if (iv != null && dto.I.HasValue) iv.Value = dto.I.Value;
                                break;
                            case "float":
                                var fv = vars.FindFsmFloat(name);
                                if (fv != null && dto.F.HasValue) fv.Value = dto.F.Value;
                                break;
                            case "string":
                                var sv = vars.FindFsmString(name);
                                if (sv != null) sv.Value = dto.S ?? string.Empty;
                                break;
                            case "vec2":
                                var v2 = vars.FindFsmVector2(name);
                                if (v2 != null && dto.V != null && dto.V.Length >= 2)
                                    v2.Value = new Vector2(dto.V[0], dto.V[1]);
                                break;
                            case "vec3":
                                var v3 = vars.FindFsmVector3(name);
                                if (v3 != null && dto.V != null && dto.V.Length >= 3)
                                    v3.Value = new Vector3(dto.V[0], dto.V[1], dto.V[2]);
                                break;
                            case "quat":
                                var qv = vars.FindFsmQuaternion(name);
                                if (qv != null && dto.V != null && dto.V.Length >= 4)
                                    qv.Value = new Quaternion(dto.V[0], dto.V[1], dto.V[2], dto.V[3]);
                                break;
                            case "color":
                                var cv = vars.FindFsmColor(name);
                                if (cv != null && dto.V != null && dto.V.Length >= 4)
                                    cv.Value = new Color(dto.V[0], dto.V[1], dto.V[2], dto.V[3]);
                                break;
                            case "go":
                                var gov = vars.FindFsmGameObject(name);
                                if (gov != null) gov.Value = DecodeGameObject(dto);
                                break;
                            case "array":
                            case "intArrayB64":
                            case "floatArrayB64":
                                var av = vars.FindFsmArray(name);
                                if (av != null) DecodeFsmArray(av, dto);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"[FsmSnapshotter] Restore var '{name}' on '{fsm.gameObject.name}/{fsm.FsmName}' failed: {ex.Message}");
                    }
                }
            }

            if (fsm.enabled != snap.Enabled)
                fsm.enabled = snap.Enabled;

            if (restoreActiveState && !string.IsNullOrEmpty(snap.ActiveState))
                RestoreFsmStateSafe(fsm, snap.ActiveState);
        }

        /// <summary>
        /// Restores a PlayMakerFSM to <paramref name="targetStateName"/> without accidentally re-triggering
        /// one-shot side-effect actions (sounds, gem awards, iTweens, spawns).
        /// </summary>
        public static void RestoreFsmStateSafe(PlayMakerFSM fsm, string targetStateName, bool forceEnter = false)
        {
            if (fsm == null || fsm.Fsm == null || string.IsNullOrEmpty(targetStateName)) return;
            if (string.Equals(fsm.ActiveStateName, targetStateName, StringComparison.Ordinal)) return;

            var targetState = fsm.Fsm.GetState(targetStateName);
            if (targetState == null) return;

            try
            {
                // PlayMaker lazy-loads state.Actions from actionData on first visit; force-load before inspecting!
                try { targetState.LoadActions(); } catch { }

                // If the saved state is a terminal one-shot state (no outgoing transitions, no global transitions,
                // side-effect actions like SendEvent/PmtDeSpawn/PlaySound, no passive listeners — e.g. WIND-UP KEY 'Click 3'),
                // NEVER re-enter it (PlayMaker defers OnEnter past finally). Disable the spent FSM instead.
                if (!forceEnter && IsTerminalOneShotState(fsm, targetState))
                {
                    fsm.enabled = false;
                    return;
                }

                if (forceEnter || IsSafeRestingState(targetState))
                {
                    fsm.Fsm.SetState(targetStateName);
                }
                else
                {
                    // Silent switch: disable one-shot actions temporarily while entering so only passive/everyFrame listeners arm
                    var actions = targetState.Actions;
                    bool[] prevEnabled = null;
                    if (actions != null && actions.Length > 0)
                    {
                        prevEnabled = new bool[actions.Length];
                        for (int i = 0; i < actions.Length; i++)
                        {
                            var a = actions[i];
                            if (a == null) continue;
                            prevEnabled[i] = a.Enabled;
                            if (IsSideEffectAction(a))
                                a.Enabled = false;
                        }
                    }

                    try
                    {
                        fsm.Fsm.SetState(targetStateName);
                    }
                    finally
                    {
                        if (actions != null && prevEnabled != null)
                        {
                            for (int i = 0; i < actions.Length; i++)
                            {
                                if (actions[i] != null) actions[i].Enabled = prevEnabled[i];
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[FsmSnapshotter] RestoreFsmStateSafe('{fsm.gameObject.name}', '{targetStateName}') failed: {ex.Message}");
            }
        }

        public static bool IsSafeRestingState(FsmState state)
        {
            if (state == null) return false;
            try { state.LoadActions(); } catch { }
            var actions = state.Actions;
            if (actions == null || actions.Length == 0) return true;

            for (int i = 0; i < actions.Length; i++)
            {
                var a = actions[i];
                if (a == null || !a.Enabled) continue;
                if (IsSideEffectAction(a)) return false;
            }
            return true;
        }

        private static bool IsTerminalOneShotState(PlayMakerFSM fsm, FsmState state)
        {
            if (fsm == null || fsm.Fsm == null || state == null) return false;
            var globalTrans = fsm.Fsm.GlobalTransitions;
            if (globalTrans != null && globalTrans.Length > 0) return false;
            var transitions = state.Transitions;
            if (transitions != null && transitions.Length > 0) return false;

            var actions = state.Actions;
            if (actions == null || actions.Length == 0) return false;

            bool hasSideEffect = false;
            for (int i = 0; i < actions.Length; i++)
            {
                var a = actions[i];
                if (a == null || !a.Enabled) continue;
                string typeName = a.GetIl2CppType()?.Name ?? string.Empty;
                for (int p = 0; p < SafePassiveActionTokens.Length; p++)
                {
                    if (typeName.IndexOf(SafePassiveActionTokens[p], StringComparison.OrdinalIgnoreCase) >= 0)
                        return false;
                }
                if (IsSideEffectAction(a)) hasSideEffect = true;
            }
            return hasSideEffect;
        }

        private static bool IsSideEffectAction(FsmStateAction action)
        {
            if (action == null) return false;
            string typeName = action.GetIl2CppType()?.Name ?? string.Empty;
            for (int i = 0; i < SafePassiveActionTokens.Length; i++)
            {
                if (typeName.IndexOf(SafePassiveActionTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
            for (int i = 0; i < SideEffectActionTokens.Length; i++)
            {
                if (typeName.IndexOf(SideEffectActionTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        // ---- Proxy Capture & Restore ----

        public static void CaptureProxies(GameObject go, List<ArrayListProxySnapshot> outArrays, List<HashTableProxySnapshot> outHashes)
        {
            if (go == null) return;

            var arrayProxies = go.GetComponents<PlayMakerArrayListProxy>();
            if (arrayProxies != null)
            {
                for (int i = 0; i < arrayProxies.Length; i++)
                {
                    var p = arrayProxies[i];
                    if (p == null || p.arrayList == null) continue;
                    // Skip static Unity asset lookup tables (e.g. /Global Manager 'Cursors' holding Texture2D assets)
                    // so we never flatten Texture2D/Material/AudioClip references into strings!
                    if (ContainsNonGameObjectUnityAsset(p.arrayList)) continue;

                    var aSnap = new ArrayListProxySnapshot { ReferenceName = p.referenceName ?? string.Empty };
                    var list = p.arrayList;
                    for (int j = 0; j < list.Count; j++)
                        aSnap.Items.Add(EncodeIl2CppObject(list[j]));
                    outArrays.Add(aSnap);
                }
            }

            var hashProxies = go.GetComponents<PlayMakerHashTableProxy>();
            if (hashProxies != null)
            {
                for (int i = 0; i < hashProxies.Length; i++)
                {
                    var p = hashProxies[i];
                    if (p == null || p.hashTable == null) continue;
                    if (ContainsNonGameObjectUnityAsset(p.hashTable)) continue;

                    var hSnap = new HashTableProxySnapshot { ReferenceName = p.referenceName ?? string.Empty };
                    var ht = p.hashTable;
                    var en = ht.GetEnumerator();
                    var ien = en?.TryCast<Il2CppSystem.Collections.IEnumerator>();
                    if (en != null && ien != null)
                    {
                        while (ien.MoveNext())
                        {
                            var k = en.Key;
                            if (k == null) continue;
                            string ks = k.ToString();
                            if (!string.IsNullOrEmpty(ks))
                                hSnap.Entries[ks] = EncodeIl2CppObject(en.Value);
                        }
                    }
                    outHashes.Add(hSnap);
                }
            }
        }

        public static void RestoreProxies(GameObject go, List<ArrayListProxySnapshot> arraySnaps, List<HashTableProxySnapshot> hashSnaps)
        {
            if (go == null) return;

            if (arraySnaps != null && arraySnaps.Count > 0)
            {
                var proxies = go.GetComponents<PlayMakerArrayListProxy>();
                for (int i = 0; i < arraySnaps.Count; i++)
                {
                    var snap = arraySnaps[i];
                    var proxy = FindMatchingArrayProxy(proxies, snap.ReferenceName, i);
                    if (proxy == null || proxy.arrayList == null) continue;

                    // Never overwrite live Unity asset arrays (like /Global Manager 'Cursors' Texture2D table),
                    // including when loading older quicksave files that captured stringified '(UnityEngine.*)' items!
                    if (ContainsNonGameObjectUnityAsset(proxy.arrayList) || SnapshotHasStringifiedUnityAssets(snap.Items))
                        continue;

                    var list = proxy.arrayList;
                    list.Clear();
                    for (int j = 0; j < snap.Items.Count; j++)
                    {
                        var obj = DecodeIl2CppObject(snap.Items[j]);
                        if (obj != null) list.Add(obj);
                    }
                }
            }

            if (hashSnaps != null && hashSnaps.Count > 0)
            {
                var proxies = go.GetComponents<PlayMakerHashTableProxy>();
                for (int i = 0; i < hashSnaps.Count; i++)
                {
                    var snap = hashSnaps[i];
                    var proxy = FindMatchingHashProxy(proxies, snap.ReferenceName, i);
                    if (proxy == null || proxy.hashTable == null) continue;

                    if (ContainsNonGameObjectUnityAsset(proxy.hashTable) || SnapshotHasStringifiedUnityAssets(snap.Entries.Values))
                        continue;

                    var ht = proxy.hashTable;
                    ht.Clear();
                    foreach (var kv in snap.Entries)
                    {
                        var val = DecodeIl2CppObject(kv.Value);
                        if (val != null) ht[(Il2CppSystem.String)kv.Key] = val;
                    }
                }
            }
        }

        private static bool IsNonGameObjectUnityAsset(Il2CppSystem.Object item)
        {
            if (item == null) return false;
            return item.TryCast<UnityEngine.Object>() != null && item.TryCast<GameObject>() == null;
        }

        private static bool ContainsNonGameObjectUnityAsset(Il2CppSystem.Collections.ArrayList list)
        {
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (IsNonGameObjectUnityAsset(list[i])) return true;
            }
            return false;
        }

        private static bool ContainsNonGameObjectUnityAsset(Il2CppSystem.Collections.Hashtable ht)
        {
            if (ht == null) return false;
            var en = ht.GetEnumerator();
            var ien = en?.TryCast<Il2CppSystem.Collections.IEnumerator>();
            if (en == null || ien == null) return false;
            while (ien.MoveNext())
            {
                if (IsNonGameObjectUnityAsset(en.Value)) return true;
            }
            return false;
        }

        private static bool SnapshotHasStringifiedUnityAssets(IEnumerable<FsmVarDto> items)
        {
            if (items == null) return false;
            foreach (var it in items)
            {
                if (it != null && it.T == "string" && !string.IsNullOrEmpty(it.S) &&
                    it.S.IndexOf("(UnityEngine.", StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        // ---- Encoding / Decoding Helpers ----

        public static FsmVarDto EncodeGameObject(GameObject go)
        {
            if (go == null) return new FsmVarDto { T = "go", S = null };
            if (go.scene.IsValid())
                return new FsmVarDto { T = "go", S = SceneCache.GetCanonicalPath(go.transform) };
            if (go.transform.parent == null)
                return new FsmVarDto { T = "go", S = "prefab::" + go.name };
            return new FsmVarDto { T = "go", S = "prefab::" + SceneCache.GetCanonicalPath(go.transform).TrimStart('/') };
        }

        public static GameObject DecodeGameObject(FsmVarDto dto)
        {
            if (dto == null || string.IsNullOrEmpty(dto.S)) return null;
            if (dto.S.StartsWith("prefab::", StringComparison.Ordinal))
            {
                string spec = dto.S.Substring(8);
                if (PrefabResolutionPolicy.TrySplitPrefabPath(spec, out string rootName, out string relPath))
                {
                    var rootGo = ResolvePrefabByName(rootName);
                    return rootGo != null ? rootGo.transform.Find(relPath)?.gameObject : null;
                }
                return ResolvePrefabByName(spec);
            }

            var direct = SceneCache.FindByPath(dto.S, useCache: false);
            if (direct != null) return direct;

            // Cross-room fallback: live rooms are named '<Room>(Clone)001', while QuickLoaded rooms may drop '(Clone)NNN'
            const string poolPrefix = "/__SYSTEM/Room Spawn Pools/";
            if (dto.S.StartsWith(poolPrefix, StringComparison.Ordinal))
            {
                string rest = dto.S.Substring(poolPrefix.Length);
                int slash = rest.IndexOf('/');
                string roomSeg = slash >= 0 ? rest.Substring(0, slash) : rest;
                string tail = slash >= 0 ? rest.Substring(slash) : string.Empty;
                string cleanRoom = DraftVariantTracker.StripCloneSuffix(roomSeg);
                if (!string.Equals(cleanRoom, roomSeg, StringComparison.Ordinal))
                {
                    var stripped = SceneCache.FindByPath(poolPrefix + cleanRoom + tail, useCache: false);
                    if (stripped != null) return stripped;
                }

                // Also search active children of Room Spawn Pools with matching clean name
                var poolGo = SceneCache.RoomSpawnPoolsGo;
                if (poolGo != null)
                {
                    int childCount = poolGo.transform.childCount;
                    for (int i = 0; i < childCount; i++)
                    {
                        var c = poolGo.transform.GetChild(i);
                        if (c == null || !c.gameObject.activeInHierarchy) continue;
                        if (string.Equals(DraftVariantTracker.StripCloneSuffix(c.name), cleanRoom, StringComparison.OrdinalIgnoreCase))
                        {
                            if (string.IsNullOrEmpty(tail)) return c.gameObject;
                            var target = c.Find(tail.Substring(1));
                            if (target != null) return target.gameObject;
                        }
                    }
                }
            }

            return null;
        }

        private static FsmVarDto EncodeFsmArray(FsmArray arr)
        {
            var elemType = arr.ElementType;
            // Skip static Unity asset arrays (Texture/Material/Sprite/AudioClip/non-GameObject Object)
            // so we never flatten UnityEngine assets into strings and corrupt live lookup arrays!
            if (elemType == VariableType.Texture || elemType == VariableType.Material)
                return null;

            int len = arr.Length;
            if (elemType == VariableType.Object || elemType == VariableType.Unknown)
            {
                for (int i = 0; i < len; i++)
                    if (IsNonGameObjectUnityAsset(arr.Get(i))) return null;
            }

            // Compact Base64 path for large int/float arrays (e.g. Global Persitent Manager.DATA[16384])
            if (len >= Base64ArrayThreshold && elemType == VariableType.Int)
            {
                var bytes = new byte[len * 4];
                for (int i = 0; i < len; i++)
                {
                    int val = 0;
                    var raw = arr.Get(i);
                    if (raw != null)
                    {
                        try { val = raw.Unbox<int>(); } catch { }
                    }
                    Buffer.BlockCopy(BitConverter.GetBytes(val), 0, bytes, i * 4, 4);
                }
                return new FsmVarDto { T = "intArrayB64", ElemType = "Int", B64 = Convert.ToBase64String(bytes) };
            }

            if (len >= Base64ArrayThreshold && elemType == VariableType.Float)
            {
                var bytes = new byte[len * 4];
                for (int i = 0; i < len; i++)
                {
                    float val = 0f;
                    var raw = arr.Get(i);
                    if (raw != null)
                    {
                        try { val = raw.Unbox<float>(); } catch { }
                    }
                    Buffer.BlockCopy(BitConverter.GetBytes(val), 0, bytes, i * 4, 4);
                }
                return new FsmVarDto { T = "floatArrayB64", ElemType = "Float", B64 = Convert.ToBase64String(bytes) };
            }

            var dto = new FsmVarDto
            {
                T = "array",
                ElemType = elemType.ToString(),
                Arr = new List<FsmVarDto>(len)
            };

            for (int i = 0; i < len; i++)
                dto.Arr.Add(EncodeIl2CppObject(arr.Get(i)));

            return dto;
        }

        private static unsafe Il2CppSystem.Object BoxInt(int val)
            => new Il2CppSystem.Object(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<int>.NativeClassPtr, (IntPtr)(&val)));

        private static unsafe Il2CppSystem.Object BoxFloat(float val)
            => new Il2CppSystem.Object(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<float>.NativeClassPtr, (IntPtr)(&val)));

        private static unsafe Il2CppSystem.Object BoxBool(bool val)
            => new Il2CppSystem.Object(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<bool>.NativeClassPtr, (IntPtr)(&val)));

        private static void DecodeFsmArray(FsmArray arr, FsmVarDto dto)
        {
            if (dto.T == "intArrayB64" && !string.IsNullOrEmpty(dto.B64))
            {
                byte[] bytes = Convert.FromBase64String(dto.B64);
                int count = bytes.Length / 4;
                arr.Resize(count);
                for (int i = 0; i < count; i++)
                {
                    int val = BitConverter.ToInt32(bytes, i * 4);
                    arr.Set(i, BoxInt(val));
                }
                arr.SaveChanges();
                return;
            }

            if (dto.T == "floatArrayB64" && !string.IsNullOrEmpty(dto.B64))
            {
                byte[] bytes = Convert.FromBase64String(dto.B64);
                int count = bytes.Length / 4;
                arr.Resize(count);
                for (int i = 0; i < count; i++)
                {
                    float val = BitConverter.ToSingle(bytes, i * 4);
                    arr.Set(i, BoxFloat(val));
                }
                arr.SaveChanges();
                return;
            }

            if (dto.Arr == null) return;
            // Never overwrite live Unity asset FsmArrays or apply legacy stringified '(UnityEngine.*)' items
            if (arr.ElementType == VariableType.Texture || arr.ElementType == VariableType.Material)
                return;
            if (SnapshotHasStringifiedUnityAssets(dto.Arr))
                return;
            for (int i = 0; i < arr.Length; i++)
                if (IsNonGameObjectUnityAsset(arr.Get(i))) return;

            arr.Resize(dto.Arr.Count);
            for (int i = 0; i < dto.Arr.Count; i++)
            {
                var obj = DecodeIl2CppObject(dto.Arr[i]);
                arr.Set(i, obj);
            }
            arr.SaveChanges();
        }

        public static FsmVarDto EncodeIl2CppObject(Il2CppSystem.Object obj)
        {
            if (obj == null) return new FsmVarDto { T = "null" };

            string tName = obj.GetIl2CppType()?.Name ?? string.Empty;
            if (tName == "String")
            {
                string s = IL2CPP.Il2CppStringToManaged(obj.Pointer) ?? obj.ToString() ?? string.Empty;
                return new FsmVarDto { T = "string", S = s };
            }

            if (tName == "GameObject")
            {
                var go = obj.TryCast<GameObject>();
                if (go != null) return EncodeGameObject(go);
            }

            try
            {
                if (tName == "Int32") return new FsmVarDto { T = "int", I = obj.Unbox<int>() };
                if (tName == "Boolean") return new FsmVarDto { T = "bool", B = obj.Unbox<bool>() };
                if (tName == "Single") return new FsmVarDto { T = "float", F = obj.Unbox<float>() };
                if (tName == "Vector3")
                {
                    var v = obj.Unbox<Vector3>();
                    return new FsmVarDto { T = "vec3", V = new[] { v.x, v.y, v.z } };
                }
                if (tName == "Vector2")
                {
                    var v = obj.Unbox<Vector2>();
                    return new FsmVarDto { T = "vec2", V = new[] { v.x, v.y } };
                }
            }
            catch { }

            var goFallback = obj.TryCast<GameObject>();
            if (goFallback != null) return EncodeGameObject(goFallback);

            return new FsmVarDto { T = "string", S = obj.ToString() };
        }

        public static Il2CppSystem.Object DecodeIl2CppObject(FsmVarDto dto)
        {
            if (dto == null || dto.T == "null") return null;
            switch (dto.T)
            {
                case "bool":
                    return BoxBool(dto.B ?? false);
                case "int":
                    return BoxInt(dto.I ?? 0);
                case "float":
                    return BoxFloat(dto.F ?? 0f);
                case "string":
                    return (Il2CppSystem.String)(dto.S ?? string.Empty);
                case "go":
                    return DecodeGameObject(dto);
                case "vec3":
                    if (dto.V != null && dto.V.Length >= 3)
                        return new Vector3(dto.V[0], dto.V[1], dto.V[2]).BoxIl2CppObject();
                    return null;
                case "vec2":
                    if (dto.V != null && dto.V.Length >= 2)
                        return new Vector2(dto.V[0], dto.V[1]).BoxIl2CppObject();
                    return null;
                default:
                    return null;
            }
        }

        private static PlayMakerFSM FindMatchingFsm(PlayMakerFSM[] fsms, string fsmName, int fallbackIndex)
        {
            if (fsms == null || fsms.Length == 0) return null;
            for (int i = 0; i < fsms.Length; i++)
            {
                if (fsms[i] != null && string.Equals(fsms[i].FsmName, fsmName, StringComparison.Ordinal))
                    return fsms[i];
            }
            return fallbackIndex < fsms.Length ? fsms[fallbackIndex] : null;
        }

        private static PlayMakerArrayListProxy FindMatchingArrayProxy(PlayMakerArrayListProxy[] proxies, string refName, int fallbackIndex)
        {
            if (proxies == null || proxies.Length == 0) return null;
            for (int i = 0; i < proxies.Length; i++)
            {
                if (proxies[i] != null && string.Equals(proxies[i].referenceName ?? string.Empty, refName ?? string.Empty, StringComparison.Ordinal))
                    return proxies[i];
            }
            return fallbackIndex < proxies.Length ? proxies[fallbackIndex] : null;
        }

        private static PlayMakerHashTableProxy FindMatchingHashProxy(PlayMakerHashTableProxy[] proxies, string refName, int fallbackIndex)
        {
            if (proxies == null || proxies.Length == 0) return null;
            for (int i = 0; i < proxies.Length; i++)
            {
                if (proxies[i] != null && string.Equals(proxies[i].referenceName ?? string.Empty, refName ?? string.Empty, StringComparison.Ordinal))
                    return proxies[i];
            }
            return fallbackIndex < proxies.Length ? proxies[fallbackIndex] : null;
        }
    }

    /// <summary>
    /// Pure, unit-testable selection &amp; path-encoding policy for Unity prefab assets.
    /// Prevents nested child GameObjects inside unrelated prefabs (e.g.
    /// "Guest Bedroom/_GAMEPLAY/Guess Bedroom Effects/Bedroom") from shadowing root
    /// room/item prefabs during QuickLoad resolution.
    /// </summary>
    public static class PrefabResolutionPolicy
    {
        public static int ScoreGenericPrefabCandidate(bool isAsset, bool isRoot, bool hasRoomComponent, int childCount)
        {
            if (!isAsset) return -1;
            int score = isRoot ? 1000 : 100;
            if (hasRoomComponent) score += 200;
            if (childCount > 0) score += 50;
            return score;
        }

        public static int ScoreRoomPrefabCandidate(bool isAsset, bool isRoot, bool hasRoomComponent, int childCount, bool isActiveInScene)
        {
            // Never match nested children inside another prefab asset (e.g. Guess Bedroom Effects/Bedroom)
            if (isAsset && !isRoot) return -1;

            if (isAsset && isRoot)
            {
                if (!hasRoomComponent && childCount == 0) return -1;
                int score = 1000;
                if (hasRoomComponent) score += 400;
                if (childCount > 0) score += 100;
                return score;
            }

            // Inactive in-scene template with a Room component (e.g. custom mod room templates)
            if (!isAsset && hasRoomComponent && !isActiveInScene && childCount > 0)
                return 500;

            return -1;
        }

        public static bool ShouldReplaceRoomEnginePrefab(
            string currentPrefabName,
            bool currentIsValidRoomPrefab,
            string desiredPrefabName)
        {
            if (string.IsNullOrWhiteSpace(desiredPrefabName)) return false;
            if (!currentIsValidRoomPrefab) return true;
            return !string.Equals(currentPrefabName, desiredPrefabName, StringComparison.OrdinalIgnoreCase);
        }

        public static bool TrySplitPrefabPath(string encodedSpec, out string rootName, out string relativeChildPath)
        {
            rootName = null;
            relativeChildPath = null;
            if (string.IsNullOrEmpty(encodedSpec)) return false;
            int slash = encodedSpec.IndexOf('/');
            if (slash <= 0 || slash >= encodedSpec.Length - 1) return false;
            rootName = encodedSpec.Substring(0, slash);
            relativeChildPath = encodedSpec.Substring(slash + 1);
            return true;
        }
    }
}
