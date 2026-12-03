using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppPathologicalGames;
using MelonLoader;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave
{
    /// <summary>
    /// Captures and restores active world pickups in __SYSTEM/Pickup Spawn Pools,
    /// including stateful pickups (dug DIRT PILEs, opened TRUNKs).
    /// </summary>
    public static class PickupItemManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static void Capture(QuickSaveDocument doc)
        {
            doc.WorldPickups.Clear();
            var container = SceneCache.PickupSpawnPoolsGo;
            if (container == null)
            {
                Logger.Warning("[Pickups] Pickup Spawn Pools not found.");
                return;
            }

            int childCount = container.transform.childCount;
            for (int i = 0; i < childCount; i++)
            {
                var child = container.transform.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy) continue;

                string name = child.name ?? string.Empty;
                int cloneIdx = name.IndexOf("(Clone)", StringComparison.Ordinal);
                if (cloneIdx >= 0) name = name.Substring(0, cloneIdx).Trim();

                var snap = new PickupSnapshot
                {
                    Name = name,
                    Position = new Vec3Dto(child.position),
                    Rotation = new Vec3Dto(child.eulerAngles)
                };

                // Capture stateful pickup visuals/FSM state (e.g. dug DIRT PILEs, opened TRUNKs)
                if (IsStatefulPickup(name))
                {
                    var fsm = FsmHelper.FindFsm(child.gameObject);
                    if (fsm != null && !string.IsNullOrEmpty(fsm.ActiveStateName))
                        snap.FsmState = fsm.ActiveStateName;

                    int subCount = child.childCount;
                    if (subCount > 0)
                    {
                        snap.ChildActives = new Dictionary<string, bool>(subCount, StringComparer.Ordinal);
                        for (int c = 0; c < subCount; c++)
                        {
                            var sc = child.GetChild(c);
                            if (sc != null)
                                snap.ChildActives[sc.name] = sc.gameObject.activeSelf;
                        }
                    }
                }

                doc.WorldPickups.Add(snap);
            }

            Logger.Msg($"[Pickups] Captured {doc.WorldPickups.Count} active world pickup(s).");
        }

        public static void Restore(QuickSaveDocument doc)
        {
            var container = SceneCache.PickupSpawnPoolsGo;
            if (container == null) return;

            var pool = container.GetComponent<SpawnPool>();

            // Despawn/deactivate all currently active pickups spawned by room Begin FSMs
            int childCount = container.transform.childCount;
            for (int i = 0; i < childCount; i++)
            {
                var child = container.transform.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy) continue;
                if (pool != null)
                {
                    try { pool.Despawn(child); continue; }
                    catch { }
                }
                child.gameObject.SetActive(false);
            }

            if (pool == null)
            {
                Logger.Warning("[Pickups] SpawnPool component missing on Pickup Spawn Pools.");
                return;
            }

            int restored = 0;
            for (int i = 0; i < doc.WorldPickups.Count; i++)
            {
                var item = doc.WorldPickups[i];
                try
                {
                    Vector3 pos = item.Position.ToVector3();
                    Quaternion rot = Quaternion.Euler(item.Rotation.ToVector3());
                    Transform spawned = null;
                    try
                    {
                        spawned = pool.Spawn(item.Name, pos, rot);
                    }
                    catch
                    {
                        // Non-pooled special pickups (e.g. GEAR WRENCH, WATERING CAN) live in sharedassets2 rather than SpawnPool
                        var prefab = FsmSnapshotter.ResolvePrefabByName(item.Name);
                        if (prefab != null)
                        {
                            var inst = UnityEngine.Object.Instantiate(prefab, pos, rot, container.transform);
                            inst.name = item.Name + "(Clone)";
                            inst.SetActive(true);
                            spawned = inst.transform;
                        }
                    }

                    if (spawned == null)
                    {
                        Logger.Warning($"[Pickups] Could not spawn or instantiate pickup '{item.Name}'.");
                        continue;
                    }

                    if (item.ChildActives != null && item.ChildActives.Count > 0)
                    {
                        foreach (var kv in item.ChildActives)
                        {
                            var sub = spawned.Find(kv.Key);
                            if (sub != null && sub.gameObject.activeSelf != kv.Value)
                                sub.gameObject.SetActive(kv.Value);
                        }
                    }

                    if (!string.IsNullOrEmpty(item.FsmState))
                    {
                        var fsm = FsmHelper.FindFsm(spawned.gameObject);
                        if (fsm != null)
                            FsmSnapshotter.RestoreFsmStateSafe(fsm, item.FsmState);
                    }
                    restored++;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Pickups] Failed to spawn '{item.Name}': {ex.Message}");
                }
            }

            Logger.Msg($"[Pickups] Restored {restored}/{doc.WorldPickups.Count} pickup(s).");
        }

        private static bool IsStatefulPickup(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("DIRT PILE", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("TRUNK", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
