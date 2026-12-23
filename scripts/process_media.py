from __future__ import annotations

import argparse
import json
import subprocess
import sys
from pathlib import Path


PROJECT_ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PROJECT_ROOT / "src"))

from curse_filter.pipeline import ProcessingOptions, process_media  # noqa: E402


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Create a word-timestamped bleep audio track")
    parser.add_argument("media", type=Path)
    parser.add_argument("captions", type=Path, nargs="?")
    parser.add_argument("--output", type=Path)
    parser.add_argument(
        "--report-dir",
        type=Path,
        default=PROJECT_ROOT / "work" / "reports",
        help="Directory for analysis reports and temporary clips",
    )
    parser.add_argument(
        "--ffmpeg",
        type=Path,
        default=Path(r"C:\Program Files\Jellyfin\Server\ffmpeg.exe"),
    )
    parser.add_argument("--report-file", type=Path, help="Explicit path for this source's timing report")
    parser.add_argument("--model", default="facebook/wav2vec2-base-960h")
    parser.add_argument("--transcription-model", default="small.en")
    parser.add_argument("--mode", default="auto", choices=("auto", "captions", "audio"))
    parser.add_argument("--device", default="cuda", choices=("cuda", "cpu"))
    analysis = parser.add_mutually_exclusive_group()
    analysis.add_argument("--dry-run", action="store_true", help="Inventory matching caption cues only")
    analysis.add_argument("--analyze-only", action="store_true", help="Write the timing report without rendering audio")
    analysis.add_argument("--verify-playback", type=Path, help="Check the finished default track against a timing report")
    analysis.add_argument("--render-from-report", action="store_true", help="Rebuild audio from the saved timings")
    return parser


def main() -> int:
    parser = build_parser()
    args = parser.parse_args()
    if args.verify_playback is not None or args.render_from_report:
        from curse_filter.verification import BleepTimingMismatch, verify_playback

        if args.report_file is None:
            parser.error("Verification and repair require --report-file")
        if args.render_from_report and args.output is None:
            parser.error("--render-from-report requires --output")
        try:
            if args.render_from_report:
                from curse_filter.repair import render_from_report

                render_from_report(args.ffmpeg, args.media, args.output, args.report_file)
            else:
                result = verify_playback(args.ffmpeg, args.media, args.verify_playback, args.report_file)
                print(json.dumps(result))
        except BleepTimingMismatch as exc:
            print(str(exc), file=sys.stderr)
            return 3
        except (KeyError, ValueError, OSError, RuntimeError, subprocess.SubprocessError) as exc:
            print(str(exc), file=sys.stderr)
            return 1
        return 0

    output = args.output or args.media.with_name(f"{args.media.stem}.default.filtered.eng.mka")
    options = ProcessingOptions(
        ffmpeg_path=args.ffmpeg,
        profanity_path=PROJECT_ROOT / "config" / "profanity.en.txt",
        model_dir=PROJECT_ROOT / ".models",
        report_dir=args.report_dir,
        model_name=args.model,
        transcription_model=args.transcription_model,
        analysis_mode=args.mode,
        device=args.device,
    )
    if args.dry_run:
        from curse_filter.pipeline import candidate_cues, load_profanity, parse_srt

        if args.captions is None:
            raise SystemExit("--dry-run requires a caption file")
        profanity = load_profanity(options.profanity_path)
        candidates = candidate_cues(parse_srt(args.captions), profanity)
        print(
            json.dumps(
                {
                    "media": str(args.media),
                    "captions": str(args.captions),
                    "candidate_cue_count": len(candidates),
                    "candidate_cues": [
                        {"index": cue.index, "start": cue.start, "end": cue.end, "text": cue.text}
                        for cue in candidates
                    ],
                },
                indent=2,
            )
        )
        return 0
    report = process_media(
        args.media, args.captions, output, options,
        render_audio=not args.analyze_only, report_path=args.report_file,
    )
    print(report)
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(errors="backslashreplace")
    raise SystemExit(main())
