using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using YggBpQuickSave.Api;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Engine
{
    public sealed class PlacedRoomRecord
    {
        public int InstanceId;
        public GameObject GameObject;
        public string Key;
        public string Name;
        public string EngineName;
        public string PrefabName;
        public int UpgradeLevelAtDraft;
        public Column Column;
        public Rank Rank;
        public Rotation Rotation;
        public bool IsOuterRoom;
        public Vector3 ExactPosition;
        public float ExactRotationY;
        public int DraftOrderIndex;
        public string OwnerModId;
    }

    /// <summary>
    /// Tracks drafted rooms as they appear in __SYSTEM/Room Spawn Pools so QuickSave knows
    /// each room's exact draft order, prefab variant, and upgrade level AT THE MOMENT IT WAS DRAFTED
    /// (solving pre-upgrade vs. post-upgrade rooms on the same day).
    /// Polls only childCount on a 0.35s throttle (O(1), zero allocations when unchanged).
    /// </summary>
    public static class DraftVariantTracker
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static readonly Vector3 OuterRoomAnchor = new Vector3(-33.7815f, -1.328f, 10.1183f);

        private static readonly Dictionary<int, PlacedRoomRecord> _byInstanceId = new Dictionary<int, PlacedRoomRecord>();
        private static readonly List<PlacedRoomRecord> _ordered = new List<PlacedRoomRecord>();
        private static readonly Dictionary<string, int> _coordDuplicateCount = new Dictionary<string, int>(StringComparer.Ordinal);
        private static int _lastChildCount = -1;
        private static float _nextScanAt;

        public static float LastDraftTime { get; private set; }
        public static bool SuppressTracking { get; set; }

        public static IReadOnlyList<PlacedRoomRecord> OrderedRecords => _ordered;

        public static void Reset()
        {
            _byInstanceId.Clear();
            _ordered.Clear();
            _coordDuplicateCount.Clear();
            _lastChildCount = -1;
            _nextScanAt = 0f;
            LastDraftTime = 0f;
            SuppressTracking = false;
        }

        public static void Tick()
        {
            if (SuppressTracking) return;
            float now = Time.unscaledTime;
            if (now < _nextScanAt) return;
            _nextScanAt = now + 0.35f;

            var container = SceneCache.RoomSpawnPoolsGo;
            if (container == null) return;

            int count = container.transform.childCount;
            if (count == _lastChildCount) return;
            _lastChildCount = count;

            ScanContainer(container.transform, isLiveDraft: true);
        }

        public static void SyncNow(bool isLiveDraft = false)
        {
            var container = SceneCache.RoomSpawnPoolsGo;
            if (container == null) return;
            _lastChildCount = container.transform.childCount;
            ScanContainer(container.transform, isLiveDraft);
        }

        public static void RegisterRestoredRoom(GameObject go, SavedRoomSnapshot saved)
        {
            if (go == null || saved == null) return;
            int id = go.GetInstanceID();
            var rec = new PlacedRoomRecord
            {
                InstanceId = id,
                GameObject = go,
                Key = saved.Key,
                Name = saved.Name,
                EngineName = saved.EngineName,
                PrefabName = saved.PrefabName,
                UpgradeLevelAtDraft = saved.UpgradeLevelAtDraft,
                Column = saved.Column,
                Rank = saved.Rank,
                Rotation = saved.Rotation,
                IsOuterRoom = saved.IsOuterRoom,
                ExactPosition = saved.ExactPosition != null ? saved.ExactPosition.ToVector3() : (saved.IsOuterRoom ? OuterRoomAnchor : Vector3.zero),
                ExactRotationY = saved.ExactRotationY ?? saved.Rotation.ToRotationY(),
                DraftOrderIndex = saved.DraftOrderIndex,
                OwnerModId = saved.OwnerModId
            };
            _byInstanceId[id] = rec;
            _ordered.Add(rec);
        }

        private static void ScanContainer(Transform container, bool isLiveDraft)
        {
            GameObject standaloneRoomGo = GetStandaloneDoorCodeRoom();

            int count = container.childCount;
            for (int i = 0; i < count; i++)
            {
                var child = container.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy) continue;

                // Ignore parked pooled rooms far off-grid
                if (child.position.y < -200f) continue;

                int id = child.gameObject.GetInstanceID();
                if (_byInstanceId.ContainsKey(id)) continue;

                bool isOuter = (standaloneRoomGo != null && child.gameObject == standaloneRoomGo)
                    || OuterRoomPolicy.IsOuterRoomPosition(child.position);
                ManorPosition mp = isOuter ? default : ManorExtensions.FromWorldPosition(child.position);
                if (!isOuter && !mp.IsValid) continue;

                string rawName = child.name ?? string.Empty;
                string cleanName = StripCloneSuffix(rawName);
                string engineName = ResolveEngineName(cleanName);

                var provider = QuickSaveApi.FindRoomProvider(engineName);
                int upgradeLvl = provider != null
                    ? provider.GetCurrentUpgradeLevel(engineName)
                    : ReadVanillaUpgradeLevel(engineName);

                string baseCoord = isOuter ? "OUTER" : mp.ToString();
                _coordDuplicateCount.TryGetValue(baseCoord, out int dupIdx);
                _coordDuplicateCount[baseCoord] = dupIdx + 1;
                string key = isOuter ? "OUTER" : $"{baseCoord}#{dupIdx}";

                var rec = new PlacedRoomRecord
                {
                    InstanceId = id,
                    GameObject = child.gameObject,
                    Key = key,
                    Name = cleanName,
                    EngineName = engineName,
                    PrefabName = cleanName,
                    UpgradeLevelAtDraft = upgradeLvl,
                    Column = isOuter ? Column.Unspecified : mp.Column,
                    Rank = isOuter ? Rank.Unspecified : mp.Rank,
                    Rotation = ManorExtensions.ToRotation(child.eulerAngles.y),
                    IsOuterRoom = isOuter,
                    ExactPosition = child.position,
                    ExactRotationY = child.eulerAngles.y,
                    DraftOrderIndex = _ordered.Count,
                    OwnerModId = provider?.OwnerModId
                };

                _byInstanceId[id] = rec;
                _ordered.Add(rec);

                if (isLiveDraft)
                {
                    LastDraftTime = Time.unscaledTime;
                    SceneBaselineTracker.ScheduleRoomBaseline(rec);
                }
            }
        }

        public static string StripCloneSuffix(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return string.Empty;
            int idx = rawName.IndexOf("(Clone)", StringComparison.Ordinal);
            return idx >= 0 ? rawName.Substring(0, idx).Trim() : rawName.Trim();
        }

        public static string ResolveEngineName(string cleanRoomName)
        {
            if (string.IsNullOrEmpty(cleanRoomName)) return string.Empty;
            string upper = cleanRoomName.ToUpperInvariant();
            var engines = SceneCache.RoomEnginesGo;
            if (engines == null) return upper;

            if (engines.transform.Find(upper) != null) return upper;

            // Handle upgraded prefab names (e.g., "Breakfast Nook" -> engine "NOOK", "Funeral Parlor" -> "PARLOR")
            for (int i = 0; i < engines.transform.childCount; i++)
            {
                var eng = engines.transform.GetChild(i);
                var fsm = FsmHelper.FindFsm(eng.gameObject);
                if (fsm == null) continue;

                var rn = fsm.FsmVariables.FindFsmString("ROOM NAME")?.Value;
                if (!string.IsNullOrEmpty(rn) && string.Equals(rn, cleanRoomName, StringComparison.OrdinalIgnoreCase))
                    return eng.name;

                var pref = fsm.FsmVariables.FindFsmGameObject("Room Prefab")?.Value;
                if (pref != null && string.Equals(StripCloneSuffix(pref.name), cleanRoomName, StringComparison.OrdinalIgnoreCase))
                    return eng.name;
            }
            return upper;
        }

        private static int ReadVanillaUpgradeLevel(string engineName)
        {
            var gpm = SceneCache.GlobalPersistentGo;
            var fsm = FsmHelper.FindFsm(gpm);
            if (fsm == null || string.IsNullOrEmpty(engineName)) return 0;

            string canonicalVar = RoomUpgradePolicy.ResolveUpgradeIntVarName(engineName);
            if (!string.IsNullOrEmpty(canonicalVar))
            {
                var exact = fsm.FsmVariables.FindFsmInt(canonicalVar);
                if (exact != null) return exact.Value;
            }

            // Fallback prefix match ignoring spaces for any future/unlisted upgradeable room
            string compactEngine = RoomUpgradePolicy.NormalizeCompact(engineName);
            var ints = fsm.FsmVariables.IntVariables;
            if (ints == null) return 0;
            for (int i = 0; i < ints.Length; i++)
            {
                var iv = ints[i];
                if (iv == null || !iv.Name.StartsWith("Upgrade ", StringComparison.OrdinalIgnoreCase)) continue;
                string suffix = RoomUpgradePolicy.NormalizeCompact(iv.Name.Substring(8));
                if (string.IsNullOrEmpty(suffix)) continue;
                if (compactEngine.StartsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                    suffix.Equals(compactEngine, StringComparison.OrdinalIgnoreCase))
                {
                    return iv.Value;
                }
            }
            return 0;
        }

        private static GameObject GetStandaloneDoorCodeRoom()
        {
            var doorCodeGo = SceneCache.FindByPath("/Standalone Rooms/Rustic Door/Rustic Door/Standalone Door Code");
            var fsm = FsmHelper.FindFsm(doorCodeGo);
            return fsm?.FsmVariables?.FindFsmGameObject("Room")?.Value;
        }
    }

    /// <summary>
    /// Pure, unit-testable policy for detecting West Path Outer Rooms across all 7 vanilla spawn anchors
    /// (Root/Hovel/Toolshed, Shelter, Schoolhouse, Trading Post, Monk Standard Room, Shrine, Tomb),
    /// resolving spawn anchors for retroactive save recovery, and mapping Outer Room Blueprint color tags.
    /// </summary>
    public static class OuterRoomPolicy
    {
        // All 7 live /Standalone Rooms/* spawn points lie in x in [-57..-33], y in [-3.7..-1.3], z in [9.6..27.9],
        // whereas the 5x9 Manor grid occupies x in [15..55], y ~= 0, z in [15..95] and parked pools sit at y = -1000.
        public static bool IsOuterRoomPosition(Vector3 pos)
            => IsOuterRoomPosition(pos.x, pos.y, pos.z);

        public static bool IsOuterRoomPosition(float x, float y, float z)
        {
            return x <= -15f && x >= -90f
                && z >= -10f && z <= 55f
                && y >= -20f && y <= 15f;
        }

        public static string ResolveSpawnAnchorName(string engineOrRoomName)
        {
            if (string.IsNullOrWhiteSpace(engineOrRoomName))
                return "Root Hovel Shed Spawn";

            string upper = engineOrRoomName.Trim().ToUpperInvariant();
            switch (upper)
            {
                case "TOMB":
                    return "Tomb Spwn";
                case "BOMB SHELTER":
                case "SHELTER":
                    return "Bomb Shelter Spwn";
                case "TRADING POST":
                    return "Trading Post Spwn";
                case "SHRINE":
                    return "Shrine Spwn";
                case "SCHOOLHOUSE":
                    return "Schoolhouse Spwn";
                case "ROOT CELLAR":
                case "HOVEL":
                case "TOOLSHED":
                case "TOOL SHED":
                    return "Root Hovel Shed Spawn";
                default:
                    // Monk-blessed standard Manor rooms drafted on the West Path spawn at Standard Room Spwn
                    return "Standard Room Spwn";
            }
        }

        public static string ResolveOuterColorLabelChildName(string roomTypeText)
        {
            if (string.IsNullOrWhiteSpace(roomTypeText))
                return "BLUE LABEL";

            if (roomTypeText.IndexOf("Blackprint", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Black", StringComparison.OrdinalIgnoreCase) >= 0)
                return "BLACK";

            if (roomTypeText.IndexOf("Red Room", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Red", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Red Label";

            if (roomTypeText.IndexOf("Green Room", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Green", StringComparison.OrdinalIgnoreCase) >= 0)
                return "GREEN LABEL";

            if (roomTypeText.IndexOf("Shop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Yellow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Gold", StringComparison.OrdinalIgnoreCase) >= 0)
                return "GOLD";

            if (roomTypeText.IndexOf("Bedroom", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Violet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Purple", StringComparison.OrdinalIgnoreCase) >= 0)
                return "VIOLET LABEL";

            if (roomTypeText.IndexOf("Hallway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                roomTypeText.IndexOf("Orange", StringComparison.OrdinalIgnoreCase) >= 0)
                return "ORANGE LABEL";

            return "BLUE LABEL";
        }
    }

    /// <summary>
    /// Pure, unit-testable mapping from vanilla Room Engine names to their exact
    /// /Global Persitent Manager "Upgrade *" FsmInt names (including vanilla spelling quirks
    /// like "Upgrade Billiard", "Upgrade Mailroom", and "Upgrade Sparerroom").
    /// </summary>
    public static class RoomUpgradePolicy
    {
        public static string ResolveUpgradeIntVarName(string engineOrRoomName)
        {
            if (string.IsNullOrWhiteSpace(engineOrRoomName)) return null;
            string upper = engineOrRoomName.Trim().ToUpperInvariant();
            switch (upper)
            {
                case "AQUARIUM": return "Upgrade Aquarium";
                case "BILLIARD ROOM":
                case "BILLIARD":
                case "SPEAKEASY":
                case "BREAK ROOM":
                case "POOL HALL":
                    return "Upgrade Billiard";
                case "BOUDOIR": return "Upgrade Boudoir";
                case "BUNK ROOM": return "Upgrade Bunk Room";
                case "CLOISTER": return "Upgrade Cloister";
                case "CLOSET":
                case "HALLWAY CLOSET":
                case "BEDROOM CLOSET":
                case "EMPTY CLOSET":
                    return "Upgrade Closet";
                case "COURTYARD": return "Upgrade Courtyard";
                case "GUEST BEDROOM":
                case "GEIST BEDROOM":
                case "GUESS BEDROOM":
                case "QUEST BEDROOM":
                    return "Upgrade Guest Bedroom";
                case "HALLWAY": return "Upgrade Hallway";
                case "MAIL ROOM":
                case "MAILROOM":
                    return "Upgrade Mailroom";
                case "NOOK":
                case "BREAKFAST NOOK":
                case "READING NOOK":
                    return "Upgrade Nook";
                case "NURSERY":
                case "NURSES STATION":
                case "INDOOR NURSERY":
                    return "Upgrade Nursery";
                case "PARLOR":
                case "FUNERAL PARLOR":
                    return "Upgrade Parlor";
                case "SPARE ROOM":
                case "SPARE BEDROOM":
                case "SPARE GREENROOM":
                case "SPARE HALL":
                case "SPARE MASTER BEDROOM":
                case "SPARE FOYER":
                case "SPARE SECRET PASSAGE":
                case "SERVANT'S SPARE QUARTERS":
                case "HER LADYSHIP'S SPARE ROOM":
                    return "Upgrade Sparerroom";
                case "STOREROOM": return "Upgrade Storeroom";
                default:
                    return null;
            }
        }

        public static string NormalizeCompact(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace(" ", string.Empty).Replace("-", string.Empty).Trim();
        }
    }

    /// <summary>
    /// Pure, unit-testable orientation policy for self-rotating Garage prefabs:
    /// Garage/_NONSTATIC activates CREEP (South doorway) when W DeadEnd is &lt; 0.4 m from the West edge sensor
    /// at yaw 0°, or activates PIERCE (East doorway), rotates -90° back to yaw 0°, and flips WallSouth/WallEast
    /// when drafted from East (e.g. B5 -&gt; A5) at initial spawn yaw 90°.
    /// Monk Outer Garage runs Outerdraft -&gt; Rotate 2 (+90° and PIERCE).
    /// </summary>
    public static class GarageOrientationPolicy
    {
        public static bool IsGarageEngine(string engineName)
        {
            return !string.IsNullOrWhiteSpace(engineName)
                && string.Equals(engineName.Trim(), "GARAGE", StringComparison.OrdinalIgnoreCase);
        }

        public static float ResolvePreBeginSpawnYaw(
            string engineName,
            float savedYaw,
            bool isOuterRoom,
            bool garagePierce,
            bool fromPool)
        {
            if (!IsGarageEngine(engineName) || fromPool)
                return savedYaw;

            if (isOuterRoom)
                return NormalizeYaw(savedYaw - 90f);

            if (garagePierce)
                return NormalizeYaw(savedYaw + 90f);

            return savedYaw;
        }

        public static string ResolveMapTileDirectionVar(string engineName, Rotation rotation, bool garagePierce)
        {
            if (IsGarageEngine(engineName) && garagePierce && rotation == Rotation.Rotate0)
                return "WEST";

            return rotation switch
            {
                Rotation.Rotate0 => "NORTH",
                Rotation.Rotate90 => "EAST",
                Rotation.Rotate180 => "SOUTH",
                Rotation.Rotate270 => "WEST",
                _ => "NORTH"
            };
        }

        public static string ResolveEntryDoorLocalName(string engineName, bool garagePierce)
        {
            return IsGarageEngine(engineName) && garagePierce ? "E Door" : "S Door";
        }

        public static float NormalizeYaw(float deg)
        {
            float r = deg % 360f;
            return r < 0f ? r + 360f : r;
        }
    }
}
