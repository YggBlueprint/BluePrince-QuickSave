using System;
using Il2Cpp;
using Il2CppHutongGames.PlayMaker;
using MelonLoader;
using UnityEngine;

namespace YggBpQuickSave.Utils
{
    /// <summary>
    /// Indexed-loop, SceneCache-backed PlayMaker FSM helpers (zero foreach on Il2Cpp arrays).
    /// </summary>
    public static class FsmHelper
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static PlayMakerFSM FindFsm(GameObject go, string fsmName = null)
        {
            if (go == null) return null;
            var fsms = go.GetComponents<PlayMakerFSM>();
            if (fsms == null || fsms.Length == 0) return null;
            if (string.IsNullOrEmpty(fsmName)) return fsms[0];
            for (int i = 0; i < fsms.Length; i++)
            {
                if (fsms[i] != null && string.Equals(fsms[i].FsmName, fsmName, StringComparison.Ordinal))
                    return fsms[i];
            }
            return fsms[0];
        }

        public static int? GetFsmInt(string goPath, string varName, bool logError = true)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null)
                {
                    if (logError) Logger.Error($"[FsmHelper] GetFsmInt: GameObject not found: '{goPath}'");
                    return null;
                }

                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null) continue;
                    var v = fsm.FsmVariables.FindFsmInt(varName);
                    if (v != null) return v.Value;
                }

                if (logError) Logger.Error($"[FsmHelper] GetFsmInt: FsmInt '{varName}' not found on '{goPath}'");
                return null;
            }
            catch (Exception ex)
            {
                if (logError) Logger.Error($"[FsmHelper] GetFsmInt('{goPath}', '{varName}'): {ex.Message}");
                return null;
            }
        }

        public static bool? GetFsmBool(string goPath, string varName, bool logError = false)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null) return null;
                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null) continue;
                    var v = fsm.FsmVariables.FindFsmBool(varName);
                    if (v != null) return v.Value;
                }
                return null;
            }
            catch (Exception ex)
            {
                if (logError) Logger.Error($"[FsmHelper] GetFsmBool('{goPath}', '{varName}'): {ex.Message}");
                return null;
            }
        }

        public static string GetFsmString(string goPath, string varName)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null) return null;
                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null) continue;
                    var v = fsm.FsmVariables.FindFsmString(varName);
                    if (v != null) return v.Value;
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        public static bool SetFsmString(string goPath, string varName, string value)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null) return false;
                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null) continue;
                    var v = fsm.FsmVariables.FindFsmString(varName);
                    if (v != null)
                    {
                        v.Value = value ?? string.Empty;
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool SetFsmInt(string goPath, string varName, int value, string[] sendEvents = null)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null)
                {
                    Logger.Error($"[FsmHelper] SetFsmInt: GameObject not found: '{goPath}'");
                    return false;
                }

                PlayMakerFSM targetFsm = null;
                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null) continue;
                    var v = fsm.FsmVariables.FindFsmInt(varName);
                    if (v != null)
                    {
                        v.Value = value;
                        // Zero any "*Adjustment Amount" variable on HUD counter FSMs so sending "Update"
                        // refreshes the display without re-applying stale morning/pickup deltas (e.g. +2 Gems).
                        var ints = fsm.FsmVariables.IntVariables;
                        if (ints != null)
                        {
                            for (int j = 0; j < ints.Length; j++)
                            {
                                if (ints[j] != null && ints[j].Name.EndsWith("Adjustment Amount", StringComparison.OrdinalIgnoreCase))
                                    ints[j].Value = 0;
                            }
                        }
                        targetFsm = fsm;
                        break;
                    }
                }

                if (targetFsm == null)
                {
                    Logger.Error($"[FsmHelper] SetFsmInt: FsmInt '{varName}' not found on '{goPath}'");
                    return false;
                }

                if (sendEvents != null)
                {
                    for (int i = 0; i < sendEvents.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(sendEvents[i]))
                            targetFsm.SendEvent(sendEvents[i]);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"[FsmHelper] SetFsmInt('{goPath}', '{varName}', {value}): {ex.Message}");
                return false;
            }
        }

        public static bool SetFsmBool(string goPath, string varName, bool value)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null) return false;
                var fsms = go.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null) continue;
                    var v = fsm.FsmVariables.FindFsmBool(varName);
                    if (v != null)
                    {
                        v.Value = value;
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool SendEvent(string goPath, string eventName, string fsmName = null)
        {
            try
            {
                var go = SceneCache.FindByPath(goPath);
                if (go == null) return false;
                var fsm = FindFsm(go, fsmName);
                if (fsm == null) return false;
                fsm.SendEvent(eventName);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
