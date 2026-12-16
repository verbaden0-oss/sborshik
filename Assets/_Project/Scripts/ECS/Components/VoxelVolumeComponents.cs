using System;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;

namespace VoxelTear.ECS.Components
{
    [Flags]
    public enum VoxelVolumeFlags : byte
    {
        None            = 0,
        IsAnchored      = 1 << 0, // Имеет закреплённые к земле воксели
        IsStaticTerrain = 1 << 1, // Ландшафт/бедрок, не переводится в Dynamic Body
        AllowSplitting  = 1 << 2, // Может распадаться на острова
        IsDebrisTierA   = 1 << 3, // Крупный обломок (> 12 вокселей)
        IsDebrisTierB   = 1 << 4, // Мелкий обломок (4..12 вокселей, без дальнейшего сплита)
        NoCollider      = 1 << 5, // Только визуал: физическое тело не создаётся (стенды, декор)
        PreciseCollider = 1 << 6, // Критичные проёмы и полы: нельзя наращивать поверхность до 2×2×2.
    }

    /// <summary>Сцена-владелец процедурных OVV; наследуется всеми физическими обломками.</summary>
    public struct SandboxOwner : IComponentData
    {
        public int Id;
        public byte Station;
        public byte SampleId; // 1–5 у сменных панелей, 0 у прочих объектов.
    }

    /// <summary>Заголовок OVV в ECS-чанке. Сами воксели живут в VoxelArena.</summary>
    public struct VoxelVolumeHeader : IComponentData
    {
        public int ArenaMacroOffset;   // Начало макро-сетки OVV в MacroBrickIndices / _GlobalMacroGridBuffer
        public int MacroCapacity;      // Длина выделенного слаба (= BrickDims.x * y * z)
        public int3 BrickDims;         // Габариты в бриках
        public int3 VoxelDims;         // Логический размер в вокселях (<= BrickDims * 8)
        public float VoxelSize;        // Размер вокселя в метрах (0.1)
        public int ActiveVoxelCount;   // Число твёрдых вокселей
        public VoxelVolumeFlags Flags;
        public ulong ShapeRevision;    // Версия материала/связности именно этой сущности, не аренды слота.
        public ulong AnchorRevision;   // Якорь можно снять и вернуть между кадрами даже при прежних флагах.

        public bool HasFlag(VoxelVolumeFlags flag) => (Flags & flag) != 0;
        public void AdvanceShapeRevision() => ShapeRevision = unchecked(ShapeRevision + 1);
        public void AdvanceAnchorRevision() => AnchorRevision = unchecked(AnchorRevision + 1);
    }

    /// <summary>Tight AABB непустых вокселей в локальных координатах OVV (метры, относительно пивота = CoM).</summary>
    public struct VoxelLocalBounds : IComponentData
    {
        public float3 MinLocal;
        public float3 MaxLocal;
        public float3 GridOriginOffset; // Положение вокселя (0,0,0) сетки относительно локального CoM
    }

    // ------------------------------------------------------------------------
    // Флаги состояния: IEnableableComponent = переключение бита без structural changes
    // ------------------------------------------------------------------------

    /// <summary>Включается после карвинга/спавна; сбрасывается после Compute Scatter в GPU.</summary>
    public struct VoxelGpuDirty : IComponentData, IEnableableComponent { }

    /// <summary>Слоты изменённых бриков. Пустой список при VoxelGpuDirty означает полную загрузку OVV.</summary>
    [InternalBufferCapacity(4)]
    public struct VoxelChangedBrick : IBufferElementData
    {
        public int MacroSlot;
    }

    /// <summary>Однокадровый поток микрокрошки из Simulation в Presentation. CPU-коллайдер не нужен.</summary>
    [InternalBufferCapacity(0)]
    public struct MicroDebrisSpawn : IBufferElementData
    {
        public const int MaxCount = 65536;
        public float3 Position;
        public float Size;
        public float3 Velocity;
        public uint Color;
        public float BirthTime;
        public float Lifetime;
        public float2 Spin;
    }

    /// <summary>Включается после карвинга; сбрасывается после BFS/Flood-Fill/Stress.</summary>
    public struct VoxelIntegrityDirty : IComponentData, IEnableableComponent { }

    /// <summary>Остаточный импульс последнего разрушения для отделившихся островов.</summary>
    public struct VoxelSplitImpulse : IComponentData
    {
        public float3 Center;
        public float Strength;
    }

    /// <summary>Нужен новый расчёт нагрузок после изменения формы или опор.</summary>
    public struct VoxelStressDirty : IComponentData, IEnableableComponent { }

    /// <summary>Входные данные последнего расчёта; экземпляр принадлежит сущности, не handle арены.</summary>
    public struct VoxelStressState : IComponentData
    {
        public ulong ShapeRevision;
        public ulong AnchorRevision;
        public int MacroOffset;
        public int3 BrickDims;
        public int3 VoxelDims;
        public float CellSize;
        public float3 Gravity;
        public BlobAssetReference<VoxelMaterialTableBlob> Palette;
        public VoxelVolumeFlags Flags;
        public bool Evaluated;
    }

    [InternalBufferCapacity(0)]
    public struct VoxelBrickStress : IBufferElementData
    {
        public int MacroSlot;
        public float Ratio;
        public float3 Displacement;
        public ushort Age;
        public bool Supported;
    }

    /// <summary>Включается при изменении геометрии; сбрасывается после сборки CompoundCollider.</summary>
    public struct VoxelColliderDirty : IComponentData, IEnableableComponent { }

    /// <summary>
    /// Cleanup-копия размещения объёма в арене: переживает уничтожение сущности, чтобы
    /// VoxelVolumeCleanupSystem вернула брики и макро-сетку в арену. Обновляется вместе с заголовком.
    /// </summary>
    public struct VoxelVolumeCleanup : ICleanupComponentData
    {
        public int MacroOffset;
        public int3 BrickDims;
    }

    // ------------------------------------------------------------------------
    // Синглтоны мира
    // ------------------------------------------------------------------------

    /// <summary>Дескриптор глобальной арены вокселей мира (владелец — VoxelArenaLifecycleSystem).</summary>
    public struct VoxelArenaSingleton : IComponentData
    {
        public VoxelArena Arena;
    }

    /// <summary>Таблица 256 материалов мира (владелец — VoxelArenaLifecycleSystem).</summary>
    public struct VoxelMaterialTable : IComponentData
    {
        public BlobAssetReference<VoxelMaterialTableBlob> Table;
    }
}
