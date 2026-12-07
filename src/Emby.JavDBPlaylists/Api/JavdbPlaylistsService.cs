using Emby.JavDBPlaylists.Javdb;
using Emby.JavDBPlaylists.Logging;
using Emby.JavDBPlaylists.Sync;
using MediaBrowser.Model.Services;

namespace Emby.JavDBPlaylists.Api;

/// <summary>读取同步状态（配置页轮询用，不访问 JavDB）。</summary>
[Route("/JavdbPlaylists/Status", "GET", Summary = "JavDB 片单同步状态")]
public sealed class GetJavdbPlaylistsStatus
{
}

/// <summary>测试 JavDB 登录（会消耗一次登录态请求，可能需要等待十几秒）。</summary>
[Route("/JavdbPlaylists/TestConnection", "POST", Summary = "测试 JavDB 登录")]
public sealed class TestJavdbConnection
{
}

/// <summary>
/// 插件自带的只读接口。
///
/// 刻意不提供「立即同步」：同步必须走 Emby 的计划任务，
/// 这样并发锁、取消、超时、日志都复用 Emby 自己的任务框架，
/// 而不是在 HTTP 请求线程里跑一个几十分钟的活。
/// </summary>
public sealed class JavdbPlaylistsService : IService
{
    public object Get(GetJavdbPlaylistsStatus request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var store = new SyncStateStore(plugin.StateDirectory, PluginLog.Logger);
        var state = store.Load();

        var playlists = state.Playlists.Values
            .OrderByDescending(p => p.LastSyncUtc ?? DateTimeOffset.MinValue)
            .Select(p => new Dictionary<string, object?>
            {
                ["listId"] = p.ListId,
                ["listName"] = p.ListName,
                ["embyPlaylistId"] = p.EmbyPlaylistId,
                ["codeCount"] = p.CodeCount,
                ["lastSyncUtc"] = p.LastSyncUtc?.ToString("O"),
                ["lastStatus"] = p.LastStatus,
                ["lastError"] = p.LastError,
                ["consecutiveFailures"] = p.ConsecutiveFailures
            })
            .ToList();

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["running"] = Tasks.SyncJavdbPlaylistsTask.IsRunning,
            ["cooldown"] = new Dictionary<string, object?>
            {
                ["untilUtc"] = state.CooldownUntilUtc?.ToString("O"),
                ["reason"] = state.CooldownReason
            },
            ["lastRun"] = state.LastRun is null
                ? null
                : new Dictionary<string, object?>
                {
                    ["startedUtc"] = state.LastRun.StartedUtc.ToString("O"),
                    ["finishedUtc"] = state.LastRun.FinishedUtc?.ToString("O"),
                    ["status"] = state.LastRun.Status,
                    ["trigger"] = state.LastRun.Trigger,
                    ["listsTotal"] = state.LastRun.ListsTotal,
                    ["listsSucceeded"] = state.LastRun.ListsSucceeded,
                    ["listsFailed"] = state.LastRun.ListsFailed,
                    ["listsSkipped"] = state.LastRun.ListsSkipped,
                    ["codesTotal"] = state.LastRun.CodesTotal,
                    ["codesMatched"] = state.LastRun.CodesMatched,
                    ["itemsAdded"] = state.LastRun.ItemsAdded,
                    ["message"] = state.LastRun.Message
                },
            ["rateLimit"] = new Dictionary<string, object?>
            {
                ["authMinSeconds"] = config.AuthRequestMinDelaySeconds,
                ["authMaxSeconds"] = config.AuthRequestMaxDelaySeconds,
                ["anonymousMinMs"] = config.AnonymousRequestMinDelayMs,
                ["anonymousMaxMs"] = config.AnonymousRequestMaxDelayMs
            },
            ["playlists"] = playlists,
            ["stateFilePath"] = store.FilePath
        };
    }

    public async Task<object> Post(TestJavdbConnection request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Error("插件尚未初始化。");
        }

        var config = plugin.Configuration ?? new PluginConfiguration();
        var errors = config.Validate();
        if (errors.Count > 0)
        {
            return Error(string.Join("；", errors));
        }

        // 登录 + 资料两个请求，最坏情况要等两个 20 秒间隔，给 90 秒上限。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        return await TestLoginAsync(config, timeout.Token).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, object?>> TestLoginAsync(
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var limiter = new JavdbRateLimiter(
            TimeSpan.FromSeconds(config.AuthRequestMinDelaySeconds),
            TimeSpan.FromSeconds(config.AuthRequestMaxDelaySeconds),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMinDelayMs),
            TimeSpan.FromMilliseconds(config.AnonymousRequestMaxDelayMs));

        var startedAt = DateTimeOffset.UtcNow;

        using var client = new JavdbApiClient(
            config.JavdbBaseUrl,
            config.JavdbUsername,
            config.JavdbPassword,
            limiter,
            PluginLog.Logger,
            TimeSpan.FromMinutes(config.RateLimitCooldownMinutes),
            TimeSpan.FromMinutes(config.BannedCooldownMinutes));

        try
        {
            var account = await client.GetAccountNameAsync(cancellationToken).ConfigureAwait(false);
            var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;

            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["message"] = $"登录成功，账号：{account}。两个请求耗时 {elapsed:F1} 秒（含随机间隔）。",
                ["account"] = account,
                ["elapsedSeconds"] = Math.Round(elapsed, 1)
            };
        }
        catch (OperationCanceledException)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = "测试超时（90 秒）。可能是网络慢或源站无响应。",
                ["elapsedSeconds"] = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1)
            };
        }
        catch (JavdbException ex)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = ex.Message,
                ["elapsedSeconds"] = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1)
            };
        }
        catch (Exception ex)
        {
            PluginLog.Logger.ErrorException("测试 JavDB 登录失败", ex);
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["message"] = "测试失败：" + ex.Message
            };
        }
    }

    private static Dictionary<string, object?> Error(string message) =>
        new()
        {
            ["ok"] = false,
            ["message"] = message
        };
}
