using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenReplay;

public sealed record ClipLibraryEntry(FileInfo File, string Game, string? Title = null);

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
            .Select(file =>
            {
                var meta = ClipMetadata.TryReadForVideo(file.FullName);
                string game = !string.IsNullOrWhiteSpace(meta?.Game)
                    ? meta!.Game!
                    : GameDetector.ResolveGameForClip(file.FullName);
                return new ClipLibraryEntry(file, game, meta?.Title);
            })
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
