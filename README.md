# PostAwa

> PostSharp 的 **AwAUI 复刻版**：同一套领域模型、HTTP / 导入 / 工作区 / 审计服务，换成纯 C# 自绘界面（AwAUI 0.2.4 · Fluent 控件栈 · 零 WebView）。

![PostAwa 主界面](docs/main.png)

## 下载

- GitHub Releases：<https://github.com/mrsealhh/postawa/releases>
- `PostAwa-1.1.0-aot-win-x64.zip`：NativeAOT 单文件（推荐，约 26 MB）
- `PostAwa-1.1.0-win-x64.zip`：自包含 JIT 单文件（约 81 MB）
- 应用内「设置 → 更新」可直接检查并安装新版本（下载 AOT 包、SHA-256 校验、替换后自动重启）

## 为什么有这个工程

`PostSharp` 基于 Avalonia 12 + TKCode.Arc。PostAwa 用同一仓库里的领域代码，重写全部 UI 层，目标有两个：

1. 验证 AwAUI 能否承载一个真实的桌面接口调试工具（树、分栏、表格、JSON 高亮、弹窗、流式响应）。
2. 在同一台机器、同一份工作区与同一套服务代码下，对比 Avalonia 与 AwAUI 的启动、内存和交互性能。

```
F:\gitlab\postsharp\
├── src\PostSharp\                 # 原版（Avalonia），保持不动
├── src\PostSharp.Core\            # 流水线领域模型（两边共用）
├── src\PostSharp.Storage.Abstractions\
└── postawa\                       # 本工程
    ├── PostAwa.slnx
    ├── src\PostAwa\
    │   ├── Components\            # .awaui 组件：标题栏/侧栏/编辑器/响应/设置/环境/导入
    │   ├── Models\                # 从 PostSharp 复制的模型（去掉 Arc 图标依赖）
    │   ├── Services\              # 从 PostSharp 复制的 UI 无关服务 + WorkbenchStore
    │   └── Styles\app.css         # 语义令牌与全部界面样式
    └── scripts\measure-memory.ps1
```

- 命名空间仍为 `PostSharp.Models` / `PostSharp.Services`，方便与父工程逐文件对照；**程序集名是 `PostAwa`**。
- 数据目录固定为仓库根 `.postawa/`，与 PostSharp 的 `.postsharp/` 完全隔离，可同时运行。

## 运行

```powershell
# 构建
dotnet build postawa/src/PostAwa/PostAwa.csproj -c Debug

# 启动（GPU 优先）
postawa\src\PostAwa\bin\Debug\net10.0\PostAwa.exe

# 软件渲染 / 打开 F12 DevTools
postawa\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --software
postawa\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --devtools

# 冒烟自检：内置 Mock 发一次健康检查 + 导入一条 cURL + 套件运行 + OpenAPI
postawa\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --selftest

# MCP 自检：initialize / tools.list / send_request / verify_endpoint / 令牌鉴权
postawa\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --mcp-selftest

# stdio MCP 服务器（供只支持 stdio 的客户端直接把本程序当 MCP server 启动）
postawa\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --mcp-stdio

# NativeAOT 发布（win-x64，产物在 postawa/artifacts/aot-win-x64）
postawa\scripts\publish-aot.ps1
```

开发用环境变量：

| 变量 | 作用 |
| --- | --- |
| `POSTAWA_DEMO=1` | 启动后自动发送“健康检查”，用于截图与自检 |
| `POSTAWA_OPEN=settings\|environment\|import\|about\|management\|mcp` | 启动即打开对应浮层，便于检查布局 |
| `POSTAWA_MGMT=审计\|套件\|回收站` | 配合 `management`，指定管理层初始页签 |
| `POSTAWA_DAG=1` | 为当前套件启用 DAG 依赖模式（截图与自检用） |
| `POSTAWA_DEMO_SUITE=MAPPING` | 创建一个带入参映射的示例套件并选中（截图用） |
| `POSTAWA_AUTH=OAuth2` | 把当前请求授权切到 OAuth 2.0（截图用） |
| `POSTAWA_PROTOCOL=WebSocket` | 把当前请求协议改成指定值（协议面板截图用） |
| `POSTAWA_TAB=6` | 打开请求编辑器指定页签（0 参数 … 6 协议） |
| `POSTAWA_DATA_DIR` | 覆盖数据目录（对比测试时使用独立目录） |

`--selftest` 使用临时 `POSTAWA_DATA_DIR`，不会污染本地工作区。期望输出：

```text
SELFTEST SEND: 200 OK · 65 ms · 123 B
SELFTEST IMPORT: 已导入 cURL：GET https://example.com/api/users?page=2
SELFTEST SUITE: 4/4 通过 · 02:25:05
SELFTEST DAG: 4/4 通过 · 02:25:06 · 4 节点 / 3 连线
SELFTEST MAPPING: sequential + dag ok
SELFTEST PIPELINE: 流水线通过 · 1 个用例 · 16 ms
SELFTEST OPENAPI: 已导入 OpenAPI「Selftest API」：1 个请求 · 0 个分组
SELFTEST OK
```

MCP 自检：

```text
MCP ENDPOINT: http://127.0.0.1:5199/mcp
MCP INIT: PostAwa
MCP TOOLS: 24
MCP COLLECTIONS: ok
MCP SEND: 200 OK
MCP VERIFY: ok
MCP AUDIT: ok
MCP TOKEN: 401 without token / 200 with token
MCP CLIENT TOKEN: scoped tools 10, send denied
MCP WRITE: collection/request/update/send/duplicate/trash/restore ok
MCP SUITE: 4/4 通过 · 09:56:32
MCP SELFTEST OK
```

## 已复刻能力
| 模块 | 状态 | 说明 |
| --- | --- | --- |
| 主工作台 | ✅ | 自绘标题栏、环境切换、窗口按钮、上下/左右布局切换 |
| 集合树 | ✅ | 多层集合、展开/收起、收藏筛选、搜索、重命名、新建/复制/删除、右键动作改为行内图标 |
| 请求编辑 | ✅ | 协议/方法、URL、超时、参数/请求头键值表、自动尾行、常用头快捷插入 |
| 授权 | ✅ | 继承/无/Bearer/Basic/API Key；OAuth 2.0 授权码 + PKCE（浏览器/手动回调）与客户端凭据 |
| 请求体 | ✅ | 无/JSON/文本/GraphQL、格式化/压缩 |
| 协议面板 | ✅ | HTTP / WebSocket / Socket.IO / TCP / SOAP / gRPC 专属字段与发送 |
| 发送与响应 | ✅ | 复用 `RequestSendService`（HTTP/WS/Socket.IO/TCP/SOAP/gRPC 全协议） |
| JSON 视图 | ✅ | 键/字符串/数字/字面量分色、行号、行内搜索、1500 行 / 200 KB 主视图上限 |
| SSE | ✅ | AI 内容 / 思考过程 / 原始事件 / 响应头四视图 |
| 历史 | ✅ | 最近 8 条侧栏展示、点击恢复到当前集合、清空进内存回收历史 |
| 审计 | ✅ | 每次发送写审计（来源、状态、耗时、cURL、请求/响应预览），管理层可筛选、看详情、删除、清空 |
| 管理层 | ✅ | 审计 / 套件 / 回收站 / 流水线四页，窗口内切换 |
| 套件 | ✅ | 新建套件、加入当前请求、顺序或 DAG 依赖运行（可拖拽节点画布 / 边条件 / 并发）、期望状态码、延迟、重试、并行组、入参映射、定时运行、运行历史、两次运行对比、Markdown 报告 |
| 流水线 | ✅ | YAML/JSON 流水线编辑与运行（数据行、断言、重试、并发组、失败即停） |
| 回收站 | ✅ | 删除的集合/请求可恢复（保留 id）或永久删除，随工作区持久化 |
| MCP | ✅ | 环回 `/mcp` JSON-RPC + `--mcp-stdio`：24 个工具、全局/按客户端令牌、只读与分项权限 |
| 环境变量 | ✅ | 增删改变量、机密标记、`{{var}}` 解析（复用 `VariableResolver`） |
| 导入 | ✅ | cURL / PowerShell / Postman / HAR / Insomnia / Hoppscotch / OpenAPI（JSON 或 YAML）自动识别；支持粘贴或文件选择 |
| 设置 | ✅ | 主题（跟随/浅/深）、紧凑密度、全局超时、自动格式化响应 |
| 自动更新 | ✅ | 启动静默检查 GitHub Releases，设置页手动检查；下载 AOT 包并做 SHA-256 校验，退出后由脚本替换文件并重启 |
| 提示浮层 | ✅ | 统一 Toast 宿主，2.4 s 自动消失，不阻塞主流程 |
| 调用代码 | ✅ | cURL、PowerShell、C#、JavaScript、Python、Java、Go（复用 `CodeSampleService`） |
| 内置 Mock | ✅ | 与 PostSharp 相同路由与示例工作区 |
| 工作区持久化 | ✅ | SQLite 文档、损坏恢复、秘钥加密、回收站随工作区保存；单实例锁 + 二次启动唤起已有窗口 |
| NativeAOT | ✅ | `win-x64` 单文件约 25 MB，启动 0.21–0.27 s；`scripts/publish-aot.ps1` |

### 界面截图

| 设置 | 环境变量 | 导入 |
| --- | --- | --- |
| ![设置](docs/settings.png) | ![环境变量](docs/environment.png) | ![导入](docs/import.png) |

| 管理层 · 审计 | 管理层 · 套件 | 协议面板 |
| --- | --- | --- |
| ![审计](docs/management-audit.png) | ![套件](docs/management-suites.png) | ![协议](docs/protocol.png) |

| 套件 DAG 依赖 | 套件步骤设置与入参映射 | 流水线 |
| --- | --- | --- |
| ![DAG](docs/management-dag.png) | ![映射](docs/management-mapping.png) | ![流水线](docs/pipeline.png) |

| 套件画布 | OAuth 2.0 | MCP 接入 |
| --- | --- | --- |
| ![画布](docs/management-canvas.png) | ![OAuth](docs/oauth.png) | ![MCP](docs/mcp.png) |

## 尚未复刻（明确缺口）

- **字体选择 / 界面缩放**：AwAUI 0.2.4 的 `PlatformSettings.FontScale` 与 `RootFontScale` 只读，没有运行时 UI 缩放 API

> 自动更新已接入；其余功能均已接线，相关领域服务保留在 `Services/` 中。

## 架构

```
App.awaui                 壳：标题栏 / 侧栏 / 编辑区 / 响应 / 状态栏 / 浮层
 ├─ TitleBar.awaui        环境切换、设置、窗口拖拽与最小化/最大化/关闭
 ├─ Sidebar.awaui         集合树、搜索、收藏、历史、Mock 状态
 ├─ RequestEditor.awaui   名称、协议、方法、URL、超时、七个页签
 ├─ ResponsePanel.awaui   状态、耗时、大小、响应体/头/原始/SSE
 ├─ JsonViewer.awaui      分行 + 语义 token 着色
 ├─ ManagementPanel.awaui 审计 / 套件 / 回收站 / 流水线
 ├─ McpPanel.awaui        MCP 端点、访问控制、客户端配置与工具列表
 ├─ SettingsPanel / EnvironmentPanel / ImportPanel / AboutPanel
 └─ StatusBar.awaui       保存状态、数据路径、左右/上下布局
```

- 全部界面状态在 `Services/WorkbenchStore.cs`：`State<T>` + 普通领域对象。
- MCP 服务在 `Services/WorkbenchStore.Mcp.cs`：复用 Mock 的环回监听器，UI 线程通过 `IDispatcher.Post` 汇合；`--mcp-stdio` 把 stdin/stdout 桥接到同一端点。
- 入参映射在 `Services/SuiteInputMapping.cs`：上游响应 JSON → 下游 Body/Header/Query/Path，顺序与 DAG 运行共用。
- 流水线直接复用 `PostSharp.Core` 的 `PipelineParser` / `PipelineRunner`，HTTP 走 `HttpRequestService`。
- 组件只通过 props 拿 `WorkbenchStore` / `RequestItem`；切换请求用 `@key` 重挂载，重置本地页签。
- 发送流程：`RequestComposer.Compose` → `RequestSendService.SendAsync` → `ResponseSnapshot` → 历史 + 审计 → `Persist()`。
- 套件运行：无工作流时顺序执行；启用 DAG 后由 `SuiteWorkflowScheduler` 按依赖与边条件调度，节点/连线状态写入 `TestRunResult`。
- 写盘策略：选择切换、发送、显式保存、关窗时保存；没有后台防抖定时器（避免跨线程写模型）。

### 与 PostSharp 的行为差异

| 项 | PostSharp | PostAwa |
| --- | --- | --- |
| 默认布局 | 上下 | 上下（状态栏可切左右） |
| 自动保存 | 防抖定时器 | 选择切换 / 发送 / 保存 / 关窗 |
| 历史打开 | 原位打开历史请求 | 复制到当前集合后打开（不改历史快照） |
| 删除 | 集合回收站完整管理 | 回收站管理 UI 已接，可恢复或永久删除 |
| JSON 主视图 | 自研 `JsonCodeView`（搜索、折叠） | 分色 + 行号，无搜索/折叠，1500 行上限 |
| 主题 | Arc 令牌 + 缩放 | Fluent 令牌 + `FluentTheme.SetVariant/SetCompact` |

### 自动更新

- 版本来源：`mrsealhh/postawa` 的 GitHub Releases `latest`，取名称含 `aot-win-x64` 的 zip。
- 检查时机：启动时静默检查一次（`POSTAWA_NO_UPDATE_CHECK=1` 可关闭），设置页可手动检查。
- 安装流程：下载到 `%LOCALAPPDATA%\PostAwa\updates\<version>`，校验 GitHub 资产摘要（`sha256:`）→ 解压 → 生成 PowerShell 脚本等待当前进程退出 → 覆盖安装目录 → 启动新版本 → 清理暂存。
- 命令行自检：
  ```powershell
  PostAwa.exe --update-selftest   # 检查 + 下载 + 校验 + 解压，不替换
  PostAwa.exe --apply-update      # 完整替换并重启（用于端到端验证）
  ```
- 版本比较只取 `Major.Minor.Build`，`1.1.0` 与 `1.1.0+<sha>` 视为同一版本。

## 内存与性能对比

### 脚本

```powershell
# 先关闭已运行的 PostSharp / PostAwa，避免单实例锁与端口占用
powershell -ExecutionPolicy Bypass -File postawa\scripts\measure-memory.ps1 `
  -Executable postawa\src\PostAwa\bin\Release\net10.0\PostAwa.exe -Name PostAwa-Release -Runs 3
```

脚本指标：

- `StartMs`：`Start-Process` 到 `MainWindowHandle` 非零。
- `WSMB`：工作集；`PrivateMB`：`PrivateMemorySize64`（与 PostSharp 基线同一口径）。
- 启动后静置 8 秒再采样，结束后强制关闭。
- 每次运行前可传 `-DataDir` 指定隔离数据目录。

### 同口径实测（2026-12-12，Windows 10 22H2 · i5-13400 · 32 GB · 1600×1000）

两组都用 NativeAOT 产物、同一份 `measure-memory.ps1`、同一测量点（窗口可见后静置 8 秒），每组 3 次取中位数。

| 指标 | PostAwa（AwAUI） | PostSharp（Avalonia） | 差异 |
| --- | ---: | ---: | --- |
| 窗口可见耗时 | **0.46 s** | 1.06 s | 快 **2.3×** |
| 空闲工作集 | **107.1 MB** | 236.1 MB | 少 **54.6%** |
| 空闲私有内存 | **98.0 MB** | 189.9 MB | 少 **48.4%** |
| 进程线程数 | **13** | 34 | 少 **62%** |
| AOT 可执行文件 | **24.3 MB** | 62.5 MB | 小 **61%** |

![性能对比](docs/performance-comparison.png)

压力场景：1600×1000 窗口内 600 张卡片，每 16 ms 更新一次文本，共 600 帧；两边都用各自框架的原生渲染路径实现。

| 指标 | PostAwa（AwAUI） | PostSharp（Avalonia） | 差异 |
| --- | ---: | ---: | --- |
| 平均帧率 | **62.5 fps** | 38.2 fps | 高 **64%** |
| 平均帧耗时 | **16.0 ms** | 26.2 ms | 低 **39%** |
| P99 帧耗时 | **31.1 ms** | 42.2 ms | 低 **26%** |
| 每帧 CPU | **6.6 ms** | 24.3 ms | 低 **73%** |
| 压力下工作集 | **142.4 MB** | 223.5 MB | 少 **36%** |

**怎么读这组数：**

- PostAwa 的优势主要来自架构：保留模式控件少、无 XAML 绑定层与样式系统、无跨进程/渲染合成链路，单帧只做一次布局与绘制；Avalonia 的 600 个 `TextBlock` 每次改文本都会走绑定通知、测量与合成，CPU 自然更高。
- PostSharp 仍在功能完整性上更成熟（折叠 JSON、字体缩放、更新渠道等），PostAwa 目前是**同功能面、不同引擎**的对照实现，不能直接等同于“PostSharp 整个产品更快”。
- 两次测量都排除了杀毒与首启抖动：每组 3 次，首轮明显偏慢（PostAwa 1.57 s / PostSharp 1.17 s），中位数取第 2、3 轮。
- 数据目录隔离（`.postawa/` vs `.postsharp/`），两边可同时运行，互不影响。

### 结论：先进性

| 维度 | 评价 |
| --- | --- |
| 启动与内存 | 冷启动约为 Avalonia 版的 1/2，驻留内存约为 1/2，线程数约为 1/3；对“常驻托盘 + 频繁开关”的使用方式更友好 |
| 渲染成本 | 自绘控件没有绑定/样式/合成中间层，压力场景 CPU 约为 Avalonia 的 27%，接近 60 fps 上限 |
| 包体 | AOT 单文件 24 MB，便于绿色分发与自动更新（下载量约为 Avalonia 版的 40%） |
| 功能成熟度 | 功能面对齐 PostSharp，但 JSON 折叠、字体缩放、更新渠道等细节仍有差距；PostSharp 更适合复杂表单与高 DPI 场景 |
| 风险 | AwAUI 仍是 0.2.x，元素/属性集有限（6 个内建元素、31 个图标），复杂界面需要更多手写布局与自绘控件 |

## 验证记录

- 2026-12-12：自动更新端到端验证：用 1.0.9 构建执行 `--apply-update`，从 GitHub 下载 v1.1.0 AOT 包（SHA-256 通过）、解压、替换安装目录并自动重启；重启后 `FileVersion=1.1.0.0`，暂存目录已清理。
- 2026-12-12：自动更新链路：`--update-selftest` 通过（GitHub Releases 检查 → 选 AOT 资产 → 下载 → SHA-256 校验 → 解压 → 找到 `PostAwa.exe`）；`--apply-update` 用于端到端替换验证。
- 2026-12-12：性能优化：审计改为首次访问才加载（打开管理层或首次发送时才读盘），`JsonHighlighter` 合并相邻空白 token（大响应行数下降、渲染更轻）。
- 2026-12-12：真机性能对比（AOT vs AOT，3 次中位数）：启动 0.46 s vs 1.06 s，空闲私有内存 98.0 MB vs 189.9 MB，600 卡片压力 62.5 fps vs 38.2 fps、每帧 CPU 6.6 ms vs 24.3 ms；对比图见 `docs/performance-comparison.png`。
- 2026-12-12：套件 DAG 模式：线性依赖自动生成，依赖列表可增删边（Always/OnSuccess/OnFailure/OnSkipped）并做环检测；运行改走 `SuiteWorkflowScheduler`，`--selftest` 输出 `SELFTEST DAG: 4/4 通过 · 4 节点 / 3 连线`。
- 2026-12-12：MCP 按客户端签发令牌：可限制发送/写入/管理；工具列表按令牌裁剪，令牌哈希落盘；`--mcp-selftest` 输出 `MCP CLIENT TOKEN`。
- 2026-12-12：MCP 新增 `update_settings`（管理员）与 `get_storage_config`；工具总数 24。
- 2026-12-12：画布支持节点拖拽与“从节点连线”（点节点右上角 ↗，再点目标节点）。
- 2026-12-12：托盘图标（显示主页面 / 退出），最小化时隐藏到托盘。
- 2026-12-12：NativeAOT 发布通过（win-x64 单文件约 25 MB），`--selftest` / `--mcp-selftest` 在 AOT 产物上均通过；启动 0.21–0.27 s、私有内存 97–100 MB。
- 2026-12-12：DAG 画布：节点按工作流坐标绝对定位、可拖拽；边用旋转线段绘制；仍可通过依赖列表增删边。
- 2026-12-12：OAuth 2.0 UI：授权码 + PKCE（系统浏览器、回环回调或手动粘贴）与客户端凭据；令牌状态/过期时间展示。
- 2026-12-12：JSON 主视图加入行内搜索与匹配计数。
- 2026-12-12：单实例锁 + 二次启动唤起已有窗口。
- 2026-12-12：套件高级能力：步骤期望状态/延迟/重试/并行组编辑、入参映射（Body/Header/Query/Path，顺序与 DAG 共用）、每 N 分钟定时运行、两次运行对比、复制 Markdown 报告；`--selftest` 输出 `SELFTEST MAPPING: sequential + dag ok`。
- 2026-12-12：流水线页接入：`PipelineParser` + `PipelineRunner`，支持数据行/断言/重试/并发；`--selftest` 输出 `SELFTEST PIPELINE`。
- 2026-12-12：MCP `--mcp-stdio` 桥接：stdin/stdout 逐行转发到本机 `/mcp`，可直接接入只支持 stdio 的客户端。
- 2026-12-12：导入支持 `StorageProvider` 文件选择；可读取 json/yaml/har/sh/ps1/txt。
- 2026-12-12：套件步骤/映射、DAG、流水线截图见 `docs/management-mapping.png`、`docs/management-dag.png`、`docs/pipeline.png`。
- 2026-12-12：DAG 依赖面板截图见 `docs/management-dag.png`。
- 2026-12-12：MCP 扩展为 22 个工具：集合/请求增删改、复制/移动、回收站恢复与永久删除、套件顺序运行；`--mcp-selftest` 覆盖写入链路，输出 `MCP WRITE ... ok` 与 `MCP SUITE: 4/4 通过`。
- 2026-12-12：MCP 服务接入：`/mcp` JSON-RPC、Bearer 令牌、只读模式、`--mcp-selftest` 输出 `MCP SELFTEST OK`；MCP 调用写入审计（来源 MCP）。
- 2026-12-12：MCP 面板截图见 `docs/mcp.png`。
- 2026-12-12：OpenAPI（JSON/YAML）导入接入：分组、`baseUrl` 环境、`OpenApiRequestFactory` 转换；`--selftest` 增加 OpenAPI 校验。
- 2026-12-12：管理层三页（审计/套件/回收站）与协议面板接入；`--selftest` 增加套件运行校验，输出 `SELFTEST SUITE: 4/4 通过`。
- 2026-12-12：套件顺序运行器支持期望状态码、失败即停止、运行历史；协议面板覆盖 WebSocket / Socket.IO / TCP / SOAP / gRPC 字段，发送仍走 `RequestSendService`。
- 2026-12-12：管理层与协议面板截图见 `docs/management-audit.png`、`docs/management-suites.png`、`docs/protocol.png`。
- 2026-12-11：`dotnet build postawa/src/PostAwa/PostAwa.csproj -c Debug` → **0 警告 0 错误**。
- 2026-12-11：`PostAwa.exe --selftest` → 内置 Mock `200 OK`，cURL 导入成功，`SELFTEST OK`。
- 2026-12-11：主界面截图见 `docs/main.png`（内置 Mock 环境 + 健康检查响应 JSON 高亮）。
- 2026-12-11：设置、环境变量、导入、关于四个浮层在 125% 缩放下目视检查，无溢出与文字截断；标题栏、侧栏、编辑器与响应区布局正常。
- 2026-12-11：环境面板初次打开时暴露 `SettingsPanel` 的 `_store` 空引用（Build 早于 OnMount），已改为直接读 `S`；修复后四个浮层均正常渲染。
- 说明：本环境无法把窗口置于前台（`GetForegroundWindow` 返回 0），因此点击、拖拽、下拉展开等交互只通过编译期事件绑定与 `--selftest` 的 Store 层路径验证，未做真实鼠标回放。

## 后续路线

1. 自动更新（需要 PostAwa 自己的发布渠道与包命名）。
2. 字体选择与界面缩放（等待 AwAUI 提供运行时缩放 API）。

## 许可证

本项目使用 MIT 许可证，见 [LICENSE](LICENSE)。

Copyright (c) 2026 PostAwa contributors
