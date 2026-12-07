using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.MultiUser;

/// <summary>
/// 每个 Emby 用户一份配置文件的读写。
///
/// 刻意不把这些字段塞进 Emby 的插件 XML 配置：
/// - 普通用户没有权限调用 Emby 的 /Plugins/{id}/Configuration（管理员接口）；
/// - 一个文件一个用户，天然隔离，写坏一个不影响别人。
///
/// 写入用「临时文件 + 原子替换」，避免进程被杀时留下半个 JSON。
/// </summary>
public sealed class UserProfileStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public UserProfileStore(string pluginDataDirectory, ILogger logger)
    {
        _logger = logger;
        _directory = Path.Combine(pluginDataDirectory, "users");
    }

    public string DirectoryPath => _directory;

    public string FilePath(string userId)
    {
        var normalized = UserPlaylistProfile.NormalizeUserId(userId);
        return normalized.Length == 0 ? string.Empty : Path.Combine(_directory, $"profile-{normalized}.json");
    }

    /// <summary>读取所有能解析出来的用户配置（坏文件跳过并告警）。</summary>
    public IReadOnlyList<UserPlaylistProfile> LoadAll()
    {
        var result = new List<UserPlaylistProfile>();

        try
        {
            if (!System.IO.Directory.Exists(_directory))
            {
                return result;
            }

            foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "profile-*.json"))
            {
                var profile = LoadFile(file);
                if (profile is not null)
                {
                    result.Add(profile);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"读取用户片单配置失败：{ex.Message}");
        }

        return result
            .OrderBy(p => p.UserName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.UserId, StringComparer.Ordinal)
            .ToList();
    }

    public UserPlaylistProfile? Load(string userId)
    {
        var path = FilePath(userId);
        if (path.Length == 0)
        {
            return null;
        }

        return LoadFile(path);
    }

    private UserPlaylistProfile? LoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var profile = JsonSerializer.Deserialize<UserPlaylistProfile>(json, SerializerOptions);
            if (profile is null)
            {
                return null;
            }

            profile.SharedUserIds ??= new List<string>();
            profile.Normalize();

            // 以文件名为准，避免文件内容里的 UserId 被手工改错后写串用户。
            var fileName = Path.GetFileNameWithoutExtension(path);
            var expected = fileName.StartsWith("profile-", StringComparison.OrdinalIgnoreCase)
                ? fileName[8..]
                : string.Empty;
            if (expected.Length > 0 && profile.UserId != expected)
            {
                _logger.Warn($"用户配置文件 {Path.GetFileName(path)} 里的 UserId 与文件名不一致，按文件名修正。");
                profile.UserId = expected;
            }

            return profile;
        }
        catch (Exception ex)
        {
            _logger.Warn($"读取用户配置 {Path.GetFileName(path)} 失败（跳过）：{ex.Message}");
            return null;
        }
    }

    public async Task SaveAsync(UserPlaylistProfile profile, CancellationToken cancellationToken = default)
    {
        profile.Normalize();

        var path = FilePath(profile.UserId);
        if (path.Length == 0)
        {
            throw new ArgumentException("用户 ID 不合法，无法保存配置。", nameof(profile));
        }

        var now = DateTimeOffset.UtcNow;
        if (profile.CreatedUtc == default)
        {
            profile.CreatedUtc = now;
        }

        profile.UpdatedUtc = now;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            System.IO.Directory.CreateDirectory(_directory);

            var json = JsonSerializer.Serialize(profile, SerializerOptions);
            var tempPath = path + ".tmp";

            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"保存用户配置失败（{profile.UserId}）：{ex.Message}");
            throw;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public bool Delete(string userId)
    {
        var path = FilePath(userId);
        if (path.Length == 0 || !File.Exists(path))
        {
            return false;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"删除用户配置失败（{userId}）：{ex.Message}");
            return false;
        }
    }
}
