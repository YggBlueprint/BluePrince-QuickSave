using System;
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
    /// Captures and restores HUD counters, all 7 Inventory PlayMakerArrayListProxies,
    /// the Blueprint menu's "Inventory Icons" proxy (via Blue Prince's canonical
    /// InventoryGameobjects <-> InventoryIcons lookup tables), and custom modded items
    /// via IItemRestoreHook.
    /// </summary>
    public static class InventoryManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private const string BlueprintInventoryPath = "/UI OVERLAY CAM/MENU/Blue Print /Inventory";
        private const string LookupGameObjectsPath = "/UI OVERLAY CAM/MENU/Blue Print /Inventory/InventoryGameobjects";
        // Note: Blue Prince's Unity hierarchy swaps these two names — "InventoryIcons" holds inactive mesh-only
        // Coat Check display objects, while "InventoryIconMeshes" holds the 66 real active sharedassets2 icon prefabs
        // (with BoxCollider, Highlight_selector_room, and hover/inspect FSMs) pooled by SpawnPool "Icons".
        private const string LookupIconsPath = "/UI OVERLAY CAM/MENU/Blue Print /Inventory/InventoryIconMeshes";

        private static readonly string[] Categories =
        {
            "PreSpawn", "EstateItems", "PickedUp", "CoatCheck", "UsedItems", "Combined", "TempArray"
        };

        public static InventorySnapshot Capture()
        {
            var inv = new InventorySnapshot
            {
                Steps = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Steps", "STEPS", logError: false) ?? 0,
                Keys = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Keys", "KEYS", logError: false) ?? 0,
                Gems = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Gems", "GEMS", logError: false) ?? 0,
                Gold = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Gold", "GOLD", logError: false) ?? 0,
                Dice = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Bones", "BONES", logError: false) ?? 0,
                Stars = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Stars", "TotalStars", logError: false) ?? 0,
                InventoryIcons = new List<string>()
            };

            ReadProxy("PickedUp", inv.PickedUpItems);
            ReadProxy("PreSpawn", inv.PreSpawnItems);
            ReadProxy("EstateItems", inv.EstateItems);
            ReadProxy("CoatCheck", inv.CoatCheckItems);
            ReadProxy("UsedItems", inv.UsedItems);
            ReadProxy("Combined", inv.CombinedItems);
            ReadProxy("TempArray", inv.TempArrayItems);

            var liveIconsList = GetBlueprintInventoryIconsList();
            if (liveIconsList != null)
            {
                for (int i = 0; i < liveIconsList.Count; i++)
                {
                    string n = ExtractCleanItemName(liveIconsList[i]);
                    if (!string.IsNullOrEmpty(n)) inv.InventoryIcons.Add(n);
                }
            }

            return inv;
        }

        public static void Restore(InventorySnapshot inv, QuickSaveContext ctx)
        {
            if (inv == null) return;

            // Exact HUD counters, icon visibility, and TMP text are synchronized authoritatively by
            // SystemStateManager.SyncHudDisplay (avoiding premature "Update" events on Start Game / Freezer states).
            FsmHelper.SetFsmInt("/__SYSTEM/HUD/Steps", "STEPS", inv.Steps);
            FsmHelper.SetFsmInt("/__SYSTEM/HUD/Keys", "KEYS", inv.Keys);
            FsmHelper.SetFsmInt("/__SYSTEM/HUD/Bones", "BONES", inv.Dice);
            FsmHelper.SetFsmInt("/__SYSTEM/HUD/Stars", "TotalStars", inv.Stars);

            var itemPool = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
            var iconByItemName = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
            var iconByName = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);

            // Seed canonical vanilla item & icon references directly from Blue Prince's own
            // 66-entry InventoryGameobjects <-> InventoryIcons tables (exact object identity for
            // Showroom, Armory, Coat Check, Workshop, and special key items without FindObjectsOfTypeAll).
            PopulateCanonicalTables(itemPool, iconByItemName, iconByName);

            var proxies = new Dictionary<string, Il2CppSystem.Collections.ArrayList>(StringComparer.Ordinal);
            for (int c = 0; c < Categories.Length; c++)
            {
                string cat = Categories[c];
                var list = GetProxyList(cat);
                if (list == null) continue;
                proxies[cat] = list;

                for (int i = 0; i < list.Count; i++)
                {
                    var go = list[i]?.TryCast<GameObject>();
                    if (go != null && !itemPool.ContainsKey(go.name))
                        itemPool[go.name] = go;
                }
            }

            // Preserve any existing icon references (e.g. custom mod icon templates already registered on day boot)
            // in iconByName before clearing the Blueprint "Inventory Icons" proxy.
            var liveIconsList = GetBlueprintInventoryIconsList();
            if (liveIconsList != null)
            {
                for (int i = 0; i < liveIconsList.Count; i++)
                {
                    var go = liveIconsList[i]?.TryCast<GameObject>();
                    if (go != null && !iconByName.ContainsKey(go.name))
                        iconByName[go.name] = go;
                }
            }

            // Clear ALL 7 inventory proxies (including PickedUp) and Blueprint "Inventory Icons" so
            // start-of-day carryover items (Moon Pendant, Break Room, Royal Scepter) that were later
            // consumed, checked into Coat Check, or combined never linger as stale duplicates.
            foreach (var kv in proxies)
                kv.Value.Clear();

            liveIconsList?.Clear();

            PopulateCategory(proxies, itemPool, "PreSpawn", inv.PreSpawnItems);
            PopulateCategory(proxies, itemPool, "EstateItems", inv.EstateItems);
            PopulateCategory(proxies, itemPool, "CoatCheck", inv.CoatCheckItems);
            PopulateCategory(proxies, itemPool, "UsedItems", inv.UsedItems);
            PopulateCategory(proxies, itemPool, "Combined", inv.CombinedItems);
            PopulateCategory(proxies, itemPool, "TempArray", inv.TempArrayItems);

            // Restore PickedUp items directly into Inventory (PickedUp) using canonical prefabs
            // (never re-firing /Global Manager pickup events, which lack Showroom/Armory items like
            // Emerald Bracelet and cause You Found popups, Freeze delays, and double-counted stats/dice).
            var customHandledItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            proxies.TryGetValue("PickedUp", out var pickedList);

            if (inv.PickedUpItems != null)
            {
                for (int i = 0; i < inv.PickedUpItems.Count; i++)
                {
                    string rawName = inv.PickedUpItems[i];
                    if (string.IsNullOrEmpty(rawName)) continue;

                    // 1. Let external mods handle custom items first
                    if (QuickSaveApi.TryRestoreCustomItem(rawName, ctx))
                    {
                        customHandledItems.Add(rawName);
                        continue;
                    }

                    // 2. Canonical vanilla item prefab (exact reference from InventoryGameobjects / proxies)
                    var prefab = itemPool.TryGetValue(rawName, out var pooled)
                        ? pooled
                        : FsmSnapshotter.ResolvePrefabByName(rawName);

                    if (prefab != null && pickedList != null)
                    {
                        pickedList.Add(prefab);
                    }
                    else
                    {
                        Logger.Warning($"[Inventory] Could not restore PickedUp item '{rawName}'.");
                    }
                }
            }

            // Restore Blueprint Menu's "Inventory Icons" proxy so every item renders visibly in the inventory UI.
            if (liveIconsList != null)
            {
                // Track any custom icons already added by IItemRestoreHook above so we never duplicate them.
                var customHookIconPtrs = new HashSet<IntPtr>();
                for (int i = 0; i < liveIconsList.Count; i++)
                {
                    var existingGo = liveIconsList[i]?.TryCast<GameObject>();
                    if (existingGo != null) customHookIconPtrs.Add(existingGo.Pointer);
                }

                if (inv.InventoryIcons != null)
                {
                    // New saves: restore exact captured icon list (preserves ordering, duplicates, and icon-only Microchips).
                    for (int i = 0; i < inv.InventoryIcons.Count; i++)
                    {
                        string iconName = inv.InventoryIcons[i];
                        if (string.IsNullOrEmpty(iconName)) continue;
                        var iconGo = ResolveIconByName(iconName, iconByName);
                        if (iconGo == null) continue;
                        if (customHookIconPtrs.Contains(iconGo.Pointer)) continue;
                        liveIconsList.Add(iconGo);
                    }

                    // Safety backfill: if any non-consumable vanilla PickedUp item is missing its canonical
                    // Blueprint icon (e.g. a save re-saved after hitting the pre-fix bug), heal it automatically.
                    if (inv.PickedUpItems != null)
                    {
                        var presentIconNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < liveIconsList.Count; i++)
                        {
                            string existingName = ExtractCleanItemName(liveIconsList[i]);
                            if (!string.IsNullOrEmpty(existingName)) presentIconNames.Add(existingName);
                        }

                        for (int i = 0; i < inv.PickedUpItems.Count; i++)
                        {
                            string rawName = inv.PickedUpItems[i];
                            if (string.IsNullOrEmpty(rawName) || customHandledItems.Contains(rawName)) continue;
                            if (inv.Dice <= 0 && IsIvoryDiceItem(rawName)) continue;

                            var iconGo = ResolveIconForItem(rawName, iconByItemName, iconByName);
                            if (iconGo != null && !presentIconNames.Contains(iconGo.name))
                            {
                                liveIconsList.Add(iconGo);
                                presentIconNames.Add(iconGo.name);
                                Logger.Msg($"[Inventory] Backfilled missing Blueprint icon '{iconGo.name}' for '{rawName}'.");
                            }
                        }
                    }
                }
                else if (inv.PickedUpItems != null)
                {
                    // Legacy saves (no InventoryIcons field): derive exact icons via Blue Prince's
                    // canonical InventoryGameobjects -> InventoryIcons lookup table.
                    for (int i = 0; i < inv.PickedUpItems.Count; i++)
                    {
                        string rawName = inv.PickedUpItems[i];
                        if (string.IsNullOrEmpty(rawName) || customHandledItems.Contains(rawName)) continue;
                        if (inv.Dice <= 0 && IsIvoryDiceItem(rawName)) continue;

                        var iconGo = ResolveIconForItem(rawName, iconByItemName, iconByName);
                        if (iconGo != null)
                        {
                            liveIconsList.Add(iconGo);
                        }
                        else
                        {
                            Logger.Warning($"[Inventory] Could not resolve Blueprint icon for legacy PickedUp item '{rawName}'.");
                        }
                    }
                }

                // Refresh the Blueprint Inventory icon grid (also despawns stale start-of-day icons and
                // notifies /__SYSTEM/RUN ENGINE/Running Engine so Running Shoes speed stays in sync).
                RefreshBlueprintInventoryIcons();
            }
        }

        private static void PopulateCanonicalTables(
            Dictionary<string, GameObject> itemPool,
            Dictionary<string, GameObject> iconByItemName,
            Dictionary<string, GameObject> iconByName)
        {
            var goList = GetFirstProxyList(LookupGameObjectsPath);
            var iconList = GetFirstProxyList(LookupIconsPath);

            if (goList != null)
            {
                int pairCount = iconList != null ? Math.Min(goList.Count, iconList.Count) : 0;
                for (int i = 0; i < goList.Count; i++)
                {
                    var itemGo = goList[i]?.TryCast<GameObject>();
                    if (itemGo == null || string.IsNullOrEmpty(itemGo.name)) continue;

                    if (!itemPool.ContainsKey(itemGo.name))
                        itemPool[itemGo.name] = itemGo;

                    if (i < pairCount)
                    {
                        var iconGo = iconList[i]?.TryCast<GameObject>();
                        if (iconGo != null && !string.IsNullOrEmpty(iconGo.name))
                        {
                            if (!iconByItemName.ContainsKey(itemGo.name))
                                iconByItemName[itemGo.name] = iconGo;
                            if (!iconByName.ContainsKey(iconGo.name))
                                iconByName[iconGo.name] = iconGo;
                        }
                    }
                }
            }

            if (iconList != null)
            {
                for (int i = 0; i < iconList.Count; i++)
                {
                    var iconGo = iconList[i]?.TryCast<GameObject>();
                    if (iconGo != null && !string.IsNullOrEmpty(iconGo.name) && !iconByName.ContainsKey(iconGo.name))
                        iconByName[iconGo.name] = iconGo;
                }
            }
        }

        private static GameObject ResolveIconByName(string iconName, Dictionary<string, GameObject> iconByName)
        {
            if (string.IsNullOrEmpty(iconName)) return null;
            if (iconByName.TryGetValue(iconName, out var found) && found != null)
                return found;
            return FsmSnapshotter.ResolvePrefabByName(iconName);
        }

        private static GameObject ResolveIconForItem(
            string rawItemName,
            Dictionary<string, GameObject> iconByItemName,
            Dictionary<string, GameObject> iconByName)
        {
            if (string.IsNullOrEmpty(rawItemName)) return null;

            if (iconByItemName.TryGetValue(rawItemName, out var mapped) && mapped != null)
                return mapped;

            if (iconByName.TryGetValue(rawItemName + " Icon", out var bySuffix) && bySuffix != null)
                return bySuffix;

            if (iconByName.TryGetValue(rawItemName, out var exact) && exact != null)
                return exact;

            if (rawItemName.StartsWith("CABINET KEY", StringComparison.OrdinalIgnoreCase) &&
                iconByName.TryGetValue("Cabinet Key Icon", out var cabIcon) && cabIcon != null)
                return cabIcon;

            return FsmSnapshotter.ResolvePrefabByName(rawItemName + " Icon");
        }

        private static void RefreshBlueprintInventoryIcons()
        {
            var invUiGo = SceneCache.FindByPath(BlueprintInventoryPath);
            if (invUiGo == null) return;

            var fsm = FsmHelper.FindFsm(invUiGo, "Inventory Icons") ?? FsmHelper.FindFsm(invUiGo);
            if (fsm != null)
                fsm.SendEvent("UpdateIcons");
        }

        private static Il2CppSystem.Collections.ArrayList GetBlueprintInventoryIconsList()
        {
            var invUiGo = SceneCache.FindByPath(BlueprintInventoryPath);
            if (invUiGo == null) return null;

            var proxies = invUiGo.GetComponents<PlayMakerArrayListProxy>();
            if (proxies == null) return null;

            for (int i = 0; i < proxies.Length; i++)
            {
                var px = proxies[i];
                if (px != null && px.arrayList != null &&
                    string.Equals(px.referenceName, "Inventory Icons", StringComparison.OrdinalIgnoreCase))
                {
                    return px.arrayList;
                }
            }
            return null;
        }

        private static Il2CppSystem.Collections.ArrayList GetFirstProxyList(string scenePath)
        {
            var go = SceneCache.FindByPath(scenePath);
            if (go == null) return null;
            var proxy = go.GetComponent<PlayMakerArrayListProxy>();
            return proxy?.arrayList;
        }

        private static Il2CppSystem.Collections.ArrayList GetProxyList(string category)
        {
            return GetFirstProxyList($"/__SYSTEM/Inventory/Inventory ({category})");
        }

        private static void ReadProxy(string category, List<string> target)
        {
            var list = GetProxyList(category);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                string n = ExtractCleanItemName(list[i]);
                if (!string.IsNullOrEmpty(n)) target.Add(n);
            }
        }

        private static void PopulateCategory(
            Dictionary<string, Il2CppSystem.Collections.ArrayList> proxies,
            Dictionary<string, GameObject> itemPool,
            string category,
            List<string> names)
        {
            if (names == null || !proxies.TryGetValue(category, out var list)) return;
            for (int i = 0; i < names.Count; i++)
            {
                string n = names[i];
                GameObject go = itemPool.TryGetValue(n, out var found) ? found : FsmSnapshotter.ResolvePrefabByName(n);
                if (go != null) list.Add(go);
            }
        }

        private static bool IsIvoryDiceItem(string rawName)
        {
            return string.Equals(rawName, "IVORY DICE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawName, "IVORY DIE", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractCleanItemName(Il2CppSystem.Object entry)
        {
            if (entry == null) return null;
            var go = entry.TryCast<GameObject>();
            string name = go != null ? go.name : entry.ToString();
            if (string.IsNullOrEmpty(name)) return null;
            int idx = name.IndexOf(" (", StringComparison.Ordinal);
            if (idx >= 0) name = name.Substring(0, idx).Trim();
            int cloneIdx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            if (cloneIdx >= 0) name = name.Substring(0, cloneIdx).Trim();
            return name;
        }
    }
}
