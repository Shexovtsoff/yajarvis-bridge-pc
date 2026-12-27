"""Native Windows system tray icon using `Shell_NotifyIconW` (zero external dependencies)."""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import io
import os
import tempfile
import threading
from typing import Callable, Optional

from PIL import Image, ImageDraw

user32 = ctypes.windll.user32
shell32 = ctypes.windll.shell32
kernel32 = ctypes.windll.kernel32

# Explicit 64-bit safe ctypes signatures
user32.DefWindowProcW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
user32.DefWindowProcW.restype = ctypes.c_ssize_t
user32.LoadImageW.argtypes = [wintypes.HINSTANCE, wintypes.LPCWSTR, wintypes.UINT, ctypes.c_int, ctypes.c_int, wintypes.UINT]
user32.LoadImageW.restype = wintypes.HANDLE
user32.DestroyIcon.argtypes = [wintypes.HICON]
user32.CreatePopupMenu.restype = wintypes.HMENU
user32.AppendMenuW.argtypes = [wintypes.HMENU, wintypes.UINT, ctypes.c_size_t, wintypes.LPCWSTR]
user32.TrackPopupMenu.argtypes = [wintypes.HMENU, wintypes.UINT, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.HWND, ctypes.c_void_p]
user32.SetForegroundWindow.argtypes = [wintypes.HWND]
user32.DestroyMenu.argtypes = [wintypes.HMENU]
user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]

WNDPROC = ctypes.WINFUNCTYPE(ctypes.c_ssize_t, wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM)

WM_DESTROY = 0x0002
WM_CLOSE = 0x0010
WM_USER = 0x0400
WM_TRAY = WM_USER + 20
WM_UPDATE_ICON = WM_USER + 21
WM_LBUTTONDBLCLK = 0x0203
WM_RBUTTONUP = 0x0205
WM_LBUTTONUP = 0x0202

NIM_ADD = 0x00000000
NIM_MODIFY = 0x00000001
NIM_DELETE = 0x00000002
NIF_MESSAGE = 0x00000001
NIF_ICON = 0x00000002
NIF_TIP = 0x00000004

IMAGE_ICON = 1
LR_LOADFROMFILE = 0x0010

MF_STRING = 0x00000000
MF_SEPARATOR = 0x00000800
MF_CHECKED = 0x00000008
TPM_RETURNCMD = 0x0100
TPM_NONOTIFY = 0x0080
TPM_RIGHTBUTTON = 0x0002

ID_OPEN_PANEL = 1001
ID_TOGGLE_WIDGET = 1002
ID_TRIGGER = 1003
ID_PLAY_PAUSE = 1004
ID_NEXT = 1005
ID_PREV = 1006
ID_TOGGLE_WW = 1007
ID_TOGGLE_AUTOSTART = 1008
ID_QUIT = 1009


class WNDCLASSW(ctypes.Structure):
    _fields_ = [
        ("style", wintypes.UINT),
        ("lpfnWndProc", WNDPROC),
        ("cbClsExtra", ctypes.c_int),
        ("cbWndExtra", ctypes.c_int),
        ("hInstance", wintypes.HINSTANCE),
        ("hIcon", wintypes.HICON),
        ("hCursor", wintypes.HANDLE),
        ("hbrBackground", wintypes.HBRUSH),
        ("lpszMenuName", wintypes.LPCWSTR),
        ("lpszClassName", wintypes.LPCWSTR),
    ]


class NOTIFYICONDATAW(ctypes.Structure):
    _fields_ = [
        ("cbSize", wintypes.DWORD),
        ("hWnd", wintypes.HWND),
        ("uID", wintypes.UINT),
        ("uFlags", wintypes.UINT),
        ("uCallbackMessage", wintypes.UINT),
        ("hIcon", wintypes.HICON),
        ("szTip", wintypes.WCHAR * 128),
    ]


def _render_icon_ico(color: str, dot_color: Optional[str] = None) -> bytes:
    """Use the official YaJarvis round app icon with a tiny corner status dot."""
    from app.config import APP_ROOT

    icon_path = APP_ROOT / "assets" / "icon.png"
    size = 128
    if icon_path.is_file():
        img = Image.open(icon_path).convert("RGBA").resize((size, size), Image.Resampling.LANCZOS)
    else:
        img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        d0 = ImageDraw.Draw(img)
        d0.ellipse((6, 6, size - 6, size - 6), fill=(15, 22, 34, 255))
        d0.ellipse((8, 8, size - 8, size - 8), outline=color, width=12)
    if dot_color:
        d = ImageDraw.Draw(img)
        d.ellipse((size - 44, size - 44, size - 4, size - 4), fill=dot_color, outline=(10, 14, 22, 255), width=6)
    final = img.resize((32, 32), Image.Resampling.LANCZOS)
    buf = io.BytesIO()
    final.save(buf, format="ICO", sizes=[(32, 32)])
    return buf.getvalue()


class TrayIcon:
    """System tray icon with dynamic state indicator and context menu."""

    def __init__(
        self,
        get_state: Callable[[], dict],
        on_action: Callable[[str], None],
    ) -> None:
        self._get_state = get_state
        self._on_action = on_action
        self._hwnd = None
        self._thread: Optional[threading.Thread] = None
        self._wndproc_ref = None
        self._icon_files: dict[str, str] = {}
        self._hicons: dict[str, wintypes.HICON] = {}
        self._cur_key = ""
        self._tmp_dir = tempfile.mkdtemp(prefix="yajarvis_tray_")

    def start(self) -> None:
        self._thread = threading.Thread(target=self._run, name="win-tray", daemon=True)
        self._thread.start()

    def update(self) -> None:
        if self._hwnd:
            user32.PostMessageW(self._hwnd, WM_UPDATE_ICON, 0, 0)

    def stop(self) -> None:
        if self._hwnd:
            user32.PostMessageW(self._hwnd, WM_CLOSE, 0, 0)
        if self._thread:
            self._thread.join(timeout=1.5)
        for p in self._icon_files.values():
            try:
                os.remove(p)
            except OSError:
                pass
        try:
            os.rmdir(self._tmp_dir)
        except OSError:
            pass

    def _get_hicon(self, key: str, color: str, dot: Optional[str]) -> wintypes.HICON:
        if key in self._hicons:
            return self._hicons[key]
        path = os.path.join(self._tmp_dir, f"{key}.ico")
        with open(path, "wb") as f:
            f.write(_render_icon_ico(color, dot))
        self._icon_files[key] = path
        hicon = user32.LoadImageW(None, path, IMAGE_ICON, 32, 32, LR_LOADFROMFILE)
        self._hicons[key] = hicon
        return hicon

    def _pick_visual(self, st: dict) -> tuple[str, str, Optional[str], str]:
        if not st.get("connected"):
            return "offline", "#64748b", None, "YaJarvis Bridge PC — нет связи"
        dlg = st.get("dialog_state") or ""
        if dlg == "listening":
            return "listening", "#a855f7", "#22d3ee", "YaJarvis — слушаю…"
        if dlg in ("thinking", "speaking"):
            return "speaking", "#38bdf8", "#a855f7", "YaJarvis — отвечаю…"
        ww_on = bool(st.get("wakeword_enabled", True))
        if st.get("music_receiving"):
            return "music", "#38bdf8", "#22c55e" if ww_on else "#f59e0b", "YaJarvis — играет музыка"
        if ww_on:
            return "ready_ww", "#22d3ee", "#22c55e", "YaJarvis — готов (WakeWord вкл)"
        return "ready", "#38bdf8", "#f59e0b", "YaJarvis — готов (WakeWord выкл)"

    def _show_menu(self, hwnd: wintypes.HWND) -> None:
        st = self._get_state()
        menu = user32.CreatePopupMenu()
        user32.AppendMenuW(menu, MF_STRING, ID_OPEN_PANEL, "Открыть панель управления")
        user32.AppendMenuW(
            menu,
            MF_STRING | (MF_CHECKED if st.get("widget_visible") else 0),
            ID_TOGGLE_WIDGET,
            "Показывать виджет",
        )
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(menu, MF_STRING, ID_TRIGGER, "Активировать Джарвиса")
        user32.AppendMenuW(
            menu,
            MF_STRING | (MF_CHECKED if st.get("wakeword_enabled") else 0),
            ID_TOGGLE_WW,
            "WakeWord «Джарвис» (VAD)",
        )
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        pp_label = "Пауза" if st.get("music_playing") else "Воспроизвести"
        user32.AppendMenuW(menu, MF_STRING, ID_PLAY_PAUSE, pp_label)
        user32.AppendMenuW(menu, MF_STRING, ID_NEXT, "Следующий трек")
        user32.AppendMenuW(menu, MF_STRING, ID_PREV, "Предыдущий трек")
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(
            menu,
            MF_STRING | (MF_CHECKED if st.get("autostart_enabled") else 0),
            ID_TOGGLE_AUTOSTART,
            "Автозапуск с Windows",
        )
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(menu, MF_STRING, ID_QUIT, "Выход")

        pt = wintypes.POINT()
        user32.GetCursorPos(ctypes.byref(pt))
        user32.SetForegroundWindow(hwnd)
        cmd = user32.TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, None)
        user32.DestroyMenu(menu)

        mapping = {
            ID_OPEN_PANEL: "open_panel",
            ID_TOGGLE_WIDGET: "toggle_widget",
            ID_TRIGGER: "trigger",
            ID_PLAY_PAUSE: "play_pause",
            ID_NEXT: "next_track",
            ID_PREV: "prev_track",
            ID_TOGGLE_WW: "toggle_wakeword",
            ID_TOGGLE_AUTOSTART: "toggle_autostart",
            ID_QUIT: "quit",
        }
        action = mapping.get(int(cmd))
        if action:
            self._on_action(action)

    def _run(self) -> None:
        hinst = kernel32.GetModuleHandleW(None)
        cls_name = f"YaJarvisBridgeTray_{os.getpid()}"

        nid = NOTIFYICONDATAW()
        nid.cbSize = ctypes.sizeof(NOTIFYICONDATAW)
        nid.uID = 1
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP
        nid.uCallbackMessage = WM_TRAY

        def refresh_icon(hwnd: wintypes.HWND, add: bool = False) -> None:
            st = self._get_state()
            key, color, dot, tip = self._pick_visual(st)
            if not add and key == self._cur_key:
                return
            self._cur_key = key
            nid.hWnd = hwnd
            nid.hIcon = self._get_hicon(key, color, dot)
            nid.szTip = tip[:127]
            shell32.Shell_NotifyIconW(NIM_ADD if add else NIM_MODIFY, ctypes.byref(nid))

        def wndproc(hwnd, msg, wparam, lparam):
            if msg == WM_TRAY:
                ev = lparam & 0xFFFF
                if ev == WM_RBUTTONUP:
                    self._show_menu(hwnd)
                elif ev == WM_LBUTTONDBLCLK:
                    self._on_action("open_panel")
                elif ev == WM_LBUTTONUP:
                    self._on_action("toggle_widget")
                return 0
            if msg == WM_UPDATE_ICON:
                refresh_icon(hwnd, add=False)
                return 0
            if msg == WM_CLOSE:
                user32.DestroyWindow(hwnd)
                return 0
            if msg == WM_DESTROY:
                shell32.Shell_NotifyIconW(NIM_DELETE, ctypes.byref(nid))
                user32.PostQuitMessage(0)
                return 0
            return user32.DefWindowProcW(hwnd, msg, wparam, lparam)

        self._wndproc_ref = WNDPROC(wndproc)
        wc = WNDCLASSW()
        wc.lpfnWndProc = self._wndproc_ref
        wc.hInstance = hinst
        wc.lpszClassName = cls_name
        user32.RegisterClassW(ctypes.byref(wc))

        hwnd = user32.CreateWindowExW(0, cls_name, cls_name, 0, 0, 0, 0, 0, None, None, hinst, None)
        self._hwnd = hwnd
        refresh_icon(hwnd, add=True)

        msg = wintypes.MSG()
        while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
            user32.TranslateMessage(ctypes.byref(msg))
            user32.DispatchMessageW(ctypes.byref(msg))

        for hicon in self._hicons.values():
            user32.DestroyIcon(hicon)
        self._hicons.clear()
        self._hwnd = None
