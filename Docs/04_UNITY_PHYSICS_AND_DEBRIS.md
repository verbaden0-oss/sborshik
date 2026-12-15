# 04. Физика обломков (`Unity Physics`), коллайдеры и пирамида Debris

После отделения острова от статического здания в `IslandExtractionSystem` необходимо за доли миллисекунды превратить его воксели в физически корректное твёрдое тело (`PhysicsCollider`, `PhysicsMass`, `PhysicsVelocity`), способное падать, кувыркаться и разрушать преграды на своём пути.

---

## 1. Быстрая генерация коллайдеров (`BoxGreedyColliderJob`)

**Фундаментальное правило Unity Physics:** динамические твёрдые тела **не могут** использовать вогнутые треугольные сетки (`MeshCollider`), а передача тысяч отдельных `BoxCollider` без слияния убивает Broadphase/Narrowphase за 1 кадр.

Мы используем **побитовое 3D-слияние в минимальный набор `BoxGeometry` (`3D Box-Greedy Merging`)** с упаковкой в `CompoundCollider`.

### Алгоритм 3D Box-Greedy Merging (Burst Job)
1. Копируем все активные `BrickOccupancy64` объекта во временный плотный битовый массив `RemainingOccupancy` (`Allocator.TempJob`).
2. Итерируем по координатам бриков `(bz, bx, by)` и локальным вокселям `(z, x, y)`:
   - Находим первый ненулевой бит в `ulong` через `math.tzcnt(word)` (`y0`).
   - **Расширение по `+Y`:** считаем длину непрерывного сегмента `1`-бит начиная с `y0` через `math.tzcnt(~(word >> y0))` (ограничивая выходом за `VoxelDims.y`). Строим вертикальную маску `maskY` (переходя и в следующий брик вверх, если `y0 + lenY` доходит до границы брика).
   - **Расширение по `+X`:** проверяем соседние колонки `(x + dx, z)`: пока `(col & maskY) == maskY`, увеличиваем `lenX`.
   - **Расширение по `+Z`:** проверяем весь прямоугольник `dx ∈ [0..lenX-1]` в следующем `z + dz`: пока у всех колонок `(col & maskY) == maskY`, увеличиваем `lenZ`.
   - **Очистка:** обнуляем биты параллелепипеда `[x0..x0+lenX, y0..y0+lenY, z0..z0+lenZ]` в `RemainingOccupancy`.
   - **Эмиссия бокса:**
     ```csharp
     float3 sizeMeters = new float3(lenX, lenY, lenZ) * voxelSize;
     float3 centerLocal = (new float3(x0, y0, z0) + new float3(lenX, lenY, lenZ) * 0.5f) * voxelSize - gridOriginOffset;
     boxes.Add(new BoxGeometry {
         Center = centerLocal,
         Orientation = quaternion.identity,
         Size = sizeMeters,
         BevelRadius = math.min(0.01f, voxelSize * 0.1f) // Микро-фаска против зацепов!
     });
     ```

> **Реализация M3 (`VoxelBoxGreedy`, `VoxelColliderBuildSystem`):** слияние идёт по плотной байтовой сетке с раскладкой `y + dims.y·(x + dims.x·z)` (колонки Y непрерывны в памяти); сетка распаковывается из бриков через `tzcnt` по словам занятости. Корректность (точное покрытие без пересечений) проверена фаззингом. Сборка — один Burst `IJobParallelFor` на все грязные OVV: масса/инерция → Box-Greedy (+LOD) → `BoxCollider` (1 бокс) или `CompoundCollider`. Флаг `VoxelVolumeFlags.NoCollider` — объём только для рендера (стенды).

### Physics LOD (`2×2×2` Coarsening) для крупных обломков (`> 1024` вокселей)
Если обваливается целая стена (`20,000` вокселей) с мелкой фактурой кирпича/окон, точное `10 см` слияние может выдать `400+` боксов.
При **`ActiveVoxelCount > 1024`** включается автоматический Physics LOD `2×2×2`:
- Каждые `2×2×2` вокселя объединяются побитовым `OR`:
  - `8×8×8` брик сжимается в `4×4×4` сетку (`64` бита — **всего одно слово `ulong` на весь брик!**) за 6 побитовых операций сдвига и `OR`!
- По сжатой `4×4×4` маске запускается тот же `BoxGreedyColliderJob` с `effectiveVoxelSize = voxelSize * 2.0f`.
- **Эффект:** количество `BoxGeometry` внутри `CompoundCollider` падает в **`6–8 раз`**, а визуальный рендер по-прежнему остаётся точным до `10 см`!
- **Побочный эффект (ожидаемый):** OR закрывает физически все дыры мельче 2 вокселей — на шумной стене 64×48×4 с 8% пустот слияние даёт 1 бокс вместо 1340. Сквозь пулевые отверстия крупного обломка не пролезет ни игрок, ни мелкий мусор.

### Сборка `CompoundCollider` и безопасная утилизация (`DeferredColliderBlobDisposalSystem`)

```csharp
// Сборка в Unity.Physics:
var childInstances = new NativeArray<CompoundCollider.ColliderBlobInstance>(boxes.Length, Allocator.Temp);
for (int i = 0; i < boxes.Length; i++)
{
    childInstances[i] = new CompoundCollider.ColliderBlobInstance
    {
        Collider = Unity.Physics.BoxCollider.Create(boxes[i]),
        CompoundFromChild = RigidTransform.identity
    };
}
BlobAssetReference<Collider> newCompound = CompoundCollider.Create(childInstances);
// Индивидуальные дочерние BoxCollider'ы больше не нужны, если CompoundCollider скопировал их данные:
for (int i = 0; i < childInstances.Length; i++) childInstances[i].Collider.Dispose();
childInstances.Dispose();
```

> **Критически важно (избежание утечек и падений):**
> 1. Запрещено вызывать `oldCollider.Dispose()` немедленно во время `SimulationSystemGroup`, если на него ещё ссылаются кэши контактов прошлого шага `FixedStepSimulationSystemGroup`.
> 2. Старый `BlobAssetReference<Collider>` помещается в `DeferredColliderBlobDisposalSystem` с пометкой `DisposeAfterFrame = frameCount + 2`.
> 3. При уничтожении сущности или закрытии мира (`OnDestroy`) все активные `PhysicsCollider.Value` и вся отложенная очередь принудительно освобождаются (`.Dispose()`).

---

## 2. Точный Центр Масс, Тензор Инерции и Наследование Скорости

### Расчёт по теореме Штейнера (`VoxelMassPropertiesCalculator`)
Для каждого твёрдого вокселя $v \in \mathcal{I}$ со стороной $s = 0.1\text{ м}$, плотностью $\rho_v = \text{Material}[\text{matId}].\text{Density}$ и локальным центром $\vec{p}_v$:

1. **Масса и Центр Масс ($\vec{C}$):**
   $$m_v = \rho_v \cdot s^3, \qquad M = \sum_{v \in \mathcal{I}} m_v, \qquad \vec{C} = \frac{1}{M} \sum_{v \in \mathcal{I}} m_v \vec{p}_v$$
2. **Тензор инерции относительно $\vec{C}$ (через $\vec{r}_v = \vec{p}_v - \vec{C}$):**
   $$I_{xx} = \sum m_v \left(\frac{s^2}{6} + r_y^2 + r_z^2\right), \quad I_{yy} = \sum m_v \left(\frac{s^2}{6} + r_x^2 + r_z^2\right), \quad I_{zz} = \sum m_v \left(\frac{s^2}{6} + r_x^2 + r_y^2\right)$$
   $$I_{xy} = -\sum m_v r_x r_y, \quad I_{xz} = -\sum m_v r_x r_z, \quad I_{yz} = -\sum m_v r_y r_z$$
3. **Передача в `Unity.Physics`:**
   - **Реализация M3:** центр масс задаётся смещением `MassDistribution.Transform.pos = C` в `PhysicsMass` — Unity Physics вращает тело вокруг него, а пивот сущности и рендер не сдвигаются. Перенос пивота в ЦМ (вариант ниже) остаётся опцией для `IslandExtractionSystem` (M4). Суммы накапливаются в `double`; формулы Штейнера и вращения Якоби сверены с прямым расчётом (ошибка ~1e-11).
   - (Исходный вариант) В `VoxelLocalBounds.GridOriginOffset` записывается вектор $\vec{C}$ (так что в локальной системе координат нового Dynamic OVV точка `(0,0,0)` совпадает строго с центром масс!).
   - Диагонализируем симметричную $3\times 3$ матрицу инерции $I$ методом Якоби (`4–6` вращений в Burst) для получения главных осей (`InertiaOrientation` `quaternion`) и главных моментов (`InertiaTensor` `float3`), либо передаём диагональ напрямую, если асимметрия мала:
   - **Важно:** в `Unity.Physics` поле `MassDistribution.InertiaTensor` задаётся **для единичной массы** — `PhysicsMass.CreateDynamic` сам умножает его на `totalMass`. Поэтому главные моменты, посчитанные по формулам выше (уже содержащие $m_v$), обязательно делим на $M$, иначе инерция будет завышена в $M$ раз:
     ```csharp
     var massProps = new MassProperties
     {
         MassDistribution = new MassDistribution
         {
             Transform = new RigidTransform(inertiaOrientation, float3.zero), // CoM уже в (0,0,0) локально!
             InertiaTensor = principalInertia / totalMass // тензор на единицу массы!
         },
         Volume = activeVoxelCount * (s * s * s),
         AngularExpansionFactor = newCompound.Value.MassProperties.AngularExpansionFactor
     };
     PhysicsMass dynMass = PhysicsMass.CreateDynamic(massProps, totalMass);
     ```

### Бесшовный перенос позы и скорости при отколе острова
Когда остров $\mathcal{I}$ вырезается из родительского OVV $P$:
1. Мировая позиция нового центра масс:
   $$\vec{P}_{\text{child}} = \vec{P}_P + R_P \cdot (\vec{C}_{\mathcal{I},\text{grid}} - \vec{O}_{\text{origin},P}), \qquad R_{\text{child}} = R_P$$
   *(Где $\vec{O}_{\text{origin},P}$ — `GridOriginOffset` родителя. Благодаря этому в кадр сплита обломок визуально **не сдвигается ни на долю миллиметра**, но сразу начинает вращаться вокруг собственного центра масс!)*
2. Наследование скорости движущегося родителя + импульс взрыва:
   $$\vec{v}_{\text{child}} = \vec{v}_P + \vec{\omega}_P \times (\vec{P}_{\text{child}} - \vec{P}_P) + \frac{\vec{J}_{\text{blast}}}{M_{\mathcal{I}}}, \qquad \vec{\omega}_{\text{child}} = \vec{\omega}_P$$

---

## 3. Взаимный кинетический урон (`VoxelCollisionImpactSystem`)

Тяжёлый обвалившийся кусок бетонной стены должен пробивать крышу деревянного сарая и бить стёкла, а не отскакивать от них, как резиновый мяч.

### Конвейер `ICollisionEventsJob` (в `FixedStepSimulationSystemGroup`)
1. Подписываемся на `CollisionEvent` из `SimulationSingleton` сразу после шага `Unity Physics`.
2. Для каждого столкновения `(EntityA, EntityB)` вызываем `var details = collisionEvent.CalculateDetails(ref physicsWorld)`:
   - `float impulseMag = details.EstimatedImpulse;` ($\text{Н}\cdot\text{с}$).
   - `float3 contactPoint = details.AverageContactPointPosition;`
3. Фильтруем фоновый шум: вычисляем приведённую массу $m_{\text{red}} = \frac{1}{\text{invMass}_A + \text{invMass}_B}$ (если оба статичные — пропускаем) и энергию удара:
   $$E_{\text{impact}} = \frac{J_n^2}{2 m_{\text{red}}}$$
   Если $E_{\text{impact}} < 35\text{ Дж}$, игнорируем (тела просто лежат или слегка трутся).
4. **Асимметричное распределение урона по твёрдости ($H_A, H_B$):**
   Определяем материал ближайшего вокселя в точке `contactPoint` для тела A и тела B:
   $$E_{\text{to } A} = E_{\text{impact}} \cdot \frac{H_B}{H_A + H_B}, \qquad E_{\text{to } B} = E_{\text{impact}} \cdot \frac{H_A}{H_A + H_B}$$
   *Пример:* падающий бетонный блок ($H_A = 420$) бьёт по стеклянному фонарю ($H_B = 15$): стекло получает $96.5\%$ энергии и разлетается вдребезги, а блок остаётся практически целым!
5. **Механика «Velocity Follow-Through» (проламывание без отскока):**
   Если на данном шаге для тела B сработало разрушение вокселей в точке контакта (`E_to_B > H_B`), тяжёлое проламывающее тело A потеряло скорость из-за реакции опоры солвера до того, как воксели B были удалены.
   Мы сохраняем до-ударные скорости в `PreviousVelocityMap` и при проломе частично восстанавливаем импульс проламывающего тела:
   $$\vec{v}_A^{\text{post}} = \text{lerp}\!\left(\vec{v}_A^{\text{solver}},\; \vec{v}_A^{\text{pre}},\; \text{clamp}\!\left(1.0 - \frac{E_{\text{spent\_on\_carve}}}{E_{\text{kinetic},A}},\; 0.0,\; 0.85\right)\right)$$
   В результате падающая бетонная балка **прошивает** деревянную крышу и фанерный пол насквозь с реалистичной потерей скорости!

---

## 4. 3-уровневая пирамида обломков (`DebrisTierManagerSystem`)

| Уровень | Размер (вокселей) | Представление в мире | Бюджет (Hard Cap) | Правило сна и утилизации |
| :--- | :---: | :--- | :---: | :--- |
| **Tier A: Крупные куски** | `> 12` | Полноценный Dynamic OVV + `CompoundCollider` + дальнейший сплиттинг | `256` активных тел | Обычный сон Unity Physics (`Linear < 0.05 м/с`). Если `> 256` — переводим старейшие спящие Tier A в статические/неделимые |
| **Tier B: Мелкий щебень** | `4 .. 12` | Dynamic OVV без `AllowSplitting` + **один общий AABB `BoxCollider`** (без Box-Greedy) | `512` тел | Ускоренный сон (`0.8 с` покоя). Кольцевой FIFO-буфер: при появлении 513-го куска старейший спящий щебень рассыпается в Tier C и удаляется |
| **Tier C: Микро-крошка** | `1 .. 3` | **`MicroDebrisGpuSystem`** (Compute-буфер на `65,536` инстансированных кубиков `0.1 м` с цветом материала) | `65,536` частиц GPU | Нулевая нагрузка на CPU/Unity Physics! Баллистика + отскок по карте высот/глубины, уменьшение масштаба до `0` через `4..7 с` |
