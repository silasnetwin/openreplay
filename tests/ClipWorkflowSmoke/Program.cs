using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenReplay;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Path = System.IO.Path;
using Rectangle = System.Windows.Shapes.Rectangle;
using Window = System.Windows.Window;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var placeholderIcon = Geometry.Parse("M0,0 L1,1");
        foreach (string key in new[] { "IcoMaximize", "IcoRestore", "IcoClose", "IcoPlay", "IcoVolume" })
            app.Resources[key] = placeholderIcon;
        int exitCode = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                exitCode = await RunSmokeTestAsync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL clip workflow: {ex}");
                exitCode = 1;
            }
            finally
            {
                app.Shutdown(exitCode);
            }
        };
        return app.Run();
    }

    private static async Task<int> RunSmokeTestAsync()
    {
        var defaults = new Config();
        var saveHotkey = Hotkey.Parse("Alt+0");
        var overlayHotkey = Hotkey.Parse("Ctrl+Alt+O");
        if (defaults.SettingsVersion != 5 ||
            defaults.SaveHotkey.Mods != 1 || defaults.SaveHotkey.Vk != 0x30 ||
            saveHotkey.Mods != defaults.SaveHotkey.Mods || saveHotkey.Vk != defaults.SaveHotkey.Vk ||
            overlayHotkey.Mods != defaults.OverlayHotkey.Mods || overlayHotkey.Vk != defaults.OverlayHotkey.Vk)
            throw new InvalidOperationException("Configured and documented default hotkeys do not match.");
        Console.WriteLine("PASS default hotkey settings parse to the expected virtual keys");

        string root = Path.Combine(Path.GetTempPath(), "OpenReplay", "WorkflowSmoke", Guid.NewGuid().ToString("N"));
        string segments = Path.Combine(root, "segments");
        string clips = Path.Combine(root, "clips");
        Directory.CreateDirectory(root);
        VerifyClipLibrary(Path.Combine(root, "library"));

        string title = "OpenReplayCaptureTest-" + Guid.NewGuid().ToString("N")[..8];
        var target = CreateCaptureWindow(title);
        var cfg = new Config
        {
            CaptureMode = CaptureMode.Window,
            CaptureWindowTitle = title,
            Fps = 30,
            Resolution = "640x360",
            BitrateMbps = 2,
            BufferSeconds = 6,
            Audio = false,
            Mic = false,
            Encoder = "libx264",
            OutputFolder = clips
        };

        try
        {
            target.Show();

            using var recorder = new Recorder(
                segments,
                Path.Combine(root, "ffmpeg_last.log"),
                Path.Combine(root, "capture.log"));
            recorder.StatusChanged += status => Console.WriteLine(status);

            await recorder.StartAsync(cfg);
            if (!recorder.IsRunning)
                throw new InvalidOperationException($"Capture did not start: {recorder.LastStatus}");
            Console.WriteLine("PASS isolated test-window capture started");

            string? earlyClip = await recorder.SaveClipAsync(cfg);
            if (earlyClip == null)
            {
                if (!recorder.LastSaveError.Contains("fertigen Videosegment", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Early save failed with an unsafe/unclear error: {recorder.LastSaveError}");
                Console.WriteLine("PASS early save reports that the first segment is not ready");
            }
            else
            {
                _ = await ProbeVideoAsync(earlyClip);
                Console.WriteLine("PASS early save contained a completed, decodable segment");
            }

            await Task.Delay(TimeSpan.FromSeconds(7));
            string? clip = await recorder.SaveClipAsync(cfg);
            if (clip is null)
                throw new InvalidOperationException($"Replay save failed: {recorder.LastSaveError}");
            await recorder.StopAsync();

            var savedInfo = await ProbeVideoAsync(clip);
            if (savedInfo.DurationSeconds < cfg.BufferSeconds - 0.5 ||
                savedInfo.DurationSeconds > cfg.BufferSeconds + 0.5 ||
                savedInfo.Frames < cfg.BufferSeconds * cfg.Fps - 15)
                throw new InvalidOperationException(
                    $"Saved MP4 does not match the {cfg.BufferSeconds}s replay buffer: {savedInfo.DurationSeconds:0.00}s, {savedInfo.Frames} frames.");
            Console.WriteLine($"PASS replay buffer saved playable MP4 ({savedInfo.DurationSeconds:0.00}s, {savedInfo.Frames} frames)");

            string audioSource = Path.Combine(clips, "workflow-with-silent-audio.mp4");
            var (audioMuxOk, audioMuxError) = await ClipExportService.RunFfmpegAsync(new List<string>
            {
                "-y", "-i", clip,
                "-f", "lavfi", "-t", savedInfo.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
                "-map", "0:v:0", "-map", "1:a:0",
                "-c:v", "copy", "-c:a", "aac", "-b:a", "64k", "-shortest",
                audioSource
            });
            if (!audioMuxOk)
                throw new InvalidOperationException($"Could not create silent audio fixture: {audioMuxError}");
            var audioSourceInfo = await ProbeVideoAsync(audioSource);
            if (audioSourceInfo.AudioStreams != 1)
                throw new InvalidOperationException("The audio export fixture did not contain exactly one audio stream.");
            Console.WriteLine("PASS silent audio fixture is valid (no sound sent to speakers)");

            string trimmed = Path.Combine(clips, "workflow-trim.mp4");
            string? trimmedPath = await ClipExportService.TrimCopyAsync(audioSource, 0, 3, trimmed);
            if (trimmedPath is null)
                throw new InvalidOperationException("Lossless trim did not produce an MP4.");
            var trimmedInfo = await ProbeVideoAsync(trimmedPath);
            if (trimmedInfo.DurationSeconds < 2.5 || trimmedInfo.DurationSeconds > 3.5 || trimmedInfo.AudioStreams != 1)
                throw new InvalidOperationException(
                    $"Trim output is wrong: {trimmedInfo.DurationSeconds:0.00}s, {trimmedInfo.AudioStreams} audio streams; expected about 3s and one audio stream.");
            Console.WriteLine($"PASS lossless trim duration ({trimmedInfo.DurationSeconds:0.00}s)");

            string discord = Path.Combine(clips, "workflow-discord.mp4");
            string? discordPath = await ClipExportService.ExportForDiscordAsync(audioSource, 0, 3, 10, discord);
            if (discordPath is null)
                throw new InvalidOperationException("Discord-size export did not produce an MP4.");
            var discordInfo = await ProbeVideoAsync(discordPath);
            if (discordInfo.DurationSeconds < 2.5 || discordInfo.DurationSeconds > 3.5 || discordInfo.AudioStreams != 1)
                throw new InvalidOperationException(
                    $"Discord export is wrong: {discordInfo.DurationSeconds:0.00}s, {discordInfo.AudioStreams} audio streams; expected about 3s and one audio stream.");
            if (new FileInfo(discordPath).Length >= 10 * 1024 * 1024)
                throw new InvalidOperationException("Discord export exceeded 10 MB.");
            Console.WriteLine($"PASS Discord export ({discordInfo.DurationSeconds:0.00}s, {new FileInfo(discordPath).Length / 1024.0 / 1024.0:0.00} MB)");

            await VerifyEditorMaximizeAsync(discordPath, clips, target);
            Console.WriteLine("CLIP WORKFLOW SMOKE PASS");
            return 0;
        }
        finally
        {
            target.Close();
        }
    }

    private static async Task<(double DurationSeconds, int Frames, int AudioStreams)> ProbeVideoAsync(string path)
    {
        var (ok, stderr) = await ClipExportService.RunFfmpegAsync(new List<string>
        {
            "-hide_banner", "-i", path, "-f", "null", "NUL"
        });
        if (!ok)
            throw new InvalidOperationException($"FFmpeg could not decode {Path.GetFileName(path)}: {stderr}");

        var duration = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        var frames = Regex.Match(stderr, @"frame=\s*(\d+)");
        string inputDetails = stderr.Split("Stream mapping:", StringSplitOptions.None)[0];
        int audioStreams = Regex.Matches(inputDetails, @"Stream #0:\d+.*Audio:").Count;
        if (!duration.Success || !frames.Success)
            throw new InvalidOperationException($"FFmpeg did not report duration and frame count for {Path.GetFileName(path)}.");

        double seconds =
            int.Parse(duration.Groups[1].Value, CultureInfo.InvariantCulture) * 3600 +
            int.Parse(duration.Groups[2].Value, CultureInfo.InvariantCulture) * 60 +
            double.Parse(duration.Groups[3].Value, CultureInfo.InvariantCulture);
        return (seconds, int.Parse(frames.Groups[1].Value, CultureInfo.InvariantCulture), audioStreams);
    }

    private static void VerifyClipLibrary(string folder)
    {
        Directory.CreateDirectory(folder);
        string older = Path.Combine(folder, "clip-older.mp4");
        string newer = Path.Combine(folder, "clip-newer.mp4");
        string temporary = Path.Combine(folder, "clip.tmp.mp4");
        File.WriteAllBytes(older, [1]);
        File.WriteAllBytes(newer, [2]);
        File.WriteAllBytes(temporary, [3]);
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);
        ClipMetadata.WriteForVideo(older, new ClipMetadata { Game = "Desktop", Title = "Old" });
        ClipMetadata.WriteForVideo(newer, new ClipMetadata { Game = "Minecraft", Title = "Original" });

        var library = new ClipLibraryService();
        var listed = library.List(folder);
        if (listed.Count != 2 || listed[0].File.FullName != newer || listed[0].Game != "Minecraft")
            throw new InvalidOperationException("Clip library did not filter temp files or order/read metadata correctly.");
        if (library.List(folder, limit: 1).Count != 1)
            throw new InvalidOperationException("Clip library limit was not applied.");

        library.Rename(newer, "Desktop", "Renamed");
        if (ClipMetadata.TryReadForVideo(newer)?.Title != "Renamed")
            throw new InvalidOperationException("Clip library rename did not persist its metadata.");

        library.Delete(older);
        if (File.Exists(older) || File.Exists(ClipMetadata.SidecarPathForVideo(older)))
            throw new InvalidOperationException("Clip library delete left the video or sidecar behind.");
        library.Delete(newer);
        if (File.Exists(newer) || File.Exists(ClipMetadata.SidecarPathForVideo(newer)))
            throw new InvalidOperationException("Clip library delete did not remove the renamed clip and sidecar.");

        Console.WriteLine("PASS clip library ordering, temp filtering, rename, and delete");
    }

    private static async Task VerifyEditorMaximizeAsync(string videoPath, string outputFolder, Window owner)
    {
        var editor = new ClipEditorWindow(videoPath, outputFolder);
        try
        {
            editor.Owner = owner;
            editor.ShowInTaskbar = false;
            editor.ShowActivated = false;
            editor.Show();
            await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            var button = editor.FindName("MaximizeBtn") as Button
                ?? throw new InvalidOperationException("Clip editor maximize button was not found.");
            if (editor.WindowState != WindowState.Normal ||
                AutomationProperties.GetName(button) != "Maximieren")
                throw new InvalidOperationException("Clip editor did not start in its normal, maximizable state.");

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (editor.WindowState != WindowState.Maximized ||
                AutomationProperties.GetName(button) != "Wiederherstellen")
                throw new InvalidOperationException("Clip editor maximize action did not maximize and relabel the button.");

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (editor.WindowState != WindowState.Normal ||
                AutomationProperties.GetName(button) != "Maximieren")
                throw new InvalidOperationException("Clip editor restore action did not restore the normal state.");

            Console.WriteLine("PASS clip editor maximize and restore actions");
        }
        finally
        {
            editor.Close();
        }
    }

    private static Window CreateCaptureWindow(string title)
    {
        var canvas = new Canvas { Background = new SolidColorBrush(Color.FromRgb(18, 22, 30)) };
        var label = new TextBlock
        {
            Text = "OpenReplay – lokaler Capture-Test",
            Foreground = Brushes.White,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold
        };
        Canvas.SetLeft(label, 24);
        Canvas.SetTop(label, 24);
        canvas.Children.Add(label);

        var marker = new Rectangle
        {
            Width = 96,
            Height = 96,
            RadiusX = 12,
            RadiusY = 12,
            Fill = new SolidColorBrush(Color.FromRgb(191, 248, 62))
        };
        Canvas.SetLeft(marker, 24);
        Canvas.SetTop(marker, 96);
        canvas.Children.Add(marker);

        var window = new Window
        {
            Title = title,
            Width = 640,
            Height = 360,
            Left = 16,
            Top = 48,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(18, 22, 30)),
            Content = canvas
        };

        int frame = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            frame++;
            Canvas.SetLeft(marker, 24 + (frame * 13) % 440);
            marker.Fill = new SolidColorBrush(frame % 2 == 0
                ? Color.FromRgb(191, 248, 62)
                : Color.FromRgb(99, 102, 241));
            label.Text = $"OpenReplay – lokaler Capture-Test {frame:000}";
        };
        window.Loaded += (_, _) => timer.Start();
        window.Closed += (_, _) => timer.Stop();
        return window;
    }
}
