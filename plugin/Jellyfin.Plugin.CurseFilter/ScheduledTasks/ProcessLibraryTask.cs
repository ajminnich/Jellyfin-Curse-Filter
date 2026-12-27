using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.CurseFilter.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CurseFilter.ScheduledTasks;

/// <summary>Creates profanity-filtered audio for every supported item in the configured library.</summary>
public sealed class ProcessLibraryTask : IScheduledTask
{
    private const string FilteredTrackTitle = "Filtered English (Bleep)";
    private const string CaptionSelectionRevision = "4";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".ts", ".m2ts", ".webm"
    };

    private static readonly HashSet<string> LanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .SelectMany(culture => new[] { culture.TwoLetterISOLanguageName, culture.ThreeLetterISOLanguageName })
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ProcessLibraryTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="ProcessLibraryTask"/> class.</summary>
    public ProcessLibraryTask(ILibraryManager libraryManager, ILogger<ProcessLibraryTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Create profanity-filtered audio";

    /// <inheritdoc />
    public string Key => "CurseFilterProcessLibrary";

    /// <inheritdoc />
    public string Description => "Analyzes captions or audio and installs a playback-safe default bleeped audio track.";

    /// <inheritdoc />
    public string Category => "Curse Filter";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.StartupTrigger,
            IntervalTicks = TimeSpan.FromSeconds(10).Ticks
        };
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        PluginConfiguration configuration = Plugin.Instance?.Configuration
            ?? throw new InvalidOperationException("Curse Filter configuration is unavailable.");
        if (!configuration.Enabled)
        {
            _logger.LogInformation("Curse Filter library processing is disabled.");
            progress.Report(100);
            return;
        }

        ValidateConfiguration(configuration);
        Directory.CreateDirectory(configuration.CaptionCachePath);
        Directory.CreateDirectory(configuration.FilteredAudioCachePath);
        Directory.CreateDirectory(configuration.ReportCachePath);
        string[] configuredRoots = GetConfiguredRoots(configuration)
            .Where(Directory.Exists)
            .ToArray();

        string[] candidates = DiscoverCandidatePaths(configuredRoots);
        string promotionRefreshMarker = Path.Combine(
            configuration.FilteredAudioCachePath,
            ".promotion-index-refreshed");
        bool needsPromotionIndexRefresh = !File.Exists(promotionRefreshMarker)
            && candidates.Any(path => File.Exists(path + ".cursefilter-original"));

        _logger.LogInformation(
            "Curse Filter found {Count} video items under {Roots}.",
            candidates.Length,
            string.Join("; ", configuredRoots));
        if (candidates.Length == 0)
        {
            progress.Report(100);
            return;
        }

        bool createdAny = false;
        for (int index = 0; index < candidates.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string mediaPath = candidates[index];
            try
            {
                createdAny |= await ProcessItemAsync(mediaPath, configuration, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Curse Filter failed for {Path}; processing will continue.", mediaPath);
            }

            progress.Report((index + 1) * 100.0 / candidates.Length);
        }

        if (createdAny || needsPromotionIndexRefresh)
        {
            _logger.LogInformation("Curse Filter changed promoted media; queueing a Jellyfin library scan.");
            _libraryManager.QueueLibraryScan();
            if (needsPromotionIndexRefresh)
            {
                File.WriteAllText(promotionRefreshMarker, DateTimeOffset.UtcNow.ToString("O"));
            }
        }
    }

    private static string[] DiscoverCandidatePaths(IEnumerable<string> configuredRoots)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false
        };

        return configuredRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*", options)
                .Where(path => IsCandidate(path, root)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsCandidate(string? path, string configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || !VideoExtensions.Contains(Path.GetExtension(path)))
        {
            return false;
        }

        if (Path.GetFileNameWithoutExtension(path).EndsWith(" - Filtered", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".cursefilter.partial.mkv", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string fullPath = Path.GetFullPath(path);
        return fullPath.Equals(configuredRoot, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(configuredRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateConfiguration(PluginConfiguration configuration)
    {
        string[] requiredFiles =
        {
            configuration.PythonPath,
            configuration.PipelineScriptPath,
            configuration.FfmpegPath
        };
        foreach (string path in requiredFiles)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Curse Filter dependency was not found.", path);
            }
        }

        if (!new[] { "auto", "captions", "audio" }.Contains(
                configuration.AnalysisMode,
                StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Unsupported analysis mode '{configuration.AnalysisMode}'. Use auto, captions, or audio.");
        }

        string[] roots = GetConfiguredRoots(configuration);
        if (roots.Length == 0 || !roots.Any(Directory.Exists))
        {
            throw new DirectoryNotFoundException(
                $"No configured media root exists: {string.Join("; ", roots)}");
        }
    }

    private static string[] GetConfiguredRoots(PluginConfiguration configuration)
    {
        return new[] { configuration.MediaRoot, configuration.MovieMediaRoot }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<bool> ProcessItemAsync(
        string mediaPath,
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(mediaPath)
            ?? throw new InvalidOperationException($"Media item has no parent directory: {mediaPath}");
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string ffprobePath = Path.Combine(
            Path.GetDirectoryName(configuration.FfmpegPath) ?? string.Empty,
            "ffprobe.exe");
        string? localCaptionPath = null;
        bool createdJellyfinSidecar = false;
        bool sidecarNeedsLibraryRefresh = false;
        if (!configuration.AnalysisMode.Equals("audio", StringComparison.OrdinalIgnoreCase))
        {
            localCaptionPath = FindLocalCaptionSidecar(mediaPath, out createdJellyfinSidecar);
            if (localCaptionPath is not null)
            {
                sidecarNeedsLibraryRefresh = MarkSidecarForJellyfinRefresh(
                    mediaPath,
                    localCaptionPath,
                    configuration.FilteredAudioCachePath);
                if (createdJellyfinSidecar)
                {
                    _logger.LogInformation("Created Jellyfin-compatible subtitle sidecar {CaptionPath}.", localCaptionPath);
                }

                _logger.LogInformation("Using local subtitle sidecar {CaptionPath} for {Path}.", localCaptionPath, mediaPath);
            }
        }

        if (await HasFilteredTrackAsync(mediaPath, ffprobePath, cancellationToken).ConfigureAwait(false)
            && await HasCompatibleVideoAsync(mediaPath, ffprobePath, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("The library copy is already filtered and playback-compatible: {Path}.", mediaPath);
            return sidecarNeedsLibraryRefresh;
        }

        string playbackPath = Path.Combine(directory, $"{stem} - Filtered.mkv");
        string promotedPath = Path.Combine(directory, $"{stem}.mkv");
        bool hasPlaybackCandidate = File.Exists(playbackPath);
        if (hasPlaybackCandidate
            && (!await HasFilteredTrackAsync(playbackPath, ffprobePath, cancellationToken).ConfigureAwait(false)
                || !await HasCompatibleVideoAsync(playbackPath, ffprobePath, cancellationToken).ConfigureAwait(false)))
        {
            throw new IOException($"Refusing to replace an existing non-filtered media file: {playbackPath}");
        }

        string cacheSuffix = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(mediaPath))))
            .Substring(0, 12)
            .ToLowerInvariant();
        string outputPath = Path.Combine(
            configuration.FilteredAudioCachePath,
            $"{stem}.{cacheSuffix}.filtered.eng.mka");
        string cleanMarkerPath = outputPath + ".clean";
        string analysisMarkerPath = outputPath + ".analysis";
        string reportPath = Path.Combine(configuration.ReportCachePath, $"{stem}.{cacheSuffix}.censor.json");

        string? captionPath = null;
        string selectedMode = configuration.AnalysisMode.ToLowerInvariant();
        if (selectedMode != "audio")
        {
            var source = new FileInfo(mediaPath);
            string sourceRevision = $"{source.Length:x}-{source.LastWriteTimeUtc.Ticks:x}";
            string candidateCaptionPath = Path.Combine(
                configuration.CaptionCachePath,
                $"{stem}.{cacheSuffix}.{sourceRevision}.eng.v{CaptionSelectionRevision}.srt");
            bool hasEmbeddedCaption = File.Exists(candidateCaptionPath)
                || await ExtractCaptionAsync(
                    mediaPath,
                    candidateCaptionPath,
                    configuration.FfmpegPath,
                    ffprobePath,
                    cancellationToken).ConfigureAwait(false);
            captionPath = localCaptionPath;
            if (hasEmbeddedCaption && (captionPath is null || CountCaptionCues(candidateCaptionPath) > CountCaptionCues(captionPath)))
            {
                captionPath = candidateCaptionPath;
            }

            if (captionPath is not null)
            {
                selectedMode = "captions";
                _logger.LogDebug("Selected {CaptionPath} for profanity analysis of {Path}.", captionPath, mediaPath);
            }
            else if (selectedMode == "captions")
            {
                _logger.LogWarning("No usable English caption track was found for {Path}; skipping caption mode.", mediaPath);
                return sidecarNeedsLibraryRefresh;
            }
            else
            {
                selectedMode = "audio";
                _logger.LogInformation(
                    "No usable English captions were found for {Path}; using caption-free audio analysis.",
                    mediaPath);
            }
        }

        string analysisSignature = GetAnalysisSignature(mediaPath, configuration, selectedMode, captionPath);
        if (!configuration.OverwriteExisting && MarkerMatches(cleanMarkerPath, analysisSignature))
        {
            _logger.LogDebug("A current clean analysis already exists for {Path}.", mediaPath);
            return sidecarNeedsLibraryRefresh;
        }

        if (configuration.OverwriteExisting || !File.Exists(outputPath) || !File.Exists(reportPath)
            || !MarkerMatches(analysisMarkerPath, analysisSignature))
        {
            File.Delete(analysisMarkerPath);
            File.Delete(cleanMarkerPath);
            _logger.LogInformation("Creating filtered audio for {Path} in {Mode} mode.", mediaPath, selectedMode);
            if (!await AnalyzeForPlaybackAsync(
                    mediaPath, captionPath, selectedMode, outputPath, reportPath, configuration, cancellationToken)
                .ConfigureAwait(false))
            {
                File.WriteAllText(cleanMarkerPath, analysisSignature);
                _logger.LogInformation("No configured profanity was detected in {Path}; no filtered copy is needed.", mediaPath);
                return sidecarNeedsLibraryRefresh;
            }

            File.WriteAllText(analysisMarkerPath, analysisSignature);
        }

        string? repairedPlayback = null;
        try
        {
            try
            {
                if (hasPlaybackCandidate)
                {
                    await VerifyBleepTimingAsync(mediaPath, playbackPath, reportPath, configuration, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await InstallPlaybackSafeTrackAsync(
                        mediaPath, outputPath, playbackPath, reportPath, configuration, ffprobePath, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (BleepTimingException exception)
            {
                _logger.LogWarning(
                    "Bleep timing check failed for {Path}. Rebuilding from the saved timings. {Detail}",
                    mediaPath, exception.Message);
                repairedPlayback = Path.Combine(directory, $".{stem}.{Guid.NewGuid():N}.cursefilter.partial.mkv");
                await RepairPlaybackAsync(
                    mediaPath, outputPath, repairedPlayback, reportPath, configuration, ffprobePath, cancellationToken)
                    .ConfigureAwait(false);
                _logger.LogInformation("The rebuilt bleep track passed verification for {Path}.", mediaPath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!analysisSignature.Equals(
                    GetAnalysisSignature(mediaPath, configuration, selectedMode, captionPath), StringComparison.Ordinal))
            {
                throw new IOException("The source or analysis settings changed before promotion.");
            }

            string? rejectedPlayback = null;
            if (repairedPlayback is not null && hasPlaybackCandidate)
            {
                rejectedPlayback = playbackPath + $".{Guid.NewGuid():N}.cursefilter-unverified";
                File.Move(playbackPath, rejectedPlayback);
            }

            try
            {
                PromoteFilteredVersion(mediaPath, repairedPlayback ?? playbackPath, promotedPath);
            }
            catch
            {
                if (rejectedPlayback is not null)
                {
                    File.Move(rejectedPlayback, playbackPath);
                }

                throw;
            }
        }
        catch (InvalidDataException)
        {
            File.Delete(analysisMarkerPath);
            throw;
        }
        finally
        {
            if (repairedPlayback is not null)
            {
                File.Delete(repairedPlayback);
            }
        }

        ArchiveLegacySidecar(mediaPath, configuration.FilteredAudioCachePath);
        _logger.LogInformation("Verified and promoted bleeped playback for {Path}.", mediaPath);
        return true;
    }

    private static bool MarkerMatches(string path, string signature)
        => File.Exists(path) && File.ReadAllText(path).Equals(signature, StringComparison.Ordinal);

    private static async Task<bool> AnalyzeForPlaybackAsync(
        string mediaPath,
        string? captionPath,
        string selectedMode,
        string outputPath,
        string reportPath,
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        string temporaryAudio = outputPath + $".{Guid.NewGuid():N}.partial.mka";
        string temporaryReport = reportPath + $".{Guid.NewGuid():N}.partial";
        try
        {
            var arguments = new List<string> { configuration.PipelineScriptPath, mediaPath };
            if (captionPath is not null)
            {
                arguments.Add(captionPath);
            }

            arguments.AddRange(new[]
            {
                "--output", temporaryAudio,
                "--ffmpeg", configuration.FfmpegPath,
                "--device", configuration.AnalysisDevice,
                "--model", configuration.AlignmentModel,
                "--mode", selectedMode,
                "--transcription-model", configuration.TranscriptionModel,
                "--report-dir", configuration.ReportCachePath,
                "--report-file", temporaryReport
            });
            ProcessResult result = await RunProcessAsync(configuration.PythonPath, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"Analysis process exited with {result.ExitCode}: {result.Error}");
            }

            JsonNode report = JsonNode.Parse(File.ReadAllText(temporaryReport))
                ?? throw new InvalidDataException("The timing report is empty.");
            int intervalCount = report["interval_count"]?.GetValue<int>()
                ?? throw new InvalidDataException("The timing report is missing its interval count.");
            if (intervalCount < 0 || (intervalCount > 0) != File.Exists(temporaryAudio))
            {
                throw new InvalidDataException("The analysis report and rendered audio disagree.");
            }

            if (intervalCount > 0)
            {
                File.Move(temporaryAudio, outputPath, true);
            }

            report["output_path"] = Path.GetFullPath(outputPath);
            File.WriteAllText(temporaryReport, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryReport, reportPath, true);
            return intervalCount > 0;
        }
        finally
        {
            File.Delete(temporaryAudio);
            File.Delete(temporaryReport);
        }
    }

    private static async Task RepairPlaybackAsync(
        string mediaPath,
        string outputPath,
        string playbackPath,
        string reportPath,
        PluginConfiguration configuration,
        string ffprobePath,
        CancellationToken cancellationToken)
    {
        string temporaryAudio = outputPath + $".{Guid.NewGuid():N}.repair.mka";
        try
        {
            var arguments = new[]
            {
                configuration.PipelineScriptPath, mediaPath,
                "--render-from-report", "--report-file", reportPath,
                "--ffmpeg", configuration.FfmpegPath, "--output", temporaryAudio
            };
            ProcessResult result = await RunProcessAsync(configuration.PythonPath, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new IOException($"Could not rebuild the bleep track from the saved timings: {result.Error.Trim()}");
            }

            await InstallPlaybackSafeTrackAsync(
                mediaPath, temporaryAudio, playbackPath, reportPath, configuration, ffprobePath, cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporaryAudio, outputPath, true);
        }
        finally
        {
            File.Delete(temporaryAudio);
        }
    }

    private static async Task VerifyBleepTimingAsync(
        string mediaPath,
        string playbackPath,
        string reportPath,
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            configuration.PipelineScriptPath, mediaPath,
            "--verify-playback", playbackPath,
            "--report-file", reportPath,
            "--ffmpeg", configuration.FfmpegPath
        };
        ProcessResult result = await RunProcessAsync(configuration.PythonPath, arguments, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode == 3)
        {
            throw new BleepTimingException(result.Error.Trim());
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidDataException($"Playback could not be checked: {result.Error.Trim()}");
        }
    }

    private static string GetAnalysisSignature(
        string mediaPath,
        PluginConfiguration configuration,
        string selectedMode,
        string? captionPath)
    {
        var media = new FileInfo(mediaPath);
        var pipeline = new FileInfo(Path.GetFullPath(configuration.PipelineScriptPath));
        string projectRoot = Path.GetDirectoryName(pipeline.DirectoryName!)!;
        var analysis = new FileInfo(Path.Combine(projectRoot, "src", "curse_filter", "pipeline.py"));
        var profanity = new FileInfo(Path.Combine(projectRoot, "config", "profanity.en.txt"));
        var caption = captionPath is not null && File.Exists(captionPath)
            ? new FileInfo(captionPath)
            : null;
        return string.Join(
            "|",
            media.Length,
            media.LastWriteTimeUtc.Ticks,
            pipeline.LastWriteTimeUtc.Ticks,
            analysis.LastWriteTimeUtc.Ticks,
            profanity.LastWriteTimeUtc.Ticks,
            selectedMode,
            configuration.AlignmentModel,
            configuration.TranscriptionModel,
            $"caption-selection-v{CaptionSelectionRevision}",
            caption?.FullName ?? string.Empty,
            caption?.Length ?? 0,
            caption?.LastWriteTimeUtc.Ticks ?? 0);
    }

    private static void PromoteFilteredVersion(string mediaPath, string playbackPath, string promotedPath)
    {
        string backupPath = mediaPath + ".cursefilter-original";
        if (File.Exists(backupPath))
        {
            throw new IOException($"Refusing to replace the existing original-media backup: {backupPath}");
        }

        if (!mediaPath.Equals(promotedPath, StringComparison.OrdinalIgnoreCase) && File.Exists(promotedPath))
        {
            throw new IOException($"Refusing to replace an existing Matroska media file: {promotedPath}");
        }

        File.Move(mediaPath, backupPath);
        try
        {
            File.Move(playbackPath, promotedPath);
        }
        catch
        {
            File.Move(backupPath, mediaPath);
            throw;
        }
    }

    private static async Task<bool> HasFilteredTrackAsync(
        string mediaPath,
        string ffprobePath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(ffprobePath))
        {
            throw new FileNotFoundException("FFprobe was not found beside FFmpeg.", ffprobePath);
        }

        var arguments = new[]
        {
            "-v", "error",
            "-select_streams", "a:0",
            "-show_entries", "stream_tags=title",
            "-of", "default=noprint_wrappers=1:nokey=1",
            mediaPath
        };
        ProcessResult result = await RunProcessAsync(ffprobePath, arguments, cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0
            && result.Output.Trim().Equals(FilteredTrackTitle, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task InstallPlaybackSafeTrackAsync(
        string mediaPath,
        string filteredAudioPath,
        string playbackPath,
        string reportPath,
        PluginConfiguration configuration,
        string ffprobePath,
        CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(mediaPath)
            ?? throw new InvalidOperationException($"Media item has no parent directory: {mediaPath}");
        string temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileNameWithoutExtension(mediaPath)}.{Guid.NewGuid():N}.cursefilter.partial.mkv");
        string ffmpegPath = configuration.FfmpegPath;
        try
        {
            bool copyCompatibleVideo = await HasCompatibleVideoAsync(
                mediaPath,
                ffprobePath,
                cancellationToken).ConfigureAwait(false);
            var arguments = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-y"
            };
            if (!copyCompatibleVideo)
            {
                arguments.AddRange(new[]
                {
                    "-hwaccel", "cuda",
                    "-hwaccel_output_format", "cuda"
                });
            }

            arguments.AddRange(new[]
            {
                "-i", mediaPath,
                "-i", filteredAudioPath,
                "-map", "0:v:0",
                "-map", "1:a:0",
                "-map", "0:a?",
                "-map", "0:s?",
                "-map", "0:t?",
                "-map_metadata", "0",
                "-map_chapters", "0"
            });
            if (copyCompatibleVideo)
            {
                arguments.AddRange(new[] { "-c:v", "copy" });
            }
            else
            {
                arguments.AddRange(new[]
                {
                    "-vf", "scale_cuda=1920:-2:format=nv12",
                    "-c:v", "h264_nvenc",
                    "-preset", "p3",
                    "-tune", "hq",
                    "-rc", "vbr",
                    "-cq", "22",
                    "-b:v", "0",
                    "-maxrate", "6M",
                    "-bufsize", "12M",
                    "-spatial-aq", "1",
                    "-temporal-aq", "1",
                    "-rc-lookahead", "12",
                    "-profile:v", "high",
                    "-level:v", "4.1",
                    "-fps_mode", "passthrough"
                });
            }

            arguments.AddRange(new[]
            {
                "-c:a", "copy",
                "-c:s", "copy",
                "-c:t", "copy",
                // Wait for audio packets while the video encoder buffers its first frames.
                "-max_interleave_delta", "0",
                "-metadata:s:a:0", "language=eng",
                "-metadata:s:a:0", $"title={FilteredTrackTitle}",
                "-metadata:s:a:1", "title=Original English",
                "-disposition:a", "0",
                "-disposition:a:0", "default",
                temporaryPath
            });
            ProcessResult result = await RunProcessAsync(ffmpegPath, arguments, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"Playback-safe remux exited with {result.ExitCode}: {result.Error}");
            }

            if (!await HasFilteredTrackAsync(temporaryPath, ffprobePath, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "The remuxed file did not contain the filtered track as its first audio stream.");
            }

            if (!await HasCompatibleVideoAsync(temporaryPath, ffprobePath, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "The generated file did not contain H.264 yuv420p compatibility video.");
            }

            await VerifyBleepTimingAsync(mediaPath, temporaryPath, reportPath, configuration, cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporaryPath, playbackPath);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<bool> HasCompatibleVideoAsync(
        string mediaPath,
        string ffprobePath,
        CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=codec_name,pix_fmt",
            "-of", "default=noprint_wrappers=1",
            mediaPath
        };
        ProcessResult result = await RunProcessAsync(ffprobePath, arguments, cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0
            && result.Output.Contains("codec_name=h264", StringComparison.OrdinalIgnoreCase)
            && result.Output.Contains("pix_fmt=yuv420p", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ArchiveLegacySidecar(string mediaPath, string cachePath)
    {
        string directory = Path.GetDirectoryName(mediaPath)
            ?? throw new InvalidOperationException($"Media item has no parent directory: {mediaPath}");
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string legacyPath = Path.Combine(directory, $"{stem}.default.filtered.eng.mka");
        if (!File.Exists(legacyPath))
        {
            return false;
        }

        Directory.CreateDirectory(cachePath);
        string archivePath = Path.Combine(cachePath, Path.GetFileName(legacyPath));
        File.Move(legacyPath, archivePath, true);
        return true;
    }

    private static bool MarkSidecarForJellyfinRefresh(
        string mediaPath,
        string captionPath,
        string cachePath)
    {
        Directory.CreateDirectory(cachePath);
        string cacheSuffix = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(mediaPath))))
            .Substring(0, 12)
            .ToLowerInvariant();
        string markerPath = Path.Combine(
            cachePath,
            $"{Path.GetFileNameWithoutExtension(mediaPath)}.{cacheSuffix}.subtitle-indexed");
        var caption = new FileInfo(captionPath);
        string signature = string.Join(
            "|",
            caption.FullName,
            caption.Length,
            caption.LastWriteTimeUtc.Ticks);
        if (File.Exists(markerPath)
            && File.ReadAllText(markerPath).Equals(signature, StringComparison.Ordinal))
        {
            return false;
        }

        File.WriteAllText(markerPath, signature);
        return true;
    }

    private static string? FindLocalCaptionSidecar(string mediaPath, out bool createdJellyfinSidecar)
    {
        createdJellyfinSidecar = false;
        string directory = Path.GetDirectoryName(mediaPath)
            ?? throw new InvalidOperationException($"Media item has no parent directory: {mediaPath}");
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string canonicalPath = Path.Combine(directory, $"{stem}.eng.srt");
        string[] subtitleFiles = Directory.GetFiles(directory, "*.srt", SearchOption.TopDirectoryOnly);
        bool hasSingleVideo = Directory.EnumerateFiles(directory)
            .Count(path => VideoExtensions.Contains(Path.GetExtension(path))) == 1;
        Match episodeMatch = Regex.Match(stem, @"S\d{1,2}E\d{1,3}", RegexOptions.IgnoreCase);
        string? episodeToken = episodeMatch.Success ? episodeMatch.Value : null;
        var localCandidates = subtitleFiles
            .Select(path => new
            {
                Path = path,
                Score = ScoreCaptionSidecar(path, stem, episodeToken, subtitleFiles.Length, hasSingleVideo)
            })
            .Where(candidate => candidate.Score >= 0);

        string subsDirectory = Path.Combine(directory, "Subs");
        var bundledCandidates = hasSingleVideo && Directory.Exists(subsDirectory)
            ? Directory.EnumerateFiles(subsDirectory, "*.srt")
                .Where(path => HasEnglishSubtitleLabel(Path.GetFileNameWithoutExtension(path)))
                .Select(path => new { Path = path, Score = 0 })
            : [];

        var candidates = localCandidates.Concat(bundledCandidates)
            .Where(candidate => !IsPartialSubtitle(SubtitleLabel(candidate.Path, stem)))
            .Select(candidate => new
            {
                candidate.Path,
                candidate.Score,
                CueCount = CountCaptionCues(candidate.Path),
            })
            .Where(candidate => candidate.CueCount > 0)
            .OrderByDescending(candidate => candidate.CueCount)
            .ThenByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        string selectedPath = candidates[0].Path;
        string selectedName = Path.GetFileNameWithoutExtension(selectedPath);
        bool alreadyJellyfinNamed = selectedName.Equals(stem, StringComparison.OrdinalIgnoreCase)
            || selectedName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
        if (alreadyJellyfinNamed || File.Exists(canonicalPath))
        {
            return selectedPath;
        }

        File.Copy(selectedPath, canonicalPath, false);
        createdJellyfinSidecar = true;
        return canonicalPath;
    }

    private static bool HasEnglishSubtitleLabel(string name)
    {
        return Regex.IsMatch(name, @"(^|[. _-])(eng|en|english)([. _-]|$)", RegexOptions.IgnoreCase);
    }

    private static string SubtitleLabel(string path, string mediaStem)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.Equals(mediaStem, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return name.StartsWith(mediaStem + ".", StringComparison.OrdinalIgnoreCase)
            ? name[(mediaStem.Length + 1)..]
            : name;
    }

    private static bool IsPartialSubtitle(string label)
    {
        return Regex.IsMatch(label, @"(^|[. _-])(forced|signs|songs|commentary)([. _-]|$)", RegexOptions.IgnoreCase);
    }

    private static int ScoreCaptionSidecar(
        string captionPath,
        string mediaStem,
        string? episodeToken,
        int subtitleCount,
        bool hasSingleVideo)
    {
        string captionStem = Path.GetFileNameWithoutExtension(captionPath);
        string label = SubtitleLabel(captionPath, mediaStem);
        bool isEnglish = HasEnglishSubtitleLabel(label);
        string firstTag = Regex.Split(label, @"[. _-]", RegexOptions.None)[0];
        if (!isEnglish && LanguageCodes.Contains(firstTag))
        {
            return -1;
        }

        int score;
        if (captionStem.Equals($"{mediaStem}.eng", StringComparison.OrdinalIgnoreCase))
        {
            score = 1000;
        }
        else if (captionStem.Equals($"{mediaStem}.en", StringComparison.OrdinalIgnoreCase))
        {
            score = 990;
        }
        else if (captionStem.Equals(mediaStem, StringComparison.OrdinalIgnoreCase))
        {
            score = 980;
        }
        else if (captionStem.StartsWith(mediaStem + ".", StringComparison.OrdinalIgnoreCase))
        {
            score = 900;
        }
        else if (episodeToken is not null
            && captionStem.Contains(episodeToken, StringComparison.OrdinalIgnoreCase))
        {
            score = 700;
        }
        else if (hasSingleVideo && isEnglish)
        {
            score = 600;
        }
        else if (subtitleCount == 1)
        {
            score = 500;
        }
        else
        {
            return -1;
        }

        if (isEnglish)
        {
            score += 40;
        }

        return score;
    }

    private static async Task<bool> ExtractCaptionAsync(
        string mediaPath,
        string captionPath,
        string ffmpegPath,
        string ffprobePath,
        CancellationToken cancellationToken)
    {
        int[] streamIndexes = await SelectEmbeddedEnglishCaptionsAsync(
            mediaPath,
            ffprobePath,
            cancellationToken).ConfigureAwait(false);

        string temporaryPath = captionPath + ".partial.srt";
        string bestPath = captionPath + ".best.srt";
        int bestCueCount = 0;
        try
        {
            foreach (int streamIndex in streamIndexes)
            {
                var arguments = new[]
                {
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-i", mediaPath,
                    "-map", $"0:{streamIndex}",
                    "-c:s", "srt",
                    temporaryPath
                };
                ProcessResult result = await RunProcessAsync(ffmpegPath, arguments, cancellationToken).ConfigureAwait(false);
                if (result.ExitCode == 0 && File.Exists(temporaryPath))
                {
                    int cueCount = CountCaptionCues(temporaryPath);
                    if (cueCount > bestCueCount)
                    {
                        File.Move(temporaryPath, bestPath, true);
                        bestCueCount = cueCount;
                    }
                }

                File.Delete(temporaryPath);
            }

            if (bestCueCount == 0)
            {
                return false;
            }

            File.Move(bestPath, captionPath, true);
            return true;
        }
        finally
        {
            File.Delete(temporaryPath);
            File.Delete(bestPath);
        }
    }

    private static int CountCaptionCues(string path)
    {
        return File.ReadLines(path).Count(line => line.Contains(" --> ", StringComparison.Ordinal));
    }

    private static async Task<int[]> SelectEmbeddedEnglishCaptionsAsync(
        string mediaPath,
        string ffprobePath,
        CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            "-v", "error",
            "-select_streams", "s",
            "-show_entries", "stream=index:stream_tags=language,title:stream_disposition=forced,hearing_impaired",
            "-of", "json",
            mediaPath
        };
        ProcessResult result = await RunProcessAsync(ffprobePath, arguments, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            return [];
        }

        using JsonDocument document = JsonDocument.Parse(result.Output);
        if (!document.RootElement.TryGetProperty("streams", out JsonElement streams))
        {
            return [];
        }

        var candidates = new List<(int Index, int Score)>();
        foreach (JsonElement stream in streams.EnumerateArray())
        {
            if (!stream.TryGetProperty("index", out JsonElement indexElement))
            {
                continue;
            }

            string language = string.Empty;
            string title = string.Empty;
            if (stream.TryGetProperty("tags", out JsonElement tags))
            {
                if (tags.TryGetProperty("language", out JsonElement languageElement))
                {
                    language = languageElement.GetString() ?? string.Empty;
                }

                if (tags.TryGetProperty("title", out JsonElement titleElement))
                {
                    title = titleElement.GetString() ?? string.Empty;
                }
            }

            bool isEnglish = language.Equals("eng", StringComparison.OrdinalIgnoreCase)
                || language.Equals("en", StringComparison.OrdinalIgnoreCase)
                || language.Equals("english", StringComparison.OrdinalIgnoreCase);
            if (!isEnglish)
            {
                continue;
            }

            int forced = 0;
            int hearingImpaired = 0;
            if (stream.TryGetProperty("disposition", out JsonElement disposition))
            {
                if (disposition.TryGetProperty("forced", out JsonElement forcedElement))
                {
                    forced = forcedElement.GetInt32();
                }

                if (disposition.TryGetProperty("hearing_impaired", out JsonElement hearingElement))
                {
                    hearingImpaired = hearingElement.GetInt32();
                }
            }

            if (forced != 0 || IsPartialSubtitle(title))
            {
                continue;
            }

            int score = 100;
            if (hearingImpaired != 0
                || title.Contains("sdh", StringComparison.OrdinalIgnoreCase)
                || title.Contains("hearing", StringComparison.OrdinalIgnoreCase))
            {
                score += 20;
            }

            candidates.Add((indexElement.GetInt32(), score));
        }

        return candidates
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Index)
            .Select(candidate => candidate.Index)
            .ToArray();
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {executable}.");
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return new ProcessResult(
            process.ExitCode,
            await outputTask.ConfigureAwait(false),
            await errorTask.ConfigureAwait(false));
    }

    private sealed class BleepTimingException(string message) : IOException(message)
    {
    }

    private sealed record ProcessResult(int ExitCode, string Output, string Error);
}
