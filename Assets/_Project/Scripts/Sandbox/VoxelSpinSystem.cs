using Unity.Burst;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace VoxelTear.Sandbox
{
    /// <summary>Постоянное вращение OVV (стенд рендера: проверка OBB-трассировки под любым углом).</summary>
    public struct VoxelSpin : IComponentData
    {
        public float3 Axis;           // нормализованная ось
        public float RadiansPerSecond;
    }

    [BurstCompile]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    public partial struct VoxelSpinSystem : ISystem
    {
        [BurstCompile]
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<VoxelSpin>();

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            state.Dependency = new SpinJob { DeltaTime = SystemAPI.Time.DeltaTime }.ScheduleParallel(state.Dependency);
        }

        [BurstCompile]
        partial struct SpinJob : IJobEntity
        {
            public float DeltaTime;

            void Execute(ref LocalTransform transform, in VoxelSpin spin)
            {
                var delta = quaternion.AxisAngle(spin.Axis, spin.RadiansPerSecond * DeltaTime);
                transform.Rotation = math.normalize(math.mul(delta, transform.Rotation));
            }
        }
    }
}
