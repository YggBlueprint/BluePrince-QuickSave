using System;
using System.IO;
using System.Text.Json;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Config;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.DebugUtils
{
    /// <summary>
    /// Developer Diff Inspector: dumps every GameObject/Transform/Collider/FSM diff in the
    /// player's current room or zone to UserData/YggBp-QuickSave/debug_diffs/ for instant QA.
    /// </summary>
    public static class DiffInspector
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static string DumpCurrentRoomDiff()
        {
            var gm = GridManager.Instance;
            Transform targetRoot = gm?.LastRoom != null ? gm.LastRoom.transform : null;

            if (targetRoot == null)
            {
                var player = SceneCache.PlayerGo;
                if (player != null)
                {
                    ManorPosition mp = ManorExtensions.FromWorldPosition(player.transform.position);
                    var records = DraftVariantTracker.OrderedRecords;
                    for (int i = 0; i < records.Count; i++)
                    {
                        if (!records[i].IsOuterRoom && records[i].Column == mp.Column && records[i].Rank == mp.Rank)
                        {
                            targetRoot = records[i].GameObject?.transform;
                            break;
                        }
                    }
                }
            }

            if (targetRoot == null)
            {
                Logger.Warning("[DiffInspector] Could not determine player's current room.");
                return "NO_ROOM";
            }

            string clean = DraftVariantTracker.StripCloneSuffix(targetRoot.name);
            string engine = DraftVariantTracker.ResolveEngineName(clean);
            var baseline = SceneBaselineTracker.GetRoomBaseline(clean, 0);
            var diff = HierarchyDiffEngine.ComputeDiff(targetRoot, baseline, engine);

            Directory.CreateDirectory(QuickSaveConfig.DebugDiffsFolder);
            string fileName = $"{clean.Replace(' ', '_')}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.json";
            string outPath = Path.Combine(QuickSaveConfig.DebugDiffsFolder, fileName);
            File.WriteAllText(outPath, JsonSerializer.Serialize(diff, QuickSaveJson.Options));

            Logger.Msg($"[DiffInspector] Dumped {diff.Nodes.Count} diff node(s) for '{clean}' -> '{outPath}'.");
            return outPath;
        }
    }
}
