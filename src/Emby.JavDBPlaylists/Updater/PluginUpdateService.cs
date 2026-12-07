using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Emby.JavDBPlaylists.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Updater;

/// <summary>一次更新检查 / 安装的结果。</summary>
public sealed class UpdateOutcome
{
    /// <summary>disabled / skipped / up-to-date / downloaded / applied / failed。</summary>
    public string Status { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public string CurrentVersion { get; init; } = string.Empty;

    public string LatestVersion { get; init; } = string.Empty;

    public bool PendingRestart { get; init; }

    public bool RestartRequested { get; init; }

    /// <summary>失败时的详细诊断（目前是插件 dll 定位过程），便于配置页直接展示。</summary>
    public string? Diagnostics { get; init; }

    public bool Ok => Status is "up-to-date" or "downloaded" or "applied";
}

/// <summary>
/// 插件自更新：查 GitHub Release → 下载 dll → 换文件 → （空闲且允许时）重启 Emby。
///
/// 为什么不用 Emby 官方插件商店：本插件没有发布到官方 catalog，
/// <c>IInstallationManager.GetLatestCompatibleVersion</c> 只会查官方仓库，拿不到我们。
/// 所以走自己发 Release 的路子。
///
/// 换文件的关键结论（在 Windows 上实测过，见 .tools/diag/swap）：
/// 已加载的 dll **不能删**（UnauthorizedAccessException），但**可以改名**。
/// 因此流程是：新文件先落成 <c>.new</c> → 原名改成 <c>.old</c> → <c>.new</c> 换到正式路径。
/// 运行中的进程继续用改名后的旧映像，下次启动才加载新 dll；
/// <c>.old</c> 要等重启后（不再被占用）才能删。
/// </summary>
public static class PluginUpdateService
{
    private const string UserAgent = "Emby.JavDBPlaylists-Updater";

    /// <summary>更新可能从计划任务和配置页同时触发，串行化避免同时换文件。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// 计划任务由 DI 构造，能拿到 IApplicationHost / ISessionManager；
    /// 配置页的 HTTP 接口拿不到（Emby 用无参构造创建 IService），所以在这里转存一份。
    /// </summary>
    private static IApplicationHost? _host;

    private static ISessionManager? _sessions;

    /// <summary>由计划任务在构造时调用。</summary>
    public static void Register(IApplicationHost? host, ISessionManager? sessions)
    {
        _host ??= host;
        _sessions ??= sessions;
    }

    /// <summary>配置页「立即检查」入口：只下载并换文件，绝不重启（用户还在页面上）。</summary>
    public static Task<UpdateOutcome> RunFromUiAsync(
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken) =>
        RunAsync(config, logger, _host, _sessions, force: true, allowRestart: false, cancellationToken);

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(120)
    };

    /// <summary>当前插件版本。</summary>
    public static Version CurrentVersion =>
        typeof(Plugin).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>读取状态（配置页展示用；不触发任何网络请求）。</summary>
    public static UpdateState LoadState(ILogger logger)
    {
        var dir = Plugin.Instance?.StateDirectory;
        return dir is null ? new UpdateState() : new UpdateStateStore(dir, logger).Load();
    }

    /// <summary>
    /// 检查并按需安装。
    /// </summary>
    /// <param name="config">插件配置。</param>
    /// <param name="logger">日志。</param>
    /// <param name="host">应用宿主（为空则只换文件、不通知不重启）。</param>
    /// <param name="sessions">会话（判断是否有人在播放）。</param>
    /// <param name="force">true = 忽略检查间隔（配置页「立即检查」）。</param>
    /// <param name="allowRestart">false = 只下载并换文件，绝不重启（配置页手动检查时用）。</param>
    public static Task<UpdateOutcome> RunAsync(
        PluginConfiguration config,
        ILogger logger,
        IApplicationHost? host,
        ISessionManager? sessions,
        bool force,
        bool allowRestart,
        CancellationToken cancellationToken)
    {
        // 不能直接用 typeof(Plugin).Assembly.Location：Emby 用 byte[] 加载插件，那里是空字符串。
        // 拿不到路径就换不了文件，所以先按 PluginsPath 探测，并把诊断一并带进结果。
        var location = ResolveCurrentDllLocation(logger);

        if (location.Found)
        {
            logger.Info($"自动更新：插件 dll 位于 {location.Path}");
        }
        else
        {
            logger.Warn($"自动更新：定位插件 dll 失败，本次无法换文件。诊断如下：\n{location.Diagnostics}");
        }

        return RunCoreAsync(
            config,
            logger,
            host,
            sessions,
            force,
            allowRestart,
            currentVersion: CurrentVersion,
            stateDirectory: Plugin.Instance?.StateDirectory,
            pluginDllPath: location.Path ?? string.Empty,
            cancellationToken,
            dllPathDiagnostics: location.Diagnostics);
    }

    /// <summary>定位成功后的缓存：同一个进程里插件 dll 路径不会变，状态接口反复调用时不必反复扫目录。</summary>
    private static DllLocation? _cachedDllLocation;

    /// <summary>
    /// 定位当前正在运行的插件 dll（配置页「运行状态」也用它展示路径与诊断）。
    ///
    /// Emby 以 <c>Assembly.Load(byte[])</c> 加载插件，<see cref="System.Reflection.Assembly.Location"/>
    /// 为空字符串；因此必须从 <c>IApplicationPaths.PluginsPath</c> 反推。
    /// 只缓存成功结果 —— 失败可能是插件目录暂时不可读，下次还要重新探测。
    /// </summary>
    public static DllLocation ResolveCurrentDllLocation(ILogger logger)
    {
        if (_cachedDllLocation is { Found: true } cached)
        {
            return cached;
        }

        var assembly = typeof(Plugin).Assembly;

        string? location = null;
        Version? version = null;
        string? name = null;

        try
        {
            location = assembly.Location;
            name = assembly.GetName().Name;
            version = assembly.GetName().Version;
        }
        catch (Exception ex)
        {
            logger.Debug($"读取插件程序集信息失败（忽略）：{ex.Message}");
        }

        var plugin = Plugin.Instance;

        var result = PluginDllLocator.Resolve(
            plugin?.PluginsPath,
            location,
            name,
            version,
            plugin?.ProgramDataPath);

        if (result.Found)
        {
            _cachedDllLocation = result;
        }

        return result;
    }

    /// <summary>
    /// 可注入状态目录与插件 dll 路径的版本。
    ///
    /// 生产环境由上面的 <c>RunAsync</c> 传真实路径；诊断脚本（.tools/diag/update）传临时目录，
    /// 就能在不开 Emby 的情况下把「检查 → 下载 → 校验 → 换文件」整条链路跑一遍。
    /// </summary>
    public static async Task<UpdateOutcome> RunCoreAsync(
        PluginConfiguration config,
        ILogger logger,
        IApplicationHost? host,
        ISessionManager? sessions,
        bool force,
        bool allowRestart,
        Version currentVersion,
        string? stateDirectory,
        string pluginDllPath,
        CancellationToken cancellationToken,
        string? dllPathDiagnostics = null)
    {
        var currentText = UpdateVersion.Describe(currentVersion);

        if (!config.AutoUpdateEnabled && !force)
        {
            return new UpdateOutcome
            {
                Status = "disabled",
                Message = "自动更新未启用（可在插件设置里打开）。",
                CurrentVersion = currentText
            };
        }

        if (string.IsNullOrWhiteSpace(stateDirectory))
        {
            return new UpdateOutcome
            {
                Status = "failed",
                Message = "插件状态目录不可用，无法保存更新状态。",
                CurrentVersion = currentText
            };
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = new UpdateStateStore(stateDirectory, logger);
            var state = store.Load();
            state.CurrentVersion = currentText;

            // 重启后 .old 不再被占用，顺手清掉；.new 是上次失败留下的半成品。
            CleanupSiblings(pluginDllPath, currentVersion, state.StagedVersion, logger);

            var hours = Math.Clamp(config.AutoUpdateCheckHours, 1, 168);
            if (!force &&
                state.LastCheckUtc is { } lastCheck &&
                DateTimeOffset.UtcNow - lastCheck < TimeSpan.FromHours(hours))
            {
                return new UpdateOutcome
                {
                    Status = "skipped",
                    Message = $"距离上次检查不足 {hours} 小时（上次 {lastCheck.ToLocalTime():yyyy-MM-dd HH:mm}）。",
                    CurrentVersion = currentText,
                    LatestVersion = state.LatestVersion,
                    PendingRestart = state.PendingRestart
                };
            }

            GitHubRelease release;
            try
            {
                release = await FetchLatestAsync(config, logger, cancellationToken).ConfigureAwait(false)
                          ?? throw new InvalidOperationException("GitHub 返回了空的 Release。");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                state.LastCheckUtc = DateTimeOffset.UtcNow;
                state.LastStatus = "failed";
                state.LastMessage = ex.Message;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                logger.Warn($"检查插件更新失败：{ex.Message}");
                return new UpdateOutcome
                {
                    Status = "failed",
                    Message = "检查更新失败：" + ex.Message,
                    CurrentVersion = currentText,
                    LatestVersion = state.LatestVersion,
                    PendingRestart = state.PendingRestart
                };
            }

            state.LastCheckUtc = DateTimeOffset.UtcNow;

            var latestVersion = UpdateVersion.ParseTag(release.TagName);
            var latestText = UpdateVersion.Describe(latestVersion);

            if (latestVersion is null)
            {
                state.LastStatus = "failed";
                state.LastMessage = $"无法解析版本号：{release.TagName}";
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                return new UpdateOutcome
                {
                    Status = "failed",
                    Message = state.LastMessage,
                    CurrentVersion = currentText
                };
            }

            state.LatestVersion = latestText;
            state.LatestPublishedUtc = release.PublishedAt;

            if (!UpdateVersion.IsNewer(release.TagName, currentVersion))
            {
                state.LastStatus = "up-to-date";
                state.LastMessage = $"已是最新版本 {currentText}。";
                state.PendingRestart = false;
                await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                logger.Info($"插件已是最新版本（{currentText}，远端 {latestText}）。");
                return new UpdateOutcome
                {
                    Status = "up-to-date",
                    Message = state.LastMessage,
                    CurrentVersion = currentText,
                    LatestVersion = latestText
                };
            }

            logger.Info($"发现插件新版本：{latestText}（当前 {currentText}），开始下载。");

            // 已经下过同一个版本就不用重复下载（手动检查 + 计划任务都可能触发）。
            var stagedFile = ResolveStagedFile(stateDirectory, state);
            if (stagedFile is null ||
                !string.Equals(state.StagedVersion, latestText, StringComparison.OrdinalIgnoreCase))
            {
                stagedFile = await DownloadAsync(config, release, latestText, stateDirectory, logger, cancellationToken)
                    .ConfigureAwait(false);
                if (stagedFile is null)
                {
                    state.LastStatus = "failed";
                    state.LastMessage = "下载失败或文件校验不通过（详见日志）。";
                    await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                    return new UpdateOutcome
                    {
                        Status = "failed",
                        Message = state.LastMessage,
                        CurrentVersion = currentText,
                        LatestVersion = latestText
                    };
                }

                state.StagedVersion = latestText;
                state.StagedPath = Path.GetRelativePath(stateDirectory, stagedFile);
            }

            // 换文件：重启后才会真正加载新 dll。
            //
            // 如果上一轮已经换过（PendingRestart + 文件哈希已等于最新版），就不要再换一次：
            // 此时插件目录里的 dll 已经是新版，再换只会把「新版」备份成 .old，
            // 而且 .old 还被占用、改名必然失败，白白刷一条失败日志。
            // 这种状态下唯一还要做的事就是「看看现在能不能重启」。
            var alreadyInPlace = IsStagedFileAlreadyInPlace(state, latestText, pluginDllPath, stagedFile);

            if (alreadyInPlace)
            {
                logger.Info($"插件 {latestText} 的文件已就位，等待重启生效（本轮不再替换）。");
            }
            else
            {
                var swapped = TrySwapIntoPlace(stagedFile, pluginDllPath, logger, out var swapMessage);
                if (!swapped)
                {
                    // 定位失败时只有一句「拿不到路径」等于没说：把整个探测过程写进状态与日志。
                    if (!string.IsNullOrWhiteSpace(dllPathDiagnostics))
                    {
                        swapMessage = $"{swapMessage} 定位过程：{PluginDllLocator.Summarize(new DllLocation { Diagnostics = dllPathDiagnostics })}";
                        logger.Warn($"插件 dll 定位诊断：\n{dllPathDiagnostics}");
                    }

                    state.LastStatus = "downloaded";
                    state.LastMessage = swapMessage;
                    await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                    logger.Warn($"插件 {latestText} 已下载，但替换文件失败：{swapMessage}");

                    return new UpdateOutcome
                    {
                        Status = "downloaded",
                        Message = $"已下载 {latestText}，但替换文件失败：{swapMessage}",
                        CurrentVersion = currentText,
                        LatestVersion = latestText,
                        Diagnostics = dllPathDiagnostics
                    };
                }
            }

            state.LastStatus = "applied";
            state.LastMessage = $"已替换为 {latestText}，重启 Emby 后生效。";
            state.PendingRestart = true;
            state.AppliedUtc = DateTimeOffset.UtcNow;

            try
            {
                host?.NotifyPendingRestart();
            }
            catch (Exception ex)
            {
                logger.Debug($"通知「需要重启」失败（忽略）：{ex.Message}");
            }

            await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

            var restartRequested = false;
            if (allowRestart && config.AutoUpdateRestart)
            {
                restartRequested = TryRestart(config, logger, host, sessions, latestText);
            }

            if (!restartRequested)
            {
                logger.Warn(
                    $"插件已更新到 {latestText}，但需要重启 Emby 才生效（未被重启是因为：自动重启关闭 / 有会话在播放 / 同步任务在跑 / 宿主不支持自重启）。");
            }

            return new UpdateOutcome
            {
                Status = "applied",
                Message = restartRequested
                    ? $"已更新到 {latestText}，正在重启 Emby。"
                    : $"已更新到 {latestText}，重启 Emby 后生效。",
                CurrentVersion = currentText,
                LatestVersion = latestText,
                PendingRestart = true,
                RestartRequested = restartRequested
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    // ── 网络 ──────────────────────────────────────────────────────────────

    private static async Task<GitHubRelease?> FetchLatestAsync(
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var slug = (config.UpdateRepository ?? string.Empty).Trim().Trim('/');
        if (slug.Length == 0 || !slug.Contains('/'))
        {
            throw new InvalidOperationException($"更新仓库标识「{config.UpdateRepository}」不是 owner/repo 形式。");
        }

        var baseUrl = string.IsNullOrWhiteSpace(config.UpdateApiBaseUrl)
            ? "https://api.github.com"
            : config.UpdateApiBaseUrl.Trim().TrimEnd('/');

        var url = $"{baseUrl}/repos/{slug}/releases/latest";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"仓库或 Release 不存在（{slug}）。如果仓库是私有的，自动更新无法使用。");
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
        {
            throw new InvalidOperationException(
                "GitHub API 限流（未登录 60 次/小时）。降低「检查间隔」即可，无需处理。");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub API 返回 {(int)response.StatusCode} {response.ReasonPhrase}。");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var release = GitHubRelease.Parse(json);

        if (release is null)
        {
            throw new InvalidOperationException("GitHub 返回的 Release JSON 无法解析。");
        }

        logger.Debug(
            $"更新检查：{slug} 最新 tag={release.TagName}，资产 {release.Assets?.Count ?? 0} 个。");

        return release;
    }

    private static async Task<string?> DownloadAsync(
        PluginConfiguration config,
        GitHubRelease release,
        string versionText,
        string stateDirectory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var pickedName = UpdateVersion.PickAsset(release.AssetNames());
        var asset = release.FindAsset(pickedName);

        if (asset?.DownloadUrl is null)
        {
            logger.Warn($"Release {release.TagName} 里没有找到 {UpdateVersion.DefaultAssetName} 资产。");
            return null;
        }

        var directory = Path.Combine(stateDirectory, "updates", versionText);
        Directory.CreateDirectory(directory);

        var target = Path.Combine(directory, UpdateVersion.DefaultAssetName);
        var partPath = target + ".part";

        using (var request = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            using var response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.Warn($"下载插件 dll 失败：HTTP {(int)response.StatusCode}。");
                return null;
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var destination = File.Create(partPath);

            await source.CopyToAsync(destination, 81920, cancellationToken).ConfigureAwait(false);
        }

        var length = new FileInfo(partPath).Length;
        var head = new byte[4];
        await using (var stream = File.OpenRead(partPath))
        {
            _ = await stream.ReadAsync(head, cancellationToken).ConfigureAwait(false);
        }

        if (!UpdateVersion.LooksLikeAssembly(head, length))
        {
            logger.Warn($"下载的文件不像托管 dll（{length} 字节），已丢弃。可能命中了代理的错误页面。");
            TryDelete(partPath, logger);
            return null;
        }

        if (UpdateVersion.TryParseDigest(asset.Digest, out var expected))
        {
            var actual = UpdateVersion.ComputeSha256(partPath);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                logger.Warn($"SHA256 不匹配（期望 {expected}，实际 {actual}），已丢弃下载文件。");
                TryDelete(partPath, logger);
                return null;
            }

            logger.Info($"下载完成并通过 SHA256 校验：{length} 字节。");
        }
        else
        {
            logger.Info($"下载完成（{length} 字节）。该 Release 未提供 digest，仅做了 PE 头与大小校验。");
        }

        File.Move(partPath, target, overwrite: true);
        return target;
    }

    // ── 换文件 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 上一轮是否已经把同一个版本换到插件目录（此时唯一要做的是重启）。
    /// 路径为空或文件缺失必须安全返回 false —— 否则 <c>ComputeSha256("")</c> 会抛异常让整轮更新失败。
    /// </summary>
    private static bool IsStagedFileAlreadyInPlace(
        UpdateState state,
        string latestText,
        string pluginDllPath,
        string stagedFile)
    {
        if (!state.PendingRestart ||
            !string.Equals(state.StagedVersion, latestText, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(pluginDllPath) ||
            !File.Exists(pluginDllPath) ||
            !File.Exists(stagedFile))
        {
            return false;
        }

        try
        {
            return string.Equals(
                UpdateVersion.ComputeSha256(pluginDllPath),
                UpdateVersion.ComputeSha256(stagedFile),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 把下载好的 dll 换到正在使用的插件路径上。
    ///
    /// 顺序很重要：先把新文件完整落成 <c>.new</c> 并核对大小，再改名旧文件 ——
    /// 任何一步失败都能回到「原文件仍在」的状态，绝不会出现插件目录里没有 dll。
    /// </summary>
    private static bool TrySwapIntoPlace(string stagedFile, string currentPath, ILogger logger, out string message)
    {
        message = string.Empty;

        if (string.IsNullOrWhiteSpace(currentPath))
        {
            message = "没定位到插件 dll 路径，无法替换（Emby 以 byte[] 加载插件，Assembly.Location 为空）。";
            return false;
        }

        if (!File.Exists(currentPath))
        {
            message = $"定位到的插件 dll 已不存在：{currentPath}";
            return false;
        }

        if (!File.Exists(stagedFile))
        {
            message = "已下载的文件不见了（可能被清理）。";
            return false;
        }

        logger.Info($"准备替换插件 dll：{currentPath}");

        var pendingPath = currentPath + ".new";
        var backupPath = currentPath + ".old";

        try
        {
            File.Copy(stagedFile, pendingPath, overwrite: true);

            if (new FileInfo(pendingPath).Length != new FileInfo(stagedFile).Length)
            {
                TryDelete(pendingPath, logger);
                message = "复制到插件目录后大小不一致（磁盘写满？）。";
                return false;
            }

            // 上次留下的 .old 若还占用（没重启过）就换个名字，别删不掉就卡住更新。
            if (File.Exists(backupPath))
            {
                var retired = backupPath + "." + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                try
                {
                    File.Move(backupPath, retired);
                }
                catch (Exception ex)
                {
                    logger.Debug($"旧备份 {backupPath} 无法重命名（忽略）：{ex.Message}");
                }
            }

            try
            {
                // 已加载的 dll 不能删，但可以改名（Windows 上实测通过）。
                File.Move(currentPath, backupPath);
            }
            catch (Exception ex)
            {
                TryDelete(pendingPath, logger);
                message = $"无法重命名当前 dll（{ex.GetType().Name}）：{ex.Message}";
                return false;
            }

            try
            {
                File.Move(pendingPath, currentPath);
            }
            catch (Exception ex)
            {
                // 尽力恢复现场：把备份改回去，插件目录必须始终有一个可加载的 dll。
                try
                {
                    File.Move(backupPath, currentPath);
                }
                catch (Exception restoreEx)
                {
                    logger.ErrorException("恢复旧 dll 失败，插件目录可能缺少 dll：{0}", restoreEx, currentPath);
                }

                TryDelete(pendingPath, logger);
                message = $"替换 dll 失败（{ex.GetType().Name}）：{ex.Message}";
                return false;
            }

            message = "已替换，重启后生效。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"替换 dll 异常（{ex.GetType().Name}）：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 清理上次更新留下的半成品。
    ///
    /// <c>.new</c> 是没换成功的残留，随时可以删。
    /// <c>.old</c> 是**回滚用的备份**：只有确认「新版本已经在跑」（当前版本 ≥ 已替换的版本）才删。
    /// 否则万一新 dll 加载不了，用户还能把 <c>.old</c> 改名回去。
    /// 运行中删不掉也没关系 —— 它被旧映像占着，正是我们想要的效果。
    /// </summary>
    private static void CleanupSiblings(string currentPath, Version currentVersion, string stagedVersion, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(currentPath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(currentPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var pendingPath = currentPath + ".new";
        if (File.Exists(pendingPath))
        {
            TryDelete(pendingPath, logger);
        }

        var staged = UpdateVersion.ParseTag(stagedVersion);
        var stagedIsRunning = staged is not null && currentVersion >= staged;

        var backupPath = currentPath + ".old";
        if (stagedIsRunning && File.Exists(backupPath))
        {
            logger.Info($"新版本 {UpdateVersion.Describe(staged)} 已运行，删除旧版本备份。");
            TryDelete(backupPath, logger);
        }
    }

    private static string? ResolveStagedFile(string stateDirectory, UpdateState state)
    {
        if (string.IsNullOrWhiteSpace(state.StagedPath))
        {
            return null;
        }

        var full = Path.Combine(stateDirectory, state.StagedPath);
        return File.Exists(full) ? full : null;
    }

    private static void TryDelete(string path, ILogger logger)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            logger.Debug($"删除 {path} 失败（忽略）：{ex.Message}");
        }
    }

    // ── 重启 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 空闲时重启 Emby 以加载新插件。返回是否真的发起了重启。
    /// </summary>
    private static bool TryRestart(
        PluginConfiguration config,
        ILogger logger,
        IApplicationHost? host,
        ISessionManager? sessions,
        string versionText)
    {
        if (host is null)
        {
            logger.Info("未拿到 IApplicationHost，无法自动重启（需要手动重启 Emby）。");
            return false;
        }

        if (!host.CanSelfRestart)
        {
            logger.Info("当前运行方式不支持自重启（如系统服务未配自动重启），请手动重启 Emby。");
            return false;
        }

        if (SyncJavdbPlaylistsTask.IsRunning)
        {
            logger.Info("同步任务正在运行，跳过自动重启，等下次检查再试。");
            return false;
        }

        if (!IsIdle(sessions))
        {
            logger.Info("有会话正在播放，跳过自动重启；文件已换好，下次重启时生效。");
            return false;
        }

        try
        {
            logger.Warn($"插件已更新到 {versionText}，现在重启 Emby 以加载新版本。");
            host.Restart();
            return true;
        }
        catch (Exception ex)
        {
            logger.Warn($"自动重启失败：{ex.Message}。请手动重启 Emby。");
            return false;
        }
    }

    private static bool IsIdle(ISessionManager? sessions)
    {
        if (sessions is null)
        {
            return true;
        }

        try
        {
            foreach (var session in sessions.Sessions)
            {
                if (session?.NowPlayingItem is not null && session.PlayState is { IsPaused: false })
                {
                    return false;
                }
            }
        }
        catch
        {
            return true;
        }

        return true;
    }
}
