using System;
using System.Collections;
using Il2Cpp;
using Il2CppBluePrince.UI;
using MelonLoader;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityStandardAssets.Characters.FirstPerson;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Overrides;
using YggBpQuickSave.Utils;

namespace YggBpQuickSave.UI
{
    /// <summary>
    /// Pure state classification rules for Blue Prince's Tab/Inventory menu (/UI OVERLAY CAM/MENU)
    /// and player freeze state, kept independent of Il2Cpp types for direct unit testing.
    /// </summary>
    public static class ExplorationUiPolicy
    {
        public static bool IsMenuIdleState(string activeState)
        {
            return string.Equals(activeState, "start", StringComparison.Ordinal) ||
                   string.Equals(activeState, "start 2", StringComparison.Ordinal);
        }

        public static bool IsMenuOpenState(string activeState)
        {
            return string.Equals(activeState, "Menu State", StringComparison.Ordinal) ||
                   string.Equals(activeState, "State 2", StringComparison.Ordinal) ||
                   string.Equals(activeState, "State 5", StringComparison.Ordinal) ||
                   string.Equals(activeState, "RESET SYSTEM MENU", StringComparison.Ordinal) ||
                   string.Equals(activeState, "Check", StringComparison.Ordinal) ||
                   string.Equals(activeState, "Check canopen", StringComparison.Ordinal) ||
                   string.Equals(activeState, "Check canopen 2", StringComparison.Ordinal);
        }

        public static bool IsMenuBlockedState(string activeState)
        {
            if (string.IsNullOrEmpty(activeState))
                return true;

            return string.Equals(activeState, "State 11", StringComparison.Ordinal) ||
                   string.Equals(activeState, "DRAFTING MAP", StringComparison.Ordinal) ||
                   string.Equals(activeState, "DRAFTING MAP 2", StringComparison.Ordinal) ||
                   string.Equals(activeState, "State 4", StringComparison.Ordinal) ||
                   string.Equals(activeState, "State 10", StringComparison.Ordinal);
        }

        public static bool IsFpsIdleState(string activeState)
        {
            return string.Equals(activeState, "State 1", StringComparison.Ordinal) ||
                   string.Equals(activeState, "State 7", StringComparison.Ordinal);
        }

        public static bool ShouldHealMenuAfterLoad(
            bool gameObjectActive,
            bool fsmEnabled,
            string activeState,
            bool blueprintOpen,
            bool paused,
            bool currentlyFrozen)
        {
            return !gameObjectActive ||
                   !fsmEnabled ||
                   !IsMenuIdleState(activeState) ||
                   blueprintOpen ||
                   paused ||
                   currentlyFrozen;
        }

        public static bool ShouldWatchdogHealMenu(
            bool anyLegitimateModalOpen,
            bool gameObjectActive,
            bool fsmEnabled,
            string activeState)
        {
            if (anyLegitimateModalOpen)
                return false;

            return !gameObjectActive || !fsmEnabled || IsMenuBlockedState(activeState);
        }
    }

    /// <summary>
    /// Proactively guarantees that Blue Prince's Tab/Blueprint/Inventory menu (/UI OVERLAY CAM/MENU),
    /// R-Button room directory, Pause menu, BluePrinceUIManager UIScreen stack, FPSController freeze
    /// flags, and exploration cursor are all in a clean unlocked state after QuickLoad — plus a brief
    /// non-intrusive post-load watchdog that recovers any delayed straggler deactivate/Freeze events.
    /// </summary>
    public static class ExplorationUiGuard
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private const string MenuPath = "/UI OVERLAY CAM/MENU";
        private const string BlueprintPath = "/UI OVERLAY CAM/MENU/Blue Print ";
        private const string RButtonPath = "/UI OVERLAY CAM/R Button (R Press)";
        private const string PausePath = "/UI OVERLAY CAM/PAUSE";
        private const string EscapeMenuPath = "/UI OVERLAY CAM/Escape Menu (Esc Press)";
        private const string DraftUiPath = "/__SYSTEM/THE DRAFT/anchor/DRAFT UI";

        private static readonly string[] ModalOverlayPaths =
        {
            "/UI OVERLAY CAM/PAUSE/SYSTEM MENU",
            "/UI OVERLAY CAM/PAUSE/DIRECTORY",
            "/UI OVERLAY CAM/UI Documents/Document Exit",
            "/UI OVERLAY CAM/UI Documents/EXITCLICK",
            "/UI OVERLAY CAM/Computer System",
            "/UI OVERLAY CAM/Commissary Menu",
            "/UI OVERLAY CAM/Kitchen Menu",
            "/UI OVERLAY CAM/Giftshop Menu",
            "/UI OVERLAY CAM/Locksmith Menu",
            "/UI OVERLAY CAM/Bookshop Menu",
            "/UI OVERLAY CAM/Showroom Menu",
            "/UI OVERLAY CAM/Armory Menu",
            "/UI OVERLAY CAM/Trading Post Menu",
            "/UI OVERLAY CAM/Laundry Menu",
            "/UI OVERLAY CAM/Coatcheck Menu",
            "/UI OVERLAY CAM/Workshop Menu",
            "/UI OVERLAY CAM/Dining Room Menu",
            "/UI OVERLAY CAM/FEAST Menu",
            "/UI OVERLAY CAM/SHRINE MENU",
            "/UI OVERLAY CAM/Gear Wrench Menu",
            "/UI OVERLAY CAM/Clock Adjust Menu",
            "/UI OVERLAY CAM/Star Field",
            "/UI OVERLAY CAM/Planet Field",
            "/UI OVERLAY CAM/Locked Door",
            "/UI OVERLAY CAM/Locked Door_T",
            "/UI OVERLAY CAM/Locked Basement Door",
            "/UI OVERLAY CAM/Locked Sanctum Door",
            "/UI OVERLAY CAM/Locked Trunk",
            "/UI OVERLAY CAM/Reservoir Trunk",
            "/UI OVERLAY CAM/Cursed Trunk",
            "/UI OVERLAY CAM/Cursed Trunk 2",
            "/UI OVERLAY CAM/Trove Trunk",
            "/UI OVERLAY CAM/Locked Locker",
            "/UI OVERLAY CAM/Locked Vault"
        };

        private static int _watchdogGeneration;

        public static void CancelWatchdog()
        {
            _watchdogGeneration++;
        }

        public static void StartPostLoadWatchdog()
        {
            int gen = ++_watchdogGeneration;
            MelonCoroutines.Start(PostLoadWatchdogCoroutine(gen));
        }

        /// <summary>
        /// Authoritative end-of-QuickLoad pass: ensures no stale UIScreen, deactivated MENU/R-Button
        /// FSM, paused flag, draft flag, or FPSController freeze blocks Tab/Inventory after loading.
        /// Returns the number of broken gates repaired (0 when already completely healthy).
        /// </summary>
        public static int EnsureExplorationUiReady(string contextTag = "QuickLoad")
        {
            int repairs = 0;

            // 1. Clear any stuck-open UIScreen in BluePrinceUIManager so MENU.UIScreen.CanOpen == true
            repairs += ClearStuckOpenUIScreens(contextTag);

            // 2. Ensure /UI OVERLAY CAM/MENU (Tab / Blueprint / Inventory) is active and in resting state "start"
            repairs += HealTabMenu(contextTag);

            // 3. Ensure /UI OVERLAY CAM/R Button (R Press) is in "State 1" (checked by MENU before opening!)
            repairs += HealRButton(contextTag);

            // 4. Ensure /UI OVERLAY CAM/PAUSE & Escape Menu are unpaused and ready (checked by MENU's Pause check!)
            repairs += HealPauseAndEscape(contextTag);

            // 5. Ensure DRAFT UI is not flagged as active
            var draftFsm = FsmHelper.FindFsm(SceneCache.FindByPath(DraftUiPath));
            if (draftFsm != null)
            {
                if (FsmVarCI.GetBool(draftFsm, "on"))
                {
                    FsmVarCI.SetBoolAll(draftFsm, "on", false);
                    repairs++;
                    Logger.Warning($"[{contextTag}] Cleared stale DRAFT UI 'on' flag.");
                }
                if (FsmVarCI.GetBool(draftFsm, "are drafting"))
                {
                    FsmVarCI.SetBoolAll(draftFsm, "are drafting", false);
                    repairs++;
                    Logger.Warning($"[{contextTag}] Cleared stale DRAFT UI 'are drafting' flag.");
                }
            }

            // 6. Ensure FPSController - Prince is unfrozen (MENU's Check aborts if currently frozen == true!)
            repairs += HealPlayerFreezeAndCursor(contextTag, forceCursorReset: true);

            if (repairs > 0)
                Logger.Msg($"[{contextTag}] ExplorationUiGuard applied {repairs} UI/input repair(s).");

            return repairs;
        }

        private static IEnumerator PostLoadWatchdogCoroutine(int gen)
        {
            // Check twice for delayed room/pickup/PLAN MANAGEMENT straggler events (e.g. 0.4s-0.8s Wait timers)
            float[] delays = { 0.35f, 0.65f };
            for (int d = 0; d < delays.Length; d++)
            {
                float until = Time.unscaledTime + delays[d];
                while (Time.unscaledTime < until)
                {
                    if (gen != _watchdogGeneration || SafetyGuard.QuickLoadInProgress)
                        yield break;
                    yield return null;
                }

                if (gen != _watchdogGeneration || SafetyGuard.QuickLoadInProgress)
                    yield break;

                if (!string.Equals(SceneManager.GetActiveScene().name, "Mount Holly Estate", StringComparison.Ordinal))
                    yield break;

                // Never interfere if the player legitimately opened a menu, draft, document, or modal
                if (IsAnyLegitimateModalOpen())
                    yield break;

                int repairs = 0;

                // Recover orphaned MENU lockout (e.g. delayed "deactivate" -> State 11 or "disable" -> DRAFTING MAP)
                var menuGo = SceneCache.FindByPath(MenuPath, useCache: false);
                var menuFsm = FsmHelper.FindFsm(menuGo);
                string menuState = menuFsm?.ActiveStateName ?? string.Empty;
                bool menuActive = menuGo != null && menuGo.activeSelf;
                bool menuFsmEnabled = menuFsm != null && menuFsm.enabled;

                if (ExplorationUiPolicy.ShouldWatchdogHealMenu(
                        anyLegitimateModalOpen: false,
                        gameObjectActive: menuActive,
                        fsmEnabled: menuFsmEnabled,
                        activeState: menuState))
                {
                    repairs += HealTabMenu("PostLoadWatchdog");
                }

                // Recover orphaned R Button deactivation (State 7) which blocks MENU's r current state == "State 1" check
                var rGo = SceneCache.FindByPath(RButtonPath, useCache: false);
                var rFsm = FsmHelper.FindFsm(rGo);
                if (rFsm != null && string.Equals(rFsm.ActiveStateName, "State 7", StringComparison.Ordinal))
                {
                    repairs += HealRButton("PostLoadWatchdog");
                }

                // Clear any stale UIScreen entry while no legitimate modal is open
                repairs += ClearStuckOpenUIScreens("PostLoadWatchdog");

                // Unfreeze player if a delayed Freeze arrived while no modal/interaction target is active
                var fpsFsm = FsmHelper.FindFsm(SceneCache.PlayerGo);
                if (fpsFsm != null &&
                    FsmVarCI.GetBool(fpsFsm, "currently frozen") &&
                    !FsmVarCI.GetBool(fpsFsm, "hasTarget") &&
                    !FsmVarCI.GetBool(fpsFsm, "are drafting"))
                {
                    repairs += HealPlayerFreezeAndCursor("PostLoadWatchdog", forceCursorReset: true);
                }

                if (repairs > 0)
                    Logger.Warning($"[PostLoadWatchdog] Recovered {repairs} delayed Tab/UI lockout(s) after QuickLoad.");
            }
        }

        private static int ClearStuckOpenUIScreens(string contextTag)
        {
            int repairs = 0;
            try
            {
                var uiMgr = BluePrinceUIManager.Active;
                var opened = uiMgr?.OpenedScreens;
                if (opened != null && opened.Count > 0)
                {
                    for (int i = opened.Count - 1; i >= 0; i--)
                    {
                        var scr = opened[i];
                        if (scr == null) continue;
                        Logger.Warning($"[{contextTag}] Closing stuck open UIScreen '{scr.name}' in BluePrinceUIManager.");
                        uiMgr.CloseScreen(scr);
                        repairs++;
                    }
                }

                var menuGo = SceneCache.FindByPath(MenuPath, useCache: false);
                var menuScreen = menuGo != null ? menuGo.GetComponent<UIScreen>() : null;
                if (menuScreen != null)
                {
                    if (!menuScreen.enabled)
                    {
                        menuScreen.enabled = true;
                        repairs++;
                        Logger.Warning($"[{contextTag}] Re-enabled UIScreen on {MenuPath}.");
                    }
                    if (menuScreen.IsActive)
                    {
                        menuScreen.RegisterClosed();
                        repairs++;
                        Logger.Warning($"[{contextTag}] Reset stuck IsActive flag on {MenuPath} UIScreen.");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[{contextTag}] UIScreen audit warning: {ex.Message}");
            }
            return repairs;
        }

        private static int HealTabMenu(string contextTag)
        {
            int repairs = 0;
            try
            {
                var menuGo = SceneCache.FindByPath(MenuPath, useCache: false);
                if (menuGo == null) return 0;

                bool wasActive = menuGo.activeSelf;
                if (!wasActive)
                {
                    menuGo.SetActive(true);
                    repairs++;
                    Logger.Warning($"[{contextTag}] Re-activated inactive {MenuPath}.");
                }

                var bpGo = SceneCache.FindByPath(BlueprintPath, useCache: false);
                if (bpGo != null && !bpGo.activeSelf)
                {
                    bpGo.SetActive(true);
                    repairs++;
                    Logger.Warning($"[{contextTag}] Re-activated inactive {BlueprintPath}.");
                }

                var menuFsm = FsmHelper.FindFsm(menuGo);
                if (menuFsm != null)
                {
                    bool wasEnabled = menuFsm.enabled;
                    string state = menuFsm.ActiveStateName ?? string.Empty;
                    bool bpOpen = FsmVarCI.GetBool(menuFsm, "BlueprintOpen");
                    bool paused = FsmVarCI.GetBool(menuFsm, "paused");
                    bool frozen = FsmVarCI.GetBool(menuFsm, "currently frozen");

                    if (ExplorationUiPolicy.ShouldHealMenuAfterLoad(wasActive, wasEnabled, state, bpOpen, paused, frozen))
                    {
                        if (!menuFsm.enabled)
                            menuFsm.enabled = true;

                        FsmVarCI.SetBoolAll(menuFsm, "BlueprintOpen", false);
                        FsmVarCI.SetBoolAll(menuFsm, "paused", false);
                        FsmVarCI.SetBoolAll(menuFsm, "currently frozen", false);

                        if (!ExplorationUiPolicy.IsMenuIdleState(state))
                        {
                            Logger.Warning($"[{contextTag}] Recovering {MenuPath} FSM from state '{state}' -> 'start'.");
                            menuFsm.SendEvent("activate");
                            if (!ExplorationUiPolicy.IsMenuIdleState(menuFsm.ActiveStateName))
                                FsmSnapshotter.RestoreFsmStateSafe(menuFsm, "start");
                        }

                        var culler = menuGo.GetComponent<Culler>();
                        if (culler != null && culler.CullingType != CullingState.Forced_off)
                        {
                            culler.CullingType = CullingState.Forced_off;
                            culler.TurnOff();
                        }

                        repairs++;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[{contextTag}] HealTabMenu warning: {ex.Message}");
            }
            return repairs;
        }

        private static int HealRButton(string contextTag)
        {
            int repairs = 0;
            try
            {
                var rGo = SceneCache.FindByPath(RButtonPath, useCache: false);
                if (rGo == null) return 0;

                if (!rGo.activeSelf)
                {
                    rGo.SetActive(true);
                    repairs++;
                    Logger.Warning($"[{contextTag}] Re-activated inactive {RButtonPath}.");
                }

                var rFsm = FsmHelper.FindFsm(rGo);
                if (rFsm != null)
                {
                    bool needsState = !string.Equals(rFsm.ActiveStateName, "State 1", StringComparison.Ordinal);
                    bool needsFlags = FsmVarCI.GetBool(rFsm, "currently frozen") || FsmVarCI.GetBool(rFsm, "blueprintOpen");
                    if (!rFsm.enabled || needsState || needsFlags)
                    {
                        if (!rFsm.enabled) rFsm.enabled = true;
                        FsmVarCI.SetBoolAll(rFsm, "currently frozen", false);
                        FsmVarCI.SetBoolAll(rFsm, "blueprintOpen", false);
                        if (needsState)
                        {
                            Logger.Warning($"[{contextTag}] Recovering {RButtonPath} FSM from state '{rFsm.ActiveStateName}' -> 'State 1'.");
                            rFsm.SendEvent("Begin");
                            if (!string.Equals(rFsm.ActiveStateName, "State 1", StringComparison.Ordinal))
                                FsmSnapshotter.RestoreFsmStateSafe(rFsm, "State 1");
                        }
                        repairs++;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[{contextTag}] HealRButton warning: {ex.Message}");
            }
            return repairs;
        }

        private static int HealPauseAndEscape(string contextTag)
        {
            int repairs = 0;
            try
            {
                var pauseGo = SceneCache.FindByPath(PausePath, useCache: false);
                if (pauseGo != null)
                {
                    if (!pauseGo.activeSelf)
                    {
                        pauseGo.SetActive(true);
                        repairs++;
                    }
                    var pauseFsm = FsmHelper.FindFsm(pauseGo);
                    if (pauseFsm != null)
                    {
                        bool paused = FsmVarCI.GetBool(pauseFsm, "paused");
                        bool busy = FsmVarCI.GetBool(pauseFsm, "isBusy");
                        bool wrongState = !string.Equals(pauseFsm.ActiveStateName, "State 1", StringComparison.Ordinal);
                        if (!pauseFsm.enabled || paused || busy || wrongState)
                        {
                            if (!pauseFsm.enabled) pauseFsm.enabled = true;
                            FsmVarCI.SetBoolAll(pauseFsm, "paused", false);
                            FsmVarCI.SetBoolAll(pauseFsm, "isBusy", false);
                            if (wrongState)
                            {
                                Logger.Warning($"[{contextTag}] Recovering {PausePath} FSM from state '{pauseFsm.ActiveStateName}' -> 'State 1'.");
                                FsmSnapshotter.RestoreFsmStateSafe(pauseFsm, "State 1");
                            }
                            repairs++;
                        }
                    }
                }

                var escGo = SceneCache.FindByPath(EscapeMenuPath, useCache: false);
                if (escGo != null)
                {
                    if (!escGo.activeSelf)
                    {
                        escGo.SetActive(true);
                        repairs++;
                    }
                    var escFsm = FsmHelper.FindFsm(escGo);
                    if (escFsm != null)
                    {
                        bool wrongState = !string.Equals(escFsm.ActiveStateName, "PRESS ESC ", StringComparison.Ordinal);
                        bool badFlags = FsmVarCI.GetBool(escFsm, "currently frozen") ||
                                        FsmVarCI.GetBool(escFsm, "isBusy") ||
                                        FsmVarCI.GetBool(escFsm, "pauseUp");
                        if (!escFsm.enabled || wrongState || badFlags)
                        {
                            if (!escFsm.enabled) escFsm.enabled = true;
                            FsmVarCI.SetBoolAll(escFsm, "currently frozen", false);
                            FsmVarCI.SetBoolAll(escFsm, "isBusy", false);
                            FsmVarCI.SetBoolAll(escFsm, "pauseUp", false);
                            if (wrongState)
                            {
                                Logger.Warning($"[{contextTag}] Recovering {EscapeMenuPath} FSM from state '{escFsm.ActiveStateName}' -> 'PRESS ESC '.");
                                escFsm.SendEvent("Begin");
                                if (!string.Equals(escFsm.ActiveStateName, "PRESS ESC ", StringComparison.Ordinal))
                                    FsmSnapshotter.RestoreFsmStateSafe(escFsm, "PRESS ESC ");
                            }
                            repairs++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[{contextTag}] HealPauseAndEscape warning: {ex.Message}");
            }
            return repairs;
        }

        private static int HealPlayerFreezeAndCursor(string contextTag, bool forceCursorReset)
        {
            int repairs = 0;
            try
            {
                var playerGo = SceneCache.PlayerGo;
                var fpsFsm = FsmHelper.FindFsm(playerGo);
                if (fpsFsm != null)
                {
                    bool isFrozen = FsmVarCI.GetBool(fpsFsm, "currently frozen");
                    bool hasTarget = FsmVarCI.GetBool(fpsFsm, "hasTarget");
                    bool areDrafting = FsmVarCI.GetBool(fpsFsm, "are drafting");
                    string st = fpsFsm.ActiveStateName ?? string.Empty;
                    bool badState = !ExplorationUiPolicy.IsFpsIdleState(st);

                    if (isFrozen || hasTarget || areDrafting || badState)
                    {
                        Logger.Warning(
                            $"[{contextTag}] Unfreezing FPSController - Prince from state '{st}' " +
                            $"(frozen={isFrozen}, hasTarget={hasTarget}, drafting={areDrafting}).");

                        FsmVarCI.SetBoolAll(fpsFsm, "currently frozen", false);
                        FsmVarCI.SetBoolAll(fpsFsm, "hasTarget", false);
                        FsmVarCI.SetBoolAll(fpsFsm, "are drafting", false);

                        var fpc = playerGo != null ? playerGo.GetComponent<FirstPersonController>() : null;
                        if (fpc != null)
                        {
                            fpc.m_CanMove = true;
                            fpc.m_CanRotate = true;
                            if (!fpc.enabled) fpc.enabled = true;
                        }

                        // Jump cleanly to State 7 (restores MainCamera to FirstPersonCharacter + NewCursor = 2
                        // without UNFROZEN's 0.1s NewCursor = 0 flicker or pending Wait timers in State 10).
                        FsmSnapshotter.RestoreFsmStateSafe(fpsFsm, "State 7");
                        repairs++;
                    }
                }

                if (forceCursorReset)
                {
                    // QuickSave is triggered from the Pause Menu (where NewCursor/CurrentCursor are 1 or 5),
                    // and item pickup restores briefly set NewCursor = 0. Ensure Global Manager is in
                    // Cursor Check 2 with default exploration reticle (2-CURSOR_FAINT).
                    var gmFsm = FsmHelper.FindFsm(SceneCache.GlobalManagerGo);
                    if (gmFsm != null && !string.Equals(gmFsm.ActiveStateName, "Cursor Check 2", StringComparison.Ordinal))
                        FsmSnapshotter.RestoreFsmStateSafe(gmFsm, "Cursor Check 2");

                    FsmHelper.SetFsmInt("/Global Manager", "NewCursor", 2);
                    FsmHelper.SetFsmInt("/Global Manager", "CurrentCursor", -1);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[{contextTag}] HealPlayerFreezeAndCursor warning: {ex.Message}");
            }
            return repairs;
        }

        private static bool IsAnyLegitimateModalOpen()
        {
            // 1. Tab / Blueprint menu legitimately opened by the player
            var menuFsm = FsmHelper.FindFsm(SceneCache.FindByPath(MenuPath, useCache: false));
            if (menuFsm != null &&
                (FsmVarCI.GetBool(menuFsm, "BlueprintOpen") || ExplorationUiPolicy.IsMenuOpenState(menuFsm.ActiveStateName)))
            {
                return true;
            }

            // 2. Pause menu legitimately opened by the player
            var pauseFsm = FsmHelper.FindFsm(SceneCache.FindByPath(PausePath, useCache: false));
            if (pauseFsm != null && FsmVarCI.GetBool(pauseFsm, "paused"))
                return true;

            // 3. Drafting UI legitimately active
            var draftFsm = FsmHelper.FindFsm(SceneCache.FindByPath(DraftUiPath, useCache: false));
            if (draftFsm != null && (FsmVarCI.GetBool(draftFsm, "on") || FsmVarCI.GetBool(draftFsm, "are drafting")))
                return true;

            // 4. Player interacting with an in-world camera target (safe, puzzle, terminal, etc.)
            var fpsFsm = FsmHelper.FindFsm(SceneCache.PlayerGo);
            if (fpsFsm != null && (FsmVarCI.GetBool(fpsFsm, "hasTarget") || FsmVarCI.GetBool(fpsFsm, "are drafting")))
                return true;

            // 5. Any document, terminal, shop, shrine, or locked-door modal active
            for (int i = 0; i < ModalOverlayPaths.Length; i++)
            {
                var go = SceneCache.FindByPath(ModalOverlayPaths[i], useCache: false);
                if (go != null && go.activeInHierarchy)
                    return true;
            }

            return false;
        }
    }
}
