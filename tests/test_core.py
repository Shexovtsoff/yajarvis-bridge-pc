"""Smoke and unit tests for YaJarvis Bridge PC."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest

import numpy as np

ROOT = Path(__file__).resolve().parent.parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from app.config import ConfigStore, MODELS_DIR
from app.protocol import FLAG_STREAM_START, KIND_MIC, KIND_MUSIC, pack_frame, unpack_frame
from app.vad import RmsVad, SileroVad, SpeechGatedWakePipeline
from app.wakeword import KwsWakeDetector, OwwWakeDetector
from app.win_hotkeys import parse_hotkey


class TestProtocol(unittest.TestCase):
    def test_pack_unpack_mic(self) -> None:
        pcm = (np.zeros(320, dtype=np.int16)).tobytes()
        raw = pack_frame(KIND_MIC, 1, 1, 16000, 42, pcm)
        frame = unpack_frame(raw)
        self.assertIsNotNone(frame)
        assert frame is not None
        self.assertEqual(frame.kind, KIND_MIC)
        self.assertEqual(frame.rate, 16000)
        self.assertEqual(frame.seq, 42)
        self.assertEqual(frame.pcm, pcm)

    def test_pack_unpack_timestamped_music(self) -> None:
        pcm = (np.zeros(960 * 2, dtype=np.int16)).tobytes()
        raw = pack_frame(KIND_MUSIC, FLAG_STREAM_START, 2, 48000, 7, pcm, at_us=123456789)
        frame = unpack_frame(raw)
        self.assertIsNotNone(frame)
        assert frame is not None
        self.assertEqual(frame.kind, KIND_MUSIC)
        self.assertEqual(frame.channels, 2)
        self.assertEqual(frame.at_us, 123456789)


class TestConfig(unittest.TestCase):
    def test_token_preserved_on_empty_update(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            store = ConfigStore(Path(tmp) / "cfg.json")
            store.update({"connection": {"token": "secret1234"}})
            store.update({"connection": {"token": "", "host": "10.0.0.2"}})
            cfg = store.get()
            self.assertEqual(cfg["connection"]["token"], "secret1234")
            self.assertEqual(cfg["connection"]["host"], "10.0.0.2")
            pub = store.public_view()
            self.assertTrue(pub["connection"]["has_token"])
            self.assertEqual(pub["connection"]["token_hint"], "1234")
            self.assertNotIn("token", pub["connection"])


class TestVadAndWakeword(unittest.TestCase):
    def test_silero_vad_silence_keeps_gate_closed(self) -> None:
        vad = SileroVad(MODELS_DIR / "silero_vad.onnx", threshold=0.5)
        wake = KwsWakeDetector(MODELS_DIR / "wake.bin", sensitivity=5)
        pipe = SpeechGatedWakePipeline(vad=vad, wake=wake, vad_enabled=True, hangover_ms=600, pre_roll_ms=320)
        silence = np.zeros(320, dtype=np.int16)
        for _ in range(20):
            hit = pipe.feed(silence)
            self.assertFalse(hit)
        self.assertFalse(pipe.gate_open)
        self.assertLess(pipe.vad_prob, 0.25)

    def test_rms_vad_opens_gate_on_loud_signal(self) -> None:
        vad = RmsVad(threshold=0.05)
        wake = KwsWakeDetector(MODELS_DIR / "wake.bin", sensitivity=5)
        pipe = SpeechGatedWakePipeline(vad=vad, wake=wake, vad_enabled=True, hangover_ms=400, pre_roll_ms=320)
        tone = (np.sin(np.linspace(0, 40, 320)) * 12000).astype(np.int16)
        pipe.feed(tone)
        self.assertTrue(pipe.gate_open)

    def test_oww_model_loads_and_streams(self) -> None:
        det = OwwWakeDetector(MODELS_DIR / "oww.bin", MODELS_DIR / "wake_oww.bin", sensitivity=5)
        self.assertEqual(len(det.thresholds), 10)
        hit = det.feed(np.zeros(1280 * 20, dtype=np.int16))
        self.assertFalse(hit)
        self.assertGreaterEqual(det.last_prob, 0.0)
        self.assertLessEqual(det.last_prob, 1.0)


class TestHotkeys(unittest.TestCase):
    def test_parse_hotkeys(self) -> None:
        self.assertIsNotNone(parse_hotkey("Ctrl+Alt+Space"))
        self.assertIsNotNone(parse_hotkey("Ctrl+Alt+Right"))
        self.assertIsNotNone(parse_hotkey("Shift+Win+F9"))
        self.assertIsNone(parse_hotkey(""))
        self.assertIsNone(parse_hotkey("Ctrl+InvalidKey"))


if __name__ == "__main__":
    unittest.main()
