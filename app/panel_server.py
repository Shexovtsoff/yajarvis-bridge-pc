"""Local FastAPI control panel server for YaJarvis Bridge PC."""

from __future__ import annotations

import asyncio
from pathlib import Path
import threading
from typing import Any, Callable, Optional

from fastapi import FastAPI, Query, WebSocket, WebSocketDisconnect
from fastapi.responses import FileResponse, HTMLResponse, JSONResponse
import uvicorn

from app import autostart
from app.bridge_engine import BridgeEngine
from app.config import APP_ROOT, WEB_DIR
from app.pc_stream import PcAudioStreamer, detect_lan_ip, list_dshow_audio_devices
from app.speaker_api import SpeakerHttpClient

LEGACY_CLIENT_CONFIG = Path(r"C:\Users\Admin\Desktop\yajarvis-bridge\client\node_config.json")


def create_panel_app(
    engine: BridgeEngine,
    on_ui_action: Callable[[str], None],
    bound_host: str = "127.0.0.1",
    bound_port: int = 8775,
    speaker_api: Optional[SpeakerHttpClient] = None,
    on_media_change: Optional[Callable[[], None]] = None,
) -> FastAPI:
    app = FastAPI(title="YaJarvis Bridge PC Panel")
    index_path = WEB_DIR / "index.html"
    speaker_api = speaker_api or SpeakerHttpClient(engine.config)
    pc_streamer = PcAudioStreamer(port=8776)
    app.state.pc_streamer = pc_streamer

    def _notify_media() -> None:
        if on_media_change is not None:
            try:
                on_media_change()
            except Exception:
                pass

    @app.get("/icon.png")
    async def icon_png() -> FileResponse:
        return FileResponse(APP_ROOT / "assets" / "icon.png", media_type="image/png")

    @app.get("/favicon.ico")
    async def favicon_ico() -> FileResponse:
        return FileResponse(APP_ROOT / "assets" / "icon.ico", media_type="image/x-icon")

    @app.get("/", response_class=HTMLResponse)
    async def index() -> HTMLResponse:
        if not index_path.is_file():
            return HTMLResponse("<h1>web/index.html not found</h1>", status_code=500)
        return HTMLResponse(index_path.read_text(encoding="utf-8"), headers={"Cache-Control": "no-store"})

    @app.get("/api/state")
    async def api_state() -> JSONResponse:
        return JSONResponse(engine.snapshot(), headers={"Cache-Control": "no-store"})

    @app.get("/api/server-info")
    async def api_server_info() -> JSONResponse:
        ui = engine.config.get().get("ui", {})
        cfg_host = str(ui.get("panel_host") or "127.0.0.1").strip() or "127.0.0.1"
        cfg_port = int(ui.get("panel_port", 8775))
        lan_ip = detect_lan_ip()
        local_host = "127.0.0.1" if bound_host in ("0.0.0.0", "::", "") else bound_host
        st = pc_streamer.status()
        return JSONResponse(
            {
                "ok": True,
                "bound_host": bound_host,
                "bound_port": bound_port,
                "url": f"http://{local_host}:{bound_port}",
                "lan_ip": lan_ip,
                "lan_url": f"http://{lan_ip}:{bound_port}" if bound_host in ("0.0.0.0", "::", lan_ip) else "",
                "configured_host": cfg_host,
                "configured_port": cfg_port,
                "restart_needed": (cfg_host != bound_host) or (cfg_port != bound_port),
                "stream_port": st.get("port", 8776),
                "stream_url": st.get("url", f"http://{lan_ip}:8776/pc.mp3"),
            },
            headers={"Cache-Control": "no-store"},
        )

    @app.get("/api/devices")
    async def api_devices() -> JSONResponse:
        return JSONResponse(engine.list_devices(), headers={"Cache-Control": "no-store"})

    @app.get("/api/logs")
    async def api_logs() -> JSONResponse:
        return JSONResponse({"logs": engine.get_logs()}, headers={"Cache-Control": "no-store"})

    @app.post("/api/config")
    async def api_config(patch: dict[str, Any]) -> JSONResponse:
        snap = engine.apply_config_patch(patch)
        if "hotkeys" in patch:
            on_ui_action("reload_hotkeys")
        if "ui" in patch:
            on_ui_action("apply_ui")
        return JSONResponse({"ok": True, "snapshot": snap})

    @app.post("/api/import-legacy")
    async def api_import_legacy() -> JSONResponse:
        ok = engine.config.import_legacy_client_config(LEGACY_CLIENT_CONFIG)
        if ok:
            engine.log("Импортирован профиль из yajarvis-bridge/client/node_config.json")
            engine.connect()
            return JSONResponse({"ok": True, "snapshot": engine.snapshot()})
        return JSONResponse({"ok": False, "error": "Файл node_config.json не найден или пуст"}, status_code=404)

    @app.post("/api/health")
    async def api_health(body: dict[str, Any] = {}) -> JSONResponse:
        res = await asyncio.to_thread(engine.check_health, body.get("host"), body.get("port"))
        return JSONResponse(res)

    @app.post("/api/action/{name}")
    async def api_action(name: str, body: Optional[dict[str, Any]] = None) -> JSONResponse:
        payload = body or {}
        if name == "connect":
            engine.connect()
        elif name == "disconnect":
            engine.disconnect()
        elif name == "trigger":
            engine.trigger_jarvis(source="button")
        elif name == "cancel":
            engine.cancel_dialog()
        elif name == "manual_mic":
            engine.toggle_manual_mic(payload.get("enabled"))
        elif name == "toggle_mic_mute":
            engine.toggle_mic_mute(payload.get("muted"))
        elif name == "media":
            engine.media(str(payload.get("action") or "play_pause"))
            _notify_media()
        elif name == "volume_delta":
            engine.adjust_volume(int(payload.get("delta") or 0))
        elif name == "toggle_mute":
            engine.toggle_mute()
        elif name == "toggle_wakeword":
            engine.toggle_wakeword()
        elif name == "get_outputs":
            engine.refresh_outputs()
        elif name == "set_output":
            engine.set_output(payload)
        elif name == "toggle_widget":
            on_ui_action("toggle_widget")
        elif name == "show_widget":
            on_ui_action("show_widget")
        elif name == "quit":
            on_ui_action("quit")
        else:
            return JSONResponse({"ok": False, "error": f"Unknown action: {name}"}, status_code=400)
        return JSONResponse({"ok": True, "snapshot": engine.snapshot()})

    # ------------------------------------------------------------------ YaJarvis HTTP Player API proxy
    @app.get("/api/player/status")
    async def player_status() -> JSONResponse:
        return JSONResponse(speaker_api.status(), headers={"Cache-Control": "no-store"})

    @app.post("/api/player/login")
    async def player_login(body: dict[str, Any] = {}) -> JSONResponse:
        res = await asyncio.to_thread(
            speaker_api.login,
            body.get("password"),
            body.get("host"),
            body.get("panel_port"),
        )
        return JSONResponse(res, status_code=200 if res.get("ok") else 401 if res.get("auth_error") else 502)

    @app.post("/api/player/logout")
    async def player_logout() -> JSONResponse:
        speaker_api.logout()
        return JSONResponse({"ok": True, "status": speaker_api.status()})

    @app.get("/api/player/state")
    async def player_state() -> JSONResponse:
        res = await asyncio.to_thread(speaker_api.get_music)
        res["http_status"] = speaker_api.status()
        return JSONResponse(res, headers={"Cache-Control": "no-store"})

    @app.post("/api/player/action")
    async def player_action(body: dict[str, Any]) -> JSONResponse:
        res = await asyncio.to_thread(speaker_api.music_action, body)
        if res.get("ok"):
            _notify_media()
        return JSONResponse(res)

    @app.post("/api/player/like")
    async def player_like(body: dict[str, Any]) -> JSONResponse:
        res = await asyncio.to_thread(
            speaker_api.set_like,
            str(body.get("source") or ""),
            str(body.get("id") or ""),
            bool(body.get("liked", True)),
            str(body.get("title") or ""),
            str(body.get("author") or ""),
        )
        return JSONResponse(res)

    @app.get("/api/player/search")
    async def player_search(
        q: str = Query(default=""),
        source: str = Query(default=""),
        type: str = Query(default=""),
        sort: str = Query(default="relevance"),
    ) -> JSONResponse:
        if not q.strip():
            return JSONResponse({"ok": True, "data": {"items": []}})
        res = await asyncio.to_thread(speaker_api.search, q, source, type, sort)
        return JSONResponse(res)

    @app.get("/api/player/library")
    async def player_library(
        source: str = Query(default=""),
        refresh: bool = Query(default=False),
    ) -> JSONResponse:
        res = await asyncio.to_thread(speaker_api.library, source, refresh)
        return JSONResponse(res)

    @app.get("/api/player/playlist/{playlist_id}")
    async def player_playlist(
        playlist_id: str,
        source: str = Query(default=""),
        refresh: bool = Query(default=False),
    ) -> JSONResponse:
        res = await asyncio.to_thread(speaker_api.playlist_items, playlist_id, source, refresh)
        return JSONResponse(res)

    @app.get("/api/player/volume")
    async def player_volume_get() -> JSONResponse:
        res = await asyncio.to_thread(speaker_api.get_speaker_volume)
        return JSONResponse(res, headers={"Cache-Control": "no-store"})

    @app.post("/api/player/volume")
    async def player_volume(body: dict[str, Any]) -> JSONResponse:
        res = await asyncio.to_thread(speaker_api.set_speaker_volume, int(body.get("percent", 50)))
        return JSONResponse(res)

    # ------------------------------------------------------------------ PC -> Speaker HTTP MP3 stream
    @app.get("/api/pc-stream/status")
    async def pc_stream_status() -> JSONResponse:
        return JSONResponse(pc_streamer.status(), headers={"Cache-Control": "no-store"})

    @app.get("/api/pc-stream/devices")
    async def pc_stream_devices() -> JSONResponse:
        devs = await asyncio.to_thread(list_dshow_audio_devices)
        return JSONResponse({"devices": devs}, headers={"Cache-Control": "no-store"})

    @app.post("/api/pc-stream/start")
    async def pc_stream_start(body: dict[str, Any] = {}) -> JSONResponse:
        res = await asyncio.to_thread(
            pc_streamer.start,
            str(body.get("device") or ""),
            str(body.get("bitrate") or "192k"),
        )
        if res.get("ok"):
            engine.log(f"HTTP-поток ПК запущен: {res['status']['url']} ({res['status']['device']})")
        return JSONResponse(res)

    @app.post("/api/pc-stream/stop")
    async def pc_stream_stop() -> JSONResponse:
        res = await asyncio.to_thread(pc_streamer.stop)
        engine.log("HTTP-поток ПК остановлен")
        return JSONResponse(res)

    @app.get("/api/autostart")
    async def api_autostart_get() -> JSONResponse:
        return JSONResponse({"ok": True, "enabled": autostart.is_enabled()}, headers={"Cache-Control": "no-store"})

    @app.post("/api/autostart")
    async def api_autostart_set(body: dict[str, Any] = {}) -> JSONResponse:
        res = autostart.set_enabled(bool(body.get("enabled", False)))
        if res.get("ok"):
            engine.log(f"Автозапуск с Windows {'включён' if res['enabled'] else 'выключен'}")
        return JSONResponse(res)

    @app.websocket("/ws/ui")
    async def ws_ui(ws: WebSocket) -> None:
        await ws.accept()
        try:
            while True:
                await ws.send_json({"type": "tick", "snapshot": engine.snapshot(), "logs": engine.get_logs()[:40]})
                await asyncio.sleep(0.1)
        except (WebSocketDisconnect, Exception):
            pass

    return app


class PanelServer:
    def __init__(
        self,
        engine: BridgeEngine,
        on_ui_action: Callable[[str], None],
        host: str = "127.0.0.1",
        port: int = 8775,
        speaker_api: Optional[SpeakerHttpClient] = None,
        on_media_change: Optional[Callable[[], None]] = None,
    ) -> None:
        self.engine = engine
        self.host = host
        self.port = port
        self._app = create_panel_app(
            engine,
            on_ui_action,
            bound_host=host,
            bound_port=port,
            speaker_api=speaker_api,
            on_media_change=on_media_change,
        )
        self._server: Optional[uvicorn.Server] = None
        self._thread: Optional[threading.Thread] = None

    @property
    def url(self) -> str:
        open_host = "127.0.0.1" if self.host in ("0.0.0.0", "::", "") else self.host
        return f"http://{open_host}:{self.port}"

    def start(self) -> None:
        cfg = uvicorn.Config(
            self._app,
            host=self.host,
            port=self.port,
            log_level="warning",
            log_config=None,
            access_log=False,
        )
        self._server = uvicorn.Server(cfg)
        self._thread = threading.Thread(target=self._server.run, name="panel-http", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        try:
            self._app.state.pc_streamer.stop()
        except Exception:
            pass
        if self._server is not None:
            self._server.should_exit = True
        if self._thread is not None:
            self._thread.join(timeout=2.0)
