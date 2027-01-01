using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenReplay;

/// <summary>
/// Collects the app logs, a redacted copy of the config and basic system info
/// into one ZIP file so users can attach it to a bug report.
/// </summary>
public static class DiagnosticLogService
{
    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay");

    public static string DiagnosticsDir => Path.Combine(DataDir, "diagnostics");

    private static readonly (string File, string Entry)[] LogFiles =
    {
        ("capture.log", "logs/capture.log"),
        ("capture.log.old", "logs/capture.log.old"),
        ("ffmpeg_last.log", "logs/ffmpeg_last.log"),
        ("update.log", "logs/update.log"),
        ("error.log", "logs/error.log"),
    };

    /// <summary>Writes a diagnostic ZIP and returns its full path.</summary>
    public static string Export()
    {
        Directory.CreateDirectory(DiagnosticsDir);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string zipPath = Path.Combine(DiagnosticsDir, $"openreplay-diagnostics-{stamp}.zip");
        if (File.Exists(zipPath)) File.Delete(zipPath);

        using var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        foreach (var (file, entry) in LogFiles)
            AddFile(zip, Path.Combine(DataDir, file), entry);

        AddConfig(zip);
        AddText(zip, "system-info.txt", BuildSystemInfo());
        return zipPath;
    }

    private static void AddFile(ZipArchive zip, string path, string entryName)
    {
        try
        {
            if (!File.Exists(path)) return;
            // Open with read sharing so the app can keep writing to the log.
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var output = entry.Open();
            input.CopyTo(output);
        }
        catch { }
    }

    private static void AddText(ZipArchive zip, string entryName, string text)
    {
        try
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(text);
        }
        catch { }
    }

    private static void AddConfig(ZipArchive zip)
    {
        try
        {
            string raw = File.Exists(Config.FilePath)
                ? File.ReadAllText(Config.FilePath)
                : JsonSerializer.Serialize(new Config());
            AddText(zip, "config.redacted.json", RedactConfig(raw));
        }
        catch { }
    }

    /// <summary>Removes the user name from paths and drops window titles from the config copy.</summary>
    public static string RedactConfig(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return "{}";
            obj["CaptureWindowTitle"] = "";
            string user = Environment.UserName;
            foreach (string key in obj.Select(kv => kv.Key).ToList())
                obj[key] = RedactNode(obj[key], user);
            return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return "{}";
        }
    }

    private static JsonNode? RedactNode(JsonNode? node, string user)
    {
        if (node is JsonObject child)
        {
            foreach (string key in child.Select(kv => kv.Key).ToList())
                child[key] = RedactNode(child[key], user);
            return child;
        }
        if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
                array[i] = RedactNode(array[i], user);
            return array;
        }
        if (node is JsonValue value && value.TryGetValue(out string? s) && !string.IsNullOrEmpty(s)
            && !string.IsNullOrEmpty(user))
        {
            return JsonValue.Create(s.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase));
        }
        return node;
    }

    public static string BuildSystemInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Generated: {DateTime.Now:O}");
        sb.AppendLine($"OpenReplay: {Updater.CurrentVersionString}");
        sb.AppendLine($"OS: {Environment.OSVersion.VersionString} (64-bit: {Environment.Is64BitOperatingSystem})");
        sb.AppendLine($".NET: {Environment.Version}");
        sb.AppendLine($"CPU cores: {Environment.ProcessorCount}");
        sb.AppendLine($"Process 64-bit: {Environment.Is64BitProcess}");
        sb.AppendLine($"Install dir: {AppContext.BaseDirectory}");
        sb.AppendLine($"FFmpeg path: {Recorder.FfmpegPath}");
        sb.AppendLine($"FFmpeg found: {File.Exists(Recorder.FfmpegPath)}");
        return sb.ToString();
    }

    /// <summary>Opens Explorer with the given file selected.</summary>
    public static void RevealInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch { }
    }
}
