using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenReplay;

public sealed record ClipLibraryEntry(FileInfo File, string Game, string? Title = null);
public sealed record StorageStats(int ClipCount, long TotalBytes, long FreeBytes, string? DriveRoot);

/// <summary>Filesystem and metadata operations for the clip library.</summary>
public sealed class ClipLibraryService
{
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, (DateTime LastWriteUtc, long Length, ClipLibraryEntry Entry)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private string _cacheFolder = "";

    public IReadOnlyList<ClipLibraryEntry> List(string folder, int limit = 60)
    {
        if (limit <= 0 || !Directory.Exists(folder))
            return Array.Empty<ClipLibraryEntry>();

        string fullFolder = Path.GetFullPath(folder);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<FileInfo>();

        foreach (var path in Directory.EnumerateFiles(fullFolder, "*.mp4"))
        {
            if (path.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase)) continue;
            if (Path.GetFileName(path).Contains(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var fi = new FileInfo(path);
                files.Add(fi);
                seen.Add(fi.FullName);
            }
            catch { }
        }

        lock (_cacheGate)
        {
            if (!string.Equals(_cacheFolder, fullFolder, StringComparison.OrdinalIgnoreCase))
            {
                _cache.Clear();
                _cacheFolder = fullFolder;
            }

            // Drop stale entries (deleted/moved clips) for this folder.
            var stale = _cache.Keys.Where(k => !seen.Contains(k)).ToList();
            foreach (var k in stale) _cache.Remove(k);

            foreach (var file in files)
            {
                if (_cache.TryGetValue(file.FullName, out var cached)
                    && cached.LastWriteUtc == file.LastWriteTimeUtc
                    && cached.Length == file.Length)
                {
                    continue;
                }

                ClipMetadata? meta = null;
                try { meta = ClipMetadata.TryReadForVideo(file.FullName); } catch { }
                string game = !string.IsNullOrWhiteSpace(meta?.Game)
                    ? meta!.Game!
                    : GameDetector.ResolveGameForClip(file.FullName);
                _cache[file.FullName] = (file.LastWriteTimeUtc, file.Length, new ClipLibraryEntry(file, game, meta?.Title));
            }
        }

        IEnumerable<ClipLibraryEntry> entries;
        lock (_cacheGate)
        {
            entries = files
                .Select(f => _cache.TryGetValue(f.FullName, out var c) ? c.Entry : new ClipLibraryEntry(f, "Desktop", null))
                .ToList();
        }

        return entries
            .OrderByDescending(e => e.File.LastWriteTimeUtc)
            .Take(limit)
            .ToList();
    }

    public static long GetFreeBytes(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (!string.IsNullOrWhiteSpace(root)) return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { }
        return -1;
    }

    public static bool HasSpaceFor(string folder, long requiredBytes)
    {
        long free = GetFreeBytes(folder);
        return free < 0 || free >= requiredBytes;
    }

    public static StorageStats GetStorageStats(string folder)
    {
        long total = 0;
        int count = 0;
        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var path in Directory.EnumerateFiles(folder, "*.mp4"))
                {
                    if (path.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Path.GetFileName(path).Contains(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    try { total += new FileInfo(path).Length; count++; } catch { }
                }
            }
        }
        catch { }

        long free = GetFreeBytes(folder);
        string? root = null;
        try { root = Path.GetPathRoot(Path.GetFullPath(folder)); } catch { }
        return new StorageStats(count, total, free, root);
    }

    public static int CleanupIncompleteFiles(string folder, TimeSpan? minAge = null)
    {
        int deleted = 0;
        if (!Directory.Exists(folder)) return 0;
        DateTime threshold = DateTime.UtcNow - (minAge ?? TimeSpan.FromMinutes(5));
        foreach (var pattern in new[] { "*.tmp.mp4", "*.tmp", "concat_*.txt", "concat.txt" })
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, pattern); } catch { continue; }
            foreach (var f in files)
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (!fi.Exists) continue;
                    if (fi.LastWriteTimeUtc > threshold) continue;
                    fi.Delete();
                    deleted++;
                }
                catch { }
            }
        }
        return deleted;
    }

    public static IReadOnlyList<string> GetProtectedClipPaths(IEnumerable<string>? activeExportSources)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (activeExportSources == null) return Array.Empty<string>();
        foreach (var p in activeExportSources)
        {
            if (!string.IsNullOrWhiteSpace(p)) set.Add(Path.GetFullPath(p));
        }
        return set.ToList();
    }

    public int ApplyRetention(string folder, Config cfg, ISet<string>? protectedPaths = null)
    {
        if (!cfg.RetentionEnabled || !Directory.Exists(folder)) return 0;
        if (cfg.RetentionMaxAgeDays <= 0 && cfg.RetentionMaxClips <= 0 && cfg.RetentionMaxTotalMb <= 0) return 0;

        var clips = Directory.EnumerateFiles(folder, "*.mp4")
            .Where(path => !path.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase)
                        && !Path.GetFileName(path).Contains(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(path => new FileInfo(path))
            .Where(fi => fi.Exists)
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ToList();

        var toDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime now = DateTime.UtcNow;

        if (cfg.RetentionMaxAgeDays > 0)
        {
            var ageCutoff = now.AddDays(-cfg.RetentionMaxAgeDays);
            foreach (var c in clips.Where(c => c.LastWriteTimeUtc < ageCutoff))
                toDelete.Add(c.FullName);
        }

        if (cfg.RetentionMaxClips > 0 && clips.Count > cfg.RetentionMaxClips)
        {
            foreach (var c in clips.Skip(cfg.RetentionMaxClips))
                toDelete.Add(c.FullName);
        }

        if (cfg.RetentionMaxTotalMb > 0)
        {
            long maxBytes = (long)cfg.RetentionMaxTotalMb * 1024L * 1024L;
            long running = 0;
            foreach (var c in clips)
            {
                if (toDelete.Contains(c.FullName)) continue;
                running += c.Length;
                if (running > maxBytes)
                    toDelete.Add(c.FullName);
            }
        }

        int deleted = 0;
        foreach (var path in toDelete)
        {
            if (protectedPaths != null && protectedPaths.Contains(path)) continue;
            try
            {
                Delete(path);
                deleted++;
            }
            catch { }
        }
        return deleted;
    }

    public void Invalidate(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return;
        lock (_cacheGate) _cache.Remove(Path.GetFullPath(videoPath));
    }

    public void Rename(string videoPath, string fallbackGame, string title)
    {
        var metadata = ClipMetadata.TryReadForVideo(videoPath)
            ?? new ClipMetadata { Game = fallbackGame };
        metadata.Title = title;
        ClipMetadata.WriteForVideo(videoPath, metadata);
        Invalidate(videoPath);
    }

    public void Delete(string videoPath)
    {
        Invalidate(videoPath);
        ThumbnailService.DeleteCachedForVideo(videoPath);

        // Deleted clips go to the Recycle Bin so a mis-click is recoverable (#17).
        // If the shell operation fails we fall back to permanent delete rather than
        // leaving the clip behind when the user explicitly confirmed deletion.
        if (File.Exists(videoPath) && !TryMoveToRecycleBin(videoPath))
            File.Delete(videoPath);

        string sidecar = ClipMetadata.SidecarPathForVideo(videoPath);
        if (File.Exists(sidecar) && !TryMoveToRecycleBin(sidecar))
            File.Delete(sidecar);
    }

    // SHFileOperation with FOF_ALLOWUNDO moves a file to the Recycle Bin.
    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom; // double-null-terminated list
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFileOpStruct lpFileOp);

    private static bool TryMoveToRecycleBin(string path)
    {
        IntPtr fromPtr = IntPtr.Zero;
        try
        {
            byte[] from = Encoding.Unicode.GetBytes(Path.GetFullPath(path) + "\0\0");
            fromPtr = Marshal.AllocHGlobal(from.Length);
            Marshal.Copy(from, 0, fromPtr, from.Length);

            var op = new SHFileOpStruct
            {
                wFunc = FO_DELETE,
                pFrom = fromPtr,
                pTo = IntPtr.Zero,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
            };
            int rc = SHFileOperation(ref op);
            return rc == 0 && !op.fAnyOperationsAborted && !File.Exists(path);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fromPtr != IntPtr.Zero) Marshal.FreeHGlobal(fromPtr);
        }
    }
}
