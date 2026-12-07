using System.Linq;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.EmbyIntegration;

/// <summary>一个被选中参与搜索的 Emby 媒体库。</summary>
public sealed class LibraryFolderSelection
{
    public LibraryFolderSelection(
        string itemId,
        string name,
        string collectionType,
        long internalId,
        IReadOnlyList<string> locations)
    {
        ItemId = itemId;
        Name = name;
        CollectionType = collectionType;
        InternalId = internalId;
        Locations = locations;
    }

    /// <summary>VirtualFolder 的 ItemId 原值（可能是 GUID，也可能是某些改版里的数字串）。</summary>
    public string ItemId { get; }

    public string Name { get; }

    public string CollectionType { get; }

    /// <summary>Emby 内部自增 ID；0 = 没解析出来（此时靠路径前缀过滤）。</summary>
    public long InternalId { get; }

    /// <summary>库的根路径（<c>VirtualFolderInfo.Locations</c>），用于没有 InternalId 时按路径过滤。</summary>
    public IReadOnlyList<string> Locations { get; }
}

/// <summary>
/// 搜索范围：只在用户勾选的媒体库里建索引 / 搜索。
///
/// 为什么要它：番号匹配要遍历整个视频库，10 万项的库和 2 万项的库差 5 倍时间与内存。
/// 用户的番号片通常在固定一两个库里，没必要每轮都扫全库。
///
/// 为什么解析这么啰嗦：不同 Emby 发行版给的库标识不一样 ——
/// 标准版给 GUID，带「神医助手」之类的改版给纯数字（<c>"87998"</c>）。
/// 所以三种都认：ItemId（GUID 或数字）、InternalId、库名。
/// 拿到 InternalId 就按 <c>TopParentIds</c> 过滤；拿不到就退回「全库查询 + 路径前缀过滤」，
/// 结果同样正确，只是索引阶段省不掉遍历。
/// </summary>
public sealed class LibraryScope
{
    /// <summary>未限制范围的空作用域（= 全库）。</summary>
    public static LibraryScope All { get; } = new(Array.Empty<LibraryFolderSelection>());

    private readonly long[] _internalIds;

    /// <summary>每个库的 Locations 预先规范化好：索引要为 27 万项逐个比较路径，每次重算太浪费。</summary>
    private readonly string[][] _folderPrefixes;

    private LibraryScope(IReadOnlyList<LibraryFolderSelection> folders)
    {
        Folders = folders;
        _internalIds = folders.Select(f => f.InternalId).Where(id => id > 0).Distinct().ToArray();
        _folderPrefixes = folders
            .Select(f => (f.Locations ?? Array.Empty<string>())
                .Select(LibraryPathMatcher.NormalizeLocation)
                .Where(prefix => prefix.Length > 0)
                .ToArray())
            .ToArray();
    }

    public IReadOnlyList<LibraryFolderSelection> Folders { get; }

    /// <summary>true = 用户指定了库；false = 全库。</summary>
    public bool IsRestricted => Folders.Count > 0;

    /// <summary>用于 <c>InternalItemsQuery.TopParentIds</c>；为空表示要靠路径过滤。</summary>
    public long[] InternalIds => _internalIds;

    /// <summary>
    /// 是否所有选中的库都拿到了 InternalId。
    /// false 时不能只用 <c>TopParentIds</c> 查询，否则会漏库；调用方应改为全库查询后按路径过滤。
    /// </summary>
    public bool CanFilterByTopParent => IsRestricted && _internalIds.Length == Folders.Count;

    public string Describe() =>
        IsRestricted
            ? string.Join(
                "、",
                Folders.Select(f => string.IsNullOrEmpty(f.CollectionType) ? f.Name : $"{f.Name}({f.CollectionType})"))
            : "全部媒体库";

    /// <summary>
    /// 媒体项是否属于选中的库。未限制范围时恒为 true。
    ///
    /// 路径比较兼容 Windows 与 Linux：统一分隔符、忽略大小写、按目录边界匹配
    /// （<c>T:\影视\电影</c> 与 <c>T:\影视\电影2</c> 是不同库）。
    /// </summary>
    public bool MatchesPath(string? itemPath)
    {
        if (!IsRestricted)
        {
            return true;
        }

        return IndexOfFolder(itemPath) >= 0;
    }

    /// <summary>
    /// 媒体项属于第几个所选库；-1 = 不属于任何所选库（或未限制范围时恒为 -1）。
    ///
    /// 批量扫描时用它同时完成「范围过滤」和「按库计数」，一次路径规范化只算一次。
    /// </summary>
    public int IndexOfFolder(string? itemPath)
    {
        if (!IsRestricted || _folderPrefixes.Length == 0)
        {
            return -1;
        }

        var normalized = LibraryPathMatcher.NormalizeItemPath(itemPath);
        if (normalized.Length == 0)
        {
            return -1;
        }

        for (var i = 0; i < _folderPrefixes.Length; i++)
        {
            var prefixes = _folderPrefixes[i];
            for (var j = 0; j < prefixes.Length; j++)
            {
                if (LibraryPathMatcher.IsUnderNormalized(normalized, prefixes[j]))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// 把配置里的库标识解析成作用域。
    ///
    /// 支持三种写法：VirtualFolder 的 ItemId（GUID / 数字）、Emby 内部 ID、库名。
    /// 配置了库但一个都解析不出来时直接抛异常：静默退回全库会让「省成本」的意图失效，
    /// 而且用户大概率是删库或换了服务器，需要显式告诉他。
    /// </summary>
    public static LibraryScope Resolve(string? configured, ILibraryManager libraryManager, ILogger logger)
    {
        var tokens = LibrarySelection.Parse(configured);
        if (tokens.Count == 0)
        {
            return All;
        }

        var virtualFolders = libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>();

        // 库文件夹的实体列表：标准版靠它拿到 GUID 对应的 InternalId；
        // 数字型 ItemId 的改版靠「库名 → 实体」反查，比直接相信「数字就是 InternalId」可靠。
        var collectionFolders = LoadCollectionFolders(libraryManager);

        // 预先算出每个库的 InternalId。
        var internalIdByItemId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in virtualFolders)
        {
            internalIdByItemId[folder.ItemId ?? string.Empty] =
                ResolveInternalId(folder, libraryManager, collectionFolders);
        }

        var resolved = new List<LibraryFolderSelection>(tokens.Count);
        var unresolved = new List<string>();

        foreach (var token in tokens)
        {
            var folder = FindFolder(token, virtualFolders, internalIdByItemId);
            if (folder is null)
            {
                unresolved.Add(token);
                continue;
            }

            internalIdByItemId.TryGetValue(folder.ItemId ?? string.Empty, out var internalId);

            resolved.Add(new LibraryFolderSelection(
                folder.ItemId ?? token,
                string.IsNullOrWhiteSpace(folder.Name) ? (folder.ItemId ?? token) : folder.Name!,
                folder.CollectionType ?? string.Empty,
                internalId,
                (folder.Locations ?? Array.Empty<string>())
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .ToArray()));
        }

        if (unresolved.Count > 0)
        {
            logger.Warn(
                $"搜索范围里有 {unresolved.Count} 项在 Emby 里找不到对应的媒体库，已忽略：" +
                $"{string.Join(", ", unresolved.Take(5))}" +
                (unresolved.Count > 5 ? " 等" : string.Empty));
        }

        if (resolved.Count == 0)
        {
            throw new InvalidOperationException(
                "配置的搜索媒体库都不存在（可能已被删除、改名，或换了服务器）。" +
                "请在插件设置里重新勾选媒体库，或清空搜索范围以搜索全库。");
        }

        var noInternalId = resolved.Count(f => f.InternalId <= 0);
        if (noInternalId > 0)
        {
            logger.Info(
                $"搜索范围里有 {noInternalId} 个库拿不到内部 ID，本轮改为「全库查询 + 路径过滤」" +
                "（结果一样准确，只是索引阶段省不掉遍历）。");
        }

        logger.Info(
            $"搜索范围限定为 {resolved.Count} 个媒体库：{string.Join("、", resolved.Select(f => f.Name))}。");

        return new LibraryScope(resolved);
    }

    private static VirtualFolderInfo? FindFolder(
        string token,
        IReadOnlyList<VirtualFolderInfo> folders,
        IReadOnlyDictionary<string, long> internalIdByItemId)
    {
        var trimmed = token.Trim();
        var normalizedGuid = Guid.TryParse(trimmed, out var guid) ? guid.ToString("N") : null;

        // 1) ItemId 直配（GUID 归一化后比较，数字直接比较）
        foreach (var folder in folders)
        {
            var itemId = folder.ItemId;
            if (string.IsNullOrWhiteSpace(itemId))
            {
                continue;
            }

            if (string.Equals(itemId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return folder;
            }

            if (normalizedGuid is not null &&
                Guid.TryParse(itemId, out var folderGuid) &&
                folderGuid.ToString("N") == normalizedGuid)
            {
                return folder;
            }
        }

        // 2) Emby 内部 ID
        if (long.TryParse(trimmed, out var internalId))
        {
            foreach (var folder in folders)
            {
                if (internalIdByItemId.TryGetValue(folder.ItemId ?? string.Empty, out var folderInternalId) &&
                    folderInternalId == internalId)
                {
                    return folder;
                }
            }
        }

        // 3) 库名（忽略大小写）
        foreach (var folder in folders)
        {
            if (!string.IsNullOrWhiteSpace(folder.Name) &&
                string.Equals(folder.Name!.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return folder;
            }
        }

        return null;
    }

    private static long ResolveInternalId(
        VirtualFolderInfo folder,
        ILibraryManager libraryManager,
        IReadOnlyList<BaseItem> collectionFolders)
    {
        if (Guid.TryParse(folder.ItemId, out var guid))
        {
            try
            {
                return libraryManager.GetItemById(guid)?.InternalId ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        // 数字型 ItemId 的改版：不直接相信「数字就是 InternalId」，
        // 先用库名在 CollectionFolder 实体里反查，查不到才退回按数字解析。
        if (!string.IsNullOrWhiteSpace(folder.Name))
        {
            var byName = collectionFolders.FirstOrDefault(item =>
                string.Equals(item.Name, folder.Name!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName.InternalId;
            }
        }

        return long.TryParse(folder.ItemId, out var numericId) ? numericId : 0;
    }

    /// <summary>拉一遍媒体库根节点（数量等于库数量，开销可忽略）。</summary>
    private static IReadOnlyList<BaseItem> LoadCollectionFolders(ILibraryManager libraryManager)
    {
        try
        {
            return libraryManager.GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "CollectionFolder" },
                    Recursive = true
                }) ?? Array.Empty<BaseItem>();
        }
        catch
        {
            return Array.Empty<BaseItem>();
        }
    }
}
