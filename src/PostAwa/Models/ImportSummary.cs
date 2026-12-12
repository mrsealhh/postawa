namespace PostSharp.Models;

/// <summary>一次导入的结果摘要；与 PostSharp 的字段保持一致。</summary>
public sealed record ImportSummary(
    string Format,
    int Requests,
    int Folders,
    int Environments,
    IReadOnlyList<string> Warnings
);
