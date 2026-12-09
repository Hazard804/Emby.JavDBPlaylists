using System;
using System.Collections.Generic;
using System.Linq;
using Emby.JavDBPlaylists.MultiUser;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Model.Plugins;

namespace Emby.JavDBPlaylists;

/// <summary>
/// JavDB 片单来源。
/// </summary>
public enum JavdbListSource
{
    /// <summary>只同步「收藏的清单」（/v1/users/collected_lists）。</summary>
    Collected = 0,

    /// <summary>只同步「我创建的清单」（/v1/lists/simple）。</summary>
    Mine = 1,

    /// <summary>两者都同步（按清单 ID 去重）。</summary>
    Both = 2,

    /// <summary>只同步手工填写的清单 ID。</summary>
    Manual = 3
}

/// <summary>
/// 播放列表更新策略。
/// </summary>
public enum PlaylistUpdateMode
{
    /// <summary>增量：保留已有条目，只补缺失项（安全，默认）。</summary>
    Incremental = 0,

    /// <summary>重建：删除旧列表后按源顺序重建（顺序最准，但删除与创建之间有一个窗口期）。</summary>
    Rebuild = 1
}

/// <summary>
/// 插件配置。属性名同时是配置页 JS 里读写的键名，改名必须同步改 config.js。
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    // ── JavDB 账号 ────────────────────────────────────────────────────────

    /// <summary>
    /// JavDB App API 根地址。源站会换域名，换域名时只改这里。
    /// </summary>
    public string JavdbBaseUrl { get; set; } = "https://jdforrepam.com/api";

    /// <summary>JavDB 登录用户名（邮箱或用户名）。</summary>
    public string JavdbUsername { get; set; } = string.Empty;

    /// <summary>JavDB 登录密码。仅保存在插件配置文件中，不会写入日志。</summary>
    public string JavdbPassword { get; set; } = string.Empty;

    // ── 片单选择 ──────────────────────────────────────────────────────────

    /// <summary>片单来源。</summary>
    public JavdbListSource ListSource { get; set; } = JavdbListSource.Collected;

    /// <summary>手工指定的清单 ID，逗号/换行分隔（ListSource=Manual 时生效，也用于 Both 的补充）。</summary>
    public string ManualListIds { get; set; } = string.Empty;

    /// <summary>只同步这些清单 ID（留空 = 不限制）。</summary>
    public string IncludeListIds { get; set; } = string.Empty;

    /// <summary>永远跳过这些清单 ID。</summary>
    public string ExcludeListIds { get; set; } = string.Empty;

    /// <summary>名称必须包含任一关键字（留空 = 不限制），逗号分隔。</summary>
    public string IncludeNameKeywords { get; set; } = string.Empty;

    /// <summary>名称包含任一关键字就跳过，逗号分隔。</summary>
    public string ExcludeNameKeywords { get; set; } = string.Empty;

    /// <summary>单次运行最多同步多少个清单（防止一次跑太久）。</summary>
    public int MaxListsPerRun { get; set; } = 30;

    /// <summary>每个清单最多翻多少页（24 部/页）。50 页 = 1200 部。</summary>
    public int MaxPagesPerList { get; set; } = 50;

    // ── 限流（核心：登录态请求必须极慢） ──────────────────────────────────

    /// <summary>登录态请求最小间隔（秒）。默认 12 秒，即最慢约 5 次/分钟。</summary>
    public int AuthRequestMinDelaySeconds { get; set; } = 12;

    /// <summary>登录态请求最大间隔（秒）。默认 20 秒，实际间隔在 [min,max] 内随机。</summary>
    public int AuthRequestMaxDelaySeconds { get; set; } = 20;

    /// <summary>匿名请求（片单内容）最小间隔（毫秒）。默认 1500ms。</summary>
    public int AnonymousRequestMinDelayMs { get; set; } = 1500;

    /// <summary>匿名请求最大间隔（毫秒）。默认 3500ms。</summary>
    public int AnonymousRequestMaxDelayMs { get; set; } = 3500;

    /// <summary>命中 HTTP 429 后的登录态冷却分钟数。</summary>
    public int RateLimitCooldownMinutes { get; set; } = 10;

    /// <summary>命中 BannedUser / 风控文案后的冷却分钟数。</summary>
    public int BannedCooldownMinutes { get; set; } = 60;

    // ── Emby 播放列表 ─────────────────────────────────────────────────────

    /// <summary>
    /// 播放列表名称模板。可用占位符：{name} 清单名、{id} JavDB 清单 ID、{count} 源片单数量、
    /// {user} 归属用户名（多用户模式建议保留）。
    /// 默认带 ID 后缀，保证幂等匹配与同名清单区分。
    /// </summary>
    public string PlaylistNameTemplate { get; set; } = "{name} [JavDB:{id}]";

    /// <summary>更新策略。</summary>
    public PlaylistUpdateMode UpdateMode { get; set; } = PlaylistUpdateMode.Incremental;

    /// <summary>
    /// 是否把所有清单合并到一个 Emby 播放列表（默认关闭：一个 JavDB 清单对应一个播放列表）。
    /// </summary>
    public bool MergeIntoSinglePlaylist { get; set; } = false;

    /// <summary>合并模式下的播放列表名称。</summary>
    public string MergedPlaylistName { get; set; } = "JavDB 收藏清单";

    /// <summary>
    /// 播放列表归属用户（Emby 用户名或用户 ID）。留空 = 第一个管理员。
    /// Emby 的播放列表是全局可见的，但需要一个 owner 才能创建。
    /// </summary>
    public string PlaylistOwnerUser { get; set; } = string.Empty;

    /// <summary>同一番号在 Emby 有多个版本（1080p/4K/合集）时，是否全部加入。</summary>
    public bool MatchMultipleVersions { get; set; } = true;

    // ── 多用户 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 是否启用「每个 Emby 用户一份配置、各自拥有自己的播放列表」。
    /// 关闭 = 旧行为：整台服务器只有一份配置、一个归属用户。
    /// 打开但一个用户配置都没有时，仍然按旧行为跑（用全局配置）。
    /// </summary>
    public bool EnableMultiUserPlaylists { get; set; } = false;

    /// <summary>
    /// 是否允许普通用户自助配置自己的片单（账号、开关、名称模板）。
    /// 可见范围始终只有管理员能改，不受这个开关影响。
    /// </summary>
    public bool AllowUserSelfService { get; set; } = true;

    /// <summary>管理员新建用户配置时，默认的可见范围。</summary>
    public PlaylistVisibility DefaultUserVisibility { get; set; } = PlaylistVisibility.Private;

    // ── 性能与安全 ────────────────────────────────────────────────────────

    /// <summary>
    /// 用「全库索引」匹配番号（推荐）。
    /// 关闭后回退为逐条 SearchTerm 搜索 —— 后者受 Emby 分词影响，259LUXU-1234 这类
    /// 带数字前缀的番号容易搜不到。
    /// </summary>
    public bool UseLibraryIndex { get; set; } = true;

    /// <summary>
    /// 只在指定的 Emby 媒体库里搜索（VirtualFolder 的 ItemId，逗号/换行分隔；留空 = 全库）。
    /// 库越少，建索引和查询的范围越小 —— 番号片通常只放在一两个库里。
    /// </summary>
    public string SearchLibraryIds { get; set; } = string.Empty;

    /// <summary>
    /// 建索引时每页从 Emby 拉多少项。
    /// 分页是为了压住内存峰值：27 万项的库一次性读出来会瞬时分配数百 MB 的媒体对象，
    /// 而分页后同时活着的只有一页。设为 0 = 一次性全量查询（旧行为，峰值最高）。
    /// </summary>
    public int IndexPageSize { get; set; } = 20_000;

    /// <summary>
    /// 索引扫描时每页之间停顿多少毫秒。
    ///
    /// 大库扫描是「单核跑满 + 连续数据库查询」，会跟播放 / 转码 / 刮削抢资源。
    /// 留一点空隙（默认 150ms，14 页也就多 2 秒），让 Emby 的其他线程能插进来。
    /// 0 = 不停顿（最快，但对正在播放的会话更不友好）。
    /// </summary>
    public int IndexPageDelayMs { get; set; } = 150;

    /// <summary>Emby 库搜索并发数（仅索引构建失败、回退搜索时生效）。</summary>
    public int EmbySearchConcurrency { get; set; } = 4;

    /// <summary>源清单指纹未变化时跳过整个清单（省 JavDB 请求）。</summary>
    public bool SkipUnchangedPlaylists { get; set; } = true;

    /// <summary>演练模式：只计算不写入 Emby，日志里输出将要做的事。</summary>
    public bool DryRun { get; set; } = false;

    /// <summary>单次任务最长运行分钟数，超时后优雅停止。</summary>
    public int MaxRunMinutes { get; set; } = 240;

    /// <summary>输出每个番号的匹配细节（排查用，正常可关）。</summary>
    public bool VerboseMatchingLog { get; set; } = false;

    /// <summary>同一次运行中，单个清单连续失败多少次后终止整轮（防止账号被封时刷屏）。</summary>
    public int AbortAfterConsecutiveFailures { get; set; } = 3;

    // ── 自动更新 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 是否自动检查并安装插件更新（GitHub Release）。
    /// 关闭后「立即检查」按钮仍然可用。
    /// </summary>
    public bool AutoUpdateEnabled { get; set; } = true;

    /// <summary>两次检查之间至少间隔多少小时（防止 GitHub API 每分钟被刷）。</summary>
    public int AutoUpdateCheckHours { get; set; } = 6;

    /// <summary>
    /// 换好文件后是否在「没人播放、同步任务也没在跑」时自动重启 Emby 让新版本生效。
    /// 关闭则只换文件，等你自己方便时重启。
    /// </summary>
    public bool AutoUpdateRestart { get; set; } = true;

    /// <summary>更新来源仓库（owner/repo）。分叉自己维护时改这里。</summary>
    public string UpdateRepository { get; set; } = "Hazard804/Emby.JavDBPlaylists";

    /// <summary>GitHub API 根地址。网络受限时改成可用的镜像或代理。</summary>
    public string UpdateApiBaseUrl { get; set; } = "https://api.github.com";

    /// <summary>
    /// 检查更新的方式：
    /// <list type="bullet">
    /// <item><c>auto</c>（默认）：先走 API，失败或被限流时自动切到 Release 直链；</item>
    /// <item><c>api</c>：只用 API（需要配额，未认证 60 次/小时/IP）；</item>
    /// <item><c>direct</c>：只用 Release 直链，完全不碰 api.github.com（没有任何 API 配额消耗）。</item>
    /// </list>
    /// 直链的原理：<c>github.com/{repo}/releases/latest/download/{dll}</c> 会 302 到带 tag 的地址，
    /// 一个 HEAD 就能拿到版本号，属于普通网页跳转，与 API 限流无关。
    /// </summary>
    public string UpdateCheckMode { get; set; } = "auto";

    /// <summary>
    /// Release 直链的基址。默认 <c>https://github.com</c>。
    /// 走镜像时填前缀形式，例如 <c>https://ghproxy.net/https://github.com</c>。
    /// </summary>
    public string UpdateWebBaseUrl { get; set; } = "https://github.com";

    /// <summary>Release 里 dll 资产的文件名（直链探测要用它拼地址）。</summary>
    public string UpdateAssetName { get; set; } = "Emby.JavDBPlaylists.dll";

    /// <summary>
    /// 校验配置并返回错误列表（空列表 = 通过）。配置页保存前也会调用同一套规则的前端版本。
    /// </summary>
    /// <param name="requireCredentials">
    /// 是否要求全局 JavDB 账号。多用户模式下允许全局账号为空 —— 由每个用户自己的配置提供。
    /// </param>
    public IReadOnlyList<string> Validate(bool requireCredentials = true)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(JavdbBaseUrl) ||
            !Uri.TryCreate(JavdbBaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add("JavDB API 地址必须是合法的 http/https 绝对地址。");
        }

        if (requireCredentials && ListSource != JavdbListSource.Manual)
        {
            if (string.IsNullOrWhiteSpace(JavdbUsername))
            {
                errors.Add("未填写 JavDB 用户名（除「仅手工清单」模式外必填）。");
            }

            if (string.IsNullOrWhiteSpace(JavdbPassword))
            {
                errors.Add("未填写 JavDB 密码（除「仅手工清单」模式外必填）。");
            }
        }

        if (ListSource == JavdbListSource.Manual && string.IsNullOrWhiteSpace(ManualListIds))
        {
            errors.Add("片单来源为「仅手工清单」时，必须填写至少一个清单 ID。");
        }

        ValidateRange(AuthRequestMinDelaySeconds, AuthRequestMaxDelaySeconds, 5, 600, "登录态请求间隔（秒）", errors);
        ValidateRange(AnonymousRequestMinDelayMs, AnonymousRequestMaxDelayMs, 200, 120_000, "匿名请求间隔（毫秒）", errors);

        if (MaxListsPerRun < 1 || MaxListsPerRun > 500)
        {
            errors.Add("单次最多同步清单数必须在 1-500 之间。");
        }

        if (MaxPagesPerList < 1 || MaxPagesPerList > 500)
        {
            errors.Add("每清单最多页数必须在 1-500 之间。");
        }

        if (EmbySearchConcurrency < 1 || EmbySearchConcurrency > 16)
        {
            errors.Add("Emby 搜索并发必须在 1-16 之间。");
        }

        // 0 是「不分页」的显式写法，允许；其余必须在合理区间，否则一次查询就能把内存打满。
        if (IndexPageSize != 0 && (IndexPageSize < 500 || IndexPageSize > 200_000))
        {
            errors.Add("索引分页大小必须是 0（不分页）或 500-200000 之间。");
        }

        if (IndexPageDelayMs < 0 || IndexPageDelayMs > 2_000)
        {
            errors.Add("索引页间停顿必须在 0-2000 毫秒之间。");
        }

        if (AutoUpdateCheckHours < 1 || AutoUpdateCheckHours > 168)
        {
            errors.Add("自动更新检查间隔必须在 1-168 小时之间。");
        }

        var repository = (UpdateRepository ?? string.Empty).Trim();
        if (repository.Length > 0 &&
            (repository.Count(ch => ch == '/') != 1 || repository.Any(char.IsWhiteSpace) || repository.StartsWith('/') || repository.EndsWith('/')))
        {
            errors.Add("更新仓库必须写成 owner/repo（例如 Hazard804/Emby.JavDBPlaylists）。");
        }

        if (!string.IsNullOrWhiteSpace(UpdateApiBaseUrl) &&
            (!Uri.TryCreate(UpdateApiBaseUrl, UriKind.Absolute, out var updateUri) ||
             (updateUri.Scheme != Uri.UriSchemeHttp && updateUri.Scheme != Uri.UriSchemeHttps)))
        {
            errors.Add("GitHub API 地址必须是合法的 http/https 绝对地址。");
        }

        var checkMode = (UpdateCheckMode ?? string.Empty).Trim().ToLowerInvariant();
        if (checkMode is not ("auto" or "api" or "direct"))
        {
            errors.Add("检查更新方式必须是 auto（自动降级）/ api（只用 API）/ direct（只用直链）。");
        }

        if (!string.IsNullOrWhiteSpace(UpdateWebBaseUrl) &&
            (!Uri.TryCreate(UpdateWebBaseUrl, UriKind.Absolute, out var webUri) ||
             (webUri.Scheme != Uri.UriSchemeHttp && webUri.Scheme != Uri.UriSchemeHttps)))
        {
            errors.Add("Release 直链基址必须是合法的 http/https 绝对地址（默认 https://github.com）。");
        }

        var assetName = (UpdateAssetName ?? string.Empty).Trim();
        if (assetName.Length == 0 || assetName.Contains('/') || assetName.Contains('\\'))
        {
            errors.Add("Release 资产名不能为空，也不能包含路径分隔符。");
        }

        if (MaxRunMinutes < 5 || MaxRunMinutes > 1440)
        {
            errors.Add("单次任务最长运行时间必须在 5-1440 分钟之间。");
        }

        if (string.IsNullOrWhiteSpace(PlaylistNameTemplate) || !PlaylistNameTemplate.Contains("{name}"))
        {
            errors.Add("播放列表名称模板必须包含 {name} 占位符。");
        }

        if (MergeIntoSinglePlaylist && string.IsNullOrWhiteSpace(MergedPlaylistName))
        {
            errors.Add("合并模式必须填写合并后的播放列表名称。");
        }

        if (BannedCooldownMinutes < RateLimitCooldownMinutes)
        {
            errors.Add("封禁冷却时间不应短于普通限流冷却时间。");
        }

        // 搜索范围允许 GUID / 内部 ID / 库名三种写法，这里只做体量检查 ——
        // 「是否真的存在这个库」要等运行时拿到 VirtualFolders 才能判断，
        // 放在校验里会把「数字型 ItemId 的改版服务器」直接判死（真实踩过）。
        var libraryTokens = LibrarySelection.Parse(SearchLibraryIds);
        if (libraryTokens.Count > 64)
        {
            errors.Add($"搜索范围里有 {libraryTokens.Count} 项，太多了；只勾选确实要搜番号的库，或留空搜索全库。");
        }

        foreach (var token in libraryTokens.Where(t => !LibrarySelection.LooksLikeIdentifier(t)))
        {
            errors.Add($"搜索范围里有无法识别的项：{token}");
            break;
        }

        if (!Enum.IsDefined(typeof(PlaylistVisibility), DefaultUserVisibility))
        {
            errors.Add("默认可见范围取值不合法。");
        }

        return errors;
    }

    /// <summary>
    /// 生成某个用户的「有效配置」：账号 / 名称模板 / 搜索范围支持按用户覆盖，
    /// 其余（限流、更新策略、性能参数）沿用全局，避免每个用户都要重配一遍。
    /// </summary>
    public PluginConfiguration ForUser(UserPlaylistProfile profile)
    {
        var clone = (PluginConfiguration)MemberwiseClone();
        clone.JavdbUsername = profile.EffectiveUsername(this);
        clone.JavdbPassword = profile.EffectivePassword(this);
        clone.PlaylistNameTemplate = profile.EffectiveNameTemplate(this);
        clone.SearchLibraryIds = profile.EffectiveSearchLibraryIds(this);
        clone.PlaylistOwnerUser = profile.UserId;
        return clone;
    }

    /// <summary>
    /// 用配置页上「还没保存」的账号密码覆盖这份配置（通常用在 <see cref="ForUser"/> 的副本上）。
    ///
    /// 只覆盖非空值：密码框留空表示「沿用已保存的密码」，这是配置页一直以来的约定，
    /// 空串不能当成「把密码改成空」—— 真那样做会让定时任务拿着空密码去登录。
    /// </summary>
    public void ApplyCredentialOverrides(string? username, string? password)
    {
        var user = (username ?? string.Empty).Trim();
        if (user.Length > 0)
        {
            JavdbUsername = user;
        }

        var pass = (password ?? string.Empty).Trim();
        if (pass.Length > 0)
        {
            JavdbPassword = pass;
        }
    }

    private static void ValidateRange(
        int min,
        int max,
        int allowedMin,
        int allowedMax,
        string label,
        List<string> errors)
    {
        if (min < allowedMin || min > allowedMax || max < allowedMin || max > allowedMax)
        {
            errors.Add($"{label}必须在 {allowedMin}-{allowedMax} 之间。");
            return;
        }

        if (min > max)
        {
            errors.Add($"{label}的最小值不能大于最大值（当前 {min} > {max}）。");
        }
    }
}
