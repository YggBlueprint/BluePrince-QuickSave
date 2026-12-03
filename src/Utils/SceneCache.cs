using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YggBpQuickSave.Utils
{
    /// <summary>
    /// Scene- and GridManager-keyed O(depth) GameObject cache.
    /// Never scans Resources.FindObjectsOfTypeAll in Update loops; uses Transform.Find under
    /// persistent top-level roots so even inactive descendants resolve in O(depth).
    /// </summary>
    public static class SceneCache
    {
        private static int _sceneHandle = int.MinValue;
        private static IntPtr _gridPtr = IntPtr.Zero;
        private static readonly Dictionary<string, GameObject> _cache = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> _missingUntil = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Transform> _roots = new Dictionary<string, Transform>(StringComparer.Ordinal);

        private static readonly string[] PersistentRootNames =
        {
            "__SYSTEM",
            "ROOMS",
            "UNDERGROUND",
            "TERRAIN",
            "UI OVERLAY CAM",
            "DAY",
            "Global Manager",
            "Global Persitent Manager",
            "MAIN MENU",
            "CURRENT SAVE"
        };

        public static void Reset()
        {
            _sceneHandle = int.MinValue;
            _gridPtr = IntPtr.Zero;
            _cache.Clear();
            _missingUntil.Clear();
            _roots.Clear();
        }

        public static void EnsureCurrent()
        {
            int handle = SceneManager.GetActiveScene().handle;
            var gm = GridManager.Instance;
            IntPtr gptr = gm != null ? gm.Pointer : IntPtr.Zero;
            if (handle == _sceneHandle && gptr == _gridPtr) return;

            _sceneHandle = handle;
            _gridPtr = gptr;
            _cache.Clear();
            _missingUntil.Clear();
            _roots.Clear();
        }

        public static Transform GetRoot(string rootName)
        {
            EnsureCurrent();
            if (string.IsNullOrEmpty(rootName)) return null;

            if (_roots.TryGetValue(rootName, out var cached) && cached != null)
                return cached;

            float now = Time.unscaledTime;
            string missKey = "__root:" + rootName;
            if (_missingUntil.TryGetValue(missKey, out float until) && now < until)
                return null;

            var go = GameObject.Find("/" + rootName);
            if (go != null)
            {
                _roots[rootName] = go.transform;
                _missingUntil.Remove(missKey);
                return go.transform;
            }

            // Fallback: scan only active scene root GameObjects (tiny array, ~20-50 objects, includes inactive roots!)
            var scene = SceneManager.GetActiveScene();
            if (scene.IsValid())
            {
                var rootGos = scene.GetRootGameObjects();
                for (int i = 0; i < rootGos.Length; i++)
                {
                    var rg = rootGos[i];
                    if (rg != null && string.Equals(rg.name, rootName, StringComparison.Ordinal))
                    {
                        _roots[rootName] = rg.transform;
                        _missingUntil.Remove(missKey);
                        return rg.transform;
                    }
                }
            }

            // DontDestroyOnLoad singletons (e.g. Global Persitent Manager)
            var direct = GameObject.Find(rootName);
            if (direct != null)
            {
                _roots[rootName] = direct.transform;
                _missingUntil.Remove(missKey);
                return direct.transform;
            }

            _missingUntil[missKey] = now + 2.0f;
            return null;
        }

        /// <summary>
        /// Resolves a canonical scene path (e.g. "/__SYSTEM/THE GRID/Tile 1" or "UI OVERLAY CAM/PAUSE")
        /// including inactive descendants, in O(depth).
        /// </summary>
        public static GameObject FindByPath(string path, bool useCache = true)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            EnsureCurrent();

            string normalized = path.Trim();
            if (normalized.StartsWith("/")) normalized = normalized.Substring(1);
            if (normalized.EndsWith("/")) normalized = normalized.Substring(0, normalized.Length - 1);
            if (normalized.Length == 0) return null;

            if (useCache)
            {
                if (_cache.TryGetValue(normalized, out var cached))
                {
                    if (cached != null) return cached;
                    _cache.Remove(normalized);
                }

                float now = Time.unscaledTime;
                if (_missingUntil.TryGetValue(normalized, out float until) && now < until)
                    return null;
            }

            GameObject resolved = null;
            int slash = normalized.IndexOf('/');
            if (slash < 0)
            {
                var root = GetRoot(normalized);
                resolved = root != null ? root.gameObject : GameObject.Find("/" + normalized);
            }
            else
            {
                string rootName = normalized.Substring(0, slash);
                string relPath = normalized.Substring(slash + 1);
                var root = GetRoot(rootName);
                if (root != null)
                {
                    var child = root.Find(relPath);
                    if (child != null) resolved = child.gameObject;
                }
                if (resolved == null)
                    resolved = GameObject.Find("/" + normalized);
            }

            if (useCache)
            {
                if (resolved != null)
                {
                    _cache[normalized] = resolved;
                    _missingUntil.Remove(normalized);
                }
                else
                {
                    _missingUntil[normalized] = Time.unscaledTime + 2.0f;
                }
            }

            return resolved;
        }

        public static string GetCanonicalPath(Transform t)
        {
            if (t == null) return string.Empty;
            var parts = new List<string>(8);
            Transform cur = t;
            while (cur != null)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            parts.Reverse();
            return "/" + string.Join("/", parts);
        }

        public static string GetRelativePath(Transform root, Transform child)
        {
            if (root == null || child == null) return string.Empty;
            if (root == child) return string.Empty;
            var parts = new List<string>(6);
            Transform cur = child;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        public static GameObject SystemRoot => FindByPath("/__SYSTEM");
        public static GameObject RoomsRoot => FindByPath("/ROOMS");
        public static GameObject UndergroundRoot => FindByPath("/UNDERGROUND");
        public static GameObject TerrainRoot => FindByPath("/TERRAIN");
        public static GameObject UiOverlayCam => FindByPath("/UI OVERLAY CAM");
        public static GameObject DayGo => FindByPath("/DAY");
        public static GameObject GlobalManagerGo => FindByPath("/Global Manager");
        public static GameObject GlobalPersistentGo => FindByPath("/Global Persitent Manager");
        public static GameObject PlayerGo => FindByPath("/__SYSTEM/FPS Home/FPSController - Prince");
        public static GameObject RoomSpawnPoolsGo => FindByPath("/__SYSTEM/Room Spawn Pools");
        public static GameObject PickupSpawnPoolsGo => FindByPath("/__SYSTEM/Pickup Spawn Pools");
        public static GameObject RoomEnginesGo => FindByPath("/__SYSTEM/The Room Engines");
        public static GameObject TheGridGo => FindByPath("/__SYSTEM/THE GRID");
        public static GameObject LockedDoorsEngineGo => FindByPath("/__SYSTEM/LOCKED DOORS ENGINE");
    }
}
