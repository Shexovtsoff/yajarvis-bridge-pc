# YaJarvis Bridge PC

Настольное Windows-приложение для подключения ПК к ядру [YaJarvis](https://github.com/newfpv/YaJarvis) через плагин **«Аудиомост» ([`audio-bridge`](https://github.com/Shexovtsoff/yajarvis-plugin-audio-bridge))**.

## Скриншоты

### Колонка (скин «Колба»)
![Колонка — скин «Колба»](docs/screenshots/speaker.jpg)

### Плеер
![Плеер](docs/screenshots/player.jpg)

### Вывод звука и стереопара
![Вывод звука и стереопара](docs/screenshots/outputs.png)

## Установка (Windows)

1. Скачайте свежий установщик **`YaJarvisBridgePC-Setup-*.exe`** в разделе [Releases](https://github.com/Shexovtsoff/yajarvis-bridge-pc/releases/latest).
2. Запустите установщик и следуйте подсказкам (при желании отметьте ярлык на рабочем столе и **автозапуск с Windows**).
3. Запустите **YaJarvis Bridge PC** с рабочего стола или из меню «Пуск».

Настройки сохраняются в `%APPDATA%\YaJarvisBridgePC\config.json` и не теряются при обновлении.

## Первое подключение

1. Откройте панель управления (автоматически при старте, через иконку в трее или `Ctrl+Alt+J`) → **Настройки → Подключение**.
2. Введите IP колонки, порт плагина (`8095`) и **токен узла**, созданный на колонке в разделе **Плагины → Аудиомост**.
3. Для работы встроенного **Плеера** укажите порт HTTP-панели колонки (`8080`) и пароль панели (если задан).
4. Нажмите **«Сохранить и подключиться»**.

Если порт локальной веб-панели (`8775`) занят другим приложением на ПК, его можно изменить в том же разделе в блоке **«Веб-панель ПК»**.

## Возможности

- **Плавающий виджет поверх окон** — перетаскивается, запоминает позицию, управляет микрофоном, вызовом Джарвиса и музыкой, сворачивается в трей.
- **Голосовая активация (Silero VAD + WakeWord «Джарвис»)**:
  - **Silero VAD** фильтрует тишину и шумы — WakeWord работает только при наличии речи;
  - на выбор две модели: **`oww`** (openWakeWord, высокая точность) и **`kws`** (лёгкая);
  - полное отключение захвата микрофона кнопкой на виджете, в панели или горячей клавишей.
- **Воспроизведение и выбор вывода** — ПК, физические колонки, стереопара `L/R`, мультирум и выбор, куда направлять голосовой ответ (`ПК` / `Колонка` / `Обе` / `Все`).
- **Встроенный плеер** — «Сейчас играет», очередь, поиск и медиатека (YouTube, Радио, Audiobookshelf), громкость физической колонки с шагом `10%`.
- **Трансляция звука ПК → колонка** — локальный HTTP MP3-поток (`:8776/pc.mp3`), который можно добавить в плагин «Радио» на колонке.
- **Оформление и удобство** — темы оформления (включая палитру YaJarvis), скин колонки **«Классика» / «Колба»**, автозапуск с Windows и глобальные горячие клавиши:
  - `Ctrl+Alt+Space` — активировать / остановить Джарвиса
  - `Ctrl+Alt+W` — вкл/выкл WakeWord
  - `Ctrl+Alt+P` — Play / Pause
  - `Ctrl+Alt+Right` / `Ctrl+Alt+Left` — след. / пред. трек
  - `Ctrl+Alt+J` — открыть панель управления

<details>
<summary>Запуск из исходников (для разработчиков)</summary>

```powershell
pip install -r requirements.txt
python main.py
```

Дополнительные флаги: `--no-panel`, `--no-widget`, `--headless`, `--config path\to\config.json`.
Для фонового запуска без консоли можно использовать `start.bat`.

</details>

## Используемые модели и лицензии

- **[Silero VAD](https://github.com/snakers4/silero-vad)** (`models/silero_vad.onnx`) — **MIT License** ([`models/silero_vad-LICENSE`](models/silero_vad-LICENSE)).
- **[openWakeWord](https://github.com/dscripka/openWakeWord)** (`models/oww.bin`, `models/wake_oww.bin`) — **Apache License 2.0** ([`models/openWakeWord-LICENSE`](models/openWakeWord-LICENSE)).
- **WakeWord KWS** (`models/wake.bin`) — из проекта [YaJarvis](https://github.com/newfpv/YaJarvis).
