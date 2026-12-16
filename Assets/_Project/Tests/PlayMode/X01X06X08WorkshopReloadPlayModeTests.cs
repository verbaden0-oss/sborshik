using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Physics;
using VoxelTear.Sandbox;
using VoxelTear.VoxImport;
using Screen = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Tests.PlayMode
{
    public sealed class X01X06X08WorkshopReloadPlayModeTests
    {
        const string Focus = "room.focus";
        WorkshopSession m_Game;
        EntityManager Em => m_Game.Range.Controller.Simulation.EntityManager;

        [UnityTearDown]
        public IEnumerator UnloadOnlyTheOpenedTestScene()
        {
            var active = SceneManager.GetActiveScene();
            if (active.name != "Workshop") yield break;
            SceneManager.SetActiveScene(SceneManager.CreateScene("AfterX01X06X08"));
            yield return SceneManager.UnloadSceneAsync(active);
            yield return null;
            Assert.AreEqual(1f, Time.timeScale);
        }

        [UnityTest]
        public IEnumerator SameSceneLoadsGlassThenBrickThenGlassWithoutDuplicateBodiesPaletteOrWear()
        {
            SceneManager.LoadScene("Workshop", LoadSceneMode.Single);
            yield return null;
            m_Game = UnityEngine.Object.FindFirstObjectByType<WorkshopSession>();
            Assert.IsNotNull(m_Game);
            yield return Until(() => m_Game.State == Screen.Menu, "original Workshop menu");
            var scene = m_Game.gameObject.scene;
            var sun = scene.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<Light>())
                .Single(l => l.enabled && l.type == LightType.Directional);
            var tint = sun.color;
            float intensity = sun.intensity;
            var audio = m_Game.GetComponent<WorkshopAudio>();
            Assert.IsNotNull(audio);
            float playerVolume = audio.Volume;
            var em = Em;
            var rangeSample = m_Game.Range.Sample;
            var baseVolumes = Count<VoxelVolumeHeader>(em);
            var baseOwners = Count<VoxBakedPrefab>(em);
            var baseOwnership = Count<VoxSpawnedVolume>(em);
            var baseColliders = Count<VoxelColliderOwnership>(em);
            var arena = VoxelVolumeFactory.GetArena(em);
            int initialBricks = arena.LiveBrickCount, initialDamage = arena.LiveDamageCount;
            using var table = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var originalPalette = table.GetSingleton<VoxelMaterialTable>().Table;

            yield return Enter("lab.glass");
            AssertRoomMood(sun, audio, playerVolume);
            var first = m_Game.Authored.Volume(Focus);
            var firstOwner = m_Game.Authored.Owner(Focus);
            var firstSet = OwnedVolumes(firstOwner, first);
            AssertWholeRoomIsLoadedOnce(em, scene, rangeSample, baseVolumes, baseOwners);
            AssertVolumeMaterial(first, VoxelMaterialIds.Glass);
            var startingCount = em.GetComponentData<VoxelVolumeHeader>(first).ActiveVoxelCount;
            byte[] shape = ReadCells(first);
            var originalPosition = em.GetComponentData<LocalTransform>(first).Position;
            Assert.IsFalse(m_Game.Authored.Completed);
            Assert.AreEqual(0, m_Game.Authored.Removed);

            // Let the real import and scheduler run extra frames: the owner cannot spawn another copy.
            yield return null;
            yield return null;
            Assert.AreEqual(first, m_Game.Authored.Volume(Focus));
            Assert.AreEqual(firstOwner, m_Game.Authored.Owner(Focus));
            CollectionAssert.AreEquivalent(firstSet, OwnedVolumes(firstOwner, first));
            Assert.AreEqual(originalPalette, table.GetSingleton<VoxelMaterialTable>().Table);

            DamageOneAuthenticCell(first);
            yield return Until(() => m_Game.Authored.Removed > 0, "real voxel removal advances this room, not a shared flag");
            Assert.IsTrue(!em.HasComponent<VoxelVolumeHeader>(first) ||
                em.GetComponentData<VoxelVolumeHeader>(first).ActiveVoxelCount < startingCount);
            var crateOwner = m_Game.Authored.Owner("room.crate");
            var crate = m_Game.Authored.Volume("room.crate");
            CutCrateAcrossCellLayer(crate);
            yield return Until(() => FindOwnedBodies(crateOwner).Count >= 2, "real split creates descendants with inherited source ownership");
            var oldCrateBodies = FindOwnedBodies(crateOwner);
            SeedResidualWearAndStress(m_Game.Authored.Volume("room.frame"));
            Assert.Greater(arena.LiveDamageCount, initialDamage, "The test must introduce measurable residue");

            Assert.IsTrue(m_Game.LeaveAuthoredWorkshop());
            yield return Released(firstOwner, first, baseVolumes, baseOwners, baseOwnership, baseColliders, initialBricks, initialDamage);
            Assert.AreEqual(originalPalette, table.GetSingleton<VoxelMaterialTable>().Table);
            Assert.IsTrue(em.HasComponent<VoxelVolumeHeader>(rangeSample), "Unloading the authored room must not remove the ordinary Workshop");
            Assert.IsFalse(em.Exists(crateOwner), "The split crate's baked owner is gone");
            foreach (var body in oldCrateBodies)
                Assert.IsFalse(em.HasComponent<VoxelVolumeHeader>(body), "Detached descendants cannot remain visible or collidable");
            AssertRestoredMood(sun, audio, tint, intensity, playerVolume);

            yield return Enter("lab.brick");
            AssertRoomMood(sun, audio, playerVolume);
            var safe = m_Game.Authored.Return;
            var controller = m_Game.Range.Controller;
            controller.Recenter(WorkshopRoomCatalog.Origin + new float3(13, 1.05f, 0));
            yield return Until(() => math.distance(em.GetComponentData<LocalTransform>(controller.Player).Position.xz,
                safe.xz) < .08f, "authored return point used after leaving room bounds");
            var second = m_Game.Authored.Volume(Focus);
            var secondOwner = m_Game.Authored.Owner(Focus);
            OwnedVolumes(secondOwner, second);
            AssertWholeRoomIsLoadedOnce(em, scene, rangeSample, baseVolumes, baseOwners);
            AssertVolumeMaterial(second, VoxelMaterialIds.Brick);
            Assert.AreNotEqual(first, second);
            Assert.AreEqual(0, m_Game.Authored.Removed);
            Assert.IsFalse(m_Game.Authored.Completed);
            Assert.AreEqual(originalPalette, table.GetSingleton<VoxelMaterialTable>().Table);

            Assert.IsTrue(m_Game.LeaveAuthoredWorkshop());
            yield return Released(secondOwner, second, baseVolumes, baseOwners, baseOwnership, baseColliders, initialBricks, initialDamage);
            AssertRestoredMood(sun, audio, tint, intensity, playerVolume);

            yield return Enter("lab.glass");
            var again = m_Game.Authored.Volume(Focus);
            var againOwner = m_Game.Authored.Owner(Focus);
            OwnedVolumes(againOwner, again);
            AssertWholeRoomIsLoadedOnce(em, scene, rangeSample, baseVolumes, baseOwners);
            Assert.AreNotEqual(firstOwner, againOwner);
            Assert.AreNotEqual(first, again);
            Assert.AreEqual(startingCount, em.GetComponentData<VoxelVolumeHeader>(again).ActiveVoxelCount);
            Assert.AreEqual(originalPosition, em.GetComponentData<LocalTransform>(again).Position);
            CollectionAssert.AreEqual(shape, ReadCells(again), "The authored shape and material IDs are restored exactly");
            Assert.AreEqual(0, m_Game.Authored.Removed);
            Assert.IsFalse(m_Game.Authored.Completed);
            Assert.AreEqual(initialDamage, arena.LiveDamageCount);
            foreach (var record in em.GetBuffer<VoxelBrickStress>(m_Game.Authored.Volume("room.frame"), true))
                Assert.AreNotEqual(333f, record.Ratio, "Old stress state cannot appear in the replacement room");
            Assert.AreEqual(originalPalette, table.GetSingleton<VoxelMaterialTable>().Table);

            Assert.IsTrue(m_Game.LeaveAuthoredWorkshop());
            yield return Released(againOwner, again, baseVolumes, baseOwners, baseOwnership, baseColliders, initialBricks, initialDamage);
            AssertRestoredMood(sun, audio, tint, intensity, playerVolume);
            LogAssert.NoUnexpectedReceived();
        }

        IEnumerator Enter(string id)
        {
            Assert.IsTrue(m_Game.OpenAuthoredWorkshop(id), "Load the data-driven room through the actual controller");
            yield return Until(() => m_Game.State == Screen.AuthoredPlaying && m_Game.Authored != null &&
                m_Game.Authored.Ready, "authored room ready");
            Assert.AreEqual(id, m_Game.Authored.Level.id);
        }

        IEnumerator Released(Entity oldOwner, Entity oldVolume, int volumes, int owners, int ownership, int colliders, int bricks, int damage)
        {
            yield return Until(() => m_Game.State == Screen.AuthoredMenu && m_Game.Authored == null &&
                !Em.Exists(oldOwner) && !Em.HasComponent<VoxelVolumeHeader>(oldVolume), "room transfer reaches menu and original is gone");
            yield return Until(() =>
            {
                var arena = VoxelVolumeFactory.GetArena(Em);
                return Count<VoxelVolumeHeader>(Em) == volumes && Count<VoxBakedPrefab>(Em) == owners &&
                    Count<VoxSpawnedVolume>(Em) == ownership && Count<VoxelColliderOwnership>(Em) == colliders &&
                    arena.LiveBrickCount == bricks && arena.LiveDamageCount == damage;
            }, "unload removes descendants, clears imported owners and returns live brick/damage allocations");
            using var links = Em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<VoxelSourceOwner>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            using var values = links.ToComponentDataArray<VoxelSourceOwner>(Allocator.Temp);
            foreach (var link in values)
                Assert.AreNotEqual(oldOwner, link.Owner);
        }

        HashSet<Entity> OwnedVolumes(Entity owner, Entity original)
        {
            Assert.AreNotEqual(Entity.Null, owner);
            Assert.AreNotEqual(Entity.Null, original);
            Assert.IsTrue(Em.HasComponent<VoxBakedPrefab>(owner));
            var spawned = Em.GetBuffer<VoxSpawnedVolume>(owner, true);
            Assert.AreEqual(1, spawned.Length, "The imported focus has one authored body");
            Assert.AreEqual(original, spawned[0].Volume);
            Assert.AreEqual(owner, Em.GetComponentData<VoxelSourceOwner>(original).Owner);
            var results = FindOwnedBodies(owner);
            CollectionAssert.AreEquivalent(new[] { original }, results);
            return results;
        }

        HashSet<Entity> FindOwnedBodies(Entity owner)
        {
            using var linked = Em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<VoxelSourceOwner>(), ComponentType.ReadOnly<VoxelVolumeHeader>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            using var bodies = linked.ToEntityArray(Allocator.Temp);
            var results = new HashSet<Entity>();
            foreach (var body in bodies)
                if (Em.GetComponentData<VoxelSourceOwner>(body).Owner == owner) results.Add(body);
            return results;
        }

        void AssertWholeRoomIsLoadedOnce(EntityManager em, Scene scene, Entity neighbor, int baseVolumes, int baseOwners)
        {
            Assert.AreEqual(scene, m_Game.gameObject.scene, "The same Workshop scene hosts both variants");
            Assert.AreSame(m_Game, UnityEngine.Object.FindFirstObjectByType<WorkshopSession>());
            Assert.IsTrue(em.HasComponent<VoxelVolumeHeader>(neighbor));
            var objects = m_Game.Authored.Level.objects;
            var owners = new HashSet<Entity>();
            var bodies = new HashSet<Entity>();
            foreach (var item in objects)
            {
                var owner = m_Game.Authored.Owner(item.id);
                var body = m_Game.Authored.Volume(item.id);
                Assert.AreNotEqual(Entity.Null, owner);
                Assert.AreNotEqual(Entity.Null, body);
                Assert.IsTrue(owners.Add(owner), "One independent baked owner per object");
                Assert.IsTrue(bodies.Add(body), "One independent volume per object");
                Assert.AreEqual(owner, em.GetComponentData<VoxelSourceOwner>(body).Owner);
                Assert.AreEqual(m_Game.Authored.Level.id + "." + item.id,
                    em.GetComponentData<WorkshopVolumeIdentity>(body).Id.ToString());
            }
            Assert.AreEqual(baseVolumes + objects.Length, Count<VoxelVolumeHeader>(em));
            Assert.AreEqual(baseOwners + objects.Length, Count<VoxBakedPrefab>(em));
        }

        void AssertVolumeMaterial(Entity voxel, byte wanted)
        {
            var samples = ReadCells(voxel);
            int filled = 0;
            foreach (byte material in samples)
                if (material != VoxelMaterialIds.Air) { Assert.AreEqual(wanted, material); filled++; }
            Assert.Greater(filled, 0, "Real nonempty imported geometry");
        }

        byte[] ReadCells(Entity volume)
        {
            Em.CompleteAllTrackedJobs();
            var head = Em.GetComponentData<VoxelVolumeHeader>(volume);
            var arena = VoxelVolumeFactory.GetArena(Em);
            var cells = new byte[head.VoxelDims.x * head.VoxelDims.y * head.VoxelDims.z];
            int i = 0;
            for (int z = 0; z < head.VoxelDims.z; z++)
            for (int y = 0; y < head.VoxelDims.y; y++)
            for (int x = 0; x < head.VoxelDims.x; x++)
                cells[i++] = arena.GetMaterial(head.ArenaMacroOffset, head.BrickDims, new int3(x,y,z));
            return cells;
        }

        int3 FirstSolid(Entity e)
        {
            Em.CompleteAllTrackedJobs();
            var h = Em.GetComponentData<VoxelVolumeHeader>(e);
            var arena = VoxelVolumeFactory.GetArena(Em);
            for (int z = 0; z < h.VoxelDims.z; z++)
            for (int y = 0; y < h.VoxelDims.y; y++)
            for (int x = 0; x < h.VoxelDims.x; x++)
            {
                var cell = new int3(x,y,z);
                if (arena.IsSolid(h.ArenaMacroOffset, h.BrickDims, cell)) return cell;
            }
            throw new InvalidOperationException("Expected actual occupied cells in the imported target");
        }

        void DamageOneAuthenticCell(Entity target)
        {
            var cell = FirstSolid(target);
            var h = Em.GetComponentData<VoxelVolumeHeader>(target);
            var origin = Em.GetComponentData<VoxelLocalBounds>(target).GridOriginOffset;
            var pose = Em.GetComponentData<LocalTransform>(target);
            float3 position = pose.TransformPoint(origin + h.VoxelSize * ((float3)cell + .5f));
            using var stream = Em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            stream.GetSingletonBuffer<VoxelDamageCommand>().Add(
                VoxelDamageCommand.Obb(target, position, new float3(h.VoxelSize * .24f), pose.Rotation, 50000, 0));
        }

        void CutCrateAcrossCellLayer(Entity entity)
        {
            Em.CompleteAllTrackedJobs();
            var h = Em.GetComponentData<VoxelVolumeHeader>(entity);
            var origin = Em.GetComponentData<VoxelLocalBounds>(entity).GridOriginOffset;
            var pose = Em.GetComponentData<LocalTransform>(entity);
            float y = math.max(1, h.VoxelDims.y / 2 - 1) + .5f;
            var center = pose.TransformPoint(origin + h.VoxelSize * new float3(h.VoxelDims.x * .5f, y, h.VoxelDims.z * .5f));
            var half = h.VoxelSize * new float3(h.VoxelDims.x * .5f + .15f, .4f, h.VoxelDims.z * .5f + .15f);
            using var stream = Em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            stream.GetSingletonBuffer<VoxelDamageCommand>().Add(
                VoxelDamageCommand.Obb(entity, center, half, pose.Rotation, 50000, 0));
        }

        void AssertRoomMood(Light light, WorkshopAudio audio, float playerVolume)
        {
            Assert.AreEqual(m_Game.Authored.Level.lightTint, light.color);
            Assert.AreEqual(m_Game.Authored.Level.lightIntensity, light.intensity, 1e-5f);
            Assert.AreEqual(m_Game.Authored.Level.soundGain, audio.ZoneGain, 1e-5f);
            Assert.AreEqual(playerVolume, audio.Volume, "The data preset does not change saved user volume");
        }

        static void AssertRestoredMood(Light light, WorkshopAudio audio, Color tint, float intensity, float playerVolume)
        {
            Assert.AreEqual(tint, light.color);
            Assert.AreEqual(intensity, light.intensity, 1e-5f);
            Assert.AreEqual(1f, audio.ZoneGain, 1e-5f);
            Assert.AreEqual(playerVolume, audio.Volume);
        }

        void SeedResidualWearAndStress(Entity target)
        {
            var cell = FirstSolid(target);
            var h = Em.GetComponentData<VoxelVolumeHeader>(target);
            var arena = VoxelVolumeFactory.GetArena(Em);
            uint brick = arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, cell >> 3);
            Assert.AreNotEqual(VoxelArena.EmptyHandle, brick);
            arena.GetOrCreateDamage((int)brick).Set(VoxelBitMath.BitIndex(cell & 7), 91);
            Em.GetBuffer<VoxelBrickStress>(target).Add(new VoxelBrickStress { MacroSlot = h.ArenaMacroOffset, Ratio = 333f });
        }

        static int Count<T>(EntityManager em) where T : unmanaged
        {
            using var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<T>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            return q.CalculateEntityCount();
        }

        static IEnumerator Until(Func<bool> condition, string step)
        {
            var deadline = Time.realtimeSinceStartupAsDouble + 35;
            while (!condition() && Time.realtimeSinceStartupAsDouble < deadline) yield return null;
            Assert.IsTrue(condition(), step);
        }
    }
}
