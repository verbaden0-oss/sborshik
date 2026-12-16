using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Debug = UnityEngine.Debug;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using UnityEditor.Build;
using UnityEngine;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Gameplay;
using VoxelTear.Physics;
using VoxelTear.Sandbox;
using VoxelTear.VoxImport;

namespace VoxelTear.Editor
{
    public static partial class WorkshopValidation
    {
        [UnityEditor.MenuItem("VoxelTear/Validate Authored Rooms (X01/X06)")]
        public static void CheckAuthoredRooms()
        {
            WorkshopRoomCatalog catalog;
            try { catalog = WorkshopRoomCatalog.Load(); }
            catch (InvalidDataException ex) { throw new BuildFailedException(ex.Message); }
            if (catalog.Levels.Count < 2)
                throw Fail("Reference", WorkshopRoomCatalog.ResourceRoot, "Levels", "Для поставки нужны две описанные данными игровые комнаты.");
            CheckAuthoredRooms(catalog);
        }

        // CLI: test a data-only draft beside the shipping levels without placing it in Assets or changing the Player.
        public static void CheckRoomDraft()
        {
            var watch = Stopwatch.StartNew();
            var args = Environment.GetCommandLineArgs();
            int token = Array.IndexOf(args, "-roomDraftToken");
            if (token < 0 || token + 1 >= args.Length || !Guid.TryParseExact(args[token + 1], "N", out var key) || key == Guid.Empty)
                throw Fail("Reference", "Logs/RoomDraft", "CLI", "Укажите -roomDraftToken с GUID без дефисов.");
            var project = Path.GetDirectoryName(Application.dataPath);
            var logs = new DirectoryInfo(Path.Combine(project, "Logs"));
            var draft = new DirectoryInfo(Path.Combine(logs.FullName, "RoomDraft-" + key.ToString("N")));
            var file = new FileInfo(Path.Combine(draft.FullName, "Room.json"));
            if (!logs.Exists || !draft.Exists || !file.Exists ||
                ((logs.Attributes | draft.Attributes | file.Attributes) & FileAttributes.ReparsePoint) != 0 || file.Length > 128 * 1024)
                throw Fail("Reference", "Logs/RoomDraft-" + key.ToString("N"), "Room.json",
                    "Нужен отдельный обычный JSON-файл проекта до 128 КиБ, без ссылок на другие каталоги.");

            const string root = WorkshopRoomCatalog.ResourceRoot;
            var modules = Resources.Load<TextAsset>(root + "/Modules");
            if (modules == null) throw Fail("Reference", root, "Modules", "Восстановите библиотеку импортированных модулей.");
            var levels = new List<string>();
            foreach (var current in Resources.LoadAll<TextAsset>(root + "/Levels")) levels.Add(current.text);
            levels.Add(File.ReadAllText(file.FullName));
            try
            {
                CheckAuthoredRooms(WorkshopRoomCatalog.Parse(modules.text, levels,
                    source => Resources.Load<GameObject>(root + "/Modules/" + source)));
            }
            catch (InvalidDataException ex) { throw new BuildFailedException(ex.Message); }
            Debug.Log($"[X08.DraftOK] key={key:N}; layouts={levels.Count}; gate_ms={watch.ElapsedMilliseconds}; no assets written.");
        }

        // Injected assets use the same gate: build the importer data and actual DOTS colliders, not AABB stand-ins.
        public static void CheckAuthoredRooms(WorkshopRoomCatalog catalog)
        {
            const string context = WorkshopRoomCatalog.ResourceRoot;
            int rayLimit = TraceBrickLimit(context);
            using var capsule = FpsPlayerController.CreatePlayerCollider();

            foreach (var level in catalog.Levels)
            {
                string path = context + " / " + level.id;
                using var world = new World("X01 dry bake " + level.id);
                world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
                var em = world.EntityManager;
                var colliderBuilder = world.GetOrCreateSystem<VoxelColliderBuildSystem>();
                var importer = world.GetOrCreateSystemManaged<VoxRuntimeSpawnSystem>();
                importer.AddRenderData = false;
                using var paletteQuery = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
                var palette = paletteQuery.GetSingleton<VoxelMaterialTable>().Table;

                // The stock range stays loaded when the lab opens in the Player. Measure the combined native cost.
                var free = new List<Entity>();
                foreach (var v in WorkshopContent.Free.Volumes)
                    if (!v.Prototype) free.Add(WorkshopVolumeBuilder.Spawn(em, v));
                using var room = new AuthoredWorkshopRun(world, catalog, level);
                importer.Update();
                if (!room.BindSpawned())
                    throw Fail("Geometry", path, level.id, room.Failure ?? "Не созданы импортер и все объёмы комнаты.");
                colliderBuilder.Update(world.Unmanaged);
                if (palette != paletteQuery.GetSingleton<VoxelMaterialTable>().Table)
                    throw Fail("Tag", path, level.id, "Лаборатория должна использовать базовую таблицу материалов без выделения новых слотов.");

                var baked = new Dictionary<string, Entity>(level.objects.Length);
                var visible = new List<Entity>(level.objects.Length);
                long cells = 0, slots = 0;
                int boxes = 0, roomSolid = 0;
                void AddBudget(Entity e)
                {
                    var h = em.GetComponentData<VoxelVolumeHeader>(e);
                    cells += (long)h.VoxelDims.x * h.VoxelDims.y * h.VoxelDims.z;
                    slots += h.MacroCapacity;
                    if (em.HasComponent<VoxelColliderOwnership>(e))
                        boxes += em.GetComponentData<VoxelColliderOwnership>(e).BoxCount;
                }

                foreach (var e in free) AddBudget(e);
                foreach (var placement in level.objects)
                {
                    Entity e = room.Volume(placement.id);
                    var m = catalog.Modules[placement.module];
                    var h = em.GetComponentData<VoxelVolumeHeader>(e);
                    if (h.ActiveVoxelCount <= 0 || (placement.id == level.goalId && h.ActiveVoxelCount <= level.goalCells))
                        throw Fail("Geometry", path, placement.id, "Нужен непустой объём с запасом клеток до цели.");
                    if (math.csum(h.BrickDims) > rayLimit)
                        throw Fail("Bounds", path, placement.id, $"Сетка реального объёма превышает {rayLimit} шагов воксельного луча.");
                    bool anchored = h.HasFlag(VoxelVolumeFlags.IsAnchored);
                    bool collider = em.HasComponent<PhysicsCollider>(e) && em.GetComponentData<PhysicsCollider>(e).IsValid;
                    if (anchored != (m.anchor == "fixed") || collider == m.Marker)
                        throw Fail("Collider", path, placement.id, "Проверьте опору и физику: только метка или метка возврата может быть без коллайдера.");
                    if (!m.Marker)
                    {
                        if (!em.HasComponent<VoxelColliderOwnership>(e))
                            throw Fail("Collider", path, placement.id, "Создайте физические части для объёма.");
                        var owned = em.GetComponentData<VoxelColliderOwnership>(e);
                        if (owned.BoxCount <= 0 || (!anchored && (!em.HasComponent<PhysicsVelocity>(e) ||
                            !math.isfinite(owned.Mass) || owned.Mass <= 0 || owned.Mass > PhysGrabberSystem.MassLimit)))
                            throw Fail("Collider", path, placement.id, "Упростите коллайдеры и проверьте массу переносимого модуля.");
                    }

                    roomSolid += h.ActiveVoxelCount;
                    baked.Add(placement.id, e);
                    visible.Add(e);
                    AddBudget(e);
                }
                if (free.Count + visible.Count > MaxAuthoredVolumes || cells > MaxLogicalCells || slots > MaxMacroSlots ||
                    slots * (64 + 512 + 512 + 4 + 4) > MaxBrickPayload || boxes > MaxColliderBoxes)
                    throw Fail("Budget", path, level.id, $"Полигон + лаборатория: {cells} ячеек, {slots} макрослотов, {boxes} физических частей. Упростите модули.");
                var arena = VoxelVolumeFactory.GetArena(em);
                CheckPlacement(em, visible, baked, new WorkshopSpawnSpec("entry", room.Start, level.floorId, level.goalId),
                    level.id, context, capsule, arena, level.entryYaw);
                CheckPlacement(em, visible, baked, new WorkshopSpawnSpec("return", room.Return, level.floorId),
                    level.id, context, capsule, arena, level.returnYaw);
                Debug.Log($"[X01.OK] {level.id}: {visible.Count} импортированных модулей, {roomSolid} заполненных клеток; " +
                    $"с полигоном {cells} ячеек, {slots} макрослотов, {boxes} частей физики; проверены вход, возврат и первая цель.");
            }
        }
    }
}
