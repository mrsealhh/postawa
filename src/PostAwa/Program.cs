using System;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using PostAwa;

var arguments = args ?? [];

if (Array.IndexOf(arguments, "--mcp-stdio") >= 0)
{
    return await PostAwa.McpStdioBridge.RunAsync();
}

if (Array.IndexOf(arguments, "--mcp-selftest") >= 0)
{
    return await PostAwa.McpSelfTest.RunAsync();
}

if (Array.IndexOf(arguments, "--apply-update") >= 0)
{
    return await PostAwa.UpdateSelfTest.ApplyAsync();
}

if (Array.IndexOf(arguments, "--update-selftest") >= 0)
{
    return await PostAwa.UpdateSelfTest.RunAsync();
}

if (Array.IndexOf(arguments, "--selftest") >= 0)
{
    return await RunSelfTestAsync();
}

if (Array.IndexOf(arguments, "--headless") >= 0)
{
    Console.WriteLine("PostAwa 无头模式尚未实现。");
    return 2;
}

using var instanceGuard = PostSharp.Services.SingleInstanceGuard.Acquire(
    "PostAwa.SingleInstance"
);
if (!instanceGuard.IsAcquired)
{
    PostSharp.Services.AppActivation.TryActivateRunningInstance();
    return 0;
}

PostSharp.Services.AppLog.Initialize(null);

var preferGpu = Array.IndexOf(arguments, "--software") < 0;

return AwAppBuilder
    .Create()
    .UsePlatformDetect()
    .UseGpuRenderer(preferGpu)
    .UseDefaultTextEngine()
    .ConfigureHost(
        (host, context) =>
        {
            PostAwa.PostAwaRuntime.Platform = context.Platform;
            host.UseFluentTheme();
        }
    )
    .Run<PostAwaApplication>(arguments);

static async Task<int> RunSelfTestAsync()
{
    return await PostAwa.SelfTest.RunAsync();
}

namespace PostAwa
{
    /// <summary>宿主层与 UI 组件之间的少量运行时引用（平台后端、托盘等）。</summary>
    internal static class PostAwaRuntime
    {
        public static AwAUI.Platform.PlatformBackend? Platform { get; set; }
    }

    internal static class McpStdioBridge
    {
        public static async Task<int> RunAsync()
        {
            Console.InputEncoding = System.Text.Encoding.UTF8;
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            using var store = new Services.WorkbenchStore();
            store.Load();
            if (!store.IsMcpRunning.Value)
            {
                store.StartMcp();
            }

            var endpoint = store.McpEndpoint.Value;
            if (string.IsNullOrEmpty(endpoint))
            {
                Console.Error.WriteLine("MCP stdio: 无法启动本机 MCP 端点（端口被占用）。");
                return 2;
            }

            var token = store.Settings.McpRequireToken ? store.McpToken : null;
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            Console.Error.WriteLine($"PostAwa MCP stdio → {endpoint}");

            string? line;
            while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                string payload;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new StringContent(
                            line,
                            System.Text.Encoding.UTF8,
                            "application/json"
                        ),
                    };
                    if (!string.IsNullOrEmpty(token))
                    {
                        request.Headers.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                    }

                    using var response = await http.SendAsync(request).ConfigureAwait(false);
                    payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    payload = new System.Text.Json.Nodes.JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = null,
                        ["error"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["code"] = -32603,
                            ["message"] = exception.Message,
                        },
                    }.ToJsonString();
                }

                if (payload.Length > 0)
                {
                    await Console.Out.WriteLineAsync(payload).ConfigureAwait(false);
                    await Console.Out.FlushAsync().ConfigureAwait(false);
                }
            }

            store.Dispose();
            return 0;
        }
    }

    internal static class McpSelfTest
    {
        public static async Task<int> RunAsync()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var dataDirectory = Path.Combine(
                Path.GetTempPath(),
                "postawa-mcp-" + Guid.NewGuid().ToString("N")
            );
            Environment.SetEnvironmentVariable("POSTAWA_DATA_DIR", dataDirectory);

            using var store = new Services.WorkbenchStore();
            store.Load();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var endpoint = store.McpEndpoint.Value;
            Console.WriteLine($"MCP ENDPOINT: {endpoint}");

            var health = store.FindRequestByName("健康检查");
            if (health is null)
            {
                Console.WriteLine("MCP SELFTEST FAIL: 没有健康检查请求");
                return 1;
            }

            var initialize = await PostAsync(
                http,
                endpoint,
                """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"selftest","version":"1"}}}
                """
            );
            var tools = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""
            );
            var collections = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_collections","arguments":{}}}"""
            );
            var send = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"send_request","arguments":{"id":"__ID__"}}}""".Replace(
                    "__ID__",
                    health.Id.ToString()
                )
            );
            var verify = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"verify_endpoint","arguments":{"url":"__URL__","expectedStatus":200}}}""".Replace(
                    "__URL__",
                    store.MockBaseUrl + "/api/health"
                )
            );
            var audit = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"list_audit","arguments":{"limit":5}}}"""
            );

            var createCollection = await CallToolAsync(
                http,
                endpoint,
                "create_collection",
                """{"name":"MCP 自检集合"}"""
            );
            var collectionId = createCollection?["id"]?.ToString() ?? string.Empty;
            var createRequest = await CallToolAsync(
                http,
                endpoint,
                "create_request",
                """{"collectionId":"__CID__","name":"MCP 自检请求","method":"GET","url":"__URL__","headers":{"X-Mcp":"1"},"bodyMode":"None"}"""
                    .Replace("__CID__", collectionId)
                    .Replace("__URL__", store.MockBaseUrl + "/api/health")
            );
            var requestId = createRequest?["id"]?.ToString() ?? string.Empty;
            var updateRequest = await CallToolAsync(
                http,
                endpoint,
                "update_request",
                """{"id":"__RID__","name":"MCP 自检请求（已更新）"}""".Replace(
                    "__RID__",
                    requestId
                )
            );
            var sendCreated = await CallToolAsync(
                http,
                endpoint,
                "send_request",
                """{"id":"__RID__"}""".Replace("__RID__", requestId)
            );
            var duplicate = await CallToolAsync(
                http,
                endpoint,
                "duplicate_request",
                """{"id":"__RID__"}""".Replace("__RID__", requestId)
            );
            var deleted = await CallToolAsync(
                http,
                endpoint,
                "delete_request",
                """{"id":"__RID__"}""".Replace("__RID__", requestId)
            );
            var trashId = deleted?["trashId"]?.ToString() ?? string.Empty;
            var trash = await CallToolAsync(http, endpoint, "list_trash", "{}");
            var restored = await CallToolAsync(
                http,
                endpoint,
                "restore_trash",
                """{"id":"__TID__"}""".Replace("__TID__", trashId)
            );
            var suiteRun = await CallToolAsync(
                http,
                endpoint,
                "run_suite",
                """{"name":"内置 Mock 冒烟测试"}"""
            );

            var toolsCount = tools?["result"]?["tools"]?.AsArray().Count ?? 0;
            var sendStatus = send?["result"]?["content"]?[0]?["text"]?.ToString() ?? string.Empty;
            var verifyOk = verify?["result"]?["content"]?[0]?["text"]?.ToString().Contains("\"ok\": true") == true;
            var auditHasMcp = audit?["result"]?["content"]?[0]?["text"]?.ToString()
                .Contains("\"source\": \"MCP\"") == true;

            Console.WriteLine($"MCP INIT: {initialize?["result"]?["serverInfo"]?["name"]}");
            Console.WriteLine($"MCP TOOLS: {toolsCount}");
            Console.WriteLine(
                $"MCP COLLECTIONS: {(collections?["result"]?["content"]?[0]?["text"]?.ToString().Contains("健康检查") == true ? "ok" : "missing")}"
            );
            Console.WriteLine(
                $"MCP SEND: {(sendStatus.Contains("\"status\": 200") ? "200 OK" : sendStatus)}"
            );
            Console.WriteLine($"MCP VERIFY: {(verifyOk ? "ok" : "fail")}");
            Console.WriteLine($"MCP AUDIT: {(auditHasMcp ? "ok" : "missing")}");

            store.Settings.McpRequireToken = true;
            var unauthorized = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":7,"method":"tools/list"}"""
            );
            var token = store.McpToken;
            var authorized = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":8,"method":"tools/list"}""",
                token
            );
            var authPassed = unauthorized is null && authorized is not null;
            Console.WriteLine(
                $"MCP TOKEN: {(authPassed ? "401 without token / 200 with token" : "fail")}"
            );

            var clientSecret = store.CreateMcpClientToken(
                "selftest-client",
                allowSend: false,
                allowWrite: false,
                allowAdmin: false
            );
            var scopedTools = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":9,"method":"tools/list"}""",
                clientSecret.Token
            );
            var scopedCount = scopedTools?["result"]?["tools"]?.AsArray().Count ?? 0;
            var denied = await PostAsync(
                http,
                endpoint,
                """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"send_request","arguments":{"id":"__ID__"}}}""".Replace(
                    "__ID__",
                    health.Id.ToString()
                ),
                clientSecret.Token
            );
            var clientScoped =
                scopedCount > 0
                && scopedCount < toolsCount
                && denied?["error"]?["code"]?.ToString() == "-32003";
            Console.WriteLine(
                $"MCP CLIENT TOKEN: {(clientScoped ? $"scoped tools {scopedCount}, send denied" : $"fail (scoped={scopedCount}/{toolsCount}, err={scopedTools?["error"]?["message"]}, code={denied?["error"]?["code"]})")}"
            );

            var writeOk =
                !string.IsNullOrEmpty(collectionId)
                && !string.IsNullOrEmpty(requestId)
                && updateRequest?["name"]?.ToString().Contains("已更新") == true
                && sendCreated?["status"]?.ToString() == "200"
                && duplicate?["id"]?.ToString() != requestId
                && trash?["count"]?.ToString() == "1"
                && restored?["restored"]?.ToString() == "true"
                && suiteRun?["passed"]?.ToString() == "4"
                && suiteRun?["failed"]?.ToString() == "0";
            Console.WriteLine(
                $"MCP WRITE: {(writeOk ? "collection/request/update/send/duplicate/trash/restore ok" : "fail")}"
            );
            Console.WriteLine($"MCP SUITE: {suiteRun?["summary"]}");

            var passed =
                toolsCount >= 20
                && sendStatus.Contains("\"status\": 200")
                && verifyOk
                && auditHasMcp
                && authPassed
                && clientScoped
                && writeOk;
            Console.WriteLine(passed ? "MCP SELFTEST OK" : "MCP SELFTEST FAIL");
            if (passed)
            {
                try
                {
                    Directory.Delete(dataDirectory, recursive: true);
                }
                catch (IOException)
                {
                    // 临时目录留给系统清理。
                }
            }

            return passed ? 0 : 1;
        }

        private static async Task<System.Text.Json.Nodes.JsonNode?> CallToolAsync(
            HttpClient http,
            string endpoint,
            string name,
            string argumentsJson
        )
        {
            var payload = new System.Text.Json.Nodes.JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Guid.NewGuid().ToString("N"),
                ["method"] = "tools/call",
                ["params"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = System.Text.Json.Nodes.JsonNode.Parse(argumentsJson),
                },
            };
            var response = await PostAsync(http, endpoint, payload.ToJsonString())
                .ConfigureAwait(false);
            var text = response?["result"]?["content"]?[0]?["text"]?.ToString();
            return string.IsNullOrEmpty(text)
                ? null
                : System.Text.Json.Nodes.JsonNode.Parse(text);
        }

        private static async Task<System.Text.Json.Nodes.JsonNode?> PostAsync(
            HttpClient http,
            string endpoint,
            string body,
            string? token = null
        )
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Bearer",
                    token
                );
            }

            using var response = await http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return System.Text.Json.Nodes.JsonNode.Parse(text);
        }
    }

    internal static class SelfTest
    {
        public static async Task<int> RunAsync()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var dataDirectory = Path.Combine(
                Path.GetTempPath(),
                "postawa-selftest-" + Guid.NewGuid().ToString("N")
            );
            Environment.SetEnvironmentVariable("POSTAWA_DATA_DIR", dataDirectory);

            using var store = new Services.WorkbenchStore();
            store.Load();
            var request = store.FindRequestByName("健康检查");
            if (request is null)
            {
                Console.WriteLine("SELFTEST FAIL: 工作区里没有健康检查请求");
                return 1;
            }

            store.SelectRequest(request, persist: false);
            await store.SendAsync();
            var response = store.Response.Value;
            if (response is null)
            {
                Console.WriteLine($"SELFTEST FAIL: 没有响应，错误={store.SendError.Value}");
                return 1;
            }

            Console.WriteLine(
                $"SELFTEST SEND: {response.StatusLine} · {response.ElapsedText} · {response.SizeText}"
            );

            var import = store.ImportFromText(
                "selftest.sh",
                "curl 'https://example.com/api/users?page=2' -H 'Accept: application/json'"
            );
            Console.WriteLine($"SELFTEST IMPORT: {import}");

            var suite = store.Suites.FirstOrDefault();
            var suitePassed = true;
            var dagPassed = true;
            if (suite is not null)
            {
                await store.RunSuiteAsync(suite);
                var run = store.SelectedSuiteRun.Value;
                suitePassed = run is { Failed: 0 } && run.Passed > 0;
                Console.WriteLine($"SELFTEST SUITE: {run?.Summary ?? "无运行结果"}");

                store.SetWorkflowEnabled(suite, true);
                await store.RunSuiteAsync(suite);
                var dagRun = store.SelectedSuiteRun.Value;
                dagPassed =
                    dagRun is { Failed: 0 }
                    && dagRun.NodeStates.Count > 0
                    && dagRun.EdgeStates.Count > 0;
                Console.WriteLine(
                    $"SELFTEST DAG: {dagRun?.Summary ?? "无运行结果"} · "
                        + $"{dagRun?.NodeStates.Count ?? 0} 节点 / {dagRun?.EdgeStates.Count ?? 0} 连线"
                );
            }

            var mappingSuite = store.NewSuite();
            mappingSuite.Name = "映射自检";
            var echoRequest = store.FindRequestByName("回显请求");
            var mappingPassed = false;
            if (echoRequest is not null)
            {
                var healthStep = new TestStep
                {
                    RequestId = request.Id,
                    RequestName = request.Name,
                    Method = request.Method,
                    Url = request.Url,
                    ExpectedStatus = 200,
                };
                var echoStep = new TestStep
                {
                    RequestId = echoRequest.Id,
                    RequestName = echoRequest.Name,
                    Method = "POST",
                    Url = echoRequest.Url,
                    ExpectedStatus = 200,
                };
                echoStep.InputMappings.Add(
                    new InputMapping
                    {
                        SourceStepId = healthStep.Id,
                        SourcePath = "service",
                        TargetKind = "Body",
                        TargetPath = "serviceName",
                        Template = "{value}",
                    }
                );
                mappingSuite.Steps.Add(healthStep);
                mappingSuite.Steps.Add(echoStep);

                await store.RunSuiteAsync(mappingSuite);
                var sequentialRun = store.SelectedSuiteRun.Value;
                var mapped = sequentialRun?.Steps.LastOrDefault()?.ResponsePreview
                    .Contains("postawa-mock") == true;

                store.SetWorkflowEnabled(mappingSuite, true);
                await store.RunSuiteAsync(mappingSuite);
                var dagMapped = store.SelectedSuiteRun.Value?.Steps.LastOrDefault()?.ResponsePreview
                    .Contains("postawa-mock") == true;
                mappingPassed = mapped && dagMapped;
                Console.WriteLine(
                    $"SELFTEST MAPPING: {(mappingPassed ? "sequential + dag ok" : "fail")}"
                );
            }

            await store.RunPipelineAsync();
            var pipelinePassed = store.PipelineResult.Value?.Passed == true;
            Console.WriteLine($"SELFTEST PIPELINE: {store.PipelineMessage.Value}");

            store.ApplyPipelineTemplate("CI 冒烟");
            store.BuildPipelineGraph();
            var graphPassed =
                store.PipelineHasGraph.Value
                && store.PipelineNodes.Count == 2
                && store.PipelineEdges.Count == 1;
            var firstNode = store.PipelineNodes.FirstOrDefault(node => node.RequestIndex == 0);
            if (firstNode is not null)
            {
                store.SelectPipelineNode(firstNode);
                store.PipelineNodeUrl.Value = "/api/users/1";
                store.UpdatePipelineNode();
            }

            var editPassed = store.PipelineDraft.Value.Contains(
                "/api/users/1",
                StringComparison.Ordinal
            );
            store.SavePipeline();
            var savedPath = Path.Combine(
                PostSharp.Services.AppPaths.PipelineDirectory,
                $"{store.PipelineName.Value}.yaml"
            );
            var savePassed = File.Exists(savedPath);
            var suiteFromImport = store.HasLastImport;
            if (suiteFromImport)
            {
                store.CreateSuiteFromLastImport();
            }

            var suiteFromImportPassed =
                suiteFromImport && store.SelectedSuite.Value?.Steps.Count > 0;
            Console.WriteLine(
                $"SELFTEST PIPELINE CENTER: graph={graphPassed} edit={editPassed} "
                    + $"save={savePassed} importSuite={suiteFromImportPassed}"
            );

            var openApi = store.ImportFromText(
                "selftest-openapi.json",
                """
                {
                  "openapi": "3.0.0",
                  "info": { "title": "Selftest API", "version": "1.0" },
                  "servers": [{ "url": "https://api.selftest.dev" }],
                  "paths": {
                    "/ping": {
                      "get": {
                        "operationId": "ping",
                        "responses": { "200": { "description": "ok" } }
                      }
                    }
                  }
                }
                """
            );
            Console.WriteLine($"SELFTEST OPENAPI: {openApi}");

            var passed =
                response.IsSuccess
                && import.StartsWith("已导入", StringComparison.Ordinal)
                && suitePassed
                && dagPassed
                && mappingPassed
                && pipelinePassed
                && graphPassed
                && editPassed
                && savePassed
                && suiteFromImportPassed
                && openApi.StartsWith("已导入 OpenAPI", StringComparison.Ordinal);
            Console.WriteLine(passed ? "SELFTEST OK" : "SELFTEST FAIL");
            if (passed)
            {
                try
                {
                    Directory.Delete(dataDirectory, recursive: true);
                }
                catch (IOException)
                {
                    // 临时目录被占用时留给系统清理。
                }
            }

            return passed ? 0 : 1;
        }
    }

    internal sealed class PostAwaApplication : Application
    {
        private PostSharp.Services.AppActivation? _activation;

        public override void OnFrameworkInitializationCompleted()
        {
            switch (Lifetime)
            {
                case DesktopApplicationLifetime desktop:
                {
                    var window = new Window(
                        new WindowOptions
                        {
                            Title = "PostAwa · 轻量接口调试",
                            Size = new Size(1400, 900),
                            MinWidth = 1000,
                            MinHeight = 660,
                            StartupLocation = WindowStartupLocation.CenterScreen,
                            Decorations = WindowDecorations.None,
                        }
                    )
                    {
                        Content = new Components.App(),
                    };
                    desktop.MainWindow = window;
                    _activation = PostSharp.Services.AppActivation.Start(() =>
                    {
                        if (window.Host?.Dispatcher is { } dispatcher)
                        {
                            dispatcher.Post(() => window.BringToFront());
                        }
                    });
                    break;
                }
                case SingleViewApplicationLifetime singleView:
                    singleView.MainView = new Components.App();
                    break;
            }
        }

        public override void OnExit(int exitCode)
        {
            _activation?.Dispose();
            _activation = null;
            base.OnExit(exitCode);
        }
    }
}
