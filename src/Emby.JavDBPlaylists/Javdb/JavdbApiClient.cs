using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Javdb;

/// <summary>
/// JavDB App API 客户端。
///
/// 只做三件事：签名、带登录态发请求、把响应收敛成强类型结果。
/// 所有请求都必须经过 <see cref="JavdbRateLimiter"/>，调用方无法绕过。
/// </summary>
public sealed class JavdbApiClient : IDisposable
{
    /// <summary>源站默认每页 24 条，传更大值会被忽略。</summary>
    public const int PageSize = 24;

    /// <summary>收藏清单最多翻 20 页（480 个清单），防止异常分页导致死循环。</summary>
    private const int MaxCollectedListPages = 20;

    private const int MaxNetworkAttempts = 3;
    private const int RequestTimeoutSeconds = 35;

    private const string UserAgent = "JavDB/1.9.29 (iPhone; iOS 17.4; Scale/3.00)";

    private static readonly string[] BannedActions =
    {
        "banneduser", "banned", "userbanned", "accountbanned"
    };

    private static readonly string[] BannedMessageKeywords =
    {
        "帳號已被禁用", "账号已被禁用", "帳號被禁用", "账号被禁用",
        "異常採集", "异常采集", "瀏覽速度遠超", "浏览速度远超"
    };

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _baseUrl;
    private readonly string _username;
    private readonly string _password;
    private readonly TimeSpan _rateLimitCooldown;
    private readonly TimeSpan _bannedCooldown;
    private readonly SemaphoreSlim _loginLock = new(1, 1);

    /// <summary>
    /// 是否允许在缺 token 时自己走「账号 + 密码」登录。
    ///
    /// 默认 <c>false</c>：源站自 2026-12 起登录必须过图形验证码，后台任务不可能自己过。
    /// 拿 token 的唯一入口是配置页那次交互式登录（<see cref="TryLoginAsync"/>），
    /// 之后所有路径都复用磁盘上的 token（见 <c>JavdbTokenStore</c>）。
    /// 置 <c>true</c> 只会在这里硬失败在验证码上，并把「登录失败」冷却一路写下去 ——
    /// 现有调用方没有一个传 true，保留它是为了在有人误开时留下可读的现场。
    /// </summary>
    private readonly bool _allowInteractiveLogin;

    /// <summary>登录成功后把 token 交出去（同步任务用它落盘，下一轮就不必再登录）。</summary>
    private readonly Action<string, DateTimeOffset>? _onTokenRefreshed;

    private string _token = string.Empty;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;
    private DateTimeOffset _loginBlockedUntil = DateTimeOffset.MinValue;
    private string _lastLoginError = string.Empty;

    public JavdbApiClient(
        string baseUrl,
        string username,
        string password,
        JavdbRateLimiter limiter,
        ILogger logger,
        TimeSpan rateLimitCooldown,
        TimeSpan bannedCooldown,
        string? initialToken = null,
        Action<string, DateTimeOffset>? onTokenRefreshed = null,
        bool allowInteractiveLogin = false)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new JavdbConfigurationException("JavDB API 地址为空。");
        }

        _baseUrl = baseUrl.Trim().TrimEnd('/');
        _username = (username ?? string.Empty).Trim();
        _password = password ?? string.Empty;
        _logger = logger;
        _rateLimitCooldown = rateLimitCooldown;
        _bannedCooldown = bannedCooldown;
        _allowInteractiveLogin = allowInteractiveLogin;
        _onTokenRefreshed = onTokenRefreshed;
        Limiter = limiter;

        // 复用配置页保存的登录态：JWT 没有 exp，能用到源站主动作废为止。
        // 这里不验签/不解码，只当作「已经登录过」的凭据；真正的失效信号是 401 或 JWTVerificationError。
        if (!string.IsNullOrWhiteSpace(initialToken))
        {
            _token = initialToken.Trim();
            _tokenExpiresAt = DateTimeOffset.MaxValue;
        }

        _http = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(15),
                AllowAutoRedirect = true
            })
        {
            // 超时由每次请求的 CancellationToken 控制，避免与限流排队时间叠加。
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public JavdbRateLimiter Limiter { get; }

    public string BaseUrl => _baseUrl;

    public bool HasCredentials =>
        _username.Length > 0 && _password.Length > 0;

    /// <summary>当前 token 是否还在有效期内（提前 2 分钟视为过期）。</summary>
    public bool HasValidToken =>
        _token.Length > 0 && DateTimeOffset.UtcNow < _tokenExpiresAt - TimeSpan.FromMinutes(2);

    public string? CurrentToken => HasValidToken ? _token : null;

    // ── 对外业务方法 ──────────────────────────────────────────────────────

    /// <summary>
    /// 交互式登录：账号 + 密码 + 图形验证码。
    ///
    /// 只该被配置页那条链路调用（用户正坐在浏览器前看图输码）。
    /// 后台任务即便拿到账号密码也不该走这条路 —— 源站一定会要求验证码。
    /// 所有失败都收敛成 <see cref="JavdbLoginResult"/>，不向上抛业务异常。
    /// </summary>
    public async Task<JavdbLoginResult> TryLoginAsync(
        string captchaKey,
        string captcha,
        CancellationToken cancellationToken)
    {
        if (!HasCredentials)
        {
            return new JavdbLoginResult { Message = "未配置 JavDB 账号或密码。" };
        }

        await _loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var token = await LoginCoreAsync(captchaKey, captcha, cancellationToken).ConfigureAwait(false);
            return new JavdbLoginResult { Ok = true, Token = token, Message = "登录成功。" };
        }
        catch (JavdbBannedException ex)
        {
            return new JavdbLoginResult
            {
                Action = "Banned",
                Message = ex.Message,
                Cooldown = ex.Cooldown
            };
        }
        catch (JavdbRateLimitException ex)
        {
            return new JavdbLoginResult
            {
                Action = "RateLimited",
                Message = ex.Message,
                Cooldown = ex.Cooldown
            };
        }
        catch (JavdbAuthenticatedFailureException ex)
        {
            return new JavdbLoginResult { Action = ex.Action, Message = ex.Message };
        }
        catch (JavdbCooldownException ex)
        {
            return new JavdbLoginResult { Action = "Cooldown", Message = ex.Message };
        }
        catch (JavdbNetworkException ex)
        {
            return new JavdbLoginResult { Action = "NetworkError", Message = ex.Message };
        }
        catch (JavdbApiException ex)
        {
            return new JavdbLoginResult { Action = ex.Action, Message = ex.Message };
        }
        finally
        {
            _loginLock.Release();
        }
    }

    /// <summary>取可用 token：命中缓存直接返回，否则登录（并发请求只登录一次）。</summary>
    public async Task<string> EnsureTokenAsync(CancellationToken cancellationToken)
    {
        if (HasValidToken)
        {
            return _token;
        }

        if (!HasCredentials)
        {
            throw new JavdbConfigurationException("未配置 JavDB 账号或密码，无法访问需要登录的接口。");
        }

        // 后台路径不再自己登录：源站要验证码，硬登只会把「登录失败」冷却写下去，
        // 还会在日志里刷一堆迷惑性的「請更新 App」。这里直接把可执行的动作告诉用户。
        if (!_allowInteractiveLogin)
        {
            throw new JavdbAuthenticationException(
                $"没有可用的 JavDB 登录态（账号 {_username}）。源站登录需要图形验证码，" +
                "请到插件配置页点「登录并保存 token」重新授权后再同步。");
        }

        await _loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasValidToken)
            {
                return _token;
            }

            var now = DateTimeOffset.UtcNow;
            if (now < _loginBlockedUntil)
            {
                var remaining = (int)Math.Ceiling((_loginBlockedUntil - now).TotalSeconds);
                throw new JavdbAuthenticationException(
                    $"上次登录失败（{_lastLoginError}），{remaining} 秒内不再重试登录。");
            }

            try
            {
                return await LoginCoreAsync(string.Empty, string.Empty, cancellationToken).ConfigureAwait(false);
            }
            catch (JavdbAuthenticatedFailureException ex)
            {
                // 凭证问题：60 秒内不再重复登录，避免连续失败把账号送进风控。
                _loginBlockedUntil = DateTimeOffset.UtcNow.AddSeconds(60);
                _lastLoginError = ex.Message;
                throw new JavdbAuthenticationException(ex.Message, ex);
            }
        }
        finally
        {
            _loginLock.Release();
        }
    }

    public void InvalidateToken(string reason = "")
    {
        if (_token.Length > 0)
        {
            _logger.Debug($"JavDB token 失效（{reason}），下次请求将重新登录。");
        }

        _token = string.Empty;
        _tokenExpiresAt = DateTimeOffset.MinValue;
    }

    /// <summary>读取「收藏的清单」（/v1/users/collected_lists，需登录，慢速）。</summary>
    public async Task<IReadOnlyList<JavdbListInfo>> GetCollectedListsAsync(CancellationToken cancellationToken)
    {
        var output = new List<JavdbListInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var page = 1; page <= MaxCollectedListPages; page++)
        {
            using var document = await ExecuteAsync(
                    HttpMethod.Get,
                    "/v1/users/collected_lists",
                    new Dictionary<string, string?>
                    {
                        ["sort_by"] = "create",
                        ["page"] = page.ToString(),
                        ["limit"] = PageSize.ToString()
                    },
                    requiresAuth: true,
                    JavdbRequestKind.Authenticated,
                    cancellationToken)
                .ConfigureAwait(false);

            var rows = ReadArray(document.RootElement, "data", "lists");
            if (rows.Count == 0)
            {
                break;
            }

            var added = 0;
            foreach (var row in rows)
            {
                var info = ToListInfo(row, "collected");
                if (info is null || !seen.Add(info.Id))
                {
                    continue;
                }

                output.Add(info);
                added++;
            }

            _logger.Info($"JavDB 收藏清单第 {page} 页：返回 {rows.Count} 个，新增 {added} 个。");

            // 满页继续；不足一页或整页都是重复（源站忽略 page 参数）则停。
            if (rows.Count < PageSize || added == 0)
            {
                break;
            }
        }

        return output;
    }

    /// <summary>读取「我创建的清单」（/v1/lists/simple，需登录，慢速）。</summary>
    public async Task<IReadOnlyList<JavdbListInfo>> GetMyListsAsync(CancellationToken cancellationToken)
    {
        using var document = await ExecuteAsync(
                HttpMethod.Get,
                "/v1/lists/simple",
                null,
                requiresAuth: true,
                JavdbRequestKind.Authenticated,
                cancellationToken)
            .ConfigureAwait(false);

        var rows = ReadArray(document.RootElement, "data", "lists");
        var output = new List<JavdbListInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var info = ToListInfo(row, "mine");
            if (info is null || !seen.Add(info.Id))
            {
                continue;
            }

            output.Add(info);
        }

        return output;
    }

    /// <summary>读取账号资料（/v1/users，需登录），用于「测试连接」验证 token 真的可用。</summary>
    public async Task<string> GetAccountNameAsync(CancellationToken cancellationToken)
    {
        using var document = await ExecuteAsync(
                HttpMethod.Get,
                "/v1/users",
                new Dictionary<string, string?> { ["page"] = "1" },
                requiresAuth: true,
                JavdbRequestKind.Authenticated,
                cancellationToken)
            .ConfigureAwait(false);

        if (document.RootElement.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("user", out var user) &&
            user.ValueKind == JsonValueKind.Object)
        {
            return ReadString(user, "username");
        }

        return string.Empty;
    }

    /// <summary>
    /// 读取一个清单里的全部番号（/v1/movies/tags?filter_by=0:l:{id}，匿名端点，中速）。
    ///
    /// 匿名端点不消耗账号风控额度，但仍然是源站流量，所以用 1.5-3.5 秒的随机间隔。
    /// 如果源站某天把该端点改成需登录（返回 JWTVerificationError），会自动带 token 重试一次。
    /// </summary>
    public async Task<JavdbListContent> GetListMoviesAsync(
        string listId,
        int maxPages,
        CancellationToken cancellationToken)
    {
        var normalizedListId = (listId ?? string.Empty).Trim();
        if (normalizedListId.Length == 0)
        {
            throw new JavdbConfigurationException("清单 ID 为空。");
        }

        var movies = new List<JavdbMovie>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pageLimit = Math.Max(1, maxPages);
        var pagesFetched = 0;
        var completed = false;

        for (var page = 1; page <= pageLimit; page++)
        {
            using var document = await ExecuteAsync(
                    HttpMethod.Get,
                    "/v1/movies/tags",
                    new Dictionary<string, string?>
                    {
                        ["type"] = "0",
                        ["filter_by"] = $"0:l:{normalizedListId}:",
                        ["filter_by_tags"] = string.Empty,
                        ["sort_by"] = "release",
                        ["order_by"] = "desc",
                        ["page"] = page.ToString(),
                        ["limit"] = PageSize.ToString()
                    },
                    requiresAuth: false,
                    JavdbRequestKind.Anonymous,
                    cancellationToken)
                .ConfigureAwait(false);

            pagesFetched = page;

            var rows = ReadArray(document.RootElement, "data", "movies");
            if (rows.Count == 0)
            {
                completed = true;
                break;
            }

            foreach (var row in rows)
            {
                var movie = ToMovie(row);
                if (movie is null)
                {
                    continue;
                }

                var key = movie.Code.Length > 0 ? movie.Code : movie.WorkId;
                if (key.Length == 0 || !seen.Add(key))
                {
                    continue;
                }

                movies.Add(movie);
            }

            if (rows.Count < PageSize)
            {
                completed = true;
                break;
            }
        }

        if (!completed && pagesFetched >= pageLimit)
        {
            // 翻到配置上限还没结束：数据可能被截断，不能用于「移除缺失项」。
            _logger.Warn(
                $"清单 {normalizedListId} 达到页数上限 {pageLimit} 页仍未结束，本次结果可能不完整。");
        }

        return new JavdbListContent(movies, pagesFetched, !completed, completed);
    }

    public void Dispose()
    {
        _http.Dispose();
        _loginLock.Dispose();
    }

    // ── 登录 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 发一次登录请求。
    ///
    /// <paramref name="captchaKey"/> / <paramref name="captcha"/> 为空时不会凭空变出验证码 ——
    /// 源站会返回误导性的 <c>UpgradeRequired</c>（"請更新 App 到最新版本後再試"）。
    /// 这条错误文案必须翻译掉，否则下一次排查还会被"版本要升级"带偏。
    /// </summary>
    private async Task<string> LoginCoreAsync(
        string captchaKey,
        string captcha,
        CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["username"] = _username,
            ["password"] = _password,
            ["device_uuid"] = JavdbSignature.DeriveDeviceUuid(_username),
            ["device_name"] = "iPhone",
            ["device_model"] = "iPhone",
            ["platform"] = "ios",
            ["system_version"] = "17.4",
            ["app_version"] = "official",
            ["app_version_number"] = "1.9.29",
            ["app_channel"] = "official",
            // 缺这两个字段时源站返回 UpgradeRequired（伪错误），空串也判无效。
            ["captcha_key"] = captchaKey ?? string.Empty,
            ["captcha"] = captcha ?? string.Empty
        };

        var url = BuildUrl("/v1/sessions", query);
        var raw = await SendRawAsync(HttpMethod.Post, url, null, JavdbRequestKind.Authenticated, isLogin: true, cancellationToken)
            .ConfigureAwait(false);

        if (raw.StatusCode == 429)
        {
            var cooldown = Limiter.EnterCooldown(_rateLimitCooldown, "登录请求命中 HTTP 429");
            throw new JavdbRateLimitException("JavDB 登录请求被限流（HTTP 429）。", cooldown);
        }

        if (raw.StatusCode >= 400)
        {
            throw new JavdbAuthenticatedFailureException(
                $"JavDB 登录失败：HTTP {raw.StatusCode} {Truncate(raw.Body, 200)}");
        }

        using var document = ParseJson(raw.Body, "登录响应");
        var root = document.RootElement;

        if (TryReadSuccess(root, out var success) && !success)
        {
            var action = ReadString(root, "action");
            var message = ReadString(root, "message");

            if (IsBanned(action, message))
            {
                var cooldown = Limiter.EnterCooldown(_bannedCooldown, "账号被源站封禁");
                throw new JavdbBannedException(
                    $"JavDB 账号被源站封禁：{message}（{(int)cooldown.TotalMinutes} 分钟内不再请求）",
                    cooldown);
            }

            if (string.Equals(action, "UpgradeRequired", StringComparison.OrdinalIgnoreCase))
            {
                throw new JavdbAuthenticatedFailureException(
                    "JavDB 登录失败：源站要求图形验证码，但本次请求没有带 captcha_key/captcha。"
                    + "这条错误不是「App 版本太旧」，升级版本无效。",
                    action);
            }

            throw new JavdbAuthenticatedFailureException(
                $"JavDB 登录失败：{message}{(action.Length > 0 ? $"（{action}）" : string.Empty)}",
                action);
        }

        var token = ReadNestedString(root, "data", "token");
        if (token.Length == 0)
        {
            throw new JavdbAuthenticatedFailureException("JavDB 登录响应里没有 token。");
        }

        _token = token;
        // JWT 只有 {id, username}、没有 exp。旧的「兜底 12 小时」纯粹是本地假定的寿命，
        // 它唯一的效果是半夜把好 token 扔掉、然后卡在验证码上。
        // 真正的失效信号是 401 / JWTVerificationError（见 ExecuteAsync）。
        _tokenExpiresAt = TryReadJwtExpiry(token) ?? DateTimeOffset.MaxValue;
        _loginBlockedUntil = DateTimeOffset.MinValue;
        _lastLoginError = string.Empty;
        Limiter.ClearCooldown();

        _logger.Info(_tokenExpiresAt == DateTimeOffset.MaxValue
            ? "JavDB 登录成功，token 无内嵌过期时间，将一直复用直到源站作废。"
            : $"JavDB 登录成功，token 有效期至 {_tokenExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}。");

        // 落盘失败不应该让「已经拿到 token」变成登录失败：本轮的 client 里 token 还在，
        // 只是下一轮要重新授权。所以回调异常只记日志。
        try
        {
            _onTokenRefreshed?.Invoke(token, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.Warn($"保存 JavDB 登录态的回调失败：{ex.Message}");
        }

        return token;
    }

    /// <summary>
    /// 取一张登录验证码。
    ///
    /// 返回 <c>(captcha_key, GIF 字节)</c>。key 是<b>一次性</b>的：提交一次错误后，
    /// 同一个 key 再提交正确串也会被判 <c>InvalidCaptcha</c>，所以每次重试都要重新取图。
    /// </summary>
    public async Task<(string Key, byte[] Image)> FetchCaptchaAsync(CancellationToken cancellationToken)
    {
        var url = BuildUrl("/v1/auth/captcha", null);
        var raw = await SendRawAsync(HttpMethod.Post, url, null, JavdbRequestKind.Authenticated, isLogin: true, cancellationToken)
            .ConfigureAwait(false);

        if (raw.StatusCode == 429)
        {
            var cooldown = Limiter.EnterCooldown(_rateLimitCooldown, "验证码请求命中 HTTP 429");
            throw new JavdbRateLimitException("JavDB 验证码接口被限流（HTTP 429）。", cooldown);
        }

        if (raw.StatusCode >= 400)
        {
            throw new JavdbApiException(
                $"JavDB 验证码请求失败（HTTP {raw.StatusCode}）：{Truncate(raw.Body, 200)}",
                string.Empty,
                raw.StatusCode);
        }

        using var document = ParseJson(raw.Body, "验证码响应");
        var root = document.RootElement;

        if (TryReadSuccess(root, out var success) && !success)
        {
            throw new JavdbApiException(
                $"JavDB 验证码请求失败：{ReadString(root, "message")}",
                ReadString(root, "action"),
                raw.StatusCode);
        }

        var key = ReadNestedString(root, "data", "captcha_key");
        var image = ReadNestedString(root, "data", "image");
        if (key.Length == 0 || image.Length == 0)
        {
            throw new JavdbApiException("JavDB 验证码响应缺少 captcha_key 或 image。", string.Empty, raw.StatusCode);
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(image);
        }
        catch (FormatException ex)
        {
            throw new JavdbApiException($"JavDB 验证码图片不是合法 base64：{ex.Message}", string.Empty, raw.StatusCode);
        }

        return (key, bytes);
    }

    // ── 请求编排 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 发一次业务请求并处理登录态：
    /// 1. 需要登录的接口先取 token；
    /// 2. 匿名接口被源站要求登录时，自动升级为带 token 重试一次；
    /// 3. token 失效（JWTVerificationError / 401）时重登一次；
    /// 4. 其余业务失败按异常分类抛出。
    /// </summary>
    private async Task<JsonDocument> ExecuteAsync(
        HttpMethod method,
        string path,
        Dictionary<string, string?>? query,
        bool requiresAuth,
        JavdbRequestKind kind,
        CancellationToken cancellationToken)
    {
        var upgradedToAuth = false;
        var relogged = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var useAuth = requiresAuth || upgradedToAuth;
            string? token = null;
            if (useAuth)
            {
                token = await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
            }

            var url = BuildUrl(path, query);
            var raw = await SendRawAsync(method, url, token, kind, isLogin: false, cancellationToken)
                .ConfigureAwait(false);

            if (raw.StatusCode == 429)
            {
                var cooldown = Limiter.EnterCooldown(_rateLimitCooldown, "接口命中 HTTP 429");
                throw new JavdbRateLimitException(
                    $"JavDB 接口限流（HTTP 429，{path}），已进入冷却 {(int)cooldown.TotalMinutes} 分钟。",
                    cooldown);
            }

            if (raw.StatusCode is 401 or 403)
            {
                InvalidateToken($"HTTP {raw.StatusCode}");
                if (useAuth && !relogged && _allowInteractiveLogin)
                {
                    relogged = true;
                    continue;
                }

                throw new JavdbAuthenticationException(
                    useAuth
                        ? $"JavDB 拒绝访问（HTTP {raw.StatusCode}，{path}）。"
                          + "登录态已失效，源站登录需要图形验证码，请到插件配置页重新授权。"
                        : $"JavDB 拒绝访问（HTTP {raw.StatusCode}，{path}）。");
            }

            if (raw.StatusCode >= 500)
            {
                throw new JavdbApiException(
                    $"JavDB 服务端错误（HTTP {raw.StatusCode}，{path}）。",
                    string.Empty,
                    raw.StatusCode);
            }

            if (raw.StatusCode >= 400)
            {
                throw new JavdbApiException(
                    $"JavDB 请求失败（HTTP {raw.StatusCode}，{path}）：{Truncate(raw.Body, 200)}",
                    string.Empty,
                    raw.StatusCode);
            }

            var document = ParseJson(raw.Body, $"接口 {path}");
            var root = document.RootElement;

            if (!TryReadSuccess(root, out var success) || success)
            {
                return document;
            }

            var action = ReadString(root, "action");
            var message = ReadString(root, "message");

            if (IsJwtFailure(action, message))
            {
                if (!useAuth && !upgradedToAuth)
                {
                    // 匿名端点被源站改成需登录：升级为带 token 重试，而不是当成失败。
                    // 不要求本地有密码 —— 有已保存的 token 就够，源站认的是 Bearer。
                    _logger.Warn($"JavDB 匿名端点 {path} 要求登录，自动改用登录态重试。");
                    InvalidateToken("匿名端点要求登录");
                    upgradedToAuth = true;
                    document.Dispose();
                    continue;
                }

                if (useAuth && !relogged && _allowInteractiveLogin)
                {
                    _logger.Warn($"JavDB 登录态失效（{path}），重新登录后重试一次。");
                    InvalidateToken("JWTVerificationError");
                    relogged = true;
                    document.Dispose();
                    continue;
                }

                document.Dispose();
                throw new JavdbAuthenticationException(
                    $"JavDB 登录态无效（{path}）：{message}{FormatAction(action)}。"
                    + "源站登录需要图形验证码，请到插件配置页点「登录并保存 token」重新授权。");
            }

            if (IsBanned(action, message))
            {
                var cooldown = Limiter.EnterCooldown(_bannedCooldown, "账号被源站封禁");
                document.Dispose();
                throw new JavdbBannedException(
                    $"JavDB 账号被源站封禁：{message}（{(int)cooldown.TotalMinutes} 分钟内不再请求）",
                    cooldown);
            }

            document.Dispose();
            throw new JavdbApiException(
                $"JavDB 业务失败（{path}）：{message}{FormatAction(action)}",
                action,
                raw.StatusCode);
        }
    }

    private async Task<RawResponse> SendRawAsync(
        HttpMethod method,
        string url,
        string? token,
        JavdbRequestKind kind,
        bool isLogin,
        CancellationToken cancellationToken)
    {
        var attempt = 0;

        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();

            // 限流放在 try 之外：冷却异常不应该被当成网络错误重试。
            await Limiter.WaitForSlotAsync(kind, cancellationToken).ConfigureAwait(false);

            try
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.TryAddWithoutValidation("jdSignature", JavdbSignature.Create());
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept-Language", "zh-TW,zh;q=0.9");

                if (!string.IsNullOrWhiteSpace(token))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                if (isLogin)
                {
                    // 源站读的是 query 参数，body 只用于满足 multipart 的 Content-Type。
                    request.Content = new ByteArrayContent(Array.Empty<byte>());
                    request.Content.Headers.ContentType =
                        MediaTypeHeaderValue.Parse("multipart/form-data; boundary=--dio-boundary-2210433284");
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));

                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                    .ConfigureAwait(false);

                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return new RawResponse((int)response.StatusCode, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= MaxNetworkAttempts)
                {
                    throw new JavdbNetworkException($"JavDB 请求超时（{RequestTimeoutSeconds}s）：{SanitizeUrl(url)}");
                }

                _logger.Warn($"JavDB 请求超时，第 {attempt} 次重试：{SanitizeUrl(url)}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                if (attempt >= MaxNetworkAttempts)
                {
                    throw new JavdbNetworkException($"JavDB 网络错误：{ex.Message}", ex);
                }

                _logger.Warn($"JavDB 网络错误，第 {attempt} 次重试：{ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private string BuildUrl(string path, Dictionary<string, string?>? query)
    {
        var builder = new StringBuilder(_baseUrl);
        builder.Append('/').Append(path.TrimStart('/'));

        if (query is { Count: > 0 })
        {
            var first = true;
            foreach (var (key, value) in query)
            {
                if (value is null)
                {
                    continue;
                }

                builder.Append(first ? '?' : '&');
                first = false;
                builder.Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
            }
        }

        return builder.ToString();
    }

    // ── 响应解析 ──────────────────────────────────────────────────────────

    private static JsonDocument ParseJson(string body, string label)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new JavdbApiException($"{label} 返回空响应。", string.Empty, 200);
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new JavdbApiException(
                $"{label} 不是合法 JSON：{Truncate(body, 200)}",
                string.Empty,
                200,
                ex);
        }
    }

    private static bool TryReadSuccess(JsonElement root, out bool success)
    {
        success = true;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var value))
        {
            return false;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                success = value.TryGetInt32(out var number) ? number == 1 : value.GetDouble() != 0;
                return true;
            case JsonValueKind.True:
                success = true;
                return true;
            case JsonValueKind.False:
                success = false;
                return true;
            case JsonValueKind.String:
                success = value.GetString() is "1" or "true" or "True";
                return true;
            default:
                return false;
        }
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty
        };
    }

    private static string ReadNestedString(JsonElement element, string parent, string name)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(parent, out var node) ||
            node.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        return ReadString(node, name);
    }

    private static int ReadInt(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number))
            {
                return number;
            }
        }

        return 0;
    }

    private static List<JsonElement> ReadArray(JsonElement root, string parent, string name)
    {
        var output = new List<JsonElement>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(parent, out var node) ||
            node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty(name, out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return output;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                output.Add(item.Clone());
            }
        }

        return output;
    }

    private static JavdbListInfo? ToListInfo(JsonElement row, string source)
    {
        var id = ReadString(row, "id");
        if (id.Length == 0)
        {
            return null;
        }

        var name = ReadString(row, "name");
        if (name.Length == 0)
        {
            name = $"清单_{id}";
        }

        var owner = ReadString(row, "username");
        if (owner.Length == 0)
        {
            owner = ReadString(row, "owner");
        }

        var isPrivate = false;
        if (row.TryGetProperty("is_private", out var privateValue))
        {
            isPrivate = privateValue.ValueKind == JsonValueKind.True;
        }
        else if (row.TryGetProperty("privacy", out var privacy) && privacy.ValueKind == JsonValueKind.String)
        {
            isPrivate = string.Equals(privacy.GetString(), "private", StringComparison.OrdinalIgnoreCase);
        }

        return new JavdbListInfo(
            id,
            name,
            ReadInt(row, "movies_count", "movie_count", "videos_count", "total"),
            owner,
            source,
            isPrivate);
    }

    private static JavdbMovie? ToMovie(JsonElement row)
    {
        var workId = ReadString(row, "id");
        var code = ReadString(row, "number");
        if (code.Length == 0)
        {
            code = ReadString(row, "code");
        }

        if (workId.Length == 0 && code.Length == 0)
        {
            return null;
        }

        var title = ReadString(row, "origin_title");
        if (title.Length == 0)
        {
            title = ReadString(row, "title");
        }

        return new JavdbMovie(workId, code, title, ReadString(row, "release_date"));
    }

    private static bool IsJwtFailure(string action, string message)
    {
        if (string.Equals(action, "JWTVerificationError", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return message.Contains("請登錄", StringComparison.Ordinal)
               || message.Contains("请登录", StringComparison.Ordinal)
               || message.Contains("未登錄", StringComparison.Ordinal)
               || message.Contains("未登录", StringComparison.Ordinal)
               || message.Contains("Invalid Signature", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBanned(string action, string message)
    {
        var normalizedAction = (action ?? string.Empty).Trim().ToLowerInvariant();
        if (BannedActions.Contains(normalizedAction))
        {
            return true;
        }

        return BannedMessageKeywords.Any(keyword => message.Contains(keyword, StringComparison.Ordinal));
    }

    private static string FormatAction(string action) =>
        string.IsNullOrWhiteSpace(action) ? string.Empty : $"（action={action}）";

    private static DateTimeOffset? TryReadJwtExpiry(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2)
            {
                return null;
            }

            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var bytes = Convert.FromBase64String(payload);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.TryGetProperty("exp", out var exp) &&
                exp.ValueKind == JsonValueKind.Number &&
                exp.TryGetInt64(out var seconds))
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
        }
        catch
        {
            // token 不是标准 JWT 时按固定 12 小时处理。
        }

        return null;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    /// <summary>日志/异常里的 URL 必须脱敏：登录参数是放在 query 里的。</summary>
    private static string SanitizeUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var rawQuery = uri.Query;
            if (rawQuery.Length == 0)
            {
                return url;
            }

            var parts = rawQuery.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part =>
                {
                    var separator = part.IndexOf('=');
                    var key = separator < 0 ? part : part[..separator];
                    var decodedKey = Uri.UnescapeDataString(key);
                    return string.Equals(decodedKey, "password", StringComparison.OrdinalIgnoreCase)
                        ? key + "=***"
                        : part;
                });

            var builder = new UriBuilder(uri)
            {
                Query = string.Join("&", parts)
            };

            return builder.Uri.ToString();
        }
        catch
        {
            return url;
        }
    }

    private readonly struct RawResponse
    {
        public RawResponse(int statusCode, string body)
        {
            StatusCode = statusCode;
            Body = body;
        }

        public int StatusCode { get; }

        public string Body { get; }
    }

    /// <summary>登录凭证或响应结构问题（与「网络失败」区分，不重试）。</summary>
    /// <summary>
    /// 登录阶段的凭证/验证码失败。带 <see cref="Action"/> 是为了让配置页能区分
    /// 「验证码打错」（必须换一张图重试）和「密码错 / 账号不存在」（换图没用）。
    /// </summary>
    private sealed class JavdbAuthenticatedFailureException : JavdbException
    {
        public JavdbAuthenticatedFailureException(string message, Exception? inner = null)
            : base(message, inner)
        {
        }

        public JavdbAuthenticatedFailureException(string message, string action)
            : base(message)
        {
            Action = action ?? string.Empty;
        }

        public string Action { get; } = string.Empty;
    }
}
