using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.Destruction;

namespace VoxelTear.Sandbox
{
    /// <summary>Короткие оригинальные отклики, без внешних ресурсов и отдельных источников на каждый осколок.</summary>
    [DisallowMultipleComponent]
    public sealed class WorkshopAudio : MonoBehaviour
    {
        AudioSource m_Source;
        AudioClip[] m_Clips;
        EntityQuery m_Cues;
        World m_World;
        float m_Next;
        public float Volume { get; set; } = 0.6f;
        public float ZoneGain { get; set; } = 1f;
        public int Played { get; private set; }
        public byte LastMaterial { get; private set; }

        void Awake()
        {
            m_Source = gameObject.AddComponent<AudioSource>();
            m_Source.playOnAwake = false;
            m_Source.spatialBlend = 0;
            m_Clips = new[]
            {
                Synthesize("Камень", 107, 181, 0.14f, 0.72f),
                Synthesize("Стекло", 1850, 3443, 0.24f, 0.24f),
                Synthesize("Дерево", 224, 371, 0.12f, 0.34f),
                Synthesize("Металл", 611, 1663, 0.26f, 0.12f)
            };
            m_World = World.DefaultGameObjectInjectionWorld;
            m_Cues = m_World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<VoxelSurfaceCue>());
        }

        public static int Family(byte id) => id switch
        {
            VoxelMaterialIds.Glass => 1,
            VoxelMaterialIds.HardWood or VoxelMaterialIds.SoftWood => 2,
            VoxelMaterialIds.SteelRebar => 3,
            _ => 0
        };

        void LateUpdate()
        {
            if (m_World == null || !m_World.IsCreated || AudioListener.pause || m_Cues.IsEmpty || Time.time < m_Next) return;
            var cues = m_Cues.GetSingletonBuffer<VoxelSurfaceCue>(true);
            if (cues.IsEmpty) return;
            float weight = 0;
            VoxelSurfaceCue selected = default;
            for (int i = 0; i < cues.Length; i++)
            {
                var cue = cues[i];
                float w = math.min(1f, 0.24f + math.sqrt(cue.Removed) * 0.095f)
                    / (1f + 0.015f * math.distancesq(cue.Position, transform.position));
                if (w > weight) { selected = cue; weight = w; }
            }
            if (weight < 0.025f) return;
            LastMaterial = selected.Material;
            m_Next = Time.time + 0.08f;
            m_Source.pitch = 1.04f - 0.09f * math.saturate(selected.Removed / 90f);
            if (Volume > 0f)
            {
                m_Source.PlayOneShot(m_Clips[Family(selected.Material)], weight * Volume * ZoneGain);
                Played++;
            }
        }

        static AudioClip Synthesize(string name, float fundamental, float overtone, float seconds, float texture)
        {
            const int rate = 24000;
            int count = (int)(rate * seconds);
            var clip = AudioClip.Create(name, count, 1, rate, false);
            var wave = new float[count];
            var random = new Unity.Mathematics.Random(0x1234ab1u + (uint)fundamental);
            float low = 0;
            for (int i = 0; i < count; i++)
            {
                float t = i / (float)rate;
                float a = t / seconds;
                float phase = t * 2f * math.PI;
                float body = math.sin(phase * fundamental) * 0.68f + math.sin(phase * overtone) * 0.32f;
                float noise = random.NextFloat(-1f, 1f);
                low += 0.24f * (noise - low);
                float transient = (0.5f * noise + low) * math.exp(-8f * a);
                float envelope = math.saturate(t * 1200f) * math.exp(-4.5f * a) * (1f - a);
                wave[i] = math.clamp(0.72f * body * (1f - texture) * envelope + texture * transient, -0.88f, 0.88f);
            }
            clip.SetData(wave, 0);
            return clip;
        }

        void OnDestroy()
        {
            if (m_World != null && m_World.IsCreated) m_Cues.Dispose();
            if (m_Clips == null) return;
            foreach (var clip in m_Clips) if (clip != null) Destroy(clip);
        }
    }
}
