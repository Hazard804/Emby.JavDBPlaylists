using System.Text;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Logging;

/// <summary>
/// 静默日志实现。
///
/// 用途：插件的 <c>Plugin</c> 构造函数被 Emby 以固定两个参数创建
/// （<c>IApplicationPaths</c> + <c>IXmlSerializer</c>），拿不到 <c>ILogManager</c>。
/// 计划任务由 DI 构造，可以拿到；任务实例化时会把真正的 logger 挂到 <see cref="PluginLog"/>。
/// 在那之前（或任务未被实例化时）用这个实现兜底，避免到处判空。
/// </summary>
internal sealed class SilentLogger : ILogger
{
    public static readonly SilentLogger Instance = new();

    public void Info(string message, params object[] paramList)
    {
    }

    public void Error(string message, params object[] paramList)
    {
    }

    public void Warn(string message, params object[] paramList)
    {
    }

    public void Debug(string message, params object[] paramList)
    {
    }

    public void Fatal(string message, params object[] paramList)
    {
    }

    public void FatalException(string message, Exception exception, params object[] paramList)
    {
    }

    public void ErrorException(string message, Exception exception, params object[] paramList)
    {
    }

    public void LogMultiline(string message, LogSeverity severity, StringBuilder additionalContent)
    {
    }

    public void Log(LogSeverity severity, string message, params object[] paramList)
    {
    }

    public void Log(LogSeverity severity, ReadOnlyMemory<char> message)
    {
    }

    public void Error(ReadOnlyMemory<char> message)
    {
    }

    public void Warn(ReadOnlyMemory<char> message)
    {
    }

    public void Info(ReadOnlyMemory<char> message)
    {
    }

    public void Debug(ReadOnlyMemory<char> message)
    {
    }
}
