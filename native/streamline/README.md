# NVIDIA DLSS Frame Generation в Forge

Экспериментальный вывод для Windows x64 и Direct3D 12. За вывод в одно окно отвечает Streamline, включая метки и ожидание Reflex. Доступность проверяется по LUID устройства Forge. Модуль не требуется для обычного рендера, DLSS Super Resolution или DLAA. Сборка и тесты используют [Streamline 2.14.16](https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16) и MSVC x64. SDK и библиотеки NVIDIA хранятся локально. Перед распространением изучите условия поставщика.

## Игровое окно Runner

Соберите Runner и модуль, задайте постоянный GUID проекта в `$env:FORGE_APP_ID`. Пример для новой сессии 3D-игры на поддерживаемой видеокарте.

```powershell
$env:WGPU_BACKEND = 'dx12'
dotnet out/runner/Forge.Runner.dll create canal --sample line
dotnet out/runner/Forge.Runner.dll play --project canal --session ride --width 1920 --height 1080 --sound off --motion-samples 3 --method dlaa --streamline-module .work/streamline/ForgeStreamline.dll --app-id $env:FORGE_APP_ID --frame-generation on --vsync off
python -B tests/play_streamline.py --module .work/streamline/ForgeStreamline.dll
```

Для автономного плеера Windows используйте [сборку с меню F3](../../managed/Forge.Cli/WindowsGraphics.md#вывод-через-nvidia-streamline). Из корня после сборки плеера и модуля с `-RayReconstruction` запустите `python -B tests/windows_streamline.py --module .work/streamline/ForgeStreamline.dll --dxc-dir $env:FORGE_DXC_DIR`. На совместимом устройстве проверяются сохранение, возврат к TAA при повреждении компонента, восстановление, смена качества и отключение запроса. Для совместной проверки переключения на FSR и XeSS передайте дополнительно `--modules` с каталогом, содержащим `fsr/ForgeFsr.dll`, `xess/ForgeXess.dll` и их зависимости. Сообщение `INCONCLUSIVE` относится к фактическому показу дополнительных кадров.

D отправляет трамвай. F6 переключает реконструкцию, F7 меняет качество, F8 включает или отключает запрос генерации. По умолчанию она выключена. Параметр `--generated-frames N` задаёт число дополнительных кадров на исходный, по умолчанию один. Слишком большое значение или несовместимый VSync оставят генерацию выключенной. Для DLAA и DLSS указывайте только `--streamline-module`. Для FSR и XeSS передайте дополнительно `--module` с путём к соответствующему модулю реконструкции. При недоступности Streamline плеер использует обычный вывод, а для DLSS и DLAA выбирает TAA.

В последней строке вывода JSON с полем `reconstruction.streamline`. `sourceFrames` считает исходные кадры через Streamline. `enabledFrames` считает кадры с запросом генерации во время движения симуляции. `observedPresents` суммирует ответы SDK, `additionalPresents` учитывает только показы сверх первого при включённой генерации. `statusFlags` объединяет флаги ошибок. Сверяйте `attached`, `reason` и `last` при диагностике. Фактическое число обновлений монитора эти данные не измеряют.

При предупреждении `eWarnOutOfVRAM` модуль сохраняет вывод исходных кадров. Если предупреждение пришло после успешного `slEvaluateFeature`, готовый результат DLSS используется. Перед следующим показом модуль отключает интерполяцию и освобождает её ресурсы даже при включённом `RetainGenerationResources`. После 120 успешных опросов подряд запросы снова разрешены. Настройки игрока сохраняются. Пока действует ограничение, `StreamlineSession.GenerationSuspended` возвращает `true`. Поле `suspendedFrames` считает пропущенные по этой причине запросы. При предупреждении от `slDLSSGGetState` счётчик `Presented` равен нулю, поскольку точное число показов неизвестно.

## Сборка

Ключ `-Check` проверяет обработку повторных предупреждений, восстановление, отключение по выбору игрока и передачу ошибок D3D. Тест подставляет ответы SDK без выделения видеопамяти.

Распакуйте SDK в `.work/streamline-sdk`. Скрипт проверяет подписи восьми release-библиотек и собирает адаптер в выделенном каталоге. Указывайте только доверенный каталог со штатными файлами. Не смешивайте библиотеки разных версий.

```powershell
./native/streamline/Build.ps1 -Sdk .work/streamline-sdk
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
dotnet build tests/Dlss -c Release
python -B tests/streamline.py --module .work/streamline/ForgeStreamline.dll --output .work/streamline-inputs
```

## Вывод

Создайте `StreamlineSession` до инициализации DXGI и рендерера. Задайте `WGPU_BACKEND=dx12` до запуска. Используйте постоянный GUID своего приложения и окно без другой цепочки DXGI. Все вызовы сессии, в том числе освобождение, выполняйте на потоке показа. Завершайте сессию до уничтожения окна и вызова `FrameRenderer.Shutdown()`.

```csharp
using var output = new StreamlineSession(modulePath, projectId);
var renderer = new FrameRenderer { TemporalReconstruction = true };
FrameRenderer.Prepare(WarmupPipelines.ForwardMotion | WarmupPipelines.Temporal);
output.Attach(hwnd);
renderer.SetScene(vertices, focus, scale);

// Один раз на каждый исходный кадр
output.BeginFrame();
// Ввод и симуляция
output.BeginRender();
renderer.Submit(width, height, view * projection);
renderer.PresentScaled(width, height, 0);
output.Present(renderer, width, height, view, near, far, enabled, premultipliedBgra);
```

Передайте исходную матрицу вида System.Numerics и положительные расстояния до ближней и дальней плоскостей. Матрица проекции должна соответствовать `ReversedZ`. Разрывайте историю при скачке камеры через `ResetMotionHistory()`. Для движущихся объектов используйте отслеживаемую геометрию. Поддерживаются ортографическая и перспективная камеры. Эталонный прогон использует TAA и ортографическую камеру.

Если интерфейс уже хранится у рендерера, можно отделить его от сцены прямо на GPU. После `Submit` задайте `renderer.NextDisplayUiQuads = 0` для переноса HUD или укажите число последних спрайтов, которые нужно перенести вместе с ним. В этом диапазоне могут быть и подписи `OverlayQuad.World` над объектами. Их положение и перекрытие рассчитываются текущей камерой. Плоскости с `BeforeReconstruction`, `TrackTranslation` или отслеживанием через `WorldPlaneBatch` должны оставаться в сцене. Свойство действует на один вызов. Для `PresentCanvas` используйте 0. Разрешение HUD равно разрешению области вывода. При наличии постфильтра значение 0 отделяет только резкий передний план. Фильтр по-прежнему читает сцену с нижним HUD.

```csharp
renderer.NextDisplayUiQuads = 0;
renderer.PresentScaled(width, height, 0, hud: panels, hudRevision: revision);
output.Present(renderer, width, height, view, near, far, enabled, cursor);
```

В этом примере `panels` обновляется при смене ревизии. Полноэкранный `cursor` накладывается последним, его можно опустить. `Capture` и `CaptureCanvas` читают сцену до отложенной отрисовки. Для диагностики вызовите `CaptureDisplayLayers(width, height, scene, ui)` после показа. Два разных буфера RGBA8 получат входы генератора. `CaptureDisplay` читает итоговый исходный кадр. Все три операции чтения синхронные. Кадры, созданные самим драйвером, через них не видны.

Можно также оставить последнюю плоскость интерфейса для `output.Present`. Нужен BGRA8 с предумноженной альфой в размере всего окна. Не добавляйте этот же интерфейс при отрисовке сцены. Для области внутри окна используйте `PresentCanvas` с нулевым HWND. Внешняя область остаётся за границей интерполяции. Рендерер за один проход подготавливает цвет, сцену без UI, отдельный UI, глубину и движение к предыдущему кадру в единицах UV. Промежуточный кадр не двигает симуляцию. Контракт заимствования ресурсов описан в [forge_renderer.h](../renderer/forge_renderer.h).

`GeneratedFrames` по умолчанию равен 1. Более высокие значения разрешены только до `Last.MaximumGenerated`. Системы с несколькими дополнительными кадрами требуют отдельной проверки. Для включения `VSync` сначала проверьте `Last.SupportsVSync`. На паузе или в полноэкранном меню передайте `enabled: false`, перед длительной остановкой между кадрами вызовите `Pause()`. Не подключайте одновременно отдельный ReflexSession или парный вывод FSR. В случае ошибки остановите сессию и вернитесь к обычному выводу. Не продолжайте кадр после ошибки драйвера.

Чтобы пропускать генерацию в неподвижной сцене, вызовите `output.HasInterpolationMotion(renderer)` после `Submit` и до `PresentScaled`. Первый кадр после смены камеры со сбросом истории или возврата из меню получит `false`. Для движения в дополнительных слоях мира передайте `animated: true`.

Если игрок включил генерацию, задайте `output.RetainGenerationResources = true`. Короткие паузы с `enabled: false` сохранят память генератора между кадрами. Когда игрок выключает генерацию в настройках, сбросьте это свойство и передайте `enabled: false`. Адаптер вызовет `slFreeResources` даже после нескольких неподвижных кадров. Длительная пауза через `Pause()`, изменение размера области вывода, освобождение окна и завершение сессии также освобождают эти ресурсы. Старые адаптеры игнорируют свойство.

Если меню использует другой способ вывода в то же окно, проверьте `CanSwitchWindow`. Если сцена исчезла после `BeginFrame()` или `BeginRender()`, завершите начатый кадр через `CancelFrame()` без вывода. Между кадрами вызовите `SetWindow(0)` до передачи окна меню или уничтожения HWND. Этот вызов дожидается GPU и освобождает цепочку показа. Обычная пауза сохраняет её. Освободите окно со стороны меню, затем вызовите `SetWindow(hwnd)` перед следующим `BeginFrame()`. Сессия, устройство и объект `ScaledReconstruction` сохраняются. История камеры начинается заново. Для обычного изменения размера окна достаточно передать новые размеры кадра.

## DLAA и DLSS Super Resolution в одной сессии с генератором

### Когда игрой задан масштаб

После `output.Attach` создайте один объект `using var scaled = output.CreateScaledReconstruction(renderer)`. Он использует модуль и GUID этой же сессии. Управление разрешением, переключение режима и освобождение выполняются на потоке окна. В этом режиме доступны DLSS, DLAA при ручных 100 %, встроенное TAA и выключение сглаживания. За вывод отвечает Streamline. Оставьте `PresentIntermediates` и `CrossVendorGeneration` выключенными.

```csharp
output.BeginFrame();
// Ввод и симуляция
output.BeginRender();
var input = scaled.Begin(ReconstructionMethod.Dlss, w, h, renderW, renderH, adaptive);
renderer.RayCamera = (view, projection);
renderer.Submit(input.Width, input.Height, view * projection);
if (input.Settings.Method == ReconstructionMethod.Dlss)
    output.PrepareScene(renderer, view, near, far);
renderer.NextDisplayUiQuads = 0;
renderer.PresentScaled(w, h, 0, hud: panels);
output.Present(renderer, w, h, view, near, far, enabled);
```

При наличии трассируемых отражений или непрямого освещения можно задать `scaled.RayReconstruction = true` перед `Begin`. Фактический результат доступен в `scaled.LastFrame`. Проверьте `output.Last.Presented` отдельно для генерации кадров. При закрытии сессии связанный объект масштаба освобождается до выгрузки модуля.

### Явное управление пресетами

После `output.Attach` передайте абсолютный путь к тому же `ForgeStreamline.dll` и тот же GUID в `DlssSession.TryEnable` либо `ReconstructionController.Select`. Загрузку выполняйте на потоке показа, с выключенным `BackgroundDlss`. В этом режиме обе функции используют одну сессию Streamline. Не загружайте дополнительно отдельную библиотеку `ForgeDlss.dll`. Закройте реконструктор перед освобождением сессии вывода.

```csharp
using var control = new ReconstructionController(renderer);
control.Select(new(ReconstructionMethod.Dlss, ReconstructionPreset.Quality),
    width, height, modulePath, projectId);
// В цикле после BeginFrame, обработки ввода и BeginRender
renderer.Submit(control.RenderWidth, control.RenderHeight, view * projection);
if (control.Active == ReconstructionMethod.Dlss)
    output.PrepareScene(renderer, view, near, far);
renderer.PresentScaled(width, height, 0);
output.Present(renderer, width, height, view, near, far, enabled, premultipliedBgra);
```

Для DLAA выберите `ReconstructionPreset.Native`. Реконструкция работает на сетке сцены с движением в пикселях и дрожанием проекции. Для вывода используется отдельная сетка без дрожания. Обе получают один номер кадра. Пропущенный `PrepareScene` приводит к отказу от реконструкции данного кадра и обработке через TAA. Смотрите `control.LastFrame` для проверки фактического метода. См. также [руководство NVIDIA по DLSS](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideDLSS.md).

## Ray Reconstruction в том же окне

Для восстановления отражений соберите вариант с `-RayReconstruction`. Он дополнительно проверяет подписи и копирует `sl.dlss_d.dll` и `nvngx_dlssd.dll`. Пример использует проект `canal` из начала документа.

```powershell
./native/streamline/Build.ps1 -Sdk .work/streamline-sdk -RayReconstruction -Output .work/sl-rr
$sl = '.work/sl-rr/ForgeStreamline.dll'
dotnet out/runner/Forge.Runner.dll play --project canal --session lights --width 1920 --height 1080 --sound off --motion-samples 3 --method dlss --preset quality --streamline-module $sl --app-id $env:FORGE_APP_ID --frame-generation on --vsync off --reflections on --ray-reconstruction on --gpu-budget-ms 12
python -B tests/streamline.py --module $sl --ray-reconstruction --output .work/sl-rr-inputs
python -B tests/play_streamline.py --module $sl --ray-reconstruction
```

В C# задайте `RayReconstruction = true` в `ReconstructionSettings` либо вызовите `DlssSession.TryEnableRayReconstruction`. Активируйте отражающие материалы или рассеянное освещение. Устанавливайте `renderer.RayCamera = (view, projection)` без дрожания до каждого `Submit`. Передавайте ту же матрицу вида в `PrepareScene` и `Present`. Для изменения масштаба используйте `InputRange` и `TrySetRenderSize` перед началом кадра. Размер DLAA остаётся равным размеру вывода.

Для сцены Streamline получает глубину, движение, диффузный и зеркальный цвет, нормали с шероховатостью, расстояние до отражения и при наличии маску прозрачных объектов. Всё это относится к текущему размеру входа. За одну реконструкцию вызывается только одна функция SDK. Режим RR использует `kFeatureDLSS_RR`. F4 переключает отражения вместе с RR. Сверяйте `rayReconstructionActive` и `guidedFrames` отдельно от `streamline.additionalPresents`. Успешная реконструкция сама по себе не подтверждает генерацию промежуточного кадра.

## Что проверяет тест

В изолированном окне проверяются два разрешения, переходы TAA → DLAA → DLSS Quality, восстановление после пропуска данных камеры, контрольные пиксели UI, совпадение остального кадра со сценой, переход к области окна, отключение, возобновление и разрыв истории. `CaptureDisplay` читает исходный кадр приложения в RGBA8 перед выводом. Интерполированный кадр внутри драйвера этим способом прочитать нельзя.

Для диагностики вызовите `FrameRenderer.CaptureDisplayGeometry` после `Present` до отправки следующей сцены. Метод синхронно читает глубину и движение на сетке вывода. Смещение задано в UV области сцены от текущего кадра к предыдущему, без дрожания проекции. В тесте полупрозрачная плоскость сдвигается на 10% ширины при неподвижной камере. Проверяются TAA, смена внутреннего разрешения DLSS, исчезновение плоскости и отказ реконструктора.

Смотрите `fg-1080.json` и `fg-1440.json`. Поле `Status` содержит флаги ошибок. Поле `Presented` отражает `numFramesActuallyPresented` из [руководства NVIDIA](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideDLSS_G.md). Нулевой статус сам по себе не подтверждает интерполяцию. При потере фокуса Streamline может выдавать только один кадр. В таком случае изолированный тест печатает `INCONCLUSIVE`.

Для ручной проверки на машине с поддержкой DLSS-G добавьте `--foreground` и укажите новый каталог вывода. Появятся два окна по очереди. Оставьте каждое в фокусе. Этот режим требует зарегистрированных двойных показов и до, и после паузы. Даже успешный тест не измеряет физическую частоту развёртки, задержку управления или качество синтезированных кадров.
