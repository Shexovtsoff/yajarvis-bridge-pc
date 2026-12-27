"""Streaming wakeword detectors ("Джарвис") ported from YaJarvis (`oww.rs` & `kws.rs`).

Supports both models extracted from YaJarvis:
  - `oww`: openWakeWord feature extractor (`oww.bin`, OWW2) + classifier (`wake_oww.bin`, OWH2).
    Higher accuracy, lower false-positive rate (default).
  - `kws`: Lightweight causal dilated ConvNet (`wake.bin`, JKWS1).
    Ultra-low CPU usage, optional stationary noise-floor subtraction.

Input format: 16 kHz mono signed 16-bit PCM (`int16` numpy array or raw bytes).
"""

from __future__ import annotations

from dataclasses import dataclass
import json
from pathlib import Path
import struct
from typing import Optional

import numpy as np

OWW_STEP = 1280  # 80 ms @ 16 kHz
OWW_CTX = 480
OWW_NFFT = 512
OWW_HOP = 160
OWW_MELS = 32
OWW_BINS = OWW_NFFT // 2 + 1
OWW_DROP = 4


class _BinReader:
    def __init__(self, data: bytes) -> None:
        self.data = memoryview(data)
        self.off = 0

    def rest(self) -> int:
        return len(self.data) - self.off

    def u32(self) -> int:
        if self.rest() < 4:
            raise ValueError("Unexpected EOF reading u32")
        (val,) = struct.unpack_from("<I", self.data, self.off)
        self.off += 4
        return val

    def f32s(self, count: int) -> np.ndarray:
        nbytes = count * 4
        if self.rest() < nbytes:
            raise ValueError(f"Unexpected EOF reading {count} f32s")
        arr = np.frombuffer(self.data[self.off : self.off + nbytes], dtype="<f4").astype(np.float32, copy=True)
        self.off += nbytes
        return arr

    def i16s_scaled(self, rows: int, cols: int) -> np.ndarray:
        scales = self.f32s(rows)
        total = rows * cols
        nbytes = total * 2
        if self.rest() < nbytes:
            raise ValueError(f"Unexpected EOF reading {total} scaled i16s")
        q = np.frombuffer(self.data[self.off : self.off + nbytes], dtype="<i2").reshape(rows, cols).astype(np.float32)
        self.off += nbytes
        return (q * scales[:, None]).reshape(-1)


def _pool_after(idx_1based: int) -> Optional[tuple[int, int]]:
    if idx_1based in (3, 11, 19):
        return (2, 2)
    if idx_1based in (7, 15):
        return (1, 2)
    return None


@dataclass
class _OwwConv:
    co: int
    ci: int
    kh: int
    kw: int
    w: np.ndarray  # [kh, kw * ci, co]
    b: np.ndarray  # [co]
    win: int
    act: bool
    rows: np.ndarray  # circular buffer [kh, win * ci]
    filled: int = 0
    head: int = 0

    def reset(self) -> None:
        self.rows.fill(0.0)
        self.filled = 0
        self.head = 0

    def push_row(self, row: np.ndarray) -> None:
        if self.filled < self.kh:
            slot = self.filled
            self.filled += 1
        else:
            slot = self.head
            self.head = (self.head + 1) % self.kh
        self.rows[slot] = row

    def forward(self) -> np.ndarray:
        # Reshape rows into chronological order [kh, win, ci]
        if self.head == 0:
            chron = self.rows
        else:
            order = [(self.head + i) % self.kh for i in range(self.kh)]
            chron = self.rows[order]
        chron_3d = chron.reshape(self.kh, self.win, self.ci)
        pad = self.kw // 2
        if pad > 0:
            padded = np.pad(chron_3d, ((0, 0), (pad, pad), (0, 0)), mode="constant")
        else:
            padded = chron_3d

        # Build sliding windows across width: [kh, win, kw, ci] -> [win, kh * kw * ci]
        out = np.broadcast_to(self.b, (self.win, self.co)).copy()
        for dh in range(self.kh):
            # Construct [win, kw * ci] for height offset dh
            slices = [padded[dh, dw : dw + self.win, :] for dw in range(self.kw)]
            mat = np.concatenate(slices, axis=1)  # [win, kw * ci]
            out += mat @ self.w[dh]
        if self.act:
            out = np.where(out < 0.0, np.maximum(out * 0.2, -0.4), out)
        return out


@dataclass
class _OwwPool:
    ph: int
    pw: int
    win: int
    c: int
    pending: Optional[np.ndarray] = None

    def reset(self) -> None:
        self.pending = None

    def forward(self, row_2d: np.ndarray) -> Optional[np.ndarray]:
        # row_2d: [win, c]
        if self.ph == 2 and self.pending is None:
            self.pending = row_2d.copy()
            return None
        wout = self.win // self.pw
        cur = row_2d.reshape(wout, self.pw, self.c).max(axis=1)
        if self.pending is not None:
            prev = self.pending.reshape(wout, self.pw, self.c).max(axis=1)
            cur = np.maximum(cur, prev)
            self.pending = None
        return cur


class OwwHead:
    """Classifier head over 16 x 96-dim openWakeWord embeddings (`OWWH` / `OWH2`)."""

    def __init__(self, data: bytes) -> None:
        magic = data[:4]
        if magic not in (b"OWWH", b"OWH2"):
            raise ValueError("Invalid openWakeWord head magic (expected OWWH or OWH2)")
        compact = magic == b"OWH2"
        r = _BinReader(data[4:])
        self.seq = r.u32()
        self.emb = r.u32()
        self.h = r.u32()
        if not (1 <= self.seq <= 40) or self.emb != 96 or not (1 <= self.h <= 256):
            raise ValueError(f"Unsupported OWW head dims: seq={self.seq}, emb={self.emb}, h={self.h}")
        self.thresholds = r.f32s(10)
        inp = self.seq * self.emb
        self.w1 = (r.i16s_scaled(self.h, inp) if compact else r.f32s(self.h * inp)).reshape(self.h, inp)
        self.b1 = r.f32s(self.h)
        self.w2 = (r.i16s_scaled(self.h, self.h) if compact else r.f32s(self.h * self.h)).reshape(self.h, self.h)
        self.b2 = r.f32s(self.h)
        self.w3 = r.f32s(self.h)
        self.b3 = float(r.f32s(1)[0])
        if compact and r.rest() != 0:
            raise ValueError(f"Unexpected trailing bytes in OWH2: {r.rest()}")
        self.cooldown = 0
        self.pending = 0
        self.peak = 0.0
        self.last_prob = 0.0
        self.last_wake_prob = 0.0

    def reset(self) -> None:
        # Keep streaming context; only suppress immediate re-trigger after dialog
        self.cooldown = 12
        self.pending = 0

    def eval(self, ring: np.ndarray, sensitivity: int, min_prob: float = 0.0) -> bool:
        if len(ring) < self.seq:
            return False
        x = ring[-self.seq :].reshape(-1)
        h1 = np.maximum(self.w1 @ x + self.b1, 0.0)
        h2 = np.maximum(self.w2 @ h1 + self.b2, 0.0)
        logit = float(np.dot(h2, self.w3) + self.b3)
        logit = max(-60.0, min(60.0, logit))
        p = 1.0 / (1.0 + float(np.exp(-logit)))
        self.last_prob = p
        if self.cooldown > 0:
            self.cooldown -= 1
            return False
        if self.pending > 0:
            self.peak = max(self.peak, p)
            self.pending -= 1
            if self.pending == 0:
                self.last_wake_prob = self.peak
                self.cooldown = 21  # ~1.68 s
                return True
            return False
        s = max(1, min(10, int(sensitivity)))
        thr = max(float(self.thresholds[s - 1]), float(min_prob))
        if p >= thr:
            self.pending = 1
            self.peak = p
        return False


class OwwWakeDetector:
    """Exact streaming port of `YaJarvis/jarvis/dsp/src/oww.rs`."""

    name = "oww"

    def __init__(
        self,
        feat_path: Path,
        head_path: Path,
        sensitivity: int = 5,
        min_prob: float = 0.0,
    ) -> None:
        self.head = OwwHead(head_path.read_bytes())
        feat = feat_path.read_bytes()
        magic = feat[:4]
        if magic not in (b"OWW1", b"OWW2"):
            raise ValueError("Invalid openWakeWord feature magic (expected OWW1 or OWW2)")
        compact = magic == b"OWW2"
        r = _BinReader(feat[4:])
        self.floor = float(r.f32s(1)[0])
        self.window = r.f32s(OWW_NFFT)
        self.melmat = r.f32s(OWW_BINS * OWW_MELS).reshape(OWW_BINS, OWW_MELS)
        n_convs = r.u32()
        width = OWW_MELS
        self.convs: list[_OwwConv] = []
        self.pools: list[Optional[_OwwPool]] = []
        for i in range(1, n_convs + 1):
            co, ci, kh, kw = r.u32(), r.u32(), r.u32(), r.u32()
            raw = r.i16s_scaled(co, ci * kh * kw) if compact else r.f32s(co * ci * kh * kw)
            b = r.f32s(co)
            # raw layout: [co, ci, kh, kw] -> target [kh, kw * ci, co]
            w = raw.reshape(co, ci, kh, kw).transpose(2, 3, 1, 0).reshape(kh, kw * ci, co).copy()
            self.convs.append(
                _OwwConv(
                    co=co,
                    ci=ci,
                    kh=kh,
                    kw=kw,
                    w=w,
                    b=b,
                    win=width,
                    act=True,
                    rows=np.zeros((kh, width * ci), dtype=np.float32),
                )
            )
            pool_cfg = _pool_after(i)
            if pool_cfg is not None:
                ph, pw = pool_cfg
                self.pools.append(_OwwPool(ph=ph, pw=pw, win=width, c=co))
                width //= pw
            else:
                self.pools.append(None)
        if compact and r.rest() != 0:
            raise ValueError(f"Unexpected trailing bytes in OWW2: {r.rest()}")
        if len(self.convs) != 20 or width != 1:
            raise ValueError(f"Unexpected OWW feature topology: convs={len(self.convs)}, width={width}")
        self.convs[-1].act = False

        self.buf = np.zeros(OWW_CTX, dtype=np.float32)
        self.dropped = 0
        self.ring: list[np.ndarray] = []
        self.sensitivity = sensitivity
        self.min_prob = min_prob
        self.last_prob = 0.0
        self.last_wake_prob = 0.0
        self._last_ring_arr = np.zeros((0, 96), dtype=np.float32)

    @property
    def thresholds(self) -> list[float]:
        return [float(x) for x in self.head.thresholds]

    def set_tuning(self, sensitivity: int, min_prob: float = 0.0, **_kwargs) -> None:
        self.sensitivity = max(1, min(10, int(sensitivity)))
        self.min_prob = max(0.0, min(0.99, float(min_prob)))

    def reset(self) -> None:
        self.head.reset()

    def reset_stream(self) -> None:
        self.buf = np.zeros(OWW_CTX, dtype=np.float32)
        self.dropped = 0
        for conv in self.convs:
            conv.reset()
        for pool in self.pools:
            if pool is not None:
                pool.reset()
        self.ring.clear()
        self.head.cooldown = 0
        self.head.pending = 0
        self.last_prob = 0.0

    def _mel(self) -> np.ndarray:
        n = (len(self.buf) - OWW_NFFT) // OWW_HOP + 1
        idx = np.arange(OWW_NFFT)[None, :] + OWW_HOP * np.arange(n)[:, None]
        frames = self.buf[idx] * self.window[None, :]
        spec = np.fft.rfft(frames, n=OWW_NFFT, axis=1)
        power = (spec.real.astype(np.float64) ** 2 + spec.imag.astype(np.float64) ** 2)
        mel = power @ self.melmat.astype(np.float64)
        db = 10.0 * np.log10(np.maximum(mel, self.floor))
        top = float(db.max())
        norm = np.maximum(db, top - 80.0) / 10.0 + 2.0
        return norm.astype(np.float32)

    def _push_mel(self, row: np.ndarray) -> bool:
        self.convs[0].push_row(row)
        n_convs = len(self.convs)
        for i, conv in enumerate(self.convs):
            if conv.filled < conv.kh:
                return False
            out = conv.forward()
            pool = self.pools[i]
            if pool is not None:
                pooled = pool.forward(out)
                if pooled is None:
                    return False
                next_row = pooled.reshape(-1)
            else:
                next_row = out.reshape(-1)
            if i + 1 < n_convs:
                self.convs[i + 1].push_row(next_row)
            else:
                self._last_emb = next_row.copy()
        return True

    def feed(self, pcm: np.ndarray) -> bool:
        """Feed 16 kHz mono int16 samples; returns True when wakeword fires."""
        if pcm.size == 0:
            return False
        samples = np.asarray(pcm, dtype=np.float32).reshape(-1)
        self.buf = np.concatenate((self.buf, samples))
        hit = False
        while len(self.buf) >= OWW_CTX + OWW_STEP:
            window_chunk = self.buf[: OWW_CTX + OWW_STEP]
            saved_buf = self.buf
            self.buf = window_chunk
            mels = self._mel()
            self.buf = saved_buf[OWW_STEP:]
            for t in range(len(mels)):
                if self.dropped < OWW_DROP:
                    self.dropped += 1
                elif self._push_mel(mels[t]):
                    if len(self.ring) < self.head.seq:
                        self.ring.append(self._last_emb)
                    else:
                        self.ring.pop(0)
                        self.ring.append(self._last_emb)
                    if len(self.ring) >= self.head.seq:
                        arr = np.stack(self.ring, axis=0)
                        self._last_ring_arr = arr
                        if self.head.eval(arr, self.sensitivity, self.min_prob):
                            self.last_wake_prob = self.head.last_wake_prob
                            hit = True
                    self.last_prob = self.head.last_prob
        return hit


def _hz_to_mel(f: float) -> float:
    return 2595.0 * np.log10(1.0 + f / 700.0)


def _mel_to_hz(m: float) -> float:
    return 700.0 * (10.0 ** (m / 2595.0) - 1.0)


def _htk_mel_bank(sr: int, n_fft: int, n_mels: int, fmin: float, fmax: float) -> np.ndarray:
    bins = n_fft // 2 + 1
    pts = np.linspace(_hz_to_mel(fmin), _hz_to_mel(fmax), n_mels + 2)
    pts = np.array([_mel_to_hz(float(p)) for p in pts], dtype=np.float64)
    freqs = np.arange(bins, dtype=np.float64) * sr / n_fft
    bank = np.zeros((n_mels, bins), dtype=np.float32)
    for m in range(n_mels):
        l, c, r = pts[m], pts[m + 1], pts[m + 2]
        up = (freqs > l) & (freqs < c)
        down = (freqs >= c) & (freqs < r)
        bank[m, up] = ((freqs[up] - l) / (c - l)).astype(np.float32)
        bank[m, down] = ((r - freqs[down]) / (r - c)).astype(np.float32)
    return bank


@dataclass
class _KwsConv:
    cin: int
    cout: int
    k: int
    dil: int
    w: np.ndarray  # [k * cin, cout]
    b: np.ndarray  # [cout]
    span: int
    hist: np.ndarray  # [span, cin]
    pos: int = 0

    def reset(self) -> None:
        self.hist.fill(0.0)
        self.pos = 0

    def step(self, x: np.ndarray) -> np.ndarray:
        self.hist[self.pos] = x
        if self.k == 1:
            out = x @ self.w[0] + self.b
        else:
            idxs = [(self.pos + self.span - (self.k - 1 - t) * self.dil) % self.span for t in range(self.k)]
            inp = self.hist[idxs].reshape(-1)
            out = inp @ self.w + self.b
        self.pos = (self.pos + 1) % self.span
        return out


class KwsWakeDetector:
    """Lightweight causal dilated ConvNet detector ported from `YaJarvis/jarvis/dsp/src/kws.rs`."""

    name = "kws"

    def __init__(
        self,
        model_path: Path,
        sensitivity: int = 5,
        min_prob: float = 0.0,
        noise_reduction: bool = False,
    ) -> None:
        data = model_path.read_bytes()
        if len(data) < 9 or data[:5] != b"JKWS1":
            raise ValueError("Invalid KWS model magic (expected JKWS1)")
        hdr_len = struct.unpack_from("<I", data, 5)[0]
        hdr = json.loads(data[9 : 9 + hdr_len].decode("utf-8"))
        self.sr = int(hdr["sample_rate"])
        self.win = int(hdr["win"])
        self.hop = int(hdr["hop"])
        self.n_fft = int(hdr["n_fft"])
        self.n_mels = int(hdr["n_mels"])
        self.channels = int(hdr["channels"])
        self.kernel = int(hdr["kernel"])
        self.dilations = [int(d) for d in hdr["dilations"]]
        self.thresholds = [float(t) for t in hdr["thresholds"]]

        floats = np.frombuffer(data[9 + hdr_len :], dtype="<f4").astype(np.float32, copy=True)
        off = 0

        def take(n: int) -> np.ndarray:
            nonlocal off
            arr = floats[off : off + n]
            off += n
            return arr

        self.mean = take(self.n_mels)
        self.std = take(self.n_mels)

        def mk(cin: int, cout: int, k: int, dil: int) -> _KwsConv:
            # raw layout [cout, cin, k]
            raw_w = take(cout * cin * k).reshape(cout, cin, k)
            b = take(cout)
            if k == 1:
                w = raw_w[:, :, 0].T[None, :, :].copy()  # [1, cin, cout]
            else:
                w = raw_w.transpose(2, 1, 0).reshape(k * cin, cout).copy()
            span = (k - 1) * dil + 1
            return _KwsConv(cin=cin, cout=cout, k=k, dil=dil, w=w, b=b, span=span, hist=np.zeros((span, cin), dtype=np.float32))

        self.proj = mk(self.n_mels, self.channels, 1, 1)
        self.blocks = [mk(self.channels, self.channels, self.kernel, d) for d in self.dilations]
        self.head = mk(self.channels, 1, 1, 1)

        self.window = (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(self.win) / self.win)).astype(np.float32)
        self.mel_bank = _htk_mel_bank(self.sr, self.n_fft, self.n_mels, float(hdr["fmin"]), float(hdr["fmax"]))
        self.buf = np.zeros(0, dtype=np.float32)
        self.smooth = [0.0, 0.0, 0.0]
        self.si = 0
        self.cooldown = 0
        self.last_prob = 0.0
        self.last_wake_prob = 0.0
        self.sensitivity = max(1, min(10, int(sensitivity)))
        self.min_prob = max(0.0, min(0.99, float(min_prob)))
        self.noise_reduction = bool(noise_reduction)
        self._noise_floor = np.zeros(self.n_mels, dtype=np.float32)
        self._noise_frames = 0

    def set_tuning(self, sensitivity: int, min_prob: float = 0.0, noise_reduction: Optional[bool] = None) -> None:
        self.sensitivity = max(1, min(10, int(sensitivity)))
        self.min_prob = max(0.0, min(0.99, float(min_prob)))
        if noise_reduction is not None:
            self.noise_reduction = bool(noise_reduction)
            if not self.noise_reduction:
                self._noise_floor.fill(0.0)
                self._noise_frames = 0

    def reset(self) -> None:
        self.proj.reset()
        for blk in self.blocks:
            blk.reset()
        self.head.reset()
        self.smooth = [0.0, 0.0, 0.0]
        self.cooldown = 100

    def reset_stream(self) -> None:
        self.reset()
        self.buf = np.zeros(0, dtype=np.float32)
        self.cooldown = 0
        self.last_prob = 0.0

    def _frame_prob(self, frame: np.ndarray) -> float:
        spec = np.fft.rfft(frame * self.window, n=self.n_fft)
        power = (spec.real ** 2 + spec.imag ** 2).astype(np.float32)
        mel = self.mel_bank @ power
        if self.noise_reduction:
            if self._noise_frames < 30:
                self._noise_floor += (mel - self._noise_floor) / (self._noise_frames + 1)
            else:
                rate = np.where(mel < self._noise_floor, 0.04, 0.005).astype(np.float32)
                capped = np.minimum(mel, self._noise_floor * 4.0 + 1e-6)
                self._noise_floor += (capped - self._noise_floor) * rate
            mel = np.maximum(mel - self._noise_floor * 3.0, 0.0)
            self._noise_frames += 1
        feat = (np.log(mel.astype(np.float64) + 1e-6).astype(np.float32) - self.mean) / self.std
        a = np.maximum(self.proj.step(feat), 0.0)
        for blk in self.blocks:
            a = a + np.maximum(blk.step(a), 0.0)
        out = float(self.head.step(a)[0])
        out = max(-60.0, min(60.0, out))
        p = 1.0 / (1.0 + float(np.exp(-out)))
        self.smooth[self.si % 3] = p
        self.si += 1
        avg = (self.smooth[0] + self.smooth[1] + self.smooth[2]) / 3.0
        self.last_prob = avg
        return avg

    def feed(self, pcm: np.ndarray) -> bool:
        if pcm.size == 0:
            return False
        samples = np.asarray(pcm, dtype=np.float32).reshape(-1) / 32768.0
        self.buf = np.concatenate((self.buf, samples))
        hit = False
        off = 0
        win, hop = self.win, self.hop
        while len(self.buf) - off >= win:
            avg = self._frame_prob(self.buf[off : off + win])
            off += hop
            if self.cooldown > 0:
                self.cooldown -= 1
                continue
            thr = max(self.thresholds[self.sensitivity - 1], self.min_prob)
            if avg >= thr:
                self.cooldown = 150  # 1.5 s
                self.last_wake_prob = avg
                hit = True
        if off > 0:
            self.buf = self.buf[off:]
        return hit


def load_wake_detector(
    models_dir: Path,
    engine: str = "oww",
    sensitivity: int = 5,
    min_prob: float = 0.0,
    noise_reduction: bool = False,
) -> OwwWakeDetector | KwsWakeDetector:
    """Create the requested YaJarvis wakeword detector from `models_dir`."""
    if engine == "kws":
        return KwsWakeDetector(
            models_dir / "wake.bin",
            sensitivity=sensitivity,
            min_prob=min_prob,
            noise_reduction=noise_reduction,
        )
    return OwwWakeDetector(
        models_dir / "oww.bin",
        models_dir / "wake_oww.bin",
        sensitivity=sensitivity,
        min_prob=min_prob,
    )
