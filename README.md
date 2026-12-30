# Yajarvis Hub

[![Release](https://img.shields.io/github/v/release/Shexovtsoff/yajarvis-bridge-pc)](https://github.com/Shexovtsoff/yajarvis-bridge-pc/releases/latest)
[![Windows x64](https://img.shields.io/badge/Windows-10%2F11%20x64-0078D6?logo=windows&logoColor=white)](https://github.com/Shexovtsoff/yajarvis-bridge-pc/releases/latest)
[![.NET 11](https://img.shields.io/badge/.NET-11.0%20WinForms%20%2B%20WebView2-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/11.0)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

Нативное Windows-приложение для подключения ПК к умным колонкам на ядре [YaJarvis](https://github.com/newfpv/YaJarvis) через плагин **«Аудиомост» ([`audio-bridge`](https://github.com/Shexovtsoff/yajarvis-plugin-audio-bridge))**: виртуальная колонка и микрофон с нативным **WebRTC AEC/NS/AGC**, **Silero VAD (ONNX)** и **WakeWord «Джарвис»**, поиск колонок в локальной сети со встроенным `WebView2`, единый плеер с drag-and-drop очередью и компактный сворачивающийся виджет.

<p align="center">
  <img src="docs/screenshots/speaker.jpg" width="400" alt="Колонка — скин Колба" />
  <img src="docs/screenshots/player.jpg" width="400" alt="Встроенный плеер YaJarvis" />
</p>
<p align="center">
  <img src="docs/screenshots/webview.jpg" width="400" alt="Встроенная веб-панель колонки (WebView2)" />
  <img src="docs/screenshots/widget.png" width="400" alt="Плавающий виджет Yajarvis Hub" />
</p>

> [!NOTE]
> Предыдущая Python-версия (`YaJarvis Bridge PC`) сохранена в истории репозитория (тег `v0.3.1` и ветка `legacy-python`). Настройки из `%APPDATA%\YaJarvisBridgePC\` автоматически переносятся в `%APPDATA%\YajarvisHub\` при первом запуске.

## Установка (Windows x64)

1. Скачайте свежий установщик **`YajarvisHub-Setup-*.exe`** со страницы [Releases](https://github.com/Shexovtsoff/yajarvis-bridge-pc/releases/latest).
2. Запустите установщик и следуйте подсказкам (при желании отметьте ярлык на рабочем столе и **автозапуск с Windows**).
3. Запустите **Yajarvis Hub** с рабочего стола или из меню «Пуск».

Сборка самодостаточная (`self-contained`) — устанавливать .NET Runtime отдельно не требуется. Для отображения интерфейса используется системный **Microsoft Edge WebView2 Runtime** (встроен в Windows 10/11).

## Первое подключение

1. Откройте панель управления (автоматически при старте, кликом по иконке в трее или `Ctrl+Alt+J`) → **Настройки → Подключение**.
2. Укажите IP колонки, порт плагина (`8095`) и **токен узла**, созданный на колонке в разделе **Плагины → Аудиомост**.
3. Для работы встроенного **Плеера** укажите порт HTTP-панели колонки (`8080`) и пароль панели (если задан).
4. Нажмите **«Сохранить и подключиться»**.

Если порт локальной веб-панели (`8775`) занят, его можно изменить в том же разделе в блоке **«Веб-панель ПК»**.

## Возможности

### Поиск колонок и встроенный WebView2
- **Автопоиск в локальной сети (`:8080`)** — все найденные физические колонки YaJarvis появляются в верхней полосе прямо под шапкой с индикатором онлайн-статуса и опциональными иконками моделей.
- **Переключение панелей внутри окна** — клик по колонке открывает её встроенную веб-панель прямо в Yajarvis Hub с быстрой полосой возврата (`← Yajarvis Hub | Зал | Спальня`).
- **Настройка масштаба (`ZoomFactor`)** — ползунок масштабирования самого движка `WebView2` (`100%–150%`) в **Настройки → Виджет и вид**.

### Голос, WebRTC AEC и WakeWord
- **Нативный WebRTC APM** — эхоподавление (**AEC**), шумоподавление (**NS**) и автоусиление (**AGC**) работают и для WakeWord, и во время диалога.
- **Silero VAD (ONNX)** — отсекает тишину и шумы до запуска WakeWord (опционально можно переключиться на лёгкий `RMS`).
- **Две модели WakeWord «Джарвис»** — **`oww`** (openWakeWord) и **`kws`** (лёгкая ConvNet), с автоматической поправкой чувствительности во время музыки и сбросом буферов после отмены диалога.
- **Быстрое отключение микрофона** — отдельная кнопка на вкладке «Колонка», в трее и на виджете (при выключении отображается векторный перечёркнутый микрофон).

### Плавающий виджет
- **Сворачиваемый по горизонтали** — по умолчанию узкая компактная полоска поверх окон (`224×74`), по кнопке `▸` разворачивается вправо для управления воспроизведением и громкостью.
- Запоминает позицию, ширину, прозрачность и тему оформления (`YaJarvis`, `Bridge`, `Графит`).

### Вывод звука, мультирум и стереопара (`L/R`)
- Единая кнопка **«Вывод»** в верхней полосе (доступна из всех вкладок).
- Перетаскивание (**drag-and-drop**) для изменения порядка колонок и виртуальных устройств, объединение/разъединение стереопары `L/R`, смена каналов и синхронизация громкости.
- Выбор маршрута голосового ответа Джарвиса: **ПК** / **Колонка** / **Обе** / **Колонка и виртуальные**.
- Интеграция с **Windows SMTC** (обложки и системные медиа-клавиши).

### Встроенный плеер и поток ПК → колонка
- Разделы **«Сейчас играет»**, **«Очередь»**, **«Поиск»** и **«Медиатека»** (YouTube, Радио, Audiobookshelf), громкость физической колонки с шагом `10%`.
- **Drag-and-drop в очереди («Далее в очереди»)** — шеститочечный якорь на каждой строке, плавная перестановка мышью и с клавиатуры (`↑`/`↓`), удаление трека (`×`) и синхронизация с `/api/music` (`queue_move` / `unqueue` / `queue_play`).
- **Трансляция звука ПК → колонка** — встроенный HTTP MP3-поток (`:8776/pc.mp3`) для добавления в плагин «Радио» (использует `ffmpeg` из `PATH`).

### Горячие клавиши (по умолчанию)

Все комбинации переназначаются нажатием в **Настройки → Клавиши**.

| Комбинация | Действие |
|---|---|
| `Ctrl+Alt+Space` | Активировать / остановить Джарвиса |
| `Ctrl+Alt+W` | Вкл / выкл WakeWord |
| `Ctrl+Alt+P` | Play / Pause |
| `Ctrl+Alt+Right` / `Ctrl+Alt+Left` | Следующий / предыдущий трек |
| `Ctrl+Alt+J` | Открыть панель управления |

## Структура репозитория

```text
.
├── YajarvisHub.csproj               # Проект .NET 11 (WinForms + WebView2)
├── Program.cs                       # Точка входа, трей, автозапуск, hotkeys
├── BridgeEngine.cs                  # WebSocket-клиент AudioBridge и логика выводов
├── AudioEngine.cs                   # Захват/вывод PCM (NAudio), VAD, WakeWord, chime
├── AecProcessor.cs                  # Нативный WebRTC APM (AEC / NS / AGC)
├── SileroVad.cs                     # Инференс Silero VAD (ONNX Runtime)
├── WakeWordEngine.cs                # Детекторы openWakeWord и KWS wake.bin
├── PcAudioStreamer.cs               # HTTP MP3-стрим :8776/pc.mp3 через ffmpeg
├── PanelServer.cs                   # Локальный HTTP API и выдача WebUI (:8775)
├── PanelForm.cs                     # Окно WebView2 и верхняя полоса колонок в сети
├── FloatingWidgetForm.cs            # Компактный сворачиваемый виджет (GDI+)
├── SpeakerDiscovery.cs              # Сканирование колонок YaJarvis в подсети (:8080)
├── SpeakerApiClient.cs              # HTTP-клиент панели колонки и плеера
├── WindowsSmtcService.cs            # Интеграция с Windows SMTC и обложками
├── ConfigStore.cs                   # Хранение и миграция конфигурации (%APPDATA%)
├── GlobalHotkeys.cs                 # Глобальные горячие клавиши Win32
├── AutostartHelper.cs               # Автозапуск в реестре Windows
├── SingleInstance.cs                # Mutex одного экземпляра
├── Protocol.cs / JsonUtil.cs        # Протокол AudioBridge и безопасные JSON-хелперы
├── Web/index.html                   # Встроенный интерфейс (колонка, плеер, настройки)
├── Assets/                          # Иконки приложения (ico, png)
├── models/                          # Модели Silero VAD, openWakeWord, KWS и их лицензии
├── docs/screenshots/                # Скриншоты интерфейса
├── packaging/installer.iss          # Сценарий установщика Inno Setup 6
└── .github/workflows/
    └── build-windows.yml            # Публикация win-x64, сборка Setup.exe и релизы v*
```

## Сборка из исходников

Требуется **.NET 11 SDK** (Windows) и опционально **Inno Setup 6** для сборки установщика:

```powershell
dotnet build YajarvisHub.csproj -c Release
dotnet publish YajarvisHub.csproj -c Release -r win-x64 --self-contained true -o dist/YajarvisHub /p:Version=0.4.0 /p:DebugType=None /p:DebugSymbols=false
```

Если установлен Inno Setup 6 (`ISCC.exe`):

```powershell
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=0.4.0 packaging\installer.iss
```

Флаг командной строки: `--no-panel` (запуск только в трей и виджет).

## Требования

- **Windows 10 / 11 (x64)**.
- **Microsoft Edge WebView2 Runtime** (предустановлен в системе).
- Колонка с ядром [YaJarvis](https://github.com/newfpv/YaJarvis) и плагином [AudioBridge](https://github.com/Shexovtsoff/yajarvis-plugin-audio-bridge) в локальной сети.
- **`ffmpeg`** в `PATH` — только для функции «Поток ПК → колонка».

## Используемые модели и сторонние компоненты

- **[Silero VAD](https://github.com/snakers4/silero-vad)** (`models/silero_vad.onnx`) — **MIT License** ([`models/silero_vad-LICENSE`](models/silero_vad-LICENSE)).
- **[openWakeWord](https://github.com/dscripka/openWakeWord)** (`models/oww.bin`, `models/wake_oww.bin`) — **Apache License 2.0** ([`models/openWakeWord-LICENSE`](models/openWakeWord-LICENSE)).
- **WakeWord KWS** (`models/wake.bin`) — из проекта [YaJarvis](https://github.com/newfpv/YaJarvis).
- **[SoundFlow.Extensions.WebRtc.Apm](https://github.com/LSXPrime/SoundFlow)**, **[ONNX Runtime](https://onnxruntime.ai/)**, **[NAudio](https://github.com/naudio/NAudio)**, **[Microsoft Edge WebView2](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)**.

## Лицензия

[MIT](LICENSE)
