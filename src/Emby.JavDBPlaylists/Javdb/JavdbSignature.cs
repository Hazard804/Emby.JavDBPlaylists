using System.Security.Cryptography;
using System.Text;

namespace Emby.JavDBPlaylists.Javdb;

/// <summary>
/// JavDB App API 的请求签名。
///
/// 形如 <c>1712345678.lpw6vgqzsp.&lt;md5(时间戳 + 密钥)&gt;</c>。
/// 密钥来自 App 客户端，属于公开常量；改动会让所有请求被源站拒绝。
/// </summary>
internal static class JavdbSignature
{
    private const string SignSecret =
        "71cf27bb3c0bcdf207b64abecddc970098c7421ee7203b9cdae54478478a199e"
        + "7d5a6e1a57691123c1a931c057842fb73ba3b3c83bcd69c17ccf174081e3d8aa";

    private const string SignSalt = "lpw6vgqzsp";

    /// <summary>生成一次性的 jdSignature 头。</summary>
    public static string Create(DateTimeOffset? now = null)
    {
        var timestamp = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var digest = Convert.ToHexString(
                MD5.HashData(Encoding.UTF8.GetBytes($"{timestamp}{SignSecret}")))
            .ToLowerInvariant();

        return $"{timestamp}.{SignSalt}.{digest}";
    }

    /// <summary>
    /// 按用户名派生稳定的设备标识：同一个账号重复登录仍是同一台设备，
    /// 不同账号之间不共享设备指纹（多账号会被源站关联成同一人）。
    /// </summary>
    public static string DeriveDeviceUuid(string? username)
    {
        var normalized = (username ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return "04b9534d-5118-53de-9f87-2ddded77111e";
        }

        var digest = Convert.ToHexString(
                MD5.HashData(Encoding.UTF8.GetBytes($"emby-javdb-playlists:{normalized}")))
            .ToLowerInvariant();

        return $"{digest[..8]}-{digest[8..12]}-{digest[12..16]}-{digest[16..20]}-{digest[20..32]}";
    }
}
