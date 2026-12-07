using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// 按需提供库索引（懒构建）。
///
/// 为什么不做「同步一开始就建」：一轮同步里可能所有清单都被指纹判定为「未变化」，
/// 这时一次全库扫描纯属白烧 CPU 和内存（真实日志里是 95 秒 / 27 万项）。
/// 改成第一次真正需要匹配番号时才建，构建失败也只记录一次，不逐清单重试。
/// </summary>
public sealed class LibraryIndexProvider
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;
    private readonly LibraryScope _scope;
    private readonly bool _enabled;
    private readonly int _pageSize;
    private readonly int _pageDelayMs;

    /// <summary>当前是否允许阻塞进程做收尾 GC（有人正在播放时返回 false）。</summary>
    private readonly Func<bool> _canPauseForGc;

    private readonly object _sync = new();

    private EmbyLibraryIndex? _index;
    private bool _attempted;
    private bool _scanned;

    public LibraryIndexProvider(
        ILibraryManager libraryManager,
        ILogger logger,
        LibraryScope scope,
        bool enabled,
        int pageSize,
        int pageDelayMs,
        Func<bool>? canPauseForGc = null)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _scope = scope;
        _enabled = enabled;
        _pageSize = pageSize <= 0 ? 0 : pageSize;
        _pageDelayMs = pageDelayMs <= 0 ? 0 : pageDelayMs;
        _canPauseForGc = canPauseForGc ?? (() => true);
    }

    /// <summary>索引是否真的建过（用于决定要不要做收尾的内存回收）。</summary>
    public bool Built
    {
        get
        {
            lock (_sync)
            {
                return _index is not null;
            }
        }
    }

    /// <summary>
    /// 本轮是否真的扫过库。
    ///
    /// 与 <see cref="Built"/> 的区别：扫到了 0 项（或构建失败）时索引会被丢弃，
    /// 但扫描期间产生的临时对象仍然需要一次收尾回收，所以两个标志要分开。
    /// </summary>
    public bool Scanned
    {
        get
        {
            lock (_sync)
            {
                return _scanned;
            }
        }
    }

    /// <summary>
    /// 取索引；未启用或构建失败时返回 <c>null</c>（调用方回退到逐条搜索）。
    /// </summary>
    public EmbyLibraryIndex? Get(CancellationToken cancellationToken)
    {
        if (!_enabled)
        {
            return null;
        }

        lock (_sync)
        {
            if (_attempted)
            {
                return _index;
            }

            _attempted = true;
            var heapBefore = MemoryTrim.ManagedHeapMb();
            _logger.Info(
                $"开始构建 Emby 库索引（范围：{_scope.Describe()}，分页 " +
                (_pageSize > 0 ? $"{_pageSize} 项/页" : "关闭") +
                (_pageDelayMs > 0 ? $"，页间停 {_pageDelayMs}ms" : string.Empty) +
                $"，托管堆 {heapBefore} MB）。");

            try
            {
                _scanned = true;
                var built = EmbyLibraryIndex.Build(
                    _libraryManager,
                    _logger,
                    _scope,
                    _pageSize,
                    _pageDelayMs,
                    cancellationToken);

                if (built.ScannedCount == 0)
                {
                    // 空索引比「没有索引」更危险：查表永远 0 命中，而且不会抛异常，
                    // 整轮会静默变成「所有清单都被跳过」，日志还指向「番号写法不对」。
                    // 按「索引不可用」处理，让调用方回退逐条搜索
                    // （库真的为空时，回退搜索同样是 0 结果，没有副作用）。
                    _logger.Warn(
                        "Emby 库索引扫到 0 个视频项，本轮按「索引不可用」处理，回退逐条搜索。" +
                        "如果确认库里应该有片，请检查 Emby 日志里本轮的「索引查询第 N 页失败」。");
                    _index = null;
                }
                else
                {
                    if (built.Degraded)
                    {
                        _logger.Warn(
                            $"本轮索引可能残缺（{built.QueryFailureCount} 页查询失败，已扫到 {built.ScannedCount} 项）：" +
                            "未扫到的番号会被判为「Emby 里没有」。");
                    }

                    _index = built;
                }

                // 扫描期间的临时对象（每页几十 MB）在索引建完后立刻回收，
                // 否则它们会一直占着 LOH，直到下一次 GC 才吐出来。
                // 有人正在播放时只做非阻塞回收，避免 Stop-The-World 造成卡顿。
                MemoryTrim.Collect(_logger, "库索引构建完成", _canPauseForGc());
            }
            catch (OperationCanceledException)
            {
                _attempted = false;
                throw;
            }
            catch (Exception ex)
            {
                _index = null;
                _logger.Warn($"构建 Emby 库索引失败，本轮回退到逐条搜索匹配：{ex.Message}");
            }

            return _index;
        }
    }

    /// <summary>释放索引引用（一轮同步结束时调用）。</summary>
    public void Release()
    {
        lock (_sync)
        {
            _index = null;
            _attempted = false;
            _scanned = false;
        }
    }

    /// <summary>让调用方在收尾时按「是否有人播放」决定要不要阻塞回收。</summary>
    public bool CanPauseForGc() => _canPauseForGc();
}
