using System.Diagnostics;
using System.Text.Json.Nodes;
using AwAUI.Threading;
using AwAUI.UI;
using PostSharp.Models;

namespace PostAwa.Services;

/// <summary>
/// PostAwa 工作台的全部界面状态与动作。界面组件只读写这里的 <see cref="State{T}" />，
/// 请求执行、工作区持久化、审计与历史直接复用 PostSharp 的领域服务，保证两个版本的行为可比。
/// </summary>
public sealed partial class WorkbenchStore : IDisposable
{
    private const int MaxHistory = 200;
    private const int MaxAudit = 500;

    private readonly WorkspaceStore _workspaceStore = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly AuditStore _auditStore = new();
    private readonly RequestSendService _requests = new();
    private readonly MockApiServer _mockServer = new();
    private readonly List<RequestCollection> _collections = [];
    private readonly List<EnvironmentModel> _environments = [];
    private readonly List<HistoryEntry> _history = [];
    private readonly List<HistoryEntry> _recycledHistory = [];
    private readonly List<TestSuite> _suites = [];
    private readonly List<TrashedNode> _trashedNodes = [];
    private readonly List<AuditEntry> _audit = [];

    private CancellationTokenSource? _sendCts;
    private CancellationTokenSource? _suiteCts;
    private IDispatcher? _dispatcher;
    private Timer? _suiteTimer;
    private readonly Dictionary<Guid, DateTimeOffset> _autoRunAt = new();
    private bool _dirty;
    private bool _loaded;
    private bool _auditLoaded;
    private bool _disposed;
    private string? _startupNotice;
    private RequestCollection? _lastImportedCollection;
    private Guid? _activeEnvironmentId;
    private Guid? _restoreRequestId;
    private Guid? _restoreCollectionId;

    public AppSettings Settings { get; private set; } = new();

    public IReadOnlyList<HistoryEntry> History => _history;

    public IReadOnlyList<EnvironmentModel> Environments => _environments;

    public IReadOnlyList<AuditEntry> Audit => _audit;

    public IReadOnlyList<TestSuite> Suites => _suites;

    public IReadOnlyList<TrashedNode> TrashedNodes => _trashedNodes;

    public State<string> Filter { get; } = new(string.Empty);

    public State<string> FilterMode { get; } = new("全部");

    public State<IReadOnlyList<TreeRow>> Rows { get; } = new([]);

    public State<RequestItem?> SelectedRequest { get; } = new((RequestItem?)null);

    public State<RequestCollection?> SelectedCollection { get; } = new((RequestCollection?)null);

    public State<EnvironmentModel?> ActiveEnvironment { get; } = new((EnvironmentModel?)null);

    public State<bool> IsSending { get; } = new(false);

    public State<bool> CanCancel { get; } = new(false);

    public State<ResponseSnapshot?> Response { get; } = new((ResponseSnapshot?)null);

    public State<int> ResponseVersion { get; } = new(0);

    public State<string> SendError { get; } = new(string.Empty);

    public State<bool> IsDirty { get; } = new(false);

    public State<string> Toast { get; } = new(string.Empty);

    public State<int> ToastVersion { get; } = new(0);

    public State<string> MockStatus { get; } = new("Mock 未启动");

    public State<bool> IsMockRunning { get; } = new(false);

    public State<bool> IsSettingsOpen { get; } = new(false);

    public State<bool> IsEnvironmentOpen { get; } = new(false);

    public State<bool> IsAboutOpen { get; } = new(false);

    public State<bool> IsCookieOpen { get; } = new(false);

    public State<string> CookieHost { get; } = new("当前站点");

    public State<IReadOnlyList<SessionCookie>> SiteCookies { get; } = new([]);

    public State<int> CookieVersion { get; } = new(0);

    public State<bool> IsImportOpen { get; } = new(false);

    public State<bool> IsMcpOpen { get; } = new(false);

    public State<bool> IsManagementOpen { get; } = new(false);

    public State<string> ManagementTab { get; } = new("审计");

    public State<AuditEntry?> SelectedAuditEntry { get; } = new((AuditEntry?)null);

    public State<TestSuite?> SelectedSuite { get; } = new((TestSuite?)null);

    public State<TestRunResult?> SelectedSuiteRun { get; } = new((TestRunResult?)null);

    public State<int> AuditVersion { get; } = new(0);

    public State<int> SuiteVersion { get; } = new(0);

    public State<int> TrashVersion { get; } = new(0);

    public State<bool> IsRunningSuite { get; } = new(false);

    public State<string> SuiteMessage { get; } = new(string.Empty);

    public State<string> PipelineDraft { get; } = new(DefaultPipelineYaml);

    public State<PipelineRunResult?> PipelineResult { get; } = new((PipelineRunResult?)null);

    public State<string> PipelineMessage { get; } = new(string.Empty);

    public State<bool> IsPipelineRunning { get; } = new(false);

    public State<string> UpdateStatus { get; } = new(
        $"当前版本 {PostAwaUpdateService.CurrentVersionText}"
    );

    public State<PostAwaUpdateInfo?> AvailableUpdate { get; } = new((PostAwaUpdateInfo?)null);

    public State<bool> IsCheckingUpdate { get; } = new(false);

    public State<bool> IsApplyingUpdate { get; } = new(false);

    public State<double> UpdateProgress { get; } = new(0);

    private const string DefaultPipelineYaml = """
        name: Mock 冒烟流水线
        timeoutSeconds: 30
        stopOnError: true
        defaults:
          headers:
            Accept: application/json
        steps:
          - id: health
            name: 健康检查
            method: GET
            url: /api/health
            expect:
              status: 200

          - id: users
            name: 用户列表
            method: GET
            url: /api/users
            expect:
              status: 200

          - name: 回显
            method: POST
            url: /api/echo
            json:
              from: ${health.status}
            expect:
              status: 200
        """;

    public async Task CheckForUpdatesAsync(bool silent = false)
    {
        if (IsCheckingUpdate.Peek() || IsApplyingUpdate.Peek())
        {
            return;
        }

        IsCheckingUpdate.Value = true;
        UpdateStatus.Value = "正在检查更新…";
        try
        {
            var info = await PostAwaUpdateService
                .CheckAsync(CancellationToken.None)
                .ConfigureAwait(false);
            AvailableUpdate.Value = info;
            if (info.Error is { Length: > 0 } error)
            {
                UpdateStatus.Value = error;
                return;
            }

            UpdateStatus.Value = info.Available
                ? $"发现新版本 {info.LatestVersion}（当前 {info.CurrentVersion}）"
                : $"已是最新版本 {info.CurrentVersion}";
            if (info.Available && !silent)
            {
                ShowToast($"发现 PostAwa {info.LatestVersion}");
            }
        }
        catch (Exception exception)
        {
            UpdateStatus.Value = $"检查更新失败：{exception.Message}";
            Log.Warning(exception, "检查更新失败");
        }
        finally
        {
            IsCheckingUpdate.Value = false;
        }
    }

    public async Task ApplyUpdateAsync()
    {
        if (IsApplyingUpdate.Peek() || AvailableUpdate.Value is not { Available: true } info)
        {
            return;
        }

        IsApplyingUpdate.Value = true;
        UpdateProgress.Value = 0;
        UpdateStatus.Value = $"正在下载 {info.LatestVersion}…";
        try
        {
            var progress = new Progress<double>(value => UpdateProgress.Value = value);
            var staging = await PostAwaUpdateService
                .StageAsync(info, progress, CancellationToken.None)
                .ConfigureAwait(false);
            UpdateStatus.Value = "下载完成，正在重启并替换文件…";
            PostAwaUpdateService.ApplyAndRestart(staging);
        }
        catch (Exception exception)
        {
            UpdateStatus.Value = $"更新失败：{exception.Message}";
            IsApplyingUpdate.Value = false;
            Log.Error(exception, "应用更新失败");
        }
    }

    public void ResetPipelineDraft()
    {
        PipelineDraft.Value = DefaultPipelineYaml;
        PipelineResult.Value = null;
        PipelineMessage.Value = "已恢复示例流水线。";
    }

    public async Task RunPipelineAsync()
    {
        if (IsPipelineRunning.Peek())
        {
            return;
        }

        var parse = PipelineParser.Parse(PipelineDraft.Value, "postawa-pipeline.yaml");
        if (parse.HasErrors)
        {
            PipelineMessage.Value =
                "预检未通过："
                + string.Join(
                    " · ",
                    parse.Issues.Where(issue => issue.IsError).Take(4).Select(issue => issue.Message)
                );
            return;
        }

        IsPipelineRunning.Value = true;
        PipelineMessage.Value = "流水线运行中…";
        try
        {
            var environment = ActiveEnvironment.Value;
            var variables = environment is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : environment
                    .Variables.ActiveRows.Where(row => !row.IsSecret)
                    .GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        group => group.Key,
                        group => group.Last().Value,
                        StringComparer.OrdinalIgnoreCase
                    );
            var baseUrl =
                variables.TryGetValue("baseUrl", out var configured) && configured.Length > 0
                    ? configured
                    : MockBaseUrl;

            var runner = new PipelineRunner(new HttpRequestService());
            var result = await runner
                .RunAsync(
                    parse.Pipeline,
                    new PipelineRunOptions { BaseUrl = baseUrl, Variables = variables },
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            PipelineResult.Value = result;
            PipelineMessage.Value =
                (result.Passed ? "流水线通过" : "流水线失败")
                + $" · {result.Cases.Count} 个用例 · {result.ElapsedMs} ms";
            if (result.Notes.Count > 0)
            {
                PipelineMessage.Value += " · " + string.Join("；", result.Notes.Take(3));
            }
        }
        catch (Exception exception)
        {
            PipelineMessage.Value = $"流水线运行失败：{exception.Message}";
            Log.Error(exception, "运行流水线失败");
        }
        finally
        {
            IsPipelineRunning.Value = false;
        }
    }

    public State<bool> IsHistoryCollapsed { get; } = new(false);

    public State<bool> IsResponseExpanded { get; } = new(true);

    public State<bool> IsStackedLayout { get; } = new(false);

    public State<Guid?> EditingNodeId { get; } = new((Guid?)null);

    public State<string> RenameText { get; } = new(string.Empty);

    public State<int> RowsVersion { get; } = new(0);

    public State<int> HistoryVersion { get; } = new(0);

    public State<int> HistoryCount { get; } = new(0);

    public IReadOnlyList<string> Methods { get; } =
    [
        "GET",
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
        "HEAD",
        "OPTIONS",
    ];

    public IReadOnlyList<string> Protocols => RequestProtocol.All;

    public int ProtocolIndex(RequestItem request) =>
        Math.Max(0, RequestProtocol.All.ToList().IndexOf(RequestProtocol.Normalize(request.Protocol)));

    public void SetProtocol(RequestItem request, int index)
    {
        if (index >= 0 && index < RequestProtocol.All.Count)
        {
            request.Protocol = RequestProtocol.All[index];
            MarkDirty();
        }
    }

    public IReadOnlyList<string> BodyModes { get; } =
        ["None", "Json", "Text", "GraphQL", "Multipart"];

    public IReadOnlyList<string> AuthTypes { get; } =
    [
        "继承上级集合",
        "无认证",
        "Bearer 令牌",
        "Basic 认证",
        "API Key",
        "OAuth 2.0",
    ];

    public int MethodIndex(RequestItem request) =>
        Math.Max(0, Methods.ToList().IndexOf(request.Method.ToUpperInvariant()));

    public void SetMethod(RequestItem request, int index)
    {
        if (index >= 0 && index < Methods.Count)
        {
            request.Method = Methods[index];
            RebuildTree();
            MarkDirty();
        }
    }

    public int BodyModeIndex(RequestItem request) =>
        Math.Max(0, BodyModes.ToList().IndexOf(request.BodyMode));

    public void SetBodyMode(RequestItem request, int index)
    {
        if (index >= 0 && index < BodyModes.Count)
        {
            request.BodyMode = BodyModes[index];
            MarkDirty();
        }
    }

    public void AddUploadFiles(RequestItem request, IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(path => File.Exists(path)))
        {
            var file = new UploadFileItem
            {
                FilePath = path,
                FieldName = "file",
                SizeBytes = new FileInfo(path).Length,
            };
            request.UploadFiles.Add(file);
        }

        MarkDirty();
    }

    public void RemoveUploadFile(RequestItem request, UploadFileItem file)
    {
        request.UploadFiles.Remove(file);
        MarkDirty();
    }

    public int AuthTypeIndex(RequestItem request)
    {
        var auth = request.Auth;
        if (auth.AuthType != AuthKinds.Inherit)
        {
            return auth.AuthType switch
            {
                AuthKinds.None => 1,
                AuthKinds.Bearer => 2,
                AuthKinds.Basic => 3,
                AuthKinds.ApiKey => 4,
                AuthKinds.OAuth2 => 5,
                _ => 0,
            };
        }

        return 0;
    }

    public void SetAuthType(RequestItem request, int index)
    {
        request.Auth.AuthType = index switch
        {
            1 => AuthKinds.None,
            2 => AuthKinds.Bearer,
            3 => AuthKinds.Basic,
            4 => AuthKinds.ApiKey,
            5 => AuthKinds.OAuth2,
            _ => AuthKinds.Inherit,
        };
        if (index == 5)
        {
            request.Auth.EnsureOAuth2();
        }

        MarkDirty();
    }

    public string DescribeAuth(RequestItem request)
    {
        return AuthResolver.Describe(AuthResolver.Resolve(request));
    }

    public int EnvironmentIndex =>
        ActiveEnvironment.Value is { } environment
            ? _environments.IndexOf(environment)
            : -1;

    public IReadOnlyList<string> EnvironmentNames =>
        _environments.Select(environment => environment.Name).ToList();

    public void SetEnvironment(int index)
    {
        if (index >= 0 && index < _environments.Count)
        {
            SetEnvironment(_environments[index]);
        }
    }

    public string WorkspacePath => AppPaths.DatabaseFile;

    public string MockBaseUrl => _mockServer.BaseUrl;

    public void AttachDispatcher(IDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    internal Task<T> OnUiAsync<T>(Func<T> callback)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            return Task.FromResult(callback());
        }

        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _dispatcher.Post(() =>
        {
            try
            {
                completion.TrySetResult(callback());
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task;
    }

    internal Task OnUiAsync(Action callback) =>
        OnUiAsync(() =>
        {
            callback();
            return true;
        });

    public void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        AppPaths.EnsureRoot();
        Settings = _settingsStore.Load();
        _requests.TimeoutSeconds = Settings.RequestTimeoutSeconds;
        _requests.AutoFormatResponse = Settings.AutoFormatResponse;
        _requests.SseThinkingPath = Settings.SseThinkingPath;
        _requests.SseContentPath = Settings.SseContentPath;

        LoadWorkspace();
        StartMock();

        if (Settings.McpServiceMode != McpServiceModes.Disabled)
        {
            StartMcp();
        }

        if (_environments.Count == 0)
        {
            SeedWorkspace();
        }

        var activeId = _activeEnvironmentId ?? _environments.FirstOrDefault()?.Id;
        ActiveEnvironment.Value =
            _environments.FirstOrDefault(environment => environment.Id == activeId)
            ?? _environments.FirstOrDefault();

        SelectedSuite.Value = _suites.FirstOrDefault();
        SelectedSuiteRun.Value = SelectedSuite.Value?.Runs.FirstOrDefault();
        StartSuiteScheduler();

        var restoreRequest = _restoreRequestId is { } requestId ? FindRequest(requestId) : null;
        var restoreCollection = _restoreCollectionId is { } collectionId
            ? FindCollection(collectionId)
            : null;

        if (restoreRequest is not null)
        {
            SelectRequest(restoreRequest, persist: false);
        }
        else if (restoreCollection is not null)
        {
            SelectCollection(restoreCollection, persist: false);
        }
        else
        {
            var first = _collections.SelectMany(Flatten).SelectMany(c => c.Requests).FirstOrDefault();
            if (first is not null)
            {
                SelectRequest(first, persist: false);
            }
        }

        RebuildTree();
    }

    private void LoadWorkspace()
    {
        var load = _workspaceStore.Load();
        _startupNotice = load.IsProblem
            ? load.State == DataFileState.RestoredFromBackup
                ? "工作区文件损坏，已从备份恢复。"
                : "工作区文件无法读取，本次不会覆盖原文件。"
            : null;

        if (load.Value is not { } workspace)
        {
            return;
        }

        foreach (var dto in workspace.Collections)
        {
            var model = WorkspaceStore.ToCollectionModel(dto);
            if (model.Parent is null)
            {
                _collections.Add(model);
            }
        }

        foreach (var dto in workspace.Environments)
        {
            _environments.Add(WorkspaceStore.ToEnvironmentModel(dto));
        }

        foreach (var dto in workspace.History)
        {
            _history.Add(WorkspaceStore.ToHistory(dto));
        }

        foreach (var dto in workspace.RecycledHistory)
        {
            _recycledHistory.Add(WorkspaceStore.ToHistory(dto));
        }

        foreach (var dto in workspace.Suites)
        {
            _suites.Add(WorkspaceStore.ToSuiteModel(dto));
        }

        foreach (var dto in workspace.TrashedNodes)
        {
            var node = WorkspaceStore.ToTrashedNode(dto);
            if (node is not null)
            {
                _trashedNodes.Add(node);
            }
        }

        _activeEnvironmentId = workspace.ActiveEnvironmentId;
        _restoreRequestId = workspace.SelectedRequestId;
        _restoreCollectionId = workspace.SelectedCollectionId;

    }

    private void EnsureAuditLoaded()
    {
        if (_auditLoaded)
        {
            return;
        }

        _auditLoaded = true;
        var audit = _auditStore.Load();
        if (audit.Value is { } entries)
        {
            _audit.AddRange(entries);
        }
    }

    public string? TakeStartupNotice()
    {
        var notice = _startupNotice;
        _startupNotice = null;
        return notice;
    }

    public void StartMock()
    {
        try
        {
            _mockServer.Start();
            IsMockRunning.Value = _mockServer.IsRunning;
            MockStatus.Value = _mockServer.IsRunning
                ? $"Mock 运行中 · {_mockServer.BaseUrl}"
                : "Mock 端口被占用，内置示例不可用";
        }
        catch (Exception exception)
        {
            IsMockRunning.Value = false;
            MockStatus.Value = "Mock 启动失败";
            Log.Error(exception, "启动内置 Mock 服务失败");
        }
    }

    private void SeedWorkspace()
    {
        var environment = new EnvironmentModel { Name = "本地 Mock 环境" };
        environment.Variables.AddRow("baseUrl", _mockServer.BaseUrl);
        environment.Variables.AddRow("token", "demo-token-123");
        environment.Variables.EnsureTrailingRow();
        _environments.Add(environment);
        ActiveEnvironment.Value = environment;

        var collection = new RequestCollection { Name = "内置 Mock 示例" };

        AddRequest(
            collection,
            new RequestItem
            {
                Name = "健康检查",
                Method = "GET",
                Url = "{{baseUrl}}/api/health",
            }
        );

        var users = AddRequest(
            collection,
            new RequestItem
            {
                Name = "用户列表",
                Method = "GET",
                Url = "{{baseUrl}}/api/users",
            }
        );
        users.Params.AddRow("page", "1");

        var echo = AddRequest(
            collection,
            new RequestItem
            {
                Name = "回显请求",
                Method = "POST",
                Url = "{{baseUrl}}/api/echo",
                BodyMode = "Json",
                Body = """
                    {
                      "name": "PostAwa",
                      "message": "你好，接口",
                      "tags": ["mock", "demo"]
                    }
                    """,
            }
        );
        echo.Headers.AddRow("X-Demo-Token", "{{token}}");

        AddRequest(
            collection,
            new RequestItem
            {
                Name = "创建订单",
                Method = "POST",
                Url = "{{baseUrl}}/api/orders",
                BodyMode = "Json",
                Body = """
                    {
                      "flight": "MU5101",
                      "cabin": "Y",
                      "amount": 1280
                    }
                    """,
            }
        );

        AddRequest(
            collection,
            new RequestItem
            {
                Name = "慢响应",
                Method = "GET",
                Url = "{{baseUrl}}/api/slow?ms=1200",
            }
        );

        AddRequest(
            collection,
            new RequestItem
            {
                Name = "模拟错误",
                Method = "GET",
                Url = "{{baseUrl}}/api/error",
            }
        );

        AddRequest(
            collection,
            new RequestItem
            {
                Name = "大响应 (200 KB)",
                Method = "GET",
                Url = "{{baseUrl}}/api/large?kb=200",
            }
        );

        var sse = AddRequest(
            collection,
            new RequestItem
            {
                Name = "AI 流式输出 (SSE)",
                Method = "GET",
                Url = "{{baseUrl}}/api/ai/stream",
            }
        );
        sse.Headers.AddRow("Accept", "text/event-stream");

        _collections.Add(collection);
        collection.IsExpanded = true;

        var auth = new RequestCollection { Name = "示例：带鉴权头" };
        var me = AddRequest(
            auth,
            new RequestItem
            {
                Name = "读取用户详情",
                Method = "GET",
                Url = "{{baseUrl}}/api/users/1",
            }
        );
        me.Headers.AddRow("Authorization", "Bearer {{token}}");
        _collections.Add(auth);

        var smokeSuite = new TestSuite { Name = "内置 Mock 冒烟测试", StopOnError = true };
        foreach (var request in new[] { "健康检查", "用户列表", "回显请求", "创建订单" })
        {
            var target = collection.Requests.First(item => item.Name == request);
            smokeSuite.Steps.Add(
                new TestStep
                {
                    RequestId = target.Id,
                    RequestName = target.Name,
                    Method = target.Method,
                    Url = target.Url,
                    ExpectedStatus = target.Name == "创建订单" ? 201 : 200,
                }
            );
        }

        _suites.Add(smokeSuite);
        _dirty = true;
    }

    private static RequestItem AddRequest(RequestCollection collection, RequestItem request)
    {
        request.Owner = collection;
        collection.Requests.Add(request);
        return request;
    }

    public void RebuildTree()
    {
        var keyword = Filter.Value.Trim();
        var favoritesOnly = FilterMode.Value == "收藏";
        var selectedId = SelectedRequest.Value?.Id ?? SelectedCollection.Value?.Id;
        var rows = new List<TreeRow>();

        foreach (var collection in _collections)
        {
            AppendCollection(collection, 0);
        }

        Rows.Value = rows;
        RowsVersion.Value++;

        void AppendCollection(RequestCollection collection, int depth)
        {
            var childMatches =
                collection.Children.Any(child => Matches(child, keyword, favoritesOnly))
                || collection.Requests.Any(request => Matches(request, keyword, favoritesOnly));
            if (!Matches(collection, keyword, favoritesOnly) && !childMatches)
            {
                return;
            }

            rows.Add(
                new TreeRow(
                    collection.Id,
                    true,
                    depth,
                    collection.Name,
                    string.Empty,
                    selectedId == collection.Id,
                    collection.IsExpanded,
                    collection.IsFavorite,
                    collection.TotalRequestCount,
                    collection,
                    null
                )
            );

            if (!collection.IsExpanded)
            {
                return;
            }

            foreach (var child in collection.Children)
            {
                AppendCollection(child, depth + 1);
            }

            foreach (var request in collection.Requests)
            {
                if (!Matches(request, keyword, favoritesOnly))
                {
                    continue;
                }

                rows.Add(
                    new TreeRow(
                        request.Id,
                        false,
                        depth + 1,
                        request.Name,
                        request.Method,
                        selectedId == request.Id,
                        false,
                        false,
                        0,
                        null,
                        request
                    )
                );
            }
        }
    }

    private static bool Matches(RequestCollection collection, string keyword, bool favoritesOnly)
    {
        if (favoritesOnly && !collection.IsFavorite)
        {
            return false;
        }

        return keyword.Length == 0
            || collection.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Matches(RequestItem request, string keyword, bool favoritesOnly)
    {
        if (favoritesOnly)
        {
            return false;
        }

        return keyword.Length == 0
            || request.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || request.Url.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    public void ToggleCollection(RequestCollection collection)
    {
        collection.IsExpanded = !collection.IsExpanded;
        RebuildTree();
        MarkDirty();
    }

    public void SelectRow(TreeRow row)
    {
        if (row.Collection is { } collection)
        {
            SelectCollection(collection);
        }
        else if (row.Request is { } request)
        {
            SelectRequest(request);
        }
    }

    public void SelectRequest(RequestItem request, bool persist = true)
    {
        if (!ReferenceEquals(SelectedRequest.Value, request))
        {
            SaveIfDirty();
        }

        SelectedRequest.Value = request;
        SelectedCollection.Value = request.Owner;
        Response.Value = null;
        SendError.Value = string.Empty;
        RebuildTree();
        if (persist)
        {
            MarkDirty();
        }
    }

    public void SelectCollection(RequestCollection collection, bool persist = true)
    {
        if (!ReferenceEquals(SelectedCollection.Value, collection))
        {
            SaveIfDirty();
        }

        SelectedRequest.Value = null;
        SelectedCollection.Value = collection;
        Response.Value = null;
        SendError.Value = string.Empty;
        RebuildTree();
        if (persist)
        {
            MarkDirty();
        }
    }

    public void NewRequest()
    {
        var collection = SelectedCollection.Value ?? _collections.FirstOrDefault();
        if (collection is null)
        {
            collection = new RequestCollection { Name = "我的集合" };
            _collections.Add(collection);
        }

        collection.IsExpanded = true;
        var request = new RequestItem { Name = "新建请求", Owner = collection };
        collection.Requests.Add(request);
        SelectRequest(request, persist: false);
        MarkDirty();
        ShowToast($"已在「{collection.Name}」新建请求");
    }

    public void NewCollection()
    {
        var name = $"新建集合 {_collections.Count + 1}";
        var collection = new RequestCollection { Name = name };
        _collections.Add(collection);
        SelectCollection(collection, persist: false);
        StartRename(collection.Id, name);
        MarkDirty();
    }

    public void NewChildCollection(RequestCollection parent)
    {
        if (parent.Depth >= 5)
        {
            ShowToast("最多支持五级集合");
            return;
        }

        var child = new RequestCollection { Name = "新建子集合", Parent = parent };
        parent.Children.Add(child);
        RebuildTree();
        MarkDirty();
        StartRename(child.Id, child.Name);
    }

    public void DuplicateCollection(RequestCollection source)
    {
        var clone = CollectionDuplicator.Duplicate(source);
        clone.Name = source.Name + " 副本";
        if (source.Parent is { } parent)
        {
            clone.Parent = parent;
            var parentIndex = parent.Children.IndexOf(source);
            parent.Children.Insert(parentIndex >= 0 ? parentIndex + 1 : parent.Children.Count, clone);
        }
        else
        {
            clone.Parent = null;
            var rootIndex = _collections.IndexOf(source);
            _collections.Insert(rootIndex >= 0 ? rootIndex + 1 : _collections.Count, clone);
        }

        RebuildTree();
        MarkDirty();
        ShowToast("已复制集合");
    }

    public void DuplicateRequest(RequestItem request)
    {
        var clone = request.Clone();
        clone.Name = request.Name + " 副本";
        clone.Owner = request.Owner;
        request.Owner?.Requests.Insert(request.Owner.Requests.IndexOf(request) + 1, clone);
        RebuildTree();
        MarkDirty();
        ShowToast("已复制请求");
    }

    public void StartRename(Guid id, string current)
    {
        EditingNodeId.Value = id;
        RenameText.Value = current;
    }

    public void CancelRename() => EditingNodeId.Value = null;

    public void CommitRename()
    {
        var id = EditingNodeId.Value;
        var name = RenameText.Value.Trim();
        EditingNodeId.Value = null;
        if (id is not { } nodeId || name.Length == 0)
        {
            return;
        }

        var collection = FindCollection(nodeId);
        if (collection is not null)
        {
            collection.Name = name;
        }
        else if (FindRequest(nodeId) is { } request)
        {
            request.Name = name;
        }

        RebuildTree();
        MarkDirty();
    }

    public void DeleteSelected()
    {
        if (SelectedRequest.Value is { } request)
        {
            DeleteRequest(request);
            return;
        }

        if (SelectedCollection.Value is { } collection)
        {
            DeleteCollection(collection);
        }
    }

    public void DeleteRequest(RequestItem request, string source = "UI")
    {
        var owner = request.Owner;
        owner?.Requests.Remove(request);
        _trashedNodes.Add(
            new TrashedNode
            {
                Request = request,
                Source = source,
                OriginalParentId = owner?.Id,
                OriginalLocation = owner?.Name ?? "根目录",
            }
        );
        if (ReferenceEquals(SelectedRequest.Value, request))
        {
            SelectedRequest.Value = null;
            SelectedCollection.Value = owner;
        }

        TrashVersion.Value++;
        RebuildTree();
        MarkDirty();
        ShowToast($"请求「{request.Name}」已移入回收站");
    }

    public void DeleteCollection(RequestCollection collection, string source = "UI")
    {
        RemoveCollection(collection, source);
        TrashVersion.Value++;
        RebuildTree();
        MarkDirty();
        ShowToast($"集合「{collection.Name}」已移入回收站");
    }

    private void RemoveCollection(RequestCollection collection, string source = "UI")
    {
        if (collection.Parent is { } parent)
        {
            parent.Children.Remove(collection);
        }
        else
        {
            _collections.Remove(collection);
        }

        _trashedNodes.Add(
            new TrashedNode
            {
                Collection = collection,
                Source = source,
                OriginalParentId = collection.Parent?.Id,
                OriginalLocation = collection.Parent?.Name ?? "根目录",
                OriginalPosition = 0,
            }
        );
        if (ReferenceEquals(SelectedCollection.Value, collection))
        {
            SelectedCollection.Value = collection.Parent ?? _collections.FirstOrDefault();
            SelectedRequest.Value = null;
        }
    }

    public void DuplicateSelected()
    {
        if (SelectedRequest.Value is not { } request)
        {
            return;
        }

        var clone = request.Clone();
        clone.Name = request.Name + " 副本";
        clone.Owner = request.Owner;
        request.Owner?.Requests.Insert(request.Owner.Requests.IndexOf(request) + 1, clone);
        SelectRequest(clone, persist: false);
        MarkDirty();
        ShowToast("已创建请求副本");
    }

    public RequestCollection? FindCollection(Guid id)
    {
        return _collections.SelectMany(Flatten).FirstOrDefault(c => c.Id == id);
    }

    public RequestItem? FindRequest(Guid id)
    {
        return _collections
            .SelectMany(Flatten)
            .SelectMany(c => c.Requests)
            .FirstOrDefault(r => r.Id == id);
    }

    public RequestItem? FindRequestByName(string name)
    {
        return _collections
            .SelectMany(Flatten)
            .SelectMany(c => c.Requests)
            .FirstOrDefault(
                request => request.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
            );
    }

    private static IEnumerable<RequestCollection> Flatten(RequestCollection collection)
    {
        yield return collection;
        foreach (var child in collection.Children)
        {
            foreach (var descendant in Flatten(child))
            {
                yield return descendant;
            }
        }
    }

    public void SetEnvironment(EnvironmentModel? environment)
    {
        ActiveEnvironment.Value = environment;
        MarkDirty();
    }

    public EnvironmentModel AddEnvironment()
    {
        var environment = new EnvironmentModel { Name = $"环境 {_environments.Count + 1}" };
        environment.Variables.AddRow("baseUrl", "https://api.example.com");
        environment.Variables.EnsureTrailingRow();
        _environments.Add(environment);
        ActiveEnvironment.Value = environment;
        MarkDirty();
        RebuildTree();
        return environment;
    }

    public void SetFilter(string text)
    {
        Filter.Value = text;
        RebuildTree();
    }

    public void SetFilterMode(string mode)
    {
        FilterMode.Value = mode;
        RebuildTree();
    }

    public void ToggleFavorite(RequestCollection collection)
    {
        collection.IsFavorite = !collection.IsFavorite;
        RebuildTree();
        MarkDirty();
    }

    public async Task SendAsync()
    {
        if (IsSending.Peek() || SelectedRequest.Peek() is not { } request)
        {
            return;
        }

        var environment = ActiveEnvironment.Peek();
        var auth = AuthResolver.Resolve(request);
        var injection = auth is null ? null : AuthorizationService.BuildInjection(auth);

        ComposedRequest composed;
        try
        {
            composed = RequestComposer.Compose(request, environment, injection);
        }
        catch (Exception exception)
        {
            SendError.Value = exception.Message;
            ShowToast("请求还没有组成，检查参数与上传文件");
            Log.Warning(exception, "组合请求失败 {Request}", request.Name);
            return;
        }

        IsSending.Value = true;
        CanCancel.Value = true;
        SendError.Value = string.Empty;
        Response.Value = null;
        var cts = new CancellationTokenSource();
        _sendCts = cts;
        try
        {
            var result = await _requests
                .SendAsync(
                    composed,
                    request.Url,
                    cts.Token,
                    request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 0
                )
                .ConfigureAwait(false);

            Response.Value = ResponseSnapshot.From(result);
            ResponseVersion.Value++;
            SendError.Value = result.Error ?? string.Empty;
            AddHistory(request, result);
            AddAudit(request, result, composed);
            Persist();
        }
        catch (OperationCanceledException)
        {
            SendError.Value = "请求已取消。";
        }
        catch (Exception exception)
        {
            SendError.Value = $"发送失败：{exception.Message}";
            Log.Error(exception, "发送请求失败 {Request}", request.Name);
        }
        finally
        {
            IsSending.Value = false;
            CanCancel.Value = false;
            _sendCts?.Dispose();
            _sendCts = null;
        }
    }

    public void CancelSend()
    {
        _sendCts?.Cancel();
    }

    private void AddHistory(RequestItem request, HttpResult result)
    {
        var entry = new HistoryEntry
        {
            Name = request.Name,
            Protocol = request.Protocol,
            Method = request.Method,
            Url = request.Url,
            TimeoutSeconds = request.TimeoutSeconds,
            FollowRedirects = request.FollowRedirects,
            BodyMode = request.BodyMode,
            Body = HistoryEntry.LimitBody(request.Body),
            StatusCode = result.StatusCode,
            DurationMs = result.ElapsedMs,
            Params = request
                .Params.ActiveRows.Select(row => new RowSnapshot(row.Key, row.Value, row.IsEnabled))
                .ToList(),
            Headers = request
                .Headers.ActiveRows.Select(row => new RowSnapshot(row.Key, row.Value, row.IsEnabled))
                .ToList(),
        };

        _history.Insert(0, entry);
        while (_history.Count > MaxHistory)
        {
            _history.RemoveAt(_history.Count - 1);
        }

        HistoryVersion.Value++;
        HistoryCount.Value = _history.Count;
    }

    private void AddAudit(RequestItem request, HttpResult result, ComposedRequest composed)
    {
        EnsureAuditLoaded();
        try
        {
            var entry = new AuditEntry
            {
                Source = "UI",
                Permission = "UI",
                RequestId = request.Id,
                RequestName = request.Name,
                Method = request.Method,
                Url = composed.Url,
                Environment = ActiveEnvironment.Value?.Name,
                StatusCode = result.StatusCode,
                StatusText = result.ReasonPhrase,
                ElapsedMs = result.ElapsedMs,
                SizeBytes = result.SizeBytes,
                IsSuccess = result.HasResponse && result.StatusCode is >= 200 and < 300,
                Error = result.Error,
                Curl = AuditEntry.LimitCurl(RequestComposer.BuildCurl(composed)),
                RequestHeaders = string.Join(
                    System.Environment.NewLine,
                    composed.Headers.Select(pair => $"{pair.Key}: {pair.Value}")
                ),
                RequestBodyPreview = request.Body.Length > 2000
                    ? request.Body[..2000]
                    : request.Body,
                ResponseHeaders = string.Join(
                    System.Environment.NewLine,
                    result.Headers.Select(header => $"{header.Key}: {header.Value}")
                ),
                ResponseBodyPreview = result.Body.Length > 4000
                    ? result.Body[..4000]
                    : result.Body,
                ResponseContentType = result.MediaType,
                IsSse = result.IsSse,
                SseEventCount = result.SseEventCount,
                AiThinking = AuditEntry.LimitAiText(result.SseThinking),
                AiContent = AuditEntry.LimitAiText(result.SseContent),
            };

            _audit.Insert(0, entry);
            while (_audit.Count > MaxAudit)
            {
                _audit.RemoveAt(_audit.Count - 1);
            }

            if (SelectedAuditEntry.Value is null)
            {
                SelectedAuditEntry.Value = entry;
            }

            AuditVersion.Value++;
            _auditStore.Save(_audit);
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "写入审计记录失败");
        }
    }

    public void OpenCookies()
    {
        RefreshCookies();
        IsCookieOpen.Value = true;
    }

    public void RefreshCookies()
    {
        var request = SelectedRequest.Value;
        if (request is null)
        {
            CookieHost.Value = "当前站点";
            SiteCookies.Value = [];
            return;
        }

        try
        {
            var composed = RequestComposer.Compose(
                request,
                ActiveEnvironment.Value,
                auth: null,
                validateUploadFiles: false
            );
            var uri = new Uri(composed.Url);
            CookieHost.Value = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            SiteCookies.Value = SessionCookieJar.GetCookies(uri);
            CookieVersion.Value++;
        }
        catch (Exception exception)
        {
            CookieHost.Value = "当前站点";
            SiteCookies.Value = [];
            Log.Warning(exception, "读取站点 Cookie 失败");
        }
    }

    public void ClearSiteCookies()
    {
        if (SelectedRequest.Value is not { } request)
        {
            return;
        }

        try
        {
            var composed = RequestComposer.Compose(
                request,
                ActiveEnvironment.Value,
                auth: null,
                validateUploadFiles: false
            );
            SessionCookieJar.Clear(new Uri(composed.Url));
            RefreshCookies();
            ShowToast("已清空当前站点 Cookie");
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "清空站点 Cookie 失败");
            ShowToast($"清空失败：{exception.Message}");
        }
    }

    public void OpenManagement()
    {
        EnsureAuditLoaded();
        IsManagementOpen.Value = true;
        if (SelectedAuditEntry.Value is null)
        {
            SelectedAuditEntry.Value = _audit.FirstOrDefault();
        }
        if (SelectedSuite.Value is null)
        {
            SelectedSuite.Value = _suites.FirstOrDefault();
            SelectedSuiteRun.Value = SelectedSuite.Value?.Runs.FirstOrDefault();
        }
    }

    public void SelectAudit(AuditEntry? entry)
    {
        SelectedAuditEntry.Value = entry;
    }

    public void DeleteAudit(AuditEntry entry)
    {
        EnsureAuditLoaded();
        _audit.Remove(entry);
        _auditStore.Save(_audit);
        AuditVersion.Value++;
        if (ReferenceEquals(SelectedAuditEntry.Value, entry))
        {
            SelectedAuditEntry.Value = null;
        }
    }

    public void ClearAudit()
    {
        EnsureAuditLoaded();
        if (_audit.Count == 0)
        {
            return;
        }

        _audit.Clear();
        _auditStore.Save(_audit);
        AuditVersion.Value++;
        SelectedAuditEntry.Value = null;
        ShowToast("审计记录已清空");
    }

    public bool HasLastImport => _lastImportedCollection is not null;

    public void CreateSuiteFromLastImport()
    {
        if (_lastImportedCollection is not { } root)
        {
            ShowToast("请先完成一次导入");
            return;
        }

        var suite = new TestSuite { Name = $"{root.Name} 套件" };
        foreach (var request in EnumerateRequests(root))
        {
            suite.Steps.Add(
                new TestStep
                {
                    RequestId = request.Id,
                    RequestName = request.Name,
                    Method = request.Method,
                    Url = request.Url,
                    ExpectedStatus = 200,
                }
            );
        }

        if (suite.Steps.Count == 0)
        {
            ShowToast("导入结果里没有可用的请求");
            return;
        }

        _suites.Add(suite);
        SelectedSuite.Value = suite;
        SelectedSuiteRun.Value = null;
        ManagementTab.Value = "套件";
        IsImportOpen.Value = false;
        IsManagementOpen.Value = true;
        SuiteVersion.Value++;
        MarkDirty();
        ShowToast($"已生成套件「{suite.Name}」· {suite.Steps.Count} 个步骤");
    }

    private static IEnumerable<RequestItem> EnumerateRequests(RequestCollection collection)
    {
        foreach (var request in collection.Requests)
        {
            yield return request;
        }

        foreach (var child in collection.Children)
        {
            foreach (var request in EnumerateRequests(child))
            {
                yield return request;
            }
        }
    }

    public TestSuite NewSuite()
    {
        var suite = new TestSuite { Name = $"新建套件 {_suites.Count + 1}" };
        _suites.Add(suite);
        SelectedSuite.Value = suite;
        SelectedSuiteRun.Value = null;
        SuiteVersion.Value++;
        MarkDirty();
        return suite;
    }

    public void SelectSuite(TestSuite? suite)
    {
        SelectedSuite.Value = suite;
        SelectedSuiteRun.Value = suite?.Runs.FirstOrDefault();
    }

    public void AddCurrentRequestToSuite()
    {
        if (SelectedSuite.Value is not { } suite || SelectedRequest.Value is not { } request)
        {
            SuiteMessage.Value = "先选择一个套件和一个请求。";
            return;
        }

        suite.Steps.Add(
            new TestStep
            {
                RequestId = request.Id,
                RequestName = request.Name,
                Method = request.Method,
                Url = request.Url,
                ExpectedStatus = 200,
            }
        );
        RebuildWorkflowIfEnabled(suite);
        SuiteVersion.Value++;
        SuiteMessage.Value = $"已把「{request.Name}」加入「{suite.Name}」";
        MarkDirty();
    }

    public void RemoveSuiteStep(TestSuite suite, TestStep step)
    {
        suite.Steps.Remove(step);
        RebuildWorkflowIfEnabled(suite);
        SuiteVersion.Value++;
        MarkDirty();
    }

    public void DeleteSuite(TestSuite suite)
    {
        _suites.Remove(suite);
        if (ReferenceEquals(SelectedSuite.Value, suite))
        {
            SelectedSuite.Value = _suites.FirstOrDefault();
            SelectedSuiteRun.Value = SelectedSuite.Value?.Runs.FirstOrDefault();
        }

        SuiteVersion.Value++;
        MarkDirty();
    }

    public void CancelSuite()
    {
        _suiteCts?.Cancel();
    }

    public async Task RunSuiteAsync(TestSuite suite)
    {
        if (IsRunningSuite.Peek())
        {
            return;
        }

        var validation = SuitePreflight.Validate(suite, _collections, ActiveEnvironment.Value);
        if (validation.HasErrors)
        {
            SuiteMessage.Value = validation.Summary;
            return;
        }

        IsRunningSuite.Value = true;
        SuiteMessage.Value = "套件运行中…";
        var cts = new CancellationTokenSource();
        _suiteCts = cts;
        var run = new TestRunResult
        {
            SuiteId = suite.Id,
            SuiteName = suite.Name,
            Total = suite.Steps.Count,
        };

        try
        {
            if (suite.Workflow is { HasStepGraph: true } workflow)
            {
                var outcome = await SuiteWorkflowScheduler
                    .RunAsync(
                        suite,
                        workflow,
                        ActiveEnvironment.Value,
                        async (step, responses, token) =>
                        {
                            var executed = await ExecuteStepAsync(step, token, responses)
                                .ConfigureAwait(false);
                            return new SuiteStepRunOutcome(executed.Result, executed.Response);
                        },
                        cts.Token
                    )
                    .ConfigureAwait(false);

                run.Steps.AddRange(outcome.Steps);
                run.NodeStates.AddRange(outcome.NodeStates);
                run.EdgeStates.AddRange(outcome.EdgeStates);
                run.Stopped = outcome.Stopped;
                run.Cancelled = outcome.Cancelled;
                run.Passed = run.Steps.Count(step => step.Passed);
                run.Failed = run.Steps.Count(step => !step.Passed && !step.Skipped);
                run.Skipped = run.Steps.Count(step => step.Skipped);
                run.NotRun = outcome.NodeStates.Count(node => node.State == "NotRun");
            }
            else
            {
                var index = 0;
                var responses = new Dictionary<Guid, HttpResult>();
                foreach (var step in suite.Steps.ToList())
            {
                index++;
                if (cts.IsCancellationRequested)
                {
                    run.Cancelled = true;
                    run.NotRun += suite.Steps.Count - index + 1;
                    break;
                }

                if (!string.Equals(step.Condition, "Always", StringComparison.OrdinalIgnoreCase))
                {
                    run.Steps.Add(
                        new TestStepResult
                        {
                            StepId = step.Id,
                            RequestId = step.RequestId,
                            Name = step.RequestName,
                            Method = step.Method,
                            Url = step.Url,
                            Skipped = true,
                            Error = $"条件「{step.Condition}」需要画布运行器，顺序运行暂不执行。",
                        }
                    );
                    run.Skipped++;
                    continue;
                }

                var executed = await ExecuteStepAsync(step, cts.Token, responses)
                    .ConfigureAwait(false);
                var stepResult = executed.Result;
                if (executed.Response is { } stepResponse)
                {
                    responses[step.Id] = stepResponse;
                }

                run.Steps.Add(stepResult);
                    if (stepResult.Passed)
                    {
                        run.Passed++;
                    }
                    else
                    {
                        run.Failed++;
                        if (suite.StopOnError)
                        {
                            run.Stopped = true;
                            run.NotRun += suite.Steps.Count - index;
                            break;
                        }
                    }
                }
            }

            run.Total = suite.Steps.Count;
            suite.LastSummary = run.Summary;
            suite.Runs.Insert(0, run);
            while (suite.Runs.Count > TestSuite.RunHistoryLimit)
            {
                suite.Runs.RemoveAt(suite.Runs.Count - 1);
            }

            SelectedSuite.Value = suite;
            SelectedSuiteRun.Value = run;
            SuiteVersion.Value++;
            SuiteMessage.Value = run.Summary;
        }
        catch (OperationCanceledException)
        {
            run.Cancelled = true;
            suite.LastSummary = run.Summary;
            SuiteMessage.Value = "套件运行已取消。";
        }
        catch (Exception exception)
        {
            run.Error = exception.Message;
            SuiteMessage.Value = $"套件运行失败：{exception.Message}";
            Log.Error(exception, "运行套件失败 {Suite}", suite.Name);
        }
        finally
        {
            IsRunningSuite.Value = false;
            _suiteCts?.Dispose();
            _suiteCts = null;
        }
    }

    private async Task<TestStepResult> RunStepAsync(
        TestStep step,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, HttpResult>? responses = null
    ) => (await ExecuteStepAsync(step, cancellationToken, responses).ConfigureAwait(false)).Result;

    private async Task<(TestStepResult Result, HttpResult? Response)> ExecuteStepAsync(
        TestStep step,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, HttpResult>? responses = null
    )
    {
        HttpResult? lastResponse = null;
        var request = FindRequest(step.RequestId);
        var result = new TestStepResult
        {
            StepId = step.Id,
            RequestId = step.RequestId,
            Name = step.RequestName,
            Method = step.Method,
            Url = step.Url,
        };

        if (step.DelayMs > 0)
        {
            await Task.Delay(step.DelayMs, cancellationToken).ConfigureAwait(false);
        }

        if (request is null)
        {
            result.Error = "请求已从工作区删除，先恢复请求再运行。";
            return (result, null);
        }

        var effectiveRequest = request.Clone();
        effectiveRequest.Owner = request.Owner;
        if (step.InputMappings.Count > 0 && responses is not null)
        {
            var mappingError = SuiteInputMapping.Apply(effectiveRequest, step, responses);
            if (mappingError is not null)
            {
                result.Error = mappingError;
                result.Passed = false;
                return (result, null);
            }
        }

        var attempts = 0;
        for (var attempt = 1; attempt <= Math.Max(1, step.RetryCount + 1); attempt++)
        {
            attempts = attempt;
            try
            {
                var auth = AuthResolver.Resolve(effectiveRequest);
                var injection = auth is null ? null : AuthorizationService.BuildInjection(auth);
                var composed = RequestComposer.Compose(
                    effectiveRequest,
                    ActiveEnvironment.Value,
                    injection
                );
                var http = await _requests
                    .SendAsync(
                        composed,
                        request.Url,
                        cancellationToken,
                        request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 0
                    )
                    .ConfigureAwait(false);
                lastResponse = http;

                result.StatusCode = http.StatusCode;
                result.StatusText = http.ReasonPhrase;
                result.ElapsedMs = http.ElapsedMs;
                result.Error = http.Error;
                result.ResponsePreview = http.Body.Length > 2000
                    ? http.Body[..2000]
                    : http.Body;

                result.Assertions.Clear();
                if (step.Assertions.Count > 0)
                {
                    result.Assertions.AddRange(
                        SuiteAssertionEvaluator.Evaluate(step.Assertions, http)
                    );
                }

                var statusOk =
                    step.ExpectedStatus is null || step.ExpectedStatus == http.StatusCode;
                var bodyOk =
                    string.IsNullOrWhiteSpace(step.BodyContains)
                    || http.Body.Contains(step.BodyContains, StringComparison.OrdinalIgnoreCase);
                result.Passed =
                    http.HasResponse
                    && statusOk
                    && bodyOk
                    && result.Assertions.All(assertion => assertion.Passed);

                if (result.Passed)
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                result.Error = exception.Message;
                result.Passed = false;
                Log.Warning(exception, "套件步骤执行失败 {Step}", step.RequestName);
            }

            if (attempt <= step.RetryCount)
            {
                await Task.Delay(Math.Max(0, step.RetryDelayMs), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        result.Attempts = attempts;
        return (result, lastResponse);
    }

    public bool IsWorkflowEnabled(TestSuite suite) => suite.Workflow is { HasStepGraph: true };

    public void SetWorkflowEnabled(TestSuite suite, bool enabled)
    {
        if (enabled)
        {
            if (suite.Workflow is not { HasStepGraph: true })
            {
                suite.Workflow = SuiteWorkflowFactory.CreateLinear(suite.Steps);
            }
        }
        else
        {
            suite.Workflow = null;
        }

        SuiteVersion.Value++;
        MarkDirty();
    }

    public IReadOnlyList<string> SuiteStepNames(TestSuite suite) =>
        suite.Steps.Select(step => step.RequestName).ToList();

    public Guid StepIdAt(TestSuite suite, int index) =>
        index >= 0 && index < suite.Steps.Count ? suite.Steps[index].Id : Guid.Empty;

    public IReadOnlyList<SuiteEdgeView> GetWorkflowEdges(TestSuite suite)
    {
        if (suite.Workflow is not { } workflow)
        {
            return [];
        }

        var names = suite.Steps.ToDictionary(step => step.Id, step => step.RequestName);
        var nodeSteps = workflow.Nodes.ToDictionary(
            node => node.Id,
            node => node.StepId,
            StringComparer.Ordinal
        );
        var edges = new List<SuiteEdgeView>();
        foreach (var edge in workflow.Edges)
        {
            if (
                !nodeSteps.TryGetValue(edge.SourceId, out var source)
                || !nodeSteps.TryGetValue(edge.TargetId, out var target)
            )
            {
                continue;
            }

            edges.Add(
                new SuiteEdgeView(
                    edge,
                    names.GetValueOrDefault(source, "?"),
                    names.GetValueOrDefault(target, "?"),
                    edge.Condition,
                    source,
                    target
                )
            );
        }

        return edges;
    }

    public void AddWorkflowEdge(
        TestSuite suite,
        Guid sourceStepId,
        Guid targetStepId,
        string condition
    )
    {
        if (sourceStepId == Guid.Empty || targetStepId == Guid.Empty)
        {
            SuiteMessage.Value = "先选择源步骤和目标步骤。";
            return;
        }

        if (sourceStepId == targetStepId)
        {
            SuiteMessage.Value = "不能把步骤连到自己。";
            return;
        }

        var workflow =
            suite.Workflow is { HasStepGraph: true } existing
                ? existing
                : (suite.Workflow = SuiteWorkflowFactory.CreateLinear(suite.Steps));
        var sourceNode = workflow.Nodes.FirstOrDefault(node => node.StepId == sourceStepId);
        var targetNode = workflow.Nodes.FirstOrDefault(node => node.StepId == targetStepId);
        if (sourceNode is null || targetNode is null)
        {
            SuiteMessage.Value = "步骤不在依赖图中，先保存步骤再连接。";
            return;
        }

        if (
            workflow.Edges.Any(edge =>
                edge.SourceId == sourceNode.Id && edge.TargetId == targetNode.Id
            )
        )
        {
            SuiteMessage.Value = "这条依赖已经存在。";
            return;
        }

        if (CanReach(workflow, targetNode.Id, sourceNode.Id))
        {
            SuiteMessage.Value = "这条依赖会形成环，已拒绝。";
            return;
        }

        workflow.Edges.Add(
            new SuiteWorkflowEdge
            {
                SourceId = sourceNode.Id,
                TargetId = targetNode.Id,
                Condition = NormalizeEdgeCondition(condition),
            }
        );
        SuiteMessage.Value = "已添加依赖。";
        SuiteVersion.Value++;
        MarkDirty();
    }

    public void RemoveWorkflowEdge(TestSuite suite, SuiteWorkflowEdge edge)
    {
        suite.Workflow?.Edges.Remove(edge);
        SuiteVersion.Value++;
        MarkDirty();
    }

    public void RebuildWorkflowIfEnabled(TestSuite suite)
    {
        if (suite.Workflow is not null)
        {
            suite.Workflow = SuiteWorkflowFactory.CreateLinear(suite.Steps);
        }
    }

    public TestSuite CreateMappingDemoSuite()
    {
        var suite = new TestSuite { Name = "映射示例（健康检查 → 回显）" };
        var health = FindRequestByName("健康检查");
        var echo = FindRequestByName("回显请求");
        if (health is null || echo is null)
        {
            return suite;
        }

        var source = new TestStep
        {
            RequestId = health.Id,
            RequestName = health.Name,
            Method = health.Method,
            Url = health.Url,
            ExpectedStatus = 200,
        };
        var target = new TestStep
        {
            RequestId = echo.Id,
            RequestName = echo.Name,
            Method = "POST",
            Url = echo.Url,
            ExpectedStatus = 200,
        };
        target.InputMappings.Add(
            new InputMapping
            {
                SourceStepId = source.Id,
                SourcePath = "service",
                TargetKind = "Body",
                TargetPath = "serviceName",
                Template = "{value}",
            }
        );
        suite.Steps.Add(source);
        suite.Steps.Add(target);
        _suites.Insert(0, suite);
        SelectedSuite.Value = suite;
        SelectedSuiteRun.Value = null;
        SuiteVersion.Value++;
        MarkDirty();
        return suite;
    }

    public IReadOnlyList<SuiteWorkflowNode> GetWorkflowNodes(TestSuite suite)
    {
        if (suite.Workflow is not { } workflow)
        {
            return [];
        }

        EnsureWorkflowLayout(workflow);
        return workflow.Nodes;
    }

    public void ResetWorkflowLayout(TestSuite suite)
    {
        if (suite.Workflow is not { } workflow)
        {
            return;
        }

        for (var index = 0; index < workflow.Nodes.Count; index++)
        {
            workflow.Nodes[index].X = 40 + (index % 2) * 230;
            workflow.Nodes[index].Y = 30 + index * 95;
        }

        SuiteVersion.Value++;
        MarkDirty();
    }

    private static void EnsureWorkflowLayout(SuiteWorkflow workflow)
    {
        if (workflow.Nodes.Count == 0 || workflow.Nodes.Any(node => node.X != 0 || node.Y != 0))
        {
            return;
        }

        for (var index = 0; index < workflow.Nodes.Count; index++)
        {
            workflow.Nodes[index].X = 40 + (index % 2) * 230;
            workflow.Nodes[index].Y = 30 + index * 95;
        }
    }

    public SuiteRunDiff? CompareLatestRuns(TestSuite suite) =>
        suite.Runs.Count >= 2
            ? SuiteRunDiffService.Compare(suite.Runs[1], suite.Runs[0])
            : null;

    public string BuildSuiteReport(TestSuite suite) =>
        suite.Runs.FirstOrDefault() is { } run ? SuiteRunReport.Build(run, "markdown") : string.Empty;

    public string BuildSuiteReport(TestSuite suite, string format) =>
        suite.Runs.FirstOrDefault() is { } run ? SuiteRunReport.Build(run, format) : string.Empty;

    public void SetSuiteSchedule(TestSuite suite, int minutes)
    {
        suite.ScheduleMinutes = Math.Clamp(minutes, 0, 24 * 60);
        MarkDirty();
    }

    private void StartSuiteScheduler()
    {
        _suiteTimer ??= new Timer(_ => CheckScheduledSuites(), null, 15_000, 30_000);
    }

    private void CheckScheduledSuites()
    {
        if (_disposed || IsRunningSuite.Peek())
        {
            return;
        }

        var now = DateTimeOffset.Now;
        foreach (var suite in _suites)
        {
            if (suite.ScheduleMinutes <= 0 || suite.Steps.Count == 0)
            {
                continue;
            }

            var last = _autoRunAt.TryGetValue(suite.Id, out var recorded)
                ? recorded
                : DateTimeOffset.MinValue;
            if (now - last < TimeSpan.FromMinutes(suite.ScheduleMinutes))
            {
                continue;
            }

            _autoRunAt[suite.Id] = now;
            _ = RunSuiteAsync(suite);
            break;
        }
    }

    private static bool CanReach(SuiteWorkflow workflow, string fromNode, string targetNode)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        pending.Enqueue(fromNode);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current == targetNode)
            {
                return true;
            }

            foreach (var edge in workflow.Edges.Where(edge => edge.SourceId == current))
            {
                pending.Enqueue(edge.TargetId);
            }
        }

        return false;
    }

    private static string NormalizeEdgeCondition(string? condition) =>
        condition?.Trim() switch
        {
            "OnSuccess" => "OnSuccess",
            "OnFailure" => "OnFailure",
            "OnSkipped" => "OnSkipped",
            _ => "Always",
        };

    public void RestoreTrashed(TrashedNode node)
    {
        if (node.Collection is { } collection)
        {
            var parent = node.OriginalParentId is { } parentId ? FindCollection(parentId) : null;
            collection.Parent = parent;
            if (parent is not null)
            {
                parent.Children.Add(collection);
                parent.IsExpanded = true;
            }
            else
            {
                _collections.Add(collection);
            }
        }
        else if (node.Request is { } request)
        {
            var parent =
                (node.OriginalParentId is { } parentId ? FindCollection(parentId) : null)
                ?? _collections.FirstOrDefault();
            if (parent is null)
            {
                parent = new RequestCollection { Name = "恢复的请求" };
                _collections.Add(parent);
            }

            request.Owner = parent;
            parent.Requests.Add(request);
            parent.IsExpanded = true;
            SelectRequest(request, persist: false);
        }

        _trashedNodes.Remove(node);
        TrashVersion.Value++;
        RebuildTree();
        MarkDirty();
        ShowToast($"已恢复「{node.Name}」");
    }

    public void PurgeTrashed(TrashedNode node)
    {
        _trashedNodes.Remove(node);
        TrashVersion.Value++;
        MarkDirty();
    }

    public void ClearTrashed()
    {
        if (_trashedNodes.Count == 0)
        {
            return;
        }

        _trashedNodes.Clear();
        TrashVersion.Value++;
        MarkDirty();
        ShowToast("回收站已清空");
    }

    public void OpenHistory(HistoryEntry entry)
    {
        var request = entry.ToRequest();
        var collection = SelectedCollection.Value ?? _collections.FirstOrDefault();
        if (collection is not null)
        {
            request.Owner = collection;
            collection.Requests.Add(request);
            SelectRequest(request, persist: false);
        }

        MarkDirty();
        ShowToast("历史请求已恢复到当前集合");
    }

    public void ClearHistory()
    {
        if (_history.Count == 0)
        {
            return;
        }

        _recycledHistory.InsertRange(0, _history.Take(MaxHistory));
        while (_recycledHistory.Count > MaxHistory)
        {
            _recycledHistory.RemoveAt(_recycledHistory.Count - 1);
        }

        _history.Clear();
        MarkDirty();
        HistoryVersion.Value++;
        HistoryCount.Value = _history.Count;
        ShowToast("历史记录已清空");
    }

    public void DeleteHistory(HistoryEntry entry)
    {
        _history.Remove(entry);
        _recycledHistory.Insert(0, entry);
        HistoryVersion.Value++;
        HistoryCount.Value = _history.Count;
        MarkDirty();
    }

    public string ImportFromText(string fileName, string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "没有可导入的内容。";
        }

        var registry = ImportProviderRegistry.CreateDefault();
        var kind = ImportFileDetector.Detect(fileName, content);
        var provider = registry.Find(kind);
        if (provider is null)
        {
            return "无法识别内容格式，请粘贴 cURL 命令或 Postman / HAR / Insomnia / Hoppscotch 导出的 JSON。";
        }

        try
        {
            var payload = provider.Parse(fileName, content, new ImportProviderContext());
            switch (payload)
            {
                case CollectionImportPayload collection:
                {
                    var root = ToCollection(collection.Result.Root);
                    _collections.Add(root);
                    _lastImportedCollection = root;
                    ApplyImportedEnvironment(collection.Result.Environment);
                    SelectFirstRequest(root);
                    MarkDirty();
                    RebuildTree();
                    return $"已导入 {collection.Result.Format}：{collection.Result.RequestCount} 个请求 · {collection.Result.FolderCount} 个分组";
                }
                case CurlImportPayload curl:
                {
                    var root = new RequestCollection { Name = "cURL 导入" };
                    root.Requests.Add(ToRequest(curl.Result.Request));
                    foreach (var request in root.Requests)
                    {
                        request.Owner = root;
                    }

                    _collections.Add(root);
                    _lastImportedCollection = root;
                    SelectFirstRequest(root);
                    MarkDirty();
                    RebuildTree();
                    return $"已导入 cURL：{curl.Result.Request.Method} {curl.Result.Request.Url}";
                }
                case EnvironmentImportPayload environment:
                {
                    ApplyImportedEnvironment(environment.Result.Environment);
                    MarkDirty();
                    RebuildTree();
                    return $"已导入环境「{environment.Result.Environment.Name}」";
                }
                case OpenApiImportPayload openApi:
                {
                    var outcome = ApplyOpenApiImport(openApi.Document);
                    MarkDirty();
                    RebuildTree();
                    return $"已导入 OpenAPI「{outcome.RootName}」：{outcome.RequestCount} 个请求 · {outcome.FolderCount} 个分组";
                }
                default:
                    return "该格式暂不支持。";
            }
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "导入内容失败 {FileName}", fileName);
            return $"导入失败：{exception.Message}";
        }
    }

    private void SelectFirstRequest(RequestCollection collection)
    {
        var first = collection.Requests.FirstOrDefault();
        if (first is not null)
        {
            SelectRequest(first, persist: false);
        }
        else
        {
            SelectCollection(collection, persist: false);
        }
    }

    private CollectionImportOutcome ApplyOpenApiImport(OpenApiImportDocument document)
    {
        EnsureOpenApiEnvironments(document);
        var root = new RequestCollection { Name = document.Title, IsExpanded = true };
        if (
            Uri.TryCreate(document.Source, UriKind.Absolute, out var sourceUri)
            && (sourceUri.Scheme == Uri.UriSchemeHttp || sourceUri.Scheme == Uri.UriSchemeHttps)
        )
        {
            root.OpenApiSource = new OpenApiSource
            {
                Url = sourceUri.ToString(),
                DocumentTitle = document.Title,
                Version = document.Version,
                ETag = document.ETag ?? string.Empty,
                LastModifiedHeader = document.LastModifiedHeader ?? string.Empty,
                ContentHash = document.ContentHash ?? string.Empty,
                ImportedAt = DateTimeOffset.Now,
                LastSyncedAt = DateTimeOffset.Now,
                LastRequestCount = document.RequestCount,
                SelectedServerIndex = document.SelectedServerIndex,
            };
        }

        _collections.Insert(0, root);
        var groupCount = 0;
        var requestCount = 0;
        RequestItem? firstRequest = null;

        foreach (var group in document.Groups)
        {
            var target = root;
            if (group.Name != "未分组")
            {
                target = new RequestCollection
                {
                    Name = group.Name,
                    Parent = root,
                    IsExpanded = true,
                };
                root.Children.Add(target);
                groupCount++;
            }

            foreach (var imported in group.Requests)
            {
                var request = OpenApiRequestFactory.Create(imported);
                request.Owner = target;
                target.Requests.Add(request);
                firstRequest ??= request;
                requestCount++;
            }
        }

        if (firstRequest is not null)
        {
            SelectRequest(firstRequest, persist: false);
        }
        else
        {
            SelectCollection(root, persist: false);
        }

        return new CollectionImportOutcome(document.Title, requestCount, groupCount, null, root.Id);
    }

    private void EnsureOpenApiEnvironments(OpenApiImportDocument document)
    {
        var targets = OpenApiEnvironmentService.Resolve(document);
        EnvironmentModel? first = null;
        foreach (var target in targets)
        {
            var environment = _environments.FirstOrDefault(candidate =>
                candidate.Variables.Any(row =>
                    string.Equals(row.Key, "baseUrl", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(row.Value, target.BaseUrl, StringComparison.OrdinalIgnoreCase)
                )
            );
            if (environment is null)
            {
                var name = target.Name;
                for (
                    var suffix = 2;
                    _environments.Any(candidate => candidate.Name == name);
                    suffix++
                )
                {
                    name = $"{target.Name} ({suffix})";
                }

                environment = new EnvironmentModel { Name = name };
                environment.Variables.AddRow("baseUrl", target.BaseUrl);
                environment.Variables.EnsureTrailingRow();
                _environments.Add(environment);
            }

            first ??= environment;
        }

        if (first is not null)
        {
            ActiveEnvironment.Value = first;
        }
    }

    private void ApplyImportedEnvironment(ImportedEnvironment? environment)
    {
        if (environment is null)
        {
            return;
        }

        var model = _environments.FirstOrDefault(item => item.Name == environment.Name);
        if (model is null)
        {
            model = new EnvironmentModel { Name = environment.Name };
            _environments.Add(model);
        }

        foreach (var variable in environment.Variables)
        {
            model.Variables.AddRow(
                variable.Key,
                variable.Value,
                variable.IsEnabled,
                isSecret: false
            );
        }

        model.Variables.EnsureTrailingRow();
        ActiveEnvironment.Value = model;
    }

    private static RequestCollection ToCollection(ImportedCollection source)
    {
        var collection = new RequestCollection { Name = source.Name };
        foreach (var child in source.Children)
        {
            var model = ToCollection(child);
            model.Parent = collection;
            collection.Children.Add(model);
        }

        foreach (var request in source.Requests)
        {
            var model = ToRequest(request);
            model.Owner = collection;
            collection.Requests.Add(model);
        }

        return collection;
    }

    private static RequestItem ToRequest(ImportedRequest source)
    {
        var request = new RequestItem
        {
            Name = source.Name,
            Method = source.Method,
            Url = source.Url,
            BodyMode = source.BodyMode,
            Body = source.Body,
            GraphQlQuery = source.GraphQlQuery,
            GraphQlVariables = source.GraphQlVariables,
            GraphQlOperationName = source.GraphQlOperationName,
            TimeoutSeconds = source.TimeoutSeconds,
            UploadFieldName = source.UploadFieldName,
        };

        foreach (var field in source.Params)
        {
            request.Params.AddRow(field.Key, field.Value, field.IsEnabled);
        }

        foreach (var field in source.Headers)
        {
            request.Headers.AddRow(field.Key, field.Value, field.IsEnabled);
        }

        foreach (var field in source.FormFields)
        {
            request.FormFields.AddRow(field.Key, field.Value, field.IsEnabled);
        }

        request.Params.EnsureTrailingRow();
        request.Headers.EnsureTrailingRow();
        return request;
    }

    public string BuildCurl(RequestItem request)    {
        try
        {
            var auth = AuthResolver.Resolve(request);
            var injection = auth is null ? null : AuthorizationService.BuildInjection(auth);
            var composed = RequestComposer.Compose(request, ActiveEnvironment.Value, injection);
            return RequestComposer.BuildCurl(composed);
        }
        catch (Exception exception)
        {
            return $"# 无法生成 cURL：{exception.Message}";
        }
    }

    public string BuildPreviewUrl(RequestItem request)
    {
        try
        {
            var composed = RequestComposer.Compose(
                request,
                ActiveEnvironment.Value,
                validateUploadFiles: false
            );
            return composed.Url;
        }
        catch (Exception)
        {
            return request.Url;
        }
    }

    public void MarkDirty()
    {
        _dirty = true;
        IsDirty.Value = true;
    }

    public void SaveIfDirty()
    {
        if (_dirty)
        {
            Persist();
        }
    }

    public void Persist()
    {
        try
        {
            var workspace = WorkspaceStore.Capture(
                _collections,
                _environments,
                _history,
                _recycledHistory,
                _suites,
                _trashedNodes,
                ActiveEnvironment.Value?.Id,
                includeSuites: true,
                SelectedCollection.Value?.Id,
                SelectedRequest.Value?.Id
            );
            _workspaceStore.Save(workspace);
            _settingsStore.Save(Settings);
            _dirty = false;
            IsDirty.Value = false;
        }
        catch (Exception exception)
        {
            Log.Error(exception, "保存工作区失败");
            ShowToast("工作区保存失败，详情见日志");
        }
    }

    public void ApplySettings()
    {
        _requests.TimeoutSeconds = Settings.RequestTimeoutSeconds;
        _requests.AutoFormatResponse = Settings.AutoFormatResponse;
        _requests.SseThinkingPath = Settings.SseThinkingPath;
        _requests.SseContentPath = Settings.SseContentPath;
        PostSharp.Services.AppLog.Reconfigure(Settings.LogDirectory, Settings.LogLevel);
        Persist();
    }

    public async void ShowToast(string message)
    {
        Toast.Value = message;
        var version = ToastVersion.Value + 1;
        ToastVersion.Value = version;
        await Task.Delay(2400).ConfigureAwait(false);
        if (ToastVersion.Value == version)
        {
            Toast.Value = string.Empty;
        }
    }

    public void LogImportFailure(Exception exception) =>
        Log.Warning(exception, "读取导入文件失败");

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SaveIfDirty();
        StopMcp();
        _suiteTimer?.Dispose();
        _suiteTimer = null;
        _sendCts?.Cancel();
        _sendCts?.Dispose();
        _mockServer.Dispose();
    }
}

/// <summary>依赖图里的一条边，带步骤名称便于界面展示。</summary>
public sealed record SuiteEdgeView(
    SuiteWorkflowEdge Edge,
    string SourceName,
    string TargetName,
    string Condition,
    Guid SourceStepId,
    Guid TargetStepId
)
{
    public string Label => $"{SourceName} → {TargetName} · {Condition}";
}

/// <summary>一棵侧栏树在某一时刻的扁平化快照。</summary>
public sealed record TreeRow(
    Guid Id,
    bool IsCollection,
    int Depth,
    string Name,
    string Method,
    bool IsSelected,
    bool IsExpanded,
    bool IsFavorite,
    int RequestCount,
    RequestCollection? Collection,
    RequestItem? Request
)
{
    public double Indent => 10 + Depth * 14;

    public string RowClass =>
        IsCollection
            ? IsSelected ? "tree-row collection selected" : "tree-row collection"
            : IsSelected
                ? "tree-row request selected"
                : "tree-row request";

    public string IndentStyle => $"padding-left: {Indent:0}px";

    public string Chevron => IsExpanded ? "▾" : "▸";

    public string MethodClass => Method.ToUpperInvariant() switch
    {
        "GET" => "method-badge method-get",
        "POST" => "method-badge method-post",
        "PUT" or "PATCH" => "method-badge method-put",
        "DELETE" => "method-badge method-delete",
        _ => "method-badge method-other",
    };
}

/// <summary>响应面板只读快照，避免界面直接持有 <see cref="HttpResult" /> 的大字符串。</summary>
public sealed record ResponseSnapshot(
    bool HasResponse,
    int StatusCode,
    string Reason,
    string Body,
    bool IsJson,
    string MediaType,
    long ElapsedMs,
    long SizeBytes,
    IReadOnlyList<ResponseHeaderView> Headers,
    string Error,
    bool IsSse,
    string SseThinking,
    string SseContent,
    int SseEventCount,
    bool IsTruncated
)
{
    public bool IsSuccess => HasResponse && StatusCode is >= 200 and < 300;

    public string Tone => !HasResponse
        ? "danger"
        : StatusCode switch
        {
            >= 200 and < 300 => "success",
            >= 300 and < 400 => "info",
            >= 400 and < 500 => "warning",
            _ => "danger",
        };

    public string StatusLine => HasResponse ? $"{StatusCode} {Reason}".Trim() : "请求失败";

    public string ElapsedText => ElapsedMs < 1000 ? $"{ElapsedMs} ms" : $"{ElapsedMs / 1000d:0.##} s";

    public string SizeText => SizeBytes < 1024
        ? $"{SizeBytes} B"
        : SizeBytes < 1024 * 1024
            ? $"{SizeBytes / 1024d:0.#} KB"
            : $"{SizeBytes / (1024d * 1024d):0.##} MB";

    public string DisplayBody => IsSse && SseContent.Length > 0 ? SseContent : Body;

    public static ResponseSnapshot From(HttpResult result)
    {
        var body = result.Body;
        if (result.IsJson && !string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var node = JsonNode.Parse(body);
                body = node?.ToJsonString(JsonFormat.Indented) ?? body;
            }
            catch (System.Text.Json.JsonException)
            {
                // 不是合法 JSON 时保持原文显示。
            }
        }

        return new ResponseSnapshot(
            result.HasResponse,
            result.StatusCode,
            result.ReasonPhrase,
            body,
            result.IsJson,
            result.MediaType,
            result.ElapsedMs,
            result.SizeBytes,
            result.Headers,
            result.Error ?? string.Empty,
            result.IsSse,
            result.SseThinking,
            result.SseContent,
            result.SseEventCount,
            result.IsTruncated
        );
    }
}

internal static class JsonFormat
{
    public static System.Text.Json.JsonSerializerOptions Indented { get; } =
        new() { WriteIndented = true };
}
