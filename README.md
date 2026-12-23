# Jellyfin Curse Filter

> **Experimental and destructive-to-library layout:** this plugin creates a
> filtered playback copy, promotes it to the normal media filename, and keeps
> the original beside it with `.cursefilter-original` appended. Test with a
> small disposable library before using it on an irreplaceable collection.

[Installation and updates](INSTALLATION.md) | [Plugin details](plugin/Jellyfin.Plugin.CurseFilter/README.md)

This project builds a Jellyfin server plugin and a GPU-assisted preprocessing
pipeline that creates default English audio tracks with profanity replaced by a
bleep. It supports both caption-guided alignment and caption-free Whisper audio
analysis. Original media files are preserved as reversible backup files.

In `auto` mode the plugin compares English SRT sidecars and embedded English
subtitles it can extract as text. It looks in a movie's `Subs` folder when the
folder contains only one video. It skips tracks labeled as forced and prefers
the track with the most subtitle cues. A matching sidecar with a nonstandard
filename can be copied to `<video>.eng.srt` so Jellyfin can discover it.
The pipeline then uses Wav2Vec2
CTC forced alignment on the NVIDIA GPU to propose word timings. A second
pass in the Python pipeline reuses those scores and checks the alignment
within the subtitle cue. It can retime a bleep or skip a weak match. The JSON
report records what happened to each proposed bleep, including strong
first-pass matches that the check could not confirm.
When captions are unavailable, Whisper `small.en`
transcribes the first audio track with word timestamps and finds profanity
directly from the audio. Results are cached in JSON before FFmpeg creates a
separate audio file. For Jellyfin playback, the plugin uses the NVIDIA GPU to
create an H.264 High/yuv420p Matroska compatibility version. Before making it
the default, the plugin checks the tone windows in the finished audio against
the timing report. On a timing mismatch it rebuilds the track once from
the saved intervals and verifies the finished file again. The retry works
from the original audio and uses no speech model. If it still fails,
the original stays in place and the mismatch goes in the Jellyfin log.
The verifier also rejects a copy when video and filtered audio packets for the
same part of the timeline are stored too far apart. Jellyfin logs the packet
timestamps and keeps the original available for playback.
When preparing a replacement with a separate tool, run the same check on the
staged file before putting it in the library.

```powershell
.\scripts\verify_packet_layout.ps1 -MediaPath 'C:\staging\Episode.mkv'
```

Once verified, the copy takes the item's normal `.mkv` filename so Jellyfin shows one item.
The untouched source is retained with `.cursefilter-original` appended, an extension
Jellyfin ignores. Filtered audio is first/default, and the original audio remains
selectable as the next track. This avoids green-screen failures on clients whose
10-bit HEVC decoder is incompatible with the source video.

```text
work/filtered-audio/Episode.<path-hash>.filtered.eng.mka
```

The separate filtered audio file is retained privately and is not exposed as a
Jellyfin sidecar. The unmodified source video remains beside the promoted copy
under the ignored backup extension.

## Local pipeline

The checked-in defaults are:

- Automatic caption-guided or caption-free English analysis
- English subtitle discovery beside the video, in movie `Subs` folders, and in
  embedded text tracks
- GPU analysis (`cuda`)
- `facebook/wav2vec2-base-960h` alignment model
- `small.en` Whisper transcription model
- 1,000 Hz bleep
- 40 ms timing padding
- NVIDIA H.264 High/yuv420p compatibility video
- AAC-in-Matroska filtered audio, with `5.1(side)` normalized to canonical AAC
  5.1 signaling for Android TV compatibility, retained separately and embedded
  for playback

Run `scripts/process_wrexham.ps1` after installing the analysis dependencies.

Caption-free command-line use does not require a subtitle argument:

```powershell
.\.venv\Scripts\python.exe scripts\process_media.py "E:\Movies\Movie.mp4" --mode audio
```

The Jellyfin task starts ten seconds after server startup and scans both
`E:\TV Shows` and `E:\Movies` directly, so newly copied files are processed
even before Jellyfin has indexed them. Set
`AnalysisMode` to `auto` (the default), `captions`, or `audio` in the plugin XML
configuration. Non-Matroska movie sources are converted to a promoted `.mkv`;
the untouched source keeps its original extension plus `.cursefilter-original`.

## Publishing a release

The Jellyfin repository feed is [repository.json](repository.json). It is
served from GitHub after the repository is published. Build a release archive
and refresh the feed entry with:

```powershell
.\scripts\build-plugin-release.ps1
```

Then commit the generated `repository.json`, create a matching Git tag, and
push the tag. The GitHub release workflow uploads the generated archive. Full
steps are in [INSTALLATION.md](INSTALLATION.md#publishing-updates).
