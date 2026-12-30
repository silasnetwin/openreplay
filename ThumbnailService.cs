using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenReplay;

public sealed record ClipThumbInfo(string PosterPath, string SpritePath, double DurationSeconds);

public static class ThumbnailService
{
    public static string ThumbDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "thumbs");

    public static ClipThumbInfo GetPaths(string videoPath)
    {
        Directory.CreateDirectory(ThumbDir);
        string key = MakeKey(videoPath);
        return new ClipThumbInfo(
            Path.Combine(ThumbDir, key + "_poster.jpg"),
            Path.Combine(ThumbDir, key + "_sprite.jpg"),
            0);
    }

    public static async Task<ClipThumbInfo> EnsureThumbnailsAsync(string videoPath)
    {
        var info = GetPaths(videoPath);
        Directory.CreateDirectory(ThumbDir);

        if (File.Exists(info.PosterPath) && File.Exists(info.SpritePath))
            return info with { DurationSeconds = await ProbeDurationAsync(videoPath) };

        double duration = await ProbeDurationAsync(videoPath);
        if (duration <= 0.1) duration = 30; // fallback

        double posterAt = Math.Clamp(duration * 0.15, 0.5, Math.Max(0.5, duration - 0.2));

        if (!File.Exists(info.PosterPath))
        {
            await RunFfmpegAsync(new[]
            {
                "-y", "-ss", posterAt.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", videoPath,
                "-vframes", "1",
                "-vf", "scale=480:-1",
                "-q:v", "3",
                info.PosterPath
            });
        }

        if (!File.Exists(info.SpritePath))
        {
            // 10 frames evenly distributed across the whole clip.
            string fps = (10.0 / Math.Max(1, duration)).ToString("0.#####", CultureInfo.InvariantCulture);
            string vf = $"fps={fps},scale=320:-1,tile=10x1";
            await RunFfmpegAsync(new[]
            {
                "-y",
                "-i", videoPath,
                "-vf", vf,
                "-frames:v", "1",
                "-q:v", "4",
                info.SpritePath
            });
        }

        return info with { DurationSeconds = duration };
    }

    public static async Task<double> ProbeDurationAsync(string videoPath)
    {
        try
        {
            var psi = new ProcessStartInfo(Recorder.FfmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[] { "-hide_banner", "-i", videoPath }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return 0;
            string err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            var m = Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (!m.Success) return 0;
            int hh = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int mm = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            double ss = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            return hh * 3600 + mm * 60 + ss;
        }
        catch { return 0; }
    }

    private static async Task RunFfmpegAsync(IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(Recorder.FfmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return;
            await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
        }
        catch { }
    }

    private static string MakeKey(string path)
    {
        string src = Path.GetFullPath(path).ToLowerInvariant();
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(src));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
