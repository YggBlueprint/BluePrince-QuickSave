using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using Il2CppHutongGames.PlayMaker;
using Il2CppHutongGames.PlayMaker.Actions;
using MelonLoader;
using UnityEngine;

namespace YggBpQuickSave
{
    /// <summary>
    /// Zero-polling PlayMaker FSM state & event hook manager backed by Harmony patches on
    /// Fsm.EnterState and Fsm.ProcessEvent (O(1) IntPtr dispatch, zero per-frame string lookups).
    /// Retains legacy indexed-action callbacks (with cached FsmBool refs) solely for FsmLoggingManager.
    /// </summary>
    public static class FsmHookManager
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private sealed class LegacyActionHook
        {
            public string EventId;
            public FsmBool BoolRef;
            public Action<string> Callback;
        }

        // Fast O(1) state-enter listeners keyed by Fsm.Pointer -> stateName -> callbacks
        private static readonly Dictionary<IntPtr, Dictionary<string, List<Action<Fsm>>>> _stateEnterHooks
            = new Dictionary<IntPtr, Dictionary<string, List<Action<Fsm>>>>();

        // Fast O(1) event interceptors keyed by Fsm.Pointer -> eventName -> func (return false to swallow event)
        private static readonly Dictionary<IntPtr, Dictionary<string, Func<Fsm, string, bool>>> _eventInterceptors
            = new Dictionary<IntPtr, Dictionary<string, Func<Fsm, string, bool>>>();

        // Optional global observer (e.g., for DraftVariantTracker / telemetry)
        public static Action<Fsm, string> OnAnyEventProcessed;

        // Legacy action-level callbacks (used only when FsmLoggingManager is explicitly turned on)
        private static GameObject _eventManagerGo;
        private static PlayMakerFSM _eventManagerFsm;
        private static readonly List<LegacyActionHook> _legacyHooks = new List<LegacyActionHook>();

        public static void OnSceneLoaded()
        {
            _stateEnterHooks.Clear();
            _eventInterceptors.Clear();
            _legacyHooks.Clear();
            _eventManagerGo = null;
            _eventManagerFsm = null;
        }

        public static void OnSceneUnloaded()
        {
            if (_eventManagerGo != null)
            {
                UnityEngine.Object.Destroy(_eventManagerGo);
                _eventManagerGo = null;
                _eventManagerFsm = null;
            }
            _stateEnterHooks.Clear();
            _eventInterceptors.Clear();
            _legacyHooks.Clear();
        }

        public static void OnStateEnter(PlayMakerFSM fsm, string stateName, Action<Fsm> callback)
        {
            if (fsm == null || fsm.Fsm == null || string.IsNullOrEmpty(stateName) || callback == null) return;
            IntPtr ptr = fsm.Fsm.Pointer;
            if (!_stateEnterHooks.TryGetValue(ptr, out var byState))
            {
                byState = new Dictionary<string, List<Action<Fsm>>>(StringComparer.Ordinal);
                _stateEnterHooks[ptr] = byState;
            }
            if (!byState.TryGetValue(stateName, out var list))
            {
                list = new List<Action<Fsm>>(2);
                byState[stateName] = list;
            }
            list.Add(callback);
        }

        public static void InterceptEvent(PlayMakerFSM fsm, string eventName, Func<Fsm, string, bool> handler)
        {
            if (fsm == null || fsm.Fsm == null || string.IsNullOrEmpty(eventName) || handler == null) return;
            IntPtr ptr = fsm.Fsm.Pointer;
            if (!_eventInterceptors.TryGetValue(ptr, out var byEv))
            {
                byEv = new Dictionary<string, Func<Fsm, string, bool>>(StringComparer.Ordinal);
                _eventInterceptors[ptr] = byEv;
            }
            byEv[eventName] = handler;
        }

        internal static void DispatchStateEnter(Fsm fsm, FsmState state)
        {
            if (fsm == null || state == null || _stateEnterHooks.Count == 0) return;
            if (!_stateEnterHooks.TryGetValue(fsm.Pointer, out var byState)) return;
            string sName = state.Name;
            if (string.IsNullOrEmpty(sName) || !byState.TryGetValue(sName, out var list)) return;

            for (int i = 0; i < list.Count; i++)
            {
                try { list[i]?.Invoke(fsm); }
                catch (Exception ex) { Logger.Error($"[FsmHookManager] OnStateEnter '{sName}' error: {ex}"); }
            }
        }

        internal static bool DispatchProcessEvent(Fsm fsm, FsmEvent fsmEvent)
        {
            if (fsm == null || fsmEvent == null) return true;
            string evName = fsmEvent.Name;
            if (string.IsNullOrEmpty(evName)) return true;

            if (OnAnyEventProcessed != null)
            {
                try { OnAnyEventProcessed(fsm, evName); }
                catch { }
            }

            if (_eventInterceptors.Count == 0) return true;
            if (!_eventInterceptors.TryGetValue(fsm.Pointer, out var byEv)) return true;
            if (!byEv.TryGetValue(evName, out var handler)) return true;

            try { return handler(fsm, evName); }
            catch (Exception ex)
            {
                Logger.Error($"[FsmHookManager] Event interceptor '{evName}' error: {ex}");
                return true;
            }
        }

        // ---- Legacy action-index hook API (for FsmLoggingManager) ----

        private static void EnsureLegacyManager()
        {
            if (_eventManagerFsm != null) return;
            _eventManagerGo = new GameObject("QuickSaveModEventManager");
            _eventManagerFsm = _eventManagerGo.AddComponent<PlayMakerFSM>();
            _eventManagerFsm.FsmName = "FsmHookEventManager";
        }

        public static void AddCallbackToFsmState(PlayMakerFSM fsm, string stateName, int targetActionIndex, Action<string> callback)
        {
            if (fsm == null || fsm.Fsm == null) return;
            var state = fsm.Fsm.GetState(stateName);
            if (state == null) return;

            EnsureLegacyManager();

            string eventId = $"{fsm.gameObject.name}_{fsm.FsmName}_{stateName}_{Guid.NewGuid():N}";
            var fsmBool = new FsmBool(eventId) { Value = false };

            var existingBools = _eventManagerFsm.FsmVariables.BoolVariables;
            var vars = new List<FsmBool>(existingBools.Length + 1);
            for (int i = 0; i < existingBools.Length; i++) vars.Add(existingBools[i]);
            vars.Add(fsmBool);
            _eventManagerFsm.FsmVariables.BoolVariables = vars.ToArray();
            _eventManagerFsm.FsmVariables.AddVariableLookup(fsmBool);

            var setBoolAction = new SetFsmBool
            {
                fsmName = "FsmHookEventManager",
                gameObject = new FsmOwnerDefault
                {
                    OwnerOption = OwnerDefaultOption.SpecifyGameObject,
                    GameObject = new FsmGameObject { Value = _eventManagerGo }
                },
                variableName = new FsmString { Value = eventId },
                setValue = new FsmBool { Value = true },
                everyFrame = false
            };

            var origActions = state.Actions;
            var actions = new List<FsmStateAction>(origActions.Length + 1);
            for (int i = 0; i < origActions.Length; i++) actions.Add(origActions[i]);
            if (targetActionIndex < 0 || targetActionIndex > actions.Count) targetActionIndex = actions.Count;
            actions.Insert(targetActionIndex, setBoolAction);
            state.Actions = actions.ToArray();

            _legacyHooks.Add(new LegacyActionHook
            {
                EventId = eventId,
                BoolRef = fsmBool,
                Callback = callback
            });
        }

        public static void RemoveCallbacksFromFsmState(PlayMakerFSM fsm, string stateName)
        {
            if (fsm == null || fsm.Fsm == null || _eventManagerFsm == null) return;
            var state = fsm.Fsm.GetState(stateName);
            if (state == null) return;

            var origActions = state.Actions;
            var newActions = new List<FsmStateAction>(origActions.Length);
            bool changed = false;

            for (int i = 0; i < origActions.Length; i++)
            {
                var action = origActions[i];
                var setBool = action?.TryCast<SetFsmBool>();
                if (setBool != null && setBool.fsmName != null && setBool.fsmName.Value == "FsmHookEventManager")
                {
                    string eid = setBool.variableName?.Value;
                    for (int j = _legacyHooks.Count - 1; j >= 0; j--)
                        if (_legacyHooks[j].EventId == eid) _legacyHooks.RemoveAt(j);
                    changed = true;
                    continue;
                }
                newActions.Add(action);
            }

            if (changed) state.Actions = newActions.ToArray();
        }

        public static void OnUpdate()
        {
            // Zero work during normal gameplay when FsmLoggingManager is inactive
            if (_legacyHooks.Count == 0) return;

            for (int i = 0; i < _legacyHooks.Count; i++)
            {
                var h = _legacyHooks[i];
                if (h.BoolRef != null && h.BoolRef.Value)
                {
                    h.BoolRef.Value = false;
                    try { h.Callback?.Invoke(h.EventId); }
                    catch (Exception ex) { Logger.Error($"[FsmHookManager] Legacy callback '{h.EventId}' error: {ex}"); }
                }
            }
        }
    }

    [HarmonyPatch(typeof(Fsm), nameof(Fsm.EnterState))]
    internal static class FsmEnterStatePatch
    {
        private static void Postfix(Fsm __instance, FsmState state)
        {
            try { FsmHookManager.DispatchStateEnter(__instance, state); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Fsm), nameof(Fsm.ProcessEvent))]
    internal static class FsmProcessEventPatch
    {
        private static bool Prefix(Fsm __instance, FsmEvent fsmEvent)
        {
            try { return FsmHookManager.DispatchProcessEvent(__instance, fsmEvent); }
            catch { return true; }
        }
    }
}
