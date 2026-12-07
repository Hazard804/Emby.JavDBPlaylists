using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Updater;

/// <summary>直链探测结果。</summary>
public sealed class DirectProbe
{
    /// <summary>可直接下载的绝对地址（含 tag 的那一跳，或 200 直回的地址）。</summary>
    public string AssetUrl { get; init; } = string.Empty;

    /// <summary>从重定向地址里解析出的 tag；拿不到时为 <c>null</c>（此时只能下载后读 dll 元数据判版本）。</summary>
    public string? Tag { get; init; }

    /// <summary>原始重定向目标，便于把「为什么没解析出 tag」写进日志。</summary>
    public string RawLocation { get; init; } = string.Empty;
}

/// <summary>
/// 绕过 GitHub API 的版本探测。
///
/// 背景：<c>api.github.com</c> 未认证配额是 **每 IP 每小时 60 次**，被限流后返回 403/429。
/// 而 Release 资产的下载链接是普通网页跳转，跟 API 配额完全无关。
///
/// 关键技巧：<c>https://github.com/{owner}/{repo}/releases/latest/download/{资产名}</c>
/// 会 302 到 <c>.../releases/download/{tag}/{资产名}</c> —— 一个 HEAD 请求就能拿到 tag，
/// 既不用 API，也不用下载 300KB。实测在 API 配额耗尽（remaining=0）时依然正常工作。
/// </summary>
public static class DirectReleaseProbe
{
    /// <summary>默认基址。<c>UpdateWebBaseUrl</c> 为空时用它。</summary>
    public const string DefaultWebBaseUrl = "https://github.com";

    /// <summary>规范化基址：去空白、去尾斜杠；空值退回默认。</summary>
    public static string WebBase(string? configured)
    {
        var value = (configured ?? string.Empty).Trim().TrimEnd('/');
        return value.Length == 0 ? DefaultWebBaseUrl : value;
    }

    /// <summary>
    /// 校验并规范化 <c>owner/repo</c>。写错形式直接抛异常，避免拼出无意义的 URL 再去猜失败原因。
    /// </summary>
    public static string RepoSlug(string? repository)
    {
        var slug = (repository ?? string.Empty).Trim().Trim('/');
        if (slug.Length == 0 || slug.Count(ch => ch == '/') != 1 ||
            slug.Any(char.IsWhiteSpace) || slug.StartsWith('/') || slug.EndsWith('/'))
        {
            throw new InvalidOperationException(
                $"更新仓库标识「{repository}」不是 owner/repo 形式（例如 Hazard804/Emby.JavDBPlaylists）。");
        }

        return slug;
    }

    /// <summary><c>https://github.com/{repo}/releases/latest/download/{asset}</c></summary>
    public static string BuildLatestAssetUrl(string webBase, string slug, string assetName) =>
        $"{webBase}/{slug}/releases/latest/download/{Uri.EscapeDataString(assetName)}";

    /// <summary><c>https://github.com/{repo}/releases/download/{tag}/{asset}</c></summary>
    public static string BuildAssetUrl(string webBase, string slug, string tag, string assetName) =>
        $"{webBase}/{slug}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}";

    /// <summary>
    /// 从重定向目标里取 tag：<c>.../releases/download/v1.8.1/Emby.JavDBPlaylists.dll</c> → <c>v1.8.1</c>。
    /// 不是资产下载地址（例如 <c>/releases/tag/v1.8.1</c> 或登录页）时返回 <c>null</c>。
    /// </summary>
    public static string? ParseTagFromLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        const string marker = "/releases/download/";
        var index = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var rest = location[(index + marker.Length)..];

        var end = rest.IndexOfAny(new[] { '/', '?', '#' });
        var tag = end < 0 ? rest : rest[..end];

        tag = Uri.UnescapeDataString(tag).Trim();
        return tag.Length == 0 ? null : tag;
    }

    /// <summary>
    /// HEAD 探一下最新 Release 的资产地址。
    ///
    /// 返回 <c>null</c> 表示「这条路也不通」（仓库不存在 / 没有正式 Release / 网络不通），
    /// 原因写进日志。返回结果的 <see cref="DirectProbe.Tag"/> 可能为空 ——
    /// 某些镜像/代理不重定向而是直接回 200，此时仍可下载，只是版本要下载后从 dll 元数据读。
    /// </summary>
    public static async Task<DirectProbe?> HeadAsync(
        HttpClient http,
        string url,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "Emby.JavDBPlaylists-Updater");
        request.Headers.TryAddWithoutValidation("Accept", "*/*");

        try
        {
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var status = (int)response.StatusCode;

            if (status is >= 300 and < 400)
            {
                var location = response.Headers.Location?.ToString();
                if (string.IsNullOrWhiteSpace(location))
                {
                    logger.Warn($"Release 直链返回 {status} 但没有 Location 头，无法定位资产。");
                    return null;
                }

                var absolute = new Uri(new Uri(url), location).ToString();
                var tag = ParseTagFromLocation(absolute);

                if (tag is null)
                {
                    logger.Warn(
                        $"Release 直链重定向到了非资产地址（{absolute}）。" +
                        "多半是这个仓库没有正式 Release，或资产名不对。");
                    return null;
                }

                return new DirectProbe { Tag = tag, AssetUrl = absolute, RawLocation = absolute };
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                logger.Warn($"Release 直链 404：{url}");
                return null;
            }

            if (response.IsSuccessStatusCode)
            {
                // 代理/镜像可能直接吐文件而不再重定向：拿不到 tag，但地址本身可用。
                logger.Info("Release 直链直接返回内容（未重定向），版本将在下载后从 dll 元数据读取。");
                return new DirectProbe { Tag = null, AssetUrl = url, RawLocation = url };
            }

            logger.Warn($"Release 直链探测返回 {status} {response.ReasonPhrase}：{url}");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.Warn($"Release 直链探测失败（{ex.GetType().Name}）：{ex.Message}");
            return null;
        }
    }
}
