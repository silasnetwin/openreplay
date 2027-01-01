using System.IO;
using OpenReplay;

// Fast pure-logic checks (#16): no WPF Application, no window capture, no ffmpeg.
// Covers hotkey parsing, config defaults/clone, game-name resolution from sidecars,
// and clip-library listing/filtering/deleting in an isolated temp folder.
int checks = 0;

void Check(bool condition, string name)
{
    checks++;
    if (!condition) throw new InvalidOperationException($"FAIL: {name}");
    Console.WriteLine($"PASS {name}");
}

try
{
    // --- Hotkey.Parse / Display round-trips ---
    var alt0 = Hotkey.Parse("Alt+0");
    Check(alt0.Mods == 1 && alt0.Vk == 0x30, "Hotkey.Parse Alt+0");
    Check(alt0.Display == "Alt+0", "Hotkey.Display Alt+0");

    var ctrlAltO = Hotkey.Parse("Ctrl+Alt+O");
    Check(ctrlAltO.Mods == (1 | 2) && ctrlAltO.Vk == 0x4F, "Hotkey.Parse Ctrl+Alt+O");
    var roundTrip = Hotkey.Parse(ctrlAltO.Display);
    Check(roundTrip.Mods == ctrlAltO.Mods && roundTrip.Vk == ctrlAltO.Vk, "Hotkey Display/Parse round-trip");

    var f5 = Hotkey.Parse("F5");
    Check(f5.Mods == 0 && f5.Vk == 0x74 && f5.Display == "F5", "Hotkey.Parse F5 (case-insensitive input)");
    Check(Hotkey.Parse("shift+f12").Vk == 0x7B, "Hotkey.Parse shift+F12");
    Check(Hotkey.Parse("").Vk == 0 && Hotkey.Parse(null).Vk == 0, "Hotkey.Parse empty/null is unassigned");
    Check(Hotkey.Parse("BogusToken").Vk == 0, "Hotkey.Parse unknown token is unassigned");
    Check(Hotkey.Parse("Space").Vk == 0x20, "Hotkey.Parse Space");

    // --- Config defaults & clone (no file IO: Load/Save touch %APPDATA%) ---
    var defaults = new Config();
    Check(defaults.SettingsVersion == 5 && defaults.BufferSeconds == 30 && defaults.Fps == 60
        && defaults.Resolution == "1920x1080" && defaults.BitrateMbps == 20 && defaults.Encoder == "Auto",
        "Config defaults (1080p60, 30s buffer, 20 Mbps)");
    Check(defaults.SaveHotkey.Mods == 1 && defaults.SaveHotkey.Vk == 0x30
        && defaults.OverlayHotkey.Mods == (1 | 2) && defaults.OverlayHotkey.Vk == 0x4F,
        "Config default hotkeys Alt+0 / Ctrl+Alt+O");

    var clone = defaults.Clone();
    clone.Fps = 120;
    Check(clone.Fps == 120 && defaults.Fps == 60, "Config.Clone is independent");

    // --- Config.Normalize clamps invalid persisted values ---
    var bad = new Config
    {
        BufferSeconds = -5, Fps = 9999, BitrateMbps = 0, Resolution = "full hd",
        SysGain = 99, MicGain = double.NaN, GlassIntensity = 5, HudOpacity = -1,
        MicDevice = -3, CaptureMonitor = -1, Encoder = "bogus", ToastPosition = "Middle",
        SaveHotkey = new Hotkey { Mods = 0xFFFFFFFF, Vk = 9999 }
    };
    Check(bad.Normalize(), "Config.Normalize reports changes for invalid values");
    Check(bad.BufferSeconds == 5 && bad.Fps == 240 && bad.BitrateMbps == 1 && bad.Resolution == "1920x1080",
        "Config.Normalize clamps capture ranges and resolution");
    Check(bad.SysGain == 4 && bad.MicGain == 1 && bad.GlassIntensity == 1 && bad.HudOpacity == 0.1,
        "Config.Normalize clamps gains and opacity");
    Check(bad.MicDevice == 0 && bad.CaptureMonitor == 0 && bad.Encoder == "Auto" && bad.ToastPosition == "TopRight",
        "Config.Normalize fixes devices, encoder and toast position");
    Check(bad.SaveHotkey.Mods == 0x0F && bad.SaveHotkey.Vk == 0, "Config.Normalize masks invalid hotkey values");
    Check(!bad.Normalize(), "Config.Normalize is stable after the first pass");
    var custom = new Config { Resolution = "2560x1440", Encoder = "libx264", ToastPosition = "BottomLeft" };
    Check(!custom.Normalize() && custom.Resolution == "2560x1440", "Config.Normalize keeps valid custom values");
    var upper = new Config { Resolution = "2560X1440" };
    Check(upper.Normalize() && upper.Resolution == "2560x1440", "Config.Normalize lowercases resolution separators");

    // --- GameDetector / clip metadata via sidecars ---
    string root = Path.Combine(Path.GetTempPath(), "OpenReplay", "PureLogicTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        string noSidecar = Path.Combine(root, "clip.mp4");
        File.WriteAllBytes(noSidecar, [1]);
        Check(GameDetector.ResolveGameForClip(noSidecar) == "Desktop", "ResolveGameForClip without sidecar is Desktop");

        string withSidecar = Path.Combine(root, "minecraft.mp4");
        File.WriteAllBytes(withSidecar, [2]);
        ClipMetadata.WriteForVideo(withSidecar, new ClipMetadata { Game = "Minecraft", Title = "Clip" });
        Check(GameDetector.ResolveGameForClip(withSidecar) == "Minecraft", "ResolveGameForClip reads sidecar game");

        // --- ClipLibraryService listing / filtering / delete ---
        var library = new ClipLibraryService();
        Check(library.List(Path.Combine(root, "does-not-exist")).Count == 0, "ClipLibrary.List missing folder is empty");

        var listed = library.List(root);
        Check(listed.Count == 2 && listed.Any(c => c.Game == "Minecraft"), "ClipLibrary.List includes sidecar game");

        string tempFile = Path.Combine(root, "partial.tmp.mp4");
        File.WriteAllBytes(tempFile, [3]);
        Check(library.List(root).Count == 2, "ClipLibrary.List excludes .tmp.mp4 files");
        Check(library.List(root, limit: 1).Count == 1, "ClipLibrary.List honours limit");
        Check(library.List(root, limit: 0).Count == 0, "ClipLibrary.List limit 0 is empty");

        library.Delete(withSidecar);
        Check(!File.Exists(withSidecar) && !File.Exists(ClipMetadata.SidecarPathForVideo(withSidecar)),
            "ClipLibrary.Delete removes video and sidecar (to Recycle Bin)");

        library.Rename(noSidecar, "Desktop", "Renamed");
        Check(ClipMetadata.TryReadForVideo(noSidecar)?.Title == "Renamed", "ClipLibrary.Rename persists title");
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    Console.WriteLine($"PURE LOGIC TESTS PASS ({checks} checks)");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
