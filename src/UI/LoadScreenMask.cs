using System;
using Il2CppTMPro;
using MelonLoader;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.UI
{
    /// <summary>
    /// Lightweight fullscreen fade curtain during QuickLoad and native TEXT POP UP helper.
    /// Allocates its 1x1 black Texture2D once with HideFlags.DontUnloadUnusedAsset.
    /// </summary>
    public static class LoadScreenMask
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;
        private static Texture2D _blackTex;
        private static GUIStyle _labelStyle;
        private static bool _active;
        private static string _statusText = "Resuming day...";

        public static bool IsActive => _active;

        public static void Show(string status = "Resuming day...")
        {
            _statusText = status ?? "Resuming day...";
            EnsureResources();
            _active = true;
        }

        private static void EnsureResources()
        {
            if (_blackTex == null)
            {
                _blackTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _blackTex.SetPixel(0, 0, Color.black);
                _blackTex.Apply();
                _blackTex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            }
        }

        public static void UpdateStatus(string status)
        {
            if (!string.IsNullOrEmpty(status)) _statusText = status;
        }

        public static void Hide()
        {
            _active = false;
        }

        public static void OnGUI()
        {
            if (!_active || _blackTex == null) return;

            if (_labelStyle == null)
            {
                _labelStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.LowerRight,
                    fontSize = 18
                };
                _labelStyle.normal.textColor = new Color(0.82f, 0.88f, 0.96f, 0.85f);
            }

            GUI.depth = -1000;
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _blackTex);
            GUI.Label(new Rect(0f, Screen.height - 52f, Screen.width - 36f, 32f), _statusText, _labelStyle);
        }

        public static void ShowNativePopup(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            try
            {
                var popupGo = SceneCache.FindByPath("/UI OVERLAY CAM/TEXT POP UP");
                if (popupGo == null) return;
                var fsm = FsmHelper.FindFsm(popupGo);
                if (fsm == null) return;

                if (!popupGo.activeSelf) popupGo.SetActive(true);
                var strVar = fsm.FsmVariables.FindFsmString("string");
                if (strVar != null) strVar.Value = message;
                var tmp = popupGo.GetComponent<TextMeshPro>();
                if (tmp != null) tmp.text = message;
                fsm.SendEvent("activate");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[LoadScreenMask] Native popup failed: {ex.Message}");
            }
        }
    }
}
