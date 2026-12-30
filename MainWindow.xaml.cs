using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenReplay;

public partial class MainWindow : Window
{
    private readonly Config _cfg;
    private ToastWindow? _toast;
    private bool _loadingSettings;
    private readonly List<ClipEntry> _allClips = new();
    private string _selectedGameFilter = "Alle";
    private string _clipSearchText = "";

    private sealed class ClipEntry
    {
        public FileInfo File { get; init; } = null!;
        public string Game { get; init; } = "Desktop";
    }

    public MainWindow(Config cfg)
    {
        _cfg = cfg;
        InitializeComponent();
        LoadWindowIcon();
        TitleIcon.Source = LoadIconPng() ?? LoadIconImage();

        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxBtn.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseBtn.Click += (_, _) => Close();
        CloseBtn.MouseEnter += (_, _) => CloseBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC4, 0x2B, 0x1C));
        CloseBtn.MouseLeave += (_, _) => CloseBtn.Background = System.Windows.Media.Brushes.Transparent;
        foreach (var b in new[] { MinBtn, MaxBtn })
        {
            b.MouseEnter += (_, _) => b.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            b.MouseLeave += (_, _) => b.Background = System.Windows.Media.Brushes.Transparent;
        }
        StateChanged += (_, _) =>
        {
            if (MaxIcon != null)
                MaxIcon.Data = Geometry.Parse(WindowState == WindowState.Maximized
                    ? "M5 7H15V17H5V7Z M8 7V5H19V15H16" // restore-ish
                    : "M4 8V16C4 17.1046 4.89543 18 6 18H18C19.1046 18 20 17.1046 20 16V8C20 6.89543 19.1046 6 18 6H6C4.89543 6 4 6.89543 4 8Z");
        };

        NavClipsBtn.Click += (_, _) => ShowTab("Clips");
        NavSettingsBtn.Click += (_, _) => ShowTab("Settings");

        OpenOverlayBtn.Click += (_, _) => OverlayRequested?.Invoke();
        if (OpenOverlayBtn2 != null) OpenOverlayBtn2.Click += (_, _) => OverlayRequested?.Invoke();
        RetryCaptureBtn.Click += (_, _) => RetryCaptureRequested?.Invoke();
        OpenFolderBtn.Click += (_, _) => OpenFolder(_cfg.OutputFolder);
        SaveClipNowBtn.Click += (_, _) => SaveRequested?.Invoke();

        if (ClipSearchBox != null)
        {
            ClipSearchBox.TextChanged += (_, _) =>
            {
                _clipSearchText = ClipSearchBox.Text ?? "";
                if (ClipSearchPlaceholder != null)
                    ClipSearchPlaceholder.Visibility = string.IsNullOrEmpty(_clipSearchText) ? Visibility.Visible : Visibility.Collapsed;
                ApplyClipFilter();
            };
        }

        if (SidebarStatusDetailText != null)
        {
            SidebarStatusDetailText.MouseLeftButtonDown += (_, _) =>
            {
                try
                {
                    string log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "capture.log");
                    Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                    if (!File.Exists(log)) File.WriteAllText(log, "");
                    Process.Start(new ProcessStartInfo("notepad.exe", log) { UseShellExecute = true });
                }
                catch { }
            };
        }

        GlassSlider.Value = Math.Clamp(_cfg.GlassIntensity, 0, 1);
        UpdateGlassLabel();
        GlassSlider.ValueChanged += (_, _) =>
        {
            _cfg.GlassIntensity = Math.Clamp(GlassSlider.Value, 0, 1);
            UpdateGlassLabel();
            ApplyGlassIntensity();
            GlassChanged?.Invoke();
            _cfg.Save();
        };
        GlassOffBtn.Click += (_, _) => GlassSlider.Value = 0;
        GlassMaxBtn.Click += (_, _) => GlassSlider.Value = 1;

        WireSettingsControls();
        SyncFromConfig();
        RefreshClips();
        ApplyGlassIntensity();
        ShowTab("Clips");
    }

    public Config Config => _cfg;

    public event Action? SettingsChanged;
    public event Action? HotkeyChanged;
    public event Action? CenterHudRequested;
    public event Action? SaveRequested;
    public event Action? OverlayRequested;
    public event Action? GlassChanged;
    public event Action? RetryCaptureRequested;
    public bool ForceClose { get; set; }

    public void SetToast(ToastWindow toast) => _toast = toast;

    private void SaveClipNowBtn_ClickProxy(object sender, RoutedEventArgs e) => SaveRequested?.Invoke();

    public void ShowSettingsTab()
    {
        Show();
        WindowState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
        ShowTab("Settings");
        Activate();
    }

    private void ShowTab(string tab)
    {
        bool clips = tab == "Clips";
        ClipsTab.Visibility = clips ? Visibility.Visible : Visibility.Collapsed;
        SettingsTab.Visibility = clips ? Visibility.Collapsed : Visibility.Visible;
        NavClipsBtn.Tag = clips ? "Active" : null;
        NavSettingsBtn.Tag = clips ? null : "Active";
        PageTitleText.Text = "";
        if (!clips) LoadSettingsToUi();
    }

    public void SetStatus(string s)
    {
        if (StatusBufferDetailText == null) return;
        bool buffering = s.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || s.StartsWith("●") || s.StartsWith("?");
        bool paused = s.Contains("Paused", StringComparison.OrdinalIgnoreCase) || s.Contains("Pausiert", StringComparison.OrdinalIgnoreCase);
        bool failed = s.Contains("failed", StringComparison.OrdinalIgnoreCase) || s.Contains("Error", StringComparison.OrdinalIgnoreCase);

        if (buffering)
        {
            StatusBufferDetailText.Text = $"Buffering · {_cfg.Fps} FPS";
            SidebarStatusText.Text = "Buffer aktiv";
            SidebarStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
            if (SidebarStatusDetailText != null) { SidebarStatusDetailText.Text = "Aufnahme läuft im Hintergrund."; SidebarStatusDetailText.ToolTip = s; }
            if (RetryCaptureBtn != null) RetryCaptureBtn.Visibility = Visibility.Collapsed;
        }
        else if (paused)
        {
            StatusBufferDetailText.Text = "Pausiert";
            SidebarStatusText.Text = "Pausiert";
            SidebarStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
            if (SidebarStatusDetailText != null) { SidebarStatusDetailText.Text = "Buffer ist pausiert."; SidebarStatusDetailText.ToolTip = s; SidebarStatusDetailText.Cursor = System.Windows.Input.Cursors.Arrow; SidebarStatusDetailText.TextDecorations = null; }
            if (RetryCaptureBtn != null) { RetryCaptureBtn.Content = "Buffer starten"; RetryCaptureBtn.Visibility = Visibility.Visible; }
        }
                else if (failed)
        {
            StatusBufferDetailText.Text = "Fehler beim Aufnehmen";
            SidebarStatusText.Text = "Fehler";
            SidebarStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
            if (SidebarStatusDetailText != null)
            {
                SidebarStatusDetailText.Text = BuildFriendlyError(s);
                SidebarStatusDetailText.ToolTip = (s ?? "") + "\n\nKlick: capture.log öffnen";
                SidebarStatusDetailText.Cursor = System.Windows.Input.Cursors.Hand;
                SidebarStatusDetailText.TextDecorations = System.Windows.TextDecorations.Underline;
            }
            if (RetryCaptureBtn != null) { RetryCaptureBtn.Content = "Aufnahme erneut starten"; RetryCaptureBtn.Visibility = Visibility.Visible; }
        }
        else
        {
            StatusBufferDetailText.Text = s.Length > 60 ? s[..60] + "..." : s;
            SidebarStatusText.Text = "Status";
            SidebarStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
            if (SidebarStatusDetailText != null) { SidebarStatusDetailText.Text = s; SidebarStatusDetailText.ToolTip = s; }
            if (RetryCaptureBtn != null) RetryCaptureBtn.Visibility = Visibility.Collapsed;
        }
    }

        private static string BuildFriendlyError(string status)
    {
        if (string.IsNullOrWhiteSpace(status)) return "Aufnahme konnte nicht gestartet werden. (Klick: capture.log öffnen)";
        string s = status.Trim();
        // keep the concrete reason visible (user asked for exact cause)
        if (s.StartsWith("Capture failed", StringComparison.OrdinalIgnoreCase))
            s = s.Replace("Capture failed:", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (s.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
            s = s.Replace("Error:", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (s.Length > 180) s = s[..180] + "...";
        return s + "  (Klick: Log öffnen)";
    }

    public void SyncFromConfig()
    {
        if (HotkeyStatusText != null)
            HotkeyStatusText.Text = $"Speichern: {_cfg.SaveHotkey.Display} | Overlay: {_cfg.OverlayHotkey.Display}";
        if (HintCenterText != null)
            HintCenterText.Text = $"Noch keine Clips gespeichert – drücke {_cfg.SaveHotkey.Display} im Spiel, um den letzten Moment zu speichern.";

        if (StatusMonitorText != null)
        {
            bool window = _cfg.CaptureMode == CaptureMode.Window && !string.IsNullOrWhiteSpace(_cfg.CaptureWindowTitle);
            StatusMonitorText.Text = window ? "Fenster" : "Desktop";
            StatusCaptureDetailText.Text = window
                ? _cfg.CaptureWindowTitle
                : (_cfg.CaptureMonitor > 0 ? $"Monitor {_cfg.CaptureMonitor}" : "Monitor 0 (primär)");
        }

        if (StatusQualityText != null)
        {
            string res = _cfg.Resolution == "Native" ? "Native" : _cfg.Resolution.Replace("x", "×");
            StatusQualityText.Text = $"{res} · {_cfg.Fps} FPS";
            StatusBitrateText.Text = $"{_cfg.BitrateMbps} Mbps";
        }

        if (StatusBufferText != null)
            StatusBufferText.Text = $"{_cfg.BufferSeconds}s";

        if (StatusHotkeysText != null)
        {
            StatusHotkeysText.Text = _cfg.SaveHotkey.Display;
            StatusHotkeysDetailText.Text = $"Overlay: {_cfg.OverlayHotkey.Display}";
        }

        if (!_loadingSettings && SettingsTab.Visibility == Visibility.Visible)
            LoadSettingsToUi();

        ApplyGlassIntensity();
    }

    public void SetHotkeyStatus(string status)
    {
        if (HotkeyStatusText != null) HotkeyStatusText.Text = status;
    }

        public void RefreshClips()
    {
        if (ClipListPanel == null || EmptyStatePanel == null) return;

        _allClips.Clear();
        try
        {
            if (Directory.Exists(_cfg.OutputFolder))
            {
                var clips = Directory.EnumerateFiles(_cfg.OutputFolder, "*.mp4")
                    .Where(p => !p.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase)
                             && !Path.GetFileName(p).Contains(".tmp", StringComparison.OrdinalIgnoreCase))
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(60)
                    .ToList();

                foreach (var clip in clips)
                    _allClips.Add(new ClipEntry { File = clip, Game = GameDetector.ResolveGameForClip(clip.FullName) });
            }
        }
        catch { }

        BuildGameFilterPills();
        ApplyClipFilter();
    }

    private void BuildGameFilterPills()
    {
        if (GameFilterPanel == null) return;
        GameFilterPanel.Children.Clear();

        var groups = _allClips
            .GroupBy(c => string.IsNullOrWhiteSpace(c.Game) ? "Desktop" : c.Game)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .ToList();

        var pills = new List<(string label, string value, int count)>
        {
            ("Alle", "Alle", _allClips.Count)
        };
        foreach (var g in groups)
            pills.Add((g.Key, g.Key, g.Count()));

        // Ensure selected filter still exists
        if (_selectedGameFilter != "Alle" && !pills.Any(p => string.Equals(p.value, _selectedGameFilter, StringComparison.OrdinalIgnoreCase)))
            _selectedGameFilter = "Alle";

        foreach (var p in pills)
        {
            var btn = new System.Windows.Controls.Button
            {
                Content = $"{p.label} ({p.count})",
                Tag = p.value,
                Height = 30,
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
                Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = new Thickness(1),
                Style = null
            };
            StyleFilterPill(btn, string.Equals(_selectedGameFilter, p.value, StringComparison.OrdinalIgnoreCase));
            btn.Click += (_, _) =>
            {
                _selectedGameFilter = p.value;
                BuildGameFilterPills();
                ApplyClipFilter();
            };
            GameFilterPanel.Children.Add(btn);
        }
    }

    private static void StyleFilterPill(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x33, 0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        btn.BorderBrush = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x88, 0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        btn.Foreground = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromRgb(0xEC, 0xFD, 0xF7)
            : System.Windows.Media.Color.FromRgb(0xD4, 0xD4, 0xD8));

        var template = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
        var border = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        border.Name = "Bd";
        border.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(System.Windows.Controls.Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(System.Windows.Controls.Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(999));
        var presenter = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        presenter.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        presenter.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        presenter.SetValue(System.Windows.Controls.ContentPresenter.MarginProperty, new Thickness(0));
        border.AppendChild(presenter);
        template.VisualTree = border;
        var hover = new System.Windows.Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty,
            new SolidColorBrush(active ? System.Windows.Media.Color.FromArgb(0x44, 0x10, 0xB9, 0x81) : System.Windows.Media.Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), "Bd"));
        template.Triggers.Add(hover);
        btn.Template = template;
    }

    private void ApplyClipFilter()
    {
        if (ClipListPanel == null || EmptyStatePanel == null) return;
        ClipListPanel.Children.Clear();

        string q = (_clipSearchText ?? "").Trim();
        IEnumerable<ClipEntry> filtered = _allClips;
        if (!string.Equals(_selectedGameFilter, "Alle", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(c => string.Equals(c.Game, _selectedGameFilter, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(q))
        {
            filtered = filtered.Where(c =>
                c.File.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Game.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.File.LastWriteTime.ToString("dd.MM.yyyy HH:mm").Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        ClipsCountText.Text = list.Count.ToString();

        if (list.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            ClipListPanel.Visibility = Visibility.Collapsed;
            if (HintCenterText != null)
            {
                HintCenterText.Text = _allClips.Count == 0
                    ? "Drücke deinen Save-Hotkey im Spiel, um den letzten Moment zu speichern."
                    : "Keine Clips passen zu diesem Filter.";
            }
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ClipListPanel.Visibility = Visibility.Visible;

        foreach (var clip in list)
            ClipListPanel.Children.Add(CreateClipCard(clip.File, clip.Game));
    }

    private UIElement CreateClipCard(FileInfo clip, string gameName)
    {
        var card = new System.Windows.Controls.Border
        {
            Width = 320,
            Margin = new Thickness(0, 0, 16, 16),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x24)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true
        };

        var root = new System.Windows.Controls.StackPanel();

        var preview = new System.Windows.Controls.Grid
        {
            Height = 180,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0x10, 0x12))
        };

        var posterImage = new System.Windows.Controls.Image { Stretch = Stretch.UniformToFill, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(posterImage, BitmapScalingMode.HighQuality);

        var spriteImage = new System.Windows.Controls.Image { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(spriteImage, BitmapScalingMode.HighQuality);

        preview.Children.Add(posterImage);
        preview.Children.Add(spriteImage);

        var progressTrack = new System.Windows.Controls.Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), Visibility = Visibility.Collapsed };
        var progressFill = new System.Windows.Controls.Border { Height = 2, HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Width = 0, Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81)) };
        var progressHost = new System.Windows.Controls.Grid { VerticalAlignment = VerticalAlignment.Bottom, Height = 2, Visibility = Visibility.Collapsed };
        progressHost.Children.Add(progressTrack);
        progressHost.Children.Add(progressFill);
        preview.Children.Add(progressHost);

        var durationBadge = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x00, 0x00, 0x00)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8),
            Child = new System.Windows.Controls.TextBlock { Text = "--:--", Foreground = System.Windows.Media.Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold }
        };
        preview.Children.Add(durationBadge);

        var gameBadge = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x00, 0x00, 0x00)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            IsHitTestVisible = false,
            Child = new System.Windows.Controls.TextBlock
            {
                Text = string.IsNullOrWhiteSpace(gameName) ? "Desktop" : gameName,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF5)),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            }
        };
        preview.Children.Add(gameBadge);

        root.Children.Add(preview);

        var meta = new System.Windows.Controls.Grid { Margin = new Thickness(12, 10, 12, 12) };
        meta.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
        meta.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
        meta.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });

        var title = new System.Windows.Controls.TextBlock { Text = FriendlyClipName(clip), Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF5)), FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        meta.Children.Add(title);

        var subtitle = new System.Windows.Controls.TextBlock { Text = $"{FormatSize(clip.Length)} · {clip.LastWriteTime:dd.MM.yyyy HH:mm}", Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA)), FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
        System.Windows.Controls.Grid.SetRow(subtitle, 1);
        meta.Children.Add(subtitle);

        var actions = new System.Windows.Controls.Grid { Margin = new Thickness(0, 10, 0, 0) };
        actions.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
        System.Windows.Controls.Grid.SetRow(actions, 2);

        var editBtn = MakeSmallActionButton("Bearbeiten");
        editBtn.Margin = new Thickness(0, 0, 6, 0);
        editBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        editBtn.Click += (_, _) => OpenClipEditor(clip.FullName);

        var discordBtn = MakeSmallActionButton("Discord");
        discordBtn.Margin = new Thickness(0, 0, 6, 0);
        discordBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        discordBtn.Click += async (_, _) => await QuickDiscordExportAsync(clip.FullName, 10);

        var folderBtn = MakeSmallActionButton("Ordner");
        folderBtn.MinWidth = 72;
        folderBtn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{clip.FullName}\"") { UseShellExecute = true }); } catch { } };

        System.Windows.Controls.Grid.SetColumn(editBtn, 0);
        System.Windows.Controls.Grid.SetColumn(discordBtn, 1);
        System.Windows.Controls.Grid.SetColumn(folderBtn, 2);
        actions.Children.Add(editBtn);
        actions.Children.Add(discordBtn);
        actions.Children.Add(folderBtn);
        meta.Children.Add(actions);

        root.Children.Add(meta);
        card.Child = root;

        BitmapSource? spriteSource = null;
        int frameCount = 10;

        preview.MouseMove += (s, e) =>
        {
            if (spriteSource == null) return;
            double x = e.GetPosition(preview).X;
            double ratio = Math.Clamp(x / Math.Max(1, preview.ActualWidth), 0, 0.999);
            int index = Math.Clamp((int)(ratio * frameCount), 0, frameCount - 1);
            try
            {
                int frameW = Math.Max(1, spriteSource.PixelWidth / frameCount);
                int px = Math.Clamp(index * frameW, 0, Math.Max(0, spriteSource.PixelWidth - frameW));
                int useW = (index == frameCount - 1) ? (spriteSource.PixelWidth - px) : frameW;
                var crop = new CroppedBitmap(spriteSource, new Int32Rect(px, 0, Math.Max(1, useW), spriteSource.PixelHeight));
                crop.Freeze();
                spriteImage.Source = crop;
                spriteImage.Visibility = Visibility.Visible;
                posterImage.Opacity = 0;
            }
            catch { }

            progressHost.Visibility = Visibility.Visible;
            progressTrack.Visibility = Visibility.Visible;
            progressFill.Width = Math.Max(0, preview.ActualWidth * ratio);
        };

        preview.MouseLeave += (_, _) =>
        {
            spriteImage.Visibility = Visibility.Collapsed;
            posterImage.Opacity = 1;
            progressHost.Visibility = Visibility.Collapsed;
            progressFill.Width = 0;
        };

        preview.Cursor = System.Windows.Input.Cursors.Hand;
        preview.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
                OpenClipEditor(clip.FullName);
        };

        _ = LoadThumbsAsync(clip.FullName, posterImage, durationBadge, info =>
        {
            if (!string.IsNullOrEmpty(info.SpritePath) && File.Exists(info.SpritePath))
            {
                try
                {
                    var sb = new BitmapImage();
                    sb.BeginInit();
                    sb.UriSource = new Uri(info.SpritePath, UriKind.Absolute);
                    sb.CacheOption = BitmapCacheOption.OnLoad;
                    sb.EndInit();
                    sb.Freeze();
                    spriteSource = sb;
                }
                catch { }
            }
        });

        return card;
    }

    private static System.Windows.Controls.Button MakeSmallActionButton(string text)
    {
        var btn = new System.Windows.Controls.Button
        {
            Content = text,
            Height = 30,
            Padding = new Thickness(8, 0, 8, 0),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF5)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 12,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        btn.Resources[typeof(System.Windows.Controls.Border)] = new Style(typeof(System.Windows.Controls.Border))
        {
            Setters = { new Setter(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(6)) }
        };
        return btn;
    }

    private async Task LoadThumbsAsync(string videoPath, System.Windows.Controls.Image posterImage, System.Windows.Controls.Border durationBadge, Action<ClipThumbInfo> onReady)
    {
        try
        {
            var info = await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(videoPath));
            await Dispatcher.InvokeAsync(() =>
            {
                if (File.Exists(info.PosterPath))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(info.PosterPath, UriKind.Absolute);
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();
                    posterImage.Source = bmp;
                }

                if (durationBadge.Child is System.Windows.Controls.TextBlock tb && info.DurationSeconds > 0.5)
                    tb.Text = FormatDuration(info.DurationSeconds);

                onReady(info);
            });
        }
        catch { }
    }

    private static string FriendlyClipName(FileInfo clip)
    {
        string name = Path.GetFileNameWithoutExtension(clip.Name);
        var m = System.Text.RegularExpressions.Regex.Match(name, @"OpenReplay_(\d{4})-(\d{2})-(\d{2})_(\d{2})-(\d{2})-(\d{2})");
        if (m.Success)
            return $"{m.Groups[3].Value}.{m.Groups[2].Value}.{m.Groups[1].Value} · {m.Groups[4].Value}:{m.Groups[5].Value}";
        return name;
    }

    private static string FormatSize(long bytes)
    {
        double mb = bytes / 1024.0 / 1024.0;
        if (mb >= 1024) return $"{mb / 1024:0.#} GB";
        return $"{mb:0.#} MB";
    }

    private static string FormatDuration(double seconds)
    {
        if (seconds <= 0) return "--:--";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";
    }

    private void UpdateGlassLabel()
    {
        if (GlassValueText == null) return;
        double v = Math.Clamp(_cfg.GlassIntensity, 0, 1);
        GlassValueText.Text = v <= 0.001 ? "Aus" : $"{Math.Round(v * 100):0} %";
    }

    public void ApplyGlassIntensity()
    {
        // MainWindow is intentionally solid/native; Liquid Glass applies to Overlay/Toast.
        // Keep method for API compatibility with App/MainWindow event wiring.
        if (RootBorder == null) return;
        RootBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x18, 0x18, 0x1B));
        RootBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
    }

    private void OpenClipEditor(string path)
    {
        try
        {
            var editor = new ClipEditorWindow(path, _cfg.OutputFolder, _toast, _cfg);
            editor.Owner = this;
            editor.ClipSaved += _ => Dispatcher.Invoke(RefreshClips);
            editor.Show();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "OpenReplay", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task QuickDiscordExportAsync(string path, int targetMb)
    {
        try
        {
            var duration = await ThumbnailService.ProbeDurationAsync(path);
            if (duration <= 0.1) duration = 30;
            string dir = _cfg.OutputFolder;
            Directory.CreateDirectory(dir);
            string baseName = Path.GetFileNameWithoutExtension(path);
            string outName = $"{baseName}_discord_{targetMb}mb_{DateTime.Now:HHmmss}.mp4";
            string outPath = Path.Combine(dir, outName);

            _toast?.ShowToast("Export läuft...", $"Erstelle Discord-Clip (< {targetMb} MB)", _cfg, force: true, success: true);

            var result = await Task.Run(() => ClipExportService.ExportForDiscordAsync(path, 0, duration, targetMb, outPath));
            if (result == null)
            {
                _toast?.ShowToast("Export fehlgeschlagen", "FFmpeg konnte den Clip nicht exportieren.", _cfg, force: true, success: false);
                return;
            }

            try
            {
                var files = new System.Collections.Specialized.StringCollection();
                files.Add(result);
                System.Windows.Clipboard.SetFileDropList(files);
            }
            catch { }

            await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(result));
            RefreshClips();

            var parts = new List<ToastPart>
            {
                new($"Datei kopiert – einfach "),
                new("Ctrl", true), new("+"), new("V", true),
                new(" in Discord drücken")
            };
            _toast?.ShowToast($"Bereit für Discord (< {targetMb} MB)", parts, _cfg, force: true, success: true);
        }
        catch (Exception ex)
        {
            _toast?.ShowToast("Export fehlgeschlagen", ex.Message, _cfg, force: true, success: false);
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch { }
    }

    private void WireSettingsControls()
    {
        // Simple option lists (same defaults as overlay)
        CfgCaptureModeCombo.ItemsSource = new[] { "Desktop / Monitor", "Window" };
        CfgResolutionCombo.ItemsSource = new[] { "Native", "3840x2160", "2560x1440", "1920x1080", "1280x720" };
        CfgFpsCombo.ItemsSource = new[] { "30", "60", "120" };
        CfgBitrateCombo.ItemsSource = new[] { "10", "20", "30", "50", "80" };
        CfgBufferCombo.ItemsSource = new[] { "15", "30", "60", "120", "300" };
        CfgTrackModeCombo.ItemsSource = new[] { "Mixed (1 Spur)", "Separate Tracks (2 Spuren)" };
        CfgThemeCombo.ItemsSource = new[] { "AppleDarkGlass", "Dark", "TeenageEngineering" };
        CfgToastPosCombo.ItemsSource = new[] { "TopRight", "TopLeft", "BottomRight", "BottomLeft" };

        CfgApplyBtn.Click += (_, _) => ApplySettingsFromUi(restartRecorder: true);
        CfgBrowseFolderBtn.Click += (_, _) => BrowseOutputFolder();
        if (OpenOverlayBtn2 != null) OpenOverlayBtn2.Click += (_, _) => OverlayRequested?.Invoke();
    }

    private void LoadSettingsToUi()
    {
        _loadingSettings = true;
        try
        {
            CfgCaptureModeCombo.SelectedIndex = _cfg.CaptureMode == CaptureMode.Window ? 1 : 0;
            CfgResolutionCombo.Text = _cfg.Resolution;
            CfgFpsCombo.Text = _cfg.Fps.ToString();
            CfgBitrateCombo.Text = _cfg.BitrateMbps.ToString();
            CfgBufferCombo.Text = _cfg.BufferSeconds.ToString();
            CfgTrackModeCombo.SelectedIndex = _cfg.AudioTrackMode == AudioTrackMode.SeparateTracks ? 1 : 0;
            CfgThemeCombo.Text = _cfg.Theme;
            CfgToastPosCombo.Text = _cfg.ToastPosition;
            CfgSaveHotkeyBox.Text = _cfg.SaveHotkey.Display;
            CfgOverlayHotkeyBox.Text = _cfg.OverlayHotkey.Display;
            CfgOutputFolderBox.Text = _cfg.OutputFolder;
            CfgAudioEnabledCheck.IsChecked = _cfg.Audio;
            CfgMicEnabledCheck.IsChecked = _cfg.Mic;

            var monitors = new List<string>();
            try { int count = System.Windows.Forms.Screen.AllScreens.Length; for (int i = 0; i < count; i++) monitors.Add(i == 0 ? "Monitor 0 (primary)" : $"Monitor {i}"); }
            catch { monitors.Add("Monitor 0 (primary)"); }
            CfgMonitorCombo.ItemsSource = monitors;
            CfgMonitorCombo.SelectedIndex = Math.Clamp(_cfg.CaptureMonitor, 0, Math.Max(0, monitors.Count - 1));

            var windows = Recorder.ListWindows();
            CfgWindowCombo.ItemsSource = windows.Select(w => w.Title).ToList();
            CfgWindowCombo.Text = _cfg.CaptureWindowTitle ?? "";

            var audio = Recorder.ListRenderDevices();
            CfgSystemAudioCombo.ItemsSource = audio;
            CfgSystemAudioCombo.DisplayMemberPath = "Name";
            CfgSystemAudioCombo.SelectedItem = audio.FirstOrDefault(d => d.Id == _cfg.AudioDeviceId) ?? audio.FirstOrDefault();

            var mics = Recorder.ListMicDevices();
            CfgMicCombo.ItemsSource = mics;
            CfgMicCombo.DisplayMemberPath = "Name";
            CfgMicCombo.SelectedItem = mics.FirstOrDefault(d => d.Id == _cfg.MicDevice.ToString()) ?? mics.FirstOrDefault();

            GlassSlider.Value = Math.Clamp(_cfg.GlassIntensity, 0, 1);
            UpdateGlassLabel();
            CfgToastEnabledCheck.IsChecked = _cfg.ToastEnabled;
        }
        finally { _loadingSettings = false; }
    }

    private void ApplySettingsFromUi(bool restartRecorder)
    {
        if (_loadingSettings) return;

        _cfg.CaptureMode = CfgCaptureModeCombo.SelectedIndex == 1 ? CaptureMode.Window : CaptureMode.Desktop;
        if (CfgMonitorCombo.SelectedIndex >= 0) _cfg.CaptureMonitor = CfgMonitorCombo.SelectedIndex;
        _cfg.CaptureWindowTitle = CfgWindowCombo.Text?.Trim() ?? "";
        _cfg.Resolution = string.IsNullOrWhiteSpace(CfgResolutionCombo.Text) ? _cfg.Resolution : CfgResolutionCombo.Text.Trim();
        if (int.TryParse(CfgFpsCombo.Text, out int fps)) _cfg.Fps = fps;
        if (int.TryParse(CfgBitrateCombo.Text, out int br)) _cfg.BitrateMbps = br;
        if (int.TryParse(CfgBufferCombo.Text, out int buf)) _cfg.BufferSeconds = buf;

        if (CfgSystemAudioCombo.SelectedItem is Recorder.AudioDeviceInfo ad) _cfg.AudioDeviceId = ad.Id;
        if (CfgMicCombo.SelectedItem is Recorder.AudioDeviceInfo md && int.TryParse(md.Id, out int micIdx)) _cfg.MicDevice = micIdx;
        _cfg.AudioTrackMode = CfgTrackModeCombo.SelectedIndex == 1 ? AudioTrackMode.SeparateTracks : AudioTrackMode.Mixed;
        _cfg.Audio = CfgAudioEnabledCheck.IsChecked == true;
        _cfg.Mic = CfgMicEnabledCheck.IsChecked == true;

        var saveHk = Hotkey.Parse(CfgSaveHotkeyBox.Text);
        var ovHk = Hotkey.Parse(CfgOverlayHotkeyBox.Text);
        if (saveHk.Vk != 0) _cfg.SaveHotkey = saveHk;
        if (ovHk.Vk != 0) _cfg.OverlayHotkey = ovHk;
        if (!string.IsNullOrWhiteSpace(CfgOutputFolderBox.Text)) _cfg.OutputFolder = CfgOutputFolderBox.Text.Trim();
        _cfg.Theme = string.IsNullOrWhiteSpace(CfgThemeCombo.Text) ? _cfg.Theme : CfgThemeCombo.Text.Trim();
        _cfg.ToastPosition = string.IsNullOrWhiteSpace(CfgToastPosCombo.Text) ? _cfg.ToastPosition : CfgToastPosCombo.Text.Trim();
        _cfg.ToastEnabled = CfgToastEnabledCheck.IsChecked == true;
        _cfg.GlassIntensity = Math.Clamp(GlassSlider.Value, 0, 1);

        _cfg.Save();
        SyncFromConfig();
        GlassChanged?.Invoke();
        if (restartRecorder) SettingsChanged?.Invoke(); else HotkeyChanged?.Invoke();
        _toast?.ShowToast("Einstellungen gespeichert", "Änderungen wurden übernommen.", _cfg, force: true, success: true);
    }

    private void BrowseOutputFolder()
    {
        try
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog();
            dlg.SelectedPath = Directory.Exists(_cfg.OutputFolder) ? _cfg.OutputFolder : "";
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                CfgOutputFolderBox.Text = dlg.SelectedPath;
            }
        }
        catch { }
    }

    private void LoadWindowIcon()
    {
        try
        {
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/icon.ico"));
            if (TitleIcon != null) TitleIcon.Source = Icon as ImageSource;
        }
        catch
        {
            try
            {
                var p = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
                if (File.Exists(p))
                {
                    var img = new BitmapImage(new Uri(p));
                    Icon = img;
                    if (TitleIcon != null) TitleIcon.Source = img;
                }
            }
            catch { }
        }
    }

    private static ImageSource? LoadIconPng()
    {
        try { return new BitmapImage(new Uri("pack://application:,,,/Assets/icon.png")); } catch { }
        try
        {
            var p = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.png");
            if (File.Exists(p)) return new BitmapImage(new Uri(p));
        }
        catch { }
        return null;
    }

    private static ImageSource? LoadIconImage()
    {
        try { return BitmapFrame.Create(new Uri("pack://application:,,,/Assets/icon.ico")); } catch { }
        return null;
    }
}





