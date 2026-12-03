using System;
using System.Collections.Generic;
using System.IO;
using Il2Cpp;
using Il2CppHutongGames.PlayMaker;
using Il2CppTMPro;
using MelonLoader;
using YggBpQuickSave.Config;
using YggBpQuickSave.Schema;
using YggBpQuickSave.UI;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave
{
    /// <summary>
    /// Pure layout helper for computing how far outward the Continue button's
    /// Arrow_selector left/right pivots should shift when the label widens.
    /// </summary>
    public static class ContinueArrowLayout
    {
        // Continue Click FSM (State 4 / hover) bumps CONTINUE TEXT fontSize from 2.5 -> 2.8 while Arrow_selector is shown.
        public const float HoverContinueFontSize = 2.8f;
        public const float FallbackQuicksaveHalfExpand = 1.0f;

        /// <summary>
        /// Computes the symmetric outward X shift (in Arrow_selector local units) for each arrow pivot
        /// so the gap between the arrows and the rendered text matches vanilla CONTINUE at hover font size.
        /// </summary>
        public static float ComputeHalfWidthExpansion(
            float vanillaWidth,
            float targetWidth,
            float currentFontSize,
            float tmpScaleX = 1f,
            float arrowSelectorScaleX = 1f,
            float hoverFontSize = HoverContinueFontSize,
            float fallbackHalfExpand = FallbackQuicksaveHalfExpand)
        {
            if (float.IsNaN(vanillaWidth) || float.IsInfinity(vanillaWidth) ||
                float.IsNaN(targetWidth) || float.IsInfinity(targetWidth) ||
                vanillaWidth <= 0.01f || targetWidth <= 0.01f)
            {
                return fallbackHalfExpand;
            }

            float extraWidth = targetWidth - vanillaWidth;
            if (extraWidth <= 0.001f)
                return 0f;

            float fontScale = (!float.IsNaN(currentFontSize) && !float.IsInfinity(currentFontSize) &&
                               currentFontSize > 0.01f && hoverFontSize > currentFontSize)
                ? (hoverFontSize / currentFontSize)
                : 1f;

            float spaceScale = (!float.IsNaN(tmpScaleX) && !float.IsInfinity(tmpScaleX) &&
                                !float.IsNaN(arrowSelectorScaleX) && !float.IsInfinity(arrowSelectorScaleX) &&
                                tmpScaleX > 0.0001f && arrowSelectorScaleX > 0.0001f)
                ? (tmpScaleX / arrowSelectorScaleX)
                : 1f;

            return extraWidth * 0.5f * fontScale * spaceScale;
        }
    }

    /// <summary>
    /// Detects, validates, and offers valid Day 2+ quicksaves on the Main Menu.
    /// Zero per-frame GameObject.Find calls: caches /CURRENT SAVE FsmInt & Continue button TMP once.
    /// Quarantines corrupt or mod-mismatched saves to .bak so the player is never soft-locked.
    /// </summary>
    public static class MainMenuManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static bool ShouldLoadQuicksave { get; set; }
        public static int CapturedProfileSlot { get; private set; }
        public static string PendingLoadPath { get; private set; }

        private static FsmInt _currentSaveFsmInt;
        private static GameObject _continueGo;
        private static TextMeshPro _continueTmp;
        private static Transform _arrowSelectorTf;
        private static Transform _arrowLeftTf;
        private static Transform _arrowRightTf;
        private static float _arrowLeftOrigX;
        private static float _arrowRightOrigX;
        private static bool _hasArrowOrig;
        private static string _vanillaContinueText;
        private static bool _hasObservedContinueState;
        private static bool _lastContinueActiveSelf;
        private static bool _needsRefresh;
        private static float _nextRefreshAt;
        private static float _statLoadRetryUntil;

        public static void OnMainMenuReady()
        {
            ShouldLoadQuicksave = false;
            PendingLoadPath = null;
            _currentSaveFsmInt = null;
            _continueGo = null;
            _continueTmp = null;
            _arrowSelectorTf = null;
            _arrowLeftTf = null;
            _arrowRightTf = null;
            _arrowLeftOrigX = 0f;
            _arrowRightOrigX = 0f;
            _hasArrowOrig = false;
            _vanillaContinueText = null;
            _hasObservedContinueState = false;
            _lastContinueActiveSelf = false;
            _nextRefreshAt = Time.unscaledTime + 0.25f;
            _statLoadRetryUntil = Time.unscaledTime + 2.5f;

            try
            {
                var go = SceneCache.FindByPath("/CURRENT SAVE");
                if (go != null)
                {
                    var fsms = go.GetComponents<PlayMakerFSM>();
                    for (int i = 0; i < fsms.Length; i++)
                    {
                        var v = fsms[i]?.FsmVariables.FindFsmInt("current save");
                        if (v != null)
                        {
                            _currentSaveFsmInt = v;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[MainMenu] Could not cache /CURRENT SAVE FsmInt: {ex.Message}");
            }

            if (_currentSaveFsmInt != null)
            {
                CapturedProfileSlot = _currentSaveFsmInt.Value;
                Logger.Msg($"[MainMenu] Captured profile slot: {CapturedProfileSlot}");
            }
            else
            {
                Logger.Warning("[MainMenu] Could not find 'current save' FsmInt on /CURRENT SAVE.");
            }

            CacheContinueButton();
            _needsRefresh = true;
        }

        private static void CacheContinueButton()
        {
            if (_continueGo != null && _continueTmp != null && _hasArrowOrig) return;

            // Transform.Find locates inactive children (e.g. Continue Click on an empty Day 1 slot,
            // or Arrow_selector while unhovered) in O(depth) with zero global scan
            var layoutGo = SceneCache.FindByPath("/MAIN MENU/MAINMENU LAYOUT", useCache: false);
            if (layoutGo == null) return;

            var continueTf = layoutGo.transform.Find("Continue Click");
            if (continueTf == null) return;

            _continueGo = continueTf.gameObject;
            if (_continueTmp == null)
            {
                var labelTf = continueTf.Find("CONTINUE TEXT");
                _continueTmp = labelTf != null
                    ? labelTf.GetComponent<TextMeshPro>()
                    : _continueGo.GetComponentInChildren<TextMeshPro>(true);
            }

            if (_continueTmp != null && string.IsNullOrEmpty(_vanillaContinueText))
                _vanillaContinueText = _continueTmp.text;

            if (!_hasArrowOrig)
            {
                _arrowSelectorTf = continueTf.Find("Arrow_selector");
                if (_arrowSelectorTf != null)
                {
                    _arrowLeftTf = _arrowSelectorTf.Find("arrow_pivot_l");
                    _arrowRightTf = _arrowSelectorTf.Find("arrow_pivot_r");
                    if (_arrowLeftTf != null && _arrowRightTf != null)
                    {
                        _arrowLeftOrigX = GetLocalX(_arrowLeftTf);
                        _arrowRightOrigX = GetLocalX(_arrowRightTf);
                        _hasArrowOrig = true;
                    }
                }
            }
        }

        public static void OnUpdate()
        {
            // Detect profile slot switches via cached FsmInt
            if (_currentSaveFsmInt != null)
            {
                int current = _currentSaveFsmInt.Value;
                if (current != CapturedProfileSlot)
                {
                    Logger.Msg($"[MainMenu] Profile switched: slot {CapturedProfileSlot} -> {current}");
                    CapturedProfileSlot = current;
                    ShouldLoadQuicksave = false;
                    PendingLoadPath = null;
                    UpdateContinueButtonText("Continue");
                    _needsRefresh = true;
                    _nextRefreshAt = Time.unscaledTime + 0.25f;
                    _statLoadRetryUntil = Time.unscaledTime + 2.5f;
                }
            }

            // Detect Continue Click toggling active/inactive (e.g., delayed ES3 load or same-slot profile deletion)
            if (_continueGo != null)
            {
                bool activeSelf = _continueGo.activeSelf;
                if (!_hasObservedContinueState || activeSelf != _lastContinueActiveSelf)
                {
                    _hasObservedContinueState = true;
                    _lastContinueActiveSelf = activeSelf;
                    _needsRefresh = true;
                    _nextRefreshAt = Time.unscaledTime + 0.20f;
                    _statLoadRetryUntil = Time.unscaledTime + 2.5f;
                }
            }

            if (!_needsRefresh || Time.unscaledTime < _nextRefreshAt) return;

            if (_continueGo == null || _continueTmp == null)
            {
                CacheContinueButton();
                if (_continueGo == null || _continueTmp == null)
                {
                    _nextRefreshAt = Time.unscaledTime + 0.20f;
                    return;
                }
                _hasObservedContinueState = true;
                _lastContinueActiveSelf = _continueGo.activeSelf;
            }

            _needsRefresh = false;

            if (!_continueGo.activeSelf)
            {
                // Empty / Day 1 slot shows 'New Game Click' instead of 'Continue Click'.
                // QuickSave & QuickLoad are only enabled from Day 2 onwards.
                ShouldLoadQuicksave = false;
                PendingLoadPath = null;
                UpdateContinueButtonText("Continue");
                Logger.Msg($"[MainMenu] Slot {CapturedProfileSlot} has no vanilla save yet (New Game) — QuickLoad disabled until Day {SafetyGuard.MinimumQuickSaveDay}.");
                return;
            }

            RefreshQuicksaveOffer();
        }

        public static void OnMainMenuLeft()
        {
            _currentSaveFsmInt = null;
            _continueGo = null;
            _continueTmp = null;
            _arrowSelectorTf = null;
            _arrowLeftTf = null;
            _arrowRightTf = null;
            _arrowLeftOrigX = 0f;
            _arrowRightOrigX = 0f;
            _hasArrowOrig = false;
            _vanillaContinueText = null;
            _hasObservedContinueState = false;
            _lastContinueActiveSelf = false;
            _needsRefresh = false;
        }

        public static void QuarantineSaveFile(string path, string reasonTag)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            if (!(QuickSaveConfig.QuarantineCorruptSaves?.Value ?? true)) return;

            try
            {
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
                string bakPath = $"{path}.{reasonTag}_{stamp}.bak";
                File.Move(path, bakPath);
                Logger.Warning($"[MainMenu] Quarantined quicksave '{path}' -> '{bakPath}'");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[MainMenu] Failed to quarantine '{path}': {ex.Message}");
            }
        }

        private static void RefreshQuicksaveOffer()
        {
            ShouldLoadQuicksave = false;
            PendingLoadPath = null;
            UpdateContinueButtonText("Continue");

            string savePath = QuickSaveConfig.GetSlotFilePath(CapturedProfileSlot);
            if (!File.Exists(savePath))
            {
                Logger.Msg($"[MainMenu] No quicksave found for slot {CapturedProfileSlot}.");
                return;
            }

            QuickSaveDocument saved;
            try
            {
                saved = QuickSaveCodec.ReadFile(savePath);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[MainMenu] Failed parsing quicksave '{savePath}': {ex.Message}");
                QuarantineSaveFile(savePath, "parse_error");
                return;
            }

            if (saved == null || saved.Header == null)
            {
                Logger.Warning($"[MainMenu] Empty/invalid quicksave header in '{savePath}'.");
                QuarantineSaveFile(savePath, "invalid_header");
                return;
            }

            if (saved.FormatVersion > QuickSaveDocument.CurrentFormatVersion)
            {
                Logger.Warning($"[MainMenu] Quicksave format v{saved.FormatVersion} is newer than supported v{QuickSaveDocument.CurrentFormatVersion}.");
                return;
            }

            if (!SafetyGuard.IsDayEligible(saved.Header.CurrentDay))
            {
                Logger.Msg($"[MainMenu] Ignoring Day {saved.Header.CurrentDay} quicksave for slot {CapturedProfileSlot} (QuickLoad requires Day {SafetyGuard.MinimumQuickSaveDay}+).");
                return;
            }

            int? activeDay = FsmHelper.GetFsmInt("/CURRENT SAVE/Stat Load", "DAY", logError: false);
            if (!activeDay.HasValue || activeDay.Value <= 0)
            {
                // Stat Load takes a few frames after Main Menu init / profile switch to populate DAY from ES3
                if (Time.unscaledTime < _statLoadRetryUntil)
                {
                    _needsRefresh = true;
                    _nextRefreshAt = Time.unscaledTime + 0.10f;
                    return;
                }
                Logger.Msg($"[MainMenu] Slot {CapturedProfileSlot} has no populated vanilla day (activeDay={activeDay?.ToString() ?? "null"}) — ignoring quicksave.");
                return;
            }

            if (!SafetyGuard.IsDayEligible(activeDay.Value))
            {
                Logger.Msg($"[MainMenu] Slot {CapturedProfileSlot} is on Day {activeDay.Value} (< {SafetyGuard.MinimumQuickSaveDay}) — QuickLoad disabled.");
                return;
            }

            Logger.Msg($"[MainMenu] Slot {CapturedProfileSlot}: saved(profile={saved.Header.ProfileSlot}, day={saved.Header.CurrentDay}) vs active(profile={CapturedProfileSlot}, day={activeDay.Value})");

            if (saved.Header.ProfileSlot != CapturedProfileSlot || saved.Header.CurrentDay != activeDay.Value)
            {
                Logger.Msg($"[MainMenu] Stale quicksave (day mismatch) for slot {CapturedProfileSlot} — ignoring.");
                return;
            }

            // Validate required room mods are still loaded
            if (saved.Header.RequiredRoomMods != null && saved.Header.RequiredRoomMods.Count > 0)
            {
                var loadedMods = GetLoadedModNames();
                var missing = new List<string>();
                for (int i = 0; i < saved.Header.RequiredRoomMods.Count; i++)
                {
                    string req = saved.Header.RequiredRoomMods[i];
                    if (!string.IsNullOrEmpty(req) && !loadedMods.Contains(req))
                        missing.Add(req);
                }

                if (missing.Count > 0)
                {
                    Logger.Warning($"[MainMenu] Quicksave requires missing mod(s): {string.Join(", ", missing)}. Quarantining so profile is not soft-locked.");
                    QuarantineSaveFile(savePath, "missing_mods");
                    return;
                }
            }

            if (UpdateContinueButtonText("CONTINUE (QUICKSAVE)", isQuicksave: true))
            {
                ShouldLoadQuicksave = true;
                PendingLoadPath = savePath;
                Logger.Msg($"[MainMenu] Quicksave validated for slot {CapturedProfileSlot}, Day {activeDay.Value}.");
            }
        }

        private static HashSet<string> GetLoadedModNames()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var melons = MelonBase.RegisteredMelons;
            for (int i = 0; i < melons.Count; i++)
            {
                var m = melons[i];
                if (m?.Info != null && !string.IsNullOrEmpty(m.Info.Name))
                    set.Add(m.Info.Name);
            }
            return set;
        }

        private static bool UpdateContinueButtonText(string newText, bool isQuicksave = false)
        {
            if (_continueTmp == null) return false;
            _continueTmp.text = newText;
            UpdateContinueArrowPositions(newText, isQuicksave);
            return true;
        }

        private static void UpdateContinueArrowPositions(string currentText, bool isQuicksave)
        {
            if (!_hasArrowOrig || _arrowLeftTf == null || _arrowRightTf == null)
                return;

            if (!isQuicksave)
            {
                SetLocalX(_arrowLeftTf, _arrowLeftOrigX);
                SetLocalX(_arrowRightTf, _arrowRightOrigX);
                return;
            }

            float delta = ContinueArrowLayout.FallbackQuicksaveHalfExpand;
            try
            {
                if (_continueTmp != null)
                {
                    string baseText = string.IsNullOrWhiteSpace(_vanillaContinueText) ? "CONTINUE" : _vanillaContinueText;
                    float baseWidth = _continueTmp.GetPreferredValues(baseText).x;
                    float targetWidth = _continueTmp.GetPreferredValues(currentText).x;
                    float tmpScaleX = _continueTmp.transform != null ? Math.Abs(_continueTmp.transform.localScale.x) : 1f;
                    float arrowScaleX = _arrowSelectorTf != null ? Math.Abs(_arrowSelectorTf.localScale.x) : 1f;

                    delta = ContinueArrowLayout.ComputeHalfWidthExpansion(
                        baseWidth,
                        targetWidth,
                        _continueTmp.fontSize,
                        tmpScaleX,
                        arrowScaleX);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[MainMenu] Failed measuring Continue text width for Arrow_selector; using fallback delta ({delta:F2}): {ex.Message}");
            }

            float newLeftX = _arrowLeftOrigX - delta;
            float newRightX = _arrowRightOrigX + delta;
            SetLocalX(_arrowLeftTf, newLeftX);
            SetLocalX(_arrowRightTf, newRightX);
            Logger.Msg($"[MainMenu] Adjusted Continue Arrow_selector pivots by +/-{delta:F3} (L={newLeftX:F3}, R={newRightX:F3}).");
        }

        private static float GetLocalX(Transform tf)
        {
            var rt = tf.TryCast<RectTransform>();
            return rt != null ? rt.anchoredPosition.x : tf.localPosition.x;
        }

        private static void SetLocalX(Transform tf, float x)
        {
            var rt = tf.TryCast<RectTransform>();
            if (rt != null)
            {
                var ap = rt.anchoredPosition;
                ap.x = x;
                rt.anchoredPosition = ap;
            }
            else
            {
                var lp = tf.localPosition;
                lp.x = x;
                tf.localPosition = lp;
            }
        }
    }
}
