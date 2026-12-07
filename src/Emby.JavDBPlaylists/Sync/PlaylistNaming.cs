using System;
using System.IO;
using System.Linq;

namespace Emby.JavDBPlaylists.Sync;

/// <summary>
/// 播放列表命名规则（纯函数，方便单测）。
///
/// 多用户模式下最重要的一条：名字必须能唯一归属到某个用户，
/// 否则两个用户收藏了同一个 JavDB 清单时，后跑的会把前一个的播放列表当成自己的。
/// 所以模板里没写 {user} 时自动追加「 · 用户名」。
/// </summary>
public static class PlaylistNaming
{
    public const string DefaultTemplate = "{name} [JavDB:{id}]";

    public static string Build(
        string? template,
        string listName,
        string listId,
        int movieCount,
        string? ownerUserName)
    {
        var effective = string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template;

        var name = effective
            .Replace("{name}", listName ?? string.Empty, StringComparison.Ordinal)
            .Replace("{id}", listId ?? string.Empty, StringComparison.Ordinal)
            .Replace("{count}", movieCount.ToString(), StringComparison.Ordinal)
            .Replace("{user}", (ownerUserName ?? string.Empty).Trim(), StringComparison.Ordinal);

        if (!string.IsNullOrWhiteSpace(ownerUserName) &&
            !effective.Contains("{user}", StringComparison.Ordinal))
        {
            name = AppendUserSuffix(name, ownerUserName);
        }

        return Sanitize(name, $"JavDB_{listId}");
    }

    /// <summary>给名称追加「 · 用户名」；已经带过就不再重复。</summary>
    public static string AppendUserSuffix(string? rawName, string? ownerUserName)
    {
        var name = (rawName ?? string.Empty).Trim();
        var user = (ownerUserName ?? string.Empty).Trim();

        if (user.Length == 0)
        {
            return name;
        }

        if (name.Contains("{user}", StringComparison.Ordinal))
        {
            return name.Replace("{user}", user, StringComparison.Ordinal);
        }

        if (name.EndsWith("· " + user, StringComparison.Ordinal) ||
            name.EndsWith($"· {user}", StringComparison.Ordinal))
        {
            return name;
        }

        return name.Length == 0 ? user : $"{name} · {user}";
    }

    /// <summary>去掉文件名非法字符并限制长度；Emby 的播放列表名最终会落到文件系统。</summary>
    public static string Sanitize(string? rawName, string fallback)
    {
        var name = (rawName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            name = fallback;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = new string(name.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray()).Trim();
        if (sanitized.Length == 0)
        {
            sanitized = fallback;
        }

        return sanitized.Length <= 180 ? sanitized : sanitized[..180];
    }
}
