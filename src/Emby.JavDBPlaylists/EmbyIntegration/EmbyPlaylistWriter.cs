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
        int requestedCount,
        int addedCount,
        bool rebuilt)
    {
        PlaylistId = playlistId;
        PlaylistName = playlistName;
        RequestedCount = requestedCount;
        AddedCount = addedCount;
        Rebuilt = rebuilt;
    }

    public string PlaylistId { get; }

    public string PlaylistName { get; }

    /// <summary>本次希望存在于列表里的条目数。</summary>
    public int RequestedCount { get; }

    /// <summary>实际新增的条目数（重建模式下等于 RequestedCount）。</summary>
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
/// - Rebuild：删除同名列表后按源顺序重建。顺序正确、幂等，是默认值。
/// - Incremental：只追加，不动已有条目。Emby 内部会去重，但顺序变成「旧 + 新」。
/// </summary>
public sealed class EmbyPlaylistWriter
{
    private static readonly string[] PlaylistItemTypes = { "Playlist" };

    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly IUserManager _userManager;
    private readonly ILogger _logger;
    private readonly string _ownerUser;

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

    /// <summary>列出库里所有播放列表。</summary>
    public IReadOnlyList<ExistingPlaylist> ListPlaylists()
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

            _logger.Info($"已创建播放列表「{name}」，加入 {result.ItemAddedCount} 项。");
            return new PlaylistWriteResult(result.Id, name, distinctIds.Length, result.ItemAddedCount, true);
        }

        // 增量：Emby 内部会按 item id 去重，重复调用不会产生重复条目。
        await Task.Run(
                () => _playlistManager.AddToPlaylist(existing.InternalId, distinctIds, owner),
                cancellationToken)
            .ConfigureAwait(false);

        _logger.Info($"已向播放列表「{name}」追加 {distinctIds.Length} 项（增量模式，已有条目保持不变）。");
        return new PlaylistWriteResult(existing.Id, name, distinctIds.Length, distinctIds.Length, false);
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
    }

    private User ResolveOwner()
    {
#pragma warning disable CS0618 // IUserManager.Users 在 4.9 已标记过时，但它是 4.9 唯一可用的整表入口。
        var users = _userManager.Users.ToList();
#pragma warning restore CS0618
        if (users.Count == 0)
        {
            throw new InvalidOperationException("Emby 中没有任何用户，无法创建播放列表。");
        }

        var configured = _ownerUser.Trim();
        if (configured.Length > 0)
        {
            if (Guid.TryParse(configured, out var userId))
            {
                var byId = users.FirstOrDefault(u => u.Id == userId);
                if (byId is not null)
                {
                    return byId;
                }
            }

            var byName = users.FirstOrDefault(u =>
                string.Equals(u.Name, configured, StringComparison.OrdinalIgnoreCase));

            if (byName is not null)
            {
                return byName;
            }

            _logger.Warn($"配置的播放列表归属用户「{configured}」不存在，回退到第一个管理员。");
        }

        return users.FirstOrDefault(u => u.Policy?.IsAdministrator == true) ?? users[0];
    }
}
