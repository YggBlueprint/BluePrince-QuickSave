using MelonLoader;
using YggBpQuickSave.Config;
using UnityEngine;

namespace YggBpQuickSave.DebugUtils
{
    /// <summary>
    /// DevMode-only hotkeys:
    ///   Ctrl+Shift+D: Dump current room hierarchy/FSM diff
    ///   Ctrl+1/2/3: QuickSave to manual test slot
    ///   Ctrl+Shift+1/2/3: QuickLoad from manual test slot
    /// </summary>
    public static class DebugInputHandler
    {
        private static readonly KeyCode[] SlotKeys =
        {
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3
        };

        public static void HandleInput()
        {
            if (QuickSaveConfig.DevMode == null || !QuickSaveConfig.DevMode.Value) return;

            bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (!ctrlHeld) return;

            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

            if (shiftHeld && Input.GetKeyDown(KeyCode.D))
            {
                DiffInspector.DumpCurrentRoomDiff();
                return;
            }

            for (int i = 0; i < SlotKeys.Length; i++)
            {
                if (!Input.GetKeyDown(SlotKeys[i])) continue;
                int slot = i + 1;
                if (shiftHeld)
                    MelonCoroutines.Start(SaveLoadManager.LoadFromSlotCoroutine(slot, "_Manual", quarantineOnFailure: false));
                else
                    SaveLoadManager.SaveToSlot(slot, "_Manual");
                break;
            }
        }
    }
}
