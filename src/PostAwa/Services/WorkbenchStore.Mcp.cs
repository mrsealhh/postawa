using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwAUI.UI;
using PostSharp.Models;

namespace PostAwa.Services;

/// <summary>
/// PostAwa 的精简 MCP 服务：复用内置 Mock 的环回监听器，在 <c>/mcp</c> 暴露 JSON-RPC 2.0。
/// 只接线最常用的读写工具；PostSharp 的完整工具集仍依赖它的 Avalonia 视图模型适配层。
/// </summary>
public sealed partial class WorkbenchStore
{
    private const string McpProtocolVersion = "2024-11-05";

    private static readonly JsonSerializerOptions McpJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private bool _mcpAttached;

    public State<bool> IsMcpRunning { get; } = new(false);

    public State<string> McpEndpoint { get; } = new(string.Empty);

    public State<string> McpMessage { get; } = new("MCP 未启动");

    public State<int> McpToolCount { get; } = new(0);

    public IReadOnlyList<McpToolInfo> McpToolInfos =>
        McpTools.Select(tool => new McpToolInfo(tool.Name, tool.Description, tool.IsWrite)).ToList();

    public string McpConfigSample
    {
        get
        {
            var server = new JsonObject { ["url"] = McpEndpoint.Value };
            if (Settings.McpRequireToken)
            {
                server["headers"] = new JsonObject
                {
                    ["Authorization"] = "Bearer <在 PostAwa 中复制令牌>",
                };
            }

            return new JsonObject
            {
                ["mcpServers"] = new JsonObject { ["postawa"] = server },
            }.ToJsonString(McpJsonOptions);
        }
    }

    public void SetMcpRequireToken(bool value)
    {
        Settings.McpRequireToken = value;
        if (value)
        {
            Settings.GetMcpToken();
        }

        Persist();
    }

    public void SetMcpReadOnly(bool value)
    {
        Settings.McpReadOnly = value;
        Persist();
    }

    public void SetMcpAllowSend(bool value)
    {
        Settings.McpAllowSend = value;
        Persist();
    }

    public State<int> McpTokenVersion { get; } = new(0);

    public IReadOnlyList<McpClientTokenInfo> GetMcpClientTokens() =>
        Settings
            .McpClientTokens.Select(token => new McpClientTokenInfo(
                token.Id,
                token.Name,
                token.AllowSend,
                token.AllowWrite,
                token.AllowAdmin,
                token.CreatedAt
            ))
            .ToList();

    public McpClientTokenSecret CreateMcpClientToken(
        string name,
        bool allowSend,
        bool allowWrite,
        bool allowAdmin
    )
    {
        var secret = McpTokenService.Generate();
        var token = new McpClientToken
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(name) ? "客户端" : name.Trim(),
            TokenHash = McpTokenService.Hash(secret),
            AllowSend = allowSend,
            AllowWrite = allowWrite,
            AllowAdmin = allowAdmin,
            CreatedAt = DateTimeOffset.Now,
        };
        Settings.McpClientTokens.Add(token);
        Persist();
        McpTokenVersion.Value++;
        return new McpClientTokenSecret(
            token.Id,
            token.Name,
            secret,
            token.AllowSend,
            token.AllowWrite,
            token.AllowAdmin
        );
    }

    public void RevokeMcpClientToken(string id)
    {
        var token = Settings.McpClientTokens.FirstOrDefault(candidate => candidate.Id == id);
        if (token is null)
        {
            return;
        }

        Settings.McpClientTokens.Remove(token);
        Persist();
        McpTokenVersion.Value++;
    }

    private bool IsToolAllowed(McpTool tool, McpClientToken? client)
    {
        if (tool.IsAdmin && !(Settings.McpAllowAdmin && (client?.AllowAdmin ?? true)))
        {
            return false;
        }

        if (tool.IsSend && !(Settings.McpAllowSend && (client?.AllowSend ?? true)))
        {
            return false;
        }

        if (tool.IsWrite && !(Settings.McpAllowWrite && (client?.AllowWrite ?? true)))
        {
            return false;
        }

        return !Settings.McpReadOnly || !(tool.IsWrite || tool.IsSend);
    }

    public void StartMcp()
    {
        if (_mcpAttached)
        {
            return;
        }

        _mockServer.CustomHandler = HandleMcpRequestAsync;
        _mcpAttached = true;
        IsMcpRunning.Value = true;
        McpEndpoint.Value = _mockServer.BaseUrl + "/mcp";
        McpToolCount.Value = McpTools.Count;
        McpMessage.Value = $"MCP 已就绪 · {McpEndpoint.Value}";
    }

    public void StopMcp()
    {
        if (!_mcpAttached)
        {
            return;
        }

        _mockServer.CustomHandler = null;
        _mcpAttached = false;
        IsMcpRunning.Value = false;
        McpMessage.Value = "MCP 已停止";
    }

    public void SetMcpEnabled(bool enabled)
    {
        Settings.McpServiceMode = enabled ? McpServiceModes.Page : McpServiceModes.Disabled;
        if (enabled)
        {
            StartMcp();
        }
        else
        {
            StopMcp();
        }

        Persist();
    }

    public string McpToken
    {
        get
        {
            var token = Settings.GetMcpToken();
            Persist();
            return token;
        }
    }

    private McpClientToken? FindMcpClientToken(IReadOnlyDictionary<string, string> headers)
    {
        if (!Settings.McpRequireToken)
        {
            return null;
        }

        var authorization = headers.FirstOrDefault(pair =>
            pair.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
        );
        if (string.IsNullOrEmpty(authorization.Value))
        {
            return null;
        }

        var value = authorization.Value.Trim();
        const string prefix = "Bearer ";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..].Trim();
        }

        if (
            McpTokenService.FixedEquals(
                McpTokenService.Unprotect(Settings.McpTokenCipher),
                value
            )
            || McpTokenService.FixedEquals(Settings.GetMcpToken(), value)
        )
        {
            return null;
        }

        var hash = McpTokenService.Hash(value);
        return Settings.McpClientTokens.FirstOrDefault(token =>
            McpTokenService.FixedEquals(token.TokenHash, hash)
        );
    }

    private (bool Authorized, McpClientToken? Client) AuthorizeMcp(
        IReadOnlyDictionary<string, string> headers
    )
    {
        if (!Settings.McpRequireToken)
        {
            return (true, null);
        }

        var authorization = headers.FirstOrDefault(pair =>
            pair.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
        );
        if (string.IsNullOrEmpty(authorization.Value))
        {
            return (false, null);
        }

        var value = authorization.Value.Trim();
        const string prefix = "Bearer ";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..].Trim();
        }

        if (
            McpTokenService.FixedEquals(
                McpTokenService.Unprotect(Settings.McpTokenCipher),
                value
            )
            || McpTokenService.FixedEquals(Settings.GetMcpToken(), value)
        )
        {
            return (true, null);
        }

        var hash = McpTokenService.Hash(value);
        var client = Settings.McpClientTokens.FirstOrDefault(token =>
            McpTokenService.FixedEquals(token.TokenHash, hash)
        );
        return (client is not null, client);
    }

    private async Task<RawHttpResponse?> HandleMcpRequestAsync(
        string method,
        string target,
        IReadOnlyDictionary<string, string> headers,
        string body,
        CancellationToken cancellationToken
    )
    {
        var path = new Uri("http://127.0.0.1" + target).AbsolutePath;
        if (!path.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (method == "GET")
        {
            return JsonResponse(
                new JsonObject
                {
                    ["name"] = "PostAwa MCP",
                    ["endpoint"] = McpEndpoint.Value,
                    ["protocolVersion"] = McpProtocolVersion,
                    ["tools"] = McpToolCount.Value,
                }
            );
        }

        if (method != "POST")
        {
            return new RawHttpResponse(405, "Method Not Allowed", "text/plain", "POST /mcp");
        }

        var (authorized, client) = AuthorizeMcp(headers);
        if (!authorized)
        {
            return JsonResponse(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32001,
                        ["message"] = "缺少或无效的 MCP Bearer 令牌。",
                    },
                    ["id"] = null,
                },
                401
            );
        }

        JsonNode? request;
        try
        {
            request = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return RpcError(null, -32700, "请求体不是合法 JSON。");
        }

        if (request is not JsonObject rpc)
        {
            return RpcError(null, -32600, "请求体必须是 JSON 对象。");
        }

        var id = rpc["id"]?.DeepClone();
        var rpcMethod = rpc["method"]?.GetValue<string>();
        if (string.IsNullOrEmpty(rpcMethod))
        {
            return RpcError(id, -32600, "缺少 method。");
        }

        if (id is null)
        {
            // 通知类消息（notifications/initialized 等）只需要接受。
            return new RawHttpResponse(202, "Accepted", "text/plain", string.Empty);
        }

        try
        {
            var parameters = rpc["params"] as JsonObject;
            var result = rpcMethod switch
            {
                "initialize" => InitializeResult(),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = BuildToolList(client) },
                "tools/call" => await CallToolAsync(parameters, client, cancellationToken)
                    .ConfigureAwait(false),
                _ => throw new McpToolException(-32601, $"不支持的方法：{rpcMethod}"),
            };

            return RpcResult(id, result);
        }
        catch (McpToolException exception)
        {
            return RpcError(id, exception.Code, exception.Message);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "MCP 调用失败 {Method}", rpcMethod);
            return RpcError(id, -32603, exception.Message);
        }
    }

    private static JsonObject InitializeResult() =>
        new()
        {
            ["protocolVersion"] = McpProtocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "PostAwa",
                ["version"] = "1.0.0",
            },
        };

    private async Task<JsonObject> CallToolAsync(
        JsonObject? parameters,
        McpClientToken? client,
        CancellationToken cancellationToken
    )
    {
        var name = parameters?["name"]?.GetValue<string>();
        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        if (string.IsNullOrEmpty(name))
        {
            throw new McpToolException(-32602, "tools/call 缺少 name。");
        }

        var tool = McpTools.FirstOrDefault(candidate => candidate.Name == name);
        if (tool is null)
        {
            throw new McpToolException(-32602, $"未注册的工具：{name}");
        }

        if (!IsToolAllowed(tool, client))
        {
            throw new McpToolException(-32003, "当前 MCP 权限不允许调用该工具。");
        }

        var payload = name switch
        {
            "list_collections" => await OnUiAsync(BuildCollectionsJson).ConfigureAwait(false),
            "get_request" => await OnUiAsync(() => GetRequestJson(arguments)).ConfigureAwait(false),
            "get_curl" => await OnUiAsync(() => GetCurlJson(arguments)).ConfigureAwait(false),
            "send_request" => await SendRequestForMcpAsync(arguments, cancellationToken)
                .ConfigureAwait(false),
            "verify_endpoint" => await VerifyEndpointForMcpAsync(arguments, cancellationToken)
                .ConfigureAwait(false),
            "list_environments" => await OnUiAsync(BuildEnvironmentsJson).ConfigureAwait(false),
            "list_history" => await OnUiAsync(() => BuildHistoryJson(arguments)).ConfigureAwait(false),
            "list_audit" => await OnUiAsync(() => BuildAuditJson(arguments)).ConfigureAwait(false),
            "get_settings" => await OnUiAsync(BuildSettingsJson).ConfigureAwait(false),
            "update_settings" => await OnUiAsync(() => UpdateSettingsForMcp(arguments))
                .ConfigureAwait(false),
            "get_storage_config" => await OnUiAsync(BuildStorageConfigJson).ConfigureAwait(false),
            "list_suites" => await OnUiAsync(BuildSuitesJson).ConfigureAwait(false),
            "create_collection" => await OnUiAsync(() => CreateCollectionForMcp(arguments))
                .ConfigureAwait(false),
            "update_collection" => await OnUiAsync(() => UpdateCollectionForMcp(arguments))
                .ConfigureAwait(false),
            "delete_collection" => await OnUiAsync(() => DeleteCollectionForMcp(arguments))
                .ConfigureAwait(false),
            "create_request" => await OnUiAsync(() => CreateRequestForMcp(arguments))
                .ConfigureAwait(false),
            "update_request" => await OnUiAsync(() => UpdateRequestForMcp(arguments))
                .ConfigureAwait(false),
            "delete_request" => await OnUiAsync(() => DeleteRequestForMcp(arguments))
                .ConfigureAwait(false),
            "duplicate_request" => await OnUiAsync(() => DuplicateRequestForMcp(arguments))
                .ConfigureAwait(false),
            "move_request" => await OnUiAsync(() => MoveRequestForMcp(arguments))
                .ConfigureAwait(false),
            "run_suite" => await RunSuiteForMcpAsync(arguments, cancellationToken)
                .ConfigureAwait(false),
            "list_trash" => await OnUiAsync(BuildTrashJson).ConfigureAwait(false),
            "restore_trash" => await OnUiAsync(() => RestoreTrashForMcp(arguments))
                .ConfigureAwait(false),
            "purge_trash" => await OnUiAsync(() => PurgeTrashForMcp(arguments))
                .ConfigureAwait(false),
            _ => throw new McpToolException(-32601, $"工具未实现：{name}"),
        };

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = payload.ToJsonString(McpJsonOptions),
                }
            ),
            ["isError"] = false,
        };
    }

    private JsonObject BuildCollectionsJson()
    {
        var collections = new JsonArray();
        foreach (var collection in _collections)
        {
            collections.Add(CollectionNode(collection));
        }

        return new JsonObject
        {
            ["activeEnvironment"] = ActiveEnvironment.Value?.Name,
            ["count"] = _collections.Count,
            ["collections"] = collections,
        };
    }

    private static JsonObject CollectionNode(RequestCollection collection)
    {
        var requests = new JsonArray();
        foreach (var request in collection.Requests)
        {
            requests.Add(
                new JsonObject
                {
                    ["id"] = request.Id,
                    ["name"] = request.Name,
                    ["method"] = request.Method,
                    ["protocol"] = RequestProtocol.Normalize(request.Protocol),
                    ["url"] = request.Url,
                }
            );
        }

        var children = new JsonArray();
        foreach (var child in collection.Children)
        {
            children.Add(CollectionNode(child));
        }

        return new JsonObject
        {
            ["id"] = collection.Id,
            ["name"] = collection.Name,
            ["favorite"] = collection.IsFavorite,
            ["requests"] = requests,
            ["children"] = children,
        };
    }

    private JsonObject GetRequestJson(JsonObject arguments)
    {
        var request = FindRequestById(ReadGuid(arguments, "id"));
        if (request is null)
        {
            throw new McpToolException(-32004, "请求不存在。");
        }

        return RequestNode(request);
    }

    private JsonObject RequestNode(RequestItem request)
    {
        var headers = new JsonObject();
        foreach (var row in request.Headers.ActiveRows)
        {
            headers[row.Key] = row.Value;
        }

        var parameters = new JsonObject();
        foreach (var row in request.Params.ActiveRows)
        {
            parameters[row.Key] = row.Value;
        }

        return new JsonObject
        {
            ["id"] = request.Id,
            ["name"] = request.Name,
            ["protocol"] = RequestProtocol.Normalize(request.Protocol),
            ["method"] = request.Method,
            ["url"] = request.Url,
            ["collectionId"] = request.Owner?.Id,
            ["collectionName"] = request.Owner?.Name,
            ["params"] = parameters,
            ["headers"] = headers,
            ["bodyMode"] = request.BodyMode,
            ["body"] = request.Body,
            ["timeoutSeconds"] = request.TimeoutSeconds,
            ["followRedirects"] = request.FollowRedirects,
            ["authType"] = request.Auth.AuthType,
            ["remoteUrl"] = BuildPreviewUrl(request),
        };
    }

    private JsonObject GetCurlJson(JsonObject arguments)
    {
        var request = FindRequestById(ReadGuid(arguments, "id"));
        if (request is null)
        {
            throw new McpToolException(-32004, "请求不存在。");
        }

        return new JsonObject
        {
            ["id"] = request.Id,
            ["name"] = request.Name,
            ["curl"] = BuildCurl(request),
        };
    }

    private async Task<JsonObject> SendRequestForMcpAsync(
        JsonObject arguments,
        CancellationToken cancellationToken
    )
    {
        var request = await OnUiAsync(() => BuildMcpRequest(arguments)).ConfigureAwait(false);
        var environment = await OnUiAsync(() => ActiveEnvironment.Value).ConfigureAwait(false);
        var injection = await OnUiAsync(() =>
            {
                var auth = AuthResolver.Resolve(request);
                return auth is null ? null : AuthorizationService.BuildInjection(auth);
            })
            .ConfigureAwait(false);
        var composed = RequestComposer.Compose(request, environment, injection);
        var result = await _requests
            .SendAsync(
                composed,
                request.Url,
                cancellationToken,
                request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 0
            )
            .ConfigureAwait(false);

        await OnUiAsync(() =>
            {
                AddHistory(request, result);
                AddMcpAudit(request, result, composed, "send_request");
            })
            .ConfigureAwait(false);

        return DescribeResponse(result);
    }

    private async Task<JsonObject> VerifyEndpointForMcpAsync(
        JsonObject arguments,
        CancellationToken cancellationToken
    )
    {
        var url = ReadString(arguments, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new McpToolException(-32602, "verify_endpoint 需要 url。");
        }

        var expected = ReadInt(arguments, "expectedStatus") ?? 200;
        var method = ReadString(arguments, "method");
        if (string.IsNullOrWhiteSpace(method))
        {
            method = "GET";
        }

        var request = new RequestItem
        {
            Name = "MCP verify_endpoint",
            Method = method.ToUpperInvariant(),
            Url = url,
            TimeoutSeconds = ReadInt(arguments, "timeoutSeconds") ?? 0,
        };
        var composed = RequestComposer.Compose(request, null);
        var result = await _requests
            .SendAsync(composed, request.Url, cancellationToken, request.TimeoutSeconds)
            .ConfigureAwait(false);

        await OnUiAsync(() => AddMcpAudit(request, result, composed, "verify_endpoint"))
            .ConfigureAwait(false);

        return new JsonObject
        {
            ["ok"] = result.HasResponse && result.StatusCode == expected,
            ["expectedStatus"] = expected,
            ["statusCode"] = result.StatusCode,
            ["reason"] = result.ReasonPhrase,
            ["elapsedMs"] = result.ElapsedMs,
            ["error"] = result.Error,
        };
    }

    private RequestItem BuildMcpRequest(JsonObject arguments)
    {
        var id = ReadGuid(arguments, "id");
        RequestItem request;
        if (id is not null)
        {
            var source = FindRequestById(id.Value);
            if (source is null)
            {
                throw new McpToolException(-32004, "请求不存在。");
            }

            request = source.Clone();
            request.Owner = source.Owner;
        }
        else
        {
            request = new RequestItem
            {
                Name = ReadString(arguments, "name") ?? "MCP 请求",
                Method = (ReadString(arguments, "method") ?? "GET").ToUpperInvariant(),
                Url = ReadString(arguments, "url") ?? string.Empty,
                BodyMode = ReadString(arguments, "bodyMode") ?? "Json",
                Body = ReadString(arguments, "body") ?? string.Empty,
                TimeoutSeconds = ReadInt(arguments, "timeoutSeconds") ?? 0,
            };

            if (arguments["headers"] is JsonObject headers)
            {
                foreach (var (key, value) in headers)
                {
                    if (value is not null)
                    {
                        request.Headers.AddRow(key, value.ToString());
                    }
                }
            }

            if (arguments["params"] is JsonObject parameters)
            {
                foreach (var (key, value) in parameters)
                {
                    if (value is not null)
                    {
                        request.Params.AddRow(key, value.ToString());
                    }
                }
            }
        }

        foreach (var row in request.Headers)
        {
            row.IsEnabled = true;
        }

        return request;
    }

    private void AddMcpAudit(
        RequestItem request,
        HttpResult result,
        ComposedRequest composed,
        string tool
    )
    {
        try
        {
            var entry = new AuditEntry
            {
                Source = "MCP",
                Tool = tool,
                Client = "MCP",
                Permission = Settings.McpReadOnly ? "ReadOnly" : "ReadWrite",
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
                RequestBodyPreview = AuditEntry.LimitAiText(
                    request.Body.Length > 2000 ? request.Body[..2000] : request.Body
                ),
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
            Log.Warning(exception, "写入 MCP 审计失败");
        }
    }

    private static JsonObject DescribeResponse(HttpResult result)
    {
        var headers = new JsonObject();
        foreach (var header in result.Headers)
        {
            headers[header.Key] = header.Value;
        }

        var body = result.Body.Length > 64 * 1024 ? result.Body[..(64 * 1024)] : result.Body;
        return new JsonObject
        {
            ["hasResponse"] = result.HasResponse,
            ["status"] = result.StatusCode,
            ["reason"] = result.ReasonPhrase,
            ["contentType"] = result.MediaType,
            ["elapsedMs"] = result.ElapsedMs,
            ["sizeBytes"] = result.SizeBytes,
            ["headers"] = headers,
            ["body"] = body,
            ["truncated"] = result.Body.Length > 64 * 1024,
            ["isSse"] = result.IsSse,
            ["error"] = result.Error,
        };
    }

    private JsonObject BuildEnvironmentsJson()
    {
        var environments = new JsonArray();
        foreach (var environment in _environments)
        {
            var variables = new JsonArray();
            foreach (var row in environment.Variables.ActiveRows)
            {
                variables.Add(
                    new JsonObject
                    {
                        ["key"] = row.Key,
                        ["value"] = row.IsSecret ? "******" : row.Value,
                        ["secret"] = row.IsSecret,
                    }
                );
            }

            environments.Add(
                new JsonObject
                {
                    ["id"] = environment.Id,
                    ["name"] = environment.Name,
                    ["active"] = ReferenceEquals(environment, ActiveEnvironment.Value),
                    ["variables"] = variables,
                }
            );
        }

        return new JsonObject { ["environments"] = environments };
    }

    private JsonObject BuildHistoryJson(JsonObject arguments)
    {
        var limit = Math.Clamp(ReadInt(arguments, "limit") ?? 20, 1, 200);
        var history = new JsonArray();
        foreach (var entry in _history.Take(limit))
        {
            history.Add(
                new JsonObject
                {
                    ["name"] = entry.Name,
                    ["method"] = entry.Method,
                    ["url"] = entry.Url,
                    ["status"] = entry.StatusCode,
                    ["elapsedMs"] = entry.DurationMs,
                    ["timestamp"] = entry.Timestamp,
                }
            );
        }

        return new JsonObject { ["history"] = history };
    }

    private JsonObject BuildAuditJson(JsonObject arguments)
    {
        EnsureAuditLoaded();
        var limit = Math.Clamp(ReadInt(arguments, "limit") ?? 20, 1, 200);
        var audit = new JsonArray();
        foreach (var entry in _audit.Take(limit))
        {
            audit.Add(
                new JsonObject
                {
                    ["id"] = entry.Id,
                    ["source"] = entry.Source,
                    ["tool"] = entry.Tool,
                    ["name"] = entry.RequestName,
                    ["method"] = entry.Method,
                    ["url"] = entry.Url,
                    ["status"] = entry.StatusCode,
                    ["elapsedMs"] = entry.ElapsedMs,
                    ["success"] = entry.IsSuccess,
                    ["timestamp"] = entry.Timestamp,
                    ["error"] = entry.Error,
                }
            );
        }

        return new JsonObject { ["audit"] = audit };
    }

    private JsonObject BuildSettingsJson() =>
        new()
        {
            ["theme"] = Settings.Theme,
            ["requestTimeoutSeconds"] = Settings.RequestTimeoutSeconds,
            ["autoFormatResponse"] = Settings.AutoFormatResponse,
            ["mcp"] = new JsonObject
            {
                ["endpoint"] = McpEndpoint.Value,
                ["running"] = IsMcpRunning.Value,
                ["requireToken"] = Settings.McpRequireToken,
                ["readOnly"] = Settings.McpReadOnly,
                ["allowSend"] = Settings.McpAllowSend,
                ["toolCount"] = McpToolCount.Value,
            },
            ["workspace"] = WorkspacePath,
        };

    private JsonObject UpdateSettingsForMcp(JsonObject arguments)
    {
        if (ReadString(arguments, "theme") is { Length: > 0 } theme)
        {
            Settings.Theme = theme;
        }

        if (ReadInt(arguments, "requestTimeoutSeconds") is { } timeout)
        {
            Settings.RequestTimeoutSeconds = Math.Clamp(timeout, 1, 3600);
        }

        if (ReadBool(arguments, "autoFormatResponse") is { } autoFormat)
        {
            Settings.AutoFormatResponse = autoFormat;
        }

        if (ReadBool(arguments, "readOnly") is { } readOnly)
        {
            Settings.McpReadOnly = readOnly;
        }

        if (ReadBool(arguments, "allowSend") is { } allowSend)
        {
            Settings.McpAllowSend = allowSend;
        }

        if (ReadBool(arguments, "allowWrite") is { } allowWrite)
        {
            Settings.McpAllowWrite = allowWrite;
        }

        ApplySettings();
        return BuildSettingsJson();
    }

    private JsonObject BuildStorageConfigJson() =>
        new()
        {
            ["mode"] = "local-sqlite",
            ["database"] = AppPaths.DatabaseFile,
            ["dataRoot"] = AppPaths.Root,
            ["plugins"] = AppPaths.StoragePluginDirectory,
            ["note"] = "PostAwa 第一版只启用本地 SQLite 存储；远程存储插件在 PostSharp 中配置。",
        };

    private JsonObject BuildSuitesJson()
    {
        var suites = new JsonArray();
        foreach (var suite in _suites)
        {
            var steps = new JsonArray();
            foreach (var step in suite.Steps)
            {
                steps.Add(
                    new JsonObject
                    {
                        ["id"] = step.Id,
                        ["requestId"] = step.RequestId,
                        ["name"] = step.RequestName,
                        ["method"] = step.Method,
                        ["url"] = step.Url,
                        ["expectedStatus"] = step.ExpectedStatus,
                    }
                );
            }

            suites.Add(
                new JsonObject
                {
                    ["id"] = suite.Id,
                    ["name"] = suite.Name,
                    ["lastSummary"] = suite.LastSummary,
                    ["steps"] = steps,
                }
            );
        }

        return new JsonObject { ["suites"] = suites };
    }

    private JsonObject CreateCollectionForMcp(JsonObject arguments)
    {
        var name = (ReadString(arguments, "name") ?? "MCP 集合").Trim();
        var parent = ReadGuid(arguments, "parentId") is { } parentId
            ? FindCollection(parentId)
            : null;
        var collection = new RequestCollection { Name = name, Parent = parent };
        if (parent is not null)
        {
            parent.Children.Add(collection);
            parent.IsExpanded = true;
        }
        else
        {
            _collections.Add(collection);
        }

        RebuildTree();
        Persist();
        return new JsonObject
        {
            ["id"] = collection.Id,
            ["name"] = collection.Name,
            ["parentId"] = parent?.Id,
        };
    }

    private JsonObject UpdateCollectionForMcp(JsonObject arguments)
    {
        var collection = FindCollection(RequireGuid(arguments, "id"));
        if (collection is null)
        {
            throw new McpToolException(-32004, "集合不存在。");
        }

        if (ReadString(arguments, "name") is { Length: > 0 } name)
        {
            collection.Name = name.Trim();
        }

        if (ReadBool(arguments, "favorite") is { } favorite)
        {
            collection.IsFavorite = favorite;
        }

        if (arguments.ContainsKey("parentId"))
        {
            var parent = ReadGuid(arguments, "parentId") is { } parentId
                ? FindCollection(parentId)
                : null;
            if (
                parent is not null
                && !ReferenceEquals(parent, collection)
                && !IsDescendantOf(parent, collection)
            )
            {
                if (collection.Parent is { } oldParent)
                {
                    oldParent.Children.Remove(collection);
                }
                else
                {
                    _collections.Remove(collection);
                }

                collection.Parent = parent;
                parent.Children.Add(collection);
                parent.IsExpanded = true;
            }
            else if (parent is null)
            {
                if (collection.Parent is { } oldParent)
                {
                    oldParent.Children.Remove(collection);
                }

                collection.Parent = null;
                if (!_collections.Contains(collection))
                {
                    _collections.Add(collection);
                }
            }
        }

        RebuildTree();
        Persist();
        return new JsonObject { ["id"] = collection.Id, ["name"] = collection.Name };
    }

    private JsonObject DeleteCollectionForMcp(JsonObject arguments)
    {
        var collection = FindCollection(RequireGuid(arguments, "id"));
        if (collection is null)
        {
            throw new McpToolException(-32004, "集合不存在。");
        }

        DeleteCollection(collection, "MCP");
        Persist();
        return new JsonObject
        {
            ["id"] = collection.Id,
            ["name"] = collection.Name,
            ["trashed"] = true,
        };
    }

    private JsonObject CreateRequestForMcp(JsonObject arguments)
    {
        var collection = ResolveTargetCollection(arguments);
        var request = new RequestItem
        {
            Name = (ReadString(arguments, "name") ?? "MCP 请求").Trim(),
            Method = (ReadString(arguments, "method") ?? "GET").ToUpperInvariant(),
            Protocol = RequestProtocol.Normalize(ReadString(arguments, "protocol")),
            Url = ReadString(arguments, "url") ?? string.Empty,
            BodyMode = NormalizeBodyMode(ReadString(arguments, "bodyMode")),
            Body = ReadString(arguments, "body") ?? string.Empty,
            MessageBody = ReadString(arguments, "messageBody") ?? string.Empty,
            MessageFormat = ReadString(arguments, "messageFormat") ?? "Text",
            TimeoutSeconds = Math.Clamp(ReadInt(arguments, "timeoutSeconds") ?? 0, 0, 3600),
            Owner = collection,
        };
        ReplaceRows(request.Headers, arguments["headers"] as JsonObject);
        ReplaceRows(request.Params, arguments["params"] as JsonObject);
        collection.Requests.Add(request);
        collection.IsExpanded = true;
        RebuildTree();
        Persist();
        return RequestNode(request);
    }

    private JsonObject UpdateRequestForMcp(JsonObject arguments)
    {
        var request = FindRequestById(RequireGuid(arguments, "id"));
        if (request is null)
        {
            throw new McpToolException(-32004, "请求不存在。");
        }

        if (ReadString(arguments, "name") is { Length: > 0 } name)
        {
            request.Name = name.Trim();
        }

        if (ReadString(arguments, "method") is { Length: > 0 } method)
        {
            request.Method = method.ToUpperInvariant();
        }

        if (ReadString(arguments, "protocol") is { Length: > 0 } protocol)
        {
            request.Protocol = RequestProtocol.Normalize(protocol);
        }

        if (ReadString(arguments, "url") is { } url)
        {
            request.Url = url;
        }

        if (ReadString(arguments, "bodyMode") is { Length: > 0 } bodyMode)
        {
            request.BodyMode = NormalizeBodyMode(bodyMode);
        }

        if (ReadString(arguments, "body") is { } body)
        {
            request.Body = body;
        }

        if (ReadString(arguments, "messageBody") is { } messageBody)
        {
            request.MessageBody = messageBody;
        }

        if (ReadString(arguments, "messageFormat") is { Length: > 0 } messageFormat)
        {
            request.MessageFormat = messageFormat;
        }

        if (ReadInt(arguments, "timeoutSeconds") is { } timeout)
        {
            request.TimeoutSeconds = Math.Clamp(timeout, 0, 3600);
        }

        if (arguments["headers"] is JsonObject headers)
        {
            ReplaceRows(request.Headers, headers);
        }

        if (arguments["params"] is JsonObject parameters)
        {
            ReplaceRows(request.Params, parameters);
        }

        RebuildTree();
        Persist();
        return RequestNode(request);
    }

    private JsonObject DeleteRequestForMcp(JsonObject arguments)
    {
        var request = FindRequestById(RequireGuid(arguments, "id"));
        if (request is null)
        {
            throw new McpToolException(-32004, "请求不存在。");
        }

        DeleteRequest(request, "MCP");
        var trashed = _trashedNodes.FirstOrDefault(node =>
            ReferenceEquals(node.Request, request)
        );
        Persist();
        return new JsonObject
        {
            ["id"] = request.Id,
            ["name"] = request.Name,
            ["trashed"] = true,
            ["trashId"] = trashed?.Id,
        };
    }

    private JsonObject DuplicateRequestForMcp(JsonObject arguments)
    {
        var request = FindRequestById(RequireGuid(arguments, "id"));
        if (request is null || request.Owner is not { } owner)
        {
            throw new McpToolException(-32004, "请求不存在或没有所属集合。");
        }

        var clone = request.Clone();
        clone.Name = request.Name + " 副本";
        clone.Owner = owner;
        owner.Requests.Insert(owner.Requests.IndexOf(request) + 1, clone);
        RebuildTree();
        Persist();
        return RequestNode(clone);
    }

    private JsonObject MoveRequestForMcp(JsonObject arguments)
    {
        var request = FindRequestById(RequireGuid(arguments, "id"));
        if (request is null || request.Owner is not { } owner)
        {
            throw new McpToolException(-32004, "请求不存在或没有所属集合。");
        }

        var target = FindCollection(RequireGuid(arguments, "collectionId"));
        if (target is null)
        {
            throw new McpToolException(-32004, "目标集合不存在。");
        }

        owner.Requests.Remove(request);
        request.Owner = target;
        target.Requests.Add(request);
        target.IsExpanded = true;
        RebuildTree();
        Persist();
        return new JsonObject
        {
            ["id"] = request.Id,
            ["collectionId"] = target.Id,
            ["collectionName"] = target.Name,
        };
    }

    private async Task<JsonObject> RunSuiteForMcpAsync(
        JsonObject arguments,
        CancellationToken cancellationToken
    )
    {
        var suite = await OnUiAsync(() =>
            {
                var id = ReadGuid(arguments, "id");
                if (id is { } suiteId)
                {
                    return _suites.FirstOrDefault(candidate => candidate.Id == suiteId);
                }

                var name = ReadString(arguments, "name");
                return name is { Length: > 0 }
                    ? _suites.FirstOrDefault(candidate => candidate.Name == name)
                    : null;
            })
            .ConfigureAwait(false);

        if (suite is null)
        {
            throw new McpToolException(-32004, "套件不存在。");
        }

        await RunSuiteAsync(suite).ConfigureAwait(false);
        return await OnUiAsync(() =>
            {
                var run = suite.Runs.FirstOrDefault();
                var steps = new JsonArray();
                if (run is not null)
                {
                    foreach (var step in run.Steps)
                    {
                        steps.Add(
                            new JsonObject
                            {
                                ["name"] = step.Name,
                                ["status"] = step.StatusCode,
                                ["passed"] = step.Passed,
                                ["skipped"] = step.Skipped,
                                ["elapsedMs"] = step.ElapsedMs,
                                ["error"] = step.Error,
                            }
                        );
                    }
                }

                return new JsonObject
                {
                    ["suiteId"] = suite.Id,
                    ["suiteName"] = suite.Name,
                    ["summary"] = run?.Summary,
                    ["passed"] = run?.Passed,
                    ["failed"] = run?.Failed,
                    ["skipped"] = run?.Skipped,
                    ["steps"] = steps,
                };
            })
            .ConfigureAwait(false);
    }

    private JsonObject BuildTrashJson()
    {
        var nodes = new JsonArray();
        foreach (var node in _trashedNodes)
        {
            nodes.Add(
                new JsonObject
                {
                    ["id"] = node.Id,
                    ["name"] = node.Name,
                    ["kind"] = node.KindLabel,
                    ["source"] = node.Source,
                    ["deletedAt"] = node.DeletedAt,
                    ["location"] = node.OriginalLocation,
                }
            );
        }

        return new JsonObject { ["trash"] = nodes, ["count"] = _trashedNodes.Count };
    }

    private JsonObject RestoreTrashForMcp(JsonObject arguments)
    {
        var node = _trashedNodes.FirstOrDefault(candidate =>
            candidate.Id == RequireGuid(arguments, "id")
        );
        if (node is null)
        {
            throw new McpToolException(-32004, "回收站记录不存在。");
        }

        RestoreTrashed(node);
        Persist();
        return new JsonObject { ["id"] = node.Id, ["name"] = node.Name, ["restored"] = true };
    }

    private JsonObject PurgeTrashForMcp(JsonObject arguments)
    {
        var node = _trashedNodes.FirstOrDefault(candidate =>
            candidate.Id == RequireGuid(arguments, "id")
        );
        if (node is null)
        {
            throw new McpToolException(-32004, "回收站记录不存在。");
        }

        PurgeTrashed(node);
        Persist();
        return new JsonObject { ["id"] = node.Id, ["name"] = node.Name, ["purged"] = true };
    }

    private RequestCollection ResolveTargetCollection(JsonObject arguments)
    {
        var target = ReadGuid(arguments, "collectionId") is { } collectionId
            ? FindCollection(collectionId)
            : SelectedCollection.Value ?? _collections.FirstOrDefault();
        if (target is not null)
        {
            return target;
        }

        target = new RequestCollection { Name = "MCP 请求" };
        _collections.Add(target);
        return target;
    }

    private static void ReplaceRows(EditableRowCollection rows, JsonObject? values)
    {
        if (values is null)
        {
            return;
        }

        rows.Clear();
        foreach (var (key, value) in values)
        {
            if (value is not null && key.Length > 0)
            {
                rows.AddRow(key, value.ToString());
            }
        }

        rows.EnsureTrailingRow();
    }

    private static string NormalizeBodyMode(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "json" => "Json",
            "text" => "Text",
            "graphql" => "GraphQL",
            null or "" or "none" => "None",
            _ => "None",
        };

    private static bool IsDescendantOf(
        RequestCollection candidate,
        RequestCollection ancestor
    )
    {
        for (var current = candidate.Parent; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static Guid RequireGuid(JsonObject arguments, string name) =>
        ReadGuid(arguments, name) ?? throw new McpToolException(-32602, $"缺少有效的 {name}。");

    private static bool? ReadBool(JsonObject arguments, string name)
    {
        var text = ReadString(arguments, name);
        return bool.TryParse(text, out var value) ? value : null;
    }

    private static Guid? ReadGuid(JsonObject arguments, string name)
    {
        var text = ReadString(arguments, name);
        return Guid.TryParse(text, out var value) ? value : null;
    }

    private static string? ReadString(JsonObject arguments, string name)
    {
        var node = arguments[name];
        return node is null ? null : node.ToString();
    }

    private static int? ReadInt(JsonObject arguments, string name)
    {
        var text = ReadString(arguments, name);
        return int.TryParse(text, out var value) ? value : null;
    }

    private RequestItem? FindRequestById(Guid? id)
    {
        if (id is not { } requestId)
        {
            return null;
        }

        return _collections
            .SelectMany(Flatten)
            .SelectMany(collection => collection.Requests)
            .FirstOrDefault(request => request.Id == requestId);
    }

    private JsonArray BuildToolList(McpClientToken? client)
    {
        var tools = new JsonArray();
        foreach (var tool in McpTools.Where(candidate => IsToolAllowed(candidate, client)))
        {
            tools.Add(
                new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["inputSchema"] = tool.Schema.DeepClone(),
                }
            );
        }

        return tools;
    }

    private static RawHttpResponse RpcResult(JsonNode? id, JsonObject result) =>
        JsonResponse(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = result,
            }
        );

    private static RawHttpResponse RpcError(JsonNode? id, int code, string message) =>
        JsonResponse(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
            }
        );

    private static RawHttpResponse JsonResponse(JsonObject payload, int status = 200) =>
        new(
            status,
            status == 200 ? "OK" : "Error",
            "application/json; charset=utf-8",
            payload.ToJsonString(McpJsonOptions),
            new Dictionary<string, string> { ["Cache-Control"] = "no-store" }
        );

    private static JsonObject ObjectSchema(params (string Name, string Type, string Description)[] properties)
    {
        var props = new JsonObject();
        foreach (var (name, type, description) in properties)
        {
            props[name] = new JsonObject { ["type"] = type, ["description"] = description };
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(),
        };
    }

    private sealed record McpTool(
        string Name,
        string Description,
        JsonObject Schema,
        bool IsWrite = false,
        bool IsSend = false,
        bool IsAdmin = false
    );

    private static readonly IReadOnlyList<McpTool> McpTools =
    [
        new(
            "list_collections",
            "列出所有集合、子集合与请求（id、名称、方法、URL）。",
            ObjectSchema()
        ),
        new(
            "get_request",
            "读取一个请求的完整定义：参数、请求头、请求体、协议、授权类型与解析后的 URL。",
            ObjectSchema(("id", "string", "请求 id"))
        ),
        new(
            "get_curl",
            "按当前环境解析变量后生成可执行的 cURL。",
            ObjectSchema(("id", "string", "请求 id"))
        ),
        new(
            "send_request",
            "发送一个请求：可传已保存请求 id，或直接传 method/url/headers/body。",
            ObjectSchema(
                ("id", "string", "已保存请求 id（可选）"),
                ("name", "string", "请求名称（可选）"),
                ("method", "string", "HTTP 方法"),
                ("url", "string", "完整 URL"),
                ("headers", "object", "请求头键值对"),
                ("params", "object", "查询参数键值对"),
                ("bodyMode", "string", "None/Json/Text/GraphQL"),
                ("body", "string", "请求体"),
                ("timeoutSeconds", "integer", "超时秒数")
            ),
            IsWrite: true,
            IsSend: true
        ),
        new(
            "verify_endpoint",
            "探测一个地址是否返回期望状态码，适合健康检查与冒烟。",
            ObjectSchema(
                ("url", "string", "完整 URL"),
                ("expectedStatus", "integer", "期望状态码，默认 200"),
                ("method", "string", "HTTP 方法，默认 GET"),
                ("timeoutSeconds", "integer", "超时秒数")
            ),
            IsWrite: true,
            IsSend: true
        ),
        new(
            "list_environments",
            "列出环境与变量；机密变量显示为 ******。",
            ObjectSchema()
        ),
        new(
            "list_history",
            "列出最近的发送历史。",
            ObjectSchema(("limit", "integer", "返回条数，默认 20"))
        ),
        new(
            "list_audit",
            "列出最近的审计记录（来源、工具、状态、耗时）。",
            ObjectSchema(("limit", "integer", "返回条数，默认 20"))
        ),
        new("get_settings", "读取主题、超时、MCP 状态与工作区路径。", ObjectSchema()),
        new(
            "update_settings",
            "修改主题、超时、自动格式化与 MCP 权限（需要管理权限）。",
            ObjectSchema(
                ("theme", "string", "跟随系统/浅色/深色"),
                ("requestTimeoutSeconds", "integer", "全局超时秒数"),
                ("autoFormatResponse", "boolean", "自动格式化响应"),
                ("readOnly", "boolean", "MCP 只读模式"),
                ("allowSend", "boolean", "允许 MCP 发送"),
                ("allowWrite", "boolean", "允许 MCP 写入")
            ),
            IsAdmin: true
        ),
        new("get_storage_config", "读取本地存储路径与模式。", ObjectSchema()),
        new("list_suites", "列出自动化套件及其步骤。", ObjectSchema()),
        new(
            "create_collection",
            "新建集合，可指定父集合。",
            ObjectSchema(
                ("name", "string", "集合名称"),
                ("parentId", "string", "父集合 id（可选）")
            ),
            IsWrite: true
        ),
        new(
            "update_collection",
            "重命名、收藏或移动集合。",
            ObjectSchema(
                ("id", "string", "集合 id"),
                ("name", "string", "新名称"),
                ("favorite", "boolean", "是否收藏"),
                ("parentId", "string", "新父集合 id；传空字符串移动到根目录")
            ),
            IsWrite: true
        ),
        new(
            "delete_collection",
            "把集合及其内容移入回收站。",
            ObjectSchema(("id", "string", "集合 id")),
            IsWrite: true
        ),
        new(
            "create_request",
            "在集合中新建请求。",
            ObjectSchema(
                ("collectionId", "string", "目标集合 id（可选，默认当前集合）"),
                ("name", "string", "请求名称"),
                ("method", "string", "HTTP 方法"),
                ("protocol", "string", "HTTP/WebSocket/Socket.IO/TCP/SOAP/gRPC"),
                ("url", "string", "请求 URL"),
                ("headers", "object", "请求头键值对"),
                ("params", "object", "查询参数键值对"),
                ("bodyMode", "string", "None/Json/Text/GraphQL"),
                ("body", "string", "请求体"),
                ("messageBody", "string", "协议消息内容"),
                ("timeoutSeconds", "integer", "超时秒数")
            ),
            IsWrite: true
        ),
        new(
            "update_request",
            "更新请求的字段；headers/params 传入时会整体替换。",
            ObjectSchema(
                ("id", "string", "请求 id"),
                ("name", "string", "新名称"),
                ("method", "string", "HTTP 方法"),
                ("protocol", "string", "协议"),
                ("url", "string", "请求 URL"),
                ("bodyMode", "string", "None/Json/Text/GraphQL"),
                ("body", "string", "请求体"),
                ("messageBody", "string", "协议消息内容"),
                ("headers", "object", "请求头键值对（整体替换）"),
                ("params", "object", "查询参数键值对（整体替换）"),
                ("timeoutSeconds", "integer", "超时秒数")
            ),
            IsWrite: true
        ),
        new(
            "delete_request",
            "把请求移入回收站。",
            ObjectSchema(("id", "string", "请求 id")),
            IsWrite: true
        ),
        new(
            "duplicate_request",
            "复制请求，副本插入原请求之后。",
            ObjectSchema(("id", "string", "请求 id")),
            IsWrite: true
        ),
        new(
            "move_request",
            "把请求移动到另一个集合。",
            ObjectSchema(
                ("id", "string", "请求 id"),
                ("collectionId", "string", "目标集合 id")
            ),
            IsWrite: true
        ),
        new(
            "run_suite",
            "按顺序运行套件并返回每个步骤的结果。",
            ObjectSchema(
                ("id", "string", "套件 id（可选）"),
                ("name", "string", "套件名称（id 未提供时使用）")
            ),
            IsWrite: true,
            IsSend: true
        ),
        new("list_trash", "列出回收站中的集合与请求。", ObjectSchema()),
        new(
            "restore_trash",
            "从回收站恢复一项内容。",
            ObjectSchema(("id", "string", "回收站记录 id")),
            IsWrite: true
        ),
        new(
            "purge_trash",
            "永久删除回收站中的一项内容。",
            ObjectSchema(("id", "string", "回收站记录 id")),
            IsWrite: true
        ),
    ];

    private sealed class McpToolException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}

/// <summary>管理层/MCP 面板展示用的工具说明。</summary>
public sealed record McpToolInfo(string Name, string Description, bool IsWrite);
