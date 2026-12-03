using System;
using System.Collections.Generic;
using System.IO;
using MelonLoader;
using YggBpQuickSave.Config;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.UI;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.DebugUtils
{
    /// <summary>
    /// Single-expression static helpers callable from runtime C# consoles or automated
    /// test harnesses for end-to-end QuickSave/QuickLoad verification.
    /// </summary>
    public static class QuickSaveTestHooks
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static string CheckCanSave()
        {
            bool ok = SafetyGuard.CanSave(out string reason, invokedFromPauseMenu: false);
            return ok ? "CAN_SAVE:OK" : $"CAN_SAVE:BLOCKED:{reason}";
        }

        public static string QuickSaveNow()
        {
            int slot = ResolveActiveSlot();
            bool ok = SaveLoadManager.SaveToSlot(slot);
            return ok ? $"SAVED:slot{slot}" : $"SAVE_FAILED:slot{slot}";
        }

        public static string QuickSaveSlot(int slot)
        {
            bool ok = SaveLoadManager.SaveToSlot(slot, "_E2E");
            return ok ? $"SAVED:slot{slot}_E2E" : $"SAVE_FAILED:slot{slot}_E2E";
        }

        public static string QuickLoadNow()
        {
            int slot = ResolveActiveSlot();
            MelonCoroutines.Start(SaveLoadManager.LoadFromSlotCoroutine(slot, "", quarantineOnFailure: false));
            return $"LOADING:slot{slot}";
        }

        public static string QuickLoadSlot(int slot)
        {
            MelonCoroutines.Start(SaveLoadManager.LoadFromSlotCoroutine(slot, "_E2E", quarantineOnFailure: false));
            return $"LOADING:slot{slot}_E2E";
        }

        public static string DumpCurrentRoomDiff()
        {
            return DiffInspector.DumpCurrentRoomDiff();
        }

        public static string GetQuickSaveStatus()
        {
            int slot = ResolveActiveSlot();
            string path = QuickSaveConfig.GetSlotFilePath(slot);
            bool exists = File.Exists(path);
            int rooms = DraftVariantTracker.OrderedRecords.Count;
            int day = FsmHelper.GetFsmInt("/DAY", "Day", logError: false) ?? -1;
            int steps = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Steps", "STEPS", logError: false) ?? -1;
            int keys = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Keys", "KEYS", logError: false) ?? -1;
            int gems = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Gems", "GEMS", logError: false) ?? -1;
            int gold = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Gold", "GOLD", logError: false) ?? -1;
            return $"slot={slot} day={day} fileExists={exists} trackedRooms={rooms} steps={steps} keys={keys} gems={gems} gold={gold} bootComplete={SafetyGuard.DayBootComplete} loadInProg={SafetyGuard.QuickLoadInProgress}";
        }

        public static string TriggerQuitToMainMenu()
        {
            var saveSysGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM");
            var fsm = FsmHelper.FindFsm(saveSysGo);
            if (fsm == null) return "NO_SAVE_SYSTEM";
            fsm.Fsm.SetState("Quit to main menu");
            return "QUITTING_TO_MAIN_MENU";
        }

        public static string VerifySavedFileSummary()
        {
            int slot = ResolveActiveSlot();
            string path = QuickSaveConfig.GetSlotFilePath(slot);
            if (!File.Exists(path)) return "MISSING";
            var doc = QuickSaveCodec.ReadFile(path, out int byteLength, out bool wasEncrypted);
            if (doc == null) return "PARSE_NULL";
            return $"OK kb={byteLength / 1024} enc={wasEncrypted} fmt={doc.FormatVersion} day={doc.Header.CurrentDay} rooms={doc.Layout.Rooms.Count} outer={(doc.Layout.OuterRoom?.Name ?? "none")} sys={doc.SystemFsms.Count} pickups={doc.WorldPickups.Count} roomDiffs={doc.RoomDiffs.Count} worldDiffs={doc.WorldDiffs.Count} mods={doc.ModPayloads.Count} sideFiles={doc.SideFiles.Count}";
        }

        public static string CorruptCurrentSlotForTest()
        {
            int slot = ResolveActiveSlot();
            string path = QuickSaveConfig.GetSlotFilePath(slot);
            File.WriteAllText(path, "{ broken json ::: ");
            return $"CORRUPTED:{path}";
        }

        public static string ClearCurrentSlotForTest()
        {
            int slot = ResolveActiveSlot();
            string path = QuickSaveConfig.GetSlotFilePath(slot);
            if (File.Exists(path)) File.Delete(path);
            return $"CLEARED:{path}";
        }

        public static string GetInventorySummary()
        {
            var inv = InventoryManager.Capture();
            int spawnedIcons = 0;
            var invUiGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /Inventory");
            var spawnedNames = new List<string>();
            if (invUiGo != null)
            {
                int cc = invUiGo.transform.childCount;
                for (int i = 0; i < cc; i++)
                {
                    var ch = invUiGo.transform.GetChild(i);
                    if (ch == null || !ch.gameObject.activeSelf) continue;
                    if (ch.name.IndexOf("(Clone)", StringComparison.Ordinal) >= 0)
                    {
                        spawnedIcons++;
                        spawnedNames.Add(ch.name);
                    }
                }
            }
            string picked = string.Join(",", inv.PickedUpItems);
            string icons = inv.InventoryIcons != null ? string.Join(",", inv.InventoryIcons) : "<null>";
            string coat = string.Join(",", inv.CoatCheckItems);
            string spawned = string.Join(",", spawnedNames);
            return $"pickedUp=[{picked}] icons=[{icons}] spawned({spawnedIcons})=[{spawned}] coatCheck=[{coat}]";
        }

        public static string GrantVanillaItemForTest(string itemName)
        {
            var inv = InventoryManager.Capture();
            inv.PickedUpItems.Add(itemName);
            inv.InventoryIcons = null; // derive canonical icon via InventoryGameobjects -> InventoryIcons
            InventoryManager.Restore(inv, new YggBpQuickSave.Api.QuickSaveContext { IsLoading = true });
            return "GRANTED:" + itemName + " | " + GetInventorySummary();
        }

        public static string StripInventoryIconsFromE2ESave(int slot)
        {
            string path = QuickSaveConfig.GetSlotFilePath(slot, "_E2E");
            if (!File.Exists(path)) return "MISSING:" + path;
            var doc = QuickSaveCodec.ReadFile(path);
            if (doc?.Inventory == null) return "NO_INV";
            doc.Inventory.InventoryIcons = null;
            QuickSaveCodec.WriteFileAtomic(path, doc);
            return "STRIPPED:" + path;
        }

        public static string ClearE2ESlot(int slot)
        {
            string path = QuickSaveConfig.GetSlotFilePath(slot, "_E2E");
            if (File.Exists(path)) File.Delete(path);
            return "CLEARED:" + path;
        }

        public static string SimulateTabMenuLockoutAndHeal()
        {
            var menuGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU", useCache: false);
            var pauseGo = SceneCache.FindByPath("/UI OVERLAY CAM/PAUSE", useCache: false);
            var rGo = SceneCache.FindByPath("/UI OVERLAY CAM/R Button (R Press)", useCache: false);
            var menuFsm = FsmHelper.FindFsm(menuGo);
            var rFsm = FsmHelper.FindFsm(rGo);
            var fpsFsm = FsmHelper.FindFsm(SceneCache.PlayerGo);
            var menuScreen = menuGo?.GetComponent<Il2CppBluePrince.UI.UIScreen>();
            var pauseScreen = pauseGo?.GetComponent<Il2CppBluePrince.UI.UIScreen>();

            // Inject all 4 lockout failure modes simultaneously
            menuFsm?.SendEvent("deactivate");
            rFsm?.SendEvent("deactivate");
            pauseScreen?.RegisterOpened();
            if (fpsFsm != null) YggBpQuickSave.Overrides.FsmVarCI.SetBoolAll(fpsFsm, "currently frozen", true);

            string before = $"menu={menuFsm?.ActiveStateName},r={rFsm?.ActiveStateName},canOpen={menuScreen?.CanOpen},frozen={YggBpQuickSave.Overrides.FsmVarCI.GetBool(fpsFsm, "currently frozen")}";
            int repairs = ExplorationUiGuard.EnsureExplorationUiReady("E2E_TabLockoutTest");
            string after = $"menu={menuFsm?.ActiveStateName},r={rFsm?.ActiveStateName},canOpen={menuScreen?.CanOpen},frozen={YggBpQuickSave.Overrides.FsmVarCI.GetBool(fpsFsm, "currently frozen")}";
            return $"BEFORE[{before}] -> REPAIRS={repairs} -> AFTER[{after}]";
        }

        private static int ResolveActiveSlot()
        {
            int slot = MainMenuManager.CapturedProfileSlot;
            if (slot <= 0)
                slot = FsmHelper.GetFsmInt("/Global Persitent Manager", "SaveSlot", logError: false) ?? 1;
            return slot;
        }
    }
}
