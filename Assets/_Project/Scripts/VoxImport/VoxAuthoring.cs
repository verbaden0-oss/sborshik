using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS;

namespace VoxelTear.VoxImport
{
    [DisallowMultipleComponent]
    public sealed class VoxAuthoring : MonoBehaviour
    {
        public VoxPrefabAsset Asset;
        [Min(0.001f)] public float VoxelSize = VoxelVolumeFactory.DefaultVoxelSize;
        public bool AllowSplitting = true;
        public VoxAnchorMode DefaultAnchor = VoxAnchorMode.Automatic;

        void OnDrawGizmosSelected()
        {
            var data = Asset != null ? Asset.Data : null;
            if (data == null || data.Instances == null)
                return;
            Matrix4x4 previous = Gizmos.matrix;
            Color previousColor = Gizmos.color;
            Gizmos.color = new Color(0.2f, 0.85f, 0.95f, 0.9f);
            foreach (var instance in data.Instances)
            {
                var model = data.Models[instance.ModelIndex];
                Gizmos.matrix = transform.localToWorldMatrix * Matrix4x4.TRS(
                    (Vector3)instance.Translation * VoxelSize, instance.Rotation, Vector3.one);
                Vector3 size = (Vector3)model.Size * VoxelSize;
                Gizmos.DrawWireCube((Vector3)instance.GridOrigin * VoxelSize + size * 0.5f, size);
            }
            Gizmos.matrix = previous;
            Gizmos.color = previousColor;
        }

        sealed class VoxBaker : Baker<VoxAuthoring>
        {
            public override void Bake(VoxAuthoring authoring)
            {
                DependsOn(authoring.Asset);
                if (authoring.Asset == null || authoring.Asset.Data == null)
                    return;

                var blob = VoxBakeData.Create(authoring.Asset.Data, Allocator.Persistent);
                AddBlobAsset(ref blob, out _);
                AddComponent(GetEntity(TransformUsageFlags.Dynamic), new VoxBakedPrefab
                {
                    Blob = blob,
                    VoxelSize = authoring.VoxelSize,
                    AllowSplitting = authoring.AllowSplitting,
                    DefaultAnchor = authoring.DefaultAnchor,
                    Label = new FixedString128Bytes(VoxBakeData.ShortLabel(authoring.Asset.name)),
                });
            }
        }
    }

    public struct VoxBakedPrefab : IComponentData
    {
        public BlobAssetReference<VoxBakedVolumeBlob> Blob;
        public float VoxelSize;
        public bool AllowSplitting;
        public VoxAnchorMode DefaultAnchor;
        // Authored rooms explicitly opt into shared material presets, other VOX assets retain imported colors.
        public byte CanonicalMaterial;
        public bool NoCollider, PreciseCollider, StaticTerrain;
        public FixedString128Bytes Label;
    }

    public struct VoxBakedVolumeBlob
    {
        public BlobArray<VoxBakedModel> Models;
        public BlobArray<VoxBakedInstance> Instances;
        public BlobArray<VoxCell> Cells;
        public BlobArray<VoxMaterialRecipe> Materials;
    }

    public struct VoxBakedModel
    {
        public int3 Size;
        public int3 OccupiedMin;
        public int3 OccupiedMaxExclusive;
        public int CellStart;
        public int CellCount;
    }

    public struct VoxBakedInstance
    {
        public int Model;
        public int3 Translation;
        public quaternion Rotation;
        public int3 GridOrigin;
        public bool MirrorX;
        public byte MaterialPreset;
        public VoxAnchorMode Anchor;
    }

    public struct VoxMaterialRecipe
    {
        public Color32 Color;
        public short Roughness;
        public short Metallic;
        public short Emissive;
        // Zero means unused. Physics is inherited from a canonical preset.
        public byte PhysicalPreset;
    }

    public static class VoxBakeData
    {
        public const int PaletteStride = 256;
        public const int RecipeCount = VoxelMaterialIds.BaseCount * PaletteStride;

        static int3 ToInt3(Vector3Int x) => new int3(x.x, x.y, x.z);

        public static BlobAssetReference<VoxBakedVolumeBlob> Create(VoxAssetData data, Allocator allocator)
        {
            var usedModels = new bool[data.Models.Length];
            foreach (var instance in data.Instances)
                usedModels[instance.ModelIndex] = true;

            var remap = new int[data.Models.Length];
            var modelColors = new bool[data.Models.Length][];
            int modelCount = 0, cellCount = 0;
            for (int i = 0; i < data.Models.Length; i++)
                if (usedModels[i])
                {
                    remap[i] = modelCount++;
                    cellCount += data.Models[i].Cells.Length;
                }

            using var builder = new BlobBuilder(Allocator.Temp);
            ref var blob = ref builder.ConstructRoot<VoxBakedVolumeBlob>();
            var models = builder.Allocate(ref blob.Models, modelCount);
            var instances = builder.Allocate(ref blob.Instances, data.Instances.Length);
            var cells = builder.Allocate(ref blob.Cells, cellCount);
            var materials = builder.Allocate(ref blob.Materials, RecipeCount);
            for (int i = 0; i < materials.Length; i++)
                materials[i] = default;

            int offset = 0;
            for (int i = 0; i < data.Models.Length; i++)
            {
                if (!usedModels[i])
                    continue;

                VoxModel model = data.Models[i];
                models[remap[i]] = new VoxBakedModel
                {
                    Size = ToInt3(model.Size), OccupiedMin = ToInt3(model.OccupiedMin),
                    OccupiedMaxExclusive = ToInt3(model.OccupiedMaxExclusive),
                    CellStart = offset, CellCount = model.Cells.Length,
                };
                var colors = modelColors[i] = new bool[PaletteStride];
                foreach (VoxCell cell in model.Cells)
                {
                    cells[offset++] = cell;
                    colors[cell.PaletteIndex] = true;
                }
            }

            for (int i = 0; i < data.Instances.Length; i++)
            {
                VoxInstance instance = data.Instances[i];
                var q = instance.Rotation;
                instances[i] = new VoxBakedInstance
                {
                    Model = remap[instance.ModelIndex], Translation = ToInt3(instance.Translation),
                    Rotation = new quaternion(q.x, q.y, q.z, q.w), GridOrigin = ToInt3(instance.GridOrigin),
                    MirrorX = instance.MirrorX, MaterialPreset = instance.MaterialPreset, Anchor = instance.Anchor,
                };
                bool[] colors = modelColors[instance.ModelIndex];
                for (int color = 1; color < PaletteStride; color++)
                {
                    int index = MaterialIndex(instance.MaterialPreset, (byte)color);
                    if (colors[color] && materials[index].PhysicalPreset == VoxelMaterialIds.Air)
                        materials[index] = Recipe(data, instance.MaterialPreset, color);
                }
            }
            return builder.CreateBlobAssetReference<VoxBakedVolumeBlob>(allocator);
        }

        public static int MaterialIndex(byte overridePreset, byte sourceIndex) => overridePreset * PaletteStride + sourceIndex;

        static VoxMaterialRecipe Recipe(VoxAssetData data, byte overridePreset, int color)
        {
            VoxSourceMaterial source = data.Materials[color];
            byte preset = overridePreset != VoxelMaterialIds.Air ? overridePreset : source.Kind switch
            {
                VoxMaterialKind.Glass => VoxelMaterialIds.Glass,
                VoxMaterialKind.Metal => VoxelMaterialIds.SteelRebar,
                _ => VoxelMaterialIds.Concrete,
            };
            return new VoxMaterialRecipe
            {
                Color = data.Palette[color], PhysicalPreset = preset, Roughness = source.Roughness,
                Metallic = source.Metallic >= 0 ? source.Metallic : source.Kind == VoxMaterialKind.Metal ? (short)255 : (short)-1,
                Emissive = source.Emissive >= 0 ? source.Emissive : source.Kind == VoxMaterialKind.Emit ? (short)255 : (short)-1,
            };
        }

        // Keep room for multibyte UTF-8 and avoid cutting a surrogate pair in a fixed string.
        internal static string ShortLabel(string source)
        {
            if (source.Length <= 30)
                return source;
            int n = char.IsHighSurrogate(source[29]) ? 29 : 30;
            return source.Substring(0, n);
        }
    }
}
