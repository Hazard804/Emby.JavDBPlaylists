using System;
using System.Collections.Generic;
using System.Linq;
using Emby.JavDBPlaylists.MultiUser;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// 设置播放列表的可见范围。
///
/// Emby 4.8 起播放列表默认私有（创建者可见），可以「Make Public」或共享给指定用户。
/// 底层是 items 表的 shares 记录（ItemId / UserId / ShareLevel）+ 条目的 IsPublic 标记，
/// 这里两条路一起走：先调 Emby 自己的 MakePublic / MakePrivate（它会处理缓存与权限），
/// 再显式重写 share 行，保证「切换到私有」时旧共享不会残留。
/// </summary>
public sealed class PlaylistVisibilityService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IItemRepository? _itemRepository;
    private readonly ILogger _logger;

    public PlaylistVisibilityService(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IItemRepository? itemRepository,
        ILogger logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _itemRepository = itemRepository;
        _logger = logger;
    }

    /// <summary>把可见范围落到一个已经存在的播放列表上。</summary>
    public void Apply(
        long playlistInternalId,
        User owner,
        PlaylistVisibility visibility,
        IReadOnlyCollection<string> sharedUserIds)
    {
        if (playlistInternalId <= 0)
        {
            // 不能静默返回：调用方拿到的是「创建成功」，用户以为什么都设置好了，
            // 实际可见范围一项都没落地（Emby 会按默认的「仅归属用户」处理）。
            _logger.Warn(
                "跳过可见范围设置：播放列表的内部 ID 无效。" +
                "通常是创建后没能从 Emby 读回 InternalId —— 请在 Emby 里手工核对该播放列表的共享设置。");
            return;
        }

        var item = _libraryManager.GetItemById(playlistInternalId);
        if (item is not Playlist playlist)
        {
            _logger.Warn($"设置可见范围失败：找不到 InternalId={playlistInternalId} 的播放列表。");
            return;
        }

        var desired = new Dictionary<long, UserItemShareLevel>();

        // 归属用户永远保留管理权限；否则重建时他自己都删不掉。
        desired[owner.InternalId] = UserItemShareLevel.ManageDelete;

        var sharedUsers = ResolveSharedUsers(sharedUserIds, owner);

        if (visibility == PlaylistVisibility.Public)
        {
            foreach (var user in EnumerateActiveUsers())
            {
                // 归属用户已经是 ManageDelete，不能被公开共享降级成 Read（否则他删不掉自己的列表）。
                if (!desired.ContainsKey(user.InternalId))
                {
                    desired[user.InternalId] = UserItemShareLevel.Read;
                }
            }
        }
        else if (visibility == PlaylistVisibility.Shared)
        {
            foreach (var user in sharedUsers)
            {
                if (!desired.ContainsKey(user.InternalId))
                {
                    desired[user.InternalId] = UserItemShareLevel.Read;
                }
            }
        }

        // ① Emby 自己的公开/私有切换（处理 IsPublic 与内部状态）。
        // 已经是目标状态时不必再调：部分用户没有「允许共享个人内容」权限，调用只会白报一条告警。
        try
        {
            var currentlyPublic = item.IsPublic;
            if (visibility == PlaylistVisibility.Public && !currentlyPublic)
            {
                _libraryManager.MakePublic(item, owner);
            }
            else if (visibility != PlaylistVisibility.Public && currentlyPublic)
            {
                _libraryManager.MakePrivate(item, owner);
            }
        }
        catch (Exception ex)
        {
            // 归属用户没有「允许共享个人内容」权限时会失败 —— 不阻止写入，继续手工维护 share 行。
            _logger.Warn(
                $"调用 Emby 的{(visibility == PlaylistVisibility.Public ? "公开" : "私有")}切换失败" +
                $"（通常是用户「{owner.Name}」未开启「允许共享个人内容」权限）：{ex.Message}");

            if (visibility != PlaylistVisibility.Public && _itemRepository is null)
            {
                // 这条组合最难受：切换私有失败 + 又不能删 share 行 = 旧共享会一直留着。
                _logger.Warn(
                    "并且条目仓储不可用，本插件无法清理旧的共享关系：" +
                    "请在 Emby 的「管理协作」里手工移除该播放列表对其他用户的共享。");
            }
        }

        // ② 清掉旧的、非归属用户的共享，再写入本次期望的集合。
        RemoveNonOwnerShares(playlistInternalId, owner.InternalId, desired);

        try
        {
            var shares = desired
                .Select(pair => new UserItemShare
                {
                    ItemId = playlistInternalId,
                    UserId = pair.Key,
                    ShareLevel = pair.Value
                })
                .ToArray();

            _libraryManager.SaveUserItemShares(shares);
        }
        catch (Exception ex)
        {
            _logger.Warn($"写入播放列表共享关系失败（{playlist.Name}）：{ex.Message}");
            return;
        }

        // ③ IsPublic 落库：新版 Emby 的「公开」就是看这个标记。
        try
        {
            var shouldBePublic = visibility == PlaylistVisibility.Public;
            if (playlist.IsPublic != shouldBePublic)
            {
                playlist.IsPublic = shouldBePublic;
                playlist.UpdateToRepository(ItemUpdateType.MetadataEdit);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"更新播放列表公开标记失败（{playlist.Name}）：{ex.Message}");
        }

        var audience = visibility switch
        {
            PlaylistVisibility.Public => "所有用户",
            PlaylistVisibility.Shared =>
                $"指定 {sharedUsers.Count} 个用户" +
                (sharedUsers.Count > 0 ? $"（{string.Join("、", sharedUsers.Select(u => u.Name))}）" : string.Empty),
            _ => "仅归属用户自己"
        };

        VerifyFinalShares(playlistInternalId, owner.InternalId, desired);

        _logger.Info($"播放列表「{playlist.Name}」可见范围：{audience}。");
    }

    /// <summary>写完再读一遍：能看到「还有谁不该有权限」比事后猜要省事得多。</summary>
    private void VerifyFinalShares(
        long playlistInternalId,
        long ownerInternalId,
        IReadOnlyDictionary<long, UserItemShareLevel> desired)
    {
        if (_itemRepository is null)
        {
            return;
        }

        try
        {
            var final = _itemRepository.GetUserItemShares(
                new UserItemShareQuery { ItemIds = new[] { playlistInternalId } },
                CancellationToken.None);

            if (final is null)
            {
                return;
            }

            var unexpected = final
                .Where(s => s.UserId != ownerInternalId &&
                            !desired.ContainsKey(s.UserId) &&
                            s.ShareLevel.HasValue &&
                            s.ShareLevel.Value != UserItemShareLevel.None)
                .Select(s => s.UserId.ToString())
                .ToList();

            if (unexpected.Count > 0)
            {
                _logger.Warn(
                    $"播放列表共享关系里仍有 {unexpected.Count} 个未预期的用户（{string.Join(",", unexpected)}）；" +
                    "如果这是从「共享」切回「私有」，请检查 Emby 版本是否限制了删除共享记录。");
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"读回播放列表共享关系失败：{ex.Message}");
        }
    }

    private IReadOnlyList<User> ResolveSharedUsers(IReadOnlyCollection<string>? sharedUserIds, User owner)
    {
        var result = new List<User>();
        if (sharedUserIds is null || sharedUserIds.Count == 0)
        {
            return result;
        }

        foreach (var raw in sharedUserIds)
        {
            var normalized = UserPlaylistProfile.NormalizeUserId(raw);
            if (normalized.Length == 0 || normalized == owner.Id.ToString("N"))
            {
                continue;
            }

            var user = _userManager.GetUserById(Guid.Parse(normalized));
            if (user is null)
            {
                _logger.Warn($"共享目标用户不存在（{raw}），已忽略。");
                continue;
            }

            if (user.InternalId != owner.InternalId &&
                !result.Any(u => u.InternalId == user.InternalId))
            {
                result.Add(user);
            }
        }

        return result;
    }

    private IEnumerable<User> EnumerateActiveUsers()
    {
        try
        {
            return _userManager
                .GetUserList(new MediaBrowser.Model.Querying.UserQuery())
                .Where(u => u is not null && u.Policy?.IsDisabled != true)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.Debug($"枚举用户失败，公开范围仅依赖 IsPublic 标记：{ex.Message}");
            return Array.Empty<User>();
        }
    }

    private void RemoveNonOwnerShares(
        long playlistInternalId,
        long ownerInternalId,
        IReadOnlyDictionary<long, UserItemShareLevel> desired)
    {
        // 只有 IItemRepository 能读写原始 share 行；拿不到它就只能依赖 Emby 的 MakePrivate。
        if (_itemRepository is null)
        {
            _logger.Warn(
                "条目仓储不可用：无法删除旧的共享关系。切回「私有」只能依赖 Emby 的 MakePrivate，" +
                "若该列表仍被其他用户看到，请到 Emby 的「管理协作」里手工移除共享。");
            return;
        }

        UserItemShare[] current;
        try
        {
            current = _itemRepository.GetUserItemShares(
                          new UserItemShareQuery { ItemIds = new[] { playlistInternalId } },
                          CancellationToken.None)
                      ?? Array.Empty<UserItemShare>();
        }
        catch (Exception ex)
        {
            _logger.Debug($"读取播放列表共享关系失败（跳过清理）：{ex.Message}");
            return;
        }

        var stale = current
            .Where(s => s.UserId != ownerInternalId && !desired.ContainsKey(s.UserId))
            .ToList();

        if (stale.Count == 0)
        {
            return;
        }

        // maxShareLevel 以下的记录会被移除；归属用户的 ManageDelete 高于 Write，不会被动到。
        try
        {
            _itemRepository.DeleteUserItemShares(playlistInternalId, UserItemShareLevel.Write);
        }
        catch (Exception ex)
        {
            _logger.Debug($"删除旧的共享关系失败，回退为写入 None：{ex.Message}");

            // 兜底：把访问级别降为 None（Emby 读到 None 视为无权限）。
            try
            {
                _libraryManager.SaveUserItemShares(stale
                    .Select(s => new UserItemShare
                    {
                        ItemId = playlistInternalId,
                        UserId = s.UserId,
                        ShareLevel = UserItemShareLevel.None
                    })
                    .ToArray());
            }
            catch (Exception inner)
            {
                _logger.Warn($"撤销旧的播放列表共享失败：{inner.Message}");
            }
        }
    }
}
