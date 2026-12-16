using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Config;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Overrides;
using YggBpQuickSave.Schema;
using YggBpQuickSave.UI;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave
{
    /// <summary>
    /// Master 4-layer QuickSave & QuickLoad orchestrator with atomic JSON writes,
    /// fade-curtain protection, and fail-safe .bak quarantine recovery.
    /// </summary>
    public static class SaveLoadManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static bool SaveToSlot(int slot, string saveSuffix = "")
        {
            var sw = Stopwatch.StartNew();
            int? currentDay = FsmHelper.GetFsmInt("/DAY", "Day", logError: true);
            if (!currentDay.HasValue)
            {
                Logger.Error("[SaveLoad] Failed to read current day from /DAY FSM; aborting QuickSave.");
                return false;
            }
            if (!SafetyGuard.IsDayEligible(currentDay.Value))
            {
                Logger.Warning($"[SaveLoad] QuickSave is only enabled from Day {SafetyGuard.MinimumQuickSaveDay} onwards (current day: {currentDay.Value}); aborting.");
                return false;
            }

            var doc = new QuickSaveDocument
            {
                FormatVersion = QuickSaveDocument.CurrentFormatVersion,
                Header = BuildHeader(slot, currentDay.Value)
            };

            var liveRooms = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            var ctx = new QuickSaveContext
            {
                ProfileSlot = slot,
                CurrentDay = currentDay.Value,
                IsSaving = true,
                PlacedRoomsByKey = liveRooms
            };

            try
            {
                QuickSaveApi.RaiseBeforeQuickSave(ctx);

                // Layer 1: Layout + Draft-Time Variants + Custom Room Instances
                doc.Layout = LayoutManager.Capture(ctx, liveRooms);

                // Record any external mods owning drafted custom rooms in Header.RequiredRoomMods
                CollectRequiredRoomMods(doc);

                // Layer 2: Global/Persistent/Draft/Door/Lab/Clock/HUD/Inventory/Player/WorldStreaming/Pickups
                doc.Player = PlayerManager.Capture();
                doc.WorldStreaming = WorldStreamingManager.Capture();
                doc.Inventory = InventoryManager.Capture();
                SystemStateManager.CaptureAll(doc);
                PickupItemManager.Capture(doc);

                // Layer 3: Baseline-Diffed Room & World Trees
                HierarchyDiffEngine.CaptureAllDiffs(doc, liveRooms);

                // Layer 4: Thin Vanilla Edge-Case Overrides
                OverrideRegistry.CaptureAll(doc, liveRooms);

                // External Mod Contributors & Declared Side Files
                QuickSaveApi.CaptureContributors(doc, ctx);
                SideFileSnapshotter.CaptureAll(doc, slot);

                // Atomic write (.tmp -> target) so a mid-write crash never corrupts an existing quicksave
                string targetPath = QuickSaveConfig.GetSlotFilePath(slot, saveSuffix);
                int bytesWritten = QuickSaveCodec.WriteFileAtomic(targetPath, doc);

                QuickSaveApi.RaiseAfterQuickSave(ctx);
                sw.Stop();

                if (QuickSaveConfig.LogDiffSummary?.Value ?? true)
                {
                    Logger.Msg(
                        $"[SaveLoad] QuickSave OK -> '{targetPath}' ({bytesWritten / 1024} KB, {sw.ElapsedMilliseconds} ms) | " +
                        $"rooms={doc.Layout.Rooms.Count}, outer={(doc.Layout.OuterRoom != null ? doc.Layout.OuterRoom.Name : "none")}, " +
                        $"sysFsms={doc.SystemFsms.Count}, pickups={doc.WorldPickups.Count}, " +
                        $"roomDiffs={doc.RoomDiffs.Count}, worldDiffs={doc.WorldDiffs.Count}, " +
                        $"mods={doc.ModPayloads.Count}, sideFiles={doc.SideFiles.Count}");
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"[SaveLoad] QuickSave failed for slot {slot}: {ex}");
                return false;
            }
        }

        public static IEnumerator LoadFromSlotCoroutine(int slot, string saveSuffix = "", bool quarantineOnFailure = true)
        {
            string savePath = QuickSaveConfig.GetSlotFilePath(slot, saveSuffix);
            if (!File.Exists(savePath))
            {
                Logger.Warning($"[SaveLoad] No quicksave file at '{savePath}'.");
                yield break;
            }

            var sw = Stopwatch.StartNew();
            ExplorationUiGuard.CancelWatchdog();
            SafetyGuard.QuickLoadInProgress = true;
            LoadScreenMask.Show("Resuming day...");

            // Ensure DAY startup FSM has finished reaching ZERO STAR before applying QuickLoad
            // so vanilla day-boot actions cannot race StatsLogger or DAY/SYNKA PROJECT clock sync.
            if (!SafetyGuard.DayBootComplete)
            {
                float bootDeadline = Time.unscaledTime + 8.0f;
                while (!SafetyGuard.DayBootComplete && Time.unscaledTime < bootDeadline)
                    yield return null;
            }

            int liveDay = SafetyGuard.GetCurrentDay();
            if (!SafetyGuard.IsDayEligible(liveDay))
            {
                Logger.Warning($"[SaveLoad] QuickLoad is only enabled from Day {SafetyGuard.MinimumQuickSaveDay} onwards (live day: {liveDay}); skipping.");
                LoadScreenMask.Hide();
                SafetyGuard.QuickLoadInProgress = false;
                yield break;
            }

            QuickSaveDocument doc = null;
            try
            {
                doc = QuickSaveCodec.ReadFile(savePath);
            }
            catch (Exception ex)
            {
                Logger.Error($"[SaveLoad] Failed deserializing '{savePath}': {ex}");
                AbortAndRecover(savePath, "corrupt_json", quarantineOnFailure);
                yield break;
            }

            if (doc == null || doc.Header == null)
            {
                Logger.Error($"[SaveLoad] Empty QuickSaveDocument in '{savePath}'.");
                AbortAndRecover(savePath, "empty_doc", quarantineOnFailure);
                yield break;
            }

            if (!SafetyGuard.IsDayEligible(doc.Header.CurrentDay))
            {
                Logger.Warning($"[SaveLoad] Ignoring Day {doc.Header.CurrentDay} quicksave '{savePath}' (QuickLoad requires Day {SafetyGuard.MinimumQuickSaveDay}+).");
                LoadScreenMask.Hide();
                SafetyGuard.QuickLoadInProgress = false;
                yield break;
            }

            var placedRooms = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            var ctx = new QuickSaveContext
            {
                ProfileSlot = slot,
                CurrentDay = doc.Header.CurrentDay,
                IsLoading = true,
                PlacedRoomsByKey = placedRooms
            };

            bool failed = false;
            Exception caught = null;

            // Phase 0: Restore declared mod side files & notify BeforeQuickLoad
            try
            {
                FsmSnapshotter.ClearPrefabCache();
                SideFileSnapshotter.RestoreAll(doc);
                QuickSaveApi.RaiseBeforeQuickLoad(ctx);
            }
            catch (Exception ex) { failed = true; caught = ex; }

            if (failed)
            {
                Logger.Error($"[SaveLoad] Phase 0 failed: {caught}");
                AbortAndRecover(savePath, "phase0_error", quarantineOnFailure);
                yield break;
            }

            // Phase 1 (Layer 1): Direct room placement + native grid/map/door sync
            LoadScreenMask.UpdateStatus("Restoring manor layout...");
            LayoutManager.TryRecoverOuterRoomFromWorldDiffs(doc);
            yield return LayoutManager.RestoreLayoutCoroutine(doc.Layout, ctx, placedRooms);

            // Phase 2 (Layer 2): Restore system FSMs, Global Persitent Manager, pools, 84 doors, clock, lab, inventory
            LoadScreenMask.UpdateStatus("Restoring estate state...");
            try
            {
                SystemStateManager.RestoreAll(doc);
                InventoryManager.Restore(doc.Inventory, ctx);
                SystemStateManager.SyncHudDisplay(doc);
            }
            catch (Exception ex) { failed = true; caught = ex; }

            if (failed)
            {
                Logger.Error($"[SaveLoad] Phase 2 failed: {caught}");
                AbortAndRecover(savePath, "phase2_error", quarantineOnFailure);
                yield break;
            }

            // Wait 0.62s (while fade curtain is active) so both 0.4s delayed room/world spawners and
            // 0.5s delayed Global Manager pickup 'Freeze' events finish before Phase 3 & unfreeze!
            float settleUntil = Time.unscaledTime + 0.62f;
            while (Time.unscaledTime < settleUntil)
                yield return null;

            // Kick off scene-wide world visibility, Addressables EnvironmentPart mesh loads, and Culler restore
            // before Phase 3 so async bundles stream in parallel and inactive zones are awake for HierarchyDiffs.
            var streamingParts = new List<EnvironmentPart>();
            try
            {
                WorldStreamingManager.BeginRestore(doc.WorldStreaming, streamingParts);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SaveLoad] WorldStreaming.BeginRestore warning: {ex.Message}");
            }

            // Phase 3 (Layer 3 + 4 + External Mods): Pickups, Hierarchy Diffs, Visual Overrides, Mod Contributors
            LoadScreenMask.UpdateStatus("Restoring room & world state...");
            try
            {
                PickupItemManager.Restore(doc);
                HierarchyDiffEngine.RestoreAllDiffs(doc, placedRooms);
                if (doc.Layout?.OuterRoom != null && placedRooms.TryGetValue(doc.Layout.OuterRoom.Key, out var outerGo))
                    LayoutManager.EnsureOuterRoomPostLoad(doc.Layout.OuterRoom, outerGo);
                OverrideRegistry.RestoreAll(doc, placedRooms);
                QuickSaveApi.RestoreRoomInstances(doc, placedRooms);
                QuickSaveApi.RestoreContributors(doc, ctx);
            }
            catch (Exception ex) { failed = true; caught = ex; }

            if (failed)
            {
                Logger.Error($"[SaveLoad] Phase 3 failed: {caught}");
                AbortAndRecover(savePath, "phase3_error", quarantineOnFailure);
                yield break;
            }

            // Dismiss any "You Found ..." pickup showcase popups triggered by InventoryManager restoring tools/keys
            DismissActiveYouFoundPopups();

            // Phase 4: Safe player restore (Addressables + downward floor raycast + pitch/yaw + exact steps)
            LoadScreenMask.UpdateStatus("Positioning player...");
            yield return PlayerManager.RestoreCoroutine(doc.Player, doc.WorldStreaming, streamingParts, doc.Inventory?.Steps ?? 0);

            // Second-pass popup guard in case a delayed Global Manager pickup showcase activated during settle
            DismissActiveYouFoundPopups();

            // Final authoritative HUD sync AFTER Phase 3 overrides (Freezer/Clock) and Phase 4 player warp settle
            // so room-entry triggers or pickup events can never leave Steps/Keys/Gems/Gold/Dice icons or text stale.
            try
            {
                SystemStateManager.SyncHudDisplay(doc);
                RepinItemsFound(doc);
                ExplorationUiGuard.EnsureExplorationUiReady("QuickLoad");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SaveLoad] Final SyncHudDisplay warning: {ex.Message}");
            }

            try
            {
                QuickSaveApi.RaiseAfterQuickLoad(ctx);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SaveLoad] OnAfterQuickLoad warning: {ex}");
            }

            FsmSnapshotter.ClearPrefabCache();
            LoadScreenMask.Hide();
            SafetyGuard.QuickLoadInProgress = false;
            InGameMenuManager.RefreshButtonVisual();
            ExplorationUiGuard.StartPostLoadWatchdog();
            sw.Stop();

            Logger.Msg($"[SaveLoad] QuickLoad COMPLETE for slot {slot}, Day {doc.Header.CurrentDay} in {sw.ElapsedMilliseconds} ms.");
        }

        private static void RepinItemsFound(QuickSaveDocument doc)
        {
            if (doc?.SystemFsms == null) return;
            if (!doc.SystemFsms.TryGetValue("/Global Manager", out var gmSnap) || gmSnap?.Fsms == null) return;
            for (int i = 0; i < gmSnap.Fsms.Count; i++)
            {
                var f = gmSnap.Fsms[i];
                if (f?.Variables != null && f.Variables.TryGetValue("Items Found", out var v) && v != null && v.I.HasValue)
                {
                    FsmHelper.SetFsmInt("/Global Manager", "Items Found", v.I.Value);
                    return;
                }
            }
        }

        private static void DismissActiveYouFoundPopups()
        {
            try
            {
                var youFoundRoot = SceneCache.FindByPath("/UI OVERLAY CAM/You Found Text");
                if (youFoundRoot == null) return;
                bool dismissedAny = false;
                for (int i = 0; i < youFoundRoot.transform.childCount; i++)
                {
                    var child = youFoundRoot.transform.GetChild(i);
                    if (child == null || !child.gameObject.activeSelf) continue;
                    child.gameObject.SetActive(false);
                    dismissedAny = true;
                }
                if (dismissedAny)
                {
                    // Ensure cursor / FPS controller are not left frozen by the suppressed showcase
                    FsmHelper.SetFsmInt("/Global Manager", "NewCursor", 2);
                    var fpsFsm = FsmHelper.FindFsm(SceneCache.PlayerGo);
                    fpsFsm?.SendEvent("UnFreeze");
                }
            }
            catch { }
        }

        private static void AbortAndRecover(string savePath, string reasonTag, bool quarantine)
        {
            FsmSnapshotter.ClearPrefabCache();
            LoadScreenMask.Hide();
            SafetyGuard.QuickLoadInProgress = false;
            InGameMenuManager.RefreshButtonVisual();
            if (quarantine)
                MainMenuManager.QuarantineSaveFile(savePath, reasonTag);
            LoadScreenMask.ShowNativePopup("QuickSave failed to load — backed up and fell back to normal day start.");
        }

        private static SaveHeader BuildHeader(int profileSlot, int currentDay)
        {
            var header = new SaveHeader
            {
                ProfileSlot = profileSlot,
                CurrentDay = currentDay,
                SavedUtc = DateTime.UtcNow.ToString("O"),
                GameVersion = Application.version ?? string.Empty,
                QuickSaveVersion = "0.9.0"
            };

            var melons = MelonBase.RegisteredMelons;
            for (int i = 0; i < melons.Count; i++)
            {
                var m = melons[i];
                if (m?.Info != null && !string.IsNullOrEmpty(m.Info.Name))
                    header.ActiveMods[m.Info.Name] = m.Info.Version ?? "0.0.0";
            }
            return header;
        }

        private static void CollectRequiredRoomMods(QuickSaveDocument doc)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
                if (!string.IsNullOrEmpty(doc.Layout.Rooms[i].OwnerModId))
                    set.Add(doc.Layout.Rooms[i].OwnerModId);
            if (doc.Layout.OuterRoom != null && !string.IsNullOrEmpty(doc.Layout.OuterRoom.OwnerModId))
                set.Add(doc.Layout.OuterRoom.OwnerModId);

            foreach (var mod in set)
                doc.Header.RequiredRoomMods.Add(mod);
        }
    }
}
