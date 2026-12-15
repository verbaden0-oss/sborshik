using Unity.Collections;
using Unity.Entities;
using VoxelTear.ECS.Components;

namespace VoxelTear.ECS.Systems
{
    /// <summary>
    /// Возвращает брики и макро-сетку уничтоженных OVV в арену: после DestroyEntity у сущности
    /// остаётся только cleanup-компонент VoxelVolumeCleanup — по нему и освобождаем.
    /// </summary>
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(VoxelArenaLifecycleSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    public partial struct VoxelVolumeCleanupSystem : ISystem
    {
        EntityQuery m_Orphans;

        public void OnCreate(ref SystemState state)
        {
            m_Orphans = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelVolumeCleanup>()
                .WithNone<VoxelVolumeHeader>()
                .Build(ref state);
            state.RequireForUpdate(m_Orphans);
            state.RequireForUpdate<VoxelArenaSingleton>();
        }

        public void OnUpdate(ref SystemState state)
        {
            state.EntityManager.CompleteAllTrackedJobs();
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;

            using var entities = m_Orphans.ToEntityArray(Allocator.Temp);
            using var cleanups = m_Orphans.ToComponentDataArray<VoxelVolumeCleanup>(Allocator.Temp);
            for (int i = 0; i < cleanups.Length; i++)
                arena.ReleaseVolume(cleanups[i].MacroOffset, cleanups[i].BrickDims);

            state.EntityManager.RemoveComponent<VoxelVolumeCleanup>(entities);
        }
    }
}
