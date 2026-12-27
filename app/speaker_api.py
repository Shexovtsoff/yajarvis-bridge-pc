"""HTTP API client for YaJarvis speaker panel (`:8080`).

Reuses the exact endpoints used by `YaJarvis/jarvisd/ui/src/state/player.js`:
  - `POST /api/login` (header `X-Jarvis: 1`)
  - `GET /api/music`, `POST /api/music`
  - `GET /api/music/search`, `GET /api/music/library`, `GET /api/music/playlist/<id>`
  - `GET /api/youtube/library`, `GET /api/youtube/playlist/<id>`, `POST /api/youtube/like`
  - `POST /api/speaker/volume`
"""

from __future__ import annotations

import threading
import time
from typing import Any, Optional
from urllib.parse import quote

import requests

from app.config import ConfigStore


class SpeakerHttpClient:
    """Thread-safe session wrapper for YaJarvis speaker HTTP panel API."""

    def __init__(self, config_store: ConfigStore) -> None:
        self.config = config_store
        self._lock = threading.Lock()
        self._session = requests.Session()
        self._logged_in = False
        self._last_base = ""
        self._last_error = ""
        self._last_login_attempt = 0.0
        self._auth_required = True

    def _base_url(self) -> str:
        c = self.config.get()["connection"]
        host = str(c.get("host") or "").strip()
        port = int(c.get("panel_port") or 8080)
        return f"http://{host}:{port}" if host else ""

    def status(self) -> dict[str, Any]:
        c = self.config.get()["connection"]
        return {
            "base_url": self._base_url(),
            "panel_port": int(c.get("panel_port") or 8080),
            "authenticated": self._logged_in,
            "has_password": bool(c.get("panel_password")),
            "error": self._last_error,
        }

    def logout(self) -> None:
        with self._lock:
            self._session.cookies.clear()
            self._logged_in = False
            self._last_error = ""
            self.config.update({"connection": {"panel_password": "", "clear_panel_password": True}})

    def login(self, password: Optional[str] = None, host: Optional[str] = None, panel_port: Optional[int] = None) -> dict[str, Any]:
        patch_conn: dict[str, Any] = {}
        if host and host.strip():
            patch_conn["host"] = host.strip()
        if panel_port is not None:
            patch_conn["panel_port"] = int(panel_port)
        if password is not None and password != "":
            patch_conn["panel_password"] = password
        if patch_conn:
            self.config.update({"connection": patch_conn})

        c = self.config.get()["connection"]
        base = self._base_url()
        pw = str(c.get("panel_password") or "")
        if not base:
            return {"ok": False, "error": "Не указан IP колонки"}

        with self._lock:
            self._last_login_attempt = time.monotonic()
            self._last_base = base
            try:
                r = self._session.post(
                    f"{base}/api/login",
                    headers={"X-Jarvis": "1", "Content-Type": "application/json"},
                    json={"password": pw},
                    timeout=6,
                )
            except requests.RequestException as exc:
                self._logged_in = False
                self._last_error = f"Колонка {base} недоступна: {exc}"
                return {"ok": False, "error": self._last_error}

            if r.status_code == 200:
                self._logged_in = True
                self._last_error = ""
                return {"ok": True, "status": self.status()}
            if r.status_code == 401:
                self._logged_in = False
                self._last_error = "Неверный пароль веб-панели колонки"
                return {"ok": False, "error": self._last_error, "auth_error": True}
            self._logged_in = False
            self._last_error = f"Ошибка входа (HTTP {r.status_code})"
            return {"ok": False, "error": self._last_error}

    def _request(
        self,
        method: str,
        path: str,
        *,
        params: Optional[dict[str, Any]] = None,
        json_body: Optional[dict[str, Any]] = None,
        timeout: float = 8.0,
        retry_auth: bool = True,
    ) -> dict[str, Any]:
        base = self._base_url()
        if not base:
            return {"ok": False, "error": "Не указан IP колонки", "auth_required": True}

        if base != self._last_base:
            with self._lock:
                self._session.cookies.clear()
                self._logged_in = False
                self._last_base = base

        # Auto-login once if we have a saved password (or probe once without auth)
        if not self._logged_in and retry_auth:
            pw = str(self.config.get()["connection"].get("panel_password") or "")
            if pw and (time.monotonic() - self._last_login_attempt) > 2.0:
                res = self.login()
                if not res.get("ok") and res.get("auth_error"):
                    return {"ok": False, "error": res["error"], "auth_required": True}

        headers = {"X-Jarvis": "1"}
        if json_body is not None:
            headers["Content-Type"] = "application/json"

        with self._lock:
            try:
                r = self._session.request(
                    method,
                    f"{base}{path}",
                    headers=headers,
                    params=params,
                    json=json_body,
                    timeout=timeout,
                )
            except requests.RequestException as exc:
                self._last_error = f"Нет связи с {base}: {exc}"
                return {"ok": False, "error": self._last_error}

        if r.status_code == 401:
            with self._lock:
                self._logged_in = False
            if retry_auth and self.config.get()["connection"].get("panel_password"):
                res = self.login()
                if res.get("ok"):
                    return self._request(method, path, params=params, json_body=json_body, timeout=timeout, retry_auth=False)
            self._last_error = "Требуется вход в панель колонки (:8080)"
            return {"ok": False, "error": self._last_error, "auth_required": True}

        if r.status_code >= 400:
            detail = ""
            try:
                payload = r.json()
                detail = str(payload.get("error") or payload.get("message") or "")
            except ValueError:
                detail = r.text.strip()[:200]
            self._last_error = detail or f"HTTP {r.status_code}"
            return {"ok": False, "error": self._last_error, "status_code": r.status_code}

        with self._lock:
            self._logged_in = True
            self._last_error = ""
        try:
            data = r.json()
        except ValueError:
            return {"ok": True, "data": {}}
        return {"ok": True, "data": data}

    # ------------------------------------------------------------------ player endpoints
    def get_music(self) -> dict[str, Any]:
        return self._request("GET", "/api/music", timeout=5.0)

    def music_action(self, body: dict[str, Any]) -> dict[str, Any]:
        return self._request("POST", "/api/music", json_body=body, timeout=12.0)

    def search(self, q: str, source: str = "", item_type: str = "", sort: str = "relevance") -> dict[str, Any]:
        params: dict[str, Any] = {"q": q.strip(), "sort": sort}
        if source:
            params["source"] = source
        if item_type:
            params["type"] = item_type
        return self._request("GET", "/api/music/search", params=params, timeout=12.0)

    def library(self, source: str = "", refresh: bool = False) -> dict[str, Any]:
        if not source or source == "youtube":
            params: dict[str, Any] = {"offset": "0", "limit": "50"}
            if refresh:
                params["refresh"] = "1"
            return self._request("GET", "/api/youtube/library", params=params, timeout=12.0)
        params = {"source": source}
        if refresh:
            params["refresh"] = "1"
        return self._request("GET", "/api/music/library", params=params, timeout=12.0)

    def playlist_items(self, playlist_id: str, source: str = "", refresh: bool = False) -> dict[str, Any]:
        clean = str(playlist_id or "").strip()
        if not source or source == "youtube":
            if clean.startswith("VL") and len(clean) > 4:
                clean = clean[2:]
            params: dict[str, Any] = {"offset": "0", "limit": "100"}
            if refresh:
                params["refresh"] = "1"
            return self._request("GET", f"/api/youtube/playlist/{quote(clean, safe='')}", params=params, timeout=12.0)
        params = {"source": source}
        if refresh:
            params["refresh"] = "1"
        return self._request("GET", f"/api/music/playlist/{quote(clean, safe='')}", params=params, timeout=12.0)

    def set_like(self, source: str, track_id: str, liked: bool, title: str = "", author: str = "") -> dict[str, Any]:
        if not source or source == "youtube":
            return self._request(
                "POST",
                "/api/youtube/like",
                json_body={"id": track_id, "liked": bool(liked), "title": title, "author": author},
                timeout=10.0,
            )
        return self.music_action(
            {
                "action": "like" if liked else "unlike",
                "source": source,
                "id": track_id,
                "title": title,
                "author": author,
            }
        )

    def get_speaker_volume(self) -> dict[str, Any]:
        res = self._request("GET", "/api/journal", timeout=5.0)
        if not res.get("ok"):
            return res
        d = res.get("data") or {}
        vol = d.get("volume", -1)
        pct = d.get("volume_pct", -1)
        if (pct is None or pct < 0) and isinstance(vol, (int, float)) and vol >= 0:
            pct = int(round(vol * 10))
        return {"ok": True, "volume": vol, "percent": int(pct) if pct is not None and pct >= 0 else None}

    def set_speaker_volume(self, percent: int) -> dict[str, Any]:
        # YaJarvis core steps volume in 10% increments (0, 10, ..., 100)
        snapped = int(round(max(0, min(100, int(percent))) / 10.0) * 10)
        return self._request("POST", "/api/speaker/volume", json_body={"percent": snapped}, timeout=6.0)
