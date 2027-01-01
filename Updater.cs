using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenReplay;

/// <summary>
/// GitHub-Releases based auto updater.
/// Check:  GET https://api.github.com/repos/silasnetwin/openreplay/releases/latest
/// Asset:  first .zip asset in the release (created by scripts/publish.ps1)
/// Install: download zip -> extract to staging -> detached PowerShell script
///          waits for this process, copies staging over the install dir, relaunches.
/// </summary>
public static class Updater
{
    public const string Repo = "silasnetwin/openreplay";
    public const string ApiLatest = "https://api.github.com/repos/" + Repo + "/releases/latest";

    public static readonly Version CurrentVersion = ParseVersion(CurrentVersionString);

    public static string CurrentVersionString
    {
        get
        {
            try
            {
                var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(info))
                {
                    string v = info.Split('+')[0].Trim().TrimStart('v', 'V');
                    if (Version.TryParse(v, out _)) return v;
                }
                var av = asm.GetName().Version;
                if (av != null) return av.ToString();
            }
            catch { }
            return "1.4.2";
        }
    }

    public static string UpdateDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "updates");

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenReplay", "update.log");

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public sealed record UpdateInfo(Version Version, string VersionString, string ZipUrl, string ZipName, long Size, string? Sha256Digest = null);

    public static Version ParseVersion(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return new Version(0, 0, 0);
        string v = s.Trim().TrimStart('v', 'V').Split('+')[0].Split('-')[0];
        return Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0, 0);
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiLatest);
            req.Headers.UserAgent.ParseAdd($"OpenReplay-Updater/{CurrentVersionString}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"check failed: HTTP {(int)resp.StatusCode}");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("tag_name", out var tagEl)) return null;
            string tag = tagEl.GetString() ?? "";
            var latest = ParseVersion(tag);
            Log($"check: current={CurrentVersion} latest={latest} tag={tag}");
            if (latest <= CurrentVersion) return null;

            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;

            JsonElement? zip = null;
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) { zip = a; break; }
            }
            if (zip == null) { Log("check: no zip asset in latest release"); return null; }

            string url = zip!.Value.TryGetProperty("browser_download_url", out var u) ? (u.GetString() ?? "") : "";
            string zipName = zip.Value.TryGetProperty("name", out var zn) ? (zn.GetString() ?? "OpenReplay.zip") : "OpenReplay.zip";
            long size = zip.Value.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s) ? s : 0;
            if (string.IsNullOrWhiteSpace(url)) return null;

            // GitHub publishes a SHA-256 digest for release assets: "sha256:<hex>".
            string? sha256 = null;
            if (zip.Value.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String)
            {
                string? digest = dg.GetString();
                if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    sha256 = digest["sha256:".Length..].Trim().ToLowerInvariant();
            }

            return new UpdateInfo(latest, latest.ToString(), url, zipName, size, sha256);
        }
        catch (Exception ex)
        {
            Log("check exception: " + ex.Message);
            return null;
        }
    }

    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(UpdateDir);
        string zipPath = Path.Combine(UpdateDir, string.IsNullOrWhiteSpace(info.ZipName) ? $"OpenReplay-{info.VersionString}.zip" : info.ZipName);

        using var req = new HttpRequestMessage(HttpMethod.Get, info.ZipUrl);
        req.Headers.UserAgent.ParseAdd($"OpenReplay-Updater/{CurrentVersionString}");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        {
            var buf = new byte[81920];
            long total = 0;
            int read;
            while ((read = await src.ReadAsync(buf, ct)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, read), ct);
                hasher.AppendData(buf, 0, read);
                total += read;
                progress?.Report(total);
            }
        }

        if (!string.IsNullOrWhiteSpace(info.Sha256Digest))
        {
            string actual = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, info.Sha256Digest, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(zipPath); } catch { }
                Log($"digest mismatch for {zipPath}: expected {info.Sha256Digest}, got {actual}");
                throw new InvalidDataException("Update-Paket stimmt nicht mit der veröffentlichten SHA-256-Prüfsumme überein.");
            }
            Log("sha256 verified");
        }

        Log($"downloaded {zipPath} ({new FileInfo(zipPath).Length} bytes)");
        return zipPath;
    }

    public static string ExtractStaging(string zipPath, string versionTag)
    {
        string staging = Path.Combine(UpdateDir, "staging-" + versionTag);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);

        string exe = FindExe(staging)
            ?? throw new InvalidOperationException("OpenReplay.exe wurde im Update-Paket nicht gefunden.");
        // If the packet wraps everything in a subfolder, use that folder as staging root.
        string rootDir = Path.GetDirectoryName(exe)!;
        Log($"extracted to {staging}, exe at {exe}");
        return rootDir;
    }

    private static string? FindExe(string dir)
    {
        string direct = Path.Combine(dir, "OpenReplay.exe");
        if (File.Exists(direct)) return direct;
        return Directory.EnumerateFiles(dir, "OpenReplay.exe", SearchOption.AllDirectories).FirstOrDefault();
    }

    /// <summary>
    /// Starts a detached helper that waits for this process to exit, copies the staged
    /// files over the install directory and relaunches the app. Caller should exit soon after.
    /// </summary>
    public static void BeginInstallAndRelaunch(string stagingRoot)
    {
        string installDir = Path.GetDirectoryName(Environment.ProcessPath!)
            ?? AppContext.BaseDirectory;
        string exePath = Path.Combine(installDir, "OpenReplay.exe");
        int pid = Environment.ProcessId;

        Directory.CreateDirectory(UpdateDir);
        string scriptPath = Path.Combine(UpdateDir, "apply-update.ps1");

        string backupDir = installDir.TrimEnd('\\', '/') + ".bak";
        string lines = string.Join("\n", new[]
        {
            "$ErrorActionPreference = 'Continue'",
            $"try {{ Wait-Process -Id {pid} -Timeout 180 -ErrorAction Stop }} catch {{}}",
            "Start-Sleep -Seconds 2",
            $"$src = '{stagingRoot.Replace("'", "''")}'",
            $"$dst = '{installDir.Replace("'", "''")}'",
            $"$backup = '{backupDir.Replace("'", "''")}'",
            $"$exe = '{exePath.Replace("'", "''")}'",
            $"$log = '{LogPath.Replace("'", "''")}'",
            "function Write-Log([string]$m) { try { Add-Content -Path $log -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $m) } catch {} }",
            "try { Get-Process ffmpeg -ErrorAction Stop | Where-Object { $_.Path -and $_.Path.StartsWith($dst) } | Stop-Process -Force } catch {}",
            "Start-Sleep -Milliseconds 600",
            "$failed = $false",
            "try {",
            "    if (Test-Path $backup) { Remove-Item -Path $backup -Recurse -Force -ErrorAction Stop }",
            "    if (Test-Path $dst) { Rename-Item -Path $dst -NewName (Split-Path $backup -Leaf) -ErrorAction Stop }",
            "    Write-Log 'apply: install folder moved to backup'",
            "    New-Item -ItemType Directory -Path $dst -Force -ErrorAction Stop | Out-Null",
            "    Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force -ErrorAction Stop",
            "    Write-Log 'apply copy ok'",
            "} catch {",
            "    $failed = $true",
            "    Write-Log ('apply copy failed: ' + $_.Exception.Message)",
            "    try {",
            "        if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force -ErrorAction SilentlyContinue }",
            "        if (Test-Path $backup) { Rename-Item -Path $backup -NewName (Split-Path $dst -Leaf) -ErrorAction Stop; Write-Log 'rollback: backup restored' }",
            "    } catch { Write-Log ('rollback failed: ' + $_.Exception.Message) }",
            "}",
            "if (-not $failed) {",
            "    try { Remove-Item -Path $src -Recurse -Force -ErrorAction Stop } catch { Write-Log ('staging cleanup failed: ' + $_.Exception.Message) }",
            "    try { Remove-Item -Path $backup -Recurse -Force -ErrorAction Stop; Write-Log 'backup removed' } catch { Write-Log ('backup cleanup failed: ' + $_.Exception.Message) }",
            "}",
            "try { Start-Process -FilePath $exe -WorkingDirectory $dst -ErrorAction Stop } catch { Write-Log ('relaunch failed: ' + $_.Exception.Message) }",
        });
        File.WriteAllText(scriptPath, lines);

        Log($"install helper started (pid={pid}, src={stagingRoot}, dst={installDir})");
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = UpdateDir,
        };
        Process.Start(psi);
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }
}
