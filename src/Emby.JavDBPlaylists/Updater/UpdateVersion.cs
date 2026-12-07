using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Emby.JavDBPlaylists.Updater;

/// <summary>
/// 自动更新里所有「纯判断」逻辑。
///
/// 抽成静态纯函数是为了能做单测 —— 版本比较、资产挑选、摘要校验这些地方一旦错，
/// 后果是「要么永远不更新，要么把坏文件换上去」，都比不更新糟。
/// </summary>
public static class UpdateVersion
{
    /// <summary>默认资产名（GitHub Release 里上传的 dll 文件名）。</summary>
    public const string DefaultAssetName = "Emby.JavDBPlaylists.dll";

    private static readonly Regex VersionLike = new(@"\d+(\.\d+){0,3}", RegexOptions.Compiled);

    /// <summary>
    /// 把 Release 的 tag 解析成版本号。支持 <c>v1.7.0</c> / <c>1.7.0</c> / <c>v1.7.0-beta.1</c>
    /// （预发布后缀直接丢掉 —— <c>/releases/latest</c> 本来就不会返回预发布）。
    /// </summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        var text = tag.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var match = VersionLike.Match(text);
        if (!match.Success)
        {
            return null;
        }

        return Version.TryParse(match.Value, out var version) ? Normalize(version) : null;
    }

    /// <summary>补齐成 4 段，避免 <c>1.7.0</c>（revision = -1）与 <c>1.7.0.0</c> 比较时出现意外。</summary>
    public static Version Normalize(Version version) =>
        new(
            version.Major,
            version.Minor,
            Math.Max(version.Build, 0),
            Math.Max(version.Revision, 0));

    /// <summary>tag 是否比当前版本新。</summary>
    public static bool IsNewer(string? tag, Version current)
    {
        var parsed = ParseTag(tag);
        return parsed is not null && parsed > Normalize(current);
    }

    /// <summary>已解析的版本是否比当前版本新（直链模式下版本来自 dll 元数据，没有 tag）。</summary>
    public static bool IsNewer(Version candidate, Version current) => Normalize(candidate) > Normalize(current);

    /// <summary>
    /// 从 Release 的资产名里挑出插件 dll。
    /// 优先精确匹配；否则挑「以 .dll 结尾且不像符号/压缩包」的第一个；都不像就返回 null。
    /// </summary>
    public static string? PickAsset(IEnumerable<string>? assetNames)
    {
        if (assetNames is null)
        {
            return null;
        }

        var names = assetNames.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        var exact = names.FirstOrDefault(n => string.Equals(n, DefaultAssetName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        return names.FirstOrDefault(n =>
            n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !n.Contains(".pdb", StringComparison.OrdinalIgnoreCase) &&
            !n.Contains("symbols", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>下载内容是不是一个 Windows PE（托管 dll 也是 PE）：至少要是 <c>MZ</c> 开头且不太小。</summary>
    public static bool LooksLikeAssembly(ReadOnlySpan<byte> head, long totalLength) =>
        totalLength > 20_000 && head.Length >= 2 && head[0] == (byte)'M' && head[1] == (byte)'Z';

    /// <summary>
    /// 解析 GitHub 资产的 <c>digest</c>（形如 <c>sha256:abcd…</c>）。
    /// 老版本 API 不返回这个字段，此时返回 false（只能靠大小 + PE 头做粗略校验）。
    /// </summary>
    public static bool TryParseDigest(string? digest, out string hex)
    {
        hex = string.Empty;
        if (string.IsNullOrWhiteSpace(digest))
        {
            return false;
        }

        var text = digest.Trim();
        var colon = text.IndexOf(':');
        if (colon > 0)
        {
            var algorithm = text[..colon];
            if (!string.Equals(algorithm, "sha256", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            text = text[(colon + 1)..];
        }

        text = text.Trim().ToLowerInvariant();
        if (text.Length != 64 || !text.All(Uri.IsHexDigit))
        {
            return false;
        }

        hex = text;
        return true;
    }

    /// <summary>计算文件的 SHA256（小写 hex）。</summary>
    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>把版本号写成配置页 / 日志里好读的形式（1.6.1 / 1.6.1.2）。</summary>
    public static string Describe(Version? version)
    {
        if (version is null)
        {
            return "未知";
        }

        var normalized = Normalize(version);
        return normalized.Revision > 0
            ? $"{normalized.Major}.{normalized.Minor}.{normalized.Build}.{normalized.Revision}"
            : $"{normalized.Major}.{normalized.Minor}.{normalized.Build}";
    }
}
