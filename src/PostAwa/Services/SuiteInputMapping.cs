using System.Text.Json;
using System.Text.Json.Nodes;
using PostSharp.Models;

namespace PostAwa.Services;

/// <summary>
/// 入参映射：把上游步骤响应中的 JSON 值写入下游请求的 Body / Header / Query / Path。
/// 与 PostSharp 的 MainWindowViewModel 保持同一套语义与错误文案。
/// </summary>
public static class SuiteInputMapping
{
    public static string? Apply(
        RequestItem request,
        TestStep step,
        IReadOnlyDictionary<Guid, HttpResult> stepResults
    )
    {
        foreach (var mapping in step.InputMappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.TargetPath))
            {
                return "入参映射的目标字段为空";
            }

            if (
                !stepResults.TryGetValue(mapping.SourceStepId, out var source)
                || !source.HasResponse
            )
            {
                return "入参映射的来源步骤不存在或尚未执行";
            }

            try
            {
                var sourceValue = SelectJsonPath(source.Body, mapping.SourcePath);
                if (sourceValue is null)
                {
                    return $"来源字段不存在：{mapping.SourcePath}";
                }

                var text = JsonNodeToText(sourceValue);
                var template = string.IsNullOrWhiteSpace(mapping.Template)
                    ? "{value}"
                    : mapping.Template;
                var rendered = template.Replace("{value}", text, StringComparison.Ordinal);

                var error = ApplyMappingTarget(request, mapping, sourceValue, rendered);
                if (error is not null)
                {
                    return error;
                }
            }
            catch (JsonException exception)
            {
                Log.Warning(
                    exception,
                    "入参映射来源不是有效 JSON {SourcePath}",
                    mapping.SourcePath
                );
                return $"来源响应不是有效 JSON：{mapping.SourcePath}";
            }
            catch (Exception exception)
            {
                Log.Error(exception, "入参映射失败 {SourcePath}", mapping.SourcePath);
                return $"入参映射失败：{exception.Message}";
            }
        }

        return null;
    }

    private static string? ApplyMappingTarget(
        RequestItem request,
        InputMapping mapping,
        JsonNode sourceValue,
        string rendered
    )
    {
        switch (mapping.TargetKind.Trim().ToLowerInvariant())
        {
            case "header":
                SetInputRow(request.Headers, mapping.TargetPath.Trim(), rendered);
                return null;

            case "query":
                SetInputRow(request.Params, mapping.TargetPath.Trim(), rendered);
                return null;

            case "path":
            {
                var name = mapping.TargetPath.Trim().Trim('{', '}');
                if (name.StartsWith(':'))
                {
                    name = name[1..];
                }

                var encoded = Uri.EscapeDataString(rendered);
                var before = request.Url;
                request.Url = request
                    .Url.Replace($"{{{name}}}", encoded, StringComparison.Ordinal)
                    .Replace($":{name}", encoded, StringComparison.Ordinal);

                return string.Equals(before, request.Url, StringComparison.Ordinal)
                    ? $"URL 中未找到占位符：{mapping.TargetPath}"
                    : null;
            }

            case "body":
            {
                var template = string.IsNullOrWhiteSpace(mapping.Template)
                    ? "{value}"
                    : mapping.Template;
                JsonNode valueNode;
                if (string.Equals(template, "{value}", StringComparison.Ordinal))
                {
                    valueNode = sourceValue.DeepClone();
                }
                else
                {
                    try
                    {
                        valueNode = JsonNode.Parse(rendered) ?? JsonValue.Create(rendered)!;
                    }
                    catch (JsonException exception)
                    {
                        Log.Debug(
                            exception,
                            "映射模板不是 JSON，按字符串写入 {TargetPath}",
                            mapping.TargetPath
                        );
                        valueNode = JsonValue.Create(rendered)!;
                    }
                }

                var body = string.IsNullOrWhiteSpace(request.Body)
                    ? new JsonObject()
                    : JsonNode.Parse(request.Body);
                if (body is null)
                {
                    return "请求体不是有效 JSON";
                }

                var path = mapping.TargetPath.Trim();
                if (path is "" or "$")
                {
                    request.Body = valueNode.ToJsonString(DataJson.NodeOptions);
                }
                else
                {
                    if (body is not JsonObject && body is not JsonArray)
                    {
                        return "目标请求体不是 JSON 对象/数组";
                    }

                    var error = SetJsonPath(body, path, valueNode);
                    if (error is not null)
                    {
                        return error;
                    }

                    request.Body = body.ToJsonString(DataJson.NodeOptions);
                }

                if (string.Equals(request.BodyMode, "None", StringComparison.OrdinalIgnoreCase))
                {
                    request.BodyMode = "Json";
                }

                return null;
            }

            default:
                return $"不支持的映射目标类型：{mapping.TargetKind}";
        }
    }

    private static void SetInputRow(EditableRowCollection rows, string key, string value)
    {
        var row = rows.FirstOrDefault(candidate =>
            candidate.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
        );
        if (row is not null)
        {
            row.Value = value;
            return;
        }

        rows.AddRow(key, value);
    }

    private static JsonNode? SelectJsonPath(string body, string path)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var root = JsonNode.Parse(body);
        if (root is null)
        {
            return null;
        }

        var segments = ParseJsonPath(path);
        if (segments.Count == 0)
        {
            return root.DeepClone();
        }

        JsonNode? current = root;
        foreach (var segment in segments)
        {
            if (segment.Property is { } property)
            {
                if (
                    current is not JsonObject obj
                    || !obj.TryGetPropertyValue(property, out var child)
                )
                {
                    return null;
                }

                current = child;
            }
            else if (segment.Index is { } index)
            {
                if (current is not JsonArray array || index < 0 || index >= array.Count)
                {
                    return null;
                }

                current = array[index];
            }

            if (current is null)
            {
                return null;
            }
        }

        return current?.DeepClone();
    }

    private static string? SetJsonPath(JsonNode root, string path, JsonNode value)
    {
        var segments = ParseJsonPath(path);
        if (segments.Count == 0)
        {
            return "目标路径为空";
        }

        JsonNode? current = root;
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            var last = index == segments.Count - 1;

            if (segment.Property is { } property)
            {
                if (current is not JsonObject obj)
                {
                    return $"目标路径不是对象：{property}";
                }

                if (last)
                {
                    obj[property] = value;
                }
                else
                {
                    if (obj[property] is not { } child)
                    {
                        child = segments[index + 1].Property is not null
                            ? new JsonObject()
                            : new JsonArray();
                        obj[property] = child;
                    }

                    current = obj[property];
                }
            }
            else if (segment.Index is { } arrayIndex)
            {
                if (current is not JsonArray array || arrayIndex < 0 || arrayIndex >= array.Count)
                {
                    return $"目标数组索引不可用：{arrayIndex}";
                }

                if (last)
                {
                    array[arrayIndex] = value;
                }
                else
                {
                    current = array[arrayIndex];
                }
            }
        }

        return null;
    }

    private static List<(string? Property, int? Index)> ParseJsonPath(string path)
    {
        var result = new List<(string? Property, int? Index)>();
        var text = path.Trim();
        if (text.StartsWith('$'))
        {
            text = text[1..];
        }

        text = text.TrimStart('.');
        var token = new System.Text.StringBuilder();

        void Flush()
        {
            if (token.Length == 0)
            {
                return;
            }

            result.Add((token.ToString(), null));
            token.Clear();
        }

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '.')
            {
                Flush();
                continue;
            }

            if (character == '[')
            {
                Flush();
                var end = text.IndexOf(']', index);
                if (end < 0 || !int.TryParse(text[(index + 1)..end], out var arrayIndex))
                {
                    throw new JsonException($"无效的数组索引：{text}");
                }

                result.Add((null, arrayIndex));
                index = end;
                continue;
            }

            token.Append(character);
        }

        Flush();
        return result;
    }

    private static string JsonNodeToText(JsonNode node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text ?? string.Empty;
        }

        return node.ToJsonString(DataJson.NodeOptions);
    }

}
