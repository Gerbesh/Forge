# NVIDIA DLSS Super Resolution и DLAA

Дополнительный модуль для Forge.Rendering, Windows x64, Direct3D 12 и совместимой видеокарты GeForce RTX. Приложение само выбирает режим. Базовые сборки Forge не зависят от NGX. Модуль работает в `Submit` → `PresentScaled` до наложения интерфейса. Он не меняет `Draw`, статические захваты CLI и окно Runner на SDL.

## Локальная сборка

Потребуются MSVC x64, Windows SDK, PowerShell 7, Rust, .NET 10 и [NVIDIA DLSS SDK](https://github.com/NVIDIA/DLSS/tree/9981c6350dc58c0ce21f024fd65e31e851c31689). Проверьте [условия NVIDIA](https://github.com/NVIDIA/DLSS/blob/9981c6350dc58c0ce21f024fd65e31e851c31689/LICENSE.txt) перед использованием и поставкой. Заголовки, статическая библиотека и подписанная DLL остаются вне Git. Скрипт проверяет подпись выпуска NVIDIA и кладёт его рядом с модулем в локальный каталог. Совместное использование с другой инициализацией NGX на том же устройстве не поддерживается.

Из корня Forge

```powershell
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
./native/dlss/Build.ps1 -Sdk $env:DLSS_SDK
$env:WGPU_BACKEND = 'dx12'
```

Переменная `DLSS_SDK` должна указывать на корень SDK с каталогами `include`, `lib/Windows_x86_64/x64` и `lib/Windows_x86_64/rel`. Устанавливайте графический API до создания устройства.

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
* `renderer.LastDx12Status` показывает результат прохода. При отказе или занятом слоте сработает встроенный TAA. При неподвижной сцене ранее принятый результат может использоваться повторно. Проверяйте число вычислений и сбросов через `dlss.Statistics`. Освобождайте сессию на потоке рендеринга до выключения устройства. Не сохраняйте и не переносите указатели эффекта.
* Для управления задержкой подключите [NVIDIA Reflex](../reflex/README.md) отдельно. Frame Generation, Ray Reconstruction и вывод DLSS через Vulkan пока не поддерживаются.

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

В каждом каталоге со снимками есть `report.json`. Поле `staticChange` показывает среднюю абсолютную разницу зелёного канала между соседними неподвижными кадрами на шкале 0–255. Измеряется восемь переходов после полного цикла. Поворот камеры включает 48 кадров прогрева и 64 замера. `gpuMs` — время мира и экранного прохода вместе, `screenMs` — экранный проход с реконструкцией и интерфейсом. Это метки GPU, не частота кадров на дисплее. Тест `--lifecycle` дополнительно проверяет резервный вывод, смену размера и выгрузку. На Vulkan он проверяет отказ без изменения рендерера.
