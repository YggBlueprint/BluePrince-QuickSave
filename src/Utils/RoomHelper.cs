using System;
using Il2CppPathologicalGames;
using MelonLoader;
using YggBpQuickSave.Schema;
using YggBpQuickSave.Utils;
using UnityEngine;

namespace YggBpQuickSave.Utils
{
    // Cardinal directions: 0=North, 1=East, 2=South, 3=West
    public static class RoomHelper
    {
        private static MelonLogger.Instance Logger => Melon<Core>.Instance.LoggerInstance;

        public static int? GetDoorWorldDir(string doorName, float rotationY)
        {
            if (string.IsNullOrEmpty(doorName)) return null;
            int baseDir = -1;
            if (doorName.IndexOf("N Door", StringComparison.OrdinalIgnoreCase) >= 0) baseDir = 0;
            else if (doorName.IndexOf("E Door", StringComparison.OrdinalIgnoreCase) >= 0) baseDir = 1;
            else if (doorName.IndexOf("S Door", StringComparison.OrdinalIgnoreCase) >= 0) baseDir = 2;
            else if (doorName.IndexOf("W Door", StringComparison.OrdinalIgnoreCase) >= 0) baseDir = 3;
            if (baseDir < 0) return null;

            int rotationSteps = (int)MathF.Round(rotationY / 90f);
            return ((baseDir + rotationSteps) % 4 + 4) % 4;
        }

        public static (int dx, int dz) DirectionToDelta(int dir)
        {
            return dir switch
            {
                0 => (0, 1),
                1 => (1, 0),
                2 => (0, -1),
                3 => (-1, 0),
                _ => (0, 0)
            };
        }

        public static void PlaceDeadEnd(Vector3 worldPos, int direction)
        {
            var spawnPoolGo = SceneCache.FindByPath("/__SYSTEM/OtherPrefab Spawn Pools");
            if (spawnPoolGo == null) return;

            var pool = spawnPoolGo.GetComponent<SpawnPool>();
            if (pool == null) return;

            float rotY = direction * 90f + 180f;
            var rot = Quaternion.Euler(0f, rotY, 0f);
            try
            {
                pool.Spawn("DeadEnd1", worldPos, rot);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[RoomHelper] DeadEnd spawn failed: {ex.Message}");
            }
        }

        public static void TriggerRoomBegin(GameObject roomGo)
        {
            var fsm = FsmHelper.FindFsm(roomGo);
            if (fsm != null) fsm.SendEvent("Begin");
        }

        public static bool GetOccupancy(bool[,] occupancy, int x, int z)
        {
            if (x < 0 || x >= 5 || z < 0 || z >= 9) return false;
            return occupancy[x, z];
        }

        public static bool GetOccupancy(bool[,] occupancy, Column col, Rank rank)
        {
            return GetOccupancy(occupancy, col.ToX(), rank.ToZ());
        }
    }
}
