using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MelonLoader;
using MelonLoader.Utils;
using YggBpQuickSave.Config;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Api
{
    public sealed class QuickSaveRuleManifest
    {
        public string Id { get; set; } = string.Empty;
        public string OwnerMod { get; set; } = string.Empty;
        public List<string> SideFiles { get; set; } = new List<string>();
        public List<string> GlobalIgnorePaths { get; set; } = new List<string>();
        public Dictionary<string, RoomRuleSpec> Rooms { get; set; } = new Dictionary<string, RoomRuleSpec>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class RoomRuleSpec
    {
        public List<string> IgnorePaths { get; set; } = new List<string>();
        public List<string> IncludePaths { get; set; } = new List<string>();
        public List<PostLoadEventSpec> PostLoadEvents { get; set; } = new List<PostLoadEventSpec>();
    }

    public sealed class PostLoadEventSpec
    {
        public string Path { get; set; } = string.Empty;
        public string Fsm { get; set; } = string.Empty;
        public string Event { get; set; } = string.Empty;
    }

    /// <summary>
    /// Auto-discovers declarative JSON rule manifests from UserData/YggBp-QuickSave/rules/**/*.json
    /// and Mods/**/YggBp-QuickSave-integration-rules.json so content packs and vanilla overrides require zero C# code.
    /// </summary>
    public static class RuleLoader
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private static readonly List<QuickSaveRuleManifest> Manifests = new List<QuickSaveRuleManifest>();
        private static readonly Dictionary<string, List<string>> IgnorePathsByRoom = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, List<PostLoadEventSpec>> PostLoadEventsByRoom = new Dictionary<string, List<PostLoadEventSpec>>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> GlobalIgnores = new List<string>();
        private static readonly List<(string modId, string pathTemplate)> RuleSideFiles = new List<(string, string)>();

        public static IReadOnlyList<(string modId, string pathTemplate)> DeclaredSideFiles => RuleSideFiles;

        public static void LoadAll()
        {
            Manifests.Clear();
            IgnorePathsByRoom.Clear();
            PostLoadEventsByRoom.Clear();
            GlobalIgnores.Clear();
            RuleSideFiles.Clear();

            EnsureDefaultRulesFile();

            var files = new List<string>();
            if (Directory.Exists(QuickSaveConfig.RulesFolder))
            {
                try { files.AddRange(Directory.GetFiles(QuickSaveConfig.RulesFolder, "*.json", SearchOption.AllDirectories)); }
                catch { }
            }

            if (Directory.Exists(MelonEnvironment.ModsDirectory))
            {
                try { files.AddRange(Directory.GetFiles(MelonEnvironment.ModsDirectory, "YggBp-QuickSave-integration-rules.json", SearchOption.AllDirectories)); }
                catch { }
            }

            for (int i = 0; i < files.Count; i++)
                TryLoadManifest(files[i]);

            Logger.Msg($"[RuleLoader] Loaded {Manifests.Count} declarative rule manifest(s) ({IgnorePathsByRoom.Count} room rule(s), {RuleSideFiles.Count} side-file rule(s)).");
        }

        private static void EnsureDefaultRulesFile()
        {
            try
            {
                Directory.CreateDirectory(QuickSaveConfig.RulesFolder);
                string defaultPath = Path.Combine(QuickSaveConfig.RulesFolder, "vanilla_defaults.json");
                if (File.Exists(defaultPath)) return;

                const string defaultJson = @"{
  ""id"": ""QuickSave.VanillaDefaults"",
  ""ownerMod"": ""YggBp-QuickSave"",
  ""globalIgnorePaths"": [
    ""_LIGHTING"",
    ""_AUDIO"",
    ""AUDIO"",
    ""PARTICLES"",
    ""Dust"",
    ""Reflection Probe""
  ],
  ""rooms"": {
    ""PARLOR"": {
      ""ignorePaths"": [
        ""_CULLABLE/Dust""
      ]
    },
    ""PUMP ROOM"": {
      ""postLoadEvents"": [
        { ""path"": """", ""fsm"": ""FSM"", ""event"": ""Update"" }
      ]
    },
    ""BOILER ROOM"": {
      ""postLoadEvents"": [
        { ""path"": """", ""fsm"": ""FSM"", ""event"": ""Update"" }
      ]
    }
  }
}";
                File.WriteAllText(defaultPath, defaultJson);
            }
            catch { }
        }

        private static void TryLoadManifest(string filePath)
        {
            try
            {
                string json = File.ReadAllText(filePath);
                var manifest = JsonSerializer.Deserialize<QuickSaveRuleManifest>(json, QuickSaveJson.Options);
                if (manifest == null) return;
                Manifests.Add(manifest);

                string owner = !string.IsNullOrWhiteSpace(manifest.OwnerMod) ? manifest.OwnerMod : (manifest.Id ?? Path.GetFileNameWithoutExtension(filePath));

                if (manifest.GlobalIgnorePaths != null)
                    for (int i = 0; i < manifest.GlobalIgnorePaths.Count; i++)
                        if (!string.IsNullOrWhiteSpace(manifest.GlobalIgnorePaths[i]))
                            GlobalIgnores.Add(manifest.GlobalIgnorePaths[i]);

                if (manifest.SideFiles != null)
                    for (int i = 0; i < manifest.SideFiles.Count; i++)
                        if (!string.IsNullOrWhiteSpace(manifest.SideFiles[i]))
                            RuleSideFiles.Add((owner, manifest.SideFiles[i]));

                if (manifest.Rooms != null)
                {
                    foreach (var kv in manifest.Rooms)
                    {
                        string roomKey = kv.Key.Trim().ToUpperInvariant();
                        var spec = kv.Value;
                        if (spec == null) continue;

                        if (spec.IgnorePaths != null && spec.IgnorePaths.Count > 0)
                        {
                            if (!IgnorePathsByRoom.TryGetValue(roomKey, out var list))
                            {
                                list = new List<string>();
                                IgnorePathsByRoom[roomKey] = list;
                            }
                            list.AddRange(spec.IgnorePaths);
                        }

                        if (spec.PostLoadEvents != null && spec.PostLoadEvents.Count > 0)
                        {
                            if (!PostLoadEventsByRoom.TryGetValue(roomKey, out var list))
                            {
                                list = new List<PostLoadEventSpec>();
                                PostLoadEventsByRoom[roomKey] = list;
                            }
                            list.AddRange(spec.PostLoadEvents);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[RuleLoader] Failed to load rule file '{filePath}': {ex.Message}");
            }
        }

        public static IReadOnlyList<string> GetIgnorePaths(string engineName)
        {
            if (string.IsNullOrWhiteSpace(engineName))
                return GlobalIgnores;

            if (IgnorePathsByRoom.TryGetValue(engineName.Trim().ToUpperInvariant(), out var list))
            {
                if (GlobalIgnores.Count == 0) return list;
                var merged = new List<string>(GlobalIgnores.Count + list.Count);
                merged.AddRange(GlobalIgnores);
                merged.AddRange(list);
                return merged;
            }
            return GlobalIgnores;
        }

        public static void RunPostLoadEvents(string engineName, Transform roomRoot)
        {
            if (string.IsNullOrWhiteSpace(engineName) || roomRoot == null) return;
            if (!PostLoadEventsByRoom.TryGetValue(engineName.Trim().ToUpperInvariant(), out var events)) return;

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (string.IsNullOrWhiteSpace(ev.Event)) continue;
                var target = string.IsNullOrEmpty(ev.Path)
                    ? roomRoot
                    : HierarchyDiffEngine.ResolveIndexedChildPath(roomRoot, ev.Path);
                if (target == null) continue;
                var fsm = FsmHelper.FindFsm(target.gameObject, ev.Fsm);
                fsm?.SendEvent(ev.Event);
            }
        }
    }
}
