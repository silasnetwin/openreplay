using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace OpenReplay;

/// <summary>
/// Global hotkeys via Win32 RegisterHotKey on a hidden message-only window.
/// Respects the hotkeys configured in Config.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    public const int IdSave = 1;
    public const int IdOverlay = 2;

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int ERROR_INVALID_PARAMETER = 87;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    public event Action<int>? Pressed;

    public bool SaveHotkeyRegistered { get; private set; }
    public bool OverlayHotkeyRegistered { get; private set; }
    public string SaveHotkeyError { get; private set; } = "";
    public string OverlayHotkeyError { get; private set; } = "";
    public string LastStatus { get; private set; } = "";

    public HotkeyService()
    {
        var p = new HwndSourceParameters("OpenReplayHotkeys")
        {
            ParentWindow = HWND_MESSAGE,
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            Pressed?.Invoke(wParam.ToInt32());
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void RegisterAll(Config cfg)
    {
        if (_source == null) return;
        var h = _source.Handle;
        UnregisterHotKey(h, IdSave);
        UnregisterHotKey(h, IdOverlay);

        bool duplicate = cfg.SaveHotkey.Mods == cfg.OverlayHotkey.Mods && cfg.SaveHotkey.Vk == cfg.OverlayHotkey.Vk;

        SaveHotkeyRegistered = TryRegister(h, IdSave, cfg.SaveHotkey, out int saveError);
        SaveHotkeyError = SaveHotkeyRegistered ? "" : DescribeError(cfg.SaveHotkey, saveError);

        if (duplicate)
        {
            OverlayHotkeyRegistered = false;
            OverlayHotkeyError = $"{cfg.OverlayHotkey.Display} conflicts with Save hotkey. Choose a different shortcut.";
        }
        else
        {
            OverlayHotkeyRegistered = TryRegister(h, IdOverlay, cfg.OverlayHotkey, out int overlayError);
            OverlayHotkeyError = OverlayHotkeyRegistered ? "" : DescribeError(cfg.OverlayHotkey, overlayError);
        }

        LastStatus = BuildStatus(cfg);
    }

    public static string? GetConflict(Config cfg)
    {
        if (cfg.SaveHotkey.Mods == cfg.OverlayHotkey.Mods && cfg.SaveHotkey.Vk == cfg.OverlayHotkey.Vk)
            return $"Save and Overlay hotkeys both use {cfg.SaveHotkey.Display}.";
        return null;
    }

    private static bool TryRegister(IntPtr hWnd, int id, Hotkey hotkey, out int error)
    {
        error = ERROR_INVALID_PARAMETER;
        if (hotkey.Vk == 0) return false;

        if (RegisterHotKey(hWnd, id, hotkey.Mods | MOD_NOREPEAT, hotkey.Vk))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        if (error == 0) error = ERROR_INVALID_PARAMETER;
        if (RegisterHotKey(hWnd, id, hotkey.Mods, hotkey.Vk))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        if (error == 0) error = ERROR_INVALID_PARAMETER;
        return false;
    }

    private static string DescribeError(Hotkey hotkey, int error)
    {
        string reason = error switch
        {
            ERROR_HOTKEY_ALREADY_REGISTERED => "is already used by another application",
            ERROR_INVALID_PARAMETER => "is invalid",
            _ => $"could not be registered (Windows error {error})",
        };
        return $"{hotkey.Display} {reason}. Choose a different shortcut in Settings.";
    }

    private string BuildStatus(Config cfg)
    {
        string save = SaveHotkeyRegistered ? cfg.SaveHotkey.Display : $"{cfg.SaveHotkey.Display} (nicht verfügbar)";
        string overlay = OverlayHotkeyRegistered ? cfg.OverlayHotkey.Display : $"{cfg.OverlayHotkey.Display} (nicht verfügbar)";
        if (SaveHotkeyRegistered && OverlayHotkeyRegistered)
            return $"Hotkeys active: Save {save} | Overlay {overlay}";
        string issue = !SaveHotkeyRegistered ? SaveHotkeyError : OverlayHotkeyError;
        return $"Hotkey-Problem: {issue}";
    }

    public void Dispose()
    {
        if (_source == null) return;
        var h = _source.Handle;
        UnregisterHotKey(h, IdSave);
        UnregisterHotKey(h, IdOverlay);
        _source.RemoveHook(WndProc);
        _source.Dispose();
        _source = null;
    }
}
