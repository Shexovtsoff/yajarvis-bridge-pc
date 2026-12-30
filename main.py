"""Main entrypoint for YaJarvis Bridge PC desktop application."""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import threading
import webbrowser

# Under PyInstaller console=False or pythonw.exe, sys.stdout/sys.stderr are None,
# which crashes libraries calling .isatty() or .write().
if sys.stdout is None:
    sys.stdout = open(os.devnull, "w", encoding="utf-8")
if sys.stderr is None:
    sys.stderr = open(os.devnull, "w", encoding="utf-8")

# Ensure project root is on sys.path regardless of cwd
APP_ROOT = Path(__file__).resolve().parent
if str(APP_ROOT) not in sys.path:
    sys.path.insert(0, str(APP_ROOT))

from app import autostart
from app.bridge_engine import BridgeEngine
from app.config import ConfigStore, DEFAULT_CONFIG_PATH
from app.panel_server import PanelServer
from app.single_instance import SingleInstanceLock
from app.speaker_api import SpeakerHttpClient
from app.widget import FloatingWidget
from app.win_hotkeys import GlobalHotkeyManager
from app.win_smtc import WindowsMediaControls
from app.win_tray import TrayIcon


def _open_app_window(url: str) -> None:
    """Open the control panel as a sleek borderless Edge/Chrome app window (fallback: default browser)."""
    if os.name == "nt":
        candidates = [
            shutil.which("msedge"),
            shutil.which("chrome"),
            r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            r"C:\Program Files\Google\Chrome\Application\chrome.exe",
        ]
        for exe in candidates:
            if exe and Path(exe).is_file():
                try:
                    subprocess.Popen(
                        [exe, f"--app={url}", "--window-size=980,820"],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                    )
                    return
                except OSError:
                    pass
    webbrowser.open(url)


def main() -> None:
    parser = argparse.ArgumentParser(description="YaJarvis Bridge PC — фоновый виджет, Silero VAD, WakeWord и музыка")
    parser.add_argument("--config", default=str(DEFAULT_CONFIG_PATH), help="Путь к config.json")
    parser.add_argument("--no-panel", action="store_true", help="Не открывать окно панели при запуске")
    parser.add_argument("--no-widget", action="store_true", help="Скрыть плавающий виджет при запуске")
    parser.add_argument("--headless", action="store_true", help="Запуск без Tk-виджета (только фон/трей/панель)")
    args = parser.parse_args()

    cfg_store = ConfigStore(Path(args.config).resolve())
    ui_cfg = cfg_store.get()["ui"]
    panel_host = str(ui_cfg.get("panel_host") or "127.0.0.1").strip() or "127.0.0.1"
    panel_port = int(ui_cfg.get("panel_port", 8775))

    instance_lock = SingleInstanceLock()
    if not instance_lock.acquire():
        existing_url = f"http://{panel_host}:{panel_port}/"
        print(f"YaJarvis Bridge PC уже запущен. Панель: {existing_url}")
        if not args.no_panel:
            _open_app_window(existing_url)
        return

    if args.no_widget:
        cfg_store.update({"ui": {"show_widget": False}})

    engine = BridgeEngine(cfg_store)
    stop_event = threading.Event()

    widget_ref: list[FloatingWidget] = []
    hotkeys_ref: list[GlobalHotkeyManager] = []
    tray_ref: list[TrayIcon] = []
    panel_ref: list[PanelServer] = []

    def handle_action(action: str) -> None:
        if action == "trigger":
            engine.trigger_jarvis(source="hotkey")
        elif action == "toggle_wakeword":
            engine.toggle_wakeword()
        elif action == "toggle_autostart":
            cur = autostart.is_enabled()
            res = autostart.set_enabled(not cur)
            if res.get("ok"):
                engine.log(f"Автозапуск с Windows {'включён' if res['enabled'] else 'выключен'}")
            else:
                engine.log(f"Ошибка автозапуска: {res.get('error')}", "err")
        elif action == "play_pause":
            engine.media("play_pause")
        elif action == "next_track":
            engine.media("next")
        elif action == "prev_track":
            engine.media("prev")
        elif action == "open_panel" or action == "toggle_panel":
            if panel_ref:
                _open_app_window(panel_ref[0].url)
        elif action == "toggle_widget":
            if widget_ref:
                widget_ref[0].post_command("toggle")
        elif action == "show_widget":
            if widget_ref:
                widget_ref[0].post_command("show")
        elif action == "apply_ui":
            if widget_ref:
                widget_ref[0].post_command("apply_ui")
        elif action == "reload_hotkeys":
            if hotkeys_ref:
                hotkeys_ref[0].update_bindings(cfg_store.get()["hotkeys"])
        elif action == "quit":
            if widget_ref:
                widget_ref[0].post_command("quit")
            else:
                stop_event.set()

    def get_tray_state() -> dict:
        snap = engine.snapshot()
        return {
            "connected": snap["connected"],
            "dialog_state": snap["dialog_state"],
            "music_playing": snap["music_playing"],
            "music_receiving": snap["music_receiving"],
            "wakeword_enabled": bool(snap["config"]["wakeword"].get("enabled", True)),
            "widget_visible": widget_ref[0].visible if widget_ref else False,
            "autostart_enabled": autostart.is_enabled(),
        }

    speaker_api = SpeakerHttpClient(cfg_store)
    smtc = WindowsMediaControls(engine, speaker_api, on_log=engine.log)
    panel = PanelServer(
        engine,
        handle_action,
        host=panel_host,
        port=panel_port,
        speaker_api=speaker_api,
        on_media_change=smtc.notify,
    )
    panel_ref.append(panel)
    hotkeys = GlobalHotkeyManager(cfg_store.get()["hotkeys"], handle_action, on_log=engine.log)
    hotkeys_ref.append(hotkeys)
    tray = TrayIcon(get_tray_state, handle_action)
    tray_ref.append(tray)

    engine.start()
    panel.start()
    if os.name == "nt":
        hotkeys.start()
        tray.start()
        smtc.start()

    print(f"YaJarvis Bridge PC запущен. Панель: {panel.url}")
    if not args.no_panel and bool(cfg_store.get()["ui"].get("open_panel_on_start", True)):
        _open_app_window(panel.url)

    try:
        if args.headless:
            while not stop_event.is_set():
                tray.update()
                stop_event.wait(0.5)
        else:
            widget = FloatingWidget(engine, handle_action)
            widget_ref.append(widget)
            _tick_ctr = [0]

            def _update_tray_periodic() -> None:
                _tick_ctr[0] += 1
                if _tick_ctr[0] % 8 == 0:
                    tray.update()

            widget.add_tick_callback(_update_tray_periodic)
            widget.run_mainloop()
    except KeyboardInterrupt:
        pass
    finally:
        smtc.stop()
        hotkeys.stop()
        tray.stop()
        panel.stop()
        engine.stop()
        instance_lock.release()


if __name__ == "__main__":
    main()
