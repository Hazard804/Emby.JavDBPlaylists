using System.Text;
using System.Text.RegularExpressions;

namespace Emby.JavDBPlaylists.Sync;

/// <summary>番号的分解结果。</summary>
public readonly struct VideoCodeParts
{
    public VideoCodeParts(string prefix, string number, string suffix)
    {
        Prefix = prefix;
        Number = number;
        Suffix = suffix;
    }

    public string Prefix { get; }

    public string Number { get; }

    public string Suffix { get; }

    /// <summary>主番号（不含分片后缀），例如 <c>ABC123</c>。</summary>
    public string PrimaryKey => Prefix + Number;

    /// <summary>完整番号（含分片后缀），例如 <c>ABC123C</c>。</summary>
    public string FullKey => PrimaryKey + Suffix;

    /// <summary>
    /// 去掉前导数字的主番号（不含分片后缀），例如 <c>259LUXU-1234</c> → <c>LUXU1234</c>。
    ///
    /// JavDB 的片商前缀经常带数字（<c>259LUXU-1234</c>、<c>1PONDO-123456</c>），
    /// 而 Emby 文件名里常被省略成 <c>LUXU-1234</c>。前缀本身是字母（<c>T28</c>、<c>FC2PPV</c>）时为空。
    /// </summary>
    public string AliasPrimaryKey
    {
        get
        {
            var index = 0;
            while (index < Prefix.Length && Prefix[index] is >= '0' and <= '9')
            {
                index++;
            }

            if (index == 0 || index >= Prefix.Length)
            {
                return string.Empty;
            }

            return Prefix[index..] + Number;
        }
    }

    /// <summary>去掉前导数字的完整番号（含分片后缀），例如 <c>259LUXU-1234C</c> → <c>LUXU1234C</c>。</summary>
    public string AliasKey
    {
        get
        {
            var alias = AliasPrimaryKey;
            return alias.Length > 0 ? alias + Suffix : string.Empty;
        }
    }

    public bool IsValid => Prefix.Length > 0 && Number.Length > 0;
}

/// <summary>库索引的一次查表：键 + 置信分 + 命中说明（日志用）。</summary>
public readonly struct CodeLookupKey
{
    public CodeLookupKey(string key, int score, string field)
    {
        Key = key;
        Score = score;
        Field = field;
    }

    public string Key { get; }

    public int Score { get; }

    public string Field { get; }
}

/// <summary>
/// 番号归一化与匹配。
///
/// 难点在于同一个作品在不同来源里的写法不同：
/// JavDB 用 <c>ABC-123</c>，Emby 文件名可能是 <c>ABC-123-C.mp4</c>、
/// <c>[Group] abc_123 4K.mp4</c>、<c>ABC123.mp4</c>。所以匹配不能做字符串相等，
/// 而是把两边都拆成「前缀 + 数字 + 可选分片后缀」，再按键比较。
/// </summary>
public static class VideoCodeMatcher
{
    /// <summary>从任意文本里扫描番号候选（用于 Emby 文件名/标题）。</summary>
    private static readonly Regex CodeScanPattern = new(
        @"[0-9]{0,4}[A-Z][A-Z0-9]{1,11}[-_\s]*\d{2,7}(?:[-_\s]*[A-Z]{1,3}\d{0,2})?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 归一化：全角转半角、转大写、去掉所有非字母数字。
    /// <c>abc-123</c> → <c>ABC123</c>。
    /// </summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var raw in value)
        {
            var ch = ToHalfWidth(raw);
            if (ch is >= 'a' and <= 'z')
            {
                builder.Append((char)(ch - 32));
            }
            else if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    /// <summary>解析番号；非法输入返回 <see cref="VideoCodeParts.IsValid"/> = false。</summary>
    public static bool TryParse(string? code, out VideoCodeParts parts)
    {
        parts = default;
        var halfWidth = ToHalfWidthString(code ?? string.Empty).Trim();
        if (halfWidth.Length == 0)
        {
            return false;
        }

        // 先按「分隔符形式」解析：T28-123 / ABC-123-C / FC2-PPV-1234567 / 259LUXU-1234。
        // 直接归一化再切会把 T28-123 切成 T + 28123，把 FC2-PPV 切成 PPV，
        // 把 259LUXU-1234 切成空（前缀不是「一个可选数字 + 字母」）。
        var separated = Regex.Match(
            halfWidth,
            @"(?<prefix>[0-9]{0,4}[A-Za-z][A-Za-z0-9]{0,11}(?:-[A-Za-z][A-Za-z0-9]{0,11}){0,2})[-_\s]+(?<number>\d{2,7})(?:[-_\s]+(?<suffix>[A-Za-z]{1,3}\d{0,2}))?(?![0-9A-Za-z])",
            RegexOptions.CultureInvariant);

        if (separated.Success)
        {
            parts = new VideoCodeParts(
                Normalize(separated.Groups["prefix"].Value),
                separated.Groups["number"].Value,
                Normalize(separated.Groups["suffix"].Value));

            if (parts.IsValid)
            {
                return true;
            }
        }

        // 无分隔符（ABC123 / abc123C / 259LUXU1234）：整体归一化后按「字母前缀 + 数字」重新切分。
        // prefix 必须以字母结尾 —— 否则贪婪匹配会把 ABC123 切成 ABC1 + 23。
        var normalized = Normalize(halfWidth);
        var match = Regex.Match(
            normalized,
            @"^(?<prefix>[0-9]{0,4}[A-Z](?:[A-Z0-9]*[A-Z])?)(?<number>\d{2,7})(?<suffix>[A-Z]{1,3}\d{0,2})?$",
            RegexOptions.CultureInvariant);

        if (match.Success)
        {
            parts = new VideoCodeParts(
                match.Groups["prefix"].Value,
                match.Groups["number"].Value,
                match.Groups["suffix"].Value);
            return parts.IsValid;
        }

        // 兜底：整串当作前缀（怪格式），只做整体比较。
        parts = new VideoCodeParts(normalized, string.Empty, string.Empty);
        return true;
    }

    /// <summary>
    /// 生成库索引的查表顺序（按置信度降序）：
    /// 完整番号 → 主番号 → 去数字前缀的完整番号 → 去数字前缀的主番号。
    ///
    /// 抽成纯函数是为了能单测「259LUXU-1234 会去查哪个键」这类规则 ——
    /// 索引本身依赖 Emby 的 BaseItem，测起来太重。
    /// </summary>
    public static IReadOnlyList<CodeLookupKey> BuildLookupKeys(string? code)
    {
        if (!TryParse(code, out var parts) || !parts.IsValid)
        {
            return Array.Empty<CodeLookupKey>();
        }

        var keys = new List<CodeLookupKey>(4)
        {
            new(parts.FullKey, 100, "index:full")
        };

        if (!string.Equals(parts.PrimaryKey, parts.FullKey, StringComparison.Ordinal))
        {
            keys.Add(new CodeLookupKey(parts.PrimaryKey, 92, "index:primary"));
        }

        if (parts.AliasKey.Length > 0)
        {
            keys.Add(new CodeLookupKey(parts.AliasKey, 86, "index:alias"));
        }

        if (parts.AliasPrimaryKey.Length > 0 &&
            !string.Equals(parts.AliasPrimaryKey, parts.AliasKey, StringComparison.Ordinal))
        {
            keys.Add(new CodeLookupKey(parts.AliasPrimaryKey, 82, "index:alias-primary"));
        }

        return keys;
    }

    /// <summary>去掉分片后缀，返回主番号（用于「-C 版本」回退搜索）。</summary>
    public static string ToPrimaryCode(string? code)
    {
        return TryParse(code, out var parts) && parts.Number.Length > 0 ? parts.PrimaryKey : Normalize(code);
    }

    /// <summary>把番号转成 JavDB 常见展示形式（ABC123 → ABC-123）。</summary>
    public static string ToDisplayCode(string? code)
    {
        if (!TryParse(code, out var parts) || parts.Number.Length == 0)
        {
            return Normalize(code);
        }

        var suffix = parts.Suffix.Length > 0 ? "-" + parts.Suffix : string.Empty;
        return $"{parts.Prefix}-{parts.Number}{suffix}";
    }

    /// <summary>
    /// 判断 <paramref name="text"/>（Emby 的 Name / OriginalTitle / 文件名）是否指向目标番号。
    /// 返回 0 表示不匹配；分数越高越可信，用于多版本排序。
    /// </summary>
    public static int Score(string? targetCode, string? text)
    {
        if (!TryParse(targetCode, out var target) || target.Number.Length == 0)
        {
            return 0;
        }

        var haystack = Normalize(text);
        if (haystack.Length == 0)
        {
            return 0;
        }

        // 完整键（含分片）优先：ABC123C 不能只靠 ABC123 命中，否则 C 版和正片会混淆。
        if (target.FullKey.Length > target.PrimaryKey.Length)
        {
            if (string.Equals(haystack, target.FullKey, StringComparison.Ordinal))
            {
                return 100;
            }

            if (ContainsWithBoundary(haystack, target.FullKey))
            {
                return 95;
            }
        }

        if (string.Equals(haystack, target.PrimaryKey, StringComparison.Ordinal))
        {
            return 92;
        }

        if (ContainsWithBoundary(haystack, target.PrimaryKey))
        {
            return 85;
        }

        // 整体字符串被组名/画质标签粘住时（[Group] abc_123 4K → GROUPABC1234K），
        // 上面的边界判断会失败。退回「扫描文本里的番号候选」再比一次。
        foreach (Match match in CodeScanPattern.Matches(ToHalfWidthString(text!)))
        {
            if (!TryParse(match.Value, out var candidate) || !candidate.IsValid)
            {
                continue;
            }

            if (string.Equals(candidate.FullKey, target.FullKey, StringComparison.Ordinal))
            {
                return 90;
            }

            if (string.Equals(candidate.PrimaryKey, target.PrimaryKey, StringComparison.Ordinal))
            {
                return 84;
            }
        }

        // 最后才是「去数字前缀」：JavDB 写 259LUXU-1234，Emby 文件名常写成 LUXU-1234。
        // 边界判断在这里同样生效 —— 正文是 300LUXU1234 时，LUXU1234 前一位是数字，
        // 判不匹配，所以不会把两个不同片商的同号作品混在一起。
        var aliasKey = target.AliasKey;
        if (aliasKey.Length > 0 && ContainsWithBoundary(haystack, aliasKey))
        {
            return 78;
        }

        var aliasPrimary = target.AliasPrimaryKey;
        if (aliasPrimary.Length > 0 && ContainsWithBoundary(haystack, aliasPrimary))
        {
            return 74;
        }

        return 0;
    }

    /// <summary>
    /// 扫描文本里所有可解析的番号片段（保留原始写法，交给调用方再解析）。
    /// 全库索引靠它把每个媒体的标题/文件名拆成可比较的键。
    /// </summary>
    public static IReadOnlyList<string> ScanCodeStrings(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var halfWidth = ToHalfWidthString(text);
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in CodeScanPattern.Matches(halfWidth))
        {
            if (!TryParse(match.Value, out var parts) || !parts.IsValid)
            {
                continue;
            }

            if (seen.Add(parts.FullKey))
            {
                results.Add(match.Value);
            }
        }

        return results;
    }

    /// <summary>提取文本里所有看起来像番号的片段（排查日志用）。</summary>
    public static IReadOnlyList<string> ExtractCandidates(string? text)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in ScanCodeStrings(text))
        {
            if (!TryParse(raw, out var parts) || parts.Number.Length == 0)
            {
                continue;
            }

            if (seen.Add(parts.PrimaryKey))
            {
                results.Add(parts.PrimaryKey);
            }
        }

        return results;
    }

    /// <summary>
    /// 带边界判断的包含：目标前面不能紧邻字母/数字（避免 XABC123 命中 ABC123），
    /// 目标后面不能紧邻数字（避免 ABC1234 命中 ABC123），但允许字母后缀（分片）。
    /// </summary>
    private static bool ContainsWithBoundary(string haystack, string needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return false;
        }

        var index = 0;
        while (index <= haystack.Length - needle.Length)
        {
            var found = haystack.IndexOf(needle, index, StringComparison.Ordinal);
            if (found < 0)
            {
                return false;
            }

            var beforeOk = found == 0 || !IsAlphaNumeric(haystack[found - 1]);
            var afterIndex = found + needle.Length;
            var afterOk = afterIndex >= haystack.Length || !IsDigit(haystack[afterIndex]);

            if (beforeOk && afterOk)
            {
                return true;
            }

            index = found + 1;
        }

        return false;
    }

    private static bool IsAlphaNumeric(char ch) =>
        ch is >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool IsDigit(char ch) => ch is >= '0' and <= '9';

    private static char ToHalfWidth(char ch)
    {
        if (ch == '\u3000')
        {
            return ' ';
        }

        if (ch is >= '\uFF01' and <= '\uFF5E')
        {
            return (char)(ch - 0xFEE0);
        }

        return ch;
    }

    private static string ToHalfWidthString(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(ToHalfWidth(ch));
        }

        return builder.ToString();
    }
}
