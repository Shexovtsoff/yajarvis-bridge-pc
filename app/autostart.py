"""Windows per-user autostart helper using HKCU\\...\\Run (no admin privileges required)."""

from __future__ import annotations

import os
from pathlib import Path
import shutil
import sys

RUN_KEY_PATH = r"Software\Microsoft\Windows\CurrentVersion\Run"
VALUE_NAME = "YaJarvisBridgePC"
MAIN_SCRIPT = Path(__file__).resolve().parent.parent / "main.py"


def _command_line() -> str:
    if getattr(sys, "frozen", False):
        return f'"{Path(sys.executable).resolve()}" --no-panel'
    py_dir = Path(sys.executable).resolve().parent
    pythonw = py_dir / "pythonw.exe"
    exe = str(pythonw if pythonw.is_file() else Path(shutil.which("pythonw") or sys.executable))
    return f'"{exe}" "{MAIN_SCRIPT}" --no-panel'


def is_enabled() -> bool:
    if os.name != "nt":
        return False
    import winreg

    target = str(Path(sys.executable).resolve() if getattr(sys, "frozen", False) else MAIN_SCRIPT).lower()
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY_PATH, 0, winreg.KEY_READ) as key:
            val, _ = winreg.QueryValueEx(key, VALUE_NAME)
            return bool(val and target in str(val).lower())
    except OSError:
        return False


def set_enabled(enabled: bool) -> dict:
    if os.name != "nt":
        return {"ok": False, "enabled": False, "error": "Поддерживается только в Windows"}
    import winreg

    try:
        with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, RUN_KEY_PATH, 0, winreg.KEY_SET_VALUE) as key:
            if enabled:
                cmd = _command_line()
                winreg.SetValueEx(key, VALUE_NAME, 0, winreg.REG_SZ, cmd)
                return {"ok": True, "enabled": True, "command": cmd}
            try:
                winreg.DeleteValue(key, VALUE_NAME)
            except FileNotFoundError:
                pass
            return {"ok": True, "enabled": False, "command": ""}
    except OSError as exc:
        return {"ok": False, "enabled": is_enabled(), "error": str(exc)}
