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
    private string _sortMode = "newest";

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
        StateChanged += (_, _) =>
        {
            if (MaxIcon != null)
                MaxIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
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

        CaptureSummaryBtn.Click += (_, _) => ShowTab("Settings");
        SortCombo.SelectionChanged += (_, _) =>
        {
            _sortMode = SortCombo.SelectedIndex switch
            {
                1 => "oldest",
                2 => "size",
                _ => "newest"
            };
            ApplyClipFilter();
        };
        ClipsTab.SizeChanged += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateGridColumns), System.Windows.Threading.DispatcherPriority.Loaded);
        ClipsHost.SizeChanged += (_, _) => UpdateGridColumns();

        WireSettingsControls();
        SyncFromConfig();
        RefreshClips();
        ApplyGlassIntensity();
        ShowTab("Clips");
        Loaded += (_, _) => UpdateGridColumns();
    }

    private void UpdateGridColumns()
    {
        if (ClipListPanel == null || ClipsHost == null) return;
        // ClipsHost is the arranged content column (its ActualWidth already excludes the 28px margins).
        // UniformGrid cells include 8px card side margins (16px gap); keep each card >= ~320px.
        double avail = ClipsHost.ActualWidth;
        if (avail < 120)
        {
            // During minimize/restore the arranged width can transiently be 0; retry after layout.
            Dispatcher.BeginInvoke(new Action(UpdateGridColumns), System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
        int cols = Math.Max(1, (int)Math.Floor((avail + 16) / (320 + 16)));
        if (ClipListPanel.Columns != cols) ClipListPanel.Columns = cols;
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
        if (!clips)
        {
            LoadSettingsToUi();
            SettingsTab.ScrollToTop();
            Dispatcher.BeginInvoke(new Action(() => SettingsTab.ScrollToTop()),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    public void SetStatus(string s)
    {
        if (SidebarStatusText == null) return;
        bool buffering = s.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || s.StartsWith("●") || s.StartsWith("?");
        bool paused = s.Contains("Paused", StringComparison.OrdinalIgnoreCase) || s.Contains("Pausiert", StringComparison.OrdinalIgnoreCase);
        bool failed = s.Contains("failed", StringComparison.OrdinalIgnoreCase) || s.Contains("Error", StringComparison.OrdinalIgnoreCase);
        bool starting = s.Contains("Starting", StringComparison.OrdinalIgnoreCase) || s.Contains("Starte", StringComparison.OrdinalIgnoreCase) || s.Contains("Start", StringComparison.OrdinalIgnoreCase);

        var red = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x4D, 0x4F));
        var amber = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
        var gray = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x90, 0x9A));

        if (buffering)
        {
            SidebarStatusText.Text = $"Buffer aktiv · {_cfg.BufferSeconds}s";
            SidebarStatusDot.Fill = red;
            if (SidebarStatusDetailText != null)
            {
                SidebarStatusDetailText.Text = "";
                SidebarStatusDetailText.Visibility = Visibility.Collapsed;
                SidebarStatusDetailText.ToolTip = s;
            }
            if (RetryCaptureBtn != null) RetryCaptureBtn.Visibility = Visibility.Collapsed;
        }
        else if (paused)
        {
            SidebarStatusText.Text = "Pausiert";
            SidebarStatusDot.Fill = amber;
            if (SidebarStatusDetailText != null)
            {
                SidebarStatusDetailText.Text = "Buffer ist pausiert.";
                SidebarStatusDetailText.Visibility = Visibility.Visible;
                SidebarStatusDetailText.ToolTip = s;
                SidebarStatusDetailText.Cursor = System.Windows.Input.Cursors.Arrow;
                SidebarStatusDetailText.TextDecorations = null;
            }
            if (RetryCaptureBtn != null) { RetryCaptureBtn.Content = "Buffer starten"; RetryCaptureBtn.Visibility = Visibility.Visible; }
        }
        else if (failed)
        {
            SidebarStatusText.Text = "Aufnahme-Fehler";
            SidebarStatusDot.Fill = red;
            if (SidebarStatusDetailText != null)
            {
                SidebarStatusDetailText.Text = BuildFriendlyError(s);
                SidebarStatusDetailText.Visibility = Visibility.Visible;
                SidebarStatusDetailText.ToolTip = (s ?? "") + "\n\nKlick: capture.log öffnen";
                SidebarStatusDetailText.Cursor = System.Windows.Input.Cursors.Hand;
                SidebarStatusDetailText.TextDecorations = System.Windows.TextDecorations.Underline;
            }
            if (RetryCaptureBtn != null) { RetryCaptureBtn.Content = "Aufnahme erneut starten"; RetryCaptureBtn.Visibility = Visibility.Visible; }
        }
        else if (starting)
        {
            SidebarStatusText.Text = "Startet …";
            SidebarStatusDot.Fill = amber;
            if (SidebarStatusDetailText != null)
            {
                SidebarStatusDetailText.Text = "";
                SidebarStatusDetailText.Visibility = Visibility.Collapsed;
                SidebarStatusDetailText.ToolTip = s;
            }
            if (RetryCaptureBtn != null) RetryCaptureBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarStatusText.Text = "Bereit";
            SidebarStatusDot.Fill = gray;
            if (SidebarStatusDetailText != null)
            {
                SidebarStatusDetailText.Text = "";
                SidebarStatusDetailText.Visibility = Visibility.Collapsed;
                SidebarStatusDetailText.ToolTip = s;
            }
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

        if (CaptureSummaryText != null)
        {
            bool window = _cfg.CaptureMode == CaptureMode.Window && !string.IsNullOrWhiteSpace(_cfg.CaptureWindowTitle);
            string source = window ? "Fenster" : "Desktop";
            string quality = _cfg.Resolution == "Native"
                ? $"Native {_cfg.Fps}"
                : $"{ResolutionShort(_cfg.Resolution)}{_cfg.Fps}";
            CaptureSummaryText.Text = $"{source} · {quality} · {_cfg.BitrateMbps} Mbps · {_cfg.BufferSeconds}s Buffer";
        }
        if (SaveHotkeyHint != null)
            SaveHotkeyHint.Text = _cfg.SaveHotkey.Display;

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
                Content = $"{p.label} {p.count}",
                Tag = p.value,
                Height = 30,
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(13, 0, 13, 0),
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
            ? System.Windows.Media.Color.FromArgb(0x2E, 0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromRgb(0x1B, 0x20, 0x27));
        btn.BorderBrush = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x99, 0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromRgb(0x2C, 0x34, 0x3F));
        btn.Foreground = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromRgb(0x6F, 0xF0, 0xC0)
            : System.Windows.Media.Color.FromRgb(0xC6, 0xCF, 0xDB));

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
            new SolidColorBrush(active ? System.Windows.Media.Color.FromArgb(0x44, 0x10, 0xB9, 0x81) : System.Windows.Media.Color.FromRgb(0x23, 0x2A, 0x33)), "Bd"));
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

        var list = (_sortMode switch
        {
            "oldest" => filtered.OrderBy(c => c.File.LastWriteTimeUtc),
            "size" => filtered.OrderByDescending(c => c.File.Length),
            _ => filtered.OrderByDescending(c => c.File.LastWriteTimeUtc)
        }).ToList();
        ClipsCountText.Text = list.Count.ToString();

        if (list.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            ClipListPanel.Visibility = Visibility.Collapsed;
            if (HintCenterText != null)
            {
                HintCenterText.Text = _allClips.Count == 0
                    ? $"Drücke {_cfg.SaveHotkey.Display} im Spiel, um den letzten Moment zu sichern."
                    : "Keine Clips passen zu dieser Suche oder diesem Filter.";
            }
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ClipListPanel.Visibility = Visibility.Visible;

        foreach (var clip in list)
            ClipListPanel.Children.Add(CreateClipCard(clip.File, clip.Game));

        Dispatcher.BeginInvoke(new Action(UpdateGridColumns), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private UIElement CreateClipCard(FileInfo clip, string gameName)
    {
        var card = new System.Windows.Controls.Border
        {
            Margin = new Thickness(8, 0, 8, 16),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x18, 0x1D)),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var root = new System.Windows.Controls.StackPanel();

        // ---------- 16:9 preview ----------
        var preview = new System.Windows.Controls.Grid
        {
            Height = 188,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0E, 0x0F, 0x12))
        };

        var posterImage = new System.Windows.Controls.Image { Stretch = Stretch.UniformToFill, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(posterImage, BitmapScalingMode.HighQuality);

        var spriteImage = new System.Windows.Controls.Image { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(spriteImage, BitmapScalingMode.HighQuality);

        preview.Children.Add(posterImage);
        preview.Children.Add(spriteImage);

        // Hover play overlay
        var playOverlay = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0x00, 0x00, 0x00)),
            Visibility = Visibility.Collapsed,
            Opacity = 0
        };
        var playCircle = new System.Windows.Controls.Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(26),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x16, 0x18, 0x1D)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        playCircle.Child = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M9 6.5v11l9-5.5z"),
            Fill = System.Windows.Media.Brushes.White,
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0)
        };
        playOverlay.Child = playCircle;
        preview.Children.Add(playOverlay);

        // Scrub progress
        var progressTrack = new System.Windows.Controls.Border
        {
            Height = 2,
            VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            Visibility = Visibility.Collapsed
        };
        var progressFill = new System.Windows.Controls.Border
        {
            Height = 2,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Width = 0,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x19, 0xC3, 0x7D))
        };
        var progressHost = new System.Windows.Controls.Grid
        {
            VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
            Height = 2,
            Visibility = Visibility.Collapsed
        };
        progressHost.Children.Add(progressTrack);
        progressHost.Children.Add(progressFill);
        preview.Children.Add(progressHost);

        // Duration badge
        var durationBadge = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD9, 0x0B, 0x0D, 0x10)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
            Margin = new Thickness(9),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = "--:--",
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            }
        };
        preview.Children.Add(durationBadge);

        // Source / game badge
        var gameBadge = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD9, 0x0B, 0x0D, 0x10)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 3, 9, 3),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(9),
            IsHitTestVisible = false,
            Child = new System.Windows.Controls.TextBlock
            {
                Text = string.IsNullOrWhiteSpace(gameName) ? "Desktop" : gameName,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xF3, 0xF5)),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            }
        };
        preview.Children.Add(gameBadge);

        root.Children.Add(preview);

        // ---------- Info row ----------
        var info = new System.Windows.Controls.Grid { Margin = new Thickness(13, 11, 10, 12) };
        info.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        info.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

        var textCol = new System.Windows.Controls.StackPanel();

        var titleGrid = new System.Windows.Controls.Grid();
        var titleText = new System.Windows.Controls.TextBlock
        {
            Text = ClipTitle(clip, gameName),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xF3, 0xF5)),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        var renameBox = new System.Windows.Controls.TextBox
        {
            Text = titleText.Text,
            Visibility = Visibility.Collapsed,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Height = 30,
            VerticalContentAlignment = System.Windows.VerticalAlignment.Center
        };
        titleGrid.Children.Add(titleText);
        titleGrid.Children.Add(renameBox);
        textCol.Children.Add(titleGrid);

        var metaText = new System.Windows.Controls.TextBlock
        {
            Text = $"{RelativeDay(clip.LastWriteTime)} · {FormatSize(clip.Length)}",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x90, 0x9A)),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0)
        };
        textCol.Children.Add(metaText);

        System.Windows.Controls.Grid.SetColumn(textCol, 0);
        info.Children.Add(textCol);

        // ---------- Actions: Discord + ⋯ ----------
        var actions = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(6, -5, 0, 0)
        };
        System.Windows.Controls.Grid.SetColumn(actions, 1);

        var discordBtn = MakeCardIconButton("IcoDiscord", "Für Discord exportieren");
        discordBtn.Click += async (_, _) => await QuickDiscordExportAsync(clip.FullName, 10);
        actions.Children.Add(discordBtn);

        var menuBtn = MakeCardIconButton(null, "Weitere Aktionen");
        menuBtn.Content = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M5 12a2 2 0 1 1-4 0 2 2 0 0 1 4 0zm7 0a2 2 0 1 1-4 0 2 2 0 0 1 4 0zm7 0a2 2 0 1 1-4 0 2 2 0 0 1 4 0z"),
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x90, 0x9A)),
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform
        };
        var menu = BuildClipMenu(clip, gameName, titleText, renameBox);
        menuBtn.Click += (_, e) =>
        {
            menu.PlacementTarget = menuBtn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
            e.Handled = true;
        };
        actions.Children.Add(menuBtn);
        info.Children.Add(actions);

        root.Children.Add(info);
        card.Child = root;

        // 16:9 preview follows card width
        card.SizeChanged += (_, _) =>
        {
            double w = card.ActualWidth;
            if (w > 0) preview.Height = Math.Max(120, w * 9.0 / 16.0);
        };

        // ---------- Rename commit ----------
        bool renameDone = false;
        void CommitRename()
        {
            if (renameDone) return;
            renameDone = true;
            string v = renameBox.Text.Trim();
            if (v.Length > 0 && !string.Equals(v, titleText.Text, StringComparison.Ordinal))
            {
                try
                {
                    var meta = ClipMetadata.TryReadForVideo(clip.FullName) ?? new ClipMetadata { Game = gameName };
                    meta.Title = v;
                    ClipMetadata.WriteForVideo(clip.FullName, meta);
                }
                catch { }
            }
            RefreshClips();
        }
        renameBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == System.Windows.Input.Key.Enter)
            {
                ke.Handled = true;
                CommitRename();
            }
            else if (ke.Key == System.Windows.Input.Key.Escape)
            {
                renameDone = true;
                renameBox.Visibility = Visibility.Collapsed;
                titleText.Visibility = Visibility.Visible;
            }
        };
        renameBox.LostFocus += (_, _) => CommitRename();

        // ---------- Hover preview / scrub ----------
        BitmapSource? spriteSource = null;
        int frameCount = 10;

        preview.MouseEnter += (_, _) =>
        {
            playOverlay.Visibility = Visibility.Visible;
            playOverlay.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        };
        preview.MouseLeave += (_, _) =>
        {
            var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150));
            fade.Completed += (_, _) => playOverlay.Visibility = Visibility.Collapsed;
            playOverlay.BeginAnimation(OpacityProperty, fade);
            spriteImage.Visibility = Visibility.Collapsed;
            posterImage.Opacity = 1;
            progressHost.Visibility = Visibility.Collapsed;
            progressFill.Width = 0;
        };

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

        preview.Cursor = System.Windows.Input.Cursors.Hand;

        // Click anywhere on the card opens the editor (buttons/textboxes handle their own input)
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (renameBox.Visibility == Visibility.Visible) return;
            if (e.OriginalSource is DependencyObject d && IsInteractiveAncestor(d)) return;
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
        var ci = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        double mb = bytes / 1024.0 / 1024.0;
        if (mb >= 1024) return $"{(mb / 1024).ToString("0.#", ci)} GB";
        return $"{mb.ToString("0.#", ci)} MB";
    }

    private static string ResolutionShort(string res) => res switch
    {
        "3840x2160" => "4K",
        "2560x1440" => "1440p",
        "1920x1080" => "1080p",
        "1280x720" => "720p",
        _ => res.Replace("x", "p")
    };

    private static string RelativeDay(DateTime dt)
    {
        var today = DateTime.Now.Date;
        if (dt.Date == today) return "Heute";
        if (dt.Date == today.AddDays(-1)) return "Gestern";
        return dt.ToString("dd.MM.yyyy");
    }

    private static string DefaultClipTitle(FileInfo clip, string gameName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            clip.Name, @"OpenReplay_(\d{4})-(\d{2})-(\d{2})_(\d{2})-(\d{2})-(\d{2})");
        string t = m.Success
            ? $"{m.Groups[4].Value}:{m.Groups[5].Value}:{m.Groups[6].Value}"
            : clip.LastWriteTime.ToString("HH:mm:ss");
        string g = string.IsNullOrWhiteSpace(gameName) ? "Desktop" : gameName;
        return $"{g} · {t}";
    }

    private string ClipTitle(FileInfo clip, string gameName)
    {
        var meta = ClipMetadata.TryReadForVideo(clip.FullName);
        return !string.IsNullOrWhiteSpace(meta?.Title) ? meta!.Title! : DefaultClipTitle(clip, gameName);
    }

    private static bool IsInteractiveAncestor(DependencyObject d)
    {
        DependencyObject? cur = d;
        while (cur != null)
        {
            if (cur is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.TextBox
                or System.Windows.Controls.MenuItem
                or System.Windows.Controls.ContextMenu)
                return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static System.Windows.Controls.Button MakeCardIconButton(string? geometryKey, string tip)
    {
        var b = new System.Windows.Controls.Button
        {
            Width = 30,
            Height = 30,
            Margin = new Thickness(2, 0, 0, 0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = tip,
            FocusVisualStyle = null,
            Style = System.Windows.Application.Current?.TryFindResource("IconGhostButton") as Style
        };
        if (geometryKey != null && System.Windows.Application.Current?.TryFindResource(geometryKey) is Geometry g)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = g,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            path.SetBinding(System.Windows.Shapes.Path.StrokeProperty, new System.Windows.Data.Binding("Foreground")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(System.Windows.Controls.Button), 1)
            });
            b.Content = path;
        }
        return b;
    }

    private System.Windows.Controls.ContextMenu BuildClipMenu(
        FileInfo clip, string gameName,
        System.Windows.Controls.TextBlock titleText,
        System.Windows.Controls.TextBox renameBox)
    {
        var menu = new System.Windows.Controls.ContextMenu();

        var open = new System.Windows.Controls.MenuItem { Header = "Ordner öffnen" };
        open.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{clip.FullName}\"") { UseShellExecute = true });
            }
            catch { }
        };

        var rename = new System.Windows.Controls.MenuItem { Header = "Umbenennen" };
        rename.Click += (_, _) =>
        {
            renameBox.Text = titleText.Text;
            titleText.Visibility = Visibility.Collapsed;
            renameBox.Visibility = Visibility.Visible;
            renameBox.Focus();
            renameBox.SelectAll();
        };

        var delete = new System.Windows.Controls.MenuItem
        {
            Header = "Löschen",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x6D))
        };
        delete.Click += async (_, _) => await DeleteClipAsync(clip);

        menu.Items.Add(open);
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        return menu;
    }

    private async Task DeleteClipAsync(FileInfo clip)
    {
        var result = System.Windows.MessageBox.Show(this,
            $"„{clip.Name}“ wirklich löschen?\n\nDie Videodatei und die Clip-Metadaten werden entfernt. Diese Aktion kann nicht rückgängig gemacht werden.",
            "Clip löschen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;

        try
        {
            if (File.Exists(clip.FullName)) File.Delete(clip.FullName);
            string json = ClipMetadata.SidecarPathForVideo(clip.FullName);
            if (File.Exists(json)) File.Delete(json);
            _toast?.ShowToast("Clip gelöscht", "Der Clip wurde entfernt.", _cfg, force: false, success: true);
        }
        catch (Exception ex)
        {
            _toast?.ShowToast("Löschen fehlgeschlagen", ex.Message, _cfg, force: true, success: false);
        }
        RefreshClips();
        await Task.CompletedTask;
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
        RootBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0E, 0x0F, 0x12));
        RootBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1B, 0x1E, 0x26));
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





