using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace OpenReplay;

public record ToastPart(string Text, bool IsKeycap = false);
public enum ToastKind { Success, Warning, Error }

public sealed record ToastAction(string Label, Func<Task> Invoke, IReadOnlyList<ToastPart>? HintParts = null);

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _progressTick;
    private IntPtr _hwnd;
    private bool _isHiding;
    private DateTime _hideDueUtc;
    private TimeSpan _remaining = TimeSpan.FromSeconds(5);
    private TimeSpan _total = TimeSpan.FromSeconds(5);
    private bool _isPaused;
    private ToastAction? _action;
    private bool _actionRunning;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")] private static extern IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    public ToastWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer();
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); BeginSlideOut(); };

        _progressTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _progressTick.Tick += (_, _) => UpdateProgressFromClock();

        MouseEnter += (_, _) => PauseAutoHide();
        MouseLeave += (_, _) => ResumeAutoHide();
        CloseBtn.Click += (_, _) => { _hideTimer.Stop(); _progressTick.Stop(); BeginSlideOut(); };
        ActionBtn.Click += async (_, _) => await RunActionAsync();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            SetWindowLong(_hwnd, GWL_EXSTYLE, (IntPtr)ex);
            SetWindowDisplayAffinity(_hwnd, 0);
        };
    }

    // --- Backward-compatible API ---
    public void ShowToast(string sub, Config? cfg = null, bool force = false)
        => ShowToast("Clip gespeichert", new[] { new ToastPart(sub) }, cfg, force, success: true);

    public void ShowToast(string title, string sub, Config? cfg = null, bool force = false, bool success = true)
        => ShowInternal(title, sub, null, cfg, force, success ? ToastKind.Success : ToastKind.Warning, null, TimeSpan.FromSeconds(success ? 3 : 5));

    public void ShowToast(string title, IReadOnlyList<ToastPart> parts, Config? cfg = null, bool force = false, bool success = true)
        => ShowInternal(title, null, parts, cfg, force, success ? ToastKind.Success : ToastKind.Warning, null, TimeSpan.FromSeconds(success ? 3 : 5));

    // --- New API ---
    public void ShowWarning(string title, string sub, Config? cfg = null, bool force = false, ToastAction? action = null, int durationMs = 5000)
        => ShowInternal(title, sub, null, cfg, force, ToastKind.Warning, action, TimeSpan.FromMilliseconds(durationMs));

    public void ShowSuccess(string title, string sub, Config? cfg = null, bool force = false, int durationMs = 2200)
        => ShowInternal(title, sub, null, cfg, force, ToastKind.Success, null, TimeSpan.FromMilliseconds(durationMs));

    public void ShowError(string title, string sub, Config? cfg = null, bool force = false, int durationMs = 5000, ToastAction? action = null)
        => ShowInternal(title, sub, null, cfg, force, ToastKind.Error, action, TimeSpan.FromMilliseconds(durationMs));
public void ApplyGlassIntensity(Config? cfg)
    {
        double gi = Math.Clamp(cfg?.GlassIntensity ?? 0.35, 0, 1);
        // Toast stays dark/translucent; glass intensity slightly adjusts opacity/border like before.
        byte a = (byte)Math.Round(242 - (38 * gi)); // ~F2 -> ~CC
        ToastCard.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, 0x14, 0x14, 0x17));
        byte borderA = (byte)Math.Round(0x14 + (0x20 * gi)); // 8%-ish up
        ToastCard.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(borderA, 0xFF, 0xFF, 0xFF));
    }

    private bool _hasBeenClosed;
    /// <summary>True once Close() has really run; a closed WPF window can never be shown again.</summary>
    public bool HasBeenClosed => _hasBeenClosed;

    protected override void OnClosed(EventArgs e)
    {
        _hasBeenClosed = true;
        base.OnClosed(e);
    }

    private void ShowInternal(string title, string? sub, IReadOnlyList<ToastPart>? parts, Config? cfg, bool force, ToastKind kind, ToastAction? action, TimeSpan duration)
    {
        if (!force && cfg?.ToastEnabled == false) return;
        if (_hasBeenClosed) return; // a closed window can never be shown again - drop the toast instead of crashing

        _action = action;
        _actionRunning = false;
        _total = duration <= TimeSpan.Zero ? TimeSpan.FromSeconds(5) : duration;
        _remaining = _total;
        _isPaused = false;

        TitleText.Text = title;

        if (parts != null && parts.Count > 0)
        {
            SubText.Visibility = Visibility.Collapsed;
            SubPartsPanel.Visibility = Visibility.Visible;
            RenderParts(parts, SubPartsPanel);
        }
        else
        {
            SubPartsPanel.Visibility = Visibility.Collapsed;
            SubPartsPanel.Children.Clear();
            SubText.Visibility = Visibility.Visible;
            SubText.Text = sub ?? "";
        }

        ApplyKind(kind);
        ApplyAction(action, kind);
        ApplyGlassIntensity(cfg);

        if (_hwnd != IntPtr.Zero)
            SetWindowDisplayAffinity(_hwnd, cfg?.HideOverlayFromCapture == true ? 0x11u : 0u);

        _hideTimer.Stop();
        _progressTick.Stop();
        _isHiding = false;

        if (!IsVisible)
        {
            PrepareForShow();
            try { Show(); }
            catch (InvalidOperationException) { _hasBeenClosed = true; return; }
        }

        Dispatcher.InvokeAsync(() =>
        {
            UpdateLayout();
            PositionTopRight();
            Topmost = true;

            if (_hwnd != IntPtr.Zero)
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);

            BeginSlideIn();
            StartCountdown();
        }, DispatcherPriority.Loaded);
    }

    private void ApplyAction(ToastAction? action, ToastKind kind)
    {
        if (action == null)
        {
            ActionRow.Visibility = Visibility.Collapsed;
            ActionHintPanel.Children.Clear();
            return;
        }

        ActionRow.Visibility = Visibility.Visible;
        ActionBtn.Content = action.Label;
        ActionBtn.IsEnabled = true;
        ActionBtn.Opacity = 1.0;

        // Style action button by kind
        var accent = KindAccent(kind);
        ActionBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2A, accent.R, accent.G, accent.B));
        ActionBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, accent.R, accent.G, accent.B));
        ActionBtn.Foreground = new SolidColorBrush(kind == ToastKind.Warning
            ? System.Windows.Media.Color.FromRgb(0xFD, 0xE6, 0x8A)
            : System.Windows.Media.Color.FromRgb(0xD4, 0xF7, 0xEC));

        ActionHintPanel.Children.Clear();
        if (action.HintParts != null)
            RenderParts(action.HintParts, ActionHintPanel);
    }

    private async Task RunActionAsync()
    {
        if (_action == null || _actionRunning) return;
        _actionRunning = true;
        ActionBtn.IsEnabled = false;
        ActionBtn.Opacity = 0.65;
        PauseAutoHide();
        try
        {
            await _action.Invoke();
        }
        catch
        {
            // Caller handles error display; keep toast stable.
        }
        finally
        {
            _actionRunning = false;
        }
    }

    private static void RenderParts(IReadOnlyList<ToastPart> parts, System.Windows.Controls.Panel panel)
    {
        panel.Children.Clear();
        foreach (var part in parts)
        {
            if (part.IsKeycap)
            {
                panel.Children.Add(MakeKeycap(part.Text));
            }
            else
            {
                panel.Children.Add(new TextBlock
                {
                    Text = part.Text,
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"),
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB8, 0xC0)),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }
    }

    private static Border MakeKeycap(string text)
    {
        return new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(2, 0, 2, 0),
            Child = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE4, 0xE4, 0xE7)),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    public static IReadOnlyList<ToastPart> BuildHotkeyHint(Config cfg)
    {
        var parts = new List<ToastPart>();
        parts.AddRange(HotkeyToParts(cfg.SaveHotkey));
        parts.Add(new(" Clip  ·  "));
        parts.AddRange(HotkeyToParts(cfg.OverlayHotkey));
        parts.Add(new(" Overlay"));
        return parts;
    }

    public static IReadOnlyList<ToastPart> HotkeyToParts(Hotkey hk)
    {
        var parts = new List<ToastPart>();
        void Add(string s) { if (parts.Count > 0) parts.Add(new(" ")); parts.Add(new ToastPart(s, true)); }
        if ((hk.Mods & 2) != 0) Add("Ctrl");
        if ((hk.Mods & 1) != 0) Add("Alt");
        if ((hk.Mods & 4) != 0) Add("Shift");
        if ((hk.Mods & 8) != 0) Add("Win");

        string key = hk.Display;
        foreach (var prefix in new[] { "Ctrl+", "Alt+", "Shift+", "Win+" })
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) key = key[prefix.Length..];
        key = key.Replace("Ctrl+", "").Replace("Alt+", "").Replace("Shift+", "").Replace("Win+", "");
        if (string.IsNullOrWhiteSpace(key)) key = "Key";
        Add(key);
        return parts;
    }

    private void PositionTopRight()
    {
        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : 380;
        double h = ActualHeight > 0 ? ActualHeight : 120;
        Left = Math.Max(wa.Left + 8, wa.Right - w - 20);
        Top = Math.Max(wa.Top + 8, wa.Top + 20);
    }

    private static System.Windows.Media.Color KindAccent(ToastKind kind) => kind switch
    {
        ToastKind.Success => System.Windows.Media.Color.FromRgb(0x19, 0xC3, 0x7D),
        ToastKind.Error => System.Windows.Media.Color.FromRgb(0xFF, 0x4D, 0x4F),
        _ => System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B)
    };

    private static System.Windows.Media.Color KindIcon(ToastKind kind) => kind switch
    {
        ToastKind.Success => System.Windows.Media.Color.FromRgb(0x27, 0xD1, 0x8C),
        ToastKind.Error => System.Windows.Media.Color.FromRgb(0xFF, 0x8A, 0x8C),
        _ => System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24)
    };

    private void ApplyKind(ToastKind kind)
    {
        var accent = KindAccent(kind);
        var icon = KindIcon(kind);

        BadgeBgBrush.Color = System.Windows.Media.Color.FromArgb(0x26, accent.R, accent.G, accent.B);
        BadgeBorderBrush.Color = System.Windows.Media.Color.FromArgb(0x40, accent.R, accent.G, accent.B);

        IconGlyph.Stroke = new SolidColorBrush(icon);
        IconGlyph.Fill = System.Windows.Media.Brushes.Transparent;
        IconGlyph.StrokeThickness = 1.8;

        // Icons: success = check, warning = recording off, error = circled x.
        IconGlyph.Data = (Geometry)FindResource(kind switch
        {
            ToastKind.Success => "IcoCheck",
            ToastKind.Error => "IcoCircleX",
            _ => "IcoCircleOff"
        });

        ProgressLine.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD9, accent.R, accent.G, accent.B));
    }

    private static bool ReduceMotion() => !SystemParameters.ClientAreaAnimation;

    private void PrepareForShow()
    {
        RootGrid.BeginAnimation(UIElement.OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        RootGrid.Opacity = 0;
        SlideTransform.X = ReduceMotion() ? 0 : 56;
        ToastScale.ScaleX = ReduceMotion() ? 1 : 0.96;
        ToastScale.ScaleY = ReduceMotion() ? 1 : 0.96;
        ProgressScale.ScaleX = 1.0;
    }

    private void StartCountdown()
    {
        _hideTimer.Stop();
        _progressTick.Stop();
        _remaining = _total;
        _hideDueUtc = DateTime.UtcNow + _remaining;

        ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ProgressScale.ScaleX = 1.0;

        _hideTimer.Interval = _remaining;
        _hideTimer.Start();
        _progressTick.Start();
    }

    private void UpdateProgressFromClock()
    {
        if (_isPaused || _isHiding || !IsVisible) return;
        var left = _hideDueUtc - DateTime.UtcNow;
        double ratio = _total.TotalMilliseconds <= 0 ? 0 : Math.Clamp(left.TotalMilliseconds / _total.TotalMilliseconds, 0, 1);
        ProgressScale.ScaleX = ratio;
    }

    private void PauseAutoHide()
    {
        if (!IsMouseOver) return;
        if (_isPaused) return;
        _isPaused = true;
        _hideTimer.Stop();
        _progressTick.Stop();
        _remaining = _hideDueUtc - DateTime.UtcNow;
        if (_remaining < TimeSpan.Zero) _remaining = TimeSpan.Zero;

        // Freeze progress at current position.
        ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        double ratio = _total.TotalMilliseconds <= 0 ? 0 : Math.Clamp(_remaining.TotalMilliseconds / _total.TotalMilliseconds, 0, 1);
        ProgressScale.ScaleX = ratio;

        // If hiding animation is in flight, cancel it and keep visible.
        if (_isHiding || RootGrid.Opacity < 0.99)
        {
            _isHiding = false;
            RootGrid.BeginAnimation(UIElement.OpacityProperty, null);
            SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RootGrid.Opacity = 1;
            SlideTransform.X = 0;
            ToastScale.ScaleX = 1;
            ToastScale.ScaleY = 1;
        }
    }

    private void ResumeAutoHide()
    {
        if (!IsVisible || _isHiding) return;
        if (_actionRunning) return; // keep paused while action runs
        if (IsMouseOver) return;
        if (!_isPaused)
        {
            // safety: if somehow no timer is running, restart
            if (!_hideTimer.IsEnabled) StartCountdown();
            return;
        }
        _isPaused = false;
        if (_remaining <= TimeSpan.FromMilliseconds(100)) _remaining = TimeSpan.FromMilliseconds(250);
        _hideDueUtc = DateTime.UtcNow + _remaining;
        _hideTimer.Stop();
        _hideTimer.Interval = _remaining;
        _hideTimer.Start();
        _progressTick.Start();
    }

    private void BeginSlideIn()
    {
        RootGrid.BeginAnimation(UIElement.OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (ReduceMotion())
        {
            RootGrid.Opacity = 1;
            SlideTransform.X = 0;
            ToastScale.ScaleX = 1;
            ToastScale.ScaleY = 1;
            return;
        }

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(220);

        SlideTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation { From = 56, To = 0, Duration = dur, EasingFunction = easeOut, FillBehavior = FillBehavior.HoldEnd });
        RootGrid.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation { From = Math.Max(0, RootGrid.Opacity), To = 1, Duration = dur, EasingFunction = easeOut, FillBehavior = FillBehavior.HoldEnd });
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation { From = 0.96, To = 1.0, Duration = dur, EasingFunction = easeOut, FillBehavior = FillBehavior.HoldEnd });
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation { From = 0.96, To = 1.0, Duration = dur, EasingFunction = easeOut, FillBehavior = FillBehavior.HoldEnd });
    }

    private void BeginSlideOut()
    {
        if (_isHiding || !IsVisible) return;
        _isHiding = true;
        _hideTimer.Stop();
        _progressTick.Stop();

        RootGrid.BeginAnimation(UIElement.OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (ReduceMotion())
        {
            CompleteHide();
            return;
        }

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(160);

        var slideOut = new DoubleAnimation { From = SlideTransform.X, To = 56, Duration = dur, EasingFunction = easeIn, FillBehavior = FillBehavior.Stop };
        var fadeOut = new DoubleAnimation { From = RootGrid.Opacity, To = 0, Duration = dur, EasingFunction = easeIn, FillBehavior = FillBehavior.Stop };

        slideOut.Completed += (_, _) =>
        {
            if (_isHiding) CompleteHide();
        };

        SlideTransform.BeginAnimation(TranslateTransform.XProperty, slideOut);
        RootGrid.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private void CompleteHide()
    {
        _hideTimer.Stop();
        _progressTick.Stop();
        _isHiding = false;
        _isPaused = false;
        _action = null;
        _actionRunning = false;
        RootGrid.BeginAnimation(UIElement.OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGrid.Opacity = 0;
        SlideTransform.X = ReduceMotion() ? 0 : 56;
        ToastScale.ScaleX = ReduceMotion() ? 1 : 0.96;
        ToastScale.ScaleY = ReduceMotion() ? 1 : 0.96;
        ProgressScale.ScaleX = 1.0;
        Hide();
    }
}



