# Intel XeSS Super Resolution и Native AA

Модуль для Windows x64 и Direct3D 12. Работает с `Forge.Rendering` при выводе через `Submit` и `PresentScaled`. Модуль запрашивает у XeSS разрешение сцены и создаёт контекст на том же устройстве, что и Forge. Поддержку определяет результат инициализации на выбранном устройстве.

## Сборка

Возьмите [Intel XeSS SDK](https://github.com/intel/xess/tree/de0fb9c1c510661c571164e1418ceca8101dab69) и ознакомьтесь с его [условиями](https://github.com/intel/xess/blob/de0fb9c1c510661c571164e1418ceca8101dab69/LICENSE.txt). Нужны PowerShell 7, MSVC x64, Windows SDK с DXC, Rust и .NET 10. Укажите корень SDK с каталогами `bin` и `inc` в `XESS_SDK`.

```powershell
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
./native/xess/Build.ps1 -Sdk $env:XESS_SDK
$env:WGPU_BACKEND = 'dx12'
```

Локальный каталог `.work/xess` содержит модуль, подписанную библиотеку Intel и её лицензию. Файлы SDK не входят в базовую сборку. Не загружайте модули из папок, доступных для записи посторонним.

## Использование

```csharp
FrameRenderer.Prepare(WarmupPipelines.ForwardMotion | WarmupPipelines.Temporal);
renderer.TemporalReconstruction = true;
if (!XessSession.TryEnable(renderer, libraryPath, width, height,
                           XessMode.Quality, out var xe, out var reason))
    Console.WriteLine(reason);
using (xe)
{
    while (running)
    {
        renderer.Submit(xe?.RenderWidth ?? width, xe?.RenderHeight ?? height, camera);
        renderer.PresentScaled(width, height, window, hud: hud);
        // Обновление мира, камеры и ввод остаются у игры.
    }
}
FrameRenderer.Shutdown();
```

`libraryPath` указывает на абсолютный путь к `ForgeXess.dll`. Параметр `NativeAA` сохраняет полное разрешение. Также доступны `UltraQualityPlus`, `UltraQuality`, `Quality`, `Balanced`, `Performance`, `UltraPerformance`. Для смены качества и размера между кадрами используйте `xe.TryConfigure(width, height, mode, out reason)`. При неудаче остаётся прежняя конфигурация. Методы сброса истории и статистики общие с [DLSS](../dlss/README.md).

Для переменного входа модуль спрашивает у XeSS границы через [xessGetOptimalInputResolution](https://github.com/intel/xess/blob/main/doc/xess_sr_developer_guide_english.md#fixed-input-resolution). Считайте `xe.InputRange` после настройки, получите размеры через `Scale(percent)` и вызовите `xe.TrySetRenderSize(w,h)` до следующего `Submit`. При совпадении минимума с рекомендацией доступно только повышение детализации. Native AA остаётся фиксированным. Старый модуль без `forge_xess_range` работает с рекомендацией. Для проверки используйте `--xess --dynamic` в тесте ниже.

На входе преобразуем sRGB в линейный FP16 и вычитаем смещение проекции из движения. XeSS получает скорость RG16F в пикселях сцены, глубину и цвет до наложения интерфейса. После обработки второй вычислительный шейдер кодирует цвет для экранного прохода. При отказе модуль оставляет кадр встроенному TAA. Снимки состояния сохраняются в приложении, указатели ресурсов действуют только на время записи команд.

Дополнительные текстуры занимают 12 байт на пиксель сцены и 8 байт на пиксель вывода без выравнивания и внутренних ресурсов Intel. При смене размера до четырёх слотов команд могут удерживать разные входные буферы. Повторный размер использует уже выделенный буфер, если он ещё доступен. Проверен режим LDR. Vulkan, интерполяция кадров и XeLL в этом модуле отсутствуют.

## Проверка

```powershell
$env:WGPU_BACKEND = 'dx12'
$module = '.work/xess/ForgeXess.dll'
dotnet run --project tests/Dlss -c Release -- $module .work/xess-fhd 1080 --xess --visual
dotnet run --project tests/Dlss -c Release -- $module .work/xess-qhd 1440 --xess --visual
dotnet run --project tests/Dlss -c Release -- $module .work/xe-switch 1080 --xess --lifecycle
Copy-Item tests/Dlss/compare.html .work/
```

Откройте `.work/compare.html`. Если рядом есть и каталоги `live-fhd`, `live-qhd` из проверки NVIDIA, в списках появятся обе технологии. Для сравнения выбирайте одинаковое выходное разрешение. У разных поставщиков режимы с одним названием могут использовать разные размеры сцены. Например, на RTX 4060 Ti в Full HD у XeSS Quality вход 1130×636, у DLSS Quality — 1280×720. Размеру 1280×720 у XeSS соответствует Ultra Quality.

`--visual` ограничивает частоту запросов и пропускает замеры GPU. Для замеров уберите флаг. Все варианты проверяют историю на повороте, сброс при скачке камеры, колебания неподвижного кадра и однопиксельный маркер интерфейса. Отдельная проверка `--lifecycle` подаёт неподходящий размер, возвращает правильный, переключается на Native AA с изменением разрешения и выключает модуль.
