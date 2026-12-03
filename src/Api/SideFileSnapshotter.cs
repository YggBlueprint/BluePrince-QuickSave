using System;
using System.Collections.Generic;
using System.IO;
using MelonLoader;
using MelonLoader.Utils;
using YggBpQuickSave.Schema;

namespace YggBpQuickSave.Api
{
    /// <summary>
    /// Snapshots and atomically restores declared per-slot mod side files under UserData/
    /// (e.g. UserData/MyMod/saves/slot1/upgrades.txt) so external mods that write to disk
    /// mid-day maintain transactional consistency across QuickLoad/crashes.
    /// </summary>
    public static class SideFileSnapshotter
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private static readonly string[] BlockedExtensions =
        {
            ".dll", ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".msi", ".com", ".scr"
        };

        /// <summary>
        /// Resolves <paramref name="relativePath"/> relative to <paramref name="gameRoot"/> and verifies
        /// that it is non-rooted, stays strictly inside <paramref name="userDataRoot"/>, and does not
        /// target an executable or library file extension.
        /// </summary>
        public static bool TryResolveSafePath(string gameRoot, string userDataRoot, string relativePath, out string fullPath)
        {
            fullPath = null;
            if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(userDataRoot) || string.IsNullOrWhiteSpace(relativePath))
                return false;

            string trimmed = relativePath.Trim();
            if (Path.IsPathRooted(trimmed) || trimmed.StartsWith("/") || trimmed.StartsWith("\\") || trimmed.IndexOf(':') >= 0)
                return false;

            try
            {
                string gameFull = Path.GetFullPath(gameRoot);
                string userDataFull = Path.GetFullPath(userDataRoot)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string candidate = Path.GetFullPath(Path.Combine(gameFull, trimmed));

                if (!candidate.StartsWith(userDataFull, StringComparison.OrdinalIgnoreCase))
                    return false;

                string ext = Path.GetExtension(candidate);
                if (!string.IsNullOrEmpty(ext))
                {
                    for (int i = 0; i < BlockedExtensions.Length; i++)
                    {
                        if (string.Equals(ext, BlockedExtensions[i], StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }

                fullPath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void CaptureAll(QuickSaveDocument doc, int profileSlot)
        {
            doc.SideFiles.Clear();
            var allTemplates = CollectTemplates();
            string gameRoot = MelonEnvironment.GameRootDirectory;
            string userDataRoot = MelonEnvironment.UserDataDirectory;

            for (int i = 0; i < allTemplates.Count; i++)
            {
                var (modId, template) = allTemplates[i];
                string relPath = template.Replace("{slot}", profileSlot.ToString(), StringComparison.OrdinalIgnoreCase);

                // Support simple filename wildcard (e.g. UserData/MyMod/slot1/*.txt)
                if (relPath.Contains('*'))
                {
                    string relDir = Path.GetDirectoryName(relPath);
                    string pat = Path.GetFileName(relPath);
                    if (string.IsNullOrWhiteSpace(relDir) || string.IsNullOrWhiteSpace(pat) || pat.Contains(".."))
                    {
                        Logger.Warning($"[SideFiles] Rejected unsafe wildcard template '{relPath}' from '{modId}'.");
                        continue;
                    }

                    if (!TryResolveSafePath(gameRoot, userDataRoot, Path.Combine(relDir, "_probe.dat"), out string probeFull))
                    {
                        Logger.Warning($"[SideFiles] Rejected wildcard outside UserData: '{relPath}' from '{modId}'.");
                        continue;
                    }

                    string dir = Path.GetDirectoryName(probeFull);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        var matched = Directory.GetFiles(dir, pat, SearchOption.TopDirectoryOnly);
                        for (int m = 0; m < matched.Length; m++)
                        {
                            string mRel = Path.GetRelativePath(gameRoot, matched[m]).Replace('\\', '/');
                            if (TryResolveSafePath(gameRoot, userDataRoot, mRel, out string safeFull))
                                CaptureSingleFile(doc, modId, mRel, safeFull);
                        }
                    }
                }
                else
                {
                    if (!TryResolveSafePath(gameRoot, userDataRoot, relPath, out string fullPath))
                    {
                        Logger.Warning($"[SideFiles] Rejected unsafe side-file path '{relPath}' from '{modId}' (must be a relative path under UserData/).");
                        continue;
                    }
                    CaptureSingleFile(doc, modId, relPath.Replace('\\', '/'), fullPath);
                }
            }
        }

        public static void RestoreAll(QuickSaveDocument doc)
        {
            if (doc.SideFiles == null || doc.SideFiles.Count == 0) return;
            string gameRoot = MelonEnvironment.GameRootDirectory;
            string userDataRoot = MelonEnvironment.UserDataDirectory;
            int restored = 0;

            foreach (var kv in doc.SideFiles)
            {
                var sf = kv.Value;
                if (sf == null || string.IsNullOrWhiteSpace(sf.RelativePath)) continue;

                try
                {
                    if (!TryResolveSafePath(gameRoot, userDataRoot, sf.RelativePath, out string fullPath))
                    {
                        Logger.Warning($"[SideFiles] Refused to restore unsafe path '{sf.RelativePath}' (must stay inside UserData/).");
                        continue;
                    }

                    if (!sf.Existed)
                    {
                        if (File.Exists(fullPath)) File.Delete(fullPath);
                        restored++;
                        continue;
                    }

                    string dir = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    byte[] bytes = !string.IsNullOrEmpty(sf.ContentBase64)
                        ? Convert.FromBase64String(sf.ContentBase64)
                        : Array.Empty<byte>();
                    File.WriteAllBytes(fullPath, bytes);
                    restored++;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[SideFiles] Failed restoring '{sf.RelativePath}': {ex.Message}");
                }
            }

            if (restored > 0)
                Logger.Msg($"[SideFiles] Restored {restored} declared mod side file(s).");
        }

        private static void CaptureSingleFile(QuickSaveDocument doc, string modId, string relPath, string fullPath)
        {
            if (doc.SideFiles.ContainsKey(relPath)) return;
            try
            {
                bool exists = File.Exists(fullPath);
                doc.SideFiles[relPath] = new SideFileSnapshot
                {
                    OwnerModId = modId,
                    RelativePath = relPath,
                    Existed = exists,
                    ContentBase64 = exists ? Convert.ToBase64String(File.ReadAllBytes(fullPath)) : null
                };
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SideFiles] Failed capturing '{relPath}': {ex.Message}");
            }
        }

        private static List<(string modId, string pathTemplate)> CollectTemplates()
        {
            var list = new List<(string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var apiList = QuickSaveApi.RegisteredSideFiles;
            for (int i = 0; i < apiList.Count; i++)
                if (seen.Add(apiList[i].pathTemplate)) list.Add(apiList[i]);

            var ruleList = RuleLoader.DeclaredSideFiles;
            for (int i = 0; i < ruleList.Count; i++)
                if (seen.Add(ruleList[i].pathTemplate)) list.Add(ruleList[i]);

            return list;
        }
    }
}
