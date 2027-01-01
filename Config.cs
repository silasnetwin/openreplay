using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OpenReplay;

// --- Capture target mode ---
public enum CaptureMode { Desktop, Window }

// --- Audio track layout when both system and mic are enabled ---
public enum AudioTrackMode { Mixed, SeparateTracks }

// --- Win32 modifier flags: ALT=1, CONTROL=2, SHIFT=4, WIN=8 ---
public sealed class Hotkey
{
    public uint Mods { get; set; }
    public uint Vk { get; set; }
    public string Display =>
        $"{((Mods & 1) != 0 ? "Alt+" : "")}{((Mods & 2) != 0 ? "Ctrl+" : "")}{((Mods & 4) != 0 ? "Shift+" : "")}{((Mods & 8) != 0 ? "Win+" : "")}" +
        Clean(KeyName(Vk));

    public static Hotkey Parse(string? text)
    {
        var hk = new Hotkey { Mods = 0, Vk = 0 };
        if (string.IsNullOrWhiteSpace(text)) return hk;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        uint mods = 0; uint vk = 0;
        foreach (var p in parts)
        {
            var up = p.Trim().ToUpperInvariant();
            if (up is "CTRL" or "CONTROL") { mods |= 2; continue; }
            if (up is "ALT") { mods |= 1; continue; }
            if (up is "SHIFT") { mods |= 4; continue; }
            if (up is "WIN" or "WINDOWS" or "META") { mods |= 8; continue; }

            uint key = KeyToken(up);
            // Reject unknown tokens and combos with more than one key (e.g. Ctrl+A+B).
            if (key == 0 || vk != 0) return new Hotkey { Mods = 0, Vk = 0 };
            vk = key;
        }
        hk.Mods = mods;
        hk.Vk = vk;
        return hk;
    }

    private static uint KeyToken(string up)
    {
        if (up.Length == 1 && up[0] >= 'A' && up[0] <= 'Z') return up[0];
        if (up.Length == 1 && up[0] >= '0' && up[0] <= '9') return up[0];
        if (up.StartsWith("F") && int.TryParse(up[1..], out int fn) && fn >= 1 && fn <= 24) return (uint)(0x6F + fn);
        return up switch
        {
            "SPACE" => 0x20,
            "TAB" => 0x09,
            "ENTER" or "RETURN" => 0x0D,
            "ESC" or "ESCAPE" => 0x1B,
            "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "INSERT" or "INS" => 0x2D,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            "PRINTSCREEN" or "PRTSC" => 0x2C,
            "OEM3" or "`" or "~" => 0xC0,
            _ => 0
        };
    }
    private static string Clean(string k) => k.StartsWith('D') && k.Length == 2 && char.IsDigit(k[1]) ? k[1].ToString() : k;

    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetKeyNameText(int lParam, StringBuilder lpString, int nSize);
    private static string KeyName(uint vk)
    {
        if (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x6F);
        var sb = new StringBuilder(64);
        uint scan = MapVirtualKey(vk, 0);
        if (scan != 0 && GetKeyNameText((int)(scan << 16), sb, sb.Capacity) > 0) return sb.ToString();
        return "Key" + vk;
    }
}

/// <summary>
/// Application configuration persisted to %APPDATA%\OpenReplay\config.json
/// </summary>
public sealed class Config
{
    public int SettingsVersion { get; set; } = 8;

    // Capture defaults: 1080p60 20Mbps
    public int BufferSeconds { get; set; } = 30;
    public int Fps { get; set; } = 60;
    public string Resolution { get; set; } = "1920x1080"; // Native | WxH
    public int BitrateMbps { get; set; } = 20;
    public bool Audio { get; set; } = true;
    public bool Mic { get; set; } = false;
    public double SysGain { get; set; } = 1.0;
    public double MicGain { get; set; } = 1.0;
    public int MicDevice { get; set; } = 0;
    public string AudioDeviceId { get; set; } = ""; // empty = default system render device
    public AudioTrackMode AudioTrackMode { get; set; } = AudioTrackMode.Mixed;
    public CaptureMode CaptureMode { get; set; } = CaptureMode.Desktop;
    public string CaptureWindowTitle { get; set; } = "";
    public int CaptureMonitor { get; set; } = 0; // ddagrab output_idx
    public double HudOpacity { get; set; } = 0.94;
    public bool Sound { get; set; } = true;
    public bool ToastEnabled { get; set; } = true;
    public bool AutoUpdateEnabled { get; set; } = true;
    public bool HideOverlayFromCapture { get; set; } = false;
    public string ToastPosition { get; set; } = "TopRight"; // TopRight|BottomRight|BottomLeft|TopCenter
    public bool HasOverlayPos { get; set; }
    public double OverlayX { get; set; }
    public double OverlayY { get; set; }

    public string Encoder { get; set; } = "Auto"; // Auto | h264_nvenc | h264_amf | h264_qsv | libx264
    public string QualityPreset { get; set; } = "Balanced"; // LowOverhead | Balanced | HighQuality | MaxQuality | Custom
    public double GlassIntensity { get; set; } = 0.35; // 0.0 = solid/off, 1.0 = max liquid glass
    public string OutputFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "OpenReplay");
    // Storage management (safe defaults; no auto-deletion of completed clips unless enabled)
    public int MinFreeDiskMb { get; set; } = 2048;
    public bool RetentionEnabled { get; set; } = false;
    public int RetentionMaxAgeDays { get; set; } = 0; // 0 = disabled
    public int RetentionMaxClips { get; set; } = 0; // 0 = disabled
    public int RetentionMaxTotalMb { get; set; } = 0; // 0 = disabled
    public bool LowDiskSpaceWarningEnabled { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    public bool AutoStartRecording { get; set; } = true;
    public Hotkey SaveHotkey { get; set; } = new() { Mods = 1, Vk = 0x30 };        // Alt+0
    public Hotkey OverlayHotkey { get; set; } = new() { Mods = 1 | 2, Vk = 0x4F }; // Ctrl+Alt+O

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenReplay");

    public static string NormalizeEncoder(string? value) => (value ?? "").Trim() switch
    {
        "h264_nvenc" => "h264_nvenc",
        "h264_amf" => "h264_amf",
        "h264_qsv" => "h264_qsv",
        "libx264" => "libx264",
        _ => "Auto"
    };

    public static string NormalizeQualityPreset(string? value) => (value ?? "").Trim() switch
    {
        "LowOverhead" => "LowOverhead",
        "HighQuality" => "HighQuality",
        "MaxQuality" => "MaxQuality",
        "Custom" => "Custom",
        _ => "Balanced"
    };
    public static string FilePath => Path.Combine(Dir, "config.json");

    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    public void Normalize()
    {
        SaveHotkey ??= new Hotkey { Mods = 1, Vk = 0x30 };
        OverlayHotkey ??= new Hotkey { Mods = 1 | 2, Vk = 0x4F };
        AudioDeviceId ??= "";
        CaptureWindowTitle ??= "";
        Encoder = NormalizeEncoder(Encoder);
        QualityPreset = NormalizeQualityPreset(QualityPreset);
        if (string.IsNullOrWhiteSpace(OutputFolder))
            OutputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "OpenReplay");
        if (string.IsNullOrWhiteSpace(ToastPosition)) ToastPosition = "TopRight";
        BufferSeconds = Math.Clamp(BufferSeconds <= 0 ? 30 : BufferSeconds, 5, 600);
        Fps = Math.Clamp(Fps <= 0 ? 60 : Fps, 10, 240);
        BitrateMbps = Math.Clamp(BitrateMbps <= 0 ? 20 : BitrateMbps, 2, 200);
        SysGain = Math.Clamp(double.IsFinite(SysGain) ? SysGain : 1.0, 0.0, 3.0);
        MicGain = Math.Clamp(double.IsFinite(MicGain) ? MicGain : 1.0, 0.0, 3.0);
        HudOpacity = Math.Clamp(double.IsFinite(HudOpacity) ? HudOpacity : 0.94, 0.2, 1.0);
        GlassIntensity = Math.Clamp(double.IsFinite(GlassIntensity) ? GlassIntensity : 0.35, 0.0, 1.0);
        CaptureMonitor = Math.Max(0, CaptureMonitor);
        MicDevice = Math.Max(0, MicDevice);
        MinFreeDiskMb = Math.Clamp(MinFreeDiskMb <= 0 ? 2048 : MinFreeDiskMb, 256, 1024 * 1024);
        RetentionMaxAgeDays = Math.Max(0, RetentionMaxAgeDays);
        RetentionMaxClips = Math.Max(0, RetentionMaxClips);
        RetentionMaxTotalMb = Math.Max(0, RetentionMaxTotalMb);
        if (SaveHotkey.Vk == 0) SaveHotkey = new Hotkey { Mods = 1, Vk = 0x30 };
        if (OverlayHotkey.Vk == 0) OverlayHotkey = new Hotkey { Mods = 1 | 2, Vk = 0x4F };
    }

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var c = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Opt) ?? new Config();
                // JSON null overrides non-nullable defaults, so normalize before migrations touch them.
                c.SaveHotkey ??= new Hotkey { Mods = 1, Vk = 0x30 };
                c.OverlayHotkey ??= new Hotkey { Mods = 1 | 2, Vk = 0x4F };
                c.AudioDeviceId ??= "";
                c.CaptureWindowTitle ??= "";
                c.Encoder ??= "Auto";
                if (string.IsNullOrWhiteSpace(c.OutputFolder))
                    c.OutputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "OpenReplay");
                bool changed = false;
                if (c.SettingsVersion < 2) // v1 -> v2: crisp 1080p60 defaults replace the old 720p30 ones
                {
                    if (c.Fps == 30) c.Fps = 60;
                    if (c.Resolution == "1280x720") c.Resolution = "1920x1080";
                    if (c.BitrateMbps <= 0) c.BitrateMbps = 20;
                    c.SettingsVersion = 2;
                    changed = true;
                }
                if (c.SettingsVersion < 3)
                {
                    c.SettingsVersion = 3;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(c.ToastPosition)) { c.ToastPosition = "TopRight"; changed = true; }
                if (c.SettingsVersion < 4)
                {
                    if (string.Equals(c.ToastPosition, "BottomRight", StringComparison.OrdinalIgnoreCase))
                        c.ToastPosition = "TopRight";
                    c.SettingsVersion = 4;
                    changed = true;
                }
                if (c.SettingsVersion < 5)
                {
                    // Keep the previous default migration-friendly, but preserve user-customized hotkeys.
                    if (c.SaveHotkey.Mods == (1 | 2) && c.SaveHotkey.Vk == 0x53)
                        c.SaveHotkey = new Hotkey { Mods = 1, Vk = 0x30 };
                    c.SettingsVersion = 5;
                    changed = true;
                }
                if (c.SettingsVersion < 6)
                {
                    c.QualityPreset = string.IsNullOrWhiteSpace(c.QualityPreset) ? "Balanced" : c.QualityPreset;
                    c.SettingsVersion = 6;
                    changed = true;
                }
                if (c.SettingsVersion < 7)
                {
                    if (c.MinFreeDiskMb <= 0) c.MinFreeDiskMb = 2048;
                    // Retention is opt-in; never enable automatically.
                    c.SettingsVersion = 7;
                    changed = true;
                }
                if (c.SettingsVersion < 8)
                {
                    c.AutoStartRecording = true;
                    c.SettingsVersion = 8;
                    changed = true;
                }
                c.Normalize();
                if (changed) c.Save();
                return c;
            }
        }
        catch
        {
            // Keep a copy of an unreadable config so the next Save() cannot destroy it
            // without a recovery path.
            try
            {
                if (File.Exists(FilePath))
                    File.Copy(FilePath, Path.Combine(Dir, $"config.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
            }
            catch { }
            try
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, "config-error.log"),
                    $"{DateTime.Now:O} Could not read config.json; starting with defaults.{Environment.NewLine}");
            }
            catch { }
        }
        return new Config();
    }

    public bool SaveSafe(out string? error)
    {
        error = null;
        try
        {
            Normalize();
            Directory.CreateDirectory(Dir);
            // Write to a temp file first so a crash mid-write cannot leave a truncated config.json.
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opt));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, "config-error.log"), $"{DateTime.Now:O} Save failed: {ex}{Environment.NewLine}");
            }
            catch { }
            return false;
        }
    }

    public void Save()
    {
        SaveSafe(out _);
    }

    public Config Clone()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, Opt);
            return JsonSerializer.Deserialize<Config>(json, Opt) ?? new Config();
        }
        catch { return new Config(); }
    }
}





