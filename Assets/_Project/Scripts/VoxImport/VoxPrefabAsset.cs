using System;
using UnityEngine;

namespace VoxelTear.VoxImport
{
    public enum VoxAnchorMode : byte { Automatic, Anchored, Dynamic }
    public enum VoxNodeKind : byte { Transform, Group, Shape }
    public enum VoxMaterialKind : byte { Diffuse, Metal, Glass, Emit, Other }

    [Serializable]
    public struct VoxCell : IComparable<VoxCell>
    {
        [SerializeField] uint m_Packed;

        // Source palette index, not a world material ID.
        public byte PaletteIndex => (byte)(m_Packed >> 24);
        public Vector3Int Position => new Vector3Int(
            (int)(m_Packed & 255u), (int)((m_Packed >> 8) & 255u), (int)((m_Packed >> 16) & 255u));

        // Called only after validating the coordinates fit in bytes.
        public VoxCell(int x, int y, int z, byte paletteIndex) =>
            m_Packed = (uint)x | ((uint)y << 8) | ((uint)z << 16) | ((uint)paletteIndex << 24);

        // Canonical order independent of the order of records inside XYZI.
        public int CompareTo(VoxCell other) =>
            (m_Packed & 0xFFFFFFu).CompareTo(other.m_Packed & 0xFFFFFFu);
    }

    [Serializable]
    public sealed class VoxModel
    {
        public Vector3Int Size;
        public Vector3Int OccupiedMin;
        public Vector3Int OccupiedMaxExclusive;
        public VoxCell[] Cells;
    }

    [Serializable]
    public struct VoxProperty
    {
        public string Key;
        public string Value;
    }

    [Serializable]
    public struct VoxSourceMaterial
    {
        public VoxMaterialKind Kind;
        // -1 means inherit the physical preset's visual default.
        public short Roughness;
        public short Metallic;
        public short Emissive;
        public VoxProperty[] Properties;
    }

    [Serializable]
    public sealed class VoxSceneNode
    {
        public int Id;
        public VoxNodeKind Kind;
        public string Name;
        public bool Hidden;
        public int LayerId = -1;
        public int[] Children;
        public int ModelIndex = -1;
        // Local static pose in source (Z-up) coordinates and packed source rotation.
        public Vector3Int SourceTranslation;
        public byte SourceRotation = 4;
    }

    [Serializable]
    public struct VoxSceneLayer
    {
        public int Id;
        public string Name;
        public bool Hidden;
    }

    [Serializable]
    public struct VoxInstance
    {
        public int SourceNodeId;
        public int ModelIndex;
        public string Name;
        // Root-relative pose in Unity axes and voxel units. The prefab controls metre scale.
        public Vector3Int Translation;
        public Quaternion Rotation;
        public Vector3Int GridOrigin;
        public bool MirrorX;
        public byte MaterialPreset; // 0 = infer from source MATL.
        public VoxAnchorMode Anchor;
    }

    [Serializable]
    public sealed class VoxAssetData
    {
        public int Version;
        public VoxModel[] Models;
        public Color32[] Palette; // index 0 = air; 1..255 are source XYZI indices.
        public VoxSourceMaterial[] Materials;
        public byte[] DisplayPaletteOrder; // optional IMAP, does not change stored source indices.
        public VoxSceneNode[] Nodes;
        public VoxSceneLayer[] Layers;
        public VoxInstance[] Instances;
        public bool HasAnimation;
    }

    public sealed class VoxPrefabAsset : ScriptableObject
    {
        [SerializeField, HideInInspector] VoxAssetData m_Data;
        public VoxAssetData Data => m_Data;

        public void Initialize(VoxAssetData data) =>
            m_Data = data ?? throw new ArgumentNullException(nameof(data));
    }
}
