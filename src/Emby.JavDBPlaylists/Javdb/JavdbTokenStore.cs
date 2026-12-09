using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Javdb;

/// <summary>一份已保存的登录态。</summary>
public sealed class JavdbSavedToken
{
    /// <summary>JWT 本体（登录响应 <c>data.token</c>）。</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>取 token 时用的账号，原样保留便于人工排查（不参与路径计算）。</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>获取时间（UTC）。仅用于展示「这个登录态有多老」，不参与有效性判定。</summary>
    public DateTimeOffset ObtainedUtc { get; set; }
}

/// <summary>
/// JavDB 登录态的磁盘缓存：<b>按账号</b>分文件，跨轮次 / 跨进程复用。
///
/// <para>
/// 为什么必须有这个东西：源站自 2026-12 起登录要过图形验证码，后台计划任务
/// 没有任何办法自动过它。而同步任务每轮都会 <c>new</c> 一个
/// <see cref="JavdbApiClient"/>，token 原本只活在实例内存里 ——
/// 不落盘就等于「每轮同步都要重新登录一次」，也就是每轮都要人工输一次验证码。
/// </para>
/// <para>
/// 为什么键是「JavDB 账号」而不是「Emby 用户」：
/// </para>
/// <list type="bullet">
/// <item>源站是账号级单会话 —— 同一个 JavDB 账号在任一时刻只有一个有效 token，
/// 两个 Emby 用户填同一个账号时本来就该共用同一份；</item>
/// <item>改密码不该让已保存的登录态失效（token 和密码无关，重登才会换 token）；</item>
/// <item>换绑账号时自然落到另一个文件，不会误用旧账号的 token。</item>
/// </list>
/// <para>
/// 文件里只有 token，没有密码。写入用「临时文件 + 原子替换」，与
/// <c>SyncStateStore</c> 同一套做法，避免进程被杀时留下半个文件。
/// </para>
/// </summary>
public sealed class JavdbTokenStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>不带 BOM：JSON 规范不允许 BOM，某些编辑器见到会直接报解析错误。</summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 按文件绝对路径共享的锁：同一个 token 文件会被「配置页登录」和「同步任务」两条
    /// 独立路径各 new 一个 store 出来，锁放在实例字段等于没锁。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lock;

    public JavdbTokenStore(string stateDirectory, ILogger logger)
    {
        _directory = Path.Combine(stateDirectory, "tokens");
        _logger = logger;
        _lock = PathLocks.GetOrAdd(PathKey(_directory), _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>token 文件所在目录（诊断用；不要取名叫 Directory，会与 System.IO.Directory 撞名）。</summary>
    public string TokenDirectory => _directory;

    /// <summary>账号对应的 token 文件路径（账号为空的回退到 <c>token-default.json</c>）。</summary>
    public string FilePath(string? username)
    {
        var normalized = (username ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return Path.Combine(_directory, "token-default.json");
        }

        // 账号可能含 @ . 等字符，直接做文件名不安全（Windows 的冒号/斜杠等），用哈希。
        var digest = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes($"javdb-token:{normalized}")))
            .ToLowerInvariant()[..16];

        return Path.Combine(_directory, $"token-{digest}.json");
    }

    /// <summary>
    /// 读取已保存的登录态；没有 / 损坏 / token 为空时返回 null。
    /// 读取不加锁：原子替换保证读者只会看到完整的旧文件或完整的新文件。
    /// </summary>
    public JavdbSavedToken? Load(string? username)
    {
        var path = FilePath(username);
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

            var saved = JsonSerializer.Deserialize<JavdbSavedToken>(json, SerializerOptions);
            if (saved is null || string.IsNullOrWhiteSpace(saved.Token))
            {
                return null;
            }

            saved.Token = saved.Token.Trim();
            return saved;
        }
        catch (Exception ex)
        {
            _logger.Warn($"读取已保存的 JavDB 登录态失败，按未登录处理：{ex.Message}");
            return null;
        }
    }

    /// <summary>只取 token 文本（客户端构造用）。</summary>
    public string? LoadToken(string? username) => Load(username)?.Token;

    public bool HasToken(string? username)
    {
        var saved = Load(username);
        return saved is not null && saved.Token.Length > 0;
    }

    /// <summary>
    /// 保存登录态。同步写入（调用点在登录成功后、且本身已是 async 流程，
    /// 用同步 API 避免把 CancellationToken 的取消语义带进「token 已经拿到但没存下」的坑）。
    /// </summary>
    public void Save(string? username, string token, DateTimeOffset? obtainedUtc = null)
    {
        var text = (token ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return;
        }

        var path = FilePath(username);
        _lock.Wait();
        try
        {
            Directory.CreateDirectory(_directory);

            var saved = new JavdbSavedToken
            {
                Token = text,
                Username = (username ?? string.Empty).Trim(),
                ObtainedUtc = obtainedUtc ?? DateTimeOffset.UtcNow
            };

            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(saved, SerializerOptions), Utf8NoBom);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            // 存不下不致命：本轮的 client 里 token 还在内存，只是下一轮要重新授权。
            _logger.Warn($"保存 JavDB 登录态失败：{ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>删除某个账号的登录态（token 已被源站作废、或用户主动解绑时）。</summary>
    public void Clear(string? username)
    {
        var path = FilePath(username);
        _lock.Wait();
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"删除 JavDB 登录态失败：{ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    private static string PathKey(string directory) =>
        Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
}
