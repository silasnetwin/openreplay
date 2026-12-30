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
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    public event Action<int>? Pressed;

    public bool SaveHotkeyRegistered { get; private set; }
    public bool OverlayHotkeyRegistered { get; private set; }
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

        SaveHotkeyRegistered = RegisterHotKey(h, IdSave, cfg.SaveHotkey.Mods | MOD_NOREPEAT, cfg.SaveHotkey.Vk);
        if (!SaveHotkeyRegistered)
            SaveHotkeyRegistered = RegisterHotKey(h, IdSave, cfg.SaveHotkey.Mods, cfg.SaveHotkey.Vk);

        OverlayHotkeyRegistered = RegisterHotKey(h, IdOverlay, cfg.OverlayHotkey.Mods | MOD_NOREPEAT, cfg.OverlayHotkey.Vk);
        if (!OverlayHotkeyRegistered)
            OverlayHotkeyRegistered = RegisterHotKey(h, IdOverlay, cfg.OverlayHotkey.Mods, cfg.OverlayHotkey.Vk);

        LastStatus = BuildStatus(cfg);
    }

    private string BuildStatus(Config cfg)
    {
        string save = SaveHotkeyRegistered ? cfg.SaveHotkey.Display : $"{cfg.SaveHotkey.Display} (blockiert)";
        string overlay = OverlayHotkeyRegistered ? cfg.OverlayHotkey.Display : $"{cfg.OverlayHotkey.Display} (blockiert)";
        if (SaveHotkeyRegistered && OverlayHotkeyRegistered)
            return $"Hotkeys aktiv: Speichern {save} | Overlay {overlay}";
        return $"Hotkey-Problem: Speichern {save} | Overlay {overlay}";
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
