using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace OpenReplay;

/// <summary>
/// Replay buffer: FFmpeg captures via Desktop Duplication (ddagrab/D3D11) or a selected window (gdigrab),
/// WASAPI loopback audio is piped to FFmpeg's stdin, optional mic via named pipe. GPU encoder writes 2s MP4
/// segments to a temp ring. Saving = stream-copy concat of the newest segments.
/// </summary>
public sealed class Recorder : IDisposable
{
    public const int SegmentSeconds = 2;
    private Process? _ffmpeg;
    private WasapiLoopbackCapture? _loopback;
    private WaveInEvent? _mic;
    private NamedPipeServerStream? _micPipe;
    private Task? _micConn;
    private string _micPipeName = "";
    private System.Threading.Timer? _pruneTimer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private CancellationTokenSource _lifetimeCts = new();
    private volatile bool _disposed;
    // Watchdog: monitors ffmpeg and auto-restarts when capture fails (e.g. DRM/content switch).
    private volatile bool _watchdogEnabled = true;
    private DateTime _lastRestartAttemptUtc = DateTime.MinValue;
    private DateTime _lastHealthySegmentUtc = DateTime.MinValue;
    private string _lastHealthySegmentPath = "";
    private string _lastSavedSegmentName = ""; // no overlap: next save starts after this segment
    private string _encoderFallbackNote = "";
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _protectedSegmentsGate = new();
    private readonly HashSet<string> _protectedSegments = new(StringComparer.OrdinalIgnoreCase);
    private string _segmentRunId = "";
    private const int WatchdogIntervalMs = 2000;
    private static readonly TimeSpan RestartBackoffMin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RestartBackoffMax = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);
    private TimeSpan _restartBackoff = RestartBackoffMin;
    private int _watchdogRunning; // 0/1 guard
    private int _restartInProgress; // 0/1 guard
    private Task? _watchdogTask;

    private readonly string _ffmpegLogPath;
    private readonly string _captureLogPath;
    public string SegmentDir { get; }
    public string? ActiveEncoder { get; private set; }
    internal string FfmpegExe { get; init; } = ResolveFfmpegPath();
    internal Func<ProcessStartInfo, Process?> ProcessFactory { get; init; } = static psi => Process.Start(psi);
    public bool IsRunning => !_disposed && _ffmpeg is { HasExited: false };
    public string LastStatus { get; private set; } = "";
    public string LastSaveError { get; private set; } = "";
    public string LastError => _lastFfmpegError;
    public event Action<string>? StatusChanged;

    public Recorder(string? segmentDirectory = null, string? ffmpegLogPath = null, string? captureLogPath = null)
    {
        SegmentDir = string.IsNullOrWhiteSpace(segmentDirectory)
            ? Path.Combine(Path.GetTempPath(), "OpenReplay", "segments")
            : Path.GetFullPath(segmentDirectory);
        _ffmpegLogPath = string.IsNullOrWhiteSpace(ffmpegLogPath) ? FfmpegLogPath : Path.GetFullPath(ffmpegLogPath);
        _captureLogPath = string.IsNullOrWhiteSpace(captureLogPath) ? CaptureLogPath : Path.GetFullPath(captureLogPath);
    }

    public static string FfmpegPath => ResolveFfmpegPath();
    private static string FfmpegLogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "ffmpeg_last.log");
    private static string CaptureLogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "capture.log");

    public static void AppendCaptureLog(string message)
        => AppendCaptureLog(CaptureLogPath, message);

    private static void AppendCaptureLog(string path, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            TrimLogIfTooLarge(path, 1024 * 1024, 256 * 1024);
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static void TrimLogIfTooLarge(string path, long maxBytes, long keepBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= maxBytes) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            long keep = Math.Min(keepBytes, fs.Length);
            fs.Seek(-keep, SeekOrigin.End);
            byte[] tail = new byte[keep];
            int read = fs.Read(tail, 0, tail.Length);
            fs.SetLength(0);
            fs.Position = 0;
            fs.Write(tail, 0, read);
        }
        catch { }
    }

    private static string? _ffmpegResolved;
    private static string ResolveFfmpegPath()
    {
        if (_ffmpegResolved != null) return _ffmpegResolved;
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return _ffmpegResolved = local;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "ffmpeg", "ffmpeg.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", "ffmpeg.exe"),
            @"C:\ffmpeg\bin\ffmpeg.exe",
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return _ffmpegResolved = c;

        // Fall back to PATH-resolved ffmpeg.
        try
        {
            var psi = new ProcessStartInfo("where", "ffmpeg") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using var p = Process.Start(psi);
            var line = p?.StandardOutput.ReadLine();
            p?.WaitForExit(1500);
            if (!string.IsNullOrWhiteSpace(line) && File.Exists(line.Trim())) return _ffmpegResolved = line.Trim();
        }
        catch { }

        return _ffmpegResolved = "ffmpeg";
    }

    private void Status(string s)
    {
        LastStatus = s ?? "";
        StatusChanged?.Invoke(LastStatus);
        try
        {
            if (s != null && (s.Contains("failed", StringComparison.OrdinalIgnoreCase) || s.Contains("Error", StringComparison.OrdinalIgnoreCase)))
                AppendCaptureLog(_captureLogPath, "STATUS: " + s);
        }
        catch { }
    }

    private double _sysGain = 1.0, _micGain = 1.0;
    private int _micDevice;
    private string _audioDeviceId = "";
    private string _lastFfmpegError = "";

    public async Task StartAsync(Config cfg)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StartCoreAsync(cfg, isRestart: false).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StartCoreAsync(Config cfg, bool isRestart)
    {
        if (_disposed) return;
        _sysGain = cfg.SysGain; _micGain = cfg.MicGain; _micDevice = cfg.MicDevice; _audioDeviceId = cfg.AudioDeviceId ?? "";
        StopInternalLocked();
        ResetLifetime();
        Directory.CreateDirectory(SegmentDir);
        _segmentRunId = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        if (!isRestart)
        {
            // Fresh start: keep recent completed segments for crash-restart recovery;
            // delete only stale segments outside the configured retention window.
            // (Watchdog recovery also keeps segments and uses a new run id.)
            try
            {
                int retention = Math.Max(60, cfg.BufferSeconds + 120);
                var cutoff = DateTime.UtcNow.AddSeconds(-retention);
                foreach (var f in Directory.EnumerateFiles(SegmentDir, "seg_*.mp4"))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Exists && fi.LastWriteTimeUtc < cutoff)
                            TryDeleteProtectedAware(f);
                    }
                    catch { }
                }
            }
            catch { }
            _lastSavedSegmentName = "";
        }
        else
        {
            AppendCaptureLog(_captureLogPath, "WATCHDOG: keeping existing segments for recovery (run " + _segmentRunId + ")");
        }
        _lastHealthySegmentUtc = DateTime.UtcNow;
        _lastHealthySegmentPath = "";
        _encoderFallbackNote = "";

        bool started = await TryStartWithCandidates(cfg, forceGdiDesktop: false).ConfigureAwait(false);

        // Desktop fallback: if ddagrab/GPU path fails, try universal gdigrab desktop capture.
        if (!started && !UseWindowCapture(cfg) && !_disposed)
        {
            Status("Desktop capture fallback (gdigrab)...");
            started = await TryStartWithCandidates(cfg, forceGdiDesktop: true).ConfigureAwait(false);
        }

        // Audio fallback: keep video capture running even if audio device is broken.
        if (!started && cfg.Audio && IsAudioUnavailableError(_lastFfmpegError) && !_disposed)
        {
            Status("Audio device unavailable - starting without system audio...");
            var noAudio = cfg.Clone();
            noAudio.Audio = false;
            started = await TryStartWithCandidates(noAudio, forceGdiDesktop: false).ConfigureAwait(false);
            if (!started && !UseWindowCapture(noAudio) && !_disposed)
                started = await TryStartWithCandidates(noAudio, forceGdiDesktop: true).ConfigureAwait(false);
                bool healthyNoAudio = await WaitForInitialOutputAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (!healthyNoAudio || _disposed)
                {
                    string reason = TrimStatus(!string.IsNullOrWhiteSpace(_lastFfmpegError) ? _lastFfmpegError : "ffmpeg exited before producing segments");
                    StopInternalLocked();
                    Status($"Capture failed: {reason}");
                    return;
                }
                try { Directory.CreateDirectory(noAudio.OutputFolder); } catch { }
                _pruneTimer = new System.Threading.Timer(_ => Prune(noAudio.BufferSeconds), null, 1000, 2000);
                EnsureWatchdog(noAudio);
                string target = CaptureTargetLabel(noAudio);
                _restartBackoff = RestartBackoffMin;
                string fallback = string.IsNullOrWhiteSpace(_encoderFallbackNote) ? "" : $" [{_encoderFallbackNote}]";
                Status($"? BUFFERING · {noAudio.Fps} FPS · {ActiveEncoder} · {noAudio.BitrateMbps} Mbps · {target} (no system audio){fallback}");
                return;
        }

        if (!started || _disposed)
        {
            StopInternalLocked();
            string ffmpegHint = File.Exists(FfmpegExe) ? "" : " (ffmpeg.exe not found)";
            string reason = TrimStatus(!string.IsNullOrWhiteSpace(_lastFfmpegError) ? _lastFfmpegError : "unknown error");
            string msg = $"Capture failed{ffmpegHint}: {reason}";
            AppendCaptureLog(_captureLogPath, (isRestart ? "RESTART FAILED: " : "START FAILED: ") + msg);
            Status(msg);
            return;
        }

        try { Directory.CreateDirectory(cfg.OutputFolder); } catch { }

        // Never report active unless ffmpeg is actually alive and producing output.
        bool healthy = await WaitForInitialOutputAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!healthy || _disposed)
        {
            string reason = TrimStatus(!string.IsNullOrWhiteSpace(_lastFfmpegError) ? _lastFfmpegError : "ffmpeg exited before producing segments");
            StopInternalLocked();
            string msg = $"Capture failed: {reason}";
            AppendCaptureLog(_captureLogPath, (isRestart ? "RESTART FAILED: " : "START FAILED: ") + msg);
            Status(msg);
            return;
        }

        _pruneTimer = new System.Threading.Timer(_ => Prune(cfg.BufferSeconds), null, 1000, 2000);
        EnsureWatchdog(cfg);
        _restartBackoff = RestartBackoffMin;
        string target2 = CaptureTargetLabel(cfg);
        string fallbackNote = string.IsNullOrWhiteSpace(_encoderFallbackNote) ? "" : $" [{_encoderFallbackNote}]";
        string ok = $"? BUFFERING · {cfg.Fps} FPS · {ActiveEncoder} · {cfg.BitrateMbps} Mbps · {target2}{fallbackNote}";
        AppendCaptureLog(_captureLogPath, (isRestart ? "RESTART OK: " : "START OK: ") + ok);
        Status(ok);
    }

    private void ResetLifetime()
    {
        try { _lifetimeCts.Cancel(); } catch { }
        try { _lifetimeCts.Dispose(); } catch { }
        _lifetimeCts = new CancellationTokenSource();
    }

    private async Task<bool> TryStartWithCandidates(Config cfg, bool forceGdiDesktop)
    {
        var candidates = await CandidateEncoders(cfg, forceGdiDesktop);
        foreach (var enc in candidates)
        {
            if (_disposed) return false;
            Status($"Starting capture ({enc}{(forceGdiDesktop ? ", gdigrab" : "")})...");
            try
            {
                if (await TryStart(cfg, enc, forceGdiDesktop)) return true;
            }
            catch (Exception ex)
            {
                _lastFfmpegError = $"{enc}: {ex.Message}";
            }
            StopInternal();
        }
        return false;
    }

    private static bool IsAudioUnavailableError(string? err)
{
    if (string.IsNullOrWhiteSpace(err)) return false;
    return err.Contains("Audio device unavailable", StringComparison.OrdinalIgnoreCase)
        || err.Contains("No audio endpoint", StringComparison.OrdinalIgnoreCase)
        || err.Contains("0x80070490", StringComparison.OrdinalIgnoreCase)
        || err.Contains("Element not found", StringComparison.OrdinalIgnoreCase);
}

private async Task<bool> WaitForInitialOutputAsync(TimeSpan timeout)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.Elapsed < timeout)
    {
        if (_disposed) return false;
        var ff = _ffmpeg;
        if (ff == null) return false;
        if (ff.HasExited) return false;

        // Healthy enough when ffmpeg is alive and has produced a segment/output.
        try
        {
            if (Directory.Exists(SegmentDir))
            {
                var any = Directory.EnumerateFiles(SegmentDir, "seg_*.mp4").FirstOrDefault();
                if (any != null)
                {
                    var fi = new FileInfo(any);
                    if (fi.Exists && fi.Length > 0)
                    {
                        _lastHealthySegmentUtc = DateTime.UtcNow;
                        _lastHealthySegmentPath = fi.FullName;
                        return true;
                    }
                }
            }
        }
        catch { }

        try { await Task.Delay(250).ConfigureAwait(false); } catch { return false; }
    }

    // No segment seen yet; only accept if ffmpeg is still alive (slow encoder/startup).
    var ffmpeg = _ffmpeg;
    return !_disposed && ffmpeg is { HasExited: false };
}

private static string CaptureTargetLabel(Config cfg)
{
    if (cfg.CaptureMode == CaptureMode.Window && !string.IsNullOrWhiteSpace(cfg.CaptureWindowTitle))
        return "Window: " + (cfg.CaptureWindowTitle.Length > 28 ? cfg.CaptureWindowTitle[..28] + "..." : cfg.CaptureWindowTitle);
    return cfg.CaptureMonitor > 0 ? $"Desktop (Monitor {cfg.CaptureMonitor})" : "Desktop";
}

private async Task<bool> TryStart(Config cfg, string encoder, bool forceGdiDesktop = false)
{
    var psi = new ProcessStartInfo(FfmpegExe)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardError = true,
    };
    if (cfg.Mic) // create the pipe before FFmpeg starts so its input open connects immediately
    {
        _micPipeName = "OpenReplayMic" + Environment.ProcessId;
        _micPipe = new NamedPipeServerStream(_micPipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _micConn = _micPipe.WaitForConnectionAsync();
    }
    var args = BuildArgs(cfg, encoder, forceGdiDesktop);
    foreach (var a in args) psi.ArgumentList.Add(a);

    string cmdLine = FfmpegExe + " " + string.Join(" ", args.Select(a => a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
    _lastFfmpegError = "";
    var stderrLines = new System.Collections.Generic.List<string>();
    var stderrDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    _ffmpeg = ProcessFactory(psi) ?? throw new InvalidOperationException("ffmpeg not found");
    ActiveEncoder = encoder;

    _ = Task.Run(() =>
    {
        try
        {
            string? line;
            while ((line = _ffmpeg?.StandardError.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                lock (stderrLines) stderrLines.Add(line.Trim());
            }
        }
        catch { }
        finally
        {
            try
            {
                string full;
                lock (stderrLines) full = string.Join(Environment.NewLine, stderrLines);
                string extracted = ExtractFfmpegError(stderrLines);
                if (!string.IsNullOrWhiteSpace(extracted))
                    _lastFfmpegError = extracted;
                WriteFfmpegLog("=== OpenReplay ffmpeg log ===" + Environment.NewLine
                    + "Time: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine
                    + "Encoder: " + encoder + (forceGdiDesktop ? " (gdigrab desktop fallback)" : "") + Environment.NewLine
                    + "Command:" + Environment.NewLine + cmdLine + Environment.NewLine + Environment.NewLine
                    + "=== STDERR ===" + Environment.NewLine + full + Environment.NewLine);
            }
            catch { }
            stderrDone.TrySetResult(true);
        }
    }); // drain stderr (blocking, no spin)

    if (cfg.Audio)
    {
        if (!StartLoopback(cfg))
        {
            try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(entireProcessTree: true); } catch { }
            await Task.WhenAny(stderrDone.Task, Task.Delay(1500));
            // Preserve the audio-device error (stderr drain may not produce a better one).
            if (string.IsNullOrWhiteSpace(_lastFfmpegError))
                _lastFfmpegError = "Audio device unavailable";
            AppendCaptureLog(_captureLogPath, "StartLoopback failed: " + _lastFfmpegError);
            return false;
        }
    }
    if (cfg.Mic) _ = StartMicAsync();

    // Validate: a segment should appear within ~6s and the process must stay alive.
    for (int i = 0; i < 12; i++)
    {
        try { await Task.Delay(500, _lifetimeCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        var ff = _ffmpeg;
        if (ff == null || ff.HasExited)
        {
            await Task.WhenAny(stderrDone.Task, Task.Delay(1500)).ConfigureAwait(false);
            return false;
        }
        if (Directory.EnumerateFiles(SegmentDir, "*.mp4").Any(f => new FileInfo(f).Length > 4096)) return true;
    }
    return _ffmpeg is { HasExited: false };
}

// Resolve the loopback device exactly once per use site through this helper, so
// probing (BuildArgs) and capture (StartLoopback) talk about the same device (#15).
// Returns false only when a *configured* device cannot be resolved; an empty id
// means "default endpoint" and succeeds with device == null.
private static bool TryResolveLoopbackDevice(string deviceId, out MMDevice? device)
{
    device = null;
    if (string.IsNullOrWhiteSpace(deviceId)) return true;
    try
    {
        using var en = new MMDeviceEnumerator();
        device = en.GetDevice(deviceId);
        return device != null;
    }
    catch { return false; }
}

private bool StartLoopback(Config cfg)
{
    try
    {
        bool configured = !string.IsNullOrWhiteSpace(cfg.AudioDeviceId);
        if (!TryResolveLoopbackDevice(cfg.AudioDeviceId ?? "", out var device))
        {
            // Never silently fall back to the default endpoint here: ffmpeg was
            // already told the probed format of the configured device, so capturing
            // from a different endpoint would corrupt the raw pipe audio (#15).
            _lastFfmpegError = $"Audio device unavailable (configured device not found): {cfg.AudioDeviceId}";
            AppendCaptureLog(_captureLogPath, "StartLoopback: configured device unresolvable; failing attempt instead of falling back to default endpoint: " + cfg.AudioDeviceId);
            return false;
        }

        try
        {
            _loopback = device != null ? new WasapiLoopbackCapture(device) : new WasapiLoopbackCapture();
        }
        catch when (configured)
        {
            _lastFfmpegError = $"Audio device unavailable (configured device failed to start): {cfg.AudioDeviceId}";
            AppendCaptureLog(_captureLogPath, "StartLoopback: configured device failed to start; failing attempt instead of falling back to default endpoint: " + cfg.AudioDeviceId);
            return false;
        }

        var wf = _loopback.WaveFormat;
        // FFmpeg's pipe input was declared with the probed format in BuildArgs.
        // If the actual capture format differs (device changed/default switched),
        // fail this attempt (StartAsync retries without system audio) instead of
        // feeding misinterpreted bytes that pitch-shift/corrupt the recording.
        bool actualFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat;
        if (wf.SampleRate != _audioRate || wf.Channels != _audioCh || actualFloat != _audioFloat)
        {
            _lastFfmpegError = $"Audio format mismatch: ffmpeg expects {_audioRate} Hz/{_audioCh}ch, capture delivers {wf.SampleRate} Hz/{wf.Channels}ch";
            AppendCaptureLog(_captureLogPath, "StartLoopback: format mismatch, failing attempt: " + _lastFfmpegError);
            try { _loopback.Dispose(); } catch { }
            _loopback = null;
            return false;
        }
        _audioFloat = actualFloat;
        _audioRate = wf.SampleRate;
        _audioCh = wf.Channels;

        _loopback.DataAvailable += (_, e) =>
        {
            try
            {
                if (e.BytesRecorded <= 0) return;
                if (_sysGain != 1.0) ApplyGain(e.Buffer.AsSpan(0, e.BytesRecorded), _sysGain, _audioFloat);
                lock (_gate)
                {
                    var ff = _ffmpeg;
                    if (ff == null || ff.HasExited) return;
                    ff.StandardInput.BaseStream.Write(e.Buffer, 0, e.BytesRecorded);
                    ff.StandardInput.BaseStream.Flush();
                }
            }
            catch { /* pipe closed / ffmpeg exit / device glitch */ }
        };
        _loopback.RecordingStopped += (_, e) =>
        {
            try
            {
                if (e.Exception != null)
                    AppendCaptureLog(_captureLogPath, "Loopback stopped with error: " + e.Exception.Message);
                else
                    AppendCaptureLog(_captureLogPath, "Loopback stopped.");
            }
            catch { }
        };
        _loopback.StartRecording();
        return true;
    }
    catch (Exception ex)
    {
        try { _loopback?.Dispose(); } catch { }
        _loopback = null;
        _lastFfmpegError = "Audio device unavailable: " + ex.Message;
        return false;
    }
}

private async Task StartMicAsync()
{
    try
    {
        var conn = _micConn;
        if (conn != null)
            await conn.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (_disposed || _ffmpeg is not { HasExited: false }) return;
        int deviceNumber = Math.Clamp(_micDevice, 0, Math.Max(0, WaveIn.DeviceCount - 1));
        if (WaveIn.DeviceCount <= 0)
        {
            AppendCaptureLog(_captureLogPath, "StartMic: no microphone devices.");
            return;
        }
        _mic = new WaveInEvent { DeviceNumber = deviceNumber, BufferMilliseconds = 50 };
        _mic.DataAvailable += (_, e) =>
        {
            try
            {
                if (e.BytesRecorded <= 0) return;
                if (_micGain != 1.0) ApplyGain(e.Buffer.AsSpan(0, e.BytesRecorded), _micGain, _micFloat);
                _micPipe?.Write(e.Buffer, 0, e.BytesRecorded);
            }
            catch { /* pipe closed / ffmpeg exit */ }
        };
        _mic.RecordingStopped += (_, e) =>
        {
            try
            {
                if (e.Exception != null)
                    AppendCaptureLog(_captureLogPath, "Mic stopped with error: " + e.Exception.Message);
                else
                    AppendCaptureLog(_captureLogPath, "Mic stopped.");
            }
            catch { }
        };
        _mic.StartRecording();
    }
    catch (Exception ex)
    {
        AppendCaptureLog(_captureLogPath, "StartMic failed: " + ex.Message);
        try { _mic?.Dispose(); } catch { }
        _mic = null;
    }
}

private bool _micFloat; private int _micRate = 44100, _micCh = 1;
private void ProbeMic()
{
    try
    {
        using var c = new WaveInEvent { DeviceNumber = Math.Clamp(_micDevice, 0, Math.Max(0, WaveIn.DeviceCount - 1)) };
        _micFloat = c.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat;
        _micRate = c.WaveFormat.SampleRate; _micCh = c.WaveFormat.Channels;
    }
    catch { }
}

// Audio format note: BuildArgs declares raw f32le/s16le matching the WASAPI mix format.
private bool _audioFloat = true; private int _audioRate = 48000, _audioCh = 2;
private void ProbeAudio()
{
    try
    {
        // Same resolution path as StartLoopback (#15): probe and capture must
        // describe the same endpoint. If a configured device is unresolvable we
        // keep the defaults here, and StartLoopback fails the attempt cleanly
        // (retry without system audio) instead of swapping endpoints silently.
        if (!TryResolveLoopbackDevice(_audioDeviceId ?? "", out var device))
        {
            AppendCaptureLog(_captureLogPath, "ProbeAudio: configured device unresolvable: " + _audioDeviceId);
            return;
        }
        using var c = device != null ? new WasapiLoopbackCapture(device) : new WasapiLoopbackCapture();
        _audioFloat = c.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat;
        _audioRate = c.WaveFormat.SampleRate; _audioCh = c.WaveFormat.Channels;
    }
    catch { }
}

private static bool UseWindowCapture(Config cfg) =>
    cfg.CaptureMode == CaptureMode.Window && !string.IsNullOrWhiteSpace(cfg.CaptureWindowTitle);

private List<string> BuildArgs(Config cfg, string encoder, bool forceGdiDesktop = false)
{
    ProbeAudio();
    if (cfg.Mic) ProbeMic();
    bool window = UseWindowCapture(cfg);
    bool gdiDesktop = !window && forceGdiDesktop;
    bool native = string.Equals(cfg.Resolution, "Native", StringComparison.OrdinalIgnoreCase);
    string scale = native
        ? $"fps={cfg.Fps}"
        : $"scale={cfg.Resolution.Replace('x', ':')}:force_original_aspect_ratio=decrease,pad={cfg.Resolution.Replace('x', ':')}:(ow-iw)/2:(oh-ih)/2,fps={cfg.Fps}";
    string vf = (window || gdiDesktop)
        ? encoder switch
        {
            "h264_nvenc" => $"{scale},format=nv12",
            "h264_amf" => $"{scale},format=nv12",
            "h264_qsv" => $"{scale},format=nv12",
            _ => $"{scale},format=yuv420p",
        }
        : encoder switch
        {
            // Desktop Duplication (ddagrab) outputs D3D11 frames. We keep the filter
            // minimal: download only when needed and avoid extra scaling in native mode.
            "h264_nvenc" => $"hwdownload,format=bgra,{scale},format=nv12",
            "h264_amf" => $"hwdownload,format=bgra,{scale},format=nv12",
            "h264_qsv" => $"hwdownload,format=bgra,{scale},format=nv12,hwupload",
            _ => $"hwdownload,format=bgr0,{scale},format=yuv420p",
        };
    string br = cfg.BitrateMbps.ToString();
    var args = new List<string>();
    if (!window && !gdiDesktop)
        args.AddRange(new[] { "-init_hw_device", "d3d11va=hw", "-filter_hw_device", "hw" });

    if (window)
    {
        args.AddRange(new[] { "-f", "gdigrab", "-framerate", cfg.Fps.ToString(), "-draw_mouse", "1", "-i", $"title={cfg.CaptureWindowTitle}" });
    }
    else if (gdiDesktop)
    {
        // Universal fallback: works on every Windows PC (no ddagrab/GPU filter dependency).
        args.AddRange(new[] { "-f", "gdigrab", "-framerate", cfg.Fps.ToString(), "-draw_mouse", "1", "-i", "desktop" });
    }
    else
    {
        string ddagrab = $"ddagrab=framerate={cfg.Fps}:draw_mouse=1";
        if (cfg.CaptureMonitor > 0) ddagrab += $":output_idx={cfg.CaptureMonitor}";
        args.AddRange(new[] { "-f", "lavfi", "-i", ddagrab });
    }

    if (cfg.Audio)
        args.AddRange(new[] { "-thread_queue_size", "512", "-f", _audioFloat ? "f32le" : "s16le", "-ar", _audioRate.ToString(), "-ac", _audioCh.ToString(), "-i", "pipe:0" });
    if (cfg.Mic)
        args.AddRange(new[] { "-thread_queue_size", "512", "-f", _micFloat ? "f32le" : "s16le", "-ar", _micRate.ToString(), "-ac", _micCh.ToString(), "-i", $@"\\.\pipe\{_micPipeName}" });

    int sysIdx = cfg.Audio ? 1 : -1, micIdx = cfg.Mic ? (cfg.Audio ? 2 : 1) : -1;
    bool separateTracks = cfg.AudioTrackMode == AudioTrackMode.SeparateTracks && cfg.Audio && cfg.Mic;
    if (separateTracks)
    {
        args.AddRange(new[] { "-filter_complex", $"[0:v]{vf}[v]", "-map", "[v]", "-map", $"{sysIdx}:a", "-map", $"{micIdx}:a" });
        args.AddRange(new[] { "-metadata:s:a:0", "title=System Audio", "-metadata:s:a:1", "title=Microphone" });
    }
    else if (cfg.Mic)
    {
        string fc = cfg.Audio
            ? $"[0:v]{vf}[v];[{sysIdx}:a]aresample=async=1:first_pts=0[asys];[{micIdx}:a]aresample=async=1:first_pts=0[amic];[asys][amic]amix=inputs=2:duration=longest:normalize=0:dropout_transition=2[aout]"
            : $"[0:v]{vf}[v];[{micIdx}:a]aresample=async=1:first_pts=0[aout]";
        args.AddRange(new[] { "-filter_complex", fc, "-map", "[v]", "-map", "[aout]" });
    }
    else
    {
        if (cfg.Audio)
        {
            args.AddRange(new[] { "-filter_complex", $"[0:v]{vf}[v];[{sysIdx}:a]aresample=async=1:first_pts=0[aout]", "-map", "[v]", "-map", "[aout]" });
        }
        else
        {
            args.AddRange(new[] { "-vf", vf });
            if (encoder == "libx264") args.AddRange(new[] { "-pix_fmt", "yuv420p" });
        }
    }
    args.AddRange(new[] { "-g", (cfg.Fps * SegmentSeconds).ToString(), "-keyint_min", (cfg.Fps * SegmentSeconds).ToString() });
    var preset = NormalizePreset(cfg.QualityPreset);
    args.AddRange(encoder == "h264_nvenc"
        ? new[] { "-c:v", "h264_nvenc", "-preset", preset switch { "LowOverhead" => "p2", "HighQuality" => "p5", "MaxQuality" => "p6", _ => "p4" }, "-rc", "vbr", "-b:v", br + "M", "-maxrate", br + "M", "-bufsize", (cfg.BitrateMbps * 2) + "M" }
        : encoder == "h264_amf"
        ? new[] { "-c:v", "h264_amf", "-quality", preset switch { "LowOverhead" => "speed", "HighQuality" => "quality", "MaxQuality" => "quality", _ => "balanced" }, "-rc", "vbr_peak", "-b:v", br + "M", "-maxrate", br + "M" }
        : encoder == "h264_qsv"
        ? new[] { "-c:v", "h264_qsv", "-preset", preset switch { "LowOverhead" => "veryfast", "HighQuality" => "slow", "MaxQuality" => "slower", _ => "medium" }, "-b:v", br + "M", "-maxrate", br + "M" }
        : new[] { "-c:v", "libx264", "-preset", preset switch { "LowOverhead" => "ultrafast", "HighQuality" => "medium", "MaxQuality" => "slow", _ => "veryfast" }, "-b:v", br + "M", "-maxrate", br + "M", "-bufsize", (cfg.BitrateMbps * 2) + "M", "-tune", "zerolatency" });
    if (cfg.Audio || cfg.Mic) args.AddRange(new[] { "-c:a", "aac", "-b:a", "160k", "-ar", "48000" });
    args.AddRange(new[]
    {
            "-f", "segment", "-segment_time", SegmentSeconds.ToString(), "-reset_timestamps", "1",
            "-segment_start_number", "0",
            Path.Combine(SegmentDir, $"seg_{(string.IsNullOrEmpty(_segmentRunId) ? "run" : _segmentRunId)}_%06d.mp4"),
        });
    return args;
}

internal sealed record EncoderProbeResult(string Encoder, bool Available, bool ProbeOk, string Reason);

private async Task<List<string>> CandidateEncoders(Config cfg, bool forceGdiDesktop)
{
    string[] wanted = GetPreferredEncoders(cfg, forceGdiDesktop);
    var results = new List<EncoderProbeResult>();
    var ffmpeg = string.IsNullOrWhiteSpace(FfmpegExe) ? FfmpegPath : FfmpegExe;

    HashSet<string> listed = await GetEncodersListedByFfmpegAsync(ffmpeg).ConfigureAwait(false);
    foreach (var enc in wanted.Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (!listed.Contains(enc))
        {
            results.Add(new EncoderProbeResult(enc, false, false, "Encoder not listed by ffmpeg"));
            continue;
        }
        var (ok, reason) = await ProbeEncoderAsync(ffmpeg, enc, cfg, forceGdiDesktop).ConfigureAwait(false);
        results.Add(new EncoderProbeResult(enc, true, ok, reason));
    }

    SaveEncoderDiagnostics(cfg, forceGdiDesktop, results);

    var usable = results.Where(r => r.ProbeOk).Select(r => r.Encoder).ToList();
    if (usable.Count == 0)
    {
        // libx264 is the final safety fallback even if probing failed oddly.
        if (listed.Contains("libx264")) usable.Add("libx264");
        else usable.Add("libx264");
    }

    // Never silently switch to software encoding.
    _encoderFallbackNote = "";
    bool wantedHardware = !string.Equals(cfg.Encoder, "libx264", StringComparison.OrdinalIgnoreCase);
    bool endedUpSoftwareOnly = usable.Count > 0 && usable.All(e => string.Equals(e, "libx264", StringComparison.OrdinalIgnoreCase));
    if (wantedHardware && endedUpSoftwareOnly)
    {
        var failed = results.Where(r => !string.Equals(r.Encoder, "libx264", StringComparison.OrdinalIgnoreCase) && !r.ProbeOk)
            .Select(r => $"{r.Encoder}: {r.Reason}")
            .FirstOrDefault() ?? "no hardware encoder available";
        _encoderFallbackNote = $"Software fallback (libx264): {failed}";
        Status($"Hardware encoder unavailable ({failed}) - using software encoder (libx264).");
        AppendCaptureLog(_captureLogPath, $"ENCODER FALLBACK: requested={cfg.Encoder} reason={failed}");
    }

    return usable;
}

internal static string[] GetPreferredEncoders(Config cfg, bool forceGdiDesktop)
{
    bool window = UseWindowCapture(cfg) || forceGdiDesktop;
    if (window)
    {
        return cfg.Encoder == "Auto"
            ? new[] { "libx264", "h264_nvenc", "h264_amf", "h264_qsv" }
            : new[] { cfg.Encoder, "libx264" };
    }

    return cfg.Encoder == "Auto"
        ? new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" }
        : new[] { cfg.Encoder, "libx264" };
}

private static async Task<HashSet<string>> GetEncodersListedByFfmpegAsync(string ffmpeg)
{
    var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    try
    {
        var psi = new ProcessStartInfo(ffmpeg, "-hide_banner -encoders")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var p = Process.Start(psi);
        if (p == null) return available;
        string txt = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        _ = await p.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await p.WaitForExitAsync().ConfigureAwait(false);
        foreach (var name in new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" })
            if (txt.Contains(name, StringComparison.OrdinalIgnoreCase)) available.Add(name);
    }
    catch { }
    return available;
}

internal static List<string> BuildEncoderProbeArgs(string encoder, string qualityPreset)
{
    // Real encoder initialization/encode test (no device capture). Produces null output.
    var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30", "-frames:v", "12", "-an" };
    var preset = NormalizePreset(qualityPreset);
    switch (encoder)
    {
        case "h264_nvenc":
            args.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-b:v", "2M", "-maxrate", "2M", "-bufsize", "4M", "-pix_fmt", "yuv420p" });
            break;
        case "h264_amf":
            args.AddRange(new[] { "-c:v", "h264_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", "2M", "-maxrate", "2M", "-pix_fmt", "yuv420p" });
            break;
        case "h264_qsv":
            args.AddRange(new[] { "-c:v", "h264_qsv", "-b:v", "2M", "-maxrate", "2M", "-pix_fmt", "nv12" });
            break;
        default:
            args.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-b:v", "2M", "-maxrate", "2M", "-bufsize", "4M", "-pix_fmt", "yuv420p" });
            break;
    }
    // apply preset intent for probe (keeps behavior representative)
    ApplyEncoderPresetArgs(args, encoder, preset);
    args.AddRange(new[] { "-f", "null", "-" });
    return args;
}

internal static string NormalizePreset(string? preset) => (preset ?? "").Trim() switch
{
    "LowOverhead" => "LowOverhead",
    "HighQuality" => "HighQuality",
    "MaxQuality" => "MaxQuality",
    "Custom" => "Custom",
    _ => "Balanced"
};

internal static void ApplyEncoderPresetArgs(List<string> args, string encoder, string preset)
{
    // Conservative presets to avoid unnecessary GPU/CPU load.
    void Set(string key, string value)
    {
        int i = args.IndexOf(key);
        if (i >= 0 && i + 1 < args.Count) args[i + 1] = value;
    }
    switch (encoder)
    {
        case "h264_nvenc":
            Set("-preset", preset switch { "LowOverhead" => "p2", "HighQuality" => "p5", "MaxQuality" => "p6", _ => "p4" });
            break;
        case "h264_amf":
            Set("-quality", preset switch { "LowOverhead" => "speed", "HighQuality" => "quality", "MaxQuality" => "quality", _ => "balanced" });
            break;
        case "h264_qsv":
            Set("-preset", preset switch { "LowOverhead" => "veryfast", "HighQuality" => "slow", "MaxQuality" => "slower", _ => "medium" });
            if (!args.Contains("-preset")) { args.InsertRange(args.Count - 2, new[] { "-preset", preset switch { "LowOverhead" => "veryfast", "HighQuality" => "slow", "MaxQuality" => "slower", _ => "medium" } }); }
            break;
        default:
            Set("-preset", preset switch { "LowOverhead" => "ultrafast", "HighQuality" => "medium", "MaxQuality" => "slow", _ => "veryfast" });
            break;
    }
}

private async Task<(bool Ok, string Reason)> ProbeEncoderAsync(string ffmpeg, string encoder, Config cfg, bool forceGdiDesktop)
{
    try
    {
        var psi = new ProcessStartInfo(ffmpeg)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in BuildEncoderProbeArgs(encoder, cfg.QualityPreset)) psi.ArgumentList.Add(a);
        using var p = ProcessFactory(psi);
        if (p == null) return (false, "ffmpeg process could not start");
        Task<string> stderrTask = p.StandardError.ReadToEndAsync();
        Task<string> stdoutTask = p.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            return (false, "probe timeout");
        }
        string err = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        if (p.ExitCode == 0) return (true, "ok");
        string reason = err.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "encoder init failed";
        if (reason.Length > 180) reason = reason[..180];
        return (false, reason);
    }
    catch (Exception ex)
    {
        return (false, ex.Message);
    }
}

private void SaveEncoderDiagnostics(Config cfg, bool forceGdiDesktop, List<EncoderProbeResult> results)
{
    try
    {
        Directory.CreateDirectory(Config.Dir);
        var payload = new
        {
            timeUtc = DateTime.UtcNow.ToString("O"),
            requested = cfg.Encoder,
            preset = cfg.QualityPreset,
            mode = cfg.CaptureMode.ToString(),
            fallbackDesktop = forceGdiDesktop,
            results = results.Select(r => new { r.Encoder, r.Available, r.ProbeOk, r.Reason }).ToArray()
        };
        File.WriteAllText(Path.Combine(Config.Dir, "encoder_diagnostics.json"), JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        AppendCaptureLog(_captureLogPath, "ENCODER PROBE: " + string.Join(" | ", results.Select(r => $"{r.Encoder}:{(r.ProbeOk ? "ok" : "fail")}:{r.Reason}")));
    }
    catch { }
}

private static void ApplyGain(Span<byte> buf, double gain, bool isFloat)
{
    if (isFloat)
    {
        var s = MemoryMarshal.Cast<byte, float>(buf);
        for (int i = 0; i < s.Length; i++) s[i] = Math.Clamp(s[i] * (float)gain, -1f, 1f);
    }
    else
    {
        var s = MemoryMarshal.Cast<byte, short>(buf);
        for (int i = 0; i < s.Length; i++) s[i] = (short)Math.Clamp(s[i] * gain, short.MinValue, short.MaxValue);
    }
}

private void Prune(int bufferSeconds)
{
    try
    {
        int keep = bufferSeconds / SegmentSeconds + 3;
        var files = Directory.GetFiles(SegmentDir, "seg_*.mp4");
        if (files.Length <= keep) return;
        Array.Sort(files, StringComparer.OrdinalIgnoreCase); // lexical == chronological (run id + seq)
        int deleteCount = files.Length - keep;
        for (int i = 0; i < deleteCount; i++)
        {
            var f = files[i];
            if (IsProtectedSegment(f)) continue; // currently being saved
            TryDelete(f);
        }
    }
    catch { }
}

internal static List<string> SelectSegmentsForSave(IEnumerable<string> segmentFiles, string? lastSavedSegmentName, int bufferSeconds, int segmentSeconds = SegmentSeconds)
{
    var files = segmentFiles
        .Where(f => f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
        .ToList();
    // Exclude newest (currently being written / still open).
    if (files.Count > 0) files.RemoveAt(files.Count - 1);
    if (files.Count == 0) return files;

    // Never mix segments from different ffmpeg runs (restarts/recovery). Mixing runs can
    // create timestamp discontinuities/corrupted concat output. Keep only the newest run.
    static string RunKey(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        // Format: seg_<runId>_<000001>  (runId may contain '-')
        if (!name.StartsWith("seg_", StringComparison.OrdinalIgnoreCase)) return "";
        int lastUnderscore = name.LastIndexOf('_');
        if (lastUnderscore <= 4) return "";
        return name.Substring(4, lastUnderscore - 4);
    }
    string newestRun = RunKey(files[^1]);
    if (!string.IsNullOrEmpty(newestRun))
        files = files.Where(f => string.Equals(RunKey(f), newestRun, StringComparison.OrdinalIgnoreCase)).ToList();

    if (!string.IsNullOrEmpty(lastSavedSegmentName))
    {
        string cutoff = lastSavedSegmentName;
        // Only apply cutoff when it belongs to the same run; otherwise ignore stale cutoff.
        if (string.IsNullOrEmpty(newestRun) || string.Equals(RunKey(lastSavedSegmentName), newestRun, StringComparison.OrdinalIgnoreCase))
            files = files.Where(f => string.Compare(Path.GetFileName(f), cutoff, StringComparison.OrdinalIgnoreCase) > 0).ToList();
    }
    int needed = Math.Max(1, (int)Math.Ceiling(bufferSeconds / (double)Math.Max(1, segmentSeconds)));
    if (files.Count > needed) files = files.TakeLast(needed).ToList();
    return files;
}

/// <summary>Concat the newest ring segments (stream copy) into OutputFolder. Returns final path or null.</summary>
public async Task<string?> SaveClipAsync(Config cfg, CancellationToken cancellationToken = default)
{
    try
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        LastSaveError = "Clip-Speichern abgebrochen.";
        return null;
    }
    try
    {
        return await SaveClipCoreAsync(cfg, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        LastSaveError = "Clip-Speichern abgebrochen.";
        return null;
    }
    finally
    {
        _saveGate.Release();
    }
}

private async Task<string?> SaveClipCoreAsync(Config cfg, CancellationToken cancellationToken)
{
    LastSaveError = "";
    if (_disposed)
    {
        LastSaveError = "Recorder is not active.";
        return null;
    }
    if (!IsRunning)
    {
        LastSaveError = "The replay buffer is not running.";
        return null;
    }
    if (!Directory.Exists(SegmentDir))
    {
        LastSaveError = "The replay buffer has no finished clips yet.";
        return null;
    }

    var files = SelectSegmentsForSave(Directory.EnumerateFiles(SegmentDir, "seg_*.mp4"), _lastSavedSegmentName, cfg.BufferSeconds, SegmentSeconds);
    if (files.Count == 0)
    {
        LastSaveError = string.IsNullOrEmpty(_lastSavedSegmentName)
            ? "Es gibt noch keine fertigen Videosegmente. Warte kurz und versuche es erneut."
            : "No new footage since the last saved clip. Wait a moment and try again.";
        return null;
    }

    long requiredBytes = 0;
    foreach (var f in files)
    {
        try { requiredBytes += new FileInfo(f).Length; } catch { }
    }
    // Keep a small reserve so Windows and other apps do not run out of space
    // mid-write. If the drive cannot be queried, allow the save as before.
    long reserveBytes = Math.Max(256L, (long)cfg.MinFreeDiskMb) * 1024L * 1024L;
    long freeBytes = ClipLibraryService.GetFreeBytes(cfg.OutputFolder);
    if (freeBytes >= 0 && freeBytes < requiredBytes + reserveBytes)
    {
        LastSaveError = $"Not enough free disk space: {(freeBytes / 1024.0 / 1024.0):0.#} MB free, about {((requiredBytes + reserveBytes) / 1024.0 / 1024.0):0.#} MB required (including reserve).";
        return null;
    }

    Directory.CreateDirectory(cfg.OutputFolder);
    string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss_fff");
    string finalPath = Path.Combine(cfg.OutputFolder, $"OpenReplay_{timestamp}.mp4");
    for (int suffix = 1; File.Exists(finalPath); suffix++)
        finalPath = Path.Combine(cfg.OutputFolder, $"OpenReplay_{timestamp}_{suffix}.mp4");
    string tmpPath = finalPath + ".tmp.mp4";
    string listPath = Path.Combine(SegmentDir, "concat.txt");
    File.WriteAllLines(listPath, files.Select(f => $"file '{f.Replace("'", "'\\''")}'"));

    var selected = files.ToArray();
    ProtectSegments(selected);
    try
    {
        var psi = new ProcessStartInfo(FfmpegExe)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", tmpPath }) psi.ArgumentList.Add(a);
        using var p = ProcessFactory(psi);
        if (p == null)
        {
            LastSaveError = "FFmpeg konnte nicht gestartet werden.";
            TryDelete(tmpPath);
            return null;
        }

        Task<string> stderrTask = p.StandardError.ReadToEndAsync(cancellationToken);
        _ = p.StandardOutput.ReadToEndAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(SaveTimeout);
        try
        {
            await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            TryDelete(tmpPath);
            LastSaveError = cancellationToken.IsCancellationRequested
                ? "Clip-Speichern abgebrochen."
                : "FFmpeg hat beim Zusammensetzen des Clips nicht rechtzeitig geantwortet.";
            return null;
        }

        string stderr = await stderrTask.ConfigureAwait(false);
        if (p.ExitCode != 0 || !File.Exists(tmpPath))
        {
            string errorLine = stderr
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault()?.Trim() ?? "";
            LastSaveError = string.IsNullOrWhiteSpace(errorLine)
                ? "FFmpeg konnte den Clip nicht zusammensetzen."
                : errorLine;
            TryDelete(tmpPath);
            return null;
        }

        try
        {
            File.Move(tmpPath, finalPath);
        }
        catch (Exception ex)
        {
            TryDelete(tmpPath);
            LastSaveError = "Clip konnte nicht finalisiert werden: " + ex.Message;
            return null;
        }
        _lastSavedSegmentName = Path.GetFileName(files[^1]);
        return finalPath;
    }
    finally
    {
        UnprotectSegments(selected);
    }
}

// --------- Device/window enumeration for UI ---------

public sealed record AudioDeviceInfo(string Id, string Name) { public override string ToString() => Name; }

public static List<AudioDeviceInfo> ListRenderDevices()
{
    var list = new List<AudioDeviceInfo> { new("", "Default (System)") };
    try
    {
        using var en = new MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try { list.Add(new AudioDeviceInfo(d.ID, d.FriendlyName)); } catch { }
        }
    }
    catch { }
    return list;
}

public static List<AudioDeviceInfo> ListMicDevices()
{
    var list = new List<AudioDeviceInfo>();
    try
    {
        for (int i = 0; i < WaveIn.DeviceCount; i++)
        {
            var caps = WaveIn.GetCapabilities(i);
            list.Add(new AudioDeviceInfo(i.ToString(), caps.ProductName));
        }
    }
    catch { }
    if (list.Count == 0) list.Add(new AudioDeviceInfo("0", "Default microphone"));
    return list;
}

public sealed record WindowInfo(string Title);

public static List<WindowInfo> ListWindows()
{
    var list = new List<WindowInfo>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    EnumWindows((hwnd, _) =>
    {
        if (!IsWindowVisible(hwnd)) return true;
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return true;
        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        string title = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(title)) return true;
        // skip our own/common shell windows noise
        if (string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase)) return true;
        if (seen.Add(title)) list.Add(new WindowInfo(title));
        return true;
    }, IntPtr.Zero);
    list.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
    return list;
}

private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
[DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
[DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
[DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);

public async Task StopAsync()
{
    // Interrupt any in-flight start waits before taking the gate.
    try { _lifetimeCts.Cancel(); } catch { }
    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
    try
    {
        await Task.Run(StopInternalLocked).ConfigureAwait(false);
    }
    finally
    {
        _lifecycleGate.Release();
    }
}

private void StopInternal() => StopInternalLocked();

private void StopInternalLocked()
{
    try { _lifetimeCts.Cancel(); } catch { }
    try { _pruneTimer?.Dispose(); } catch { }
    _pruneTimer = null;
    try { _mic?.StopRecording(); } catch { }
    try { _mic?.Dispose(); } catch { }
    _mic = null;
    try { _micPipe?.Dispose(); } catch { }
    _micPipe = null; _micConn = null;
    try { _loopback?.StopRecording(); } catch { }
    try { _loopback?.Dispose(); } catch { }
    _loopback = null;

    var ff = _ffmpeg;
    _ffmpeg = null;
    if (ff != null)
    {
        try
        {
            if (!ff.HasExited)
            {
                // Try graceful stop first (ffmpeg quits on 'q' stdin), then bounded kill.
                try { ff.StandardInput.WriteLine("q"); ff.StandardInput.Flush(); } catch { }
                if (!ff.WaitForExit((int)StopTimeout.TotalMilliseconds))
                {
                    try { ff.Kill(entireProcessTree: true); } catch { }
                    ff.WaitForExit(2000);
                }
            }
        }
        catch { try { ff.Kill(entireProcessTree: true); } catch { } }
        finally { try { ff.Dispose(); } catch { } }
    }
    ActiveEncoder = null;
}

private static void TryDelete(string f) { try { File.Delete(f); } catch { } }

private bool IsProtectedSegment(string path)
{
    lock (_protectedSegmentsGate) return _protectedSegments.Contains(path);
}

private void TryDeleteProtectedAware(string path)
{
    if (IsProtectedSegment(path)) return;
    TryDelete(path);
}

private void ProtectSegments(IEnumerable<string> paths)
{
    lock (_protectedSegmentsGate)
    {
        foreach (var p in paths) _protectedSegments.Add(p);
    }
}

private void UnprotectSegments(IEnumerable<string> paths)
{
    lock (_protectedSegmentsGate)
    {
        foreach (var p in paths) _protectedSegments.Remove(p);
    }
}

private void WriteFfmpegLog(string text)
{
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_ffmpegLogPath)!);
        File.WriteAllText(_ffmpegLogPath, text);
    }
    catch { }
}

private static string ExtractFfmpegError(System.Collections.Generic.List<string> lines)
{
    try
    {
        string[] all;
        lock (lines) all = lines.ToArray();
        if (all.Length == 0) return "";

        // Prefer explicit error lines; otherwise keep the tail (ffmpeg prints reason at end).
        var interesting = all.Where(l =>
            l.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("No such", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Cannot", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Permission", StringComparison.OrdinalIgnoreCase))
            .TakeLast(3)
            .ToList();

        var tail = (interesting.Count > 0 ? interesting : all.TakeLast(3)).ToList();
        return string.Join(" | ", tail);
    }
    catch { return ""; }
}

private static string TrimStatus(string s)
{
    if (string.IsNullOrWhiteSpace(s)) return s;
    s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
    return s.Length > 180 ? s[..180] + "..." : s;
}

// --------------------------------------------------------------
// Watchdog: monitors ffmpeg and segment freshness.
// Only ONE watchdog loop may run per Recorder instance.
// --------------------------------------------------------------
private void EnsureWatchdog(Config cfg)
{
    if (_disposed || !_watchdogEnabled) return;
    if (Interlocked.CompareExchange(ref _watchdogRunning, 1, 0) != 0) return;
    _watchdogTask = Task.Run(() => WatchdogLoop(cfg));
}

private async Task WatchdogLoop(Config cfg)
{
    try
    {
        while (!_disposed && _watchdogEnabled)
        {
            try
            {
                await Task.Delay(WatchdogIntervalMs, _lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }

            if (_disposed || !_watchdogEnabled) break;
            try
            {
                var ff = _ffmpeg;
                bool exited = ff is { HasExited: true };
                bool stalled = !exited && IsSegmentOutputStalled(DateTime.UtcNow, SegmentSeconds);
                if (!exited && !stalled) { _restartBackoff = RestartBackoffMin; continue; }

                if (DateTime.UtcNow - _lastRestartAttemptUtc < _restartBackoff) continue;
                if (Interlocked.CompareExchange(ref _restartInProgress, 1, 0) != 0) continue;
                try
                {
                    // Never fight a normal lifecycle transition.
                    if (!await _lifecycleGate.WaitAsync(0).ConfigureAwait(false)) continue;
                    try
                    {
                        if (_disposed || !_watchdogEnabled) break;
                        // State may have changed while waiting for gate.
                        ff = _ffmpeg;
                        exited = ff is { HasExited: true };
                        stalled = !exited && IsSegmentOutputStalled(DateTime.UtcNow, SegmentSeconds);
                        if (!exited && !stalled) { _restartBackoff = RestartBackoffMin; continue; }

                        _lastRestartAttemptUtc = DateTime.UtcNow;
                        string reason = exited ? "ffmpeg exited" : "segment output stalled";
                        AppendCaptureLog(_captureLogPath, "WATCHDOG: " + reason + ", restarting capture");
                        Status("Capture stopped - restarting...");
                        await StartCoreAsync(cfg, isRestart: true).ConfigureAwait(false);
                        if (IsRunning)
                            _restartBackoff = RestartBackoffMin;
                        else
                            _restartBackoff = TimeSpan.FromSeconds(Math.Min(_restartBackoff.TotalSeconds * 2, RestartBackoffMax.TotalSeconds));
                    }
                    finally
                    {
                        _lifecycleGate.Release();
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _restartInProgress, 0);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppendCaptureLog(_captureLogPath, "WATCHDOG restart failed: " + ex.Message);
                _restartBackoff = TimeSpan.FromSeconds(Math.Min(_restartBackoff.TotalSeconds * 2, RestartBackoffMax.TotalSeconds));
            }
        }
    }
    finally
    {
        Interlocked.Exchange(ref _watchdogRunning, 0);
    }
}

internal bool IsSegmentOutputStalled(DateTime nowUtc, int segmentSeconds)
{
    try
    {
        if (_ffmpeg is not { HasExited: false }) return false;
        var latest = GetLatestCompletedSegment();
        if (latest == null)
        {
            // No completed segment yet: allow startup grace.
            return (nowUtc - _lastHealthySegmentUtc) > TimeSpan.FromSeconds(Math.Max(10, segmentSeconds * 4));
        }

        if (!string.Equals(latest.FullName, _lastHealthySegmentPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastHealthySegmentPath = latest.FullName;
            _lastHealthySegmentUtc = nowUtc;
            return false;
        }

        return (nowUtc - _lastHealthySegmentUtc) > TimeSpan.FromSeconds(Math.Max(8, segmentSeconds * 3));
    }
    catch { return false; }
}

private FileInfo? GetLatestCompletedSegment()
{
    try
    {
        if (!Directory.Exists(SegmentDir)) return null;
        FileInfo? newest = null;
        foreach (var path in Directory.EnumerateFiles(SegmentDir, "seg_*.mp4"))
        {
            var fi = new FileInfo(path);
            if (newest == null || string.Compare(fi.Name, newest.Name, StringComparison.OrdinalIgnoreCase) > 0)
                newest = fi;
        }
        if (newest == null) return null;
        // newest file may still be open/current; use previous if available
        FileInfo? second = null;
        foreach (var path in Directory.EnumerateFiles(SegmentDir, "seg_*.mp4"))
        {
            var fi = new FileInfo(path);
            if (string.Equals(fi.Name, newest.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (second == null || string.Compare(fi.Name, second.Name, StringComparison.OrdinalIgnoreCase) > 0)
                second = fi;
        }
        var candidate = second ?? newest;
        return candidate.Exists && candidate.Length > 4096 ? candidate : null;
    }
    catch { return null; }
}

public void Dispose()
{
    if (_disposed) return;
    _disposed = true;
    _watchdogEnabled = false;
    try { _lifetimeCts.Cancel(); } catch { }
    bool got = false;
    try { got = _lifecycleGate.Wait(5000); }
    catch { }
    try { StopInternalLocked(); }
    finally { if (got) _lifecycleGate.Release(); }
    try { _lifecycleGate.Dispose(); } catch { }
    try { _lifetimeCts.Dispose(); } catch { }
}
}










