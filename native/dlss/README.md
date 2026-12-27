# NVIDIA DLSS Super Resolution, DLAA и Ray Reconstruction

Дополнительные модули Forge.Rendering для Windows x64 и совместимой видеокарты GeForce RTX. DLSS Super Resolution, DLAA и Ray Reconstruction работают через Direct3D 12 и Vulkan. Приложение само выбирает режим. Базовые сборки Forge не зависят от NGX. Модуль работает в `Submit` → `PresentScaled` до наложения интерфейса. Для окна Runner укажите `--method`, `--module` и `--app-id`. Вызов `Draw` остаётся независимым.

## Локальная сборка

Потребуются MSVC x64, Windows SDK с `dxc.exe` в пути поиска, PowerShell 7, Rust, .NET 10 и [NVIDIA DLSS SDK](https://github.com/NVIDIA/DLSS/tree/9981c6350dc58c0ce21f024fd65e31e851c31689). Проверьте [условия NVIDIA](https://github.com/NVIDIA/DLSS/blob/9981c6350dc58c0ce21f024fd65e31e851c31689/LICENSE.txt) перед использованием и поставкой. Заголовки, статическая библиотека и подписанная DLL остаются вне Git. Скрипт проверяет подпись выпуска NVIDIA и кладёт его рядом с модулем в локальный каталог. Совместное использование с другой инициализацией NGX на том же устройстве не поддерживается.

Из корня Forge

```powershell
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
./native/dlss/Build.ps1 -Sdk $env:DLSS_SDK
$env:WGPU_BACKEND = 'dx12'
```

Переменная `DLSS_SDK` должна указывать на корень SDK с каталогами `include`, `lib/Windows_x86_64/x64` и `lib/Windows_x86_64/rel`. Устанавливайте графический API до создания устройства.

## Vulkan на Windows x64

Для сборки нужны [Streamline SDK](https://github.com/NVIDIA-RTX/Streamline/releases) с каталогами `external/ngx-sdk`, `bin/x64` и [Vulkan-Headers](https://github.com/KhronosGroup/Vulkan-Headers/tree/v1.3.281). Проверены Streamline 2.14.16 и заголовки 1.3.281. Переменная `VULKAN_HEADERS` указывает на корень с `include/vulkan/vulkan.h`. Модуль вызывает NGX напрямую. Он использует загрузчик Vulkan самого рендерера.

```powershell
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
./native/dlss/Build.ps1 -Sdk $env:STREAMLINE_SDK -VulkanHeaders $env:VULKAN_HEADERS -Output .work/vk
$env:WGPU_BACKEND = 'vulkan'
$module = '.work/vk/ForgeDlssVulkan.dll'
dotnet run --project tests/Dlss -c Release -- $module .work/vulkan-fhd 1080
dotnet run --project tests/Dlss -c Release -- $module .work/vulkan-qhd 1440
dotnet run --project tests/Dlss -c Release -- $module .work/vk-catalog 1080 --vulkan
dotnet run --project tests/Dlss -c Release -- $module .work/vk-resize 1440 --lifecycle
dotnet run --project tests/Dlss -c Release -- $module .work/vk-dynamic 1440 --dynamic
Copy-Item tests/Dlss/compare.html .work/
```

В тесте `--vulkan` движок продолжает рисовать во время проверки пяти режимов и переключения пресетов. Он проверяет движущуюся плоскость с маской, вывод интерфейса и выгрузку при смене режима. Для сравнения двух API сохраните рядом каталоги `live-fhd` и `live-qhd` из теста Direct3D 12 в конце документа.

Для игры передавайте путь к `ForgeDlssVulkan.dll` в тот же `DlssSession.TryEnable`, `ReconstructionController` или `ReconstructionModules`. Подготовьте устройство через `FrameRenderer.Prepare`. Для фоновой загрузки используйте `BackgroundDlss` или `BackgroundReconstruction`, в Runner есть `--background-dlss on`. Меняйте пресет между кадрами. Пока идёт загрузка, показывайте TAA. Смотрите `LastNativeStatus`, `Statistics` и `LastFrame`. Установите `VulkanSlotWaitMicros` для ограниченного ожидания свободного слота.

Если `LastNativeStatus` иногда возвращает `Busy`, перед опросом ввода и отправкой сцены проверьте `FrameRenderer.PollNativeSlot()`. Он читает состояние следующего слота на Vulkan и DirectX 12. Остальные кадры могут оставаться в очереди. В обработчике простоя Windows можно вызвать `WindowFramePacer.WaitNativeSlotIdle(remaining)` с остатком бюджета. При `Dispatch` верните управление циклу сообщений, при `Recheck` проверьте состояние окна. Сохраните исходный срок при повторном входе. `Ready` разрешает начать кадр и при истечении бюджета. В этом случае обычный резервный режим продолжает работать. Проверка `--pressure` сравнивает обычную отправку с серией из 96 кадров с опросом слота и проверяет непрерывность истории.

На совместимом адаптере NVIDIA Forge запрашивает вторую очередь в той же графической семье. Модуль сверяет необходимые расширения NGX со списками включённых расширений. Через выделенную очередь выполняется только подготовка. Вычисление DLSS идёт на основной очереди с кадром игры. Если нет нужных расширений или второй очереди, Forge сохраняет обычный рендерер Vulkan, а контроллер выбирает TAA. Сессии и фоновые операции нужно завершить до `FrameRenderer.Shutdown()`. Для динамического разрешения используется версия 11 ABI с маской и размером предыдущей карты глубины. Для Reflex и генерации кадров доступны отдельные модули Direct3D 12.

Для Ray Reconstruction добавьте `-RayReconstruction` при сборке модуля Vulkan. Эта конфигурация сохраняет обычные режимы. Подготовьте отдельно каталог для каждой сборки.

```powershell
./native/dlss/Build.ps1 -Sdk $env:STREAMLINE_SDK -VulkanHeaders $env:VULKAN_HEADERS -RayReconstruction -Output .work/vk-rr
$env:WGPU_BACKEND = 'vulkan'
$module = '.work/vk-rr/ForgeDlssVulkan.dll'
dotnet run --project tests/Dlss -c Release -- $module .work/vk-rr-probe 1080 --vulkan --ray-reconstruction
dotnet run --project tests/Dlss -c Release -- $module .work/vk-rr-dynamic 1440 --dynamic --ray-reconstruction
dotnet run --project tests/Dlss -c Release -- $module .work/vk-rr-toggle 1440 --reflections --scaled-guided
```

В версии 12 ABI структура `ForgeVulkanGuided` содержит префикс v11, четыре пары VkImageView и VkImage и две матрицы камеры. Рендерер удерживает ресурсы до сигнала VkFence. Вызовите `ProbeWithRayReconstructionAsync` до создания игровой сессии, если нужны сведения по каждому пресету. При переключении между SR и RR контроллер проверяет расширения для новой функции и сохраняет контекст NGX. После `PresentScaled` сверяйте `renderer.UsesRayGuides` и `renderer.LastNativeStatus == NativePassStatus.Applied`.

## Ray Reconstruction для отражений и рассеянного освещения

Дополнительная сборка сохраняет обычные DLSS и DLAA. Для неё нужен распакованный [Streamline SDK](https://github.com/NVIDIA-RTX/Streamline/releases) с каталогами `external/ngx-sdk` и `bin/x64`. Проверена версия 2.14.16. Модуль вызывает NGX напрямую и использует две подписанные библиотеки, `nvngx_dlss.dll` и `nvngx_dlssd.dll`. Загрузчик Streamline и генерация кадров в этом режиме не используются.

```powershell
./native/dlss/Build.ps1 -Sdk $env:STREAMLINE_SDK -RayReconstruction -Output .work/rr
$env:WGPU_BACKEND = 'dx12'
dotnet run --project tests/Dlss -c Release -- .work/rr/ForgeDlss.dll .work/rr/fullhd 1080 --ray-reconstruction --rays --visual
dotnet run --project tests/Dlss -c Release -- .work/rr/ForgeDlss.dll .work/rr/qhd 1440 Quality --ray-reconstruction --rays
```

Используйте новый каталог для каждого прогона. Сравнение с обычным DLSS на той же сцене запускается заменой `--ray-reconstruction` на `--reflections`. При измерении времени GPU уберите `--visual`.

```csharp
FrameRenderer.Prepare(WarmupPipelines.DeferredMotion | WarmupPipelines.Temporal |
                      WarmupPipelines.RayReflections);
renderer.Reflectors = materials;
renderer.TemporalReconstruction = true;
if (!DlssSession.TryEnableRayReconstruction(renderer, libraryPath, projectGuid, width, height,
                                            DlssMode.Quality, out var rr, out var reason))
    Console.WriteLine(reason);
using (rr)
{
    while (running)
    {
        renderer.RayCamera = (view, projection);
        renderer.Submit(rr?.RenderWidth ?? width, rr?.RenderHeight ?? height, view * projection);
        renderer.PresentScaled(width, height, window, hud: hud);
    }
}
```

Матрицы задаются до смещения пикселей TAA и до переноса начала координат. ABI v6 и v9 на Direct3D 12 и v12 на Vulkan передают их вместе с четырьмя плоскостями разрешения сцены. Для отражающего покрытия вес блика совпадает с коэффициентом смешивания в шейдере. Расстояние измеряется в мировых единицах. Для шероховатой поверхности берётся ближайшее попадание из четырёх лучей. Пустое небо получает 65504. Буферы содержат непрозрачный слой до частиц и интерфейса. Цвет сцены в этой версии ограничен обычным диапазоном SDR. Уровень качества задаёт исходный размер и допустимые границы входа.

Для динамического разрешения проверьте `session.InputRange` и вызывайте `session.TrySetRenderSize(width,height)` до `Submit`. Все четыре плоскости получают размер текущего входа. Проекция сохраняет пропорции вывода. При смене масштаба в пределах диапазона сохраняются функция NGX и история движения. DLAA всегда использует полный размер. Если NGX не сообщил корректных границ, остаётся рекомендованный размер.

На Direct3D 12 для смены размера нужны рендерер с `forge_renderer_dynamic_guides` и модуль с `forge_dlss_guided_range`. Старые версии сохраняют ABI v6. После смены размера используется ABI v9, в котором глубина прошлого кадра может иметь другие размеры. Проверка `tests/Dlss` с флагами `--ray-reconstruction --dynamic` проходит все пресеты от минимума до максимума и проверяет сброс истории при разрыве движения камеры.

Для прямого вызова `TryEnableRayReconstruction` нужна активная трассировка отражений или рассеянного освещения (`RayIndirect`). Без них при выводе кадра используется TAA. Если есть только рассеянное освещение, вес отражений в направляющих буферах равен нулю. Смотрите `LastDx12Status` и счётчик `Statistics.Evaluations`. Проверка `cargo test --release guided_reflection -- --nocapture` читает все четыре плоскости на совместимом DX12-устройстве и пропускает измерение при отсутствии поддержки. Для проверки включите DX12 в переменной окружения выше.

При `ScaledReconstruction.RayReconstruction = true` игра может менять режим во время работы. Передайте в `Begin` значение `adaptive: true`, чтобы при автоматическом масштабировании сохранять текущий пресет в пределах его диапазона. При недоступных направляющих буферах или отказе RR контроллер запрашивает обычный DLSS. Проверяйте `RayFallbackReason` и `LastFrame`.

В фоновом режиме контроллер сохраняет сессию NGX при переключении DLSS ↔ RR в пределах одного модуля и проекта. Для этого пересоберите модуль с `-RayReconstruction`. При наличии `forge_dlss_switch` загрузчик дожидается завершения команд GPU и создаёт новый режим в рабочем потоке. На время перехода доступен TAA. Старые версии модуля продолжают работать через повторную инициализацию.

## Подключение из C#

Передайте абсолютный путь к доверенному `ForgeDlss.dll` в папке с `nvngx_dlss.dll`. Идентификатор проекта создаётся один раз для игры и хранится вместе с её настройками. Подготовку выполняйте во время загрузки. Установите нужное направление глубины заранее.

```csharp
FrameRenderer.Prepare(WarmupPipelines.ForwardMotion | WarmupPipelines.Temporal);
renderer.TemporalReconstruction = true; // запасной режим
if (!DlssSession.TryEnable(renderer, libraryPath, projectGuid, width, height,
                           DlssMode.Quality, out var dlss, out var reason))
    Console.WriteLine(reason);
using (dlss)
{
    while (running)
    {
        renderer.Submit(dlss?.RenderWidth ?? width, dlss?.RenderHeight ?? height, camera);
        renderer.PresentScaled(width, height, window, hud: hud);
        // Обновление мира, камеры и ввод остаются у игры.
    }
}
FrameRenderer.Shutdown();
```

* `Dlaa` работает с исходным разрешением дисплея. Для `Quality`, `Balanced`, `Performance` и `UltraPerformance` размеры сцены рекомендует NGX. Повторно считывайте их после каждого успешного `dlss.TryConfigure(width, height, mode, out reason)`. Вызывайте этот метод между кадрами, включая смену `ReversedZ`. Дождитесь окончания перетаскивания границы окна. При отказе сохранится прежняя конфигурация. Для перехода на встроенный TAA освободите сессию.
* Используйте центрированную проекцию. Forge сам добавит смещение последовательности Холтона и передаст векторы в пикселях сцены с учётом этого смещения. Длина цикла зависит от соотношения площадей. Вызовите `renderer.ResetMotionHistory()` при смене ракурса скачком или загрузке мира.
* Входной цвет — LDR после тональной коррекции. Для режима HDR потребуется отдельный тракт цвета. Сглаживание и масштабирование выполняет один алгоритм. Интерфейс рисуется в выходном разрешении. Для выбора объекта используйте координаты сцены.
* `renderer.LastNativeStatus` показывает результат прохода на обоих API. При отказе или занятом слоте сработает встроенный TAA. При неподвижной сцене ранее принятый результат может использоваться повторно. Проверяйте число вычислений и сбросов через `dlss.Statistics`. Освобождайте сессию на потоке рендеринга до выключения устройства. Не сохраняйте и не переносите указатели эффекта.
* Для управления задержкой подключите [NVIDIA Reflex](../reflex/README.md) отдельно. Генерация кадров DLSS доступна отдельно через [Streamline](../streamline/README.md). Для этих двух дополнений нужен Direct3D 12.

## Динамический размер сцены

Пересоберите модуль и рендерер вместе. `dlss.Range` возвращает границы из NGX для активного режима и разрешения вывода. Старый модуль без `forge_dlss_range`, DLAA и конфигурации без диапазона сохраняют рекомендованный размер. Для автоматического уменьшения проверяйте `CanReduce`.

Между кадрами получите `var (w,h) = dlss.Range.Scale(85)` и вызовите `dlss.TrySetRenderSize(w,h)`. Масштаб задан в процентах от рекомендованных размеров по каждой оси. Метод `Scale` принимает 1…100 и ограничивает уменьшение нижней границей. Передавайте в `Submit` фактические `RenderWidth` и `RenderHeight`, сохраняйте пропорции камеры и размер интерфейса по выходному кадру. На смену разрешения вывода или режима по-прежнему требуется `TryConfigure`.

Forge создаёт функцию при рекомендованном размере, а в каждом кадре передаёт текущий размер через `InRenderSubrectDimensions`. См. [DLSS Programming Guide, раздел 3.2.2](https://github.com/NVIDIA/DLSS/blob/9981c6350dc58c0ce21f024fd65e31e851c31689/doc/DLSS_Programming_Guide_Release.pdf). При изменении входа действует ABI v4 с сохранением истории при непрерывной серии кадров. Размер предыдущего буфера глубины может отличаться от текущего.

## Проверка на «Линии 8»

Тест выполняет реальные запросы NGX вне рабочего стола. Требуется подготовленный модуль. Каждому прогону нужен новый каталог. Для просмотра откройте `compare.html` рядом с двумя папками кадров.

```powershell
$env:WGPU_BACKEND = 'dx12'
$module = '.work/dlss/ForgeDlss.dll'
dotnet run --project tests/Dlss -c Release -- $module .work/live-fhd 1080
dotnet run --project tests/Dlss -c Release -- $module .work/live-qhd 1440
dotnet run --project tests/Dlss -c Release -- $module .work/switch 1080 --lifecycle
dotnet run --project tests/Dlss -c Release -- $module .work/dynamic 1440 --dynamic
Copy-Item tests/Dlss/compare.html .work/
```

В каждом каталоге со снимками есть `report.json`. Поле `staticChange` показывает среднюю абсолютную разницу зелёного канала между соседними неподвижными кадрами на шкале 0–255. Измеряется восемь переходов после полного цикла. Поворот камеры включает 48 кадров прогрева и 64 замера. `gpuMs` — время мира и экранного прохода вместе, `screenMs` — экранный проход с реконструкцией и интерфейсом. Это метки GPU, не частота кадров на дисплее. Тест `--lifecycle` дополнительно проверяет резервный вывод, смену размера и выгрузку. При несовпадении API и модуля он проверяет отказ без изменения рендерера.
