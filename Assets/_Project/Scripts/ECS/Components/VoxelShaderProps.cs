using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;

namespace VoxelTear.ECS.Components
{
    // DOTS Instancing свойства, читаемые шейдером VoxelObbRaymarch.shader (Docs/02, §5).

    /// <summary>
    /// Все целые хранятся как ТОЧНЫЕ значения float (&lt; 2^24), а не через asfloat:
    /// битовые паттерны малых целых — денормализованные float, которые GPU вправе обнулить.
    ///   x = ArenaMacroOffset
    ///   y = BrickDims.x + 1024 * BrickDims.y
    ///   z = VoxelSize
    ///   w = BrickDims.z + 1024 * Flags
    /// </summary>
    [MaterialProperty("_OvvGridMeta")]
    public struct OvvGridMetaShaderProp : IComponentData
    {
        public float4 Value;

        public const int MaxBrickDim = 1023;          // 10 бит на ось
        public const int MaxMacroOffset = 1 << 24;    // точность float

        public static OvvGridMetaShaderProp Pack(in VoxelVolumeHeader header)
        {
            return new OvvGridMetaShaderProp
            {
                Value = new float4(
                    header.ArenaMacroOffset,
                    header.BrickDims.x + 1024 * header.BrickDims.y,
                    header.VoxelSize,
                    header.BrickDims.z + 1024 * (int)header.Flags)
            };
        }

        public static int UnpackMacroOffset(float4 value) => (int)value.x;

        public static int3 UnpackBrickDims(float4 value)
        {
            int xy = (int)value.y;
            int zf = (int)value.w;
            return new int3(xy & 1023, xy >> 10, zf & 1023);
        }

        public static VoxelVolumeFlags UnpackFlags(float4 value) => (VoxelVolumeFlags)((int)value.w >> 10);
    }

    /// <summary>xyz = MinLocal (tight AABB), w не используется.</summary>
    [MaterialProperty("_OvvTightBoundsMin")]
    public struct OvvTightBoundsMinShaderProp : IComponentData
    {
        public float4 Value;
    }

    /// <summary>xyz = MaxLocal - MinLocal, w не используется.</summary>
    [MaterialProperty("_OvvTightBoundsSize")]
    public struct OvvTightBoundsSizeShaderProp : IComponentData
    {
        public float4 Value;
    }

    /// <summary>xyz = GridOriginOffset, w не используется.</summary>
    [MaterialProperty("_OvvGridOrigin")]
    public struct OvvGridOriginShaderProp : IComponentData
    {
        public float4 Value;
    }
}
