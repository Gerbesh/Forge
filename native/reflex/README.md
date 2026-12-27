# NVIDIA Reflex Low Latency в Forge

Модуль для Windows x64, Direct3D 12 и совместимого драйвера NVIDIA. Он вызывает [NVAPI](https://github.com/NVIDIA/nvapi/blob/51e5aae4bc40c3ccd3fb7d4dfd94256e7bfc496e/nvapi.h#L18257-L18571) на устройстве, которым рисует Forge. Управление задержкой работает вместе с TAA, DLSS/DLAA, XeSS, FSR и без сглаживания. Модуль загружается по явному запросу из доверенного файла. SDK и готовая DLL в исходники не входят.

## Сборка и запуск

Кроме [зависимостей Runner](../../managed/Forge.Runner/README.md) нужны PowerShell 7, MSVC x64 с Windows SDK и [исходники NVAPI](https://github.com/NVIDIA/nvapi). Выполните в корне Forge. Для запуска игрового окна добавьте папку с SDL2 и SDL2_ttf в PATH.

```powershell
git clone https://github.com/NVIDIA/nvapi.git .work/nvapi
git -C .work/nvapi checkout --detach 51e5aae4bc40c3ccd3fb7d4dfd94256e7bfc496e
pwsh -File native/reflex/Build.ps1 -Sdk .work/nvapi
python -B tools/build_runner.py
dotnet out/runner/Forge.Runner.dll create warehouse --sample depot
$env:WGPU_BACKEND = 'dx12'
dotnet out/runner/Forge.Runner.dll play --project warehouse --session latency --width 1920 --height 1080 --sound off --method taa --reflex on --reflex-module .work/reflex/ForgeReflex.dll --vsync off
```

Скрипт копирует лицензию SDK в `.work/reflex/NVAPI-License.txt` рядом с модулем. Создайте проект один раз. В следующих запусках достаточно команды `play`.

После подготовки устройства DX12 вызов `ReflexSession.TryProbe(absoluteDll, out reason)` проверяет поддержку через `NvAPI_D3D_GetSleepStatus`. Он не устанавливает режим сна, не создаёт сессию и не добавляет метки в кадр. Для проверки пересоберите модуль с экспортом `forge_reflex_probe`. Прямое включение через `TryEnable` работает и со старыми модулями. Успешная проверка не гарантирует активацию. Для этого проверяйте `ReflexController.Confirmed` после вывода кадров.

| Параметр | Действие |
| --- | --- |
| Без `--reflex` | Обычная работа без загрузки модуля и меток NVAPI. |
| `--reflex on` | Драйвер регулирует начало кадра. F8 переключает On и Off. |
| `--reflex boost` | Дополнительно запрашивает повышенные частоты GPU, что может увеличить энергопотребление. F8 переключает Boost и Off. |
| `--reflex off` | Сохраняет измерения и ограничитель. F8 включает On. |
| `--reflex-limit 120` | Задаёт минимальный интервал 8334 мкс. Допустимы 1–1000 FPS или 0 без ограничения. |
| `--vsync off` | Запрашивает вывод без вертикальной синхронизации, по умолчанию включена. Драйвер может переопределить запрос. |

Переключение применяется между кадрами. Пока драйвер не подтвердил состояние низкой задержки, в заголовке видно `Reflex pending`. На паузе плеер проверяет ответ до 32 кадров. Если состояние всё ещё расходится с запросом, появляется `Reflex unconfirmed`. Дальше проверка повторяется при работе игры без принудительной перерисовки на паузе. Драйвер подтверждает флаг низкой задержки, частоты GPU отдельно не проверяются.

Если DLL отсутствует, устройство не поддерживается или произошла ошибка, игра продолжит работу. В заголовке появится `Reflex unavailable`. Причина записывается в `reflex.reason` итогового JSON. Значение `reflex.active` отражает выбранный модулем режим. Состояние драйвера проверяйте по `reflex.driver.driverEnabled`, `gameSleep` и коду `sleepQuery`. Фактический интервал `driverIntervalUs` может превышать `minimumIntervalUs`.

В JSON от `play` поле `reflex.current` описывает текущий режим, а `reflex.previous` хранит до 16 предыдущих отрезков в порядке переключения. Для каждого отрезка доступны режим, подтверждение драйвера и `simulationToGpu` с числом кадров и распределением задержки. После F8 первый кадр с новым режимом начинает новый отрезок. Сравнивайте выборки с одинаковой нагрузкой. Драйвер может не успеть вернуть данные последних кадров перед переключением, поэтому проверяйте `measured` и `samples`. Когда данных ещё нет, перцентили равны `null`.

## Цикл C#

На потоке вывода вызовите `FrameRenderer.Prepare()`, задайте сцену и передайте абсолютный путь к DLL. В процессе может работать одна сессия. Пример для заранее подготовленного рендерера и окна с ненулевым HWND.

```csharp
ReflexSession.TryEnable(renderer, Path.GetFullPath(module), ReflexMode.On, 0,
    out var latency, out string reason);
try
{
    if (latency == null) Console.Error.WriteLine(reason);
    while (FrameDue())
    {
        if (latency != null && !latency.BeginFrame()) { latency.Dispose(); latency = null; }
        PollInputAndSimulate();
        if (latency != null && !latency.BeginRender()) { latency.Dispose(); latency = null; }
        renderer.Submit(width, height, viewProjection);
        renderer.Present(hwnd, sync: false);
    }
    if (latency != null) Console.WriteLine(latency.Report());
}
finally
{
    latency?.Dispose();
    FrameRenderer.DetachWindow();
    FrameRenderer.Shutdown();
}
```

1. Вызывайте `BeginFrame()` один раз перед чтением ввода для нового кадра. Модуль вызывает `NvAPI_D3D_Sleep` и ставит метку начала симуляции даже в Off. В паузе дождитесь события без извлечения его из очереди.
2. `BeginRender()` завершает симуляцию и начинает отправку команд. Он резервирует `NextPresentationObserver` на один показ. Между этим вызовом и показом не заменяйте наблюдатель.
3. После `Submit` или `SubmitTracked` покажите кадр через `Present` или `PresentCanvas`. Оставшиеся три метки ставятся после последней отправки команд и вокруг показа изображения wgpu. Запуск без окна не даёт полного набора меток.
4. Меняйте режим через `TryConfigure(mode, minimumIntervalUs)` между кадрами. При ошибке читайте `LastError` и завершите сессию. `Dispose()` отключает режим и освобождает сессию. Модуль остаётся загруженным до освобождения устройства в `FrameRenderer.Shutdown()`, потому что драйвер может сохранить адреса функций.

## Несколько режимов в одной игре

`ReflexController` ведёт статистику текущего режима в одном окне. Создайте его на потоке показа после подготовки устройства. Для кадров без показа, потери окна или сворачивания вызовите `Suspend()`. Следующий вызов `BeginFrame` создаст сессию заново. Освободите контроллер до `FrameRenderer.Shutdown()`.

```csharp
using var latency = new ReflexController(renderer, Path.GetFullPath(module));
while (FrameDue())
{
    try
    {
        latency.BeginFrame(selectedMode);
        PollInputAndSimulate();
        if (latency.InFrame) latency.BeginRender();
        renderer.Submit(width, height, viewProjection);
        renderer.Present(hwnd, sync: false);
        if (latency.InFrame) latency.EndFrame();
    }
    finally
    {
        if (latency.InFrame) latency.Suspend();
    }
}
latency.Refresh();
Console.WriteLine(latency.Statistics());
```

* При ошибке драйвера кадр можно вывести обычным способом. `Reason` сохраняет причину до `Suspend()`. Проверяйте `Confirmed` и `Latest`. Режим Boost запрашивает повышение частот. Фактические частоты это API не измеряет.
* `ReflexMode.Off` сохраняет метки для сравнения. Чтобы полностью отключить модуль, вызовите `Suspend()` и пропускайте `BeginFrame`. При собственном лимите FPS оставьте `minimumIntervalUs` равным нулю. Парный вывод промежуточных кадров и второй наблюдатель показа с контроллером несовместимы.
* Для кадров меню, паузы и прогрева вызывайте `EndFrame(includeInStatistics:false)`. Контроллер завершит все метки и обновит состояние драйвера. Такие кадры входят в `Frames`, но не влияют на `Measured` и процентили, даже если результат пришёл с задержкой.
* В начале измерения вызовите `ResetStatistics()` между кадрами. Смена режима или интервала также начинает новое измерение. Драйвер возвращает перекрывающиеся истории. Контроллер учитывает каждый завершённый ID один раз и отбрасывает запоздавшие результаты предыдущего режима.
* `Refresh()` запрашивает свежий отчёт без ожидания незаконченных кадров. `Statistics()` сортирует копию последних 4096 измерений и возвращает медиану, p95 и p99 в мс. Вызывайте его за пределами цикла отрисовки. `Frames` считает показанные кадры, `Measured` — завершённые измерения за весь период, `Samples` — размер текущей выборки. При отсутствии временных меток значения задержки равны `null`.

## Проверка и границы измерений

```powershell
dotnet run --project tests/Dlss -c Release -- --policy
python -B tests/reflex_test.py --module .work/reflex/ForgeReflex.dll --output .work/latency-test
python -B tests/play_reconstruction.py --method taa --reflex-module .work/reflex/ForgeReflex.dll --resize --output .work/latency-player
```

Используйте новые каталоги для результатов. Первая команда проверяет параметры без GPU. Вторая открывает окно на изолированном рабочем столе Windows в 1920×1080 и 2560×1440. Тест меняет режимы в прямом и обратном порядке, пересоздаёт устройство и проверяет шесть меток на кадр, состояние режима в драйвере и временные отметки GPU. Третья команда проверяет переключение F8, ограничитель и изменение размера игрового окна.

`Report()` запрашивает до 64 записей драйвера. Они могут отставать от текущего кадра. Сопоставляйте их по ID, особенно при смене режима. Отсутствующие этапы могут быть нулевыми. При неполной записи `SimulationToGpuMs` возвращает `null`. Время от начала симуляции до завершения работы GPU не включает предшествующее ожидание, задержку физического устройства ввода и вывод пикселя монитором. Измерение полной задержки требует отдельной проверки. Frame Warp и внешняя телеметрия PCL Stats в модуле отсутствуют.
