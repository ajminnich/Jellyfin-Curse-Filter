from __future__ import annotations

import argparse
import subprocess
import sys
from pathlib import Path


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from curse_filter.verification import verify_packet_layout  # noqa: E402


def main() -> int:
    parser = argparse.ArgumentParser(description="Check that audio and video packets are stored together")
    parser.add_argument("media", type=Path)
    parser.add_argument("--ffmpeg", type=Path, default=Path(r"C:\Program Files\Jellyfin\Server\ffmpeg.exe"))
    args = parser.parse_args()
    try:
        verify_packet_layout(args.ffmpeg, args.media)
    except (ValueError, OSError, RuntimeError, subprocess.SubprocessError) as exc:
        print(str(exc), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
