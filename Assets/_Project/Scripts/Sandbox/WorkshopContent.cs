using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using static VoxelTear.Core.VoxelMaterialIds;
using Station = VoxelTear.Sandbox.ProceduralSandboxGenerator.Station;

namespace VoxelTear.Sandbox
{
    public enum WorkshopRecipe : byte { RangeGround, Cottage, Tower, Shed, Bridge, Panel, Crate, SignGround, Box, Tray, Cover, Tile }
    public enum WorkshopVolumeRole : byte { Floor, Structure, Target, Carryable, Marker, Dock }

    public struct WorkshopVolumeSpec
    {
        public string Id;
        public WorkshopRecipe Recipe;
        public WorkshopVolumeRole Role;
        public int3 Cells;
        public float Unit;
        public float3 Position;
        public quaternion Rotation;
        public VoxelVolumeFlags Flags;
        public Station Station;
        public bool Centered, Prototype;
        public int Variant;
        public byte Material;
    }

    public struct WorkshopSpawnSpec
    {
        public string Id, FloorId, FirstTargetId;
        public float3 Position;
        public WorkshopSpawnSpec(string id, float3 p, string floor, string firstTarget = null)
        { Id = id; Position = p; FloorId = floor; FirstTargetId = firstTarget; }
    }

    public struct WorkshopGoalSpec
    {
        public string Id, TargetId;
        public WorkshopGoalSpec(string id, string target) { Id = id; TargetId = target; }
    }

    /// <summary>Read-only built-in recipe. Values can be copied into a fixture without changing the production recipe.</summary>
    public sealed class WorkshopLayout
    {
        public string Id { get; }
        public int Version { get; }
        public IReadOnlyList<WorkshopVolumeSpec> Volumes { get; }
        public IReadOnlyList<WorkshopSpawnSpec> Starts { get; }
        public IReadOnlyList<WorkshopGoalSpec> Goals { get; }

        public WorkshopLayout(string id, int version, IEnumerable<WorkshopVolumeSpec> volumes,
            IEnumerable<WorkshopSpawnSpec> starts, IEnumerable<WorkshopGoalSpec> goals)
        {
            Id = id;
            Version = version;
            Volumes = Copy(volumes);
            Starts = Copy(starts);
            Goals = Copy(goals);
        }

        static IReadOnlyList<T> Copy<T>(IEnumerable<T> items) =>
            Array.AsReadOnly(items == null ? Array.Empty<T>() : new List<T>(items).ToArray());
    }

    /// <summary>Identity of a live authored volume; intentionally not given to detached debris.</summary>
    public struct WorkshopVolumeIdentity : IComponentData
    {
        public FixedString64Bytes Id;
    }

    /// <summary>One source for the actual free range and sign order, used by play and the build gate.</summary>
    public static class WorkshopContent
    {
        internal const float FormUnit = .082f;
        internal const VoxelVolumeFlags Anchored = VoxelVolumeFlags.IsAnchored;
        internal const VoxelVolumeFlags Structure = Anchored | VoxelVolumeFlags.AllowSplitting;
        internal const VoxelVolumeFlags Fixed = Anchored | VoxelVolumeFlags.PreciseCollider;
        internal const VoxelVolumeFlags Terrain = Fixed | VoxelVolumeFlags.IsStaticTerrain;
        const VoxelVolumeFlags Marker = Fixed | VoxelVolumeFlags.NoCollider;
        internal static readonly float3 SignOrigin = new float3(74, 0, 0);
        public const string FreeLevelId = "workshop.free";
        public const string SignLevelId = "workshop.signboard";
        public const int SignVersion = 1;
        public const string SignFloorId = "sign.floor", SignPressId = "sign.press", SignGateId = "sign.gate",
            SignLatchId = "sign.latch", SignTrayId = "sign.tray", SignCoverId = "sign.cover";

        public static WorkshopLayout Free { get; } = MakeFree();
        public static WorkshopLayout Sign { get; } = MakeSign();

        internal static float3 SampleStart(int i) => Free.Starts[1 + i].Position;
        internal static float3 StationStart(Station station) => station switch
        {
            Station.House => Free.Starts[6].Position,
            Station.Tower => Free.Starts[7].Position,
            Station.Bridge => Free.Starts[8].Position,
            _ => Free.Starts[0].Position
        };

        internal static WorkshopVolumeSpec Volume(WorkshopLayout layout, string id)
        {
            foreach (var spec in layout.Volumes) if (spec.Id == id) return spec;
            throw new ArgumentOutOfRangeException(nameof(id), id, "Volume is not declared in the built-in layout.");
        }

        internal static WorkshopVolumeSpec CheckpointVolume(SignCheckpointPart part) => Volume(Sign, part switch
        {
            SignCheckpointPart.Tray => SignTrayId, SignCheckpointPart.Cover => SignCoverId,
            SignCheckpointPart.GateLatch => SignLatchId, SignCheckpointPart.GateBody => SignGateId,
            SignCheckpointPart.Section1 => SectionId(0), SignCheckpointPart.Section2 => SectionId(1),
            SignCheckpointPart.Section3 => SectionId(2), _ => throw new ArgumentOutOfRangeException(nameof(part))
        });

        internal static string SectionId(int slot) => "sign.section." + (slot + 1).ToString(CultureInfo.InvariantCulture);
        static string ReplacementId(int slot) => "sign.replacement." + (slot + 1).ToString(CultureInfo.InvariantCulture);
        internal static WorkshopVolumeSpec Replacement(int slot) => Volume(Sign, ReplacementId(slot));

        static WorkshopVolumeSpec Spec(string id, WorkshopRecipe recipe, WorkshopVolumeRole role, int3 dims, float3 pos,
            VoxelVolumeFlags flags, Station station = Station.All, byte material = 0, int variant = 0,
            float unit = VoxelVolumeFactory.DefaultVoxelSize, bool centered = false, bool prototype = false) =>
            new WorkshopVolumeSpec
            {
                Id = id, Recipe = recipe, Role = role, Cells = dims, Position = pos, Flags = flags,
                Unit = unit, Rotation = quaternion.identity, Station = station, Material = material,
                Variant = variant, Centered = centered, Prototype = prototype
            };

        static WorkshopLayout MakeFree()
        {
            const string floor = "range.floor";
            var volumes = new List<WorkshopVolumeSpec>
            {
                Spec(floor, WorkshopRecipe.RangeGround, WorkshopVolumeRole.Floor, new int3(400,2,400), new float3(-20,-.2f,-20),
                    VoxelVolumeFlags.IsStaticTerrain | Anchored),
                Spec("range.house", WorkshopRecipe.Cottage, WorkshopVolumeRole.Structure, new int3(120,70,100), new float3(-16,0,2),
                    Structure | VoxelVolumeFlags.PreciseCollider, Station.House)
            };
            for (int i = 0; i < 3; i++)
                volumes.Add(Spec("range.house.crate." + (i + 1).ToString(CultureInfo.InvariantCulture), WorkshopRecipe.Crate,
                    WorkshopVolumeRole.Carryable, new int3(6), new float3(-14 + i * 1.1f,.305f,5),
                    VoxelVolumeFlags.AllowSplitting, Station.House));
            volumes.Add(Spec("range.tower", WorkshopRecipe.Tower, WorkshopVolumeRole.Structure, new int3(50,120,50),
                new float3(4,0,6), Structure, Station.Tower));
            volumes.Add(Spec("range.shed", WorkshopRecipe.Shed, WorkshopVolumeRole.Structure, new int3(50,35,50),
                new float3(9.3f,0,6), Structure, Station.Tower));
            volumes.Add(Spec("range.bridge", WorkshopRecipe.Bridge, WorkshopVolumeRole.Structure, new int3(140,50,40),
                new float3(-17,0,-6), Structure, Station.Bridge));
            var ids = new[] { "glass", "wood", "brick", "concrete", "reinforced" };
            var start = new float3(0,1.05f,-12.05f);
            var starts = new List<WorkshopSpawnSpec> { new WorkshopSpawnSpec("range.start", start, floor, "range.sample.brick") };
            var goals = new List<WorkshopGoalSpec>();
            for (int i = 0; i < ids.Length; i++)
            {
                string id = "range.sample." + ids[i];
                volumes.Add(Spec(id, WorkshopRecipe.Panel, WorkshopVolumeRole.Target, new int3(30,30,4),
                    new float3(-8.5f + 3.5f * i,0,-10), Structure | VoxelVolumeFlags.PreciseCollider, Station.Samples, variant: i));
                starts.Add(new WorkshopSpawnSpec(id + ".start", start + new float3((i-2)*3.5f,0,0), floor, id));
                goals.Add(new WorkshopGoalSpec(id + ".inspect", id));
            }
            volumes.Add(Spec("range.sample.crate", WorkshopRecipe.Crate, WorkshopVolumeRole.Carryable, new int3(6),
                new float3(1.1f,.005f,-11.3f), VoxelVolumeFlags.AllowSplitting, Station.Samples));
            starts.Add(new WorkshopSpawnSpec("range.house.start", new float3(-11,1.05f,-.8f), floor));
            starts.Add(new WorkshopSpawnSpec("range.tower.start", new float3(6.5f,1.05f,1), floor));
            starts.Add(new WorkshopSpawnSpec("range.bridge.start", new float3(-10,1.05f,-8.3f), floor));
            return new WorkshopLayout(FreeLevelId, 1, volumes, starts, goals);
        }

        static WorkshopLayout MakeSign()
        {
            var tray = SignCheckpoint.Dimensions(SignCheckpointPart.Tray);
            var tile = SignCheckpoint.Dimensions(SignCheckpointPart.Section1);
            var storage = SignOrigin + new float3(0,.905f + tray.y * FormUnit * .5f,4.45f);
            var volumes = new List<WorkshopVolumeSpec>
            {
                Spec(SignFloorId, WorkshopRecipe.SignGround, WorkshopVolumeRole.Floor, new int3(180,2,180),
                    SignOrigin + new float3(-9,-.2f,-9), Terrain),
                Box("sign.wall.west", -9,0,-9, 3,31,180, BedrockAnchor),
                Box("sign.wall.east", 8.7f,0,-9, 3,31,180, BedrockAnchor),
                Box("sign.wall.north", -8.7f,0,8.7f, 174,31,3, BedrockAnchor),
                Box("sign.wall.south", -8.7f,0,-9, 174,31,3, BedrockAnchor),
                Box("sign.divider.west", -8.7f,0,-.2f, 10,29,5, Concrete),
                Box("sign.divider.middle", -4.4f,0,-.2f, 38,29,5, Concrete),
                Box("sign.divider.east", .6f,0,-.2f, 81,29,5, Concrete),
                Box("sign.divider.lintel", -.6f,2.2f,-.2f, 12,7,5, HardWood),
                Box(SignPressId, -1.8f,0,-4.95f, 36,9,10, HardWood, WorkshopVolumeRole.Dock),
                Box("sign.frame", -1.3f,0,4.05f, 26,9,8, HardWood),
                Box("sign.frame.back", -1.3f,.9f,4.76f, 26,2,2, BedrockAnchor),
                Box("sign.shelf", 1.6f,0,6.4f, 24,9,8, HardWood),
                Box(SignGateId,-7.7f,0,.02f,33,18,3, HardWood, WorkshopVolumeRole.Target),
                Spec(SignLatchId,WorkshopRecipe.Box,WorkshopVolumeRole.Marker,SignCheckpoint.Dimensions(SignCheckpointPart.GateLatch),
                    SignOrigin + new float3(-6.05f,1.5f,.47f), Marker, material: SoftWood, centered: true),
                Spec(SignTrayId,WorkshopRecipe.Tray,WorkshopVolumeRole.Carryable,tray,storage,Fixed, unit: FormUnit,centered:true),
                Spec(SignCoverId,WorkshopRecipe.Cover,WorkshopVolumeRole.Marker,SignCheckpoint.Dimensions(SignCheckpointPart.Cover),
                    storage + new float3(0,.31f,-.185f),Marker,unit:FormUnit,centered:true)
            };
            var goals = new List<WorkshopGoalSpec>
            {
                new WorkshopGoalSpec("sign.free.originals",SignCoverId),
                new WorkshopGoalSpec("sign.open.wide",SignLatchId),
                new WorkshopGoalSpec("sign.make.print",SignPressId)
            };
            for (int i = 0; i < SignPattern.Count; i++)
            {
                var pos = SignOrigin + new float3(1.97f + .72f*i,.905f + tile.y * FormUnit * .5f,6.72f);
                volumes.Add(Spec(SectionId(i), WorkshopRecipe.Tile, WorkshopVolumeRole.Carryable, tile, pos,
                    VoxelVolumeFlags.PreciseCollider, variant:i, unit:FormUnit, centered:true, prototype:true));
                volumes.Add(Spec(ReplacementId(i), WorkshopRecipe.Tile, WorkshopVolumeRole.Carryable, tile, pos,
                    VoxelVolumeFlags.PreciseCollider, material:Concrete, variant:i, unit:FormUnit, centered:true, prototype:true));
                goals.Add(new WorkshopGoalSpec("sign.place." + (i + 1).ToString(CultureInfo.InvariantCulture), SectionId(i)));
            }
            float3 spawn = SignOrigin + new float3(0,1.05f,2.13f);
            var starts = new List<WorkshopSpawnSpec> { new WorkshopSpawnSpec("sign.start", spawn, SignFloorId, SignCoverId) };
            for (int i = 1; i <= SignPattern.Count; i++)
                starts.Add(new WorkshopSpawnSpec("sign.return." + i.ToString(CultureInfo.InvariantCulture),
                    spawn + new float3(i * 1.35f,0,0), SignFloorId));
            return new WorkshopLayout(SignLevelId, SignVersion, volumes, starts, goals);
        }

        static WorkshopVolumeSpec Box(string id,float x,float y,float z,int sx,int sy,int sz,byte material,
            WorkshopVolumeRole role = WorkshopVolumeRole.Structure) =>
            Spec(id,WorkshopRecipe.Box,role,new int3(sx,sy,sz),SignOrigin + new float3(x,y,z),Terrain,material:material);
    }
}
