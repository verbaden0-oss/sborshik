using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.ECS;
using static VoxelTear.Core.VoxelMaterialIds;

namespace VoxelTear.Sandbox
{
    /// <summary>The content gate and game use these exact writers. No renderer, GPU or player is needed to build a fixture.</summary>
    internal static class WorkshopVolumeBuilder
    {
        internal static Entity Spawn(EntityManager em, WorkshopVolumeSpec spec, bool populate = true)
        {
            Entity entity = spec.Centered
                ? VoxelVolumeFactory.CreateCenteredVolume(em, spec.Cells, spec.Unit, spec.Flags, spec.Position, spec.Rotation)
                : VoxelVolumeFactory.CreateVolume(em, spec.Cells, spec.Unit, spec.Flags, spec.Position, spec.Rotation, float3.zero);
            em.AddComponentData(entity, new WorkshopVolumeIdentity { Id = new FixedString64Bytes(spec.Id) });
            if (!populate) return entity;
            if ((byte)spec.Recipe <= (byte)WorkshopRecipe.Crate)
                ProceduralSandboxGenerator.Populate(em, entity, spec.Recipe, spec.Variant);
            else PopulateSign(em, entity, spec);
            return entity;
        }

        static void PopulateSign(EntityManager em, Entity e, WorkshopVolumeSpec spec)
        {
            var writer = VoxelVolumeFactory.BeginWrite(em, e);
            switch (spec.Recipe)
            {
                case WorkshopRecipe.SignGround:
                    writer.FillBox(int3.zero, writer.VoxelDims, BedrockAnchor);
                    writer.FillBox(new int3(20, 1, 30), new int3(38, 2, 145), Concrete);
                    writer.FillBox(new int3(87, 1, 35), new int3(93, 2, 143), Brick);
                    writer.FillBox(new int3(35, 1, 48), new int3(108, 2, 55), Concrete);
                    break;
                case WorkshopRecipe.Box:
                    writer.FillBox(int3.zero, writer.VoxelDims, spec.Material);
                    break;
                case WorkshopRecipe.Tray:
                    writer.FillBox(int3.zero, new int3(spec.Cells.x, 1, spec.Cells.z), SoftWood);
                    for (int slot = 0; slot < SignPattern.Count; slot++) FillTile(ref writer, slot, Offset(slot), false);
                    break;
                case WorkshopRecipe.Cover:
                    for (int i = 0; i < SignPattern.Count; i++)
                    {
                        int x = Offset(i).x + 2;
                        writer.FillBox(new int3(x, 0, 0), new int3(x + 3, 3, 2), SoftWood);
                    }
                    break;
                case WorkshopRecipe.Tile:
                    FillTile(ref writer, spec.Variant, int3.zero, spec.Material == Concrete);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(spec.Recipe));
            }
            writer.End();
        }

        internal static int3 Offset(int slot) => new int3(slot * (SignPattern.Width + 1), 1, 0);

        static void FillTile(ref VoxelVolumeWriter writer, int slot, int3 at, bool replacement)
        {
            writer.FillBox(at + new int3(0, 0, 1), at + SignCheckpoint.Dimensions(SignCheckpointPart.Section1),
                replacement ? Concrete : SoftWood);
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (SignPattern.IsMarked(slot, x, y) && (!replacement || (x + y) % 3 == 0))
                    writer.Set(at + new int3(x, y, 0), replacement ? Brick : HardWood);
        }
    }
}
