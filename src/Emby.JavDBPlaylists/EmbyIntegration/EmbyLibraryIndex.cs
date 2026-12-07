using System.Diagnostics;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// 索引里的一次命中。
///
/// 只带 <c>InternalId</c>，不带 <see cref="BaseItem"/> —— 这是「内存不释放」的根因：
/// 旧实现把 27 万个 <see cref="BaseItem"/> 挂在索引的 <c>List</c> 里，
/// 索引活多久它们就活多久，GC 一个都回收不掉。
/// 播放列表写入只需要 InternalId（见 <see cref="EmbyPlaylistWriter"/>），所以这里就够了。
/// </summary>
public readonly struct IndexedMatch
{
    public IndexedMatch(long internalId, int score, string matchedField)
    {
        InternalId = internalId;
        Score = score;
        MatchedField = matchedField;
    }

    public long InternalId { get; }

    public int Score { get; }

    /// <summary>命中的字段（Name / OriginalTitle / Path），用于排查误匹配。</summary>
    public string MatchedField { get; }
}

/// <summary>
/// Emby 媒体库的番号索引：番号键 → Emby InternalId。
///
/// 为什么要有它：只靠 SearchTerm 一个个搜，Emby 的分词会把
/// <c>259LUXU-1234</c> 拆成多段，搜 <c>luxu</c> 未必命中，搜完整番号也可能返回 0；
/// 于是调用方只能退化成「结果条数 &lt;= 5 就全要、&gt;= 20 就放弃」这种启发式。
///
/// 插件跑在服务器进程里，可以直接查 ItemRepository，把每项的标题/原名/文件名拆成番号键建索引。
/// 之后每个目标番号是 O(1) 字典查找，既不受分词影响，也不用为 N 个番号发 N 次库查询。
///
/// 内存与时间的三个约束（都是真实服务器上踩出来的）：
/// <list type="number">
/// <item>
/// <b>不做「每个库查一次」</b>：库多了就是 N 次全库扫描（7 个库 = 95 秒）。
/// 改成一次查询（TopParentIds 传全部库 ID 的并集），必要时再按路径过滤。
/// </item>
/// <item>
/// <b>分页扫描</b>：一次 <c>GetItemList</c> 会把整库的 <see cref="BaseItem"/> 全部实例化
/// （27 万项 ≈ 数百 MB），峰值全压在 LOH 上。分页后同时活着的只有一个页，窗口气味立刻可回收。
/// </item>
/// <item>
/// <b>索引只存 InternalId</b>：见 <see cref="IndexedMatch"/>。
/// </item>
/// </list>
/// </summary>
public sealed class EmbyLibraryIndex
{
    private static readonly string[] IndexedItemTypes = { "Movie", "Video" };

    /// <summary>分页默认值。2 万项一页 ≈ 单页几十 MB，兼顾次数与峰值。</summary>
    public const int DefaultPageSize = 20_000;

    private const int MinPageSize = 500;

    /// <summary>超过这个规模提示用户关注耗时（不阻断）。</summary>
    private const int WarnItemCount = 200_000;

    /// <summary>防跑飞的硬上限：再大的库也不该超过这个数。</summary>
    private const int HardScanLimit = 4_000_000;

    /// <summary>单值键表（绝大多数番号只有一两个版本，单值省掉一个 List 对象的开销）。</summary>
    private readonly Dictionary<string, long> _single;

    /// <summary>多值键表：同一番号有 1080p / 4K / 分片等多个媒体项时才有。</summary>
    private readonly Dictionary<string, long[]> _multi;

    private EmbyLibraryIndex(
        Dictionary<string, long> single,
        Dictionary<string, long[]> multi,
        int scannedCount,
        int indexedCount,
        int pageCount,
        int duplicateCount,
        int outOfScopeCount,
        int queryFailureCount,
        bool scopeFiltered,
        TimeSpan buildDuration)
    {
        _single = single;
        _multi = multi;
        ScannedCount = scannedCount;
        IndexedCount = indexedCount;
        PageCount = pageCount;
        DuplicateCount = duplicateCount;
        OutOfScopeCount = outOfScopeCount;
        QueryFailureCount = queryFailureCount;
        ScopeFiltered = scopeFiltered;
        BuildDuration = buildDuration;
    }

    /// <summary>库里扫到的视频项总数。</summary>
    public int ScannedCount { get; }

    /// <summary>其中能识别出至少一个番号的项数。</summary>
    public int IndexedCount { get; }

    /// <summary>索引里的键数量（主番号 + 带分片的完整番号）。</summary>
    public int ExactKeyCount => _single.Count + _multi.Count;

    /// <summary>扫了几页（不分页时是 1）。</summary>
    public int PageCount { get; }

    /// <summary>分页期间读到的重复项数（正常应为 0）。</summary>
    public int DuplicateCount { get; }

    /// <summary>扫到但不在所选库路径下的项数（0 且限定了范围时，说明 TopParentIds 生效）。</summary>
    public int OutOfScopeCount { get; }

    /// <summary>
    /// 页查询失败的次数（&gt;0 说明本轮索引可能残缺）。
    ///
    /// 这个数字必须暴露出来：扫描内部把异常吃掉继续跑，是「整轮零命中却报成功」的根源。
    /// </summary>
    public int QueryFailureCount { get; }

    /// <summary>索引是否可能残缺（有页查询失败过）。</summary>
    public bool Degraded => QueryFailureCount > 0;

    /// <summary>true = 结果已按库路径过滤（TopParentIds 没把范围收紧时）。</summary>
    public bool ScopeFiltered { get; }

    public TimeSpan BuildDuration { get; }

    /// <summary>
    /// 建立索引。调用方应放在 try/catch 里：索引失败要能回退到搜索匹配。
    /// </summary>
    /// <param name="scope">搜索范围；<c>null</c> 或未限制时扫描全库。</param>
    /// <param name="pageSize">每页多少项；<c>&lt;= 0</c> = 一次性全量查询（旧行为）。</param>
    /// <param name="pageDelayMs">
    /// 每页之间停顿多少毫秒（0 = 不停顿）。大库扫描时留一点空隙，
    /// 让 Emby 的播放 / 转码 / 刮削线程能抢到 CPU 与数据库，避免「扫库时视频卡一下」。
    /// </param>
    public static EmbyLibraryIndex Build(
        ILibraryManager libraryManager,
        ILogger logger,
        LibraryScope? scope,
        int pageSize,
        int pageDelayMs,
        CancellationToken cancellationToken)
    {
        var effectivePageSize = pageSize <= 0 ? 0 : Math.Max(MinPageSize, pageSize);
        var effectiveDelay = pageDelayMs <= 0 ? 0 : Math.Min(pageDelayMs, 2_000);

        if (effectivePageSize == 0)
        {
            logger.Warn("索引分页已关闭（IndexPageSize=0），本轮会一次性把整库媒体对象读进内存，峰值内存可能很高。");
        }

        // 扫描线程降到 BelowNormal：Emby 的播放/转码线程是 Normal，Windows 调度会优先它们。
        // 只在扫描期间降，退出时恢复（线程池线程会被复用，不能把优先级留在那里）。
        var originalPriority = Thread.CurrentThread.Priority;
        var lowered = false;
        try
        {
            if (originalPriority == ThreadPriority.Normal)
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                lowered = true;
            }
        }
        catch
        {
            // 某些宿主不允许改优先级，忽略。
        }

        try
        {
            var index = Scan(
                libraryManager,
                logger,
                scope,
                effectivePageSize,
                effectiveDelay,
                cancellationToken,
                out var expectedTotal,
                out var pageFailures);

            // ① 页查询失败 = 索引可能残缺，而残缺索引不会报错，只会让「未扫到的那部分番号」
            //    全部被判定为未命中。所以先原样重扫一次（Emby 的库查询偶发锁表 / 超时）。
            if (pageFailures > 0)
            {
                var firstScan = index;
                var firstFailures = pageFailures;

                logger.Warn(
                    $"Emby 库索引有 {pageFailures} 页查询失败（已扫到 {index.ScannedCount} 项），" +
                    "可能是库正忙；立刻重扫一次。");

                var secondScan = Scan(
                    libraryManager,
                    logger,
                    scope,
                    effectivePageSize,
                    effectiveDelay,
                    cancellationToken,
                    out expectedTotal,
                    out pageFailures);

                if (secondScan.ScannedCount >= firstScan.ScannedCount)
                {
                    index = secondScan;
                }
                else
                {
                    // 重扫反而更差（库直接不可用了）：保留第一次扫到的部分，不能把已有成果丢掉。
                    logger.Warn(
                        $"重扫只扫到 {secondScan.ScannedCount} 项（第一次 {firstScan.ScannedCount} 项），" +
                        "保留第一次的结果。");

                    index = firstScan;
                    pageFailures = firstFailures;
                }

                if (pageFailures > 0)
                {
                    logger.Warn(
                        $"重扫仍有 {pageFailures} 页查询失败。本轮索引可能残缺：" +
                        "未扫到的番号会被当成「Emby 里没有」，相关清单会显示全部未命中。");
                }
            }

            // ② 分页依赖「同一查询多次执行结果稳定」。个别改版服务器上做不到，
            //    于是会出现「去重后数量对不上总数」的情况 —— 这时宁可多占内存也不能漏番号，
            //    退回一次性全量扫描（同样只在新结果更完整时才采用）。
            var uniqueScanned = index.ScannedCount - index.DuplicateCount;
            if (effectivePageSize > 0 &&
                expectedTotal > 0 &&
                uniqueScanned < expectedTotal * 0.98)
            {
                logger.Warn(
                    $"分页扫描只拿到 {uniqueScanned}/{expectedTotal} 项，疑似该 Emby 版本分页顺序不稳定；" +
                    "改为一次性全量扫描重建索引（峰值内存会升高）。");

                var fullScan = Scan(
                    libraryManager,
                    logger,
                    scope,
                    0,
                    0,
                    cancellationToken,
                    out _,
                    out var fullFailures);

                if (fullScan.ScannedCount > index.ScannedCount)
                {
                    index = fullScan;
                    pageFailures = fullFailures;
                }
                else
                {
                    logger.Warn(
                        $"一次性全量扫描只拿到 {fullScan.ScannedCount} 项，不如分页结果（{index.ScannedCount} 项），保留分页结果。");
                }
            }

            // ③ 限定范围却一项都没扫到：多半是这个版本不认 TopParentIds（或库 ID 解析错了）。
            //    静默返回空索引会让「所有番号都匹配不到」，比多扫一次全库糟糕得多 ——
            //    退回全库 + 路径过滤。
            if (index.ScannedCount == 0 && scope is { IsRestricted: true })
            {
                logger.Warn(
                    "搜索范围内的库没有扫到任何视频项，退回全库扫描并按库路径过滤（结果仍然正确，只是慢一些）。");

                index = Scan(
                    libraryManager,
                    logger,
                    scope,
                    effectivePageSize,
                    effectiveDelay,
                    cancellationToken,
                    out _,
                    out pageFailures,
                    ignoreTopParentIds: true);
            }

            return index;
        }
        finally
        {
            if (lowered)
            {
                try
                {
                    Thread.CurrentThread.Priority = originalPriority;
                }
                catch
                {
                    // 忽略。
                }
            }
        }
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
    public IReadOnlyList<IndexedMatch> Match(string code, bool includeMultipleVersions)
    {
        foreach (var candidate in VideoCodeMatcher.BuildLookupKeys(code))
        {
            if (candidate.Key.Length == 0)
            {
                continue;
            }

            if (_multi.TryGetValue(candidate.Key, out var ids) && ids.Length > 0)
            {
                if (!includeMultipleVersions)
                {
                    return new[] { new IndexedMatch(ids[0], candidate.Score, candidate.Field) };
                }

                var projected = new IndexedMatch[ids.Length];
                for (var i = 0; i < ids.Length; i++)
                {
                    projected[i] = new IndexedMatch(ids[i], candidate.Score, candidate.Field);
                }

                return projected;
            }

            if (_single.TryGetValue(candidate.Key, out var singleId))
            {
                return new[] { new IndexedMatch(singleId, candidate.Score, candidate.Field) };
            }
        }

        return Array.Empty<IndexedMatch>();
    }

    // ── 扫描 ──────────────────────────────────────────────────────────────

    private static EmbyLibraryIndex Scan(
        ILibraryManager libraryManager,
        ILogger logger,
        LibraryScope? scope,
        int pageSize,
        int pageDelayMs,
        CancellationToken cancellationToken,
        out int expectedTotal,
        out int pageFailures,
        bool ignoreTopParentIds = false)
    {
        var stopwatch = Stopwatch.StartNew();

        expectedTotal = 0;
        pageFailures = 0;

        var single = new Dictionary<string, long>(StringComparer.Ordinal);
        var multi = new Dictionary<string, long[]>(StringComparer.Ordinal);

        var restricted = scope is { IsRestricted: true };

        // 一次查询传全部库 ID 的并集：旧实现每个库查一次，7 个库就是 7 次全库扫描。
        var topParentIds = !ignoreTopParentIds && scope is { IsRestricted: true, CanFilterByTopParent: true }
            ? scope.InternalIds
            : Array.Empty<long>();

        var folderHits = restricted ? new int[scope!.Folders.Count] : Array.Empty<int>();

        // null = 还没判断（第一页决定）；true/false = 已判断。
        bool? pathFilter = restricted ? null : false;

        int scanned = 0;
        int indexed = 0;
        int pages = 0;
        int outOfScope = 0;
        int duplicates = 0;

        HashSet<long>? seenIds = pageSize > 0 ? new HashSet<long>(pageSize) : null;
        long offset = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var query = new InternalItemsQuery
            {
                IncludeItemTypes = IndexedItemTypes,
                Recursive = true,

                // 只有第一页顺便取总数：用来校验分页是否漏项，也用于日志。
                // 每页都 COUNT(*) 会让 27 万项的库多花好几秒。
                EnableTotalRecordCount = pageSize > 0 && pages == 0
            };

            if (topParentIds.Length > 0)
            {
                query.TopParentIds = topParentIds;
            }

            if (pageSize > 0)
            {
                query.Limit = pageSize;
                query.StartIndex = (int)offset;
            }

            BaseItem[] page;
            try
            {
                var result = libraryManager.GetItemsResult(query, cancellationToken);
                page = result?.Items ?? Array.Empty<BaseItem>();

                if (pages == 0 && result is not null && pageSize > 0)
                {
                    expectedTotal = result.TotalRecordCount;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                pageFailures++;
                logger.Warn($"Emby 库索引查询第 {pages + 1} 页失败：{ex.Message}");
                break;
            }

            if (page.Length == 0)
            {
                break;
            }

            pages++;
            scanned += page.Length;

            if (restricted && pathFilter is null)
            {
                pathFilter = DecidePathFilter(scope!, page, logger);
            }

            var newIdsInPage = 0;

            foreach (var item in page)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 分页时按 InternalId 去重：万一服务器分页顺序漂移，重复项只是白算一遍，
                // 不会污染索引（同一个 id 加两次是幂等的）。
                if (seenIds is not null && !seenIds.Add(item.InternalId))
                {
                    duplicates++;
                    continue;
                }

                newIdsInPage++;

                if (restricted)
                {
                    var folderIndex = scope!.IndexOfFolder(item.Path);
                    if (folderIndex >= 0)
                    {
                        folderHits[folderIndex]++;
                    }
                    else
                    {
                        outOfScope++;

                        if (pathFilter == true)
                        {
                            continue;
                        }
                    }
                }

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

                indexed++;

                foreach (var key in keys.Exact)
                {
                    AddKey(single, multi, key, item.InternalId);
                }
            }

            if (pageSize <= 0 || page.Length < pageSize)
            {
                break;
            }

            // 本页全是重复项 = 服务器没把 StartIndex 往前推（分页游标卡住）。
            // 继续翻只会空转到硬上限，直接停：调用方会用「去重后数量 < 总数」判定漏项并重扫。
            if (newIdsInPage == 0)
            {
                logger.Warn("分页查询没有前进（整页都是已读过的项），提前停止扫描。");
                break;
            }

            offset += page.Length;

            if (offset > HardScanLimit)
            {
                logger.Warn($"索引扫描超过 {HardScanLimit} 项，已提前停止（请检查搜索范围是否选得过大）。");
                break;
            }

            if (pages % 5 == 0)
            {
                logger.Info(
                    $"索引扫描进度：{scanned} 项 / {pages} 页，托管堆 {MemoryTrim.ManagedHeapMb()} MB。");
            }

            // 页间空隙：把 CPU 与 SQLite 连接让出去，正在播放/转码的会话不会被这一轮扫描挤到。
            if (pageDelayMs > 0)
            {
                try
                {
                    Thread.Sleep(pageDelayMs);
                }
                catch (ThreadInterruptedException)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }
        }

        stopwatch.Stop();

        var filtered = pathFilter == true;

        if (restricted && folderHits.Length > 0)
        {
            var parts = new List<string>(folderHits.Length);
            for (var i = 0; i < folderHits.Length; i++)
            {
                parts.Add($"{scope!.Folders[i].Name} {folderHits[i]} 项");
            }

            logger.Info($"搜索范围命中：{string.Join("、", parts)}（共 {scanned} 项）。");
        }

        if (restricted && outOfScope > 0)
        {
            if (filtered)
            {
                logger.Info($"搜索范围外有 {outOfScope} 项，已按库路径排除。");
            }
            else
            {
                logger.Warn(
                    $"扫描结果里有 {outOfScope} 项不在所选库的路径下 —— 当前 Emby 版本的 TopParentIds 没有收紧范围，" +
                    "且首屏看起来正常所以未启用路径过滤；本轮索引是「全库超集」，结果不会漏，但比限定范围慢。" +
                    "如需严格限定，请确认库路径（Locations）与实际文件路径一致。");
            }
        }

        if (scanned > WarnItemCount)
        {
            logger.Info(
                $"Emby 库规模 {scanned} 项（分 {pages} 页扫描），索引只保留「番号键 → InternalId」，常驻约 {MemoryTrim.ManagedHeapMb()} MB。");
        }

        if (duplicates > 0)
        {
            logger.Warn($"分页期间读到 {duplicates} 个重复媒体项（已去重），该服务器的分页顺序可能不稳定。");
        }

        logger.Info(
            $"Emby 库索引完成：扫描 {scanned} 项（{pages} 页），识别出番号 {indexed} 项，" +
            $"键 {single.Count + multi.Count} 个，耗时 {stopwatch.ElapsedMilliseconds} ms。");

        return new EmbyLibraryIndex(
            single,
            multi,
            scanned,
            indexed,
            pages,
            duplicates,
            outOfScope,
            pageFailures,
            filtered,
            stopwatch.Elapsed);
    }

    /// <summary>
    /// 首屏判断「要不要按库路径过滤」。
    ///
    /// <list type="bullet">
    /// <item>整屏都在范围内 → <c>TopParentIds</c> 已经生效，不用再过滤（省 27 万次路径比较）。</item>
    /// <item>整屏都不在范围内 → 库的 Locations 与文件路径对不上（网络盘符 / 挂载点差异），
    /// 过滤会把所有项都杀掉，所以宁可不过滤（结果是超集，不会漏）。</item>
    /// <item>部分在范围内 → <c>TopParentIds</c> 没生效（真实遇到：7 个库各返回全库 274552 项），
    /// 由路径过滤来收紧范围。</item>
    /// </list>
    /// </summary>
    private static bool DecidePathFilter(LibraryScope scope, BaseItem[] page, ILogger logger)
    {
        var inside = 0;
        foreach (var item in page)
        {
            if (scope.MatchesPath(item.Path))
            {
                inside++;
            }
        }

        if (inside == page.Length)
        {
            return false;
        }

        if (inside == 0)
        {
            logger.Warn(
                "扫描结果与所选库的路径完全对不上：可能是库路径写的是 UNC / 别的盘符（如 Z:\\ 与 \\\\nas\\share）。" +
                "本轮不做路径过滤，索引按 TopParentIds 的结果建立（不会漏番号）。");
            return false;
        }

        logger.Info(
            $"当前 Emby 版本的 TopParentIds 未收紧范围（首屏 {inside}/{page.Length} 项在所选库内），改为按库路径过滤。");

        return true;
    }

    private static void AddKey(
        Dictionary<string, long> single,
        Dictionary<string, long[]> multi,
        string key,
        long internalId)
    {
        if (key.Length == 0)
        {
            return;
        }

        if (multi.TryGetValue(key, out var existing))
        {
            if (Array.IndexOf(existing, internalId) < 0)
            {
                multi[key] = Append(existing, internalId);
            }

            return;
        }

        if (single.TryGetValue(key, out var first))
        {
            if (first == internalId)
            {
                return;
            }

            // 同一个键命中第二个媒体项：升级成多值表，并从单值表里摘掉，避免重复计数。
            single.Remove(key);
            multi[key] = new[] { first, internalId };
            return;
        }

        single[key] = internalId;
    }

    private static long[] Append(long[] source, long value)
    {
        var result = new long[source.Length + 1];
        Array.Copy(source, result, source.Length);
        result[^1] = value;
        return result;
    }
}
