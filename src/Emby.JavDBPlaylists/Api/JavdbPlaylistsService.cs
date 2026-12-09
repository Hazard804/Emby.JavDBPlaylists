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

/// <summary>
/// 取一张登录验证码。
///
/// 走插件自己的域名而不是让浏览器直连源站：Emby 的 CSP 因版本/部署方式而异，
/// 前端直连外部域名在别人的机器上很可能被拦；插件转发则只依赖同源。
/// </summary>
[Route("/JavdbPlaylists/Captcha", "POST", Summary = "获取 JavDB 登录验证码")]
public sealed class GetJavdbLoginCaptcha
{
    /// <summary>取哪个用户的账号配置；留空 = 当前登录用户（管理员留空则用全局配置）。</summary>
    public string? UserId { get; set; }

    /// <summary>
    /// 页面上「还没保存」的 JavDB 用户名。留空 = 用已保存的配置。
    ///
    /// 多用户模式下这里必须能覆盖：用户是先填账号密码、再点登录、最后才保存的，
    /// 要求「先保存才能取码」会卡死在这个顺序上（第一版就是，表现为取码直接报
    /// 「这个用户还没有保存过片单配置」）。
    /// </summary>
    public string? Username { get; set; }

    /// <summary>同上，页面上的密码（取验证码本身不需要密码，只用于回显与登录）。</summary>
    public string? Password { get; set; }

    /// <summary>
    /// 是否对「全局账号」操作（管理员「JavDB 账号」节，就是页面上保存全局配置的那块）。
    ///
    /// 多用户模式下不加这个标记会解析到管理员自己那份 profile —— 于是从管理节登录
    /// 得到的 token 落在 profile 账号名下，而其他用户回落到全局账号时还是没 token。
    /// </summary>
    public bool UseGlobal { get; set; }
}

/// <summary>
/// 带验证码登录，成功后把 token 存到磁盘，之后的定时任务直接复用。
///
/// 这是「源站强制验证码」之后唯一还能拿到登录态的入口 ——
/// 后台任务没法自己过验证码，只能靠人在这里过这一次。
/// </summary>
[Route("/JavdbPlaylists/Login", "POST", Summary = "带验证码登录并保存 token")]
public sealed class JavdbCaptchaLogin
{
    public string? UserId { get; set; }

    /// <summary>验证码对应的 key（<c>/JavdbPlaylists/Captcha</c> 返回的那个，一次性）。</summary>
    public string CaptchaKey { get; set; } = string.Empty;

    /// <summary>用户看图输入的内容。</summary>
    public string Captcha { get; set; } = string.Empty;

    /// <summary>页面上「还没保存」的 JavDB 用户名；留空 = 用已保存的配置。</summary>
    public string? Username { get; set; }

    /// <summary>页面上「还没保存」的 JavDB 密码；留空 = 用已保存的密码。</summary>
    public string? Password { get; set; }

    /// <summary>是否对「全局账号」操作；见 <see cref="GetJavdbLoginCaptcha.UseGlobal"/>。</summary>
    public bool UseGlobal { get; set; }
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

        var (target, resolveError) = ResolveJavdbTarget(request.UserId);
        if (target is null)
        {
            return Error(resolveError);
        }

        var isAdmin = target.IsAdmin;
        var config = plugin.Configuration ?? new PluginConfiguration();
        var effective = target.Config;
        var stateFileName = target.StateFileName;
        var targetUserId = target.UserId;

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

        // 现在只发一个请求（读 /v1/users 验证 token），但限流的随机间隔 + 30 秒超时
        // 叠加起来仍可能接近一分钟，留 90 秒余量。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        var result = await TestLoginAsync(effective, stateDirectory, timeout.Token).ConfigureAwait(false);

        await PersistTestCooldownAsync(cooldownStores, result).ConfigureAwait(false);

        return result;
    }

    // ── 验证码登录（源站 2026-12 起强制） ────────────────────────────────

    /// <summary>
    /// 取一张验证码给配置页显示。
    ///
    /// 由插件转发而不是前端直连源站：这样只依赖同源，不受 Emby 的 CSP 影响，
    /// 也让签名/限流/超时策略和其余请求保持一致。
    /// </summary>
    public async Task<object> Post(GetJavdbLoginCaptcha request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        // 取码不要求配置已保存：用户可能刚打开页面、账号还停在输入框里。
        var (target, resolveError) = ResolveJavdbTarget(
            request.UserId, allowUnsavedProfile: true,
            usernameOverride: request.Username, passwordOverride: request.Password,
            useGlobalAccount: request.UseGlobal);
        if (target is null)
        {
            return Error(resolveError);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tokenStore = new JavdbTokenStore(plugin.StateDirectory, PluginLog.Logger);

        using var client = new JavdbApiClient(
            target.Config.JavdbBaseUrl,
            target.Config.JavdbUsername,
            target.Config.JavdbPassword,
            BuildLimiter(target.Config),
            PluginLog.Logger,
            TimeSpan.FromMinutes(target.Config.RateLimitCooldownMinutes),
            TimeSpan.FromMinutes(target.Config.BannedCooldownMinutes),
            initialToken: tokenStore.LoadToken(target.Config.JavdbUsername));

        try
        {
            var (key, image) = await client.FetchCaptchaAsync(timeout.Token).ConfigureAwait(false);

            var account = target.Config.JavdbUsername;

            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["key"] = key,
                ["image"] = "data:image/gif;base64," + Convert.ToBase64String(image),
                ["account"] = account,
                ["profileSaved"] = target.ProfileSaved,
                // 账号还没填也能取到图（key 与账号无关，填完再提交即可），
                // 但得明确告诉用户下一步该干什么，否则他只会盯着图不知道点哪儿。
                ["hint"] = account.Length > 0
                    ? string.Empty
                    : "还没填 JavDB 用户名 / 邮箱，填完再输入验证码登录。",
                ["savedToken"] = DescribeSavedToken(tokenStore, account)
            };
        }
        catch (OperationCanceledException)
        {
            return Error("获取验证码超时（30 秒）。请检查 Emby 服务器到源站的网络。");
        }
        catch (JavdbException ex)
        {
            return Error($"获取验证码失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 带验证码登录，成功后把 token 落盘。
    ///
    /// 返回体刻意把 <c>action</c> 原样带出：前端要区分「验证码错」（换图重试）
    /// 和「密码错 / 账号不存在」（换图没用，得改密码），否则用户会被反复要求输码。
    /// </summary>
    public async Task<object> Post(JavdbCaptchaLogin request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var (target, resolveError) = ResolveJavdbTarget(
            request.UserId, allowUnsavedProfile: true,
            usernameOverride: request.Username, passwordOverride: request.Password,
            useGlobalAccount: request.UseGlobal);
        if (target is null)
        {
            return Error(resolveError);
        }

        var captchaKey = (request.CaptchaKey ?? string.Empty).Trim();
        var captcha = (request.Captcha ?? string.Empty).Trim();

        if (captchaKey.Length == 0)
        {
            return Error("验证码已失效（key 为空），请点图片换一张再试。");
        }

        if (captcha.Length == 0)
        {
            return Error("请输入验证码。");
        }

        if (target.Config.JavdbUsername.Length == 0)
        {
            return Error("请先填写 JavDB 用户名 / 邮箱。");
        }

        if (target.Config.JavdbPassword.Length == 0)
        {
            return Error("请先填写 JavDB 密码。");
        }

        var tokenStore = new JavdbTokenStore(plugin.StateDirectory, PluginLog.Logger);
        var username = target.Config.JavdbUsername;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        using var client = new JavdbApiClient(
            target.Config.JavdbBaseUrl,
            username,
            target.Config.JavdbPassword,
            BuildLimiter(target.Config),
            PluginLog.Logger,
            TimeSpan.FromMinutes(target.Config.RateLimitCooldownMinutes),
            TimeSpan.FromMinutes(target.Config.BannedCooldownMinutes),
            initialToken: tokenStore.LoadToken(username),
            // 登录成功即刻落盘：这是整个方案的核心，下一轮同步任务直接读它。
            onTokenRefreshed: (token, obtainedUtc) => tokenStore.Save(username, token, obtainedUtc));

        var result = await client.TryLoginAsync(captchaKey, captcha, timeout.Token).ConfigureAwait(false);

        if (!result.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["action"] = result.Action,
                ["message"] = result.Message,
                // 只有「验证码打错」值得换一张图重试；密码错/不存在账号换图毫无意义。
                ["captchaFailed"] = result.IsCaptchaFailure,
                ["blockSeconds"] = result.Cooldown is { } cooldown ? (int)cooldown.TotalSeconds : 0
            };
        }

        // 登录成功 = 源站确认账号可用：这是唯一能安全解除冷却的时机。
        await ClearCooldownAfterLoginAsync(plugin, target).ConfigureAwait(false);

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["message"] = target.ProfileSaved
                ? $"登录成功，登录态已保存（账号 {username}），定时任务会直接复用。"
                : $"登录成功，登录态已保存（账号 {username}）。这份配置还没保存 —— "
                  + "请点页面上的「保存」，否则定时任务不会使用它。",
            ["account"] = username,
            ["profileSaved"] = target.ProfileSaved,
            ["savedToken"] = DescribeSavedToken(tokenStore, username)
        };
    }

    /// <summary>把「已保存的登录态」投影成前端可展示的摘要（不含 token 本身）。</summary>
    private static Dictionary<string, object?> DescribeSavedToken(JavdbTokenStore store, string username)
    {
        var saved = store.Load(username);
        return new Dictionary<string, object?>
        {
            ["hasToken"] = saved is not null,
            ["obtainedUtc"] = saved?.ObtainedUtc.ToString("O"),
            ["username"] = saved?.Username ?? string.Empty
        };
    }

    /// <summary>
    /// 登录成功后清掉残留冷却。
    ///
    /// 多用户模式要清两份：用户自己那份 <c>state-&lt;uid&gt;.json</c>（他的同步报告读它），
    /// 以及全局 <c>state.json</c>（调度任务真正读的那份，账号级冷却）。
    /// 只清一份的话，用户刚授权成功却仍看到「冷却中」。
    /// </summary>
    private static async Task ClearCooldownAfterLoginAsync(Plugin plugin, JavdbTarget target)
    {
        var stateDirectory = target.Config.EnableMultiUserPlaylists
            ? Path.Combine(plugin.StateDirectory, "users")
            : plugin.StateDirectory;

        var stores = new List<SyncStateStore>
        {
            new(stateDirectory, PluginLog.Logger, target.StateFileName)
        };

        if (target.Config.EnableMultiUserPlaylists)
        {
            stores.Add(new SyncStateStore(plugin.StateDirectory, PluginLog.Logger));
        }

        foreach (var store in stores)
        {
            try
            {
                await store.ClearCooldownAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Logger.Warn($"登录成功后清除冷却失败（{store.FilePath}）：{ex.Message}");
            }
        }
    }

    /// <summary>与其余请求同一套限流参数，避免登录路径绕过随机间隔。</summary>
    private static JavdbRateLimiter BuildLimiter(PluginConfiguration config) =>
        new(
            TimeSpan.FromSeconds(config.AuthRequestMinDelaySeconds),
            TimeSpan.FromSeconds(config.AuthRequestMaxDelaySeconds),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMinDelayMs),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMaxDelayMs));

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

    /// <summary>
    /// 用<b>已保存的 token</b>验证账号可用性。
    ///
    /// 不再重新走「账号 + 密码」登录：源站要图形验证码，后台静默登录必然失败，
    /// 失败还会被当成"凭证问题"写 60 秒冷却，表现成「反复提示登录失败」。
    /// 没有 token 时直接告诉用户该去点哪个按钮 —— 这是唯一可执行的下一步。
    /// </summary>
    private static async Task<Dictionary<string, object?>> TestLoginAsync(
        PluginConfiguration config,
        string stateDirectory,
        CancellationToken cancellationToken)
    {
        var limiter = new JavdbRateLimiter(
            TimeSpan.FromSeconds(config.AuthRequestMinDelaySeconds),
            TimeSpan.FromSeconds(config.AuthRequestMaxDelaySeconds),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMinDelayMs),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMaxDelayMs));

        var startedAt = DateTimeOffset.UtcNow;

        var tokenStore = new JavdbTokenStore(stateDirectory, PluginLog.Logger);
        var savedToken = tokenStore.LoadToken(config.JavdbUsername);
        if (string.IsNullOrWhiteSpace(savedToken))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["needsAuthorization"] = true,
                ["message"] = "没有保存的 JavDB 登录态。源站登录需要图形验证码，"
                              + "请先点上面的「登录并保存 token」，成功后再测试。"
            };
        }

        using var client = new JavdbApiClient(
            config.JavdbBaseUrl,
            config.JavdbUsername,
            config.JavdbPassword,
            limiter,
            PluginLog.Logger,
            TimeSpan.FromMinutes(config.RateLimitCooldownMinutes),
            TimeSpan.FromMinutes(config.BannedCooldownMinutes),
            initialToken: savedToken);

        try
        {
            var account = await client.GetAccountNameAsync(cancellationToken).ConfigureAwait(false);
            var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;

            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["message"] = $"登录态有效，账号：{account}。耗时 {elapsed:F1} 秒（含随机间隔）。",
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

    /// <summary>
    /// 一次 API 调用要操作的账号配置：多用户模式取那个用户的 profile，否则取全局。
    ///
    /// 抽出来是因为「测试登录」「取验证码」「带码登录」三个端点需要完全一致的
    /// 权限判定与账号解析 —— 各写一份必然只改一处、漏两处
    /// （典型症状：管理员能测通、普通用户点了却没反应）。
    /// </summary>
    private sealed record JavdbTarget(
        PluginConfiguration Config,
        string UserId,
        string StateFileName,
        bool IsAdmin)
    {
        /// <summary>
        /// 这个用户是否已经有保存过的片单配置。
        ///
        /// 只影响提示文案：未保存时登录照样能做（token 按账号落盘），
        /// 但定时任务要用上这份配置，还差用户点一次「保存」。
        /// </summary>
        public bool ProfileSaved { get; init; }
    }

    /// <summary>
    /// 解析「这次操作针对谁的 JavDB 账号」。
    ///
    /// <paramref name="allowUnsavedProfile"/> 是验证码/登录那条链路的关键：
    /// 用户是「填账号密码 → 过验证码 → 保存」的顺序，中间拿一次配置不应该要求
    /// 先落盘。为 <c>true</c> 时未保存就用全局配置 + 页面传上来的账号密码兜底。
    /// </summary>
    private (JavdbTarget? Target, string Error) ResolveJavdbTarget(
        string? requestedUserId,
        bool allowUnsavedProfile = false,
        string? usernameOverride = null,
        string? passwordOverride = null,
        bool useGlobalAccount = false)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return (null, "插件尚未初始化。");
        }

        var actor = CurrentUser();
        if (actor is null)
        {
            return (null, "无法识别当前登录用户，请重新登录 Emby 后再试。");
        }

        var isAdmin = actor.Policy?.IsAdministrator == true;
        var config = plugin.Configuration ?? new PluginConfiguration();

        var targetUserId = UserPlaylistProfile.NormalizeUserId(requestedUserId);
        if (targetUserId.Length == 0)
        {
            targetUserId = actor.Id.ToString("N");
        }

        if (!ProfileAccess.IsSelf(actor.Id.ToString("N"), targetUserId) && !isAdmin)
        {
            return (null, "没有权限操作其他用户的 JavDB 账号。");
        }

        if (useGlobalAccount)
        {
            // 管理节改的是全局配置，登录也必须针对全局账号，否则 token 会落到
            // 管理员自己那份 profile 名下，而回落到全局账号的用户拿不到。
            if (!isAdmin)
            {
                return (null, "全局 JavDB 账号操作是管理员操作。");
            }

            var globalForAdmin = config.ForUser(new UserPlaylistProfile { UserId = targetUserId });
            globalForAdmin.ApplyCredentialOverrides(usernameOverride, passwordOverride);
            return (new JavdbTarget(globalForAdmin, targetUserId, "state.json", isAdmin)
            {
                // 全局账号本来就没有「profile 未保存」这回事，别拿它去吓管理员。
                ProfileSaved = true
            }, string.Empty);
        }

        if (config.EnableMultiUserPlaylists)
        {
            var profile = ResolveStore().Load(targetUserId);
            if (profile is null)
            {
                if (!allowUnsavedProfile)
                {
                    return (null, "这个用户还没有保存过片单配置。");
                }

                // 未保存：先把 profile 当成"全留空"，ForUser 会让每一项回落到全局配置，
                // 再由下面的 override 用页面上的实际输入覆盖。
                profile = new UserPlaylistProfile { UserId = targetUserId };
                var unsaved = config.ForUser(profile);
                unsaved.ApplyCredentialOverrides(usernameOverride, passwordOverride);
                return (new JavdbTarget(unsaved, targetUserId, $"state-{targetUserId}.json", isAdmin)
                {
                    ProfileSaved = false
                }, string.Empty);
            }

            var effective = config.ForUser(profile);
            effective.ApplyCredentialOverrides(usernameOverride, passwordOverride);
            return (new JavdbTarget(effective, targetUserId, $"state-{targetUserId}.json", isAdmin)
            {
                ProfileSaved = true
            }, string.Empty);
        }

        if (!isAdmin)
        {
            return (null, "多用户模式未启用：JavDB 账号操作是管理员操作。");
        }

        // 非多用户模式：配置就是全局那份，但绝不能就地改 ——
        // 页面上的账号密码只是「这次登录用」，写进内存的配置会污染正在跑的同步任务。
        // ForUser(空 profile) 本质是 MemberwiseClone + 逐项回落，正好当副本用。
        var global = config.ForUser(new UserPlaylistProfile { UserId = targetUserId });
        global.ApplyCredentialOverrides(usernameOverride, passwordOverride);
        return (new JavdbTarget(global, targetUserId, "state.json", isAdmin)
        {
            ProfileSaved = true
        }, string.Empty);
    }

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
