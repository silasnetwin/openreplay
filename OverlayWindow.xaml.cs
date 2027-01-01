using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OpenReplay;

public partial class OverlayWindow : Window
{
    private Config _cfg = new();
    private IntPtr _hwnd;
    private bool _allowClose;
    private string _lastStatus = "";

    public event Action? SettingsChanged;
    #pragma warning disable CS0067
    public event Action? HotkeyChanged; // kept for API compatibility
    #pragma warning restore CS0067
    public event Action? PersistOnly;
    public event Action? SaveRequested;
    public event Action? OpenSettingsRequested;
    public event Action? RetryRequested;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    public OverlayWindow() { InitializeComponent(); }
    public OverlayWindow(Config cfg) { _cfg = cfg; InitializeComponent(); }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        EnableNoActivate();
        RestoreDockSpotIfAny();
        ApplyGlassFromConfig();
    }

    public void Init(Config cfg)
    {
        _cfg = cfg;
        Wire();
        LoadFromConfig();
    }

    private bool _dragging;
    private System.Windows.Point _dragCursorStart;
    private System.Windows.Point _dragWindowStart;
    private SnapTargetsWindow? _snapTargets;
    private DockSpot _lastSnapSpot = DockSpot.Top;
    private double _dpiX = 1.0, _dpiY = 1.0;

    private void Wire()
    {
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;
            BeginManualDrag(e);
        };
        MouseMove += (_, e) =>
        {
            if (_dragging) UpdateManualDrag();
        };
        MouseLeftButtonUp += (_, _) => EndManualDrag();

        CloseBtn.Click += (_, _) => FadeOut();
        SettingsBtn.Click += (_, _) => OpenSettingsRequested?.Invoke();
        HudSaveBtn.Click += (_, _) => SaveRequested?.Invoke();
        RetryBtn.Click += (_, _) => RetryRequested?.Invoke();

        AudioToggleBtn.Click += (_, _) =>
        {
            _cfg.Audio = !_cfg.Audio;
            UpdateQuickToggles();
            PersistOnly?.Invoke();
            SettingsChanged?.Invoke();
        };
        MicToggleBtn.Click += (_, _) =>
        {
            _cfg.Mic = !_cfg.Mic;
            UpdateQuickToggles();
            PersistOnly?.Invoke();
            SettingsChanged?.Invoke();
        };
    }

    public enum DockSpot { Top, Bottom, Left, Right }

    private void BeginManualDrag(MouseButtonEventArgs e)
    {
        _dragging = true;
        UpdateDpiCache();
        _dragCursorStart = GetCursorPosDip();
        _dragWindowStart = new System.Windows.Point(Left, Top);
        _lastSnapSpot = (DockSpot)(-1);
        CaptureMouse();
        EnsureSnapTargets().ShowFor(this);
        UpdateManualDrag();
        e.Handled = true;
    }

    private void UpdateManualDrag()
    {
        if (!_dragging) return;
        var cur = GetCursorPosDip();
        Left = _dragWindowStart.X + (cur.X - _dragCursorStart.X);
        Top = _dragWindowStart.Y + (cur.Y - _dragCursorStart.Y);

        var nearest = GetNearestDockSpot();
        if (nearest != _lastSnapSpot)
        {
            _lastSnapSpot = nearest;
            _snapTargets?.SetActive(nearest);
        }
    }

    private void EndManualDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();

        var nearest = GetNearestDockSpot();
        ApplyDockSpot(nearest);

        _snapTargets?.HideTargets();
    }

    private void UpdateDpiCache()
    {
        try
        {
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                _dpiX = source.CompositionTarget.TransformFromDevice.M11;
                _dpiY = source.CompositionTarget.TransformFromDevice.M22;
                return;
            }
        }
        catch { }
        _dpiX = 1.0; _dpiY = 1.0;
    }

    private SnapTargetsWindow EnsureSnapTargets()
    {
        _snapTargets ??= new SnapTargetsWindow();
        return _snapTargets;
    }

    private DockSpot GetNearestDockSpot()
    {
        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        var candidates = new (DockSpot spot, System.Windows.Point p)[]
        {
            (DockSpot.Top,    new System.Windows.Point(wa.Left + (wa.Width - w) / 2, wa.Top + 24)),
            (DockSpot.Bottom, new System.Windows.Point(wa.Left + (wa.Width - w) / 2, wa.Bottom - h - 24)),
            (DockSpot.Left,   new System.Windows.Point(wa.Left + 24, wa.Top + (wa.Height - h) / 2)),
            (DockSpot.Right,  new System.Windows.Point(wa.Right - w - 24, wa.Top + (wa.Height - h) / 2)),
        };

        var center = new System.Windows.Point(Left + w / 2, Top + h / 2);
        DockSpot best = DockSpot.Top;
        double bestDist = double.MaxValue;
        foreach (var c in candidates)
        {
            var cCenter = new System.Windows.Point(c.p.X + w / 2, c.p.Y + h / 2);
            double dx = center.X - cCenter.X;
            double dy = center.Y - cCenter.Y;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist) { bestDist = dist; best = c.spot; }
        }
        return best;
    }

    private void ApplyDockLayout(DockSpot spot)
    {
        bool vertical = spot == DockSpot.Left || spot == DockSpot.Right;
        Width = vertical ? 132 : 560;
        if (CardBorderEl != null) CardBorderEl.Padding = vertical ? new Thickness(10) : new Thickness(16, 14, 16, 14);

        if (HeaderGrid != null)
        {
            HeaderGrid.ColumnDefinitions.Clear();
            HeaderGrid.RowDefinitions.Clear();
            if (vertical)
            {
                HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetColumn(StatusPanel, 0); Grid.SetRow(StatusPanel, 0);
                Grid.SetColumn(TogglesPanel, 0); Grid.SetRow(TogglesPanel, 1);
                Grid.SetColumn(WindowBtnsPanel, 0); Grid.SetRow(WindowBtnsPanel, 2);

                StatusPanel.Margin = new Thickness(0, 0, 0, 8);
                TogglesPanel.Margin = new Thickness(0, 0, 0, 8);
                TogglesPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                WindowBtnsPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            }
            else
            {
                HeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                HeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                HeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                Grid.SetRow(StatusPanel, 0); Grid.SetColumn(StatusPanel, 0);
                Grid.SetRow(TogglesPanel, 0); Grid.SetColumn(TogglesPanel, 1);
                Grid.SetRow(WindowBtnsPanel, 0); Grid.SetColumn(WindowBtnsPanel, 2);

                StatusPanel.Margin = new Thickness(0, 0, 12, 0);
                TogglesPanel.Margin = new Thickness(0, 0, 12, 0);
                TogglesPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                WindowBtnsPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            }
        }

        if (BottomGrid != null)
        {
            BottomGrid.ColumnDefinitions.Clear();
            BottomGrid.RowDefinitions.Clear();
            if (vertical)
            {
                BottomGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                BottomGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(BufferPanel, 0); Grid.SetRow(BufferPanel, 0);
                Grid.SetColumn(HudSaveBtn, 0); Grid.SetRow(HudSaveBtn, 1);
                BufferPanel.Margin = new Thickness(0, 0, 0, 10);
                BufferPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                HudSaveBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
            }
            else
            {
                BottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                BottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetRow(BufferPanel, 0); Grid.SetColumn(BufferPanel, 0);
                Grid.SetRow(HudSaveBtn, 0); Grid.SetColumn(HudSaveBtn, 1);
                BufferPanel.Margin = new Thickness(0, 0, 0, 0);
                BufferPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                HudSaveBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            }
        }

        if (HudStatus != null) { HudStatus.MaxWidth = vertical ? 90 : 240; HudStatus.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible; }
        if (HudTitleText != null) { HudTitleText.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible; }
        if (StatusPanel != null) StatusPanel.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        if (SaveHotkeyBadge != null) SaveHotkeyBadge.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        if (SaveHotkeyText != null) SaveHotkeyText.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        if (SaveBtnLabel != null) { SaveBtnLabel.Text = vertical ? "Save" : "Clip speichern"; SaveBtnLabel.FontSize = vertical ? 12 : 13; }
        if (BufferLabel != null) BufferLabel.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        if (BufferPanel != null) BufferPanel.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        if (BufferPills != null) BufferPills.MaxWidth = vertical ? 100 : double.PositiveInfinity;
    }

    private void ApplyDockSpot(DockSpot spot)
    {
        ApplyDockLayout(spot);
        // update width-dependent layout before positioning
        Measure(new System.Windows.Size(Width, double.PositiveInfinity));
        Arrange(new Rect(0, 0, Width, DesiredSize.Height));
        UpdateLayout();

        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        if (w <= 0 || double.IsNaN(w)) w = Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (h <= 0 || double.IsNaN(h)) h = DesiredSize.Height > 0 ? DesiredSize.Height : 160;

        double left = 24;
        double top = 24;
        switch (spot)
        {
            case DockSpot.Top:
                left = wa.Left + (wa.Width - w) / 2;
                top = wa.Top + 24;
                break;
            case DockSpot.Bottom:
                left = wa.Left + (wa.Width - w) / 2;
                top = wa.Bottom - h - 24;
                break;
            case DockSpot.Left:
                left = wa.Left + 24;
                top = wa.Top + (wa.Height - h) / 2;
                break;
            case DockSpot.Right:
                left = wa.Right - w - 24;
                top = wa.Top + (wa.Height - h) / 2;
                break;
        }

        // clamp fully on-screen
        left = Math.Max(wa.Left + 8, Math.Min(left, wa.Right - w - 8));
        top = Math.Max(wa.Top + 8, Math.Min(top, wa.Bottom - h - 8));

        Left = left;
        Top = top;
        SaveDockSpot(spot);
    }

    private void SaveDockSpot(DockSpot spot)
    {
        _cfg.OverlayX = (double)(int)spot;
        _cfg.OverlayY = -1; // sentinel: docked mode
        try { _cfg.Save(); } catch { }
    }

    private void RestoreDockSpotIfAny()
    {
        if (Math.Abs(_cfg.OverlayY - (-1)) < 0.001 && _cfg.OverlayX >= 0 && _cfg.OverlayX <= 3)
        {
            ApplyDockSpot((DockSpot)(int)Math.Round(_cfg.OverlayX));
            return;
        }
        ApplyDockLayout(DockSpot.Top);
        PositionTopCenter();
    }

    private System.Windows.Point GetCursorPosDip()
    {
        GetCursorPos(out var p);
        return new System.Windows.Point(p.X * _dpiX, p.Y * _dpiY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    public void SyncFromConfig(Config cfg)
    {
        _cfg = cfg;
        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        BuildBufferPills();
        UpdateQuickToggles();
        UpdateHudBadge();
        UpdateSaveHotkey();
        ApplyGlassFromConfig();

        if (string.IsNullOrWhiteSpace(_lastStatus))
            SetStatus("● BUFFERING · " + _cfg.Fps + " FPS");
        else
            SetStatus(_lastStatus);
    }

    private void BuildBufferPills()
    {
        BufferPills.Children.Clear();
        var options = new (int seconds, string label)[] { (15, "15s"), (30, "30s"), (60, "60s"), (120, "2m") };
        foreach (var opt in options)
        {
            bool active = _cfg.BufferSeconds == opt.seconds;
            var btn = new System.Windows.Controls.Button
            {
                Content = opt.label,
                Tag = opt.seconds,
                Height = 26,
                MinWidth = 44,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 0, 2, 0),
                FontSize = 12,
                Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(active ? System.Windows.Media.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) : System.Windows.Media.Colors.Transparent),
                Foreground = new SolidColorBrush(active ? System.Windows.Media.Colors.White : System.Windows.Media.Color.FromRgb(0xB8, 0xB8, 0xC0)),
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal
            };
            btn.Template = MakePillTemplate();
            btn.Click += (_, _) =>
            {
                _cfg.BufferSeconds = opt.seconds;
                BuildBufferPills();
                SettingsChanged?.Invoke();
            };
            BufferPills.Children.Add(btn);
        }
    }

    private static ControlTemplate MakePillTemplate()
    {
        var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)), "Bd"));
        template.Triggers.Add(hover);
        return template;
    }

    private void UpdateQuickToggles()
    {
        StyleQuickToggle(AudioToggleBtn, _cfg.Audio);
        StyleQuickToggle(MicToggleBtn, _cfg.Mic);

        if (AudioIconPath != null)
        {
            AudioIconPath.Data = (Geometry)FindResource(_cfg.Audio ? "IcoVolume" : "IcoVolumeOff");
            AudioIconPath.Opacity = _cfg.Audio ? 1.0 : 0.45;
        }

        if (MicIconPath != null)
        {
            MicIconPath.Data = (Geometry)FindResource(_cfg.Mic ? "IcoMic" : "IcoMicOff");
            MicIconPath.Opacity = _cfg.Mic ? 1.0 : 0.45;
        }
    }
    private static void StyleQuickToggle(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x26, 0x19, 0xC3, 0x7D)
            : System.Windows.Media.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        btn.BorderBrush = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x55, 0x19, 0xC3, 0x7D)
            : System.Windows.Media.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    }

    private void UpdateHudBadge()
    {
        // Keep the short status line in sync when not in an error/paused state.
        if (string.IsNullOrWhiteSpace(_lastStatus) || _lastStatus.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || _lastStatus.StartsWith("?") || _lastStatus.StartsWith("?"))
        {
            string res = _cfg.Resolution == "Native" ? "Native" : _cfg.Resolution.Replace("x", "x");
            string enc = "";
            if (!string.IsNullOrWhiteSpace(_lastStatus))
            {
                // Status format includes "... · <fps> FPS · <encoder> · ..."
                var parts = _lastStatus.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3) enc = " · " + parts[2];
            }
            HudStatus.Text = $"Buffer active · {res} · {_cfg.Fps} FPS · {_cfg.BufferSeconds}s{enc}";
            HudStatus.ToolTip = _lastStatus;
        }
    }

    private void UpdateSaveHotkey()
    {
        SaveHotkeyText.Text = _cfg.SaveHotkey.Display;
    }

    public void SetStatus(string s)
    {
        s ??= "";
        _lastStatus = s;
        bool buffering = s.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || s.StartsWith("●") || s.StartsWith("?");
        bool paused = s.Contains("Paused", StringComparison.OrdinalIgnoreCase) || s.Contains("Pausiert", StringComparison.OrdinalIgnoreCase);
        bool stopped = s.Contains("Stopped", StringComparison.OrdinalIgnoreCase);
        bool failed = s.Contains("failed", StringComparison.OrdinalIgnoreCase) || s.Contains("Error", StringComparison.OrdinalIgnoreCase);

        if (buffering)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0x4F, 0x56));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0xA3, 0xAF));
            UpdateHudBadge();
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Collapsed;
        }
        else if (paused)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFD, 0xE6, 0x8A));
            HudStatus.Text = "Recording paused";
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Visible;
        }
        else if (stopped)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0xA3, 0xAF));
            HudStatus.Text = "Stopped";
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Visible;
        }
        else if (failed)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0x4F, 0x56));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFC, 0xA5, 0xA5));
            HudStatus.Text = "Capture error";
            HudStatus.ToolTip = s; // full details on hover, no layout blow-up
            RetryBtn.Visibility = Visibility.Visible;
        }
        else
        {
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0xA3, 0xAF));
            HudStatus.Text = string.IsNullOrWhiteSpace(s) ? "Ready" : (s.Length > 42 ? s[..42] + "..." : s);
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Collapsed;
        }
    }

    public void ApplyGlassFromConfig() => ApplyGlass();

    private void ApplyGlass()
    {
        double gi = Math.Clamp(_cfg.GlassIntensity, 0, 1);
        byte alpha = (byte)Math.Round(255 - (70 * gi)); // 255 -> 185
        CardBorderEl.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 0x14, 0x14, 0x18));
        byte borderA = (byte)Math.Round(0x33 + (0x30 * gi));
        CardBorderEl.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(borderA, 0xFF, 0xFF, 0xFF));
    }

    private bool _hasBeenClosed;
    /// <summary>True once Close() has really run; a closed WPF window can never be shown again.</summary>
    public bool HasBeenClosed => _hasBeenClosed;

    protected override void OnClosed(EventArgs e)
    {
        _hasBeenClosed = true;
        base.OnClosed(e);
    }

    public void ShowOverlay()
    {
        if (_hasBeenClosed) return; // App recreates the overlay instead of showing a closed one
        PositionTopCenterIfNeeded();
        Show();
        Opacity = 1;
        EnableNoActivate();
        // Refresh display on show so HUD doesn't keep stale red/error state.
        if (!string.IsNullOrWhiteSpace(_lastStatus))
            SetStatus(_lastStatus);
        else
            UpdateHudBadge();
        if (_hwnd != IntPtr.Zero)
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public void FadeIn() => ShowOverlay();
    public void FadeOut() => Hide();
    public void ToggleFade() { if (IsVisible) FadeOut(); else ShowOverlay(); }

    private void EnableNoActivate()
    {
        if (_hwnd == IntPtr.Zero) _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLong(_hwnd, GWL_EXSTYLE, (IntPtr)ex);
    }

    private void PositionTopCenterIfNeeded()
    {
        if (Left > 0 && Top > 0) return;
        RestoreDockSpotIfAny();
    }

    private void PositionTopCenter()
    {
        var wa = SystemParameters.WorkArea;
        double w = Width > 0 ? Width : 560;
        Left = wa.Left + Math.Max(24, (wa.Width - w) / 2);
        Top = wa.Top + 24;
    }

    public void CenterHud() { PositionTopCenter(); }

    public void AllowClose() { _allowClose = true; }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        try { _snapTargets?.Close(); } catch { }
        _snapTargets = null;
        base.OnClosing(e);
    }
}

internal sealed class SnapTargetsWindow : Window
{
    private readonly Border _top;
    private readonly Border _bottom;
    private readonly Border _left;
    private readonly Border _right;
    private OverlayWindow.DockSpot? _active;
    // Clean "slot" shapes (Whisperflow-like): no text, subtle gray, blue when active.
    private const double HBoxW = 168;
    private const double HBoxH = 44;
    private const double VBoxW = 44;
    private const double VBoxH = 168;
    private const double Edge = 26;

    public SnapTargetsWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;

        var canvas = new Canvas();
        Content = canvas;

        _top = MakeSlot(HBoxW, HBoxH);
        _bottom = MakeSlot(HBoxW, HBoxH);
        _left = MakeSlot(VBoxW, VBoxH);   // vertical slot (tall)
        _right = MakeSlot(VBoxW, VBoxH);  // vertical slot (tall)
        canvas.Children.Add(_top);
        canvas.Children.Add(_bottom);
        canvas.Children.Add(_left);
        canvas.Children.Add(_right);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(hwnd, -20);
            SetWindowLong(hwnd, -20, (IntPtr)(ex | 0x08000000 | 0x00000080 | 0x00000020)); // NOACTIVATE|TOOLWINDOW|TRANSPARENT
        };
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static Border MakeSlot(double w, double h)
    {
        // One solid pill with a small center dot - fully filled, no hollow outline look.
        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x90, 0x9A)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };

        return new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(Math.Min(w, h) / 2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x2A, 0x2F, 0x38)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x3A, 0x41, 0x50)),
            BorderThickness = new Thickness(1),
            Child = dot,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
            SnapsToDevicePixels = true,
            Opacity = 1.0
        };
    }

    public void ShowFor(Window owner)
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left;
        Top = wa.Top;
        Width = wa.Width;
        Height = wa.Height;

        PositionBox(_top, wa.Width / 2 - HBoxW / 2, Edge);
        PositionBox(_bottom, wa.Width / 2 - HBoxW / 2, wa.Height - HBoxH - Edge);
        PositionBox(_left, Edge, wa.Height / 2 - VBoxH / 2);
        PositionBox(_right, wa.Width - VBoxW - Edge, wa.Height / 2 - VBoxH / 2);

        _active = null;
        SetState(_top, false); SetState(_bottom, false); SetState(_left, false); SetState(_right, false);
        if (!IsVisible) Show();
    }

    private static void PositionBox(Border box, double x, double y)
    {
        Canvas.SetLeft(box, x);
        Canvas.SetTop(box, y);
    }

    public void SetActive(OverlayWindow.DockSpot spot)
    {
        if (_active == spot) return;
        _active = spot;
        SetState(_top, spot == OverlayWindow.DockSpot.Top);
        SetState(_bottom, spot == OverlayWindow.DockSpot.Bottom);
        SetState(_left, spot == OverlayWindow.DockSpot.Left);
        SetState(_right, spot == OverlayWindow.DockSpot.Right);
    }

    private static void SetState(Border box, bool active)
    {
        var dot = box.Child as Border;
        if (active)
        {
            box.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x19, 0xC3, 0x7D));
            box.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x19, 0xC3, 0x7D));
            box.BorderThickness = new Thickness(1);
            box.Opacity = 1.0;
            if (dot != null) dot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x05, 0x20, 0x18));
            if (box.RenderTransform is ScaleTransform st) { st.ScaleX = 1.08; st.ScaleY = 1.08; }
        }
        else
        {
            box.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x2A, 0x2F, 0x38));
            box.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x3A, 0x41, 0x50));
            box.BorderThickness = new Thickness(1);
            box.Opacity = 1.0;
            if (dot != null) dot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x90, 0x9A));
            if (box.RenderTransform is ScaleTransform st) { st.ScaleX = 1.0; st.ScaleY = 1.0; }
        }
    }

    public void HideTargets()
    {
        if (IsVisible) Hide();
    }
}




