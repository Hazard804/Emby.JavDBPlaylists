namespace Emby.JavDBPlaylists.Javdb;

/// <summary>JavDB 清单（片单）摘要。</summary>
public sealed class JavdbListInfo
{
    public JavdbListInfo(string id, string name, int movieCount, string owner, string source, bool isPrivate)
    {
        Id = id;
        Name = name;
        MovieCount = movieCount;
        Owner = owner;
        Source = source;
        IsPrivate = isPrivate;
    }

    /// <summary>清单 ID（JavDB 的短 ID，例如 <c>newb8X</c>）。</summary>
    public string Id { get; }

    public string Name { get; }

    /// <summary>源站给出的影片数；未知时为 0（不代表空清单）。</summary>
    public int MovieCount { get; }

    /// <summary>清单创建者（收藏的清单才有意义）。</summary>
    public string Owner { get; }

    /// <summary>来源：collected / mine / manual。</summary>
    public string Source { get; }

    public bool IsPrivate { get; }

    public override string ToString() => $"{Name} (ID:{Id}, {MovieCount} 部)";
}

/// <summary>清单内的一部作品。</summary>
public sealed class JavdbMovie
{
    public JavdbMovie(string workId, string code, string title, string releaseDate)
    {
        WorkId = workId;
        Code = code;
        Title = title;
        ReleaseDate = releaseDate;
    }

    /// <summary>JavDB 作品 ID（短 ID，可拼详情页）。</summary>
    public string WorkId { get; }

    /// <summary>番号，例如 <c>ABC-123</c>。可能为空（源站个别条目缺 number）。</summary>
    public string Code { get; }

    public string Title { get; }

    public string ReleaseDate { get; }
}

/// <summary>一次片单内容抓取的结果。</summary>
public sealed class JavdbListContent
{
    public JavdbListContent(
        IReadOnlyList<JavdbMovie> movies,
        int pagesFetched,
        bool truncated,
        bool completed)
    {
        Movies = movies;
        PagesFetched = pagesFetched;
        Truncated = truncated;
        Completed = completed;
    }

    public IReadOnlyList<JavdbMovie> Movies { get; }

    public int PagesFetched { get; }

    /// <summary>因为 MaxPagesPerList 限制而提前停止。</summary>
    public bool Truncated { get; }

    /// <summary>
    /// 是否完整抓取到最后一页。只有完整抓取才允许更新指纹 / 执行「移除缺失项」，
    /// 中途失败的结果不能当成「源清单变短了」。
    /// </summary>
    public bool Completed { get; }
}
