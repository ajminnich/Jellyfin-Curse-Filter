from __future__ import annotations

import json
import math
import subprocess
import tempfile
from dataclasses import dataclass
from pathlib import Path
from typing import Sequence

import numpy as np


_SAMPLE_RATE = 8000
_FRAME_SECONDS = 0.020
_FRAME_SAMPLES = 160
_TIMING_TOLERANCE = 0.090
_MAX_PACKET_LAG_SECONDS = 5.0
_FILTERED_TITLE = "Filtered English (Bleep)"
Window = tuple[float, float]


class BleepTimingMismatch(ValueError):
    """The report was valid, but the finished tones did not follow it."""


@dataclass(frozen=True)
class TimingReport:
    intervals: list[Window]
    frequency: float
    volume: float
    audio_bitrate: str


def _tone_measurements(samples: np.ndarray, frequency: float) -> tuple[np.ndarray, np.ndarray]:
    frame_count = len(samples) // _FRAME_SAMPLES
    frames = samples[: frame_count * _FRAME_SAMPLES].reshape(-1, _FRAME_SAMPLES)
    phase = np.arange(_FRAME_SAMPLES, dtype=np.float32) * (2 * np.pi * frequency / _SAMPLE_RATE)
    sine = np.einsum("ij,j->i", frames, np.sin(phase))
    cosine = np.einsum("ij,j->i", frames, np.cos(phase))
    projection = (sine * sine + cosine * cosine) / (_FRAME_SAMPLES / 2)
    power = np.einsum("ij,ij->i", frames, frames)
    return projection / np.maximum(power, 1e-12), np.sqrt(projection / _FRAME_SAMPLES)


def _audio_command(
    ffmpeg: Path, media: Path, window: Window | None = None
) -> list[str]:
    seek = [] if window is None else ["-ss", f"{window[0]:.3f}"]
    limit = [] if window is None else ["-t", f"{window[1] - window[0]:.3f}"]
    return [
        str(ffmpeg), "-v", "error", *seek, "-i", str(media), *limit, "-map", "0:a:0",
        "-ac", "1", "-af", f"aresample={_SAMPLE_RATE}:first_pts=0", "-f", "f32le", "-",
    ]


def _tone_windows(ffmpeg: Path, media: Path, frequency: float) -> list[Window]:
    masks = []
    # Keep stderr off the pipe so a damaged track cannot stall the audio reader.
    with tempfile.TemporaryFile() as errors:
        with subprocess.Popen(_audio_command(ffmpeg, media), stdout=subprocess.PIPE, stderr=errors) as process:
            assert process.stdout is not None
            while chunk := process.stdout.read(4 * _SAMPLE_RATE * 20):
                ratio, amplitude = _tone_measurements(np.frombuffer(chunk, dtype="<f4"), frequency)
                masks.append((ratio >= 0.88) & (amplitude >= 0.002))
            if process.wait():
                errors.seek(0)
                raise RuntimeError(errors.read().decode("utf-8", errors="replace").strip())

    if not masks:
        raise ValueError("The staged playback audio could not be decoded")
    edges = np.flatnonzero(np.diff(np.r_[False, np.concatenate(masks), False]))
    runs: list[tuple[int, int]] = []
    for start, end in edges.reshape(-1, 2):
        if runs and start - runs[-1][1] <= 1:
            runs[-1] = (runs[-1][0], int(end))
        else:
            runs.append((int(start), int(end)))
    return [
        (round(start * _FRAME_SECONDS, 3), round(end * _FRAME_SECONDS, 3))
        for start, end in runs
        if end - start >= 4
    ]


def _unmatched(windows: Sequence[Window], reference: Sequence[Window]) -> list[Window]:
    return [
        (start, end)
        for start, end in windows
        if not any(
            abs(start - other_start) <= _TIMING_TOLERANCE
            and abs(end - other_end) <= _TIMING_TOLERANCE
            and min(end, other_end) - max(start, other_start) >= 0.045
            for other_start, other_end in reference
        )
    ]


def _source_tone(
    ffmpeg: Path, original: Path, playback: Path, window: Window, frequency: float
) -> bool:
    def signature(media: Path) -> float:
        result = subprocess.run(_audio_command(ffmpeg, media, window), capture_output=True, check=True)
        ratio, amplitude = _tone_measurements(np.frombuffer(result.stdout, dtype="<f4"), frequency)
        if len(ratio) < 3 or np.mean(ratio >= 0.72) < 0.70:
            return 0.0
        return float(np.median(amplitude))

    original_amplitude = signature(original)
    return original_amplitude >= 0.002 and 0.70 <= signature(playback) / original_amplitude <= 1.40


def load_timing_report(original: Path, report_path: Path) -> TimingReport:
    report = json.loads(report_path.read_text(encoding="utf-8-sig"))
    if Path(report["media_path"]).resolve() != original.resolve():
        raise ValueError("The timing report was generated for a different source file")
    source_stat = original.stat()
    if report.get("schema_version", 0) >= 4 and (
        report["source_bytes"] != source_stat.st_size
        or report["source_mtime_ns"] != source_stat.st_mtime_ns
    ):
        raise ValueError("The source file changed after timing analysis")
    frequency = float(report["settings"]["beep_frequency"])
    if not math.isfinite(frequency) or not 0 < frequency < _SAMPLE_RATE / 2:
        raise ValueError("The report has an invalid tone frequency")
    expected = [(float(row["start"]), float(row["end"])) for row in report["intervals"]]
    if not expected or len(expected) != report["interval_count"] or any(
        not math.isfinite(start) or not math.isfinite(end) or not 0 <= start < end
        for start, end in expected
    ):
        raise ValueError("The report has no valid set of bleep intervals")

    volume = float(report["settings"].get("beep_volume", 0.20))
    if not math.isfinite(volume) or not 0 < volume <= 1:
        raise ValueError("The report has an invalid tone volume")
    return TimingReport(expected, frequency, volume, report["settings"].get("audio_bitrate", "192k"))


def _playback_streams(ffprobe: Path, playback: Path) -> tuple[dict | None, dict | None]:
    probe = subprocess.run(
        [
            str(ffprobe), "-v", "error",
            "-show_entries", "stream=index,codec_type:stream_tags=title:stream_disposition=default",
            "-of", "json", str(playback),
        ],
        capture_output=True,
        check=True,
    )
    streams = json.loads(probe.stdout)["streams"]
    video = next((stream for stream in streams if stream["codec_type"] == "video"), None)
    audio = next((stream for stream in streams if stream["codec_type"] == "audio"), None)
    return video, audio


def _check_packet_order(ffprobe: Path, playback: Path, video_index: int, audio_index: int) -> None:
    video, audio = str(video_index), str(audio_index)
    latest: dict[str, float] = {}
    command = [
        str(ffprobe), "-v", "error", "-show_packets", "-show_entries", "packet=stream_index,pts_time",
        "-of", "csv=p=0", str(playback),
    ]
    with tempfile.TemporaryFile() as errors:
        with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=errors, text=True) as process:
            assert process.stdout is not None
            try:
                for line in process.stdout:
                    fields = line.rstrip().split(",", 2)
                    if len(fields) < 2 or fields[0] not in (video, audio) or fields[1] == "N/A":
                        continue
                    stream, packet_time = fields[:2]
                    timestamp = float(packet_time)
                    if not math.isfinite(timestamp):
                        raise ValueError("The staged playback has an invalid packet timestamp")
                    other = audio if stream == video else video
                    other_time = latest.get(other)
                    # Check the arriving packet against packets already read from the other stream.
                    # This tolerates genuine gaps and tracks with different start or end times.
                    if other_time is not None and other_time - timestamp > _MAX_PACKET_LAG_SECONDS:
                        kind = "Video" if stream == video else "Filtered audio"
                        raise ValueError(
                            f"Unsafe audio/video packet order: {kind} at {timestamp:.2f}s was stored "
                            f"after the other stream reached {other_time:.2f}s."
                        )
                    latest[stream] = max(timestamp, latest.get(stream, timestamp))

                exit_code = process.wait()
                errors.seek(0)
                details = errors.read().decode("utf-8", errors="replace").strip()
                if exit_code or details:
                    raise RuntimeError(f"Could not read staged playback packets: {details or exit_code}")
            finally:
                if process.poll() is None:
                    process.kill()

    if len(latest) != 2:
        raise ValueError("The staged playback must contain timestamped video and audio packets")


def verify_packet_layout(ffmpeg: Path, playback: Path) -> None:
    ffprobe = ffmpeg.with_name("ffprobe.exe")
    video, audio = _playback_streams(ffprobe, playback)
    if video is None or audio is None:
        raise ValueError("The staged playback must contain a video stream and an audio stream")
    _check_packet_order(ffprobe, playback, video["index"], audio["index"])


def verify_playback(
    ffmpeg: Path, original: Path, playback: Path, report_path: Path
) -> dict[str, int]:
    report = load_timing_report(original, report_path)
    expected = report.intervals
    frequency = report.frequency
    ffprobe = ffmpeg.with_name("ffprobe.exe")
    video, audio = _playback_streams(ffprobe, playback)
    if audio is None or (
        audio.get("tags", {}).get("title", "").casefold() != _FILTERED_TITLE.casefold()
        or not audio.get("disposition", {}).get("default")
    ):
        raise ValueError("The first audio stream must be the default filtered track")
    if video is not None:
        _check_packet_order(ffprobe, playback, video["index"], audio["index"])

    actual = _tone_windows(ffmpeg, playback, frequency)
    missing = _unmatched(expected, actual)
    extra = _unmatched(actual, expected)
    source_tones = [window for window in extra if _source_tone(ffmpeg, original, playback, window, frequency)]
    unexplained = [window for window in extra if window not in source_tones]
    if missing or unexplained:
        raise BleepTimingMismatch(
            f"Bleep timing mismatch. {len(missing)} missing or mistimed intervals {missing[:5]}, "
            f"{len(unexplained)} unexpected tones {unexplained[:5]}."
        )

    return {"verified_bleeps": len(expected), "source_tone_windows_preserved": len(source_tones)}

