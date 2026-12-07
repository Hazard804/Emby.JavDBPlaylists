using System;
using System.Collections.Generic;

namespace Emby.JavDBPlaylists.MultiUser;

/// <summary>
/// 「谁能改谁」的唯一判定点。
///
/// 规则（刻意做成纯函数，方便单测，也方便以后加角色）：
/// - 管理员：可以读写自己的、他人的配置，可以改可见范围；
/// - 普通用户：只能读写自己那一份，且只能改「账号 / 开关 / 名称模板」，
///   可见范围永远由管理员决定 —— 否则用户可以自己把片单设成公开。
/// - 管理员关闭「允许普通用户自助配置」后，普通用户只能看，不能改。
/// </summary>
public static class ProfileAccess
{
    public static bool IsSelf(string actorUserId, string targetUserId) =>
        !string.IsNullOrEmpty(actorUserId) &&
        string.Equals(
            UserPlaylistProfile.NormalizeUserId(actorUserId),
            UserPlaylistProfile.NormalizeUserId(targetUserId),
            StringComparison.Ordinal);

    public static bool CanRead(bool actorIsAdmin, bool actorIsSelf) => actorIsAdmin || actorIsSelf;

    public static bool CanWrite(bool actorIsAdmin, bool actorIsSelf, bool selfServiceAllowed) =>
        actorIsAdmin || (actorIsSelf && selfServiceAllowed);

    public static bool CanChangeVisibility(bool actorIsAdmin) => actorIsAdmin;

    /// <summary>
    /// 把「客户端提交的配置」合并进「将要保存的配置」，按调用者权限丢弃越权字段。
    /// 返回的对象还没做 Validate —— 调用方负责把错误返回给前端。
    /// </summary>
    public static UserPlaylistProfile Merge(
        UserPlaylistProfile? existing,
        UserPlaylistProfile incoming,
        PluginConfiguration global,
        string actorUserId,
        string targetUserId,
        bool actorIsAdmin,
        bool selfServiceAllowed)
    {
        var isSelf = IsSelf(actorUserId, targetUserId);
        if (!CanWrite(actorIsAdmin, isSelf, selfServiceAllowed))
        {
            throw new UnauthorizedAccessException("没有权限修改这个用户的配置。");
        }

        var result = existing?.Clone() ?? new UserPlaylistProfile
        {
            UserId = UserPlaylistProfile.NormalizeUserId(targetUserId),
            Visibility = global.DefaultUserVisibility,
            Enabled = true
        };

        result.UserId = UserPlaylistProfile.NormalizeUserId(targetUserId);
        result.UserName = (incoming.UserName ?? result.UserName ?? string.Empty).Trim();

        // 普通用户也能改的三项：开关 / JavDB 账号 / 名称模板。
        result.Enabled = incoming.Enabled;
        result.JavdbUsername = (incoming.JavdbUsername ?? string.Empty).Trim();
        result.JavdbPassword = incoming.JavdbPassword ?? string.Empty;
        result.PlaylistNameTemplate = (incoming.PlaylistNameTemplate ?? string.Empty).Trim();

        // 仅管理员可改的字段：普通用户提交时原值保留（新配置则取全局默认）。
        if (actorIsAdmin)
        {
            result.Visibility = incoming.Visibility;
            result.SharedUserIds = new List<string>(incoming.SharedUserIds ?? new List<string>());
            result.SearchLibraryIds = (incoming.SearchLibraryIds ?? string.Empty).Trim();
        }

        result.Normalize();
        return result;
    }
}
