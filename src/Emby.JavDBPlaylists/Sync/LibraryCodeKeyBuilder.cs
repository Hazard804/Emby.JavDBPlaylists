namespace Emby.JavDBPlaylists.Sync;

/// <summary>一个 Emby 媒体项提取出的番号键。</summary>
public sealed class LibraryCodeKeys
{
    /// <summary>精确键（主番号 + 带分片的完整番号）。</summary>
    public HashSet<string> Exact { get; } = new(StringComparer.Ordinal);

    /// <summary>别名键（去掉片商前缀里的数字，例如 259LUXU1234 → LUXU1234）。</summary>
    public HashSet<string> Aliases { get; } = new(StringComparer.Ordinal);

    public bool IsEmpty => Exact.Count == 0 && Aliases.Count == 0;
}

/// <summary>
/// 从 Emby 媒体的标题 / 原名 / 文件路径里拆出可比较的番号键。
///
/// 单独抽成纯函数是为了能脱离 Emby 运行时做单测 —— 索引匹配的正确性
/// 全压在这一步，不能只靠「跑一遍看看」。
/// </summary>
public static class LibraryCodeKeyBuilder
{
    public static LibraryCodeKeys Build(string? name, string? originalTitle, string? path)
    {
        var keys = new LibraryCodeKeys();

        AddText(keys, name);
        AddText(keys, originalTitle);

        if (!string.IsNullOrWhiteSpace(path))
        {
            AddText(keys, Path.GetFileNameWithoutExtension(path));
        }

        return keys;
    }

    private static void AddText(LibraryCodeKeys keys, string? text)
    {
        foreach (var raw in VideoCodeMatcher.ScanCodeStrings(text))
        {
            if (!VideoCodeMatcher.TryParse(raw, out var parts) || !parts.IsValid)
            {
                continue;
            }

            keys.Exact.Add(parts.PrimaryKey);

            if (!string.Equals(parts.FullKey, parts.PrimaryKey, StringComparison.Ordinal))
            {
                keys.Exact.Add(parts.FullKey);
            }

            var alias = parts.AliasKey;
            if (alias.Length > 0 &&
                !string.Equals(alias, parts.PrimaryKey, StringComparison.Ordinal) &&
                !string.Equals(alias, parts.FullKey, StringComparison.Ordinal))
            {
                keys.Aliases.Add(alias);
            }
        }
    }
}
