using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.JavDBPlaylists.MultiUser;

/// <summary>播放列表对其他 Emby 用户的可见范围。</summary>
public enum PlaylistVisibility
{
    /// <summary>只有归属用户自己（和管理员）能看到。</summary>
    Private = 0,

    /// <summary>只额外共享给指定的几个 Emby 用户（只读）。</summary>
    Shared = 1,

    /// <summary>服务器上所有用户都能看到（只读）。</summary>
    Public = 2
}

/// <summary>
/// 单个 Emby 用户的片单配置。
///
/// 每个文件独立存放（&lt;插件数据&gt;/users/profile-{userId}.json），
/// 普通用户只能读写自己的那一份，管理员可以读写所有人的。
/// 全局配置里的对应字段作为「缺省值」：这里留空就继承全局。
/// </summary>
public sealed class UserPlaylistProfile
{
    public int Version { get; set; } = 1;

    /// <summary>Emby 用户 ID（GUID，32 位无连字符小写）。</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>用户名，仅用于显示与日志；以 Emby 当前值为准。</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>是否参与定时同步。关掉后这个用户的片单不再更新（已有播放列表保留）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>该用户自己的 JavDB 账号；留空 = 用全局账号。</summary>
    public string JavdbUsername { get; set; } = string.Empty;

    /// <summary>该用户自己的 JavDB 密码；留空 = 用全局账号。</summary>
    public string JavdbPassword { get; set; } = string.Empty;

    /// <summary>
    /// 该用户的播放列表名称模板；留空 = 用全局模板。
    /// 多用户模式下若模板里没有 {user}，会自动追加「 · 用户名」避免不同用户互相覆盖。
    /// </summary>
    public string PlaylistNameTemplate { get; set; } = string.Empty;

    /// <summary>可见范围（只有管理员能改）。</summary>
    public PlaylistVisibility Visibility { get; set; } = PlaylistVisibility.Private;

    /// <summary>Visibility=Shared 时，额外共享给这些 Emby 用户（GUID）。</summary>
    public List<string> SharedUserIds { get; set; } = new();

    /// <summary>该用户的搜索范围覆盖；留空 = 用全局搜索范围。</summary>
    public string SearchLibraryIds { get; set; } = string.Empty;

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public UserPlaylistProfile Clone()
    {
        return new UserPlaylistProfile
        {
            Version = Version,
            UserId = UserId,
            UserName = UserName,
            Enabled = Enabled,
            JavdbUsername = JavdbUsername,
            JavdbPassword = JavdbPassword,
            PlaylistNameTemplate = PlaylistNameTemplate,
            Visibility = Visibility,
            SharedUserIds = new List<string>(SharedUserIds ?? new List<string>()),
            SearchLibraryIds = SearchLibraryIds,
            CreatedUtc = CreatedUtc,
            UpdatedUtc = UpdatedUtc
        };
    }

    public string EffectiveUsername(PluginConfiguration global) =>
        string.IsNullOrWhiteSpace(JavdbUsername) ? global.JavdbUsername : JavdbUsername.Trim();

    public string EffectivePassword(PluginConfiguration global) =>
        string.IsNullOrWhiteSpace(JavdbPassword) ? global.JavdbPassword : JavdbPassword;

    public string EffectiveNameTemplate(PluginConfiguration global) =>
        string.IsNullOrWhiteSpace(PlaylistNameTemplate)
            ? global.PlaylistNameTemplate
            : PlaylistNameTemplate.Trim();

    public string EffectiveSearchLibraryIds(PluginConfiguration global) =>
        string.IsNullOrWhiteSpace(SearchLibraryIds) ? global.SearchLibraryIds : SearchLibraryIds.Trim();

    /// <summary>规范化：去空白、UID 统一成 N 格式、共享列表去重并剔除无效项。</summary>
    public void Normalize()
    {
        UserId = NormalizeUserId(UserId);
        UserName = (UserName ?? string.Empty).Trim();
        JavdbUsername = (JavdbUsername ?? string.Empty).Trim();
        JavdbPassword = JavdbPassword ?? string.Empty;
        PlaylistNameTemplate = (PlaylistNameTemplate ?? string.Empty).Trim();
        SearchLibraryIds = (SearchLibraryIds ?? string.Empty).Trim();

        var cleaned = new List<string>();
        foreach (var id in SharedUserIds ?? new List<string>())
        {
            var normalized = NormalizeUserId(id);
            if (normalized.Length == 0 || normalized == UserId)
            {
                continue;
            }

            if (!cleaned.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                cleaned.Add(normalized);
            }
        }

        SharedUserIds = cleaned;

        // Shared 但一个人都没选 = 等同 Private，避免「以为共享了其实没有」。
        if (Visibility == PlaylistVisibility.Shared && SharedUserIds.Count == 0)
        {
            Visibility = PlaylistVisibility.Private;
        }
    }

    /// <summary>校验并返回错误列表（空 = 通过）。</summary>
    public IReadOnlyList<string> Validate(PluginConfiguration global)
    {
        var errors = new List<string>();

        if (UserId.Length != 32 || !Guid.TryParseExact(UserId, "N", out _))
        {
            errors.Add("用户 ID 不是合法的 Emby GUID。");
        }

        var hasUser = !string.IsNullOrWhiteSpace(JavdbUsername);
        var hasPass = !string.IsNullOrWhiteSpace(JavdbPassword);
        if (hasUser != hasPass)
        {
            errors.Add("JavDB 用户名和密码要么都填，要么都留空（留空 = 使用全局账号）。");
        }

        if (hasUser && hasPass)
        {
            // 自定义账号：不要求全局账号可用。
        }
        else if (string.IsNullOrWhiteSpace(global.JavdbUsername) ||
                 string.IsNullOrWhiteSpace(global.JavdbPassword))
        {
            errors.Add(
                $"用户「{(string.IsNullOrWhiteSpace(UserName) ? UserId : UserName)}」没有配置自己的 JavDB 账号，" +
                "全局账号也是空的。");
        }

        if (!string.IsNullOrWhiteSpace(PlaylistNameTemplate) &&
            !PlaylistNameTemplate.Contains("{name}", StringComparison.Ordinal))
        {
            errors.Add("播放列表名称模板必须包含 {name} 占位符（留空则继承全局模板）。");
        }

        if (!Enum.IsDefined(typeof(PlaylistVisibility), Visibility))
        {
            errors.Add("可见范围取值不合法。");
        }

        return errors;
    }

    public static string NormalizeUserId(string? value)
    {
        var raw = (value ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        if (Guid.TryParse(raw, out var guid))
        {
            return guid.ToString("N");
        }

        return raw.Length == 32 && Guid.TryParseExact(raw, "N", out var exact)
            ? exact.ToString("N")
            : string.Empty;
    }
}
