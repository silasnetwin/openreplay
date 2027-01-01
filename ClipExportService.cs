using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace OpenReplay;

public static class ClipExportService
{
    public static string FfmpegPath => Recorder.FfmpegPath;

    public static async Task<string?> TrimCopyAsync(string input, double startSec, double endSec, string outputPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (endSec <= startSec) endSec = startSec + 0.1;
        double duration = endSec - startSec;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        // Fast/lossless mode: stream copy. Keyframe limitation: cut starts at nearest keyframe before/at -ss.
        var args = new List<string>
        {
            "-y",
            "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", duration.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", input,
            "-avoid_negative_ts", "make_zero",
            "-c", "copy",
            "-map", "0",
            outputPath
        };
        var (ok, err) = await RunFfmpegAsync(args, duration, progress, cancellationToken).ConfigureAwait(false);
        return ok && File.Exists(outputPath) ? outputPath : null;
    }

    public static async Task<string?> TrimPreciseAsync(string input, double startSec, double endSec, string outputPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (endSec <= startSec) endSec = startSec + 0.1;
        double duration = endSec - startSec;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        // Precise mode: re-encode for frame-accurate cuts (slower, but accurate).
        var args = new List<string>
        {
            "-y",
            "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", duration.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", input,
            "-map", "0:v:0?",
            "-map", "0:a?",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
            "-c:a", "aac", "-b:a", "192k",
            "-movflags", "+faststart",
            outputPath
        };
        var (ok, err) = await RunFfmpegAsync(args, duration, progress, cancellationToken).ConfigureAwait(false);
        return ok && File.Exists(outputPath) ? outputPath : null;
    }

    public static async Task<string?> ExportForDiscordAsync(string input, double startSec, double endSec, int targetMb, string outputPath)
    {
        if (endSec <= startSec) endSec = startSec + 0.1;
        double duration = Math.Max(0.1, endSec - startSec);
        double targetTotalKbps = ((targetMb * 8192.0) / duration) * 0.92;
        int audioKbps = 128;
        int videoKbps = Math.Max(250, (int)(targetTotalKbps - audioKbps));

        string encoder = await PickBestEncoderAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        int audioStreams = await CountAudioStreamsAsync(input);
        var args = new List<string>
        {
            "-y",
            "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", duration.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", input,
        };

        // Mix all audio tracks (e.g. SeparateTracks recordings) down to one stereo
        // track for Discord compatibility.
        AddVideoAndAudioMap(args, audioStreams);
        args.AddRange(new[] { "-ac", "2" });

        // Video encoder settings
        if (encoder == "h264_nvenc")
        {
            args.AddRange(new[]
            {
                "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr",
                "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps}k", "-bufsize", $"{videoKbps * 2}k"
            });
        }
        else if (encoder == "h264_amf")
        {
            args.AddRange(new[]
            {
                "-c:v", "h264_amf",
                "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps}k", "-bufsize", $"{videoKbps * 2}k"
            });
        }
        else if (encoder == "h264_qsv")
        {
            args.AddRange(new[]
            {
                "-c:v", "h264_qsv",
                "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps}k", "-bufsize", $"{videoKbps * 2}k"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-c:v", "libx264", "-preset", "veryfast",
                "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps}k", "-bufsize", $"{videoKbps * 2}k"
            });
        }

        args.AddRange(new[]
        {
            "-c:a", "aac", "-b:a", $"{audioKbps}k",
            "-movflags", "+faststart",
            outputPath
        });

        var (ok, err) = await RunFfmpegAsync(args);
        if (ok && File.Exists(outputPath)) return outputPath;

        // Fallback to libx264 if HW encoder failed.
        if (encoder != "libx264")
        {
            try { File.Delete(outputPath); } catch { }
            return await ExportForDiscordAsyncSoftware(input, startSec, endSec, videoKbps, audioKbps, audioStreams, outputPath);
        }

        return null;
    }

    private static async Task<string?> ExportForDiscordAsyncSoftware(string input, double startSec, double endSec, int videoKbps, int audioKbps, int audioStreams, string outputPath)
    {
        var args = new List<string>
        {
            "-y",
            "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", Math.Max(0.1, endSec - startSec).ToString("0.###", CultureInfo.InvariantCulture),
            "-i", input,
        };
        AddVideoAndAudioMap(args, audioStreams);
        args.AddRange(new[]
        {
            "-ac", "2",
            "-c:v", "libx264", "-preset", "veryfast",
            "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps}k", "-bufsize", $"{videoKbps * 2}k",
            "-c:a", "aac", "-b:a", $"{audioKbps}k",
            "-movflags", "+faststart",
            outputPath
        });
        var (ok, _) = await RunFfmpegAsync(args);
        return ok && File.Exists(outputPath) ? outputPath : null;
    }

    private static void AddVideoAndAudioMap(List<string> args, int audioStreams)
    {
        args.AddRange(new[] { "-map", "0:v:0" });
        if (audioStreams <= 0)
        {
            // Keep video-only clips exportable.
            args.AddRange(new[] { "-map", "0:a?" });
            return;
        }
        if (audioStreams == 1)
        {
            args.AddRange(new[] { "-map", "0:a:0" });
            return;
        }
        // Multiple audio tracks: mix them into one stereo track instead of keeping
        // every track as a separate stream in the output.
        var inputs = string.Concat(Enumerable.Range(0, audioStreams).Select(i => $"[0:a:{i}]"));
        args.AddRange(new[]
        {
            "-filter_complex", $"{inputs}amix=inputs={audioStreams}:duration=longest:normalize=0[aout]",
            "-map", "[aout]"
        });
    }

    private static async Task<int> CountAudioStreamsAsync(string input)
    {
        try
        {
            var (_, err) = await RunFfmpegAsync(new List<string> { "-hide_banner", "-i", input });
            return Regex.Matches(err, @"Stream #0:\d+.*Audio:").Count;
        }
        catch { return 0; }
    }

    public static async Task<string> PickBestEncoderAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(FfmpegPath, "-hide_banner -encoders")
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p == null) return "libx264";
            string txt = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            foreach (var enc in new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" })
                if (txt.Contains(enc, StringComparison.OrdinalIgnoreCase)) return enc;
        }
        catch { }
        return "libx264";
    }

    public static Task<(bool ok, string err)> RunFfmpegAsync(List<string> args)
        => RunFfmpegAsync(args, expectedDurationSec: 0, progress: null, cancellationToken: default);

    public static async Task<(bool ok, string err)> RunFfmpegAsync(List<string> args, double expectedDurationSec, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo(FfmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return (false, "ffmpeg not found");

            var errLines = new System.Collections.Generic.List<string>();
            var readErr = Task.Run(async () =>
            {
                try
                {
                    string? line;
                    while ((line = await p.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        lock (errLines) errLines.Add(line);
                        if (expectedDurationSec > 0 && line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                        {
                            if (long.TryParse(line.AsSpan("out_time_ms=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                                progress?.Report(Math.Clamp(us / 1_000_000.0 / expectedDurationSec, 0, 1));
                        }
                        else if (expectedDurationSec > 0 && line.Contains("time="))
                        {
                            // Fallback parse: time=HH:MM:SS.xx
                            var m = Regex.Match(line, @"time=(\d+):(\d+):(\d+(?:\.\d+)?)");
                            if (m.Success)
                            {
                                double sec = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                                progress?.Report(Math.Clamp(sec / expectedDurationSec, 0, 1));
                            }
                        }
                    }
                }
                catch { }
            }, CancellationToken.None);

            // Drain stdout too.
            var readOut = Task.Run(async () => { try { await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false); } catch { } }, CancellationToken.None);

            try
            {
                using var reg = cancellationToken.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
                await p.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                return (false, "cancelled");
            }

            await Task.WhenAll(readErr, readOut).ConfigureAwait(false);
            string err;
            lock (errLines) err = string.Join(Environment.NewLine, errLines);
            return (p.ExitCode == 0, err);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
