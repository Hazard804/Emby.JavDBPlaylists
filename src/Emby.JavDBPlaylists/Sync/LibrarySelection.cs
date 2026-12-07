namespace Emby.JavDBPlaylists.Sync;

/// <summary>
/// 「只在哪些媒体库里搜索」的配置解析。
///
/// 配置里存的是媒体库标识，允许三种写法（混着写也行，逗号/分号/空白分隔）：
///
/// <list type="bullet">
/// <item>VirtualFolder 的 <c>ItemId</c>（标准 Emby 是 GUID，部分改版/魔改版是纯数字）</item>
/// <item>Emby 内部 ID（纯数字，<c>BaseItem.InternalId</c>）</item>
/// <item>媒体库名字（删库重建后名字还在，比 ID 好认）</item>
/// </list>
///
/// 之所以不只认 GUID：实测有服务器（带「神医助手」的 4.10.3）返回的
/// <c>VirtualFolderInfo.ItemId</c> 是 <c>"87998"</c> 这种数字串，按 GUID 校验会直接拒掉，
/// 用户配好的范围反而让整轮同步失败。解析必须宽容，真正的校验留给
/// <c>LibraryScope.Resolve</c>（那里能看到真实库列表）。
/// </summary>
public static class LibrarySelection
{
    /// <summary>
    /// 解析成媒体库标识列表（保持顺序、忽略大小写去重）。空输入 = 全库（返回空列表）。
    /// </summary>
    public static IReadOnlyList<string> Parse(string? value)
    {
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in Tokenize(value))
        {
            if (seen.Add(token))
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    /// <summary>GUID / 数字 / 名字都算合法标识 —— 只要不是空串、长度离谱。</summary>
    public static bool LooksLikeIdentifier(string? token) =>
        !string.IsNullOrWhiteSpace(token) && token.Trim().Length <= 200;

    /// <summary>逗号 / 分号 / 空白 分隔。</summary>
    private static IEnumerable<string> Tokenize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        foreach (var part in value.Split(
                     new[] { ',', ';', ' ', '\t', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0)
            {
                yield return trimmed;
            }
        }
    }
}
