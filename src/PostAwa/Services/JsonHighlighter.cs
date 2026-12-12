using System.Text;

namespace PostAwa.Services;

/// <summary>一行 JSON 的高亮结果；界面按行渲染，行号独立列。</summary>
public sealed record JsonLine(int Number, IReadOnlyList<JsonToken> Tokens);

/// <summary>一个带语义颜色的 JSON 片段；空白用不换行空格保留缩进。</summary>
public sealed record JsonToken(string Text, string Class)
{
    public int Index { get; init; }
}

/// <summary>
/// 轻量 JSON 词法高亮。只做主视图预览（默认最多 1500 行），超出的部分保持纯文本，
/// 避免超大响应把上千个文本节点塞进元素树。
/// </summary>
public static class JsonHighlighter
{
    public const int MaxLines = 1500;
    public const int MaxCharacters = 200 * 1024;

    public static IReadOnlyList<JsonLine> Build(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var lines = new List<JsonLine>();
        var tokens = new List<JsonToken>();
        var number = 1;
        var index = 0;
        var limit = Math.Min(text.Length, MaxCharacters);

        while (index < limit && lines.Count < MaxLines)
        {
            var current = text[index];
            if (current == '\r')
            {
                index++;
                continue;
            }

            if (current == '\n')
            {
                lines.Add(new JsonLine(number, tokens));
                tokens = [];
                number++;
                index++;
                continue;
            }

            if (char.IsWhiteSpace(current))
            {
                var start = index;
                while (index < limit && text[index] is ' ' or '\t')
                {
                    index++;
                }

                tokens.Add(new JsonToken(Escape(text[start..index]), "tok-ws"));
                continue;
            }

            if (current == '"')
            {
                var start = index;
                index++;
                while (index < limit)
                {
                    if (text[index] == '\\')
                    {
                        index += 2;
                        continue;
                    }

                    if (text[index] == '"')
                    {
                        index++;
                        break;
                    }

                    index++;
                }

                var lookahead = index;
                while (lookahead < limit && char.IsWhiteSpace(text[lookahead]))
                {
                    lookahead++;
                }

                var isKey = lookahead < limit && text[lookahead] == ':';
                tokens.Add(
                    new JsonToken(Escape(text[start..Math.Min(index, limit)]), isKey ? "tok-key" : "tok-str")
                );
                continue;
            }

            if (current == '-' || char.IsDigit(current))
            {
                var start = index;
                index++;
                while (
                    index < limit
                    && (char.IsDigit(text[index]) || text[index] is '.' or 'e' or 'E' or '+' or '-')
                )
                {
                    index++;
                }

                tokens.Add(new JsonToken(text[start..index], "tok-num"));
                continue;
            }

            if (char.IsLetter(current))
            {
                var start = index;
                while (index < limit && char.IsLetter(text[index]))
                {
                    index++;
                }

                var word = text[start..index];
                tokens.Add(
                    new JsonToken(
                        word,
                        word is "true" or "false" or "null" ? "tok-lit" : "tok-plain"
                    )
                );
                continue;
            }

            tokens.Add(new JsonToken(current.ToString(), "tok-punc"));
            index++;
        }

        if (tokens.Count > 0 && lines.Count < MaxLines)
        {
            lines.Add(new JsonLine(number, tokens));
        }

        return lines
            .Select(line => new JsonLine(line.Number, MergeTokens(line.Tokens)))
            .ToList();
    }

    private static IReadOnlyList<JsonToken> MergeTokens(IReadOnlyList<JsonToken> tokens)
    {
        var merged = new List<JsonToken>(tokens.Count);
        var prefix = string.Empty;
        foreach (var token in tokens)
        {
            if (token.Class == "tok-ws")
            {
                if (merged.Count == 0)
                {
                    prefix += token.Text;
                }
                else
                {
                    var previous = merged[^1];
                    merged[^1] = previous with { Text = previous.Text + token.Text };
                }

                continue;
            }

            merged.Add(
                prefix.Length == 0
                    ? token
                    : token with
                    {
                        Text = prefix + token.Text,
                    }
            );
            prefix = string.Empty;
        }

        if (prefix.Length > 0 && merged.Count > 0)
        {
            var last = merged[^1];
            merged[^1] = last with { Text = last.Text + prefix };
        }

        return merged
            .Select((token, index) => token with { Index = index })
            .ToList();
    }

    public static bool IsTruncated(string text) =>
        text.Length > MaxCharacters || CountLines(text) > MaxLines;

    private static int CountLines(string text)
    {
        var count = 1;
        foreach (var character in text)
        {
            if (character == '\n')
            {
                count++;
            }
        }

        return count;
    }

    private static string Escape(string text) =>
        text.Replace(" ", "\u00A0", StringComparison.Ordinal)
            .Replace("\t", "\u00A0\u00A0\u00A0\u00A0", StringComparison.Ordinal);
}
