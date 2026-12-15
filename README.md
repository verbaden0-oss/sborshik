# VoxelTeardownUnity

Прототип воксельной разрушаемости на Unity 6 DOTS + URP. План и архитектура — в [`Docs/`](Docs/00_MASTER_ROADMAP.md).

## Требования

- **Unity 6000.3 LTS** (проверено на 6000.3.30f1) (через Unity Hub; модуль Windows Build Support уже входит в редактор).
- IDE: Visual Studio 2022 или Rider.

## Первое открытие (этап M0)

1. Unity Hub → **Add → Add project from disk** → выбрать эту папку → открыть в Unity 6000.3 LTS.
   Hub предупредит, что версия проекта не указана, — это нормально, `ProjectSettings/` создастся при первом открытии.
2. Unity скачает пакеты из `Packages/manifest.json`. Если Package Manager сообщит о несовместимой версии пакета,
   обновите её до предложенной в **Window → Package Manager** (версии DOTS-пакетов должны быть согласованы).
3. После компиляции автоматически выполнится `VoxelTear/Bootstrap Project (M0)`:
   - создаст `Settings/URP_VoxelAsset.asset` и `URP_VoxelRenderer.asset` (Forward+, **Depth Priming = Disabled**,
     Soft Shadows, 4 каскада, 2048, SRP Batcher) и назначит их во все уровни качества;
   - создаст `Scenes/DemolitionSandbox.unity` (свет, камера, SubScene `DemolitionSandbox_World` с землёй);
   - включит Linear Color Space, Enter Play Mode Options (без перезагрузки домена) и Input System.
4. **Перезапустите редактор** — смена Active Input Handling применяется только после рестарта.

## Проверка M0

**Window → General → Test Runner** → EditMode → Run All, затем PlayMode → Run All. Все тесты должны пройти.

Или из командной строки (путь к редактору подставьте свой):

```powershell
$unity = "C:\Program Files\Unity\Hub\Editor\<версия>\Editor\Unity.exe"
& $unity -batchmode -projectPath . -executeMethod VoxelTear.Editor.ProjectBootstrap.Run -quit -logFile Logs\bootstrap.log
& $unity -batchmode -projectPath . -runTests -testPlatform EditMode -testResults TestResults-EditMode.xml -logFile Logs\editmode.log
& $unity -batchmode -projectPath . -runTests -testPlatform PlayMode -testResults TestResults-PlayMode.xml -logFile Logs\playmode.log
```

## Сборки (`.asmdef`)

| Сборка | Назначение |
| :--- | :--- |
| `VoxelTear.Core` | Битовая математика, брики, арена памяти, палитра (unsafe, Burst) |
| `VoxelTear.ECS` | Компоненты, системы жизненного цикла, Bakers |
| `VoxelTear.Destruction` | Карвинг, BFS, Flood-Fill, солвер напряжений |
| `VoxelTear.Physics` | Box-Greedy коллайдеры, масса/инерция, удары, обломки |
| `VoxelTear.Rendering` | GPU-пулы, загрузка бриков, микро-обломки |
| `VoxelTear.Gameplay` | Игрок, оружие, сканер |
| `VoxelTear.Sandbox` | Процедурный полигон |
| `VoxelTear.Editor` | Bootstrap проекта, импортер `.vox` |
| `VoxelTear.Tests.EditMode` / `.PlayMode` | Тесты |
