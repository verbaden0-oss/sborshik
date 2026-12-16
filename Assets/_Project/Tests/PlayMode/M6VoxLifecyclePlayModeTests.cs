using System.Collections;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.VoxImport;

namespace VoxelTear.Tests.PlayMode
{
    public class M6VoxLifecyclePlayModeTests
    {
        [UnityTest]
        public IEnumerator PaddedAnchorSurvivesIntegrityCheck_UnloadRemovesOnlyItsOwnDescendants()
        {
            SceneManager.LoadScene("DemolitionSandbox", LoadSceneMode.Single);
            yield return null;

            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            using var baked = VoxBakeData.Create(PaddedColumn(), Allocator.Persistent);
            var owner = Spawn(em, baked, 60f);
            var other = Spawn(em, baked, 70f);
            try
            {
                yield return null;
                yield return null;
                var original = em.GetBuffer<VoxSpawnedVolume>(owner)[0].Volume;
                var neighbor = em.GetBuffer<VoxSpawnedVolume>(other)[0].Volume;
                em.SetComponentEnabled<VoxelIntegrityDirty>(original, true);
                yield return null;
                yield return null;
                Assert.IsFalse(em.IsComponentEnabled<VoxelIntegrityDirty>(original));
                Assert.AreEqual(19, em.GetComponentData<VoxelVolumeHeader>(original).ActiveVoxelCount);

                // Keep the base fixed; detach 17 cells as a splittable child.
                RemoveRow(em, original, 1);
                yield return null;
                yield return null;
                Assert.AreEqual(1, em.GetComponentData<VoxelVolumeHeader>(original).ActiveVoxelCount);
                var child = FindVolume(em, owner, 17);
                Assert.AreNotEqual(Entity.Null, child);

                // Split the child again. The 10-cell island stays, the 6-cell one is new.
                RemoveRow(em, child, 6);
                yield return null;
                yield return null;
                Assert.AreEqual(10, em.GetComponentData<VoxelVolumeHeader>(child).ActiveVoxelCount);
                var grandchild = FindVolume(em, owner, 6);
                Assert.AreNotEqual(Entity.Null, grandchild);

                em.DestroyEntity(owner);
                yield return null;
                yield return null;
                Assert.IsFalse(em.Exists(owner));
                Assert.IsFalse(em.HasComponent<VoxelVolumeHeader>(original));
                Assert.IsFalse(em.HasComponent<VoxelVolumeHeader>(child));
                Assert.IsFalse(em.HasComponent<VoxelVolumeHeader>(grandchild));
                Assert.AreEqual(19, em.GetComponentData<VoxelVolumeHeader>(neighbor).ActiveVoxelCount);
            }
            finally
            {
                if (em.HasComponent<VoxBakedPrefab>(owner)) em.DestroyEntity(owner);
                if (em.HasComponent<VoxBakedPrefab>(other)) em.DestroyEntity(other);
            }
            yield return null;
            yield return null;
            Assert.IsFalse(em.Exists(other));
        }

        static Entity Spawn(EntityManager em, BlobAssetReference<VoxBakedVolumeBlob> baked, float x)
        {
            var owner = em.CreateEntity(typeof(LocalTransform), typeof(VoxBakedPrefab));
            em.SetComponentData(owner, LocalTransform.FromPosition(new float3(x, 4f, 0f)));
            em.SetComponentData(owner, new VoxBakedPrefab { Blob = baked, VoxelSize = 0.1f, AllowSplitting = true });
            return owner;
        }

        static void RemoveRow(EntityManager em, Entity volume, int row)
        {
            var writer = VoxelVolumeFactory.BeginWrite(em, volume);
            writer.Set(new int3(0, row, 0), VoxelMaterialIds.Air);
            writer.End();
            em.SetComponentEnabled<VoxelIntegrityDirty>(volume, true);
        }

        static Entity FindVolume(EntityManager em, Entity owner, int count)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelSourceOwner>(),
                ComponentType.ReadOnly<VoxelVolumeHeader>());
            using var volumes = query.ToEntityArray(Allocator.Temp);
            foreach (var volume in volumes)
                if (em.GetComponentData<VoxelSourceOwner>(volume).Owner == owner &&
                    em.GetComponentData<VoxelVolumeHeader>(volume).ActiveVoxelCount == count)
                    return volume;
            return Entity.Null;
        }

        static VoxAssetData PaddedColumn()
        {
            var cells = new VoxCell[19];
            for (int i = 0; i < cells.Length; i++) cells[i] = new VoxCell(0, i + 9, 0, 1);
            var size = new Vector3Int(1, 28, 1);
            var model = new VoxModel
            {
                Size = size, OccupiedMin = new Vector3Int(0, 9, 0), OccupiedMaxExclusive = size, Cells = cells
            };
            var instance = new VoxInstance
            {
                Rotation = Quaternion.identity, Anchor = VoxAnchorMode.Anchored, MaterialPreset = VoxelMaterialIds.Concrete
            };
            var palette = new Color32[256];
            palette[1] = VoxelMaterialPalette.CreateDefaultDefinitions()[VoxelMaterialIds.Concrete].Albedo;
            var materials = new VoxSourceMaterial[256];
            materials[1] = new VoxSourceMaterial { Roughness = -1, Metallic = -1, Emissive = -1 };
            return new VoxAssetData
            {
                Models = new[] { model }, Instances = new[] { instance }, Palette = palette, Materials = materials
            };
        }
    }
}
