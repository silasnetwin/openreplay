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
    private readonly ClipLibraryService _clipLibrary = new();
    private readonly List<ClipLibraryEntry> _allClips = new();
    private string _selectedGameFilter = "Alle";
    private string _clipSearchText = "";
    private string _sortMode = "newest";
    private int _refreshGeneration;
    private int _renderClipLimit = 200;
    private string _cachedGameName = "Desktop";
    private DateTime _cachedGameNameAt = DateTime.MinValue;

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
                MaxIcon.Data = (Geometry)FindResource(WindowState == WindowState.Maximized ? "IcoRestore" : "IcoMaximize");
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
                _renderClipLimit = 200;
                UpdateClipSearchPlaceholder();
                ApplyClipFilter();
            };
            ClipSearchBox.GotKeyboardFocus += (_, _) => UpdateClipSearchPlaceholder();
            ClipSearchBox.LostKeyboardFocus += (_, _) => UpdateClipSearchPlaceholder();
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
        var glassSaveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        glassSaveTimer.Tick += (_, _) => { glassSaveTimer.Stop(); _cfg.Save(); };
        GlassSlider.ValueChanged += (_, _) =>
        {
            _cfg.GlassIntensity = Math.Clamp(GlassSlider.Value, 0, 1);
            UpdateGlassLabel();
            ApplyGlassIntensity();
            GlassChanged?.Invoke();
            glassSaveTimer.Stop();
            glassSaveTimer.Start(); // debounce disk writes while dragging
        };
        GlassOffBtn.Click += (_, _) => GlassSlider.Value = 0;
        GlassMaxBtn.Click += (_, _) => GlassSlider.Value = 1;

        CaptureSummaryBtn.Click += (_, _) => ShowTab("Settings");
        QualityChipBtn.Click += (_, _) => ShowTab("Settings");
        TitleSettingsBtn.Click += (_, _) => ShowTab("Settings");
        TitleHudBtn.Click += (_, _) => OverlayRequested?.Invoke();
        NavBackBtn.Click += (_, _) => ShowTab("Clips");
        NavHomeBtn.Click += (_, _) => ShowTab("Clips");
        NavFwdBtn.Click += (_, _) => ShowTab("Settings");
        SidebarStatusDot.MouseLeftButtonUp += (_, _) => OverlayRequested?.Invoke();
        SidebarStatusDot.Cursor = System.Windows.Input.Cursors.Hand;
        TitleAvatarBtn.Click += (_, _) => ShowTab("Settings");
        TitleUpdateBtn.Click += (_, _) => UpdateCheckRequested?.Invoke();
        NavFolderBtn.Click += (_, _) => OpenFolder(_cfg.OutputFolder);
        TitleSearchBtn.Click += (_, _) =>
        {
            ShowTab("Clips");
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ClipSearchBox == null) return;
                ClipSearchBox.Focus();
                ClipSearchBox.CaretIndex = ClipSearchBox.Text.Length;
                ClipSearchBox.ScrollToEnd();
            }), System.Windows.Threading.DispatcherPriority.Background);
        };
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
        // UniformGrid cells include 8px card side margins (16px gap); keep each card >= ~360px.
        double avail = ClipsHost.ActualWidth;
        if (avail < 120)
        {
            // During minimize/restore the arranged width can transiently be 0; retry after layout.
            Dispatcher.BeginInvoke(new Action(UpdateGridColumns), System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
        int cols = Math.Max(1, (int)Math.Floor((avail + 16) / (360 + 16)));
        if (ClipListPanel.Columns != cols) ClipListPanel.Columns = cols;
    }

    public Config Config => _cfg;

    public event Action? SettingsChanged;
    public event Action? HotkeyChanged;
    public event Action? SaveRequested;
    public event Action? OverlayRequested;
    public event Action? GlassChanged;
    public event Action? RetryCaptureRequested;
    public event Action? UpdateCheckRequested;
    public bool ForceClose { get; set; }

    private bool _hasBeenClosed;
    /// <summary>True once Close() has really run; a closed WPF window can never be shown again.</summary>
    public bool HasBeenClosed => _hasBeenClosed;

    // Closing the main window hides it to the tray (the app keeps running);
    // only a forced close (tray Exit / update install) really closes it.
    // Without this, the window was truly closed and every later tray
    // _main.Show() threw: "Visibility ... after a Window has been closed".
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!ForceClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hasBeenClosed = true;
        base.OnClosed(e);
    }

    public void SetToast(ToastWindow toast) => _toast = toast;

    private void SaveClipNowBtn_ClickProxy(object sender, RoutedEventArgs e) => SaveRequested?.Invoke();

    public void ShowSettingsTab()
    {
        if (_hasBeenClosed) return; // App recreates the window instead of showing a closed one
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

    private void UpdateClipSearchPlaceholder()
    {
        if (ClipSearchBox == null || ClipSearchPlaceholder == null) return;

        ClipSearchPlaceholder.Visibility =
            string.IsNullOrEmpty(ClipSearchBox.Text) && !ClipSearchBox.IsKeyboardFocusWithin
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    public void SetStatus(string s)
    {
        if (SidebarStatusText == null) return;
        bool buffering = s.Contains("BUFFERING", StringComparison.OrdinalIgnoreCase) || s.StartsWith("●") || s.StartsWith("?");
        bool paused = s.Contains("Paused", StringComparison.OrdinalIgnoreCase) || s.Contains("Pausiert", StringComparison.OrdinalIgnoreCase);
        bool failed = s.Contains("failed", StringComparison.OrdinalIgnoreCase) || s.Contains("Error", StringComparison.OrdinalIgnoreCase);
        bool starting = s.Contains("Starting", StringComparison.OrdinalIgnoreCase) || s.Contains("Starte", StringComparison.OrdinalIgnoreCase) || s.Contains("Start", StringComparison.OrdinalIgnoreCase);

        var red = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0x4F, 0x56));
        var amber = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
        var gray = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x90, 0x9A));

        if (buffering)
        {
            SidebarStatusText.Text = $"{_cfg.BufferSeconds}s";
            SidebarStatusText.ToolTip = $"Buffer aktiv · {_cfg.BufferSeconds}s · {_cfg.Fps} FPS";
            // Avoid process-scan on UI thread every status update; refresh game name at most every 5s.
            if ((DateTime.UtcNow - _cachedGameNameAt) > TimeSpan.FromSeconds(5))
            {
                _cachedGameNameAt = DateTime.UtcNow;
                _ = Task.Run(() =>
                {
                    try { return GameDetector.GetActiveGameName(); } catch { return "Desktop"; }
                }).ContinueWith(t =>
                {
                    string g = t.IsCompletedSuccessfully ? t.Result : "Desktop";
                    _cachedGameName = string.IsNullOrWhiteSpace(g) ? "Desktop" : g;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (CaptureSummaryText == null) return;
                        CaptureSummaryText.Text = (!string.IsNullOrWhiteSpace(_cachedGameName) && !string.Equals(_cachedGameName, "Desktop", StringComparison.OrdinalIgnoreCase))
                            ? (_cachedGameName.Length > 26 ? _cachedGameName[..26] : _cachedGameName)
                            : "Desktop";
                    }));
                });
            }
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
            CaptureSummaryText.Text = window ? "Fenster" : "Spiel aufnehmen";
        }
        if (BufferChipText != null)
            BufferChipText.Text = $"Clip {_cfg.BufferSeconds}s";
        if (QualityChipText != null)
        {
            string q = _cfg.Resolution == "Native" ? "Native" : ResolutionShort(_cfg.Resolution);
            QualityChipText.Text = $"{q} {_cfg.Fps}fps";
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
        _ = RefreshClipsAsync();
    }

    private async Task RefreshClipsAsync()
    {
        // Scan the folder and read sidecars off the UI thread so large libraries do
        // not freeze the window. A newer refresh wins over an older, slower scan.
        int generation = ++_refreshGeneration;
        string folder = _cfg.OutputFolder;
        if (LoadingStatePanel != null) LoadingStatePanel.Visibility = Visibility.Visible;
        List<ClipLibraryEntry> clips;
        try { clips = await Task.Run(() => _clipLibrary.List(folder, int.MaxValue).ToList()); }
        catch
        {
            if (generation == _refreshGeneration && LoadingStatePanel != null) LoadingStatePanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (generation != _refreshGeneration) return;
        if (LoadingStatePanel != null) LoadingStatePanel.Visibility = Visibility.Collapsed;

        _allClips.Clear();
        _allClips.AddRange(clips);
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
                Height = 36,
                Margin = new Thickness(0, 0, 8, 6),
                Padding = new Thickness(18, 0, 18, 0),
                FontSize = 12,
                Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = new Thickness(1),
                Style = null
            };
            StyleFilterPill(btn, string.Equals(_selectedGameFilter, p.value, StringComparison.OrdinalIgnoreCase));
            btn.Click += (_, _) =>
            {
                _selectedGameFilter = p.value;
                _renderClipLimit = 200;
                BuildGameFilterPills();
                ApplyClipFilter();
            };
            GameFilterPanel.Children.Add(btn);
        }
    }

    private static void StyleFilterPill(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromArgb(0x26, 0xBF, 0xF8, 0x3E)
            : System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x28));
        btn.BorderBrush = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromRgb(0xBF, 0xF8, 0x3E)
            : System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x35));
        btn.Foreground = new SolidColorBrush(active
            ? System.Windows.Media.Color.FromRgb(0xBF, 0xF8, 0x3E)
            : System.Windows.Media.Color.FromRgb(0xC9, 0xC9, 0xC9));

        var template = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
        var border = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        border.Name = "Bd";
        border.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(System.Windows.Controls.Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(System.Windows.Controls.Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(16, 7, 16, 7));
        var presenter = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        presenter.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        presenter.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        presenter.SetValue(System.Windows.Controls.ContentPresenter.MarginProperty, new Thickness(0));
        border.AppendChild(presenter);
        template.VisualTree = border;
        var hover = new System.Windows.Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty,
            new SolidColorBrush(active ? System.Windows.Media.Color.FromRgb(0x3A, 0x3A, 0x3C) : System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x27)), "Bd"));
        template.Triggers.Add(hover);
        btn.Template = template;
    }

    private void ApplyClipFilter()
    {
        if (ClipListPanel == null || EmptyStatePanel == null) return;
        ClipListPanel.Children.Clear();

        string q = (_clipSearchText ?? "").Trim();
        IEnumerable<ClipLibraryEntry> filtered = _allClips;
        if (!string.Equals(_selectedGameFilter, "Alle", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(c => string.Equals(c.Game, _selectedGameFilter, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(q))
        {
            filtered = filtered.Where(c =>
                c.File.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Game.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(c.Title) && c.Title!.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                c.File.LastWriteTime.ToString("dd.MM.yyyy HH:mm").Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var list = (_sortMode switch
        {
            "oldest" => filtered.OrderBy(c => c.File.LastWriteTimeUtc),
            "size" => filtered.OrderByDescending(c => c.File.Length),
            _ => filtered.OrderByDescending(c => c.File.LastWriteTimeUtc)
        }).ToList();
        ClipsCountText.Text = list.Count.ToString();
        UpdateStorageInfo();

        if (list.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            ClipListPanel.Visibility = Visibility.Collapsed;
            if (HintCenterText != null)
            {
                HintCenterText.Text = _allClips.Count == 0
                    ? $"Drücke {_cfg.SaveHotkey.Display} im Spiel, um den letzten Moment zu sichern."
                    : "No clips match this search or filter.";
            }
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ClipListPanel.Visibility = Visibility.Visible;

        int renderCount = Math.Min(list.Count, _renderClipLimit);
        for (int i = 0; i < renderCount; i++)
        {
            var clip = list[i];
            ClipListPanel.Children.Add(CreateClipCard(clip.File, clip.Game, clip.Title));
        }

        if (list.Count > renderCount)
        {
            var moreBtn = new System.Windows.Controls.Button
            {
                Content = $"Show more ({list.Count - renderCount} remaining)",
                Height = 36,
                Margin = new Thickness(8, 8, 8, 16),
                Padding = new Thickness(16, 0, 16, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
            moreBtn.Click += (_, _) => { _renderClipLimit += 200; ApplyClipFilter(); };
            ClipListPanel.Children.Add(moreBtn);
        }

        Dispatcher.BeginInvoke(new Action(UpdateGridColumns), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateStorageInfo()
    {
        if (StorageInfoText == null) return;
        long totalBytes = 0;
        foreach (var clip in _allClips)
        {
            try { totalBytes += clip.File.Length; } catch { }
        }
        long freeBytes = ClipLibraryService.GetFreeBytes(_cfg.OutputFolder);
        string freeText = freeBytes >= 0 ? $"{FormatSize(freeBytes)} frei" : "freier Platz unbekannt";
        StorageInfoText.Text = $"{_allClips.Count} Clips · {FormatSize(totalBytes)} · {freeText}";
        StorageInfoText.Foreground = new SolidColorBrush(freeBytes >= 0 && freeBytes < 512L * 1024 * 1024
            ? System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B)
            : System.Windows.Media.Color.FromRgb(0x8A, 0x8A, 0x8A));
    }

    private static System.Windows.Media.Brush GameBadgeBrush(string gameName)
    {
        string g = (gameName ?? "").ToLowerInvariant();
        var col =
            g.Contains("fortnite") ? System.Windows.Media.Color.FromRgb(0x9D, 0x4D, 0xFF) :
            g.Contains("valorant") ? System.Windows.Media.Color.FromRgb(0xFF, 0x46, 0x55) :
            g.Contains("roblox") ? System.Windows.Media.Color.FromRgb(0xE2, 0x23, 0x1A) :
            g.Contains("tomb") ? System.Windows.Media.Color.FromRgb(0xC7, 0x5B, 0x26) :
            g.Contains("gta") ? System.Windows.Media.Color.FromRgb(0x78, 0xBE, 0x20) :
            g.Contains("minecraft") ? System.Windows.Media.Color.FromRgb(0x5B, 0xBA, 0x3A) :
            g.Contains("discord") ? System.Windows.Media.Color.FromRgb(0x58, 0x65, 0xF2) :
            g.Contains("chrome") ? System.Windows.Media.Color.FromRgb(0x42, 0x85, 0xF4) :
            System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3);
        return new SolidColorBrush(col);
    }

    private UIElement CreateClipCard(FileInfo clip, string gameName, string? title = null)
    {
        var card = new System.Windows.Controls.Border
        {
            Margin = new Thickness(8, 0, 8, 16),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x1F, 0x20)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var root = new System.Windows.Controls.StackPanel();

        // ---------- 16:9 preview ----------
        var preview = new System.Windows.Controls.Grid
        {
            Height = 188,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x00, 0x00))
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
        var playBtn = new System.Windows.Controls.Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(26),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x1F, 0x1F, 0x20)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        playBtn.Child = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("IcoPlay"),
            Fill = System.Windows.Media.Brushes.White,
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 1.4,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0)
        };
        playOverlay.Child = playBtn;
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

        // Duration badge (bottom-right, Medal style)
        var durationBadge = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x00, 0x00, 0x00)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
            Margin = new Thickness(9),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = "--:--",
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            }
        };
        preview.Children.Add(durationBadge);

        root.Children.Add(preview);

        // ---------- Body: title / meta / action row ----------
        var body = new System.Windows.Controls.StackPanel();

        var titleGrid = new System.Windows.Controls.Grid { Margin = new Thickness(14, 14, 12, 0) };
        var titleText = new System.Windows.Controls.TextBlock
        {
            Text = !string.IsNullOrWhiteSpace(title) ? title! : ClipTitle(clip, gameName),
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        titleGrid.Children.Add(titleText);
        body.Children.Add(titleGrid);

        // Meta line: [app icon] 55,1 MB · Heute
        var metaPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            Margin = new Thickness(14, 7, 12, 13)
        };

        var appIcon = GetGameIcon(gameName);
        if (appIcon != null)
        {
            metaPanel.Children.Add(new System.Windows.Controls.Image
            {
                Source = appIcon,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                SnapsToDevicePixels = true
            });
        }
        else if (System.Windows.Application.Current?.TryFindResource("IcoMonitor") is Geometry monGeo)
        {
            metaPanel.Children.Add(new System.Windows.Shapes.Path
            {
                Data = monGeo,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x8A, 0x8A)),
                StrokeThickness = 1.6,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            });
        }

        var metaFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3));
        System.Windows.Controls.TextBlock Meta(string t, double ml = 0) => new()
        {
            Text = t,
            Foreground = metaFg,
            FontSize = 12,
            Margin = new Thickness(ml, 0, 0, 0),
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };

        metaPanel.Children.Add(Meta(FormatSize(clip.Length), 7));
        metaPanel.Children.Add(Meta("·", 7));
        metaPanel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "✂",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xBF, 0xF8, 0x3E)),
            FontSize = 11,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        });
        metaPanel.Children.Add(Meta(AbsoluteDate(clip.LastWriteTime), 5));
        body.Children.Add(metaPanel);

        // Separator + action row (Medal: link action left, icon right)
        body.Children.Add(new System.Windows.Controls.Border
        {
            Height = 1,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2B))
        });

        var actionRow = new System.Windows.Controls.Grid { Height = 48, Margin = new Thickness(8, 0, 6, 0) };
        actionRow.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

        var discordBtn = new System.Windows.Controls.Button
        {
            Height = 34,
            Padding = new Thickness(10, 0, 10, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0)
        };
        System.Windows.Automation.AutomationProperties.SetName(discordBtn, "Für Discord exportieren");
        // Flat Medal-style template (hover only), independent of resource lookup
        var discordTemplate = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
        var dBorder = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        dBorder.Name = "Bd";
        dBorder.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        dBorder.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
        dBorder.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(10, 0, 10, 0));
        var dPresenter = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        dPresenter.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        dPresenter.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        dBorder.AppendChild(dPresenter);
        discordTemplate.VisualTree = dBorder;
        var dHover = new System.Windows.Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        dHover.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty,
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2B)), "Bd"));
        discordTemplate.Triggers.Add(dHover);
        var dPressed = new System.Windows.Trigger { Property = System.Windows.Controls.Button.IsPressedProperty, Value = true };
        dPressed.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty,
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x35, 0x35, 0x37)), "Bd"));
        discordTemplate.Triggers.Add(dPressed);
        discordBtn.Template = discordTemplate;
        var discordContent = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        if (System.Windows.Application.Current?.TryFindResource("IcoDiscord") is Geometry dGeo)
        {
            discordContent.Children.Add(new System.Windows.Shapes.Path
            {
                Data = dGeo,
                Fill = System.Windows.Media.Brushes.White,
                Width = 17,
                Height = 17,
                Stretch = Stretch.Uniform,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            });
        }
        discordContent.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Discord",
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        });
        discordBtn.Content = discordContent;
        discordBtn.Click += async (_, _) => await QuickDiscordExportAsync(clip.FullName, 10);
        System.Windows.Controls.Grid.SetColumn(discordBtn, 0);
        actionRow.Children.Add(discordBtn);

        var menuBtn = MakeCardIconButton(null, "Weitere Aktionen");
        menuBtn.Width = 32;
        menuBtn.Height = 32;
        menuBtn.VerticalAlignment = System.Windows.VerticalAlignment.Center;
        menuBtn.Content = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("IcoEllipsis"),
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3)),
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3)),
            StrokeThickness = 1.2,
            Width = 17,
            Height = 17,
            Stretch = Stretch.Uniform
        };
        var menu = BuildClipMenu(clip, gameName, titleText);
        void OpenMenu()
        {
            menu.PlacementTarget = menuBtn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
        menuBtn.Click += (_, e) =>
        {
            e.Handled = true;
            Dispatcher.BeginInvoke(new Action(OpenMenu), System.Windows.Threading.DispatcherPriority.Background);
        };
        System.Windows.Controls.Grid.SetColumn(menuBtn, 1);
        actionRow.Children.Add(menuBtn);
        body.Children.Add(actionRow);

        root.Children.Add(body);
        card.Child = root;

        // 16:9 preview follows card width
        card.SizeChanged += (_, _) =>
        {
            double w = card.ActualWidth;
            if (w > 0) preview.Height = Math.Max(120, w * 9.0 / 16.0);
        };

        // Hover feedback on the whole card, so the card reads as one clickable unit.
        var normalBg = card.Background;
        var normalBorder = card.BorderBrush;
        var hoverBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x29));
        var hoverBorder = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3C, 0x3C, 0x42));
        card.MouseEnter += (_, _) => { card.Background = hoverBg; card.BorderBrush = hoverBorder; };
        card.MouseLeave += (_, _) => { card.Background = normalBg; card.BorderBrush = normalBorder; };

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

        int lastSpriteIndex = -1;
        preview.MouseMove += (s, e) =>
        {
            if (spriteSource == null) return;
            double x = e.GetPosition(preview).X;
            double ratio = Math.Clamp(x / Math.Max(1, preview.ActualWidth), 0, 0.999);
            int index = Math.Clamp((int)(ratio * frameCount), 0, frameCount - 1);
            if (index != lastSpriteIndex)
            {
                lastSpriteIndex = index;
                try
                {
                    int frameW = Math.Max(1, spriteSource.PixelWidth / frameCount);
                    int px = Math.Clamp(index * frameW, 0, Math.Max(0, spriteSource.PixelWidth - frameW));
                    int useW = (index == frameCount - 1) ? (spriteSource.PixelWidth - px) : frameW;
                    var crop = new CroppedBitmap(spriteSource, new Int32Rect(px, 0, Math.Max(1, useW), spriteSource.PixelHeight));
                    crop.Freeze();
                    spriteImage.Source = crop;
                }
                catch { }
            }
            spriteImage.Visibility = Visibility.Visible;
            posterImage.Opacity = 0;

            progressHost.Visibility = Visibility.Visible;
            progressTrack.Visibility = Visibility.Visible;
            progressFill.Width = Math.Max(0, preview.ActualWidth * ratio);
        };

        preview.Cursor = System.Windows.Input.Cursors.Hand;

        // Click anywhere on the card opens the editor (buttons/textboxes handle their own input)
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInteractiveAncestor(d)) return;
            OpenClipEditor(clip.FullName);
        };

        _ = LoadPosterAsync(clip.FullName, posterImage, durationBadge);
        bool spriteLoading = false;
        preview.MouseEnter += async (_, _) =>
        {
            if (spriteSource != null || spriteLoading) return;
            spriteLoading = true;
            try
            {
                var info = await Task.Run(() => ThumbnailService.EnsureSpriteAsync(clip.FullName));
                if (!string.IsNullOrEmpty(info.SpritePath) && File.Exists(info.SpritePath))
                {
                    await Dispatcher.InvokeAsync(() =>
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
                    });
                }
            }
            catch { }
            finally { spriteLoading = false; }
        };

        return card;
    }

    private async Task LoadPosterAsync(string videoPath, System.Windows.Controls.Image posterImage, System.Windows.Controls.Border durationBadge)
    {
        try
        {
            var info = await Task.Run(() => ThumbnailService.EnsurePosterAsync(videoPath));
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

    private static bool TryParseResolution(string? text, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] parts = text.Trim().ToLowerInvariant().Split('x');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h) ||
            w < 16 || h < 16 || w > 16384 || h > 16384)
            return false;
        normalized = $"{w}x{h}";
        return true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> s_gameIconCache = new(StringComparer.OrdinalIgnoreCase);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_SMALLICON = 0x1;

    private static ImageSource? GetGameIcon(string gameName)
    {
        if (string.IsNullOrWhiteSpace(gameName) || string.Equals(gameName, "Desktop", StringComparison.OrdinalIgnoreCase))
            return null;
        return s_gameIconCache.GetOrAdd(gameName, name =>
        {
            try
            {
                var proc = Process.GetProcessesByName(name).FirstOrDefault();
                string? exe = null;
                try { exe = proc?.MainModule?.FileName; } catch { }
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return null;

                IntPtr res = SHGetFileInfo(exe, 0, out var shinfo, (uint)System.Runtime.InteropServices.Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_SMALLICON);
                if (res == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero) return null;
                try
                {
                    var img = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                        shinfo.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
                    img.Freeze();
                    return (ImageSource)img;
                }
                finally
                {
                    DestroyIcon(shinfo.hIcon);
                }
            }
            catch { return null; }
        });
    }

    private static string ResolutionShort(string res) => res switch
    {
        "3840x2160" => "4K",
        "2560x1440" => "1440p",
        "1920x1080" => "1080p",
        "1280x720" => "720p",
        _ => res.Replace("x", "p")
    };

    private static string AbsoluteDate(DateTime dt)
    {
        var today = DateTime.Now.Date;
        if (dt.Date == today) return "Heute";
        if (dt.Date == today.AddDays(-1)) return "Gestern";
        return dt.ToString("d. MMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
    }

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

    private static System.Windows.Controls.Button MakeCardIconButton(string? geometryKey, string accessibleName)
    {
        var b = new System.Windows.Controls.Button
        {
            Width = 30,
            Height = 30,
            Margin = new Thickness(2, 0, 0, 0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3))
        };
        System.Windows.Automation.AutomationProperties.SetName(b, accessibleName);
        // Flat ghost template (hover only) - explicit so it works regardless of resource lookup
        var tmpl = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
        var bd = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        bd.Name = "Bd";
        bd.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        bd.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
        var cp = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        cp.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cp.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        bd.AppendChild(cp);
        tmpl.VisualTree = bd;
        var hov = new System.Windows.Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hov.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty,
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2B)), "Bd"));
        tmpl.Triggers.Add(hov);
        b.Template = tmpl;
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

    private static System.Windows.Controls.Button MakeMenuItemButton(string text, System.Windows.Media.Color fg)
    {
        var b = new System.Windows.Controls.Button
        {
            Content = text,
            Height = 36,
            MinWidth = 176,
            Padding = new Thickness(12, 0, 12, 0),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = new SolidColorBrush(fg),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 13,
            FontFamily = new System.Windows.Media.FontFamily("Inter, Inter Variable, Segoe UI Variable Text, Segoe UI")
        };
        var tmpl = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
        var bd = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        bd.Name = "Bd";
        bd.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        bd.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(12, 0, 12, 0));
        var cp2 = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        cp2.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Left);
        cp2.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        bd.AppendChild(cp2);
        tmpl.VisualTree = bd;
        var hov = new System.Windows.Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hov.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty,
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x2C, 0x2E)), "Bd"));
        tmpl.Triggers.Add(hov);
        b.Template = tmpl;
        return b;
    }

    private System.Windows.Controls.Primitives.Popup BuildClipMenu(
        FileInfo clip, string gameName,
        System.Windows.Controls.TextBlock titleText)
    {
        var panel = new System.Windows.Controls.StackPanel();
        var host = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x1F, 0x20)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x35)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(5),
            Child = panel
        };
        host.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = System.Windows.Media.Colors.Black,
            BlurRadius = 24,
            ShadowDepth = 6,
            Opacity = 0.55
        };

        var popup = new System.Windows.Controls.Primitives.Popup
        {
            AllowsTransparency = true,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            StaysOpen = false,
            Child = host
        };

        var white = System.Windows.Media.Color.FromRgb(0xF2, 0xF3, 0xF5);
        var openBtn = MakeMenuItemButton("Ordner öffnen", white);
        openBtn.Click += (_, _) =>
        {
            popup.IsOpen = false;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{clip.FullName}\"") { UseShellExecute = true });
            }
            catch { }
        };

        var renameBtn = MakeMenuItemButton("Rename", white);
        renameBtn.Click += (_, _) =>
        {
            popup.IsOpen = false;
            RenameClip(clip, gameName, titleText.Text);
        };

        var deleteBtn = MakeMenuItemButton("Delete",
            System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x6D));
        deleteBtn.Click += async (_, _) =>
        {
            popup.IsOpen = false;
            await DeleteClipAsync(clip);
        };

        panel.Children.Add(openBtn);
        panel.Children.Add(renameBtn);
        panel.Children.Add(deleteBtn);
        return popup;
    }

    private const string UiFont = "Inter, Inter Variable, Segoe UI Variable Text, Segoe UI";

    private static System.Windows.Controls.Button MakeDialogButton(string text, System.Windows.Media.Color bg, System.Windows.Media.Color fg, System.Windows.Media.Color hoverBg)
    {
        var b = new System.Windows.Controls.Button
        {
            Content = text,
            Height = 36,
            MinWidth = 104,
            Padding = new Thickness(16, 0, 16, 0),
            Background = new SolidColorBrush(bg),
            Foreground = new SolidColorBrush(fg),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new System.Windows.Media.FontFamily(UiFont)
        };
        var tmpl = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
        var bd = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        bd.Name = "Bd";
        bd.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        bd.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(16, 0, 16, 0));
        var cp2 = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        cp2.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cp2.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        bd.AppendChild(cp2);
        tmpl.VisualTree = bd;
        var hov = new System.Windows.Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hov.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Border.BackgroundProperty, new SolidColorBrush(hoverBg), "Bd"));
        tmpl.Triggers.Add(hov);
        b.Template = tmpl;
        return b;
    }

    private Window BuildDialog(string title, string message, string? inputInitial, string confirmText, bool danger, out System.Windows.Controls.TextBox? inputBox)
    {
        var dlg = new Window
        {
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this
        };

        var root = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x16, 0x17)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x28)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(22)
        };
        root.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = System.Windows.Media.Colors.Black,
            BlurRadius = 28,
            ShadowDepth = 8,
            Opacity = 0.6
        };

        var stack = new System.Windows.Controls.StackPanel();
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = title,
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new System.Windows.Media.FontFamily(UiFont)
        });
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = message,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3)),
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 9, 0, 0),
            FontFamily = new System.Windows.Media.FontFamily(UiFont)
        });

        inputBox = null;
        if (inputInitial != null)
        {
            inputBox = new System.Windows.Controls.TextBox
            {
                Text = inputInitial,
                Height = 38,
                Margin = new Thickness(0, 16, 0, 0),
                Padding = new Thickness(11, 0, 11, 0),
                VerticalContentAlignment = System.Windows.VerticalAlignment.Center,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x00, 0x00)),
                Foreground = System.Windows.Media.Brushes.White,
                CaretBrush = System.Windows.Media.Brushes.White,
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3D, 0x3D, 0x3F)),
                BorderThickness = new Thickness(1),
                FontSize = 14,
                FontFamily = new System.Windows.Media.FontFamily(UiFont)
            };
            stack.Children.Add(inputBox);
        }

        var btnRow = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0)
        };

        var cancelBtn = MakeDialogButton("Abbrechen",
            System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x28),
            System.Windows.Media.Color.FromRgb(0xE8, 0xE8, 0xE8),
            System.Windows.Media.Color.FromRgb(0x32, 0x32, 0x34));
        cancelBtn.Click += (_, _) => dlg.DialogResult = false;
        cancelBtn.Margin = new Thickness(0, 0, 10, 0);

        var confirmBtn = danger
            ? MakeDialogButton(confirmText,
                System.Windows.Media.Color.FromRgb(0xE9, 0x4F, 0x56),
                System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF),
                System.Windows.Media.Color.FromRgb(0xF4, 0x5F, 0x66))
            : MakeDialogButton(confirmText,
                System.Windows.Media.Color.FromRgb(0xE4, 0xE4, 0xE7),
                System.Windows.Media.Color.FromRgb(0x18, 0x18, 0x1B),
                System.Windows.Media.Color.FromRgb(0xFA, 0xFA, 0xFA));
        confirmBtn.Click += (_, _) => dlg.DialogResult = true;

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(confirmBtn);
        stack.Children.Add(btnRow);

        root.Child = stack;
        dlg.Content = root;

        var inputRef = inputBox;
        dlg.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) dlg.DialogResult = false;
            else if (e.Key == System.Windows.Input.Key.Enter && inputRef != null) { e.Handled = true; dlg.DialogResult = true; }
        };
        dlg.SourceInitialized += (_, _) =>
        {
            if (inputRef != null) { inputRef.Focus(); inputRef.SelectAll(); }
            else confirmBtn.Focus();
        };
        dlg.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == root) dlg.DragMove();
        };
        return dlg;
    }

    private void RenameClip(FileInfo clip, string gameName, string currentTitle)
    {
        var dlg = BuildDialog("Rename clip", "Gib dem Clip einen neuen Namen:", currentTitle, "Rename", danger: false, out var input);
        if (dlg.ShowDialog() != true) return;
        string v = (input?.Text ?? "").Trim();
        if (v.Length == 0 || string.Equals(v, currentTitle, StringComparison.Ordinal)) return;
        try { _clipLibrary.Rename(clip.FullName, gameName, v); }
        catch (Exception ex)
        {
            _toast?.ShowError("Could not rename clip", ex.Message, _cfg, force: true);
            return;
        }
        RefreshClips();
    }

    private async Task DeleteClipAsync(FileInfo clip)
    {
        string friendly = ClipTitle(clip, GameDetector.ResolveGameForClip(clip.FullName));
        var dlg = BuildDialog("Delete clip",
            $"Delete \"{friendly}\"?\n\nThe video and its metadata sidecar will be moved to the Recycle Bin and can be restored.",
            null, "Delete", danger: true, out _);
        if (dlg.ShowDialog() != true) return;

        try
        {
            _clipLibrary.Delete(clip.FullName);
            _toast?.ShowToast("Clip deleted", "The clip is in the Recycle Bin and can be restored.", _cfg, force: false, success: true);
        }
        catch (Exception ex)
        {
            _toast?.ShowToast("Delete failed", ex.Message, _cfg, force: true, success: false);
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
        RootBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x00, 0x00));
        RootBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x28));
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
            _toast?.ShowError("Could not open clip", ex.Message, _cfg, force: true);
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

            _toast?.ShowToast("Exporting...", $"Creating Discord clip (< {targetMb} MB)", _cfg, force: true, success: true);

            var result = await Task.Run(() => ClipExportService.ExportForDiscordAsync(path, 0, duration, targetMb, outPath));
            if (result == null)
            {
                _toast?.ShowToast("Export failed", "FFmpeg could not export the clip.", _cfg, force: true, success: false);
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
            _toast?.ShowToast($"Ready for Discord (< {targetMb} MB)", parts, _cfg, force: true, success: true);
        }
        catch (Exception ex)
        {
            _toast?.ShowToast("Export failed", ex.Message, _cfg, force: true, success: false);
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
        // The combo boxes are editable: keep the old value when the typed value would
        // make ffmpeg fail (e.g. fps=0, bitrate=-5, resolution="full hd").
        string resolutionInput = CfgResolutionCombo.Text?.Trim() ?? "";
        if (resolutionInput.Equals("Native", StringComparison.OrdinalIgnoreCase))
            _cfg.Resolution = "Native";
        else if (TryParseResolution(resolutionInput, out string resolution))
            _cfg.Resolution = resolution;
        if (int.TryParse(CfgFpsCombo.Text, out int fps) && fps is >= 15 and <= 240) _cfg.Fps = fps;
        if (int.TryParse(CfgBitrateCombo.Text, out int br) && br is >= 1 and <= 200) _cfg.BitrateMbps = br;
        if (int.TryParse(CfgBufferCombo.Text, out int buf) && buf is >= 5 and <= 600) _cfg.BufferSeconds = buf;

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
        _cfg.ToastPosition = string.IsNullOrWhiteSpace(CfgToastPosCombo.Text) ? _cfg.ToastPosition : CfgToastPosCombo.Text.Trim();
        _cfg.ToastEnabled = CfgToastEnabledCheck.IsChecked == true;
        _cfg.GlassIntensity = Math.Clamp(GlassSlider.Value, 0, 1);

        _cfg.Save();
        SyncFromConfig();
        GlassChanged?.Invoke();
        if (restartRecorder) SettingsChanged?.Invoke(); else HotkeyChanged?.Invoke();
        _toast?.ShowToast("Settings saved", "Your changes were applied.", _cfg, force: true, success: true);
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





