"""Persistent application settings for YaJarvis Bridge PC."""

from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path
import os
import sys
import threading
from typing import Any

if getattr(sys, "frozen", False):
    APP_ROOT = Path(getattr(sys, "_MEIPASS", Path(sys.executable).resolve().parent))
    DATA_DIR = Path(os.environ.get("APPDATA") or Path.home()) / "YaJarvisBridgePC"
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    DEFAULT_CONFIG_PATH = DATA_DIR / "config.json"
else:
    APP_ROOT = Path(__file__).resolve().parent.parent
    DATA_DIR = APP_ROOT
    DEFAULT_CONFIG_PATH = APP_ROOT / "config.json"

MODELS_DIR = APP_ROOT / "models"
WEB_DIR = APP_ROOT / "web"

DEFAULT_CONFIG: dict[str, Any] = {
    "connection": {
        "host": "192.168.1.31",
        "port": 8095,
        "ws_path": "/ws",
        "token": "",
        "node_name": "",
        "reply_target": "self",
        "auto_connect": True,
        "panel_port": 8080,
        "panel_password": "",
    },
    "audio": {
        "input_device": None,
        "output_device": None,
        "volume": 85,
        "muted": False,
        "mic_muted": False,
        "duck_level": 0.22,
        "mic_gain": 1.0,
        "local_chime": True,
        "aec_enabled": True,
        "ns_enabled": True,
        "agc_enabled": True,
        "aec_delay_ms": 50,
    },
    "vad": {
        "enabled": True,
        "engine": "silero",  # "silero" (ONNX) | "rms" (fallback)
        "threshold": 0.5,  # 0.05..0.95 speech probability
        "hangover_ms": 1400,  # keep wakeword active after speech ends
        "pre_roll_ms": 960,  # buffered audio fed into wakeword when speech starts
        "rms_threshold": 0.015,  # fallback RMS gate when engine == "rms"
    },
    "wakeword": {
        "enabled": True,
        "engine": "oww",  # "oww" (openWakeWord) | "kws" (lightweight ConvNet)
        "sensitivity": 5,  # 1..10
        "min_prob": 0.0,
        "pause_during_music": False,
        "music_sensitivity_offset": -2,  # stricter threshold when music plays on PC
        "noise_reduction": False,  # KWS stationary band noise floor subtraction
    },
    "hotkeys": {
        "trigger": "Ctrl+Alt+Space",
        "toggle_wakeword": "Ctrl+Alt+W",
        "play_pause": "Ctrl+Alt+P",
        "next_track": "Ctrl+Alt+Right",
        "prev_track": "Ctrl+Alt+Left",
        "toggle_panel": "Ctrl+Alt+J",
    },
    "ui": {
        "show_widget": True,
        "widget_x": None,
        "widget_y": None,
        "widget_opacity": 0.96,
        "widget_always_on_top": True,
        "widget_expanded": False,
        "panel_host": "127.0.0.1",
        "panel_port": 8775,
        "open_panel_on_start": True,
        "theme": "jarvis",  # "bridge" | "jarvis" | "emerald"
        "speaker_skin": "classic",  # "classic" | "brain_jar"
    },
}


def _deep_merge(base: dict[str, Any], patch: dict[str, Any]) -> dict[str, Any]:
    out = deepcopy(base)
    for key, val in patch.items():
        if isinstance(val, dict) and isinstance(out.get(key), dict):
            out[key] = _deep_merge(out[key], val)
        else:
            out[key] = val
    return out


class ConfigStore:
    def __init__(self, path: Path = DEFAULT_CONFIG_PATH) -> None:
        self.path = path
        self._lock = threading.Lock()
        self._data = self._load()

    def _load(self) -> dict[str, Any]:
        if not self.path.is_file():
            return deepcopy(DEFAULT_CONFIG)
        try:
            raw = json.loads(self.path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return deepcopy(DEFAULT_CONFIG)
        if not isinstance(raw, dict):
            return deepcopy(DEFAULT_CONFIG)
        return _deep_merge(DEFAULT_CONFIG, raw)

    def _save_unlocked(self) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        tmp = self.path.with_suffix(self.path.suffix + ".tmp")
        tmp.write_text(json.dumps(self._data, ensure_ascii=False, indent=2), encoding="utf-8")
        tmp.replace(self.path)

    def get(self) -> dict[str, Any]:
        with self._lock:
            return deepcopy(self._data)

    def public_view(self) -> dict[str, Any]:
        """Config safe to expose to the local UI (masks the bearer token)."""
        data = self.get()
        token = str(data["connection"].pop("token", "") or "")
        data["connection"]["has_token"] = bool(token)
        data["connection"]["token_hint"] = token[-4:] if len(token) >= 4 else ""
        pw = str(data["connection"].pop("panel_password", "") or "")
        data["connection"]["has_panel_password"] = bool(pw)
        return data

    def update(self, patch: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            # Never overwrite an existing token with an empty string unless explicitly requested.
            conn = patch.get("connection")
            if isinstance(conn, dict) and "token" in conn:
                tok = str(conn.get("token") or "").strip()
                if not tok and not conn.get("clear_token"):
                    conn = {k: v for k, v in conn.items() if k not in ("token", "clear_token")}
                    patch = {**patch, "connection": conn}
                elif conn.get("clear_token"):
                    conn = {k: v for k, v in conn.items() if k != "clear_token"}
                    conn["token"] = ""
                    patch = {**patch, "connection": conn}
                else:
                    conn = {**conn, "token": tok}
                    patch = {**patch, "connection": conn}
            self._data = _deep_merge(self._data, patch)
            # Clamp key numeric ranges
            audio = self._data["audio"]
            audio["volume"] = int(max(0, min(150, int(audio.get("volume", 85)))))
            audio["duck_level"] = float(max(0.0, min(1.0, float(audio.get("duck_level", 0.22)))))
            audio["mic_gain"] = float(max(0.1, min(4.0, float(audio.get("mic_gain", 1.0)))))
            audio["aec_delay_ms"] = int(max(0, min(300, int(audio.get("aec_delay_ms", 50)))))
            vad = self._data["vad"]
            if vad.get("engine") not in ("silero", "rms"):
                vad["engine"] = "silero"
            vad["threshold"] = float(max(0.05, min(0.95, float(vad.get("threshold", 0.5)))))
            vad["hangover_ms"] = int(max(200, min(5000, int(vad.get("hangover_ms", 1400)))))
            vad["pre_roll_ms"] = int(max(160, min(2000, int(vad.get("pre_roll_ms", 960)))))
            vad["rms_threshold"] = float(max(0.001, min(0.5, float(vad.get("rms_threshold", 0.015)))))
            ww = self._data["wakeword"]
            ww["sensitivity"] = int(max(1, min(10, int(ww.get("sensitivity", 5)))))
            ww["min_prob"] = float(max(0.0, min(0.99, float(ww.get("min_prob", 0.0)))))
            ww["music_sensitivity_offset"] = int(
                max(-6, min(2, int(ww.get("music_sensitivity_offset", -2))))
            )
            if ww.get("engine") not in ("oww", "kws"):
                ww["engine"] = "oww"
            if isinstance(conn, dict) and "panel_password" in conn:
                pw = str(conn.get("panel_password") or "")
                if not pw and not conn.get("clear_panel_password"):
                    conn = {k: v for k, v in conn.items() if k not in ("panel_password", "clear_panel_password")}
                    patch = {**patch, "connection": conn}
                elif conn.get("clear_panel_password"):
                    conn = {k: v for k, v in conn.items() if k != "clear_panel_password"}
                    conn["panel_password"] = ""
                    patch = {**patch, "connection": conn}
            c = self._data["connection"]
            c["panel_port"] = int(max(1, min(65535, int(c.get("panel_port", 8080)))))
            c["port"] = int(max(1, min(65535, int(c.get("port", 8095)))))
            ws_path = str(c.get("ws_path") or "/ws").strip()
            c["ws_path"] = ws_path if ws_path.startswith("/") else "/" + ws_path
            if c.get("reply_target") not in ("self", "station", "both", "all"):
                c["reply_target"] = "self"
            ui = self._data["ui"]
            ui["widget_opacity"] = float(max(0.45, min(1.0, float(ui.get("widget_opacity", 0.96)))))
            ui["panel_host"] = str(ui.get("panel_host") or "127.0.0.1").strip() or "127.0.0.1"
            try:
                ui["panel_port"] = int(max(1, min(65535, int(ui.get("panel_port", 8775)))))
            except (TypeError, ValueError):
                ui["panel_port"] = 8775
            if ui.get("theme") not in ("bridge", "jarvis", "emerald"):
                ui["theme"] = "jarvis"
            if ui.get("speaker_skin") not in ("classic", "brain_jar"):
                ui["speaker_skin"] = "classic"
            self._save_unlocked()
            return deepcopy(self._data)

    def import_legacy_client_config(self, legacy_path: Path) -> bool:
        """Import host/port/token/name from an existing `yajarvis-bridge/client/node_config.json`."""
        if not legacy_path.is_file():
            return False
        try:
            raw = json.loads(legacy_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return False
        if not isinstance(raw, dict):
            return False
        candidate = None
        if isinstance(raw.get("profiles"), dict):
            for prof in raw["profiles"].values():
                if isinstance(prof, dict) and str(prof.get("token") or "").strip():
                    candidate = prof
                    break
        elif str(raw.get("token") or "").strip():
            candidate = raw
        if not candidate:
            return False
        self.update(
            {
                "connection": {
                    "host": str(candidate.get("host") or "192.168.1.31"),
                    "port": int(candidate.get("port") or 8095),
                    "ws_path": str(candidate.get("ws_path") or "/ws"),
                    "token": str(candidate.get("token") or "").strip(),
                    "node_name": str(candidate.get("name") or ""),
                }
            }
        )
        return True
