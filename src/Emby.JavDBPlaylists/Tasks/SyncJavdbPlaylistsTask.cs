using Emby.JavDBPlaylists.Logging;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.JavDBPlaylists.Tasks;

/// <summary>
/// Emby 计划任务：同步 JavDB 片单到 Emby 播放列表。
///
/// 默认每 6 小时跑一次，可在 控制台 → 计划任务 里改周期或手动触发。
/// 任务本身不处理「并发」以外的调度逻辑，真正的节奏由配置里的限流参数决定。
/// </summary>
public sealed class SyncJavdbPlaylistsTask : IScheduledTask, IConfigurableScheduledTask
{
    internal const string TaskKey = "JavdbPlaylistsSync";

    private static readonly SemaphoreSlim RunLock = new(1, 1);

    private readonly PlaylistSyncService _service;
    private readonly ILogger _logger;

    public SyncJavdbPlaylistsTask(
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        ILogManager logManager)
    {
        // Plugin 的构造函数拿不到 ILogManager（Emby 用固定参数创建），
        // 任务由 DI 创建，这里把真正的 logger 挂到全局入口。
        PluginLog.Attach(logManager);
        _logger = logManager.GetLogger("JavDB Playlists");
        _service = new PlaylistSyncService(
            libraryManager,
            playlistManager,
            userManager,
            sessionManager,
            logManager);
    }

    /// <summary>是否已有实例在跑（手动 + 定时同时触发时用于提示）。</summary>
    public static bool IsRunning => RunLock.CurrentCount == 0;

    public string Name => "JavDB 片单同步";

    public string Key => TaskKey;

    public string Description =>
        "登录 JavDB 读取收藏/自建清单，把番号匹配为 Emby 媒体并写入播放列表。登录态请求按 12-20 秒随机间隔串行发送。";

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
        // 不排队：定时和手动同时来时，第二次直接退出，避免两轮限流互相拖慢。
        if (!await RunLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.Info("已有 JavDB 片单同步任务在运行，本次触发已忽略。");
            return;
        }

        try
        {
            var config = Plugin.CurrentConfiguration;
            _logger.Info("JavDB 片单同步任务开始。");

            var report = await _service
                .RunAsync(config, "scheduled", progress, cancellationToken)
                .ConfigureAwait(false);

            if (report.Aborted && !string.IsNullOrWhiteSpace(report.AbortReason))
            {
                _logger.Warn($"JavDB 片单同步提前结束：{report.AbortReason}");
            }
        }
        finally
        {
            RunLock.Release();
        }
    }
}
