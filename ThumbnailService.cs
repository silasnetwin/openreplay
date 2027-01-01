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
    private static readonly SemaphoreSlim FfmpegGate = new(2, 2); // bound ffmpeg work
    private static readonly TimeSpan FfmpegTimeout = TimeSpan.FromSeconds(15);

    public static ClipThumbInfo GetPaths(string videoPath) => GetPaths(videoPath, MakeKey(videoPath));

    private static ClipThumbInfo GetPaths(string videoPath, string key)
    {
        Directory.CreateDirectory(ThumbDir);
        string poster = Path.Combine(ThumbDir, key + "_poster.jpg");
        string sprite = Path.Combine(ThumbDir, key + "_sprite.jpg");
        return new ClipThumbInfo(poster, sprite, ReadCachedDuration(poster));
    }

    /// <summary>Ensures poster + duration (cheap path for list). Sprite is generated lazily.</summary>
    public static async Task<ClipThumbInfo> EnsurePosterAsync(string videoPath, CancellationToken ct = default)
    {
        string key = MakeKey(videoPath);
        var info = GetPaths(videoPath, key);
        Directory.CreateDirectory(ThumbDir);

        if (File.Exists(info.PosterPath))
        {
            if (info.DurationSeconds > 0.1) return info;
            double cachedProbe = await ProbeDurationAsync(videoPath, ct).ConfigureAwait(false);
            if (cachedProbe > 0.1) WriteCachedDuration(info.PosterPath, cachedProbe);
            return info with { DurationSeconds = cachedProbe > 0.1 ? cachedProbe : info.DurationSeconds };
        }

        CleanStaleCache(videoPath, key);
        double duration = info.DurationSeconds;
        if (duration <= 0.1) duration = await ProbeDurationAsync(videoPath, ct).ConfigureAwait(false);
        if (duration > 0.1) WriteCachedDuration(info.PosterPath, duration);
        double posterDuration = duration > 0.1 ? duration : 30;
        double posterAt = Math.Clamp(posterDuration * 0.15, 0.5, Math.Max(0.5, posterDuration - 0.2));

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
            }, ct).ConfigureAwait(false);
        }

        return info with { DurationSeconds = duration };
    }

    /// <summary>Ensures the hover sprite strip (lazy, on hover).</summary>
    public static async Task<ClipThumbInfo> EnsureSpriteAsync(string videoPath, CancellationToken ct = default)
    {
        var info = GetPaths(videoPath);
        if (File.Exists(info.SpritePath)) return info;

        double duration = info.DurationSeconds;
        if (duration <= 0.1) duration = await ProbeDurationAsync(videoPath, ct).ConfigureAwait(false);
        if (duration <= 0.1) duration = 30;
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
        }, ct).ConfigureAwait(false);
        return info with { DurationSeconds = duration };
    }

    public static async Task<ClipThumbInfo> EnsureThumbnailsAsync(string videoPath)
    {
        var info = await EnsurePosterAsync(videoPath).ConfigureAwait(false);
        info = await EnsureSpriteAsync(videoPath).ConfigureAwait(false);
        return info;
    }

    public static async Task<double> ProbeDurationAsync(string videoPath, CancellationToken ct = default)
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
            string err = await RunProcessCaptureAsync(psi, FfmpegTimeout, ct).ConfigureAwait(false);
            var m = Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (!m.Success) return 0;
            int hh = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int mm = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            double ss = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            return hh * 3600 + mm * 60 + ss;
        }
        catch { return 0; }
    }

    private static async Task RunFfmpegAsync(IEnumerable<string> args, CancellationToken ct = default)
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
            await RunProcessCaptureAsync(psi, FfmpegTimeout, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private static async Task<string> RunProcessCaptureAsync(ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        await FfmpegGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return "";
            Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
            Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            string err = await stderr.ConfigureAwait(false);
            await stdout.ConfigureAwait(false); // drain
            return err;
        }
        finally
        {
            FfmpegGate.Release();
        }
    }

    // Cache key = hash of the path + hash of (size, mtime). Replacing a clip at the
    // same path ("Original ersetzen") produces a new key, so stale thumbnails are
    // not served for the new content.
    private static string MakeKey(string path)
    {
        string prefix = PathPrefix(path);
        string version = "0";
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists) version = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        }
        catch { }
        byte[] versionHash = SHA1.HashData(Encoding.UTF8.GetBytes(version));
        return prefix + "_" + Convert.ToHexString(versionHash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static string PathPrefix(string path)
    {
        string src = Path.GetFullPath(path).ToLowerInvariant();
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(src));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void CleanStaleCache(string videoPath, string currentKey)
    {
        try
        {
            string prefix = PathPrefix(videoPath) + "_";
            foreach (var file in Directory.EnumerateFiles(ThumbDir, prefix + "*"))
            {
                if (!Path.GetFileName(file).StartsWith(currentKey + "_", StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    /// <summary>Removes every cached poster/sprite/duration for a video path (clip delete).</summary>
    public static void DeleteCachedForVideo(string videoPath)
    {
        try
        {
            if (!Directory.Exists(ThumbDir)) return;
            string prefix = PathPrefix(videoPath) + "_";
            foreach (var file in Directory.EnumerateFiles(ThumbDir, prefix + "*"))
                try { File.Delete(file); } catch { }
        }
        catch { }
    }

    private static double ReadCachedDuration(string posterPath)
    {
        try
        {
            string durationPath = posterPath + ".duration";
            if (File.Exists(durationPath) &&
                double.TryParse(File.ReadAllText(durationPath).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                d > 0.1)
                return d;
        }
        catch { }
        return 0;
    }

    private static void WriteCachedDuration(string posterPath, double duration)
    {
        try { File.WriteAllText(posterPath + ".duration", duration.ToString("0.###", CultureInfo.InvariantCulture)); } catch { }
    }
}
