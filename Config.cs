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

            if (up.Length == 1 && up[0] >= 'A' && up[0] <= 'Z') { vk = (uint)up[0]; continue; }
            if (up.Length == 1 && up[0] >= '0' && up[0] <= '9') { vk = (uint)up[0]; continue; }
            if (up.StartsWith("F") && int.TryParse(up[1..], out int fn) && fn >= 1 && fn <= 24) { vk = (uint)(0x6F + fn); continue; }
            // common names
            vk = up switch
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
        hk.Mods = mods;
        hk.Vk = vk;
        return hk;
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
    public int SettingsVersion { get; set; } = 5;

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
    public double GlassIntensity { get; set; } = 0.35; // 0.0 = solid/off, 1.0 = max liquid glass
    public string OutputFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "OpenReplay");
    public Hotkey SaveHotkey { get; set; } = new() { Mods = 1, Vk = 0x30 };        // Alt+0
    public Hotkey OverlayHotkey { get; set; } = new() { Mods = 1 | 2, Vk = 0x4F }; // Ctrl+Alt+O

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenReplay");
    public static string FilePath => Path.Combine(Dir, "config.json");

    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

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
                if (c.Normalize()) changed = true;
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

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            // Write to a temp file first so a crash mid-write cannot leave a truncated config.json.
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opt));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { }
    }

    /// <summary>
    /// Clamps values loaded from disk to the ranges the UI/ffmpeg can handle.
    /// Returns true when at least one value had to be changed.
    /// </summary>
    public bool Normalize()
    {
        bool changed = false;
        changed |= SetIfChanged(Math.Clamp(BufferSeconds, 5, 600), BufferSeconds, v => BufferSeconds = v);
        changed |= SetIfChanged(Math.Clamp(Fps, 15, 240), Fps, v => Fps = v);
        changed |= SetIfChanged(Math.Clamp(BitrateMbps, 1, 200), BitrateMbps, v => BitrateMbps = v);
        changed |= SetIfChanged(Math.Clamp(MicDevice, 0, 64), MicDevice, v => MicDevice = v);
        changed |= SetIfChanged(Math.Clamp(CaptureMonitor, 0, 32), CaptureMonitor, v => CaptureMonitor = v);
        changed |= SetIfChanged(ClampRange(SysGain, 0, 4, 1.0), SysGain, v => SysGain = v);
        changed |= SetIfChanged(ClampRange(MicGain, 0, 4, 1.0), MicGain, v => MicGain = v);
        changed |= SetIfChanged(ClampRange(HudOpacity, 0.1, 1, 0.94), HudOpacity, v => HudOpacity = v);
        changed |= SetIfChanged(ClampRange(GlassIntensity, 0, 1, 0.35), GlassIntensity, v => GlassIntensity = v);

        string resolution = NormalizeResolution(Resolution);
        if (resolution != Resolution) { Resolution = resolution; changed = true; }

        string encoder = (Encoder ?? "").Trim();
        if (!EncoderValues.Contains(encoder)) encoder = "Auto";
        if (encoder != Encoder) { Encoder = encoder; changed = true; }

        string toastPos = (ToastPosition ?? "").Trim();
        if (!ToastPositions.Contains(toastPos)) toastPos = "TopRight";
        if (toastPos != ToastPosition) { ToastPosition = toastPos; changed = true; }

        changed |= NormalizeHotkey(SaveHotkey);
        changed |= NormalizeHotkey(OverlayHotkey);
        return changed;
    }

    private static readonly HashSet<string> EncoderValues = new(StringComparer.OrdinalIgnoreCase)
    { "Auto", "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };
    private static readonly HashSet<string> ToastPositions = new(StringComparer.OrdinalIgnoreCase)
    { "TopRight", "TopLeft", "BottomRight", "BottomLeft", "TopCenter" };

    private static bool NormalizeHotkey(Hotkey? hk)
    {
        if (hk == null) return false;
        bool changed = false;
        uint mods = hk.Mods & 0x0F;
        if (mods != hk.Mods) { hk.Mods = mods; changed = true; }
        uint vk = hk.Vk <= 0xFF ? hk.Vk : 0;
        if (vk != hk.Vk) { hk.Vk = vk; changed = true; }
        return changed;
    }

    private static string NormalizeResolution(string? value)
    {
        string raw = (value ?? "").Trim();
        if (raw.Equals("Native", StringComparison.OrdinalIgnoreCase)) return "Native";
        var parts = raw.ToLowerInvariant().Split('x');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h) &&
            w >= 16 && h >= 16 && w <= 16384 && h <= 16384)
            return $"{w}x{h}";
        return "1920x1080";
    }

    private static double ClampRange(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
        return Math.Clamp(value, min, max);
    }

    private static bool SetIfChanged<T>(T normalized, T current, Action<T> setter)
        where T : IEquatable<T>
    {
        if (normalized.Equals(current)) return false;
        setter(normalized);
        return true;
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





