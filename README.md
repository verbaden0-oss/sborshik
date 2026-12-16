# VoxelTeardownUnity

Воксельная песочница на Unity 6 DOTS + URP. «Мастерская» — локальный игровой срез с четырьмя стендами и отдельным пробным заказом «Вывеска». Текущий статус и условия выпуска описаны в [протоколе приёмки](Docs/09_QA_RELEASE.md).

[План до 1.0](Docs/06_PRODUCTION_PLAN.md) · [Инженерные задачи](Docs/07_ENGINE_BACKLOG.md) · [Игровой дизайн](Docs/08_GAME_DESIGN.md) · [Техническая карта M0–M7](Docs/00_MASTER_ROADMAP.md)

## Как запустить

- **Windows x64:** запустите `Builds/WorkshopProfile/Workshop.exe`. Это локальная сборка с заказом и профилем. Храните вместе все файлы папки `Builds/WorkshopProfile`; для запуска Unity не нужен. Прежние сборки оставлены в `Builds/Workshop` и `Builds/WorkshopSign`.
- **В Unity:** откройте [Workshop.unity](Assets/_Project/Scenes/Workshop.unity) и нажмите **Play**. `DemolitionSandbox` и `M2_RenderBenchmark` служат техническим проверкам.

Нажмите **«В мастерскую»** или **Enter**. Перед вами кирпичная панель: наведите прицел и нажмите ЛКМ с выбранным молотком. Чтобы сравнить следы, подойдите к соседним образцам или выберите стенд из паузы.

| Управление | Действие |
|---|---|
| WASD / мышь | Ходьба / обзор |
| Левый Shift / пробел | Бег / прыжок |
| 1 / 2 / 3 / 4 | Молоток / дробовик / заряды / сканер |
| ЛКМ | Действие выбранным инструментом; при захвате бросок |
| E или ПКМ (удерживать) | Захват. У инструмента 3 ПКМ активирует установленные заряды, для захвата используйте E |
| Q / левый Shift + Q | Повернуть удерживаемый предмет в одну / другую сторону |
| F | Восстановить образец под прицелом, если руки свободны |
| R | Вернуться к точке появления, не сбрасывая полигон |
| Esc | Пауза / продолжение |

В паузе **«Перейти к стенду»** переносит игрока без сброса. **«Восстановить постройки…»** позволяет вернуть один стенд или весь полигон. В **«Настройках»** можно изменить и сохранить чувствительность мыши, поле зрения, инверсию по Y и громкость. Изменения построек между сеансами не сохраняются.

## Заказ «Вывеска»

Выберите **Заказ «Вывеска»** в главном меню. Снимите молотком три светлых крепления. Можно открыть широкую створку и перенести целый лоток или разделить его у стеллажа и пронести три секции по короткой галерее. Короткий путь отмечен кирпичом.

| Клавиша | Действие в заказе |
|---|---|
| T | Разделить освобождённый лоток, стоя рядом с ним, или снять форму, на которую наведён прицел |
| F | Совместить удерживаемую форму с её меткой. Когда все секции на месте, подойти к столу и нажать F со свободными руками для предпросмотра |
| G | Открыть меню возврата формы или замены при утрате |
| R | Вернуться к раме без сброса попытки |

В предпросмотре штриховка показывает утраченные оригинальные ячейки. Можно вернуться к столу без зачёта или подтвердить оттиск и сравнить его с лучшим. Лучший подтверждённый оттиск восстанавливается после перезапуска. При равном или худшем результате прежний лучший остаётся. Незавершённый заказ и состояние построек не сохраняются.

## Локальный профиль

В каталоге `Workshop` внутри `Application.persistentDataPath` хранятся два файла: `settings.vts` для настроек и `signboard.vtp` для оттиска и записей завершения. Сброс настроек не стирает оттиск. При обновлении валидной записи сохраняется предыдущая копия `.bak`. Если основной файл повреждён, игра использует пригодную резервную копию, если она есть; неизвестную будущую версию не перезаписывает.

При ошибке записи игра предлагает **«Повторить сохранение»** или продолжить без записи. В прототипе журнал вмещает **8192** записи завершения: повторное подтверждение той же попытки не добавляет запись, а при достижении лимита новые попытки не записываются. Сохранённый результат при этом остаётся.

## Открытие проекта и сборка

1. В Unity Hub выберите **Add → Add project from disk**. Версия редактора зафиксирована в [ProjectVersion.txt](ProjectSettings/ProjectVersion.txt): **6000.3.30f1**. Для сборки нужен установленный модуль Windows Build Support; для запуска нужна поддержка вычислительных шейдеров.
2. Дождитесь импорта пакетов из [manifest.json](Packages/manifest.json) и [packages-lock.json](Packages/packages-lock.json). Если не хватает стартовых ресурсов, их создаёт **VoxelTear → Bootstrap Project (M0)**. В существующем проекте перед ручным запуском bootstrap сохраните открытые сцены.
3. Команда ниже создаёт `Builds/WorkshopProfile/Workshop.exe`. Пункт **VoxelTear → Build Workshop (Windows x64)** пишет в `Builds/Workshop`, поэтому для сохранения прежних сборок используйте `WindowsProfileTrial`. В пакет входит только игровая сцена `Workshop` ([скрипт сборки](Assets/_Project/Editor/WorkshopBuild.cs)).

Из PowerShell в корне проекта, если эта копия не открыта в редакторе:

```powershell
$unity = Read-Host 'Полный путь к Unity.exe (6000.3.30f1)'
$project = (Get-Location).Path
New-Item -ItemType Directory -Path Logs -Force | Out-Null

& $unity -batchmode -projectPath $project -executeMethod VoxelTear.Editor.WorkshopBuild.WindowsProfileTrial -quit -logFile Logs/Profile-build.log
```

## Проверки

В Unity: **Window → General → Test Runner**, сначала **EditMode**, затем **PlayMode**. Для командной строки используйте переменные `$unity` и `$project` из примера выше:

```powershell
& $unity -batchmode -projectPath $project -runTests -testPlatform EditMode -testResults TestResults-EditMode.xml -logFile Logs/EditMode.log
& $unity -batchmode -projectPath $project -runTests -testPlatform PlayMode -testResults TestResults-PlayMode.xml -logFile Logs/PlayMode.log
```

Для проверки рендера запускайте PlayMode на реальном GPU, без `-nographics`. Если в редакторе открыта рабочая сцена, для пакетных прогонов используйте отдельную копию исходников и настроек проекта без `Library`. [Тест Workshop](Assets/_Project/Tests/PlayMode/M7WorkshopPlayModeTests.cs) проверяет свободный полигон. [Тесты «Вывески»](Assets/_Project/Tests/PlayMode/G3SignContractPlayModeTests.cs) проверяют оттиск, восстановление и повтор попытки. Отчёты и открытые этапы перечислены в [Docs/09_QA_RELEASE.md](Docs/09_QA_RELEASE.md).

[Тесты профиля](Assets/_Project/Tests/EditMode/S01S05ProfileStoreTests.cs) используют отдельные каталоги. Для проверки между двумя процессами запустите из корня проекта:

```powershell
New-Item -ItemType Directory -Path Logs -Force | Out-Null
$player = (Resolve-Path -LiteralPath 'Builds/WorkshopProfile/Workshop.exe').Path
$token = [guid]::NewGuid().ToString('N')
foreach ($stage in 'write', 'read') {
    $args = "-batchmode -force-d3d11 -screen-width 1280 -screen-height 720 -profileSmoke $stage -profileToken $token -logFile Logs/Profile-smoke-$stage.log"
    $process = Start-Process -FilePath $player -WorkingDirectory $PWD.Path -ArgumentList $args -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Проверка ${stage}: код $($process.ExitCode)" }
}
python Tools/verify_profile.py "Logs/ProfileQA-$token" Logs/Profile-smoke-write.log Logs/Profile-smoke-read.log
```

Оба запуска используют только `Logs/ProfileQA-<token>`, а последняя команда при наличии Python сверяет файлы, резервные копии и журналы. Пакетный прогон не заменяет проверку интерфейса в обычном окне.

## Сборки (`.asmdef`)

| Сборка | Назначение |
|---|---|
| `VoxelTear.Core` | Битовая математика, брики, арена памяти, палитра |
| `VoxelTear.ECS` | Компоненты и жизненный цикл объёмов |
| `VoxelTear.Destruction` | Изменение геометрии, связность и нагрузка |
| `VoxelTear.Physics` | Коллайдеры, масса, столкновения и обломки |
| `VoxelTear.Rendering` | GPU-пулы, загрузка бриков, мелкие обломки |
| `VoxelTear.Gameplay` | Игрок, инструменты, сканер |
| `VoxelTear.Sandbox` | Сеанс Workshop, процедурный полигон, бенчмарк |
| `VoxelTear.VoxImport` / `.Editor` | Импорт и создание объектов из `.vox` |
| `VoxelTear.Editor` | Bootstrap проекта и сборка Workshop |
| `VoxelTear.Tests.EditMode` / `.PlayMode` | Тесты |
