using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace PostAwa.Services;

/// <summary>GitHub Releases 更新检查与就地替换。只使用 mrsealhh/postawa 的 AOT 包。</summary>
public sealed record PostAwaUpdateInfo(
    bool Available,
    string CurrentVersion,
    string? LatestVersion,
    string? AssetName,
    string? DownloadUrl,
    long AssetSize,
    string? Digest,
    string? Notes,
    string? Error
);

public static class PostAwaUpdateService
{
    private const string Repository = "mrsealhh/postawa";

    private static readonly HttpClient Http = CreateClient();

    public static Version CurrentVersion { get; } = Normalize(
        typeof(PostAwaUpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0)
    );

    public static string CurrentVersionText =>
        $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    /// <summary>latest 是否严格新于 current（忽略 revision，按三段版本比较）。</summary>
    internal static bool IsNewer(Version current, Version latest) =>
        Normalize(latest) > Normalize(current);

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0));

    public static async Task<PostAwaUpdateInfo> CheckAsync(
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.github.com/repos/{Repository}/releases/latest"
            );
            using var response = await Http.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Failure($"更新服务返回 HTTP {(int)response.StatusCode}。");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            var release = JsonNode.Parse(text) as JsonObject;
            if (release is null)
            {
                return Failure("更新服务返回了无法解析的内容。");
            }

            var tag = release["tag_name"]?.ToString() ?? string.Empty;
            var latest = ParseVersion(tag);
            if (latest is null)
            {
                return Failure("最新版本号无法识别。");
            }

            var assets = release["assets"] as JsonArray ?? new JsonArray();
            JsonObject? selected = null;
            foreach (var node in assets)
            {
                if (node is not JsonObject asset)
                {
                    continue;
                }

                var name = asset["name"]?.ToString() ?? string.Empty;
                if (name.Contains("aot-win-x64", StringComparison.OrdinalIgnoreCase))
                {
                    selected = asset;
                    break;
                }

                if (
                    selected is null
                    && name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                )
                {
                    selected = asset;
                }
            }

            if (selected is null)
            {
                return Failure("最新发布中没有 win-x64 安装包。");
            }

            var available = IsNewer(CurrentVersion, latest);
            return new PostAwaUpdateInfo(
                available,
                CurrentVersionText,
                latest.ToString(3),
                selected["name"]?.ToString(),
                selected["browser_download_url"]?.ToString(),
                selected["size"]?.GetValue<long>() ?? 0,
                selected["digest"]?.ToString(),
                release["body"]?.ToString(),
                null
            );
        }
        catch (OperationCanceledException)
        {
            return Failure("检查更新已取消。");
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "检查 PostAwa 更新失败");
            return Failure($"检查更新失败：{exception.Message}");
        }
    }

    /// <summary>下载并解压到临时暂存目录，返回可执行文件所在目录。</summary>
    public static async Task<string> StageAsync(
        PostAwaUpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!update.Available || string.IsNullOrEmpty(update.DownloadUrl))
        {
            throw new InvalidOperationException("没有可安装的更新。");
        }

        var root = Path.Combine(AppPaths.UpdateDirectory, update.LatestVersion ?? "latest");
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(root);
        var zipPath = Path.Combine(root, "package.zip");
        using (var response = await Http.GetAsync(
                   update.DownloadUrl,
                   HttpCompletionOption.ResponseHeadersRead,
                   cancellationToken
               ))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? update.AssetSize;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = File.Create(zipPath);
            var buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                copied += read;
                if (total > 0)
                {
                    progress?.Report(copied / (double)total);
                }
            }
        }

        if (!string.IsNullOrEmpty(update.Digest) && update.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var expected = update.Digest["sha256:".Length..];
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath)));
            if (!expected.Equals(actual, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("更新包校验失败（SHA-256 不匹配）。");
            }
        }

        var extract = Path.Combine(root, "app");
        System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, extract, overwriteFiles: true);
        File.Delete(zipPath);
        if (!File.Exists(Path.Combine(extract, "PostAwa.exe")))
        {
            throw new InvalidOperationException("更新包里没有 PostAwa.exe。");
        }

        return extract;
    }

    /// <summary>启动一个等待当前进程退出的替换脚本，然后退出应用。</summary>
    public static void ApplyAndRestart(string stagingDirectory)
    {
        var appDirectory = AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar
        );
        var script = Path.Combine(
            Path.GetTempPath(),
            $"postawa-update-{Guid.NewGuid():N}.ps1"
        );
        var processId = Environment.ProcessId;
        var content =
            "$ErrorActionPreference = 'SilentlyContinue'\n"
            + $"Wait-Process -Id {processId}\n"
            + "Start-Sleep -Milliseconds 400\n"
            + $"Copy-Item -Path '{Escape(stagingDirectory)}\\*' -Destination '{Escape(appDirectory)}' -Recurse -Force\n"
            + $"Start-Process -FilePath '{Escape(appDirectory)}\\PostAwa.exe'\n"
            + $"Remove-Item -LiteralPath '{Escape(stagingDirectory)}' -Recurse -Force\n"
            + "Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force\n";
        File.WriteAllText(script, content);
        var start = new System.Diagnostics.ProcessStartInfo("powershell")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments =
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
        };
        System.Diagnostics.Process.Start(start);
        Environment.Exit(0);
    }

    private static string Escape(string value) => value.Replace("'", "''");

    private static PostAwaUpdateInfo Failure(string message) =>
        new(false, CurrentVersionText, null, null, null, 0, null, null, message);

    private static Version? ParseVersion(string tag)
    {
        var text = tag.Trim().TrimStart('v', 'V');
        var cut = text.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            text = text[..cut];
        }

        return Version.TryParse(text, out var version) ? version : null;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PostAwa-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
