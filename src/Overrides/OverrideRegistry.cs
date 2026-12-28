using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Il2Cpp;
using Il2CppTMPro;
using MelonLoader;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Overrides
{
    public interface IQuickSaveOverride
    {
        string Id { get; }
        object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey);
        void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey);
    }

    /// <summary>
    /// Layer 4: Thin edge-case overrides for vanilla systems whose live visuals or
    /// runtime-generated state require an explicit refresh beyond Layer 2/3 diffs.
    /// </summary>
    public static class OverrideRegistry
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private static readonly List<IQuickSaveOverride> Overrides = new List<IQuickSaveOverride>
        {
            new ParlorVisualOverride(),
            new ShopStockOverride(),
            new UtilityAndPowerOverride(),
            new PumpAndBoilerVisualOverride(),
            new FreezerOverlayOverride(),
            new LaboratoryUiOverride(),
            new ClockAndTimeOverride(),
            new RoomEngineStateOverride(),
            new SpecialRoomVisualsOverride()
        };

        public static void Register(IQuickSaveOverride ov)
        {
            if (ov == null || string.IsNullOrEmpty(ov.Id)) return;
            for (int i = Overrides.Count - 1; i >= 0; i--)
                if (Overrides[i].Id == ov.Id) Overrides.RemoveAt(i);
            Overrides.Add(ov);
        }

        public static void CaptureAll(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            doc.OverridePayloads.Clear();
            for (int i = 0; i < Overrides.Count; i++)
            {
                var ov = Overrides[i];
                try
                {
                    var obj = ov.Capture(doc, liveRoomsByKey);
                    if (obj != null)
                        doc.OverridePayloads[ov.Id] = JsonSerializer.SerializeToElement(obj, QuickSaveJson.Options);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Overrides] Capture '{ov.Id}' failed: {ex.Message}");
                }
            }
        }

        public static void RestoreAll(QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            if (doc.OverridePayloads == null || doc.OverridePayloads.Count == 0) return;
            for (int i = 0; i < Overrides.Count; i++)
            {
                var ov = Overrides[i];
                if (!doc.OverridePayloads.TryGetValue(ov.Id, out var elem)) continue;
                try
                {
                    ov.Restore(elem, doc, placedRoomsByKey);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Overrides] Restore '{ov.Id}' failed: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Parlor edge-case: preserves exact rolled puzzle Selection, box clue texts (Blue/White/Black),
    /// Solution, Correct/PickedUp flags, and opened box lid click-blockers so fresh Parlor prefabs
    /// on back-to-main-menu QuickLoad never mismatch clues against Solution.
    /// </summary>
    internal sealed class ParlorVisualOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/parlor_boxes";

        private sealed class ParlorBoxData
        {
            public string RoomKey { get; set; }
            public int Selection { get; set; }
            public int Solution { get; set; }
            public bool Correct { get; set; }
            public bool PickedUp { get; set; }
            public string BlueText { get; set; }
            public string WhiteText { get; set; }
            public string BlackText { get; set; }
            public bool BlueOpen { get; set; }
            public bool BlackOpen { get; set; }
            public bool WhiteOpen { get; set; }
            public List<ParlorBoxData> ExtraRooms { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            ParlorBoxData primary = null;
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                var r = doc.Layout.Rooms[i];
                if (!string.Equals(r.EngineName, "PARLOR", StringComparison.OrdinalIgnoreCase)) continue;
                if (!liveRoomsByKey.TryGetValue(r.Key, out var go) || go == null) continue;

                var entry = CaptureSingleParlor(r.Key, go);
                if (entry == null) continue;

                if (primary == null)
                    primary = entry;
                else
                {
                    primary.ExtraRooms ??= new List<ParlorBoxData>();
                    primary.ExtraRooms.Add(entry);
                }
            }
            return primary;
        }

        private static ParlorBoxData CaptureSingleParlor(string roomKey, GameObject go)
        {
            var pg = go.transform.Find("_GAMEPLAY/PARLOR GAME");
            if (pg == null) return null;
            var fsm = FsmHelper.FindFsm(pg.gameObject);

            return new ParlorBoxData
            {
                RoomKey = roomKey,
                Selection = fsm?.FsmVariables.FindFsmInt("Selection")?.Value ?? 0,
                Solution = fsm?.FsmVariables.FindFsmInt("Solution")?.Value ?? 0,
                Correct = fsm?.FsmVariables.FindFsmBool("Correct")?.Value ?? false,
                PickedUp = fsm?.FsmVariables.FindFsmBool("Picked Up")?.Value ?? false,
                BlueText = ReadBoxText(pg, "Blue"),
                WhiteText = ReadBoxText(pg, "White"),
                BlackText = ReadBoxText(pg, "Black"),
                BlueOpen = IsOpen(pg, "Blue"),
                BlackOpen = IsOpen(pg, "Black"),
                WhiteOpen = IsOpen(pg, "White")
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<ParlorBoxData>(QuickSaveJson.Options);
            if (data == null) return;

            RestoreSingleParlor(data, placedRoomsByKey);
            if (data.ExtraRooms != null)
            {
                for (int i = 0; i < data.ExtraRooms.Count; i++)
                    RestoreSingleParlor(data.ExtraRooms[i], placedRoomsByKey);
            }
        }

        private static void RestoreSingleParlor(ParlorBoxData data, Dictionary<string, GameObject> placedRoomsByKey)
        {
            if (data == null || string.IsNullOrEmpty(data.RoomKey)) return;
            if (!placedRoomsByKey.TryGetValue(data.RoomKey, out var go) || go == null) return;

            var pg = go.transform.Find("_GAMEPLAY/PARLOR GAME");
            if (pg == null) return;
            var fsm = FsmHelper.FindFsm(pg.gameObject);

            Transform selectedPuzzleTf = null;
            if (data.Selection > 0)
            {
                selectedPuzzleTf = pg.Find($"THE PUZZLES (1-100)/{data.Selection}");
                if (selectedPuzzleTf != null && !selectedPuzzleTf.gameObject.activeSelf)
                    selectedPuzzleTf.gameObject.SetActive(true);
            }

            if (fsm != null)
            {
                if (data.Selection > 0)
                {
                    var sel = fsm.FsmVariables.FindFsmInt("Selection");
                    if (sel != null) sel.Value = data.Selection;
                    if (selectedPuzzleTf != null)
                    {
                        var curPuz = fsm.FsmVariables.FindFsmGameObject("Current Puzzle");
                        if (curPuz != null) curPuz.Value = selectedPuzzleTf.gameObject;
                    }
                }
                var sol = fsm.FsmVariables.FindFsmInt("Solution");
                if (sol != null) sol.Value = data.Solution;
                var cor = fsm.FsmVariables.FindFsmBool("Correct");
                if (cor != null) cor.Value = data.Correct;
                var pu = fsm.FsmVariables.FindFsmBool("Picked Up");
                if (pu != null) pu.Value = data.PickedUp;
            }

            // Restore exact box clue texts (falling back to THE PUZZLES (1-100)/<Selection> FSM strings)
            var puzzleFsm = selectedPuzzleTf != null ? FsmHelper.FindFsm(selectedPuzzleTf.gameObject) : null;
            string blueText = !string.IsNullOrEmpty(data.BlueText)
                ? data.BlueText
                : puzzleFsm?.FsmVariables?.FindFsmString("1 Blue")?.Value;
            string whiteText = !string.IsNullOrEmpty(data.WhiteText)
                ? data.WhiteText
                : puzzleFsm?.FsmVariables?.FindFsmString("2 White")?.Value;
            string blackText = !string.IsNullOrEmpty(data.BlackText)
                ? data.BlackText
                : puzzleFsm?.FsmVariables?.FindFsmString("3 Black")?.Value;

            if (!string.IsNullOrEmpty(blueText)) WriteBoxText(pg, "Blue", blueText);
            if (!string.IsNullOrEmpty(whiteText)) WriteBoxText(pg, "White", whiteText);
            if (!string.IsNullOrEmpty(blackText)) WriteBoxText(pg, "Black", blackText);

            if (data.BlueOpen) OpenLid(pg, "Blue");
            if (data.BlackOpen) OpenLid(pg, "Black");
            if (data.WhiteOpen) OpenLid(pg, "White");
        }

        private static string ReadBoxText(Transform pg, string color)
        {
            var lidText = pg.Find($"ParlorBox {color}/Parlor Box {color} Lid/{color}Text");
            var tmp = lidText != null ? lidText.GetComponent<TextMeshPro>() : null;
            if (tmp != null && !string.IsNullOrEmpty(tmp.text)) return tmp.text;

            var newText = pg.Find($"{color}TextNEW");
            tmp = newText != null ? newText.GetComponent<TextMeshPro>() : null;
            return tmp != null ? (tmp.text ?? string.Empty) : string.Empty;
        }

        private static void WriteBoxText(Transform pg, string color, string text)
        {
            var lidText = pg.Find($"ParlorBox {color}/Parlor Box {color} Lid/{color}Text");
            var tmp = lidText != null ? lidText.GetComponent<TextMeshPro>() : null;
            if (tmp != null) tmp.text = text;

            var newText = pg.Find($"{color}TextNEW");
            var tmpNew = newText != null ? newText.GetComponent<TextMeshPro>() : null;
            if (tmpNew != null) tmpNew.text = text;
        }

        private static bool IsOpen(Transform pg, string color)
        {
            var k = pg.Find($"ParlorBox {color}/Parlor Box/Keyhole/Wind Up Key");
            return k != null && k.gameObject.activeSelf;
        }

        private static void OpenLid(Transform pg, string color)
        {
            var k = pg.Find($"ParlorBox {color}/Parlor Box/Keyhole/Wind Up Key");
            if (k != null) k.gameObject.SetActive(true);
            var lid = pg.Find($"ParlorBox {color}/Parlor Box {color} Lid/OUT_Parlor Box Lid/Lid Collider - Click blocker");
            var fsm = lid != null ? FsmHelper.FindFsm(lid.gameObject) : null;
            fsm?.SendEvent("activate");
        }
    }

    /// <summary>
    /// Refreshes Darkroom/Utility Closet/Keycard power state across active rooms after Layer 2+3 restore.
    /// </summary>
    internal sealed class UtilityAndPowerOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/utility_power";

        private sealed class PowerData
        {
            public bool DarkRoomOn { get; set; }
            public bool KeycardOfflineUnlocked { get; set; }
            public bool DuctPower { get; set; }
            public bool RotundaPower { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            return new PowerData
            {
                DarkRoomOn = FsmHelper.GetFsmBool("/Global Manager", "Dark Room On") ?? false,
                KeycardOfflineUnlocked = FsmHelper.GetFsmBool("/Global Manager", "Keycard Offline Unlocked") ?? false,
                DuctPower = FsmHelper.GetFsmBool("/Global Manager", "Duct Power") ?? false,
                RotundaPower = FsmHelper.GetFsmBool("/Global Manager", "Rotunda Power") ?? false
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<PowerData>(QuickSaveJson.Options);
            if (data == null) return;
            FsmHelper.SetFsmBool("/Global Manager", "Dark Room On", data.DarkRoomOn);
            FsmHelper.SetFsmBool("/Global Manager", "Keycard Offline Unlocked", data.KeycardOfflineUnlocked);
            FsmHelper.SetFsmBool("/Global Manager", "Duct Power", data.DuctPower);
            FsmHelper.SetFsmBool("/Global Manager", "Rotunda Power", data.RotundaPower);
            FsmHelper.SendEvent("/__SYSTEM/Utility", "Update");
        }
    }

    /// <summary>
    /// Pure, unit-testable matching helpers for all vanilla shop room engines,
    /// room-side stock containers, and shop counter collider names.
    /// </summary>
    public static class ShopStockPolicy
    {
        private static readonly HashSet<string> ShopEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "COMMISSARY", "KITCHEN", "GIFT SHOP", "SHOWROOM", "BOOKSHOP",
            "LOCKSMITH", "ARMORY", "THE ARMORY", "TRADING POST"
        };

        public static readonly string[] StockContainerCandidates =
        {
            "_GAMEPLAY/ITEMS FOR SALE",
            "_GAMEPLAY/FOOD FOR SALE",
            "_GAMEPLAY/Showroom Menu",
            "_GAMEPLAY/ITEMS FOR TRADE",
            "_GAMEPLAY/Knight"
        };

        public static bool IsShopEngine(string engineName)
            => !string.IsNullOrWhiteSpace(engineName) && ShopEngines.Contains(engineName.Trim());

        public static bool IsShopCounterColliderName(string childName)
        {
            if (string.IsNullOrWhiteSpace(childName)) return false;
            return (childName.IndexOf("Click ", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    childName.IndexOf("Collider", StringComparison.OrdinalIgnoreCase) >= 0)
                || string.Equals(childName, "Showroom Collider", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Preserves randomized-on-draft shop stock across all vanilla shops (Commissary, Kitchen,
    /// Gift Shop, Showroom, Bookshop, Locksmith, The Armory, and Trading Post) including stock
    /// containers, counter click colliders, nested dish/case FSMs, and physical menu text.
    /// </summary>
    internal sealed class ShopStockOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/shop_stock";

        private sealed class ShopRoomStock
        {
            public string RoomKey { get; set; }
            public string StockRootRelPath { get; set; }
            public Dictionary<string, bool> StockNodeActives { get; set; } = new Dictionary<string, bool>();
            public FsmObjectSnapshot ItemsForSaleFsm { get; set; }
            public Dictionary<string, FsmObjectSnapshot> NestedStockFsms { get; set; }
            public Dictionary<string, string> MenuTmpTexts { get; set; }
            public FsmObjectSnapshot CounterColliderFsm { get; set; }
            public string CounterRelPath { get; set; }
        }

        private sealed class ShopStockData
        {
            public List<ShopRoomStock> Shops { get; set; } = new List<ShopRoomStock>();
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            var data = new ShopStockData();

            // Check both Manor rooms and Outer Room (Trading Post is an Outer Room!)
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
                TryCaptureShopRoom(doc.Layout.Rooms[i], liveRoomsByKey, data.Shops);

            if (doc.Layout.OuterRoom != null)
                TryCaptureShopRoom(doc.Layout.OuterRoom, liveRoomsByKey, data.Shops);

            return data.Shops.Count > 0 ? data : null;
        }

        private static void TryCaptureShopRoom(
            SavedRoomSnapshot r,
            Dictionary<string, GameObject> liveRoomsByKey,
            List<ShopRoomStock> outShops)
        {
            if (r == null || !ShopStockPolicy.IsShopEngine(r.EngineName)) return;
            if (!liveRoomsByKey.TryGetValue(r.Key, out var go) || go == null) return;

            var entry = new ShopRoomStock { RoomKey = r.Key };

            Transform stockRoot = null;
            for (int c = 0; c < ShopStockPolicy.StockContainerCandidates.Length; c++)
            {
                string cand = ShopStockPolicy.StockContainerCandidates[c];
                var tf = go.transform.Find(cand);
                if (tf != null)
                {
                    stockRoot = tf;
                    entry.StockRootRelPath = cand;
                    break;
                }
            }

            if (stockRoot != null)
            {
                entry.ItemsForSaleFsm = FsmSnapshotter.CaptureGameObject(stockRoot.gameObject, captureActiveSelf: true);
                CaptureSubtreeState(stockRoot, stockRoot, entry, maxDepth: 4);
            }

            // Capture shop counter collider FSM either directly under _GAMEPLAY (Commissary)
            // or inside the stock container (Kitchen, Showroom, Gift Shop, Locksmith, Trading Post)
            Transform counterTf = FindCounterCollider(go.transform.Find("_GAMEPLAY"))
                ?? FindCounterCollider(stockRoot);
            if (counterTf != null)
            {
                entry.CounterRelPath = SceneCache.GetRelativePath(go.transform, counterTf);
                entry.CounterColliderFsm = FsmSnapshotter.CaptureGameObject(counterTf.gameObject, captureActiveSelf: true);
            }

            if (entry.StockNodeActives.Count > 0 || entry.ItemsForSaleFsm != null ||
                entry.CounterColliderFsm != null || (entry.NestedStockFsms != null && entry.NestedStockFsms.Count > 0))
            {
                outShops.Add(entry);
            }
        }

        private static Transform FindCounterCollider(Transform parent)
        {
            if (parent == null) return null;
            for (int c = 0; c < parent.childCount; c++)
            {
                var child = parent.GetChild(c);
                if (child != null && ShopStockPolicy.IsShopCounterColliderName(child.name))
                    return child;
            }
            return null;
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<ShopStockData>(QuickSaveJson.Options);
            if (data?.Shops == null) return;

            for (int i = 0; i < data.Shops.Count; i++)
            {
                var entry = data.Shops[i];
                if (entry == null || !placedRoomsByKey.TryGetValue(entry.RoomKey, out var go) || go == null) continue;

                string stockRel = string.IsNullOrEmpty(entry.StockRootRelPath)
                    ? "_GAMEPLAY/ITEMS FOR SALE"
                    : entry.StockRootRelPath;

                var stockRoot = go.transform.Find(stockRel);
                if (stockRoot != null)
                {
                    if (entry.ItemsForSaleFsm != null)
                        FsmSnapshotter.RestoreGameObject(stockRoot.gameObject, entry.ItemsForSaleFsm, restoreActiveState: true, restoreFsmActiveState: true);

                    if (entry.StockNodeActives != null)
                    {
                        foreach (var kv in entry.StockNodeActives)
                        {
                            var tf = stockRoot.Find(kv.Key);
                            if (tf != null && tf.gameObject.activeSelf != kv.Value)
                                tf.gameObject.SetActive(kv.Value);
                        }
                    }

                    if (entry.NestedStockFsms != null)
                    {
                        foreach (var kv in entry.NestedStockFsms)
                        {
                            var tf = stockRoot.Find(kv.Key);
                            if (tf != null && kv.Value != null)
                                FsmSnapshotter.RestoreGameObject(tf.gameObject, kv.Value, restoreActiveState: true, restoreFsmActiveState: true);
                        }
                    }

                    if (entry.MenuTmpTexts != null)
                    {
                        foreach (var kv in entry.MenuTmpTexts)
                        {
                            var tf = stockRoot.Find(kv.Key);
                            var tmp = tf != null ? tf.GetComponent<TextMeshPro>() : null;
                            if (tmp != null) tmp.text = kv.Value ?? string.Empty;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(entry.CounterRelPath) && entry.CounterColliderFsm != null)
                {
                    var counterTf = go.transform.Find(entry.CounterRelPath);
                    if (counterTf != null)
                        FsmSnapshotter.RestoreGameObject(counterTf.gameObject, entry.CounterColliderFsm, restoreActiveState: true, restoreFsmActiveState: true);
                }
            }
        }

        private static void CaptureSubtreeState(Transform root, Transform cur, ShopRoomStock entry, int maxDepth)
        {
            if (cur == null || maxDepth <= 0) return;
            for (int i = 0; i < cur.childCount; i++)
            {
                var child = cur.GetChild(i);
                if (child == null) continue;
                string rel = SceneCache.GetRelativePath(root, child);
                if (!string.IsNullOrEmpty(rel))
                {
                    entry.StockNodeActives[rel] = child.gameObject.activeSelf;

                    var fsms = child.GetComponents<PlayMakerFSM>();
                    if (fsms != null && fsms.Length > 0 && !ShopStockPolicy.IsShopCounterColliderName(child.name))
                    {
                        entry.NestedStockFsms ??= new Dictionary<string, FsmObjectSnapshot>(StringComparer.Ordinal);
                        entry.NestedStockFsms[rel] = FsmSnapshotter.CaptureGameObject(child.gameObject, captureActiveSelf: true);
                    }

                    if (rel.IndexOf("Physical Menu", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var tmp = child.GetComponent<TextMeshPro>();
                        if (tmp != null && !string.IsNullOrEmpty(tmp.text))
                        {
                            entry.MenuTmpTexts ??= new Dictionary<string, string>(StringComparer.Ordinal);
                            entry.MenuTmpTexts[rel] = tmp.text;
                        }
                    }
                }
                CaptureSubtreeState(root, child, entry, maxDepth - 1);
            }
        }
    }

    /// <summary>
    /// Refreshes Pump Room water-level visuals and Boiler Room duct states from Global Persitent Manager.
    /// </summary>
    internal sealed class PumpAndBoilerVisualOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/pump_boiler";

        private sealed class PumpBoilerData
        {
            public int ReservoirLevel { get; set; }
            public int PoolLevel { get; set; }
            public int AquariumLevel { get; set; }
            public int GreenhouseLevel { get; set; }
            public int KitchenLevel { get; set; }
            public int WellLevel { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            return new PumpBoilerData
            {
                ReservoirLevel = FsmHelper.GetFsmInt("/Global Persitent Manager", "Reservoir Level", false) ?? 0,
                PoolLevel = FsmHelper.GetFsmInt("/Global Persitent Manager", "Pool Level", false) ?? 0,
                AquariumLevel = FsmHelper.GetFsmInt("/Global Persitent Manager", "Aquarium Level", false) ?? 0,
                GreenhouseLevel = FsmHelper.GetFsmInt("/Global Persitent Manager", "Greenhouse Level", false) ?? 0,
                KitchenLevel = FsmHelper.GetFsmInt("/Global Persitent Manager", "Kitchen Level", false) ?? 0,
                WellLevel = FsmHelper.GetFsmInt("/Global Persitent Manager", "Well Level", false) ?? 0
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<PumpBoilerData>(QuickSaveJson.Options);
            if (data != null)
            {
                SyncWaterVar("Reservoir Level", data.ReservoirLevel);
                SyncWaterVar("Pool Level", data.PoolLevel);
                SyncWaterVar("Aquarium Level", data.AquariumLevel);
                SyncWaterVar("Greenhouse Level", data.GreenhouseLevel);
                SyncWaterVar("Kitchen Level", data.KitchenLevel);
                SyncWaterVar("Well Level", data.WellLevel);
            }
            // Trigger The Pump refresh event after BOTH Global Persitent Manager and The Pump have matching levels
            FsmHelper.SendEvent("/__SYSTEM/The Pump", "Update");
        }

        private static void SyncWaterVar(string varName, int value)
        {
            FsmHelper.SetFsmInt("/Global Persitent Manager", varName, value);
            var pumpGo = SceneCache.FindByPath("/__SYSTEM/The Pump");
            var pumpFsm = FsmHelper.FindFsm(pumpGo);
            if (pumpFsm != null)
                FsmVarCI.SetInt(pumpFsm, varName, value);
        }
    }

    /// <summary>
    /// Restores Freezer frozen-currency HUD state if Freezer is drafted in the manor,
    /// preventing Freezer's Begin FSM from re-freezing 0 gems/gold on QuickLoad.
    /// </summary>
    internal sealed class FreezerOverlayOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/freezer_hud";

        private sealed class FreezerData
        {
            public bool FreezerDrafted { get; set; }
            public string RoomKey { get; set; }
            public int DayFreezerGems { get; set; }
            public int DayFreezerGold { get; set; }
            public int RoomFreezerGems { get; set; }
            public int RoomFreezerGold { get; set; }
            public string GemsState { get; set; }
            public string GoldState { get; set; }
            public float TemperatureFloat { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            string roomKey = null;
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                if (string.Equals(doc.Layout.Rooms[i].EngineName, "FREEZER", StringComparison.OrdinalIgnoreCase))
                {
                    roomKey = doc.Layout.Rooms[i].Key;
                    break;
                }
            }
            if (roomKey == null) return null;

            int roomGems = 0, roomGold = 0;
            if (liveRoomsByKey.TryGetValue(roomKey, out var freezerGo) && freezerGo != null)
            {
                var rf = FsmHelper.FindFsm(freezerGo);
                if (rf != null)
                {
                    roomGems = FsmVarCI.GetInt(rf, "freezer Gems");
                    roomGold = FsmVarCI.GetInt(rf, "freezer Gold");
                }
            }

            var gemsFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/__SYSTEM/HUD/Gems"));
            var goldFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/__SYSTEM/HUD/Gold"));
            var tempFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/__SYSTEM/HUD/Steps/Step Time delete (and gloabl variable)"));

            return new FreezerData
            {
                FreezerDrafted = true,
                RoomKey = roomKey,
                DayFreezerGems = FsmHelper.GetFsmInt("/DAY", "Freezer Gems", false) ?? 0,
                DayFreezerGold = FsmHelper.GetFsmInt("/DAY", "Freezer Gold", false) ?? 0,
                RoomFreezerGems = roomGems,
                RoomFreezerGold = roomGold,
                GemsState = gemsFsm?.ActiveStateName ?? string.Empty,
                GoldState = goldFsm?.ActiveStateName ?? string.Empty,
                TemperatureFloat = FsmVarCI.GetFloat(tempFsm, "temperature Float")
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<FreezerData>(QuickSaveJson.Options);
            if (data == null || !data.FreezerDrafted) return;

            FsmHelper.SetFsmInt("/DAY", "Freezer Gems", data.DayFreezerGems);
            FsmHelper.SetFsmInt("/DAY", "Freezer Gold", data.DayFreezerGold);

            if (!string.IsNullOrEmpty(data.RoomKey) && placedRoomsByKey.TryGetValue(data.RoomKey, out var freezerGo) && freezerGo != null)
            {
                var rf = FsmHelper.FindFsm(freezerGo);
                if (rf != null)
                {
                    FsmVarCI.SetInt(rf, "freezer Gems", data.RoomFreezerGems);
                    FsmVarCI.SetInt(rf, "freezer Gold", data.RoomFreezerGold);
                }
            }

            var tempFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/__SYSTEM/HUD/Steps/Step Time delete (and gloabl variable)"));
            FsmVarCI.SetFloat(tempFsm, "temperature Float", data.TemperatureFloat);

            // Keep Gem/Gold managers in their saved frozen states if they were frozen
            if (!string.IsNullOrEmpty(data.GemsState))
            {
                var gemsFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/__SYSTEM/HUD/Gems"));
                if (gemsFsm != null) FsmSnapshotter.RestoreFsmStateSafe(gemsFsm, data.GemsState);
            }
            if (!string.IsNullOrEmpty(data.GoldState))
            {
                var goldFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/__SYSTEM/HUD/Gold"));
                if (goldFsm != null) FsmSnapshotter.RestoreFsmStateSafe(goldFsm, data.GoldState);
            }
        }
    }

    /// <summary>
    /// Ensures Laboratory experiment active-flag, End of Day Data strings/triggers, and the
    /// Blueprint screen's purple EXPERIMENT MENU Post-It Note (CAUSE, EFFECT, UNTESTED/SUCCESS TEXT)
    /// are fully restored on QuickLoad.
    /// </summary>
    internal sealed class LaboratoryUiOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/lab_experiment";

        private const string ExperimentMenuPath = "/UI OVERLAY CAM/MENU/Blue Print /EXPERIMENT MENU";
        private const string CauseTmpPath = ExperimentMenuPath + "/Post It Note/CAUSE";
        private const string EffectTmpPath = ExperimentMenuPath + "/Post It Note/EFFECT";
        private const string UntestedPath = ExperimentMenuPath + "/Post It Note/UNTESTED TEXT";
        private const string SuccessPath = ExperimentMenuPath + "/Post It Note/SUCCESS TEXT";

        private sealed class LabData
        {
            public bool ExperimentToday { get; set; }
            public int ExperimentTriggers { get; set; }
            public string CauseText { get; set; }
            public string EffectText { get; set; }
            public string SuccessText { get; set; }
            public bool MenuActive { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            bool active = FsmHelper.GetFsmBool("/Global Manager", "experiment today") ?? false;
            var menuGo = SceneCache.FindByPath(ExperimentMenuPath, useCache: false);
            bool menuActive = menuGo != null && menuGo.activeSelf;
            if (!active && !menuActive) return null;

            string cause = menuActive ? ReadTmp(CauseTmpPath) : string.Empty;
            if (string.IsNullOrEmpty(cause))
                cause = FsmHelper.GetFsmString("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Cause Text") ?? string.Empty;

            string effect = menuActive ? ReadTmp(EffectTmpPath) : string.Empty;
            if (string.IsNullOrEmpty(effect))
                effect = FsmHelper.GetFsmString("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Effect Text") ?? string.Empty;

            var successGo = SceneCache.FindByPath(SuccessPath, useCache: false);
            string successText = (successGo != null && successGo.activeSelf) ? ReadTmp(SuccessPath) : string.Empty;

            return new LabData
            {
                ExperimentToday = active || menuActive,
                ExperimentTriggers = FsmHelper.GetFsmInt("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Experiment Triggers", false) ?? 0,
                CauseText = cause,
                EffectText = effect,
                SuccessText = successText,
                MenuActive = menuActive
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<LabData>(QuickSaveJson.Options);
            if (data == null || !data.ExperimentToday) return;

            FsmHelper.SetFsmBool("/Global Manager", "experiment today", true);
            FsmHelper.SetFsmBool("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "experiment today", true);
            FsmHelper.SetFsmInt("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Experiment Triggers", data.ExperimentTriggers);
            if (!string.IsNullOrEmpty(data.CauseText))
                FsmHelper.SetFsmString("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Cause Text", data.CauseText);
            if (!string.IsNullOrEmpty(data.EffectText))
                FsmHelper.SetFsmString("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Effect Text", data.EffectText);

            var menuGo = SceneCache.FindByPath(ExperimentMenuPath, useCache: false);
            if (menuGo != null)
            {
                if (!menuGo.activeSelf)
                    menuGo.SetActive(true);

                if (!string.IsNullOrEmpty(data.CauseText))
                    WriteTmp(CauseTmpPath, data.CauseText);
                if (!string.IsNullOrEmpty(data.EffectText))
                    WriteTmp(EffectTmpPath, data.EffectText);

                bool hasTriggers = data.ExperimentTriggers > 0 || !string.IsNullOrEmpty(data.SuccessText);
                var untestedGo = SceneCache.FindByPath(UntestedPath, useCache: false);
                if (untestedGo != null && untestedGo.activeSelf != !hasTriggers)
                    untestedGo.SetActive(!hasTriggers);

                var successGo = SceneCache.FindByPath(SuccessPath, useCache: false);
                if (successGo != null)
                {
                    if (successGo.activeSelf != hasTriggers)
                        successGo.SetActive(hasTriggers);
                    if (hasTriggers)
                    {
                        string text = !string.IsNullOrEmpty(data.SuccessText)
                            ? data.SuccessText
                            : $"TRIGGERED {data.ExperimentTriggers} {(data.ExperimentTriggers == 1 ? "TIME" : "TIMES")}";
                        WriteTmp(SuccessPath, text);
                    }
                }
            }
        }

        private static string ReadTmp(string path)
        {
            var go = SceneCache.FindByPath(path, useCache: false);
            var tmp = go != null ? go.GetComponent<TextMeshPro>() : null;
            return tmp != null ? (tmp.text ?? string.Empty) : string.Empty;
        }

        private static void WriteTmp(string path, string text)
        {
            var go = SceneCache.FindByPath(path, useCache: false);
            var tmp = go != null ? go.GetComponent<TextMeshPro>() : null;
            if (tmp != null) tmp.text = text;
        }
    }

    /// <summary>
    /// Preserves exact in-game clock time (/DAY/SYNKA PROJECT + /DAY/GAME CLOCK) and V-Mode (/DAY/V BOOL),
    /// offsetting baseline CLOCK so SYNKA PROJECT keeps ticking smoothly from the exact saved time of day.
    /// </summary>
    internal sealed class ClockAndTimeOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/clock_time";

        private sealed class ClockData
        {
            public float SynkaClock { get; set; }
            public float SynkaHour { get; set; }
            public float TempHour { get; set; }
            public float RankAdd { get; set; }
            public bool SynkaPause { get; set; }
            public float GameClock { get; set; }
            public float DayClock { get; set; }
            public bool VetBool { get; set; }
            public int VetPoints { get; set; }
            public int VetTime { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            var synkaFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/DAY/SYNKA PROJECT"));
            var gcFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/DAY/GAME CLOCK"));
            var vFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/DAY/V BOOL"));
            var gpmFsm = FsmHelper.FindFsm(SceneCache.GlobalPersistentGo);

            return new ClockData
            {
                SynkaClock = FsmVarCI.GetFloat(synkaFsm, "synka CLOCK"),
                SynkaHour = FsmVarCI.GetFloat(synkaFsm, "synka HOUR", 8f),
                TempHour = FsmVarCI.GetFloat(synkaFsm, "temp HOUR"),
                RankAdd = FsmVarCI.GetFloat(synkaFsm, "rank ADD"),
                SynkaPause = FsmVarCI.GetBool(synkaFsm, "synka PAUSE"),
                GameClock = FsmVarCI.GetFloat(gcFsm, "game CLOCK", FsmVarCI.GetFloat(gpmFsm, "GAME CLOCK")),
                DayClock = FsmVarCI.GetFloat(gcFsm, "day CLOCK"),
                VetBool = FsmVarCI.GetBool(vFsm, "vet Bool"),
                VetPoints = FsmVarCI.GetInt(vFsm, "vet points"),
                VetTime = FsmVarCI.GetInt(vFsm, "vet time")
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<ClockData>(QuickSaveJson.Options);
            if (data == null) return;

            // 1. Restore /DAY/SYNKA PROJECT by compensating baseline CLOCK for fresh scene Time.timeSinceLevelLoad
            var synkaFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/DAY/SYNKA PROJECT"));
            if (synkaFsm != null && data.SynkaClock > 0.1f)
            {
                float currentRt = FsmVarCI.GetFloat(synkaFsm, "realtime CLOCK", Time.timeSinceLevelLoad);
                float mult = FsmVarCI.GetFloat(synkaFsm, "time MULTIPLIER", 8f);
                float neededBaseline = data.SynkaClock - (currentRt * mult) - data.RankAdd;

                FsmVarCI.SetFloat(synkaFsm, "baseline CLOCK", neededBaseline);
                FsmVarCI.SetFloat(synkaFsm, "baseline CLOCK 2", neededBaseline);
                FsmVarCI.SetFloat(synkaFsm, "rank ADD", data.RankAdd);
                FsmVarCI.SetFloat(synkaFsm, "clock ADD", data.SynkaClock);
                FsmVarCI.SetFloat(synkaFsm, "synka CLOCK", data.SynkaClock);
                FsmVarCI.SetFloat(synkaFsm, "synka HOUR", data.SynkaHour);
                FsmVarCI.SetFloat(synkaFsm, "temp HOUR", data.TempHour);
                FsmVarCI.SetBool(synkaFsm, "synka PAUSE", data.SynkaPause);
            }

            // 2. Restore /DAY/GAME CLOCK so total run timer continues seamlessly from savedGameClock
            var gcFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/DAY/GAME CLOCK"));
            if (gcFsm != null && data.GameClock > 0.1f)
            {
                float curDay = FsmVarCI.GetFloat(gcFsm, "day CLOCK");
                FsmVarCI.SetFloat(gcFsm, "game CLOCK LOAD", data.GameClock - curDay);
                FsmVarCI.SetFloat(gcFsm, "game CLOCK", data.GameClock);
            }

            var gpmFsm = FsmHelper.FindFsm(SceneCache.GlobalPersistentGo);
            if (gpmFsm != null && data.GameClock > 0.1f)
                FsmVarCI.SetFloat(gpmFsm, "GAME CLOCK", data.GameClock);

            // 3. Restore /DAY/V BOOL (V-Mode / Veteran state)
            var vGo = SceneCache.FindByPath("/DAY/V BOOL");
            var vFsm = FsmHelper.FindFsm(vGo);
            if (vFsm != null)
            {
                FsmVarCI.SetBoolAll(vFsm, "vet Bool", data.VetBool);
                FsmVarCI.SetInt(vFsm, "vet points", data.VetPoints);
                FsmVarCI.SetInt(vFsm, "vet time", data.VetTime);
                if (data.VetBool && vGo != null && vGo.activeSelf && !string.Equals(vFsm.ActiveStateName, "Veteran On", StringComparison.Ordinal))
                    vFsm.SendEvent("Event 8");
            }
        }
    }

    /// <summary>
    /// Tracks mid-day mutations to /__SYSTEM/The Room Engines/* (Upgrade Disk swaps, Armory Axe
    /// GEM COST removal, Conservatory / Gear Wrench rarity shifts) against a lightweight ZERO STAR
    /// baseline, serializing only engines that actually changed during the day and re-applying
    /// upgraded floorplan textures from matching upgraded child engines on QuickLoad.
    /// </summary>
    public sealed class RoomEngineStateOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/room_engines";

        private sealed class EngineEntry
        {
            public string EngineName { get; set; }
            public int GemCost { get; set; }
            public string Rarity { get; set; }
            public int RarityOverride { get; set; }
            public bool PoolRemoval { get; set; }
            public bool RarityOverrideIgnore { get; set; }
            public string RoomName { get; set; }
            public string Headline { get; set; }
            public string TypeText { get; set; }
            public string Description { get; set; }
            public string PrefabName { get; set; }
            public string UpgradedChildEngineName { get; set; }
        }

        private sealed class RoomEnginesPayload
        {
            public List<EngineEntry> ChangedEngines { get; set; } = new List<EngineEntry>();
        }

        private static readonly Dictionary<string, EngineEntry> _dayStartBaseline
            = new Dictionary<string, EngineEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] TextureVarNames =
        {
            "NORTH", "EAST", "SOUTH", "WEST",
            "NORTH_textless", "EAST_textless", "SOUTH_textless", "WEST_textless",
            "Floor Plan"
        };

        public static void ResetBaseline() => _dayStartBaseline.Clear();

        public static void CaptureBaseline()
        {
            if (_dayStartBaseline.Count > 0) return;
            var root = SceneCache.RoomEnginesGo;
            if (root == null) return;

            for (int i = 0; i < root.transform.childCount; i++)
            {
                var ch = root.transform.GetChild(i);
                if (ch == null) continue;
                var entry = ReadEngineEntry(ch, includeUpgradeChildMatch: false);
                if (entry != null)
                    _dayStartBaseline[entry.EngineName] = entry;
            }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            var root = SceneCache.RoomEnginesGo;
            if (root == null) return null;

            var payload = new RoomEnginesPayload();
            for (int i = 0; i < root.transform.childCount; i++)
            {
                var ch = root.transform.GetChild(i);
                if (ch == null) continue;

                var cur = ReadEngineEntry(ch, includeUpgradeChildMatch: true);
                if (cur == null) continue;

                if (_dayStartBaseline.TryGetValue(cur.EngineName, out var baseEntry) && EntriesEqual(baseEntry, cur))
                    continue;

                if (_dayStartBaseline.Count == 0)
                    continue;

                payload.ChangedEngines.Add(cur);
            }

            return payload.ChangedEngines.Count > 0 ? payload : null;
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<RoomEnginesPayload>(QuickSaveJson.Options);
            if (data?.ChangedEngines == null || data.ChangedEngines.Count == 0) return;

            var root = SceneCache.RoomEnginesGo;
            if (root == null) return;

            for (int i = 0; i < data.ChangedEngines.Count; i++)
            {
                var e = data.ChangedEngines[i];
                if (e == null || string.IsNullOrEmpty(e.EngineName)) continue;

                var engTf = root.transform.Find(e.EngineName);
                var fsm = engTf != null ? FsmHelper.FindFsm(engTf.gameObject) : null;
                if (fsm?.FsmVariables == null) continue;

                SetIntIfExists(fsm, "GEM COST", e.GemCost);
                SetStringIfExists(fsm, "RARITY", e.Rarity);
                SetIntIfExists(fsm, "RARITY OVERRIDE", e.RarityOverride);
                SetBoolIfExists(fsm, "POOL REMOVAL", e.PoolRemoval);
                SetBoolIfExists(fsm, "RARITY OVERRIDE IGNORE", e.RarityOverrideIgnore);
                SetStringIfExists(fsm, "ROOM NAME", e.RoomName);
                SetStringIfExists(fsm, "HEADLINE", e.Headline);
                SetStringIfExists(fsm, "TYPE", e.TypeText);
                SetStringIfExists(fsm, "DESCRIPTION", e.Description);

                if (!string.IsNullOrEmpty(e.PrefabName))
                {
                    var rp = fsm.FsmVariables.FindFsmGameObject("Room Prefab");
                    var rpr = fsm.FsmVariables.FindFsmGameObject("RoomPrefabRef");
                    var currentPrefab = rp?.Value ?? rpr?.Value;
                    string currentPrefabName = currentPrefab != null ? DraftVariantTracker.StripCloneSuffix(currentPrefab.name) : string.Empty;
                    bool currentValid = FsmSnapshotter.IsValidRoomPrefab(currentPrefab);

                    if (PrefabResolutionPolicy.ShouldReplaceRoomEnginePrefab(currentPrefabName, currentValid, e.PrefabName))
                    {
                        GameObject prefab = null;

                        // Prefer direct canonical reference from the upgraded child engine when available
                        if (!string.IsNullOrEmpty(e.UpgradedChildEngineName))
                        {
                            var childTf = engTf.Find(e.UpgradedChildEngineName);
                            var childFsm = childTf != null ? FsmHelper.FindFsm(childTf.gameObject) : null;
                            var childPrefab = childFsm?.FsmVariables?.FindFsmGameObject("Room Prefab")?.Value
                                ?? childFsm?.FsmVariables?.FindFsmGameObject("RoomPrefabRef")?.Value;
                            if (childPrefab != null && FsmSnapshotter.IsValidRoomPrefab(childPrefab) &&
                                string.Equals(DraftVariantTracker.StripCloneSuffix(childPrefab.name), e.PrefabName, StringComparison.OrdinalIgnoreCase))
                            {
                                prefab = childPrefab;
                            }
                        }

                        if (prefab == null)
                            prefab = FsmSnapshotter.ResolveRoomPrefabByName(e.PrefabName);

                        if (prefab != null)
                        {
                            if (rp != null) rp.Value = prefab;
                            if (rpr != null) rpr.Value = prefab;
                        }
                    }
                }

                // If upgraded mid-day via Upgrade Disk, also copy upgraded textures (NORTH/EAST/SOUTH/WEST)
                // from the matching upgraded child engine under /__SYSTEM/The Room Engines/<ENG>/<CHILD>
                if (!string.IsNullOrEmpty(e.UpgradedChildEngineName))
                {
                    var childTf = engTf.Find(e.UpgradedChildEngineName);
                    var childFsm = childTf != null ? FsmHelper.FindFsm(childTf.gameObject) : null;
                    if (childFsm?.FsmVariables != null)
                    {
                        for (int t = 0; t < TextureVarNames.Length; t++)
                        {
                            string tn = TextureVarNames[t];
                            var srcTex = childFsm.FsmVariables.FindFsmTexture(tn)?.Value;
                            var dstTex = fsm.FsmVariables.FindFsmTexture(tn);
                            if (srcTex != null && dstTex != null)
                                dstTex.Value = srcTex;
                        }

                        // Refresh Blueprint Map Tile textures for any post-upgrade copy drafted after the Upgrade Disk
                        if (doc?.Layout?.Rooms != null)
                        {
                            for (int r = 0; r < doc.Layout.Rooms.Count; r++)
                            {
                                var sr = doc.Layout.Rooms[r];
                                if (sr == null || sr.IsOuterRoom) continue;
                                if (!string.Equals(sr.EngineName, e.EngineName, StringComparison.OrdinalIgnoreCase)) continue;
                                if (sr.UpgradeLevelAtDraft <= 0) continue;

                                int tileIdx = new ManorPosition(sr.Rank, sr.Column).TileIndex;
                                if (tileIdx < 1 || tileIdx > 46) continue;
                                string dirVar = sr.Rotation switch
                                {
                                    Rotation.Rotate0 => "NORTH",
                                    Rotation.Rotate90 => "EAST",
                                    Rotation.Rotate180 => "SOUTH",
                                    Rotation.Rotate270 => "WEST",
                                    _ => "NORTH"
                                };
                                var newTex = fsm.FsmVariables.FindFsmTexture(dirVar)?.Value;
                                var mapTileGo = SceneCache.FindByPath($"__SYSTEM/THE GRID/Tile {tileIdx}/Map Tile {tileIdx}");
                                var mr = mapTileGo != null ? mapTileGo.GetComponent<MeshRenderer>() : null;
                                if (newTex != null && mr != null)
                                    mr.material.mainTexture = newTex;
                            }
                        }
                    }
                }
            }
        }

        private static EngineEntry ReadEngineEntry(Transform engTf, bool includeUpgradeChildMatch)
        {
            var fsm = FsmHelper.FindFsm(engTf.gameObject);
            var vars = fsm?.FsmVariables;
            if (vars == null) return null;

            var roomNameVar = vars.FindFsmString("ROOM NAME");
            if (roomNameVar == null) return null;

            var prefabGo = vars.FindFsmGameObject("Room Prefab")?.Value
                ?? vars.FindFsmGameObject("RoomPrefabRef")?.Value;

            var entry = new EngineEntry
            {
                EngineName = engTf.name,
                GemCost = vars.FindFsmInt("GEM COST")?.Value ?? 0,
                Rarity = vars.FindFsmString("RARITY")?.Value ?? string.Empty,
                RarityOverride = vars.FindFsmInt("RARITY OVERRIDE")?.Value ?? 0,
                PoolRemoval = vars.FindFsmBool("POOL REMOVAL")?.Value ?? false,
                RarityOverrideIgnore = vars.FindFsmBool("RARITY OVERRIDE IGNORE")?.Value ?? false,
                RoomName = roomNameVar.Value ?? string.Empty,
                Headline = vars.FindFsmString("HEADLINE")?.Value ?? string.Empty,
                TypeText = vars.FindFsmString("TYPE")?.Value ?? string.Empty,
                Description = vars.FindFsmString("DESCRIPTION")?.Value ?? string.Empty,
                PrefabName = prefabGo != null ? DraftVariantTracker.StripCloneSuffix(prefabGo.name) : string.Empty
            };

            if (includeUpgradeChildMatch && engTf.childCount > 0)
            {
                for (int c = 0; c < engTf.childCount; c++)
                {
                    var child = engTf.GetChild(c);
                    var cf = child != null ? FsmHelper.FindFsm(child.gameObject) : null;
                    if (cf?.FsmVariables == null) continue;
                    string cRoomName = cf.FsmVariables.FindFsmString("ROOM NAME")?.Value ?? string.Empty;
                    string cDesc = cf.FsmVariables.FindFsmString("DESCRIPTION")?.Value ?? string.Empty;
                    if ((!string.IsNullOrEmpty(cRoomName) && string.Equals(cRoomName, entry.RoomName, StringComparison.Ordinal) &&
                         string.Equals(cDesc, entry.Description, StringComparison.Ordinal)) ||
                        (!string.IsNullOrEmpty(cDesc) && string.Equals(cDesc, entry.Description, StringComparison.Ordinal)))
                    {
                        entry.UpgradedChildEngineName = child.name;
                        break;
                    }
                }
            }

            return entry;
        }

        private static bool EntriesEqual(EngineEntry a, EngineEntry b)
        {
            return a.GemCost == b.GemCost
                && a.RarityOverride == b.RarityOverride
                && a.PoolRemoval == b.PoolRemoval
                && a.RarityOverrideIgnore == b.RarityOverrideIgnore
                && string.Equals(a.Rarity, b.Rarity, StringComparison.Ordinal)
                && string.Equals(a.RoomName, b.RoomName, StringComparison.Ordinal)
                && string.Equals(a.Headline, b.Headline, StringComparison.Ordinal)
                && string.Equals(a.TypeText, b.TypeText, StringComparison.Ordinal)
                && string.Equals(a.Description, b.Description, StringComparison.Ordinal)
                && string.Equals(a.PrefabName, b.PrefabName, StringComparison.Ordinal);
        }

        private static void SetIntIfExists(PlayMakerFSM fsm, string name, int val)
        {
            var v = fsm.FsmVariables.FindFsmInt(name);
            if (v != null) v.Value = val;
        }

        private static void SetBoolIfExists(PlayMakerFSM fsm, string name, bool val)
        {
            var v = fsm.FsmVariables.FindFsmBool(name);
            if (v != null) v.Value = val;
        }

        private static void SetStringIfExists(PlayMakerFSM fsm, string name, string val)
        {
            var v = fsm.FsmVariables.FindFsmString(name);
            if (v != null && val != null) v.Value = val;
        }
    }

    /// <summary>
    /// Preserves Rotunda's rotated Blueprint Map Tile facing direction (which Tile Rotator mutates
    /// independently of the outer room's initial rotation) and Billiard Room's DartsStageManager
    /// solution state across back-to-main-menu QuickLoad.
    /// </summary>
    internal sealed class SpecialRoomVisualsOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/special_rooms";

        private sealed class SpecialRoomData
        {
            public string RotundaKey { get; set; }
            public int RotundaTileIndex { get; set; }
            public string RotundaMapDirection { get; set; }
            public string BilliardKey { get; set; }
            public int? DartsSolution { get; set; }
            public int? DartsStage { get; set; }
        }

        private static readonly string[] DirVars = { "NORTH", "EAST", "SOUTH", "WEST" };

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            var data = new SpecialRoomData();
            bool hasAny = false;

            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                var r = doc.Layout.Rooms[i];
                if (!liveRoomsByKey.TryGetValue(r.Key, out var go) || go == null) continue;

                if (string.Equals(r.EngineName, "ROTUNDA", StringComparison.OrdinalIgnoreCase))
                {
                    int tileIdx = new ManorPosition(r.Rank, r.Column).TileIndex;
                    string dir = DetectRotundaMapDirection(tileIdx);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        data.RotundaKey = r.Key;
                        data.RotundaTileIndex = tileIdx;
                        data.RotundaMapDirection = dir;
                        hasAny = true;
                    }
                }
                else if (string.Equals(r.EngineName, "BILLIARD ROOM", StringComparison.OrdinalIgnoreCase))
                {
                    var dsTf = go.transform.Find("_GAMEPLAY/Dartboard/Dartboard System");
                    if (dsTf != null && TryReadDartsState(dsTf.gameObject, out int sol, out int stage))
                    {
                        data.BilliardKey = r.Key;
                        data.DartsSolution = sol;
                        data.DartsStage = stage;
                        hasAny = true;
                    }
                }
            }

            return hasAny ? data : null;
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<SpecialRoomData>(QuickSaveJson.Options);
            if (data == null) return;

            if (!string.IsNullOrEmpty(data.RotundaMapDirection) && data.RotundaTileIndex >= 1 && data.RotundaTileIndex <= 46)
            {
                var engTf = SceneCache.RoomEnginesGo != null ? SceneCache.RoomEnginesGo.transform.Find("ROTUNDA") : null;
                var engFsm = engTf != null ? FsmHelper.FindFsm(engTf.gameObject) : null;
                var tex = engFsm?.FsmVariables?.FindFsmTexture(data.RotundaMapDirection)?.Value;
                var mapTileGo = SceneCache.FindByPath($"__SYSTEM/THE GRID/Tile {data.RotundaTileIndex}/Map Tile {data.RotundaTileIndex}");
                var mr = mapTileGo != null ? mapTileGo.GetComponent<MeshRenderer>() : null;
                if (tex != null && mr != null)
                    mr.material.mainTexture = tex;
            }

            if (!string.IsNullOrEmpty(data.BilliardKey) && data.DartsSolution.HasValue &&
                placedRoomsByKey.TryGetValue(data.BilliardKey, out var bGo) && bGo != null)
            {
                var dsTf = bGo.transform.Find("_GAMEPLAY/Dartboard/Dartboard System");
                if (dsTf != null)
                    TryWriteDartsState(dsTf.gameObject, data.DartsSolution.Value, data.DartsStage);
            }
        }

        private static string DetectRotundaMapDirection(int tileIdx)
        {
            if (tileIdx < 1 || tileIdx > 46) return null;
            var mapTileGo = SceneCache.FindByPath($"__SYSTEM/THE GRID/Tile {tileIdx}/Map Tile {tileIdx}");
            var mr = mapTileGo != null ? mapTileGo.GetComponent<MeshRenderer>() : null;
            var liveTex = mr != null && mr.material != null ? mr.material.mainTexture : null;
            if (liveTex == null) return null;

            var engTf = SceneCache.RoomEnginesGo != null ? SceneCache.RoomEnginesGo.transform.Find("ROTUNDA") : null;
            var engFsm = engTf != null ? FsmHelper.FindFsm(engTf.gameObject) : null;
            if (engFsm?.FsmVariables == null) return null;

            for (int d = 0; d < DirVars.Length; d++)
            {
                var cand = engFsm.FsmVariables.FindFsmTexture(DirVars[d])?.Value;
                if (cand != null && (cand.Pointer == liveTex.Pointer || string.Equals(cand.name, liveTex.name, StringComparison.Ordinal)))
                    return DirVars[d];
            }
            return null;
        }

        private static bool TryReadDartsState(GameObject dsGo, out int solution, out int stage)
        {
            solution = 0;
            stage = 0;
            try
            {
                var mbs = dsGo.GetComponents<MonoBehaviour>();
                if (mbs == null) return false;
                for (int i = 0; i < mbs.Length; i++)
                {
                    var mb = mbs[i];
                    if (mb == null) continue;
                    var t = mb.GetType();
                    if (!string.Equals(t.Name, "DartsStageManager", StringComparison.Ordinal)) continue;

                    var solProp = t.GetProperty("CurrentSolution", BindingFlags.Public | BindingFlags.Instance);
                    if (solProp != null && solProp.CanRead && solProp.PropertyType == typeof(int))
                    {
                        solution = (int)solProp.GetValue(mb);
                        var stProp = t.GetProperty("CurrentStage", BindingFlags.Public | BindingFlags.Instance)
                            ?? t.GetProperty("StageIndex", BindingFlags.Public | BindingFlags.Instance);
                        if (stProp != null && stProp.CanRead && stProp.PropertyType == typeof(int))
                            stage = (int)stProp.GetValue(mb);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static void TryWriteDartsState(GameObject dsGo, int solution, int? stage)
        {
            try
            {
                var mbs = dsGo.GetComponents<MonoBehaviour>();
                if (mbs == null) return;
                for (int i = 0; i < mbs.Length; i++)
                {
                    var mb = mbs[i];
                    if (mb == null) continue;
                    var t = mb.GetType();
                    if (!string.Equals(t.Name, "DartsStageManager", StringComparison.Ordinal)) continue;

                    var solProp = t.GetProperty("CurrentSolution", BindingFlags.Public | BindingFlags.Instance);
                    if (solProp != null && solProp.CanWrite && solProp.PropertyType == typeof(int))
                        solProp.SetValue(mb, solution);

                    if (stage.HasValue)
                    {
                        var stProp = t.GetProperty("CurrentStage", BindingFlags.Public | BindingFlags.Instance)
                            ?? t.GetProperty("StageIndex", BindingFlags.Public | BindingFlags.Instance);
                        if (stProp != null && stProp.CanWrite && stProp.PropertyType == typeof(int))
                            stProp.SetValue(mb, stage.Value);
                    }
                    return;
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Case-insensitive PlayMaker FsmVariables helpers (PlayMaker's FindFsm* is case-sensitive).
    /// </summary>
    internal static class FsmVarCI
    {
        public static float GetFloat(PlayMakerFSM fsm, string name, float fallback = 0f)
        {
            var arr = fsm?.FsmVariables?.FloatVariables;
            if (arr == null) return fallback;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return arr[i].Value;
            return fallback;
        }

        public static void SetFloat(PlayMakerFSM fsm, string name, float value)
        {
            var arr = fsm?.FsmVariables?.FloatVariables;
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    arr[i].Value = value;
        }

        public static int GetInt(PlayMakerFSM fsm, string name, int fallback = 0)
        {
            var arr = fsm?.FsmVariables?.IntVariables;
            if (arr == null) return fallback;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return arr[i].Value;
            return fallback;
        }

        public static void SetInt(PlayMakerFSM fsm, string name, int value)
        {
            var arr = fsm?.FsmVariables?.IntVariables;
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    arr[i].Value = value;
        }

        public static bool GetBool(PlayMakerFSM fsm, string name, bool fallback = false)
        {
            var arr = fsm?.FsmVariables?.BoolVariables;
            if (arr == null) return fallback;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return arr[i].Value;
            return fallback;
        }

        public static void SetBool(PlayMakerFSM fsm, string name, bool value)
        {
            var arr = fsm?.FsmVariables?.BoolVariables;
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    arr[i].Value = value;
                    return;
                }
            }
        }

        public static void SetBoolAll(PlayMakerFSM fsm, string name, bool value)
        {
            var arr = fsm?.FsmVariables?.BoolVariables;
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] != null && string.Equals(arr[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    arr[i].Value = value;
        }
    }
}
