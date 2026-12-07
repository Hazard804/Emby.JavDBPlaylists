using System.Diagnostics;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// Emby 媒体库的番号索引。
///
/// 为什么要有它：只靠 SearchTerm 一个个搜，Emby 的分词会把
/// <c>259LUXU-1234</c> 拆成多段，搜 <c>luxu</c> 未必命中，搜完整番号也可能返回 0；
/// 于是调用方只能退化成「结果条数 &lt;= 5 就全要、&gt;= 20 就放弃」这种启发式。
///
/// 插件跑在服务器进程里，可以一次把整个视频库拉出来（ItemRepository 里是内存对象引用，
/// 不是复制），把每项的标题/原名/文件名拆成番号键建索引。之后每个目标番号是 O(1) 字典查找，
/// 既不受分词影响，也不用为 N 个番号发 N 次库查询。
/// </summary>
public sealed class EmbyLibraryIndex
{
    private static readonly string[] IndexedItemTypes = { "Movie", "Video" };

    /// <summary>超过这个规模只记警告，不阻断（Emby 大库可能在 20 万以上）。</summary>
    private const int WarnItemCount = 200_000;

    private readonly Dictionary<string, List<BaseItem>> _exact;

    private EmbyLibraryIndex(
        Dictionary<string, List<BaseItem>> exact,
        int scannedCount,
        int indexedCount,
        TimeSpan buildDuration)
    {
        _exact = exact;
        ScannedCount = scannedCount;
        IndexedCount = indexedCount;
        BuildDuration = buildDuration;
    }

    /// <summary>库里扫到的视频项总数。</summary>
    public int ScannedCount { get; }

    /// <summary>其中能识别出至少一个番号的项数。</summary>
    public int IndexedCount { get; }

    /// <summary>索引里的键数量（主番号 + 带分片的完整番号）。</summary>
    public int ExactKeyCount => _exact.Count;

    public TimeSpan BuildDuration { get; }

    /// <summary>
    /// 建立索引。调用方应放在 try/catch 里：索引失败要能回退到搜索匹配。
    /// </summary>
    /// <param name="scope">搜索范围；<c>null</c> 或未限制时扫描全库。</param>
    public static EmbyLibraryIndex Build(
        ILibraryManager libraryManager,
        ILogger logger,
        LibraryScope? scope,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        var items = LoadItems(libraryManager, logger, scope, cancellationToken);

        if (items.Length > WarnItemCount)
        {
            logger.Warn($"Emby 库视频项 {items.Length} 个，索引构建会占用较多内存，建议关注服务器内存占用。");
        }

        var exact = new Dictionary<string, List<BaseItem>>(StringComparer.Ordinal);
        var indexedCount = 0;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LibraryCodeKeys keys;
            try
            {
                keys = LibraryCodeKeyBuilder.Build(item.Name, item.OriginalTitle, item.Path);
            }
            catch (Exception ex)
            {
                logger.Debug($"解析媒体 #{item.InternalId} 的番号失败：{ex.Message}");
                continue;
            }

            if (keys.IsEmpty)
            {
                continue;
            }

            indexedCount++;
            AddKeys(exact, keys.Exact, item);
        }

        stopwatch.Stop();
        logger.Info(
            $"Emby 库索引完成：扫描 {items.Length} 项，识别出番号 {indexedCount} 项，" +
            $"键 {exact.Count} 个，耗时 {stopwatch.ElapsedMilliseconds} ms。");

        return new EmbyLibraryIndex(exact, items.Length, indexedCount, stopwatch.Elapsed);
    }

    /// <summary>
    /// 在索引里匹配一个番号。
    ///
    /// 优先级：完整键（含分片）&gt; 主番号 &gt; 去数字前缀的写法 &gt; 去数字前缀且去分片。
    ///
    /// 最后一档是为 <c>259LUXU-1234</c>（源站）/ <c>LUXU-1234</c>（文件名）这种写法差异准备的：
    /// 只在库里确实存在「短写法」这一条时才命中，不会去猜 <c>300LUXU-1234</c> 是不是同一部 ——
    /// 因为 <c>300LUXU1234</c> 这个键和 <c>LUXU1234</c> 是两个不同的键，永远查不到一起。
    /// </summary>
    public IReadOnlyList<MediaMatch> Match(string code, bool includeMultipleVersions)
    {
        List<BaseItem>? items = null;
        var score = 0;
        var field = string.Empty;

        foreach (var candidate in VideoCodeMatcher.BuildLookupKeys(code))
        {
            if (candidate.Key.Length > 0 &&
                _exact.TryGetValue(candidate.Key, out var hit) &&
                hit.Count > 0)
            {
                items = hit;
                score = candidate.Score;
                field = candidate.Field;
                break;
            }
        }

        if (items is null || items.Count == 0)
        {
            return Array.Empty<MediaMatch>();
        }

        var matches = items
            .Select(item => new MediaMatch(item, score, field))
            .GroupBy(m => m.InternalId)
            .Select(g => g.First())
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Item.SortName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (includeMultipleVersions)
        {
            return matches;
        }

        return matches.Take(1).ToList();
    }

    /// <summary>
    /// 取要建索引的媒体项。限定范围时按库逐个查询（顺便能报出每个库扫了多少项），
    /// 未限定时一次全库查询。
    /// </summary>
    private static BaseItem[] LoadItems(
        ILibraryManager libraryManager,
        ILogger logger,
        LibraryScope? scope,
        CancellationToken cancellationToken)
    {
        if (scope is null || !scope.IsRestricted)
        {
            return LoadAllItems(libraryManager, cancellationToken);
        }

        // 有库拿不到 InternalId（数字型 ItemId 之外的异常情况）时，TopParentIds 查不全，
        // 改成全库查询 + 路径前缀过滤：结果一样准确，只是省不掉遍历。
        if (!scope.CanFilterByTopParent)
        {
            var all = LoadAllItems(libraryManager, cancellationToken);
            var filtered = all.Where(item => scope.MatchesPath(item.Path)).ToArray();

            logger.Info($"搜索范围（路径过滤）：全库 {all.Length} 项，命中范围 {filtered.Length} 项。");
            return filtered;
        }

        var results = new List<BaseItem>();
        var seen = new HashSet<long>();

        foreach (var folder in scope.Folders)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var items = libraryManager.GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = IndexedItemTypes,
                    Recursive = true,
                    TopParentIds = new[] { folder.InternalId }
                },
                cancellationToken) ?? Array.Empty<BaseItem>();

            var added = 0;
            foreach (var item in items)
            {
                if (seen.Add(item.InternalId))
                {
                    results.Add(item);
                    added++;
                }
            }

            logger.Info($"搜索范围：库「{folder.Name}」扫描 {items.Length} 项（新增 {added}）。");

            if (items.Length == 0)
            {
                logger.Warn(
                    $"库「{folder.Name}」里没有任何视频项。如果这个库本来就不放番号片，" +
                    "把它在搜索范围里取消勾选可以更快。");
            }
        }

        if (results.Count > 0)
        {
            return results.ToArray();
        }

        // 一个都没扫到，但全库能查到 → 多半是这个 Emby 版本的 TopParentIds 过滤没按预期工作。
        // 这时静默返回空索引会让「所有番号都匹配不到」，比多扫一次全库糟糕得多，所以退回全库并告警。
        var probe = libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = IndexedItemTypes,
                Recursive = true,
                Limit = 1
            },
            cancellationToken);

        if (probe is { Length: > 0 })
        {
            logger.Warn(
                "搜索范围里的库都没有扫到视频项，但全库能查到媒体 —— 可能是当前 Emby 版本不支持按库过滤。" +
                "本轮已退回全库扫描，请检查「搜索范围」勾选是否正确（或清空以搜索全库）。");

            return LoadAllItems(libraryManager, cancellationToken);
        }

        return Array.Empty<BaseItem>();
    }

    private static BaseItem[] LoadAllItems(ILibraryManager libraryManager, CancellationToken cancellationToken) =>
        libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = IndexedItemTypes,
                Recursive = true
            },
            cancellationToken) ?? Array.Empty<BaseItem>();

    private static void AddKeys(
        Dictionary<string, List<BaseItem>> map,
        IEnumerable<string> keys,
        BaseItem item)
    {
        foreach (var key in keys)
        {
            if (key.Length == 0)
            {
                continue;
            }

            if (!map.TryGetValue(key, out var list))
            {
                list = new List<BaseItem>(2);
                map[key] = list;
            }

            if (!list.Any(existing => existing.InternalId == item.InternalId))
            {
                list.Add(item);
            }
        }
    }
}
