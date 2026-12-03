using System;
using System.Collections.Generic;
using MelonLoader;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Api
{
    public sealed class SavedRoomInfo
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string EngineName { get; set; } = string.Empty;
        public string PrefabName { get; set; } = string.Empty;
        public int UpgradeLevelAtDraft { get; set; }
        public int Column { get; set; }
        public int Rank { get; set; }
        public int RotationSteps { get; set; }
        public bool IsOuterRoom { get; set; }
        public int DraftOrderIndex { get; set; }
    }

    public sealed class QuickSaveContext
    {
        public int ProfileSlot { get; internal set; }
        public int CurrentDay { get; internal set; }
        public bool IsSaving { get; internal set; }
        public bool IsLoading { get; internal set; }
        public IReadOnlyDictionary<string, GameObject> PlacedRoomsByKey { get; internal set; }

        internal static QuickSaveContext CreatePreview(int profileSlot)
        {
            return new QuickSaveContext
            {
                ProfileSlot = profileSlot,
                CurrentDay = FsmHelper.GetFsmInt("/DAY", "Day", logError: false) ?? 0
            };
        }
    }

    public interface IQuickSaveContributor
    {
        string Id { get; }
        int SchemaVersion { get; }
        /// <summary>Lower values run earlier during QuickLoad (100=Pools, 200=Rooms, 300=State, 400=Player, 500=PostLoad).</summary>
        int LoadPriority { get; }
        bool CanSave(QuickSaveContext ctx, out string blockReason);
        string CaptureState(QuickSaveContext ctx);
        void RestoreState(string json, int savedSchemaVersion, QuickSaveContext ctx);
    }

    public interface IRoomProvider
    {
        string OwnerModId { get; }
        bool CanHandleRoom(string engineName);
        int GetCurrentUpgradeLevel(string engineName);
        GameObject SpawnRoomForQuickLoad(SavedRoomInfo info, Transform roomSpawnPoolsParent);
        string CaptureRoomInstance(Transform roomRoot, SavedRoomInfo info);
        void RestoreRoomInstance(Transform roomRoot, string json, SavedRoomInfo info);
    }

    public interface IItemRestoreHook
    {
        string Id { get; }
        bool TryRestoreCustomItem(string itemName, QuickSaveContext ctx);
    }

    /// <summary>
    /// Public extension registry exposed directly by YggBp-QuickSave.dll.
    /// External mods add [MelonOptionalDependencies("YggBp-QuickSave")] and register inside a guarded helper.
    /// </summary>
    public static class QuickSaveApi
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        private static readonly List<IQuickSaveContributor> Contributors = new List<IQuickSaveContributor>();
        private static readonly List<IRoomProvider> RoomProviders = new List<IRoomProvider>();
        private static readonly List<IItemRestoreHook> ItemHooks = new List<IItemRestoreHook>();
        private static readonly List<(string modId, string pathTemplate)> SideFileTemplates = new List<(string, string)>();

        public static event Action<QuickSaveContext> OnBeforeQuickSave;
        public static event Action<QuickSaveContext> OnAfterQuickSave;
        public static event Action<QuickSaveContext> OnBeforeQuickLoad;
        public static event Action<QuickSaveContext> OnAfterQuickLoad;
        public static event Action<int, int> OnDayCommitted;

        public static void RegisterContributor(IQuickSaveContributor contributor)
        {
            if (contributor == null || string.IsNullOrWhiteSpace(contributor.Id)) return;
            for (int i = Contributors.Count - 1; i >= 0; i--)
                if (string.Equals(Contributors[i].Id, contributor.Id, StringComparison.OrdinalIgnoreCase))
                    Contributors.RemoveAt(i);
            Contributors.Add(contributor);
            Contributors.Sort((a, b) => a.LoadPriority.CompareTo(b.LoadPriority));
            Logger.Msg($"[QuickSaveApi] Registered contributor '{contributor.Id}' (v{contributor.SchemaVersion}, priority={contributor.LoadPriority}).");
        }

        public static void RegisterRoomProvider(IRoomProvider provider)
        {
            if (provider == null || string.IsNullOrWhiteSpace(provider.OwnerModId)) return;
            for (int i = RoomProviders.Count - 1; i >= 0; i--)
                if (string.Equals(RoomProviders[i].OwnerModId, provider.OwnerModId, StringComparison.OrdinalIgnoreCase))
                    RoomProviders.RemoveAt(i);
            RoomProviders.Add(provider);
            Logger.Msg($"[QuickSaveApi] Registered room provider '{provider.OwnerModId}'.");
        }

        public static void RegisterItemHook(IItemRestoreHook hook)
        {
            if (hook == null || string.IsNullOrWhiteSpace(hook.Id)) return;
            for (int i = ItemHooks.Count - 1; i >= 0; i--)
                if (string.Equals(ItemHooks[i].Id, hook.Id, StringComparison.OrdinalIgnoreCase))
                    ItemHooks.RemoveAt(i);
            ItemHooks.Add(hook);
            Logger.Msg($"[QuickSaveApi] Registered item hook '{hook.Id}'.");
        }

        public static void RegisterSideFile(string modId, string relativePathTemplate)
        {
            if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(relativePathTemplate)) return;
            for (int i = 0; i < SideFileTemplates.Count; i++)
                if (string.Equals(SideFileTemplates[i].pathTemplate, relativePathTemplate, StringComparison.OrdinalIgnoreCase))
                    return;
            SideFileTemplates.Add((modId, relativePathTemplate));
        }

        internal static IReadOnlyList<(string modId, string pathTemplate)> RegisteredSideFiles => SideFileTemplates;

        internal static IRoomProvider FindRoomProvider(string engineName)
        {
            if (string.IsNullOrWhiteSpace(engineName)) return null;
            for (int i = 0; i < RoomProviders.Count; i++)
            {
                try
                {
                    if (RoomProviders[i].CanHandleRoom(engineName))
                        return RoomProviders[i];
                }
                catch (Exception ex)
                {
                    Logger.Error($"[QuickSaveApi] IRoomProvider.CanHandleRoom('{engineName}') threw: {ex}");
                }
            }
            return null;
        }

        internal static bool EvaluateCanSave(QuickSaveContext ctx, out string blockReason)
        {
            blockReason = string.Empty;
            for (int i = 0; i < Contributors.Count; i++)
            {
                try
                {
                    if (!Contributors[i].CanSave(ctx, out string reason))
                    {
                        blockReason = string.IsNullOrWhiteSpace(reason) ? $"Blocked by {Contributors[i].Id}" : reason;
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error($"[QuickSaveApi] Contributor '{Contributors[i].Id}'.CanSave threw: {ex}");
                }
            }
            return true;
        }

        internal static bool TryRestoreCustomItem(string itemName, QuickSaveContext ctx)
        {
            for (int i = 0; i < ItemHooks.Count; i++)
            {
                try
                {
                    if (ItemHooks[i].TryRestoreCustomItem(itemName, ctx))
                        return true;
                }
                catch (Exception ex)
                {
                    Logger.Error($"[QuickSaveApi] IItemRestoreHook '{ItemHooks[i].Id}' threw: {ex}");
                }
            }
            return false;
        }

        internal static void CaptureContributors(QuickSaveDocument doc, QuickSaveContext ctx)
        {
            doc.ModPayloads.Clear();
            for (int i = 0; i < Contributors.Count; i++)
            {
                var c = Contributors[i];
                try
                {
                    string json = c.CaptureState(ctx);
                    if (json != null)
                    {
                        doc.ModPayloads[c.Id] = new ModContributionEnvelope
                        {
                            SchemaVersion = c.SchemaVersion,
                            PayloadJson = json
                        };
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error($"[QuickSaveApi] Contributor '{c.Id}'.CaptureState threw: {ex}");
                }
            }
        }

        internal static void RestoreContributors(QuickSaveDocument doc, QuickSaveContext ctx)
        {
            if (doc.ModPayloads == null || doc.ModPayloads.Count == 0) return;
            for (int i = 0; i < Contributors.Count; i++)
            {
                var c = Contributors[i];
                if (!doc.ModPayloads.TryGetValue(c.Id, out var env) || env == null) continue;
                try
                {
                    c.RestoreState(env.PayloadJson, env.SchemaVersion, ctx);
                }
                catch (Exception ex)
                {
                    Logger.Error($"[QuickSaveApi] Contributor '{c.Id}'.RestoreState threw: {ex}");
                }
            }
        }

        internal static void RestoreRoomInstances(QuickSaveDocument doc, Dictionary<string, GameObject> placedByKey)
        {
            for (int i = 0; i < doc.Layout.Rooms.Count; i++)
                RestoreSingleRoomInstance(doc.Layout.Rooms[i], placedByKey);
            if (doc.Layout.OuterRoom != null)
                RestoreSingleRoomInstance(doc.Layout.OuterRoom, placedByKey);
        }

        private static void RestoreSingleRoomInstance(SavedRoomSnapshot saved, Dictionary<string, GameObject> placedByKey)
        {
            if (saved == null || string.IsNullOrEmpty(saved.ModRoomStateJson)) return;
            if (!placedByKey.TryGetValue(saved.Key, out var go) || go == null) return;
            var provider = FindRoomProvider(saved.EngineName);
            if (provider == null) return;
            try
            {
                provider.RestoreRoomInstance(go.transform, saved.ModRoomStateJson, LayoutManager.ToSavedRoomInfo(saved));
            }
            catch (Exception ex)
            {
                Logger.Error($"[QuickSaveApi] IRoomProvider.RestoreRoomInstance('{saved.EngineName}') threw: {ex}");
            }
        }

        internal static void RaiseBeforeQuickSave(QuickSaveContext ctx) => Safe(() => OnBeforeQuickSave?.Invoke(ctx), nameof(OnBeforeQuickSave));
        internal static void RaiseAfterQuickSave(QuickSaveContext ctx) => Safe(() => OnAfterQuickSave?.Invoke(ctx), nameof(OnAfterQuickSave));
        internal static void RaiseBeforeQuickLoad(QuickSaveContext ctx) => Safe(() => OnBeforeQuickLoad?.Invoke(ctx), nameof(OnBeforeQuickLoad));
        internal static void RaiseAfterQuickLoad(QuickSaveContext ctx) => Safe(() => OnAfterQuickLoad?.Invoke(ctx), nameof(OnAfterQuickLoad));
        internal static void RaiseDayCommitted(int slot, int day) => Safe(() => OnDayCommitted?.Invoke(slot, day), nameof(OnDayCommitted));

        private static void Safe(Action a, string label)
        {
            try { a(); }
            catch (Exception ex) { Logger.Error($"[QuickSaveApi] {label} threw: {ex}"); }
        }
    }
}
