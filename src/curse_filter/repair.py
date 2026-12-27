from __future__ import annotations

import subprocess
import tempfile
from pathlib import Path
from typing import BinaryIO

import numpy as np

from .pipeline import (
    _audio_stream_properties,
    _canonical_aac_layout_suffix,
    _filtered_audio_codec,
    _filtered_audio_output_args,
    _mix_channel_layout,
)
from .verification import TimingReport, load_timing_report


_SAMPLE_RATE = 48000


def _apply_tones(
    source: BinaryIO, destination: BinaryIO, channels: int, report: TimingReport
) -> None:
    windows = sorted(
        (round(start * _SAMPLE_RATE), round(end * _SAMPLE_RATE)) for start, end in report.intervals
    )
    offset = 0
    window_index = 0
    phase_step = 2 * np.pi * report.frequency / _SAMPLE_RATE
    # Match the normal renderer's FFmpeg sine amplitude.
    amplitude = 0.125 * report.volume
    while data := source.read(_SAMPLE_RATE * channels * 4):
        block = np.frombuffer(data, dtype="<f4").reshape(-1, channels).copy()
        limit = offset + len(block)
        while window_index < len(windows) and windows[window_index][0] < limit:
            start, end = windows[window_index]
            left, right = max(start, offset), min(end, limit)
            if left < right:
                samples = block[left - offset:right - offset]
                samples[:] = 0
                tone = np.sin(np.arange(left, right) * phase_step) * amplitude
                samples[:, :min(2, channels)] = tone[:, None]
            if end > limit:
                break
            window_index += 1
        destination.write(block.tobytes())
        offset = limit


def _check_process(process: subprocess.Popen, errors: BinaryIO, name: str) -> None:
    if process.wait():
        errors.seek(0)
        detail = errors.read().decode("utf-8", errors="replace").strip()
        raise RuntimeError(f"Timing repair {name} failed: {detail}")


def render_from_report(ffmpeg: Path, original: Path, output: Path, report_path: Path) -> None:
    render_audio(ffmpeg, original, output, load_timing_report(original, report_path))


def render_audio(ffmpeg: Path, original: Path, output: Path, report: TimingReport) -> None:
    source_codec, layout, channels = _audio_stream_properties(ffmpeg.with_name("ffprobe.exe"), original)
    mix_layout = _mix_channel_layout(layout, channels)
    codec = _filtered_audio_codec(source_codec, channels)
    layout_filter = _canonical_aac_layout_suffix(layout) if codec == "aac" else ""
    decode = [
        str(ffmpeg), "-nostdin", "-v", "error", "-i", str(original), "-map", "0:a:0",
        "-af", f"aresample={_SAMPLE_RATE}:first_pts=0,aformat=channel_layouts={mix_layout}",
        "-f", "f32le", "pipe:1",
    ]
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="timing-repair-", dir=output.parent) as directory:
        staged = Path(directory) / output.name
        encode = [
            str(ffmpeg), "-nostdin", "-v", "error", "-f", "f32le",
            "-sample_rate", str(_SAMPLE_RATE), "-ch_layout", mix_layout, "-i", "pipe:0",
            *(["-af", layout_filter.removeprefix(",")] if layout_filter else []),
            *_filtered_audio_output_args(codec, report.audio_bitrate), str(staged),
        ]
        with tempfile.TemporaryFile() as decode_errors, tempfile.TemporaryFile() as encode_errors:
            with (
                subprocess.Popen(decode, stdout=subprocess.PIPE, stderr=decode_errors) as decoder,
                subprocess.Popen(encode, stdin=subprocess.PIPE, stderr=encode_errors) as encoder,
            ):
                assert decoder.stdout is not None and encoder.stdin is not None
                try:
                    _apply_tones(decoder.stdout, encoder.stdin, channels, report)
                    encoder.stdin.close()
                    _check_process(decoder, decode_errors, "decode")
                    _check_process(encoder, encode_errors, "encode")
                except BrokenPipeError:
                    _check_process(encoder, encode_errors, "encode")
                    raise
                finally:
                    for process in (decoder, encoder):
                        if process.poll() is None:
                            process.kill()
        staged.replace(output)

