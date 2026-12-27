"""Silero VAD (ONNX) + RMS fallback and speech-gated WakeWord pipeline.

Silero VAD v5/v6 @ 16 kHz expects:
  - chunk size: 512 samples (32 ms)
  - context prepended: 64 samples from previous chunk (total input length = 576)
  - hidden state: float32 [2, 1, 128]
  - sr: int64 scalar 16000

The `SpeechGatedWakePipeline` keeps WakeWord completely idle until speech is detected,
while maintaining a pre-roll ring buffer so the beginning of "Джарвис" is never clipped.
"""

from __future__ import annotations

from collections import deque
from pathlib import Path
from typing import Optional

import numpy as np

from app.wakeword import KwsWakeDetector, OwwWakeDetector

SAMPLE_RATE = 16000
SILERO_WINDOW = 512  # 32 ms @ 16 kHz
SILERO_CONTEXT = 64


class SileroVad:
    """Streaming Silero VAD v5/v6 via `onnxruntime`."""

    name = "silero"

    def __init__(self, model_path: Path, threshold: float = 0.5) -> None:
        import onnxruntime as ort

        if not model_path.is_file():
            raise FileNotFoundError(f"Silero VAD model not found: {model_path}")
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = 1
        opts.inter_op_num_threads = 1
        opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        self._sess = ort.InferenceSession(
            str(model_path),
            sess_options=opts,
            providers=["CPUExecutionProvider"],
        )
        self._sr = np.array(SAMPLE_RATE, dtype=np.int64)
        self._state = np.zeros((2, 1, 128), dtype=np.float32)
        self._context = np.zeros(SILERO_CONTEXT, dtype=np.float32)
        self._buf = np.zeros(0, dtype=np.float32)
        self.threshold = max(0.05, min(0.95, float(threshold)))
        self.last_prob = 0.0

    def reset(self) -> None:
        self._state = np.zeros((2, 1, 128), dtype=np.float32)
        self._context = np.zeros(SILERO_CONTEXT, dtype=np.float32)
        self._buf = np.zeros(0, dtype=np.float32)
        self.last_prob = 0.0

    def process(self, pcm_i16: np.ndarray) -> tuple[bool, float]:
        """Process 16 kHz mono int16 samples. Returns `(speech_detected, max_prob)`."""
        if pcm_i16.size == 0:
            return False, self.last_prob
        samples = np.asarray(pcm_i16, dtype=np.float32).reshape(-1) / 32768.0
        self._buf = np.concatenate((self._buf, samples))
        max_p = self.last_prob
        saw_window = False
        while len(self._buf) >= SILERO_WINDOW:
            chunk = self._buf[:SILERO_WINDOW]
            self._buf = self._buf[SILERO_WINDOW:]
            inp = np.concatenate((self._context, chunk))[None, :].astype(np.float32)
            out, new_state = self._sess.run(
                None,
                {"input": inp, "state": self._state, "sr": self._sr},
            )
            self._state = new_state
            self._context = chunk[-SILERO_CONTEXT:].copy()
            p = float(out[0, 0])
            if not saw_window or p > max_p:
                max_p = p
            saw_window = True
        self.last_prob = max_p
        return max_p >= self.threshold, max_p


class RmsVad:
    """Lightweight energy-based VAD fallback when Silero ONNX is unavailable."""

    name = "rms"

    def __init__(self, threshold: float = 0.015) -> None:
        self.threshold = max(0.001, min(0.5, float(threshold)))
        self.last_prob = 0.0

    def reset(self) -> None:
        self.last_prob = 0.0

    def process(self, pcm_i16: np.ndarray) -> tuple[bool, float]:
        if pcm_i16.size == 0:
            return False, 0.0
        samples = np.asarray(pcm_i16, dtype=np.float32).reshape(-1) / 32768.0
        rms = float(np.sqrt(np.mean(samples * samples)))
        # Map RMS into [0, 1] relative to threshold (~0.5 at threshold)
        norm = max(0.0, min(1.0, rms / max(self.threshold * 2.0, 1e-6)))
        self.last_prob = norm
        return rms >= self.threshold, norm


def load_vad(
    models_dir: Path,
    engine: str = "silero",
    threshold: float = 0.5,
    rms_threshold: float = 0.015,
) -> SileroVad | RmsVad:
    if engine == "silero":
        try:
            return SileroVad(models_dir / "silero_vad.onnx", threshold=threshold)
        except Exception:
            return RmsVad(threshold=rms_threshold)
    return RmsVad(threshold=rms_threshold)


class SpeechGatedWakePipeline:
    """Runs VAD first, then feeds pre-roll + active speech into the WakeWord detector."""

    def __init__(
        self,
        vad: Optional[SileroVad | RmsVad],
        wake: OwwWakeDetector | KwsWakeDetector,
        vad_enabled: bool = True,
        hangover_ms: int = 1400,
        pre_roll_ms: int = 960,
    ) -> None:
        self.vad = vad
        self.wake = wake
        self.vad_enabled = bool(vad_enabled)
        self.hangover_samples = int(SAMPLE_RATE * max(200, hangover_ms) / 1000)
        self.pre_roll_samples = int(SAMPLE_RATE * max(160, pre_roll_ms) / 1000)
        self._pre_roll: deque[np.ndarray] = deque()
        self._pre_roll_len = 0
        self._gate_open = False
        self._hangover_left = 0
        self.vad_prob = 0.0
        self.speech_active = False

    def update_params(
        self,
        vad_enabled: bool,
        hangover_ms: int,
        pre_roll_ms: int,
        vad_threshold: float,
        rms_threshold: float,
    ) -> None:
        self.vad_enabled = bool(vad_enabled)
        self.hangover_samples = int(SAMPLE_RATE * max(200, hangover_ms) / 1000)
        self.pre_roll_samples = int(SAMPLE_RATE * max(160, pre_roll_ms) / 1000)
        if isinstance(self.vad, SileroVad):
            self.vad.threshold = max(0.05, min(0.95, float(vad_threshold)))
        elif isinstance(self.vad, RmsVad):
            self.vad.threshold = max(0.001, min(0.5, float(rms_threshold)))
        while self._pre_roll_len > self.pre_roll_samples and self._pre_roll:
            old = self._pre_roll.popleft()
            self._pre_roll_len -= old.size

    @property
    def gate_open(self) -> bool:
        return (not self.vad_enabled) or self._gate_open

    def reset_after_dialog(self) -> None:
        self.wake.reset()
        self._gate_open = False
        self._hangover_left = 0
        self._pre_roll.clear()
        self._pre_roll_len = 0
        if self.vad is not None:
            self.vad.reset()
        self.vad_prob = 0.0
        self.speech_active = False

    def feed(self, pcm_i16: np.ndarray) -> bool:
        """Process a chunk of 16 kHz mono int16 audio. Returns True if wakeword fired."""
        if pcm_i16.size == 0:
            return False

        if not self.vad_enabled or self.vad is None:
            self.speech_active = True
            self.vad_prob = 1.0 if not self.vad_enabled else self.vad_prob
            return self.wake.feed(pcm_i16)

        speech, prob = self.vad.process(pcm_i16)
        self.vad_prob = prob
        self.speech_active = speech

        if speech:
            self._hangover_left = self.hangover_samples
            if not self._gate_open:
                self._gate_open = True
                # Flush buffered pre-roll so the start of "Джарвис" is intact
                if self._pre_roll:
                    pre = np.concatenate(list(self._pre_roll))
                    self._pre_roll.clear()
                    self._pre_roll_len = 0
                    if self.wake.feed(pre):
                        return True
            return self.wake.feed(pcm_i16)

        if self._gate_open:
            hit = self.wake.feed(pcm_i16)
            self._hangover_left -= pcm_i16.size
            if self._hangover_left <= 0:
                self._gate_open = False
                self._hangover_left = 0
                # Put tail chunk into pre-roll for continuity
                self._push_preroll(pcm_i16)
            return hit

        # Gate is closed: only keep rolling pre-roll, do NOT run WakeWord!
        self._push_preroll(pcm_i16)
        # Gently decay displayed probability so the UI bar drops smoothly to 0
        self.wake.last_prob *= 0.72
        return False

    def _push_preroll(self, chunk: np.ndarray) -> None:
        self._pre_roll.append(chunk.copy())
        self._pre_roll_len += chunk.size
        while self._pre_roll_len > self.pre_roll_samples and self._pre_roll:
            old = self._pre_roll.popleft()
            self._pre_roll_len -= old.size
