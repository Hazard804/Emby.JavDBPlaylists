using System.Diagnostics;
using Emby.JavDBPlaylists.EmbyIntegration;
using Emby.JavDBPlaylists.Javdb;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Sync;

/// <summary>单个清单的同步结果。</summary>
public sealed class PlaylistSyncResult
{
    public string ListId { get; init; } = string.Empty;

    public string ListName { get; init; } = string.Empty;

    public string PlaylistName { get; init; } = string.Empty;

    /// <summary>success / skipped / failed / dry-run。</summary>
    public string Status { get; init; } = string.Empty;

    public int SourceCodeCount { get; init; }

    public int MatchedCodeCount { get; init; }

    public int ItemCount { get; init; }

    public string Message { get; init; } = string.Empty;

    public TimeSpan Duration { get; init; }
}

/// <summary>整轮同步的汇总。</summary>
public sealed class SyncReport
{
    public bool Aborted { get; set; }

    public string AbortReason { get; set; } = string.Empty;

    public int ListsTotal { get; set; }

    public int ListsSucceeded { get; set; }

    public int ListsFailed { get; set; }

    public int ListsSkipped { get; set; }

    public int CodesTotal { get; set; }

    public int CodesMatched { get; set; }

    public int ItemsAdded { get; set; }

    public List<PlaylistSyncResult> Details { get; } = new();
}

/// <summary>
/// 同步编排：拉清单 → 抓番号 → 匹配 Emby → 写播放列表 → 记状态。
///
/// 这是一个「慢活」：JavDB 登录态请求默认 12-20 秒一次，30 个清单至少要跑十几分钟。
/// 所以每一步都必须可取消、可恢复、单清单失败不影响其他清单。
/// </summary>
public sealed class PlaylistSyncService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger _logger;

    public PlaylistSyncService(
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        ILogManager logManager)
    {
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _logger = logManager.GetLogger("JavDB Playlists");
    }

    public async Task<SyncReport> RunAsync(
        PluginConfiguration config,
        string trigger,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var validationErrors = config.Validate();
        if (validationErrors.Count > 0)
        {
            throw new JavdbConfigurationException("配置不完整：" + string.Join("；", validationErrors));
        }

        var plugin = Plugin.Instance
                     ?? throw new InvalidOperationException("插件尚未初始化，无法开始同步。");

        var store = new SyncStateStore(plugin.StateDirectory, _logger);
        var state = store.Load();

        var limiter = new JavdbRateLimiter(
            TimeSpan.FromSeconds(config.AuthRequestMinDelaySeconds),
            TimeSpan.FromSeconds(config.AuthRequestMaxDelaySeconds),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMinDelayMs),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMaxDelayMs));

        if (state.CooldownUntilUtc is { } cooldownUntil && cooldownUntil > DateTimeOffset.UtcNow)
        {
            limiter.RestoreCooldown(cooldownUntil, state.CooldownReason);
            _logger.Warn(
                $"JavDB 账号仍处于冷却期（{state.CooldownReason}），本轮不发送任何请求，" +
                $"预计 {cooldownUntil.ToLocalTime():yyyy-MM-dd HH:mm} 恢复。");
            return new SyncReport
            {
                Aborted = true,
                AbortReason = $"JavDB 冷却中：{state.CooldownReason}"
            };
        }

        var report = new SyncReport();
        var runState = new RunState
        {
            StartedUtc = DateTimeOffset.UtcNow,
            Status = "running",
            Trigger = trigger
        };
        state.LastRun = runState;

        var deadline = DateTimeOffset.UtcNow.AddMinutes(config.MaxRunMinutes);

        using var client = new JavdbApiClient(
            config.JavdbBaseUrl,
            config.JavdbUsername,
            config.JavdbPassword,
            limiter,
            _logger,
            TimeSpan.FromMinutes(config.RateLimitCooldownMinutes),
            TimeSpan.FromMinutes(config.BannedCooldownMinutes));

        // 搜索范围：只在用户勾选的媒体库里建索引 / 搜索。
        // 配置了库但一个都解析不出来时抛配置异常 —— 静默退回全库会让「省成本」失效。
        LibraryScope scope;
        try
        {
            scope = LibraryScope.Resolve(config.SearchLibraryIds, _libraryManager, _logger);
        }
        catch (InvalidOperationException ex)
        {
            throw new JavdbConfigurationException(ex.Message);
        }

        var matcher = new EmbyMediaMatcher(_libraryManager, _logger, config.VerboseMatchingLog, scope);

        // 全库索引：懒构建 —— 第一次真正需要匹配番号时才扫库。
        // 一轮里所有清单都被指纹判定为「未变化」时，一次扫描都不做。
        // 构建失败不致命 —— 回退到逐个 SearchTerm 搜索（结果仍按标题边界校验）。
        var indexProvider = new LibraryIndexProvider(
            _libraryManager,
            _logger,
            scope,
            config.UseLibraryIndex,
            config.IndexPageSize,
            config.IndexPageDelayMs,
            CanPauseForGc);

        _logger.Info(
            $"同步启动内存基线：进程占用 {MemoryTrim.WorkingSetMb()} MB，托管堆 {MemoryTrim.ManagedHeapMb()} MB。");

        var writer = new EmbyPlaylistWriter(
            _libraryManager,
            _playlistManager,
            _userManager,
            _logger,
            config.PlaylistOwnerUser);

        try
        {
            progress?.Report(1);

            var lists = await LoadListsAsync(client, config, cancellationToken).ConfigureAwait(false);
            lists = FilterAndOrderLists(lists, config, state);

            report.ListsTotal = lists.Count;
            runState.ListsTotal = lists.Count;

            _logger.Info($"本轮待同步清单 {lists.Count} 个（来源={config.ListSource}，触发方式={trigger}）。");
            progress?.Report(5);

            if (lists.Count == 0)
            {
                runState.Status = "success";
                runState.Message = "没有符合条件的清单。";
                runState.FinishedUtc = DateTimeOffset.UtcNow;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                return report;
            }

            if (config.MergeIntoSinglePlaylist)
            {
                var mergedReport = await RunMergedAsync(
                        client,
                        writer,
                        matcher,
                        indexProvider,
                        config,
                        lists,
                        state,
                        store,
                        runState,
                        progress,
                        deadline,
                        cancellationToken)
                    .ConfigureAwait(false);

                // 合并模式内部已保存过一次状态，这里补上本轮的冷却快照（可能刚撞了 429）。
                var mergedCooldown = limiter.SnapshotCooldown();
                state.CooldownUntilUtc = mergedCooldown.UntilUtc;
                state.CooldownReason = mergedCooldown.Reason;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                return mergedReport;
            }

            var consecutiveFailures = 0;
            var index = 0;

            foreach (var list in lists)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (DateTimeOffset.UtcNow > deadline)
                {
                    report.Aborted = true;
                    report.AbortReason = $"超过单次运行上限 {config.MaxRunMinutes} 分钟，剩余清单留待下次。";
                    _logger.Warn(report.AbortReason);
                    break;
                }

                index++;
                var percent = 5 + 90d * (index - 1) / lists.Count;
                progress?.Report(percent);

                var result = await SyncSingleListAsync(
                        client,
                        writer,
                        matcher,
                        indexProvider,
                        config,
                        list,
                        state,
                        cancellationToken)
                    .ConfigureAwait(false);

                report.Details.Add(result);

                switch (result.Status)
                {
                    case "success":
                    case "dry-run":
                        report.ListsSucceeded++;
                        report.CodesTotal += result.SourceCodeCount;
                        report.CodesMatched += result.MatchedCodeCount;
                        report.ItemsAdded += result.ItemCount;
                        consecutiveFailures = 0;
                        break;
                    case "skipped":
                        report.ListsSkipped++;
                        consecutiveFailures = 0;
                        break;
                    default:
                        report.ListsFailed++;
                        consecutiveFailures++;
                        break;
                }

                // 封禁/限流/冷却：继续跑只会加重风控，立刻收工。
                if (result.Status == "failed" && IsFatal(result.Message))
                {
                    report.Aborted = true;
                    report.AbortReason = result.Message;
                    _logger.Warn($"检测到账号级风控，终止本轮：{result.Message}");
                    break;
                }

                if (consecutiveFailures >= Math.Max(1, config.AbortAfterConsecutiveFailures))
                {
                    report.Aborted = true;
                    report.AbortReason = $"连续 {consecutiveFailures} 个清单失败，提前终止本轮。";
                    _logger.Warn(report.AbortReason);
                    break;
                }

                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            }

            // 全部清单都被跳过（空清单 / 全部番号未命中）通常是「库索引没建起来」或「番号写法不对」，
            // 不报错但必须留一条显眼的警告，否则用户只会看到「同步成功，0 项」。
            if (report.ListsSucceeded == 0 &&
                report.ListsFailed == 0 &&
                report.ListsSkipped > 0)
            {
                _logger.Warn(
                    "本轮所有清单都被跳过（空清单或全部番号未命中）。如果库里确实有这些片，" +
                    "请打开「详细匹配日志」看命中情况，或检查「用全库索引匹配」是否被关闭。");
            }

            var cooldown = limiter.SnapshotCooldown();
            state.CooldownUntilUtc = cooldown.UntilUtc;
            state.CooldownReason = cooldown.Reason;

            runState.FinishedUtc = DateTimeOffset.UtcNow;
            runState.Status = report.Aborted
                ? (report.ListsFailed > 0 ? "failed" : "aborted")
                : (report.ListsFailed > 0 ? "partial" : "success");
            runState.ListsSucceeded = report.ListsSucceeded;
            runState.ListsFailed = report.ListsFailed;
            runState.ListsSkipped = report.ListsSkipped;
            runState.CodesTotal = report.CodesTotal;
            runState.CodesMatched = report.CodesMatched;
            runState.ItemsAdded = report.ItemsAdded;
            runState.Message = report.AbortReason;

            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

            progress?.Report(100);
            _logger.Info(
                $"同步结束：清单 {report.ListsSucceeded} 成功 / {report.ListsSkipped} 跳过 / {report.ListsFailed} 失败，" +
                $"番号 {report.CodesMatched}/{report.CodesTotal} 命中，加入 {report.ItemsAdded} 项" +
                (report.Aborted ? $"，提前终止：{report.AbortReason}" : "。"));

            return report;
        }
        catch (OperationCanceledException)
        {
            runState.FinishedUtc = DateTimeOffset.UtcNow;
            runState.Status = "cancelled";
            runState.Message = "任务被取消。";
            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            runState.FinishedUtc = DateTimeOffset.UtcNow;
            runState.Status = "failed";
            runState.Message = ex.Message;

            var cooldown = limiter.SnapshotCooldown();
            state.CooldownUntilUtc = cooldown.UntilUtc;
            state.CooldownReason = cooldown.Reason;

            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            // 索引（以及扫描期间的临时对象）到这里一定不再需要：
            // 显式丢掉引用再回收一次，否则 Emby 进程的内存会一直停在峰值上。
            // 有人正在播放时不阻塞进程（只做后台回收），避免一次 GC 停顿变成播放卡顿。
            var indexBuilt = indexProvider.Built;
            var canPause = indexProvider.CanPauseForGc();
            indexProvider.Release();

            if (indexBuilt)
            {
                MemoryTrim.Collect(_logger, "本轮同步结束", canPause);
            }
        }
    }

    // ── 单清单 ────────────────────────────────────────────────────────────

    private async Task<PlaylistSyncResult> SyncSingleListAsync(
        JavdbApiClient client,
        EmbyPlaylistWriter writer,
        EmbyMediaMatcher matcher,
        LibraryIndexProvider indexProvider,
        PluginConfiguration config,
        JavdbListInfo list,
        SyncState state,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        state.Playlists.TryGetValue(list.Id, out var listState);
        listState ??= new PlaylistState { ListId = list.Id };

        var playlistName = BuildPlaylistName(config, list);

        try
        {
            _logger.Info($"开始处理清单「{list.Name}」(ID:{list.Id})。");

            var content = await client
                .GetListMoviesAsync(list.Id, config.MaxPagesPerList, cancellationToken)
                .ConfigureAwait(false);

            var codes = content.Movies
                .Select(m => m.Code)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 空清单绝不覆盖 Emby：分不清「源清单被清空」和「源站返回异常」。
            if (codes.Count == 0)
            {
                return Fail(list, playlistName, stopwatch, listState, state, "源清单为空（或源站返回空结果），已跳过，不会清空对应播放列表。", isError: false);
            }

            // 达到页数上限 = 没抓全：此时既不能更新指纹（否则下次会误判「未变化」而跳过），
            // 也不能重建（否则会把没抓到的后半段从播放列表里删掉）。
            var completeFetch = content.Completed;
            if (!completeFetch)
            {
                _logger.Warn(
                    $"清单「{list.Name}」抓取到 {content.PagesFetched} 页仍未结束（上限 {config.MaxPagesPerList} 页），" +
                    "本轮按增量写入，不做重建；需要完整同步请调大「每清单最多页数」。");
            }

            var fingerprint = completeFetch
                ? SyncStateStore.ComputeFingerprint(codes)
                : string.Empty;

            var existing = writer.FindPlaylist(playlistName);

            if (config.SkipUnchangedPlaylists &&
                completeFetch &&
                existing is not null &&
                string.Equals(listState.Fingerprint, fingerprint, StringComparison.Ordinal) &&
                string.Equals(listState.LastStatus, "success", StringComparison.Ordinal))
            {
                // 刷新时间戳：否则「最久未同步优先」的排序会一直把这个清单排在最前面，
                // 每轮都先抓一遍再跳过，白白消耗源站请求。
                listState.LastSyncUtc = DateTimeOffset.UtcNow;
                listState.LastStatus = "success";
                listState.LastError = string.Empty;
                state.Playlists[list.Id] = listState;

                _logger.Info($"清单「{list.Name}」未变化（{codes.Count} 个番号），跳过。");
                return new PlaylistSyncResult
                {
                    ListId = list.Id,
                    ListName = list.Name,
                    PlaylistName = playlistName,
                    Status = "skipped",
                    SourceCodeCount = codes.Count,
                    Message = "源清单未变化",
                    Duration = stopwatch.Elapsed
                };
            }

            var matchedItems = new Dictionary<long, MediaMatch>();
            var missingCodes = new List<string>();

            var (perListMatched, perListMissing) = await MatchCodesAsync(
                    matcher,
                    indexProvider,
                    codes,
                    config,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var pair in perListMatched)
            {
                matchedItems.TryAdd(pair.Key, pair.Value);
            }

            missingCodes.AddRange(perListMissing);

            var matchedCodeCount = codes.Count - missingCodes.Count;
            _logger.Info(
                $"清单「{list.Name}」：{codes.Count} 个番号，命中 {matchedCodeCount} 个，媒体项 {matchedItems.Count} 个" +
                (missingCodes.Count > 0 ? $"，未命中示例：{string.Join(", ", missingCodes.Take(8))}" : "。"));

            if (matchedItems.Count == 0)
            {
                // 「一个都没命中」不是错误：清单里的片用户可能还没下载。
                // 记为 skipped，否则连续几个这样的清单会把整轮同步提前终止。
                return Fail(
                    list,
                    playlistName,
                    stopwatch,
                    listState,
                    state,
                    $"清单「{list.Name}」的 {codes.Count} 个番号在 Emby 中没有任何匹配，未改动播放列表。",
                    isError: false);
            }

            if (config.DryRun)
            {
                listState.ListId = list.Id;
                listState.ListName = list.Name;
                listState.CodeCount = codes.Count;
                listState.LastSyncUtc = DateTimeOffset.UtcNow;
                listState.LastStatus = "dry-run";
                listState.LastError = string.Empty;
                listState.ConsecutiveFailures = 0;
                state.Playlists[list.Id] = listState;

                return new PlaylistSyncResult
                {
                    ListId = list.Id,
                    ListName = list.Name,
                    PlaylistName = playlistName,
                    Status = "dry-run",
                    SourceCodeCount = codes.Count,
                    MatchedCodeCount = matchedCodeCount,
                    ItemCount = matchedItems.Count,
                    Message = $"演练模式：将写入 {matchedItems.Count} 项，未改动 Emby。",
                    Duration = stopwatch.Elapsed
                };
            }

            var rebuild = config.UpdateMode == PlaylistUpdateMode.Rebuild && completeFetch;

            var writeResult = await writer
                .UpsertAsync(
                    playlistName,
                    matchedItems.Keys.ToList(),
                    rebuild,
                    cancellationToken,
                    existing)
                .ConfigureAwait(false);

            listState.ListId = list.Id;
            listState.ListName = list.Name;
            listState.EmbyPlaylistId = writeResult.PlaylistId;
            if (fingerprint.Length > 0)
            {
                listState.Fingerprint = fingerprint;
            }

            listState.CodeCount = codes.Count;
            listState.LastSyncUtc = DateTimeOffset.UtcNow;
            listState.LastStatus = "success";
            listState.LastError = completeFetch ? string.Empty : "源清单超出页数上限，只同步了前部分";
            listState.ConsecutiveFailures = 0;
            state.Playlists[list.Id] = listState;

            var truncatedNote = completeFetch
                ? string.Empty
                : $"（源清单超过 {config.MaxPagesPerList} 页上限，只同步了前 {codes.Count} 部）";

            return new PlaylistSyncResult
            {
                ListId = list.Id,
                ListName = list.Name,
                PlaylistName = playlistName,
                Status = "success",
                SourceCodeCount = codes.Count,
                MatchedCodeCount = matchedCodeCount,
                ItemCount = writeResult.AddedCount,
                Message = $"已写入 {writeResult.AddedCount} 项" +
                          (missingCodes.Count > 0 ? $"，{missingCodes.Count} 个番号未在 Emby 中找到" : string.Empty) +
                          truncatedNote,
                Duration = stopwatch.Elapsed
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(list, playlistName, stopwatch, listState, state, ex.Message, isError: true);
        }
    }

    // ── 合并模式 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 把所有清单的番号合并写入一个 Emby 播放列表。
    ///
    /// 与逐清单模式的区别：单个清单抓取失败不会中断整轮（能拿到多少写多少），
    /// 但只要有任何一个清单失败，就不做「删除多余条目」这类破坏性动作 ——
    /// 合并模式下无法区分「源清单变短」和「这次没抓到」。
    /// </summary>
    private async Task<SyncReport> RunMergedAsync(
        JavdbApiClient client,
        EmbyPlaylistWriter writer,
        EmbyMediaMatcher matcher,
        LibraryIndexProvider indexProvider,
        PluginConfiguration config,
        List<JavdbListInfo> lists,
        SyncState state,
        SyncStateStore store,
        RunState runState,
        IProgress<double>? progress,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        var report = new SyncReport { ListsTotal = lists.Count };
        var allCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anyListFailed = false;
        var anyListTruncated = false;
        var index = 0;

        foreach (var list in lists)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (DateTimeOffset.UtcNow > deadline)
            {
                report.Aborted = true;
                report.AbortReason = $"超过单次运行上限 {config.MaxRunMinutes} 分钟，剩余清单留待下次。";
                anyListFailed = true;
                break;
            }

            index++;
            progress?.Report(5 + 45d * index / lists.Count);

            state.Playlists.TryGetValue(list.Id, out var listState);
            listState ??= new PlaylistState { ListId = list.Id };

            try
            {
                var content = await client
                    .GetListMoviesAsync(list.Id, config.MaxPagesPerList, cancellationToken)
                    .ConfigureAwait(false);

                var codes = content.Movies
                    .Select(m => m.Code)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (codes.Count == 0)
                {
                    report.ListsSkipped++;
                    listState.LastStatus = "skipped";
                    listState.LastError = "空清单";
                    state.Playlists[list.Id] = listState;
                    continue;
                }

                if (!content.Completed)
                {
                    anyListTruncated = true;
                    _logger.Warn(
                        $"合并模式：清单「{list.Name}」抓取到 {content.PagesFetched} 页仍未结束（上限 {config.MaxPagesPerList} 页），" +
                        "本轮结果不完整。");
                }

                foreach (var code in codes)
                {
                    allCodes.Add(code);
                }

                report.ListsSucceeded++;
                listState.ListId = list.Id;
                listState.ListName = list.Name;
                listState.CodeCount = codes.Count;
                listState.LastSyncUtc = DateTimeOffset.UtcNow;
                listState.LastStatus = "success";
                listState.LastError = string.Empty;
                listState.ConsecutiveFailures = 0;
                state.Playlists[list.Id] = listState;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.ListsFailed++;
                anyListFailed = true;
                listState.LastStatus = "failed";
                listState.LastError = ex.Message;
                listState.ConsecutiveFailures++;
                state.Playlists[list.Id] = listState;

                _logger.Warn($"合并模式：清单「{list.Name}」抓取失败：{ex.Message}");

                if (IsFatal(ex.Message))
                {
                    report.Aborted = true;
                    report.AbortReason = ex.Message;
                    break;
                }
            }
        }

        await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

        if (allCodes.Count == 0)
        {
            // 全空不等于失败：清单本来就空、或筛选后没内容，都属于「无事可做」。
            report.Aborted = report.ListsFailed > 0;
            report.AbortReason = report.AbortReason.Length > 0
                ? report.AbortReason
                : "所有清单都没有可用番号，未改动 Emby 播放列表。";

            runState.FinishedUtc = DateTimeOffset.UtcNow;
            runState.Status = report.ListsFailed > 0 ? "failed" : "skipped";
            runState.Message = report.AbortReason;
            runState.ListsSucceeded = report.ListsSucceeded;
            runState.ListsFailed = report.ListsFailed;
            runState.ListsSkipped = report.ListsSkipped;
            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

            _logger.Warn(report.AbortReason);
            return report;
        }

        _logger.Info($"合并模式：{report.ListsSucceeded} 个清单共 {allCodes.Count} 个去重番号，开始匹配 Emby。");
        progress?.Report(55);

        var matchedItems = new Dictionary<long, MediaMatch>();
        var missingCodes = new List<string>();

        var (mergedMatched, mergedMissing) = await MatchCodesAsync(
                matcher,
                indexProvider,
                allCodes.ToList(),
                config,
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var pair in mergedMatched)
        {
            matchedItems.TryAdd(pair.Key, pair.Value);
        }

        missingCodes.AddRange(mergedMissing);

        report.CodesTotal = allCodes.Count;
        report.CodesMatched = allCodes.Count - missingCodes.Count;
        progress?.Report(88);

        if (matchedItems.Count == 0)
        {
            report.Aborted = true;
            report.AbortReason = $"{allCodes.Count} 个番号在 Emby 中没有任何匹配，未改动播放列表。";
            runState.FinishedUtc = DateTimeOffset.UtcNow;
            runState.Status = "failed";
            runState.Message = report.AbortReason;
            runState.CodesTotal = report.CodesTotal;
            runState.CodesMatched = 0;
            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            _logger.Warn(report.AbortReason);
            return report;
        }

        var playlistName = SanitizeName(config.MergedPlaylistName, "JavDB 收藏清单");

        if (config.DryRun)
        {
            report.Details.Add(new PlaylistSyncResult
            {
                ListId = "merged",
                ListName = playlistName,
                PlaylistName = playlistName,
                Status = "dry-run",
                SourceCodeCount = allCodes.Count,
                MatchedCodeCount = report.CodesMatched,
                ItemCount = matchedItems.Count,
                Message = $"演练模式：将写入 {matchedItems.Count} 项，未改动 Emby。"
            });
        }
        else
        {
            // 有清单失败或没抓全时不重建：否则会把「这次没拿到的部分」从播放列表里删掉。
            var rebuild = config.UpdateMode == PlaylistUpdateMode.Rebuild && !anyListFailed && !anyListTruncated;
            if (config.UpdateMode == PlaylistUpdateMode.Rebuild && anyListFailed)
            {
                _logger.Warn("合并模式：本轮有清单抓取失败，降级为增量写入，避免删除未抓到的条目。");
            }
            else if (config.UpdateMode == PlaylistUpdateMode.Rebuild && anyListTruncated)
            {
                _logger.Warn("合并模式：本轮有清单超出页数上限（结果不完整），降级为增量写入。");
            }

            var writeResult = await writer
                .UpsertAsync(playlistName, matchedItems.Keys.ToList(), rebuild, cancellationToken)
                .ConfigureAwait(false);

            report.ItemsAdded = writeResult.AddedCount;

            // 只标记本轮真正参与合并的清单，避免把未参与（被过滤/超上限）的清单也指向这个播放列表。
            foreach (var list in lists)
            {
                if (state.Playlists.TryGetValue(list.Id, out var listState) &&
                    listState.LastStatus is "success" or "skipped")
                {
                    listState.EmbyPlaylistId = writeResult.PlaylistId;
                }
            }

            report.Details.Add(new PlaylistSyncResult
            {
                ListId = "merged",
                ListName = playlistName,
                PlaylistName = playlistName,
                Status = "success",
                SourceCodeCount = allCodes.Count,
                MatchedCodeCount = report.CodesMatched,
                ItemCount = writeResult.AddedCount,
                Message = $"合并写入 {writeResult.AddedCount} 项，{missingCodes.Count} 个番号未在 Emby 中找到。"
            });
        }

        runState.FinishedUtc = DateTimeOffset.UtcNow;
        runState.Status = report.ListsFailed > 0 || anyListTruncated ? "partial" : "success";
        runState.ListsSucceeded = report.ListsSucceeded;
        runState.ListsFailed = report.ListsFailed;
        runState.ListsSkipped = report.ListsSkipped;
        runState.CodesTotal = report.CodesTotal;
        runState.CodesMatched = report.CodesMatched;
        runState.ItemsAdded = report.ItemsAdded;
        runState.Message = report.AbortReason;

        await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
        progress?.Report(100);

        _logger.Info(
            $"合并模式结束：清单 {report.ListsSucceeded} 成功 / {report.ListsSkipped} 跳过 / {report.ListsFailed} 失败，" +
            $"番号 {report.CodesMatched}/{report.CodesTotal} 命中，写入 {report.ItemsAdded} 项。");

        return report;
    }

    // ── 清单发现 ──────────────────────────────────────────────────────────

    private async Task<List<JavdbListInfo>> LoadListsAsync(
        JavdbApiClient client,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var lists = new List<JavdbListInfo>();

        if (config.ListSource is JavdbListSource.Collected or JavdbListSource.Both)
        {
            lists.AddRange(await client.GetCollectedListsAsync(cancellationToken).ConfigureAwait(false));
        }

        if (config.ListSource is JavdbListSource.Mine or JavdbListSource.Both)
        {
            lists.AddRange(await client.GetMyListsAsync(cancellationToken).ConfigureAwait(false));
        }

        // ManualListIds 在非 Manual 模式下作为补充：允许临时追加一两个清单。
        foreach (var id in SplitTokens(config.ManualListIds))
        {
            if (!lists.Any(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                lists.Add(new JavdbListInfo(id, id, 0, string.Empty, "manual", false));
            }
        }

        // 同一清单可能既在「收藏」又在「我的」，按 ID 去重（保留先出现的名字）。
        return lists
            .GroupBy(l => l.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private List<JavdbListInfo> FilterAndOrderLists(
        List<JavdbListInfo> lists,
        PluginConfiguration config,
        SyncState state)
    {
        var includeIds = new HashSet<string>(SplitTokens(config.IncludeListIds), StringComparer.OrdinalIgnoreCase);
        var excludeIds = new HashSet<string>(SplitTokens(config.ExcludeListIds), StringComparer.OrdinalIgnoreCase);
        var includeKeywords = SplitTokens(config.IncludeNameKeywords);
        var excludeKeywords = SplitTokens(config.ExcludeNameKeywords);

        var filtered = lists.Where(list =>
        {
            if (excludeIds.Contains(list.Id))
            {
                return false;
            }

            if (includeIds.Count > 0 && !includeIds.Contains(list.Id))
            {
                return false;
            }

            if (includeKeywords.Count > 0 &&
                !includeKeywords.Any(k => list.Name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (excludeKeywords.Any(k => list.Name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return true;
        });

        // 最久未同步的排前面：MaxListsPerRun 截断时能轮转到所有清单，而不是永远只跑前 N 个。
        var ordered = filtered
            .OrderBy(list => state.Playlists.TryGetValue(list.Id, out var s)
                ? s.LastSyncUtc ?? DateTimeOffset.MinValue
                : DateTimeOffset.MinValue)
            .ThenBy(list => list.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count > config.MaxListsPerRun)
        {
            _logger.Info($"符合条件的清单 {ordered.Count} 个，本轮到上限 {config.MaxListsPerRun} 个。");
            ordered = ordered.Take(config.MaxListsPerRun).ToList();
        }

        return ordered;
    }

    // ── 工具 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 批量匹配番号。
    ///
    /// 优先走全库索引（纯内存查表，不受 Emby 分词影响）；
    /// 索引不可用时回退到逐条 SearchTerm 搜索，此时按配置并发（本地查询）。
    /// JavDB 侧无论并发多少都走同一个串行限流器，不受这里影响。
    /// </summary>
    private static async Task<(Dictionary<long, MediaMatch> Matched, List<string> Missing)> MatchCodesAsync(
        EmbyMediaMatcher matcher,
        LibraryIndexProvider indexProvider,
        IReadOnlyList<string> codes,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var matched = new Dictionary<long, MediaMatch>();
        var missing = new List<string>();

        if (codes.Count == 0)
        {
            return (matched, missing);
        }

        // 懒构建：第一个需要匹配的清单才会真的扫库。
        var libraryIndex = indexProvider.Get(cancellationToken);

        // ── 索引模式：O(1) 查表，串行即可 ──
        if (libraryIndex is not null)
        {
            foreach (var code in codes)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var matches = libraryIndex.Match(code, config.MatchMultipleVersions);
                if (matches.Count == 0)
                {
                    missing.Add(code);
                    continue;
                }

                foreach (var match in matches)
                {
                    // 索引只带 InternalId（不持有 BaseItem），这里换成统一的 MediaMatch。
                    matched.TryAdd(
                        match.InternalId,
                        new MediaMatch(match.InternalId, string.Empty, match.Score, match.MatchedField));
                }
            }

            return (matched, missing);
        }

        // ── 回退模式：逐条搜索 ──
        var concurrency = Math.Clamp(config.EmbySearchConcurrency, 1, 16);

        if (concurrency == 1)
        {
            foreach (var code in codes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matches = matcher.Match(code, config.MatchMultipleVersions, cancellationToken);
                if (matches.Count == 0)
                {
                    missing.Add(code);
                    continue;
                }

                foreach (var match in matches)
                {
                    matched.TryAdd(match.InternalId, match);
                }
            }

            return (matched, missing);
        }

        var semaphore = new SemaphoreSlim(concurrency);
        var syncRoot = new object();

        var tasks = codes.Select(async code =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var matches = await Task
                    .Run(() => matcher.Match(code, config.MatchMultipleVersions, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);

                lock (syncRoot)
                {
                    if (matches.Count == 0)
                    {
                        missing.Add(code);
                        return;
                    }

                    foreach (var match in matches)
                    {
                        matched.TryAdd(match.InternalId, match);
                    }
                }
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        semaphore.Dispose();

        return (matched, missing);
    }

    private PlaylistSyncResult Fail(
        JavdbListInfo list,
        string playlistName,
        Stopwatch stopwatch,
        PlaylistState listState,
        SyncState state,
        string message,
        bool isError)
    {
        listState.ListId = list.Id;
        listState.ListName = list.Name;
        listState.LastSyncUtc = DateTimeOffset.UtcNow;
        listState.LastStatus = isError ? "failed" : "skipped";
        listState.LastError = message;
        listState.ConsecutiveFailures = isError ? listState.ConsecutiveFailures + 1 : 0;
        state.Playlists[list.Id] = listState;

        if (isError)
        {
            _logger.Warn($"清单「{list.Name}」处理失败：{message}");
        }
        else
        {
            _logger.Info($"清单「{list.Name}」已跳过：{message}");
        }

        return new PlaylistSyncResult
        {
            ListId = list.Id,
            ListName = list.Name,
            PlaylistName = playlistName,
            Status = isError ? "failed" : "skipped",
            Message = message,
            Duration = stopwatch.Elapsed
        };
    }

    private static string BuildPlaylistName(PluginConfiguration config, JavdbListInfo list)
    {
        var template = string.IsNullOrWhiteSpace(config.PlaylistNameTemplate)
            ? "{name} [JavDB:{id}]"
            : config.PlaylistNameTemplate;

        var name = template
            .Replace("{name}", list.Name, StringComparison.Ordinal)
            .Replace("{id}", list.Id, StringComparison.Ordinal)
            .Replace("{count}", list.MovieCount.ToString(), StringComparison.Ordinal);

        return SanitizeName(name, $"JavDB_{list.Id}");
    }

    /// <summary>去掉文件名非法字符并限制长度；Emby 的播放列表名最终会落到文件系统。</summary>
    private static string SanitizeName(string rawName, string fallback)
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

    /// <summary>
    /// 当前是否允许为了回收内存阻塞整个进程（停下所有线程做 LOH 压缩）。
    ///
    /// 有人正在播放且未暂停时返回 false —— 一次 0.5-3 秒的 Stop-The-World 会让播放端卡一下，
    /// 而内存晚一点回收没有任何代价，后台 GC 照样会回收死对象。
    /// </summary>
    private bool CanPauseForGc()
    {
        try
        {
            // ISessionManager 在本版 SDK 里只有 Sessions 属性（没有 GetSessions()）。
            var sessions = _sessionManager.Sessions;
            if (sessions is null)
            {
                return true;
            }

            foreach (var session in sessions)
            {
                if (session?.NowPlayingItem is not null && session.PlayState is { IsPaused: false })
                {
                    _logger.Info($"检测到「{session.UserName}」正在播放，本轮内存回收改为非阻塞模式。");
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Debug($"读取会话状态失败（按空闲处理）：{ex.Message}");
            return true;
        }
    }

    private static bool IsFatal(string message)
    {
        return message.Contains("封禁", StringComparison.Ordinal)
               || message.Contains("冷却", StringComparison.Ordinal)
               || message.Contains("限流", StringComparison.Ordinal)
               || message.Contains("登录", StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> SplitTokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        return value
            .Split(new[] { ',', '，', ';', '；', '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim())
            .Where(token => token.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
