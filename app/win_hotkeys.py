"""Native Windows global hotkeys via Win32 `RegisterHotKey` (zero external dependencies)."""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import threading
from typing import Callable, Optional

user32 = ctypes.windll.user32
kernel32 = ctypes.windll.kernel32

WM_HOTKEY = 0x0312
WM_QUIT = 0x0012
WM_USER = 0x0400
WM_RELOAD = WM_USER + 1

MOD_ALT = 0x0001
MOD_CONTROL = 0x0002
MOD_SHIFT = 0x0004
MOD_WIN = 0x0008
MOD_NOREPEAT = 0x4000

_VK_MAP: dict[str, int] = {
    "SPACE": 0x20,
    "ENTER": 0x0D,
    "RETURN": 0x0D,
    "ESC": 0x1B,
    "ESCAPE": 0x1B,
    "TAB": 0x09,
    "BACKSPACE": 0x08,
    "UP": 0x26,
    "DOWN": 0x28,
    "LEFT": 0x25,
    "RIGHT": 0x27,
    "HOME": 0x24,
    "END": 0x23,
    "PGUP": 0x21,
    "PGDN": 0x22,
    "INSERT": 0x2D,
    "DELETE": 0x2E,
    "MEDIA_PLAY": 0xB3,
    "MEDIA_NEXT": 0xB0,
    "MEDIA_PREV": 0xB1,
    "MEDIA_STOP": 0xB2,
}
for _i in range(1, 13):
    _VK_MAP[f"F{_i}"] = 0x6F + _i
for _ch in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789":
    _VK_MAP[_ch] = ord(_ch)


def parse_hotkey(spec: str) -> Optional[tuple[int, int]]:
    """Parse strings like 'Ctrl+Alt+Space' into `(modifiers, vk_code)`."""
    if not spec or not spec.strip():
        return None
    mods = MOD_NOREPEAT
    vk = 0
    for raw in spec.split("+"):
        tok = raw.strip().upper()
        if not tok:
            continue
        if tok in ("CTRL", "CONTROL"):
            mods |= MOD_CONTROL
        elif tok == "ALT":
            mods |= MOD_ALT
        elif tok == "SHIFT":
            mods |= MOD_SHIFT
        elif tok in ("WIN", "META", "SUPER"):
            mods |= MOD_WIN
        elif tok in _VK_MAP:
            vk = _VK_MAP[tok]
        else:
            return None
    if vk == 0:
        return None
    return mods, vk


class GlobalHotkeyManager:
    """Runs a dedicated Win32 message loop for global hotkeys."""

    def __init__(self, bindings: dict[str, str], on_action: Callable[[str], None], on_log: Optional[Callable[[str, str], None]] = None) -> None:
        self._bindings = dict(bindings)
        self._on_action = on_action
        self._on_log = on_log
        self._lock = threading.Lock()
        self._thread: Optional[threading.Thread] = None
        self._thread_id = 0
        self._ready = threading.Event()
        self.registered: dict[str, str] = {}
        self.failed: dict[str, str] = {}

    def start(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._ready.clear()
        self._thread = threading.Thread(target=self._run, name="win-hotkeys", daemon=True)
        self._thread.start()
        self._ready.wait(timeout=1.5)

    def update_bindings(self, bindings: dict[str, str]) -> None:
        with self._lock:
            self._bindings = dict(bindings)
        if self._thread_id:
            user32.PostThreadMessageW(self._thread_id, WM_RELOAD, 0, 0)

    def stop(self) -> None:
        if self._thread_id:
            user32.PostThreadMessageW(self._thread_id, WM_QUIT, 0, 0)
        if self._thread:
            self._thread.join(timeout=1.5)
        self._thread = None
        self._thread_id = 0

    def _log(self, msg: str, level: str = "info") -> None:
        if self._on_log:
            self._on_log(msg, level)

    def _run(self) -> None:
        self._thread_id = kernel32.GetCurrentThreadId()
        # Ensure thread message queue exists before signalling ready
        msg = wintypes.MSG()
        user32.PeekMessageW(ctypes.byref(msg), None, 0, 0, 0)

        id_to_action: dict[int, str] = {}

        def register_all() -> None:
            for hk_id in list(id_to_action.keys()):
                user32.UnregisterHotKey(None, hk_id)
            id_to_action.clear()
            reg: dict[str, str] = {}
            fail: dict[str, str] = {}
            with self._lock:
                items = list(self._bindings.items())
            hk_id = 1
            for action, spec in items:
                if not spec or not spec.strip():
                    continue
                parsed = parse_hotkey(spec)
                if parsed is None:
                    fail[action] = spec
                    self._log(f"Неверная комбинация для {action}: {spec}", "warn")
                    continue
                mods, vk = parsed
                if user32.RegisterHotKey(None, hk_id, mods, vk):
                    id_to_action[hk_id] = action
                    reg[action] = spec
                else:
                    fail[action] = spec
                    self._log(f"Комбинация {spec} ({action}) уже занята", "warn")
                hk_id += 1
            self.registered = reg
            self.failed = fail

        register_all()
        self._ready.set()

        try:
            while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
                if msg.message == WM_HOTKEY:
                    action = id_to_action.get(int(msg.wParam))
                    if action:
                        try:
                            self._on_action(action)
                        except Exception:
                            pass
                elif msg.message == WM_RELOAD:
                    register_all()
        finally:
            for hk_id in list(id_to_action.keys()):
                user32.UnregisterHotKey(None, hk_id)
