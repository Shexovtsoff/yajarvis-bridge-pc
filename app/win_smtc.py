"""Native Windows System Media Transport Controls (SMTC) integration.

Publishes YaJarvis playback state (title, artist, album, cover art, timeline/seek)
to the Windows media flyout / Action Center / lock screen and routes hardware media
keys and overlay buttons (Play, Pause, Stop, Next, Previous, Seek) back to the
YaJarvis speaker.
"""

from __future__ import annotations

import asyncio
import base64
import datetime
import hashlib
import io
import os
from pathlib import Path
import threading
import time
from typing import Any, Callable, Optional

from PIL import Image
import requests

from app.config import APP_ROOT

try:
    if os.name != "nt":
        raise ImportError("SMTC is Windows-only")
    from winrt.windows.media import (
        MediaPlaybackStatus,
        MediaPlaybackType,
        SystemMediaTransportControlsButton,
        SystemMediaTransportControlsTimelineProperties,
    )
    from winrt.windows.media.playback import MediaPlayer
    from winrt.windows.storage.streams import (
        DataWriter,
        InMemoryRandomAccessStream,
        RandomAccessStreamReference,
    )

    _WINRT_AVAILABLE = True
except Exception:
    _WINRT_AVAILABLE = False

_MAX_COVER_BYTES = 4 * 1024 * 1024  # 4 MiB input safety limit
_MAX_THUMB_DIM = 512


def _normalize_cover_to_png(raw: bytes) -> Optional[bytes]:
    """Convert WebP/JPEG/GIF/etc. image bytes into a Windows-SMTC-safe PNG (<= 512px)."""
    if not raw or len(raw) > _MAX_COVER_BYTES:
        return None
    try:
        with Image.open(io.BytesIO(raw)) as img:
            if img.mode not in ("RGB", "RGBA"):
                img = img.convert("RGBA" if "A" in img.getbands() else "RGB")
            img.thumbnail((_MAX_THUMB_DIM, _MAX_THUMB_DIM), Image.Resampling.LANCZOS)
            buf = io.BytesIO()
            img.save(buf, format="PNG", optimize=True)
            out = buf.getvalue()
            return out if out else None
    except Exception:
        return None


def _first_str(*values: Any) -> str:
    for v in values:
        if isinstance(v, str) and v.strip():
            return v.strip()
    return ""


def parse_player_metadata(data: Optional[dict[str, Any]], *, fallback_playing: bool = False) -> dict[str, Any]:
    """Normalize YaJarvis `/api/music` response into SMTC metadata fields."""
    if not isinstance(data, dict):
        if fallback_playing:
            return {
                "active": True,
                "playing": True,
                "paused": False,
                "title": "YaJarvis",
                "artist": "Воспроизведение музыки",
                "album": "",
                "art": "",
                "pos": 0.0,
                "dur": 0.0,
            }
        return {
            "active": False,
            "playing": False,
            "paused": False,
            "title": "",
            "artist": "",
            "album": "",
            "art": "",
            "pos": 0.0,
            "dur": 0.0,
        }

    track = data.get("track") if isinstance(data.get("track"), dict) else {}
    loading = bool(data.get("loading", False))
    playing = bool(data.get("playing", False) and not data.get("paused", False) and not loading)
    paused = bool(data.get("paused", False))
    title = _first_str(track.get("Title"), track.get("title"), data.get("title"))
    artist = _first_str(track.get("Author"), track.get("author"), data.get("source_name"))
    album = _first_str(data.get("album"), track.get("Album"), track.get("album"), data.get("source_name"))
    art = _first_str(
        data.get("cover"),
        track.get("Art"),
        track.get("Thumb"),
        track.get("art"),
        track.get("thumb"),
        track.get("cover"),
    )
    try:
        pos = max(0.0, float(data.get("pos") or 0.0))
    except (TypeError, ValueError):
        pos = 0.0
    try:
        dur = max(0.0, float(data.get("dur") or track.get("Duration") or track.get("duration") or 0.0))
    except (TypeError, ValueError):
        dur = 0.0
    if dur > 0.0:
        pos = min(pos, dur)

    active = bool(title) or playing or paused or fallback_playing
    if not title and active:
        title = _first_str(data.get("source_name"), "YaJarvis")
    if not artist and active:
        artist = "Воспроизведение музыки" if (playing or fallback_playing) else "На паузе"

    return {
        "active": active,
        "playing": playing or (fallback_playing and not paused),
        "paused": paused,
        "title": title,
        "artist": artist,
        "album": album,
        "art": art,
        "pos": pos,
        "dur": dur,
    }


def _decode_art_bytes(art: str) -> Optional[bytes]:
    if not art:
        return None
    if art.startswith("data:image/") and ";base64," in art:
        _, b64 = art.split(";base64,", 1)
        try:
            raw = base64.b64decode(b64, validate=False)
        except Exception:
            return None
        return raw if 0 < len(raw) <= _MAX_COVER_BYTES else None
    if art.startswith(("http://", "https://")):
        try:
            r = requests.get(art, timeout=4.0, stream=True)
            if r.status_code != 200:
                return None
            chunks: list[bytes] = []
            total = 0
            for chunk in r.iter_content(chunk_size=16384):
                total += len(chunk)
                if total > _MAX_COVER_BYTES:
                    return None
                chunks.append(chunk)
            return b"".join(chunks) if total > 0 else None
        except requests.RequestException:
            return None
    return None


def _default_icon_bytes() -> Optional[bytes]:
    icon_path = Path(APP_ROOT) / "assets" / "icon.png"
    try:
        if icon_path.is_file():
            raw = icon_path.read_bytes()
            if 0 < len(raw) <= _MAX_COVER_BYTES:
                return raw
    except OSError:
        pass
    return None


class WindowsMediaControls:
    """Publishes YaJarvis media playback to Windows SMTC and handles transport events."""

    def __init__(
        self,
        engine: Any,
        speaker_api: Any,
        *,
        on_log: Optional[Callable[[str, str], None]] = None,
        poll_interval_sec: float = 2.0,
    ) -> None:
        self._engine = engine
        self._speaker_api = speaker_api
        self._on_log = on_log
        self._poll_interval = max(1.0, float(poll_interval_sec))
        self._stop_evt = threading.Event()
        self._wake_evt = threading.Event()
        self._thread: Optional[threading.Thread] = None
        self._mp: Any = None
        self._smtc: Any = None
        self._btn_token: Any = None
        self._seek_token: Any = None
        self._last_art_key = ""
        self._last_thumb_ref: Any = None
        self._last_thumb_stream: Any = None
        self._last_meta_sig: tuple[Any, ...] = ()
        self._last_timeline_push = 0.0
        self._last_status: Any = None
        self._last_dur = 0.0
        self._cached_default_icon: Optional[bytes] = None
        self.available = _WINRT_AVAILABLE

    def _log(self, msg: str, level: str = "info") -> None:
        if self._on_log is not None:
            try:
                self._on_log(msg, level)
            except Exception:
                pass

    def start(self) -> None:
        if not self.available:
            return
        if self._thread and self._thread.is_alive():
            return
        self._stop_evt.clear()
        self._wake_evt.clear()
        self._thread = threading.Thread(target=self._run, name="win-smtc", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop_evt.set()
        self._wake_evt.set()
        if self._thread and self._thread.is_alive():
            self._thread.join(timeout=2.5)
        self._thread = None

    def notify(self) -> None:
        self._wake_evt.set()

    def _run(self) -> None:
        loop = asyncio.new_event_loop()
        asyncio.set_event_loop(loop)
        try:
            mp = MediaPlayer()
            mp.command_manager.is_enabled = False
            smtc = mp.system_media_transport_controls
            smtc.is_enabled = False
            smtc.is_play_enabled = True
            smtc.is_pause_enabled = True
            smtc.is_stop_enabled = True
            smtc.is_next_enabled = True
            smtc.is_previous_enabled = True
            smtc.playback_status = MediaPlaybackStatus.CLOSED

            self._btn_token = smtc.add_button_pressed(self._on_button_pressed)
            self._seek_token = smtc.add_playback_position_change_requested(self._on_seek_requested)
            self._mp = mp
            self._smtc = smtc
            self._cached_default_icon = _default_icon_bytes()
            self._log("Системные кнопки медиа Windows (SMTC) активны")
        except Exception as exc:
            self.available = False
            self._log(f"Windows SMTC недоступен: {exc}", "warn")
            loop.close()
            return

        try:
            while not self._stop_evt.is_set():
                try:
                    self._sync_once(loop)
                except Exception:
                    pass
                self._wake_evt.wait(timeout=self._poll_interval)
                self._wake_evt.clear()
        finally:
            try:
                if self._smtc is not None:
                    if self._btn_token is not None:
                        self._smtc.remove_button_pressed(self._btn_token)
                    if self._seek_token is not None:
                        self._smtc.remove_playback_position_change_requested(self._seek_token)
                    self._smtc.playback_status = MediaPlaybackStatus.CLOSED
                    self._smtc.is_enabled = False
            except Exception:
                pass
            self._mp = None
            self._smtc = None
            loop.close()

    def _build_thumb_ref(self, loop: asyncio.AbstractEventLoop, raw: bytes) -> tuple[Any, Any]:
        async def _make() -> tuple[Any, Any]:
            stream = InMemoryRandomAccessStream()
            writer = DataWriter(stream)
            writer.write_bytes(raw)
            await writer.store_async()
            await writer.flush_async()
            writer.detach_stream()
            stream.seek(0)
            return stream, RandomAccessStreamReference.create_from_stream(stream)

        return loop.run_until_complete(_make())

    def _sync_once(self, loop: asyncio.AbstractEventLoop) -> None:
        smtc = self._smtc
        if smtc is None:
            return

        connected = bool(self._engine.connected)
        ws_playing = bool(self._engine.music_playing or self._engine.rx_stream_label == "Музыка")
        api_data: Optional[dict[str, Any]] = None

        if connected:
            st = self._speaker_api.status()
            if st.get("base_url") and (st.get("authenticated") or st.get("has_password")):
                res = self._speaker_api.get_music()
                if res.get("ok") and isinstance(res.get("data"), dict):
                    api_data = res["data"]

        meta = parse_player_metadata(api_data, fallback_playing=ws_playing)
        if not meta["active"]:
            if self._last_status != MediaPlaybackStatus.CLOSED:
                smtc.playback_status = MediaPlaybackStatus.CLOSED
                smtc.is_enabled = False
                self._last_status = MediaPlaybackStatus.CLOSED
                self._last_meta_sig = ()
            return

        if not smtc.is_enabled:
            smtc.is_enabled = True

        status = MediaPlaybackStatus.PLAYING if meta["playing"] else MediaPlaybackStatus.PAUSED
        if status != self._last_status:
            smtc.playback_status = status
            self._last_status = status

        art_raw = meta["art"]
        art_key = hashlib.sha1(art_raw.encode("utf-8", errors="ignore")).hexdigest() if art_raw else "__default__"
        if art_key != self._last_art_key:
            decoded = _decode_art_bytes(art_raw) if art_raw else None
            png_bytes = _normalize_cover_to_png(decoded) if decoded is not None else None
            if png_bytes is None:
                png_bytes = _normalize_cover_to_png(self._cached_default_icon) if self._cached_default_icon else None
            if png_bytes is not None:
                try:
                    stream, ref = self._build_thumb_ref(loop, png_bytes)
                    self._last_thumb_stream = stream
                    self._last_thumb_ref = ref
                except Exception as exc:
                    self._log(f"SMTC: не удалось передать обложку: {exc}", "warn")
                    self._last_thumb_stream = None
                    self._last_thumb_ref = None
            else:
                self._last_thumb_stream = None
                self._last_thumb_ref = None
            self._last_art_key = art_key

        meta_sig = (meta["title"], meta["artist"], meta["album"], self._last_art_key)
        if meta_sig != self._last_meta_sig:
            updater = smtc.display_updater
            updater.type = MediaPlaybackType.MUSIC
            props = updater.music_properties
            props.title = meta["title"]
            props.artist = meta["artist"]
            props.album_title = meta["album"]
            if self._last_thumb_ref is not None:
                updater.thumbnail = self._last_thumb_ref
            updater.update()
            self._last_meta_sig = meta_sig

        dur = float(meta["dur"])
        pos = float(meta["pos"])
        self._last_dur = dur
        now = time.monotonic()
        if dur != self._last_timeline_push or (now - self._last_timeline_push) >= 2.0:
            tp = SystemMediaTransportControlsTimelineProperties()
            tp.start_time = datetime.timedelta(seconds=0)
            tp.end_time = datetime.timedelta(seconds=dur)
            tp.position = datetime.timedelta(seconds=pos)
            tp.min_seek_time = datetime.timedelta(seconds=0)
            tp.max_seek_time = datetime.timedelta(seconds=dur if dur > 0 else 0)
            smtc.update_timeline_properties(tp)
            self._last_timeline_push = now

    def _run_transport(self, action: str, *, fallback_media: Optional[str] = None, sec: Optional[float] = None) -> None:
        def _worker() -> None:
            st = self._speaker_api.status()
            if st.get("base_url") and (st.get("authenticated") or st.get("has_password")):
                body: dict[str, Any] = {"action": action}
                if sec is not None:
                    body["sec"] = round(max(0.0, sec), 1)
                res = self._speaker_api.music_action(body)
                if res.get("ok"):
                    self._wake_evt.set()
                    return
            if fallback_media:
                self._engine.media(fallback_media)
            self._wake_evt.set()

        threading.Thread(target=_worker, name="win-smtc-cmd", daemon=True).start()

    def _on_button_pressed(self, _sender: Any, args: Any) -> None:
        try:
            btn = args.button
        except Exception:
            return
        if btn == SystemMediaTransportControlsButton.PLAY:
            self._run_transport("resume", fallback_media="play_pause")
        elif btn == SystemMediaTransportControlsButton.PAUSE:
            self._run_transport("pause", fallback_media="play_pause")
        elif btn == SystemMediaTransportControlsButton.STOP:
            self._run_transport("stop", fallback_media="play_pause")
        elif btn == SystemMediaTransportControlsButton.NEXT:
            self._run_transport("next", fallback_media="next")
        elif btn == SystemMediaTransportControlsButton.PREVIOUS:
            self._run_transport("prev", fallback_media="prev")

    def _on_seek_requested(self, _sender: Any, args: Any) -> None:
        try:
            td = args.requested_playback_position
            target_sec = max(0.0, td.total_seconds())
            if self._last_dur > 0:
                target_sec = min(target_sec, self._last_dur)
        except Exception:
            return
        self._run_transport("seek", sec=target_sec)
