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

## Проверка

Используйте новые каталоги для каждой серии.

```powershell
dotnet run --project tests/Dlss -c Release -- .work/fsr/ForgeFsr.dll .work/fsr-fhd 1080 --fsr --visual
dotnet run --project tests/Dlss -c Release -- .work/fsr/ForgeFsr.dll .work/fsr-qhd 1440 --fsr --visual
dotnet run --project tests/Dlss -c Release -- .work/fsr/ForgeFsr.dll .work/fsr-cycle 1080 --fsr --lifecycle
Copy-Item tests/Dlss/compare.html .work/compare.html
```

Режим `--visual` сохраняет кадры на месте и в движении, размеры и выбранную версию FSR в отчёте. `--lifecycle` проверяет отказ при отсутствии данных камеры, восстановление, смену разрешения, перспективу и закрытие. Вне Direct3D 12 этот же тест проверяет отказ без захвата рендерера. `--policy` работает без SDK и GPU.
