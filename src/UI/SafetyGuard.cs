using System;
using Il2Cpp;
using YggBpQuickSave.Api;
using YggBpQuickSave.Config;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YggBpQuickSave.UI
{
    /// <summary>
    /// Defensive safety gate preventing QuickSave during transient, mid-modal, non-grounded,
    /// mid-draft, or mod-vetoed states.
    /// </summary>
    public static class SafetyGuard
    {
        public const int MinimumQuickSaveDay = 2;

        public static bool DayBootComplete { get; internal set; }
        public static bool QuickLoadInProgress { get; internal set; }

        public static int GetCurrentDay() => FsmHelper.GetFsmInt("/DAY", "Day", logError: false) ?? 0;

        public static bool IsDayEligible(int day) => day >= MinimumQuickSaveDay;

        public static void Reset()
        {
            DayBootComplete = false;
            QuickLoadInProgress = false;
        }

        public static bool CanSave(out string blockReason, bool invokedFromPauseMenu = false)
        {
            blockReason = string.Empty;

            if (SceneManager.GetActiveScene().name != "Mount Holly Estate")
            {
                blockReason = "Not in Mount Holly Estate.";
                return false;
            }

            if (QuickLoadInProgress)
            {
                blockReason = "QuickLoad is still in progress.";
                return false;
            }

            if (!DayBootComplete)
            {
                blockReason = "Day is still initializing.";
                return false;
            }

            int currentDay = GetCurrentDay();
            if (!IsDayEligible(currentDay))
            {
                blockReason = $"QuickSave is available starting on Day {MinimumQuickSaveDay}.";
                return false;
            }

            // 1. Check active drafting UI
            var draftUiGo = SceneCache.FindByPath("/__SYSTEM/THE DRAFT/anchor/DRAFT UI");
            if (draftUiGo != null)
            {
                var draftFsm = FsmHelper.FindFsm(draftUiGo);
                if (draftFsm != null)
                {
                    var onVar = draftFsm.FsmVariables.FindFsmBool("on");
                    var draftingVar = draftFsm.FsmVariables.FindFsmBool("are drafting");
                    if ((onVar != null && onVar.Value) || (draftingVar != null && draftingVar.Value))
                    {
                        blockReason = "Cannot QuickSave while drafting.";
                        return false;
                    }
                }
            }

            // 2. Check FPSController flags (when NOT invoked from Pause menu, also check 'currently frozen')
            var playerGo = SceneCache.PlayerGo;
            if (playerGo == null)
            {
                blockReason = "Player controller unavailable.";
                return false;
            }

            var playerFsm = FsmHelper.FindFsm(playerGo);
            if (playerFsm != null)
            {
                var areDrafting = playerFsm.FsmVariables.FindFsmBool("are drafting");
                if (areDrafting != null && areDrafting.Value)
                {
                    blockReason = "Cannot QuickSave while drafting.";
                    return false;
                }

                var hasTarget = playerFsm.FsmVariables.FindFsmBool("hasTarget");
                if (hasTarget != null && hasTarget.Value)
                {
                    blockReason = "Finish current interaction before QuickSaving.";
                    return false;
                }

                if (!invokedFromPauseMenu)
                {
                    var frozen = playerFsm.FsmVariables.FindFsmBool("currently frozen");
                    if (frozen != null && frozen.Value)
                    {
                        blockReason = "Finish current interaction before QuickSaving.";
                        return false;
                    }
                }
            }

            // 3. Check modal overlays (Computer System, active Document Exit blocker)
            var compSys = SceneCache.FindByPath("/UI OVERLAY CAM/Computer System");
            if (compSys != null && compSys.activeInHierarchy)
            {
                blockReason = "Close computer terminal before QuickSaving.";
                return false;
            }

            // UI Documents root and utility containers (MAG - ANchor, Page Turn Buttons, DOCUMENTS) stay active;
            // an actual open document activates Document Exit or EXITCLICK. Check both independently.
            var docExit = SceneCache.FindByPath("/UI OVERLAY CAM/UI Documents/Document Exit");
            var exitClick = SceneCache.FindByPath("/UI OVERLAY CAM/UI Documents/EXITCLICK");
            if ((docExit != null && docExit.activeInHierarchy) || (exitClick != null && exitClick.activeInHierarchy))
            {
                blockReason = "Close document before QuickSaving.";
                return false;
            }

            // 4. Check player groundedness / non-moving floor (exclude player's own CharacterController/child colliders)
            var cc = playerGo.GetComponent<CharacterController>();
            bool hasFloorBelow = TryRaycastNonPlayerFloor(playerGo.transform, out RaycastHit floorHit);
            if (cc != null && cc.enabled && !cc.isGrounded)
            {
                // Allow a tight raycast check because Pause menu may disable CC velocity update
                if (!hasFloorBelow)
                {
                    blockReason = "Stand on solid ground before QuickSaving.";
                    return false;
                }
                if (IsMovingPlatform(floorHit.collider?.transform))
                {
                    blockReason = "Wait for lift/boat to stop before QuickSaving.";
                    return false;
                }
            }
            else if (hasFloorBelow && IsMovingPlatform(floorHit.collider?.transform))
            {
                blockReason = "Wait for lift/boat to stop before QuickSaving.";
                return false;
            }

            // 5. Room draft settle window
            float settle = QuickSaveConfig.RoomSettleSeconds?.Value ?? 1.25f;
            if (DraftVariantTracker.LastDraftTime > 0f && (Time.unscaledTime - DraftVariantTracker.LastDraftTime) < settle)
            {
                blockReason = "Wait a moment for room to finish loading.";
                return false;
            }

            // 6. Check day not already ending
            var saveSysGo = SceneCache.FindByPath("/DAY/SAVE SYSTEM");
            var saveSysFsm = FsmHelper.FindFsm(saveSysGo);
            if (saveSysFsm != null)
            {
                string st = saveSysFsm.ActiveStateName ?? string.Empty;
                if (st.Contains("Save", StringComparison.OrdinalIgnoreCase) || st.Contains("Dream", StringComparison.OrdinalIgnoreCase))
                {
                    blockReason = "Day is already ending.";
                    return false;
                }
            }

            var steps = FsmHelper.GetFsmInt("/__SYSTEM/HUD/Steps", "STEPS", logError: false);
            if (steps.HasValue && steps.Value <= 0)
            {
                var callIt = SceneCache.FindByPath("/UI OVERLAY CAM/PAUSE/CALL IT A DAY TEXT");
                var callFsm = FsmHelper.FindFsm(callIt);
                if (callFsm != null && (callFsm.FsmVariables.FindFsmBool("GAME OVER")?.Value ?? false))
                {
                    blockReason = "Cannot QuickSave when out of steps.";
                    return false;
                }
            }

            // 7. External mod vetoes via YggBpQuickSave.Api
            var ctx = QuickSaveContext.CreatePreview(MainMenuManager.CapturedProfileSlot);
            if (!QuickSaveApi.EvaluateCanSave(ctx, out string modReason))
            {
                blockReason = string.IsNullOrWhiteSpace(modReason)
                    ? "Another mod temporarily blocked QuickSave."
                    : modReason;
                return false;
            }

            return true;
        }

        private static bool TryRaycastNonPlayerFloor(Transform playerTf, out RaycastHit bestHit)
        {
            bestHit = default;
            if (playerTf == null) return false;
            var hits = Physics.RaycastAll(playerTf.position + Vector3.up * 0.25f, Vector3.down, 1.8f, ~0, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return false;

            float highestY = float.NegativeInfinity;
            bool found = false;
            for (int i = 0; i < hits.Length; i++)
            {
                var h = hits[i];
                if (h.collider == null || h.collider.isTrigger) continue;
                if (h.collider.transform.IsChildOf(playerTf)) continue;
                if (h.point.y > highestY)
                {
                    highestY = h.point.y;
                    bestHit = h;
                    found = true;
                }
            }
            return found;
        }

        private static bool IsMovingPlatform(Transform t)
        {
            Transform cur = t;
            int depth = 0;
            while (cur != null && depth < 6)
            {
                string n = cur.name ?? string.Empty;
                if (n.IndexOf("Boat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Elevator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Lifter", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Only consider unsafe if actively moving (check velocity or parent FSM in transit)
                    var dayFsm = FsmHelper.FindFsm(SceneCache.DayGo);
                    if (dayFsm != null && (dayFsm.FsmVariables.FindFsmBool("In Transit")?.Value ?? false))
                        return true;
                }
                cur = cur.parent;
                depth++;
            }
            return false;
        }
    }
}
