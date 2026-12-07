using System.Diagnostics;

namespace Emby.JavDBPlaylists.Javdb;

/// <summary>请求类别：决定使用哪一组随机间隔。</summary>
public enum JavdbRequestKind
{
    /// <summary>带登录态（Authorization: Bearer）：登录、我的清单、收藏清单、账号资料。</summary>
    Authenticated = 0,

    /// <summary>匿名（不带 token）：清单内容（/v1/movies/tags）。</summary>
    Anonymous = 1
}

/// <summary>
/// 全局串行限流器。
///
/// 设计要点：
/// 1. 所有 JavDB 请求（含匿名）都走同一条串行通道 —— 匿名和登录态混发时，
///    源站看到的是同一条时间线，分开两条通道等于让登录态请求被匿名请求包夹。
/// 2. 间隔不是固定值，而是在 [min,max] 内随机：固定周期请求是最容易被识别的采集特征。
/// 3. 命中 429 / 封禁后进入冷却，冷却期内直接抛异常，一个请求都不发 ——
///    被封时继续发只会给封禁续期。
/// 4. 冷却截止时间可以被持久化并在重启后恢复（见 SyncStateStore）。
/// </summary>
public sealed class JavdbRateLimiter
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;
    private JavdbRequestKind _lastKind = JavdbRequestKind.Anonymous;
    private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;
    private string _cooldownReason = string.Empty;
    private DateTimeOffset _lastLoginSuccessUtc = DateTimeOffset.MinValue;
    private long _authenticatedRequests;
    private long _anonymousRequests;

    public JavdbRateLimiter(
        TimeSpan authenticatedMinInterval,
        TimeSpan authenticatedMaxInterval,
        TimeSpan anonymousMinInterval,
        TimeSpan anonymousMaxInterval)
    {
        AuthenticatedMinInterval = authenticatedMinInterval;
        AuthenticatedMaxInterval = authenticatedMaxInterval;
        AnonymousMinInterval = anonymousMinInterval;
        AnonymousMaxInterval = anonymousMaxInterval;
    }

    public TimeSpan AuthenticatedMinInterval { get; }

    public TimeSpan AuthenticatedMaxInterval { get; }

    public TimeSpan AnonymousMinInterval { get; }

    public TimeSpan AnonymousMaxInterval { get; }

    public long AuthenticatedRequests => Interlocked.Read(ref _authenticatedRequests);

    public long AnonymousRequests => Interlocked.Read(ref _anonymousRequests);

    public bool IsCoolingDown
    {
        get
        {
            lock (_sync)
            {
                return _cooldownUntil > DateTimeOffset.UtcNow;
            }
        }
    }

    public TimeSpan RemainingCooldown
    {
        get
        {
            lock (_sync)
            {
                var remaining = _cooldownUntil - DateTimeOffset.UtcNow;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    public string CooldownReason
    {
        get
        {
            lock (_sync)
            {
                return _cooldownReason;
            }
        }
    }

    /// <summary>重启后恢复上一次持久化的冷却窗口。</summary>
    public void RestoreCooldown(DateTimeOffset untilUtc, string reason)
    {
        lock (_sync)
        {
            if (untilUtc <= DateTimeOffset.UtcNow)
            {
                return;
            }

            _cooldownUntil = untilUtc;
            _cooldownReason = reason;
        }
    }

    /// <summary>
    /// 等待一个发送名额。返回时调用方可以立即发起请求；
    /// 下一个请求会在此基础上再等一个随机间隔。
    /// </summary>
    public async Task WaitForSlotAsync(JavdbRequestKind kind, CancellationToken cancellationToken)
    {
        ThrowIfCoolingDown();

        await _queue.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 排队期间可能已经进入冷却（另一个请求撞了 429）。
            ThrowIfCoolingDown();

            JavdbRequestKind previousKind;
            DateTimeOffset lastRequestAt;
            lock (_sync)
            {
                previousKind = _lastKind;
                lastRequestAt = _lastRequestAt;
            }

            // 上一次是登录态请求时，这一次无论是什么类别都按登录态间隔等：
            // 刚登录完 2 秒就发匿名包，在源站看来仍是同一时间线上的突增。
            var useAuthenticatedInterval =
                kind == JavdbRequestKind.Authenticated ||
                (lastRequestAt != DateTimeOffset.MinValue && previousKind == JavdbRequestKind.Authenticated);

            var (min, max) = useAuthenticatedInterval
                ? (AuthenticatedMinInterval, AuthenticatedMaxInterval)
                : (AnonymousMinInterval, AnonymousMaxInterval);

            var interval = NextInterval(min, max);
            var now = DateTimeOffset.UtcNow;
            var nextAllowedAt = lastRequestAt == DateTimeOffset.MinValue
                ? now
                : lastRequestAt + interval;

            if (nextAllowedAt > now)
            {
                var delay = nextAllowedAt - now;
                await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
            }

            lock (_sync)
            {
                _lastRequestAt = DateTimeOffset.UtcNow;
                _lastKind = kind;
            }

            if (kind == JavdbRequestKind.Authenticated)
            {
                Interlocked.Increment(ref _authenticatedRequests);
            }
            else
            {
                Interlocked.Increment(ref _anonymousRequests);
            }
        }
        finally
        {
            _queue.Release();
        }
    }

    /// <summary>进入冷却（429 / 封禁）。只延长，不缩短。</summary>
    public TimeSpan EnterCooldown(TimeSpan duration, string reason)
    {
        if (duration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        lock (_sync)
        {
            var until = DateTimeOffset.UtcNow + duration;
            if (until > _cooldownUntil)
            {
                _cooldownUntil = until;
                _cooldownReason = reason ?? string.Empty;
            }

            return _cooldownUntil - DateTimeOffset.UtcNow;
        }
    }

    /// <summary>登录成功后提前解除冷却（源站确认账号可用是唯一可靠的解除信号）。</summary>
    public void ClearCooldown()
    {
        lock (_sync)
        {
            _cooldownUntil = DateTimeOffset.MinValue;
            _cooldownReason = string.Empty;
            _lastLoginSuccessUtc = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// 最近一次「真的登录成功」的时间（UTC）。
    ///
    /// 调用方据此判断本轮是否拿到了源站的确认：只有它为真，才允许把持久化的冷却清掉。
    /// 单纯「没有新冷却」不能当解除信号 —— 那也可能只是因为本轮一次请求都没发。
    /// </summary>
    public DateTimeOffset LastLoginSuccessUtc
    {
        get
        {
            lock (_sync)
            {
                return _lastLoginSuccessUtc;
            }
        }
    }

    /// <summary>当前冷却截止时间（UTC），供持久化使用。</summary>
    public DateTimeOffset CooldownUntilUtc
    {
        get
        {
            lock (_sync)
            {
                return _cooldownUntil;
            }
        }
    }

    public (DateTimeOffset? UntilUtc, string Reason) SnapshotCooldown()
    {
        lock (_sync)
        {
            return _cooldownUntil > DateTimeOffset.UtcNow
                ? (_cooldownUntil, _cooldownReason)
                : (null, string.Empty);
        }
    }

    private void ThrowIfCoolingDown()
    {
        DateTimeOffset until;
        string reason;
        lock (_sync)
        {
            until = _cooldownUntil;
            reason = _cooldownReason;
        }

        var remaining = until - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        var minutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        throw new JavdbCooldownException(
            $"JavDB 请求处于冷却期（{reason}），预计 {minutes} 分钟后恢复，本轮不发送任何请求。",
            remaining);
    }

    private static TimeSpan NextInterval(TimeSpan min, TimeSpan max)
    {
        if (max <= min)
        {
            return min;
        }

        var minMs = (long)min.TotalMilliseconds;
        var maxMs = (long)max.TotalMilliseconds;
        var value = Random.Shared.NextInt64(minMs, maxMs + 1);
        return TimeSpan.FromMilliseconds(value);
    }

    /// <summary>长延迟分片等待：便于及时响应取消，也避免单次 Task.Delay 被系统休眠截断。</summary>
    private static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var remaining = delay;
        while (remaining > TimeSpan.Zero)
        {
            var slice = remaining > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : remaining;
            await Task.Delay(slice, cancellationToken).ConfigureAwait(false);
            remaining -= slice;
        }
    }
}
