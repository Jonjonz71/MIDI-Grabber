#!/usr/bin/env python3
"""MIDI Grabber local Dettato 2.0.1 transcription worker.

Protocol:
- Strictly emits newline-delimited JSON (JSONL) objects to stdout.
- All diagnostic logs, warnings, and tracebacks go to stderr.
- Supports clean cancellation (SIGINT/SIGTERM/SIGBREAK) and temp cleanup.
- Automatically falls back to CPU if CUDA out-of-memory occurs.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import shutil
import signal
import sys
import tempfile
import traceback
from pathlib import Path

import numpy as np

# Ensure stdout uses UTF-8 and line buffering so C# receives events immediately.
if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
if hasattr(sys.stderr, "reconfigure"):
    sys.stderr.reconfigure(encoding="utf-8", line_buffering=True)

_CANCELLED = False
_TEMP_DIR: str | None = None


def emit(obj: dict) -> None:
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def log(msg: str) -> None:
    sys.stderr.write(f"[dettato_worker] {msg}\n")
    sys.stderr.flush()


def _handle_cancel(signum, _frame):
    global _CANCELLED
    _CANCELLED = True
    log(f"Received cancellation signal {signum}")
    raise KeyboardInterrupt("Cancelled by host")


def _cleanup_temp() -> None:
    global _TEMP_DIR
    if _TEMP_DIR and os.path.isdir(_TEMP_DIR):
        try:
            shutil.rmtree(_TEMP_DIR, ignore_errors=True)
        except Exception as exc:
            log(f"Temp cleanup warning: {exc}")
        _TEMP_DIR = None


def compute_waveform_peaks(samples: np.ndarray, num_bins: int = 600) -> list[float]:
    if samples.size == 0 or num_bins <= 0:
        return []
    n = samples.size
    if n <= num_bins:
        peaks = np.abs(samples).astype(np.float64)
    else:
        edges = np.linspace(0, n, num_bins + 1, dtype=np.int64)
        peaks = np.empty(num_bins, dtype=np.float64)
        for i in range(num_bins):
            seg = samples[edges[i]:edges[i + 1]]
            peaks[i] = float(np.max(np.abs(seg))) if seg.size > 0 else 0.0
    mx = float(np.max(peaks)) if peaks.size > 0 else 0.0
    if mx > 1e-9:
        peaks = peaks / mx
    return [round(float(v), 4) for v in peaks]


def estimate_bpm(samples: np.ndarray, sample_rate: int) -> float:
    """Lightweight onset-envelope autocorrelation BPM estimator (60..180 BPM)."""
    try:
        duration = len(samples) / float(sample_rate)
        if duration < 2.0 or len(samples) < sample_rate:
            return 120.0
        # Downsample envelope to ~100 Hz via RMS frames
        hop = max(1, int(round(sample_rate / 100.0)))
        n_frames = len(samples) // hop
        if n_frames < 150:
            return 120.0
        trimmed = samples[: n_frames * hop].reshape(n_frames, hop)
        rms = np.sqrt(np.mean(trimmed.astype(np.float64) ** 2, axis=1))
        if float(np.max(rms)) < 1e-5:
            return 120.0
        # Half-wave rectified first difference = onset flux proxy
        onset = np.maximum(0.0, np.diff(rms, prepend=rms[0]))
        onset = onset - np.mean(onset)
        if float(np.std(onset)) < 1e-7:
            return 120.0
        # Autocorrelation via FFT
        fft_len = 1 << int(math.ceil(math.log2(len(onset) * 2)))
        spec = np.fft.rfft(onset, n=fft_len)
        ac = np.fft.irfft(spec * np.conj(spec), n=fft_len)[: len(onset)]
        fps = sample_rate / float(hop)
        min_lag = max(1, int(round(fps * 60.0 / 180.0)))
        max_lag = min(len(ac) - 1, int(round(fps * 60.0 / 60.0)))
        if max_lag <= min_lag:
            return 120.0
        window = ac[min_lag : max_lag + 1]
        # Gentle prior toward 90..140 BPM to reduce half/double-time jumps
        lags = np.arange(min_lag, max_lag + 1, dtype=np.float64)
        bpms = 60.0 * fps / lags
        prior = np.exp(-0.5 * ((np.log2(bpms / 115.0)) / 0.55) ** 2)
        scored = window * prior
        best_idx = int(np.argmax(scored))
        best_bpm = float(bpms[best_idx])
        if not math.isfinite(best_bpm) or best_bpm < 50.0 or best_bpm > 200.0:
            return 120.0
        return round(best_bpm, 1)
    except Exception as exc:
        log(f"BPM estimate fallback to 120.0: {exc}")
        return 120.0


def is_cuda_oom(exc: BaseException) -> bool:
    name = type(exc).__name__.lower()
    msg = str(exc).lower()
    return (
        "outofmemoryerror" in name
        or "out of memory" in msg
        or "cuda error: out of memory" in msg
        or "cublas_status_alloc_failed" in msg
    )


def make_stable_track_id(index: int, name: str, program: int, is_drum: bool) -> str:
    raw = f"{index}:{name}:{program}:{is_drum}".encode("utf-8")
    digest = hashlib.sha1(raw).hexdigest()[:8]
    return f"trk_{index:02d}_{digest}"


def run_dettato_on_device(audio_obj, device: str, job_id: str) -> tuple[list[dict], dict]:
    import torch
    from dettato import Dettato
    from dettato.drums import MIN_SOURCE_RATE

    if _CANCELLED:
        raise KeyboardInterrupt("Cancelled")

    emit({
        "type": "progress",
        "job_id": job_id,
        "stage": "loading_models",
        "message": f"Loading Dettato models on {device.upper()}...",
        "progress": None,
    })

    # Redirect any stray prints from dettato/torch to stderr so stdout stays pure JSONL
    orig_stdout = sys.stdout
    sys.stdout = sys.stderr
    try:
        model = Dettato.from_pretrained(device)
    finally:
        sys.stdout = orig_stdout

    if _CANCELLED:
        raise KeyboardInterrupt("Cancelled")

    emit({
        "type": "progress",
        "job_id": job_id,
        "stage": "transcribing_pitched",
        "message": f"Transcribing pitched instruments on {device.upper()}...",
        "progress": None,
    })

    x16 = audio_obj.at(16000)
    sys.stdout = sys.stderr
    try:
        _, _, rinfo, groups, ginfo = model.pitched(x16)
    finally:
        sys.stdout = orig_stdout

    if _CANCELLED:
        raise KeyboardInterrupt("Cancelled")

    tracks_out: list[dict] = []
    idx = 0
    for g in groups:
        name = str(g["instrument"]).replace("_", " ").strip() or f"Track {idx + 1}"
        prog = max(0, min(127, int(g["program"])))
        arr = np.asarray(g["notes"], np.float64)
        notes_list = []
        for row in arr:
            onset = max(0.0, float(row[0]))
            offset = max(onset + 0.01, float(row[1]))
            pitch = max(0, min(127, int(round(float(row[2])))))
            vel = max(1, min(127, int(round(float(row[3])))))
            notes_list.append({
                "onset_sec": round(onset, 6),
                "offset_sec": round(offset, 6),
                "pitch": pitch,
                "velocity": vel,
            })
        notes_list.sort(key=lambda n: (n["onset_sec"], n["pitch"]))
        tracks_out.append({
            "track_id": make_stable_track_id(idx, name, prog, False),
            "name": name,
            "detected_program": prog,
            "is_drum": False,
            "notes": notes_list,
        })
        idx += 1

    info = {
        "notes": {
            "transcribed": int(rinfo.get("transcribed", 0)),
            "dropped": int(rinfo.get("dropped", 0)),
            "inserted": int(rinfo.get("inserted", 0)),
            "grouped": int(sum(len(t["notes"]) for t in tracks_out)),
        },
        "tuning_cents": ginfo.get("tuning_cents"),
    }

    if audio_obj.rate >= MIN_SOURCE_RATE:
        emit({
            "type": "progress",
            "job_id": job_id,
            "stage": "transcribing_drums",
            "message": f"Transcribing drums on {device.upper()}...",
            "progress": 0.78,
        })
        sys.stdout = sys.stderr
        try:
            hits = model.drums.transcribe(audio_obj.at(44100))
        finally:
            sys.stdout = orig_stdout

        if hits:
            drum_notes = []
            for h in hits:
                onset = max(0.0, float(h["onset"]))
                offset = max(onset + 0.02, float(h["offset"]))
                pitch = max(0, min(127, int(round(float(h["pitch"])))))
                vel = max(1, min(127, int(round(float(h["velocity"]) * 127.0))))
                drum_notes.append({
                    "onset_sec": round(onset, 6),
                    "offset_sec": round(offset, 6),
                    "pitch": pitch,
                    "velocity": vel,
                })
            drum_notes.sort(key=lambda n: (n["onset_sec"], n["pitch"]))
            tracks_out.append({
                "track_id": make_stable_track_id(idx, "Drums", 0, True),
                "name": "Drums",
                "detected_program": 0,
                "is_drum": True,
                "notes": drum_notes,
            })
        info["drums"] = {"hits": len(hits)}
    else:
        info["drums"] = f"skipped: source recorded at {audio_obj.rate} Hz (requires >= {MIN_SOURCE_RATE} Hz)"

    if str(device).startswith("cuda"):
        try:
            torch.cuda.empty_cache()
        except Exception:
            pass

    return tracks_out, info


def main() -> int:
    global _TEMP_DIR

    signal.signal(signal.SIGINT, _handle_cancel)
    signal.signal(signal.SIGTERM, _handle_cancel)
    if hasattr(signal, "SIGBREAK"):
        signal.signal(signal.SIGBREAK, _handle_cancel)

    ap = argparse.ArgumentParser(description="MIDI Grabber Dettato worker")
    ap.add_argument("--input", required=True, help="Path to input audio file")
    ap.add_argument("--job-id", default="job", help="Unique job identifier")
    ap.add_argument("--device", default="auto", help="auto, cuda, or cpu")
    ap.add_argument("--weights", default=r"C:\Users\jonjo\Dev\dettato\weights", help="Dettato weights directory")
    ap.add_argument("--waveform-bins", type=int, default=600, help="Number of downsampled waveform peaks")
    ap.add_argument("--simulate-oom", action="store_true", help="Test hook: simulate CUDA OOM to verify CPU fallback")
    args = ap.parse_args()

    job_id = args.job_id
    dettato_dir = os.environ.get("DETTATO_DIR")
    if dettato_dir and os.path.isdir(dettato_dir):
        if dettato_dir not in sys.path:
            sys.path.insert(0, dettato_dir)
        candidate_weights = os.path.join(dettato_dir, "weights")
        if (not args.weights or not os.path.isdir(args.weights)) and os.path.isdir(candidate_weights):
            args.weights = candidate_weights
    if args.weights:
        os.environ["DETTATO_WEIGHTS"] = args.weights

    _TEMP_DIR = tempfile.mkdtemp(prefix=f"midigrabber_{job_id}_")
    os.environ["TMPDIR"] = _TEMP_DIR

    try:
        emit({
            "type": "progress",
            "job_id": job_id,
            "stage": "decoding",
            "message": "Decoding audio file...",
            "progress": 0.05,
        })

        from dettato import audio as dettato_audio

        try:
            audio_obj = dettato_audio.load(args.input)
        except Exception as exc:
            emit({
                "type": "error",
                "job_id": job_id,
                "code": "decode_error",
                "message": f"Could not decode audio: {exc}",
                "retryable": True,
            })
            return 2

        if _CANCELLED:
            raise KeyboardInterrupt("Cancelled")

        emit({
            "type": "progress",
            "job_id": job_id,
            "stage": "estimating_bpm",
            "message": "Analyzing waveform and tempo...",
            "progress": 0.12,
        })

        peaks = compute_waveform_peaks(audio_obj.samples, args.waveform_bins)
        bpm = estimate_bpm(audio_obj.samples, audio_obj.rate)

        import torch
        if args.device == "auto":
            target_device = "cuda" if torch.cuda.is_available() else "cpu"
        else:
            target_device = args.device
            if target_device.startswith("cuda") and not torch.cuda.is_available():
                target_device = "cpu"

        fell_back_to_cpu = False
        device_used = target_device

        try:
            if args.simulate_oom and target_device.startswith("cuda"):
                raise RuntimeError("CUDA out of memory (simulated)")
            tracks_out, info = run_dettato_on_device(audio_obj, target_device, job_id)
        except Exception as exc:
            if target_device.startswith("cuda") and is_cuda_oom(exc):
                log(f"CUDA OOM encountered ({exc}); falling back to CPU.")
                try:
                    torch.cuda.empty_cache()
                except Exception:
                    pass
                fell_back_to_cpu = True
                device_used = "cpu"
                emit({
                    "type": "progress",
                    "job_id": job_id,
                    "stage": "loading_models",
                    "message": "GPU memory full — retrying on CPU...",
                    "progress": None,
                })
                tracks_out, info = run_dettato_on_device(audio_obj, "cpu", job_id)
            else:
                raise

        emit({
            "type": "progress",
            "job_id": job_id,
            "stage": "complete",
            "message": "Transcription complete.",
            "progress": 1.0,
        })

        emit({
            "type": "result",
            "job_id": job_id,
            "source": str(Path(args.input).resolve()),
            "device_used": device_used,
            "fell_back_to_cpu": fell_back_to_cpu,
            "duration_sec": round(float(audio_obj.seconds), 6),
            "sample_rate": int(audio_obj.rate),
            "estimated_bpm": bpm,
            "waveform_peaks": peaks,
            "tracks": tracks_out,
            "info": info,
        })
        return 0

    except KeyboardInterrupt:
        emit({
            "type": "error",
            "job_id": job_id,
            "code": "cancelled",
            "message": "Transcription cancelled.",
            "retryable": True,
        })
        return 130
    except Exception as exc:
        log(traceback.format_exc())
        emit({
            "type": "error",
            "job_id": job_id,
            "code": "internal_error",
            "message": str(exc),
            "retryable": True,
        })
        return 1
    finally:
        _cleanup_temp()


if __name__ == "__main__":
    sys.exit(main())
