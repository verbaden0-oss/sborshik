using System;
using Unity.Entities;
using Unity.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace VoxelTear.Rendering
{
    /// <summary>
    /// Прокси-куб [-0.5, 0.5]^3 и добавление рендер-компонентов Entities Graphics к OVV.
    /// Все OVV делят один меш и один материал -> BatchRendererGroup сводит их в 1–2 draw call'а.
    /// </summary>
    public static class VoxelRenderResources
    {
        static Mesh s_CubeMesh;
        static RenderMeshArray s_RenderMeshArray;
        static Material s_RenderMeshArrayMaterial;

        public static Mesh CubeMesh
        {
            get
            {
                if (s_CubeMesh == null)
                    s_CubeMesh = CreateUnitCube();
                return s_CubeMesh;
            }
        }

        /// <summary>Добавляет компоненты Entities Graphics (меш-куб + воксельный материал).</summary>
        public static void AddRenderComponents(EntityManager em, Entity entity, Material material = null)
        {
            if (material == null)
            {
                var settings = VoxelRenderSettings.Load();
                material = settings != null ? settings.VoxelMaterial : null;
            }
            if (material == null)
                throw new InvalidOperationException("Voxel material not found: run VoxelTear/Bootstrap Project or assign Resources/VoxelRenderSettings.");

            if (s_RenderMeshArray == null || s_RenderMeshArrayMaterial != material || s_CubeMesh == null)
            {
                s_RenderMeshArray = new RenderMeshArray(new[] { material }, new[] { CubeMesh });
                s_RenderMeshArrayMaterial = material;
            }

            var desc = new RenderMeshDescription(ShadowCastingMode.On, receiveShadows: true);
            RenderMeshUtility.AddComponents(entity, em, desc, s_RenderMeshArray,
                MaterialMeshInfo.FromRenderMeshArrayIndices(0, 0));
        }

        static Mesh CreateUnitCube()
        {
            var vertices = new Vector3[8];
            for (int i = 0; i < 8; i++)
                vertices[i] = new Vector3((i & 1) - 0.5f, ((i >> 1) & 1) - 0.5f, ((i >> 2) & 1) - 0.5f);

            // Грани с внешней нормалью (обход по часовой стрелке в левосторонней системе Unity).
            // Шейдер рисует с Cull Front, т.е. видны внутренние (задние) стороны этих граней.
            int[] indices =
            {
                0, 4, 6,  0, 6, 2, // -X
                1, 3, 7,  1, 7, 5, // +X
                0, 1, 5,  0, 5, 4, // -Y
                2, 6, 7,  2, 7, 3, // +Y
                0, 2, 3,  0, 3, 1, // -Z
                4, 5, 7,  4, 7, 6, // +Z
            };

            var mesh = new Mesh
            {
                name = "VoxelProxyCube",
                hideFlags = HideFlags.HideAndDontSave,
                vertices = vertices,
                triangles = indices,
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            mesh.UploadMeshData(false);
            return mesh;
        }
    }
}
