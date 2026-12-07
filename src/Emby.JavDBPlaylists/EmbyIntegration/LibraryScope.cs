using System.Linq;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>一个被选中参与搜索的 Emby 媒体库。</summary>
public sealed class LibraryFolderSelection
{
    public LibraryFolderSelection(string itemId, string name, string collectionType, long internalId)
    {
        ItemId = itemId;
        Name = name;
        CollectionType = collectionType;
        InternalId = internalId;
    }

    public string ItemId { get; }

    public string Name { get; }

    public string CollectionType { get; }

    /// <summary>Emby 内部自增 ID，查询时用 <c>TopParentIds</c> 过滤。</summary>
    public long InternalId { get; }
}

/// <summary>
/// 搜索范围：只在用户勾选的媒体库里建索引 / 搜索。
///
/// 为什么要它：番号匹配要遍历整个视频库，10 万项的库和 2 万项的库差 5 倍时间与内存。
/// 用户的番号片通常在固定一两个库里，没必要每轮都扫全库。
/// </summary>
public sealed class LibraryScope
{
    /// <summary>未限制范围的空作用域（= 全库）。</summary>
    public static LibraryScope All { get; } = new(Array.Empty<LibraryFolderSelection>());

    private readonly long[] _internalIds;

    private LibraryScope(IReadOnlyList<LibraryFolderSelection> folders)
    {
        Folders = folders;
        _internalIds = folders.Select(f => f.InternalId).Distinct().ToArray();
    }

    public IReadOnlyList<LibraryFolderSelection> Folders { get; }

    /// <summary>true = 用户指定了库；false = 全库。</summary>
    public bool IsRestricted => Folders.Count > 0;

    /// <summary>用于 <c>InternalItemsQuery.TopParentIds</c>；未限制时为空数组。</summary>
    public long[] InternalIds => _internalIds;

    public string Describe() =>
        IsRestricted
            ? string.Join("、", Folders.Select(f => string.IsNullOrEmpty(f.CollectionType) ? f.Name : $"{f.Name}({f.CollectionType})"))
            : "全部媒体库";

    /// <summary>
    /// 把配置里的库 ID 解析成作用域。
    ///
    /// 配置了库但一个都解析不出来时直接抛异常：这种情况静默退回全库会让「省成本」的意图失效，
    /// 而且用户大概率是删库或换了服务器，需要显式告诉他。
    /// </summary>
    public static LibraryScope Resolve(string? configured, ILibraryManager libraryManager, ILogger logger)
    {
        var ids = LibrarySelection.Parse(configured, out var invalid);
        if (invalid.Count > 0)
        {
            logger.Warn(
                $"搜索范围里有 {invalid.Count} 项不是合法的媒体库 ID，已忽略：{string.Join(", ", invalid.Take(5))}");
        }

        if (ids.Count == 0)
        {
            return All;
        }

        var virtualFolders = libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>();
        var byId = new Dictionary<Guid, VirtualFolderInfo>();
        foreach (var folder in virtualFolders)
        {
            if (Guid.TryParse(folder.ItemId, out var guid))
            {
                byId[guid] = folder;
            }
        }

        var resolved = new List<LibraryFolderSelection>(ids.Count);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var info))
            {
                logger.Warn($"搜索范围里的媒体库 {id} 在 Emby 中不存在，已忽略。");
                continue;
            }

            var item = libraryManager.GetItemById(id);
            if (item is null)
            {
                logger.Warn($"搜索范围里的媒体库「{info.Name}」无法解析为库文件夹，已忽略。");
                continue;
            }

            resolved.Add(new LibraryFolderSelection(
                id.ToString("N"),
                string.IsNullOrWhiteSpace(info.Name) ? id.ToString("N") : info.Name!,
                info.CollectionType ?? string.Empty,
                item.InternalId));
        }

        if (resolved.Count == 0)
        {
            throw new InvalidOperationException(
                "配置的搜索媒体库都不存在（可能已被删除或换了服务器）。请在插件设置里重新勾选媒体库，或清空以搜索全库。");
        }

        logger.Info($"搜索范围限定为 {resolved.Count} 个媒体库：{string.Join("、", resolved.Select(f => f.Name))}。");
        return new LibraryScope(resolved);
    }
}
