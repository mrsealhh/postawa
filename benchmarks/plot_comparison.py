import json
import statistics
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
from matplotlib import font_manager

ROOT = Path(__file__).resolve().parent
OUT = ROOT.parent / "docs" / "performance-comparison.png"
DATA = json.loads((ROOT / "benchmark-data.json").read_text(encoding="utf-8"))

for candidate in ("Microsoft YaHei", "SimHei", "Noto Sans CJK SC"):
    try:
        font_manager.findfont(candidate, fallback_to_default=False)
    except Exception:
        continue
    plt.rcParams["font.sans-serif"] = [candidate]
    break
plt.rcParams["axes.unicode_minus"] = False

AWA = "#2563eb"
AVALONIA = "#f59e0b"
TEXT = "#1f2937"
MUTED = "#6b7280"


def median(values):
    return statistics.median(values)


def spread(values):
    return max(values) - min(values)


def draw(ax, title, awa_values, ava_values, unit, lower_better=True, awa_label=None, ava_label=None):
    awa = median(awa_values) if isinstance(awa_values, list) else awa_values
    ava = median(ava_values) if isinstance(ava_values, list) else ava_values
    awa_low = (awa - min(awa_values)) if isinstance(awa_values, list) else 0
    awa_high = (max(awa_values) - awa) if isinstance(awa_values, list) else 0
    ava_low = (ava - min(ava_values)) if isinstance(ava_values, list) else 0
    ava_high = (max(ava_values) - ava) if isinstance(ava_values, list) else 0
    bars = ax.bar(
        [0, 1],
        [awa, ava],
        width=0.62,
        color=[AWA, AVALONIA],
        yerr=[[awa_low, ava_low], [awa_high, ava_high]],
        capsize=4,
        error_kw={"ecolor": "#111827", "elinewidth": 1, "alpha": 0.75},
    )
    ax.set_title(title, fontsize=11, color=TEXT, pad=8)
    ax.set_xticks([0, 1])
    ax.set_xticklabels(
        [awa_label or DATA["postawa"]["label"], ava_label or DATA["postsharp"]["label"]],
        fontsize=8.5,
        color=MUTED,
    )
    ax.tick_params(axis="y", labelsize=8, colors=MUTED)
    ax.grid(axis="y", color="#e5e7eb", linewidth=0.8)
    ax.set_axisbelow(True)
    for spine in ("top", "right"):
        ax.spines[spine].set_visible(False)
    for spine in ("left", "bottom"):
        ax.spines[spine].set_color("#d1d5db")
    for bar, value, high in zip(bars, (awa, ava), (awa_high, ava_high)):
        ax.text(
            bar.get_x() + bar.get_width() / 2,
            value + high + (max(awa, ava) * 0.02),
            f"{value:.2f} {unit}" if isinstance(value, float) else f"{value} {unit}",
            ha="center",
            va="bottom",
            fontsize=8.5,
            color=TEXT,
        )
    ax.set_ylim(bottom=0)
    ax.margins(y=0.16)


postawa = DATA["postawa"]
postsharp = DATA["postsharp"]
awa = DATA["awaStress"]
ava = DATA["avaloniaStress"]

fig, axes = plt.subplots(2, 4, figsize=(15.2, 7.8))
fig.suptitle(
    "PostAwa (AwAUI) vs PostSharp (Avalonia) 桌面性能对比\n"
    + DATA["machine"]
    + " · 3 轮中位数 + 极值 · NativeAOT · 600 卡片 / 600 帧",
    fontsize=13,
    color=TEXT,
    y=0.98,
)

draw(axes[0][0], "启动到窗口 (ms ↓)", postawa["startupMs"], postsharp["startupMs"], "ms",
     awa_label="PostAwa AOT", ava_label="PostSharp AOT")
draw(axes[0][1], "空闲工作集 (MB ↓)", postawa["workingSetMb"], postsharp["workingSetMb"], "MB",
     awa_label="PostAwa AOT", ava_label="PostSharp AOT")
draw(axes[0][2], "空闲私有内存 (MB ↓)", postawa["privateMb"], postsharp["privateMb"], "MB",
     awa_label="PostAwa AOT", ava_label="PostSharp AOT")
draw(axes[0][3], "进程线程数 ↓", postawa["threads"], postsharp["threads"], "",
     awa_label="PostAwa AOT", ava_label="PostSharp AOT")
draw(axes[1][0], "AOT 可执行文件 (MB ↓)", postawa["binaryMb"], postsharp["binaryMb"], "MB")
draw(axes[1][1], "600 卡片 CPU/帧 (ms ↓)", awa["cpuPerFrameMs"], ava["cpuPerFrameMs"], "ms")
draw(axes[1][2], "600 卡片 FPS (↑)", awa["fps"], ava["fps"], "fps")
draw(axes[1][3], "600 卡片 P99 帧 (ms ↓)", awa["p99FrameMs"], ava["p99FrameMs"], "ms")

fig.text(
    0.5,
    0.015,
    "说明：PostAwa 与 PostSharp 均为 NativeAOT；压力场景各自使用原生框架实现同样的 600 卡片文本更新。"
    " 数据目录隔离、GPU 优先，数值越小越好（FPS 除外）。",
    ha="center",
    fontsize=8,
    color=MUTED,
)

fig.tight_layout(rect=(0, 0.03, 1, 0.94))
OUT.parent.mkdir(parents=True, exist_ok=True)
fig.savefig(OUT, dpi=160)
print(OUT)
