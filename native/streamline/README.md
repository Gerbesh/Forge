# NVIDIA DLSS Frame Generation в Forge

Экспериментальный вывод для Windows x64 и Direct3D 12. За вывод в одно окно отвечает Streamline, включая метки и ожидание Reflex. Доступность проверяется по LUID устройства Forge. Модуль не требуется для обычного рендера, DLSS Super Resolution или DLAA. Сборка и тесты используют [Streamline 2.14.16](https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16) и MSVC x64. SDK и библиотеки NVIDIA хранятся локально. Перед распространением изучите условия поставщика.

## Сборка

Распакуйте SDK в `.work/streamline-sdk`. Скрипт проверяет подписи шести release-библиотек и собирает адаптер в выделенном каталоге. Указывайте только доверенный каталог со штатными файлами. Не смешивайте библиотеки разных версий.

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

Оставьте последнюю плоскость интерфейса для `output.Present`. Нужен BGRA8 с предумноженной альфой в размере всего окна. Не добавляйте этот же интерфейс при отрисовке сцены. Для области внутри окна используйте `PresentCanvas` с нулевым HWND. Внешняя область остаётся за границей интерполяции. Рендерер за один проход подготавливает цвет, сцену без UI, отдельный UI, глубину и движение к предыдущему кадру в единицах UV. Промежуточный кадр не двигает симуляцию. Контракт заимствования ресурсов описан в [forge_renderer.h](../renderer/forge_renderer.h).

`GeneratedFrames` по умолчанию равен 1. Более высокие значения разрешены только до `Last.MaximumGenerated`. Системы с несколькими дополнительными кадрами требуют отдельной проверки. Для включения `VSync` сначала проверьте `Last.SupportsVSync`. На паузе или в полноэкранном меню передайте `enabled: false`, перед длительной остановкой между кадрами вызовите `Pause()`. Не подключайте одновременно отдельный ReflexSession или парный вывод FSR. В случае ошибки остановите сессию и вернитесь к обычному выводу. Не продолжайте кадр после ошибки драйвера.

## Что проверяет тест

В изолированном окне проверяются два разрешения, контрольные пиксели UI, совпадение остального кадра со сценой, переход к области окна, отключение, возобновление и разрыв истории. `CaptureDisplay` читает исходный кадр приложения в RGBA8 перед выводом. Интерполированный кадр внутри драйвера этим способом прочитать нельзя.

Смотрите `fg-1080.json` и `fg-1440.json`. Поле `Status` содержит флаги ошибок. Поле `Presented` отражает `numFramesActuallyPresented` из [руководства NVIDIA](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideDLSS_G.md). Нулевой статус сам по себе не подтверждает интерполяцию. При потере фокуса Streamline может выдавать только один кадр. В таком случае изолированный тест печатает `INCONCLUSIVE`.

Для ручной проверки на машине с поддержкой DLSS-G добавьте `--foreground` и укажите новый каталог вывода. Появятся два окна по очереди. Оставьте каждое в фокусе. Этот режим требует зарегистрированных двойных показов и до, и после паузы. Даже успешный тест не измеряет физическую частоту развёртки, задержку управления или качество синтезированных кадров.
