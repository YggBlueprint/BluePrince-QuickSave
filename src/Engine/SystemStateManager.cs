using System;
using System.Collections.Generic;
using System.Reflection;
using Il2Cpp;
using Il2CppTMPro;
using MelonLoader;
using YggBpQuickSave.Overrides;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Engine
{
    /// <summary>
    /// Layer 2: Generic capture and restoration of Blue Prince's global, persistent, drafting,
    /// door-lock, experiment, clock, spread, dig, and StatsLogger systems.
    /// </summary>
    public static class SystemStateManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        // Single canonical GameObjects whose FSMs + Proxies are snapshotted directly
        private static readonly string[] SingleSystemRoots =
        {
            "/Global Persitent Manager",
            "/Global Manager",
            "/DAY",
            "/DAY/SYNKA PROJECT",
            "/DAY/SYNKA PROJECT/NIGHT TRANSITIONS",
            "/DAY/GAME CLOCK",
            "/DAY/TIMELOCK CODE",
            "/DAY/V BOOL",
            "/DAY/V BOOL/Number of Rooms",
            "/DAY/DARE ENGINE",
            "/DAY/DARE ENGINE/SHOP COUNT",
            "/DAY/DARE ENGINE/Wait for Free",
            "/DAY/BLESSING SET",
            "/DAY/SAVE SYSTEM",
            "/DAY/SAVE SYSTEM/StatsLogger/End of Day Data",
            "/__SYSTEM/THE DRAFT/PLAN MANAGEMENT",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/PICK BERRY/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/DICE (slot x)/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/REDRAW CLASS/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/REDRAW ROOK/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/REDRAW CROWN/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/REDRAW STUDY/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/REDRAW DRAWING/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/INKWELL/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/KNIGHTS SHIELD/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/CHRONOGRAPH/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/DOVECOTE/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/ROTUNDA/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/ORNATE COMPASS/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/Drafting Ability Objects/DANCER/CLICK fsm",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/ROOK SWINGS",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/STUDY BOOKS",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/Pencil Holder",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/Knights Shield",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/BERRIES",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/Ornate Compass object",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI/Drafting Actions/DRAFTING OBJECTS/POWERED ELECTROMAGNET",
            "/__SYSTEM/THE GRID",
            "/__SYSTEM/Luck Calculator",
            "/__SYSTEM/STOPWATCH controller",
            "/__SYSTEM/Floorplan Upgrade",
            "/__SYSTEM/The Pump",
            "/__SYSTEM/Metal Detection",
            "/__SYSTEM/Parlor Puzzles",
            "/__SYSTEM/Sanctum Keys",
            "/__SYSTEM/Upgrade Disks",
            "/__SYSTEM/Spiral of Stars",
            "/__SYSTEM/Itsaspray",
            "/__SYSTEM/Step Food Clearer",
            "/__SYSTEM/Door Lock Manager"
        };

        // Parent containers whose direct children (all positional draft decks, 84 doors, Room Lists, LAB, Spread, Utility, HUD) are snapshotted
        private static readonly string[] RecursiveSystemContainers =
        {
            "/__SYSTEM/THE DRAFT/PLAN PICKER",
            "/__SYSTEM/Room Lists",
            "/__SYSTEM/LOCKED DOORS ENGINE",
            "/__SYSTEM/LAB Experiments",
            "/__SYSTEM/Spread Engine",
            "/__SYSTEM/Utility",
            "/__SYSTEM/STOPWATCH controller",
            "/__SYSTEM/HUD"
        };

        // Paths whose activeState should NOT be forcibly jumped (manager FSMs that must stay in their resting loop)
        private static readonly HashSet<string> SkipActiveStateRestore = new HashSet<string>(StringComparer.Ordinal)
        {
            "/Global Persitent Manager",
            "/Global Manager",
            "/DAY",
            "/DAY/SYNKA PROJECT",
            "/DAY/GAME CLOCK",
            "/DAY/SAVE SYSTEM",
            "/__SYSTEM/THE DRAFT/PLAN MANAGEMENT",
            "/__SYSTEM/THE DRAFT/anchor/DRAFT UI",
            "/__SYSTEM/THE GRID"
        };

        // Depth-3+ HUD/system indicator badges that start inactive in level2 and must preserve activeSelf
        private static readonly string[] ExplicitIndicatorPaths =
        {
            "/__SYSTEM/HUD/TURN OFF WITH UI/Detector Panel",
            "/__SYSTEM/HUD/TURN OFF WITH UI/STOPWATCH ui",
            "/__SYSTEM/HUD/Steps/Steps Icon/Shoes Icon",
            "/__SYSTEM/HUD/Steps/Steps Icon/Wraith Icon",
            "/__SYSTEM/HUD/Room Text/Sheltered Text",
            "/__SYSTEM/HUD/Room Text/Shielded Text",
            "/__SYSTEM/HUD/Room Text/DARE count MARKS",
            "/__SYSTEM/HUD/Monk Art Curse",
            "/__SYSTEM/LAB Experiments/40s TIMER",
            "/__SYSTEM/STOPWATCH controller/Stopwatch Check",
            "/DAY/DARE ENGINE",
            "/DAY/DARE ENGINE/Wait for Free",
            "/DAY/V BOOL/Number of Rooms"
        };

        public static void CaptureAll(QuickSaveDocument doc)
        {
            doc.SystemFsms.Clear();

            for (int i = 0; i < SingleSystemRoots.Length; i++)
                CapturePathIfPresent(SingleSystemRoots[i], doc);

            for (int i = 0; i < RecursiveSystemContainers.Length; i++)
            {
                var container = SceneCache.FindByPath(RecursiveSystemContainers[i]);
                if (container == null) continue;
                CaptureTree(container.transform, doc, maxDepth: 2);
            }

            for (int i = 0; i < ExplicitIndicatorPaths.Length; i++)
                CaptureIndicatorPathIfPresent(ExplicitIndicatorPaths[i], doc);

            CaptureStatsLogger(doc);
            Logger.Msg($"[SystemState] Captured {doc.SystemFsms.Count} system FSM/proxy objects + {doc.DayStats.CurrentDayFields.Count} StatsLogger fields.");
        }

        public static void RestoreAll(QuickSaveDocument doc)
        {
            if (doc == null || doc.SystemFsms == null) return;

            int restored = 0;
            // Restore Global Persitent Manager & Global Manager first so downstream systems see latest flags
            RestoreKeyIfPresent("/Global Persitent Manager", doc, ref restored);
            RestoreKeyIfPresent("/Global Manager", doc, ref restored);
            RestoreKeyIfPresent("/DAY", doc, ref restored);
            RestoreKeyIfPresent("/DAY/SAVE SYSTEM", doc, ref restored);

            foreach (var kv in doc.SystemFsms)
            {
                if (kv.Key == "/Global Persitent Manager" ||
                    kv.Key == "/Global Manager" ||
                    kv.Key == "/DAY" ||
                    kv.Key == "/DAY/SAVE SYSTEM")
                    continue;

                RestoreKeyIfPresent(kv.Key, doc, ref restored);
            }

            // Refresh HUD counters, icon visibility, Shrine Blessing/Curse & Blueprint sub-panels, and TMP text cleanly
            SyncHudDisplay(doc);
            SyncBlessingAndCurseUi();
            SyncBlueprintSubPanels();
            RestoreStatsLogger(doc);

            Logger.Msg($"[SystemState] Restored {restored} system FSM/proxy objects.");
        }

        private static void CapturePathIfPresent(string path, QuickSaveDocument doc)
        {
            var go = SceneCache.FindByPath(path);
            if (go == null) return;
            string canonical = SceneCache.GetCanonicalPath(go.transform);
            if (doc.SystemFsms.ContainsKey(canonical)) return;

            var snap = FsmSnapshotter.CaptureGameObject(go, captureActiveSelf: false);
            if (snap != null && (snap.Fsms.Count > 0 || snap.ArrayLists.Count > 0 || snap.HashTables.Count > 0))
                doc.SystemFsms[canonical] = snap;
        }

        private static void CaptureTree(Transform root, QuickSaveDocument doc, int maxDepth)
        {
            if (root == null || maxDepth < 0) return;
            string canonical = SceneCache.GetCanonicalPath(root);
            if (!doc.SystemFsms.ContainsKey(canonical))
            {
                bool isHudIndicator = IsHudIndicatorPath(canonical);
                var snap = FsmSnapshotter.CaptureGameObject(root.gameObject, captureActiveSelf: isHudIndicator);
                if (snap != null && (isHudIndicator || snap.Fsms.Count > 0 || snap.ArrayLists.Count > 0 || snap.HashTables.Count > 0))
                    doc.SystemFsms[canonical] = snap;
            }

            if (maxDepth == 0) return;
            int childCount = root.childCount;
            for (int i = 0; i < childCount; i++)
                CaptureTree(root.GetChild(i), doc, maxDepth - 1);
        }

        private static void CaptureIndicatorPathIfPresent(string path, QuickSaveDocument doc)
        {
            var go = SceneCache.FindByPath(path);
            if (go == null) return;
            string canonical = SceneCache.GetCanonicalPath(go.transform);
            if (doc.SystemFsms.TryGetValue(canonical, out var existing) && existing != null)
            {
                existing.ActiveSelf = go.activeSelf;
                return;
            }

            var snap = FsmSnapshotter.CaptureGameObject(go, captureActiveSelf: true);
            if (snap != null)
                doc.SystemFsms[canonical] = snap;
        }

        private static bool IsHudIndicatorPath(string canonical)
        {
            if (string.IsNullOrEmpty(canonical)) return false;

            if (canonical.StartsWith("/__SYSTEM/HUD/", StringComparison.Ordinal))
            {
                if (canonical == "/__SYSTEM/HUD/Keys/Keys Icon" ||
                    canonical == "/__SYSTEM/HUD/Keys/Monk Art Keys" ||
                    canonical == "/__SYSTEM/HUD/Gems/Gems Icon" ||
                    canonical == "/__SYSTEM/HUD/Gems/Monk Art Gems" ||
                    canonical == "/__SYSTEM/HUD/Gold/Gold Icon" ||
                    canonical == "/__SYSTEM/HUD/Gold/Coupon Booklet" ||
                    canonical == "/__SYSTEM/HUD/Bones/Bones Icon" ||
                    canonical == "/__SYSTEM/HUD/Bones/Monk Art Dice" ||
                    canonical == "/__SYSTEM/HUD/Monk Art Stars" ||
                    canonical == "/__SYSTEM/HUD/Monk Art Curse" ||
                    canonical == "/__SYSTEM/HUD/ICE OVERLAY" ||
                    canonical == "/__SYSTEM/HUD/Steps/v")
                {
                    return true;
                }
            }

            for (int i = 0; i < ExplicitIndicatorPaths.Length; i++)
                if (string.Equals(canonical, ExplicitIndicatorPaths[i], StringComparison.Ordinal))
                    return true;

            return false;
        }

        private static void RestoreKeyIfPresent(string key, QuickSaveDocument doc, ref int restoredCount)
        {
            if (!doc.SystemFsms.TryGetValue(key, out var snap) || snap == null) return;
            var go = SceneCache.FindByPath(key, useCache: false);
            if (go == null) return;

            bool restoreState = !SkipActiveStateRestore.Contains(key);
            bool restoreActive = IsHudIndicatorPath(key) && snap.ActiveSelf.HasValue;
            FsmSnapshotter.RestoreGameObject(go, snap, restoreActiveState: restoreActive, restoreFsmActiveState: restoreState);
            restoredCount++;
        }

        /// <summary>
        /// Authoritatively synchronizes all HUD counters (Steps, Keys, Gems, Gold, Dice/Bones, Stars),
        /// their icon active states (which fresh level2 leaves inactive until Initial Graphics Turn On),
        /// their TMPro text readouts, and Freezer/V-Mode overlays. Safe to run both in Phase 2 and
        /// again after Phase 4 post-warp settling, and backwards-compatible with older quicksave files.
        /// </summary>
        public static void SyncHudDisplay(QuickSaveDocument doc)
        {
            var inv = doc?.Inventory;
            bool gemsFrozen = IsHudFsmFrozen("/__SYSTEM/HUD/Gems");
            bool goldFrozen = IsHudFsmFrozen("/__SYSTEM/HUD/Gold");
            bool anyFrozen = gemsFrozen || goldFrozen;

            // 1. Steps (+ Step Updater + Steps # + V-Mode indicator)
            SyncStepsHud(inv != null ? inv.Steps : (FsmHelper.GetFsmInt("/__SYSTEM/HUD/Steps", "STEPS", false) ?? 50));

            // 2. Keys (Keys Icon starts inactive in level2; jumping straight to State 1 skipped Initial Graphics Turn On)
            SyncStandardCounterHud(
                doc,
                managerPath: "/__SYSTEM/HUD/Keys",
                varName: "KEYS",
                iconPath: "/__SYSTEM/HUD/Keys/Keys Icon",
                tmpPath: "/__SYSTEM/HUD/Keys/Keys Icon/Key #",
                value: inv != null ? inv.Keys : (FsmHelper.GetFsmInt("/__SYSTEM/HUD/Keys", "KEYS", false) ?? 0),
                isFrozen: false,
                frozenDisplayValue: 0);

            // 3. Gems
            int dayFreezerGems = FsmHelper.GetFsmInt("/DAY", "Freezer Gems", false) ?? 0;
            int savedGems = inv != null ? inv.Gems : (FsmHelper.GetFsmInt("/__SYSTEM/HUD/Gems", "GEMS", false) ?? 0);
            SyncStandardCounterHud(
                doc,
                managerPath: "/__SYSTEM/HUD/Gems",
                varName: "GEMS",
                iconPath: "/__SYSTEM/HUD/Gems/Gems Icon",
                tmpPath: "/__SYSTEM/HUD/Gems/Gems Icon/Gem #",
                value: savedGems,
                isFrozen: gemsFrozen,
                frozenDisplayValue: dayFreezerGems > 0 ? dayFreezerGems : savedGems);

            // 4. Gold
            int dayFreezerGold = FsmHelper.GetFsmInt("/DAY", "Freezer Gold", false) ?? 0;
            int savedGold = inv != null ? inv.Gold : (FsmHelper.GetFsmInt("/__SYSTEM/HUD/Gold", "GOLD", false) ?? 0);
            SyncStandardCounterHud(
                doc,
                managerPath: "/__SYSTEM/HUD/Gold",
                varName: "GOLD",
                iconPath: "/__SYSTEM/HUD/Gold/Gold Icon",
                tmpPath: "/__SYSTEM/HUD/Gold/Gold Icon/Gold #",
                value: savedGold,
                isFrozen: goldFrozen,
                frozenDisplayValue: dayFreezerGold > 0 ? dayFreezerGold : savedGold);

            // 5. Bones / Ivory Dice (never send Update when BONES==0 in Start Game — State 4 waits 2s then shows a bogus "0"!)
            SyncBonesHud(doc, inv != null ? inv.Dice : (FsmHelper.GetFsmInt("/__SYSTEM/HUD/Bones", "BONES", false) ?? 0));

            // 6. Stars (keep value synced without forcing the transient popup active)
            if (inv != null)
            {
                var starsGo = SceneCache.FindByPath("/__SYSTEM/HUD/Stars");
                var starsFsm = FsmHelper.FindFsm(starsGo);
                if (starsFsm != null)
                    FsmVarCI.SetInt(starsFsm, "TotalStars", inv.Stars);
            }

            // 7. Freezer ICE OVERLAY
            var iceGo = SceneCache.FindByPath("/__SYSTEM/HUD/ICE OVERLAY");
            if (iceGo != null)
            {
                bool wantIce = anyFrozen || GetSavedActiveSelf(doc, "/__SYSTEM/HUD/ICE OVERLAY") == true;
                if (iceGo.activeSelf != wantIce)
                    iceGo.SetActive(wantIce);
            }
        }

        private static void SyncStepsHud(int savedSteps)
        {
            var stepsGo = SceneCache.FindByPath("/__SYSTEM/HUD/Steps");
            if (stepsGo != null && !stepsGo.activeSelf)
                stepsGo.SetActive(true);

            var iconGo = SceneCache.FindByPath("/__SYSTEM/HUD/Steps/Steps Icon");
            if (iconGo != null && !iconGo.activeSelf)
                iconGo.SetActive(true);

            var fsm = FsmHelper.FindFsm(stepsGo);
            if (fsm != null)
            {
                ZeroAdjustmentVars(fsm);
                FsmVarCI.SetInt(fsm, "STEPS", savedSteps);
                FsmVarCI.SetInt(fsm, "old steps", savedSteps);
                FsmVarCI.SetInt(fsm, "target steps", savedSteps);
                FsmVarCI.SetInt(fsm, "old steps to compare", savedSteps);
            }

            var updaterGo = SceneCache.FindByPath("/__SYSTEM/HUD/Steps/Step Updater");
            var updaterFsm = FsmHelper.FindFsm(updaterGo);
            if (updaterFsm != null)
            {
                FsmVarCI.SetInt(updaterFsm, "Old Steps", savedSteps);
                FsmVarCI.SetInt(updaterFsm, "Target Steps", savedSteps);
                FsmVarCI.SetInt(updaterFsm, "Text Steps", savedSteps);
                FsmVarCI.SetInt(updaterFsm, "TotalStepChange", 0);
            }

            SetHudTmpText("/__SYSTEM/HUD/Steps/Steps Icon/step rotator/Steps #", savedSteps.ToString());

            // Restore V-Mode HUD indicator if V-Mode is active
            var vFsm = FsmHelper.FindFsm(SceneCache.FindByPath("/DAY/V BOOL"));
            if (vFsm != null && FsmVarCI.GetBool(vFsm, "vet Bool"))
            {
                var vHud = SceneCache.FindByPath("/__SYSTEM/HUD/Steps/v");
                if (vHud != null && !vHud.activeSelf)
                    vHud.SetActive(true);
            }
        }

        private static void SyncStandardCounterHud(
            QuickSaveDocument doc,
            string managerPath,
            string varName,
            string iconPath,
            string tmpPath,
            int value,
            bool isFrozen,
            int frozenDisplayValue)
        {
            var mgrGo = SceneCache.FindByPath(managerPath);
            var fsm = FsmHelper.FindFsm(mgrGo);
            var iconGo = SceneCache.FindByPath(iconPath);

            if (isFrozen)
            {
                if (iconGo != null && !iconGo.activeSelf)
                    iconGo.SetActive(true);
                EnsureActiveChild(tmpPath);
                SetHudTmpText(tmpPath, frozenDisplayValue.ToString());
                return;
            }

            string savedState = GetSavedFsmActiveState(doc, managerPath);
            if (string.IsNullOrEmpty(savedState) && fsm != null)
                savedState = fsm.ActiveStateName ?? string.Empty;

            bool? explicitIconActive = GetSavedActiveSelf(doc, iconPath);
            bool revealed = value > 0 ||
                            explicitIconActive == true ||
                            (!string.IsNullOrEmpty(savedState) &&
                             !string.Equals(savedState, "Start Game", StringComparison.Ordinal));

            if (fsm != null)
            {
                ZeroAdjustmentVars(fsm);
                FsmVarCI.SetInt(fsm, varName, value);

                if (revealed)
                {
                    // Rest cleanly in State 1 so future pickups/spends transition immediately
                    if (!string.Equals(fsm.ActiveStateName, "State 1", StringComparison.Ordinal))
                        FsmSnapshotter.RestoreFsmStateSafe(fsm, "State 1");
                }
                else
                {
                    if (!string.Equals(fsm.ActiveStateName, "Start Game", StringComparison.Ordinal))
                        FsmSnapshotter.RestoreFsmStateSafe(fsm, "Start Game");
                }
            }

            if (iconGo != null && iconGo.activeSelf != revealed)
                iconGo.SetActive(revealed);

            if (revealed)
            {
                EnsureActiveChild(tmpPath);
                SetHudTmpText(tmpPath, value.ToString());
            }
        }

        private static void SyncBonesHud(QuickSaveDocument doc, int savedDice)
        {
            var bonesGo = SceneCache.FindByPath("/__SYSTEM/HUD/Bones");
            var fsm = FsmHelper.FindFsm(bonesGo);
            var iconGo = SceneCache.FindByPath("/__SYSTEM/HUD/Bones/Bones Icon");

            if (fsm != null)
            {
                ZeroAdjustmentVars(fsm);
                FsmVarCI.SetInt(fsm, "BONES", savedDice);
            }

            bool show = savedDice > 0;
            if (iconGo != null && iconGo.activeSelf != show)
                iconGo.SetActive(show);

            if (show)
            {
                EnsureActiveChild("/__SYSTEM/HUD/Bones/Bones Icon/Bone #");
                SetHudTmpText("/__SYSTEM/HUD/Bones/Bones Icon/Bone #", savedDice.ToString());
                if (fsm != null && !string.Equals(fsm.ActiveStateName, "State 1", StringComparison.Ordinal))
                    FsmSnapshotter.RestoreFsmStateSafe(fsm, "State 1");
            }
            else if (fsm != null)
            {
                string savedState = GetSavedFsmActiveState(doc, "/__SYSTEM/HUD/Bones");
                string target = string.Equals(savedState, "State 1", StringComparison.Ordinal) ? "State 1" : "Start Game";
                if (!string.Equals(fsm.ActiveStateName, target, StringComparison.Ordinal))
                    FsmSnapshotter.RestoreFsmStateSafe(fsm, target);
            }
        }

        private static bool IsHudFsmFrozen(string path)
        {
            var fsm = FsmHelper.FindFsm(SceneCache.FindByPath(path));
            if (fsm == null) return false;
            string st = fsm.ActiveStateName ?? string.Empty;
            return string.Equals(st, "Assets Freezing", StringComparison.Ordinal) ||
                   string.Equals(st, "GEM LOCK", StringComparison.Ordinal) ||
                   string.Equals(st, "Quickfreeze", StringComparison.Ordinal) ||
                   string.Equals(st, "State 9", StringComparison.Ordinal) ||
                   (string.Equals(path, "/__SYSTEM/HUD/Gold", StringComparison.Ordinal) &&
                    string.Equals(st, "State 3", StringComparison.Ordinal));
        }

        private static void ZeroAdjustmentVars(PlayMakerFSM fsm)
        {
            var ints = fsm?.FsmVariables?.IntVariables;
            if (ints == null) return;
            for (int j = 0; j < ints.Length; j++)
            {
                var iv = ints[j];
                if (iv == null || string.IsNullOrEmpty(iv.Name)) continue;
                if (iv.Name.EndsWith("Adjustment Amount", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(iv.Name, "StepAdjustment", StringComparison.OrdinalIgnoreCase))
                {
                    iv.Value = 0;
                }
            }
        }

        private static void EnsureActiveChild(string path)
        {
            var go = SceneCache.FindByPath(path);
            if (go != null && !go.activeSelf)
                go.SetActive(true);
        }

        private static void SetHudTmpText(string path, string text)
        {
            var go = SceneCache.FindByPath(path);
            if (go == null) return;
            var tmp = go.GetComponent<TextMeshPro>();
            if (tmp != null)
                tmp.text = text;
        }

        private static string GetSavedFsmActiveState(QuickSaveDocument doc, string path)
        {
            if (doc?.SystemFsms == null) return null;
            if (!doc.SystemFsms.TryGetValue(path, out var snap) || snap?.Fsms == null || snap.Fsms.Count == 0)
                return null;
            return snap.Fsms[0]?.ActiveState;
        }

        private static bool? GetSavedActiveSelf(QuickSaveDocument doc, string path)
        {
            if (doc?.SystemFsms == null) return null;
            return doc.SystemFsms.TryGetValue(path, out var snap) ? snap?.ActiveSelf : null;
        }

        private static void CaptureStatsLogger(QuickSaveDocument doc)
        {
            doc.DayStats.CurrentDayFields.Clear();
            try
            {
                var slGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM/StatsLogger");
                if (slGo == null) return;
                var sl = slGo.GetComponent<StatsLogger>();
                if (sl == null || sl.CurrentDayStats == null) return;

                var statsObj = sl.CurrentDayStats;
                var props = statsObj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
                for (int i = 0; i < props.Length; i++)
                {
                    var p = props[i];
                    if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0) continue;
                    var val = p.GetValue(statsObj);
                    if (val is int iv) doc.DayStats.CurrentDayFields[p.Name] = new FsmVarDto { T = "int", I = iv };
                    else if (val is float fv) doc.DayStats.CurrentDayFields[p.Name] = new FsmVarDto { T = "float", F = fv };
                    else if (val is bool bv) doc.DayStats.CurrentDayFields[p.Name] = new FsmVarDto { T = "bool", B = bv };
                    else if (val is string sv) doc.DayStats.CurrentDayFields[p.Name] = new FsmVarDto { T = "string", S = sv };
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SystemState] CaptureStatsLogger skipped: {ex.Message}");
            }
        }

        private static void RestoreStatsLogger(QuickSaveDocument doc)
        {
            if (doc.DayStats == null || doc.DayStats.CurrentDayFields.Count == 0) return;
            try
            {
                var slGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM/StatsLogger");
                if (slGo == null) return;
                var sl = slGo.GetComponent<StatsLogger>();
                if (sl == null || sl.CurrentDayStats == null) return;

                var statsObj = sl.CurrentDayStats;
                var statsType = statsObj.GetType();
                foreach (var kv in doc.DayStats.CurrentDayFields)
                {
                    var p = statsType.GetProperty(kv.Key, BindingFlags.Public | BindingFlags.Instance);
                    if (p == null || !p.CanWrite) continue;
                    var dto = kv.Value;
                    if (dto.T == "int" && dto.I.HasValue && p.PropertyType == typeof(int)) p.SetValue(statsObj, dto.I.Value);
                    else if (dto.T == "float" && dto.F.HasValue && p.PropertyType == typeof(float)) p.SetValue(statsObj, dto.F.Value);
                    else if (dto.T == "bool" && dto.B.HasValue && p.PropertyType == typeof(bool)) p.SetValue(statsObj, dto.B.Value);
                    else if (dto.T == "string" && p.PropertyType == typeof(string)) p.SetValue(statsObj, dto.S ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SystemState] RestoreStatsLogger skipped: {ex.Message}");
            }
        }

        /// <summary>
        /// Re-applies Shrine Blessing / Curse Blueprint UI and side-effect flags from the restored
        /// /Global Persitent Manager and /DAY/BLESSING SET variables WITHOUT re-running /DAY/BLESSING SET's
        /// 'Begin' event (which would decrement Blessing Days by 1 and duplicate Gardener's 8 Courtyards).
        /// </summary>
        public static void SyncBlessingAndCurseUi()
        {
            try
            {
                string gpmBlessing = FsmHelper.GetFsmString("/Global Persitent Manager", "Blessing")?.Trim();
                string setBlessing = FsmHelper.GetFsmString("/DAY/BLESSING SET", "Blessing Name")?.Trim();
                string activeBlessing = !string.IsNullOrEmpty(gpmBlessing) ? gpmBlessing : (setBlessing ?? string.Empty);

                int? gpmDays = FsmHelper.GetFsmInt("/Global Persitent Manager", "Blessing Days", logError: false);
                int? setDays = FsmHelper.GetFsmInt("/DAY/BLESSING SET", "Blessing Days", logError: false);
                int blessingDays = gpmDays ?? setDays ?? 0;
                bool curseMode = FsmHelper.GetFsmBool("/DAY/BLESSING SET", "Curse Mode", logError: false) ?? false;

                // Keep /Global Persitent Manager and /DAY/BLESSING SET in exact sync for mechanical consumers
                // (PLAN MANAGEMENT, DICE GOLD, DRAFT UI, Steps Manager, etc.)
                if (!string.Equals(gpmBlessing ?? string.Empty, activeBlessing, StringComparison.Ordinal))
                    FsmHelper.SetFsmString("/Global Persitent Manager", "Blessing", activeBlessing);
                if (!string.Equals(setBlessing ?? string.Empty, activeBlessing, StringComparison.Ordinal))
                    FsmHelper.SetFsmString("/DAY/BLESSING SET", "Blessing Name", activeBlessing);
                if (gpmDays.HasValue && (!setDays.HasValue || setDays.Value != blessingDays))
                    FsmHelper.SetFsmInt("/DAY/BLESSING SET", "Blessing Days", blessingDays);

                var mode = BlessingRestorePolicy.Classify(activeBlessing, curseMode);

                var blessingMenuGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /BLESSING MENU", useCache: false);
                var curseGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /CURSE", useCache: false);
                var curseMiniGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /CURSE mini", useCache: false);

                if (mode == BlessingRestoreMode.ActiveBlessing)
                {
                    if (curseGo != null && curseGo.activeSelf) curseGo.SetActive(false);
                    if (curseMiniGo != null && curseMiniGo.activeSelf) curseMiniGo.SetActive(false);

                    if (blessingMenuGo != null)
                    {
                        // Cycle activeSelf so BLESSING MENU's native 'Number Set -> State 1' FSM runs fresh
                        // from /Global Persitent Manager (Blessing + Blessing Days), setting TIME NUMBER and
                        // activating the matching badge under The Blessings/.
                        if (blessingMenuGo.activeSelf)
                            blessingMenuGo.SetActive(false);
                        blessingMenuGo.SetActive(true);

                        // Belt-and-suspenders: also ensure legacy badge names (e.g. "Wanderer Text", "Astrolger Text")
                        // whose child name differs from Blessing string are activated cleanly.
                        var theBlessingsTf = blessingMenuGo.transform.Find("The Blessings");
                        if (theBlessingsTf != null)
                        {
                            string badgeName = BlessingRestorePolicy.ResolveBlessingBadgeChildName(activeBlessing);
                            var badgeTf = theBlessingsTf.Find(badgeName);
                            if (badgeTf != null && !badgeTf.gameObject.activeSelf)
                                badgeTf.gameObject.SetActive(true);
                        }
                    }

                    // Sync Wraith steps icon if Wraith blessing is active
                    bool isWraith = string.Equals(activeBlessing, "Wraith", StringComparison.OrdinalIgnoreCase);
                    var wraithIcon = SceneCache.FindByPath("/__SYSTEM/HUD/Steps/Steps Icon/Wraith Icon", useCache: false);
                    if (wraithIcon != null && isWraith && !wraithIcon.activeSelf)
                        wraithIcon.SetActive(true);
                }
                else if (mode == BlessingRestoreMode.Curse)
                {
                    if (blessingMenuGo != null && blessingMenuGo.activeSelf) blessingMenuGo.SetActive(false);
                    if (curseGo != null && !curseGo.activeSelf) curseGo.SetActive(true);
                    if (curseMiniGo != null && !curseMiniGo.activeSelf) curseMiniGo.SetActive(true);
                    SetHudTmpText("/UI OVERLAY CAM/MENU/Blue Print /CURSE/Blessing Default (1)/Small Box", (blessingDays + 1).ToString());
                }
                else
                {
                    if (blessingMenuGo != null && blessingMenuGo.activeSelf) blessingMenuGo.SetActive(false);
                    if (curseGo != null && curseGo.activeSelf) curseGo.SetActive(false);
                    if (curseMiniGo != null && curseMiniGo.activeSelf) curseMiniGo.SetActive(false);
                }

                // Sync RANK 2..9 rankblessing flag (Wanderer / Noble)
                bool isRankBlessing = BlessingRestorePolicy.IsRankBlessing(activeBlessing);
                for (int r = 2; r <= 9; r++)
                {
                    var rankGo = SceneCache.FindByPath($"/__SYSTEM/THE GRID/RANK {r}", useCache: false);
                    if (rankGo != null)
                        FsmHelper.SetFsmBool($"/__SYSTEM/THE GRID/RANK {r}", "rankblessing", isRankBlessing);
                }

                // Sync StatsLogger.CurrentDayStats.Blessing enum property (skipped by primitive CaptureStatsLogger)
                SyncStatsLoggerBlessingEnum(activeBlessing);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SystemState] SyncBlessingAndCurseUi warning: {ex.Message}");
            }
        }

        private static void SyncStatsLoggerBlessingEnum(string activeBlessing)
        {
            try
            {
                var slGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM/StatsLogger");
                if (slGo == null) return;
                var sl = slGo.GetComponent<StatsLogger>();
                if (sl == null || sl.CurrentDayStats == null) return;

                var prop = sl.CurrentDayStats.GetType().GetProperty("Blessing", BindingFlags.Public | BindingFlags.Instance);
                if (prop == null || !prop.CanWrite || !prop.PropertyType.IsEnum) return;

                string enumName = BlessingRestorePolicy.ResolveStatsLoggerEnumName(activeBlessing);
                if (Enum.TryParse(prop.PropertyType, enumName, ignoreCase: true, out object parsed))
                    prop.SetValue(sl.CurrentDayStats, parsed);
            }
            catch { }
        }

        /// <summary>
        /// Refreshes Blueprint (Tab) sub-panels whose native FSMs only run on day boot (Begin at ZERO STAR),
        /// so mid-day unlocks (Permanent Additions, Chess Power, Red Envelopes, Sanctum Sigils, Dare Letter)
        /// stay visible on the Blueprint screen immediately after QuickLoad.
        /// </summary>
        public static void SyncBlueprintSubPanels()
        {
            try
            {
                // 1. PERMANENT ADDITIONS (Orchard, Gemstone Cavern, Grotto, West Gate, Satellite Dish, Blue Tents)
                bool anyPermanent =
                    (FsmHelper.GetFsmBool("/Global Persitent Manager", "Apple Orchard Open") ?? false) ||
                    (FsmHelper.GetFsmBool("/Global Persitent Manager", "Gemstone Cavern Open") ?? false) ||
                    (FsmHelper.GetFsmBool("/Global Persitent Manager", "Grotto Open") ?? false) ||
                    (FsmHelper.GetFsmBool("/Global Persitent Manager", "West Gate Open") ?? false) ||
                    (FsmHelper.GetFsmBool("/Global Persitent Manager", "DATA PACKET") ?? false) ||
                    (FsmHelper.GetFsmBool("/Global Persitent Manager", "blue tents") ?? false);

                var permGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /PERMANENT ADDITIONS", useCache: false);
                if (permGo != null)
                {
                    if (anyPermanent && !permGo.activeSelf)
                        permGo.SetActive(true);
                    if (permGo.activeSelf)
                        FsmHelper.FindFsm(permGo)?.SendEvent("Begin");
                }

                // 2. CHESS (ROOK / PAWN / BISHOP / KNIGHT / QUEEN / KING)
                var chessGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /CHESS", useCache: false);
                if (chessGo != null)
                {
                    string[] pieces = { "ROOK", "PAWN", "BISHOP", "KNIGHT", "QUEEN", "KING" };
                    for (int i = 0; i < pieces.Length; i++)
                    {
                        var p = chessGo.transform.Find(pieces[i]);
                        if (p != null && p.gameObject.activeSelf)
                            p.gameObject.SetActive(false);
                    }
                    FsmHelper.FindFsm(chessGo)?.SendEvent("Begin");
                }

                // 3. RED ENVELOPES (Envelope 1..7)
                var envGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /RED ENVELOPES", useCache: false);
                if (envGo != null)
                {
                    for (int i = 1; i <= 7; i++)
                    {
                        var e = envGo.transform.Find($"Envelope {i}");
                        if (e != null && e.gameObject.activeSelf)
                            e.gameObject.SetActive(false);
                    }
                    FsmHelper.FindFsm(envGo)?.SendEvent("Begin");
                }

                // 4. SIGILS (8 Sanctum Sigils — State 1 clears children and checks all 8 Global Persistent bools)
                var sigilsGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /SIGILS", useCache: false);
                var sigilsFsm = FsmHelper.FindFsm(sigilsGo);
                if (sigilsFsm?.Fsm != null)
                {
                    if (sigilsFsm.Fsm.GetState("State 1") != null)
                        sigilsFsm.Fsm.SetState("State 1");
                    else
                        sigilsFsm.SendEvent("Begin");
                }

                // 5. DARES (Dare Mode / Dare Letter Read)
                var daresGo = SceneCache.FindByPath("/UI OVERLAY CAM/MENU/Blue Print /DARES", useCache: false);
                if (daresGo != null)
                    FsmHelper.FindFsm(daresGo)?.SendEvent("Update");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SystemState] SyncBlueprintSubPanels warning: {ex.Message}");
            }
        }
    }

    public enum BlessingRestoreMode
    {
        NoBlessing = 0,
        ActiveBlessing = 1,
        Curse = 2
    }

    /// <summary>
    /// Pure, unit-testable policy for restoring Shrine Blessings and Curses on QuickLoad.
    /// </summary>
    public static class BlessingRestorePolicy
    {
        public static BlessingRestoreMode Classify(string blessingName, bool curseMode)
        {
            if (curseMode || string.Equals(blessingName?.Trim(), "Curse", StringComparison.OrdinalIgnoreCase))
                return BlessingRestoreMode.Curse;

            if (!string.IsNullOrWhiteSpace(blessingName))
                return BlessingRestoreMode.ActiveBlessing;

            return BlessingRestoreMode.NoBlessing;
        }

        public static string ResolveBlessingBadgeChildName(string blessingName)
        {
            if (string.IsNullOrWhiteSpace(blessingName)) return string.Empty;
            string trimmed = blessingName.Trim();
            switch (trimmed.ToUpperInvariant())
            {
                case "WANDERER": return "Wanderer Text";
                case "DREAMER": return "Dreamer Text";
                case "ASTROLOGER":
                case "ASTROLGER": return "Astrolger Text";
                case "THINKER": return "Thinker Text";
                case "MINSTREL": return "Minstrel Text";
                case "PIONEER": return "Pioneer Text";
                case "NOBLE": return "Noble Text";
                case "MERCHANT": return "Merchant Text";
                default: return trimmed;
            }
        }

        public static bool IsRankBlessing(string blessingName)
        {
            if (string.IsNullOrWhiteSpace(blessingName)) return false;
            string trimmed = blessingName.Trim();
            return string.Equals(trimmed, "Wanderer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "Noble", StringComparison.OrdinalIgnoreCase);
        }

        public static string ResolveStatsLoggerEnumName(string blessingName)
        {
            if (string.IsNullOrWhiteSpace(blessingName)) return "None";
            string compact = blessingName.Trim().Replace(" ", string.Empty);
            return compact;
        }
    }
}
