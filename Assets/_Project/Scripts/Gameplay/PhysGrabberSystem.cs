using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Extensions;
using Unity.Transforms;

namespace VoxelTear.Gameplay
{
    /// <summary>Печатная форма мягко держит кромку вертикально, пока её несут.</summary>
    public struct UprightCarry : IComponentData { }

    /// <summary>Захват за локальную точку, без телепортации тела сквозь коллайдеры.</summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(WeaponSystems))]
    public partial struct PhysGrabberSystem : ISystem
    {
        public const float MassLimit = 150f;

        public void OnCreate(ref SystemState state) => state.RequireForUpdate<PlayerIntent>();

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var input = SystemAPI.GetSingleton<PlayerIntent>();
            var focus = SystemAPI.GetSingleton<ToolState>().Focus;
            var held = SystemAPI.GetSingleton<HeldObject>();
            held.Overweight = false;
            if (!input.Grab) held = default;
            if (input.Grab && !held.Released && held.Target == Entity.Null &&
                focus.Entity != Entity.Null && focus.Distance <= 4.5f && em.HasComponent<PhysicsMass>(focus.Entity))
            {
                var body = em.GetComponentData<PhysicsMass>(focus.Entity);
                if (body.InverseMass < 1f / MassLimit) held.Overweight = true;
                else
                {
                    held.Target = focus.Entity;
                    held.LocalPoint = em.GetComponentData<LocalTransform>(focus.Entity).InverseTransformPoint(focus.Point);
                }
            }
            var e = held.Target;
            if (e != Entity.Null && (!em.HasComponent<PhysicsVelocity>(e) || !em.HasComponent<PhysicsMass>(e)))
                held = default;
            if (held.Target != Entity.Null)
            {
                var mass = em.GetComponentData<PhysicsMass>(e);
                var pose = em.GetComponentData<LocalTransform>(e);
                var v = em.GetComponentData<PhysicsVelocity>(e);
                float3 p = pose.TransformPoint(held.LocalPoint);
                float3 error = input.Eye + 2.4f * input.Forward - p;
                if (input.Fire || math.lengthsq(error) > 36f || mass.InverseMass < 1f / MassLimit)
                {
                    if (input.Fire) v.Linear += 12f * input.Forward;
                    held = new HeldObject { Released = true };
                }
                else
                {
                    float dt = math.min(0.04f, SystemAPI.Time.DeltaTime);
                    float3 omega = v.GetAngularVelocityWorldSpace(mass, pose.Rotation);
                    float3 arm = p - pose.TransformPoint(mass.CenterOfMass);
                    float3 speed = v.Linear + math.cross(omega, arm);
                    float3 accel = error * 110f - speed * 17f + math.up() * 9.81f;
                    v.Linear += accel * dt;
                    v.Linear *= math.min(1f, 18f / math.max(0.001f, math.length(v.Linear)));
                    // Задаём спокойный поворот вокруг вертикальной оси в мировых координатах.
                    float3 turn = math.up() * (input.Turn * 1.75f);
                    if (em.HasComponent<UprightCarry>(e))
                    {
                        float3 localUp = math.rotate(pose.Rotation, math.up());
                        float3 align = math.cross(localUp, math.up());
                        if (math.dot(localUp, math.up()) < -0.98f) align = math.right();
                        turn += align * 5.5f;
                    }
                    v.SetAngularVelocityWorldSpace(mass, pose.Rotation, math.lerp(omega, turn, math.saturate(dt * 10f)));
                }
                em.SetComponentData(e, v);
            }
            SystemAPI.SetSingleton(held);
        }
    }
}
