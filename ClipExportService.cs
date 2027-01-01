using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace OpenReplay;

public static class ClipExportService
{
    public static string FfmpegPath => Recorder.FfmpegPath;

    public static async Task<string?> TrimCopyAsync(string input, double startSec, double endSec, string outputPath)
    {
        if (endSec <= startSec) endSec = startSec + 0.1;
        double duration = endSec - startSec;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        // With input-side -ss, input-side -to is relative to the seek and can overshoot the chosen end.
        var args = new List<string>
        {
            "-y",
            "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", duration.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", input,
            "-c", "copy",
            "-map", "0",
            outputPath
        };
        var (ok, err) = await RunFfmpegAsync(args);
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

    public static async Task<(bool ok, string err)> RunFfmpegAsync(List<string> args)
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
            string err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode == 0, err);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
