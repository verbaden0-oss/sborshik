using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.VoxImport;

namespace VoxelTear.Sandbox
{
    [Serializable]
    public sealed class WorkshopRoomModule
    {
        public string id, source, role, anchor;
        public int material;
        public float unit;
        public bool split;
        [NonSerialized] internal VoxPrefabAsset SourceAsset;
        internal bool Marker => role == "marker" || role == "pad";
        internal bool Terrain => role == "floor" || role == "wall";
        internal VoxAnchorMode DefaultAnchor => anchor == "fixed" ? VoxAnchorMode.Anchored : VoxAnchorMode.Dynamic;
        public int3 SourceSize
        {
            get
            {
                Vector3Int d = SourceAsset.Data.Models[SourceAsset.Data.Instances[0].ModelIndex].Size;
                return new int3(d.x, d.y, d.z);
            }
        }
    }

    [Serializable]
    public sealed class WorkshopRoomObject
    {
        public string id, module;
        public Vector3 position;
        public float yaw, scale;
    }

    [Serializable]
    public sealed class WorkshopRoomLevel
    {
        public string id, title, brief, floorId, goalId, goalKind, actionPreset;
        public int schema, version, order, goalCells, maxParts, maxCells, maxMacroSlots;
        public Vector3 min, max, entry, returnPoint;
        public float entryYaw, returnYaw, lightIntensity, soundGain;
        public Color lightTint;
        public WorkshopRoomObject[] objects;
    }

    /// <summary>Actual authored assets, referenced by stable keys. No behavior is keyed on a room name.</summary>
    public sealed class WorkshopRoomCatalog
    {
        public const string ResourceRoot = "AuthoredWorkshop";
        public static readonly float3 Origin = new float3(129, 0, 0);
        public IReadOnlyDictionary<string, WorkshopRoomModule> Modules { get; }
        public IReadOnlyList<WorkshopRoomLevel> Levels { get; }

        [Serializable]
        sealed class ModuleFile
        {
            public int schema;
            public WorkshopRoomModule[] modules;
        }

        WorkshopRoomCatalog(Dictionary<string, WorkshopRoomModule> modules, List<WorkshopRoomLevel> levels)
        {
            Modules = new System.Collections.ObjectModel.ReadOnlyDictionary<string, WorkshopRoomModule>(modules);
            Levels = levels.AsReadOnly();
        }

        public static WorkshopRoomCatalog Load()
        {
            var moduleFile = Resources.Load<TextAsset>(ResourceRoot + "/Modules");
            var levelFiles = Resources.LoadAll<TextAsset>(ResourceRoot + "/Levels");
            if (moduleFile == null || levelFiles.Length == 0)
                throw Problem("Asset", ResourceRoot, "Восстановите Modules.json и описания комнат в Levels.");
            var json = new string[levelFiles.Length];
            for (int i = 0; i < json.Length; i++) json[i] = levelFiles[i].text;
            return Parse(moduleFile.text, json, source => Resources.Load<GameObject>(ResourceRoot + "/Modules/" + source));
        }

        public static WorkshopRoomCatalog Parse(string modulesJson, IEnumerable<string> levelJson, Func<string, GameObject> resolve)
        {
            var file = Decode<ModuleFile>(modulesJson, "Modules");
            if (file.schema != 1 || file.modules == null || file.modules.Length == 0 || file.modules.Length > 32 || resolve == null)
                throw Problem("Rule", "Modules", "Нужна версия схемы 1, от 1 до 32 модулей и доступ к импорту VOX.");

            var modules = new Dictionary<string, WorkshopRoomModule>(StringComparer.Ordinal);
            foreach (var module in file.modules)
            {
                if (module == null || !StableId(module.id) || modules.ContainsKey(module.id))
                    throw Problem("Id", module?.id, "Укажите уникальный устойчивый ID модуля через точки.");
                if (module.source == null || !Regex.IsMatch(module.source, @"\A[a-z][a-z0-9]{0,39}\z"))
                    throw Problem("Asset", module.id, "Укажите имя .vox из папки Modules без расширения и пути.");
                if (!Finite(module.unit) || module.unit < .025f || module.unit > .20f)
                    throw Problem("Bounds", module.id, "Размер клетки допускается от 0,025 до 0,20 м.");
                bool validRole = module.role == "floor" || module.role == "wall" || module.role == "frame" ||
                    module.role == "target" || module.role == "carry" || module.Marker;
                if (!validRole || (module.anchor != "fixed" && module.anchor != "loose") ||
                    (module.role == "carry") != (module.anchor == "loose") ||
                    ((module.Terrain || module.Marker) && module.split) ||
                    module.material <= 0 || module.material >= VoxelMaterialIds.BaseCount ||
                    ((module.role == "carry" || module.role == "target") && module.material == VoxelMaterialIds.BedrockAnchor))
                    throw Problem("Rule", module.id, "Проверьте роль, опору, дробимость и базовый материал; цель и переносимый предмет не из бедрока.");

                var prefab = resolve(module.source);
                if (prefab == null || !prefab.TryGetComponent<VoxAuthoring>(out var authoring) || authoring.Asset == null)
                    throw Problem("Asset", module.id, $"Импортируйте {module.source}.vox с компонентом VoxAuthoring.");
                var data = authoring.Asset.Data;
                if (data == null || data.HasAnimation || data.Instances == null || data.Instances.Length != 1 ||
                    data.Models == null || (uint)data.Instances[0].ModelIndex >= data.Models.Length ||
                    data.Models[data.Instances[0].ModelIndex]?.Cells == null || data.Models[data.Instances[0].ModelIndex].Cells.Length == 0)
                    throw Problem("Asset", module.id, "Модулю физической комнаты нужна одна видимая непустая модель в статической позе.");
                var part = data.Instances[0];
                if ((part.Anchor != VoxAnchorMode.Automatic && part.Anchor != module.DefaultAnchor) ||
                    (part.MaterialPreset != 0 && part.MaterialPreset != module.material))
                    throw Problem("Rule", module.id, "Устраните конфликт тегов VOX с назначенным материалом или опорой модуля.");
                module.SourceAsset = authoring.Asset;
                modules.Add(module.id, module);
            }

            var levels = new List<WorkshopRoomLevel>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var orders = new HashSet<int>();
            if (levelJson != null)
                foreach (string contents in levelJson)
                {
                    var level = Decode<WorkshopRoomLevel>(contents, "Levels");
                    if (levels.Count >= 12 || !StableId(level.id) || !ids.Add(level.id) ||
                        level.order < 1 || level.order > 99 || !orders.Add(level.order))
                        throw Problem("Id", level.id, "Нужны уникальные ID и номер меню, не больше 12 комнат.");
                    Validate(level, modules);
                    levels.Add(level);
                }
            if (levels.Count == 0) throw Problem("Asset", "Levels", "Добавьте хотя бы одну комнату.");
            levels.Sort((a,b) => a.order.CompareTo(b.order));
            return new WorkshopRoomCatalog(modules, levels);
        }

        public WorkshopRoomLevel Find(string id)
        {
            foreach (var level in Levels) if (level.id == id) return level;
            return null;
        }

        static void Validate(WorkshopRoomLevel level, Dictionary<string, WorkshopRoomModule> modules)
        {
            string id = level.id;
            if (level.schema != 1 || level.version <= 0 || string.IsNullOrWhiteSpace(level.title) || level.title.Length > 44 ||
                string.IsNullOrWhiteSpace(level.brief) || level.brief.Length > 132 ||
                level.goalKind != "remove-cells" || level.actionPreset != "workshop.v1" || level.goalCells <= 0 ||
                !Finite(level.lightIntensity) || level.lightIntensity < .3f || level.lightIntensity > 2f ||
                !Finite(level.soundGain) || level.soundGain < .25f || level.soundGain > 1f ||
                !RangeColor(level.lightTint))
                throw Problem("Rule", id, "Уточните версию, название, цель удаления клеток, управление, свет и звук.");
            float3 min = level.min, max = level.max;
            if (!math.all(math.isfinite(min)) || !math.all(math.isfinite(max)) || math.any(max <= min) ||
                math.any(min < new float3(-9f,-1f,-9f)) || math.any(max > new float3(9f,7f,9f)) ||
                !Within(level.entry,min,max) || !Within(level.returnPoint,min,max) ||
                !Angle(level.entryYaw) || !Angle(level.returnYaw))
                throw Problem("Bounds", id, "Укажите границы внутри зоны, появление, возврат и допустимые повороты.");

            if (level.maxParts < 1 || level.maxParts > 24 || level.maxCells < 1 || level.maxCells > 500_000 ||
                level.maxMacroSlots < 1 || level.maxMacroSlots > 3000 || level.objects == null ||
                level.objects.Length == 0 || level.objects.Length > level.maxParts)
                throw Problem("Budget", id, "Укажите допустимые лимиты и число размещений.");

            var placed = new Dictionary<string, WorkshopRoomObject>(StringComparer.Ordinal);
            long cells = 0, slots = 0;
            foreach (var p in level.objects)
            {
                if (p == null || !StableId(p.id) || placed.ContainsKey(p.id) || id.Length + p.id.Length >= 60)
                    throw Problem("Id", id + "/" + p?.id, "Укажите уникальный ID объёма, который помещается вместе с ID уровня.");
                if (p.module == null || !modules.TryGetValue(p.module,out var m))
                    throw Problem("Reference", id + "/" + p.id, "Выберите модуль из Modules.json.");
                if (!Within(p.position,min,max) || !Angle(p.yaw) || !Finite(p.scale) || p.scale < .25f || p.scale > 2f)
                    throw Problem("Bounds", id + "/" + p.id, "Укажите положение внутри уровня, конечный поворот и равномерный масштаб 0,25–2.");
                var d = m.SourceSize;
                var b = (d + 7) >> 3;
                if (math.any(d <= 0) || math.csum(b) > 192)
                    throw Problem("Bounds", id + "/" + p.id, "Сетка модуля выходит за ограничение воксельного луча.");
                cells += (long)d.x * d.y * d.z;
                slots += (long)b.x * b.y * b.z;
                if (cells > level.maxCells || slots > level.maxMacroSlots)
                    throw Problem("Budget", id + "/" + p.id, "Уменьшите число вокселей или резерв макрослотов.");
                if (!Fits(p,m,min,max))
                    throw Problem("Bounds", id + "/" + p.id, "Переместите или уменьшите реальную модель до границ комнаты.");
                placed.Add(p.id,p);
            }

            if (level.floorId == null || !placed.TryGetValue(level.floorId,out var floor) || modules[floor.module].role != "floor")
                throw Problem("Reference", id + "/" + level.floorId, "Ссылка на пол должна указывать на физический напольный модуль.");
            if (level.goalId == null || !placed.TryGetValue(level.goalId,out var goal) || modules[goal.module].role != "target" ||
                level.goalCells >= Occupied(modules[goal.module]))
                throw Problem("Reference", id + "/" + level.goalId, "Цель должна ссылаться на образец и требовать меньше клеток, чем в исходной модели.");
        }

        static int Occupied(WorkshopRoomModule m)
        {
            var source = m.SourceAsset.Data;
            return source.Models[source.Instances[0].ModelIndex].Cells.Length;
        }

        static bool Fits(WorkshopRoomObject p, WorkshopRoomModule m, float3 boundsMin, float3 boundsMax)
        {
            var source = m.SourceAsset.Data;
            var part = source.Instances[0];
            var model = source.Models[part.ModelIndex];
            float3 lo = V(model.OccupiedMin), hi = V(model.OccupiedMaxExclusive);
            if (part.MirrorX) (lo.x, hi.x) = (model.Size.x - hi.x,model.Size.x - lo.x);
            var q = quaternion.RotateY(math.radians(p.yaw));
            var rotation = part.Rotation;
            var localRot = new quaternion(rotation.x,rotation.y,rotation.z,rotation.w);
            float unit = m.unit * p.scale;
            for (int i = 0; i < 8; i++)
            {
                float3 corner = new float3((i&1)==0 ? lo.x : hi.x,(i&2)==0 ? lo.y : hi.y,(i&4)==0 ? lo.z : hi.z);
                float3 world = (float3)p.position + math.rotate(q, unit * (V(part.Translation) +
                    math.rotate(localRot,V(part.GridOrigin) + corner)));
                if (!Within(world,boundsMin - .001f,boundsMax + .001f)) return false;
            }
            return true;
        }

        static float3 V(Vector3Int p) => new float3(p.x,p.y,p.z);
        static bool Within(float3 p,float3 lo,float3 hi) => math.all(math.isfinite(p)) && math.all(p >= lo) && math.all(p <= hi);
        static bool Finite(float x) => math.isfinite(x);
        static bool Angle(float v) => Finite(v) && math.abs(v) <= 360f;
        static bool RangeColor(Color c) => Finite(c.r) && c.r >= .15f && c.r <= 1 &&
            Finite(c.g) && c.g >= .15f && c.g <= 1 && Finite(c.b) && c.b >= .15f && c.b <= 1;
        static bool StableId(string id) => id != null && id.Length < 40 &&
            Regex.IsMatch(id,@"\A[a-z][a-z0-9]*(\.[a-z0-9]+)+\z");
        static T Decode<T>(string json,string context) where T : class
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > 128 * 1024)
                throw Problem("Json",context,"JSON пуст или превышает 128 КиБ.");
            try { return JsonUtility.FromJson<T>(json) ?? throw Problem("Json",context,"Нужен объект JSON."); }
            catch (ArgumentException ex) { throw Problem("Json",context,ex.Message); }
        }

        static InvalidDataException Problem(string rule,string context,string fix) =>
            new InvalidDataException($"[X01.{rule}] {context ?? "(без ID)"}: {fix}");
    }
}
