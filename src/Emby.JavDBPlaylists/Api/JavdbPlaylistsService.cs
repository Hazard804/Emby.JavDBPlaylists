using Emby.JavDBPlaylists.Javdb;
using Emby.JavDBPlaylists.Logging;
using Emby.JavDBPlaylists.MultiUser;
using Emby.JavDBPlaylists.Sync;
using Emby.JavDBPlaylists.Updater;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace Emby.JavDBPlaylists.Api;

/// <summary>读取同步状态（配置页轮询用，不访问 JavDB）。</summary>
[Route("/JavdbPlaylists/Status", "GET", Summary = "JavDB 片单同步状态")]
public sealed class GetJavdbPlaylistsStatus
{
    /// <summary>管理员可指定查看某个用户的状态；普通用户只能看自己。</summary>
    public string? UserId { get; set; }
}

/// <summary>测试 JavDB 登录（会消耗一次登录态请求，可能需要等待十几秒）。</summary>
[Route("/JavdbPlaylists/TestConnection", "POST", Summary = "测试 JavDB 登录")]
public sealed class TestJavdbConnection
{
    /// <summary>要测试哪个用户的配置；留空 = 当前登录用户（管理员留空则测全局配置）。</summary>
    public string? UserId { get; set; }
}

/// <summary>读取插件自动更新状态（不触发网络请求）。</summary>
[Route("/JavdbPlaylists/UpdateStatus", "GET", Summary = "插件更新状态")]
public sealed class GetPluginUpdateStatus
{
}

/// <summary>立即检查插件更新（会访问 GitHub，可能下载新版本但不重启）。</summary>
[Route("/JavdbPlaylists/CheckUpdate", "POST", Summary = "立即检查插件更新")]
public sealed class CheckPluginUpdate
{
}

/// <summary>
/// 插件自带的只读接口。
///
/// 刻意不提供「立即同步」：同步必须走 Emby 的计划任务，
/// 这样并发锁、取消、超时、日志都复用 Emby 自己的任务框架，
/// 而不是在 HTTP 请求线程里跑一个几十分钟的活。
/// </summary>
public sealed partial class JavdbPlaylistsService : IService, IRequiresRequest
{
    /// <summary>当前 HTTP 请求（Emby 注入）。用它来识别调用者身份。</summary>
    public IRequest Request { get; set; } = null!;

    /// <summary>Emby 的会话/鉴权上下文：能把请求里的 token 换成 User。</summary>
    [AutoInjectProperty]
    public ISessionContext? SessionContext { get; set; }

    /// <summary>核心 API 服务用的鉴权上下文；比 ISessionContext 更底层，作为第一优先。</summary>
    [AutoInjectProperty]
    public IAuthorizationContext? AuthorizationContext { get; set; }

    [AutoInjectProperty]
    public IUserManager? UserManager { get; set; }

    [AutoInjectProperty]
    public ILibraryManager? LibraryManager { get; set; }

    public object Get(GetJavdbPlaylistsStatus request)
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

        var requestedUserId = string.IsNullOrWhiteSpace(request.UserId)
            ? QueryValue("UserId")
            : request.UserId;

        string? targetUserId;
        if (!string.IsNullOrWhiteSpace(requestedUserId))
        {
            targetUserId = UserPlaylistProfile.NormalizeUserId(requestedUserId);
            if (targetUserId.Length == 0)
            {
                return Error("UserId 不是合法的 Emby 用户 ID。");
            }

            if (!ProfileAccess.IsSelf(actor.Id.ToString("N"), targetUserId) && !isAdmin)
            {
                return Error("没有权限查看其他用户的状态。");
            }
        }
        else if (isAdmin)
        {
            // 管理员默认看总览：单用户模式读全局 state.json；多用户模式聚合所有用户的清单状态。
            targetUserId = null;
        }
        else
        {
            targetUserId = actor.Id.ToString("N");
        }

        var store = ResolveStore();
        var state = targetUserId is null
            ? new SyncStateStore(plugin.StateDirectory, PluginLog.Logger).Load()
            : LoadUserState(plugin, targetUserId);

        // 多用户模式下清单状态在 users/state-<uid>.json 里，全局 state.json 只放冷却。
        // 管理员不带 UserId 打开页面时读到的是全局文件 —— 直接用它展示清单，
        // 就会永远显示「还没有同步过任何清单」。
        var aggregateOverview = isAdmin && config.EnableMultiUserPlaylists && targetUserId is null;

        var rows = new List<(PlaylistState State, UserPlaylistProfile? Owner)>();
        var latestRun = state.LastRun;

        if (aggregateOverview)
        {
            foreach (var profile in store.LoadAll())
            {
                var userState = LoadUserState(plugin, profile.UserId);

                foreach (var entry in userState.Playlists.Values)
                {
                    rows.Add((entry, profile));
                }

                if (userState.LastRun is { } candidate &&
                    (latestRun is null || candidate.StartedUtc > latestRun.StartedUtc))
                {
                    latestRun = candidate;
                }
            }
        }
        else
        {
            foreach (var entry in state.Playlists.Values)
            {
                rows.Add((entry, null));
            }
        }

        var playlists = rows
            .OrderByDescending(row => row.State.LastSyncUtc ?? DateTimeOffset.MinValue)
            .Select(row => ProjectPlaylist(row.State, row.Owner))
            .ToList();

        var result = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["running"] = Tasks.SyncJavdbPlaylistsTask.IsRunning,
            ["multiUser"] = config.EnableMultiUserPlaylists,
            ["aggregate"] = aggregateOverview,
            ["targetUserId"] = targetUserId,
            ["cooldown"] = new Dictionary<string, object?>
            {
                ["untilUtc"] = state.CooldownUntilUtc?.ToString("O"),
                ["reason"] = state.CooldownReason
            },
            ["lastRun"] = latestRun is null
                ? null
                : new Dictionary<string, object?>
                {
                    ["startedUtc"] = latestRun.StartedUtc.ToString("O"),
                    ["finishedUtc"] = latestRun.FinishedUtc?.ToString("O"),
                    ["status"] = latestRun.Status,
                    ["trigger"] = latestRun.Trigger,
                    ["listsTotal"] = latestRun.ListsTotal,
                    ["listsSucceeded"] = latestRun.ListsSucceeded,
                    ["listsFailed"] = latestRun.ListsFailed,
                    ["listsSkipped"] = latestRun.ListsSkipped,
                    ["codesTotal"] = latestRun.CodesTotal,
                    ["codesMatched"] = latestRun.CodesMatched,
                    ["itemsAdded"] = latestRun.ItemsAdded,
                    ["message"] = latestRun.Message
                },
            ["rateLimit"] = new Dictionary<string, object?>
            {
                ["authMinSeconds"] = config.AuthRequestMinDelaySeconds,
                ["authMaxSeconds"] = config.AuthRequestMaxDelaySeconds,
                ["anonymousMinMs"] = config.AnonymousRequestMinDelayMs,
                ["anonymousMaxMs"] = config.AnonymousRequestMaxDelayMs
            },
            ["playlists"] = playlists,
            ["stateFilePath"] = aggregateOverview
                ? Path.Combine(plugin.StateDirectory, "users")
                : targetUserId is null
                    ? Path.Combine(plugin.StateDirectory, "state.json")
                    : Path.Combine(plugin.StateDirectory, "users", $"state-{targetUserId}.json")
        };

        if (isAdmin && config.EnableMultiUserPlaylists)
        {
            result["userProfiles"] = store.LoadAll()
                .Select(p => BuildProfileSummary(p, plugin))
                .ToList();
        }

        return result;
    }

    public async Task<object> Post(TestJavdbConnection request)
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

        var isAdmin = actor.Policy?.IsAdministrator == true;
        var config = plugin.Configuration ?? new PluginConfiguration();

        var targetUserId = UserPlaylistProfile.NormalizeUserId(request.UserId);
        if (targetUserId.Length == 0)
        {
            targetUserId = actor.Id.ToString("N");
        }

        if (!ProfileAccess.IsSelf(actor.Id.ToString("N"), targetUserId) && !isAdmin)
        {
            return Error("没有权限测试其他用户的 JavDB 账号。");
        }

        // 多用户模式：用自己的（或管理员指定的）那份配置；否则必须管理员才能测全局账号。
        PluginConfiguration effective;
        string stateFileName;
        if (config.EnableMultiUserPlaylists)
        {
            var profile = ResolveStore().Load(targetUserId);
            if (profile is null)
            {
                return Error("这个用户还没有保存过片单配置。");
            }

            effective = config.ForUser(profile);
            stateFileName = $"state-{targetUserId}.json";
        }
        else
        {
            if (!isAdmin)
            {
                return Error("多用户模式未启用：测试 JavDB 登录是管理员操作。");
            }

            effective = config;
            stateFileName = "state.json";
        }

        var errors = effective.Validate();
        if (errors.Count > 0)
        {
            return Error(string.Join("；", errors));
        }

        var stateDirectory = config.EnableMultiUserPlaylists
            ? Path.Combine(plugin.StateDirectory, "users")
            : plugin.StateDirectory;
        var store = new SyncStateStore(stateDirectory, PluginLog.Logger, stateFileName);

        // 冷却必须落到「调度任务真正读的那份」文件里：
        // 多用户模式的同步任务读全局 state.json，只写 users/state-<uid>.json 等于没写，
        // 测出来的 429 / 封禁对定时任务完全不可见（那一轮会继续发包，正好给封禁续期）。
        var cooldownStores = config.EnableMultiUserPlaylists
            ? new[] { new SyncStateStore(plugin.StateDirectory, PluginLog.Logger), store }
            : new[] { store };

        // 冷却期里「点一下测试」是最容易把封禁续期的操作：这里直接拒发，一个包都不出去。
        var persisted = store.Load();
        if (persisted.CooldownUntilUtc is { } cooldownUntil && cooldownUntil > DateTimeOffset.UtcNow)
        {
            return Error(
                $"JavDB 仍在冷却期（{persisted.CooldownReason}），预计 {cooldownUntil.ToLocalTime():yyyy-MM-dd HH:mm} 恢复，" +
                "本次不发送任何请求。");
        }

        // 登录 + 资料两个请求，最坏情况要等两个 20 秒间隔，给 90 秒上限。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        var result = await TestLoginAsync(effective, timeout.Token).ConfigureAwait(false);

        await PersistTestCooldownAsync(cooldownStores, result).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// 把「测试登录」的结果落成冷却状态。
    ///
    /// 三种结果分别处理：
    /// <list type="number">
    /// <item>撞 429 / 封禁：写冷却（store 内部按「只延长不缩短」合并）；</item>
    /// <item>凭证错误：写 60 秒短冷却 —— 否则连点两次「测试登录」就是连发两轮登录，
    /// 而反复登录正是风控最敏感的动作；</item>
    /// <item>成功：源站已经确认账号可用，把残留（通常已过期）的冷却清掉。</item>
    /// </list>
    /// </summary>
    private static async Task PersistTestCooldownAsync(
        IReadOnlyList<SyncStateStore> stores,
        Dictionary<string, object?> result)
    {
        var ok = result.TryGetValue("ok", out var okValue) && okValue is true;

        DateTimeOffset? until = null;
        var reason = string.Empty;

        if (result.TryGetValue("cooldownUntilUtc", out var untilValue) &&
            untilValue is string untilText &&
            DateTimeOffset.TryParse(untilText, out var parsed))
        {
            until = parsed;
            reason = result.TryGetValue("cooldownReason", out var reasonValue)
                ? reasonValue as string ?? string.Empty
                : string.Empty;
        }
        else if (result.TryGetValue("blockSeconds", out var blockValue) &&
                 blockValue is int seconds &&
                 seconds > 0)
        {
            until = DateTimeOffset.UtcNow.AddSeconds(seconds);
            reason = "登录失败，已暂停重试";
        }

        foreach (var target in stores)
        {
            try
            {
                if (ok && until is null)
                {
                    // 登录成功且过程里没产生冷却 = 账号确实可用，清掉残留（通常是已过期的）值。
                    await target.ClearCooldownAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else if (until is { } value)
                {
                    // 只写冷却字段：整份写回会把同步任务正在累积的清单状态盖掉。
                    await target
                        .UpdateCooldownAsync(value, reason, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Logger.Warn($"写入「测试登录」的冷却状态失败：{ex.Message}");
            }
        }
    }

    private static async Task<Dictionary<string, object?>> TestLoginAsync(
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var limiter = new JavdbRateLimiter(
            TimeSpan.FromSeconds(config.AuthRequestMinDelaySeconds),
            TimeSpan.FromSeconds(config.AuthRequestMaxDelaySeconds),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMinDelayMs),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMaxDelayMs));

        var startedAt = DateTimeOffset.UtcNow;

        using var client = new JavdbApiClient(
            config.JavdbBaseUrl,
            config.JavdbUsername,
            config.JavdbPassword,
            limiter,
            PluginLog.Logger,
            TimeSpan.FromMinutes(config.RateLimitCooldownMinutes),
            TimeSpan.FromMinutes(config.BannedCooldownMinutes));

        try
        {
            var account = await client.GetAccountNameAsync(cancellationToken).ConfigureAwait(false);
            var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;

            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["message"] = $"登录成功，账号：{account}。两个请求耗时 {elapsed:F1} 秒（含随机间隔）。",
                ["account"] = account,
                ["elapsedSeconds"] = Math.Round(elapsed, 1)
            };
        }
        catch (OperationCanceledException)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = "测试超时（90 秒）。可能是网络慢或源站无响应。",
                ["elapsedSeconds"] = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1)
            };
        }
        catch (JavdbBannedException ex)
        {
            return FailureWithCooldown(ex.Message, limiter, startedAt);
        }
        catch (JavdbRateLimitException ex)
        {
            return FailureWithCooldown(ex.Message, limiter, startedAt);
        }
        catch (JavdbAuthenticationException ex)
        {
            // 凭证问题：给一个 60 秒的短冷却，避免「连点两次测试 = 连发两轮登录」。
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = ex.Message,
                ["blockSeconds"] = 60,
                ["elapsedSeconds"] = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1)
            };
        }
        catch (JavdbException ex)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = ex.Message,
                ["elapsedSeconds"] = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1)
            };
        }
        catch (Exception ex)
        {
            PluginLog.Logger.ErrorException("测试 JavDB 登录失败", ex);
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = "测试失败：" + ex.Message
            };
        }
    }

    /// <summary>把「撞了冷却」的结果带回调用方，交给它落盘。</summary>
    private static Dictionary<string, object?> FailureWithCooldown(
        string message,
        JavdbRateLimiter limiter,
        DateTimeOffset startedAt)
    {
        var snapshot = limiter.SnapshotCooldown();

        return new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["message"] = message,
            ["elapsedSeconds"] = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1),
            ["cooldownUntilUtc"] = snapshot.UntilUtc?.ToString("O"),
            ["cooldownReason"] = snapshot.Reason
        };
    }

    private static Dictionary<string, object?> Error(string message) =>
        new()
        {
            ["ok"] = false,
            ["message"] = message
        };

    // ── 状态聚合 ──────────────────────────────────────────────────────────

    /// <summary>读某个用户的同步状态（多用户模式下清单状态都在这份文件里）。</summary>
    private static SyncState LoadUserState(Plugin plugin, string userId) =>
        new SyncStateStore(
            Path.Combine(plugin.StateDirectory, "users"),
            PluginLog.Logger,
            $"state-{userId}.json").Load();

    /// <summary>
    /// 把一条清单状态投影成返回体。
    /// <paramref name="owner"/> 非空时附带归属信息（管理员总览视图用）。
    /// </summary>
    private static Dictionary<string, object?> ProjectPlaylist(PlaylistState entry, UserPlaylistProfile? owner)
    {
        var dto = new Dictionary<string, object?>
        {
            ["listId"] = entry.ListId,
            ["listName"] = entry.ListName,
            ["embyPlaylistId"] = entry.EmbyPlaylistId,
            ["codeCount"] = entry.CodeCount,
            ["lastSyncUtc"] = entry.LastSyncUtc?.ToString("O"),
            ["lastStatus"] = entry.LastStatus,
            ["lastError"] = entry.LastError,
            ["consecutiveFailures"] = entry.ConsecutiveFailures
        };

        if (owner is not null)
        {
            dto["ownerUserId"] = owner.UserId;
            dto["ownerUserName"] = string.IsNullOrWhiteSpace(owner.UserName) ? owner.UserId : owner.UserName;
        }

        return dto;
    }

    // ── 自动更新 ──────────────────────────────────────────────────────────

    public object Get(GetPluginUpdateStatus request)
    {
        var actor = CurrentUser();
        if (actor?.Policy?.IsAdministrator != true)
        {
            return Error("插件更新是管理员操作。");
        }

        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var state = PluginUpdateService.LoadState(PluginLog.Logger);
        var dllLocation = PluginUpdateService.ResolveCurrentDllLocation(PluginLog.Logger);

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["enabled"] = config.AutoUpdateEnabled,
            ["autoRestart"] = config.AutoUpdateRestart,
            ["checkHours"] = config.AutoUpdateCheckHours,
            ["repository"] = config.UpdateRepository,
            ["checkMode"] = config.UpdateCheckMode,
            ["webBaseUrl"] = config.UpdateWebBaseUrl,
            ["currentVersion"] = UpdateVersion.Describe(PluginUpdateService.CurrentVersion),
            ["latestVersion"] = state.LatestVersion,
            ["lastCheckUtc"] = state.LastCheckUtc?.ToString("O"),
            ["lastStatus"] = state.LastStatus,
            ["lastMessage"] = state.LastMessage,
            ["stagedVersion"] = state.StagedVersion,
            ["pendingRestart"] = state.PendingRestart,
            ["appliedUtc"] = state.AppliedUtc?.ToString("O"),
            ["pluginsPath"] = plugin.PluginsPath,
            ["pluginDllPath"] = dllLocation.Path,
            ["pluginDllDiagnostics"] = dllLocation.Diagnostics
        };
    }

    public async Task<object> Post(CheckPluginUpdate request)
    {
        var actor = CurrentUser();
        if (actor?.Policy?.IsAdministrator != true)
        {
            return Error("插件更新是管理员操作。");
        }

        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var errors = config.Validate();
        if (errors.Count > 0)
        {
            return Error(string.Join("；", errors));
        }

        // 只下载 + 换文件，不重启：用户正在页面上，重启会把他的会话踢掉。
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        var outcome = await PluginUpdateService
            .RunFromUiAsync(config, PluginLog.Logger, timeout.Token)
            .ConfigureAwait(false);

        return new Dictionary<string, object?>
        {
            ["ok"] = outcome.Ok,
            ["status"] = outcome.Status,
            ["message"] = outcome.Message,
            ["currentVersion"] = outcome.CurrentVersion,
            ["latestVersion"] = outcome.LatestVersion,
            ["pendingRestart"] = outcome.PendingRestart,
            ["diagnostics"] = outcome.Diagnostics
        };
    }
}
