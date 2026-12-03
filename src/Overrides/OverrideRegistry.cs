using System;
using System.Collections.Generic;
using System.Text.Json;
using Il2Cpp;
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
            new ClockAndTimeOverride()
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
    /// Parlor edge-case: ensures opened box lid click-blockers and wind-up key slots match
    /// saved state even if iTweens hadn't settled in the baseline diff.
    /// </summary>
    internal sealed class ParlorVisualOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/parlor_boxes";
        private static readonly string[] Colors = { "Blue", "Black", "White" };

        private sealed class ParlorBoxData
        {
            public string RoomKey { get; set; }
            public int Solution { get; set; }
            public bool Correct { get; set; }
            public bool BlueOpen { get; set; }
            public bool BlackOpen { get; set; }
            public bool WhiteOpen { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                var r = doc.Layout.Rooms[i];
                if (!string.Equals(r.EngineName, "PARLOR", StringComparison.OrdinalIgnoreCase)) continue;
                if (!liveRoomsByKey.TryGetValue(r.Key, out var go) || go == null) continue;

                var pg = go.transform.Find("_GAMEPLAY/PARLOR GAME");
                if (pg == null) continue;
                var fsm = FsmHelper.FindFsm(pg.gameObject);

                return new ParlorBoxData
                {
                    RoomKey = r.Key,
                    Solution = fsm?.FsmVariables.FindFsmInt("Solution")?.Value ?? 0,
                    Correct = fsm?.FsmVariables.FindFsmBool("Correct")?.Value ?? false,
                    BlueOpen = IsOpen(pg, "Blue"),
                    BlackOpen = IsOpen(pg, "Black"),
                    WhiteOpen = IsOpen(pg, "White")
                };
            }
            return null;
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<ParlorBoxData>(QuickSaveJson.Options);
            if (data == null || !placedRoomsByKey.TryGetValue(data.RoomKey, out var go) || go == null) return;

            var pg = go.transform.Find("_GAMEPLAY/PARLOR GAME");
            if (pg == null) return;
            var fsm = FsmHelper.FindFsm(pg.gameObject);
            if (fsm != null)
            {
                var sol = fsm.FsmVariables.FindFsmInt("Solution");
                if (sol != null) sol.Value = data.Solution;
                var cor = fsm.FsmVariables.FindFsmBool("Correct");
                if (cor != null) cor.Value = data.Correct;
            }

            if (data.BlueOpen) OpenLid(pg, "Blue");
            if (data.BlackOpen) OpenLid(pg, "Black");
            if (data.WhiteOpen) OpenLid(pg, "White");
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
    /// Preserves randomized-on-draft shop stock (e.g. Commissary Items A..N, partial purchases,
    /// and shop counter collider price/name variables) which otherwise re-roll on fresh room instantiation.
    /// </summary>
    internal sealed class ShopStockOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/shop_stock";

        private static readonly HashSet<string> ShopEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "COMMISSARY", "KITCHEN", "GIFT SHOP", "SHOWROOM", "BOOKSHOP", "LOCKSMITH", "ARMORY"
        };

        private sealed class ShopRoomStock
        {
            public string RoomKey { get; set; }
            public Dictionary<string, bool> StockNodeActives { get; set; } = new Dictionary<string, bool>();
            public FsmObjectSnapshot ItemsForSaleFsm { get; set; }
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
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
            {
                var r = doc.Layout.Rooms[i];
                if (!ShopEngines.Contains(r.EngineName ?? string.Empty)) continue;
                if (!liveRoomsByKey.TryGetValue(r.Key, out var go) || go == null) continue;

                var entry = new ShopRoomStock { RoomKey = r.Key };

                var itemsRoot = go.transform.Find("_GAMEPLAY/ITEMS FOR SALE");
                if (itemsRoot != null)
                {
                    entry.ItemsForSaleFsm = FsmSnapshotter.CaptureGameObject(itemsRoot.gameObject, captureActiveSelf: true);
                    CaptureActivesRecursive(itemsRoot, itemsRoot, entry.StockNodeActives, maxDepth: 3);
                }

                // Capture shop counter collider FSM (e.g. Click Commissary Collider) which stores item 1..4 NAME/PRICE
                var gp = go.transform.Find("_GAMEPLAY");
                if (gp != null)
                {
                    for (int c = 0; c < gp.childCount; c++)
                    {
                        var child = gp.GetChild(c);
                        if (child == null) continue;
                        if (child.name.IndexOf("Click ", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            child.name.IndexOf("Collider", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            entry.CounterRelPath = "_GAMEPLAY/" + child.name;
                            entry.CounterColliderFsm = FsmSnapshotter.CaptureGameObject(child.gameObject, captureActiveSelf: true);
                            break;
                        }
                    }
                }

                if (entry.StockNodeActives.Count > 0 || entry.ItemsForSaleFsm != null || entry.CounterColliderFsm != null)
                    data.Shops.Add(entry);
            }

            return data.Shops.Count > 0 ? data : null;
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<ShopStockData>(QuickSaveJson.Options);
            if (data?.Shops == null) return;

            for (int i = 0; i < data.Shops.Count; i++)
            {
                var entry = data.Shops[i];
                if (entry == null || !placedRoomsByKey.TryGetValue(entry.RoomKey, out var go) || go == null) continue;

                var itemsRoot = go.transform.Find("_GAMEPLAY/ITEMS FOR SALE");
                if (itemsRoot != null)
                {
                    if (entry.ItemsForSaleFsm != null)
                        FsmSnapshotter.RestoreGameObject(itemsRoot.gameObject, entry.ItemsForSaleFsm, restoreActiveState: true, restoreFsmActiveState: true);

                    if (entry.StockNodeActives != null)
                    {
                        foreach (var kv in entry.StockNodeActives)
                        {
                            var tf = itemsRoot.Find(kv.Key);
                            if (tf != null && tf.gameObject.activeSelf != kv.Value)
                                tf.gameObject.SetActive(kv.Value);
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

        private static void CaptureActivesRecursive(Transform root, Transform cur, Dictionary<string, bool> outMap, int maxDepth)
        {
            if (cur == null || maxDepth <= 0) return;
            for (int i = 0; i < cur.childCount; i++)
            {
                var child = cur.GetChild(i);
                if (child == null) continue;
                string rel = SceneCache.GetRelativePath(root, child);
                if (!string.IsNullOrEmpty(rel))
                    outMap[rel] = child.gameObject.activeSelf;
                CaptureActivesRecursive(root, child, outMap, maxDepth - 1);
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
    /// Ensures Laboratory experiment active-flag and trigger count stay synchronized with End of Day Data.
    /// </summary>
    internal sealed class LaboratoryUiOverride : IQuickSaveOverride
    {
        public string Id => "vanilla/lab_experiment";

        private sealed class LabData
        {
            public bool ExperimentToday { get; set; }
            public int ExperimentTriggers { get; set; }
            public string CauseText { get; set; }
            public string EffectText { get; set; }
        }

        public object Capture(QuickSaveDocument doc, Dictionary<string, GameObject> liveRoomsByKey)
        {
            bool active = FsmHelper.GetFsmBool("/Global Manager", "experiment today") ?? false;
            if (!active) return null;

            return new LabData
            {
                ExperimentToday = true,
                ExperimentTriggers = FsmHelper.GetFsmInt("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Experiment Triggers", false) ?? 0,
                CauseText = FsmHelper.GetFsmString("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Cause Text") ?? string.Empty,
                EffectText = FsmHelper.GetFsmString("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Effect Text") ?? string.Empty
            };
        }

        public void Restore(JsonElement payload, QuickSaveDocument doc, Dictionary<string, GameObject> placedRoomsByKey)
        {
            var data = payload.Deserialize<LabData>(QuickSaveJson.Options);
            if (data == null || !data.ExperimentToday) return;

            FsmHelper.SetFsmBool("/Global Manager", "experiment today", true);
            FsmHelper.SetFsmInt("/DAY/SAVE SYSTEM/StatsLogger/End of Day Data", "Experiment Triggers", data.ExperimentTriggers);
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
