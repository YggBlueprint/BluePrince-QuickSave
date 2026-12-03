using System;
using UnityEngine;
using YggBpQuickSave.Schema;

namespace YggBpQuickSave.Utils
{
    public struct ManorPosition
    {
        public Rank Rank;
        public Column Column;

        public ManorPosition(Rank rank, Column column)
        {
            Rank = rank;
            Column = column;
        }

        public bool IsValid => Column >= Column.A && Column <= Column.E && Rank >= Rank.R1 && Rank <= Rank.R9;

        public int TileIndex => IsValid ? (Rank.ToZ() * 5) + Column.ToX() + 1 : -1;

        public override string ToString() => IsValid ? $"{(char)('A' + (int)Column - 1)}{(int)Rank}" : "Invalid";
    }

    public static class ManorExtensions
    {
        public static int ToX(this Column column) => (int)column - 1;
        public static Column ToColumn(int x) => (x >= 0 && x < 5) ? (Column)(x + 1) : Column.Unspecified;

        public static int ToZ(this Rank rank) => (int)rank - 1;
        public static Rank ToRank(int z) => (z >= 0 && z < 9) ? (Rank)(z + 1) : Rank.Unspecified;

        public static float ToRotationY(this Rotation rotation) => (int)rotation * 90f;
        public static Rotation ToRotation(float rotationY)
        {
            int steps = (int)MathF.Round(rotationY / 90f) % 4;
            if (steps < 0) steps += 4;
            return (Rotation)steps;
        }

        public static Vector3 GetWorldPosition(Rank rank, Column column, float y = 0f)
        {
            float x = 15f + column.ToX() * 10f;
            float z = 15f + rank.ToZ() * 10f;
            return new Vector3(x, y, z);
        }

        public static ManorPosition FromWorldPosition(Vector3 position)
        {
            int xIndex = (int)MathF.Round((position.x - 15f) / 10f);
            int zIndex = (int)MathF.Round((position.z - 15f) / 10f);
            return new ManorPosition(ToRank(zIndex), ToColumn(xIndex));
        }

        public static Vector3 GetWorldPosition(this ManorPosition pos, float y = 0f)
        {
            return GetWorldPosition(pos.Rank, pos.Column, y);
        }
    }
}
