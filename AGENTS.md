# PostAwa 开发约定（AwAUI 版）

本目录是 `PostSharp` 的 AwAUI 复刻版。领域模型与服务复用父仓库 `src/PostSharp`、`src/PostSharp.Core`、`src/PostSharp.Storage.Abstractions`，只重写 UI 层。
## 构建与验证

```powershell
dotnet build src/PostAwa/PostAwa.csproj -c Debug
.\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --selftest   # 内置 Mock 发送 + cURL 导入冒烟
.\src\PostAwa\bin\Debug\net10.0\PostAwa.exe --devtools   # F12 元素检查器
```

- 交付标准：构建 **0 警告 0 错误**，`--selftest` 输出 `SELFTEST OK`。
- 数据目录：项目根 `.postawa/`（SQLite 文档 + 审计），环境变量 `POSTAWA_DATA_DIR` 可覆盖。**不要复用它写 PostSharp 的 `.postsharp/`**，否则无法做内存与性能对比。
- 截图：`docs/main.png`，界面改动后重新截取。

## AwAUI 0.2.4 实测约束（踩过的坑）

- `.awaui` 属性表达式里**不能再嵌双引号**：`@onclick="() => Foo("x")"` 会报 `AW4003`。字符串参数一律收进无参方法，或用 `@(cond ? a : b)` 时把结果放进 `@code` 属性。
- `ComboBox` 在 0.2.4 里没有 `Items`，用 `ItemsSource`。
- `<style scoped>` 不支持，只支持 `<style global>`；项目级样式走 `<AwAUIGlobalStylesheet>`（`Styles/app.css`）。
- `NumericUpDown.ValueChanged` 是 `Action<double?>`；干脆用原生 `<input>` + `@oninput` 更可控。
- 事件处理器必须是 `void`/`async void`（`Action<PointerEvent>`），`async Task` 方法组不能直接给 `@onclick`。
- 剪贴板：`Root.Input.Clipboard`（可空），不要 `new Clipboard()`。
- 只允许 6 个内建元素：`div / text / span / img / svg / input`；`textarea` 是合法的 intrinsic（见绑定文档），`pre`、`p`、`button` 等一律不行。
- `@foreach` 必须有 `@key`，否则 `AW4008`。
- Lucide 图标集只有 31 个：`Plus / Minus / X / Check / Copy / Search / Settings / Folder / Info / Sun / ArrowRight / Ellipsis / ThumbsUp / ThumbsDown / TriangleAlert / OctagonX / LayoutDashboard / MoreHorizontal / CircleCheck / Circle / Square?`（`Square` 不存在，改用 `div.maximize-glyph`）。
- 渲染第一帧的中文没有字体问题；如果看到乱码，先怀疑**文件本身被 PowerShell 转码**（见下）。

## 编码与文件写入

- 所有 `.cs` / `.awaui` / `.css` 都是 **UTF-8 无 BOM**。
- 禁止用 PowerShell 5.1 的 `Set-Content -Encoding UTF8/ASCII` 改写含中文的文件：它会把 UTF-8 当 GBK 读，产生“杞婚噺”式乱码，且 ASCII 会直接丢字符。
- 改文件优先用 edit / write 工具；必须用脚本时走 `[IO.File]::ReadAllText` + `UTF8Encoding($false)` + `[IO.File]::WriteAllText`。
- 测试数据目录 `.postawa/` 已被 `.gitignore` 忽略，不要提交。

## 代码约定

- 沿用父仓库：文件作用域命名空间、`_camelCase` 私有字段、始终大括号、结构化日志、集合返回值不为 null。
- UI 状态集中在 `Services/WorkbenchStore.cs` 的 `State<T>`；组件只读写 Store，不各自复制工作区状态。
- 组件通过 props 接收 `WorkbenchStore` 与 `RequestItem`；切换请求用 `@key` 强制重挂载，重置本地草稿状态。
- 新增功能先复用 `PostSharp.Services` 的现成服务（HTTP、导入、工作区、审计、Mock），不要在 UI 里重写协议逻辑。
- 大响应不进主视图：`JsonHighlighter` 上限 1500 行 / 200 KB。

## 已知 UI 行为

- 选中其它请求时自动保存（`SaveIfDirty`），没有后台防抖定时器，避免跨线程写模型。
- 主视图默认“上下”布局；状态栏可切“左右”。
- 删除集合/请求进入回收站列表并随工作区持久化，管理层「回收站」可恢复或永久删除。
- 管理层「审计」在首次打开时自动选中第一条；新发送的审计会在没有选中项时自动选中。
- 套件运行是顺序运行器：支持期望状态码、失败即停止、运行历史；条件步骤会标记跳过（DAG 运行器未接）。
- 套件可切换 DAG 依赖模式：首次启用自动生成线性边，依赖列表可增删边并检测环；增删步骤会重建线性依赖（自定义边会丢失）。
- DAG 运行走 `SuiteWorkflowScheduler`，边条件支持 Always / OnSuccess / OnFailure / OnSkipped；入参映射由 `SuiteInputMapping` 在发送前写入克隆请求。
- 步骤设置（期望状态/延迟/重试/并行组）、定时运行、运行对比与 Markdown 报告都在管理层「套件」页。
- DAG 画布节点按 `SuiteWorkflowNode.X/Y` 绝对定位，拖拽只改坐标并 `Persist()`；点节点右上角 ↗ 再点目标节点即可连线，边仍可通过依赖列表删除。
- OAuth 2.0 登录在请求编辑器「授权」页：授权码 + PKCE 走系统浏览器，回环回调或手动粘贴；令牌写入 `AuthorizationProfile` 并随工作区保存。
- JSON 主视图搜索只过滤已生成的 token 行，不会重新解析响应。
- 单实例：`Program.cs` 正常 UI 模式持有 `PostAwa.SingleInstance` 锁；二次启动通过 `AppActivation` 唤起并退出。
- 托盘：`PostAwaRuntime.Platform` 由 `Program.cs` 注入，`App` 创建 `TrayIcon`；最小化时隐藏窗口，托盘菜单负责恢复/退出。
- MCP 令牌：全局令牌来自设置，按客户端令牌只存 SHA256；工具按 `AllowSend/AllowWrite/AllowAdmin` 裁剪，`update_settings` 需要管理权限。
- NativeAOT：`scripts/publish-aot.ps1`；`win-x64` 单文件约 24 MB。AOT 对 `JsonNode`/`JsonArray.Add` 有 IL2026/IL3050 警告，但当前自检通过，新增反射式 JSON 代码前先跑 AOT 自检。
- 流水线页直接复用 `PostSharp.Core` 的 `PipelineParser` / `PipelineRunner`；改协议或运行语义时优先改 Core，不要复制实现。
- 协议面板（WebSocket / Socket.IO / TCP / SOAP / gRPC）字段齐全，发送统一走 `RequestSendService`。
- MCP 复用 Mock 的环回监听器，入口 `/mcp`；服务端读取模型必须经 `OnUiAsync`（`IDispatcher.Post`），发送在后台线程完成。
- MCP 工具增删时同步更新 `McpTools` 与 `--mcp-selftest` 校验，至少覆盖 initialize / tools.list / send_request / verify_endpoint / 写入链路 / 套件运行 / 令牌鉴权。
- MCP 写工具默认 `IsWrite = true`，只读模式下会被隐藏并拒绝调用；所有写操作结束后调用 `Persist()`。
- `POSTAWA_DEMO=1` 启动会自动发送“健康检查”，仅用于截图与自检。
- `POSTAWA_OPEN=settings|environment|import|about|management|mcp` 启动即打开对应浮层，便于截图与布局检查。
- `POSTAWA_MGMT=审计|套件|回收站|pipeline`、`POSTAWA_PROTOCOL=WebSocket`、`POSTAWA_TAB=6`、`POSTAWA_DAG=1`、`POSTAWA_DEMO_SUITE=MAPPING` 仅用于截图与自检。
- 图标统一用 `Styles/AppIcons.cs`（从 PostSharp 的 ArcIcons 提取同一套 Lucide 路径，59 个）。新增图标跑 `scripts/generate-icons.py`，不要手改生成文件。
- 平台后端按 RID 条件引用：Windows / Linux / macOS 各用 `AwAUI.Desktop.*`；AOT 不能跨 OS 编译，全平台包由 `.github/workflows/release.yml` 在原生 runner 上构建。
- 流水线中心在 `Components/PipelineCenter.awaui` + `Services/WorkbenchStore.Pipelines.cs`：YAML 是唯一事实来源，节点拖拽位置存 `.postawa/pipelines/.layout.json`，`POSTAWA_PIPELINE_GRAPH=1` / `POSTAWA_PIPELINE_EDIT=1` 可自动打开画布与节点设置便于截图。
- Cookie 管理器只展示 `SessionCookieJar` 的进程内 Cookie，不落盘；顶栏按钮与 `Components/CookiePanel.awaui`。
- 响应超过 8 MB 时 `ResponseSnapshot.IsTruncated` 为真，`ResponsePanel` 顶部有截断提示。
- 日志由 `Program.cs` 调用 `AppLog.Initialize`，设置保存时 `Reconfigure`；日志目录默认 `.postawa/logs`。
