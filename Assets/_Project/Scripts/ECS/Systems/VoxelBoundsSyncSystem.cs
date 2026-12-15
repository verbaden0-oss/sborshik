using Unity.Burst;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.ECS.Systems
{
    /// <summary>
    /// Для OVV с изменённой геометрией (VoxelGpuDirty) пересчитывает tight AABB твёрдых вокселей,
    /// подгоняет под него единичный прокси-куб (PostTransformMatrix) и обновляет DOTS-instanced свойства.
    ///
    /// Стоит перед TransformSystemGroup, чтобы LocalToWorld прокси-куба обновился в том же кадре
    /// (поэтому система в SimulationSystemGroup, а не в PresentationSystemGroup, как было в Docs/01).
    /// GpuDirty здесь НЕ сбрасывается — это делает VoxelGpuUploadSystem после загрузки в GPU.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    [BurstCompile]
    public partial struct VoxelBoundsSyncSystem : ISystem
    {
        /// <summary>Минимальный масштаб прокси-куба (пустой объём не рендерится: AABB вырожден).</summary>
        public const float MinProxyScale = 1e-4f;

        [BurstCompile]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<VoxelArenaSingleton>();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            state.Dependency = new SyncBoundsJob { Arena = arena }.ScheduleParallel(state.Dependency);
        }

        /// <summary>Чистая функция расчёта границ (вынесена для тестов).</summary>
        public static void ComputeBounds(in VoxelArena arena, in VoxelVolumeHeader header, float3 gridOrigin,
                                         out float3 minLocal, out float3 maxLocal, out bool isEmpty)
        {
            if (arena.TryComputeTightVoxelBounds(header.ArenaMacroOffset, header.BrickDims, out int3 vmin, out int3 vmax))
            {
                minLocal = gridOrigin + (float3)vmin * header.VoxelSize;
                maxLocal = gridOrigin + (float3)(vmax + 1) * header.VoxelSize;
                isEmpty = false;
            }
            else
            {
                minLocal = maxLocal = gridOrigin;
                isEmpty = true;
            }
        }

        [BurstCompile]
        [WithAll(typeof(VoxelGpuDirty))]
        partial struct SyncBoundsJob : IJobEntity
        {
            public VoxelArena Arena; // только чтение; параллельные записи в арену в этот момент запрещены (R5)

            void Execute(in VoxelVolumeHeader header,
                         ref VoxelLocalBounds bounds,
                         ref PostTransformMatrix post,
                         ref OvvGridMetaShaderProp meta,
                         ref OvvTightBoundsMinShaderProp boundsMin,
                         ref OvvTightBoundsSizeShaderProp boundsSize,
                         ref OvvGridOriginShaderProp gridOrigin)
            {
                ComputeBounds(Arena, header, bounds.GridOriginOffset, out float3 min, out float3 max, out bool isEmpty);
                bounds.MinLocal = min;
                bounds.MaxLocal = max;

                float3 size = max - min;
                float3 center = (min + max) * 0.5f;
                post.Value = float4x4.TRS(center, quaternion.identity, math.max(size, MinProxyScale));

                meta = OvvGridMetaShaderProp.Pack(header);
                boundsMin.Value = new float4(min, isEmpty ? 1f : 0f);
                boundsSize.Value = new float4(size, 0f);
                gridOrigin.Value = new float4(bounds.GridOriginOffset, 0f);
            }
        }
    }
}
