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

    public static ClipThumbInfo GetPaths(string videoPath) => GetPaths(videoPath, MakeKey(videoPath));

    private static ClipThumbInfo GetPaths(string videoPath, string key)
    {
        Directory.CreateDirectory(ThumbDir);
        string poster = Path.Combine(ThumbDir, key + "_poster.jpg");
        string sprite = Path.Combine(ThumbDir, key + "_sprite.jpg");
        return new ClipThumbInfo(poster, sprite, ReadCachedDuration(poster));
    }

    public static async Task<ClipThumbInfo> EnsureThumbnailsAsync(string videoPath)
    {
        string key = MakeKey(videoPath);
        var info = GetPaths(videoPath, key);
        Directory.CreateDirectory(ThumbDir);
        CleanStaleCache(videoPath, key);

        if (File.Exists(info.PosterPath) && File.Exists(info.SpritePath))
        {
            // Reuse the cached duration instead of spawning ffmpeg for every card refresh.
            if (info.DurationSeconds > 0.1) return info;
            double probed = await ProbeDurationAsync(videoPath);
            if (probed > 0.1) WriteCachedDuration(info.PosterPath, probed);
            return info with { DurationSeconds = probed };
        }

        double duration = info.DurationSeconds;
        if (duration <= 0.1) duration = await ProbeDurationAsync(videoPath);
        // Only persist a real probed duration; the 30s fallback below is just for
        // sprite timing and must not stick in the cache for this file version.
        if (duration > 0.1) WriteCachedDuration(info.PosterPath, duration);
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

    /// <summary>
    /// Deletes cached thumbnail files whose source clip no longer exists in the given
    /// clip folders. Files that do not follow the cache naming scheme are kept.
    /// </summary>
    public static int PruneOrphans(IEnumerable<string> clipsFolders)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(ThumbDir)) return 0;
            var validPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in clipsFolders)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.mp4"))
                {
                    if (file.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase)) continue;
                    validPrefixes.Add(PathPrefix(file) + "_");
                }
            }

            foreach (var file in Directory.EnumerateFiles(ThumbDir))
            {
                string name = Path.GetFileName(file);
                // Cache names are <40 hex path hash>_<version>_<kind>. Leave other files alone.
                if (name.Length < 41 || name[40] != '_') continue;
                if (validPrefixes.Contains(name[..41])) continue;
                try { File.Delete(file); removed++; } catch { }
            }
        }
        catch { }
        return removed;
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
