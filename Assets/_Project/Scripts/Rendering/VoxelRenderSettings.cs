using UnityEngine;

namespace VoxelTear.Rendering
{
    /// <summary>
    /// Ссылки на GPU-ресурсы воксельного рендера. Ассет лежит в Resources/ (создаётся bootstrap'ом),
    /// чтобы системы могли получить его без сцены: Resources.Load&lt;VoxelRenderSettings&gt;(ResourcePath).
    /// </summary>
    [CreateAssetMenu(menuName = "VoxelTear/Render Settings", fileName = "VoxelRenderSettings")]
    public class VoxelRenderSettings : ScriptableObject
    {
        public const string ResourcePath = "VoxelRenderSettings";

        [Tooltip("Единый материал на шейдере VoxelTear/VoxelObbRaymarch для всех OVV")]
        public Material VoxelMaterial;

        [Tooltip("ScatterDirtyBricks.compute")]
        public ComputeShader ScatterCompute;

        [Header("Стартовая ёмкость GPU-пулов (растут x1.5 по требованию)")]
        [Min(1024)] public int InitialMacroSlots = 262_144;
        [Min(256)]  public int InitialBricks = 65_536;

        static VoxelRenderSettings s_Cached;

        public static VoxelRenderSettings Load()
        {
            if (s_Cached == null)
                s_Cached = Resources.Load<VoxelRenderSettings>(ResourcePath);
            return s_Cached;
        }
    }
}
