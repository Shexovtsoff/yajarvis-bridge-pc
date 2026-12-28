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

from app.aec import EchoCanceller
from app.config import ConfigStore, MODELS_DIR
from app.protocol import FLAG_STREAM_START, KIND_MIC, KIND_MUSIC, pack_frame, unpack_frame
from app.vad import RmsVad, SileroVad, SpeechGatedWakePipeline
from app.wakeword import KwsWakeDetector, OwwWakeDetector
from app.win_hotkeys import parse_hotkey
from app.win_smtc import _normalize_cover_to_png, parse_player_metadata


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


class TestEchoCanceller(unittest.TestCase):
    def test_cancels_delayed_echo(self) -> None:
        ec = EchoCanceller(aec_enabled=True, ns_enabled=True, agc_enabled=True, stream_delay_ms=40)
        if not ec.available:
            self.skipTest("aec-audio-processing is not installed")
        self.assertTrue(ec.active)
        self.assertTrue(ec.ns_active)
        self.assertTrue(ec.agc_active)

        rng = np.random.default_rng(42)
        far = (rng.normal(0, 0.25, 16000 * 2) * 32767).astype("<i2")
        delay = 640  # 40 ms
        near = np.zeros_like(far)
        near[delay:] = (far[:-delay] * 0.5).astype("<i2")

        in_rms = []
        out_rms = []
        for off in range(0, len(far) - 320, 320):
            ec.feed_reference_16k_mono(far[off : off + 320])
            cleaned = ec.process_mic_chunk(near[off : off + 320])
            self.assertEqual(cleaned.shape, (320,))
            self.assertEqual(cleaned.dtype, np.int16)
            if off >= 16000:
                x = near[off : off + 320].astype(np.float32)
                o = cleaned.astype(np.float32)
                in_rms.append(float(np.sqrt(np.mean(x * x))))
                out_rms.append(float(np.sqrt(np.mean(o * o))))

        att_db = 20.0 * np.log10((np.mean(out_rms) + 1e-6) / (np.mean(in_rms) + 1e-6))
        self.assertLess(att_db, -15.0)

    def test_48k_stereo_reference_and_passthrough(self) -> None:
        ec = EchoCanceller(aec_enabled=True, ns_enabled=True, agc_enabled=True, stream_delay_ms=50)
        mix_48k = np.full((960, 2), 0.1, dtype=np.float32)
        ec.feed_reference_48k_stereo(mix_48k)
        mic_chunk = np.full(320, 1000, dtype=np.int16)
        cleaned = ec.process_mic_chunk(mic_chunk)
        self.assertEqual(cleaned.shape, (320,))

        ec.configure(aec_enabled=False, ns_enabled=False, agc_enabled=False, stream_delay_ms=80)
        self.assertFalse(ec.active)
        self.assertFalse(ec.ns_active)
        self.assertFalse(ec.agc_active)
        self.assertEqual(ec.stream_delay_ms, 80)
        passthrough = ec.process_mic_chunk(mic_chunk)
        np.testing.assert_array_equal(passthrough, mic_chunk)


class TestWindowsSmtcMetadata(unittest.TestCase):
    def test_parses_full_track_metadata_and_clamps_position(self) -> None:
        meta = parse_player_metadata(
            {
                "source_name": "YouTube",
                "playing": True,
                "paused": False,
                "pos": 250.0,
                "dur": 180.0,
                "cover": "https://example.com/c.jpg",
                "track": {"Title": "Song", "Author": "Artist", "Album": "Album"},
            }
        )
        self.assertTrue(meta["active"])
        self.assertTrue(meta["playing"])
        self.assertEqual(meta["title"], "Song")
        self.assertEqual(meta["artist"], "Artist")
        self.assertEqual(meta["album"], "Album")
        self.assertEqual(meta["art"], "https://example.com/c.jpg")
        self.assertEqual(meta["pos"], 180.0)
        self.assertEqual(meta["dur"], 180.0)

    def test_fallback_when_api_unavailable(self) -> None:
        idle = parse_player_metadata(None, fallback_playing=False)
        self.assertFalse(idle["active"])
        playing = parse_player_metadata(None, fallback_playing=True)
        self.assertTrue(playing["active"])
        self.assertTrue(playing["playing"])
        self.assertEqual(playing["title"], "YaJarvis")

    def test_normalizes_webp_cover_to_png(self) -> None:
        import io
        from PIL import Image

        buf = io.BytesIO()
        Image.new("RGB", (800, 600), color=(40, 120, 200)).save(buf, format="WEBP")
        png = _normalize_cover_to_png(buf.getvalue())
        self.assertIsNotNone(png)
        assert png is not None
        self.assertTrue(png.startswith(b"\x89PNG\r\n\x1a\n"))
        with Image.open(io.BytesIO(png)) as out:
            self.assertEqual(out.format, "PNG")
            self.assertLessEqual(max(out.size), 512)


if __name__ == "__main__":
    unittest.main()
