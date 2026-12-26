using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace Audio_HD.Services;

public sealed record ReleaseInfo(bool Available, string RemoteVersion, string DownloadUrl, string AssetName);

/// <summary>
/// Actualizador automático desde GitHub Releases (mismo flujo que AirpWin:
/// consulta releases/latest, compara versión, descarga el .exe a %TEMP%,
/// lanza el instalador Inno Setup con /SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS y cierra la app).
/// </summary>
public static class GitHubUpdater
{
    public const string DefaultRepo = "JoshuaMzV/MIXER_HD";
    public static string CurrentVersion
    {
        get
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}" : "0.0.0";
        }
    }

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AudioHD-Updater/1.0");
        return c;
    }

    public static async Task<ReleaseInfo> CheckGitHubReleaseAsync(
        string repo = DefaultRepo,
        string? localVersion = null)
    {
        localVersion ??= CurrentVersion;
        var url = $"https://api.github.com/repos/{repo}/releases/latest";
        using var resp = await Http.GetAsync(url);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new ReleaseInfo(false, "", "", "");
        }
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync();
        using var doc = await JsonDocument.ParseAsync(stream);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        string remote = tag.TrimStart('v', 'V');
        string downloadUrl = "";
        string assetName = "";

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    break;
                }
            }
        }

        bool newer = !string.IsNullOrWhiteSpace(downloadUrl) && IsNewer(remote, localVersion);
        return new ReleaseInfo(newer, remote, downloadUrl, assetName);
    }

    public static bool IsNewer(string remote, string local)
    {
        var rClean = remote.TrimStart('v', 'V');
        var lClean = local.TrimStart('v', 'V');
        if (Version.TryParse(rClean, out var rv) && Version.TryParse(lClean, out var lv))
            return rv > lv;
        return !string.Equals(rClean, lClean, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rClean);
    }

    public static async Task<string> DownloadFileToTempAsync(string url, string filename)
    {
        var dest = Path.Combine(Path.GetTempPath(), filename);
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
        await src.CopyToAsync(dst);
        return dest;
    }

    public static async Task CheckAndPromptAsync(
        string repo = DefaultRepo,
        string? localVersion = null,
        bool silentIfUpToDate = false)
    {
        localVersion ??= CurrentVersion;
        try
        {
            var info = await CheckGitHubReleaseAsync(repo, localVersion);
            if (!info.Available)
            {
                if (!silentIfUpToDate)
                {
                    MessageBox.Show(
                        $"Ya tienes la última versión ({localVersion}).",
                        "Actualizaciones",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                return;
            }

            var answer = MessageBox.Show(
                $"Hay una nueva versión disponible: {info.RemoteVersion} (tienes {localVersion}).\n¿Deseas descargarla e instalarla ahora?",
                "Actualización disponible",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            string setupPath = await DownloadFileToTempAsync(info.DownloadUrl, info.AssetName);
            LaunchInstallerAndExit(setupPath);
        }
        catch (Exception ex)
        {
            if (!silentIfUpToDate)
            {
                MessageBox.Show(
                    $"No se pudo comprobar actualizaciones:\n{ex.Message}",
                    "Actualizaciones",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }

    public static void LaunchInstallerAndExit(string setupPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c timeout /t 2 /nobreak >nul & start \"\" \"{setupPath}\" /SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
            CreateNoWindow = true,
            UseShellExecute = false
        };
        Process.Start(psi);
        Environment.Exit(0);
    }
}
