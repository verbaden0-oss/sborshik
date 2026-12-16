using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Rendering;

namespace VoxelTear.VoxImport
{
    public struct VoxSpawnedVolume : ICleanupBufferElementData
    {
        public Entity Volume;
    }

    /// <summary>
    /// Spawns the baked rest pose once per loading owner. The imported OVVs are independent rigid bodies.
    /// The cleanup buffer records original instances; the inherited source tag also covers detached fragments.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.Default)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(VoxelArenaLifecycleSystem))]
    [UpdateBefore(typeof(VoxelVolumeCleanupSystem))]
    public partial class VoxRuntimeSpawnSystem : SystemBase
    {
        const int MaxLogicalCells = 32 * 1024 * 1024;
        const float AutoAnchorY = 0.15f;

        // The build gate creates an isolated world and needs geometry/colliders but no renderer or GPU.
        public bool AddRenderData { get; set; } = true;

        EntityQuery m_Pending;
        EntityQuery m_Unloaded;
        EntityQuery m_OwnedVolumes;
        EntityQuery m_PaletteQuery;

        VoxelMaterialDef[] m_Definitions;
        bool[] m_Reserved;
        BlobAssetReference<VoxelMaterialTableBlob> m_ExpectedTable;
        // At most 248 generations in one world: each consumes a previously free material index.
        // Keeping all ours until shutdown guarantees stable identity for readers and for GPU invalidation.
        // The original table is not ours and is never added to this list.
        readonly List<BlobAssetReference<VoxelMaterialTableBlob>> m_OwnedTables = new();

        protected override void OnCreate()
        {
            m_Pending = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<VoxBakedPrefab>(), ComponentType.ReadOnly<LocalTransform>() },
                None = new[] { ComponentType.ReadOnly<VoxSpawnedVolume>() },
            });
            m_Unloaded = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<VoxSpawnedVolume>() },
                None = new[] { ComponentType.ReadOnly<VoxBakedPrefab>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            m_OwnedVolumes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<VoxelSourceOwner>(), ComponentType.ReadOnly<VoxelVolumeHeader>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            m_PaletteQuery = GetEntityQuery(ComponentType.ReadWrite<VoxelMaterialTable>());
            RequireForUpdate(m_PaletteQuery);
            RequireForUpdate<VoxelArenaSingleton>();
        }

        protected override void OnDestroy()
        {
            EntityManager.CompleteAllTrackedJobs();
            foreach (var table in m_OwnedTables)
                if (table.IsCreated)
                    table.Dispose();
            m_OwnedTables.Clear();
        }

        protected override void OnUpdate()
        {
            if (m_Pending.IsEmpty && m_Unloaded.IsEmpty)
                return;

            var em = EntityManager;
            em.CompleteAllTrackedJobs(); // VoxelArena bypasses ECS safety tracking.
            using var removed = m_Unloaded.ToEntityArray(Allocator.Temp);
            if (removed.Length != 0)
                Unload(removed);

            using var pending = m_Pending.ToEntityArray(Allocator.Temp);
            if (pending.Length == 0)
                return;

            var locals = GetComponentLookup<LocalTransform>(true);
            var parents = GetComponentLookup<Parent>(true);
            var scales = GetComponentLookup<PostTransformMatrix>(true);
            var arena = VoxelVolumeFactory.GetArena(em);
            foreach (Entity owner in pending)
            {
                var baked = em.GetComponentData<VoxBakedPrefab>(owner);
                // Refresh lookups after the preceding owner's structural changes.
                locals.Update(this);
                parents.Update(this);
                scales.Update(this);
                TransformHelpers.ComputeWorldTransformMatrix(owner, out var matrix, ref locals, ref parents, ref scales);
                em.AddBuffer<VoxSpawnedVolume>(owner); // Mark handled, including diagnostics; no per-frame retry spam.
                if (!TrySpawn(owner, baked, matrix, arena, out string error))
                    Debug.LogError($"[VoxelTear] VOX '{baked.Label}': {error}");
            }
        }

        void Unload(NativeArray<Entity> owners)
        {
            // Scan live volumes just once per unload batch. No ever-growing list of destroyed fragments.
            var em = EntityManager;
            using var removed = new NativeHashSet<Entity>(owners.Length, Allocator.Temp);
            foreach (var owner in owners)
                removed.Add(owner);
            using var candidates = m_OwnedVolumes.ToEntityArray(Allocator.Temp);
            using var children = new NativeList<Entity>(Allocator.Temp);
            foreach (var child in candidates)
                if (removed.Contains(em.GetComponentData<VoxelSourceOwner>(child).Owner))
                    children.Add(child);
            if (!children.IsEmpty)
                em.DestroyEntity(children.AsArray());
            em.RemoveComponent<VoxSpawnedVolume>(owners);
        }

        bool TrySpawn(Entity owner, VoxBakedPrefab baked, float4x4 matrix, VoxelArena arena, out string error)
        {
            if (!baked.Blob.IsCreated)
            {
                error = "missing baked voxel data";
                return false;
            }

            ref var blob = ref baked.Blob.Value;
            if (blob.Instances.Length == 0)
            {
                error = "";
                return true;
            }

            if (!TryRigidPose(matrix, out float3 position, out quaternion rotation, out float scale) ||
                !math.isfinite(baked.VoxelSize * scale) || baked.VoxelSize * scale < 0.001f)
            {
                error = "authoring requires positive uniform world scale and voxel size of at least 0.001 m";
                return false;
            }

            if (baked.CanonicalMaterial >= VoxelMaterialIds.BaseCount ||
                (baked.StaticTerrain && (baked.DefaultAnchor != VoxAnchorMode.Anchored || baked.AllowSplitting || baked.NoCollider)))
            {
                error = "conflicting authored canonical material or terrain flags";
                return false;
            }
            if (!Preflight(ref blob, baked.DefaultAnchor, arena.MacroLength, out error)) return false;
            byte[] materialIds = null;
            if (baked.CanonicalMaterial == 0 && !TryPreparePalette(ref blob.Materials, out materialIds, out error)) return false;

            var em = EntityManager;
            float size = baked.VoxelSize * scale;
            for (int i = 0; i < blob.Instances.Length; i++)
            {
                var part = blob.Instances[i];
                var model = blob.Models[part.Model];
                float3 gridOrigin = (float3)part.GridOrigin * size;
                float3 partPosition = position + math.rotate(rotation, (float3)part.Translation * size);
                quaternion partRotation = math.mul(rotation, part.Rotation);
                var flags = baked.AllowSplitting ? VoxelVolumeFlags.AllowSplitting : VoxelVolumeFlags.None;
                if (baked.NoCollider) flags |= VoxelVolumeFlags.NoCollider;
                if (baked.PreciseCollider) flags |= VoxelVolumeFlags.PreciseCollider;
                if (baked.StaticTerrain) flags |= VoxelVolumeFlags.IsStaticTerrain;
                VoxAnchorMode mode = part.Anchor == VoxAnchorMode.Automatic ? baked.DefaultAnchor : part.Anchor;
                if (mode == VoxAnchorMode.Anchored || (mode == VoxAnchorMode.Automatic &&
                        ShouldAnchor(part, model, size, gridOrigin, partPosition, partRotation)))
                    flags |= VoxelVolumeFlags.IsAnchored;

                // Both structural solvers use local y=0 as the fixed support plane. Remove only
                // empty rows below an anchored model and compensate in its grid origin. Never
                // rebase after damage: removing the last support must leave the object unsupported.
                int bottom = (flags & VoxelVolumeFlags.IsAnchored) != 0 ? model.OccupiedMin.y : 0;
                int3 dims = model.Size;
                dims.y -= bottom;
                gridOrigin.y += bottom * size;
                Entity volume = VoxelVolumeFactory.CreateVolume(em, dims, size, flags, partPosition, partRotation, gridOrigin);
                em.AddComponentData(volume, new VoxelSourceOwner { Owner = owner });
                em.GetBuffer<VoxSpawnedVolume>(owner).Add(new VoxSpawnedVolume { Volume = volume });

                var writer = VoxelVolumeFactory.BeginWrite(em, volume);
                int end = model.CellStart + model.CellCount;
                for (int v = model.CellStart; v < end; v++)
                {
                    var cell = blob.Cells[v];
                    var c = cell.Position;
                    int x = part.MirrorX ? model.Size.x - 1 - c.x : c.x;
                    byte material = baked.CanonicalMaterial != 0 ? baked.CanonicalMaterial :
                        materialIds[VoxBakeData.MaterialIndex(part.MaterialPreset, cell.PaletteIndex)];
                    writer.Set(new int3(x, c.y - bottom, c.z), material);
                }
                writer.End();
                if (AddRenderData) VoxelRenderResources.AddRenderComponents(em, volume);
            }
            error = "";
            return true;
        }

        bool TryPreparePalette(ref BlobArray<VoxMaterialRecipe> recipes, out byte[] map, out string error)
        {
            var table = m_PaletteQuery.GetSingleton<VoxelMaterialTable>().Table;
            if (m_Definitions == null)
            {
                if (!table.IsCreated || table.Value.Materials.Length != VoxelMaterialPalette.Count)
                {
                    map = null;
                    error = "world material table is missing or invalid";
                    return false;
                }

                m_ExpectedTable = table;
                m_Definitions = table.Value.Materials.ToArray();
                m_Reserved = VoxPalettePlan.GetInitiallyReserved(m_Definitions);
            }
            else if (!table.Equals(m_ExpectedTable))
            {
                map = null;
                error = "world material table changed outside the importer; replacing assigned indices could corrupt existing volumes";
                return false;
            }

            if (!VoxPalettePlan.TryCreate(m_Definitions, m_Reserved, recipes.ToArray(), out var plan, out error))
            {
                map = null;
                return false;
            }

            if (plan.Changed)
            {
                var next = VoxelMaterialPalette.CreateBlob(plan.Definitions, Allocator.Persistent);
                m_OwnedTables.Add(next);
                EntityManager.SetComponentData(m_PaletteQuery.GetSingletonEntity(), new VoxelMaterialTable { Table = next });
                m_ExpectedTable = next;
                m_Definitions = plan.Definitions;
                m_Reserved = plan.Reserved;
            }
            map = plan.MaterialIds;
            return true;
        }

        static bool Preflight(ref VoxBakedVolumeBlob blob, VoxAnchorMode defaultAnchor, int macroLength, out string error)
        {
            long logical = 0, macro = macroLength;
            for (int i = 0; i < blob.Instances.Length; i++)
            {
                var part = blob.Instances[i];
                var model = blob.Models[part.Model];
                logical += (long)model.Size.x * model.Size.y * model.Size.z;
                int3 brick = (model.Size + 7) >> 3;
                macro += (long)brick.x * brick.y * brick.z;
                VoxAnchorMode mode = part.Anchor == VoxAnchorMode.Automatic ? defaultAnchor : part.Anchor;
                if (part.MaterialPreset == VoxelMaterialIds.BedrockAnchor && mode == VoxAnchorMode.Dynamic)
                {
                    error = "a bedrock preset cannot be assigned to a dynamic OVV";
                    return false;
                }
            }

            if (logical > MaxLogicalCells || macro > OvvGridMetaShaderProp.MaxMacroOffset)
            {
                error = "model bounds exceed the logical grid or world arena budget; split the imported prefab";
                return false;
            }

            error = "";
            return true;
        }

        static bool ShouldAnchor(VoxBakedInstance part, VoxBakedModel model, float size, float3 origin,
            float3 position, quaternion rotation)
        {
            int3 min = model.OccupiedMin, max = model.OccupiedMaxExclusive;
            if (part.MirrorX)
                (min.x, max.x) = (model.Size.x - max.x, model.Size.x - min.x);
            float3 up = math.rotate(math.inverse(rotation), math.up());
            float3 center = origin + (float3)(min + max) * (size * 0.5f);
            float3 half = (float3)(max - min) * (size * 0.5f);
            return position.y + math.dot(up, center) - math.dot(math.abs(up), half) <= AutoAnchorY;
        }

        public static bool TryRigidPose(float4x4 matrix, out float3 position, out quaternion rotation, out float scale)
        {
            position = matrix.c3.xyz;
            rotation = quaternion.identity;
            float3 x = matrix.c0.xyz, y = matrix.c1.xyz, z = matrix.c2.xyz;
            scale = math.length(x);
            if (!math.all(math.isfinite(position)) || !math.isfinite(scale) || scale < 0.0001f)
                return false;

            var basis = new float3x3(x / scale, y / scale, z / scale);
            if (!math.all(math.isfinite(basis.c1)) || !math.all(math.isfinite(basis.c2)) ||
                math.abs(math.lengthsq(basis.c1) - 1f) > 0.001f || math.abs(math.lengthsq(basis.c2) - 1f) > 0.001f ||
                math.abs(math.dot(basis.c0, basis.c1)) > 0.001f || math.abs(math.dot(basis.c0, basis.c2)) > 0.001f ||
                math.abs(math.dot(basis.c1, basis.c2)) > 0.001f || math.determinant(basis) < 0.999f)
                return false;
            rotation = math.normalize(new quaternion(basis));
            return true;
        }
    }
}
