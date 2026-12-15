# 01. Архитектура DOTS ECS и хранилище вокселей (`VoxelArena`)

## 1. Модель мира: Oriented Voxel Volumes (OVV)

В играх масштаба *Teardown* (`0.1 м` на воксель) единая глобальная 3D-сетка мира нецелесообразна: уровень размером `150 × 150 × 60 м` содержит более `1.35 млрд` вокселей, а свободно вращающиеся двери, автомобили, краны и отколовшиеся стены невозможно поворачивать в глобальной решётке без разрушения вокселей.

Вместо этого весь мир состоит из **Oriented Voxel Volumes (OVV)** — независимых ECS-сущностей:
- **Статические/якорные объёмы** (участки ландшафта, фундаменты, целые здания до обрушения): привязаны к земле (`IsAnchored = true`), имеют статический `PhysicsCollider`.
- **Динамические объёмы** (двери, транспорт, отколовшиеся куски стен/крыш): имеют `PhysicsVelocity`, `PhysicsMass`, динамический `CompoundCollider` и свободно двигаются/вращаются в пространстве (`LocalTransform`).

Все OVV хранят воксели в **локальной сетке бриков** `8 × 8 × 8` вокселей (`0.8 × 0.8 × 0.8 м`) с размером вокселя `s = 0.1 м`.

---

## 2. Обход лимита `16 KB` архетипов Unity Entities (`VoxelArena`)

### Почему запрещено хранить воксели в `DynamicBuffer<byte>` внутри сущностей
В Unity Entities архетипы упакованы в **ECS-чанки по `16 KB`** (`16,384` байта). Если добавить в сущность `DynamicBuffer` с вокселями (например, `64 KB` для здания `40×40×40`), Unity вынесет буфер во внешнюю heap-аллокацию на каждую сущность, что:
1. Делает невозможным единый прямой доступ к соседним/другим объектам из Burst-джобов без `BufferLookup` и потери кэш-локальности.
2. Запрещает единую синхронизацию с GPU в одном `GraphicsBuffer` без копирования сотен разрозненных массивов.

### Решение: Неуправляемая глобальная арена `VoxelArenaSingleton`
Все воксели всех OVV живут в единых плоских неуправляемых пулах (`UnsafeList`), управляемых системой `VoxelArenaLifecycleSystem` (`Allocator.Persistent`). Сущность хранит лишь **компактный заголовок ~44 байта** (`VoxelVolumeHeader`, 41 байт полей + выравнивание до 4).

#### Единая побитовая раскладка `8 × 8 × 8` брика (`512` вокселей)
Фиксируем строгий единый порядок индексов вокселя `(x, y, z) ∈ [0..7]^3` внутри брика:

$$\text{bitIndex} = y + (x \ll 3) + (z \ll 6) \quad \in [0..511]$$

Где:
- `wordIdx = z` (`Words[0..7]` — ровно 8 слов `ulong` по одному Z-срезу `8×8` на каждое слово!).
- `localBit = y + (x << 3)` (`0..63` внутри `ulong`).
- **Ключевое преимущество:** в каждом байте `ulong` хранится вертикальная колонка `Y` из 8 вокселей `(x, z)`! Это позволяет:
  1. Делать побитовый сдвиг вверх/вниз по гравитации внутри колонки `Y` за **1 инструкцию** с маской границ байта!
  2. Извлекать граничные `8×8` срезы для стыковки бриков и расчёта площади шва `A_ij` за 1–8 тактов CPU!

```csharp
using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace VoxelTear.Core
{
    /// <summary>
    /// 64-байтная битовая маска занятости 8x8x8 брика (помещается в 1 cache line CPU!).
    /// Words[z] хранит Z-срез; внутри слова: bit = y + (x << 3).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BrickOccupancy64
    {
        public fixed ulong Words[8];

        public bool GetBit(int x, int y, int z)
        {
            int bit = y + (x << 3);
            return ((Words[z] >> bit) & 1UL) != 0;
        }

        public void SetBit(int x, int y, int z, bool solid)
        {
            int bit = y + (x << 3);
            ulong mask = 1UL << bit;
            if (solid) Words[z] |= mask;
            else       Words[z] &= ~mask;
        }

        public bool IsEmpty()
        {
            ulong any = Words[0] | Words[1] | Words[2] | Words[3] |
                        Words[4] | Words[5] | Words[6] | Words[7];
            return any == 0UL;
        }

        public int PopCount()
        {
            return math.countbits(Words[0]) + math.countbits(Words[1]) +
                   math.countbits(Words[2]) + math.countbits(Words[3]) +
                   math.countbits(Words[4]) + math.countbits(Words[5]) +
                   math.countbits(Words[6]) + math.countbits(Words[7]);
        }

        /// <summary>
        /// Вертикальное распространение связности по оси +Y/-Y внутри всех 8 колонок X
        /// для одного Z-среза за счёт масок, запрещающих перенос между колонками X.
        /// </summary>
        public static ulong ExpandColumnYInZSlice(ulong visitedSlice, ulong solidSlice)
        {
            // Запрещаем сдвигу вверх (+Y, << 1) перетекать из y=7 в y=0 следующего X (биты 0,8,16..56)
            const ulong MaskNoCarryUp   = 0xFEFEFEFEFEFEFEFEUL;
            // Запрещаем сдвигу вниз (-Y, >> 1) перетекать из y=0 в y=7 предыдущего X (биты 7,15..63)
            const ulong MaskNoCarryDown = 0x7F7F7F7F7F7F7F7FUL;

            ulong prev;
            do
            {
                prev = visitedSlice;
                ulong up   = (visitedSlice << 1) & MaskNoCarryUp;
                ulong down = (visitedSlice >> 1) & MaskNoCarryDown;
                visitedSlice |= (up | down) & solidSlice;
            } while (visitedSlice != prev);
            return visitedSlice;
        }
    }

    /// <summary>
    /// 512 байт: 1 байт ID материала на каждый воксель (упаковано по 4 байта в uint32 для GPU SSBO).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BrickMaterials512
    {
        public fixed uint PackedMat[128];

        public byte GetMaterial(int x, int y, int z)
        {
            int idx = y + (x << 3) + (z << 6); // 0..511
            uint word = PackedMat[idx >> 2];
            return (byte)((word >> ((idx & 3) << 3)) & 0xFFu);
        }

        public void SetMaterial(int x, int y, int z, byte matId)
        {
            int idx = y + (x << 3) + (z << 6);
            int wIdx = idx >> 2;
            int shift = (idx & 3) << 3;
            uint clearMask = ~(0xFFu << shift);
            PackedMat[wIdx] = (PackedMat[wIdx] & clearMask) | ((uint)matId << shift);
        }
    }

    /// <summary>
    /// Лениво выделяемый пул накопленного урона (0 = целый, 255 = разрушен).
    /// Экономит ~90% RAM: для неповреждённых бриков индекс равен 0xFFFFFFFF.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BrickDamage512
    {
        public fixed uint PackedDmg[128];
    }
}
```

#### Структура арены `VoxelArenaSingleton`
- **`MacroBrickIndices`** (`UnsafeList<uint>`): линейный массив индексов бриков, из которого нарезаются непрерывные слабы под каждый OVV (`BrickDims.x * BrickDims.y * BrickDims.z` элементов).
  - Значение `0xFFFFFFFF` (`EmptyBrickHandle`) означает **пустой брик (воздух)** — память под его `BrickOccupancy64` и `BrickMaterials512` **не выделяется вообще**!
  - Индексация макро-сетки OVV: `macroIdx = ArenaMacroOffset + bx + BrickDims.x * (by + BrickDims.y * bz)`.
  - Управление свободными регионами в `MacroBrickIndices` ведётся списком свободных интервалов `(int Offset, int Length)` с коалесценцией соседних свободных блоков (First-Fit Free List Allocator).
- **`BrickOccupancies`** (`UnsafeList<BrickOccupancy64>`), **`BrickMaterials`** (`UnsafeList<BrickMaterials512>`), **`BrickDamageIndex`** (`UnsafeList<uint>`, `0xFFFFFFFF` по умолчанию) и **`BrickDamages`** (`UnsafeList<BrickDamage512>`).
- **Реализация (M1):** `VoxelArena` — лёгкий дескриптор-указатель на внутреннее состояние в неуправляемой памяти, поэтому его копии (в `VoxelArenaSingleton`, в джобах) разделяют одни и те же пулы. Хранить `UnsafeList` по значению в компоненте нельзя: копия компонента теряла бы изменения длины/ёмкости списка.
- **`FreeBrickHandles`** (`UnsafeList<int>` как LIFO-стек — недавно освобождённые брики ещё в кэше; `NativeQueue` нельзя вкладывать в компонент): при обнулении последнего вокселя в брике (`occ.IsEmpty()`) слот в `MacroBrickIndices` сбрасывается в `0xFFFFFFFF`, а `brickHandle` за `O(1)` возвращается в `FreeBrickHandles`.

---

## 3. Полный контракт ECS-компонентов и DOTS Instancing

### Основные компоненты OVV

```csharp
using System;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;

namespace VoxelTear.ECS.Components
{
    [Flags]
    public enum VoxelVolumeFlags : byte
    {
        None           = 0,
        IsAnchored     = 1 << 0, // Имеет закреплённые к земле воксели
        IsStaticTerrain= 1 << 1, // Ландшафт/бедрок, не переводится в Dynamic Body
        AllowSplitting = 1 << 2, // Может распадаться на острова
        IsDebrisTierA  = 1 << 3, // Крупный обломок (> 12 вокселей)
        IsDebrisTierB  = 1 << 4, // Мелкий обломок (4..12 вокселей, без дальнейшего сплита)
    }

    /// <summary>
    /// Главный заголовок OVV в ECS-чанке (~44 байта с выравниванием).
    /// </summary>
    public struct VoxelVolumeHeader : IComponentData
    {
        public int ArenaMacroOffset;   // Начало макро-сетки OVV в GlobalMacroGridBuffer
        public int MacroCapacity;      // Выделенная длина в MacroBrickIndices
        public int3 BrickDims;         // Габариты в бриках (напр. 8x8x8 бриков = 64x64x64 вокселя)
        public int3 VoxelDims;         // Логический размер в вокселях (<= BrickDims * 8)
        public float VoxelSize;        // Размер 1 вокселя в метрах (по умолч. 0.1f)
        public int ActiveVoxelCount;   // Живое количество твёрдых вокселей (для быстрого Tier B/C)
        public VoxelVolumeFlags Flags;
    }

    /// <summary>
    /// Tight AABB непустых вокселей в локальных координатах OVV (в единицах вокселей или метрах).
    /// Используется для масштабирования OBB-прокси куба и ускорения DDA-пересечения.
    /// </summary>
    public struct VoxelLocalBounds : IComponentData
    {
        public float3 MinLocal;  // В метрах относительно локального пивота OVV (CoM)
        public float3 MaxLocal;
        public float3 GridOriginOffset; // Сдвиг сетки вокселей (0,0,0) относительно локального CoM!
    }

    // -------------------------------------------------------------------------
    // DOTS Instancing свойства (читаются напрямую шейдером VoxelObbRaymarch.shader)
    // -------------------------------------------------------------------------

    /// <summary>
    /// (M2) Целые хранятся как ТОЧНЫЕ значения float (< 2^24), не через asfloat:
    /// битовые паттерны малых целых — денормализованные float, которые GPU вправе обнулить.
    /// x = ArenaMacroOffset
    /// y = BrickDims.x + 1024 * BrickDims.y
    /// z = VoxelSize
    /// w = BrickDims.z + 1024 * Flags
    /// </summary>
    [MaterialProperty("_OvvGridMeta")]
    public struct OvvGridMetaShaderProp : IComponentData
    {
        public float4 Value;
    }

    /// <summary>xyz = MinLocal (где (0,0,0) сетки сдвинут на GridOriginOffset), w = unused</summary>
    [MaterialProperty("_OvvTightBoundsMin")]
    public struct OvvTightBoundsMinShaderProp : IComponentData
    {
        public float4 Value;
    }

    /// <summary>xyz = SizeLocal (MaxLocal - MinLocal), w = unused</summary>
    [MaterialProperty("_OvvTightBoundsSize")]
    public struct OvvTightBoundsSizeShaderProp : IComponentData
    {
        public float4 Value;
    }

    /// <summary>Матрица сдвига локального пивота в координаты сетки (GridOriginOffset в xyz)</summary>
    [MaterialProperty("_OvvGridOrigin")]
    public struct OvvGridOriginShaderProp : IComponentData
    {
        public float4 Value;
    }

    // -------------------------------------------------------------------------
    // Флаги состояния (IEnableableComponent = O(1) битовая маска без structural changes!)
    // -------------------------------------------------------------------------

    /// <summary>Включается после карвинга/спавна; сбрасывается после Compute Scatter в GPU.</summary>
    public struct VoxelGpuDirty : IComponentData, IEnableableComponent { }

    /// <summary>Включается после карвинга/пожара; сбрасывается после BFS/Flood-Fill/Stress.</summary>
    public struct VoxelIntegrityDirty : IComponentData, IEnableableComponent { }

    /// <summary>Включается при изменении геометрии; сбрасывается после сборки CompoundCollider.</summary>
    public struct VoxelColliderDirty : IComponentData, IEnableableComponent { }
}
```

> **Почему `IEnableableComponent` критически важен:** в стандартном ECS добавление/удаление тегов (`ECB.AddComponent` / `RemoveComponent`) при каждом выстреле дробовика физически копирует сущность в другой 16 KB чанк. `IEnableableComponent` в Unity 6 переключает лишь 1 бит в заголовке чанка за `O(1)` внутри Burst-джобов.

---

## 4. Таблица 256 материалов (`VoxelMaterialTableBlob`)

Все физические, структурные и визуальные параметры хранятся в едином `BlobAssetReference<VoxelMaterialTableBlob>` (и зеркалируются в GPU `_GlobalPaletteBuffer`).

```csharp
public enum VoxelFractureMode : byte
{
    Crumble        = 0, // Рваный кратер по 3D Worley-шуму (бетон, кирпич)
    BrittleShatter = 1, // Радиальные трещины через лист (стекло)
    Splinter       = 2, // Анизотропные щепки вдоль волокон (дерево)
    Ductile        = 3  // Вязкое сопротивление, выдерживает удар до порога (сталь/арматура)
}

[StructLayout(LayoutKind.Sequential)]
public struct VoxelMaterialDef
{
    public Color32 Albedo;
    public byte Roughness;          // 0..255 -> 0.0..1.0
    public byte Metallic;           // 0..255 -> 0.0..1.0
    public byte Emissive;           // 0..255 (свечение)
    public byte Flags;              // 1=Anchor, 2=Transparent, 4=Unbreakable, 8=GrainX, 16=GrainY

    public float Density;           // кг/м^3
    public float Hardness;          // Сопротивление карвингу/взрыву (Дж на воксель)
    public float CompressiveLimit;  // Макс. сжатие на 1 грань вокселя 0.01 м^2 (Н)
    public float TensileLimit;      // Макс. растяжение на 1 грань вокселя (Н)
    public float ShearLimit;        // Макс. сдвиг на 1 грань вокселя (Н)
    public float FrictionCoeff;     // Коэффициент трения Мора-Кулона (mu)

    public byte Flammability;       // 0 = не горит
    public VoxelFractureMode FractureMode;
    public byte SoundSurfaceId;
    public byte Pad;
}
```

### Эталонная калибровочная таблица базовых материалов (индексы `0..7`)

| ID | Материал | Плотность (`кг/м³`) | Hardness (Дж) | Сжатие (`Н/вокс`) | Растяжение (`Н/вокс`) | Сдвиг (`Н/вокс`) | $\mu$ | Режим разрушения |
| :---: | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| `0` | **Air** | 0 | 0 | 0 | 0 | 0 | 0 | — |
| `1` | **Glass** | 2500 | `15` | `1200` | `150` | `100` | 0.2 | `BrittleShatter` (прозрачный) |
| `2` | **SoftWood** | 600 | `80` | `2800` | `2400` | `900` | 0.4 | `Splinter` (горючий) |
| `3` | **HardWood** | 850 | `140` | `4500` | `3600` | `1500` | 0.45 | `Splinter` (горючий) |
| `4` | **Brick** | 1800 | `260` | `12000` | **`650`** | `1400` | **0.65** | `Crumble` (держит арку за счёт $\mu$) |
| `5` | **Concrete** | 2400 | `420` | `22000` | **`1100`** | `2400` | 0.60 | `Crumble` |
| `6` | **SteelRebar** | 7850 | `2400` | `95000` | **`85000`** | **`52000`** | 0.35 | `Ductile` (держит бетонные плиты) |
| `7` | **BedrockAnchor** | 9999 | $\infty$ | $\infty$ | $\infty$ | $\infty$ | 1.0 | `Unbreakable` + `Anchor` |

---

## 5. Граф порядка выполнения систем в кадре Unity DOTS

```mermaid
flowchart TD
    subgraph Init["InitializationSystemGroup"]
        I1["VoxelArenaLifecycleSystem<br/>(Инициализация пулов и Dispose)"]
        I2["VoxRuntimeSpawnSystem<br/>(Распаковка Blob или ProceduralSandbox)"]
        I3["DeferredColliderBlobDisposalSystem<br/>(Безопасный Dispose старых Collider Blobs)"]
        I4["VoxelVolumeCleanupSystem (M2)<br/>(возврат бриков уничтоженных OVV в арену)"]
        I1 --> I4 --> I2 --> I3
    end

    subgraph Fixed["FixedStepSimulationSystemGroup (Unity Physics)"]
        F1["PhysicsSimulationGroup<br/>(Шаг твёрдых тел Unity Physics)"]
        F2["VoxelCollisionImpactSystem<br/>(ICollisionEventsJob -> DamageCommands + Follow-Through)"]
        F1 --> F2
    end

    subgraph Sim["SimulationSystemGroup"]
        S1["WeaponAndGameplaySystems<br/>(Кувалда, Дробовик, C4, PhysGrabber -> DamageCommands)"]
        S2["VoxelDamageSystem<br/>(Карвинг, маски трещин, Tier C спавн, Dirty флаги)"]
        S3["CavityBorderReconnectionJob<br/>(Tier 0: локальный BFS, отсекает 95% сплитов)"]
        S4["MacroStressSolverJob<br/>(Tier 2/3: граф бриков, Мора-Кулон, _GlobalBrickStress)"]
        S5["BitwiseFloodFillAndSplitSystem<br/>(Tier 1: 64-bit FloodFill + CCL + FrameBudgetScheduler)"]
        S6["IslandExtractionSystem<br/>(Спавн Dynamic OVV + перенос CoM и скорости)"]
        S7["VoxelColliderBuildSystem<br/>(BoxGreedyColliderJob + Physics LOD + MassProperties)"]
        S8["DebrisTierManagerSystem<br/>(Контроль капа Tier A/B/C, FIFO очистка спящих)"]
        S9["VoxelBoundsSyncSystem (M2)<br/>(Tight AABB -> PostTransformMatrix и _OvvTightBounds;<br/>перед TransformSystemGroup, чтобы LocalToWorld обновился в этом же кадре)"]
        S1 --> S2 --> S3 --> S4 --> S5 --> S6 --> S7 --> S8 --> S9
    end

    subgraph Pres["PresentationSystemGroup"]
        P2["VoxelGpuUploadSystem<br/>(Staging + ScatterDirtyBricks.compute Dispatch)"]
        P3["MicroDebrisGpuSystem<br/>(Compute-физика Tier C частиц)"]
        P4["EntitiesGraphicsSystem<br/>(BatchRendererGroup: Forward + Shadows + DepthNormals)"]
        P2 --> P3 --> P4
    end

    Init --> Fixed --> Sim --> Pres
```
