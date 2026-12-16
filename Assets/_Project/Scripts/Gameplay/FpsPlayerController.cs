using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using VoxelTear.Physics;
using Capsule = Unity.Physics.CapsuleCollider;

namespace VoxelTear.Gameplay
{
    public enum DemolitionTool : byte { Hammer = 1, Scatter = 2, Charge = 3, Scanner = 4 }

    public struct PlayerIntent : IComponentData
    {
        public float3 Eye, Forward, Right, Up;
        public DemolitionTool Tool;
        public bool Fire, Detonate, Grab;
        public float Turn;
    }

    public struct ToolState : IComponentData
    {
        public VoxelRayHit Focus;
        public float Hardness, Mass;
        public bool Portable;
        public double SwingAt, Cooldown;
        public uint Sequence;
    }

    public struct HeldObject : IComponentData
    {
        public Entity Target;
        public float3 LocalPoint;
        public bool Overweight, Released;
    }

    public struct PlacedCharge : IBufferElementData
    {
        public Entity Parent;
        public float3 LocalOffset, WorldPosition;
        public double TriggerAt;
    }

    /// <summary>Динамическая капсула Unity Physics. Камера следует за фактической позой тела.</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class FpsPlayerController : MonoBehaviour
    {
        const uint PlayerLayer = 1u << 31;
        public const float Radius = .32f;
        const float HalfSpine = .56f;
        public const float HalfHeight = HalfSpine + Radius;
        public const float EyeHeight = .7f;
        public static CollisionFilter PlayerFilter => new CollisionFilter { BelongsTo = PlayerLayer, CollidesWith = ~PlayerLayer };

        public static BlobAssetReference<Unity.Physics.Collider> CreatePlayerCollider() => Capsule.Create(new CapsuleGeometry
        {
            Radius = Radius, Vertex0 = new float3(0, -HalfSpine, 0), Vertex1 = new float3(0, HalfSpine, 0)
        }, PlayerFilter, new Unity.Physics.Material { Friction = 0f, Restitution = 0f });
        public float LookSensitivity = 0.105f;
        public bool InvertY;
        public bool ControlsActive { get; private set; }
        public Entity Player { get; private set; }
        public World Simulation { get; private set; }
        public DemolitionTool Tool { get; private set; } = DemolitionTool.Hammer;
        public bool Captured => Cursor.lockState == CursorLockMode.Locked;
        public void SelectTool(DemolitionTool tool)
        {
            if ((byte)tool >= 1 && (byte)tool <= 4) Tool = tool;
        }
        float m_Yaw, m_Pitch, m_HomeYaw;
        float3 m_Start;
        EntityQuery m_Physics;
        CursorLockMode m_Lock;
        bool m_Visible, m_InputBlocked;
        int m_NotBeforeFrame;
        InputActionMap m_Input;

        public void Initialize(float3 spawn, InputActionAsset controls)
        {
            if (Player != Entity.Null) return;
            Simulation = World.DefaultGameObjectInjectionWorld;
            var em = Simulation.EntityManager;
            m_Start = spawn;
            m_Input = controls.FindActionMap("Player", true).Clone();
            m_Input.Enable();
            m_Lock = Cursor.lockState;
            m_Visible = Cursor.visible;
            var shape = CreatePlayerCollider();
            var mass = PhysicsMass.CreateDynamic(shape.Value.MassProperties, 75f);
            mass.InverseInertia = float3.zero;
            Player = em.CreateEntity();
            em.AddComponentData(Player, LocalTransform.FromPosition(spawn));
            em.AddComponentData(Player, new LocalToWorld());
            em.AddComponentData(Player, new PhysicsCollider { Value = shape });
            em.AddComponentData(Player, new VoxelColliderOwnership { Collider = shape });
            em.AddSharedComponent(Player, new PhysicsWorldIndex(0));
            em.AddComponentData(Player, mass);
            em.AddComponentData(Player, new PhysicsVelocity());
            em.AddComponentData(Player, new PlayerIntent { Tool = Tool, Forward = math.forward() });
            em.AddComponentData(Player, new ToolState());
            em.AddComponentData(Player, new HeldObject());
            em.AddBuffer<PlacedCharge>(Player);
            m_Physics = em.CreateEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>());
            transform.SetPositionAndRotation(spawn + math.up() * EyeHeight, Quaternion.identity);
        }

        public void SetControls(bool active)
        {
            ControlsActive = active;
            m_InputBlocked = true;
            m_NotBeforeFrame = Time.frameCount + 1;
            Capture(active);
            if (active || Simulation == null || !Simulation.IsCreated) return;
            var em = Simulation.EntityManager;
            if (!em.HasComponent<PlayerIntent>(Player)) return;
            var intent = em.GetComponentData<PlayerIntent>(Player);
            intent.Grab = intent.Fire = intent.Detonate = false;
            intent.Turn = 0;
            em.SetComponentData(Player, intent);
            em.SetComponentData(Player, default(HeldObject));
            var state = em.GetComponentData<ToolState>(Player);
            state.SwingAt = 0;
            em.SetComponentData(Player, state);
        }

        public void SetHome(float3 spawn, float yaw = 0)
        {
            m_Start = spawn;
            m_HomeYaw = yaw;
        }

        public void Recenter(float3 spawn, bool reset = false, float yaw = 0)
        {
            var em = Simulation.EntityManager;
            em.SetComponentData(Player, LocalTransform.FromPosition(spawn));
            em.SetComponentData(Player, default(PhysicsVelocity));
            em.SetComponentData(Player, default(HeldObject));
            em.SetComponentData(Player, default(ToolState));
            if (reset)
            {
                Tool = DemolitionTool.Hammer;
                em.GetBuffer<PlacedCharge>(Player).Clear();
            }
            m_Pitch = 0;
            m_Yaw = yaw;
            transform.SetPositionAndRotation(spawn + math.up() * EyeHeight, Quaternion.Euler(0,yaw,0));
            em.SetComponentData(Player, new PlayerIntent
            {
                Eye = transform.position, Forward = transform.forward, Up = transform.up, Right = transform.right, Tool = Tool
            });
        }

        void Update()
        {
            if (Simulation == null || !Simulation.IsCreated || !Simulation.EntityManager.Exists(Player)) return;
            var em = Simulation.EntityManager;
            float3 pos = em.GetComponentData<LocalTransform>(Player).Position;
            var v = em.GetComponentData<PhysicsVelocity>(Player);
            var key = Keyboard.current;
            bool input = ControlsActive && Captured && key != null && Application.isFocused
                && Time.frameCount >= m_NotBeforeFrame;
            if (input && m_InputBlocked)
            {
                m_InputBlocked = m_Input["Fire"].IsPressed() || m_Input["AltFire"].IsPressed() || m_Input["Grab"].IsPressed();
                input = false;
            }

            float2 move = 0;
            bool run = false;
            if (input)
            {
                var delta = m_Input["Look"].ReadValue<Vector2>() * LookSensitivity;
                m_Yaw += delta.x;
                m_Pitch = math.clamp(m_Pitch + (InvertY ? delta.y : -delta.y), -87f, 87f);
                transform.rotation = Quaternion.Euler(m_Pitch, m_Yaw, 0);
                if (m_Input["Weapon1"].WasPressedThisFrame()) SelectTool(DemolitionTool.Hammer);
                if (m_Input["Weapon2"].WasPressedThisFrame()) SelectTool(DemolitionTool.Scatter);
                if (m_Input["Weapon3"].WasPressedThisFrame()) SelectTool(DemolitionTool.Charge);
                if (m_Input["Weapon4"].WasPressedThisFrame()) SelectTool(DemolitionTool.Scanner);
                move = m_Input["Move"].ReadValue<Vector2>();
                run = m_Input["Sprint"].IsPressed();
                if (m_Input["Jump"].WasPressedThisFrame() && Grounded(pos)) v.Linear.y = 5.4f;
            }
            if (pos.y < -12f || (input && key.rKey.wasPressedThisFrame))
            {
                Recenter(m_Start, yaw: m_HomeYaw);
                return;
            }
            float3 desired = math.rotate(quaternion.RotateY(math.radians(m_Yaw)), math.normalizesafe(new float3(move.x, 0, move.y)));
            v.Linear.xz = math.lerp(v.Linear.xz, desired.xz * (run ? 7f : 4.3f), math.saturate(Time.deltaTime * 16f));
            em.SetComponentData(Player, v);
            em.SetComponentData(Player, new PlayerIntent
            {
                Eye = pos + math.up() * EyeHeight, Forward = transform.forward, Right = transform.right, Up = transform.up,
                Tool = Tool, Fire = input && m_Input["Fire"].WasPressedThisFrame(),
                Detonate = input && Tool == DemolitionTool.Charge && m_Input["AltFire"].WasPressedThisFrame(),
                Turn = input && key.qKey.isPressed ? (run ? -1f : 1f) : 0f,
                Grab = input && (m_Input["Grab"].IsPressed() || (Tool != DemolitionTool.Charge && m_Input["AltFire"].IsPressed()))
            });
        }

        bool Grounded(float3 pos)
        {
            if (m_Physics.IsEmpty) return false;
            m_Physics.CompleteDependency();
            return m_Physics.GetSingleton<PhysicsWorldSingleton>().CastRay(new RaycastInput
            {
                Start = pos, End = pos - math.up() * 0.99f,
                Filter = PlayerFilter
            });
        }

        void LateUpdate()
        {
            if (Simulation == null || !Simulation.IsCreated || !Simulation.EntityManager.Exists(Player)) return;
            transform.position = Simulation.EntityManager.GetComponentData<LocalTransform>(Player).Position + math.up() * EyeHeight;
        }

        static void Capture(bool active)
        {
            Cursor.lockState = active ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !active;
        }

        void OnApplicationFocus(bool focused)
        {
            if (!focused && Captured) Capture(false);
        }

        void OnDestroy()
        {
            m_Input?.Disable();
            m_Input?.Dispose();
            if (Player == Entity.Null) return;
            Cursor.lockState = m_Lock;
            Cursor.visible = m_Visible;
            if (Simulation == null || !Simulation.IsCreated) return;
            m_Physics.Dispose();
            if (Simulation.EntityManager.Exists(Player)) Simulation.EntityManager.DestroyEntity(Player);
            Player = Entity.Null;
        }
    }
}
