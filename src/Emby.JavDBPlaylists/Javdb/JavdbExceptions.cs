namespace Emby.JavDBPlaylists.Javdb;

/// <summary>JavDB 相关异常基类。</summary>
public class JavdbException : Exception
{
    public JavdbException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>配置不完整 / 非法（不重试，直接终止本轮）。</summary>
public sealed class JavdbConfigurationException : JavdbException
{
    public JavdbConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>登录失败或登录态失效（会重登一次；仍失败则终止本轮）。</summary>
public sealed class JavdbAuthenticationException : JavdbException
{
    public JavdbAuthenticationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>账号被源站判定为异常采集 / 封禁。</summary>
public sealed class JavdbBannedException : JavdbException
{
    public JavdbBannedException(string message, TimeSpan cooldown)
        : base(message)
    {
        Cooldown = cooldown;
    }

    public TimeSpan Cooldown { get; }
}

/// <summary>HTTP 429。</summary>
public sealed class JavdbRateLimitException : JavdbException
{
    public JavdbRateLimitException(string message, TimeSpan cooldown)
        : base(message)
    {
        Cooldown = cooldown;
    }

    public TimeSpan Cooldown { get; }
}

/// <summary>本地冷却中（不请求源站）。</summary>
public sealed class JavdbCooldownException : JavdbException
{
    public JavdbCooldownException(string message, TimeSpan remaining)
        : base(message)
    {
        Remaining = remaining;
    }

    public TimeSpan Remaining { get; }
}

/// <summary>网络层错误（超时、DNS、连接重置）。</summary>
public sealed class JavdbNetworkException : JavdbException
{
    public JavdbNetworkException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>源站返回 success=0 且不属于上述分类。</summary>
public sealed class JavdbApiException : JavdbException
{
    public JavdbApiException(string message, string action, int httpStatus, Exception? innerException = null)
        : base(message, innerException)
    {
        Action = action;
        HttpStatus = httpStatus;
    }

    public string Action { get; }

    public int HttpStatus { get; }
}
