using Emby.JavDBPlaylists.Logging;
using Emby.JavDBPlaylists.MultiUser;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace Emby.JavDBPlaylists.Api;

// ── 多用户 / 自助配置的请求 DTO ───────────────────────────────────────────

/// <summary>当前登录用户能看到的东西（普通用户打开配置页时只调这个）。</summary>
[Route("/JavdbPlaylists/Me", "GET", Summary = "当前用户与自己的片单配置")]
public sealed class GetMyPlaylistProfile
{
}

/// <summary>管理员：列出所有 Emby 用户及其片单配置。</summary>
[Route("/JavdbPlaylists/Profiles", "GET", Summary = "所有用户的片单配置")]
public sealed class GetAllUserProfiles
{
}

/// <summary>管理员：只列出 Emby 用户（给下拉框用）。</summary>
[Route("/JavdbPlaylists/Users", "GET", Summary = "Emby 用户列表")]
public sealed class GetServerUsers
{
}

/// <summary>保存某个用户的片单配置。普通用户只能保存自己的，且不能改可见范围。</summary>
[Route("/JavdbPlaylists/Profile", "POST", Summary = "保存用户片单配置")]
public sealed class SaveUserProfile
{
    public string? UserId { get; set; }

    public bool Enabled { get; set; } = true;

    public string? JavdbUsername { get; set; }

    public string? JavdbPassword { get; set; }

    public string? PlaylistNameTemplate { get; set; }

    /// <summary>Private / Shared / Public（也接受 0/1/2）。只有管理员生效。</summary>
    public string? Visibility { get; set; }

    /// <summary>共享目标用户 GUID，逗号分隔。只有管理员生效。</summary>
    public string? SharedUserIds { get; set; }

    /// <summary>该用户的搜索范围覆盖，留空 = 全局。只有管理员生效。</summary>
    public string? SearchLibraryIds { get; set; }
}

/// <summary>删除某个用户的片单配置（管理员）。</summary>
[Route("/JavdbPlaylists/Profile", "DELETE", Summary = "删除用户片单配置")]
public sealed class DeleteUserProfile
{
    public string? UserId { get; set; }
}

public sealed partial class JavdbPlaylistsService
{
    // ── 身份识别 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 从当前请求解析登录用户。
    ///
    /// 优先用 Emby 注入的 ISessionContext；注入不可用时用任务留下的宿主兜底解析。
    /// 返回 null 一律当作「未登录」，不再继续做任何写操作。
    /// </summary>
    private User? CurrentUser()
    {
        try
        {
            if (Request is null)
            {
                return null;
            }

            // ① 核心 API 服务用的 AuthorizationContext（Emby 自己的服务也是走这条）。
            var authorization = AuthorizationContext ?? PluginServiceLocator.Resolve<IAuthorizationContext>();
            var info = authorization?.GetAuthorizationInfo(Request);
            if (info?.User is not null)
            {
                return info.User;
            }

            // ② 退一步用会话上下文。
            var context = SessionContext ?? PluginServiceLocator.Resolve<ISessionContext>();
            return context?.GetUser(Request);
        }
        catch (Exception ex)
        {
            PluginLog.Logger.Debug($"解析当前用户失败：{ex.Message}");
            return null;
        }
    }

    private IUserManager? Users =>
        UserManager ?? PluginServiceLocator.Resolve<IUserManager>();

    /// <summary>DELETE / 某些客户端把参数放 query 上，DTO 绑定不到时兜底读一次。</summary>
    private string? QueryValue(string name)
    {
        try
        {
            return Request?.QueryString?[name];
        }
        catch
        {
            return null;
        }
    }

    private UserProfileStore ResolveStore()
    {
        var plugin = Plugin.Instance
                     ?? throw new InvalidOperationException("插件尚未初始化。");
        return new UserProfileStore(plugin.StateDirectory, PluginLog.Logger);
    }

    private static User? FindUser(IUserManager? userManager, string userId)
    {
        var normalized = UserPlaylistProfile.NormalizeUserId(userId);
        if (normalized.Length != 32 || userManager is null)
        {
            return null;
        }

        return userManager.GetUserById(Guid.Parse(normalized));
    }

    // ── 查询 ──────────────────────────────────────────────────────────────

    public object Get(GetMyPlaylistProfile request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var actor = CurrentUser();
        if (actor is null)
        {
            return Error("无法识别当前登录用户，请重新登录 Emby 后再试。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var isAdmin = actor.Policy?.IsAdministrator == true;
        var actorUserId = actor.Id.ToString("N");
        var store = ResolveStore();
        var existing = store.Load(actorUserId);

        var profile = existing ?? new UserPlaylistProfile
        {
            UserId = actorUserId,
            UserName = actor.Name ?? string.Empty,
            Enabled = true,
            Visibility = config.DefaultUserVisibility
        };

        profile.UserName = actor.Name ?? profile.UserName;

        var result = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["user"] = new Dictionary<string, object?>
            {
                ["id"] = actorUserId,
                ["name"] = actor.Name,
                ["isAdmin"] = isAdmin
            },
            ["multiUser"] = config.EnableMultiUserPlaylists,
            ["selfServiceAllowed"] = config.AllowUserSelfService,
            ["canEdit"] = ProfileAccess.CanWrite(isAdmin, true, config.AllowUserSelfService),
            ["canEditVisibility"] = ProfileAccess.CanChangeVisibility(isAdmin),
            ["exists"] = existing is not null,
            ["profile"] = BuildProfileDto(profile, includeVisibilityDetails: isAdmin),
            ["global"] = new Dictionary<string, object?>
            {
                ["hasCredentials"] =
                    !string.IsNullOrWhiteSpace(config.JavdbUsername) &&
                    !string.IsNullOrWhiteSpace(config.JavdbPassword),
                ["nameTemplate"] = config.PlaylistNameTemplate,
                ["defaultVisibility"] = config.DefaultUserVisibility.ToString()
            }
        };

        // 管理员额外拿到用户列表与默认可见范围，用来渲染用户管理区。
        if (isAdmin)
        {
            result["users"] = BuildUserList(store, config);
            result["profiles"] = store.LoadAll()
                .Select(p =>
                {
                    var dto = BuildProfileDto(p, includeVisibilityDetails: true);
                    foreach (var pair in BuildProfileSummary(p, plugin))
                    {
                        dto[pair.Key] = pair.Value;
                    }

                    return dto;
                })
                .ToList();
        }

        return result;
    }

    public object Get(GetAllUserProfiles request)
    {
        if (CurrentUser()?.Policy?.IsAdministrator != true)
        {
            return Error("只有管理员可以查看所有用户的片单配置。");
        }

        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var store = ResolveStore();

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["multiUser"] = config.EnableMultiUserPlaylists,
            ["selfServiceAllowed"] = config.AllowUserSelfService,
            ["defaultVisibility"] = config.DefaultUserVisibility.ToString(),
            ["users"] = BuildUserList(store, config),
            ["profiles"] = store.LoadAll()
                .Select(p =>
                {
                    var dto = BuildProfileDto(p, includeVisibilityDetails: true);
                    foreach (var pair in BuildProfileSummary(p, plugin))
                    {
                        dto[pair.Key] = pair.Value;
                    }

                    return dto;
                })
                .ToList()
        };
    }

    public object Get(GetServerUsers request)
    {
        if (CurrentUser()?.Policy?.IsAdministrator != true)
        {
            return Error("只有管理员可以查看用户列表。");
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var store = ResolveStore();

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["users"] = BuildUserList(store, config)
        };
    }

    // ── 保存 / 删除 ───────────────────────────────────────────────────────

    public async Task<object> Post(SaveUserProfile request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var actor = CurrentUser();
        if (actor is null)
        {
            return Error("无法识别当前登录用户，请重新登录 Emby 后再试。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var isAdmin = actor.Policy?.IsAdministrator == true;
        var actorUserId = actor.Id.ToString("N");

        var requestedTarget = UserPlaylistProfile.NormalizeUserId(request.UserId);
        if (!string.IsNullOrWhiteSpace(request.UserId) && requestedTarget.Length == 0)
        {
            return Error("UserId 不是合法的 Emby 用户 ID。");
        }

        var targetUserId = requestedTarget.Length == 0 ? actorUserId : requestedTarget;

        var isSelf = ProfileAccess.IsSelf(actorUserId, targetUserId);
        if (!ProfileAccess.CanWrite(isAdmin, isSelf, config.AllowUserSelfService))
        {
            return Error(isSelf
                ? "管理员已关闭普通用户自助配置，请联系管理员修改。"
                : "没有权限修改其他用户的配置。");
        }

        var targetUser = FindUser(Users, targetUserId);
        if (targetUser is null)
        {
            return Error("目标 Emby 用户不存在。");
        }

        var store = ResolveStore();
        var existing = store.Load(targetUserId);

        // 密码不回传给前端，所以「用户名没变、密码留空」按「沿用原密码」处理；
        // 改了用户名还留空密码，就会在 Validate 时报错，而不是静默改成全局账号。
        var submittedUsername = (request.JavdbUsername ?? string.Empty).Trim();
        var submittedPassword = request.JavdbPassword ?? string.Empty;
        if (submittedUsername.Length > 0 &&
            submittedPassword.Length == 0 &&
            existing is not null &&
            !string.IsNullOrWhiteSpace(existing.JavdbPassword) &&
            string.Equals(existing.JavdbUsername, submittedUsername, StringComparison.Ordinal))
        {
            submittedPassword = existing.JavdbPassword;
        }

        var visibility = string.IsNullOrWhiteSpace(request.Visibility)
            ? existing?.Visibility ?? config.DefaultUserVisibility
            : ParseVisibility(request.Visibility, config.DefaultUserVisibility);

        var sharedIds = request.SharedUserIds is null
            ? new List<string>(existing?.SharedUserIds ?? new List<string>())
            : SplitIds(request.SharedUserIds).ToList();

        var searchLibraryIds = request.SearchLibraryIds is null
            ? existing?.SearchLibraryIds ?? string.Empty
            : request.SearchLibraryIds;

        var incoming = new UserPlaylistProfile
        {
            UserId = targetUserId,
            UserName = targetUser.Name ?? string.Empty,
            Enabled = request.Enabled,
            JavdbUsername = submittedUsername,
            JavdbPassword = submittedPassword,
            PlaylistNameTemplate = request.PlaylistNameTemplate ?? string.Empty,
            Visibility = visibility,
            SharedUserIds = sharedIds,
            SearchLibraryIds = searchLibraryIds
        };

        UserPlaylistProfile merged;
        try
        {
            merged = ProfileAccess.Merge(
                existing,
                incoming,
                config,
                actorUserId,
                targetUserId,
                isAdmin,
                config.AllowUserSelfService);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Error(ex.Message);
        }

        merged.UserName = targetUser.Name ?? merged.UserName;

        var errors = merged.Validate(config);
        if (errors.Count > 0)
        {
            return Error(string.Join("；", errors));
        }

        await store.SaveAsync(merged, CancellationToken.None).ConfigureAwait(false);

        PluginLog.Logger.Info(
            $"已保存用户「{merged.UserName}」的片单配置（操作者：{actor.Name}，" +
            $"可见范围={merged.Visibility}，启用={merged.Enabled}）。");

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["message"] = "已保存。",
            ["profile"] = BuildProfileDto(merged, includeVisibilityDetails: isAdmin)
        };
    }

    public object Delete(DeleteUserProfile request)
    {
        if (CurrentUser()?.Policy?.IsAdministrator != true)
        {
            return Error("只有管理员可以删除用户的片单配置。");
        }

        var rawUserId = string.IsNullOrWhiteSpace(request.UserId) ? QueryValue("UserId") : request.UserId;
        var targetUserId = UserPlaylistProfile.NormalizeUserId(rawUserId);
        if (targetUserId.Length == 0)
        {
            return Error("缺少要删除的用户 ID。");
        }

        var deleted = ResolveStore().Delete(targetUserId);
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["message"] = deleted ? "已删除该用户的配置。" : "这个用户本来就没有配置。"
        };
    }

    // ── 组装返回体 ────────────────────────────────────────────────────────

    private Dictionary<string, object?> BuildProfileDto(UserPlaylistProfile profile, bool includeVisibilityDetails)
    {
        var dto = new Dictionary<string, object?>
        {
            ["userId"] = profile.UserId,
            ["userName"] = profile.UserName,
            ["enabled"] = profile.Enabled,
            ["javdbUsername"] = profile.JavdbUsername,
            ["hasCustomPassword"] = !string.IsNullOrWhiteSpace(profile.JavdbPassword),
            ["playlistNameTemplate"] = profile.PlaylistNameTemplate,
            ["visibility"] = profile.Visibility.ToString(),
            ["visibilityValue"] = (int)profile.Visibility,
            ["updatedUtc"] = profile.UpdatedUtc == default ? null : profile.UpdatedUtc.ToString("O")
        };

        if (includeVisibilityDetails)
        {
            dto["sharedUserIds"] = profile.SharedUserIds;
            dto["searchLibraryIds"] = profile.SearchLibraryIds;
        }

        return dto;
    }

    private List<Dictionary<string, object?>> BuildUserList(UserProfileStore store, PluginConfiguration config)
    {
        var result = new List<Dictionary<string, object?>>();
        var saved = store.LoadAll().ToDictionary(p => p.UserId, StringComparer.OrdinalIgnoreCase);

        IEnumerable<User> users;
        try
        {
            users = Users?.GetUserList(new MediaBrowser.Model.Querying.UserQuery()) ?? Array.Empty<User>();
        }
        catch (Exception ex)
        {
            PluginLog.Logger.Warn($"读取 Emby 用户列表失败：{ex.Message}");
            users = Array.Empty<User>();
        }

        foreach (var user in users.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase))
        {
            var userId = user.Id.ToString("N");
            saved.TryGetValue(userId, out var profile);

            result.Add(new Dictionary<string, object?>
            {
                ["userId"] = userId,
                ["userName"] = user.Name,
                ["isAdmin"] = user.Policy?.IsAdministrator == true,
                ["disabled"] = user.Policy?.IsDisabled == true,
                ["hasProfile"] = profile is not null,
                ["enabled"] = profile?.Enabled ?? true,
                ["visibility"] = (profile?.Visibility ?? config.DefaultUserVisibility).ToString(),
                ["visibilityValue"] = (int)(profile?.Visibility ?? config.DefaultUserVisibility),
                ["javdbUsername"] = profile?.JavdbUsername ?? string.Empty,
                ["usesGlobalAccount"] = string.IsNullOrWhiteSpace(profile?.JavdbUsername)
            });
        }

        // 有配置但 Emby 用户已删除的孤儿记录也列出来，方便管理员清理。
        foreach (var orphan in saved.Values.Where(p => result.All(r => !string.Equals(
                     r["userId"] as string, p.UserId, StringComparison.OrdinalIgnoreCase))))
        {
            result.Add(new Dictionary<string, object?>
            {
                ["userId"] = orphan.UserId,
                ["userName"] = string.IsNullOrWhiteSpace(orphan.UserName) ? orphan.UserId : orphan.UserName,
                ["isAdmin"] = false,
                ["disabled"] = true,
                ["hasProfile"] = true,
                ["enabled"] = orphan.Enabled,
                ["visibility"] = orphan.Visibility.ToString(),
                ["visibilityValue"] = (int)orphan.Visibility,
                ["javdbUsername"] = orphan.JavdbUsername,
                ["usesGlobalAccount"] = string.IsNullOrWhiteSpace(orphan.JavdbUsername),
                ["orphan"] = true
            });
        }

        return result;
    }

    private Dictionary<string, object?> BuildProfileSummary(UserPlaylistProfile profile, Plugin plugin)
    {
        RunState? lastRun = null;
        var playlistCount = 0;
        var lastSyncUtc = (DateTimeOffset?)null;

        try
        {
            var state = new SyncStateStore(
                Path.Combine(plugin.StateDirectory, "users"),
                PluginLog.Logger,
                $"state-{profile.UserId}.json").Load();

            lastRun = state.LastRun;
            playlistCount = state.Playlists.Count;
            lastSyncUtc = state.Playlists.Values
                .Select(p => p.LastSyncUtc)
                .Where(t => t is not null)
                .Max();
        }
        catch
        {
            // 状态读不到不影响配置本身。
        }

        return new Dictionary<string, object?>
        {
            ["userId"] = profile.UserId,
            ["userName"] = profile.UserName,
            ["enabled"] = profile.Enabled,
            ["visibility"] = profile.Visibility.ToString(),
            ["visibilityValue"] = (int)profile.Visibility,
            ["playlistCount"] = playlistCount,
            ["lastSyncUtc"] = lastSyncUtc?.ToString("O"),
            ["lastStatus"] = lastRun?.Status,
            ["lastRunFinishedUtc"] = lastRun?.FinishedUtc?.ToString("O"),
            ["lastRunMessage"] = lastRun?.Message
        };
    }

    private static PlaylistVisibility ParseVisibility(string? value, PlaylistVisibility fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        if (Enum.TryParse<PlaylistVisibility>(value.Trim(), ignoreCase: true, out var parsed) &&
            Enum.IsDefined(typeof(PlaylistVisibility), parsed))
        {
            return parsed;
        }

        if (int.TryParse(value.Trim(), out var number) &&
            Enum.IsDefined(typeof(PlaylistVisibility), number))
        {
            return (PlaylistVisibility)number;
        }

        return fallback;
    }

    private static IEnumerable<string> SplitIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        foreach (var token in value.Split(
                     new[] { ',', '，', ';', '；', ' ', '\r', '\n', '\t' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = UserPlaylistProfile.NormalizeUserId(token);
            if (normalized.Length > 0)
            {
                yield return normalized;
            }
        }
    }
}
