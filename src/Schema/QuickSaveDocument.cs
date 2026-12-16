using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnityEngine;

namespace YggBpQuickSave.Schema
{
    public enum Column
    {
        Unspecified = 0,
        A = 1,
        B = 2,
        C = 3,
        D = 4,
        E = 5
    }

    public enum Rank
    {
        Unspecified = 0,
        R1 = 1,
        R2 = 2,
        R3 = 3,
        R4 = 4,
        R5 = 5,
        R6 = 6,
        R7 = 7,
        R8 = 8,
        R9 = 9
    }

    public enum Rotation
    {
        Rotate0 = 0,
        Rotate90 = 1,
        Rotate180 = 2,
        Rotate270 = 3
    }

    public sealed class Vec3Dto
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }

        public Vec3Dto() { }
        public Vec3Dto(Vector3 v) { X = v.x; Y = v.y; Z = v.z; }
        public Vector3 ToVector3() => new Vector3(X, Y, Z);
    }

    public sealed class QuatDto
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float W { get; set; }

        public QuatDto() { }
        public QuatDto(Quaternion q) { X = q.x; Y = q.y; Z = q.z; W = q.w; }
        public Quaternion ToQuaternion() => new Quaternion(X, Y, Z, W);
    }

    public sealed class QuickSaveDocument
    {
        public const int CurrentFormatVersion = 2;

        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public SaveHeader Header { get; set; } = new SaveHeader();
        public PlayerSnapshot Player { get; set; } = new PlayerSnapshot();
        public WorldStreamingSnapshot WorldStreaming { get; set; } = new WorldStreamingSnapshot();
        public LayoutSnapshot Layout { get; set; } = new LayoutSnapshot();
        public InventorySnapshot Inventory { get; set; } = new InventorySnapshot();
        public Dictionary<string, FsmObjectSnapshot> SystemFsms { get; set; } = new Dictionary<string, FsmObjectSnapshot>();
        public Dictionary<string, Dictionary<string, FsmVarDto>> HashTables { get; set; } = new Dictionary<string, Dictionary<string, FsmVarDto>>();
        public StatsLoggerSnapshot DayStats { get; set; } = new StatsLoggerSnapshot();
        public List<PickupSnapshot> WorldPickups { get; set; } = new List<PickupSnapshot>();
        public Dictionary<string, HierarchyDiffSnapshot> RoomDiffs { get; set; } = new Dictionary<string, HierarchyDiffSnapshot>();
        public Dictionary<string, HierarchyDiffSnapshot> WorldDiffs { get; set; } = new Dictionary<string, HierarchyDiffSnapshot>();
        public Dictionary<string, JsonElement> OverridePayloads { get; set; } = new Dictionary<string, JsonElement>();
        public Dictionary<string, ModContributionEnvelope> ModPayloads { get; set; } = new Dictionary<string, ModContributionEnvelope>();
        public Dictionary<string, SideFileSnapshot> SideFiles { get; set; } = new Dictionary<string, SideFileSnapshot>();
    }

    public sealed class SaveHeader
    {
        public int ProfileSlot { get; set; }
        public int CurrentDay { get; set; }
        public string SavedUtc { get; set; } = string.Empty;
        public string GameVersion { get; set; } = string.Empty;
        public string QuickSaveVersion { get; set; } = "0.93";
        public Dictionary<string, string> ActiveMods { get; set; } = new Dictionary<string, string>();
        public List<string> RequiredRoomMods { get; set; } = new List<string>();
    }

    public sealed class PlayerSnapshot
    {
        public Vec3Dto Position { get; set; } = new Vec3Dto();
        public float RotationY { get; set; }
        public float CameraPitchX { get; set; }
        public int GridState { get; set; }
        public bool EnableYCheck { get; set; } = true;
        public bool TerrainActive { get; set; } = true;
        public List<string> ActiveUndergroundZones { get; set; } = new List<string>();
        public string LastRoomName { get; set; } = string.Empty;
    }

    public sealed class WorldStreamingSnapshot
    {
        public int GridState { get; set; }
        public bool IsPlayerOutside { get; set; }
        public List<string> LoadedEnvironmentParts { get; set; } = new List<string>();
        public List<int> ActiveAddressablesTriggers { get; set; } = new List<int>();
        public List<CullerStateSnapshot> WorldCullers { get; set; } = new List<CullerStateSnapshot>();
        public Dictionary<string, Dictionary<string, bool>> VisibilityDiffsByRoot { get; set; } = new Dictionary<string, Dictionary<string, bool>>();
        public List<WorldTransformDiff> WorldTransformDiffs { get; set; } = new List<WorldTransformDiff>();
        public List<SplineControllerSnapshot> SplineControllers { get; set; } = new List<SplineControllerSnapshot>();
    }

    public sealed class WorldTransformDiff
    {
        public string Path { get; set; } = string.Empty;
        public Vec3Dto LocalPosition { get; set; }
        public QuatDto LocalRotation { get; set; }
    }

    public sealed class SplineControllerSnapshot
    {
        public string Path { get; set; } = string.Empty;
        public float Position { get; set; }
        public int Direction { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public sealed class CullerStateSnapshot
    {
        public string Path { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
        public int CullingType { get; set; }
        public bool IsDrawing { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public sealed class LayoutSnapshot
    {
        public SavedRoomSnapshot OuterRoom { get; set; }
        public List<SavedRoomSnapshot> Rooms { get; set; } = new List<SavedRoomSnapshot>();
        public List<string> DraftOrder { get; set; } = new List<string>();
        public int FoundationTile { get; set; }
        public float FoundationRotation { get; set; }
        public bool FoundationElevatorDown { get; set; }
    }

    public sealed class SavedRoomSnapshot
    {
        public string Key { get; set; } = string.Empty; // e.g. "C3#0" or "OUTER"
        public string Name { get; set; } = string.Empty;
        public string EngineName { get; set; } = string.Empty;
        public string PrefabName { get; set; } = string.Empty;
        public int UpgradeLevelAtDraft { get; set; }
        public Column Column { get; set; }
        public Rank Rank { get; set; }
        public Rotation Rotation { get; set; }
        public bool IsOuterRoom { get; set; }
        public Vec3Dto ExactPosition { get; set; }
        public float? ExactRotationY { get; set; }
        public int DraftOrderIndex { get; set; }
        public string OwnerModId { get; set; }
        public string ModRoomStateJson { get; set; }
        public List<DoorSnapshot> Doors { get; set; }
        public bool GaragePierce { get; set; }
    }

    public sealed class DoorSnapshot
    {
        public string Name { get; set; } = string.Empty;
        public bool ActiveSelf { get; set; } = true;
        public string ActiveState { get; set; } = string.Empty;
        public bool Locked { get; set; }
        public bool Security { get; set; }
        public bool PickTried { get; set; }
        public string LockedEnginePath { get; set; }
        public QuatDto DoorQuadsLocalRot { get; set; }
        public string DoorLeafName { get; set; }
    }

    public sealed class InventorySnapshot
    {
        public int Steps { get; set; }
        public int Keys { get; set; }
        public int Gems { get; set; }
        public int Gold { get; set; }
        public int Dice { get; set; }
        public int Stars { get; set; }
        public List<string> PickedUpItems { get; set; } = new List<string>();
        public List<string> InventoryIcons { get; set; }
        public List<string> PreSpawnItems { get; set; } = new List<string>();
        public List<string> EstateItems { get; set; } = new List<string>();
        public List<string> CoatCheckItems { get; set; } = new List<string>();
        public List<string> UsedItems { get; set; } = new List<string>();
        public List<string> CombinedItems { get; set; } = new List<string>();
        public List<string> TempArrayItems { get; set; } = new List<string>();
    }

    public sealed class FsmObjectSnapshot
    {
        public string Path { get; set; } = string.Empty;
        public bool? ActiveSelf { get; set; }
        public List<FsmComponentSnapshot> Fsms { get; set; } = new List<FsmComponentSnapshot>();
        public List<ArrayListProxySnapshot> ArrayLists { get; set; } = new List<ArrayListProxySnapshot>();
        public List<HashTableProxySnapshot> HashTables { get; set; } = new List<HashTableProxySnapshot>();
    }

    public sealed class FsmComponentSnapshot
    {
        public string FsmName { get; set; } = "FSM";
        public bool Enabled { get; set; } = true;
        public string ActiveState { get; set; } = string.Empty;
        public Dictionary<string, FsmVarDto> Variables { get; set; } = new Dictionary<string, FsmVarDto>();
    }

    public sealed class FsmVarDto
    {
        /// <summary>
        /// One of: bool, int, float, string, vec2, vec3, quat, color, enum, go, array, intArrayB64, floatArrayB64, null
        /// </summary>
        public string T { get; set; } = "null";
        public bool? B { get; set; }
        public int? I { get; set; }
        public float? F { get; set; }
        public string S { get; set; }
        public float[] V { get; set; }
        public string ElemType { get; set; }
        public List<FsmVarDto> Arr { get; set; }
        public string B64 { get; set; }
    }

    public sealed class ArrayListProxySnapshot
    {
        public string ReferenceName { get; set; } = string.Empty;
        public List<FsmVarDto> Items { get; set; } = new List<FsmVarDto>();
    }

    public sealed class HashTableProxySnapshot
    {
        public string ReferenceName { get; set; } = string.Empty;
        public Dictionary<string, FsmVarDto> Entries { get; set; } = new Dictionary<string, FsmVarDto>();
    }

    public sealed class StatsLoggerSnapshot
    {
        public Dictionary<string, FsmVarDto> CurrentDayFields { get; set; } = new Dictionary<string, FsmVarDto>();
    }

    public sealed class PickupSnapshot
    {
        public string Name { get; set; } = string.Empty;
        public Vec3Dto Position { get; set; } = new Vec3Dto();
        public Vec3Dto Rotation { get; set; } = new Vec3Dto();
        public string FsmState { get; set; }
        public Dictionary<string, bool> ChildActives { get; set; }
        public Dictionary<string, FsmObjectSnapshot> DescendantFsms { get; set; }
        public Dictionary<string, QuatDto> ChildLocalRotations { get; set; }
    }

    public sealed class HierarchyDiffSnapshot
    {
        public string RootPath { get; set; } = string.Empty;
        public List<NodeDiff> Nodes { get; set; } = new List<NodeDiff>();
    }

    public sealed class NodeDiff
    {
        public string RelPath { get; set; } = string.Empty;
        public bool? ActiveSelf { get; set; }
        public Vec3Dto LocalPosition { get; set; }
        public QuatDto LocalRotation { get; set; }
        public Vec3Dto LocalScale { get; set; }
        public List<bool> ColliderEnabled { get; set; }
        public int? AnimatorStateHash { get; set; }
        public float? AnimatorNormalizedTime { get; set; }
        public List<FsmComponentSnapshot> FsmDiffs { get; set; }
        public List<ArrayListProxySnapshot> ArrayListDiffs { get; set; }
        public List<HashTableProxySnapshot> HashTableDiffs { get; set; }
    }

    public sealed class ModContributionEnvelope
    {
        public int SchemaVersion { get; set; }
        public string PayloadJson { get; set; } = string.Empty;
    }

    public sealed class SideFileSnapshot
    {
        public string OwnerModId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public bool Existed { get; set; }
        public string ContentBase64 { get; set; }
    }

    public static class QuickSaveJson
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static readonly JsonSerializerOptions CompactOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
    }
}
