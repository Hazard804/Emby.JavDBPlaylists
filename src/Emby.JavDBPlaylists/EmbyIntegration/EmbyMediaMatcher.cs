using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// 一个被匹配到的 Emby 媒体项。
///
/// 索引模式（<see cref="EmbyLibraryIndex"/>）只返回 InternalId，不带 <see cref="BaseItem"/> ——
/// 否则 27 万个媒体对象会被索引一直引用着，GC 回收不掉（真实踩过：内存涨上去就不下来）。
/// <see cref="Item"/> 因此是可空的：搜索回退路径会有值，索引路径为 <c>null</c>。
/// </summary>
public sealed class MediaMatch
{
    public MediaMatch(BaseItem item, int score, string matchedField)
        : this(item.InternalId, item.Name ?? string.Empty, score, matchedField, item)
    {
    }

    public MediaMatch(long internalId, string name, int score, string matchedField, BaseItem? item = null)
    {
        InternalId = internalId;
        Name = name ?? string.Empty;
        Score = score;
        MatchedField = matchedField;
        Item = item;
    }

    /// <summary>Emby 内部 ID，播放列表写入只需要它。</summary>
    public long InternalId { get; }

    /// <summary>媒体名（排序 / 日志用）。索引模式下为空串。</summary>
    public string Name { get; }

    public int Score { get; }

    /// <summary>命中的字段（Name / OriginalTitle / Path），用于排查误匹配。</summary>
    public string MatchedField { get; }

    /// <summary>命中的媒体对象；索引模式下为 <c>null</c>（故意不持有引用）。</summary>
    public BaseItem? Item { get; }
}

/// <summary>
/// 把 JavDB 番号匹配到 Emby 库里的媒体项。
///
/// 只用 ILibraryManager 的本地查询，不走 HTTP、不需要 API Key ——
/// 这是插件跑在服务器进程内唯一的优势，别浪费。
/// </summary>
public sealed class EmbyMediaMatcher
{
    private const int SearchLimit = 60;

    private static readonly string[] SearchItemTypes = { "Movie", "Video" };

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;
    private readonly bool _verbose;
    private readonly LibraryScope _scope;

    /// <param name="scope">搜索范围；<c>null</c> = 全库。</param>
    public EmbyMediaMatcher(
        ILibraryManager libraryManager,
        ILogger logger,
        bool verbose,
        LibraryScope? scope = null)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _verbose = verbose;
        _scope = scope ?? LibraryScope.All;
    }

    /// <summary>
    /// 匹配一个番号。
    /// </summary>
    /// <param name="code">JavDB 番号。</param>
    /// <param name="includeMultipleVersions">同一番号的多个版本（1080p/4K/分片）是否都返回。</param>
    /// <param name="cancellationToken">取消标记（Emby 查询是同步的，只在词间检查）。</param>
    public IReadOnlyList<MediaMatch> Match(
        string code,
        bool includeMultipleVersions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Array.Empty<MediaMatch>();
        }

        var matches = new Dictionary<long, MediaMatch>();

        foreach (var term in BuildSearchTerms(code))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<BaseItem> items;
            try
            {
                items = Search(term, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Emby 库查询失败（{term}）：{ex.Message}");
                continue;
            }

            foreach (var item in items)
            {
                var match = Evaluate(code, item);
                if (match is null)
                {
                    continue;
                }

                if (!matches.TryGetValue(match.InternalId, out var existing) || match.Score > existing.Score)
                {
                    matches[match.InternalId] = match;
                }
            }

            // 已经用当前词匹配到结果，就不再尝试更宽松的写法：
            // 宽松词（无分隔符）容易把 ABC-123 和 ABC-1234 混在一起。
            if (matches.Count > 0)
            {
                break;
            }
        }

        if (matches.Count == 0)
        {
            if (_verbose)
            {
                _logger.Debug($"番号 {code} 在 Emby 中未匹配到媒体。");
            }

            return Array.Empty<MediaMatch>();
        }

        var ordered = matches.Values
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (includeMultipleVersions)
        {
            return ordered;
        }

        var best = ordered[0];
        return ordered.Where(m => m.Score == best.Score).Take(1).ToList();
    }

    private IReadOnlyList<BaseItem> Search(string term, CancellationToken cancellationToken)
    {
        var query = new InternalItemsQuery
        {
            SearchTerm = term,
            IncludeItemTypes = SearchItemTypes,
            Recursive = true,
            Limit = SearchLimit
        };

        // 限定搜索范围时优先让 Emby 只在这些库里检索；
        // 拿不到内部 ID 的库（数字型 ItemId 等）只能查询后按路径过滤。
        if (_scope.CanFilterByTopParent)
        {
            query.TopParentIds = _scope.InternalIds;
        }

        var items = _libraryManager.GetItemList(query, cancellationToken) ?? Array.Empty<BaseItem>();

        if (_scope.IsRestricted && !_scope.CanFilterByTopParent)
        {
            items = items.Where(item => _scope.MatchesPath(item.Path)).ToArray();
        }

        return items;
    }

    private MediaMatch? Evaluate(string code, BaseItem item)
    {
        var bestScore = 0;
        var bestField = string.Empty;

        Consider(VideoCodeMatcher.Score(code, item.Name), "Name", item.Name);
        Consider(VideoCodeMatcher.Score(code, item.OriginalTitle), "OriginalTitle", item.OriginalTitle);

        if (!string.IsNullOrWhiteSpace(item.Path))
        {
            var fileName = Path.GetFileNameWithoutExtension(item.Path);
            Consider(VideoCodeMatcher.Score(code, fileName), "Path", fileName);
        }

        return bestScore > 0 ? new MediaMatch(item, bestScore, bestField) : null;

        void Consider(int score, string field, string? value)
        {
            if (score <= bestScore)
            {
                return;
            }

            bestScore = score;
            bestField = field;

            if (_verbose)
            {
                _logger.Debug($"番号 {code} 命中 Emby 项 [{field}]={value}（{score} 分）。");
            }
        }
    }

    /// <summary>
    /// 搜索词从严格到宽松：原番号 → 空格分隔 → 无分隔 → 去分片后缀 → 去数字前缀。
    ///
    /// 最后一档是为 <c>259LUXU-1234</c> 这种「源站带数字前缀、文件名省略」的情况准备的：
    /// 直接搜带前缀的串在 Emby 里通常 0 结果，搜 <c>LUXU-1234</c> 才命中。
    /// 命中与否仍由 <see cref="VideoCodeMatcher.Score"/> 的边界规则裁决，
    /// 所以不会把 <c>300LUXU-1234</c> 认成 <c>259LUXU-1234</c>。
    /// </summary>
    private static IEnumerable<string> BuildSearchTerms(string code)
    {
        var normalized = (code ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            yield break;
        }

        yield return normalized;

        var spaced = normalized.Replace('-', ' ').Replace('_', ' ');
        if (!string.Equals(spaced, normalized, StringComparison.Ordinal))
        {
            yield return spaced;
        }

        var compact = VideoCodeMatcher.Normalize(normalized);
        if (!string.Equals(compact, normalized, StringComparison.OrdinalIgnoreCase))
        {
            yield return compact;
        }

        var primary = VideoCodeMatcher.ToPrimaryCode(normalized);
        if (!string.Equals(primary, compact, StringComparison.OrdinalIgnoreCase))
        {
            yield return VideoCodeMatcher.ToDisplayCode(primary);
        }

        if (VideoCodeMatcher.TryParse(normalized, out var parts))
        {
            if (parts.AliasKey.Length > 0 &&
                !string.Equals(parts.AliasKey, compact, StringComparison.OrdinalIgnoreCase))
            {
                yield return VideoCodeMatcher.ToDisplayCode(parts.AliasKey);
            }

            if (parts.AliasPrimaryKey.Length > 0 &&
                !string.Equals(parts.AliasPrimaryKey, parts.AliasKey, StringComparison.Ordinal) &&
                !string.Equals(parts.AliasPrimaryKey, compact, StringComparison.OrdinalIgnoreCase))
            {
                yield return VideoCodeMatcher.ToDisplayCode(parts.AliasPrimaryKey);
            }
        }
    }
}
