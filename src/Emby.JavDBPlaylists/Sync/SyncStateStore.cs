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

    private readonly string _filePath;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SyncStateStore(string directory, ILogger logger, string fileName = "state.json")
    {
        _logger = logger;
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "state.json" : fileName.Trim();
        _filePath = Path.Combine(directory, safeName);
    }

    public string FilePath => _filePath;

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

    public async Task SaveAsync(SyncState state, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        finally
        {
            _writeLock.Release();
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
}
