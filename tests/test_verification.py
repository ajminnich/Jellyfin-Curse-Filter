from pathlib import Path
import json
import subprocess
import sys
import wave

import numpy as np
import pytest


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from curse_filter.repair import render_from_report  # noqa: E402
from curse_filter.verification import BleepTimingMismatch, verify_packet_layout, verify_playback  # noqa: E402


def test_finished_audio_checks_timing_and_retains_source_tones(tmp_path: Path) -> None:
    ffmpeg = Path("C:/Program Files/Jellyfin/Server/ffmpeg.exe")
    if not ffmpeg.is_file() or not ffmpeg.with_name("ffprobe.exe").is_file():
        pytest.skip("Jellyfin FFmpeg is required for the timing integration test")

    sample_rate = 8000
    time = np.arange(2 * sample_rate) / sample_rate
    tone = np.sin(2 * np.pi * 1000 * time)
    original_audio = np.where((time >= 0.2) & (time < 0.5), tone * 0.1, 0.0)

    def write_wave(path: Path, samples: np.ndarray) -> None:
        with wave.open(str(path), "wb") as audio:
            audio.setparams((1, 2, sample_rate, 0, "NONE", "not compressed"))
            audio.writeframes((32767 * samples).astype("<i2").tobytes())

    original = tmp_path / "original.wav"
    write_wave(original, original_audio)
    stat = original.stat()
    report = tmp_path / "timing.json"
    report.write_text(json.dumps({
        "schema_version": 4,
        "media_path": str(original),
        "source_bytes": stat.st_size,
        "source_mtime_ns": stat.st_mtime_ns,
        "settings": {"beep_frequency": 1000},
        "interval_count": 1,
        "intervals": [{"start": 0.92, "end": 1.24}],
    }), encoding="utf-8")

    def playback(name: str, start: float, end: float) -> Path:
        wav = tmp_path / f"{name}.wav"
        path = tmp_path / f"{name}.mka"
        write_wave(wav, original_audio + np.where((time >= start) & (time < end), tone * 0.06, 0.0))
        subprocess.run([
            str(ffmpeg), "-v", "error", "-i", str(wav), "-c:a", "copy",
            "-metadata:s:a:0", "title=Filtered English (Bleep)",
            "-disposition:a:0", "default", str(path),
        ], check=True)
        return path

    verified = playback("aligned", 0.92, 1.24)
    assert verify_playback(ffmpeg, original, verified, report) == {
        "verified_bleeps": 1, "source_tone_windows_preserved": 1,
    }

    shifted = playback("shifted", 1.12, 1.44)
    with pytest.raises(BleepTimingMismatch, match="Bleep timing mismatch"):
        verify_playback(ffmpeg, original, shifted, report)

    repaired = tmp_path / "repaired.mka"
    render_from_report(ffmpeg, original, repaired, report)
    assert verify_playback(ffmpeg, original, repaired, report) == {
        "verified_bleeps": 1, "source_tone_windows_preserved": 1,
    }

    write_wave(original, original_audio * 0.5)
    with pytest.raises(ValueError, match="source file changed"):
        verify_playback(ffmpeg, original, verified, report)


def test_playback_rejects_packets_stored_far_from_matching_stream(tmp_path: Path) -> None:
    ffmpeg = Path("C:/Program Files/Jellyfin/Server/ffmpeg.exe")
    if not ffmpeg.is_file() or not ffmpeg.with_name("ffprobe.exe").is_file():
        pytest.skip("Jellyfin FFmpeg is required for the packet layout test")

    def mux(name: str, audio_preload: str) -> Path:
        path = tmp_path / name
        subprocess.run([
            str(ffmpeg), "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=48x48:r=10:d=18",
            "-f", "lavfi", "-i", "sine=d=18", "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-c:a", "aac", "-metadata:s:a:0", "title=Filtered English (Bleep)",
            "-disposition:a:0", "default", "-max_interleave_delta", "0", "-audio_preload", audio_preload,
            str(path),
        ], check=True)
        return path

    original = mux("interleaved.mkv", "0")
    broken = mux("packets-out-of-order.mkv", "12000000")
    verify_packet_layout(ffmpeg, original)
    with pytest.raises(ValueError, match="Unsafe audio/video packet order"):
        verify_packet_layout(ffmpeg, broken)

    report = tmp_path / "timing.json"
    report.write_text(json.dumps({
        "media_path": str(original),
        "settings": {"beep_frequency": 1000},
        "interval_count": 1,
        "intervals": [{"start": 0.9, "end": 1.2}],
    }), encoding="utf-8")
    with pytest.raises(ValueError, match="Unsafe audio/video packet order"):
        verify_playback(ffmpeg, original, broken, report)

