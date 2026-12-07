using System.Diagnostics;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// Emby 媒体库的番号索引。
///
/// 为什么要有它：外部脚本只能靠 SearchTerm 一个个搜，Emby 的分词会把
/// <c>259LUXU-1234</c> 拆成多段，搜 <c>luxu</c> 未必命中，搜完整番号也可能返回 0；
/// 于是 avdl 只能用「结果条数 &lt;= 5 就全要、&gt;= 20 就放弃」这种启发式。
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
    private readonly Dictionary<string, List<BaseItem>> _alias;

    private EmbyLibraryIndex(
        Dictionary<string, List<BaseItem>> exact,
        Dictionary<string, List<BaseItem>> alias,
        int scannedCount,
        int indexedCount,
        TimeSpan buildDuration)
    {
        _exact = exact;
        _alias = alias;
        ScannedCount = scannedCount;
        IndexedCount = indexedCount;
        BuildDuration = buildDuration;
    }

    /// <summary>库里扫到的视频项总数。</summary>
    public int ScannedCount { get; }

    /// <summary>其中能识别出至少一个番号的项数。</summary>
    public int IndexedCount { get; }

    /// <summary>索引里的精确键数量。</summary>
    public int ExactKeyCount => _exact.Count;

    /// <summary>别名键数量。</summary>
    public int AliasKeyCount => _alias.Count;

    public TimeSpan BuildDuration { get; }

    /// <summary>
    /// 建立索引。调用方应放在 try/catch 里：索引失败要能回退到搜索匹配。
    /// </summary>
    public static EmbyLibraryIndex Build(
        ILibraryManager libraryManager,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        var items = libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = IndexedItemTypes,
                Recursive = true
            },
            cancellationToken) ?? Array.Empty<BaseItem>();

        if (items.Length > WarnItemCount)
        {
            logger.Warn($"Emby 库视频项 {items.Length} 个，索引构建会占用较多内存，建议关注服务器内存占用。");
        }

        var exact = new Dictionary<string, List<BaseItem>>(StringComparer.Ordinal);
        var alias = new Dictionary<string, List<BaseItem>>(StringComparer.Ordinal);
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
            AddKeys(alias, keys.Aliases, item);
        }

        stopwatch.Stop();
        logger.Info(
            $"Emby 库索引完成：扫描 {items.Length} 项，识别出番号 {indexedCount} 项，" +
            $"精确键 {exact.Count} 个 / 别名键 {alias.Count} 个，耗时 {stopwatch.ElapsedMilliseconds} ms。");

        return new EmbyLibraryIndex(exact, alias, items.Length, indexedCount, stopwatch.Elapsed);
    }

    /// <summary>
    /// 在索引里匹配一个番号。
    ///
    /// 优先级：完整键（含分片）&gt; 主番号 &gt; 别名（去数字前缀，且全库唯一）。
    /// 别名必须唯一才用：<c>259LUXU-1234</c> 和 <c>300LUXU-1234</c> 的别名都是
    /// <c>LUXU1234</c>，库中同时存在时无法判断是哪一部，宁可判未命中。
    /// </summary>
    public IReadOnlyList<MediaMatch> Match(string code, bool includeMultipleVersions)
    {
        if (string.IsNullOrWhiteSpace(code) ||
            !VideoCodeMatcher.TryParse(code, out var target) ||
            !target.IsValid)
        {
            return Array.Empty<MediaMatch>();
        }

        List<BaseItem>? items = null;
        var score = 0;
        var field = string.Empty;

        if (_exact.TryGetValue(target.FullKey, out var fullItems) && fullItems.Count > 0)
        {
            items = fullItems;
            score = 100;
            field = "index:full";
        }
        else if (_exact.TryGetValue(target.PrimaryKey, out var primaryItems) && primaryItems.Count > 0)
        {
            items = primaryItems;
            score = 92;
            field = "index:primary";
        }
        else
        {
            var aliasKey = target.AliasKey;
            if (aliasKey.Length > 0 &&
                _alias.TryGetValue(aliasKey, out var aliasItems) &&
                aliasItems.Count > 0 &&
                aliasItems.Select(i => i.InternalId).Distinct().Count() == 1)
            {
                items = aliasItems;
                score = 70;
                field = "index:alias";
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
