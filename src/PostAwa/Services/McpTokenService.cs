using System.Security.Cryptography;
using System.Text;

namespace PostSharp.Services;

/// <summary>MCP 访问令牌的生成、哈希与本机加密；随设置模型一起保留。</summary>
public static class McpTokenService
{
    private const string Purpose = "MCP token";

    public static string Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static bool FixedEquals(string expected, string provided)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(provided);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    public static string Protect(string token) => LocalSecretProtector.Protect(token, Purpose);

    public static string Unprotect(string cipher) => LocalSecretProtector.Unprotect(cipher, Purpose);
}
