# Forge Runner

Хост для Windows, Linux и macOS. Запускает проект по `game.toml`, загружает его C# и использует общие со Studio планировщик, симуляцию, рендерер и инструменты MCP. Команды возвращают JSON. Для игры в окне на Linux или Windows есть режим `play`. Полная Studio с инспектором и редактором маршрута работает на Windows.

[Управление выпусками](../../tools/delivery.md) доступно через `dotnet out/runner/Forge.Runner.dll release`, `publish` и `update`. Команды работают с уже собранным Windows-плеером. Хост не загружает игровые DLL. Для совместимого переноса записи на Windows параметр `--migrate-saves player` отдельно разрешает проверку в процессах обоих плееров.

## Подготовка

В корне исходников выполните следующие команды. Нужны Python 3.11+, Rust со сборочной цепочкой C и [.NET SDK](../../global.json). На Linux и macOS замените `python` на `python3`, если это имя интерпретатора. Сборка использует три Cargo.lock. Установка чужих игр или адаптеров не требуется.

```sh
python -B tools/build_runner.py
dotnet out/runner/Forge.Runner.dll doctor
dotnet out/runner/Forge.Runner.dll create coast --sample line
dotnet out/runner/Forge.Runner.dll validate --project coast
dotnet out/runner/Forge.Runner.dll scenario ferry --project coast --session trial
```

Создание сохраняет существующие папки. Для повторной игры выберите новое имя сеанса. Если нужен другой шаблон, замените `line` на `depot`, `cleanup` или `orbit`.

| Проект | Сценарий | Последний шаг | Ожидаемый результат |
| --- | --- | ---: | --- |
| depot | delivery | 120 | Одна доставка |
| cleanup | exit | 320 | 75% довольных посетителей |
| cleanup | cafe | 320 | 56% довольных посетителей |
| orbit | orbit | 240 | 84 очка |
| line | ferry | 310 | 26 человек на пароме |

Сценарий описан в `scenarios/<имя>.json`. Ввод применяется перед следующим шагом, поэтому несколько команд с одинаковым `at` сохраняют порядок. Команда `scenario` сверяет результат с повтором от начала перед сохранением. Поездка заканчивается на шаге 300, ещё 10 шагов входят в проверку сценария.

## Игра в окне

Для Ubuntu 24.04 x64 нужны драйвер Vulkan, рабочий стол, SDL2, SDL2_ttf и DejaVu Sans. На Windows x64 применяются те же библиотеки SDL2 и системный Segoe UI. На macOS режим окна пока не проверен. Только команда `play` загружает SDL. Эти библиотеки не входят в комплект Runner.

```sh
sudo apt install libsdl2-2.0-0 libsdl2-ttf-2.0-0 fonts-dejavu-core
dotnet out/runner/Forge.Runner.dll create warehouse --sample depot
dotnet out/runner/Forge.Runner.dll play --project warehouse --session evening --locale ru --width 1920 --height 1080
dotnet out/runner/Forge.Runner.dll replay --project warehouse --session evening
```

Создание проекта нужно один раз. Чтобы продолжить, повторите `play` с тем же именем сессии. Можно выбрать ветку через `--branch`. Для проекта с исходным кодом нужен .NET SDK. Допустим и готовый модуль `Game.dll` без `Game.csproj`. Запускайте только доверенный игровой код.

В «Депо 07» нажмите D. На шаге 40 курьер остановится у ящика. Нажмите на ящик и выберите свободное место на полу или щёлкните «Освободить проход». При втором способе посылка будет доставлена на шаге 96. После закрытия окна `replay` проверит всю запись. При успехе поле `matchesHead` равно `true`.

| Управление | Действие |
| --- | --- |
| Левая кнопка мыши | Выбрать объект по ID видимого пикселя или нажать кнопку |
| Правая кнопка мыши и движение, Q и E | Повернуть трёхмерную сцену |
| Колесо, плюс и минус, Home | Изменить масштаб или вернуть исходный вид |
| Tab, Shift+Tab, вверх, вниз, Enter | Обойти доступные действия и выполнить выбранное |
| Пробел | Поставить на паузу или продолжить. Потеря фокуса ставит игру на паузу |
| R | Начать заново в новой ветке от `origin`, сохранив предыдущую |
| F12 | Сохранить сцену с интерфейсом из буфера окна в `screens` внутри сессии |
| Ctrl+Q или закрытие окна | Сохранить запись и вывести в терминал отчёт с хешем, результатом и путями к снимкам |

У плеера пока нет звука. wgpu строит сцену и интерфейс, SDL выводит их через потоковые текстуры с копированием через оперативную память. Шрифт растрируется через [SDL_ttf](https://wiki.libsdl.org/SDL2_ttf/TTF_RenderUTF8_Blended_Wrapped). Маски глифов, карточка и панели обновляются при изменениях. Режим окна не предназначен для сравнения производительности с прямым выводом на GPU.

`python -B tests/window_player_test.py --frames out/window-frames` запускает отдельные окна в двух разрешениях. На Linux нужны `xvfb` и `xdotool`, на Windows тест создаёт неактивный рабочий стол. Тест проверяет выбор объекта, движение камеры, фокус кнопок, 2D и 3D, сохранение, возврат к началу в новой ветке и повтор исходной. Путь для PNG должен быть свободен.

## Отдельная игра для Linux x64

На Linux x64 из корня Forge выполните следующие команды. В первой команде собираются три нативные библиотеки, Runner и отдельный исполняемый файл игры со средой .NET. Нужны те же инструменты, что и при сборке Runner, а также доступ к пакету среды .NET для Linux и зависимостям Cargo.

```sh
python3 -B tools/build_runner.py --player
dotnet out/runner/Forge.Runner.dll create my_depot --sample depot
dotnet out/runner/Forge.Runner.dll build linux --release --project my_depot
```

Команда вернёт путь `exe` к `ForgePlay` в новом подкаталоге `my_depot/dist/linux-x64`. Переносите каталог целиком. Сохраните права на исполнение, например при помощи `tar`. Для запуска нужны Vulkan, SDL2, SDL2_ttf и системные шрифты из раздела выше. Игроку не нужны SDK, Rust, Python или отдельно установленный .NET.

```sh
./ForgePlay --locale en --width 1920 --height 1080
```

Плеер принимает только язык и размер окна. Запускается `Game.dll` из комплекта. В поставку не входят компилятор проекта, интерфейс MCP, исходники из `code` и записи разработчика. Данные игры и снимки записываются под `$XDG_DATA_HOME/Forge/games/<id>/<contract>` или в `~/.local/share/Forge/games/<id>/<contract>`. Состояние из другой версии с новым контрактом автоматически не переносится. Формат выпуска Linux пока не подключён к установщику и каналам обновления Windows.

В `notices` находятся документы Forge, среды .NET и отдельный реестр нативных зависимостей для `x86_64-unknown-linux-gnu`. Документы в каталоге сверяются с индексом при упаковке. Проверка реестра Windows остаётся отдельной. Для теста на Linux с Xvfb и xdotool выполните `python3 -B tests/linux_publish_test.py --output out/linux-kit`. В пустой каталог попадут два архива с контрольными суммами после проверки запуска и возобновления игры.

## Сравнение двух решений

Вернитесь за шаг до открытия выбора на рынке. Возьмите семь пассажиров на первой остановке и пропустите вторую.

```sh
dotnet out/runner/Forge.Runner.dll fork market --tick 99 --project coast --session trial
dotnet out/runner/Forge.Runner.dll simulate --ticks 1 --project coast --session trial
dotnet out/runner/Forge.Runner.dll command board --project coast --session trial
dotnet out/runner/Forge.Runner.dll simulate --ticks 120 --project coast --session trial
dotnet out/runner/Forge.Runner.dll command pass --project coast --session trial
dotnet out/runner/Forge.Runner.dll simulate --ticks 80 --project coast --session trial
dotnet out/runner/Forge.Runner.dll compare A market --project coast --session trial
```

В результате `left.score` будет 26, `right.score` будет 19. Команда `replay` на текущей ветке подтверждает `matchesHead`. Сеансы лежат в `.forge/runner/<RID>/<имя>` внутри проекта, отдельно от сеансов Studio. Контракт зависит от бинарных файлов. Для сравнения разных ОС используйте [переносимый отчёт](../../tools/triage.md), а для старой записи с другой сборкой — подходящий исполняемый файл.

## Кадр и пиксель

```sh
dotnet out/runner/Forge.Runner.dll capture --width 1920 --height 1080 --light dusk --project coast --session trial
dotnet out/runner/Forge.Runner.dll capture --width 1920 --height 1080 --light dusk --shading deferred --project coast --session trial
```

Для 3D сравните значения `gpuMs` и `passesMs` в двух ответах. В первом случае `passesMs.scene` включает освещение. Во втором он показывает стоимость заполнения буфера геометрии, а `passesMs.lighting` — время расчёта света. Значение −1 означает, что проход пропущен или таймер недоступен. Поле `design.shading` сообщает выбранный режим. В 2D запрос отложенного освещения возвращает ошибку.

Чтобы посмотреть вклад света без перезапуска MCP, передайте инструменту `forge_capture` аргументы `{"shading":"deferred","view":"light"}`. Следующий вызов с пустыми аргументами снова использует настройки сессии. Параметры запроса не меняют мир. В [проверке Runner](../../tests/runner_test.py) сравниваются хеши мира, координаты и площадь видимых объектов, глубина выбранного пикселя и восстановление режима после диагностического кадра.

В ответе `png` указывает путь к изображению. Возьмите координаты `x` и `y` из `pixels["71"]` и идентификатор `frame`. Подставьте их в `inspect pixel X Y --frame ID --project coast --session trial` после имени программы. Ответ относится к трамваю на шаге 300, даже если продолжить игру. Допустимы `--view normals`, `--view depth`, `--view ao` и `--view light`. Для включения свечения укажите `--bloom on` в цветном режиме.

Внеэкранной съёмке нужен адаптер wgpu. На Windows доступны Vulkan и DX12, на Linux — Vulkan, на macOS сборка включает Metal. Доступность адаптера на конкретном компьютере проверяется вызовом `capture`. Для команд симуляции устройство графики не открывается.

### Слои кадра

```sh
dotnet out/runner/Forge.Runner.dll capture --layers all --project coast --session trial
```

Для цветного кадра 3D параметр `--layers all` включает запись дополнительных данных из того же прохода GPU. В MCP передайте `{"layers":"all"}` в `forge_capture`. Пути к изображениям приходят в `layers`. Цвета ID служат ориентиром, точное число возвращает `inspect pixel`. Изображение глубины растянуто между ближайшей и дальней поверхностями. На карте `peak` оранжевый отмечает освещённые поверхности с пиком выше единицы, сиреневый отмечает такое же превышение у поверхностей без освещения. Это потенциально яркие участки до обработки цвета. Фактический результат смотрите в `color.png`.

Поле `position` указывает точку на видимой поверхности в мировых координатах. Центр объекта игра может передать отдельно в `observation.position`. В `surface` записаны RGB сцены после обработки, нормаль, видимость солнца, признак отключённого освещения, линейный рассеянный свет и пик яркости. [Единицы и форматы данных](../../native/renderer/README.md#разбор-яркости-поверхности). При переполнении FP16 соответствующее значение в JSON равно null. Для старых кадров без слоёв доступна позиция, а `surface` равна null.

Карты и `layers.zip` хранятся рядом с `frame.json`. Инспектор распаковывает только нужные 16 строк. Для замеров производительности оставьте запись слоёв выключенной.

Команды CLI `inspect pixel` и `inspect region` читают только архив. Для [выделения области](../../native/renderer/README.md#выбор-области) подойдут и кадры без дополнительных слоёв. После обновления игры или движка можно открыть старый снимок без компиляции проекта и загрузки симуляции. Сохраните путь `.forge/runner/<платформа>/<сессия>/frames/<кадр>` для Runner или `.forge/sessions/<сессия>/frames/<кадр>` для Studio. Ветка берётся из снимка. Если передать `--branch`, её имя должно совпасть с записанным. Для запуска MCP, симуляции и воспроизведения по-прежнему требуется совместимая игровая сессия.

## MCP и тесты

В клиенте с транспортом stdio запустите `dotnet`. Аргументы — абсолютный путь к `out/runner/Forge.Runner.dll`, `mcp`, `--project`, абсолютный путь проекта, `--session`, `agent1`. Один процесс владеет сессией. Есть 14 инструментов, включая чтение сущностей, захват мира, ветвление и повтор. Съёмка панели WinForms, `--live`, F5 и упаковка оконного плеера остаются в Studio. Загружайте только доверенные проекты. При наличии `Game.csproj` хост запускает MSBuild и исполняет C#.

```sh
python -B tests/check_platform.py
python -B tests/runner_test.py
python -B tests/runner_test.py --render
python -B tests/support_case.py
python -B tests/support_load.py
```

`--render` проверяет PNG, контрольные суммы блоков, распаковку пикселей и выбор объекта в Full HD и QHD. Испытания [симуляции](../../.github/workflows/simulation.yml) и [консольного хоста](../../.github/workflows/runner.yml) запускаются отдельно. В CI графику проверяет Linux с программным Vulkan.
