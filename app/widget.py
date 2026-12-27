"""Native Win32 layered floating activation widget with true per-pixel alpha (zero jagged edges).

Uses `WS_EX_LAYERED` + `UpdateLayeredWindow` with a 32-bit premultiplied BGRA DIB section
rendered at 2x supersampling via Pillow, giving silky anti-aliased corners and real soft glow
directly over the Windows desktop.
"""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import math
import os
import queue
import threading
from typing import Callable, Optional

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

from app.bridge_engine import BridgeEngine

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
kernel32 = ctypes.windll.kernel32

# Win32 constants
WS_POPUP = 0x80000000
WS_EX_LAYERED = 0x00080000
WS_EX_TOPMOST = 0x00000008
WS_EX_TOOLWINDOW = 0x00000080
HWND_TOPMOST = -1
HWND_NOTOPMOST = -2
SWP_NOMOVE = 0x0002
SWP_NOSIZE = 0x0001
SWP_NOACTIVATE = 0x0010
SW_SHOWNOACTIVATE = 4
SW_HIDE = 0

WM_DESTROY = 0x0002
WM_CLOSE = 0x0010
WM_TIMER = 0x0113
WM_LBUTTONDOWN = 0x0201
WM_LBUTTONUP = 0x0202
WM_MOUSEMOVE = 0x0200
WM_RBUTTONUP = 0x0205
WM_CAPTURECHANGED = 0x0215
WM_USER = 0x0400
WM_WIDGET_CMD = WM_USER + 31

ULW_ALPHA = 0x02
AC_SRC_OVER = 0x00
AC_SRC_ALPHA = 0x01
DIB_RGB_COLORS = 0

MF_STRING = 0x00000000
MF_SEPARATOR = 0x00000800
MF_CHECKED = 0x00000008
TPM_RETURNCMD = 0x0100
TPM_NONOTIFY = 0x0080
TPM_RIGHTBUTTON = 0x0002

IDC_ARROW = 32512
IDC_HAND = 32649

WNDPROC = ctypes.WINFUNCTYPE(ctypes.c_ssize_t, wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM)

# 64-bit safe ctypes signatures
user32.DefWindowProcW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
user32.DefWindowProcW.restype = ctypes.c_ssize_t
user32.CreateWindowExW.argtypes = [
    wintypes.DWORD, wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.DWORD,
    ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
    wintypes.HWND, wintypes.HMENU, wintypes.HINSTANCE, ctypes.c_void_p,
]
user32.CreateWindowExW.restype = wintypes.HWND
user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
user32.SetWindowPos.argtypes = [wintypes.HWND, wintypes.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.UINT]
user32.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
user32.LoadCursorW.argtypes = [wintypes.HINSTANCE, ctypes.c_void_p]
user32.LoadCursorW.restype = wintypes.HANDLE
user32.SetCursor.argtypes = [wintypes.HANDLE]
user32.CreatePopupMenu.restype = wintypes.HMENU
user32.AppendMenuW.argtypes = [wintypes.HMENU, wintypes.UINT, ctypes.c_size_t, wintypes.LPCWSTR]
user32.TrackPopupMenu.argtypes = [wintypes.HMENU, wintypes.UINT, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.HWND, ctypes.c_void_p]
user32.SetForegroundWindow.argtypes = [wintypes.HWND]
user32.DestroyMenu.argtypes = [wintypes.HMENU]
user32.GetDC.argtypes = [wintypes.HWND]
user32.GetDC.restype = wintypes.HDC
user32.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
user32.UpdateLayeredWindow.argtypes = [
    wintypes.HWND, wintypes.HDC, ctypes.POINTER(wintypes.POINT), ctypes.c_void_p,
    wintypes.HDC, ctypes.POINTER(wintypes.POINT), wintypes.COLORREF, ctypes.c_void_p,
    wintypes.DWORD,
]
user32.UpdateLayeredWindow.restype = wintypes.BOOL
user32.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
user32.SetCapture.argtypes = [wintypes.HWND]
user32.DestroyWindow.argtypes = [wintypes.HWND]
user32.SetTimer.argtypes = [wintypes.HWND, ctypes.c_size_t, wintypes.UINT, ctypes.c_void_p]
user32.KillTimer.argtypes = [wintypes.HWND, ctypes.c_size_t]
gdi32.CreateCompatibleDC.argtypes = [wintypes.HDC]
gdi32.CreateCompatibleDC.restype = wintypes.HDC
gdi32.DeleteDC.argtypes = [wintypes.HDC]
gdi32.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
gdi32.SelectObject.restype = wintypes.HGDIOBJ
gdi32.DeleteObject.argtypes = [wintypes.HGDIOBJ]
gdi32.CreateDIBSection.argtypes = [
    wintypes.HDC, ctypes.c_void_p, wintypes.UINT,
    ctypes.POINTER(ctypes.c_void_p), wintypes.HANDLE, wintypes.DWORD,
]
gdi32.CreateDIBSection.restype = wintypes.HBITMAP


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


class SIZE(ctypes.Structure):
    _fields_ = [("cx", wintypes.LONG), ("cy", wintypes.LONG)]


class BLENDFUNCTION(ctypes.Structure):
    _fields_ = [
        ("BlendOp", ctypes.c_ubyte),
        ("BlendFlags", ctypes.c_ubyte),
        ("SourceConstantAlpha", ctypes.c_ubyte),
        ("AlphaFormat", ctypes.c_ubyte),
    ]


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD),
        ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG),
        ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD),
        ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD),
        ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG),
        ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD),
    ]


class BITMAPINFO(ctypes.Structure):
    _fields_ = [("bmiHeader", BITMAPINFOHEADER), ("bmiColors", wintypes.DWORD * 3)]


def _hex_rgba(hex_color: str, alpha: int = 255) -> tuple[int, int, int, int]:
    h = hex_color.lstrip("#")
    return int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16), alpha


def _signed_xy(lparam: int) -> tuple[int, int]:
    x = lparam & 0xFFFF
    y = (lparam >> 16) & 0xFFFF
    if x >= 32768:
        x -= 65536
    if y >= 32768:
        y -= 65536
    return x, y


def _rgba_to_premultiplied_bgra(img: Image.Image) -> bytes:
    arr = np.array(img, dtype=np.uint16)  # H, W, 4 (RGBA)
    alpha = arr[:, :, 3:4]
    rgb = (arr[:, :, :3] * alpha + 127) // 255
    bgra = np.empty_like(arr, dtype=np.uint8)
    bgra[:, :, 0] = rgb[:, :, 2]
    bgra[:, :, 1] = rgb[:, :, 1]
    bgra[:, :, 2] = rgb[:, :, 0]
    bgra[:, :, 3] = arr[:, :, 3].astype(np.uint8)
    return bgra.tobytes()


def _update_layered_hwnd(hwnd: wintypes.HWND, img: Image.Image, x: int, y: int, global_alpha: int = 245) -> None:
    w, h = img.size
    bgra = _rgba_to_premultiplied_bgra(img)

    hdc_screen = user32.GetDC(None)
    hdc_mem = gdi32.CreateCompatibleDC(hdc_screen)

    bmi = BITMAPINFO()
    bmi.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bmi.bmiHeader.biWidth = w
    bmi.bmiHeader.biHeight = -h  # top-down DIB
    bmi.bmiHeader.biPlanes = 1
    bmi.bmiHeader.biBitCount = 32
    bmi.bmiHeader.biCompression = 0

    bits = ctypes.c_void_p()
    hbmp = gdi32.CreateDIBSection(hdc_mem, ctypes.byref(bmi), DIB_RGB_COLORS, ctypes.byref(bits), None, 0)
    if hbmp and bits.value:
        ctypes.memmove(bits.value, bgra, len(bgra))
        old_bmp = gdi32.SelectObject(hdc_mem, hbmp)

        pt_dst = wintypes.POINT(int(x), int(y))
        sz = SIZE(w, h)
        pt_src = wintypes.POINT(0, 0)
        blend = BLENDFUNCTION(AC_SRC_OVER, 0, max(100, min(255, int(global_alpha))), AC_SRC_ALPHA)

        user32.UpdateLayeredWindow(
            hwnd,
            hdc_screen,
            ctypes.byref(pt_dst),
            ctypes.byref(sz),
            hdc_mem,
            ctypes.byref(pt_src),
            0,
            ctypes.byref(blend),
            ULW_ALPHA,
        )
        gdi32.SelectObject(hdc_mem, old_bmp)
        gdi32.DeleteObject(hbmp)

    gdi32.DeleteDC(hdc_mem)
    user32.ReleaseDC(None, hdc_screen)


class FloatingWidget:
    """Crisp per-pixel-alpha Win32 floating activation pill."""

    MARGIN = 8  # soft shadow / ambient glow padding around the pill

    def __init__(self, engine: BridgeEngine, on_action: Callable[[str], None]) -> None:
        self.engine = engine
        self.on_action = on_action
        self._cmd_q: queue.Queue[str] = queue.Queue()
        self._hwnd: Optional[wintypes.HWND] = None
        self._wndproc_ref = None
        self._visible = bool(engine.config.get()["ui"].get("show_widget", True))
        self._expanded = bool(engine.config.get()["ui"].get("widget_expanded", False))
        self._phase = 0.0
        self._hitboxes: list[tuple[str, int, int, int, int]] = []
        self._on_tick_cb: list[Callable[[], None]] = []

        self._pos_x = 0
        self._pos_y = 0
        self._dragging = False
        self._drag_moved = False
        self._drag_start_cursor = (0, 0)
        self._drag_start_win = (0, 0)

    def add_tick_callback(self, cb: Callable[[], None]) -> None:
        self._on_tick_cb.append(cb)

    def post_command(self, cmd: str) -> None:
        self._cmd_q.put(cmd)
        if self._hwnd:
            user32.PostMessageW(self._hwnd, WM_WIDGET_CMD, 0, 0)

    @property
    def visible(self) -> bool:
        return self._visible

    def _hit_test(self, x: int, y: int) -> Optional[str]:
        for name, x1, y1, x2, y2 in self._hitboxes:
            if x1 <= x <= x2 and y1 <= y <= y2:
                return name
        return None

    def _toggle_expanded(self) -> None:
        self._expanded = not self._expanded
        self.engine.apply_config_patch({"ui": {"widget_expanded": self._expanded}})
        self._render_frame()

    def _show_menu(self, hwnd: wintypes.HWND) -> None:
        st = self.engine.snapshot()
        ww_on = bool(st["config"]["wakeword"].get("enabled", True))
        menu = user32.CreatePopupMenu()
        user32.AppendMenuW(menu, MF_STRING, 1, "Открыть панель управления")
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(menu, MF_STRING, 2, "Активировать Джарвиса")
        user32.AppendMenuW(
            menu,
            MF_STRING | (MF_CHECKED if ww_on else 0),
            3,
            "WakeWord «Джарвис» (VAD)",
        )
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(menu, MF_STRING, 4, "Пауза" if st["music_playing"] else "Воспроизвести")
        user32.AppendMenuW(menu, MF_STRING, 5, "Следующий трек")
        user32.AppendMenuW(menu, MF_STRING, 6, "Предыдущий трек")
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(menu, MF_STRING, 7, "Скрыть виджет в трей")
        user32.AppendMenuW(menu, MF_STRING, 8, "Выход")

        pt = wintypes.POINT()
        user32.GetCursorPos(ctypes.byref(pt))
        user32.SetForegroundWindow(hwnd)
        cmd = user32.TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, None)
        user32.DestroyMenu(menu)

        actions = {
            1: "open_panel",
            2: "trigger",
            3: "toggle_wakeword",
            4: "play_pause",
            5: "next_track",
            6: "prev_track",
            7: "_hide",
            8: "quit",
        }
        act = actions.get(int(cmd))
        if act == "_hide":
            self.post_command("hide")
        elif act:
            self.on_action(act)

    def _drain_commands(self) -> bool:
        if not self._hwnd:
            return False
        while True:
            try:
                cmd = self._cmd_q.get_nowait()
            except queue.Empty:
                break
            if cmd == "show":
                self._visible = True
                self._render_frame()
                user32.ShowWindow(self._hwnd, SW_SHOWNOACTIVATE)
                self.engine.config.update({"ui": {"show_widget": True}})
            elif cmd == "hide":
                self._visible = False
                user32.ShowWindow(self._hwnd, SW_HIDE)
                self.engine.config.update({"ui": {"show_widget": False}})
            elif cmd == "toggle":
                self._visible = not self._visible
                if self._visible:
                    self._render_frame()
                    user32.ShowWindow(self._hwnd, SW_SHOWNOACTIVATE)
                else:
                    user32.ShowWindow(self._hwnd, SW_HIDE)
                self.engine.config.update({"ui": {"show_widget": self._visible}})
            elif cmd == "apply_ui":
                ui = self.engine.config.get()["ui"]
                top = HWND_TOPMOST if bool(ui.get("widget_always_on_top", True)) else HWND_NOTOPMOST
                user32.SetWindowPos(self._hwnd, top, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE)
                want_vis = bool(ui.get("show_widget", True))
                if want_vis != self._visible:
                    self._visible = want_vis
                    user32.ShowWindow(self._hwnd, SW_SHOWNOACTIVATE if self._visible else SW_HIDE)
                self._render_frame()
            elif cmd == "quit":
                user32.DestroyWindow(self._hwnd)
                return True
        return False

    def _render_frame(self) -> None:
        if not self._hwnd:
            return
        st = self.engine.snapshot()
        ww_on = bool(st["config"]["wakeword"].get("enabled", True))
        connected = bool(st["connected"])
        dlg = st["dialog_state"]
        speech = bool(st["speech_active"])
        gate = bool(st["gate_open"])
        level = max(float(st["mic_level"]), float(st["rx_level"]))
        playing = bool(st["music_playing"])
        opacity = float(st["config"]["ui"].get("widget_opacity", 0.96))

        m = self.MARGIN
        inner_w = 326 if self._expanded else 178
        inner_h = 60
        w = inner_w + m * 2
        h = inner_h + m * 2

        scale = 2
        sw, sh = w * scale, h * scale
        sm = m * scale

        img = Image.new("RGBA", (sw, sh), (0, 0, 0, 0))
        shadow = Image.new("RGBA", (sw, sh), (0, 0, 0, 0))
        sd = ImageDraw.Draw(shadow, "RGBA")

        # Determine accent palette
        if not connected:
            ring_col = "#64748b"
            glow_col = "#334155"
            star_col = "#cbd5e1"
        elif dlg == "listening":
            ring_col = "#a855f7"
            glow_col = "#a855f7"
            star_col = "#f3e8ff"
        elif dlg == "thinking":
            ring_col = "#818cf8"
            glow_col = "#818cf8"
            star_col = "#e0e7ff"
        elif dlg == "speaking":
            ring_col = "#38bdf8"
            glow_col = "#38bdf8"
            star_col = "#e0f2fe"
        elif gate or speech:
            ring_col = "#22c55e"
            glow_col = "#22c55e"
            star_col = "#dcfce7"
        elif ww_on:
            ring_col = "#22d3ee"
            glow_col = "#0ea5e9"
            star_col = "#cffafe"
        else:
            ring_col = "#38bdf8"
            glow_col = "#0284c7"
            star_col = "#e2e8f0"

        # Soft ambient drop shadow & subtle accent glow
        pill_box = (sm, sm, sw - sm, sh - sm)
        pill_r = (inner_h * scale) // 2
        sd.rounded_rectangle(
            (sm, sm + 2 * scale, sw - sm, sh - sm + 2 * scale),
            radius=pill_r,
            fill=(0, 0, 0, 125),
        )
        # Subtle colored aura when active
        aura_alpha = int(42 + level * 55 + (45 if dlg else 0))
        sd.rounded_rectangle(
            (sm - 2 * scale, sm - 2 * scale, sw - sm + 2 * scale, sh - sm + 2 * scale),
            radius=pill_r + 2 * scale,
            outline=_hex_rgba(glow_col, min(140, aura_alpha)),
            width=4 * scale,
        )
        shadow = shadow.filter(ImageFilter.GaussianBlur(radius=4 * scale))
        img = Image.alpha_composite(img, shadow)

        d = ImageDraw.Draw(img, "RGBA")

        # Glass dark pill surface
        d.rounded_rectangle(
            pill_box,
            radius=pill_r,
            fill=(14, 19, 30, 238),
            outline=(110, 134, 175, 110),
            width=int(1.2 * scale),
        )
        # Subtle top sheen line inside pill
        d.rounded_rectangle(
            (sm + 2 * scale, sm + 1 * scale, sw - sm - 2 * scale, sh - sm - 1 * scale),
            radius=pill_r - 1 * scale,
            outline=(255, 255, 255, 22),
            width=1 * scale,
        )

        # Jarvis Orb on left
        ox = (m + 30) * scale
        oy = sh // 2
        orb_r = 21 * scale
        pulse = 0.5 + 0.5 * math.sin(self._phase * (2.2 if dlg else 0.7))
        d.ellipse(
            (ox - orb_r - 2 * scale, oy - orb_r - 2 * scale, ox + orb_r + 2 * scale, oy + orb_r + 2 * scale),
            outline=_hex_rgba(glow_col, int(55 + level * 70 + pulse * 30)),
            width=2 * scale,
        )
        d.ellipse(
            (ox - orb_r, oy - orb_r, ox + orb_r, oy + orb_r),
            fill=(20, 27, 42, 255),
            outline=_hex_rgba(ring_col, 255),
            width=2 * scale,
        )
        if dlg in ("listening", "thinking", "speaking"):
            deg = (self._phase * 68.0) % 360.0
            d.arc(
                (ox - orb_r, oy - orb_r, ox + orb_r, oy + orb_r),
                start=deg,
                end=deg + 115,
                fill=_hex_rgba("#22d3ee" if dlg == "listening" else "#a855f7", 255),
                width=4 * scale,
            )

        # 4-point star inside orb
        r_out = int((9.5 + (1.2 if dlg else 0) + level * 2.2) * scale)
        r_in = int(3.0 * scale)
        pts = [
            (ox, oy - r_out),
            (ox + r_in, oy - r_in),
            (ox + r_out, oy),
            (ox + r_in, oy + r_in),
            (ox, oy + r_out),
            (ox - r_in, oy + r_in),
            (ox - r_out, oy),
            (ox - r_in, oy - r_in),
        ]
        d.polygon(pts, fill=_hex_rgba(star_col, 255))

        # Live VAD / WakeWord status dot on orb bottom-right
        mic_muted = bool(st.get("mic_muted", False))
        dot_col = "#ef4444" if (not connected or mic_muted) else ("#22c55e" if (gate or speech) else ("#22d3ee" if ww_on else "#f59e0b"))
        dx, dy, dr = ox + 15 * scale, oy + 15 * scale, 5 * scale
        d.ellipse(
            (dx - dr, dy - dr, dx + dr, dy + dr),
            fill=_hex_rgba(dot_col, 255),
            outline=(14, 19, 30, 255),
            width=2 * scale,
        )

        self._hitboxes = [("trigger", m + 5, m + 5, m + 55, m + 55)]

        # 4 mini animated level bars
        bx_start = (m + 61) * scale
        bar_w = 3 * scale
        bar_gap = 6 * scale
        for i in range(4):
            hf = 0.24 + level * (0.65 + 0.35 * abs(math.sin(self._phase * 1.7 + i)))
            bh = int(max(5, min(20, hf * 22)) * scale)
            bx = bx_start + i * bar_gap
            bar_col = ring_col if (dlg or gate or level > 0.04) else "#41506b"
            d.rounded_rectangle(
                (bx, oy - bh // 2, bx + bar_w, oy + bh // 2),
                radius=2 * scale,
                fill=_hex_rgba(bar_col, 240),
            )

        def draw_btn(action: str, cx_inner: int, icon: str, active: bool = False) -> None:
            r = 16 * scale
            cx, cy = (m + cx_inner) * scale, oy
            fill = (28, 45, 72, 235) if active else (24, 31, 46, 225)
            outline = _hex_rgba("#38bdf8" if active else "#526585", 200 if active else 120)
            d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=fill, outline=outline, width=1 * scale)
            fg = (224, 242, 254, 255) if active else (203, 213, 225, 255)
            if icon == "pause":
                d.rounded_rectangle((cx - 5 * scale, cy - 6 * scale, cx - 1 * scale, cy + 6 * scale), radius=1 * scale, fill=fg)
                d.rounded_rectangle((cx + 2 * scale, cy - 6 * scale, cx + 6 * scale, cy + 6 * scale), radius=1 * scale, fill=fg)
            elif icon == "play":
                d.polygon([(cx - 4 * scale, cy - 6 * scale), (cx + 7 * scale, cy), (cx - 4 * scale, cy + 6 * scale)], fill=fg)
            elif icon == "prev":
                d.rectangle((cx - 6 * scale, cy - 5 * scale, cx - 4 * scale, cy + 5 * scale), fill=fg)
                d.polygon([(cx + 6 * scale, cy - 5 * scale), (cx - 3 * scale, cy), (cx + 6 * scale, cy + 5 * scale)], fill=fg)
            elif icon == "next":
                d.rectangle((cx + 4 * scale, cy - 5 * scale, cx + 6 * scale, cy + 5 * scale), fill=fg)
                d.polygon([(cx - 6 * scale, cy - 5 * scale), (cx + 3 * scale, cy), (cx - 6 * scale, cy + 5 * scale)], fill=fg)
            elif icon == "panel":
                d.rounded_rectangle((cx - 6 * scale, cy - 5 * scale, cx + 6 * scale, cy + 5 * scale), radius=2 * scale, outline=fg, width=2 * scale)
                d.line((cx - 6 * scale, cy - 1 * scale, cx + 6 * scale, cy - 1 * scale), fill=fg, width=1 * scale)
            elif icon == "ww":
                col = _hex_rgba("#22c55e" if active else "#94a3b8", 255)
                d.rounded_rectangle((cx - 3 * scale, cy - 6 * scale, cx + 3 * scale, cy + 2 * scale), radius=3 * scale, fill=col)
                d.arc((cx - 6 * scale, cy - 3 * scale, cx + 6 * scale, cy + 6 * scale), start=0, end=180, fill=col, width=2 * scale)
                d.line((cx, cy + 6 * scale, cx, cy + 8 * scale), fill=col, width=2 * scale)
            elif icon == "expand":
                # Clean chevron › (won't look like a Play button!)
                d.line((cx - 3 * scale, cy - 5 * scale, cx + 3 * scale, cy), fill=fg, width=int(2.2 * scale))
                d.line((cx + 3 * scale, cy, cx - 3 * scale, cy + 5 * scale), fill=fg, width=int(2.2 * scale))
            elif icon == "collapse":
                # Clean chevron ‹
                d.line((cx + 3 * scale, cy - 5 * scale, cx - 3 * scale, cy), fill=fg, width=int(2.2 * scale))
                d.line((cx - 3 * scale, cy, cx + 3 * scale, cy + 5 * scale), fill=fg, width=int(2.2 * scale))
            self._hitboxes.append((action, m + cx_inner - 17, m + 12, m + cx_inner + 17, m + 48))

        if not self._expanded:
            draw_btn("play_pause", 108, "pause" if playing else "play", active=playing)
            draw_btn("expand", 148, "expand", active=False)
        else:
            draw_btn("prev_track", 106, "prev")
            draw_btn("play_pause", 144, "pause" if playing else "play", active=playing)
            draw_btn("next_track", 182, "next")
            draw_btn("toggle_wakeword", 220, "ww", active=ww_on)
            draw_btn("open_panel", 258, "panel")
            draw_btn("expand", 296, "collapse", active=False)

        out = img.resize((w, h), Image.Resampling.LANCZOS)
        _update_layered_hwnd(self._hwnd, out, self._pos_x, self._pos_y, int(opacity * 255))

    def run_mainloop(self) -> None:
        hinst = kernel32.GetModuleHandleW(None)
        cls_name = f"YaJarvisLayeredWidget_{os.getpid()}"
        arrow_cur = user32.LoadCursorW(None, ctypes.c_void_p(IDC_ARROW))
        hand_cur = user32.LoadCursorW(None, ctypes.c_void_p(IDC_HAND))

        cfg_ui = self.engine.config.get()["ui"]
        sw = user32.GetSystemMetrics(0)
        sh = user32.GetSystemMetrics(1)
        m = self.MARGIN
        init_w = (326 if self._expanded else 178) + m * 2
        init_h = 60 + m * 2

        x = cfg_ui.get("widget_x")
        y = cfg_ui.get("widget_y")
        if x is None or y is None or not (0 <= int(x) < sw - 60) or not (0 <= int(y) < sh - 40):
            self._pos_x = sw - init_w - 22
            self._pos_y = sh - init_h - 68
        else:
            self._pos_x = int(x)
            self._pos_y = int(y)

        def wndproc(hwnd, msg, wparam, lparam):
            if msg == WM_TIMER:
                if self._drain_commands():
                    return 0
                for cb in self._on_tick_cb:
                    try:
                        cb()
                    except Exception:
                        pass
                if self._visible:
                    self._phase += 0.24
                    self._render_frame()
                return 0
            if msg == WM_WIDGET_CMD:
                self._drain_commands()
                return 0
            if msg == WM_LBUTTONDOWN:
                pt = wintypes.POINT()
                user32.GetCursorPos(ctypes.byref(pt))
                self._dragging = True
                self._drag_moved = False
                self._drag_start_cursor = (pt.x, pt.y)
                self._drag_start_win = (self._pos_x, self._pos_y)
                user32.SetCapture(hwnd)
                return 0
            if msg == WM_MOUSEMOVE:
                if self._dragging:
                    pt = wintypes.POINT()
                    user32.GetCursorPos(ctypes.byref(pt))
                    dx = pt.x - self._drag_start_cursor[0]
                    dy = pt.y - self._drag_start_cursor[1]
                    if abs(dx) > 3 or abs(dy) > 3:
                        self._drag_moved = True
                    self._pos_x = self._drag_start_win[0] + dx
                    self._pos_y = self._drag_start_win[1] + dy
                    user32.SetWindowPos(hwnd, None, self._pos_x, self._pos_y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | 0x0004)
                else:
                    lx, ly = _signed_xy(lparam)
                    user32.SetCursor(hand_cur if self._hit_test(lx, ly) else arrow_cur)
                return 0
            if msg == WM_LBUTTONUP:
                if self._dragging:
                    self._dragging = False
                    user32.ReleaseCapture()
                    if self._drag_moved:
                        self.engine.apply_config_patch({"ui": {"widget_x": self._pos_x, "widget_y": self._pos_y}})
                    else:
                        lx, ly = _signed_xy(lparam)
                        act = self._hit_test(lx, ly)
                        if act == "expand":
                            self._toggle_expanded()
                        elif act:
                            self.on_action(act)
                return 0
            if msg == WM_CAPTURECHANGED:
                self._dragging = False
                return 0
            if msg == WM_RBUTTONUP:
                self._show_menu(hwnd)
                return 0
            if msg == WM_CLOSE:
                user32.DestroyWindow(hwnd)
                return 0
            if msg == WM_DESTROY:
                user32.KillTimer(hwnd, 1)
                user32.PostQuitMessage(0)
                return 0
            return user32.DefWindowProcW(hwnd, msg, wparam, lparam)

        self._wndproc_ref = WNDPROC(wndproc)
        wc = WNDCLASSW()
        wc.lpfnWndProc = self._wndproc_ref
        wc.hInstance = hinst
        wc.hCursor = arrow_cur
        wc.lpszClassName = cls_name
        user32.RegisterClassW(ctypes.byref(wc))

        ex_style = WS_EX_LAYERED | WS_EX_TOOLWINDOW
        if bool(cfg_ui.get("widget_always_on_top", True)):
            ex_style |= WS_EX_TOPMOST

        hwnd = user32.CreateWindowExW(
            ex_style,
            cls_name,
            "YaJarvis Widget",
            WS_POPUP,
            self._pos_x,
            self._pos_y,
            init_w,
            init_h,
            None,
            None,
            hinst,
            None,
        )
        self._hwnd = hwnd
        self._render_frame()
        if self._visible:
            user32.ShowWindow(hwnd, SW_SHOWNOACTIVATE)
        user32.SetTimer(hwnd, 1, 60, None)

        msg = wintypes.MSG()
        while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
            user32.TranslateMessage(ctypes.byref(msg))
            user32.DispatchMessageW(ctypes.byref(msg))

        self._hwnd = None
