namespace PostSharp.Models;

/// <summary>
/// AwAUI 版本不再依赖 Arc 的 BadgeTone。这里保留同一组语义色阶，
/// 让从 PostSharp 复用的模型与业务代码无需改动即可编译。
/// </summary>
public enum BadgeTone
{
    Neutral,
    Info,
    Success,
    Warning,
    Danger,
}
