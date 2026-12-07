using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Sync;

/// <summary>单个清单的同步状态。</summary>
public sealed class PlaylistState
{
    public string ListId { get; set; } = string.Empty;

    public string ListName { get; set; } = string.Empty;

    public string EmbyPlaylistId { get; set; } = string.Empty;

    /// <summary>源清单番号集合的 SHA256；未变化时可跳过整个清单。</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public int CodeCount { get; set; }

    public DateTimeOffset? LastSyncUtc { get; set; }

    public string LastStatus { get; set; } = string.Empty;

    public string LastError { get; set; } = string.Empty;

    public int ConsecutiveFailures { get; set; }
}

/// <summary>最近一次运行的汇总。</summary>
public sealed class RunState
{
    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset? FinishedUtc { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Trigger { get; set; } = string.Empty;

    public int ListsTotal { get; set; }

    public int ListsSucceeded { get; set; }

    public int ListsFailed { get; set; }

    public int ListsSkipped { get; set; }

    public int CodesTotal { get; set; }

    public int CodesMatched { get; set; }

    public int ItemsAdded { get; set; }

    public string Message { get; set; } = string.Empty;
}

/// <summary>持久化状态。</summary>
public sealed class SyncState
{
    public int Version { get; set; } = 1;

    public DateTimeOffset? CooldownUntilUtc { get; set; }

    public string CooldownReason { get; set; } = string.Empty;

    public Dictionary<string, PlaylistState> Playlists { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public RunState? LastRun { get; set; }
}

/// <summary>
/// 状态文件读写。
///
/// 选 JSON 而不是 Emby 的 XML 配置：状态是运行时产物，会频繁写，
/// 混进插件配置会让「改配置」和「写状态」互相覆盖。
/// 写入用「临时文件 + 原子替换」，避免进程被杀时留下半个文件。
///
/// <para>
/// <b>两个写入者</b>（这是本文件最重要的一条约束）：
/// </para>
/// <list type="bullet">
/// <item>
/// <b>同步任务</b>：<c>Playlists</c> / <c>LastRun</c> 的唯一所有者，整份 <see cref="SaveAsync"/>。
/// 它载入后要跑几十分钟，最后才写回。
/// </item>
/// <item>
/// <b>配置页「测试登录」</b>：只允许写冷却字段，走 <see cref="UpdateCooldownAsync"/>。
/// 它若整份写回，会把自己载入时那份「清单都还没同步」的快照盖掉同步任务的成果。
/// </item>
/// </list>
/// <para>
/// <c>Cooldown*</c> 因此是一份「共享字段」：所有写入都按<b>只延长不缩短</b>合并
/// （唯一例外是登录确认成功后的 <see cref="ClearCooldownAsync"/>）。
/// 互斥用的是按文件绝对路径共享的进程级锁 —— 每个调用点都会 <c>new</c> 一个 store 实例，
/// 锁放在实例字段上等于没有锁。
/// </para>
/// </summary>
public sealed class SyncStateStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>不带 BOM：JSON 规范不允许 BOM，某些编辑器会因此直接报解析错误。</summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 按文件绝对路径共享的信号量（同一个文件的所有 store 实例共用一把锁）。
    ///
    /// 键用绝对路径而不是实例，是因为同一个 state.json 会被「计划任务」和
    /// 「配置页 API」两条完全独立的代码路径各 new 一个 store 出来 ——
    /// 只有进程级共享才能让两者真正串行。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _filePath;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lock;

    public SyncStateStore(string directory, ILogger logger, string fileName = "state.json")
    {
        _logger = logger;
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "state.json" : fileName.Trim();
        _filePath = Path.Combine(directory, safeName);
        _lock = PathLocks.GetOrAdd(PathKey(_filePath), _ => new SemaphoreSlim(1, 1));
    }

    public string FilePath => _filePath;

    /// <summary>
    /// 读取状态。不加锁：<c>File.Move</c>（同卷原子替换）保证读者只会看到
    /// 「上一份完整文件」或「这一份完整文件」，不会看到写了一半的内容。
    /// </summary>
    public SyncState Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new SyncState();
            }

            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new SyncState();
            }

            var state = JsonSerializer.Deserialize<SyncState>(json, SerializerOptions) ?? new SyncState();
            state.Playlists = new Dictionary<string, PlaylistState>(
                state.Playlists ?? new Dictionary<string, PlaylistState>(),
                StringComparer.OrdinalIgnoreCase);
            return state;
        }
        catch (Exception ex)
        {
            _logger.Warn($"读取同步状态失败，按空状态处理：{ex.Message}");
            return new SyncState();
        }
    }

    /// <summary>
    /// 整份保存（只有同步任务该调用）。
    ///
    /// 写之前的冷却值会与磁盘上的合并 —— 若另一个写入者（测试登录）刚写过更晚的冷却，
    /// 保留它，不因为本对象是几十秒前载入的旧快照就把它抹掉。
    /// </summary>
    public async Task SaveAsync(SyncState state, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MergeCooldownFromDisk(state);
            await WriteAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 只更新冷却字段。<b>这是「测试登录」这类旁路写入者唯一应该用的入口</b>：
    /// 「读 → 改 → 写」的窗口被压到毫秒级，不携带任何清单状态快照。
    ///
    /// 契约与 <see cref="SaveAsync"/> 一致：只延长不缩短 —— 磁盘上已经有更晚的冷却时保持不动。
    /// </summary>
    public async Task UpdateCooldownAsync(
        DateTimeOffset untilUtc,
        string reason,
        CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = Load();
            var diskUntil = state.CooldownUntilUtc;

            if (diskUntil is not { } existing || untilUtc > existing)
            {
                state.CooldownUntilUtc = untilUtc;
                state.CooldownReason = reason ?? string.Empty;
            }

            TrimExpiredCooldown(state);
            await WriteAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 明确解除冷却。
    ///
    /// 只在一件事之后调用：<b>本轮真的登录成功过</b>（源站确认账号可用是唯一可靠的解除信号）。
    /// 这也是「只延长」规则唯一的例外 —— 否则冷却一旦写入就永远等不到解除。
    /// </summary>
    public async Task ClearCooldownAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = Load();
            state.CooldownUntilUtc = null;
            state.CooldownReason = string.Empty;
            await WriteAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>计算番号集合的指纹（顺序无关）。</summary>
    public static string ComputeFingerprint(IEnumerable<string> codes)
    {
        var normalized = codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        var payload = string.Join("|", normalized);
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>把目标状态里的冷却与磁盘上的合并（谁更晚听谁的），并丢掉已过期的值。</summary>
    private void MergeCooldownFromDisk(SyncState target)
    {
        var disk = Load();

        var diskUntil = disk.CooldownUntilUtc;
        var mineUntil = target.CooldownUntilUtc;

        if (diskUntil is { } diskValue && (mineUntil is null || diskValue > mineUntil))
        {
            target.CooldownUntilUtc = diskValue;
            target.CooldownReason = disk.CooldownReason;
        }

        TrimExpiredCooldown(target);
    }

    /// <summary>
    /// 过期即无：把「昨天就结束了的冷却」继续留在文件里，只会让状态页一直显示「冷却中」。
    /// 在每次写入时顺手清掉，比在读取侧到处判 <c>now</c> 更可靠。
    /// </summary>
    private static void TrimExpiredCooldown(SyncState state)
    {
        if (state.CooldownUntilUtc is { } until && until <= DateTimeOffset.UtcNow)
        {
            state.CooldownUntilUtc = null;
            state.CooldownReason = string.Empty;
        }
    }

    private async Task WriteAsync(SyncState state, CancellationToken cancellationToken)
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(state, SerializerOptions);
            var tempPath = _filePath + ".tmp";

            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);

            // File.Move(overwrite) 在同一卷上是原子替换。
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"写入同步状态失败：{ex.Message}");
        }
    }

    private static string PathKey(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
