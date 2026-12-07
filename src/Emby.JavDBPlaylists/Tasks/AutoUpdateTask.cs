using Emby.JavDBPlaylists.Logging;
using Emby.JavDBPlaylists.Updater;
using MediaBrowser.Common;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.JavDBPlaylists.Tasks;

/// <summary>
/// 自动更新任务：检查 GitHub Release，有新版本就下载并替换插件 dll。
///
/// 默认每 6 小时跑一次，可在 控制台 → 计划任务 里改周期。
/// 真正的动作（是否下载、是否重启）由配置决定：
/// 「启用自动更新」+「空闲时自动重启」。
///
/// 注意：替换文件只是把新 dll 放到插件目录，**运行中的进程仍用旧映像**，
/// 必须重启 Emby 才会加载新版本。这正是本任务在空闲时调用 <c>IApplicationHost.Restart()</c> 的原因。
///
/// 依赖注入说明：构造参数用 <see cref="IServerApplicationHost"/>（Emby 一定注册），
/// 再尝试转成 <see cref="IApplicationHost"/> 取重启能力 —— 直接注入 IApplicationHost 有解析失败的风险，
/// 而任务一旦构造失败，整个「计划任务」里就看不到它。
/// </summary>
public sealed class AutoUpdateTask : IScheduledTask, IConfigurableScheduledTask
{
    internal const string TaskKey = "JavdbPlaylistsUpdate";

    private readonly IApplicationHost? _applicationHost;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger _logger;

    public AutoUpdateTask(
        IServerApplicationHost serverApplicationHost,
        ISessionManager sessionManager,
        ILogManager logManager)
    {
        PluginLog.Attach(logManager);
        _applicationHost = serverApplicationHost as IApplicationHost;
        _sessionManager = sessionManager;
        _logger = logManager.GetLogger("JavDB Playlists");

        if (_applicationHost is null)
        {
            _logger.Warn("宿主未提供 IApplicationHost：自动更新仍会下载并替换文件，但无法通知重启或自动重启。");
        }

        // 配置页的 HTTP 接口拿不到 DI 实例，这里转存给「立即检查」用。
        PluginUpdateService.Register(_applicationHost, sessionManager);
    }

    public string Name => "JavDB 片单插件更新";

    public string Key => TaskKey;

    public string Description =>
        "检查 GitHub Release 是否有新版本；有则下载插件 dll 并替换，空闲时自动重启 Emby 生效。";

    public string Category => "JavDB";

    public bool IsHidden => false;

    public bool IsEnabled => true;

    public bool IsLogged => true;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfo.TriggerInterval,
                IntervalTicks = TimeSpan.FromHours(6).Ticks
            }
        };
    }

    public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
    {
        var config = Plugin.CurrentConfiguration;
        if (!config.AutoUpdateEnabled)
        {
            _logger.Debug("自动更新未启用，跳过。");
            return;
        }

        progress?.Report(5);

        var outcome = await PluginUpdateService
            .RunAsync(config, _logger, _applicationHost, _sessionManager, force: false, allowRestart: true, cancellationToken)
            .ConfigureAwait(false);

        progress?.Report(100);

        // 结果已经写进 update.json 与日志；这里只按严重程度分流。
        if (outcome.Status == "failed")
        {
            _logger.Warn($"自动更新：{outcome.Message}");
        }
        else
        {
            _logger.Info($"自动更新：{outcome.Message}");
        }
    }
}
