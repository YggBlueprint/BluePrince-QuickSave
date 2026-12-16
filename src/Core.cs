using System;
using System.Collections;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Config;
#if DEBUG
using YggBpQuickSave.DebugUtils;
#endif
using YggBpQuickSave.Engine;
using YggBpQuickSave.Overrides;
using YggBpQuickSave.UI;
using YggBpQuickSave.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: MelonInfo(typeof(YggBpQuickSave.Core), "YggBp-QuickSave", "0.93", "YggBlueprint", null)]
[assembly: MelonGame("Dogubomb", "BLUE PRINCE")]

namespace YggBpQuickSave
{
    public class Core : MelonMod
    {
        public static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private HarmonyLib.Harmony _harmony;
        private IEnumerator _quickLoadCoroutine;
        private bool _isMainMenu;
        private bool _isEstate;

        public override void OnInitializeMelon()
        {
            QuickSaveConfig.Initialize();
            RuleLoader.LoadAll();

            _harmony = new HarmonyLib.Harmony("yggbp.quicksave.v2");
            _harmony.PatchAll(typeof(FsmEnterStatePatch));
            _harmony.PatchAll(typeof(FsmProcessEventPatch));

            Logger.Msg("YggBp-QuickSave v0.93 initialized.");
        }

        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            Logger.Msg($"[Core] Scene Initialized: {sceneName}");
            SceneCache.Reset();
            FsmHookManager.OnSceneLoaded();
            SafetyGuard.Reset();
            DraftVariantTracker.Reset();
            SceneBaselineTracker.Reset();
            WorldStreamingManager.Reset();
            RoomEngineStateOverride.ResetBaseline();
            ExplorationUiGuard.CancelWatchdog();
            LoadScreenMask.Hide();

            _isMainMenu = string.Equals(sceneName, "Main Menu", StringComparison.Ordinal);
            _isEstate = string.Equals(sceneName, "Mount Holly Estate", StringComparison.Ordinal);

            if (_isMainMenu)
            {
                MainMenuManager.OnMainMenuReady();
            }
            else if (_isEstate)
            {
                InGameMenuManager.OnInGameSceneReady();

                var dayGo = SceneCache.DayGo;
                var dayFsm = FsmHelper.FindFsm(dayGo);
                if (dayFsm != null)
                {
                    // Show black fade early if we know we're about to QuickLoad
                    if (MainMenuManager.ShouldLoadQuicksave)
                        LoadScreenMask.Show("Loading estate...");

                    FsmHookManager.OnStateEnter(dayFsm, "ZERO STAR", _ =>
                    {
                        SafetyGuard.DayBootComplete = true;
                        InGameMenuManager.OnDayBootComplete();
                        SceneBaselineTracker.CaptureInitialWorldBaselines();
                        WorldStreamingManager.CaptureBaseline();
                        RoomEngineStateOverride.CaptureBaseline();

                        if (MainMenuManager.ShouldLoadQuicksave)
                        {
                            MainMenuManager.ShouldLoadQuicksave = false;
                            int currentDay = SafetyGuard.GetCurrentDay();
                            if (!SafetyGuard.IsDayEligible(currentDay))
                            {
                                Logger.Warning($"[Core] DAY reached ZERO STAR on Day {currentDay} (< {SafetyGuard.MinimumQuickSaveDay}) -> skipping QuickLoad.");
                                LoadScreenMask.Hide();
                            }
                            else
                            {
                                Logger.Msg("[Core] DAY reached ZERO STAR -> starting QuickLoad coroutine...");
                                _quickLoadCoroutine = SaveLoadManager.LoadFromSlotCoroutine(MainMenuManager.CapturedProfileSlot);
                                MelonCoroutines.Start(_quickLoadCoroutine);
                            }
                        }
                    });
                }
                else
                {
                    SafetyGuard.DayBootComplete = true;
                    InGameMenuManager.OnDayBootComplete();
                }
            }
        }

        public override void OnSceneWasUnloaded(int buildIndex, string sceneName)
        {
            FsmHookManager.OnSceneUnloaded();
            SceneCache.Reset();
            WorldStreamingManager.Reset();
            RoomEngineStateOverride.ResetBaseline();
            ExplorationUiGuard.CancelWatchdog();
            LoadScreenMask.Hide();

            if (string.Equals(sceneName, "Main Menu", StringComparison.Ordinal))
                MainMenuManager.OnMainMenuLeft();
            else if (string.Equals(sceneName, "Mount Holly Estate", StringComparison.Ordinal))
                InGameMenuManager.OnSceneReset();

            _isMainMenu = false;
            _isEstate = false;
        }

        public override void OnUpdate()
        {
            FsmHookManager.OnUpdate();

            if (_isMainMenu)
            {
                MainMenuManager.OnUpdate();
            }
            else if (_isEstate)
            {
                DraftVariantTracker.Tick();
                SceneBaselineTracker.Tick();
#if DEBUG
                DebugInputHandler.HandleInput();
#endif
            }
        }

        public override void OnGUI()
        {
            if (LoadScreenMask.IsActive)
                LoadScreenMask.OnGUI();
        }
    }
}
