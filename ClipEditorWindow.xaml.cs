using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OpenReplay;

public partial class ClipEditorWindow : Window
{
    private readonly string _inputPath;
    private readonly string _outputFolder;
    private readonly DispatcherTimer _timer;
    private bool _isPlaying;
    private CancellationTokenSource? _exportCts;
    private double _durationSec = 1;
    private double _startSec;
    private double _endSec;

    public event Action<string>? ClipSaved; // path
    private readonly ToastWindow? _toast;
    private readonly Config? _cfg;

    public ClipEditorWindow(string inputPath, string outputFolder, ToastWindow? toast = null, Config? cfg = null)
    {
        _inputPath = inputPath;
        _outputFolder = outputFolder;
        _toast = toast;
        _cfg = cfg;
        InitializeComponent();

        TitleText.Text = $"Edit clip – {Path.GetFileName(inputPath)}";
        MaximizeBtn.Click += (_, _) => ToggleMaximize();
        MaximizeBtn.MouseEnter += (_, _) => MaximizeBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x28));
        MaximizeBtn.MouseLeave += (_, _) => MaximizeBtn.Background = System.Windows.Media.Brushes.Transparent;
        StateChanged += (_, _) => SyncMaximizeButton();
        SyncMaximizeButton();

        CloseBtn.Click += (_, _) => Close();
        CloseBtn.MouseEnter += (_, _) => { CloseBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC4, 0x2B, 0x1C)); CloseBtn.Foreground = System.Windows.Media.Brushes.White; };
        CloseBtn.MouseLeave += (_, _) => { CloseBtn.Background = System.Windows.Media.Brushes.Transparent; CloseBtn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF5)); };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => SyncPositionFromPlayer();

        Player.MediaOpened += Player_MediaOpened;
        Player.MediaEnded += (_, _) => { _isPlaying = false; SetPlayIcon(false); };

        PlayPauseBtn.Click += (_, _) => TogglePlayPause();
        Player.Volume = VolumeSlider.Value;
        VolumeSlider.Tag = VolumeSlider.Value;
        UpdateMuteIcon();
        VolumeSlider.ValueChanged += (_, _) =>
        {
            Player.Volume = VolumeSlider.Value;
            if (VolumeSlider.Value > 0.001) VolumeSlider.Tag = VolumeSlider.Value;
            UpdateMuteIcon();
        };
        MuteBtn.Click += (_, _) =>
        {
            if (Player.Volume > 0.001) { VolumeSlider.Tag = VolumeSlider.Value; VolumeSlider.Value = 0; }
            else { VolumeSlider.Value = VolumeSlider.Tag is double d && d > 0.01 ? d : 0.8; }
        };
        RangeCanvas.MouseLeftButtonDown += RangeCanvas_MouseLeftButtonDown;
        ResetRangeBtn.Click += (_, _) =>
        {
            _startSec = 0;
            _endSec = _durationSec;
            SyncTrimUi();
        };

        SetStartBtn.Click += (_, _) => { _startSec = Clamp(Player.Position.TotalSeconds, 0, _endSec - 0.05); SyncTrimUi(); };
        SetEndBtn.Click += (_, _) => { _endSec = Clamp(Player.Position.TotalSeconds, _startSec + 0.05, _durationSec); SyncTrimUi(); };

        StartBox.LostFocus += (_, _) => ApplyTextBoxes();
        EndBox.LostFocus += (_, _) => ApplyTextBoxes();
        StartBox.PreviewKeyDown += TrimTextBox_PreviewKeyDown;
        EndBox.PreviewKeyDown += TrimTextBox_PreviewKeyDown;

        StartThumb.DragDelta += StartThumb_DragDelta;
        EndThumb.DragDelta += EndThumb_DragDelta;
        StartThumb.PreviewKeyDown += TrimThumb_PreviewKeyDown;
        EndThumb.PreviewKeyDown += TrimThumb_PreviewKeyDown;
        RangeCanvas.SizeChanged += (_, _) => SyncTrimUi();

        TrimCopyBtn.Click += async (_, _) => await DoTrimCopyAsync(replaceOriginal: false);
        ReplaceBtn.Click += async (_, _) => await DoTrimCopyAsync(replaceOriginal: true);
        CancelExportBtn.Click += (_, _) => { try { _exportCts?.Cancel(); } catch { } };
        Discord10Btn.Click += async (_, _) => await DoDiscordExportAsync(10);
        Discord25Btn.Click += async (_, _) => await DoDiscordExportAsync(25);

        PreviewKeyDown += ClipEditorWindow_PreviewKeyDown;

        Closing += (_, _) => StopPlayback();
        Closed += (_, _) => StopPlayback();

        LoadFilmstrip();
        LoadVideo();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void SyncMaximizeButton()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry)FindResource(maximized ? "IcoRestore" : "IcoMaximize");
        string label = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeBtn, label);
        MaximizeBtn.ToolTip = maximized ? "Fenster wiederherstellen" : "Fenster maximieren";
    }

    private void StopPlayback()
    {
        try { _timer?.Stop(); } catch { }
        try { Player.Stop(); } catch { }
        try { Player.Source = null; } catch { }
        _isPlaying = false;
    }

    private void ClipEditorWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (IsTextBoxFocused()) return;

        if (e.Key == Key.Escape && _exportCts != null)
        {
            try { _exportCts.Cancel(); } catch { }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space || e.Key == Key.K)
        {
            TogglePlayPause();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.I)
        {
            _startSec = Clamp(Player.Position.TotalSeconds, 0, _endSec - 0.05);
            SyncTrimUi();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.O)
        {
            _endSec = Clamp(Player.Position.TotalSeconds, _startSec + 0.05, _durationSec);
            SyncTrimUi();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.J || e.Key == Key.L)
        {
            double dir = e.Key == Key.L ? 1 : -1;
            double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.1 : 1.0 / 30.0;
            SeekTo(Player.Position.TotalSeconds + dir * step);
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.Left || e.Key == Key.Right) &&
            !VolumeSlider.IsKeyboardFocusWithin &&
            !StartThumb.IsKeyboardFocusWithin && !EndThumb.IsKeyboardFocusWithin)
        {
            double step = (Keyboard.Modifiers & ModifierKeys.Control) != 0 ? 10
                : (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1
                : 5;
            double direction = e.Key == Key.Right ? 1 : -1;
            SeekTo(Player.Position.TotalSeconds + direction * step);
            e.Handled = true;
        }
    }

    private bool IsTextBoxFocused() => System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.TextBox;

    private void TrimTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyTextBoxes();
        if (sender == StartBox) StartThumb.Focus();
        else EndThumb.Focus();
        e.Handled = true;
    }

    private void LoadVideo()
    {
        try
        {
            Player.Source = new Uri(_inputPath);
            Player.Position = TimeSpan.Zero;
            Player.Play();
            _isPlaying = true;
            SetPlayIcon(true);
            _timer.Start();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Video konnte nicht geladen werden: {ex.Message}";
        }
    }

    private void LoadFilmstrip()
    {
        try
        {
            var info = ThumbnailService.GetPaths(_inputPath);
            if (File.Exists(info.SpritePath))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(info.SpritePath, UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                FilmstripImage.Source = bmp;
            }
        }
        catch { }
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        _durationSec = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (_durationSec <= 0.1) _durationSec = 30;
        _startSec = 0;
        _endSec = _durationSec;
        SyncTrimUi();
        SyncPositionFromPlayer();
    }

    private void TogglePlayPause()
    {
        if (_isPlaying)
        {
            Player.Pause();
            _isPlaying = false;
            SetPlayIcon(false);
        }
        else
        {
            if (Player.Position.TotalSeconds >= _durationSec - 0.05)
                Player.Position = TimeSpan.FromSeconds(_startSec);
            Player.Play();
            _isPlaying = true;
            SetPlayIcon(true);
        }
    }

    private void SeekTo(double sec)
    {
        sec = Clamp(sec, 0, _durationSec);
        Player.Position = TimeSpan.FromSeconds(sec);
        SyncPositionFromPlayer();
    }

    private void SyncPositionFromPlayer()
    {
        double pos = Player.Position.TotalSeconds;
        CurrentTimeText.Text = Fmt(pos);
        DurationText.Text = Fmt(_durationSec);
        SyncPlayheadPosition(pos);

        // Keep playback inside selected range for preview convenience.
        if (_isPlaying && pos > _endSec)
        {
            Player.Position = TimeSpan.FromSeconds(_startSec);
        }
    }

    private void SyncTrimUi()
    {
        _startSec = Clamp(_startSec, 0, Math.Max(0, _durationSec - 0.05));
        _endSec = Clamp(_endSec, _startSec + 0.05, _durationSec);
        StartBox.Text = _startSec.ToString("0.0", CultureInfo.InvariantCulture);
        EndBox.Text = _endSec.ToString("0.0", CultureInfo.InvariantCulture);
        SelectionText.Text = $"Selection: {Fmt(_startSec)}–{Fmt(_endSec)} · {Fmt(_endSec - _startSec)}";
        UpdateTimelineRuler();

        double w = RangeCanvas.ActualWidth;
        if (w < 10)
        {
            // Not laid out yet (common on first open) - retry after layout so the
            // timeline/handles never stay invisible at width 0.
            Dispatcher.BeginInvoke(new Action(SyncTrimUi), DispatcherPriority.Loaded);
            return;
        }
        double x1 = (_durationSec > 0 ? _startSec / _durationSec : 0) * w;
        double x2 = (_durationSec > 0 ? _endSec / _durationSec : 1) * w;
        Canvas.SetTop(StartThumb, 0);
        Canvas.SetTop(EndThumb, 0);
        Canvas.SetLeft(StartThumb, Clamp(x1 - StartThumb.Width / 2, 0, Math.Max(0, w - StartThumb.Width)));
        Canvas.SetLeft(EndThumb, Clamp(x2 - EndThumb.Width / 2, 0, Math.Max(0, w - EndThumb.Width)));
        Canvas.SetLeft(RangeHighlight, x1);
        RangeHighlight.Width = Math.Max(0, x2 - x1);

        LeftDim.Width = Math.Max(0, x1);
        Canvas.SetLeft(LeftDim, 0);
        RightDim.Width = Math.Max(0, w - x2);
        Canvas.SetLeft(RightDim, x2);
        SyncPlayheadPosition(Player.Position.TotalSeconds);
    }

    private void UpdateTimelineRuler()
    {
        double duration = Math.Max(0, _durationSec);
        Tick0.Text = Fmt(0);
        Tick1.Text = Fmt(duration * 0.25);
        Tick2.Text = Fmt(duration * 0.5);
        Tick3.Text = Fmt(duration * 0.75);
        Tick4.Text = Fmt(duration);
    }

    private void StartThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double w = Math.Max(1, RangeCanvas.ActualWidth);
        double x = Canvas.GetLeft(StartThumb) + StartThumb.Width / 2 + e.HorizontalChange;
        _startSec = Clamp((x / w) * _durationSec, 0, _endSec - 0.05);
        SyncTrimUi();
        SeekTo(_startSec);
    }

    private void EndThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double w = Math.Max(1, RangeCanvas.ActualWidth);
        double x = Canvas.GetLeft(EndThumb) + EndThumb.Width / 2 + e.HorizontalChange;
        _endSec = Clamp((x / w) * _durationSec, _startSec + 0.05, _durationSec);
        SyncTrimUi();
        SeekTo(_endSec);
    }

    private void TrimThumb_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;

        double step = (Keyboard.Modifiers & ModifierKeys.Control) != 0 ? 10
            : (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1
            : 5;
        double delta = e.Key == Key.Right ? step : -step;

        if (sender == StartThumb)
        {
            _startSec = Clamp(_startSec + delta, 0, _endSec - 0.05);
            SyncTrimUi();
            SeekTo(_startSec);
        }
        else
        {
            _endSec = Clamp(_endSec + delta, _startSec + 0.05, _durationSec);
            SyncTrimUi();
            SeekTo(_endSec);
        }
        e.Handled = true;
    }

    private void SyncPlayheadPosition(double positionSec)
    {
        double w = RangeCanvas.ActualWidth;
        if (w <= 0) return;

        double x = (_durationSec > 0 ? Clamp(positionSec / _durationSec, 0, 1) : 0) * w;
        Canvas.SetLeft(PlayheadLine,
            Clamp(x - PlayheadLine.Width / 2, 0, Math.Max(0, w - PlayheadLine.Width)));
    }

    private void ApplyTextBoxes()
    {
        if (double.TryParse(StartBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            _startSec = Clamp(s, 0, _durationSec);
        if (double.TryParse(EndBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var en))
            _endSec = Clamp(en, 0, _durationSec);
        if (_endSec <= _startSec) _endSec = Math.Min(_durationSec, _startSec + 0.1);
        SyncTrimUi();
    }

    private async Task DoTrimCopyAsync(bool replaceOriginal)
    {
        ApplyTextBoxes();
        if (replaceOriginal && !ConfirmReplaceOriginal()) return;
        bool precise = PreciseTrimCheck.IsChecked == true;
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;
        var progress = new Progress<double>(p =>
        {
            Dispatcher.Invoke(() => StatusText.Text = $"Exporting... {p * 100:0}% {(precise ? "(precise)" : "(fast copy)")}");
        });
        SetBusy(true, precise ? "Trimming clip (precise re-encode)..." : "Trimming clip (fast copy)...");

        try
        {
            string dir = _outputFolder;
            Directory.CreateDirectory(dir);
            string baseName = Path.GetFileNameWithoutExtension(_inputPath);
            double startSec = _startSec;
            double endSec = _endSec;
            Task<string?> RunTrim(string outPath) => precise
                ? ClipExportService.TrimPreciseAsync(_inputPath, startSec, endSec, outPath, progress, ct)
                : ClipExportService.TrimCopyAsync(_inputPath, startSec, endSec, outPath, progress, ct);

            if (replaceOriginal)
            {
                // Replace in place, next to the original clip (which may live in an older
                // output folder), and keep backup files out of the library's *.mp4 scan.
                string inputDir = Path.GetDirectoryName(_inputPath) ?? dir;
                Directory.CreateDirectory(inputDir);
                string tempOut = Path.Combine(inputDir, baseName + ".trim.tmp.mp4");
                var outPath = await Task.Run(() => RunTrim(tempOut), ct);
                if (outPath == null)
                {
                    try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                    StatusText.Text = ct.IsCancellationRequested ? "Export cancelled." : "Trim failed.";
                    return;
                }

                // Release file lock from player before replace.
                Player.Stop();
                Player.Source = null;
                await Task.Delay(150);

                string backup = Path.Combine(inputDir, baseName + ".trim.bak");
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                File.Move(_inputPath, backup);
                try
                {
                    File.Move(outPath, _inputPath);
                }
                catch
                {
                    // Restore the original if the second move fails, so the clip is never lost.
                    try { File.Move(backup, _inputPath); } catch { }
                    try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                    throw;
                }
                try { File.Delete(backup); } catch { }

                // refresh thumbs for original path
                await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(_inputPath));
                ClipSaved?.Invoke(_inputPath);
                StatusText.Text = "Original replaced.";
                ShowToastSafe("Clip trimmed", "Original was replaced.", false, true);
                Close();
            }
            else
            {
                string outName = $"{baseName}_trim_{DateTime.Now:HHmmss}.mp4";
                string outPath = Path.Combine(dir, outName);
                for (int i = 1; File.Exists(outPath); i++) outPath = Path.Combine(dir, $"{baseName}_trim_{DateTime.Now:HHmmss}_{i}.mp4");
                var result = await Task.Run(() => RunTrim(outPath), ct);
                if (result == null)
                {
                    try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                    StatusText.Text = ct.IsCancellationRequested ? "Export cancelled." : "Trim failed.";
                    return;
                }
                try { var meta = ClipMetadata.TryReadForVideo(_inputPath) ?? new ClipMetadata { Game = GameDetector.ResolveGameForClip(_inputPath), CreatedAt = DateTime.Now }; ClipMetadata.WriteForVideo(result, meta); } catch { }
                await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(result));
                ClipSaved?.Invoke(result);
                StatusText.Text = $"Saved: {Path.GetFileName(result)}";
                ShowToastSafe("Clip saved", $"{Fmt(_endSec - _startSec)} - trimmed", false, true);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Export cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private bool ConfirmReplaceOriginal()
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

        var root = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x16, 0x17)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x35)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(22)
        };

        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = "Replace original?",
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new System.Windows.Media.FontFamily("Inter, Inter Variable, Segoe UI Variable Display, Segoe UI")
        });
        content.Children.Add(new TextBlock
        {
            Text = "The selected range will replace the original file. This cannot be undone.",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA3, 0xA3, 0xA3)),
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 9, 0, 0),
            FontFamily = new System.Windows.Media.FontFamily("Inter, Inter Variable, Segoe UI Variable Text, Segoe UI")
        });

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0)
        };
        var cancel = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            Height = 36,
            MinWidth = 104,
            Margin = new Thickness(0, 0, 10, 0),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x28)),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xE8, 0xE8)),
            IsCancel = true
        };
        cancel.Click += (_, _) => dlg.DialogResult = false;
        var confirm = new System.Windows.Controls.Button
        {
            Content = "Replace original",
            Height = 36,
            MinWidth = 132,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0x4F, 0x56)),
            Foreground = System.Windows.Media.Brushes.White,
            IsDefault = true
        };
        confirm.Click += (_, _) => dlg.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        content.Children.Add(buttons);
        root.Child = content;
        dlg.Content = root;
        dlg.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) dlg.DialogResult = false;
            else if (e.Key == Key.Enter) dlg.DialogResult = true;
        };

        return dlg.ShowDialog() == true;
    }

    private async Task DoDiscordExportAsync(int targetMb)
    {
        ApplyTextBoxes();
        SetBusy(true, $"Exportiere für Discord (< {targetMb} MB)...");

        try
        {
            string dir = _outputFolder;
            Directory.CreateDirectory(dir);
            string baseName = Path.GetFileNameWithoutExtension(_inputPath);
            string outName = $"{baseName}_discord_{targetMb}mb_{DateTime.Now:HHmmss}.mp4";
            string outPath = Path.Combine(dir, outName);
            double startSec = _startSec;
            double endSec = _endSec;

            var result = await Task.Run(() => ClipExportService.ExportForDiscordAsync(_inputPath, startSec, endSec, targetMb, outPath));
            if (result == null)
            {
                StatusText.Text = "Discord export failed.";
                ShowToastSafe("Export failed", "FFmpeg could not export the clip.", false, false);
                return;
            }

                try { var meta = ClipMetadata.TryReadForVideo(_inputPath) ?? new ClipMetadata { Game = GameDetector.ResolveGameForClip(_inputPath), CreatedAt = DateTime.Now }; ClipMetadata.WriteForVideo(result, meta); } catch { }

            CopyFileToClipboard(result);
            await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(result));
            ClipSaved?.Invoke(result);

            StatusText.Text = $"Fertig: {Path.GetFileName(result)} ({new FileInfo(result).Length / 1024 / 1024:0.#} MB) – in Zwischenablage kopiert.";
            var parts = new List<ToastPart>
            {
                new($"Datei kopiert – einfach "),
                new("Ctrl", true), new("+"), new("V", true),
                new(" in Discord drücken")
            };
            ShowToastSafe($"Ready for Discord (< {targetMb} MB)", null, false, true, parts);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
            ShowToastSafe("Export failed", ex.Message, false, false);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ShowToastSafe(string title, string? sub, bool force, bool success, IReadOnlyList<ToastPart>? parts = null)
    {
        if (_toast == null) return;
        try
        {
            Dispatcher.Invoke(() =>
            {
                if (parts != null)
                    _toast.ShowToast(title, parts, _cfg, force, success);
                else
                    _toast.ShowToast(title, sub ?? "", _cfg, force, success);
            });
        }
        catch { }
    }

    private static void CopyFileToClipboard(string path)
    {
        try
        {
            var files = new StringCollection();
            files.Add(path);
            System.Windows.Clipboard.SetFileDropList(files);
        }
        catch { }
    }

    private void SetPlayIcon(bool playing)
    {
        PlayPauseIcon.Data = (Geometry)FindResource(playing ? "IcoPause" : "IcoPlay");
        PlayPauseIcon.Fill = System.Windows.Media.Brushes.White;
        string action = playing ? "Pause playback" : "Play";
        AutomationProperties.SetName(PlayPauseBtn, action);
    }

    private void UpdateMuteIcon()
    {
        bool muted = Player.Volume <= 0.001;
        MuteIcon.Data = (Geometry)FindResource(muted ? "IcoVolumeOff" : "IcoVolume");
        MuteIcon.Fill = System.Windows.Media.Brushes.Transparent;
        MuteIcon.Stroke = System.Windows.Media.Brushes.White;
        string action = muted ? "Ton einschalten" : "Ton stummschalten";
        MuteLabelText.Text = action;
        AutomationProperties.SetName(MuteBtn, action);
        VolumeValueText.Text = $"{Math.Round(VolumeSlider.Value * 100):0}%";
    }

    private void RangeCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Ignore drags on thumbs (they handle themselves).
        if (e.OriginalSource is DependencyObject d)
        {
            var cur = d;
            while (cur != null)
            {
                if (cur == StartThumb || cur == EndThumb) return;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }

        double w = Math.Max(1, RangeCanvas.ActualWidth);
        double x = e.GetPosition(RangeCanvas).X;
        double sec = Clamp((x / w) * _durationSec, 0, _durationSec);
        SeekTo(sec);
        e.Handled = true;
    }
    private void SetBusy(bool busy, string? status = null)
    {
        TrimCopyBtn.IsEnabled = !busy;
        ReplaceBtn.IsEnabled = !busy;
        Discord10Btn.IsEnabled = !busy;
        Discord25Btn.IsEnabled = !busy;
        StartThumb.IsEnabled = !busy;
        EndThumb.IsEnabled = !busy;
        StartBox.IsEnabled = !busy;
        EndBox.IsEnabled = !busy;
        SetStartBtn.IsEnabled = !busy;
        SetEndBtn.IsEnabled = !busy;
        ResetRangeBtn.IsEnabled = !busy;
        PreciseTrimCheck.IsEnabled = !busy;
        CancelExportBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (status != null) StatusText.Text = status;
        System.Windows.Input.Mouse.OverrideCursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));

    private static string Fmt(double sec)
    {
        if (sec < 0) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        int tenths = ts.Milliseconds / 100;
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}.{tenths}";
        return $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{tenths}";
    }
}






