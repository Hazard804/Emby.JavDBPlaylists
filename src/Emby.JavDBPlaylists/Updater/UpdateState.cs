using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Updater;

/// <summary>自动更新的持久化状态（配置页与日志都用它）。</summary>
public sealed class UpdateState
{
    public int Version { get; set; } = 1;

    /// <summary>上次检查时的插件版本。</summary>
    public string CurrentVersion { get; set; } = string.Empty;

    /// <summary>GitHub 上最新 Release 的版本（没有检查成功时为空）。</summary>
    public string LatestVersion { get; set; } = string.Empty;

    public DateTimeOffset? LatestPublishedUtc { get; set; }

    public DateTimeOffset? LastCheckUtc { get; set; }

    /// <summary>up-to-date / downloaded / applied / failed / skipped / disabled。</summary>
    public string LastStatus { get; set; } = string.Empty;

    public string LastMessage { get; set; } = string.Empty;

    /// <summary>已下载待生效的版本。</summary>
    public string StagedVersion { get; set; } = string.Empty;

    /// <summary>已下载的 dll 路径（相对插件目录，便于迁移后失效）。</summary>
    public string StagedPath { get; set; } = string.Empty;

    /// <summary>文件已换到插件目录，等 Emby 重启生效。</summary>
    public bool PendingRestart { get; set; }

    public DateTimeOffset? AppliedUtc { get; set; }
}

/// <summary>
/// update.json 读写。
///
/// 独立于 state.json：更新由另一个计划任务执行，而同步任务会整份读写 state.json ——
/// 混在一起会互相覆盖（read-modify-write 竞态）。
/// </summary>
public sealed class UpdateStateStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _filePath;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public UpdateStateStore(string directory, ILogger logger)
    {
        _logger = logger;
        _filePath = Path.Combine(directory, "update.json");
    }

    public string FilePath => _filePath;

    public UpdateState Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new UpdateState();
            }

            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            return string.IsNullOrWhiteSpace(json)
                ? new UpdateState()
                : JsonSerializer.Deserialize<UpdateState>(json, SerializerOptions) ?? new UpdateState();
        }
        catch (Exception ex)
        {
            _logger.Warn($"读取更新状态失败，按空状态处理：{ex.Message}");
            return new UpdateState();
        }
    }

    public async Task SaveAsync(UpdateState state, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(state, SerializerOptions);
            var tempPath = _filePath + ".tmp";

            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"写入更新状态失败：{ex.Message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
