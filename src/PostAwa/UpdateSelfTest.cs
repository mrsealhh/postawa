using PostAwa.Services;

namespace PostAwa;

/// <summary>校验自动更新链路：版本检查、资产选择、下载、SHA-256 校验与解压。</summary>
internal static class UpdateSelfTest
{
    public static async Task<int> ApplyAsync()
    {
        var info = await PostAwaUpdateService.CheckAsync().ConfigureAwait(false);
        if (info.Error is { Length: > 0 } error)
        {
            Console.WriteLine("UPDATER APPLY FAIL: " + error);
            return 1;
        }

        Console.WriteLine(
            $"UPDATER APPLY: current={info.CurrentVersion} latest={info.LatestVersion} "
                + $"asset={info.AssetName}"
        );
        if (!info.Available)
        {
            Console.WriteLine("UPDATER APPLY: 已是最新版本");
            return 0;
        }

        var lastPercent = -1;
        var progress = new Progress<double>(value =>
        {
            var percent = (int)(value * 100);
            if (percent != lastPercent && percent % 10 == 0)
            {
                lastPercent = percent;
                Console.WriteLine($"UPDATER PROGRESS: {percent}%");
            }
        });
        var staged = await PostAwaUpdateService
            .StageAsync(info, progress)
            .ConfigureAwait(false);
        Console.WriteLine("UPDATER APPLY: 已下载并解压到 " + staged);
        PostAwaUpdateService.ApplyAndRestart(staged);
        return 0;
    }

    public static async Task<int> RunAsync()
    {
        Console.WriteLine(
            "UPDATER CURRENT: " + PostAwaUpdateService.CurrentVersionText
        );
        var info = await PostAwaUpdateService.CheckAsync().ConfigureAwait(false);
        if (info.Error is { Length: > 0 } error)
        {
            Console.WriteLine("UPDATER SELFTEST FAIL: " + error);
            return 1;
        }

        Console.WriteLine(
            $"UPDATER RELEASE: latest={info.LatestVersion} available={info.Available}"
        );
        var older = new Version(0, 9, 0);
        Console.WriteLine(
            $"UPDATER SIMULATE: current=0.9.0 latest={info.LatestVersion} "
                + $"available={PostAwaUpdateService.IsNewer(older, Version.Parse(info.LatestVersion ?? "0.0.0"))}"
        );
        Console.WriteLine(
            $"UPDATER ASSET: {info.AssetName} {info.AssetSize / 1024d / 1024d:F2}MB"
        );
        if (string.IsNullOrEmpty(info.DownloadUrl))
        {
            Console.WriteLine("UPDATER SELFTEST FAIL: 发布中没有下载地址");
            return 1;
        }

        var staged = await PostAwaUpdateService
            .StageAsync(info with { Available = true })
            .ConfigureAwait(false);
        var executable = Path.Combine(staged, PostAwaUpdateService.ExecutableName);
        if (!File.Exists(executable))
        {
            Console.WriteLine($"UPDATER SELFTEST FAIL: 解压后没有 {PostAwaUpdateService.ExecutableName}");
            return 1;
        }

        var size = new FileInfo(executable).Length;
        Console.WriteLine($"UPDATER STAGE: {staged} · {PostAwaUpdateService.ExecutableName} {size / 1024d / 1024d:F2}MB");
        try
        {
            Directory.Delete(Path.GetDirectoryName(staged) ?? staged, recursive: true);
        }
        catch (Exception exception)
        {
            Console.WriteLine("UPDATER CLEANUP WARN: " + exception.Message);
        }

        Console.WriteLine("UPDATER SELFTEST OK");
        return 0;
    }
}
