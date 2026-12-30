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
    private bool _init;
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
        _init = true;
        Wire();
        LoadFromConfig();
        _init = false;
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
                FocusVisualStyle = null,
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
            AudioIconPath.Data = Geometry.Parse(_cfg.Audio
                ? "M18.82 4.68652C19.8191 5.61821 20.6167 6.74472 21.1636 7.99657C21.7105 9.24842 21.9952 10.5991 21.9999 11.9652C22.0047 13.3313 21.7295 14.6838 21.1914 15.9395C20.6532 17.1951 19.8635 18.3272 18.8709 19.2658M16.092 7.61194C16.6915 8.17095 17.17 8.84686 17.4982 9.59797C17.8263 10.3491 17.9971 11.1595 18 11.9791C18.0028 12.7988 17.8377 13.6103 17.5148 14.3637C17.1919 15.1171 16.7181 15.7963 16.1225 16.3595M7.4803 15.4069L9.15553 17.48C10.0288 18.5607 10.4655 19.1011 10.848 19.1599C11.1792 19.2108 11.5138 19.0925 11.7394 18.8448C12 18.5586 12 17.8638 12 16.4744V7.52572C12 6.13627 12 5.44155 11.7394 5.15536C11.5138 4.90761 11.1792 4.78929 10.848 4.84021C10.4655 4.89904 10.0288 5.43939 9.15553 6.52009L7.4803 8.59319C7.30388 8.81151 7.21567 8.92067 7.10652 8.99922C7.00982 9.06881 6.90147 9.12056 6.78656 9.15204C6.65687 9.18756 6.51652 9.18756 6.23583 9.18756H4.8125C4.0563 9.18756 3.6782 9.18756 3.37264 9.2885C2.77131 9.48716 2.2996 9.95887 2.10094 10.5602C2 10.8658 2 11.2439 2 12.0001C2 12.7563 2 13.1344 2.10094 13.4399C2.2996 14.0413 2.77131 14.513 3.37264 14.7116C3.6782 14.8126 4.0563 14.8126 4.8125 14.8126H6.23583C6.51652 14.8126 6.65687 14.8126 6.78656 14.8481C6.90147 14.8796 7.00982 14.9313 7.10652 15.0009C7.21567 15.0794 7.30388 15.1886 7.4803 15.4069Z"
                : "M16.1716 9.17117L21.8284 14.828M16.1716 14.828L21.8284 9.17117M7.4803 15.4065L9.15553 17.4796C10.0288 18.5603 10.4655 19.1006 10.848 19.1594C11.1792 19.2104 11.5138 19.092 11.7394 18.8443C12 18.5581 12 17.8634 12 16.4739V7.52526C12 6.13581 12 5.44109 11.7394 5.1549C11.5138 4.90715 11.1792 4.78884 10.848 4.83975C10.4655 4.89858 10.0288 5.43893 9.15553 6.51963L7.4803 8.59273C7.30388 8.81105 7.21567 8.92021 7.10652 8.99876C7.00982 9.06835 6.90147 9.1201 6.78656 9.15158C6.65687 9.1871 6.51652 9.1871 6.23583 9.1871H4.8125C4.0563 9.1871 3.6782 9.1871 3.37264 9.28804C2.77131 9.4867 2.2996 9.95841 2.10094 10.5597C2 10.8653 2 11.2434 2 11.9996C2 12.7558 2 13.1339 2.10094 13.4395C2.2996 14.0408 2.77131 14.5125 3.37264 14.7112C3.6782 14.8121 4.0563 14.8121 4.8125 14.8121H6.23583C6.51652 14.8121 6.65687 14.8121 6.78656 14.8476C6.90147 14.8791 7.00982 14.9308 7.10652 15.0004C7.21567 15.079 7.30388 15.1881 7.4803 15.4065Z");
            AudioIconPath.Opacity = _cfg.Audio ? 1.0 : 0.45;
        }
        if (MicIconPath != null)
        {
            MicIconPath.Data = Geometry.Parse(_cfg.Mic
                ? "M14.5 10.5V5.5C14.5 4.11929 13.3807 3 12 3C10.6193 3 9.5 4.11929 9.5 5.5V10.5C9.5 11.8807 10.6193 13 12 13C13.3807 13 14.5 11.8807 14.5 10.5ZM12 1C9.51472 1 7.5 3.01472 7.5 5.5V10.5C7.5 12.9853 9.51472 15 12 15C14.4853 15 16.5 12.9853 16.5 10.5V5.5C16.5 3.01472 14.4853 1 12 1Z M12 17C5.49999 17 5.99999 12 5.99999 12C5.99999 12 6.00001 11 5.00001 11C4.00001 11 3.99999 12 3.99999 12C3.99999 12 3.54013 18.4382 11 18.9657V22C11 22.5523 11.4477 23 12 23C12.5523 23 13 22.5523 13 22V18.9657C20.4599 18.4382 20 12 20 12C20 12 20 11 19 11C18 11 18 12 18 12C18 12 18.5 17 12 17Z"
                : "M14.5 5.5V10.5C14.5 10.7937 14.4494 11.0755 14.3563 11.3373L15.85 12.831C16.2625 12.1511 16.5 11.3533 16.5 10.5V5.5C16.5 3.01472 14.4853 1 12 1C9.83144 1 8.02115 2.53393 7.59497 4.57595L9.5 6.48099V5.5C9.5 4.11929 10.6193 3 12 3C13.3807 3 14.5 4.11929 14.5 5.5Z M12.0543 14.9997L7.5 10.4454V10.5C7.5 12.9853 9.51472 15 12 15C12.0181 15 12.0362 14.9999 12.0543 14.9997Z M13.8888 16.8342L15.5381 18.4835C14.8149 18.7268 13.9751 18.8968 13 18.9657V22C13 22.5523 12.5523 23 12 23C11.4477 23 11 22.5523 11 22V18.9657C3.54013 18.4382 3.99999 12 3.99999 12C3.99999 12 4.00001 11 5.00001 11C6.00001 11 5.99999 12 5.99999 12C5.99999 12 5.49999 17 12 17C12.7098 17 13.3361 16.9404 13.8888 16.8342Z M18.9402 15.9212L17.4661 14.4471C18.1215 13.215 18 12 18 12C18 12 18 11 19 11C20 11 20 12 20 12C20 12 20.1459 14.0427 18.9402 15.9212Z M2.00789 3.42206C1.61737 3.03154 1.61737 2.39838 2.00789 2.00785C2.39841 1.61733 3.03158 1.61733 3.4221 2.00785L22.0004 20.5862C22.391 20.9767 22.391 21.6099 22.0004 22.0004C21.6099 22.3909 20.9767 22.3909 20.5862 22.0004L2.00789 3.42206Z");
            MicIconPath.Opacity = _cfg.Mic ? 1.0 : 0.45;
        }
    }

    private static void StyleQuickToggle(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x26, 0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        btn.BorderBrush = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x55, 0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    }

    private void UpdateHudBadge()
    {
        // Keep the short status line in sync when not in an error/paused state.
        if (string.IsNullOrWhiteSpace(_lastStatus) || _lastStatus.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || _lastStatus.StartsWith("●") || _lastStatus.StartsWith("?"))
        {
            string res = _cfg.Resolution == "Native" ? "Native" : _cfg.Resolution.Replace("x", "×");
            HudStatus.Text = $"Buffer aktiv · {res} · {_cfg.Fps} FPS · {_cfg.BufferSeconds}s";
            HudStatus.ToolTip = _lastStatus;
        }
    }

    private void UpdateSaveHotkey()
    {
        SaveHotkeyText.Text = _cfg.SaveHotkey.Display;
        HudSaveBtn.ToolTip = $"Clip speichern ({_cfg.SaveHotkey.Display})";
    }

    public void SetStatus(string s)
    {
        _lastStatus = s ?? "";
        bool buffering = s.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || s.StartsWith("●") || s.StartsWith("?");
        bool paused = s.Contains("Paused", StringComparison.OrdinalIgnoreCase) || s.Contains("Pausiert", StringComparison.OrdinalIgnoreCase);
        bool stopped = s.Contains("Stopped", StringComparison.OrdinalIgnoreCase);
        bool failed = s.Contains("failed", StringComparison.OrdinalIgnoreCase) || s.Contains("Error", StringComparison.OrdinalIgnoreCase);

        if (buffering)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0xA3, 0xAF));
            UpdateHudBadge();
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Collapsed;
        }
        else if (paused)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFD, 0xE6, 0x8A));
            HudStatus.Text = "Aufnahme pausiert";
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Visible;
        }
        else if (stopped)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0xA3, 0xAF));
            HudStatus.Text = "Gestoppt";
            HudStatus.ToolTip = s;
            RetryBtn.Visibility = Visibility.Visible;
        }
        else if (failed)
        {
            StatusDot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFC, 0xA5, 0xA5));
            HudStatus.Text = "Aufnahmefehler";
            HudStatus.ToolTip = s; // full details on hover, no layout blow-up
            RetryBtn.Visibility = Visibility.Visible;
        }
        else
        {
            HudStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0xA3, 0xAF));
            HudStatus.Text = string.IsNullOrWhiteSpace(s) ? "Bereit" : (s.Length > 42 ? s[..42] + "..." : s);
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

    public void ShowOverlay()
    {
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
        // inner pill gives a clean "slot" feel (like placement targets)
        var inner = new Border
        {
            CornerRadius = new CornerRadius(Math.Min(w, h) / 2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = System.Windows.VerticalAlignment.Stretch
        };

        return new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(Math.Min(w, h) / 2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = inner,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
            SnapsToDevicePixels = true,
            Opacity = 0.92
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
        var inner = box.Child as Border;
        if (active)
        {
            box.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2A, 0x59, 0xA7, 0xF7));
            box.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD8, 0x8C, 0xC2, 0xFF));
            box.BorderThickness = new Thickness(1.5);
            box.Opacity = 1.0;
            if (inner != null) inner.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x38, 0x8C, 0xC2, 0xFF));
            if (box.RenderTransform is ScaleTransform st) { st.ScaleX = 1.12; st.ScaleY = 1.12; }
        }
        else
        {
            box.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
            box.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            box.BorderThickness = new Thickness(1);
            box.Opacity = 0.92;
            if (inner != null) inner.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            if (box.RenderTransform is ScaleTransform st) { st.ScaleX = 1.0; st.ScaleY = 1.0; }
        }
    }

    public void HideTargets()
    {
        if (IsVisible) Hide();
    }
}




