using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace OpenReplay;

internal static class WindowBlurHelper
{
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_BLURBEHIND = 3;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor; // ABGR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    public static bool EnableBlur(Window window, uint tintColor = 0xCC141418)
    {
        return Enable(window, ACCENT_ENABLE_ACRYLICBLURBEHIND, tintColor);
    }

    public static bool EnableBlurBehind(Window window, uint tintColor = 0xCC141418)
    {
        return Enable(window, ACCENT_ENABLE_BLURBEHIND, tintColor);
    }

    public static void DisableBlur(Window window)
    {
        Enable(window, ACCENT_DISABLED, 0);
    }

    private static bool Enable(Window window, int accentState, uint gradientColor)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        var accent = new AccentPolicy
        {
            AccentState = accentState,
            AccentFlags = 2, // draw blur border
            GradientColor = gradientColor,
            AnimationId = 0
        };

        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr pAccent = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, pAccent, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = pAccent,
                SizeOfData = size
            };
            return SetWindowCompositionAttribute(hwnd, ref data) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(pAccent);
        }
    }

    public static System.Windows.Media.Color ColorFromAbgr(uint abgr)
    {
        byte a = (byte)((abgr >> 24) & 0xFF);
        byte b = (byte)((abgr >> 16) & 0xFF);
        byte g = (byte)((abgr >> 8) & 0xFF);
        byte r = (byte)(abgr & 0xFF);
        return System.Windows.Media.Color.FromArgb(a, r, g, b);
    }
}


