using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>一次播放列表写入的结果。</summary>
public sealed class PlaylistWriteResult
{
    public PlaylistWriteResult(
        string playlistId,
        string playlistName,
        long internalId,
        int requestedCount,
        int addedCount,
        bool rebuilt)
    {
        PlaylistId = playlistId;
        PlaylistName = playlistName;
        InternalId = internalId;
        RequestedCount = requestedCount;
        AddedCount = addedCount;
        Rebuilt = rebuilt;
    }

    public string PlaylistId { get; }

    public string PlaylistName { get; }

    /// <summary>Emby 内部 ID：设置可见范围、追加条目都要用它。</summary>
    public long InternalId { get; }

    /// <summary>本次希望存在于列表里的条目数。</summary>
    public int RequestedCount { get; }

    /// <summary>
    /// 本轮提交的条目数：重建模式下等于 Emby 实际加入数；
    /// 增量模式下是提交数（Emby 内部会去重，实际新增可能更少）。
    /// </summary>
    public int AddedCount { get; }

    public bool Rebuilt { get; }
}

/// <summary>已存在的播放列表摘要。</summary>
public sealed class ExistingPlaylist
{
    public ExistingPlaylist(string id, string name, long internalId)
    {
        Id = id;
        Name = name;
        InternalId = internalId;
    }

    public string Id { get; }

    public string Name { get; }

    public long InternalId { get; }
}

/// <summary>
/// 用 Emby 的内部服务写播放列表（不经过 HTTP，不需要 API Key）。
///
/// 两种模式：
/// - <b>Incremental（默认）</b>：只追加，不动已有条目。Emby 内部会去重，但顺序变成「旧 + 新」。
/// - <b>Rebuild</b>：删除同名列表后按源顺序重建。顺序正确、幂等，代价是删除与创建之间有一个窗口期。
/// </summary>
public sealed class EmbyPlaylistWriter
{
    private static readonly string[] PlaylistItemTypes = { "Playlist" };

    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly IUserManager _userManager;
    private readonly ILogger _logger;
    private readonly string _ownerUser;

    /// <summary>播放列表清单缓存：一轮同步里清单数量可能几十个，每次都全库查一遍太浪费。</summary>
    private readonly object _cacheSync = new();
    private List<ExistingPlaylist>? _cache;

    public EmbyPlaylistWriter(
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        IUserManager userManager,
        ILogger logger,
        string ownerUser)
    {
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
        _userManager = userManager;
        _logger = logger;
        _ownerUser = ownerUser ?? string.Empty;
    }

    /// <summary>列出库里所有播放列表（进程内缓存，创建/删除后同步更新）。</summary>
    public IReadOnlyList<ExistingPlaylist> ListPlaylists()
    {
        lock (_cacheSync)
        {
            return _cache ??= QueryPlaylists();
        }
    }

    private List<ExistingPlaylist> QueryPlaylists()
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = PlaylistItemTypes,
            Recursive = true
        });

        return (items ?? Array.Empty<BaseItem>())
            .OfType<Playlist>()
            .Select(p => new ExistingPlaylist(
                p.Id.ToString("N"),
                p.Name ?? string.Empty,
                p.InternalId))
            .ToList();
    }

    /// <summary>
    /// 创建或更新播放列表。
    /// </summary>
    /// <param name="name">播放列表名称。</param>
    /// <param name="itemIds">Emby 媒体项的 InternalId。</param>
    /// <param name="rebuild">true = 删除重建；false = 只追加。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <param name="knownExisting">调用方已经查过的同名列表，避免重复全库查询。</param>
    public async Task<PlaylistWriteResult> UpsertAsync(
        string name,
        IReadOnlyList<long> itemIds,
        bool rebuild,
        CancellationToken cancellationToken,
        ExistingPlaylist? knownExisting = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("播放列表名称不能为空。", nameof(name));
        }

        if (itemIds.Count == 0)
        {
            throw new ArgumentException("没有可写入的媒体项。", nameof(itemIds));
        }

        var owner = ResolveOwner();
        var existing = knownExisting ?? FindPlaylist(name);

        if (existing is not null && rebuild)
        {
            _logger.Info($"删除旧播放列表「{name}」后重建。");
            DeletePlaylist(existing);

            // Emby 删除是异步落库的，立刻用同名创建偶发命中「名称已存在」。
            await Task.Delay(TimeSpan.FromMilliseconds(800), cancellationToken).ConfigureAwait(false);
            existing = null;
        }

        var distinctIds = itemIds.Distinct().ToArray();

        if (existing is null)
        {
            PlaylistWriteResult? outcome = null;

            // 删除后立刻同名创建时，Emby 偶发还认为旧名字存在（删除是异步落库的）。
            // 重试一次比让整轮同步失败划算。
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    var request = new PlaylistCreationRequest
                    {
                        Name = name,
                        ItemIdList = distinctIds,
                        User = owner,
                        MediaType = "Video",
                        IsPublic = false
                    };

                    var result = await _playlistManager.CreatePlaylist(request).ConfigureAwait(false);
                    if (result is null || string.IsNullOrWhiteSpace(result.Id))
                    {
                        throw new InvalidOperationException($"Emby 未能创建播放列表「{name}」。");
                    }

                    var internalId = 0L;
                    try
                    {
                        internalId = _libraryManager.GetInternalId(result.Id);

                        // 拿不到 InternalId 时可见范围会整个失效（Apply 只能静默跳过），
                        // 所以多试一条路：把 result.Id 当 GUID 再查一次实体。
                        if (internalId <= 0 && Guid.TryParse(result.Id, out var createdId))
                        {
                            internalId = _libraryManager.GetItemById(createdId)?.InternalId ?? 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug($"读取新播放列表的 InternalId 失败：{ex.Message}");
                    }

                    if (internalId <= 0)
                    {
                        _logger.Warn(
                            $"播放列表「{name}」创建成功但读不回 InternalId：" +
                            "本轮的可见范围设置会跳过，请在 Emby 里手工核对共享设置。");
                    }

                    outcome = new PlaylistWriteResult(
                        result.Id,
                        name,
                        internalId,
                        distinctIds.Length,
                        result.ItemAddedCount,
                        true);
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt == 1)
                {
                    _logger.Warn($"创建播放列表「{name}」失败，1.2 秒后重试一次：{ex.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(1200), cancellationToken).ConfigureAwait(false);
                }
            }

            if (outcome is null)
            {
                throw new InvalidOperationException($"Emby 未能创建播放列表「{name}」。");
            }

            lock (_cacheSync)
            {
                _cache?.Add(new ExistingPlaylist(outcome.PlaylistId, name, outcome.InternalId));
            }

            _logger.Info($"已创建播放列表「{name}」，加入 {outcome.AddedCount} 项。");
            return outcome;
        }

        // 增量：Emby 内部会按 item id 去重，重复调用不会产生重复条目。
        await Task.Run(
                () => _playlistManager.AddToPlaylist(existing.InternalId, distinctIds, owner),
                cancellationToken)
            .ConfigureAwait(false);

        _logger.Info($"已向播放列表「{name}」提交 {distinctIds.Length} 项（增量模式，已有条目保持不变）。");
        return new PlaylistWriteResult(
            existing.Id,
            name,
            existing.InternalId,
            distinctIds.Length,
            distinctIds.Length,
            false);
    }

    /// <summary>
    /// 按 Emby 播放列表 ID 精确查找。
    ///
    /// ID 的写法在不同来源里不一致：我们自己存的是 <c>Guid.ToString("N")</c>（无连字符），
    /// 而 <c>PlaylistCreationResult.Id</c> 由 Emby 拼装，格式取决于服务器实现（可能是 "D" 带连字符）。
    /// 比较前统一去掉分隔符并忽略大小写，否则这条「按 ID 找回旧列表」的路径会静默失效 ——
    /// 后果是用户在 Emby 里给播放列表改过名之后，插件按 ID 找不到、按名字也找不到，
    /// 于是又重建出一个重复列表。
    /// </summary>
    public ExistingPlaylist? FindPlaylistById(string? playlistId)
    {
        var normalized = NormalizeId(playlistId);
        if (normalized.Length == 0)
        {
            return null;
        }

        return ListPlaylists()
            .FirstOrDefault(p => string.Equals(NormalizeId(p.Id), normalized, StringComparison.Ordinal));
    }

    /// <summary>把播放列表 ID 归一成「无分隔符小写」形式，用于跨格式比较。</summary>
    private static string NormalizeId(string? value) =>
        (value ?? string.Empty).Trim().Replace("-", string.Empty).ToLowerInvariant();

    /// <summary>
    /// 名称变了就改名（用户改名、或换了名称模板）。
    /// 播放列表名最终会落到 m3u 文件名，改名由 Emby 自己处理目录迁移。
    /// </summary>
    public void EnsureName(ExistingPlaylist playlist, string expectedName)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(expectedName))
        {
            return;
        }

        if (string.Equals(playlist.Name, expectedName, StringComparison.Ordinal))
        {
            return;
        }

        var item = _libraryManager.GetItemById(playlist.InternalId);
        if (item is null)
        {
            return;
        }

        try
        {
            _logger.Info($"播放列表「{playlist.Name}」改名为「{expectedName}」。");
            item.Name = expectedName;
            item.UpdateToRepository(ItemUpdateType.MetadataEdit);

            lock (_cacheSync)
            {
                var index = _cache?.FindIndex(p => p.InternalId == playlist.InternalId) ?? -1;
                if (index >= 0)
                {
                    _cache![index] = new ExistingPlaylist(playlist.Id, expectedName, playlist.InternalId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"播放列表改名失败（{playlist.Name} → {expectedName}）：{ex.Message}");
        }
    }

    /// <summary>按名称精确查找播放列表（忽略大小写）。</summary>
    public ExistingPlaylist? FindPlaylist(string name)
    {
        var normalized = (name ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return null;
        }

        return ListPlaylists()
            .FirstOrDefault(p => string.Equals(p.Name, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private void DeletePlaylist(ExistingPlaylist playlist)
    {
        try
        {
            _libraryManager.DeleteItems(new[] { playlist.InternalId });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"删除播放列表「{playlist.Name}」失败：{ex.Message}",
                ex);
        }

        lock (_cacheSync)
        {
            _cache?.RemoveAll(p => p.InternalId == playlist.InternalId);
        }
    }

    private User ResolveOwner()
    {
        var configured = _ownerUser.Trim();
        if (configured.Length > 0)
        {
            // 先用 IUserManager 的精确查询，避免每次都把整表拉出来。
            if (Guid.TryParse(configured, out var userId))
            {
                var byId = _userManager.GetUserById(userId);
                if (byId is not null)
                {
                    return byId;
                }
            }

            var byName = _userManager.GetUserByName(configured);
            if (byName is not null)
            {
                return byName;
            }

            _logger.Warn($"配置的播放列表归属用户「{configured}」不存在，回退到第一个管理员。");
        }

#pragma warning disable CS0618 // IUserManager.Users 在 4.9 已标记过时，但它是 4.9 唯一可用的整表入口。
        var users = _userManager.Users.ToList();
#pragma warning restore CS0618

        if (users.Count == 0)
        {
            throw new InvalidOperationException("Emby 中没有任何用户，无法创建播放列表。");
        }

        return users.FirstOrDefault(u => u.Policy?.IsAdministrator == true) ?? users[0];
    }
}
