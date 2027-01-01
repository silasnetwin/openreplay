using System.IO;

namespace OpenReplay;

public sealed record ClipLibraryEntry(FileInfo File, string Game);

/// <summary>Filesystem and metadata operations for the clip library.</summary>
public sealed class ClipLibraryService
{
    public IReadOnlyList<ClipLibraryEntry> List(string folder, int limit = 60)
    {
        if (limit <= 0 || !Directory.Exists(folder))
            return Array.Empty<ClipLibraryEntry>();

        return Directory.EnumerateFiles(folder, "*.mp4")
            .Where(path => !path.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase)
                        && !Path.GetFileName(path).Contains(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Take(limit)
            .Select(file => new ClipLibraryEntry(file, GameDetector.ResolveGameForClip(file.FullName)))
            .ToList();
    }

    public void Rename(string videoPath, string fallbackGame, string title)
    {
        var metadata = ClipMetadata.TryReadForVideo(videoPath)
            ?? new ClipMetadata { Game = fallbackGame };
        metadata.Title = title;
        ClipMetadata.WriteForVideo(videoPath, metadata);
    }

    public void Delete(string videoPath)
    {
        ThumbnailService.DeleteCachedForVideo(videoPath);
        if (File.Exists(videoPath))
            File.Delete(videoPath);

        string sidecar = ClipMetadata.SidecarPathForVideo(videoPath);
        if (File.Exists(sidecar))
            File.Delete(sidecar);
    }
}
