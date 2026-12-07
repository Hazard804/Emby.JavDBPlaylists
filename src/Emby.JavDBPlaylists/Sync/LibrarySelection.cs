namespace Emby.JavDBPlaylists.Sync;

/// <summary>
/// 「只在哪些媒体库里搜索」的配置解析。
///
/// 存的是 Emby VirtualFolder 的 ItemId（GUID），不是库名 —— 库名可以改，
/// ItemId 是稳定的；解析放在这里是为了能脱离 Emby 运行时做单测。
/// </summary>
public static class LibrarySelection
{
    /// <summary>
    /// 解析配置里的库 ID 列表。空输入 = 全库（返回空列表）。非法片段放进 <paramref name="invalid"/>。
    /// </summary>
    public static IReadOnlyList<Guid> Parse(string? value, out IReadOnlyList<string> invalid)
    {
        var ids = new List<Guid>();
        var bad = new List<string>();

        foreach (var token in Tokenize(value))
        {
            if (Guid.TryParse(token, out var id))
            {
                if (!ids.Contains(id))
                {
                    ids.Add(id);
                }
            }
            else
            {
                bad.Add(token);
            }
        }

        invalid = bad;
        return ids;
    }

    /// <summary>逗号 / 分号 / 空白 分隔。</summary>
    private static IEnumerable<string> Tokenize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        foreach (var part in value.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0)
            {
                yield return trimmed;
            }
        }
    }
}
