# AMD FSR для Forge

Модуль подключает Super Resolution и Native AA к `FrameRenderer` на Windows x64 с Direct3D 12. Версию алгоритма выбирает среда выполнения AMD для конкретного устройства. Проверяйте `FsrSession.Provider` после запуска. Версия SDK и версия алгоритма могут отличаться.

## Сборка

Возьмите [AMD FSR SDK v2.4.0](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/tree/7539ae8b6568ad29ed78a753404351daf3b5cca7) вместе с подписанными библиотеками и ознакомьтесь с [условиями AMD](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/blob/7539ae8b6568ad29ed78a753404351daf3b5cca7/Kits/FidelityFX/docs/license.md). В `FSR_SDK` укажите каталог, содержащий `Kits/FidelityFX`. Понадобятся PowerShell 7, MSVC x64, Windows SDK с DXC, Rust и .NET 10.

```powershell
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
./native/fsr/Build.ps1 -Sdk $env:FSR_SDK
$env:WGPU_BACKEND = 'dx12'
```

Сценарий проверяет подписи AMD и помещает `ForgeFsr.dll`, загрузчик, библиотеку реконструкции и лицензию в `.work/fsr`. Используйте абсолютный путь к модулю из доверенного каталога. Базовая сборка работает без SDK.

## Камера и время

```csharp
FrameRenderer.Prepare(WarmupPipelines.ForwardMotion | WarmupPipelines.Temporal);
renderer.TemporalReconstruction = true;
if (!FsrSession.TryEnable(renderer, libraryPath, width, height,
                          FsrMode.Quality, out var fsr, out var reason))
    Console.WriteLine(reason);
using (fsr)
{
    while (running)
    {
        fsr?.SetFrame(FsrCamera.Perspective(near, far, verticalFovRadians), deltaMs);
        renderer.Submit(fsr?.RenderWidth ?? width, fsr?.RenderHeight ?? height, camera);
        renderer.PresentScaled(width, height, window, hud: hud);
    }
}
```

Передавайте время между отрисованными кадрами в миллисекундах независимо от скорости симуляции. Третий параметр `SetFrame` включает повышение резкости RCAS в диапазоне от 0 до 1. По умолчанию оно отключено. До первого `SetFrame` обработчик отклоняет кадр, а движок использует встроенную реконструкцию. Проверяйте `renderer.LastDx12Status` после вывода.

Для ортографической камеры вызывайте `FsrCamera.Orthographic(near, far, viewHeight, focusDistance)`. Размеры задаются в единицах мира. Для угла обзора используется приближение по высоте видимой области на плоскости фокуса. Модуль преобразует линейную глубину в перспективную. В обоих случаях передавайте положительные расстояния в порядке от ближней плоскости к дальней, включая обратную глубину. Бесконечная дальняя плоскость пока не поддерживается.

При изменении качества, размера или `ReversedZ` вызовите `TryConfigure` между кадрами и проверьте результат. При резкой смене камеры сбросьте историю через `ResetMotionHistory()`. Освободите сессию до завершения работы рендерера. Модуль использует линейный FP16 внутри прохода, на входе и выходе цвет SDR. Интерфейс добавляется после реконструкции.

## Динамический размер сцены

Обе сборки включают [динамическое разрешение FSR](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/blob/7539ae8b6568ad29ed78a753404351daf3b5cca7/Kits/FidelityFX/upscalers/include/ffx_upscale.h) для Quality, Balanced и Performance. Нижняя граница совпадает с рекомендацией SDK для Ultra Performance. Верхняя по умолчанию совпадает с рекомендацией выбранного режима. При отказе провайдера создать динамический контекст модуль пробует фиксированный размер. Native AA и Ultra Performance сохраняют фиксированный вход. Старые модули без `forge_fsr_range` или с поддержкой только пар v3 также сохраняют исходный размер.

Если у игры свой регулятор масштаба вплоть до 100%, добавьте `-FullRange` при сборке модуля. Тогда для Quality верхняя граница запрашивается в разрешении вывода, начальный размер остаётся рекомендованным. Проверьте `InputRange.MaxWidth` и `MaxHeight` после выбора режима. Опция совместима с `-Interpolation`. Оба контекста резервируют ресурсы под увеличенный максимум, поэтому расход видеопамяти может вырасти.

Между кадрами получите размеры через `fsr.InputRange.Scale(85)`, примените их через `fsr.TrySetRenderSize(w,h)`. Сохраните проекцию по размеру вывода и продолжайте передавать `SetFrame`. Проверьте `RenderWidth` и `RenderHeight` перед отправкой сцены. Для проверки используйте `--fsr --dynamic` в тесте ниже.

## Промежуточный кадр для инструментов

Дополнительная сборка подключает [AMD FSR Frame Generation](https://gpuopen.com/manuals/fsr_sdk/techniques/frame-interpolation/) к тому же устройству и командному списку. Параметр `-Interpolation` требует заголовки `framegeneration/include` и подписанную `amd_fidelityfx_framegeneration_dx12.dll` из SDK. Обычная сборка их не требует.

```powershell
./native/fsr/Build.ps1 -Sdk $env:FSR_SDK -Interpolation
dotnet run --project tests/Dlss -c Release -- .work/fsr-interpolation/ForgeFsr.dll .work/pairs-fhd 1080 --fsr --interpolation
dotnet run --project tests/Dlss -c Release -- .work/fsr-interpolation/ForgeFsr.dll .work/pairs-qhd 1440 --fsr --interpolation
```

Передайте в `FsrSession.TryEnable` полный путь к собранной DLL. Проверьте `InterpolationProvider`. Он равен `null` при обычной сборке, отсутствии DLL генерации или ошибке создания контекста генерации. Во всех трёх случаях остаётся доступным масштабирование. Повторите проверку после смены пресета или разрешения вывода. В расширенной сборке `SetFrame` по-прежнему включает только реконструкцию. Чтобы получить изображение между предыдущей и текущей позициями камеры, на каждом исходном кадре вызывайте `SetInterpolationFrame` вместо `SetFrame`. Передавайте правостороннюю матрицу вида без проекции. Отдельно храните её произведение с проекцией для рендерера.

```csharp
var rgba = new Half[width * height * 4];
foreach (var sample in sequence)
{
    if (sample.Cut) renderer.ResetMotionHistory();
    fsr.SetInterpolationFrame(sample.Camera, sample.View, sample.DeltaMs,
        captureIntermediate: true);
    renderer.Submit(fsr.RenderWidth, fsr.RenderHeight, sample.View * sample.Projection);
    renderer.PresentScaled(width, height, 0);
    if (fsr.TryCaptureIntermediate(rgba)) WriteIntermediate(rgba);
    WriteSourceFrame(renderer);
}
```

Видеокарта обрабатывает восстановленный цвет в линейном FP16, глубину, движение и параметры камеры. Обычный выход и история содержат настоящий кадр. Промежуточная текстура не содержит панелей и указателя. Для вывода на экран есть отдельный оконный режим ниже.

При `captureIntermediate: true` модуль копирует отдельную текстуру в буфер чтения. После показа и до следующего кадра вызовите `TryCaptureIntermediate` с местом под `width × height × 4` значений `Half`. Это синхронное чтение RGBA16F для тестов и экспорта. Без запроса копирования на CPU нет. После сброса истории, изменения размеров выхода, пропуска исходного кадра или повторного чтения метод возвращает `false`. Не используйте старые данные буфера в этом случае. Если нужна только реконструкция, оставьте сборку без `-Interpolation`, чтобы не выделять память для дополнительного контекста.

Тест сохраняет два исходных изображения, результат интерполяции и независимый рендер среднего ракурса из геометрии. Он сравнивает среднюю абсолютную ошибку каналов RGB с копированием каждого соседа и со смешиванием двух кадров. Строка с контрольной меткой интерфейса исключена из метрики. Проверяются последовательные захваты, пропуск, смена качества и размера, обратная глубина и переход к перспективе. Один ракурс не характеризует качество на всех сценах.

## Генерация в игровом окне

Для 3D-проекта [Runner](../../managed/Forge.Runner/README.md#реконструкция-в-окне) на Windows x64 доступны два показа за один исходный кадр. Используйте сборку `-Interpolation` из предыдущего раздела. Задайте `WGPU_BACKEND=dx12` и добавьте SDL2 и SDL2_ttf в PATH.

```powershell
dotnet out/runner/Forge.Runner.dll play --project warehouse --session pair --method fsr --module .work/fsr-interpolation/ForgeFsr.dll --frame-generation on --vsync on --width 1920 --height 1080 --sound off
python -B tests/play_reconstruction.py --method fsr --module .work/fsr-interpolation/ForgeFsr.dll --resize --generation on
python -B tests/play_reconstruction.py --method fsr --module .work/fsr-interpolation/ForgeFsr.dll --resize --generation on --gpu-budget-ms 0.1 --ray-shadows soft --require-reduction
```

Последняя команда проверяет сохранение генерации в момент снижения разрешения. Для этого нужны трассировка лучей и метки времени GPU. Бюджет 0,1 мс намеренно мал. Для игры выберите реальный бюджет, например `--gpu-budget-ms 12`.

При движении модуль записывает на GPU два изображения. Forge выводит промежуточное первым, поверх каждого отдельно накладывает один и тот же интерфейс. Снимки, выбор объекта, история и шаг симуляции относятся к исходному кадру. На паузе при неподвижной сцене, после сброса и при смене размера вывода дополнительного показа нет. Обычная версия модуля продолжит реконструкцию с пометкой `FG unavailable`.

В C# включите `renderer.PresentIntermediates` и передавайте данные через `fsr.SetInterpolationFrame` без чтения на CPU или `ReconstructionController.SetWindowFrame`. Вызовите `PresentScaled` или `PresentCanvas` с действительным HWND и `sync: true`. Проверяйте `LastIntermediatePresented`. Наблюдатель показа должен быть свободен. При наличии дополнительных слоёв или экранного фильтра C# по умолчанию выбирает один показ через v2 или v4. В Runner нельзя совместить этот режим с `--reflex` или `--vsync off`.

Если размером рендера управляет игра через `ScaledReconstruction.Begin`, вызывайте `scaled.SetWindowFrame(camera, view, deltaMs, hwnd, sync, layered: true)` после `Submit` перед `PresentScaled` вместо `SetFrame`. Укажите `layered: true` для фильтров или дополнительных плоскостей. Когда игра неподвижна, меняется только интерфейс, сброшена история или выключена синхронизация, останется один показ. Для движения, заданного в шейдере, передайте `animated: true`. Возвращаемое значение подтверждает запрос, а `LastIntermediatePresented` подтверждает второй показ.

### Генерация после DLSS, DLAA и XeSS

Соберите адаптер FSR с `-Interpolation` и передайте его вместе с адаптерами DLSS или XeSS в `ReconstructionModules`. Включите `scaled.CrossVendorGeneration = true` и `renderer.PresentIntermediates = true`. Выберите метод и масштаб через `scaled.Begin`, затем вызывайте `SetWindowFrame` как описано выше. При выборе DLSS и ручного масштаба 100% получится DLAA. Генератор FSR запускается на выходе выбранного метода. Повторного масштабирования и чтения на CPU нет. Для собственной встроенной генерации при выборе FSR переключатель `CrossVendorGeneration` не требуется.

До завершения фоновой загрузки `GenerationPreparing` равно `true`. После загрузки проверьте `InterpolationProvider` и `GenerationReason`. При отсутствии генератора продолжается обычная реконструкция. Для DLSS или DLAA с Ray Reconstruction требуются данные о лучах и поддержка ABI v7 со стороны рендерера и модуля FSR. После смены размера входа внутри одного пресета нужен ABI v10. При отсутствии поддержки нужной версии Ray Reconstruction остаётся активной без промежуточного кадра. Проверить обе ветви можно через `tests/pair_layers.py --module ... --output ... --vendors ... ...` с новым модулем DLSS и флагом `--guided`, `--expect-fixed-guides` (FSR только с v7) или `--expect-guided-fallback` (FSR без v7). В режиме с генератором оба этапа работают на одном устройстве DX12 и общем списке команд. Векторы движения корректируются по смещению выборки обоих кадров с учётом их размеров. Ортографическая глубина переводится в эквивалентную перспективную. Выход RGBA8 передаётся с функцией переноса sRGB.

Проверка на Windows с установленными модулями и собранным `tests/Dlss` проходит на отдельном рабочем столе. Для проверки резервного режима повторите с копией модуля без библиотеки генерации, другим каталогом вывода и флагом `--expect-upscale-only`.

```powershell
python tests/pair_layers.py --module $fsr --vendors $dlss $xess --output .work/paired-vendors
```

Для статичных панелей, подсказок и фильтров задайте `renderer.RepeatPairOverlays = true`. Оба показа используют одни входные данные. Для каждого изображения Forge рисует дополнительные слои, накладывает HUD, применяет фильтр и добавляет передний план. Шейдеры слоёв видят камеру и глубину исходного кадра. Для стекла и частиц используйте `OverlayQuad.World(...).BeforeReconstruction()`. Разместите все такие плоскости в начале массива, до первой обычной. Forge рисует их во внутреннем разрешении с той же камерой, что у сцены, перед передачей изображения в модуль. Если модуль пропустит кадр, плоскости попадут в обычную композицию один раз. По умолчанию глубина и движение остаются от непрозрачной поверхности за плоскостью. Для движущихся поверхностей доступны [маска и отслеживание плоскости](../renderer/README.md#полупрозрачные-поверхности-при-реконструкции). Для вращения и изменения размера используйте [WorldPlaneBatch](../../managed/Forge.Rendering/README.md#движение-прозрачных-объектов). Проверяйте совмещение на промежуточных кадрах.

Для диагностики после показа с векторами движения вызовите `renderer.RequestPairCapture()`. Сразу после следующего показа и до новой отправки геометрии вызовите `renderer.TryCapturePair(pixels)`. Это одноразовое чтение всего окна BGRA8 вместе с интерфейсом. Без дополнительного показа метод вернёт `false`. Без запроса текстура снимка не создаётся.

```powershell
dotnet build tests/Dlss -c Release
python -B tests/pair_layers.py --module .work/fsr-interpolation/ForgeFsr.dll --output .work/pair-layers
```

Проверка запускается на изолированном рабочем столе Windows. В двух размерах окна она сверяет цвет меток в обоих кадрах, с фильтром и без него, меняет разрешение входа при наличии диапазона и проверяет сброс истории.

Чтобы менять разрешение во время генерации, пересоберите рендерер и модуль с `-Interpolation`. Символ `forge_fsr_present_pair_v5` разрешает ABI v5. Он сохраняет структуру пары v3 и допускает предыдущую глубину другого размера, как v4. Контексты FSR резервируют максимальный вход пресета. В каждом кадре реконструкция и [подготовка генерации](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/blob/7539ae8b6568ad29ed78a753404351daf3b5cca7/Kits/FidelityFX/framegeneration/include/ffx_framegeneration.h) получают текущий `renderSize`. Оба изображения пары остаются в разрешении выхода. Применяйте `TrySetRenderSize` до отправки геометрии, сохраняйте проекцию по размеру вывода.

Для фиксированного ритма задайте `PairIntervalMicros` между 0 и 32000. Ноль оставляет управление синхронизации окна. Runner при активной игре запрашивает половину шага симуляции с этим ограничением. После отправки обеих порций команд движок учитывает уже затраченное время и при необходимости ждёт перед вторым показом. Это синхронный путь, ожидание может увеличить задержку ввода. Проверяйте `LastPairIntervalMicros` и `reconstruction.pairIntervals` в отчёте. Они измеряют время между вызовами показа внутри пары. Частота обновления экрана, пропуски на стороне диспетчера окон и полная задержка до пикселя требуют отдельного измерения.

## Проверка

Используйте новые каталоги для каждой серии.

```powershell
dotnet run --project tests/Dlss -c Release -- .work/fsr/ForgeFsr.dll .work/fsr-fhd 1080 --fsr --visual
dotnet run --project tests/Dlss -c Release -- .work/fsr/ForgeFsr.dll .work/fsr-qhd 1440 --fsr --visual
dotnet run --project tests/Dlss -c Release -- .work/fsr/ForgeFsr.dll .work/fsr-cycle 1080 --fsr --lifecycle
Copy-Item tests/Dlss/compare.html .work/compare.html
```

Режим `--visual` сохраняет кадры на месте и в движении, размеры и выбранную версию FSR в отчёте. `--lifecycle` проверяет отказ при отсутствии данных камеры, восстановление, смену разрешения, перспективу и закрытие. Вне Direct3D 12 этот же тест проверяет отказ без захвата рендерера. `--policy` работает без SDK и GPU.
