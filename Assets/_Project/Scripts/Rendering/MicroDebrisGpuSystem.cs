using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using VoxelTear.ECS.Components;

namespace VoxelTear.Rendering
{
    /// <summary>Tier C: кольцевой GPU-пул; на CPU остаются лишь границы пачек и время их удаления.</summary>
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(VoxelGpuUploadSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.Default)]
    public partial class MicroDebrisGpuSystem : SystemBase
    {
        struct Batch
        {
            public long EndIndex;
            public float End;
            public Bounds Bounds;
        }

        const int Capacity = MicroDebrisSpawn.MaxCount;
        readonly Queue<Batch> m_Batches = new Queue<Batch>();
        GraphicsBuffer m_Buffer;
        Material m_Material;
        int m_Head, m_Count;
        bool m_Unavailable;
        public int ActiveCount => m_Count;
        public long TotalSpawned { get; private set; }

        public void ClearEffects()
        {
            m_Batches.Clear();
            m_Head = m_Count = 0;
        }

        protected override void OnCreate()
        {
            RequireForUpdate<VoxelArenaSingleton>();
        }

        protected override void OnDestroy()
        {
            m_Buffer?.Release();
            if (m_Material != null) Object.Destroy(m_Material);
        }

        protected override void OnUpdate()
        {
            if (!SystemAPI.TryGetSingletonBuffer<MicroDebrisSpawn>(out var stream)) return;
            if (m_Unavailable || (stream.IsEmpty && m_Count == 0)) return;
            if (m_Buffer == null && !Initialize()) return;

            float now = (float)SystemAPI.Time.ElapsedTime;
            while (m_Batches.Count > 0 && m_Batches.Peek().End <= now)
                m_Count = math.min(m_Count, (int)(TotalSpawned - m_Batches.Dequeue().EndIndex));
            if (!stream.IsEmpty)
            {
                int n = math.min(Capacity, stream.Length);
                var data = stream.AsNativeArray();
                int offset = stream.Length - n;
                int first = math.min(Capacity - m_Head, n);
                m_Buffer.SetData(data, offset, m_Head, first);
                if (n > first) m_Buffer.SetData(data, offset + first, 0, n - first);
                m_Head = (m_Head + n) % Capacity;
                TotalSpawned += n;
                // Удаляем самый старый префикс, включая неполную пачку при переполнении кольца.
                m_Count = math.min(m_Count + n, Capacity);
                while (m_Batches.Count != 0 && m_Batches.Peek().EndIndex <= TotalSpawned - Capacity)
                    m_Batches.Dequeue();
                var bounds = new Bounds((Vector3)data[offset].Position, Vector3.zero);
                for (int i = offset; i < data.Length; i++) bounds.Encapsulate((Vector3)data[i].Position);
                // Верхняя граница v0 = 45 м/с, время жизни < 7 с; без ложного отсечения дальних частиц.
                bounds.Expand(2f * (45f * 7f + 0.5f * 9.81f * 49f + 1f));
                m_Batches.Enqueue(new Batch { EndIndex = TotalSpawned, End = now + 7f, Bounds = bounds });
                stream.Clear();
            }
            if (m_Count == 0) return;

            var all = m_Batches.Peek().Bounds;
            foreach (var batch in m_Batches) all.Encapsulate(batch.Bounds);
            m_Material.SetInt("_First", (m_Head - m_Count + Capacity) % Capacity);
            m_Material.SetFloat("_SimTime", now);
            var rp = new RenderParams(m_Material)
            {
                worldBounds = all, shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false, motionVectorMode = MotionVectorGenerationMode.ForceNoMotion
            };
            Graphics.RenderMeshPrimitives(rp, VoxelRenderResources.CubeMesh, 0, m_Count);
        }

        bool Initialize()
        {
            var shader = Resources.Load<Shader>("MicroDebrisInstanced");
            if (shader == null || !shader.isSupported || !SystemInfo.supportsInstancing)
            {
                Debug.LogWarning("[VoxelTear] GPU micro-debris shader or instancing unavailable.");
                m_Unavailable = true;
                return false;
            }
            m_Material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave, enableInstancing = true };
            m_Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, UnsafeUtility.SizeOf<MicroDebrisSpawn>());
            m_Material.SetBuffer("_Particles", m_Buffer);
            return true;
        }
    }
}
