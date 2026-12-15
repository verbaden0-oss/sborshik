# 02. Гибридный GPU Raymarching в URP (`OBB Proxy + 3D DDA`)

## 1. Принцип OBB-Proxy + `Cull Front` и батчинг

Традиционный полигональный мешинг (даже Greedy Meshing) при каждом взрыве требует перестройки и перезагрузки вершинных/индексных буферов на GPU и не даёт бесплатного попиксельного самозатенения вокселей.

Мы используем **гибридную схему как в *Teardown***:
1. Каждая ECS-сущность OVV рендерится как обычный **единичный куб** `[-0.5, 0.5]^3` (36 индексов, 8 вершин) с одним общим материалом `VoxelObbRaymarch.mat`.
2. `Entities.Graphics` (`BatchRendererGroup`) объединяет все сотни/тысячи видимых OVV в **1–2 Draw Calls**!
3. Шейдер читает метаданные конкретного OVV из `UNITY_DOTS_INSTANCED_PROP` (`_OvvGridMeta`, `_OvvTightBoundsMin`, `_OvvTightBoundsSize`, `_OvvGridOrigin`).

### Математическое обоснование `Cull Front` (рендеринг задних граней)
Если рендерить передние грани (`Cull Back`), то как только камера заходит **внутрь** габаритного бокса OVV (например, игрок вошёл в дверной проём здания или стоит под крышей), передние грани OBB оказываются позади ближней плоскости отсечения (`near plane`), и весь дом мгновенно исчезает!

При **`Cull Front`** (отрисовка только **задних граней** OBB с выключенным ранним `ZWrite` до фрагментного теста или через `SV_Depth`):
- Пока камера снаружи или **внутри** OBB, её взгляд всегда упирается в задние грани ограничивающего параллелепипеда.
- Во фрагментном шейдере мы запускаем аналитическое пересечение луча камеры с локальным AABB (`IntersectRayAABB(rayOriginLocal, rayDirLocal, boxMin, boxMax)`), которое возвращает `(tNear, tFar)`:
  - Начало трассировки: `tStart = max(tNear, 0.001)`.
  - Если `tStart >= tFar`, пиксель отбрасывается (`discard` / `clip(-1)`).
  - **Обязательно для URP:** в `URP_VoxelRenderer.asset` необходимо выставить **`Depth Priming Mode = Disabled`**, так как шейдер записывает точную глубину поверхности вокселя через `out float outDepth : SV_Depth`.

---

## 2. Схема глобальных GPU-буферов и расчёт видеопамяти (VRAM)

Все буферы создаются синглтоном `VoxelGpuPoolManager` (на базе `GraphicsBuffer(GraphicsBuffer.Target.Structured, ...)`), привязываются глобально (`Shader.SetGlobalBuffer`) один раз и обновляются точечно.

| Имя буфера в HLSL | Тип элемента | Вместимость (по умолчанию) | Размер VRAM | Назначение |
| :--- | :--- | :---: | :---: | :--- |
| `_GlobalMacroGridBuffer` | `uint` (4 байта) | `262,144` слотов | `1.0 МБ` | Индексы бриков всех OVV (`0xFFFFFFFF` = воздух) |
| `_GlobalBrickOccupancyBuffer` | `uint2` (`8×uint2` = `64` байта/брик) | `65,536` непустых бриков | `4.0 МБ` | 512-битная маска занятости брика (`8×8×8`) |
| `_GlobalBrickMaterialBuffer` | `uint` (`128×uint` = `512` байт/брик) | `65,536` непустых бриков | `32.0 МБ` | Упакованные `uint8` ID материалов (4 вокселя в `uint`) |
| `_GlobalBrickStressBuffer` | `float` (`4` байта/брик) | `65,536` непустых бриков | `0.25 МБ` | Нормализованное напряжение `[0..1]` для Стресс-сканера |
| `_GlobalPaletteBuffer` | `GpuMaterialEntry` (`16` байт) | `256` материалов | `4 КБ` | `Albedo (RGBA)`, `Roughness`, `Metallic`, `Emissive`, `Flags` |
| **ИТОГО VRAM** | — | **`33.5 млн` активных вокселей** | **`~37.3 МБ`** | Менее 1% памяти современных видеокарт! |

*(При росте сцены выше `65,536` активных бриков пул динамически переаллоцируется с шагом ×1.5 в начале кадра.)*

---

## 3. Дифференциальный Compute Scatter Upload (`ScatterDirtyBricks.compute`)

Перезаливать `36 МБ` с CPU на GPU каждый кадр недопустимо. Вместо этого `VoxelGpuUploadSystem` собирает только брики с флагом изменения и отправляет их через единый кольцевой staging-буфер.

> **Реализация M2:** вместо одного общего формата используются **два ядра** — `ScatterMacroSlots` (пары `uint2(slot, value)`) и `ScatterBricks` (заголовок `{dstBrickIndex, stress}` + 8×`uint2` занятости + 128×`uint` материалов на брик). Так пустые слоты макро-сетки не тянут за собой 576 байт staging-данных, а лимит в 65 535 групп на dispatch обходится пачками со смещением `_BrickUploadBase`. При росте CPU-пулов GPU-пулы пересоздаются с шагом ×1.5 и все объёмы перезагружаются. Сбор данных — Burst-джоб `GatherVolumesJob`; в M2 объём загружается целиком, пообриковый dirty-трекинг — в M4. Буферы и ссылки на ресурсы: `VoxelGpuPoolManager`, `Resources/VoxelRenderSettings.asset`.

### Формат пакета обновления (исходный проект)
```csharp
[StructLayout(LayoutKind.Sequential)]
public struct DirtyBrickUploadJobData
{
    public uint DstBrickIndex;     // Куда писать в _GlobalBrickOccupancyBuffer / MaterialBuffer
    public uint MacroSlotIndex;    // Индекс в _GlobalMacroGridBuffer (или 0xFFFFFFFF, если не менялся)
    public uint MacroNewValue;     // Новое значение слота макро-сетки
    public uint Pad;
    // + 64 байта occupancy + 512 байт materials в параллельных staging буферах
}
```

### Код Compute-ядра (`ScatterDirtyBricks.compute`)

```hlsl
#pragma kernel ScatterBricks

struct DirtyBrickHeader
{
    uint dstBrickIndex;
    uint macroSlotIndex;
    uint macroNewValue;
    float stressValue;
};

StructuredBuffer<DirtyBrickHeader> _UploadHeaders;
StructuredBuffer<uint2>            _StagingOccupancy; // 8 uint2 на каждый dirty-брик
StructuredBuffer<uint>             _StagingMaterials; // 128 uint на каждый dirty-брик
uint _DirtyBrickCount;

RWStructuredBuffer<uint>  _GlobalMacroGridBuffer;
RWStructuredBuffer<uint2> _GlobalBrickOccupancyBuffer;
RWStructuredBuffer<uint>  _GlobalBrickMaterialBuffer;
RWStructuredBuffer<float> _GlobalBrickStressBuffer;

// 1 группа = 1 брик (64 потока копируют параллельно: 8 потоков occupancy + все 64 потока по 2 uint материалов)
[numthreads(64, 1, 1)]
void ScatterBricks(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID)
{
    uint dirtyIdx = groupId.x;
    if (dirtyIdx >= _DirtyBrickCount) return;

    DirtyBrickHeader hdr = _UploadHeaders[dirtyIdx];
    uint tid = localId.x;

    // 1. Поток 0 обновляет указатель в макро-сетке и стресс брика
    if (tid == 0)
    {
        if (hdr.macroSlotIndex != 0xFFFFFFFFu)
            _GlobalMacroGridBuffer[hdr.macroSlotIndex] = hdr.macroNewValue;

        if (hdr.dstBrickIndex != 0xFFFFFFFFu)
            _GlobalBrickStressBuffer[hdr.dstBrickIndex] = hdr.stressValue;
    }

    if (hdr.dstBrickIndex == 0xFFFFFFFFu) return;

    // 2. Потоки 0..7 копируют 8 слов uint2 (64 байта occupancy)
    if (tid < 8)
    {
        _GlobalBrickOccupancyBuffer[hdr.dstBrickIndex * 8u + tid] =
            _StagingOccupancy[dirtyIdx * 8u + tid];
    }

    // 3. Все 64 потока копируют по 2 слова uint (128 uint = 512 байт материалов)
    uint srcMatBase = dirtyIdx * 128u;
    uint dstMatBase = hdr.dstBrickIndex * 128u;
    _GlobalBrickMaterialBuffer[dstMatBase + tid]      = _StagingMaterials[srcMatBase + tid];
    _GlobalBrickMaterialBuffer[dstMatBase + tid + 64] = _StagingMaterials[srcMatBase + tid + 64];
}
```

**Производительность:** обновление даже `500` повреждённых бриков за один мощный взрыв (`288 КБ`) занимает на GPU **`< 0.03 мс`**.

---

## 4. Алгоритм 2-уровневого 3D DDA (`VoxelDDATraversal.hlsl`)

### Шаг 1: Универсальное вычисление луча (Perspective + Ortho Shadows!)
Частая ошибка в URP — использовать `_WorldSpaceCameraPos` в `ShadowCaster`. В каскадах направленного света (`Directional Light`) камера теней ортографическая (`unity_OrthoParams.w == 1.0`), поэтому все лучи параллельны:

```hlsl
void GetWorldRay(float3 positionWS, out float3 rayOriginWS, out float3 rayDirWS)
{
    if (unity_OrthoParams.w > 0.5)
    {
        // Ортографическая проекция (каскадные тени)
        // Вектор взгляда камеры направлен вдоль -Z матрицы вида (UNITY_MATRIX_V[2].xyz в инвертированной оси)
        float3 orthoForward = -normalize(UNITY_MATRIX_V[2].xyz);
        rayDirWS = orthoForward;
        // Откатываем начало луча далеко назад от задней грани OBB, чтобы пересечь переднюю грань AABB
        rayOriginWS = positionWS - rayDirWS * 1000.0;
    }
    else
    {
        rayOriginWS = GetCameraPositionWS();
        rayDirWS = normalize(positionWS - rayOriginWS);
    }
}
```

### Шаг 2: Перевод луча в локальную сетку вокселей OVV
Используя `UNITY_MATRIX_I_M` (из матрицы инстанса DOTS):
1. Переводим `rayOriginWS` и `rayDirWS` в локальное пространство объекта (`TransformWorldToObject` / `TransformWorldToObjectDir`), сдвигаем на `-_OvvGridOrigin.xyz`, делим на `voxelSize` -> получаем координаты в единицах вокселей `[0 .. VoxelDims]`.
2. Вычисляем `IntersectRayAABB(roVox, rdVox, tightMinVox, tightMaxVox, tEnter, tExit)`.
3. Для перспективной камеры зажимаем `tStart = max(tEnter, 0.0)`. Если `tStart >= tExit`, делаем `clip(-1)`.

### Шаг 3: Двухуровневый Amanatides & Woo 3D DDA
1. **Макро-уровень (`8×8×8` брики):**
   - Вычисляем текущий брик `brickPos = clamp(floor(pos / 8.0), 0, brickDims - 1)` и стандартные DDA-переменные `stepDir`, `tDeltaBrick`, `tMaxBrick`.
   - Читаем `brickHandle = _GlobalMacroGridBuffer[macroOffset + bx + brickDims.x * (by + brickDims.y * bz)]`.
   - Если `brickHandle == 0xFFFFFFFFu`: **мгновенно прыгаем к следующему брику** (шагаем минимальную компоненту `tMaxBrick`, обновляем `brickPos` и `lastStepAxis`).
2. **Микро-уровень (внутри непустого `8×8×8` брика):**
   - Входим в брик в точке `entryPos = roVox + rdVox * tCurrent`, пересчитываем локальную координату `voxPos = clamp(floor(entryPos) - brickPos * 8, 0, 7)`.
   - Запускаем внутренний DDA максимум на `24` шага (`8+8+8` диагональ брика):
     - Проверяем бит занятости в `_GlobalBrickOccupancyBuffer[brickHandle * 8 + voxPos.z]` (`uint2` = 64 бита, `bit = voxPos.y + (voxPos.x << 3)`):
       ```hlsl
       bool IsVoxelSolid(uint brickHandle, int3 localV)
       {
           uint2 slice = _GlobalBrickOccupancyBuffer[brickHandle * 8u + (uint)localV.z];
           uint bit = (uint)localV.y + ((uint)localV.x << 3);
           uint word = (bit < 32u) ? slice.x : slice.y;
           return ((word >> (bit & 31u)) & 1u) != 0u;
       }
       ```
     - **При попадании (`IsVoxelSolid == true`):**
       - Точная локальная нормаль известна **без градиентов** из оси последнего шага:
         `normalOS = (stepAxis == 0) ? float3(-stepDir.x, 0, 0) : ((stepAxis == 1) ? float3(0, -stepDir.y, 0) : float3(0, 0, -stepDir.z));`
       - Читаем `matId` из `_GlobalBrickMaterialBuffer[brickHandle * 128u + (idx >> 2)]`.
       - Точная позиция попадания в вокселях: `hitPosVox = roVox + rdVox * tVoxelHit`.
       - Прерываем трассировку!

### Шаг 4: Быстрый Voxel Edge Ambient Occlusion (AO)
Вокруг точки попадания на грани (с UV на грани `(u, v) ∈ [0..1]^2` внутри вокселя) проверяем соседние воксели на 1 шаг вперёд по нормали (`hitVoxel + int3(normalOS)`) в двух касательных направлениях `t1, t2`:
- 2 боковых соседа (`side1`, `side2`) + 1 угловой (`corner`) в каждом из 4 углов грани -> стандартная кривая воксельного AO (`0..3` окклюдера -> `1.0, 0.78, 0.58, 0.38`), билинейно интерполированная по `(u, v)` на самой грани вокселя!
- Так как большинство соседей лежат внутри того же `brickHandle`, проверка занимает считанные такты GPU, а здания моментально приобретают глубину и объём в углах!

### Реализация M2: пространства и выбор ячейки
- Прокси-куб масштабируется под tight AABB через `PostTransformMatrix` (считает `VoxelBoundsSyncSystem`). Во фрагменте мировой луч переводится `мир → куб (матрица инстанса) → локальное OVV → сетка`; все переходы аффинные с согласованным масштабом направления, поэтому параметр `t` везде равен мировой дистанции, и `hitWS = originWS + dirWS * t`.
- Ячейка (брик/воксель) на границе выбирается в точке, сдвинутой **вдоль самого луча** на `1e-4` вокселя по главной оси (`VT_CellAfter`). Сдвиг по осям независимо (`floor(p + stepDir * eps)`) уводил побочную ось в соседнюю ячейку при почти одновременном пересечении двух граней — найдено фаззингом Python-порта (0 расхождений на 20 000 случайных лучей после исправления).
- Камерные проходы пишут **консервативную глубину** (`SV_DepthGreaterEqual` при reversed-Z): попадание всегда ближе задней грани прокси, поэтому ранний Z-тест сохраняется (риск R1). `ShadowCaster` пишет обычный `SV_Depth` (bias может сдвинуть глубину дальше грани).
- `ShadowCaster` для направленного света стартует луч на `256 м` позади фрагмента вдоль `-_LightDirection` (вместо `unity_OrthoParams`, который в проходе теней не описывает камеру света); для точечных/прожекторов — из `_LightPosition`.

### Шаг 5: Запись `SV_Depth` под `UNITY_REVERSED_Z`

```hlsl
float4 clipPos = TransformWorldToHClip(hitPosWS);
#if defined(UNITY_REVERSED_Z)
    outDepth = clipPos.z / clipPos.w;
#else
    outDepth = (clipPos.z / clipPos.w) * 0.5 + 0.5;
#endif
```

---

## 5. Спецификация 4 проходов `VoxelObbRaymarch.shader`

1. **`UniversalForward` (`LightMode = "UniversalForward"`):**
   - `Cull Front`, `ZWrite On`, `ZTest LEqual`.
   - Прагмы: `#pragma multi_compile_instancing`, `#pragma multi_compile _ DOTS_INSTANCING_ON`, `#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN`, `#pragma multi_compile _ _SHADOWS_SOFT`, `#pragma multi_compile _ _STRESS_DEBUG_ON`, `#pragma target 4.5`.
   - Блок DOTS Instancing:
     ```hlsl
     #ifdef UNITY_DOTS_INSTANCING_ENABLED
         UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
             UNITY_DOTS_INSTANCED_PROP(float4, _OvvGridMeta)
             UNITY_DOTS_INSTANCED_PROP(float4, _OvvTightBoundsMin)
             UNITY_DOTS_INSTANCED_PROP(float4, _OvvTightBoundsSize)
             UNITY_DOTS_INSTANCED_PROP(float4, _OvvGridOrigin)
         UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)
     #endif
     ```
   - Освещение: PBR-оценка по `GetMainLight(shadowCoord)` + Voxel Edge AO + опциональный короткий локальный DDA-луч к солнцу на `16` вокселей (для идеальной контактной резкости теней на `10 см` деталях) + наложение тепловой карты `_GlobalBrickStressBuffer[brickHandle]` (`зелёный -> жёлтый -> красный`) при активном `#ifdef _STRESS_DEBUG_ON`.
2. **`ShadowCaster` (`LightMode = "ShadowCaster"`):**
   - `Cull Front`, `ZWrite On`, `ColorMask 0`.
   - Запускает облегчённый 3D DDA (без чтения `MaterialBuffer` и расчёта AO — только маска занятости `Occupancy`!).
   - При попадании смещает `hitPosWS = ApplyShadowBias(hitPosWS, normalWS, _LightDirection)` и выводит `outDepth` (`SV_Depth`). При промахе делает `clip(-1)`.
   - Результат: пробитые в воксельной стене дыры от дробовика и C4 **в реальном времени отбрасывают лучи солнечного света на пол внутри помещения**!
3. **`DepthOnly` (`LightMode = "DepthOnly"`):**
   - `Cull Front`, `ZWrite On`, `ColorMask R`. Облегчённый DDA только для записи точной воксельной глубины в пре-пасс/текстуру глубины URP.
4. **`DepthNormals` (`LightMode = "DepthNormals"`):**
   - `Cull Front`, `ZWrite On`. Выводит упакованную мировую нормаль `PackNormalOctRectEncode(normalWS)` и `outDepth`, что автоматически включает нативную поддержку **URP Screen Space Ambient Occlusion (SSAO)** и корректного тумана/пост-обработки.
