# 性能对比基准

本目录用于复现 README「内存与性能对比」中的数字。

## 目录

| 路径 | 作用 |
| --- | --- |
| `AvaloniaStress/` | 最小 Avalonia 12.1.4 压力程序：600 张卡片，每 16 ms 更新文本，共 600 帧 |
| `PostAwaStress/` | 同样的场景，用 AwAUI 0.2.4 实现 |
| `benchmark-data.json` | 本轮真机采样（3 次运行） |
| `plot_comparison.py` | 生成 `docs/performance-comparison.png` |

## 复现步骤

```powershell
cd postawa

# 1. 压力场景（两次输出 BENCH JSON）
dotnet build benchmarks\PostAwaStress\PostAwaStress.csproj -c Release
dotnet build benchmarks\AvaloniaStress\AvaloniaStress.csproj -c Release
.\benchmarks\PostAwaStress\bin\Release\net10.0\PostAwaStress.exe
.\benchmarks\AvaloniaStress\bin\Release\net10.0\AvaloniaStress.exe

# 2. 启动 / 内存（先关闭已运行的实例）
powershell -ExecutionPolicy Bypass -File scripts\measure-memory.ps1 `
  -Executable postawa\artifacts\aot-win-x64\PostAwa.exe -Name PostAwa-AOT -Runs 3 -SettleSeconds 8

# 3. 图表
pip install matplotlib
python benchmarks\plot_comparison.py
```

## 口径

- 启动：`Start-Process` 到 `MainWindowHandle` 非零。
- 空闲内存：窗口可见后静置 8 秒再采样工作集与 `PrivateMemorySize64`。
- 压力：1600×1000 窗口，600 张 70×28 卡片，每 16 ms 全量更新一次文本，共 600 帧；记录平均帧耗时、P99、每帧 CPU 与进程内存。
- 两边都使用各自框架的原生渲染路径（Avalonia：`Canvas` + `TextBlock`；AwAUI：flex 布局 + `State<int>`），场景等价但不共享控件实现。
