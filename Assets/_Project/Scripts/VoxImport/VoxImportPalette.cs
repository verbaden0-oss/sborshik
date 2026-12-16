using System;
using VoxelTear.Core;

namespace VoxelTear.VoxImport
{
    /// <summary>An all-or-nothing mapping for one baked prefab. Does not mutate the current world table.</summary>
    public sealed class VoxPalettePlan
    {
        public readonly VoxelMaterialDef[] Definitions;
        public readonly bool[] Reserved;
        public readonly byte[] MaterialIds;
        public readonly bool Changed;

        VoxPalettePlan(VoxelMaterialDef[] definitions, bool[] reserved, byte[] materialIds, bool changed)
        {
            Definitions = definitions;
            Reserved = reserved;
            MaterialIds = materialIds;
            Changed = changed;
        }

        public static bool[] GetInitiallyReserved(VoxelMaterialDef[] current)
        {
            var defaults = VoxelMaterialPalette.CreateDefaultDefinitions();
            var reserved = new bool[defaults.Length];
            for (int i = 0; i < reserved.Length; i++)
                reserved[i] = i < VoxelMaterialIds.BaseCount || !Same(current[i], defaults[i]);
            return reserved;
        }

        public static bool TryCreate(VoxelMaterialDef[] current, bool[] reserved, VoxMaterialRecipe[] recipes,
            out VoxPalettePlan result, out string error)
        {
            var next = (VoxelMaterialDef[])current.Clone();
            var used = (bool[])reserved.Clone();
            var map = new byte[recipes.Length];
            bool changed = false;
            for (int i = 0; i < recipes.Length; i++)
            {
                VoxMaterialRecipe recipe = recipes[i];
                if (recipe.PhysicalPreset == VoxelMaterialIds.Air)
                    continue;

                VoxelMaterialDef requested = current[recipe.PhysicalPreset];
                requested.Albedo = recipe.Color;
                if (recipe.Roughness >= 0) requested.Roughness = (byte)recipe.Roughness;
                if (recipe.Metallic >= 0) requested.Metallic = (byte)recipe.Metallic;
                if (recipe.Emissive >= 0) requested.Emissive = (byte)recipe.Emissive;

                int match = 0, free = 0;
                for (int slot = 1; slot < used.Length; slot++)
                {
                    if (used[slot] && Same(next[slot], requested))
                    {
                        match = slot;
                        break;
                    }
                    if (!used[slot] && free == 0)
                        free = slot;
                }

                if (match == 0)
                {
                    if (free == 0)
                    {
                        result = null;
                        var c = recipe.Color;
                        error = $"World palette is full (255 solid materials). Cannot reserve #{c.r:X2}{c.g:X2}{c.b:X2}{c.a:X2} " +
                                $"with physical preset {recipe.PhysicalPreset}. No part of this prefab was spawned. " +
                                "Reduce its distinct colors/material combinations or load it in a separate world.";
                        return false;
                    }
                    match = free;
                    used[free] = true;
                    next[free] = requested;
                    changed = true;
                }
                map[i] = (byte)match;
            }

            result = new VoxPalettePlan(next, used, map, changed);
            error = "";
            return true;
        }

        static bool Same(in VoxelMaterialDef a, in VoxelMaterialDef b) =>
            a.Albedo.r == b.Albedo.r && a.Albedo.g == b.Albedo.g && a.Albedo.b == b.Albedo.b && a.Albedo.a == b.Albedo.a &&
            a.Roughness == b.Roughness && a.Metallic == b.Metallic && a.Emissive == b.Emissive &&
            a.Flags == b.Flags && a.Density == b.Density && a.Hardness == b.Hardness &&
            a.CompressiveLimit == b.CompressiveLimit && a.TensileLimit == b.TensileLimit && a.ShearLimit == b.ShearLimit &&
            a.FrictionCoeff == b.FrictionCoeff && a.Flammability == b.Flammability &&
            a.FractureMode == b.FractureMode && a.SoundSurfaceId == b.SoundSurfaceId;
    }
}
