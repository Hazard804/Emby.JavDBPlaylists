using System.Text.Json;
using System.Text.Json.Serialization;

namespace Emby.JavDBPlaylists.Updater;

/// <summary>GitHub Release 里我们关心的字段。</summary>
public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAsset>? Assets { get; set; }

    /// <summary>
    /// 解析 <c>/releases/latest</c> 的 JSON。
    ///
    /// 抽成公开静态方法是为了能拿真实响应做单测：字段名一旦写错（GitHub 全是下划线），
    /// 结果是「永远查不到更新」，而且不会报错 —— 这种静默失败最难查。
    /// </summary>
    public static GitHubRelease? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize<GitHubRelease>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
    }

    /// <summary>资产名列表（便于 <see cref="UpdateVersion.PickAsset"/> 使用）。</summary>
    public IReadOnlyList<string> AssetNames() =>
        (Assets ?? new List<GitHubAsset>())
        .Select(a => a.Name ?? string.Empty)
        .Where(name => name.Length > 0)
        .ToList();

    /// <summary>按名字找资产；找不到返回 <c>null</c>。</summary>
    public GitHubAsset? FindAsset(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return (Assets ?? new List<GitHubAsset>())
            .FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.DownloadUrl) &&
                string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Release 里的一个附件。</summary>
public sealed class GitHubAsset
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? DownloadUrl { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    /// <summary>形如 <c>sha256:abcd…</c>；老版本 API 不返回。</summary>
    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}
