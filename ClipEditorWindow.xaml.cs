using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Windows;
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
    private bool _isDraggingPosition;
    private bool _isPlaying;
    private double _durationSec = 1;
    private double _startSec;
    private double _endSec;
    private bool _updating;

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

        TitleText.Text = $"Clip bearbeiten – {Path.GetFileName(inputPath)}";
        CloseBtn.Click += (_, _) => Close();
        CloseBtn.MouseEnter += (_, _) => { CloseBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC4, 0x2B, 0x1C)); CloseBtn.Foreground = System.Windows.Media.Brushes.White; };
        CloseBtn.MouseLeave += (_, _) => { CloseBtn.Background = System.Windows.Media.Brushes.Transparent; CloseBtn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF5)); };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => SyncPositionFromPlayer();

        Player.MediaOpened += Player_MediaOpened;
        Player.MediaEnded += (_, _) => { _isPlaying = false; SetPlayIcon(false); };

        PlayPauseBtn.Click += (_, _) => TogglePlayPause();
        Player.Volume = VolumeSlider.Value;
        VolumeSlider.ValueChanged += (_, _) => { Player.Volume = VolumeSlider.Value; UpdateMuteIcon(); };
        MuteBtn.Click += (_, _) =>
        {
            if (Player.Volume > 0.001) { VolumeSlider.Tag = VolumeSlider.Value; VolumeSlider.Value = 0; }
            else { VolumeSlider.Value = VolumeSlider.Tag is double d && d > 0.01 ? d : 0.8; }
        };
        RangeCanvas.MouseLeftButtonDown += RangeCanvas_MouseLeftButtonDown;
        PositionSlider.PreviewMouseDown += (_, _) => _isDraggingPosition = true;
        PositionSlider.PreviewMouseUp += (_, _) => { _isDraggingPosition = false; SeekTo(PositionSlider.Value); };
        PositionSlider.ValueChanged += (_, _) => { if (_isDraggingPosition) TimeText.Text = $"{Fmt(PositionSlider.Value)} / {Fmt(_durationSec)}"; };

        SetStartBtn.Click += (_, _) => { _startSec = Clamp(Player.Position.TotalSeconds, 0, _endSec - 0.05); SyncTrimUi(); };
        SetEndBtn.Click += (_, _) => { _endSec = Clamp(Player.Position.TotalSeconds, _startSec + 0.05, _durationSec); SyncTrimUi(); };

        StartBox.LostFocus += (_, _) => ApplyTextBoxes();
        EndBox.LostFocus += (_, _) => ApplyTextBoxes();

        StartThumb.DragDelta += StartThumb_DragDelta;
        EndThumb.DragDelta += EndThumb_DragDelta;
        RangeCanvas.SizeChanged += (_, _) => SyncTrimUi();

        TrimCopyBtn.Click += async (_, _) => await DoTrimCopyAsync(replaceOriginal: false);
        ReplaceBtn.Click += async (_, _) => await DoTrimCopyAsync(replaceOriginal: true);
        Discord10Btn.Click += async (_, _) => await DoDiscordExportAsync(10);
        Discord25Btn.Click += async (_, _) => await DoDiscordExportAsync(25);

        PreviewKeyDown += ClipEditorWindow_PreviewKeyDown;

        LoadFilmstrip();
        LoadVideo();
    }

    private void ClipEditorWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Space && !IsTextBoxFocused())
        {
            TogglePlayPause();
            e.Handled = true;
        }
    }

    private bool IsTextBoxFocused() => System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.TextBox;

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
        PositionSlider.Minimum = 0;
        PositionSlider.Maximum = _durationSec;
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
        if (_isDraggingPosition) return;
        double pos = Player.Position.TotalSeconds;
        _updating = true;
        PositionSlider.Value = Clamp(pos, 0, _durationSec);
        _updating = false;
        TimeText.Text = $"{Fmt(pos)} / {Fmt(_durationSec)}";

        // Keep playback inside selected range for preview convenience.
        if (_isPlaying && pos > _endSec)
        {
            Player.Position = TimeSpan.FromSeconds(_startSec);
        }
    }

    private void SyncTrimUi()
    {
        if (_updating) return;
        _updating = true;
        _startSec = Clamp(_startSec, 0, Math.Max(0, _durationSec - 0.05));
        _endSec = Clamp(_endSec, _startSec + 0.05, _durationSec);
        StartBox.Text = _startSec.ToString("0.0", CultureInfo.InvariantCulture);
        EndBox.Text = _endSec.ToString("0.0", CultureInfo.InvariantCulture);
        SelectionText.Text = $"Auswahl: {Fmt(_endSec - _startSec)} ({_startSec:0.0}s – {_endSec:0.0}s)";

        double w = Math.Max(0, RangeCanvas.ActualWidth);
        double x1 = (_durationSec > 0 ? _startSec / _durationSec : 0) * w;
        double x2 = (_durationSec > 0 ? _endSec / _durationSec : 1) * w;
        Canvas.SetLeft(StartThumb, Math.Max(0, x1 - 5));
        Canvas.SetLeft(EndThumb, Math.Max(0, x2 - 5));
        Canvas.SetLeft(RangeHighlight, x1);
        RangeHighlight.Width = Math.Max(0, x2 - x1);

        LeftDim.Width = Math.Max(0, x1);
        Canvas.SetLeft(LeftDim, 0);
        RightDim.Width = Math.Max(0, w - x2);
        Canvas.SetLeft(RightDim, x2);
        _updating = false;
    }

    private void StartThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double w = Math.Max(1, RangeCanvas.ActualWidth);
        double x = Canvas.GetLeft(StartThumb) + 5 + e.HorizontalChange;
        _startSec = Clamp((x / w) * _durationSec, 0, _endSec - 0.05);
        SyncTrimUi();
        SeekTo(_startSec);
    }

    private void EndThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double w = Math.Max(1, RangeCanvas.ActualWidth);
        double x = Canvas.GetLeft(EndThumb) + 5 + e.HorizontalChange;
        _endSec = Clamp((x / w) * _durationSec, _startSec + 0.05, _durationSec);
        SyncTrimUi();
        SeekTo(_endSec);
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
        SetBusy(true, "Trimme Clip (ohne Neukodieren)...");

        try
        {
            string dir = _outputFolder;
            Directory.CreateDirectory(dir);
            string baseName = Path.GetFileNameWithoutExtension(_inputPath);
            if (replaceOriginal)
            {
                string tempOut = Path.Combine(dir, baseName + ".trim.tmp.mp4");
                var outPath = await Task.Run(() => ClipExportService.TrimCopyAsync(_inputPath, _startSec, _endSec, tempOut));
                if (outPath == null) { StatusText.Text = "Trim fehlgeschlagen."; return; }

                // Release file lock from player before replace.
                Player.Stop();
                Player.Source = null;
                await Task.Delay(150);

                string backup = Path.Combine(dir, baseName + ".bak.mp4");
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                File.Move(_inputPath, backup);
                File.Move(outPath, _inputPath);
                try { File.Delete(backup); } catch { }

                // refresh thumbs for original path
                await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(_inputPath));
                ClipSaved?.Invoke(_inputPath);
                StatusText.Text = "Original ersetzt.";
                ShowToastSafe("Clip getrimmt", "Original wurde ersetzt.", false, true);
                Close();
            }
            else
            {
                string outName = $"{baseName}_trim_{DateTime.Now:HHmmss}.mp4";
                string outPath = Path.Combine(dir, outName);
                var result = await Task.Run(() => ClipExportService.TrimCopyAsync(_inputPath, _startSec, _endSec, outPath));
                try { var meta = ClipMetadata.TryReadForVideo(_inputPath) ?? new ClipMetadata { Game = GameDetector.ResolveGameForClip(_inputPath), CreatedAt = DateTime.Now }; ClipMetadata.WriteForVideo(result, meta); } catch { }
                if (result == null) { StatusText.Text = "Trim fehlgeschlagen."; return; }
                await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(result));
                ClipSaved?.Invoke(result);
                StatusText.Text = $"Gespeichert: {Path.GetFileName(result)}";
                ShowToastSafe("Clip gespeichert", $"{Fmt(_endSec - _startSec)} · getrimmt", false, true);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Fehler: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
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

            var result = await Task.Run(() => ClipExportService.ExportForDiscordAsync(_inputPath, _startSec, _endSec, targetMb, outPath));
            if (result == null)
            {
                StatusText.Text = "Discord-Export fehlgeschlagen.";
                ShowToastSafe("Export fehlgeschlagen", "FFmpeg konnte den Clip nicht exportieren.", false, false);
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
            ShowToastSafe($"Bereit für Discord (< {targetMb} MB)", null, false, true, parts);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Fehler: {ex.Message}";
            ShowToastSafe("Export fehlgeschlagen", ex.Message, false, false);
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
        // Play: triangle, Pause: two bars
        PlayPauseIcon.Data = Geometry.Parse(playing
            ? "M 2,1 H 5 V 13 H 2 Z M 9,1 H 12 V 13 H 9 Z"
            : "M 2,1 L 13,7 L 2,13 Z");
        PlayPauseIcon.Fill = System.Windows.Media.Brushes.White;
    }

    private void UpdateMuteIcon()
    {
        bool muted = Player.Volume <= 0.001;
        MuteIcon.Data = Geometry.Parse(muted
            ? "M 1,5 H 4 L 8,2 V 12 L 4,9 H 1 Z M 10,4 L 14,10 M 14,4 L 10,10"
            : "M 1,5 H 4 L 8,2 V 12 L 4,9 H 1 Z M 10,5 C 12,7 12,7 10,9 M 12.5,3.5 C 15,7 15,7 12.5,10.5");
        MuteIcon.Fill = muted ? System.Windows.Media.Brushes.Transparent : System.Windows.Media.Brushes.White;
        MuteIcon.Stroke = System.Windows.Media.Brushes.White;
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
        if (status != null) StatusText.Text = status;
        System.Windows.Input.Mouse.OverrideCursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));

    private static string Fmt(double sec)
    {
        if (sec < 0) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}";
    }
}






