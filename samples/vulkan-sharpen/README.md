# Vulkan · повышение резкости и масштабирование

Этот пример использует [общий HLSL](../dx12-sharpen/sharpen.hlsl) с вариантом для DirectX 12. Компилятор переводит его в SPIR-V, Rust встраивает результат в библиотеку. Во время игры модулю достаточно устройства, очереди команд движка и указателя на `vkGetDeviceProcAddr`. Отдельное окно и чтение кадра на CPU не нужны.

## Сборка

Нужны Rust с Cargo и [DXC с поддержкой SPIR-V](https://github.com/microsoft/DirectXShaderCompiler/releases). Если в PATH установлен вариант без SPIR-V, задайте `FORGE_DXC` с полным путём к другой сборке компилятора. Команды выполняются из корня репозитория.

Windows x64, PowerShell

```powershell
cargo build --manifest-path samples/vulkan-sharpen/Cargo.toml --release --locked
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
$env:WGPU_BACKEND = 'vulkan'
dotnet run --project tests/Rendering -c Release -- --native-only --vulkan-module "$PWD/samples/vulkan-sharpen/target/release/forge_vulkan_sharpen.dll"
```

Linux x64

```sh
cargo build --manifest-path samples/vulkan-sharpen/Cargo.toml --release --locked
cargo build --manifest-path native/renderer/Cargo.toml --release --locked
WGPU_BACKEND=vulkan dotnet run --project tests/Rendering -c Release -- --native-only --vulkan-module "$PWD/samples/vulkan-sharpen/target/release/libforge_vulkan_sharpen.so"
```

## Подключение

1. Загрузите библиотеку из доверенного каталога и получите три экспортированные функции. Вызовите `forge_vulkan_sharpen_create(float strength)` со значением от 0 до 1. При нуле остаётся билинейное масштабирование. Нулевой адрес контекста означает ошибку.
2. Передайте адрес `forge_vulkan_sharpen_record` и контекст в `FrameRenderer.VulkanEffect`. Обновлять ресурсы приложения внутри обработчика нельзя. Обработчик создаёт конвейер при первом обращении, использует свой набор дескрипторов для каждого из четырёх слотов и заполняет выходную текстуру группами 8×8.
3. Проверьте `LastNativeStatus` после вывода. При отказе модуля, другом API или занятом слоте движок выводит обычный кадр.
4. Снимите обработчик со всех экземпляров рендерера и вызовите `FrameRenderer.DrainVulkan()`. Только при успехе вызовите `forge_vulkan_sharpen_destroy(context)` и освобождайте библиотеку. Завершайте работу графического устройства после этого шага.

[Граница C ABI](../../native/renderer/forge_renderer.h) описывает форматы и состояния изображений. [Проверка](../../tests/Rendering/NativePassTests.cs) работает вне экрана, проверяет метаданные, отказ после записи, повторное использование слотов, смену разрешения, каналы, выбор объекта, историю TAA и отдельный HUD. Строки `Vulkan ... changed` означают реальное выполнение вычислительного шейдера. Без аргумента `--vulkan-module` проверяются только передача ресурсов и отказ.
