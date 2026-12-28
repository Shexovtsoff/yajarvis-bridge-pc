"""Real-time audio I/O for YaJarvis Bridge PC.

Features:
  - Output mixer running at 48 kHz stereo `int16` via `sounddevice.RawOutputStream`.
  - Separate Voice, Cue, and Music buses with smooth volume + automatic music ducking.
  - Linear resampling for any valid YaJarvis sample rate (8k..48k) and mono→stereo upmix.
  - Optional timestamped music scheduling using NTP-synced `core_us` clock offset.
  - Local subtle chime feedback (activation / cancel) synthesized cleanly in NumPy.
  - Input microphone capture at 16 kHz mono `int16` (320 samples / 20 ms chunks).
"""

from __future__ import annotations

from collections import deque
import threading
import time
from typing import Callable, Optional

import numpy as np

OUT_RATE = 48000
OUT_CHANNELS = 2
OUT_BLOCK = 960  # 20 ms @ 48 kHz

MIC_RATE = 16000
MIC_CHANNELS = 1
MIC_CHUNK = 320  # 20 ms @ 16 kHz


def list_audio_devices() -> dict[str, list[dict]]:
    """Return available input and output audio devices on the PC."""
    inputs: list[dict] = []
    outputs: list[dict] = []
    try:
        import sounddevice as sd

        default_in, default_out = sd.default.device
        for idx, dev in enumerate(sd.query_devices()):
            host_name = ""
            try:
                host_name = sd.query_hostapis(dev["hostapi"])["name"]
            except Exception:
                pass
            item = {
                "id": idx,
                "name": str(dev["name"]),
                "hostapi": host_name,
                "sample_rate": int(dev.get("default_samplerate") or 48000),
            }
            if dev.get("max_input_channels", 0) > 0:
                inputs.append({**item, "channels": int(dev["max_input_channels"]), "default": idx == default_in})
            if dev.get("max_output_channels", 0) > 0:
                outputs.append({**item, "channels": int(dev["max_output_channels"]), "default": idx == default_out})
    except Exception:
        pass
    return {"inputs": inputs, "outputs": outputs}


def _to_48k_stereo_float(pcm: bytes, rate: int, channels: int) -> np.ndarray:
    """Convert raw s16le PCM to float32 [N, 2] at 48 kHz in range [-1, 1]."""
    arr = np.frombuffer(pcm, dtype="<i2").astype(np.float32) / 32768.0
    if channels == 1:
        stereo = np.column_stack((arr, arr))
    else:
        n = (arr.size // 2) * 2
        stereo = arr[:n].reshape(-1, 2)
    if rate == OUT_RATE or len(stereo) == 0:
        return stereo
    ratio = OUT_RATE / float(rate)
    out_len = max(1, int(round(len(stereo) * ratio)))
    src_x = np.arange(len(stereo), dtype=np.float32)
    dst_x = np.linspace(0.0, len(stereo) - 1, out_len, dtype=np.float32)
    left = np.interp(dst_x, src_x, stereo[:, 0])
    right = np.interp(dst_x, src_x, stereo[:, 1])
    return np.column_stack((left, right)).astype(np.float32)


def _synth_chime(kind: str) -> np.ndarray:
    """Generate a gentle, pleasant UI chime at 48 kHz stereo float32."""
    if kind == "wake":
        notes = [(587.33, 0.085), (880.0, 0.14)]  # D5 -> A5
        vol = 0.16
    elif kind == "cancel":
        notes = [(523.25, 0.08), (392.0, 0.11)]  # C5 -> G4
        vol = 0.13
    else:
        notes = [(659.25, 0.07)]
        vol = 0.12
    parts = []
    for freq, dur in notes:
        n = int(OUT_RATE * dur)
        t = np.arange(n, dtype=np.float32) / OUT_RATE
        env = np.sin(np.pi * np.clip(t / dur, 0.0, 1.0)) ** 0.7
        sig = np.sin(2.0 * np.pi * freq * t) * env * vol
        parts.append(sig)
    mono = np.concatenate(parts).astype(np.float32)
    return np.column_stack((mono, mono))


class _RingBus:
    """Thread-safe FIFO of float32 [N, 2] samples."""

    def __init__(self, max_seconds: float = 2.0) -> None:
        self._max_frames = int(OUT_RATE * max_seconds)
        self._q: deque[np.ndarray] = deque()
        self._head_off = 0
        self._frames = 0

    @property
    def frames(self) -> int:
        return self._frames

    def clear(self) -> None:
        self._q.clear()
        self._head_off = 0
        self._frames = 0

    def push(self, chunk: np.ndarray) -> None:
        if chunk.size == 0:
            return
        self._q.append(chunk)
        self._frames += len(chunk)
        while self._frames > self._max_frames and self._q:
            front = self._q[0]
            avail = len(front) - self._head_off
            excess = self._frames - self._max_frames
            if avail <= excess:
                self._q.popleft()
                self._head_off = 0
                self._frames -= avail
            else:
                self._head_off += excess
                self._frames -= excess
                break

    def pop(self, n: int) -> np.ndarray:
        out = np.zeros((n, 2), dtype=np.float32)
        filled = 0
        while filled < n and self._q:
            front = self._q[0]
            take = min(n - filled, len(front) - self._head_off)
            out[filled : filled + take] = front[self._head_off : self._head_off + take]
            filled += take
            self._head_off += take
            self._frames -= take
            if self._head_off >= len(front):
                self._q.popleft()
                self._head_off = 0
        return out


class AudioOutputMixer:
    """Multi-bus 48 kHz stereo mixer with smooth voice ducking & optional sync buffer."""

    def __init__(
        self,
        device: Optional[int] = None,
        volume: int = 85,
        muted: bool = False,
        duck_level: float = 0.22,
        on_render: Optional[Callable[[np.ndarray], None]] = None,
    ) -> None:
        self._lock = threading.Lock()
        self._device = device
        self._volume = max(0, min(150, int(volume))) / 100.0
        self._muted = bool(muted)
        self._duck_level = max(0.0, min(1.0, float(duck_level)))
        self._duck_active = False
        self._music_gain_cur = 1.0
        self._on_render = on_render

        self._voice = _RingBus(max_seconds=3.0)
        self._cue = _RingBus(max_seconds=2.0)
        self._music = _RingBus(max_seconds=2.5)
        self._chime = _RingBus(max_seconds=1.0)

        # Scheduled timestamped music frames: (target_local_s, ndarray[N, 2])
        self._timed_music: deque[tuple[float, np.ndarray]] = deque()
        self._stream = None
        self._rx_level = 0.0
        self._last_music_rx = 0.0
        self._last_voice_rx = 0.0
        self._open_stream()

    def _open_stream(self) -> None:
        try:
            import sounddevice as sd

            if self._stream is not None:
                try:
                    self._stream.stop()
                    self._stream.close()
                except Exception:
                    pass
                self._stream = None
            self._stream = sd.RawOutputStream(
                samplerate=OUT_RATE,
                channels=OUT_CHANNELS,
                dtype="int16",
                blocksize=OUT_BLOCK,
                device=self._device,
                callback=self._callback,
            )
            self._stream.start()
        except Exception as exc:
            print(f"[audio-out] Cannot open output device ({self._device}): {exc}")
            self._stream = None

    def set_device(self, device: Optional[int]) -> None:
        with self._lock:
            if device == self._device and self._stream is not None:
                return
            self._device = device
        self._open_stream()

    def set_volume(self, volume: int, muted: Optional[bool] = None, duck_level: Optional[float] = None) -> None:
        with self._lock:
            self._volume = max(0, min(150, int(volume))) / 100.0
            if muted is not None:
                self._muted = bool(muted)
            if duck_level is not None:
                self._duck_level = max(0.0, min(1.0, float(duck_level)))

    def set_ducking(self, active: bool) -> None:
        with self._lock:
            self._duck_active = bool(active)

    def play_chime(self, kind: str) -> None:
        data = _synth_chime(kind)
        with self._lock:
            self._chime.push(data)

    def push_voice(self, rate: int, channels: int, pcm: bytes) -> None:
        chunk = _to_48k_stereo_float(pcm, rate, channels)
        with self._lock:
            self._voice.push(chunk)
            self._last_voice_rx = time.monotonic()

    def push_cue(self, rate: int, channels: int, pcm: bytes) -> None:
        chunk = _to_48k_stereo_float(pcm, rate, channels)
        with self._lock:
            self._cue.push(chunk)

    def push_music(self, rate: int, channels: int, pcm: bytes, target_local_s: Optional[float] = None) -> None:
        chunk = _to_48k_stereo_float(pcm, rate, channels)
        now = time.monotonic()
        with self._lock:
            self._last_music_rx = now
            if target_local_s is not None and (target_local_s - now) > 0.015:
                # Keep queue bounded so clock jumps never pile up memory
                if target_local_s - now > 1.5:
                    self._music.push(chunk)
                else:
                    self._timed_music.append((target_local_s, chunk))
                    while len(self._timed_music) > 90:
                        self._timed_music.popleft()
            else:
                self._music.push(chunk)

    def clear_stream(self, name: str) -> None:
        with self._lock:
            if name == "voice":
                self._voice.clear()
            elif name == "music":
                self._music.clear()
                self._timed_music.clear()
            elif name == "cue":
                self._cue.clear()

    @property
    def rx_level(self) -> float:
        return self._rx_level

    @property
    def music_receiving(self) -> bool:
        return (time.monotonic() - self._last_music_rx) < 0.6

    @property
    def voice_receiving(self) -> bool:
        return (time.monotonic() - self._last_voice_rx) < 0.5

    def _callback(self, outdata, frames: int, _time_info, _status) -> None:
        now = time.monotonic()
        with self._lock:
            # Flush any timestamped music packets whose playback time has arrived
            while self._timed_music and self._timed_music[0][0] <= now + 0.02:
                _, chunk = self._timed_music.popleft()
                self._music.push(chunk)

            voice = self._voice.pop(frames)
            cue = self._cue.pop(frames)
            music = self._music.pop(frames)
            chime = self._chime.pop(frames)

            target_duck = self._duck_level if (self._duck_active or self._voice.frames > 0) else 1.0
            step = 0.25 if target_duck < self._music_gain_cur else 0.06
            self._music_gain_cur += (target_duck - self._music_gain_cur) * step
            master = 0.0 if self._muted else self._volume
            mg = self._music_gain_cur

        mix = np.clip((voice + cue + music * mg + chime) * master, -1.0, 1.0)
        cb = self._on_render
        if cb is not None:
            try:
                cb(mix)
            except Exception:
                pass
        rms = float(np.sqrt(np.mean(mix * mix)))
        self._rx_level = min(1.0, rms * 3.8)
        pcm_i16 = np.clip(mix * 32767.0, -32768.0, 32767.0).astype("<i2")
        outdata[:] = pcm_i16.tobytes()

    def close(self) -> None:
        with self._lock:
            stream = self._stream
            self._stream = None
        if stream is not None:
            try:
                stream.stop()
                stream.close()
            except Exception:
                pass


class MicCapture:
    """Captures 16 kHz mono int16 PCM in 20 ms chunks and delivers them to a callback."""

    def __init__(self, on_chunk: Callable[[np.ndarray, float], None], device: Optional[int] = None, gain: float = 1.0) -> None:
        self._on_chunk = on_chunk
        self._device = device
        self._gain = max(0.1, min(4.0, float(gain)))
        self._stream = None
        self._lock = threading.Lock()
        self.error: Optional[str] = None

    def set_gain(self, gain: float) -> None:
        self._gain = max(0.1, min(4.0, float(gain)))

    def set_device(self, device: Optional[int]) -> None:
        with self._lock:
            if device == self._device and self._stream is not None:
                return
            self._device = device
            was_running = self._stream is not None
        if was_running:
            self.stop()
            self.start()

    def start(self) -> bool:
        import sounddevice as sd

        self.stop()
        try:
            stream = sd.RawInputStream(
                samplerate=MIC_RATE,
                channels=MIC_CHANNELS,
                dtype="int16",
                blocksize=MIC_CHUNK,
                device=self._device,
                callback=self._callback,
            )
            stream.start()
            with self._lock:
                self._stream = stream
                self.error = None
            return True
        except Exception as exc:
            self.error = str(exc)
            print(f"[mic] Cannot open input device ({self._device}): {exc}")
            return False

    def _callback(self, indata, _frames, _time_info, _status) -> None:
        arr = np.frombuffer(bytes(indata), dtype="<i2").astype(np.float32)
        if self._gain != 1.0:
            arr = np.clip(arr * self._gain, -32768.0, 32767.0)
        pcm = arr.astype(np.int16)
        rms = float(np.sqrt(np.mean((arr / 32768.0) ** 2)))
        level = min(1.0, rms * 6.0)
        try:
            self._on_chunk(pcm, level)
        except Exception:
            pass

    def stop(self) -> None:
        with self._lock:
            stream = self._stream
            self._stream = None
        if stream is not None:
            try:
                stream.stop()
                stream.close()
            except Exception:
                pass
