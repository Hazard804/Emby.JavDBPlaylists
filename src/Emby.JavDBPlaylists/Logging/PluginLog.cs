using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Logging;

/// <summary>
/// 插件级日志入口。
///
/// <see cref="Plugin"/> 的构造函数被 Emby 以固定参数创建，拿不到 ILogManager；
/// 计划任务由 DI 构造，可以拿到。任务实例化时调用 <see cref="Attach"/> 把真正的
/// logger 挂进来，之后 Plugin / 自定义接口都用同一个 logger，日志会进 Emby 日志文件。
/// </summary>
public static class PluginLog
{
    private static ILogger _logger = SilentLogger.Instance;

    public static ILogger Logger => _logger;

    public static bool IsAttached { get; private set; }

    public static void Attach(ILogManager? logManager)
    {
        if (logManager is null || IsAttached)
        {
            return;
        }

        try
        {
            _logger = logManager.GetLogger(Plugin.PluginName) ?? SilentLogger.Instance;
            IsAttached = true;
        }
        catch
        {
            _logger = SilentLogger.Instance;
        }
    }
}
