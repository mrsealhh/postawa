using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using PostAwaStress;

bool preferGpu = Array.IndexOf(args, "--software") < 0;

return AwAppBuilder
    .Create()
    .UsePlatformDetect()
    .UseGpuRenderer(preferGpu)
    .UseDefaultTextEngine()
    .ConfigureHost(host => host.UseFluentTheme())
    .Run<StressApplication>(args);

namespace PostAwaStress
{
    public sealed class StressApplication : Application
    {
        public override void OnFrameworkInitializationCompleted()
        {
            switch (Lifetime)
            {
                case DesktopApplicationLifetime desktop:
                    desktop.MainWindow = new Window(
                        new WindowOptions
                        {
                            Title = "PostAwa Stress",
                            Size = new Size(1600, 1000),
                            StartupLocation = WindowStartupLocation.CenterScreen,
                            Decorations = WindowDecorations.None,
                        }
                    )
                    {
                        Content = new StressPage(),
                    };
                    break;
                case SingleViewApplicationLifetime singleView:
                    singleView.MainView = new StressPage();
                    break;
            }
        }
    }

    internal static class BenchOutput
    {
        public static void Write(
            string framework,
            string scene,
            int frames,
            double fps,
            double avgMs,
            double p99Ms,
            double cpuPerFrameMs
        )
        {
            var payload = new
            {
                framework,
                scene,
                frames,
                fps = Math.Round(fps, 2),
                avgFrameMs = Math.Round(avgMs, 2),
                p99FrameMs = Math.Round(p99Ms, 2),
                cpuPerFrameMs = Math.Round(cpuPerFrameMs, 3),
                workingSetMb = Math.Round(
                    Process.GetCurrentProcess().WorkingSet64 / 1024d / 1024d,
                    1
                ),
                privateMb = Math.Round(
                    Process.GetCurrentProcess().PrivateMemorySize64 / 1024d / 1024d,
                    1
                ),
            };
            Console.WriteLine("BENCH " + JsonSerializer.Serialize(payload));
            Console.Out.Flush();
            Environment.Exit(0);
        }
    }
}
