"""Core runtime service uniting Audio Bridge WS, Silero VAD, WakeWord, and Audio I/O."""

from __future__ import annotations

import asyncio
from collections import deque
import json
import queue
import threading
import time
from typing import Any, Callable, Optional

import numpy as np
import requests
import websockets

from app.aec import EchoCanceller
from app.audio_engine import AudioOutputMixer, MIC_CHANNELS, MIC_RATE, MicCapture, list_audio_devices
from app.config import ConfigStore, MODELS_DIR
from app.protocol import (
    KIND_CUE,
    KIND_MIC,
    KIND_MUSIC,
    KIND_VOICE,
    ROUTE_NAME_TO_FLAG,
    pack_frame,
    unpack_frame,
)
from app.vad import SpeechGatedWakePipeline, load_vad
from app.wakeword import load_wake_detector


def _ws_error_status(exc: Exception) -> Optional[int]:
    resp = getattr(exc, "response", None)
    if resp is not None:
        return getattr(resp, "status_code", None)
    return getattr(exc, "status_code", None)


class BridgeEngine:
    """Background daemon managing WebSocket bridge, mic pipeline, playback, and state."""

    def __init__(self, config_store: ConfigStore) -> None:
        self.config = config_store
        cfg = self.config.get()

        self._listeners: list[Callable[[dict[str, Any]], None]] = []
        self._listeners_lock = threading.Lock()
        self._logs: deque[dict[str, Any]] = deque(maxlen=200)
        self._log_lock = threading.Lock()

        # Public status snapshot
        self._state_lock = threading.Lock()
        self.connected = False
        self.conn_status = "disconnected"  # disconnected | connecting | ok | error
        self.conn_message = "Отключено"
        self.node_id = ""
        self.node_name = cfg["connection"].get("node_name", "")
        self.dialog_state = ""  # "" | listening | thinking | speaking
        self.music_playing = False
        self.rx_stream_label = ""
        self.rx_format = ""
        self.outputs: dict[str, Any] = {"active": "station", "active_label": "Колонка", "outputs": []}
        self.sent_frames = 0
        self.recv_frames = 0
        self.mic_level = 0.0
        self.vad_prob = 0.0
        self.wake_prob = 0.0
        self.speech_active = False
        self.gate_open = False
        self.last_wake_event = ""
        self.wake_engine_name = cfg["wakeword"]["engine"]
        self.vad_engine_name = cfg["vad"]["engine"]
        self.mic_streaming = False  # True while dialog is active or manual mic is on
        self.manual_mic = False
        self.error_text = ""

        # NTP-style clock sync (local_us - core_us)
        self._clock_synced = False
        self._clock_offset_us = 0.0
        self._clock_rtt_ms = 0.0
        self._node_delay_ms = 0.0
        self._sync_buffer_ms = 260
        self._probe_seq = 0
        self._probe_pending: dict[int, float] = {}

        # Audio I/O + WebRTC echo/noise cancellation
        audio_cfg = cfg["audio"]
        self._mic_muted = bool(audio_cfg.get("mic_muted", False))
        self._mic_gain = max(0.1, min(4.0, float(audio_cfg.get("mic_gain", 1.0))))
        self.aec = EchoCanceller(
            aec_enabled=bool(audio_cfg.get("aec_enabled", True)),
            ns_enabled=bool(audio_cfg.get("ns_enabled", True)),
            agc_enabled=bool(audio_cfg.get("agc_enabled", True)),
            stream_delay_ms=int(audio_cfg.get("aec_delay_ms", 50)),
        )
        self.mixer = AudioOutputMixer(
            device=audio_cfg.get("output_device"),
            volume=audio_cfg.get("volume", 85),
            muted=audio_cfg.get("muted", False),
            duck_level=audio_cfg.get("duck_level", 0.22),
            on_render=self.aec.feed_reference_48k_stereo,
        )
        self._mic_raw_q: queue.Queue[np.ndarray] = queue.Queue(maxsize=80)
        # Keep MicCapture gain at 1.0 so AEC sees unclipped raw PCM; gain is applied after AEC.
        self.mic = MicCapture(
            on_chunk=self._on_mic_chunk,
            device=audio_cfg.get("input_device"),
            gain=1.0,
        )

        # VAD + WakeWord pipeline (initialized on dedicated worker thread)
        self._pipeline_lock = threading.Lock()
        self._pipeline: Optional[SpeechGatedWakePipeline] = None
        self._pipeline_reload = threading.Event()
        self._stop_event = threading.Event()

        # Asyncio loop for WebSocket transport
        self._loop: Optional[asyncio.AbstractEventLoop] = None
        self._cmd_q: Optional[asyncio.Queue[dict[str, Any]]] = None
        self._tx_pcm_q: Optional[asyncio.Queue[bytes]] = None
        self._reconnect_evt: Optional[asyncio.Event] = None
        self._want_connect = bool(cfg["connection"].get("auto_connect", True)) and bool(
            cfg["connection"].get("token", "").strip()
        )
        self._mic_seq = 0
        self._dialog_started_at = 0.0

        self._ws_thread = threading.Thread(target=self._run_ws_thread, name="bridge-ws", daemon=True)
        self._dsp_thread = threading.Thread(target=self._run_dsp_thread, name="bridge-dsp", daemon=True)

    # ------------------------------------------------------------------ lifecycle
    def start(self) -> None:
        self._stop_event.clear()
        self.mic.start()
        if self.mic.error:
            self.log(f"Ошибка микрофона: {self.mic.error}", "err")
        self._dsp_thread.start()
        self._ws_thread.start()
        if self.aec.available:
            flags = [k for k, on in (("AEC", self.aec.active), ("NS", self.aec.ns_active), ("AGC", self.aec.agc_active)) if on]
            if flags:
                self.log(f"Обработка микрофона: {', '.join(flags)} (задержка {self.aec.stream_delay_ms} мс)")
            else:
                self.log("Обработка микрофона (AEC/NS/AGC): отключена в настройках")
        else:
            self.log(f"AEC/NS недоступен (установите aec-audio-processing): {self.aec.load_error}", "warn")
        self.log("YaJarvis Bridge PC запущен")

    def stop(self) -> None:
        self._stop_event.set()
        if self._loop and self._reconnect_evt:
            self._loop.call_soon_threadsafe(self._reconnect_evt.set)
        self.mic.stop()
        self._ws_thread.join(timeout=2.0)
        self._dsp_thread.join(timeout=2.0)
        self.mixer.close()

    # ------------------------------------------------------------------ events & logs
    def subscribe(self, cb: Callable[[dict[str, Any]], None]) -> None:
        with self._listeners_lock:
            self._listeners.append(cb)

    def unsubscribe(self, cb: Callable[[dict[str, Any]], None]) -> None:
        with self._listeners_lock:
            if cb in self._listeners:
                self._listeners.remove(cb)

    def _emit(self, event: dict[str, Any]) -> None:
        with self._listeners_lock:
            cbs = list(self._listeners)
        for cb in cbs:
            try:
                cb(event)
            except Exception:
                pass

    def log(self, message: str, level: str = "info") -> None:
        entry = {"ts": time.strftime("%H:%M:%S"), "level": level, "message": message}
        with self._log_lock:
            self._logs.appendleft(entry)
        self._emit({"type": "log", "entry": entry})

    def get_logs(self) -> list[dict[str, Any]]:
        with self._log_lock:
            return list(self._logs)

    def snapshot(self) -> dict[str, Any]:
        cfg = self.config.public_view()
        wake_thr = 0.5
        with self._pipeline_lock:
            if self._pipeline is not None:
                thrs = getattr(self._pipeline.wake, "thresholds", None)
                if thrs:
                    eff = self._effective_sensitivity(self.config.get())
                    wake_thr = max(float(thrs[eff - 1]), float(cfg["wakeword"].get("min_prob", 0.0)))
        with self._state_lock:
            return {
                "connected": self.connected,
                "conn_status": self.conn_status,
                "conn_message": self.conn_message,
                "node_id": self.node_id,
                "node_name": self.node_name or cfg["connection"].get("node_name") or "",
                "dialog_state": self.dialog_state,
                "music_playing": self.music_playing,
                "music_receiving": self.mixer.music_receiving,
                "rx_stream_label": self.rx_stream_label,
                "rx_format": self.rx_format,
                "rx_level": round(self.mixer.rx_level, 3),
                "mic_level": round(self.mic_level, 3),
                "mic_streaming": self.mic_streaming,
                "manual_mic": self.manual_mic,
                "mic_muted": bool(cfg["audio"].get("mic_muted", False)),
                "aec_available": self.aec.available,
                "aec_active": self.aec.active,
                "ns_active": self.aec.ns_active,
                "agc_active": self.aec.agc_active,
                "vad_prob": round(self.vad_prob, 3),
                "wake_prob": round(self.wake_prob, 3),
                "wake_threshold": round(wake_thr, 3),
                "speech_active": self.speech_active,
                "gate_open": self.gate_open,
                "vad_engine": self.vad_engine_name,
                "wake_engine": self.wake_engine_name,
                "last_wake_event": self.last_wake_event,
                "sent_frames": self.sent_frames,
                "recv_frames": self.recv_frames,
                "clock_synced": self._clock_synced,
                "clock_rtt_ms": round(self._clock_rtt_ms, 1),
                "error_text": self.error_text,
                "outputs": self.outputs,
                "config": cfg,
            }

    def list_devices(self) -> dict[str, Any]:
        return list_audio_devices()

    # ------------------------------------------------------------------ config updates
    def apply_config_patch(self, patch: dict[str, Any]) -> dict[str, Any]:
        old = self.config.get()
        new = self.config.update(patch)

        # Update audio output
        self.mixer.set_device(new["audio"].get("output_device"))
        self.mixer.set_volume(
            new["audio"].get("volume", 85),
            muted=new["audio"].get("muted", False),
            duck_level=new["audio"].get("duck_level", 0.22),
        )

        # Update mic & AEC/NS/AGC
        audio_new = new["audio"]
        self._mic_muted = bool(audio_new.get("mic_muted", False))
        self._mic_gain = max(0.1, min(4.0, float(audio_new.get("mic_gain", 1.0))))
        self.aec.configure(
            aec_enabled=bool(audio_new.get("aec_enabled", True)),
            ns_enabled=bool(audio_new.get("ns_enabled", True)),
            agc_enabled=bool(audio_new.get("agc_enabled", True)),
            stream_delay_ms=int(audio_new.get("aec_delay_ms", 50)),
        )
        if audio_new.get("input_device") != old["audio"].get("input_device"):
            self.mic.set_device(audio_new.get("input_device"))
            if self.mic.error:
                self.log(f"Ошибка микрофона: {self.mic.error}", "err")

        # Update VAD / WakeWord
        need_reload = (
            new["wakeword"]["engine"] != old["wakeword"]["engine"]
            or new["vad"]["engine"] != old["vad"]["engine"]
        )
        if need_reload:
            self._pipeline_reload.set()
        else:
            with self._pipeline_lock:
                if self._pipeline is not None:
                    self._pipeline.update_params(
                        vad_enabled=new["vad"]["enabled"],
                        hangover_ms=new["vad"]["hangover_ms"],
                        pre_roll_ms=new["vad"]["pre_roll_ms"],
                        vad_threshold=new["vad"]["threshold"],
                        rms_threshold=new["vad"]["rms_threshold"],
                    )
                    self._pipeline.wake.set_tuning(
                        sensitivity=self._effective_sensitivity(new),
                        min_prob=new["wakeword"]["min_prob"],
                        noise_reduction=new["wakeword"].get("noise_reduction", False),
                    )

        # Update route on active connection
        if new["connection"]["reply_target"] != old["connection"]["reply_target"]:
            self._send_json(
                {
                    "type": "config",
                    "reply_target": new["connection"]["reply_target"],
                    "mic_mode": "jarvis",
                }
            )

        # Reconnect if connection params changed
        conn_changed = any(
            new["connection"].get(k) != old["connection"].get(k)
            for k in ("host", "port", "ws_path", "token")
        )
        if conn_changed and new["connection"].get("token"):
            self.connect()

        snap = self.snapshot()
        self._emit({"type": "state", "snapshot": snap})
        return snap

    def _effective_sensitivity(self, cfg: dict[str, Any]) -> int:
        base = int(cfg["wakeword"].get("sensitivity", 5))
        if self.mixer.music_receiving or self.music_playing:
            base += int(cfg["wakeword"].get("music_sensitivity_offset", -2))
        return max(1, min(10, base))

    # ------------------------------------------------------------------ user actions
    def connect(self) -> None:
        token = str(self.config.get()["connection"].get("token") or "").strip()
        if not token:
            self._set_conn("error", "Укажите токен узла в настройках")
            return
        self._want_connect = True
        if self._loop and self._reconnect_evt:
            self._loop.call_soon_threadsafe(self._reconnect_evt.set)

    def disconnect(self) -> None:
        self._want_connect = False
        self.manual_mic = False
        if self._loop and self._reconnect_evt:
            self._loop.call_soon_threadsafe(self._reconnect_evt.set)

    def trigger_jarvis(self, source: str = "button") -> None:
        cfg = self.config.get()
        if not self.connected:
            self.error_text = "Сначала подключитесь к колонке"
            self.log("Активация невозможна: нет подключения", "warn")
            self._emit({"type": "error", "message": self.error_text})
            return
        if self.dialog_state in ("listening", "thinking", "speaking") and source != "wakeword":
            self.cancel_dialog()
            return
        if cfg["audio"].get("local_chime", True):
            self.mixer.play_chime("wake")
        route = cfg["connection"].get("reply_target", "self")
        with self._state_lock:
            self.dialog_state = "listening"
            self.mic_streaming = True
            self._dialog_started_at = time.monotonic()
            self.error_text = ""
            if source == "wakeword":
                self.last_wake_event = time.strftime("%H:%M:%S")
        self.mixer.set_ducking(True)
        self._send_json({"type": "trigger", "reply_target": route})
        label = {"wakeword": "WakeWord «Джарвис»", "hotkey": "Горячая клавиша", "button": "Кнопка UI"}.get(source, source)
        self.log(f"Активация Джарвиса ({label} → {route})")
        self._emit({"type": "dialog", "dialog_state": "listening", "source": source})

    def cancel_dialog(self) -> None:
        self._send_json({"type": "cancel"})
        if self.config.get()["audio"].get("local_chime", True):
            self.mixer.play_chime("cancel")
        with self._state_lock:
            self.dialog_state = ""
            self.mic_streaming = self.manual_mic
        self.mixer.set_ducking(False)
        with self._pipeline_lock:
            if self._pipeline is not None:
                self._pipeline.reset_after_dialog()
        self.log("Диалог остановлен")
        self._emit({"type": "dialog", "dialog_state": ""})

    def toggle_manual_mic(self, state: Optional[bool] = None) -> bool:
        target = (not self.manual_mic) if state is None else bool(state)
        self.manual_mic = target
        with self._state_lock:
            self.mic_streaming = target or (self.dialog_state in ("listening", "thinking", "speaking"))
        self.log(f"Прямой микрофон {'включён' if target else 'выключен'}")
        return target

    def media(self, action: str) -> None:
        if action not in ("play_pause", "next", "prev"):
            return
        if not self.connected:
            self.log(f"Музыка ({action}): нет подключения", "warn")
            return
        self._send_json({"type": "media", "action": action})
        labels = {"play_pause": "Play / Pause", "next": "Следующий трек", "prev": "Предыдущий трек"}
        self.log(f"Музыка: {labels[action]}")

    def adjust_volume(self, delta: int) -> int:
        cfg = self.config.get()
        cur = int(cfg["audio"].get("volume", 85))
        nxt = max(0, min(150, cur + delta))
        muted = False if (delta > 0 and nxt > 0) else cfg["audio"].get("muted", False)
        self.apply_config_patch({"audio": {"volume": nxt, "muted": muted}})
        return nxt

    def toggle_mute(self) -> bool:
        muted = not bool(self.config.get()["audio"].get("muted", False))
        self.apply_config_patch({"audio": {"muted": muted}})
        return muted

    def toggle_mic_mute(self, state: Optional[bool] = None) -> bool:
        cur = bool(self.config.get()["audio"].get("mic_muted", False))
        target = (not cur) if state is None else bool(state)
        self.apply_config_patch({"audio": {"mic_muted": target}})
        if target:
            self.manual_mic = False
            with self._state_lock:
                self.mic_streaming = False
                self.mic_level = 0.0
                self.vad_prob = 0.0
                self.wake_prob = 0.0
                self.speech_active = False
                self.gate_open = False
            with self._pipeline_lock:
                if self._pipeline is not None:
                    self._pipeline.reset_after_dialog()
            self.log("Микрофон полностью выключен (VAD и WakeWord остановлены)")
        else:
            self.log("Микрофон включён (VAD и WakeWord активны)")
        return target

    def toggle_wakeword(self) -> bool:
        enabled = not bool(self.config.get()["wakeword"].get("enabled", True))
        self.apply_config_patch({"wakeword": {"enabled": enabled}})
        self.log(f"WakeWord «Джарвис» {'включён' if enabled else 'выключен'}")
        return enabled

    def set_output(self, payload: dict[str, Any]) -> None:
        if not self.connected:
            return
        self._send_json({"type": "set_output", **payload})

    def refresh_outputs(self) -> None:
        if not self.connected:
            return
        self._send_json({"type": "get_outputs"})

    def check_health(self, host: Optional[str] = None, port: Optional[int] = None) -> dict[str, Any]:
        cfg = self.config.get()["connection"]
        h = (host or cfg.get("host") or "").strip()
        p = int(port or cfg.get("port") or 8095)
        if not h:
            return {"ok": False, "error": "Укажите IP или адрес колонки"}
        for path in ("/health", "/healthz"):
            try:
                r = requests.get(f"http://{h}:{p}{path}", timeout=3)
                if r.status_code == 200:
                    return {"ok": True, "endpoint": path, "health": r.json()}
            except requests.RequestException as exc:
                if path == "/healthz":
                    return {"ok": False, "error": f"Нет связи с {h}:{p}: {exc}"}
        return {"ok": False, "error": f"Нет ответа от {h}:{p}"}

    # ------------------------------------------------------------------ internals
    def _set_conn(self, status: str, message: str) -> None:
        with self._state_lock:
            self.conn_status = status
            self.conn_message = message
            self.connected = status == "ok"
            if status != "ok":
                self.dialog_state = ""
                self.mic_streaming = self.manual_mic
                self.music_playing = False
                self.rx_stream_label = ""
        self._emit({"type": "conn", "status": status, "message": message})

    def _send_json(self, payload: dict[str, Any]) -> None:
        if self._loop and self._cmd_q:
            try:
                self._loop.call_soon_threadsafe(self._cmd_q.put_nowait, payload)
            except Exception:
                pass

    def _on_mic_chunk(self, pcm: np.ndarray, _level: float) -> None:
        if self._mic_muted:
            self.mic_level = 0.0
            return
        cleaned = self.aec.process_mic_chunk(pcm)
        gain = self._mic_gain
        if gain != 1.0:
            arr = np.clip(cleaned.astype(np.float32) * gain, -32768.0, 32767.0)
            cleaned = arr.astype(np.int16)
        else:
            arr = cleaned.astype(np.float32)
        rms = float(np.sqrt(np.mean((arr / 32768.0) ** 2)))
        self.mic_level = min(1.0, rms * 6.0)
        try:
            self._mic_raw_q.put_nowait(cleaned)
        except queue.Full:
            try:
                self._mic_raw_q.get_nowait()
            except queue.Empty:
                pass
            try:
                self._mic_raw_q.put_nowait(cleaned)
            except queue.Full:
                pass

        if self.mic_streaming and self.connected and self._loop and self._tx_pcm_q:
            raw = cleaned.tobytes()
            self._loop.call_soon_threadsafe(self._enqueue_tx_pcm, raw)

    def _enqueue_tx_pcm(self, raw: bytes) -> None:
        if not self._tx_pcm_q:
            return
        try:
            self._tx_pcm_q.put_nowait(raw)
        except asyncio.QueueFull:
            try:
                self._tx_pcm_q.get_nowait()
            except asyncio.QueueEmpty:
                pass
            try:
                self._tx_pcm_q.put_nowait(raw)
            except asyncio.QueueFull:
                pass

    # ------------------------------------------------------------------ DSP thread (VAD + WakeWord)
    def _build_pipeline(self) -> SpeechGatedWakePipeline:
        cfg = self.config.get()
        vad_cfg = cfg["vad"]
        ww_cfg = cfg["wakeword"]
        vad = load_vad(
            MODELS_DIR,
            engine=vad_cfg["engine"],
            threshold=vad_cfg["threshold"],
            rms_threshold=vad_cfg["rms_threshold"],
        )
        wake = load_wake_detector(
            MODELS_DIR,
            engine=ww_cfg["engine"],
            sensitivity=self._effective_sensitivity(cfg),
            min_prob=ww_cfg["min_prob"],
            noise_reduction=ww_cfg.get("noise_reduction", False),
        )
        self.vad_engine_name = vad.name
        self.wake_engine_name = wake.name
        self.log(f"Детектор: VAD={vad.name}, WakeWord={wake.name} (чувств. {ww_cfg['sensitivity']}/10)")
        return SpeechGatedWakePipeline(
            vad=vad,
            wake=wake,
            vad_enabled=vad_cfg["enabled"],
            hangover_ms=vad_cfg["hangover_ms"],
            pre_roll_ms=vad_cfg["pre_roll_ms"],
        )

    def _run_dsp_thread(self) -> None:
        try:
            pipeline = self._build_pipeline()
            with self._pipeline_lock:
                self._pipeline = pipeline
        except Exception as exc:
            self.log(f"Ошибка загрузки VAD/WakeWord: {exc}", "err")
            pipeline = None

        last_tune = 0.0
        while not self._stop_event.is_set():
            if self._pipeline_reload.is_set():
                self._pipeline_reload.clear()
                try:
                    pipeline = self._build_pipeline()
                    with self._pipeline_lock:
                        self._pipeline = pipeline
                except Exception as exc:
                    self.log(f"Ошибка перезагрузки моделей: {exc}", "err")

            try:
                pcm = self._mic_raw_q.get(timeout=0.1)
            except queue.Empty:
                continue

            if pipeline is None:
                continue

            cfg = self.config.get()
            now = time.monotonic()
            if now - last_tune > 0.5:
                last_tune = now
                pipeline.wake.set_tuning(
                    sensitivity=self._effective_sensitivity(cfg),
                    min_prob=cfg["wakeword"]["min_prob"],
                    noise_reduction=cfg["wakeword"].get("noise_reduction", False),
                )

            mic_muted = bool(cfg["audio"].get("mic_muted", False))
            ww_enabled = bool(cfg["wakeword"].get("enabled", True))
            pause_music = bool(cfg["wakeword"].get("pause_during_music", False))
            in_dialog = self.dialog_state in ("listening", "thinking", "speaking")
            music_block = pause_music and (self.mixer.music_receiving or self.music_playing)

            if mic_muted or not ww_enabled or in_dialog or music_block:
                self.vad_prob = 0.0
                self.speech_active = False
                self.gate_open = False
                self.wake_prob = 0.0 if mic_muted else self.wake_prob * 0.8
                continue

            with self._pipeline_lock:
                hit = pipeline.feed(pcm)
                self.vad_prob = pipeline.vad_prob
                self.speech_active = pipeline.speech_active
                self.gate_open = pipeline.gate_open
                self.wake_prob = float(pipeline.wake.last_prob)

            if hit:
                wp = float(pipeline.wake.last_wake_prob)
                self.log(f"Услышано «Джарвис» (p={wp:.2f}, VAD={self.vad_prob:.2f})")
                with self._pipeline_lock:
                    pipeline.reset_after_dialog()
                if self.connected:
                    self.trigger_jarvis(source="wakeword")
                else:
                    if cfg["audio"].get("local_chime", True):
                        self.mixer.play_chime("wake")
                    self.log("Колонка не подключена — сигнал не отправлен", "warn")

    # ------------------------------------------------------------------ WebSocket thread
    def _run_ws_thread(self) -> None:
        loop = asyncio.new_event_loop()
        asyncio.set_event_loop(loop)
        self._loop = loop
        try:
            loop.run_until_complete(self._ws_main())
        finally:
            loop.close()

    async def _ws_main(self) -> None:
        self._cmd_q = asyncio.Queue()
        self._tx_pcm_q = asyncio.Queue(maxsize=48)
        self._reconnect_evt = asyncio.Event()

        backoff = 1.5
        while not self._stop_event.is_set():
            cfg = self.config.get()["connection"]
            token = str(cfg.get("token") or "").strip()
            host = str(cfg.get("host") or "").strip()
            port = int(cfg.get("port") or 8095)
            ws_path = str(cfg.get("ws_path") or "/ws")

            if not self._want_connect or not token or not host:
                if not token and self._want_connect:
                    self._set_conn("error", "Укажите токен узла")
                else:
                    self._set_conn("disconnected", "Отключено")
                self._reconnect_evt.clear()
                await self._wait_reconnect_or_stop(1.0)
                continue

            url = f"ws://{host}:{port}{ws_path}"
            self._set_conn("connecting", f"Подключение к {host}:{port}...")
            self._reconnect_evt.clear()
            try:
                async with websockets.connect(
                    url,
                    additional_headers={"Authorization": f"Bearer {token}"},
                    max_size=128 * 1024,
                    ping_interval=20,
                    ping_timeout=20,
                    open_timeout=6,
                ) as ws:
                    backoff = 1.5
                    self._set_conn("ok", "Подключено")
                    self.log(f"Подключено к {url}")
                    await ws.send(
                        json.dumps(
                            {
                                "type": "config",
                                "reply_target": cfg.get("reply_target", "self"),
                                "mic_mode": "jarvis",
                            }
                        )
                    )
                    await self._run_session(ws)
            except Exception as exc:
                if self._stop_event.is_set():
                    break
                code = _ws_error_status(exc)
                if code == 401:
                    msg = "Колонка отклонила токен (401)"
                    self._set_conn("error", msg)
                    self.log(msg, "err")
                    self._want_connect = False
                else:
                    msg = f"Нет связи: {exc}"
                    self._set_conn("error", msg)
                    self.log(f"Разрыв WS: {exc}. Повтор через {backoff:.1f} с", "warn")
                    await self._wait_reconnect_or_stop(backoff)
                    backoff = min(10.0, backoff * 1.4)

    async def _wait_reconnect_or_stop(self, timeout: float) -> None:
        if not self._reconnect_evt:
            await asyncio.sleep(timeout)
            return
        try:
            await asyncio.wait_for(self._reconnect_evt.wait(), timeout=timeout)
        except asyncio.TimeoutError:
            pass

    async def _run_session(self, ws) -> None:
        async def recv_loop() -> None:
            async for message in ws:
                if isinstance(message, (bytes, bytearray)):
                    frame = unpack_frame(bytes(message))
                    if frame is None:
                        continue
                    self.recv_frames += 1
                    if frame.kind == KIND_VOICE:
                        self.mixer.push_voice(frame.rate, frame.channels, frame.pcm)
                    elif frame.kind == KIND_CUE:
                        self.mixer.push_cue(frame.rate, frame.channels, frame.pcm)
                    elif frame.kind == KIND_MUSIC:
                        target_s = None
                        if frame.at_us > 0 and self._clock_synced:
                            target_us = frame.at_us + self._clock_offset_us + self._node_delay_ms * 1000.0
                            target_s = target_us / 1_000_000.0
                        self.mixer.push_music(frame.rate, frame.channels, frame.pcm, target_s)
                else:
                    try:
                        evt = json.loads(message)
                    except json.JSONDecodeError:
                        continue
                    self._handle_json_event(evt)

        async def send_cmd_loop() -> None:
            assert self._cmd_q is not None
            while not self._stop_event.is_set():
                payload = await self._cmd_q.get()
                await ws.send(json.dumps(payload, ensure_ascii=False))

        async def send_mic_loop() -> None:
            assert self._tx_pcm_q is not None
            while not self._stop_event.is_set():
                pcm = await self._tx_pcm_q.get()
                route = self.config.get()["connection"].get("reply_target", "self")
                flag = ROUTE_NAME_TO_FLAG.get(route, 1)
                frame = pack_frame(KIND_MIC, flag, MIC_CHANNELS, MIC_RATE, self._mic_seq, pcm)
                self._mic_seq = (self._mic_seq + 1) & 0xFFFF
                self.sent_frames += 1
                await ws.send(frame)

        async def clock_sync_loop() -> None:
            while not self._stop_event.is_set():
                self._probe_seq += 1
                seq = self._probe_seq
                c0 = time.monotonic() * 1_000_000.0
                self._probe_pending[seq] = c0
                # Prune stale probes
                if len(self._probe_pending) > 16:
                    oldest = sorted(self._probe_pending.keys())[:-8]
                    for k in oldest:
                        self._probe_pending.pop(k, None)
                try:
                    await ws.send(json.dumps({"type": "clock_sync", "seq": seq, "c0": int(c0)}))
                except Exception:
                    return
                await asyncio.sleep(5.0 if self._clock_synced else 0.8)

        async def watch_disconnect() -> None:
            assert self._reconnect_evt is not None
            while not self._stop_event.is_set():
                if self._reconnect_evt.is_set():
                    self._reconnect_evt.clear()
                    return
                await asyncio.sleep(0.15)

        tasks = [
            asyncio.create_task(recv_loop()),
            asyncio.create_task(send_cmd_loop()),
            asyncio.create_task(send_mic_loop()),
            asyncio.create_task(clock_sync_loop()),
            asyncio.create_task(watch_disconnect()),
        ]
        try:
            done, pending = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for t in pending:
                t.cancel()
            await asyncio.gather(*pending, return_exceptions=True)
            for t in done:
                exc = t.exception()
                if exc is not None:
                    raise exc
        finally:
            self._clock_synced = False
            self._probe_pending.clear()

    def _handle_json_event(self, evt: dict[str, Any]) -> None:
        etype = evt.get("type")
        if etype == "hello":
            self.node_id = str(evt.get("node_id") or "")
            self.node_name = str(evt.get("name") or self.node_name)
            self._node_delay_ms = float(evt.get("delay_ms") or 0)
            self._sync_buffer_ms = int(evt.get("sync_buffer_ms") or 260)
            self.music_playing = bool(evt.get("music_playing", False))
            if isinstance(evt.get("outputs"), dict):
                self.outputs = evt["outputs"]
            if self.node_name:
                self.config.update({"connection": {"node_name": self.node_name}})
            self.log(f"Узел «{self.node_name}» ({self.node_id}) готов")
        elif etype == "clock_sync":
            seq = int(evt.get("seq") or 0)
            s_us = evt.get("s_us")
            c0 = self._probe_pending.pop(seq, None)
            if c0 is not None and s_us is not None:
                c1 = time.monotonic() * 1_000_000.0
                rtt_us = max(0.0, c1 - c0)
                offset = ((c0 + c1) * 0.5) - float(s_us)
                if not self._clock_synced or rtt_us <= self._clock_rtt_ms * 1000.0 * 1.4:
                    self._clock_offset_us = offset
                    self._clock_rtt_ms = rtt_us / 1000.0
                    self._clock_synced = True
            if "delay_ms" in evt:
                self._node_delay_ms = float(evt.get("delay_ms") or 0)
            if "buffer_ms" in evt:
                self._sync_buffer_ms = int(evt.get("buffer_ms") or 260)
        elif etype == "sync_config":
            self._node_delay_ms = float(evt.get("delay_ms") or self._node_delay_ms)
            self._sync_buffer_ms = int(evt.get("buffer_ms") or self._sync_buffer_ms)
        elif etype == "outputs":
            self.outputs = evt
        elif etype == "music":
            self.music_playing = bool(evt.get("playing", False))
            self.log(f"Музыка: {'играет' if self.music_playing else 'пауза'}")
        elif etype == "stream_start":
            sname = str(evt.get("stream") or "")
            labels = {"voice": "Голос", "music": "Музыка", "cue": "Сигнал"}
            self.rx_stream_label = labels.get(sname, sname)
            self.rx_format = f"{round((evt.get('rate') or 0) / 1000)} кГц / {evt.get('channels') or 1} кан."
            if sname == "voice":
                self.mixer.set_ducking(True)
        elif etype == "stream_stop":
            sname = str(evt.get("stream") or "")
            self.mixer.clear_stream(sname)
            if sname == "voice":
                self.mixer.set_ducking(self.dialog_state in ("listening", "thinking", "speaking"))
            self.rx_stream_label = ""
        elif etype == "state":
            dlg = str(evt.get("dialog") or "")
            if dlg == "ended":
                with self._state_lock:
                    self.dialog_state = ""
                    self.mic_streaming = self.manual_mic
                self.mixer.set_ducking(False)
                with self._pipeline_lock:
                    if self._pipeline is not None:
                        self._pipeline.reset_after_dialog()
            elif dlg in ("listening", "thinking", "speaking"):
                with self._state_lock:
                    self.dialog_state = dlg
                    self.mic_streaming = True
                self.mixer.set_ducking(True)
        elif etype == "error":
            msg = str(evt.get("message") or "Ошибка команды")
            self.error_text = msg
            self.log(msg, "err")
        self._emit({"type": "bridge_event", "event": etype, "snapshot": self.snapshot()})
