"""Live HTTP MP3 streamer for sending PC audio to YaJarvis speaker (via Radio plugin or any player).

Captures audio via `ffmpeg -f dshow` (e.g. `CABLE Output (VB-Audio Virtual Cable)`,
`Personal Mix (Elgato Virtual Audio)`, or any microphone/virtual mix) and serves a
read-only live `audio/mpeg` stream on `http://<LAN_IP>:8776/pc.mp3` ONLY while enabled.
"""

from __future__ import annotations

from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import queue
import re
import shutil
import socket
import subprocess
import threading
import time
from typing import Any, Optional


def detect_lan_ip() -> str:
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("192.168.1.1", 80))
            ip = s.getsockname()[0]
            if ip and not ip.startswith("127."):
                return ip
    except OSError:
        pass
    try:
        return socket.gethostbyname(socket.gethostname())
    except OSError:
        return "127.0.0.1"


def list_dshow_audio_devices() -> list[str]:
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        return []
    try:
        proc = subprocess.run(
            [ffmpeg, "-hide_banner", "-f", "dshow", "-list_devices", "true", "-i", "dummy"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=6,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        out = proc.stderr or proc.stdout or ""
    except Exception:
        return []
    devices: list[str] = []
    for line in out.splitlines():
        if "(audio)" not in line:
            continue
        m = re.search(r'"([^"]+)"', line)
        if m:
            name = m.group(1).strip()
            if name and name not in devices:
                devices.append(name)
    return devices


class PcAudioStreamer:
    """Streams captured PC audio over LAN HTTP as live MP3 (`GET /pc.mp3`)."""

    def __init__(self, port: int = 8776) -> None:
        self.port = int(port)
        self._lock = threading.Lock()
        self._running = False
        self._device = ""
        self._bitrate = "192k"
        self._error = ""
        self._started_at = 0.0
        self._bytes_sent = 0
        self._proc: Optional[subprocess.Popen] = None
        self._server: Optional[ThreadingHTTPServer] = None
        self._srv_thread: Optional[threading.Thread] = None
        self._pump_thread: Optional[threading.Thread] = None
        self._clients: list[queue.Queue[bytes]] = []
        self._recent: deque[bytes] = deque(maxlen=12)  # small burst buffer for fast start

    @property
    def stream_url(self) -> str:
        return f"http://{detect_lan_ip()}:{self.port}/pc.mp3"

    def status(self) -> dict[str, Any]:
        with self._lock:
            return {
                "running": self._running,
                "url": self.stream_url,
                "port": self.port,
                "device": self._device,
                "bitrate": self._bitrate,
                "clients": len(self._clients),
                "bytes_sent": self._bytes_sent,
                "uptime_s": int(time.monotonic() - self._started_at) if self._running else 0,
                "ffmpeg_ok": bool(shutil.which("ffmpeg")),
                "error": self._error,
            }

    def start(self, device: str, bitrate: str = "192k") -> dict[str, Any]:
        ffmpeg = shutil.which("ffmpeg")
        if not ffmpeg:
            self._error = "ffmpeg не найден в PATH"
            return {"ok": False, "error": self._error}
        device = (device or "").strip()
        if not device:
            devs = list_dshow_audio_devices()
            # Prefer virtual cable / personal mix automatically if present
            preferred = [d for d in devs if "cable" in d.lower() or "personal mix" in d.lower()]
            device = preferred[0] if preferred else (devs[0] if devs else "")
        if not device:
            self._error = "Не найдено ни одного аудиоустройства захвата"
            return {"ok": False, "error": self._error}

        self.stop()

        if bitrate not in ("128k", "192k", "256k", "320k"):
            bitrate = "192k"

        cmd = [
            ffmpeg,
            "-hide_banner",
            "-loglevel",
            "warning",
            "-fflags",
            "+nobuffer",
            "-f",
            "dshow",
            "-audio_buffer_size",
            "40",
            "-i",
            f"audio={device}",
            "-vn",
            "-ac",
            "2",
            "-ar",
            "44100",
            "-c:a",
            "libmp3lame",
            "-b:a",
            bitrate,
            "-flush_packets",
            "1",
            "-f",
            "mp3",
            "pipe:1",
        ]
        try:
            proc = subprocess.Popen(
                cmd,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                bufsize=0,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except Exception as exc:
            self._error = f"Не удалось запустить ffmpeg: {exc}"
            return {"ok": False, "error": self._error}

        streamer = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, _fmt, *_args) -> None:
                return

            def do_HEAD(self) -> None:
                if self.path.split("?")[0] != "/pc.mp3":
                    self.send_response(404)
                    self.end_headers()
                    return
                self.send_response(200)
                self.send_header("Content-Type", "audio/mpeg")
                self.send_header("Cache-Control", "no-store")
                self.send_header("Connection", "close")
                self.end_headers()

            def do_GET(self) -> None:
                path = self.path.split("?")[0]
                if path == "/health":
                    body = b'{"ok":true}'
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.end_headers()
                    self.wfile.write(body)
                    return
                if path != "/pc.mp3":
                    self.send_response(404)
                    self.end_headers()
                    return
                self.send_response(200)
                self.send_header("Content-Type", "audio/mpeg")
                self.send_header("Cache-Control", "no-store, no-cache")
                self.send_header("icy-name", "YaJarvis PC Audio")
                self.send_header("icy-br", bitrate.rstrip("k"))
                self.send_header("Connection", "close")
                self.end_headers()

                q: queue.Queue[bytes] = queue.Queue(maxsize=64)
                with streamer._lock:
                    burst = list(streamer._recent)
                    streamer._clients.append(q)
                try:
                    for chunk in burst:
                        self.wfile.write(chunk)
                    self.wfile.flush()
                    while streamer._running:
                        try:
                            chunk = q.get(timeout=0.5)
                        except queue.Empty:
                            continue
                        if not chunk:
                            break
                        self.wfile.write(chunk)
                        self.wfile.flush()
                except (BrokenPipeError, ConnectionResetError, OSError):
                    pass
                finally:
                    with streamer._lock:
                        if q in streamer._clients:
                            streamer._clients.remove(q)

        try:
            server = ThreadingHTTPServer(("0.0.0.0", self.port), Handler)
            server.daemon_threads = True
        except OSError as exc:
            proc.terminate()
            self._error = f"Порт {self.port} занят: {exc}"
            return {"ok": False, "error": self._error}

        with self._lock:
            self._proc = proc
            self._server = server
            self._running = True
            self._device = device
            self._bitrate = bitrate
            self._error = ""
            self._started_at = time.monotonic()
            self._bytes_sent = 0
            self._recent.clear()

        self._srv_thread = threading.Thread(target=server.serve_forever, name="pc-stream-http", daemon=True)
        self._srv_thread.start()
        self._pump_thread = threading.Thread(target=self._pump_stdout, args=(proc,), name="pc-stream-ffmpeg", daemon=True)
        self._pump_thread.start()
        return {"ok": True, "status": self.status()}

    def _pump_stdout(self, proc: subprocess.Popen) -> None:
        assert proc.stdout is not None
        try:
            while self._running:
                chunk = proc.stdout.read(4096)
                if not chunk:
                    if proc.poll() is not None:
                        err_txt = ""
                        try:
                            if proc.stderr:
                                err_txt = proc.stderr.read().decode("utf-8", errors="replace").strip()[-240:]
                        except Exception:
                            pass
                        if self._running:
                            self._error = err_txt or "Поток ffmpeg завершился"
                    break
                with self._lock:
                    self._bytes_sent += len(chunk)
                    self._recent.append(chunk)
                    clients = list(self._clients)
                for q in clients:
                    try:
                        q.put_nowait(chunk)
                    except queue.Full:
                        try:
                            q.get_nowait()
                        except queue.Empty:
                            pass
                        try:
                            q.put_nowait(chunk)
                        except queue.Full:
                            pass
        finally:
            self._running = False
            with self._lock:
                for q in list(self._clients):
                    try:
                        q.put_nowait(b"")
                    except queue.Full:
                        pass

    def stop(self) -> dict[str, Any]:
        with self._lock:
            self._running = False
            proc = self._proc
            server = self._server
            self._proc = None
            self._server = None
            clients = list(self._clients)
            self._clients.clear()
            self._recent.clear()
        for q in clients:
            try:
                q.put_nowait(b"")
            except queue.Full:
                pass
        if server is not None:
            try:
                server.shutdown()
                server.server_close()
            except Exception:
                pass
        if proc is not None:
            try:
                proc.terminate()
                proc.wait(timeout=2.0)
            except Exception:
                try:
                    proc.kill()
                except Exception:
                    pass
        return {"ok": True, "status": self.status()}
