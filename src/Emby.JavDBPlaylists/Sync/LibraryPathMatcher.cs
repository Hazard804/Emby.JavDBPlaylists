namespace Emby.JavDBPlaylists.Sync;

/// <summary>
/// 判断一个媒体文件是否位于指定库目录之下。
///
/// 抽成纯函数的原因：<c>LibraryScope</c> 依赖 Emby 运行时，没法在单测里跑；
/// 而这段逻辑恰恰最容易出错（路径分隔符、大小写、目录边界）。
///
/// 规则：
/// <list type="bullet">
/// <item>分隔符统一（Windows <c>\</c> 与 Linux <c>/</c> 等价）</item>
/// <item>忽略大小写（Windows 语义；Linux 上库路径大小写通常一致，忽略更安全）</item>
/// <item>按目录边界匹配：<c>T:\影视\电影</c> 不能命中 <c>T:\影视\电影2</c></item>
/// </list>
/// </summary>
public static class LibraryPathMatcher
{
    /// <summary>是否位于任一库目录之下；<paramref name="locations"/> 为空时返回 false。</summary>
    public static bool IsUnderAny(string? itemPath, IEnumerable<string>? locations)
    {
        if (string.IsNullOrWhiteSpace(itemPath) || locations is null)
        {
            return false;
        }

        var normalizedItem = Normalize(itemPath);
        if (normalizedItem.Length == 0)
        {
            return false;
        }

        foreach (var location in locations)
        {
            if (string.IsNullOrWhiteSpace(location))
            {
                continue;
            }

            var normalizedLocation = Normalize(location);
            if (normalizedLocation.Length == 0)
            {
                continue;
            }

            if (normalizedItem.StartsWith(normalizedLocation, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 批量比较时用这个把「库路径」先规范化好，避免每项媒体都重新算一遍
    /// （27 万项 × 7 个库 × 字符串分配的垃圾量很可观）。
    /// </summary>
    public static string NormalizeLocation(string? location) =>
        string.IsNullOrWhiteSpace(location) ? string.Empty : Normalize(location);

    /// <summary>媒体路径的规范化形式；空/无效返回空串。</summary>
    public static string NormalizeItemPath(string? itemPath) =>
        string.IsNullOrWhiteSpace(itemPath) ? string.Empty : Normalize(itemPath);

    /// <summary>两个已规范化的前缀是否构成「目录内」关系。</summary>
    public static bool IsUnderNormalized(string normalizedItem, string normalizedLocation) =>
        normalizedItem.Length > 0 &&
        normalizedLocation.Length > 0 &&
        normalizedItem.StartsWith(normalizedLocation, StringComparison.OrdinalIgnoreCase);

    /// <summary>统一分隔符并补上结尾斜杠，这样 <c>StartsWith</c> 就等价于按目录边界比较。</summary>
    private static string Normalize(string path)
    {
        var value = path.Replace('\\', '/').TrimEnd('/');
        return value.Length == 0 ? string.Empty : value + "/";
    }
}
