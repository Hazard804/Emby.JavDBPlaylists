namespace Emby.JavDBPlaylists.Javdb;

/// <summary>
/// 一次交互式登录的结果（配置页「登录并保存 token」用）。
///
/// 之所以不让 <see cref="JavdbApiClient"/> 直接抛异常给上层：配置页必须区分
/// 「验证码输错」和「密码错 / 账号不存在」，前者要立刻换一张图让用户重输，
/// 后者换图毫无意义、只会白白消耗一次登录机会。用异常做不到这点 ——
/// 内部异常类型是 private 的，API 层只能靠消息文本匹配，改文案就静默失效。
/// 所以这里把源站的 <c>action</c> 原样带出来。
/// </summary>
public sealed class JavdbLoginResult
{
    public bool Ok { get; set; }

    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// 源站返回的 <c>action</c>（<c>InvalidCaptcha</c> / <c>NonExistentUser</c> /
    /// <c>UpgradeRequired</c> …），或本地错误码（<c>NetworkError</c> / <c>RateLimited</c> / <c>Banned</c>）。
    /// </summary>
    public string Action { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    /// <summary>撞限流 / 封禁时的冷却时长（其余情况为 null）。</summary>
    public TimeSpan? Cooldown { get; set; }

    /// <summary>
    /// 验证码确实打错了 —— 调用方应当<b>换一张新图</b>再让用户输。
    /// key 是一次性的，同一个 key 重提正确串也会被判错。
    /// </summary>
    public bool IsCaptchaFailure =>
        string.Equals(Action, "InvalidCaptcha", StringComparison.OrdinalIgnoreCase);
}
