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
/// 而实际上托管对象早就死了。
///
/// 但强制 GC 是**阻塞**的（Stop-The-World）：大堆 + LOH 压缩可能让整个服务器停顿
/// 0.5-3 秒。正在播放 / 转码时停顿会直接变成卡顿，所以：
/// <list type="bullet">
/// <item>有人正在播放（未暂停）时只做非阻塞回收 —— 死对象照样回收，只是不做 LOH 压缩；</item>
/// <item>没人播放时才做带 LOH 压缩的阻塞回收，把大对象页真正还给系统。</item>
/// </list>
/// 另外只在大动作之后调用（索引构建完成 / 一轮同步结束），不做定时 GC ——
/// 定时强制 GC 反而会一直拖慢服务器。
/// </summary>
internal static class MemoryTrim
{
    /// <summary>托管堆大小（MB）。</summary>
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
    /// 回收一次。
    /// </summary>
    /// <param name="logger">日志。</param>
    /// <param name="reason">回收原因，会写进日志。</param>
    /// <param name="canPause">
    /// 是否允许阻塞整个进程。false（有人正在播放/转码）= 只做非阻塞回收，不压缩 LOH。
    /// </param>
    public static void Collect(ILogger logger, string reason, bool canPause)
    {
        var heapBefore = ManagedHeapMb();
        var workingSetBefore = WorkingSetMb();

        try
        {
            // LOH 默认不压缩，所以几十万个对象释放后页仍然是碎片；设一次 CompactOnce 让这次 GC 顺带整理。
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        }
        catch
        {
            // 某些运行时配置下不可设置，忽略即可，下面的 GC 仍然会回收。
        }

        try
        {
            if (canPause)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            else
            {
                // 后台回收：不暂停进程，死对象照样回收；LOH 碎片留到下一次空闲的阻塞回收再整理。
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            }
        }
        catch (Exception ex)
        {
            logger.Debug($"强制 GC 失败：{ex.Message}");
            return;
        }

        logger.Info(
            $"内存回收（{reason}{(canPause ? string.Empty : "，非阻塞：有会话正在播放")}）：" +
            $"托管堆 {heapBefore} MB → {ManagedHeapMb()} MB，进程占用 {workingSetBefore} MB → {WorkingSetMb()} MB。");
    }
}
