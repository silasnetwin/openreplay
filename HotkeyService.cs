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

        SaveHotkeyRegistered = TryRegister(h, IdSave, cfg.SaveHotkey, out int saveError);
        SaveHotkeyError = SaveHotkeyRegistered ? "" : DescribeError(cfg.SaveHotkey, saveError);
        if (SameCombo(cfg.SaveHotkey, cfg.OverlayHotkey))
        {
            // Windows reports "already registered" here, which wrongly blames another app.
            OverlayHotkeyRegistered = false;
            OverlayHotkeyError = $"{cfg.OverlayHotkey.Display} ist bereits als Speicher-Hotkey belegt. Wähle in den Einstellungen eine andere Tastenkombination.";
        }
        else
        {
            OverlayHotkeyRegistered = TryRegister(h, IdOverlay, cfg.OverlayHotkey, out int overlayError);
            OverlayHotkeyError = OverlayHotkeyRegistered ? "" : DescribeError(cfg.OverlayHotkey, overlayError);
        }

        LastStatus = BuildStatus(cfg);
    }

    /// <summary>True when both hotkeys are assigned and use the same key and modifiers.</summary>
    public static bool SameCombo(Hotkey a, Hotkey b)
        => a.Vk != 0 && b.Vk != 0 && a.Vk == b.Vk && a.Mods == b.Mods;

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
            ERROR_HOTKEY_ALREADY_REGISTERED => "wird bereits von einer anderen Anwendung verwendet",
            ERROR_INVALID_PARAMETER => "ist ungültig",
            _ => $"konnte nicht registriert werden (Windows-Fehler {error})",
        };
        return $"{hotkey.Display} {reason}. Wähle in den Einstellungen eine andere Tastenkombination.";
    }

    private string BuildStatus(Config cfg)
    {
        string save = SaveHotkeyRegistered ? cfg.SaveHotkey.Display : $"{cfg.SaveHotkey.Display} (nicht verfügbar)";
        string overlay = OverlayHotkeyRegistered ? cfg.OverlayHotkey.Display : $"{cfg.OverlayHotkey.Display} (nicht verfügbar)";
        if (SaveHotkeyRegistered && OverlayHotkeyRegistered)
            return $"Hotkeys aktiv: Speichern {save} | Overlay {overlay}";
        string issue = (!SaveHotkeyRegistered, !OverlayHotkeyRegistered) switch
        {
            (true, true) => $"{SaveHotkeyError} {OverlayHotkeyError}",
            (true, false) => SaveHotkeyError,
            _ => OverlayHotkeyError,
        };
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
