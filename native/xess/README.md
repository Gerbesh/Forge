# Intel XeSS Super Resolution и Native AA

Модуль для Windows x64 с Direct3D 12 или Vulkan. Работает с `Forge.Rendering` при выводе через `Submit` и `PresentScaled`. Модуль запрашивает у XeSS разрешение сцены и создаёт контекст на том же устройстве, что и Forge. Поддержку определяет результат инициализации на выбранном устройстве.

## Сборка

Возьмите [Intel XeSS SDK](https://github.com/intel/xess/tree/de0fb9c1c510661c571164e1418ceca8101dab69) и ознакомьтесь с его [условиями](https://github.com/intel/xess/blob/de0fb9c1c510661c571164e1418ceca8101dab69/LICENSE.txt). Нужны PowerShell 7, MSVC x64, Windows SDK с DXC, Rust и .NET 10. Укажите корень SDK с каталогами `bin` и `inc` в `XESS_SDK`.

```powershell
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
./native/xess/Build.ps1 -Sdk $env:XESS_SDK
$env:WGPU_BACKEND = 'dx12'
```

Локальный каталог `.work/xess` содержит модуль, подписанную библиотеку Intel и её лицензию. Файлы SDK не входят в базовую сборку. Не загружайте модули из папок, доступных для записи посторонним.

### Vulkan

Для Vulkan нужны [заголовки Intel с xess_vk.h](https://github.com/intel/xess/blob/de0fb9c1c510661c571164e1418ceca8101dab69/inc/xess/xess_vk.h), [Vulkan-Headers](https://github.com/KhronosGroup/Vulkan-Headers/tree/v1.3.281) с `include/vulkan/vulkan.hpp` и DXC с поддержкой SPIR-V.

```powershell
./native/xess/Build.ps1 -Sdk $env:XESS_SDK -VulkanHeaders $env:VULKAN_HEADERS -SpirvCompiler $env:SPIRV_DXC
$env:WGPU_BACKEND = 'vulkan'
$module = '.work/xess-vulkan/ForgeXessVulkan.dll'
dotnet run --project tests/Dlss -c Release -- $module .work/vk-xe-planes 1080 --xess --vulkan
dotnet run --project tests/Dlss -c Release -- $module .work/vk-xe-drs 1440 --xess --dynamic
```

Forge проверяет Vulkan 1.3, две очереди в первом графическом семействе, `VK_EXT_mutable_descriptor_type`, целочисленные операции и форматы хранилищ. При запуске модуль сопоставляет требования загруженной библиотеки Intel с включёнными возможностями устройства. Когда они не совпадают, модуль отказывает до создания контекста. Для фоновой подготовки можно использовать `ScaledReconstruction` или `ReconstructionController.BackgroundReconstruction`. При смене API выбирайте модуль по `FrameRenderer.Backend` после подготовки устройства.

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

`libraryPath` указывает на абсолютный путь к `ForgeXess.dll` или `ForgeXessVulkan.dll`. Параметр `NativeAA` сохраняет полное разрешение. Также доступны `UltraQualityPlus`, `UltraQuality`, `Quality`, `Balanced`, `Performance`, `UltraPerformance`. Для смены качества и размера между кадрами используйте `xe.TryConfigure(width, height, mode, out reason)`. При неудаче остаётся прежняя конфигурация. Методы сброса истории и статистики общие с [DLSS](../dlss/README.md).

Для переменного входа модуль спрашивает у XeSS границы через [xessGetOptimalInputResolution](https://github.com/intel/xess/blob/main/doc/xess_sr_developer_guide_english.md#fixed-input-resolution). Считайте `xe.InputRange` после настройки, получите размеры через `Scale(percent)` и вызовите `xe.TrySetRenderSize(w,h)` до следующего `Submit`. При совпадении минимума с рекомендацией доступно только повышение детализации. Native AA остаётся фиксированным. Старый модуль без `forge_xess_range` работает с рекомендацией. Для проверки используйте `--xess --dynamic` в тесте ниже.

На входе преобразуем sRGB в линейный FP16 и вычитаем смещение проекции из движения. XeSS получает скорость RG16F в пикселях сцены, глубину и цвет до наложения интерфейса. После обработки второй вычислительный шейдер кодирует цвет для экранного прохода. При отказе модуль оставляет кадр встроенному TAA. Снимки состояния сохраняются в приложении, указатели ресурсов действуют только на время записи команд.

В Direct3D 12 дополнительные текстуры занимают 12 байт на пиксель сцены и 8 байт на пиксель вывода без выравнивания и внутренних ресурсов Intel. При смене размера до четырёх слотов команд могут удерживать разные входные буферы. Повторный размер использует уже выделенный буфер, если он ещё доступен. В Vulkan общий набор на максимальный размер входа требует 17 байт на пиксель с учётом глубины R32F и маски R8 плюс 8 байт на пиксель вывода. Каждый слот получает собственные дескрипторы. Проверен режим LDR. В этом модуле нет интерполяции кадров и XeLL.

### Регрессия движущейся маски

В тесте `--xess --vulkan` при смене масштаба и появлении движущейся плоскости на RTX 4060 Ti зафиксированы неверный пиксель HUD, зависание и событие драйвера 153. В исходной реализации только маска меняла размер выделенного изображения в зависимости от наличия плоскости. Теперь шейдер подготовки переносит маску в постоянную текстуру тех же размеров, что и остальные входы, и пишет ноль при её отсутствии. Внутренняя причина ошибки драйвера не установлена. После изменения при 1920×1080 и 2560×1440 прошли переключения, по 60 обработанных кадров и проверка HUD как со слоем валидации Vulkan, так и без него.

### Поток контекста и смена проекции

При быстром переходе между разными проекциями и Native AA в QHD драйвер один раз сообщил о потере устройства. Предыдущий адаптер мог создавать контекст, вызывать обработку кадра и удалять его в разных потоках. В соответствии с [правилами Intel](https://github.com/intel/xess/blob/de0fb9c1c510661c571164e1418ceca8101dab69/doc/xess_sr_developer_guide_english.md#thread-safety) все обращения к XeSS для каждой сессии Direct3D 12 и Vulkan выполняет один выделенный поток. Вызывающая сторона последовательно обращается к сессии и сохраняет командный буфер до возврата из функции записи. Компиляция идёт в фоне. В Vulkan на время загрузки весов и освобождения контекста Forge синхронизирует доступ к очереди с рендерером. Собирайте модуль Vulkan и библиотеку рендерера вместе. Прежняя версия Vulkan без синхронизации не подключается.

В тестах `--xess --dx12` и `--xess --vulkan` чередуются Native AA, разный масштаб, движущийся слой и обратная глубина. Проверяется и закрытие сразу после запроса нового режима, пока кадр обрабатывается на GPU. Для обновления Direct3D 12 пересоберите `ForgeXess.dll` даже при сохранении прежней версии библиотеки Intel.

## Проверка

```powershell
$env:WGPU_BACKEND = 'dx12'
$module = '.work/xess/ForgeXess.dll'
dotnet run --project tests/Dlss -c Release -- $module .work/xess-fhd 1080 --xess --visual
dotnet run --project tests/Dlss -c Release -- $module .work/xess-qhd 1440 --xess --visual
dotnet run --project tests/Dlss -c Release -- $module .work/xe-switch 1080 --xess --lifecycle
dotnet run --project tests/Dlss -c Release -- $module .work/xe-thread-fhd 1080 --xess --dx12
dotnet run --project tests/Dlss -c Release -- $module .work/xe-thread-qhd 1440 --xess --dx12
Copy-Item tests/Dlss/compare.html .work/
```

Откройте `.work/compare.html`. Если рядом есть и каталоги `live-fhd`, `live-qhd` из проверки NVIDIA, в списках появятся обе технологии. Для сравнения выбирайте одинаковое выходное разрешение. У разных поставщиков режимы с одним названием могут использовать разные размеры сцены. Например, на RTX 4060 Ti в Full HD у XeSS Quality вход 1130×636, у DLSS Quality — 1280×720. Размеру 1280×720 у XeSS соответствует Ultra Quality.

`--visual` ограничивает частоту запросов и пропускает замеры GPU. Для замеров уберите флаг. Все варианты проверяют историю на повороте, сброс при скачке камеры, колебания неподвижного кадра и однопиксельный маркер интерфейса. Отдельная проверка `--lifecycle` подаёт неподходящий размер, возвращает правильный, переключается на Native AA с изменением разрешения и выключает модуль.
