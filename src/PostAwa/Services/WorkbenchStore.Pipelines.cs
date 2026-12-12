using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwAUI.UI;
using PostSharp.Services;
using YamlDotNet.Serialization;

namespace PostAwa.Services;

/// <summary>一条已保存的流水线文件。</summary>
public sealed record PipelineFileEntry(string Name, string Path, DateTime Modified);

/// <summary>流程图上的一个节点（请求 / 循环 / 并发组）。</summary>
public sealed class PipelineNodeView
{
    public required string Id { get; init; }

    public required string Kind { get; init; }

    public required string Label { get; init; }

    public string Method { get; init; } = string.Empty;

    public string Url { get; init; } = string.Empty;

    /// <summary>深度优先遍历中第几个请求步骤；非请求节点为 -1。</summary>
    public int RequestIndex { get; init; } = -1;

    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; init; } = 200;

    public double Height { get; init; } = 60;

    public string Status { get; set; } = string.Empty;
}

/// <summary>流程图连线。</summary>
public sealed record PipelineEdgeView(string From, string To);

/// <summary>流水线中心的文件、模板、画布与节点编辑。YAML 是唯一事实来源。</summary>
public sealed partial class WorkbenchStore
{
    private readonly List<PipelineFileEntry> _pipelineFiles = [];
    private readonly List<PipelineNodeView> _pipelineNodes = [];
    private readonly List<PipelineEdgeView> _pipelineEdges = [];
    private JsonObject? _pipelineRoot;
    private string _pipelineMermaid = string.Empty;
    private bool _pipelinesLoaded;

    public IReadOnlyList<PipelineFileEntry> PipelineFiles => _pipelineFiles;

    public IReadOnlyList<PipelineNodeView> PipelineNodes => _pipelineNodes;

    public IReadOnlyList<PipelineEdgeView> PipelineEdges => _pipelineEdges;

    public string PipelineMermaid { get; private set; } = string.Empty;

    public State<string> PipelineName { get; } = new("新建流水线");

    public State<string> PipelineSearch { get; } = new(string.Empty);

    public State<bool> PipelineHasGraph { get; } = new(false);

    public State<bool> PipelineEditing { get; } = new(false);

    public State<PipelineNodeView?> PipelineNode { get; } = new((PipelineNodeView?)null);

    public State<string> PipelineNodeName { get; } = new(string.Empty);

    public State<string> PipelineNodeMethod { get; } = new("GET");

    public State<string> PipelineNodeUrl { get; } = new(string.Empty);

    public State<string> PipelineNodeExpect { get; } = new(string.Empty);

    public State<int> PipelineVersion { get; } = new(0);

    /// <summary>四个场景模板与 PostSharp 一致，默认指向内置 Mock。</summary>
    public IReadOnlyList<(string Name, string Description, string Content)> PipelineTemplates { get; } =
    [
        (
            "链式接口",
            "创建 → 取字段 → 查询 → 更新，覆盖 ${步骤别名.字段} 的核心用法。",
            """
            # 链式接口：后一步用 ${respA.id} 引用前一步响应。
            name: 链式接口
            baseUrl: http://127.0.0.1:5199
            steps:
              - id: respA
                name: 创建订单
                method: POST
                url: /api/orders
                json: { item: book, qty: 2 }
                expect:
                  status: 201
                  jsonPath:
                    id: { exists: true }
              - id: respB
                name: 查询用户
                method: GET
                url: /api/users/1
                expect: { status: 200 }
              - name: 更新订单
                method: PATCH
                url: /api/orders/${respA.id}
                json:
                  param1: ${respB.id}
                expect: { status: 200 }
            """
        ),
        (
            "并发检查",
            "登录/准备后并发请求多个只读接口，验证 max 并发度。",
            """
            name: 并发检查
            baseUrl: http://127.0.0.1:5199
            steps:
              - name: 准备
                method: POST
                url: /api/orders
                json: { item: demo }
                expect: { status: 201 }
              - parallel:
                  max: 3
                  steps:
                    - { method: GET, url: /api/health }
                    - { method: GET, url: /api/users }
                    - { method: GET, url: /api/users/1 }
            """
        ),
        (
            "数据矩阵",
            "每行数据跑一遍整条流水线，适合多账号/多租户回归。",
            """
            name: 数据矩阵
            baseUrl: http://127.0.0.1:5199
            data:
              rows:
                - { item: book, qty: 2 }
                - { item: pen, qty: 5 }
            steps:
              - method: POST
                url: /api/orders
                json:
                  item: "${item}"
                  qty: "${qty}"
                expect: { status: 201 }
            """
        ),
        (
            "CI 冒烟",
            "健康检查 + JSON 断言，适合放进 GitHub Actions。",
            """
            name: CI 冒烟
            baseUrl: http://127.0.0.1:5199
            steps:
              - method: GET
                url: /api/health
                expect:
                  status: 200
              - method: GET
                url: /api/users/1
                expect:
                  status: 200
                  jsonPath:
                    id: { equals: 1 }
            """
        ),
    ];

    public void EnsurePipelinesLoaded()
    {
        if (_pipelinesLoaded)
        {
            return;
        }

        _pipelinesLoaded = true;
        Directory.CreateDirectory(AppPaths.PipelineDirectory);
        RefreshPipelineFiles();
        if (_pipelineFiles.Count > 0)
        {
            OpenPipeline(_pipelineFiles[0]);
        }
        else
        {
            NewPipeline();
        }
    }

    public void RefreshPipelineFiles()
    {
        _pipelineFiles.Clear();
        try
        {
            foreach (
                var path in Directory
                    .EnumerateFiles(AppPaths.PipelineDirectory, "*.yaml")
                    .Concat(Directory.EnumerateFiles(AppPaths.PipelineDirectory, "*.yml"))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
            )
            {
                _pipelineFiles.Add(
                    new PipelineFileEntry(
                        Path.GetFileNameWithoutExtension(path),
                        path,
                        File.GetLastWriteTime(path)
                    )
                );
            }
        }
        catch (Exception exception)
        {
            PipelineMessage.Value = $"读取流水线目录失败：{exception.Message}";
            Log.Warning(exception, "读取流水线目录失败");
        }

        PipelineVersion.Value++;
    }

    public void NewPipeline()
    {
        PipelineName.Value = $"流水线-{DateTime.Now:MMdd-HHmm}";
        PipelineDraft.Value = PipelineTemplates[0].Content;
        PipelineNode.Value = null;
        PipelineHasGraph.Value = false;
        PipelineEditing.Value = false;
        PipelineMermaid = string.Empty;
        _pipelineNodes.Clear();
        _pipelineEdges.Clear();
        PipelineMessage.Value = "已新建草稿，保存后写入 pipelines 目录。";
        PipelineVersion.Value++;
    }

    public void OpenPipeline(PipelineFileEntry file)
    {
        try
        {
            PipelineName.Value = file.Name;
            PipelineDraft.Value = File.ReadAllText(file.Path);
            PipelineNode.Value = null;
            PipelineHasGraph.Value = false;
            PipelineEditing.Value = false;
            PipelineMermaid = string.Empty;
            _pipelineNodes.Clear();
            _pipelineEdges.Clear();
            PipelineMessage.Value = $"已打开 {file.Name}";
            PipelineVersion.Value++;
        }
        catch (Exception exception)
        {
            PipelineMessage.Value = $"读取失败：{exception.Message}";
            Log.Warning(exception, "读取流水线失败 {File}", file.Path);
        }
    }

    public void ApplyPipelineTemplate(string name)
    {
        var template = PipelineTemplates.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.Ordinal)
        );
        if (template.Name is null)
        {
            return;
        }

        PipelineName.Value = template.Name;
        PipelineDraft.Value = template.Content;
        PipelineNode.Value = null;
        PipelineHasGraph.Value = false;
        PipelineEditing.Value = false;
        PipelineMermaid = string.Empty;
        _pipelineNodes.Clear();
        _pipelineEdges.Clear();
        PipelineMessage.Value = $"已载入场景模板：{template.Name}，保存后写入文件。";
        PipelineVersion.Value++;
    }

    public void SavePipeline()
    {
        try
        {
            var name = SanitizePipelineName(PipelineName.Value);
            if (name.Length == 0)
            {
                PipelineMessage.Value = "请先填写流水线名称。";
                return;
            }

            Directory.CreateDirectory(AppPaths.PipelineDirectory);
            var path = Path.Combine(AppPaths.PipelineDirectory, $"{name}.yaml");
            File.WriteAllText(path, PipelineDraft.Value, new UTF8Encoding(false));
            PipelineName.Value = name;
            RefreshPipelineFiles();
            PipelineMessage.Value = $"已保存：{path}";
        }
        catch (Exception exception)
        {
            PipelineMessage.Value = $"保存失败：{exception.Message}";
            Log.Warning(exception, "保存流水线失败");
        }
    }

    public void DeletePipeline(PipelineFileEntry file)
    {
        try
        {
            File.Delete(file.Path);
            RefreshPipelineFiles();
            PipelineMessage.Value = $"已删除 {file.Name}。";
            if (_pipelineFiles.Count > 0)
            {
                OpenPipeline(_pipelineFiles[0]);
            }
            else
            {
                NewPipeline();
            }
        }
        catch (Exception exception)
        {
            PipelineMessage.Value = $"删除失败：{exception.Message}";
        }
    }

    public void ValidatePipeline()
    {
        var parsed = PipelineParser.Parse(PipelineDraft.Value, "postawa-pipeline.yaml");
        if (!parsed.HasErrors)
        {
            var warnings = parsed.Issues.Count;
            PipelineMessage.Value =
                $"{parsed.Pipeline.Name}：通过" + (warnings > 0 ? $"，{warnings} 条提醒" : string.Empty);
            return;
        }

        var builder = new StringBuilder("预检未通过：");
        foreach (var issue in parsed.Issues.Where(issue => issue.IsError).Take(8))
        {
            builder.Append('\n').Append(issue.Path).Append(' ').Append(issue.Message);
        }

        PipelineMessage.Value = builder.ToString();
    }

    public void BuildPipelineGraph()
    {
        var parsed = PipelineParser.Parse(PipelineDraft.Value, "postawa-pipeline.yaml");
        if (parsed.HasErrors)
        {
            PipelineHasGraph.Value = false;
            PipelineMessage.Value =
                "无法生成流程图，先修正流水线错误。"
                + string.Join(
                    "；",
                    parsed.Issues.Where(issue => issue.IsError).Take(5).Select(issue => issue.Message)
                );
            PipelineVersion.Value++;
            return;
        }

        _pipelineRoot = TryParsePipelineRoot(PipelineDraft.Value);
        var graph = PipelineVisualization.Build(parsed.Pipeline, parsed.Issues);
        _pipelineMermaid = graph.Mermaid;

        _pipelineNodes.Clear();
        for (var index = 0; index < graph.Nodes.Count; index++)
        {
            var node = graph.Nodes[index];
            var position = LoadPipelineNodePosition(PipelineName.Value, node.Id);
            var requestIndex = node.Kind == "request" ? CountRequestNodes(graph, index) : -1;
            _pipelineNodes.Add(
                new PipelineNodeView
                {
                    Id = node.Id,
                    Kind = node.Kind,
                    Label = node.Label.Replace("<br/>", " · "),
                    Method = node.Method ?? string.Empty,
                    Url = node.Url ?? string.Empty,
                    RequestIndex = requestIndex,
                    X = position?.X ?? 40 + DepthOf(graph, node.Id) * 250,
                    Y = position?.Y ?? 40 + RowOf(graph, node.Id) * 92,
                    Status = string.Empty,
                }
            );
        }

        _pipelineEdges.Clear();
        foreach (var edge in graph.Edges)
        {
            _pipelineEdges.Add(new PipelineEdgeView(edge.From, edge.To));
        }

        PipelineHasGraph.Value = true;
        PipelineMessage.Value =
            $"已生成流程图：{graph.Nodes.Count} 个节点，{graph.Edges.Count} 条依赖。";
        PipelineVersion.Value++;
    }

    public void SelectPipelineNode(PipelineNodeView? node)
    {
        PipelineNode.Value = node;
        if (node is null || node.RequestIndex < 0)
        {
            return;
        }

        var step = FindRequestStep(node.RequestIndex);
        if (step is null)
        {
            return;
        }

        PipelineNodeName.Value = step["name"]?.GetValue<string>() ?? string.Empty;
        PipelineNodeMethod.Value = step["method"]?.GetValue<string>() ?? "GET";
        PipelineNodeUrl.Value = step["url"]?.GetValue<string>() ?? string.Empty;
        PipelineNodeExpect.Value = ReadExpectStatus(step);
    }

    public void UpdatePipelineNode()
    {
        if (PipelineNode.Value is not { RequestIndex: >= 0 } node)
        {
            return;
        }

        var step = FindRequestStep(node.RequestIndex);
        if (step is null)
        {
            return;
        }

        var name = PipelineNodeName.Value.Trim();
        if (name.Length == 0)
        {
            step.Remove("name");
        }
        else
        {
            step["name"] = name;
        }

        var method = PipelineNodeMethod.Value.Trim().ToUpperInvariant();
        if (method.Length > 0)
        {
            step["method"] = method;
        }

        var url = PipelineNodeUrl.Value.Trim();
        if (url.Length > 0)
        {
            step["url"] = url;
        }

        var expect = PipelineNodeExpect.Value.Trim();
        if (expect.Length == 0)
        {
            if (step["expect"] is JsonObject existing)
            {
                existing.Remove("status");
            }
        }
        else
        {
            var expectObject = step["expect"] as JsonObject;
            if (expectObject is null)
            {
                expectObject = new JsonObject();
                step["expect"] = expectObject;
            }

            if (int.TryParse(expect, out var status))
            {
                expectObject["status"] = status;
            }
            else
            {
                expectObject["status"] = expect;
            }
        }

        WritePipelineDraftFromRoot();
        BuildPipelineGraph();
        var updated = PipelineNodes.FirstOrDefault(item =>
            item.RequestIndex == node.RequestIndex
        );
        SelectPipelineNode(updated);
        PipelineMessage.Value = "节点已更新，记得保存。";
    }

    public void AddPipelineStep()
    {
        if (TryParsePipelineRoot(PipelineDraft.Value) is not { } root)
        {
            PipelineMessage.Value = "无法解析当前流水线，先修正 YAML。";
            return;
        }

        if (root["steps"] is not JsonArray steps)
        {
            steps = new JsonArray();
            root["steps"] = steps;
        }

        steps.Add(
            new JsonObject
            {
                ["name"] = "新步骤",
                ["method"] = "GET",
                ["url"] = "/api/health",
                ["expect"] = new JsonObject { ["status"] = 200 },
            }
        );
        _pipelineRoot = root;
        WritePipelineDraftFromRoot();
        BuildPipelineGraph();
        PipelineMessage.Value = "已添加步骤，记得保存。";
    }

    public void DeletePipelineNode(PipelineNodeView node)
    {
        if (node.RequestIndex < 0)
        {
            PipelineMessage.Value = "只能删除请求步骤，循环/并发组请直接编辑 YAML。";
            return;
        }

        var locate = FindRequestStepLocation(node.RequestIndex);
        if (locate is null)
        {
            return;
        }

        locate.Value.Parent.RemoveAt(locate.Value.Index);
        _pipelineRoot ??= TryParsePipelineRoot(PipelineDraft.Value);
        WritePipelineDraftFromRoot();
        BuildPipelineGraph();
        PipelineNode.Value = null;
        PipelineMessage.Value = "已删除步骤，记得保存。";
    }

    public void MovePipelineNode(PipelineNodeView node, double x, double y)
    {
        node.X = Math.Max(0, x);
        node.Y = Math.Max(0, y);
        PipelineVersion.Value++;
    }

    public void SavePipelineLayout()
    {
        try
        {
            var positions = new JsonObject();
            foreach (var node in PipelineNodes)
            {
                positions[node.Id] = new JsonObject
                {
                    ["x"] = Math.Round(node.X, 1),
                    ["y"] = Math.Round(node.Y, 1),
                };
            }

            JsonObject all;
            if (File.Exists(AppPaths.PipelineLayoutFile))
            {
                all =
                    JsonNode.Parse(File.ReadAllText(AppPaths.PipelineLayoutFile)) as JsonObject
                    ?? new JsonObject();
            }
            else
            {
                all = new JsonObject();
            }

            all[PipelineName.Value] = positions;
            Directory.CreateDirectory(AppPaths.PipelineDirectory);
            File.WriteAllText(
                AppPaths.PipelineLayoutFile,
                all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false)
            );
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "保存流水线布局失败");
        }
    }

    public void UpdatePipelineStatus(PipelineRunResult result)
    {
        var index = 0;
        foreach (var pipelineCase in result.Cases)
        {
            foreach (var step in pipelineCase.Steps)
            {
                var node = PipelineNodes.FirstOrDefault(item => item.RequestIndex == index);
                if (node is not null)
                {
                    node.Status = step.Passed ? "ok" : "bad";
                }

                index++;
            }
        }

        PipelineVersion.Value++;
    }

    private void WritePipelineDraftFromRoot()
    {
        if (_pipelineRoot is null)
        {
            return;
        }

        PipelineDraft.Value = PipelineYamlWriter.Write(_pipelineRoot);
    }

    private static JsonObject? TryParsePipelineRoot(string yaml)
    {
        try
        {
            var deserializer = new DeserializerBuilder().Build();
            var value = deserializer.Deserialize<object?>(yaml);
            var json = new SerializerBuilder().JsonCompatible().Build().Serialize(value);
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "解析流水线 YAML 失败");
            return null;
        }
    }

    private JsonObject? FindRequestStep(int requestIndex)
    {
        _pipelineRoot ??= TryParsePipelineRoot(PipelineDraft.Value);
        if (_pipelineRoot?["steps"] is not JsonArray steps)
        {
            return null;
        }

        var remaining = requestIndex;
        return WalkRequestSteps(steps, ref remaining);
    }

    private JsonObject? FindRequestStepLocationCore(
        JsonArray steps,
        int target,
        ref int remaining,
        out JsonArray? parent,
        out int index
    )
    {
        for (var position = 0; position < steps.Count; position++)
        {
            if (steps[position] is not JsonObject step)
            {
                continue;
            }

            if (step["parallel"] is JsonObject parallel && parallel["steps"] is JsonArray parallelSteps)
            {
                var found = FindRequestStepLocationCore(
                    parallelSteps,
                    target,
                    ref remaining,
                    out parent,
                    out index
                );
                if (found is not null)
                {
                    return found;
                }

                continue;
            }

            if (step["loop"] is JsonObject loop && loop["steps"] is JsonArray loopSteps)
            {
                var found = FindRequestStepLocationCore(
                    loopSteps,
                    target,
                    ref remaining,
                    out parent,
                    out index
                );
                if (found is not null)
                {
                    return found;
                }

                continue;
            }

            if (remaining == target)
            {
                parent = steps;
                index = position;
                return step;
            }

            remaining++;
        }

        parent = null;
        index = -1;
        return null;
    }

    private (JsonArray Parent, int Index)? FindRequestStepLocation(int requestIndex)
    {
        _pipelineRoot ??= TryParsePipelineRoot(PipelineDraft.Value);
        if (_pipelineRoot?["steps"] is not JsonArray steps)
        {
            return null;
        }

        var remaining = requestIndex;
        var step = FindRequestStepLocationCore(
            steps,
            requestIndex,
            ref remaining,
            out var parent,
            out var index
        );
        return step is null || parent is null ? null : (parent, index);
    }

    private static JsonObject? WalkRequestSteps(JsonArray steps, ref int remaining)
    {
        foreach (var node in steps)
        {
            if (node is not JsonObject step)
            {
                continue;
            }

            if (step["parallel"] is JsonObject parallel && parallel["steps"] is JsonArray parallelSteps)
            {
                if (WalkRequestSteps(parallelSteps, ref remaining) is { } found)
                {
                    return found;
                }

                continue;
            }

            if (step["loop"] is JsonObject loop && loop["steps"] is JsonArray loopSteps)
            {
                if (WalkRequestSteps(loopSteps, ref remaining) is { } found)
                {
                    return found;
                }

                continue;
            }

            if (remaining == 0)
            {
                return step;
            }

            remaining--;
        }

        return null;
    }

    private static string ReadExpectStatus(JsonObject step)
    {
        if (step["expect"] is not JsonObject expect || expect["status"] is not { } status)
        {
            return string.Empty;
        }

        return status.GetValueKind() switch
        {
            JsonValueKind.Number => status.ToJsonString(),
            JsonValueKind.String => status.GetValue<string>(),
            _ => string.Empty,
        };
    }

    private static int CountRequestNodes(PipelineGraph graph, int index)
    {
        var count = 0;
        for (var position = 0; position < index; position++)
        {
            if (graph.Nodes[position].Kind == "request")
            {
                count++;
            }
        }

        return count;
    }

    private static int DepthOf(PipelineGraph graph, string id)
    {
        var depth = 0;
        var current = id;
        for (var guard = 0; guard < graph.Nodes.Count; guard++)
        {
            var incoming = graph.Edges.FirstOrDefault(edge => edge.To == current);
            if (incoming is null)
            {
                break;
            }

            depth++;
            current = incoming.From;
        }

        return depth;
    }

    private int RowOf(PipelineGraph graph, string id)
    {
        var depth = DepthOf(graph, id);
        var row = 0;
        foreach (var node in graph.Nodes)
        {
            if (node.Id == id)
            {
                return row;
            }

            if (DepthOf(graph, node.Id) == depth)
            {
                row++;
            }
        }

        return row;
    }

    private void LayoutPipelineGraph(PipelineGraph graph)
    {
        _ = graph;
    }

    private (double X, double Y)? LoadPipelineNodePosition(string pipeline, string id)
    {
        try
        {
            if (!File.Exists(AppPaths.PipelineLayoutFile))
            {
                return null;
            }

            var all = JsonNode.Parse(File.ReadAllText(AppPaths.PipelineLayoutFile)) as JsonObject;
            if (
                all?[pipeline] is JsonObject positions
                && positions[id] is JsonObject point
                && point["x"]?.GetValue<double>() is { } x
                && point["y"]?.GetValue<double>() is { } y
            )
            {
                return (x, y);
            }
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "读取流水线布局失败");
        }

        return null;
    }

    private static string SanitizePipelineName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var character in name.Trim())
        {
            builder.Append(invalid.Contains(character) ? '-' : character);
        }

        return builder.ToString().Trim('-', ' ');
    }
}
