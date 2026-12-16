using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEditor.Build;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Gameplay;
using VoxelTear.Physics;
using VoxelTear.Sandbox;

namespace VoxelTear.Editor
{
    public static partial class WorkshopValidation
    {
        public const int MaxAuthoredVolumes = 48;
        public const int MaxLogicalCells = 4_000_000;
        public const int MaxMacroSlots = 12_288;
        public const int MaxColliderBoxes = 4_096;
        const string Traversal = "Assets/_Project/Shaders/VoxelDDATraversal.hlsl";
        const long MaxBrickPayload = 16L * 1024 * 1024;
        const float MaxStartDrop = .45f;

        public static void CheckContent(WorkshopLayout free, WorkshopLayout sign, string context) =>
            ValidateContent(free, sign, context);

        static string ValidateContent(WorkshopLayout free, WorkshopLayout sign, string context)
        {
            if (free == null || sign == null || free.Id == sign.Id)
                throw Fail("Id", context, "catalog", "Нужны два различных ID для полигона и заказа.");
            int rayLimit = TraceBrickLimit(context);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int volumes = 0;
            long cells = 0, slots = 0;

            foreach (var mode in new[] { free, sign })
            {
                string level = context + " / " + mode.Id;
                if (!StableId(mode.Id) || mode.Version <= 0 || !ids.Add(mode.Id))
                    throw Fail("Id", level, "level", "Задайте уникальный ID и положительную версию.");
                if (mode.Volumes.Count == 0 || mode.Starts.Count == 0 || mode.Goals.Count == 0)
                    throw Fail("Reference", level, "catalog", "Укажите объекты, старты и цели уровня.");
                var byId = new Dictionary<string, WorkshopVolumeSpec>(StringComparer.Ordinal);
                foreach (var v in mode.Volumes)
                {
                    Unique(ids, level, v.Id);
                    ValidateVolume(v, mode == sign, level, rayLimit);
                    byId.Add(v.Id, v);
                    volumes++;
                    cells += (long)v.Cells.x * v.Cells.y * v.Cells.z;
                    slots += Bricks(v.Cells.x) * Bricks(v.Cells.y) * Bricks(v.Cells.z);
                    // Worst raw occupied-slot payload: occupancy/material/damage/stress and macro index.
                    // An authoring ceiling, not GPU allocation size, measured VRAM or a framerate guarantee.
                    if (volumes > MaxAuthoredVolumes || cells > MaxLogicalCells || slots > MaxMacroSlots ||
                        slots > OvvGridMetaShaderProp.MaxMacroOffset || slots * (64 + 512 + 512 + 4 + 4) > MaxBrickPayload)
                        throw Fail("Budget", level, v.Id,
                            $"Полигон и заказ загружены одновременно: {volumes}/{MaxAuthoredVolumes} объектов, " +
                            $"{cells}/{MaxLogicalCells} ячеек, {slots}/{MaxMacroSlots} слотов (включая запасные детали). " +
                            "Уменьшите размеры или число объектов.");
                }

                foreach (var p in mode.Starts)
                {
                    Unique(ids, level, p.Id);
                    if (!math.all(math.isfinite(p.Position)))
                        throw Fail("Spawn", level, p.Id, "Укажите конечную точку появления внутри площадки.");
                    if (p.FloorId == null || !byId.TryGetValue(p.FloorId, out var floor) || floor.Prototype ||
                        floor.Role != WorkshopVolumeRole.Floor)
                        throw Fail("Reference", level, p.Id, $"Свяжите старт с существующим физическим полом; указано «{p.FloorId}».");
                    if (!string.IsNullOrEmpty(p.FirstTargetId) && (!byId.TryGetValue(p.FirstTargetId, out var first) || first.Prototype ||
                        (first.Role != WorkshopVolumeRole.Target && first.Role != WorkshopVolumeRole.Marker)))
                        throw Fail("Reference", level, p.Id, $"Свяжите первую цель с размещённым образцом или фиксатором; указано «{p.FirstTargetId}».");
                }

                foreach (var goal in mode.Goals)
                {
                    Unique(ids, level, goal.Id);
                    if (goal.TargetId == null || !byId.TryGetValue(goal.TargetId, out var target) ||
                        (target.Role != WorkshopVolumeRole.Target && target.Role != WorkshopVolumeRole.Marker &&
                         target.Role != WorkshopVolumeRole.Dock && target.Role != WorkshopVolumeRole.Carryable))
                        throw Fail("Reference", level, goal.Id, $"Свяжите цель с доступным игровым предметом; указано «{goal.TargetId}».");
                }
            }

            using var world = new World("X07 Workshop isolated validation");
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var em = world.EntityManager;
            var colliderBuilder = world.GetOrCreateSystem<VoxelColliderBuildSystem>();
            var baked = new Dictionary<string, Entity>(StringComparer.Ordinal);
            foreach (var mode in new[] { free, sign })
            foreach (var v in mode.Volumes)
            {
                try { baked.Add(v.Id, WorkshopVolumeBuilder.Spawn(em, v)); }
                catch (Exception ex)
                {
                    throw Fail("Geometry", context + " / " + mode.Id, v.Id,
                        "Исправьте рецепт: он не создаёт объём. " + ex.Message);
                }
            }
            colliderBuilder.Update(world.Unmanaged);
            int boxes = 0, solid = 0, probes = 0;
            foreach (var mode in new[] { free, sign })
            foreach (var v in mode.Volumes)
            {
                string level = context + " / " + mode.Id;
                Entity entity = baked[v.Id];
                var header = em.GetComponentData<VoxelVolumeHeader>(entity);
                solid += header.ActiveVoxelCount;
                if (header.ActiveVoxelCount <= 0)
                    throw Fail("Geometry", level, v.Id, "Заполните обязательный объём вокселями; создался пустой объём.");
                bool hasCollider = em.HasComponent<PhysicsCollider>(entity) &&
                    em.GetComponentData<PhysicsCollider>(entity).IsValid;
                if (v.Role == WorkshopVolumeRole.Marker)
                {
                    if (hasCollider)
                        throw Fail("Collider", level, v.Id, "Фиксатор виден лучу, но не должен иметь физического тела.");
                    continue;
                }
                if (!hasCollider || !em.HasComponent<VoxelColliderOwnership>(entity))
                    throw Fail("Collider", level, v.Id, "Проверьте воксельную геометрию, материал и флаги; не создан коллайдер.");
                var ownership = em.GetComponentData<VoxelColliderOwnership>(entity);
                if (ownership.BoxCount <= 0)
                    throw Fail("Collider", level, v.Id, "Коллайдер пуст. Проверьте слои и допустимый размер физических частей.");
                boxes += ownership.BoxCount;
                if (boxes > MaxColliderBoxes)
                    throw Fail("Budget", level, v.Id, $"Получилось {boxes}/{MaxColliderBoxes} частей коллайдеров. Упростите геометрию.");
                if (v.Role == WorkshopVolumeRole.Carryable &&
                    (!math.isfinite(ownership.Mass) || ownership.Mass <= 0 || ownership.Mass > PhysGrabberSystem.MassLimit))
                    throw Fail("Collider", level, v.Id,
                        $"Переносимый предмет весит {ownership.Mass:0.0} кг. Облегчите его до {PhysGrabberSystem.MassLimit:0} кг.");
            }

            using var capsule = FpsPlayerController.CreatePlayerCollider();
            var arena = VoxelVolumeFactory.GetArena(em);
            var visible = new List<Entity>(baked.Count);
            foreach (var mode in new[] { free, sign })
            foreach (var v in mode.Volumes)
                if (!v.Prototype) visible.Add(baked[v.Id]);
            foreach (var mode in new[] { free, sign })
            foreach (var p in mode.Starts)
            {
                CheckPlacement(em, visible, baked, p, mode.Id, context, capsule, arena);
                probes++;
            }
            return $"[X07.OK] {context}: {volumes} объектов с запасными формами, {cells} ячеек, " +
                $"{slots} макрослотов, {solid} заполненных ячеек, {boxes} частей физики; стартов {probes}, предел DDA {rayLimit}.";
        }

        static void ValidateVolume(WorkshopVolumeSpec v, bool sign, string level, int rayLimit)
        {
            if (!Enum.IsDefined(typeof(WorkshopRecipe), v.Recipe) || !Enum.IsDefined(typeof(WorkshopVolumeRole), v.Role) ||
                (sign == ((byte)v.Recipe <= (byte)WorkshopRecipe.Crate)))
                throw Fail("Tag", level, v.Id, "Выберите поддерживаемый рецепт для этого уровня.");
            if (!math.all(math.isfinite(v.Position)) || !math.all(math.isfinite(v.Rotation.value)) ||
                math.abs(math.lengthsq(v.Rotation.value) - 1) > .001f || !math.isfinite(v.Unit) ||
                v.Unit < .005f || v.Unit > .25f || math.any(v.Cells <= 0) || math.any(math.abs(v.Position) > 512))
                throw Fail("Bounds", level, v.Id, "Проверьте позицию, единичный поворот, размер вокселя и положительные габариты.");
            long x = Bricks(v.Cells.x), y = Bricks(v.Cells.y), z = Bricks(v.Cells.z);
            if (math.cmax(new int3((int)x, (int)y, (int)z)) > OvvGridMetaShaderProp.MaxBrickDim || x + y + z > rayLimit)
                throw Fail("Bounds", level, v.Id,
                    $"Габарит {v.Cells} даёт {x + y + z}/{rayLimit} шагов луча по брикам. Разделите длинный объём или уменьшите сетку.");

            bool anchor = (v.Flags & VoxelVolumeFlags.IsAnchored) != 0;
            bool terrain = (v.Flags & VoxelVolumeFlags.IsStaticTerrain) != 0;
            bool split = (v.Flags & VoxelVolumeFlags.AllowSplitting) != 0;
            bool marker = v.Role == WorkshopVolumeRole.Marker;
            const VoxelVolumeFlags permitted = VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain |
                VoxelVolumeFlags.AllowSplitting | VoxelVolumeFlags.NoCollider | VoxelVolumeFlags.PreciseCollider;
            if ((v.Flags & ~permitted) != 0 || (terrain && (!anchor || split)) ||
                (marker && (terrain || split)) || (v.Prototype && (!sign || v.Role != WorkshopVolumeRole.Carryable ||
                    v.Recipe != WorkshopRecipe.Tile)) || (v.Role == WorkshopVolumeRole.Carryable && terrain))
                throw Fail("Tag", level, v.Id, "Уберите конфликт якоря, ландшафта, дробления или явно задайте роль заготовки.");
            if (((v.Flags & VoxelVolumeFlags.NoCollider) != 0) != marker ||
                ((v.Role == WorkshopVolumeRole.Floor || v.Role == WorkshopVolumeRole.Dock) && !terrain))
                throw Fail("Collider", level, v.Id, "Физический пол и стол требуют статического коллайдера. Без коллайдера допустимы только фиксаторы.");
            if ((v.Recipe == WorkshopRecipe.Box && (v.Material <= VoxelMaterialIds.Air || v.Material >= VoxelMaterialIds.BaseCount)) ||
                (v.Recipe == WorkshopRecipe.Tile && v.Material != 0 && v.Material != VoxelMaterialIds.Concrete) ||
                (v.Recipe == WorkshopRecipe.Panel && (uint)v.Variant >= 5) ||
                (v.Recipe == WorkshopRecipe.Tile && (uint)v.Variant >= SignPattern.Count))
                throw Fail("Tag", level, v.Id, "Используйте известный базовый материал и допустимый вариант образца.");
        }

        static void CheckPlacement(EntityManager em, List<Entity> visible, Dictionary<string, Entity> baked,
            WorkshopSpawnSpec p, string mode, string context, BlobAssetReference<Collider> capsule, VoxelArena arena, float yaw = 0)
        {
            string level = context + " / " + mode;
            Entity floor = baked[p.FloorId];
            var shape = em.GetComponentData<PhysicsCollider>(floor).Value;
            var pose = em.GetComponentData<LocalTransform>(floor);
            float foot = p.Position.y - FpsPlayerController.HalfHeight;
            float surface = 0;
            for (int i = 0; i < 5; i++)
            {
                float radius = i == 0 ? 0 : FpsPlayerController.Radius * .71f;
                float3 side = i <= 2 ? new float3(i == 2 ? -radius : radius,0,0) : new float3(0,0,i == 4 ? -radius : radius);
                var from = new float3(p.Position.x, foot + .025f, p.Position.z) + side;
                var to = from - new float3(0, MaxStartDrop + .025f, 0);
                if (!shape.Value.CastRay(new RaycastInput { Start = pose.InverseTransformPoint(from),
                        End = pose.InverseTransformPoint(to), Filter = FpsPlayerController.PlayerFilter }, out var hit) ||
                    math.rotate(pose.Rotation, hit.SurfaceNormal).y < .65f)
                    throw Fail("Spawn", level, p.Id, $"Нет надёжной опоры «{p.FloorId}» под капсулой. Перенесите старт на ровный пол.");
                float y = pose.TransformPoint(hit.Position).y;
                if (i == 0) surface = y;
                else if (math.abs(surface - y) > .07f)
                    throw Fail("Spawn", level, p.Id, "Перенесите старт с кромки или ступени на ровную опору.");
            }

            float3 landed = new float3(p.Position.x, surface + FpsPlayerController.HalfHeight + .005f, p.Position.z);
            var hitVoxel = new VoxelRayHit { Distance = WeaponSystems.HammerReach };
            var eye = landed + new float3(0, FpsPlayerController.EyeHeight, 0);
            var forward = math.rotate(quaternion.RotateY(math.radians(yaw)), math.forward());
            foreach (var e in visible)
            {
                var t = em.GetComponentData<LocalTransform>(e);
                if (em.HasComponent<PhysicsCollider>(e))
                {
                    var collider = em.GetComponentData<PhysicsCollider>(e).Value;
                    if (Overlaps(collider, t, capsule, p.Position) || Overlaps(collider, t, capsule, landed))
                    {
                        var blocker = em.GetComponentData<WorkshopVolumeIdentity>(e).Id;
                        throw Fail("Spawn", level, p.Id, $"Капсула пересекает «{blocker}». Освободите вертикальный зазор и место для приземления.");
                    }
                }

                if (string.IsNullOrEmpty(p.FirstTargetId)) continue;
                var header = em.GetComponentData<VoxelVolumeHeader>(e);
                var bounds = em.GetComponentData<VoxelLocalBounds>(e);
                VoxelRaycast.Trace(arena, e, header, t, bounds.GridOriginOffset, eye, forward, ref hitVoxel);
            }
            if (!string.IsNullOrEmpty(p.FirstTargetId) && hitVoxel.Entity != baked[p.FirstTargetId])
            {
                string actual = hitVoxel.Entity == Entity.Null ? "пусто" :
                    em.GetComponentData<WorkshopVolumeIdentity>(hitVoxel.Entity).Id.ToString();
                throw Fail("Target", level, p.Id,
                    $"Первый луч на {WeaponSystems.HammerReach:0.0} м: «{actual}», нужна цель «{p.FirstTargetId}». Переместите старт или уберите преграду.");
            }
        }

        static bool Overlaps(BlobAssetReference<Collider> other, LocalTransform pose,
            BlobAssetReference<Collider> capsule, float3 center)
        {
            var local = new RigidTransform(math.inverse(pose.Rotation), pose.InverseTransformPoint(center));
            return other.Value.CalculateDistance(new ColliderDistanceInput(capsule, .001f, local), out var hit) &&
                hit.Distance < -.002f;
        }

        static int TraceBrickLimit(string context)
        {
            string path = Path.Combine(Path.GetDirectoryName(UnityEngine.Application.dataPath), Traversal);
            if (!File.Exists(path))
                throw Fail("Bounds", context, Traversal, "Восстановите исходник обхода вокселей.");
            var limit = Regex.Match(File.ReadAllText(path), @"^\s*#define\s+VT_MAX_BRICK_STEPS[\t ]+(\d+)\b",
                RegexOptions.Multiline);
            if (!limit.Success || !int.TryParse(limit.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out int steps) || steps <= 0 || steps > 4096)
                throw Fail("Bounds", context, Traversal, "Задайте явный целочисленный предел VT_MAX_BRICK_STEPS.");
            return steps;
        }

        static long Bricks(int n) => ((long)n + VoxelBitMath.BrickMask) >> VoxelBitMath.BrickShift;

        static void Unique(HashSet<string> ids, string context, string id)
        {
            if (!StableId(id) || !ids.Add(id))
                throw Fail("Id", context, id, "Выберите уникальный устойчивый ID из строчных латинских букв, цифр и точек.");
        }

        static bool StableId(string id) => id != null && id.Length >= 3 && id.Length <= 60 &&
            Regex.IsMatch(id, @"\A[a-z][a-z0-9]*(\.[a-z0-9]+)+\z");

        static BuildFailedException Fail(string rule, string context, string target, string fix) =>
            new BuildFailedException($"[X07.{rule}] {context} / {target ?? "(без ID)"}: {fix}");
    }
}
