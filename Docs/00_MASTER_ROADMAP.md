# 00. Генеральный пошаговый план разработки (`VoxelTeardownUnity`)

> Здесь сохранена исходная техническая спецификация M0–M7. [План до релиза 1.0](06_PRODUCTION_PLAN.md) связывает её с игровыми сценариями, трудозатратами и приёмкой. Раздел 4a ниже — исторический срез до прогона Unity; [результаты прогона и границы проверки](06_PRODUCTION_PLAN.md#baseline) приведены отдельно.

## 1. Обзор проекта и целевые метрики производительности

**Цель проекта:** разработать прототип и масштабируемое ядро воксельной игры с глубокой физической разрушаемостью в духе *Teardown* на базе **Unity 6 (`6000.3 LTS`)** с полным стеком **DOTS** (`Entities`, `Entities.Graphics`, `Unity Physics`, `Burst`, `Collections`, `Mathematics`), гибридным **GPU 3D DDA Raymarching** в **URP** (без полигонального мешинга вокселей) и полноценной структурной физикой обрушений.

### Фундаментальные параметры мира
- **Масштаб вокселя:** `0.1 м` (`10 см` на грань, объём вокселя $V = 0.001\text{ м}^3$).
- **Модель мира:** совокупность сотен/тысяч независимых **Oriented Voxel Volumes (OVV)** — отдельные ECS-сущности со своей локальной сеткой бриков (`8×8×8` вокселей = `0.8 м`) и компонентом `LocalTransform`.
- **Степень детализации:** нативный рендер и физическое взаимодействие от отдельных `10 см` осколков до многоэтажных зданий с арматурой внутри бетона.

### Целевой бюджет кадра (`60 FPS` / `16.6 мс` на среднем ПК)

| Подсистема / Этап кадра | Поток исполнения | Целевой бюджет | Запас (Hard Cap) | Механизм удержания бюджета |
| :--- | :--- | :---: | :---: | :--- |
| **1. Карвинг + Локальный BFS** (`CavityBorderReconnectionJob`) | Burst Worker Threads | `0.10 – 0.30 мс` | `0.50 мс` | Ограничение радиуса кистей, `maxVisited = 1024` |
| **2. Flood-Fill + Солвер напряжений + Сплиттинг островов** | Burst Worker Threads | `0.80 – 2.50 мс` | `3.00 мс` | `FrameBudgetScheduler` + `PendingSplitQueue` |
| **3. Генерация `CompoundCollider` (`BoxGreedyColliderJob`)** | Burst Worker Threads | `0.30 – 1.00 мс` | `1.50 мс` | Physics LOD `2×2×2` для кусков `> 1024` вокселей |
| **4. Физический шаг (`Unity Physics` + `ICollisionEventsJob`)** | FixedStep Burst | `1.50 – 3.00 мс` | `4.00 мс` | Пирамида обломков Tier A/B/C + быстрый сон |
| **5. Дифференциальная загрузка в GPU (`ScatterDirtyBricks`)** | Main -> GPU Compute | `0.05 – 0.15 мс` | `0.30 мс` | Копирование только изменённых `8³` бриков |
| **6. Гибридный OBB 3D DDA Raymarching (`Forward` + `Shadows`)** | GPU Fragment | `3.50 – 5.50 мс` | `7.00 мс` | `Cull Front`, 2-уровневый DDA, `BatchRendererGroup` |
| **7. Геймплей, UI, аудио, пост-обработка URP** | Main / GPU | `1.50 – 2.50 мс` | `3.00 мс` | Zero-GC DOTS структуры, инстансированный Tier C |
| **ИТОГО КАДР (`1080p / 1440p`)** | — | **`7.75 – 14.95 мс`** | **`16.60 мс`** | Стабильные `60+ FPS` даже при взрывах |

---

## 2. Полная структура папок проекта (`VoxelTeardownUnity/`)

```text
VoxelTeardownUnity/
├── Docs/                                        # Техническая документация (текущая папка)
├── Packages/
│   ├── manifest.json                            # Синхронизированные пакеты Unity 6 DOTS + URP
│   └── packages-lock.json
├── ProjectSettings/
└── Assets/
    └── _Project/
        ├── Settings/
        │   ├── URP_VoxelRenderer.asset          # Forward+, DepthNormals, Soft Shadows (Cascade 4)
        │   ├── URP_VoxelAsset.asset
        │   └── InputActions_Player.inputactions # Unity Input System (FPS, Grab, Weapons, Scanner)
        ├── Materials/
        │   └── VoxelObbRaymarch.mat             # Единый материал для BatchRendererGroup (DOTS Instancing)
        ├── Shaders/
        │   ├── VoxelObbRaymarch.shader          # 4 URP прохода: Forward, ShadowCaster, DepthOnly, DepthNormals
        │   ├── VoxelDDATraversal.hlsl           # Двухуровневый Amanatides & Woo 3D DDA + Voxel AO + SV_Depth
        │   ├── ScatterDirtyBricks.compute       # Compute-ядро точечного обновления GPU-пула бриков
        │   └── MicroDebrisInstanced.shader      # Рендер GPU-частиц Tier C (1–3 вокселя)
        ├── Scripts/
        │   ├── Core/
        │   │   ├── VoxelTear.Core.asmdef        # allowUnsafeCode: true, Burst, Mathematics, Collections
        │   │   ├── VoxelBrickData.cs            # BrickOccupancy64, BrickMaterials512, BrickDamage512
        │   │   ├── VoxelMaterialPalette.cs      # VoxelMaterialDef (256 записей) + BlobAsset
        │   │   ├── VoxelArena.cs                # Глобальная неуправляемая арена памяти бриков (Slab Allocator)
        │   │   └── VoxelBitMath.cs              # Побитовые хелперы (tzcnt, граничные срезы, индексация)
        │   ├── ECS/
        │   │   ├── VoxelTear.ECS.asmdef
        │   │   ├── Components/
        │   │   │   ├── VoxelVolumeComponents.cs # VoxelVolumeHeader, VoxelLocalBounds, Enableable Dirty Tags
        │   │   │   └── VoxelShaderProps.cs      # [MaterialProperty] для DOTS Instancing
        │   │   ├── Systems/
        │   │   │   ├── VoxelArenaLifecycleSystem.cs
        │   │   │   └── VoxelBoundsSyncSystem.cs
        │   │   └── Authoring/
        │   │       ├── VoxAuthoring.cs          # Baker<VoxAuthoring> из VoxPrefabAsset в DOTS Entity
        │   │       └── VoxelMaterialTableAuthoring.cs
        │   ├── Destruction/
        │   │   ├── VoxelTear.Destruction.asmdef
        │   │   ├── VoxelDamageCommand.cs        # Буфер сферических, OBB, лучевых и ножевых кистей
        │   │   ├── VoxelFractureMasks.cs        # Процедурные маски: Worley (бетон), щепки (дерево), стекло
        │   │   ├── VoxelDamageSystem.cs         # Применение кистей, списание хрупкости, эмиттинг Tier C
        │   │   ├── CavityBorderReconnectionJob.cs # Tier 0: локальный BFS (отсечение 95% ложных сплитов)
        │   │   ├── BitwiseFloodFillJob.cs       # Tier 1: 64-битный Flood-Fill + CCL выделение островов
        │   │   ├── MacroStressSolverJob.cs      # Tier 2/3: граф бриков 8³ + релаксация Мора—Кулона
        │   │   ├── IslandExtractionSystem.cs    # Перенос отколовшихся островов в новые Dynamic OVV
        │   │   └── FrameBudgetScheduler.cs      # Очередь PendingSplitQueue с лимитом мс/кадр
        │   ├── Physics/
        │   │   ├── VoxelTear.Physics.asmdef
        │   │   ├── BoxGreedyColliderJob.cs      # 3D Box-Greedy Merging + Physics LOD 2x2x2
        │   │   ├── VoxelMassPropertiesCalculator.cs # Теорема Штейнера: M, CoM, InertiaTensor
        │   │   ├── VoxelColliderBuildSystem.cs  # Генерация CompoundCollider + отложенный Dispose
        │   │   ├── VoxelCollisionImpactSystem.cs # ICollisionEventsJob + Velocity Follow-Through
        │   │   └── DebrisTierManagerSystem.cs   # Пирамида Tier A / Tier B / Tier C, FIFO и Sleep
        │   ├── Rendering/
        │   │   ├── VoxelTear.Rendering.asmdef
        │   │   ├── VoxelGpuPoolManager.cs       # Управление GraphicsBuffer пулами и Compute Scatter
        │   │   ├── VoxelGpuUploadSystem.cs      # Сбор грязных бриков -> staging -> Dispatch Compute
        │   │   └── MicroDebrisGpuSystem.cs      # Compute-симуляция 65,536 микро-вокселей Tier C
        │   ├── Gameplay/
        │   │   ├── VoxelTear.Gameplay.asmdef
        │   │   ├── FpsPlayerController.cs       # Перемещение, прыжок, прицел
        │   │   ├── PhysGrabberSystem.cs         # PD-захват обломков <= 150 кг
        │   │   ├── WeaponSystems.cs             # Кувалда, Дробовик (12 DDA-лучей), C4 + детонатор
        │   │   └── StressScannerHud.cs          # Переключение тепловизора напряжений + HUD телеметрия
        │   └── Sandbox/
        │       └── ProceduralSandboxGenerator.cs # Генератор 4 тестовых сооружений Полигона Сноса
        ├── Editor/
        │   └── VoxImporter/
        │       ├── VoxelTear.Editor.asmdef
        │       ├── VoxReader.cs                 # Бинарный RIFF-парсер (.vox v150/200)
        │       ├── VoxPrefabAsset.cs            # ScriptableObject со сжатыми данными моделей и графа
        │       └── VoxScriptedImporter.cs       # ScriptedImporter для *.vox файлов
        ├── Scenes/
        │   └── DemolitionSandbox.unity          # Основная сцена с SubScene для DOTS мира
        └── Tests/
            ├── EditMode/                        # Burst/NUnit тесты битовой математики, сплитов, .vox
            └── PlayMode/                        # Интеграционные тесты обрушений, коллайдеров и FPS
```

### Конфигурация `Packages/manifest.json` (Unity 6)

```json
{
  "dependencies": {
    "com.unity.entities": "1.4.3",
    "com.unity.entities.graphics": "1.4.16",
    "com.unity.physics": "1.4.3",
    "com.unity.burst": "1.8.21",
    "com.unity.collections": "2.5.1",
    "com.unity.mathematics": "1.3.2",
    "com.unity.render-pipelines.universal": "17.3.0",
    "com.unity.inputsystem": "1.14.2",
    "com.unity.ugui": "2.0.0",
    "com.unity.test-framework": "1.4.5"
  }
}
```
*(Примечание: целевой редактор — **Unity 6000.3 LTS** (6000.3.30f1). Изначально планировалась 6000.0 LTS, но к декабрю 2026 её свежие патчи доступны только с платной расширенной поддержкой, а Unity CLI отказал в установке 6000.0.87f1 для лицензии Personal. URP в Unity 6 — core-пакет, его версия жёстко привязана к редактору (`17.0.x` для `6000.0`; `17.2.x` — это уже Unity 6.2). Версии `com.unity.entities`, `com.unity.entities.graphics` и `com.unity.physics` должны быть согласованы через Unity Package Manager. При переходе на Unity 6.4+ Entities становится core-пакетом и его версия совпадает с версией редактора.)*

---

## 3. Диаграмма зависимостей этапов разработки (`M0` – `M7`)

```mermaid
flowchart LR
    M0["M0: Bootstrap Unity 6<br/>(DOTS + URP + asmdef)"] --> M1["M1: Voxel Brick Arena<br/>(Slab Pool + Material Blob)"]
    M1 --> M2["M2: Hybrid 3D DDA<br/>Raymarching (URP + Compute)"]
    M1 --> M3["M3: Unity Physics<br/>(Box-Greedy + Inertia Tensor)"]
    M2 --> M4["M4: Carving, Cavity BFS<br/>& 64-bit Island Splitting"]
    M3 --> M4
    M4 --> M5["M5: Macro-Stress Solver<br/>& Kinetic Impact (ICollisionEventsJob)"]
    M1 --> M6["M6: MagicaVoxel .vox<br/>ScriptedImporter & Baker"]
    M4 --> M7["M7: FPS Weapons,<br/>Stress HUD & Sandbox"]
    M5 --> M7
    M6 --> M7
```

---

## 4. Детальная декомпозиция этапов (`M0` – `M7`)

### Этап M0 — Bootstrap проекта Unity 6, URP и DOTS окружения
**Цель:** развернуть воспроизводимый проект без конфликтов версий пакетов и с включённым Burst/Unsafe.

- **M0.1 — Инициализация проекта и `Packages/manifest.json`:** создать каркас проекта Unity 6 (`6000.3 LTS`), установить пакеты DOTS (`Entities`, `Entities.Graphics`, `Unity.Physics`), `URP`, `InputSystem`, `TestFramework`.
- **M0.2 — Настройка модульных `.asmdef` сборок:** создать раздельные `Assembly Definition` (`Core`, `ECS`, `Destruction`, `Physics`, `Rendering`, `Gameplay`, `Editor`, `Tests`). Везде в runtime-ядре выставить `"allowUnsafeCode": true`, ссылки на `Unity.Burst`, `Unity.Collections`, `Unity.Mathematics`, `Unity.Entities`, `Unity.Physics`.
- **M0.3 — Конфигурация URP (`URP_VoxelAsset` и `URP_VoxelRenderer`):** включить `Forward+` (или `Forward` с поддержкой `DepthNormals`), `Soft Shadows` (4 каскада, разрешение `2048` или `4096`), `Depth Priming = Disabled` (обязательно выключить, чтобы `SV_Depth` в Raymarching корректно работал в `UniversalForward`!), включить `SRP Batcher`.
- **M0.4 — Базовая сцена и тестовая обвязка:** создать `DemolitionSandbox.unity` с `SubScene`, `Directional Light`, `Main Camera` и пустым EditMode-тестом для верификации `Unity Test Runner`.

**Критерий перехода к M1:** проект собирается без ошибок и предупреждений компилятора, Burst включён, пустой EditMode тест проходит, DOTS SubScene запускается в Play Mode.

---

### Этап M1 — Неуправляемое ядро памяти вокселей (`Global Brick Arena` & `Palette Blob`)
**Цель:** построить высокопроизводительное хранилище вокселей в неуправляемой памяти вне лимита `16 KB` архетипов ECS.

- **M1.1 — Битовая математика (`VoxelBitMath.cs`):** зафиксировать раскладку `bitIndex = y + (x << 3) + (z << 6)` в массиве `ulong Words[8]`, реализовать Burst-хелперы чтения/записи бита, извлечения 6 граничных срезов `8×8` (`ulong`) и быстрого сдвига масок.
- **M1.2 — Структуры бриков (`VoxelBrickData.cs`):** реализовать `BrickOccupancy64` (`64 байта`), `BrickMaterials512` (`512 байт`, упаковка 4×`uint8` в `uint`), ленивый `BrickDamage512`.
- **M1.3 — Глобальный Slab-аллокатор (`VoxelArena.cs`):** реализовать `VoxelArenaSingleton` с `UnsafeList<uint> MacroBrickIndices` (субаллокатор блоков переменной длины для макро-сеток OVV), `UnsafeList<BrickOccupancy64>`, `UnsafeList<BrickMaterials512>`, стек `UnsafeList<int> FreeBrickHandles` и механизмом реаллокации макро-сетки при расширении.
- **M1.4 — Палитра 256 материалов (`VoxelMaterialPalette.cs`):** определить `VoxelMaterialDef` и запечь `BlobAssetReference<VoxelMaterialTableBlob>` с 8 базовыми материалами (`Air`, `Glass`, `SoftWood`, `HardWood`, `Brick`, `Concrete`, `SteelRebar`, `BedrockAnchor`).
- **M1.5 — Компоненты ECS и Lifecycle (`VoxelVolumeComponents.cs`, `VoxelArenaLifecycleSystem.cs`):** описать `VoxelVolumeHeader`, `VoxelLocalBounds`, `[MaterialProperty]` компоненты и `IEnableableComponent` (`VoxelGpuDirty`, `VoxelIntegrityDirty`, `VoxelColliderDirty`).

**Проверка M1 (EditMode Unit Tests):**
1. Запись и чтение 100 000 вокселей по произвольным локальным координатам `O(1)`.
2. Освобождение 500 бриков в `FreeBrickHandles` и повторная аллокация без утечек (проверка через `Allocator.Persistent` Leak Detection).
3. Граничные срезы `±X, ±Y, ±Z` совпадают с эталонным повоксельным перебором.

---

### Этап M2 — Гибридный GPU Raymarching в URP + `Entities.Graphics`
**Цель:** рендерить сотни независимых вращающихся OVV со сквозными пробоинами, честными тенями и Voxel AO за `<= 2` Draw Calls.

- **M2.1 — GPU пулы и Compute Scatter (`VoxelGpuPoolManager.cs`, `ScatterDirtyBricks.compute`):** создать `GraphicsBuffer` буферы (`_GlobalMacroGridBuffer`, `_GlobalBrickOccupancyBuffer`, `_GlobalBrickMaterialBuffer`, `_GlobalBrickStressBuffer`, `_GlobalPaletteBuffer`) + staging-буфер обновлений. Написать Compute Shader `[numthreads(64, 1, 1)] ScatterBricks`.
- **M2.2 — Система синхронизации (`VoxelGpuUploadSystem.cs`, `VoxelBoundsSyncSystem.cs`):** сбор всех сущностей с включённым `VoxelGpuDirty`, копирование изменённых макро-сеток/бриков в staging-буфер, `Dispatch` Compute-ядра, пересчёт `LocalToWorld` / матриц прокси-куба под tight AABB (`VoxelLocalBounds`).
- **M2.3 — Ядро трассировки (`VoxelDDATraversal.hlsl`):** реализовать `IntersectRayAABB`, универсальный старт луча (перспектива + орто-проекция теней), 2-уровневый Amanatides & Woo 3D DDA (`8³` макро-шаг -> побитовый тест внутри `uint2` брика), расчёт нормали из `stepAxis`, запись `SV_Depth` под `UNITY_REVERSED_Z`, и 3-выборочный Voxel Edge AO.
- **M2.4 — Шейдер `VoxelObbRaymarch.shader` (4 URP прохода):** реализовать `UniversalForward` (PBR/Blinn + `GetMainLight(shadowCoord)` + короткий DDA-тест самозатенения + режим стресс-тепловизора), `ShadowCaster` (`Cull Front` + `ApplyShadowBias` + `SV_Depth`), `DepthOnly`, `DepthNormals`. Включить `UNITY_DOTS_INSTANCING_START`.

**Проверка M2 (PlayMode Visual Benchmark):**
Спавн `100` вращающихся в воздухе тестовых OVV с заранее проделанными сквозными отверстиями. Проверка:
- Прохождение света через сквозные отверстия на пол и соседние OVV (`ShadowCaster` работает корректно).
- Отсутствие артефактов отсечения при заходе камеры **внутрь** OBB-бокса здания (`Cull Front`).
- `Entities.Graphics` батчит все 100 OVV в 1–2 Draw Calls в Frame Debugger.

---

### Этап M3 — Физика OVV в Unity Physics (`3D Box-Greedy` + Инерция)
**Цель:** дать воксельным объектам стабильные динамические и статические физические коллайдеры с корректным центром масс.

- **M3.1 — Алгоритм `BoxGreedyColliderJob.cs`:** реализовать 3D побитовое слияние твёрдых вокселей по `Y -> X -> Z` в массив `BoxGeometry`.
- **M3.2 — Physics LOD (`2×2×2` Coarsening):** реализовать побитовое огрубление `8×8×8` брика до `4×4×4` (`ulong`) для объектов с `ActiveVoxelCount > 1024`.
- **M3.3 — Центр масс и тензор инерции (`VoxelMassPropertiesCalculator.cs`):** реализовать точный расчёт $M$, $\vec{C}$ и компонент тензора инерции $I_{xx..yz}$ по теореме Штейнера, передачу в `MassProperties` и `PhysicsMass.CreateDynamic`.
- **M3.4 — Система сборки и безопасной утилизации (`VoxelColliderBuildSystem.cs`):** по флагу `VoxelColliderDirty` собирать `CompoundCollider.Create(childInstances)`, обновлять `PhysicsCollider` и отправлять старый `BlobAssetReference<Collider>` в 2-кадровую очередь `DeferredDisposeQueue` (очистка в `OnDestroy`).

**Проверка M3 (EditMode + PlayMode):**
1. L-образный и Т-образный OVV падают и опрокидываются вокруг истинного центра масс (не вращаются вокруг `(0,0,0)`).
2. `BoxGreedyColliderJob` сжимает сплошную стену `32×32×4` (`4096` вокселей) в `1–4` `BoxGeometry`.
3. Стресс-тест 100 пересборок коллайдеров подряд проходит без ошибок `ObjectDisposedException` и утечек памяти.

---

### Этап M4 — Карвинг, процедурные маски трещин и сплиттинг островов (`Tier 0` + `Tier 1`)
**Цель:** мгновенно вырезать воксели с учётом материала и отрывать неподдерживаемые куски в отдельные физические тела.

- **M4.1 — Буфер команд урона и процедурные маски (`VoxelDamageCommand.cs`, `VoxelFractureMasks.cs`):** реализовать сферические/OBB/конусные кисти, 3D Worley-шум для рваного бетона, анизотропное масштабирование вдоль оси волокон для щепок дерева, генератор радиальных лучей-трещин для стекла.
- **M4.2 — Система применения урона (`VoxelDamageSystem.cs`):** вычитание энергии из вокселя/разрушение, снятие битов в `BrickOccupancy64`, взведение `VoxelGpuDirty`, `VoxelColliderDirty`, `VoxelIntegrityDirty`, спавн Tier C микро-кубиков.
- **M4.3 — Быстрый путь Tier 0 (`CavityBorderReconnectionJob.cs`):** сбор граничных соседей пробоины `borderSet`, локальный ограниченный BFS (`maxVisited = 1024`), отсекающий запуск полного Flood-Fill при мелких попаданиях.
- **M4.4 — Полный 64-битный Flood-Fill и CCL (`BitwiseFloodFillJob.cs`):** побитовое расширение связности от якорных вокселей внутри `ulong` колонок и между бриками, разметка несвязных компонент `detached = solid & ~stable` на отдельные острова.
- **M4.5 — Экстрактор островов (`IslandExtractionSystem.cs`):** перенос вокселей острова в новый Dynamic OVV с пересчётом `LocalTransform` к новому $\vec{C}$, наследованием $\vec{v} + \vec{\omega} \times \vec{r}$ и передачей остаточного импульса взрыва.
- **M4.6 — Пирамида обломков (`DebrisTierManagerSystem.cs`, `MicroDebrisGpuSystem.cs`):** разделение на Tier A (`> 12` вокс.), Tier B (`4–12` вокс., FIFO-лимит спящих), Tier C (`1–3` вокс., GPU-частицы `65,536` штук).

**Проверка M4:**
- Прострел одной пулей стены не запускает полный Flood-Fill (`CavityBorderReconnectionJob` возвращает `Connected`).
- Перебивание двух опор арки или обеих стоек навеса мгновенно отрывает верхнюю часть в падающее физическое тело, а стекло бьётся на острые осколки.

---

### Этап M5 — Солвер структурных нагрузок (`Tier 2/3`) и кинетический таран
**Цель:** устранить «синдром одного пикселя», добавить реалистичное обрушение перегруженных перекрытий, арматуру в бетоне и пробивание стен падающими плитами.

- **M5.1 — Построение макро-графа бриков (`MacroStressGraph`):** вычисление площади живого шва $A_{ij} \in [0..64]$ через `math.countbits(faceSliceA & faceSliceB)` и агрегированных масс/прочностей на брик `8×8×8`.
- **M5.2 — Солвер релаксации и критерий Мора—Кулона (`MacroStressSolverJob.cs`):** итерации Гаусса—Зейделя (`8–12` за кадр) по пробуждённым брикам, вычисление $F_n$ (сжатие/растяжение) и $F_t$ (сдвиг с трением $\mu$). При превышении предела — карвинг неровного шва разлома между бриками; при `stressRatio > 0.75` — передача в `_GlobalBrickStressBuffer`.
- **M5.3 — Бюджетировщик (`FrameBudgetScheduler.cs`):** ограничение тяжёлых сплитов и солвера по времени (`2.5 мс/кадр`) с переносом хвоста в `PendingSplitQueue` на следующий кадр (эффект каскадного обрушения).
- **M5.4 — Кинетические удары (`VoxelCollisionImpactSystem.cs`):** обработка `ICollisionEventsJob`, расчёт $E_{\text{impact}} = \frac{J_n^2}{2 m_{\text{reduced}}}$, асимметричный урон по твёрдости $H_A, H_B$ и механика **Velocity Follow-Through** (тяжёлая плита пробивает стеклянную крышу/деревянный сарай без упругого отскока).

**Проверка M5:**
- Подрыв 80% сечения бетонных колонн заставляет оставшиеся 20% трещать, светиться красным на стресс-сканере и разрушаться от сжатия под весом верхнего этажа.
- Стальная арматура внутри бетонной балки удерживает плиту на весу после срыва бетона.
- Падающая бетонная крыша проламывает стоящий ниже деревянный сарай.

---

### Этап M6 — Импортер MagicaVoxel (`.vox`) в Unity Editor и Baker в DOTS
**Цель:** дать возможность создавать здания и пропсы в MagicaVoxel и перетаскивать `.vox` файлы прямо на сцену Unity.

- **M6.1 — Бинарный парсер (`VoxReader.cs`):** чтение заголовка `'VOX '`, чанков `SIZE`, `XYZI`, `RGBA` (со смещением индекса `i - 1`), `MATL` (`DICT` параметры) и графа сцены `nTRN`, `nGRP`, `nSHP`.
- **M6.2 — Конвертация координат и тегов:** свозная переориентация `Z-Up -> Y-Up` (`(x, z, y)`), распаковка 1-байтной матрицы поворота `_r`, парсинг тегов узлов `[mat=...]`, `[anchor]`, `[dynamic]`.
- **M6.3 — `VoxScriptedImporter.cs` & `VoxPrefabAsset.cs`:** автоматическая генерация импортируемого ассета при сохранении `.vox` в папке `Assets/`.
- **M6.4 — `VoxAuthoring.cs` & `Baker<VoxAuthoring>`:** запекание в `BlobAssetReference<VoxBakedVolumeBlob>` и рантайм-система распаковки в `VoxelArena` при инициализации сущности.

**Проверка M6:** импорт тестового многосоставного `.vox` файла с поворотами узлов и тегами материалов корректно собирает OVV в SubScene с точным совпадением ориентации и физических свойств.

---

### Этап M7 — FPS-игрок, арсенал разрушения и Полигон Сноса
**Цель:** собрать играбельный интерактивный сэндбокс с инструментами сноса и 4 тестовыми конструкциями.

- **M7.1 — FPS-контроллер и захват обломков (`FpsPlayerController.cs`, `PhysGrabberSystem.cs`):** физический капсульный игрок + пружинный PD-захват динамических OVV массой `<= 150 кг` с возможностью броска.
- **M7.2 — Оружие и стресс-сканер (`WeaponSystems.cs`, `StressScannerHud.cs`):**
  - `1` **Кувалда** (ближний конусный/OBB удар + импульс).
  - `2` **Дробовик** (12 DDA-лучей в Burst с дробным карвингом и разлётом Tier C).
  - `3` **Заряды C4** (приклеивание к локальному вокселю OVV через `ParentEntity + LocalOffset`, каскадный подрыв по ПКМ с шагом `0.12 с`).
  - `4` **Стресс-сканер** (переключает глобальный shader keyword `_STRESS_DEBUG_ON`, выводит материал, массу и % нагрузки под прицелом).
- **M7.3 — Процедурный полигон (`ProceduralSandboxGenerator.cs`):** генерация при старте 4 конструкций: 2-этажный коттедж (бетон+арматура, кирпич, деревянные балки, окна), башня на 4 опорах рядом с деревянным сараем, каменный арочный мост (тест Мора—Кулона) и стенд калибровки 5 материалов.
- **M7.4 — Финальное профилирование:** прогон Unity Profiler при одновременном обрушении коттеджа серией из 4 C4, проверка бюджета `<= 16.6 мс` и отсутствия утечек памяти при перезапуске сцены.

---

## 4a. Статус этапов (на 2026-12-15)

| Этап | Код | Проверка вне Unity | Проверка в Unity |
| :--- | :--- | :--- | :--- |
| M0 | Готов: пакеты, asmdef, bootstrap URP/сцен | JSON и граф сборок | **Не выполнялась** (Unity не установлен) |
| M1 | Готов: битовая математика, арена, палитра, ECS-компоненты | Python: сбор битов, макро-аллокатор (фаззинг) | **Не выполнялась** |
| M2 | Готов: GPU-пулы, Compute Scatter, DDA-шейдер (4 прохода), стенд 100 OVV | Python-порт DDA: 0 расхождений на 20 000 лучей (`Tools/dda_fuzz.py`) | **Не выполнялась**; бюджет R1 не замерен |
| M3 | Готов: Box-Greedy + LOD, масса/инерция, сборка коллайдеров | Python: покрытие Box-Greedy, Штейнер, Якоби | **Не выполнялась** |
| M4–M7 | Не начаты | — | — |

---

## 5. Реестр архитектурных рисков (по итогам ревью плана)

| # | Риск | Где | Принятое решение / что проверить |
| :---: | :--- | :--- | :--- |
| R1 | `SV_Depth` отключает early-Z: задние грани крупных перекрывающихся OBB запускают DDA на каждом пикселе | M2 | Использовать консервативную глубину (`SV_DepthGreaterEqual` при `UNITY_REVERSED_Z`); рассмотреть `Cull Back` + переключение на `Cull Front` только когда камера внутри OBB. **Замерить бюджет на 100 OVV сразу после M2.3, до начала M3.** |
| R2 | Полная пересборка `CompoundCollider` крупного статичного здания (тысячи боксов) после каждого попадания | M3/M4 | Коллайдер по частям (на брик или кластер бриков), пересборка только грязных частей |
| R3 | Сеть пружин только с трансляционными степенями свободы не передаёт изгибающий момент; 8–12 итераций при локальном пробуждении медленно передают нагрузку по высоте | M5 | Тёплый старт смещений, пробуждение вдоль всей колонны нагрузки; проверить поведение консоли и арки на прототипе до интеграции |
| R4 | `maxVisited = 1024` в Tier 0 мал для пробоин кувалды/C4 → почти всегда уходит в полный Flood-Fill | M4 | Лимит пропорционален размеру полости; замерить долю отсечённых случаев |
| R5 | `VoxelArena` на `UnsafeList` вне ECS safety system: реаллокация во время джобов инвалидирует указатели | M1 | Рост пулов только в начале кадра на главном потоке; единый `JobHandle` арены для всех читателей/писателей |
| R6 | Стресс загружается в GPU только вместе с грязными бриками | M5 | Отдельный канал загрузки `_GlobalBrickStressBuffer` |
| R7 | Не запланированы: контроллер персонажа для Unity Physics, огонь (`Flammability`), звук, сохранения/стриминг | M7+ | Контроллер — пакет Unity Character Controller или своя капсула; остальное — вне объёма прототипа |

---

## 6. Реестр всей документации

1. [01_ARCHITECTURE_AND_DOTS_ECS.md](01_ARCHITECTURE_AND_DOTS_ECS.md) — Модель OVV, `VoxelArena`, битовая индексация бриков, ECS-компоненты, `IEnableableComponent`, таблица 256 материалов и порядок систем.
2. [02_HYBRID_RAYMARCHING_URP.md](02_HYBRID_RAYMARCHING_URP.md) — `Cull Front` OBB-прокси, расчёт VRAM пулов, Compute Scatter upload, двухуровневый 3D DDA, Voxel AO и 4 прохода URP HLSL с `SV_Depth`.
3. [03_DESTRUCTION_AND_STRESS_SOLVER.md](03_DESTRUCTION_AND_STRESS_SOLVER.md) — Маски разрушения материалов, локальный Cavity BFS, 64-битный Flood-Fill + CCL, макро-солвер напряжений Мора—Кулона и `FrameBudgetScheduler`.
4. [04_UNITY_PHYSICS_AND_DEBRIS.md](04_UNITY_PHYSICS_AND_DEBRIS.md) — 3D Box-Greedy Merging, Physics LOD `2×2×2`, теорема Штейнера (CoM & Inertia), `CompoundCollider`, ударный урон `ICollisionEventsJob` и пирамида Tier A/B/C.
5. [05_VOX_IMPORTER_WEAPONS_AND_SANDBOX.md](05_VOX_IMPORTER_WEAPONS_AND_SANDBOX.md) — Парсер `.vox` (`SIZE`/`XYZI`/`RGBA`/`MATL`/`nTRN`), конвертация `Z-Up -> Y-Up`, FPS/PhysGrabber, Кувалда/Дробовик/C4/Сканер и Полигон Сноса.
