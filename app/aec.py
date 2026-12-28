"""WebRTC Acoustic Echo Cancellation (AEC), Noise Suppression (NS), and AGC.

Wraps `aec-audio-processing` (WebRTC APM, BSD-3-Clause) with a thread-safe
10 ms frame queue so the PortAudio output mixer can feed the exact mixed
speaker signal (voice + cue + ducked music + chime) as the far-end reference
without ever blocking the output callback.
"""

from __future__ import annotations

from collections import deque
import threading
from typing import Optional

import numpy as np

SAMPLE_RATE = 16000
FRAME_SAMPLES = 160  # 10 ms @ 16 kHz mono
FRAME_BYTES = FRAME_SAMPLES * 2  # int16
OUT_TO_MIC_RATIO = 3  # 48000 / 16000


def _try_import_apm():
    try:
        from aec_audio_processing import AudioProcessor  # type: ignore

        return AudioProcessor, None
    except Exception as exc:  # pragma: no cover - optional runtime fallback
        return None, str(exc)


class EchoCanceller:
    """Thread-safe WebRTC APM wrapper operating at 16 kHz mono int16."""

    def __init__(
        self,
        aec_enabled: bool = True,
        ns_enabled: bool = True,
        agc_enabled: bool = True,
        stream_delay_ms: int = 50,
    ) -> None:
        self._apm_cls, self._load_error = _try_import_apm()
        self._lock = threading.Lock()
        self._far_q: deque[bytes] = deque(maxlen=25)  # max ~250 ms drift
        self._silence_10ms = bytes(FRAME_BYTES)

        self._aec_enabled = bool(aec_enabled)
        self._ns_enabled = bool(ns_enabled)
        self._agc_enabled = bool(agc_enabled)
        self._delay_ms = int(max(0, min(300, int(stream_delay_ms))))

        self._ap: Optional[object] = None
        self._rebuild_locked()

    @property
    def available(self) -> bool:
        return self._apm_cls is not None

    @property
    def load_error(self) -> Optional[str]:
        return self._load_error

    @property
    def active(self) -> bool:
        return self._ap is not None and self._aec_enabled

    @property
    def ns_active(self) -> bool:
        return self._ap is not None and self._ns_enabled

    @property
    def agc_active(self) -> bool:
        return self._ap is not None and self._agc_enabled

    @property
    def stream_delay_ms(self) -> int:
        return self._delay_ms

    def _rebuild_locked(self) -> None:
        if self._apm_cls is None or not (self._aec_enabled or self._ns_enabled or self._agc_enabled):
            self._ap = None
            return
        try:
            ap = self._apm_cls(
                enable_aec=self._aec_enabled,
                enable_ns=self._ns_enabled,
                enable_agc=self._agc_enabled,
            )
            ap.set_stream_format(SAMPLE_RATE, 1)
            ap.set_reverse_stream_format(SAMPLE_RATE, 1)
            ap.set_stream_delay(self._delay_ms)
            self._ap = ap
            self._far_q.clear()
        except Exception as exc:  # pragma: no cover - defensive runtime guard
            self._load_error = str(exc)
            self._ap = None

    def configure(
        self,
        aec_enabled: bool,
        ns_enabled: bool,
        agc_enabled: bool,
        stream_delay_ms: int,
    ) -> None:
        new_aec = bool(aec_enabled)
        new_ns = bool(ns_enabled)
        new_agc = bool(agc_enabled)
        new_delay = int(max(0, min(300, int(stream_delay_ms))))
        with self._lock:
            flags_changed = (
                new_aec != self._aec_enabled
                or new_ns != self._ns_enabled
                or new_agc != self._agc_enabled
            )
            self._aec_enabled = new_aec
            self._ns_enabled = new_ns
            self._agc_enabled = new_agc
            self._delay_ms = new_delay
            if flags_changed:
                self._rebuild_locked()
            elif self._ap is not None:
                try:
                    self._ap.set_stream_delay(new_delay)  # type: ignore[attr-defined]
                except Exception:
                    pass

    def reset(self) -> None:
        with self._lock:
            self._far_q.clear()

    def feed_reference_48k_stereo(self, mix_f32: np.ndarray) -> None:
        """Queue the 48 kHz stereo float32 speaker output as 16 kHz mono 10 ms frames.

        Designed to be fast and non-blocking so it can be called directly from the
        PortAudio output callback.
        """
        if self._ap is None or not self._aec_enabled or mix_f32.size == 0:
            return
        n = (len(mix_f32) // OUT_TO_MIC_RATIO) * OUT_TO_MIC_RATIO
        if n <= 0:
            return
        mono = (mix_f32[:n, 0] + mix_f32[:n, 1]) * 0.5
        down = mono.reshape(-1, OUT_TO_MIC_RATIO).mean(axis=1)
        pcm = np.clip(down * 32767.0, -32768.0, 32767.0).astype("<i2")
        for off in range(0, len(pcm) - FRAME_SAMPLES + 1, FRAME_SAMPLES):
            self._far_q.append(pcm[off : off + FRAME_SAMPLES].tobytes())

    def feed_reference_16k_mono(self, pcm_i16: np.ndarray) -> None:
        """Queue a 16 kHz mono int16 reference signal (mainly for unit tests)."""
        if self._ap is None or not self._aec_enabled or pcm_i16.size == 0:
            return
        arr = np.asarray(pcm_i16, dtype="<i2")
        for off in range(0, len(arr) - FRAME_SAMPLES + 1, FRAME_SAMPLES):
            self._far_q.append(arr[off : off + FRAME_SAMPLES].tobytes())

    def process_mic_chunk(self, pcm_i16: np.ndarray) -> np.ndarray:
        """Run AEC/NS/AGC on a 16 kHz mono int16 chunk (multiple of 160 samples)."""
        arr = np.asarray(pcm_i16, dtype="<i2")
        if arr.size == 0:
            return arr
        with self._lock:
            ap = self._ap
            if ap is None:
                return arr
            n = arr.size
            if n < FRAME_SAMPLES or (n % FRAME_SAMPLES) != 0:
                return arr
            out_parts = bytearray(n * 2)
            raw = arr.tobytes()
            for off in range(0, len(raw), FRAME_BYTES):
                near = raw[off : off + FRAME_BYTES]
                if self._aec_enabled:
                    try:
                        far = self._far_q.popleft()
                    except IndexError:
                        far = self._silence_10ms
                    ap.process_reverse_stream(far)  # type: ignore[attr-defined]
                cleaned = ap.process_stream(near)  # type: ignore[attr-defined]
                out_parts[off : off + FRAME_BYTES] = cleaned
            return np.frombuffer(out_parts, dtype="<i2").copy()
