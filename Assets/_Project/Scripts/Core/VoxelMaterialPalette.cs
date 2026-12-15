using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace VoxelTear.Core
{
    public enum VoxelFractureMode : byte
    {
        Crumble        = 0, // Рваный кратер по 3D Worley-шуму (бетон, кирпич)
        BrittleShatter = 1, // Радиальные трещины через лист (стекло)
        Splinter       = 2, // Анизотропные щепки вдоль волокон (дерево)
        Ductile        = 3, // Вязкое сопротивление до порога (сталь/арматура)
    }

    [Flags]
    public enum VoxelMaterialFlags : byte
    {
        None        = 0,
        Anchor      = 1 << 0,
        Transparent = 1 << 1,
        Unbreakable = 1 << 2,
        GrainX      = 1 << 3,
        GrainY      = 1 << 4,
        GrainZ      = 1 << 5,
    }

    /// <summary>ID базовых материалов (Docs/01, §4).</summary>
    public static class VoxelMaterialIds
    {
        public const byte Air           = 0;
        public const byte Glass         = 1;
        public const byte SoftWood      = 2;
        public const byte HardWood      = 3;
        public const byte Brick         = 4;
        public const byte Concrete      = 5;
        public const byte SteelRebar    = 6;
        public const byte BedrockAnchor = 7;

        public const int BaseCount = 8;
    }

    /// <summary>Физические, структурные и визуальные параметры материала (36 байт).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VoxelMaterialDef
    {
        public Color32 Albedo;
        public byte Roughness;          // 0..255 -> 0..1
        public byte Metallic;           // 0..255 -> 0..1
        public byte Emissive;           // 0..255
        public VoxelMaterialFlags Flags;

        public float Density;           // кг/м^3
        public float Hardness;          // Дж на воксель (сопротивление карвингу)
        public float CompressiveLimit;  // Н на грань вокселя (0.01 м^2)
        public float TensileLimit;      // Н на грань вокселя
        public float ShearLimit;        // Н на грань вокселя
        public float FrictionCoeff;     // mu (Мор—Кулон)

        public byte Flammability;       // 0 = не горит
        public VoxelFractureMode FractureMode;
        public byte SoundSurfaceId;
        public byte Pad;

        public bool IsUnbreakable => (Flags & VoxelMaterialFlags.Unbreakable) != 0;
        public bool IsAnchor      => (Flags & VoxelMaterialFlags.Anchor) != 0;
        /// <summary>Масса одного вокселя со стороной voxelSize, кг.</summary>
        public float VoxelMass(float voxelSize) => Density * voxelSize * voxelSize * voxelSize;
    }

    public struct VoxelMaterialTableBlob
    {
        public BlobArray<VoxelMaterialDef> Materials; // всегда VoxelMaterialPalette.Count записей
    }

    /// <summary>Таблица 256 материалов: эталонные значения и запекание в BlobAsset.</summary>
    public static class VoxelMaterialPalette
    {
        public const int Count = 256;

        /// <summary>256 записей: 0..7 — калибровочная таблица, остальные — копии Concrete (переназначаются импортером .vox).</summary>
        public static VoxelMaterialDef[] CreateDefaultDefinitions()
        {
            var defs = new VoxelMaterialDef[Count];
            float inf = float.PositiveInfinity;

            //                       id                              albedo                  rough metal  dens  hard  compr   tens    shear   mu     flam fracture                          flags
            defs[VoxelMaterialIds.Air]           = Def(new Color32(0, 0, 0, 0),         0,   0,     0,    0,    0,      0,      0,      0f,    0,   VoxelFractureMode.Crumble,        VoxelMaterialFlags.Transparent);
            defs[VoxelMaterialIds.Glass]         = Def(new Color32(190, 225, 235, 90),  10,  0,     2500, 15,   1200,   150,    100,    0.20f, 0,   VoxelFractureMode.BrittleShatter, VoxelMaterialFlags.Transparent);
            defs[VoxelMaterialIds.SoftWood]      = Def(new Color32(196, 156, 104, 255), 200, 0,     600,  80,   2800,   2400,   900,    0.40f, 180, VoxelFractureMode.Splinter,       VoxelMaterialFlags.None);
            defs[VoxelMaterialIds.HardWood]      = Def(new Color32(128, 84, 52, 255),   180, 0,     850,  140,  4500,   3600,   1500,   0.45f, 140, VoxelFractureMode.Splinter,       VoxelMaterialFlags.None);
            defs[VoxelMaterialIds.Brick]         = Def(new Color32(160, 72, 52, 255),   230, 0,     1800, 260,  12000,  650,    1400,   0.65f, 0,   VoxelFractureMode.Crumble,        VoxelMaterialFlags.None);
            defs[VoxelMaterialIds.Concrete]      = Def(new Color32(150, 150, 145, 255), 240, 0,     2400, 420,  22000,  1100,   2400,   0.60f, 0,   VoxelFractureMode.Crumble,        VoxelMaterialFlags.None);
            defs[VoxelMaterialIds.SteelRebar]    = Def(new Color32(90, 92, 98, 255),    110, 230,   7850, 2400, 95000,  85000,  52000,  0.35f, 0,   VoxelFractureMode.Ductile,        VoxelMaterialFlags.None);
            defs[VoxelMaterialIds.BedrockAnchor] = Def(new Color32(62, 58, 55, 255),    250, 0,     9999, inf,  inf,    inf,    inf,    1.00f, 0,   VoxelFractureMode.Crumble,        VoxelMaterialFlags.Unbreakable | VoxelMaterialFlags.Anchor);

            for (int i = VoxelMaterialIds.BaseCount; i < Count; i++)
                defs[i] = defs[VoxelMaterialIds.Concrete];

            return defs;
        }

        public static BlobAssetReference<VoxelMaterialTableBlob> CreateBlob(VoxelMaterialDef[] defs, Allocator allocator)
        {
            if (defs == null || defs.Length != Count)
                throw new ArgumentException($"Palette must contain exactly {Count} materials", nameof(defs));

            var builder = new BlobBuilder(Allocator.Temp);
            ref var root = ref builder.ConstructRoot<VoxelMaterialTableBlob>();
            var array = builder.Allocate(ref root.Materials, Count);
            for (int i = 0; i < Count; i++)
                array[i] = defs[i];

            var blob = builder.CreateBlobAssetReference<VoxelMaterialTableBlob>(allocator);
            builder.Dispose();
            return blob;
        }

        public static BlobAssetReference<VoxelMaterialTableBlob> CreateDefaultBlob(Allocator allocator) =>
            CreateBlob(CreateDefaultDefinitions(), allocator);

        static VoxelMaterialDef Def(Color32 albedo, byte roughness, byte metallic,
                                    float density, float hardness, float compressive, float tensile, float shear,
                                    float friction, byte flammability, VoxelFractureMode fracture, VoxelMaterialFlags flags)
        {
            return new VoxelMaterialDef
            {
                Albedo = albedo,
                Roughness = roughness,
                Metallic = metallic,
                Emissive = 0,
                Flags = flags,
                Density = density,
                Hardness = hardness,
                CompressiveLimit = compressive,
                TensileLimit = tensile,
                ShearLimit = shear,
                FrictionCoeff = friction,
                Flammability = flammability,
                FractureMode = fracture,
                SoundSurfaceId = 0,
            };
        }
    }
}
