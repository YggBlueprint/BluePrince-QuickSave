using System;
using System.IO;
using Il2Cpp;
using Il2CppHutongGames.PlayMaker.Actions;
using Il2CppTMPro;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Config;
using YggBpQuickSave.UI;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave
{
    /// <summary>
    /// Integrates "QUICKSAVE & QUIT" into the Pause Menu (preserving "CALL IT A DAY"),
    /// dims/blocks it when SafetyGuard.CanSave() returns false, and hooks Blue Prince's
    /// native Call-it-a-Day save completion to delete the consumed quicksave and fire OnDayCommitted.
    /// </summary>
    public static class InGameMenuManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private static PlayMakerFSM _saveAndQuitFsm;
        private static TextMeshPro _buttonTmp;
        private static string _originalText;
        private static bool _hasOriginalText;
        private static Color _originalColor = Color.white;
        private static bool _hasOriginalColor;
        private static bool _dayCommittedHooked;
        private static bool _realSaveInFlight;
        private static bool _quickSaveInFlight;

        public static void OnSceneReset()
        {
            _saveAndQuitFsm = null;
            _buttonTmp = null;
            _originalText = null;
            _hasOriginalText = false;
            _hasOriginalColor = false;
            _dayCommittedHooked = false;
            _realSaveInFlight = false;
            _quickSaveInFlight = false;
        }

        public static void OnInGameSceneReady()
        {
            OnSceneReset();
            HookSaveAndQuitButton();
            HookCallItADayCommit();
        }

        public static void OnDayBootComplete()
        {
            int currentDay = SafetyGuard.GetCurrentDay();
            if (SafetyGuard.IsDayEligible(currentDay))
            {
                // Defensive: also disable the ActivateGameObject action on State 1 in case something jumps directly there
                if (_saveAndQuitFsm != null)
                {
                    var state1 = _saveAndQuitFsm.Fsm.GetState("State 1");
                    if (state1 != null && state1.Actions != null && state1.Actions.Length > 2)
                    {
                        var act = state1.Actions[2]?.TryCast<ActivateGameObject>();
                        if (act != null) act.activate = false;
                    }
                }

                // Set the default Day 2+ label here without calling SafetyGuard.CanSave() mid-boot
                // (at ZERO STAR, QuickLoad or the first physics/grounding frame may not have settled yet).
                // Live SafetyGuard availability is evaluated whenever the Pause Menu opens/hovers or QuickLoad finishes.
                if (_buttonTmp != null)
                {
                    if (_hasOriginalColor) _buttonTmp.color = _originalColor;
                    _buttonTmp.text = "\n\n\n\nQUICKSAVE & QUIT";
                }
            }
            else
            {
                Logger.Msg($"[InGameMenu] Day {currentDay} < Day {SafetyGuard.MinimumQuickSaveDay}: leaving native SAVE & QUIT active.");
                RefreshButtonVisual();
            }
        }

        private static void HookSaveAndQuitButton()
        {
            var saveAndQuitButton = SceneCache.FindByPath("/UI OVERLAY CAM/PAUSE/SYSTEM MENU/SETTINGS/SAVE & QUIT");
            if (saveAndQuitButton == null)
            {
                Logger.Warning("[InGameMenu] Could not find 'SAVE & QUIT' button.");
                return;
            }

            var fsm = FsmHelper.FindFsm(saveAndQuitButton);
            if (fsm == null)
            {
                Logger.Warning("[InGameMenu] No PlayMakerFSM on 'SAVE & QUIT' button.");
                return;
            }

            _saveAndQuitFsm = fsm;
            _buttonTmp = saveAndQuitButton.GetComponentInChildren<TextMeshPro>(true);
            if (_buttonTmp != null)
            {
                _originalText = _buttonTmp.text;
                _hasOriginalText = true;
                _originalColor = _buttonTmp.color;
                _hasOriginalColor = true;
            }

            // Refresh enabled/dimmed look whenever Pause Menu opens (Prestate 3), un-hovers (State 8), or hovers (State 9)
            FsmHookManager.OnStateEnter(fsm, "Prestate 3", _ => RefreshButtonVisual());
            FsmHookManager.OnStateEnter(fsm, "State 8", _ => RefreshButtonVisual());
            FsmHookManager.OnStateEnter(fsm, "State 9", _ => RefreshButtonVisual(preserveHoverColor: true));

            // Intercept "click" cleanly via Harmony Fsm.ProcessEvent (no polling, no dummy FsmBool!)
            FsmHookManager.InterceptEvent(fsm, "click", (_, _) =>
            {
                if (_quickSaveInFlight) return false;

                // Day 1 has no vanilla ES3 save file yet — let Blue Prince's native SAVE & QUIT run untouched.
                if (!SafetyGuard.IsDayEligible(SafetyGuard.GetCurrentDay()))
                    return true;

                if (!SafetyGuard.CanSave(out string reason, invokedFromPauseMenu: true))
                {
                    Logger.Warning($"[InGameMenu] QuickSave blocked: {reason}");
                    LoadScreenMask.ShowNativePopup(reason);
                    RefreshButtonVisual();
                    return false; // Swallow click
                }

                _quickSaveInFlight = true;
                Logger.Msg("[InGameMenu] Performing QuickSave & Quit...");
                bool saved = SaveLoadManager.SaveToSlot(MainMenuManager.CapturedProfileSlot);
                if (!saved)
                {
                    _quickSaveInFlight = false;
                    LoadScreenMask.ShowNativePopup("QuickSave failed — see MelonLoader log.");
                    return false;
                }

                Logger.Msg("[InGameMenu] Quitting to Main Menu...");
                var saveSysGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM");
                var saveSysFsm = FsmHelper.FindFsm(saveSysGo);
                if (saveSysFsm != null)
                {
                    saveSysFsm.Fsm.SetState("Quit to main menu");
                }
                return false; // Swallow original Call-it-a-Day dialog transition
            });

            Logger.Msg("[InGameMenu] Hooked 'SAVE & QUIT' button (activates as QUICKSAVE & QUIT on Day 2+).");
        }

        public static void RefreshButtonVisual(bool preserveHoverColor = false)
        {
            if (_buttonTmp == null) return;

            if (!SafetyGuard.DayBootComplete || !SafetyGuard.IsDayEligible(SafetyGuard.GetCurrentDay()))
            {
                if (!preserveHoverColor && _hasOriginalColor) _buttonTmp.color = _originalColor;
                if (_hasOriginalText) _buttonTmp.text = _originalText;
                return;
            }

            bool safe = SafetyGuard.CanSave(out _, invokedFromPauseMenu: true);
            if (_hasOriginalColor)
            {
                if (!safe)
                    _buttonTmp.color = new Color(_originalColor.r * 0.55f, _originalColor.g * 0.55f, _originalColor.b * 0.55f, 0.55f);
                else if (!preserveHoverColor)
                    _buttonTmp.color = _originalColor;
            }
            _buttonTmp.text = safe
                ? "\n\n\n\nQUICKSAVE & QUIT"
                : "\n\n\n\nQUICKSAVE UNAVAILABLE";
        }

        private static void HookCallItADayCommit()
        {
            if (_dayCommittedHooked) return;
            var saveSysGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM");
            var saveSysFsm = FsmHelper.FindFsm(saveSysGo);
            if (saveSysFsm == null) return;

            _dayCommittedHooked = true;
            // Track when a real Call-it-a-Day ES3 save enters Wait for Save / Wait for Save 2,
            // and ONLY delete the quicksave once ES3 completes and enters Restart or Quit to main menu.
            FsmHookManager.OnStateEnter(saveSysFsm, "Wait for Save", _ => _realSaveInFlight = true);
            FsmHookManager.OnStateEnter(saveSysFsm, "Wait for Save 2", _ => _realSaveInFlight = true);
            FsmHookManager.OnStateEnter(saveSysFsm, "Restart", _ =>
            {
                if (_realSaveInFlight)
                {
                    _realSaveInFlight = false;
                    OnRealSaveCommitted();
                }
            });
            FsmHookManager.OnStateEnter(saveSysFsm, "Quit to main menu", _ =>
            {
                if (_realSaveInFlight)
                {
                    _realSaveInFlight = false;
                    OnRealSaveCommitted();
                }
            });
        }

        private static void OnRealSaveCommitted()
        {
            int slot = MainMenuManager.CapturedProfileSlot;
            int day = FsmHelper.GetFsmInt("/DAY", "Day", logError: false) ?? 0;

            string path = QuickSaveConfig.GetSlotFilePath(slot);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    Logger.Msg($"[InGameMenu] Real day save committed — deleted consumed quicksave: {path}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[InGameMenu] Failed to delete consumed quicksave '{path}': {ex.Message}");
            }

            QuickSaveApi.RaiseDayCommitted(slot, day);
        }
    }
}
