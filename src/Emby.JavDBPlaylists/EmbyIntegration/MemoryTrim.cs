using System.Diagnostics;
using System.Runtime;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>
/// 内存观测与回收。
///
/// 为什么需要它：Emby 服务器进程常年跑着，插件一次全库扫描会瞬时分配几十万个
/// <c>BaseItem</c> 对象（绝大多数落在 LOH 上）。.NET 的 Server GC 在空闲时不会把
/// 释放掉的页还给操作系统 —— 于是用户看到「内存涨上去就不下来」，
/// 而实际上托管对象早就死了。这里做两件事：
/// <list type="number">
/// <item>把托管堆 / 进程占用打进日志，让「涨了多少、回收了多少」有据可查。</item>
/// <item>在扫描结束后主动触发一次「压缩 LOH」的 GC，把大对象页还给系统。</item>
/// </list>
///
/// 只在大动作之后调用（索引构建完成 / 一轮同步结束），不做定时 GC ——
/// 定时强制 GC 反而会拖慢服务器。
/// </summary>
internal static class MemoryTrim
{
    /// <summary>托管堆大小（MB）。GC 回收后会立刻反映出来。</summary>
    public static long ManagedHeapMb() => GC.GetTotalMemory(forceFullCollection: false) / (1024 * 1024);

    /// <summary>进程工作集（MB）。注意：工作集回落的时机比托管堆慢。</summary>
    public static long WorkingSetMb()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64 / (1024 * 1024);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 主动回收并压缩大对象堆。
    /// </summary>
    /// <param name="logger">日志。</param>
    /// <param name="reason">回收原因，会写进日志。</param>
    public static void Collect(ILogger logger, string reason)
    {
        var heapBefore = ManagedHeapMb();
        var workingSetBefore = WorkingSetMb();

        try
        {
            // LOH 默认不压缩，所以 27 万个对象释放后页仍然是碎片；设一次 CompactOnce 让这次 GC 顺带整理。
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        }
        catch
        {
            // 某些运行时配置下不可设置，忽略即可，下面的 GC 仍然会回收。
        }

        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch (Exception ex)
        {
            logger.Debug($"强制 GC 失败：{ex.Message}");
            return;
        }

        logger.Info(
            $"内存回收（{reason}）：托管堆 {heapBefore} MB → {ManagedHeapMb()} MB，进程占用 {workingSetBefore} MB → {WorkingSetMb()} MB。");
    }
}
