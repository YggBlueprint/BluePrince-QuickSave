using System.IO;
using MelonLoader;
using MelonLoader.Utils;

namespace YggBpQuickSave.Config
{
    public static class QuickSaveConfig
    {
        private static MelonPreferences_Category _category;

#if DEBUG
        public static MelonPreferences_Entry<bool> DevMode { get; private set; }
#endif
        public static MelonPreferences_Entry<bool> QuarantineCorruptSaves { get; private set; }
        public static MelonPreferences_Entry<bool> LogDiffSummary { get; private set; }
        public static MelonPreferences_Entry<float> RoomSettleSeconds { get; private set; }

        public static string RootFolder => Path.Combine(MelonEnvironment.UserDataDirectory, "YggBp-QuickSave");
        public static string RulesFolder => Path.Combine(RootFolder, "rules");
#if DEBUG
        public static string DebugDiffsFolder => Path.Combine(RootFolder, "debug_diffs");
#endif

        public static void Initialize()
        {
            _category = MelonPreferences.CreateCategory("YggBp-QuickSave", "YggBp-QuickSave");
#if DEBUG
            DevMode = _category.CreateEntry("DevMode", false, "Enable developer hotkeys (Ctrl+Shift+D Diff Dumper, Ctrl+1/2/3 slots)");
#endif
            QuarantineCorruptSaves = _category.CreateEntry("QuarantineCorruptSaves", true, "Rename broken/mismatched quicksave files to .bak and fall back cleanly");
            LogDiffSummary = _category.CreateEntry("LogDiffSummary", true, "Log concise capture/restore metrics on QuickSave and QuickLoad");
            RoomSettleSeconds = _category.CreateEntry("RoomSettleSeconds", 1.25f, "Minimum seconds after drafting a room before QuickSave is permitted");

            Directory.CreateDirectory(RootFolder);
            Directory.CreateDirectory(RulesFolder);
        }

        public static string GetSlotFilePath(int profileSlot, string suffix = "")
        {
            Directory.CreateDirectory(RootFolder);
            return Path.Combine(RootFolder, $"slot{profileSlot}{suffix}.json");
        }
    }
}
