using Unity.Collections;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Destruction
{
    /// <summary>
    /// Tier 0 выполняется внутри Burst CarveJob после всех команд, а не по промежуточной полости.
    /// false означает «нужна точная проверка», а не обязательно разрыв.
    /// </summary>
    public static class CavityBorderReconnectionJob
    {
        public const int MaxVisited = 1024;

        public static bool Connected(in VoxelArena arena, in VoxelVolumeHeader h, NativeArray<int3> removed,
                                     int maxVisited = MaxVisited)
        {
            if (removed.Length == 0) return true;
            if (removed.Length > maxVisited || h.ActiveVoxelCount == 0) return false;
            bool anchored = h.HasFlag(VoxelVolumeFlags.IsAnchored);
            using var border = new NativeHashSet<int3>(math.min(removed.Length * 6, maxVisited), Allocator.Temp);
            int3 seed = default;
            for (int i = 0; i < removed.Length; i++)
            {
                // Потеря последней точки опоры не обязательно разделяет соседей.
                if (anchored && removed[i].y == 0) return false;
                for (int face = 0; face < 6; face++)
                {
                    int3 p = removed[i] + VoxelBitMath.FaceNormal((BrickFace)face);
                    if (!VoxelBitMath.InBounds(p, h.VoxelDims) || !arena.IsSolid(h.ArenaMacroOffset, h.BrickDims, p))
                        continue;
                    if (border.Add(p)) seed = p;
                    if (border.Count > maxVisited) return false;
                }
            }
            if (border.Count <= 1) return true;

            using var visited = new NativeHashSet<int3>(maxVisited, Allocator.Temp);
            using var queue = new NativeList<int3>(maxVisited, Allocator.Temp);
            visited.Add(seed);
            border.Remove(seed);
            queue.Add(seed);
            for (int head = 0; head < queue.Length; head++)
            {
                int3 p = queue[head];
                for (int face = 0; face < 6; face++)
                {
                    int3 n = p + VoxelBitMath.FaceNormal((BrickFace)face);
                    if (!VoxelBitMath.InBounds(n, h.VoxelDims) || !arena.IsSolid(h.ArenaMacroOffset, h.BrickDims, n)
                        || !visited.Add(n)) continue;
                    if (queue.Length >= maxVisited) return false;
                    if (border.Remove(n) && border.IsEmpty) return true;
                    queue.Add(n);
                }
            }
            return false;
        }
    }
}
