namespace Emby.JavDBPlaylists.Javdb;

/// <summary>
/// 「这个异常要不要终止整轮」的唯一判定点。
///
/// 抽成纯函数有两个原因：
/// <list type="number">
/// <item>
/// <b>可测</b>：旧实现是 <c>PlaylistSyncService</c> 里一个私有的中文子串匹配，
/// 既没有测试也没有类型约束，改文案就会静默失效。
/// </item>
/// <item>
/// <b>只有一处</b>：逐清单模式和合并模式都调它，不会出现「一边改了另一边没改」。
/// </item>
/// </list>
///
/// <b>按类型判定，不按消息文本</b>。旧实现匹配「封禁 / 冷却 / 限流 / 登录」四个子串：
/// <list type="bullet">
/// <item>误判：异常消息里常带清单名，用户把清单命名成「登录合集」就会终止整轮；</item>
/// <item>漏判：措辞一改（「重登」「访问被拒」）风控就认不出来，整轮继续对着被封的账号发包。</item>
/// </list>
/// 类型在 catch 处天然可得，没有任何理由退化成字符串匹配。
/// </summary>
public static class JavdbExceptionPolicy
{
    /// <summary>
    /// 账号级故障：继续跑只会加重风控，或根本不可能成功。
    ///
    /// <list type="bullet">
    /// <item><see cref="JavdbBannedException"/>：账号被源站封禁，已进入长冷却；</item>
    /// <item><see cref="JavdbRateLimitException"/>：HTTP 429，已进入冷却；</item>
    /// <item><see cref="JavdbCooldownException"/>：本地冷却中，一个包都没发；</item>
    /// <item><see cref="JavdbAuthenticationException"/>：登录失败或重登后仍被拒；</item>
    /// <item><see cref="JavdbConfigurationException"/>：配置不完整，重试无意义。</item>
    /// </list>
    /// </summary>
    public static bool IsAccountLevel(Exception? exception) =>
        exception is JavdbBannedException
            or JavdbRateLimitException
            or JavdbCooldownException
            or JavdbAuthenticationException
            or JavdbConfigurationException;

    /// <summary>值得重试的网络类故障（当前只用于日志分流，重试已在内层完成）。</summary>
    public static bool IsTransient(Exception? exception) =>
        exception is JavdbNetworkException
            or JavdbApiException { HttpStatus: >= 500 };
}
