using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Media;
using System.Windows;
using Forms = System.Windows.Forms;

namespace OpenReplay;

public partial class App : System.Windows.Application
{
    private Config _cfg = new();
    private Mutex? _singleInstanceMutex;
    private const string ActivateEventName = "OpenReplayActivateEvent";
    private EventWaitHandle? _activateEvent;
    private Recorder? _recorder;
    private HotkeyService? _hotkeys;
    private MainWindow? _main;
    private OverlayWindow? _overlay;
    private ToastWindow? _toast;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _pauseItem;
    private bool _paused, _exiting;
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private bool _startupToastShown;
    private string _lastStatus = "";

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation, uint processInformationLength, out uint returnLength);

    private static int? TryGetParentPid(Process p)
    {
        try
        {
            var info = new PROCESS_BASIC_INFORMATION();
            int status = NtQueryInformationProcess(p.Handle, 0, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf(info), out _);
            if (status != 0) return null;
            return info.InheritedFromUniqueProcessId.ToInt32();
        }
        catch { return null; }
    }

    private static void CleanupOrphanFfmpegProcesses()
    {
        try
        {
            var myId = Environment.ProcessId;
            var ffmpegPath = Recorder.FfmpegPath;
            foreach (var p in Process.GetProcessesByName("ffmpeg"))
            {
                try
                {
                    string path = "";
                    try { path = p.MainModule?.FileName ?? ""; } catch { path = ""; }
                    if (!string.IsNullOrWhiteSpace(ffmpegPath) && !string.IsNullOrWhiteSpace(path) &&
                        !string.Equals(path, ffmpegPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int? ppid = TryGetParentPid(p);
                    if (ppid == null) continue;
                    if (ppid == myId) continue;

                    // Only clean true orphans: ffmpeg whose parent process is gone.
                    // A live parent (PowerShell, another recorder, ...) owns the process;
                    // killing it would abort an unrelated job that happens to run the
                    // same ffmpeg.exe resolved from PATH.
                    bool parentAlive = false;
                    try
                    {
                        using var parent = Process.GetProcessById(ppid.Value);
                        parentAlive = !parent.HasExited;
                    }
                    catch { parentAlive = false; }
                    if (parentAlive) continue;

                    // Orphans are only ours when ffmpeg lives next to the app or in
                    // OpenReplay's own install/data folders. A shared PATH ffmpeg could
                    // belong to any other tool.
                    var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
                    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    bool ownedPath = path.StartsWith(appDir, StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith(Path.Combine(localAppData, "OpenReplay") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith(Path.Combine(localAppData, "Programs", "OpenReplay") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    if (!ownedPath) continue;

                    try { p.Kill(entireProcessTree: true); } catch { try { p.Kill(); } catch { } }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Keyboard focus stays visible: control styles use the KeyboardFocusVisual
        // ring from App.xaml instead of suppressing the focus indicator globally (#13).

        CleanupOrphanFfmpegProcesses();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, ex) => { Log(ex.Exception); ex.Handled = true; };

        _singleInstanceMutex = new Mutex(true, "OpenReplaySingleInstance", out bool createdNew);
        if (!createdNew)
        {
            // Tell the running instance to show its window, then exit.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
                    ev.Set();
                    break;
                }
                catch { Thread.Sleep(150); }
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        StartActivationListener();

        _cfg = Config.Load();
        _toast = new ToastWindow();
        _main = CreateMainWindow();
        _overlay = CreateOverlay();
        _hotkeys = new HotkeyService();
        _hotkeys.Pressed += id =>
        {
            if (id == HotkeyService.IdSave) _ = SaveClipFlow();
            else if (id == HotkeyService.IdOverlay) Dispatcher.Invoke(ToggleOverlay);
        };
        _hotkeys.RegisterAll(_cfg);
        NotifyHotkeyStatus();

        SetupTray();
        _ = Task.Run(() => RunStorageMaintenance());
        ApplyStartupWithWindows(_cfg.StartWithWindows);
        _recorder = new Recorder();
        _recorder.StatusChanged += s =>
        {
            if (_exiting) return;
            _lastStatus = s;
            Dispatcher.Invoke(() => { _main.SetStatus(s); _overlay.SetStatus(s); if (_tray != null) _tray.Text = $"OpenReplay - {s}"; });
        };
        if (_cfg.AutoStartRecording)
            _ = RestartRecorder();
        else
            _main.SetStatus("Recording paused");
        if (!_cfg.StartMinimized)
            _main.Show(); // flagship window on launch; closing hides to tray
        _overlay.FadeIn(); // show overlay so settings are immediately accessible
        _ = CheckForUpdatesOnStartupAsync();
    }

    private MainWindow CreateMainWindow()
    {
        var main = new MainWindow(_cfg);
        if (_toast != null) main.SetToast(_toast);
        main.SettingsChanged += () => _ = ApplySettings(restart: true);
        main.HotkeyChanged += () => _ = ApplySettings(restart: false);
        main.GlassChanged += () =>
        {
            _overlay?.ApplyGlassFromConfig();
            _toast?.ApplyGlassIntensity(_cfg);
        };
        main.SaveRequested += () => _ = SaveClipFlow();
        main.OverlayRequested += () => Dispatcher.Invoke(() =>
        {
            var overlay = EnsureOverlay();
            overlay.ShowOverlay();
            if (!string.IsNullOrWhiteSpace(_lastStatus)) overlay.SetStatus(_lastStatus);
            overlay.Activate();
        });
        main.RetryCaptureRequested += () => _ = StartBufferFromToastAsync();
        main.UpdateCheckRequested += () => _ = CheckForUpdatesAsync(manual: true);
        return main;
    }

    private OverlayWindow CreateOverlay()
    {
        var overlay = new OverlayWindow();
        overlay.Init(_cfg);
        overlay.SettingsChanged += () => _ = ApplySettings(restart: true);
        overlay.HotkeyChanged += () => _ = ApplySettings(restart: false);
        overlay.PersistOnly += () => _ = ApplySettings(restart: false);
        overlay.SaveRequested += () => _ = SaveClipFlow();
        overlay.RetryRequested += () => _ = StartBufferFromToastAsync();
        overlay.OpenSettingsRequested += () => Dispatcher.Invoke(() => EnsureMainWindow().ShowSettingsTab());
        return overlay;
    }

    // A WPF window that was really closed (Close()) can never be shown again -
    // Show()/Visibility then throws "…after a Window has been closed". The main
    // window normally only hides to the tray, but if it ever does get closed,
    // recreate it instead of crashing on the next tray/hotkey interaction.
    private MainWindow EnsureMainWindow()
    {
        if (_main == null || _main.HasBeenClosed) _main = CreateMainWindow();
        return _main;
    }

    private OverlayWindow EnsureOverlay()
    {
        if (_overlay == null || _overlay.HasBeenClosed) _overlay = CreateOverlay();
        return _overlay;
    }

    private void ShowMainWindow(bool refreshClips = true)
    {
        try
        {
            var main = EnsureMainWindow();
            if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            if (!main.IsVisible) main.Show();
            main.Activate();
            if (refreshClips) main.RefreshClips();
        }
        catch (InvalidOperationException ex) { Log(ex); }
    }

    private bool _updateBusy;

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8));
            if (_exiting || !_cfg.AutoUpdateEnabled) return;
            await CheckForUpdatesAsync(manual: false);
        }
        catch (Exception ex) { Log(ex); }
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        try
        {
            var info = await Updater.CheckAsync();
            if (info == null)
            {
                if (manual)
                    Dispatcher.Invoke(() => _toast?.ShowSuccess("Keine Updates", $"OpenReplay v{Updater.CurrentVersionString} ist aktuell.", _cfg, force: false));
                return;
            }

            Dispatcher.Invoke(() =>
            {
                string mb = info.Size > 0 ? $" ({info.Size / 1024.0 / 1024.0:0.#} MB)" : "";
                _toast?.ShowWarning(
                    $"Update verfügbar: v{info.VersionString}",
                    $"Neue Version für OpenReplay{mb}. Jetzt installieren und neu starten?",
                    _cfg, force: true,
                    action: new ToastAction("Jetzt aktualisieren",
                        () => InstallUpdateAsync(info), null),
                    durationMs: 20000);
            });
        }
        catch (Exception ex)
        {
            Log(ex);
            if (manual)
                Dispatcher.Invoke(() => _toast?.ShowError("Update check failed", ex.Message, _cfg, force: true));
        }
        finally { _updateBusy = false; }
    }

    private async Task InstallUpdateAsync(Updater.UpdateInfo info)
    {
        if (_exiting) return;
        try
        {
            Dispatcher.Invoke(() => _toast?.ShowSuccess("Update wird heruntergeladen…", $"OpenReplay v{info.VersionString}", _cfg, force: true, durationMs: 10000));

            string zipPath = await Updater.DownloadAsync(info);
            string stagingRoot = Updater.ExtractStaging(zipPath, info.VersionString);

            Updater.BeginInstallAndRelaunch(stagingRoot);
            Updater.Log("update staged, exiting for helper");

            await Task.Delay(800);
            Dispatcher.Invoke(ExitApp);
        }
        catch (Exception ex)
        {
            Log(ex);
            Updater.Log("install failed: " + ex);
            Dispatcher.Invoke(() => _toast?.ShowError("Update failed", ex.Message, _cfg, force: true, durationMs: 8000));
        }
    }

    private async Task ApplySettings(bool restart)
    {
        ApplyStartupWithWindows(_cfg.StartWithWindows);
        _cfg.Save();
        _main?.SyncFromConfig();
        _overlay?.SyncFromConfig(_cfg);
        _hotkeys?.RegisterAll(_cfg);
        NotifyHotkeyStatus();
        if (restart && !_paused) await RestartRecorder();
    }

    private void NotifyHotkeyStatus()
    {
        if (_hotkeys == null) return;
        _main?.SetHotkeyStatus(_hotkeys.LastStatus);

        try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }
        if (!_hotkeys.SaveHotkeyRegistered)
            _toast?.ShowError("Save hotkey unavailable", _hotkeys.SaveHotkeyError, _cfg, force: true, durationMs: 8000);
        else if (!_hotkeys.OverlayHotkeyRegistered)
            _toast?.ShowError("Overlay hotkey unavailable", _hotkeys.OverlayHotkeyError, _cfg, force: true, durationMs: 8000);
    }

    private async Task RestartRecorder()
    {
        if (!await _restartGate.WaitAsync(0)) return;
        try
        {
            _recorder?.Dispose();
            _recorder = new Recorder();
            _recorder.StatusChanged += s =>
            {
                if (_exiting) return;
                _lastStatus = s;
                Dispatcher.Invoke(() => { _main?.SetStatus(s); _overlay?.SetStatus(s); });
            };
            await _recorder.StartAsync(_cfg);
            _main?.RefreshClips();

            // If first start failed (e.g. ffmpeg/device hiccup), retry once automatically.
            if (_recorder?.IsRunning != true && !_exiting && !_paused)
            {
                await Task.Delay(800);
                if (!_exiting && !_paused)
                {
                    try { _recorder?.Dispose(); } catch { }
                    _recorder = new Recorder();
                    _recorder.StatusChanged += s2 =>
                    {
                        if (_exiting) return;
                        _lastStatus = s2;
                        if (s2.Contains("failed", StringComparison.OrdinalIgnoreCase) || s2.Contains("Error", StringComparison.OrdinalIgnoreCase))
                            Log(new InvalidOperationException(s2));
                        Dispatcher.Invoke(() => { _main?.SetStatus(s2); _overlay?.SetStatus(s2); });
                    };
                    await _recorder.StartAsync(_cfg);
                }
            }

            if (!_startupToastShown && _recorder?.IsRunning == true)
            {
                _startupToastShown = true;
                Dispatcher.Invoke(() => _toast?.ShowToast("OpenReplay bereit", ToastWindow.BuildHotkeyHint(_cfg), _cfg, force: false));
            }
        }
        catch (Exception ex) { Log(ex); _main?.SetStatus($"Error: {ex.Message}"); }
        finally { _restartGate.Release(); }
    }

    private void ShowBufferNotActiveToast(bool force)
    {
        IReadOnlyList<ToastPart>? hint = null;
        try
        {
            var parts = ToastWindow.HotkeyToParts(_cfg.OverlayHotkey);
            if (parts.Count > 0) hint = parts;
        }
        catch { }

        _toast?.ShowWarning(
            "Buffer ist aus",
            "Starte ihn, um Clips zu speichern.",
            _cfg,
            force: force,
            action: new ToastAction("Buffer starten", StartBufferFromToastAsync, hint),
            durationMs: 5000);
    }

        private async Task StartBufferFromToastAsync()
    {
        try
        {
            if (_paused)
            {
                _paused = false;
                if (_pauseItem != null) _pauseItem.Text = "Pause Capture";
            }

            if (_recorder == null || !_recorder.IsRunning)
            {
                await RestartRecorder();
            }

            // give the recorder a moment to report status
            await Task.Delay(350);

            if (_recorder?.IsRunning == true && !_paused)
            {
                Dispatcher.Invoke(() =>
                {
                    _toast?.ShowSuccess("Buffer running", "You can save clips now.", _cfg, force: true, durationMs: 2200);
                    if (_tray != null) _tray.Text = "OpenReplay";
                });
            }
            else
            {
                string reason = _recorder?.LastError ?? "";
                if (string.IsNullOrWhiteSpace(reason)) reason = _recorder?.LastStatus ?? "";
                if (string.IsNullOrWhiteSpace(reason)) reason = "Unbekannter Fehler";
                reason = TrimToastReason(reason);
                Dispatcher.Invoke(() =>
                    _toast?.ShowError("Start fehlgeschlagen", reason, _cfg, force: true, durationMs: 7000,
                        action: new ToastAction("Logs öffnen", () => { OpenCaptureLog(); return Task.CompletedTask; })));
            }
        }
        catch (Exception ex)
        {
            Log(ex);
            Recorder.AppendCaptureLog("StartBufferFromToastAsync exception: " + ex);
            Dispatcher.Invoke(() =>
                _toast?.ShowError("Start fehlgeschlagen", TrimToastReason(ex.Message), _cfg, force: true, durationMs: 7000,
                    action: new ToastAction("Logs öffnen", () => { OpenCaptureLog(); return Task.CompletedTask; })));
        }
    }

    private static string TrimToastReason(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "Unbekannter Fehler";
        s = s.Replace("Capture failed:", "", StringComparison.OrdinalIgnoreCase).Trim();
        s = s.Replace("Error:", "", StringComparison.OrdinalIgnoreCase).Trim();
        return s.Length > 140 ? s[..140] + "..." : s;
    }

    private static void OpenCaptureLog()
    {
        try
        {
            string log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "capture.log");
            string dir = Path.GetDirectoryName(log)!;
            Directory.CreateDirectory(dir);
            if (!File.Exists(log)) File.WriteAllText(log, "");
            Process.Start(new ProcessStartInfo("notepad.exe", log) { UseShellExecute = true });
        }
        catch { }
    }

    private int _saveRequestsInFlight;

    private async Task SaveClipFlow(bool forceToast = false)
    {
        var recorder = _recorder;
        if (recorder == null || _paused || !recorder.IsRunning)
        {
            Dispatcher.Invoke(() => ShowBufferNotActiveToast(forceToast));
            return;
        }

        // Support multiple/overlapping save requests without blocking recording or UI.
        // Recorder serializes actual concat work; no-overlap cutoff prevents duplicate clips.
        int inFlight = System.Threading.Interlocked.Increment(ref _saveRequestsInFlight);
        try
        {
            if (inFlight > 1)
                Dispatcher.Invoke(() => _toast?.ShowToast("Saving clip...", "Queued after the current save.", _cfg, force: false, success: true));

            var meta = GameDetector.CreateMetadataForCurrentForeground();
            var path = await recorder.SaveClipAsync(_cfg).ConfigureAwait(false);
            if (path != null)
            {
                try { ClipMetadata.WriteForVideo(path, meta); } catch { }
            }
            Dispatcher.Invoke(() =>
            {
                if (path != null)
                {
                    string res = _cfg.Resolution == "Native" ? "Native" : _cfg.Resolution.Replace("x", "x");
                    string gameLabel = string.IsNullOrWhiteSpace(meta.Game) ? "" : $" � {meta.Game}";
                    _toast?.ShowToast("Clip gespeichert", $"{_cfg.BufferSeconds}s � {res} {_cfg.Fps} FPS{gameLabel}", _cfg, force: forceToast, success: true);
                    if (_cfg.Sound) { try { SystemSounds.Asterisk.Play(); } catch { } }
                    _ = Task.Run(async () =>
                    {
                        try { await ThumbnailService.EnsureThumbnailsAsync(path); } catch { }
                        Dispatcher.Invoke(() => _main?.RefreshClips());
                    });
                    _main?.RefreshClips();
                }
                else
                {
                    string reason = string.IsNullOrWhiteSpace(recorder.LastSaveError)
                        ? "Der Buffer ist noch nicht bereit. Warte kurz und versuche es erneut."
                        : TrimToastReason(recorder.LastSaveError);
                    // "No new footage" is an expected outcome for rapid overlapping requests.
                    bool noNewFootage = reason.Contains("No new footage", StringComparison.OrdinalIgnoreCase);
                    if (noNewFootage)
                        _toast?.ShowWarning("No new clip", reason, _cfg, force: forceToast, durationMs: 2200);
                    else
                        _toast?.ShowError("Clip konnte nicht gespeichert werden", reason, _cfg, force: true, durationMs: 7000);
                    if (_cfg.Sound && !noNewFootage) { try { SystemSounds.Hand.Play(); } catch { } }
                }
            });
        }
        catch (Exception ex)
        {
            Log(ex);
            Dispatcher.Invoke(() =>
            {
                _toast?.ShowError("Clip speichern fehlgeschlagen", TrimToastReason(ex.Message), _cfg, force: true, durationMs: 7000);
                if (_cfg.Sound) { try { SystemSounds.Hand.Play(); } catch { } }
            });
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _saveRequestsInFlight);
        }
    }

    private void ToggleOverlay()
    {
        try { EnsureOverlay().ToggleFade(); }
        catch (InvalidOperationException ex) { Log(ex); }
    }

    private void SetupTray()
    {
        Icon icon;
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));
            if (res?.Stream != null)
                icon = new Icon(res.Stream);
            else
            {
                var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
                if (!File.Exists(icoPath)) icoPath = Path.Combine(AppContext.BaseDirectory, "icon.ico");
                icon = File.Exists(icoPath) ? new Icon(icoPath) : Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
            }
        }
        catch { icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application; }

        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("Open Settings / Clips");
        open.Click += (_, _) => { try { Dispatcher.Invoke(() => ShowMainWindow()); } catch (Exception ex) { Log(ex); } };
        var save = new Forms.ToolStripMenuItem("Save Clip Now");
        save.Click += (_, _) => _ = SaveClipFlow();
        _pauseItem = new Forms.ToolStripMenuItem("Pause Capture");
        _pauseItem.Click += async (_, _) =>
        {
            _paused = !_paused;
            _pauseItem!.Text = _paused ? "Resume Capture" : "Pause Capture";
            if (_paused)
            {
                _recorder?.Dispose(); _recorder = null;
                _lastStatus = "⏸ Paused";
                _main?.SetStatus(_lastStatus);
                _overlay?.SetStatus(_lastStatus);
                if (_tray != null) _tray.Text = "OpenReplay - Paused";
            }
            else await RestartRecorder();
        };
        var overlayItem = new Forms.ToolStripMenuItem("Toggle Overlay");
        overlayItem.Click += (_, _) => { try { Dispatcher.Invoke(ToggleOverlay); } catch (Exception ex) { Log(ex); } };
        var folder = new Forms.ToolStripMenuItem("Open Clips Folder");
        folder.Click += (_, _) => global::OpenReplay.MainWindow.OpenFolder(_cfg.OutputFolder);
        var updates = new Forms.ToolStripMenuItem("Check for Updates");
        updates.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);
        var exit = new Forms.ToolStripMenuItem("Exit");
        exit.Click += (_, _) => ExitApp();
        menu.Items.AddRange(new Forms.ToolStripItem[] { open, save, _pauseItem, overlayItem, folder, updates, exit });

        _tray = new Forms.NotifyIcon
        {
            Icon = icon, Text = "OpenReplay", Visible = true, ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => { try { Dispatcher.Invoke(() => ShowMainWindow()); } catch (Exception ex) { Log(ex); } };
        _tray.MouseClick += (_, me) =>
        {
            if (me.Button == Forms.MouseButtons.Left)
            {
                try { Dispatcher.Invoke(() => ShowMainWindow()); } catch (Exception ex) { Log(ex); }
            }
        };
    }

    private void StartActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            var handle = _activateEvent;
            _ = Task.Run(() =>
            {
                while (true)
                {
                    try { if (!handle.WaitOne()) break; } catch { break; }
                    if (_exiting) break;
                    try { Dispatcher.BeginInvoke(ActivateMainWindow); } catch { break; }
                }
            });
        }
        catch { }
    }

    private void ActivateMainWindow()
    {
        if (_main == null || _exiting) return;
        try
        {
            if (!_main.IsVisible) _main.Show();
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Activate();
            _main.Topmost = true;
            _main.Topmost = false;
            _main.Focus();
        }
        catch { }
    }

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { _cfg.Save(); } catch { }
        try { _recorder?.Dispose(); } catch { }   // kills FFmpeg process tree — no zombies
        try { _hotkeys?.Dispose(); } catch { }
        try { _tray!.Visible = false; _tray.Dispose(); } catch { }
        if (_main != null) { _main.ForceClose = true; _main.Close(); }
        Shutdown();
    }

    private static void ApplyStartupWithWindows(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true)
                         ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (key == null) return;
            const string name = "OpenReplay";
            if (enabled)
            {
                string exe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(name, "\"" + exe + "\"");
            }
            else
            {
                try { key.DeleteValue(name, false); } catch { }
            }
        }
        catch { /* optional */ }
    }

    private void RunStorageMaintenance()
    {
        try
        {
            // Recover/cleanup incomplete temp files (safe: only .tmp/concat temp patterns).
            ClipLibraryService.CleanupIncompleteFiles(_cfg.OutputFolder, minAge: TimeSpan.FromMinutes(2));
            ClipLibraryService.CleanupIncompleteFiles(Path.Combine(Path.GetTempPath(), "OpenReplay", "segments"), minAge: TimeSpan.FromMinutes(2));

            var stats = ClipLibraryService.GetStorageStats(_cfg.OutputFolder);
            if (_cfg.LowDiskSpaceWarningEnabled && stats.FreeBytes >= 0)
            {
                long minFree = Math.Max(256L, (long)_cfg.MinFreeDiskMb) * 1024L * 1024L;
                if (stats.FreeBytes < minFree)
                {
                    Dispatcher.Invoke(() => _toast?.ShowWarning("Low disk space",
                        $"Free: {stats.FreeBytes / 1024.0 / 1024.0 / 1024.0:0.#} GB. Recording/saving may fail.", _cfg, force: false, durationMs: 5000));
                }
            }

            // Optional retention: ONLY when explicitly enabled and configured by user.
            if (_cfg.RetentionEnabled)
            {
                new ClipLibraryService().ApplyRetention(_cfg.OutputFolder, _cfg);
            }
        }
        catch (Exception ex) { Log(ex); }
    }

    private async void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                // resume: restart capture after devices wake up
                await Task.Delay(1500);
                if (_exiting || _paused) return;
                await RestartRecorder();
                Dispatcher.Invoke(() => _toast?.ShowWarning("Capture resumed", "Recording was restarted after sleep/resume.", _cfg, force: false, durationMs: 2500));
            }
            else if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            {
                // suspend: nothing to do (ffmpeg may stop; watchdog/restart handles)
            }
        }
        catch (Exception ex) { Log(ex); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        try { _recorder?.Dispose(); } catch { }
        try { _hotkeys?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
        try { _activateEvent?.Set(); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;
        base.OnExit(e);
    }

    private static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Config.Dir);
            string path = Path.Combine(Config.Dir, "error.log");
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 1024 * 1024)
            {
                try
                {
                    string tail = File.ReadAllText(path);
                    if (tail.Length > 256 * 1024) tail = tail[^256000..];
                    File.WriteAllText(path, tail);
                }
                catch { }
            }
            File.AppendAllText(path, $"{DateTime.Now:O} {ex}\n");
        }
        catch { }
    }
}

















