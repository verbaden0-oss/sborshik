using Unity.Collections;
using Unity.Entities;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.ECS.Systems
{
    /// <summary>
    /// Создаёт арену вокселей и таблицу материалов мира при создании World и освобождает их при уничтожении.
    /// Каждый World (игровой, редакторский, тестовый) получает свою арену.
    /// </summary>
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderFirst = true)]
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    public partial struct VoxelArenaLifecycleSystem : ISystem
    {
        // Стартовые ёмкости; пулы растут сами. Полный GPU-пул (65 536 бриков) не резервируется на CPU заранее.
        public const int InitialMacroCapacity = 16 * 1024;
        public const int InitialBrickCapacity = 4 * 1024;

        VoxelArena m_Arena;
        BlobAssetReference<VoxelMaterialTableBlob> m_Palette;

        public void OnCreate(ref SystemState state)
        {
            m_Arena = VoxelArena.Create(InitialMacroCapacity, InitialBrickCapacity, Allocator.Persistent);
            m_Palette = VoxelMaterialPalette.CreateDefaultBlob(Allocator.Persistent);

            state.EntityManager.CreateSingleton(new VoxelArenaSingleton { Arena = m_Arena }, "VoxelArena");
            state.EntityManager.CreateSingleton(new VoxelMaterialTable { Table = m_Palette }, "VoxelMaterialTable");

            // Обновлять нечего: система владеет только ресурсами.
            state.Enabled = false;
        }

        public void OnDestroy(ref SystemState state)
        {
            if (m_Arena.IsCreated)
                m_Arena.Dispose();
            if (m_Palette.IsCreated)
                m_Palette.Dispose();
        }
    }
}
