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
    private readonly object _sync = new();

    private EmbyLibraryIndex? _index;
    private bool _attempted;

    public LibraryIndexProvider(
        ILibraryManager libraryManager,
        ILogger logger,
        LibraryScope scope,
        bool enabled,
        int pageSize)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _scope = scope;
        _enabled = enabled;
        _pageSize = pageSize <= 0 ? 0 : pageSize;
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
                $"，托管堆 {heapBefore} MB）。");

            try
            {
                _index = EmbyLibraryIndex.Build(_libraryManager, _logger, _scope, _pageSize, cancellationToken);

                // 扫描期间的临时对象（每页几十 MB）在索引建完后立刻回收，
                // 否则它们会一直占着 LOH，直到下一次 GC 才吐出来。
                MemoryTrim.Collect(_logger, "库索引构建完成");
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

    /// <summary>释放索引引用并回收（一轮同步结束时调用）。</summary>
    public void Release()
    {
        lock (_sync)
        {
            _index = null;
            _attempted = false;
        }
    }
}
