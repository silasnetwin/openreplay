using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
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
    private volatile bool _disposed;
    // Watchdog: monitors ffmpeg and auto-restarts when capture fails (e.g. DRM/content switch).
    private volatile bool _watchdogEnabled = true;
    private DateTime _lastRestartAttempt = DateTime.MinValue;
    private const int WatchdogIntervalMs = 2000;
    private int _watchdogRunning; // 0/1 guard

    private readonly string _ffmpegLogPath;
    private readonly string _captureLogPath;
    public string SegmentDir { get; }
    public string? ActiveEncoder { get; private set; }
    public bool IsRunning => _ffmpeg is { HasExited: false };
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
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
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
        if (_disposed) return;
        _sysGain = cfg.SysGain; _micGain = cfg.MicGain; _micDevice = cfg.MicDevice; _audioDeviceId = cfg.AudioDeviceId ?? "";
        StopInternal();
        Directory.CreateDirectory(SegmentDir);
        foreach (var f in Directory.EnumerateFiles(SegmentDir)) TryDelete(f);

        // Microphone guard: a missing or invalid microphone device must not stop video capture.
        Config runCfg = cfg;
        string micNote = "";
        if (cfg.Mic && !MicrophoneAvailable(cfg.MicDevice, out int micCount))
        {
            string detail = micCount <= 0 ? "no microphone devices found" : $"device {cfg.MicDevice} not found (devices: {micCount})";
            AppendCaptureLog(_captureLogPath, "Mic unavailable: " + detail + "; starting without microphone");
            runCfg = cfg.Clone();
            runCfg.Mic = false;
            micNote = " (no microphone)";
        }

        bool started = await TryStartWithCandidates(runCfg, forceGdiDesktop: false);

        // Desktop fallback: if ddagrab/GPU path fails, try universal gdigrab desktop capture.
        if (!started && !UseWindowCapture(runCfg))
        {
            Status("Desktop capture fallback (gdigrab)...");
            started = await TryStartWithCandidates(runCfg, forceGdiDesktop: true);
        }

        // Audio fallback: keep video capture running even if audio device is broken.
        if (!started && runCfg.Audio && IsAudioUnavailableError(_lastFfmpegError))
        {
            Status("Audio device unavailable - starting without system audio...");
            var noAudio = runCfg.Clone();
            noAudio.Audio = false;
            started = await TryStartWithCandidates(noAudio, forceGdiDesktop: false);
            if (!started && !UseWindowCapture(noAudio))
                started = await TryStartWithCandidates(noAudio, forceGdiDesktop: true);
            if (started)
            {
                _pruneTimer = new System.Threading.Timer(_ => Prune(noAudio.BufferSeconds), null, 1000, 2000);
                EnsureWatchdog(noAudio);
                string target = CaptureTargetLabel(noAudio);
                Status($"● BUFFERING · {noAudio.Fps} FPS · {ActiveEncoder} · {noAudio.BitrateMbps} Mbps · {target} (no system audio){micNote}");
                return;
            }
        }

        if (!started)
        {
            string ffmpegHint = File.Exists(FfmpegPath) ? "" : " (ffmpeg.exe not found)";
            string reason = TrimStatus(!string.IsNullOrWhiteSpace(_lastFfmpegError) ? _lastFfmpegError : "unknown error");
            string msg = $"Capture failed{ffmpegHint}: {reason}";
            AppendCaptureLog(_captureLogPath, "START FAILED: " + msg);
            Status(msg);
            return;
        }

        try { Directory.CreateDirectory(runCfg.OutputFolder); } catch { }

        _pruneTimer = new System.Threading.Timer(_ => Prune(runCfg.BufferSeconds), null, 1000, 2000);
        EnsureWatchdog(runCfg);
        string target2 = CaptureTargetLabel(runCfg);
        string ok = $"● BUFFERING · {runCfg.Fps} FPS · {ActiveEncoder} · {runCfg.BitrateMbps} Mbps · {target2}{micNote}";
        AppendCaptureLog(_captureLogPath, "START OK: " + ok);
        Status(ok);
    }

    /// <summary>Checks that the configured microphone device index exists.</summary>
    private static bool MicrophoneAvailable(int deviceIndex, out int deviceCount)
    {
        try
        {
            deviceCount = WaveIn.DeviceCount;
            return deviceCount > 0 && deviceIndex >= 0 && deviceIndex < deviceCount;
        }
        catch
        {
            deviceCount = 0;
            return false;
        }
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

    private static string CaptureTargetLabel(Config cfg)
    {
        if (cfg.CaptureMode == CaptureMode.Window && !string.IsNullOrWhiteSpace(cfg.CaptureWindowTitle))
            return "Window: " + (cfg.CaptureWindowTitle.Length > 28 ? cfg.CaptureWindowTitle[..28] + "..." : cfg.CaptureWindowTitle);
        return cfg.CaptureMonitor > 0 ? $"Desktop (Monitor {cfg.CaptureMonitor})" : "Desktop";
    }

    private async Task<bool> TryStart(Config cfg, string encoder, bool forceGdiDesktop = false)
    {
        var psi = new ProcessStartInfo(FfmpegPath)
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

        string cmdLine = FfmpegPath + " " + string.Join(" ", args.Select(a => a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
        _lastFfmpegError = "";
        var stderrLines = new System.Collections.Generic.List<string>();
        var stderrDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ffmpeg = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg not found");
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
            await Task.Delay(500);
            if (_ffmpeg.HasExited)
            {
                await Task.WhenAny(stderrDone.Task, Task.Delay(1500));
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
                    if (_sysGain != 1.0) ApplyGain(e.Buffer.AsSpan(0, e.BytesRecorded), _sysGain, _audioFloat);
                    lock (_gate) { _ffmpeg?.StandardInput.BaseStream.Write(e.Buffer, 0, e.BytesRecorded); }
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
            await (_micConn ?? Task.CompletedTask);
            _mic = new WaveInEvent { DeviceNumber = Math.Clamp(_micDevice, 0, Math.Max(0, WaveIn.DeviceCount - 1)) };
            _mic.DataAvailable += (_, e) =>
            {
                try
                {
                    if (_micGain != 1.0) ApplyGain(e.Buffer.AsSpan(0, e.BytesRecorded), _micGain, _micFloat);
                    _micPipe?.Write(e.Buffer, 0, e.BytesRecorded);
                }
                catch { }
            };
            _mic.StartRecording();
        }
        catch { }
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
        string scale = cfg.Resolution == "Native" ? "fps=" + cfg.Fps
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
            args.AddRange(new[] { "-f", _audioFloat ? "f32le" : "s16le", "-ar", _audioRate.ToString(), "-ac", _audioCh.ToString(), "-i", "pipe:0" });
        if (cfg.Mic)
            args.AddRange(new[] { "-f", _micFloat ? "f32le" : "s16le", "-ar", _micRate.ToString(), "-ac", _micCh.ToString(), "-i", $@"\\.\pipe\{_micPipeName}" });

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
                ? $"[0:v]{vf}[v];[{sysIdx}:a][{micIdx}:a]amix=inputs=2:duration=longest:normalize=0[aout]"
                : $"[0:v]{vf}[v];[{micIdx}:a]aresample=async=1[aout]";
            args.AddRange(new[] { "-filter_complex", fc, "-map", "[v]", "-map", "[aout]" });
        }
        else
        {
            args.AddRange(new[] { "-vf", vf });
            if (encoder == "libx264") args.AddRange(new[] { "-pix_fmt", "yuv420p" });
            if (cfg.Audio) args.AddRange(new[] { "-map", "0:v", "-map", "1:a" });
        }
        args.AddRange(new[] { "-g", (cfg.Fps * SegmentSeconds).ToString(), "-keyint_min", (cfg.Fps * SegmentSeconds).ToString() });
        args.AddRange(encoder == "h264_nvenc"
            ? new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-b:v", br + "M", "-maxrate", br + "M", "-bufsize", (cfg.BitrateMbps * 2) + "M" }
            : encoder == "h264_amf"
            ? new[] { "-c:v", "h264_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", br + "M", "-maxrate", br + "M" }
            : encoder == "h264_qsv"
            ? new[] { "-c:v", "h264_qsv", "-b:v", br + "M", "-maxrate", br + "M" }
            : new[] { "-c:v", "libx264", "-preset", "veryfast", "-b:v", br + "M", "-maxrate", br + "M", "-bufsize", (cfg.BitrateMbps * 2) + "M", "-tune", "zerolatency" });
        if (cfg.Audio || cfg.Mic) args.AddRange(new[] { "-c:a", "aac", "-b:a", "160k", "-ar", "48000" });
        args.AddRange(new[]
        {
            "-f", "segment", "-segment_time", SegmentSeconds.ToString(), "-reset_timestamps", "1",
            Path.Combine(SegmentDir, "seg_%06d.mp4"),
        });
        return args;
    }

    private static async Task<List<string>> CandidateEncoders(Config cfg, bool forceGdiDesktop)
    {
        if (UseWindowCapture(cfg) || forceGdiDesktop)
        {
            // gdigrab produces software frames: prefer libx264 for maximum compatibility.
            var wanted = cfg.Encoder == "Auto"
                ? new[] { "libx264", "h264_nvenc", "h264_amf", "h264_qsv" }
                : new[] { cfg.Encoder, "libx264" };
            return await FilterAvailable(wanted.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        else
        {
            var wanted = cfg.Encoder == "Auto"
                ? new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" } : new[] { cfg.Encoder, "libx264" };
            return await FilterAvailable(wanted.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
    }

    private static async Task<List<string>> FilterAvailable(string[] wanted)
    {
        var available = new HashSet<string>();
        try
        {
            var psi = new ProcessStartInfo(FfmpegPath, "-hide_banner -encoders")
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            string txt = await p.StandardOutput.ReadToEndAsync();
            foreach (var w in wanted) if (txt.Contains(w)) available.Add(w);
        }
        catch { available.Add("libx264"); }
        var ordered = wanted.Where(available.Contains).ToList();
        return ordered.Count == 0 ? new List<string> { "libx264" } : ordered;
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
            var files = Directory.EnumerateFiles(SegmentDir, "*.mp4")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var f in files.Skip(keep)) TryDelete(f);
        }
        catch { }
    }

    /// <summary>Concat the newest ring segments (stream copy) into OutputFolder. Returns final path or null.</summary>
    public async Task<string?> SaveClipAsync(Config cfg)
    {
        LastSaveError = "";
        if (!IsRunning)
        {
            LastSaveError = "Der Aufnahme-Buffer läuft gerade nicht.";
            return null;
        }
        if (!Directory.Exists(SegmentDir))
        {
            LastSaveError = "Der Aufnahme-Buffer enthält noch keine fertigen Clips.";
            return null;
        }

        var files = Directory.EnumerateFiles(SegmentDir, "*.mp4")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        // Exclude the segment currently being written (newest, still open), even
        // when it is the only file; an unfinished MP4 cannot be concatenated.
        if (files.Count > 0) files.RemoveAt(files.Count - 1);
        // The newest segment is still being written and was removed above.
        // Do not add another segment here: that makes a full replay exceed the
        // configured buffer by one complete segment.
        int needed = Math.Max(1, (int)Math.Ceiling(cfg.BufferSeconds / (double)SegmentSeconds));
        files = files.TakeLast(Math.Max(1, Math.Min(needed, files.Count))).ToList();
        if (files.Count == 0)
        {
            LastSaveError = "Es gibt noch keine fertigen Videosegmente. Warte kurz und versuche es erneut.";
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

        var psi = new ProcessStartInfo(FfmpegPath)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", tmpPath }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg konnte nicht gestartet werden.");
        Task<string> stderrTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        string stderr = await stderrTask;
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
        File.Move(tmpPath, finalPath);
        return finalPath;
    }

    // --------- Device/window enumeration for UI ---------

    public sealed record AudioDeviceInfo(string Id, string Name){ public override string ToString() => Name; }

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
        await Task.Run(StopInternal);
    }

    private void StopInternal()
    {
        _pruneTimer?.Dispose(); _pruneTimer = null;
        try { _mic?.StopRecording(); } catch { }
        _mic?.Dispose(); _mic = null;
        try { _micPipe?.Dispose(); } catch { }
        _micPipe = null; _micConn = null;
        try { _loopback?.StopRecording(); } catch { }
        _loopback?.Dispose(); _loopback = null;
        try
        {
            if (_ffmpeg is { HasExited: false })
            {
                _ffmpeg.Kill(entireProcessTree: true); // segments are closed every 2s; no zombie left behind
                _ffmpeg.WaitForExit(2000);
            }
        }
        catch { }
        _ffmpeg?.Dispose(); _ffmpeg = null;
        ActiveEncoder = null;
    }

    private static void TryDelete(string f) { try { File.Delete(f); } catch { } }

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
    // Watchdog: monitors ffmpeg and auto-restarts when capture fails.
    // Only ONE watchdog loop may run per Recorder instance.
    // --------------------------------------------------------------
    private void EnsureWatchdog(Config cfg)
    {
        if (_disposed || !_watchdogEnabled) return;
        if (Interlocked.CompareExchange(ref _watchdogRunning, 1, 0) != 0) return;
        _ = Task.Run(() => WatchdogLoop(cfg));
    }

    private async Task WatchdogLoop(Config cfg)
    {
        try
        {
            while (!_disposed && _watchdogEnabled)
            {
                try
                {
                    var ff = _ffmpeg;
                    if (!_disposed && _watchdogEnabled && ff is { HasExited: true })
                    {
                        if (DateTime.Now - _lastRestartAttempt > TimeSpan.FromSeconds(5))
                        {
                            _lastRestartAttempt = DateTime.Now;
                            AppendCaptureLog(_captureLogPath, "WATCHDOG: ffmpeg exited, restarting capture");
                            Status("Capture stopped - restarting...");
                            try { await StartAsync(cfg).ConfigureAwait(false); } catch (Exception ex) { AppendCaptureLog(_captureLogPath, "WATCHDOG restart failed: " + ex.Message); }
                            // continue loop; EnsureWatchdog() inside StartAsync is a no-op while this loop owns the guard
                        }
                    }
                }
                catch { }
                await Task.Delay(WatchdogIntervalMs).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogRunning, 0);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _watchdogEnabled = false;
        StopInternal();
    }
}










