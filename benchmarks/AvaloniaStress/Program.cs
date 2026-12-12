using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;

namespace AvaloniaStress;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        AppBuilder
            .Configure<StressApp>()
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
}

internal sealed class StressApp : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new StressWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed class StressWindow : Window
{
    private const int TargetFrames = 600;
    private readonly List<TextBlock> _cards = new();
    private readonly List<double> _intervals = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer;
    private TimeSpan _lastFrame;
    private TimeSpan _cpuStart;
    private bool _started;

    public StressWindow()
    {
        Title = "Avalonia Stress";
        Width = 1600;
        Height = 1000;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#F7F7F8"));

        var canvas = new Canvas();
        for (var index = 0; index < 600; index++)
        {
            var text = new TextBlock
            {
                Text = "0",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#1C1C1E")),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            var border = new Border
            {
                Width = 70,
                Height = 28,
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.Parse("#D8D8DE")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = text,
            };
            Canvas.SetLeft(border, 6 + (index % 20) * 74);
            Canvas.SetTop(border, 6 + (index / 20) * 32);
            canvas.Children.Add(border);
            _cards.Add(text);
        }

        Content = canvas;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTick;
        Opened += (_, _) =>
        {
            _cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
            _lastFrame = _clock.Elapsed;
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed;
        if (!_started)
        {
            _started = true;
            _lastFrame = now;
            _cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
            return;
        }

        _intervals.Add((now - _lastFrame).TotalMilliseconds);
        _lastFrame = now;
        var value = _intervals.Count.ToString();
        foreach (var card in _cards)
        {
            card.Text = value;
        }

        if (_intervals.Count < TargetFrames)
        {
            return;
        }

        _timer.Stop();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - _cpuStart;
        var totalMs = _intervals.Sum();
        var sorted = _intervals.OrderBy(item => item).ToList();
        var p99 = sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.99))];
        var payload = new
        {
            framework = "Avalonia 12.1.4",
            scene = "600 卡片文本更新",
            frames = _intervals.Count,
            fps = Math.Round(_intervals.Count / (totalMs / 1000d), 2),
            avgFrameMs = Math.Round(totalMs / _intervals.Count, 2),
            p99FrameMs = Math.Round(p99, 2),
            cpuPerFrameMs = Math.Round(cpu.TotalMilliseconds / _intervals.Count, 3),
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
