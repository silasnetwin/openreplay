using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenReplay;

public sealed class ClipMetadata
{
    public string Game { get; set; } = "Desktop";
    public string? Title { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public static string SidecarPathForVideo(string videoPath)
        => Path.ChangeExtension(videoPath, ".json");

    public static void WriteForVideo(string videoPath, ClipMetadata meta)
    {
        string sidecar = SidecarPathForVideo(videoPath);
        string tmp = sidecar + ".tmp";
        try
        {
            meta.Game = string.IsNullOrWhiteSpace(meta.Game) ? "Desktop" : meta.Game.Trim();
            meta.Title = string.IsNullOrWhiteSpace(meta.Title) ? null : meta.Title.Trim();
            string? dir = Path.GetDirectoryName(sidecar);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });
            // Write to a temp file and move it into place so a crash or full disk
            // cannot leave a truncated sidecar that would hide the clip's game/title.
            File.WriteAllText(tmp, json);
            File.Move(tmp, sidecar, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static ClipMetadata? TryReadForVideo(string videoPath)
    {
        try
        {
            string p = SidecarPathForVideo(videoPath);
            if (!File.Exists(p)) return null;
            var meta = JsonSerializer.Deserialize<ClipMetadata>(File.ReadAllText(p));
            if (meta != null)
            {
                meta.Game = string.IsNullOrWhiteSpace(meta.Game) ? "Desktop" : meta.Game.Trim();
                meta.Title = string.IsNullOrWhiteSpace(meta.Title) ? null : meta.Title.Trim();
            }
            return meta;
        }
        catch { return null; }
    }
}

public static class GameDetector
{
    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "openreplay", "applicationframehost", "shellexperiencehost",
        "searchhost", "startmenuexperiencehost", "textinputhost", "systemsettings",
        "lockapp", "dwm", "desktop", "pickerhost", "searchui", "sihost", "taskmgr"
    };

    private static readonly HashSet<string> LauncherProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "epicgameslauncher", "eadesktop", "eaapp", "origin",
        "upc", "ubisoftconnect", "battle.net", "battlenet", "launcher", "riotclientux",
        "riotclientservices", "galaxyclient", "goggalaxy", "playnite.desktopapp", "xboxapp"
    };

    public static string GetActiveGameName()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "Desktop";

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "Desktop";

            using var proc = Process.GetProcessById((int)pid);
            string procName = proc.ProcessName ?? "";
            if (string.IsNullOrWhiteSpace(procName) || SystemProcesses.Contains(procName))
                return "Desktop";

            string title = GetWindowTitle(hwnd);
            string fileDesc = TryGetFileDescription(proc);

            string best = PickBestName(procName, title, fileDesc);
            return string.IsNullOrWhiteSpace(best) ? "Desktop" : best;
        }
        catch
        {
            return "Desktop";
        }
    }

    internal static string PickBestNameForTest(string processName, string windowTitle, string fileDescription)
        => PickBestName(processName, windowTitle, fileDescription);

    public static ClipMetadata CreateMetadataForCurrentForeground(string? title = null)
    {
        return new ClipMetadata
        {
            Game = GetActiveGameName(),
            Title = title,
            CreatedAt = DateTime.Now
        };
    }

    public static string ResolveGameForClip(string videoPath)
    {
        var meta = ClipMetadata.TryReadForVideo(videoPath);
        if (meta != null && !string.IsNullOrWhiteSpace(meta.Game))
            return meta.Game;

        // Fallback for old clips without sidecar: try to infer from filename, else Desktop.
        string name = Path.GetFileNameWithoutExtension(videoPath);
        // Common pattern: OpenReplay_yyyy-MM-dd_HH-mm-ss -> Desktop/unknown
        if (Regex.IsMatch(name, @"^OpenReplay_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}", RegexOptions.IgnoreCase))
            return "Desktop";

        // If filename contains a recognizable token, keep it mild (only obvious cases)
        return "Desktop";
    }

    private static string PickBestName(string processName, string windowTitle, string fileDescription)
    {
        // Prefer file description when it looks like a real app/game name.
        string desc = CleanName(fileDescription);
        string title = CleanWindowTitle(windowTitle, processName);
        string proc = CleanProcessName(processName);

        // Known mappings/fixes
        string procLower = processName.ToLowerInvariant();
        if (procLower.Contains("fortnite")) return "Fortnite";
        if (procLower == "cs2" || procLower.Contains("cs2")) return "CS2";
        if (procLower.Contains("valorant")) return "Valorant";
        if (procLower.Contains("minecraft")) return "Minecraft";
        if (procLower.Contains("discord")) return "Discord";

        // Launchers are not the game; only use title if it clearly names a game.
        if (LauncherProcesses.Contains(procLower))
        {
            if (LooksLikeGoodName(title) && !LauncherProcesses.Contains(title.ToLowerInvariant().Replace(" ", "")))
                return title;
            return "Desktop";
        }

        if (LooksLikeGoodName(desc)) return desc;
        if (LooksLikeGoodName(title)) return title;
        if (LooksLikeGoodName(proc)) return proc;

        return "Desktop";
    }

    private static bool LooksLikeGoodName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.Trim();
        if (n.Length < 2 || n.Length > 60) return false;
        if (SystemProcesses.Contains(n)) return false;
        string lower = n.ToLowerInvariant();
        if (lower is "desktop" or "program manager" or "windows input experience") return false;
        // avoid pure generic technical names
        if (Regex.IsMatch(n, @"^[a-z0-9_\-\.]+$", RegexOptions.None) && n.Length > 28) return false;
        return true;
    }

    private static string CleanProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return "";
        string s = processName.Trim();
        s = Regex.Replace(s, @"[-_ ]?(win64|win32|shipping|release|final|x64|x86|client|game|launcher)$", "", RegexOptions.IgnoreCase).Trim('-', '_', ' ', '.');
        s = s.Replace('-', ' ').Replace('_', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return ToNiceCase(s);
    }

    private static string CleanWindowTitle(string title, string processName)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string s = title.Trim();
        // remove common suffixes like " - Discord", " — Mozilla Firefox" noise not desired? keep app name if meaningful
        // if title is just process-like junk, ignore
        if (s.Length > 70) s = s[..70].Trim();
        // If title contains separators, prefer a meaningful segment (often app name at end)
        var parts = s.Split(new[] { " - ", " | ", " — ", " – " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 1)
        {
            // prefer a segment that is not a generic document/path
            var last = parts[^1];
            var first = parts[0];
            if (LooksLikeGoodName(last) && !LooksLikeFilePath(last)) return CleanName(last);
            if (LooksLikeGoodName(first) && !LooksLikeFilePath(first)) return CleanName(first);
        }
        return CleanName(s);
    }

    private static bool LooksLikeFilePath(string s)
        => s.Contains(":\\") || s.Contains('/') || s.Contains('\\');

    private static string CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string s = name.Trim();
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = Regex.Replace(s, @"[\x00-\x1F]", "");
        // remove version/build cruft
        s = Regex.Replace(s, @"\b(v?\d+(\.\d+){1,3})\b", "", RegexOptions.IgnoreCase).Trim(' ', '-', '_', '.', '(', ')');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.Length == 0) return "";
        // if all lower/upper weird, nice-case
        return ToNiceCase(s);
    }

    private static string ToNiceCase(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return s;
        if (s.Length <= 4 && s == s.ToUpperInvariant()) return s; // CS2, VALO-ish abbrev
        // keep names that already have mixed case / spaces
        bool hasLower = s.Any(char.IsLower);
        bool hasUpper = s.Any(char.IsUpper);
        bool hasSpace = s.Contains(' ');
        if (hasLower && hasUpper) return s;
        if (hasSpace) return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
        // single token like "valorant" or "discord"
        if (!hasSpace && s.Length > 4 && (s == s.ToLowerInvariant() || s == s.ToUpperInvariant()))
            return char.ToUpperInvariant(s.ToLowerInvariant()[0]) + s.ToLowerInvariant()[1..];
        return s;
    }

    private static string TryGetFileDescription(Process proc)
    {
        try
        {
            string? path = null;
            try { path = proc.MainModule?.FileName; } catch { path = null; }
            if (string.IsNullOrWhiteSpace(path)) return "";
            var info = FileVersionInfo.GetVersionInfo(path);
            var desc = info.FileDescription;
            if (!string.IsNullOrWhiteSpace(desc)) return desc;
            var product = info.ProductName;
            if (!string.IsNullOrWhiteSpace(product)) return product;
        }
        catch { }
        return "";
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(256);
            if (GetWindowText(hwnd, sb, sb.Capacity) > 0)
                return sb.ToString();
        }
        catch { }
        return "";
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
}
