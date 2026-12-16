using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Rendering
{
    /// <summary>Handle назначения. Нагрузку передаёт отдельный канал ScatterStress.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BrickUploadHeader
    {
        public uint DstBrickIndex;
    }

    /// <summary>Запись палитры для GPU (16 байт, совпадает с HLSL GpuMaterial).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GpuMaterialEntry
    {
        public uint AlbedoRGBA;   // r | g << 8 | b << 16 | a << 24
        public uint SurfaceBits;  // roughness | metallic << 8 | emissive << 16 | flags << 24
        public uint FractureMode;
        public uint Pad;

        public static GpuMaterialEntry From(in VoxelMaterialDef def) => new GpuMaterialEntry
        {
            AlbedoRGBA = def.Albedo.r | ((uint)def.Albedo.g << 8) | ((uint)def.Albedo.b << 16) | ((uint)def.Albedo.a << 24),
            SurfaceBits = def.Roughness | ((uint)def.Metallic << 8) | ((uint)def.Emissive << 16) | ((uint)def.Flags << 24),
            FractureMode = (uint)def.FractureMode,
        };
    }

    /// <summary>
    /// Глобальные GPU-пулы вокселей (Docs/02, §2) и точечная загрузка через ScatterDirtyBricks.compute.
    /// Индексы в пулах совпадают с CPU: слот макро-сетки = индекс MacroBrickIndices, брик = brickHandle.
    /// </summary>
    public sealed class VoxelGpuPoolManager : IDisposable
    {
        public const int OccupancyWordsPerBrick = 8;   // ulong (= uint2 на GPU)
        public const int MaterialWordsPerBrick = 128;  // uint
        public const int DamageWordsPerBrick = 64; // восемь визуальных значений по 4 бита в uint
        const int MaxGroupsPerDispatch = 65535;
        const int ThreadsPerGroup = 64;

        static readonly int s_MacroGridId     = Shader.PropertyToID("_GlobalMacroGridBuffer");
        static readonly int s_OccupancyId     = Shader.PropertyToID("_GlobalBrickOccupancyBuffer");
        static readonly int s_MaterialId      = Shader.PropertyToID("_GlobalBrickMaterialBuffer");
        static readonly int s_StressId        = Shader.PropertyToID("_GlobalBrickStressBuffer");
        static readonly int s_DamageId        = Shader.PropertyToID("_GlobalBrickDamageBuffer");
        static readonly int s_StagingDmgId    = Shader.PropertyToID("_StagingDamage");
        static readonly int s_PaletteId       = Shader.PropertyToID("_GlobalPaletteBuffer");
        static readonly int s_MacroUpdatesId  = Shader.PropertyToID("_MacroUpdates");
        static readonly int s_MacroCountId    = Shader.PropertyToID("_MacroUpdateCount");
        static readonly int s_HeadersId       = Shader.PropertyToID("_BrickHeaders");
        static readonly int s_StagingOccId    = Shader.PropertyToID("_StagingOccupancy");
        static readonly int s_StagingMatId    = Shader.PropertyToID("_StagingMaterials");
        static readonly int s_BrickCountId    = Shader.PropertyToID("_BrickUploadCount");
        static readonly int s_BrickBaseId     = Shader.PropertyToID("_BrickUploadBase");

        static readonly int s_StressUpdatesId = Shader.PropertyToID("_StressUpdates");
        static readonly int s_StressCountId = Shader.PropertyToID("_StressUpdateCount");
        static readonly int s_StressBaseId = Shader.PropertyToID("_StressUpdateBase");

        readonly ComputeShader m_Compute;
        readonly int m_MacroKernel;
        readonly int m_BrickKernel;
        readonly int m_StressKernel;

        GraphicsBuffer m_MacroGrid, m_Occupancy, m_Materials, m_Stress, m_Palette;
        GraphicsBuffer m_MacroUpdates, m_Headers, m_StagingOcc, m_StagingMat;
        GraphicsBuffer m_Damage, m_StagingDmg, m_StressUpdates;

        public int MacroCapacity { get; private set; }
        public int BrickCapacity { get; private set; }
        public int UploadedBricksLastFrame { get; private set; }
        public int UploadedMacroSlotsLastFrame { get; private set; }
        public int UploadedStressEntriesLastFrame { get; private set; }
        public long TotalUploadedStressEntries { get; private set; }
        public long TotalUploadedBricks { get; private set; }
        public bool PaletteUploaded { get; private set; }

        public long PoolBytes =>
            (long)MacroCapacity * 4 +
            (long)BrickCapacity * (OccupancyWordsPerBrick * 8 + MaterialWordsPerBrick * 4 + DamageWordsPerBrick * 4 + 4) +
            VoxelMaterialPalette.Count * 16;

        public VoxelGpuPoolManager(ComputeShader scatterCompute, int initialMacroSlots, int initialBricks)
        {
            m_Compute = scatterCompute ? scatterCompute : throw new ArgumentNullException(nameof(scatterCompute));
            m_MacroKernel = m_Compute.FindKernel("ScatterMacroSlots");
            m_BrickKernel = m_Compute.FindKernel("ScatterBricks");
            m_StressKernel = m_Compute.FindKernel("ScatterStress");

            m_Palette = new GraphicsBuffer(GraphicsBuffer.Target.Structured, VoxelMaterialPalette.Count, 16);
            AllocatePools(math.max(initialMacroSlots, 1), math.max(initialBricks, 1));
        }

        /// <summary>
        /// Гарантирует ёмкость пулов. Возвращает true, если пулы пересозданы — тогда содержимое потеряно
        /// и вызывающий обязан заново загрузить ВСЕ объёмы.
        /// </summary>
        public bool EnsureCapacity(int macroSlots, int bricks)
        {
            if (macroSlots <= MacroCapacity && bricks <= BrickCapacity)
                return false;

            int newMacro = MacroCapacity;
            while (newMacro < macroSlots) newMacro = newMacro + (newMacro >> 1) + 1;
            int newBricks = BrickCapacity;
            while (newBricks < bricks) newBricks = newBricks + (newBricks >> 1) + 1;

            ReleasePools();
            AllocatePools(newMacro, newBricks);
            Debug.Log($"[VoxelTear] GPU voxel pools grown: {newMacro} macro slots, {newBricks} bricks ({PoolBytes / (1024f * 1024f):F1} MB)");
            return true;
        }

        internal void ResetFrameCounters()
        {
            UploadedMacroSlotsLastFrame = UploadedBricksLastFrame = 0;
        }

        public void UploadPalette(NativeArray<GpuMaterialEntry> entries)
        {
            m_Palette.SetData(entries);
            Shader.SetGlobalBuffer(s_PaletteId, m_Palette);
            PaletteUploaded = true;
        }

        /// <summary>
        /// Загружает изменённые слоты макро-сетки (x = индекс слота, y = новое значение)
        /// и брики (headers[i] + 8 ulong occupancy + 128 uint материалов на брик i).
        /// </summary>
        public void Upload(NativeArray<uint2> macroUpdates, NativeArray<BrickUploadHeader> headers,
                           NativeArray<ulong> stagingOccupancy, NativeArray<uint> stagingMaterials,
                           NativeArray<uint> stagingDamage)
        {
            UploadedMacroSlotsLastFrame = macroUpdates.Length;
            UploadedBricksLastFrame = headers.Length;
            TotalUploadedBricks += headers.Length;

            if (macroUpdates.Length > 0)
            {
                EnsureStaging(ref m_MacroUpdates, macroUpdates.Length, 8);
                m_MacroUpdates.SetData(macroUpdates);
                m_Compute.SetBuffer(m_MacroKernel, s_MacroUpdatesId, m_MacroUpdates);
                m_Compute.SetBuffer(m_MacroKernel, s_MacroGridId, m_MacroGrid);
                m_Compute.SetInt(s_MacroCountId, macroUpdates.Length);

                int groups = (macroUpdates.Length + ThreadsPerGroup - 1) / ThreadsPerGroup;
                if (groups > MaxGroupsPerDispatch)
                    throw new InvalidOperationException($"Too many macro slot updates in one frame: {macroUpdates.Length}");
                m_Compute.Dispatch(m_MacroKernel, groups, 1, 1);
            }

            if (headers.Length > 0)
            {
                EnsureStaging(ref m_Headers, headers.Length, 4);
                EnsureStaging(ref m_StagingOcc, headers.Length * OccupancyWordsPerBrick, 8);
                EnsureStaging(ref m_StagingMat, headers.Length * MaterialWordsPerBrick, 4);
                EnsureStaging(ref m_StagingDmg, headers.Length * DamageWordsPerBrick, 4);
                m_StagingDmg.SetData(stagingDamage);
                m_Headers.SetData(headers);
                m_StagingOcc.SetData(stagingOccupancy);
                m_StagingMat.SetData(stagingMaterials);

                m_Compute.SetBuffer(m_BrickKernel, s_HeadersId, m_Headers);
                m_Compute.SetBuffer(m_BrickKernel, s_StagingOccId, m_StagingOcc);
                m_Compute.SetBuffer(m_BrickKernel, s_StagingMatId, m_StagingMat);
                m_Compute.SetBuffer(m_BrickKernel, s_OccupancyId, m_Occupancy);
                m_Compute.SetBuffer(m_BrickKernel, s_MaterialId, m_Materials);
                m_Compute.SetBuffer(m_BrickKernel, s_DamageId, m_Damage);
                m_Compute.SetBuffer(m_BrickKernel, s_StagingDmgId, m_StagingDmg);
                m_Compute.SetInt(s_BrickCountId, headers.Length);

                // 1 группа = 1 брик; лимит групп на dispatch обходим пачками
                for (int start = 0; start < headers.Length; start += MaxGroupsPerDispatch)
                {
                    int count = math.min(MaxGroupsPerDispatch, headers.Length - start);
                    m_Compute.SetInt(s_BrickBaseId, start);
                    m_Compute.Dispatch(m_BrickKernel, count, 1, 1);
                }
            }
        }

        internal void UploadStress(NativeArray<uint2> updates)
        {
            UploadedStressEntriesLastFrame = updates.Length;
            TotalUploadedStressEntries += updates.Length;
            if (updates.Length == 0) return;
            EnsureStaging(ref m_StressUpdates, updates.Length, 8);
            m_StressUpdates.SetData(updates);
            m_Compute.SetBuffer(m_StressKernel, s_StressUpdatesId, m_StressUpdates);
            m_Compute.SetBuffer(m_StressKernel, s_StressId, m_Stress);
            m_Compute.SetInt(s_StressCountId, updates.Length);
            const int cellsPerDispatch = ThreadsPerGroup * MaxGroupsPerDispatch;
            for (int offset = 0; offset < updates.Length; offset += cellsPerDispatch)
            {
                int count = math.min(cellsPerDispatch, updates.Length - offset);
                m_Compute.SetInt(s_StressBaseId, offset);
                m_Compute.Dispatch(m_StressKernel, (count + ThreadsPerGroup - 1) / ThreadsPerGroup, 1, 1);
            }
        }

        /// <summary>Opt-in smoke: asynchronously read the actual heat scalar used by the shader.</summary>
        public AsyncGPUReadbackRequest ReadStressForDiagnostics(uint handle)
        {
            if (handle >= (uint)BrickCapacity) throw new ArgumentOutOfRangeException(nameof(handle));
            return AsyncGPUReadback.Request(m_Stress, sizeof(float), checked((int)handle * sizeof(float)));
        }

        public void Dispose()
        {
            ReleasePools();
            m_Palette?.Release();
            m_MacroUpdates?.Release();
            m_Headers?.Release();
            m_StagingOcc?.Release();
            m_StagingMat?.Release();
            m_StagingDmg?.Release();
            m_StressUpdates?.Release();
            m_StagingDmg = m_StressUpdates = null;
            m_Palette = m_MacroUpdates = m_Headers = m_StagingOcc = m_StagingMat = null;
        }

        // ------------------------------------------------------------------

        void AllocatePools(int macroSlots, int bricks)
        {
            MacroCapacity = macroSlots;
            BrickCapacity = bricks;

            m_MacroGrid = new GraphicsBuffer(GraphicsBuffer.Target.Structured, macroSlots, 4) { name = "_GlobalMacroGridBuffer" };
            m_Occupancy = new GraphicsBuffer(GraphicsBuffer.Target.Structured, bricks * OccupancyWordsPerBrick, 8) { name = "_GlobalBrickOccupancyBuffer" };
            m_Materials = new GraphicsBuffer(GraphicsBuffer.Target.Structured, bricks * MaterialWordsPerBrick, 4) { name = "_GlobalBrickMaterialBuffer" };
            m_Stress    = new GraphicsBuffer(GraphicsBuffer.Target.Structured, bricks, 4) { name = "_GlobalBrickStressBuffer" };
            m_Damage    = new GraphicsBuffer(GraphicsBuffer.Target.Structured, bricks * DamageWordsPerBrick, 4) { name = "_GlobalBrickDamageBuffer" };

            // A new GPU slot has no reading, not a computed zero load.
            using (var empty = new NativeArray<uint>(macroSlots, Allocator.Temp, NativeArrayOptions.UninitializedMemory))
            {
                var e = empty;
                for (int i = 0; i < e.Length; i++) e[i] = VoxelArena.EmptyHandle;
                m_MacroGrid.SetData(e);
            }
            using (var values = new NativeArray<float>(bricks, Allocator.Temp, NativeArrayOptions.UninitializedMemory))
            {
                var data = values;
                for (int i = 0; i < data.Length; i++) data[i] = VoxelStressReadout.NoHeat;
                m_Stress.SetData(data);
            }

            Shader.SetGlobalBuffer(s_MacroGridId, m_MacroGrid);
            Shader.SetGlobalBuffer(s_OccupancyId, m_Occupancy);
            Shader.SetGlobalBuffer(s_MaterialId, m_Materials);
            Shader.SetGlobalBuffer(s_StressId, m_Stress);
            Shader.SetGlobalBuffer(s_DamageId, m_Damage);
        }

        void ReleasePools()
        {
            m_MacroGrid?.Release();
            m_Occupancy?.Release();
            m_Materials?.Release();
            m_Stress?.Release();
            m_Damage?.Release();
            m_Damage = null;
            m_MacroGrid = m_Occupancy = m_Materials = m_Stress = null;
        }

        static void EnsureStaging(ref GraphicsBuffer buffer, int count, int stride)
        {
            if (buffer != null && buffer.count >= count)
                return;
            int capacity = buffer != null ? buffer.count : 256;
            while (capacity < count) capacity = capacity + (capacity >> 1) + 1;
            buffer?.Release();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, stride) { name = "VoxelUploadStaging" };
        }
    }
}
