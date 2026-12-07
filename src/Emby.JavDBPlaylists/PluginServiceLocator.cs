using MediaBrowser.Common;

namespace Emby.JavDBPlaylists;

/// <summary>
/// 插件内部的服务定位器。
///
/// 为什么需要它：配置页的 API 服务由 Emby 的 HTTP 管线创建，构造注入不保证可用；
/// 而计划任务由 DI 创建，一定能拿到宿主。<see cref="IApplicationHost.Resolve{T}"/> 可以按类型取到
/// Emby 的核心服务（ISessionContext / IItemRepository 等）。
/// 任务启动时把宿主挂进来，API 就能在没有注入的情况下兜底解析。
/// </summary>
public static class PluginServiceLocator
{
    private static IApplicationHost? _host;

    public static void Attach(IApplicationHost? host)
    {
        if (host is not null)
        {
            _host ??= host;
        }
    }

    public static IApplicationHost? Host => _host;

    public static T? Resolve<T>()
        where T : class
    {
        try
        {
            return _host?.Resolve<T>();
        }
        catch
        {
            return null;
        }
    }
}
