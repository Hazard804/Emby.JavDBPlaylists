using System.Reflection;
using System.Text.RegularExpressions;
using Emby.JavDBPlaylists;
using Emby.JavDBPlaylists.EmbyIntegration;
using Emby.JavDBPlaylists.Javdb;
using Emby.JavDBPlaylists.Logging;
using Emby.JavDBPlaylists.MultiUser;
using Emby.JavDBPlaylists.Sync;
using Emby.JavDBPlaylists.Updater;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;

var failures = 0;
var total = 0;

void Check(string label, bool condition, string? detail = null)
{
    total++;
    if (condition)
    {
        Console.WriteLine($"  PASS  {label}");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {label}{(detail is null ? string.Empty : " → " + detail)}");
}

void CheckEqual(string label, string expected, string actual)
{
    Check(label, string.Equals(expected, actual, StringComparison.Ordinal), $"expected=[{expected}] actual=[{actual}]");
}

Console.WriteLine("== Normalize ==");
CheckEqual("小写", "ABC123", VideoCodeMatcher.Normalize("abc-123"));
CheckEqual("下划线", "SSIS001", VideoCodeMatcher.Normalize("SSIS_001"));
CheckEqual("全角", "ABC123", VideoCodeMatcher.Normalize("ＡＢＣ－１２３"));
CheckEqual("空值", string.Empty, VideoCodeMatcher.Normalize(null));
Check("含噪声仍包含番号", VideoCodeMatcher.Normalize("[Group] ABC-123 4K").Contains("ABC123"));

Console.WriteLine("== TryParse ==");
Check("SSIS-001 解析", VideoCodeMatcher.TryParse("SSIS-001", out var p1) && p1.Prefix == "SSIS" && p1.Number == "001" && p1.Suffix == "");
Check("SSIS-001-C 解析", VideoCodeMatcher.TryParse("SSIS-001-C", out var p2) && p2.PrimaryKey == "SSIS001" && p2.FullKey == "SSIS001C");
Check("FC2-PPV-1234567 解析", VideoCodeMatcher.TryParse("FC2-PPV-1234567", out var p3) && p3.Number == "1234567");
Check("T28-123 解析", VideoCodeMatcher.TryParse("T28-123", out var p4) && p4.Prefix == "T28" && p4.Number == "123");

Console.WriteLine("== Score ==");
Check("精确名", VideoCodeMatcher.Score("ABC-123", "ABC-123") >= 92);
Check("文件名带后缀", VideoCodeMatcher.Score("ABC-123", "ABC-123.mp4") >= 85);
Check("带组名前缀", VideoCodeMatcher.Score("ABC-123", "[Group] abc_123 4K") >= 85);
Check("数字更长不匹配", VideoCodeMatcher.Score("ABC-123", "ABC-1234") == 0);
Check("前缀扩展不匹配", VideoCodeMatcher.Score("ABC-123", "XABC-123") == 0);
Check("分片匹配", VideoCodeMatcher.Score("ABC-123", "ABC-123-C") >= 85);
Check("分片精确优先", VideoCodeMatcher.Score("ABC-123-C", "ABC-123-C") >= 95);
Check("无关文本", VideoCodeMatcher.Score("ABC-123", "完全无关的标题") == 0);
Check("空目标", VideoCodeMatcher.Score("", "ABC-123") == 0);
Check("FC2", VideoCodeMatcher.Score("FC2-PPV-1234567", "FC2-PPV-1234567.mp4") >= 85);
Check("T28", VideoCodeMatcher.Score("T28-123", "t28-123.mkv") >= 85);
Check("尾部数字边界", VideoCodeMatcher.Score("ABC-12", "ABC-123") == 0);

Console.WriteLine("== ToDisplayCode / ToPrimaryCode ==");
CheckEqual("显示形式", "ABC-123", VideoCodeMatcher.ToDisplayCode("ABC123"));
CheckEqual("主番号", "ABC123", VideoCodeMatcher.ToPrimaryCode("ABC-123-C"));
CheckEqual("主番号带分隔", "ABC-123", VideoCodeMatcher.ToDisplayCode(VideoCodeMatcher.ToPrimaryCode("ABC-123-C")));

Console.WriteLine("== ExtractCandidates ==");
var candidates = VideoCodeMatcher.ExtractCandidates("[Group] ABC-123-C 4K 2024");
Check("扫描出候选", candidates.Contains("ABC123"), string.Join(",", candidates));

Console.WriteLine("== 带数字前缀的片商番号 ==");
Check("259LUXU-1234 解析", VideoCodeMatcher.TryParse("259LUXU-1234", out var pLuxu)
    && pLuxu.Prefix == "259LUXU" && pLuxu.Number == "1234", pLuxu.Prefix + "/" + pLuxu.Number);
Check("259LUXU 别名", pLuxu.AliasKey == "LUXU1234", pLuxu.AliasKey);
Check("259LUXU 别名主键", pLuxu.AliasPrimaryKey == "LUXU1234", pLuxu.AliasPrimaryKey);
Check("1PONDO-123456 解析", VideoCodeMatcher.TryParse("1PONDO-123456", out var pPondo)
    && pPondo.Prefix == "1PONDO" && pPondo.Number == "123456");
Check("1PONDO 别名", pPondo.AliasKey == "PONDO123456", pPondo.AliasKey);
Check("T28 无别名", VideoCodeMatcher.TryParse("T28-123", out var pT28) && pT28.AliasKey == string.Empty, pT28.AliasKey);
Check("FC2 无别名", VideoCodeMatcher.TryParse("FC2-PPV-1234567", out var pFc2) && pFc2.AliasKey == string.Empty, pFc2.AliasKey);
Check("259LUXU 精确匹配", VideoCodeMatcher.Score("259LUXU-1234", "259LUXU-1234.mp4") >= 85);
Check("259LUXU 无分隔匹配", VideoCodeMatcher.Score("259LUXU-1234", "259LUXU1234.mkv") >= 85);

// 核心用例：源站写 259LUXU-1234，文件名写成 LUXU-1234 —— 必须能命中。
Check("259LUXU 匹配无前缀写法", VideoCodeMatcher.Score("259LUXU-1234", "LUXU-1234.mp4") > 0,
    VideoCodeMatcher.Score("259LUXU-1234", "LUXU-1234.mp4").ToString());
Check("259LUXU 匹配无前缀无分隔", VideoCodeMatcher.Score("259LUXU-1234", "luxu1234.mkv") > 0);
Check("259LUXU 分片匹配无前缀", VideoCodeMatcher.Score("259LUXU-1234C", "LUXU-1234-C.mp4") > 0);
Check("1PONDO 匹配无前缀", VideoCodeMatcher.Score("1PONDO-123456", "PONDO-123456.mp4") > 0);

// 反向保护：不同数字前缀的同号作品绝不能互相命中（这是「去前缀」最容易出事的地方）。
Check("259LUXU 不认 300LUXU", VideoCodeMatcher.Score("259LUXU-1234", "300LUXU-1234.mp4") == 0);
Check("259LUXU 不认 300LUXU 无分隔", VideoCodeMatcher.Score("259LUXU-1234", "300LUXU1234.mkv") == 0);
Check("LUXU 目标遇到 300LUXU 也不认", VideoCodeMatcher.Score("LUXU-1234", "300LUXU-1234.mp4") == 0);

Console.WriteLine("== 索引查表键 ==");
var luxuLookups = VideoCodeMatcher.BuildLookupKeys("259LUXU-1234");
Check("无分片时查表两档", luxuLookups.Count == 2, string.Join(",", luxuLookups.Select(k => k.Key)));
Check("首查完整番号", luxuLookups[0].Key == "259LUXU1234" && luxuLookups[0].Score == 100, luxuLookups[0].Key);
Check("含去前缀键", luxuLookups.Any(k => k.Key == "LUXU1234"), string.Join(",", luxuLookups.Select(k => k.Key)));

var suffixLookups = VideoCodeMatcher.BuildLookupKeys("259LUXU-1234C");
Check("带分片先查完整", suffixLookups[0].Key == "259LUXU1234C", suffixLookups[0].Key);
Check("带分片再查主键", suffixLookups.Any(k => k.Key == "259LUXU1234"), string.Join(",", suffixLookups.Select(k => k.Key)));
Check("带分片查去前缀完整", suffixLookups.Any(k => k.Key == "LUXU1234C"), string.Join(",", suffixLookups.Select(k => k.Key)));
Check("带分片查去前缀主键", suffixLookups.Any(k => k.Key == "LUXU1234"), string.Join(",", suffixLookups.Select(k => k.Key)));

var plainLookups = VideoCodeMatcher.BuildLookupKeys("SSIS-001");
Check("无数字前缀只有一个键", plainLookups.Count == 1 && plainLookups[0].Key == "SSIS001",
    string.Join(",", plainLookups.Select(k => k.Key)));
Check("非法番号无查表键", VideoCodeMatcher.BuildLookupKeys("").Count == 0);

Console.WriteLine("== 库索引键提取 ==");
var luxuKeys = LibraryCodeKeyBuilder.Build("259LUXU-1234", null, "/media/259LUXU-1234.mp4");
Check("精确键含完整番号", luxuKeys.Exact.Contains("259LUXU1234"), string.Join(",", luxuKeys.Exact));

var shortKeys = LibraryCodeKeyBuilder.Build("LUXU-1234", null, "/media/LUXU-1234.mp4");
Check("短写法被索引", shortKeys.Exact.Contains("LUXU1234"), string.Join(",", shortKeys.Exact));

var splitKeys = LibraryCodeKeyBuilder.Build("ABC-123-C", null, null);
Check("分片完整键", splitKeys.Exact.Contains("ABC123C"), string.Join(",", splitKeys.Exact));
Check("分片主键", splitKeys.Exact.Contains("ABC123"), string.Join(",", splitKeys.Exact));

var pathOnlyKeys = LibraryCodeKeyBuilder.Build("中文字幕标题", null, "/media/SSIS-001 4K.mkv");
Check("仅路径也能提取", pathOnlyKeys.Exact.Contains("SSIS001"), string.Join(",", pathOnlyKeys.Exact));

var emptyKeys = LibraryCodeKeyBuilder.Build("完全无关的标题", null, "/media/movie.mkv");
Check("无番号时为空", emptyKeys.IsEmpty);

var collectionKeys = LibraryCodeKeyBuilder.Build("ABC-123 + DEF-456 合集", null, null);
Check("合集标题提取多个", collectionKeys.Exact.Contains("ABC123") && collectionKeys.Exact.Contains("DEF456"),
    string.Join(",", collectionKeys.Exact));

Console.WriteLine("== 搜索范围解析 ==");
Check("空配置 = 全库", LibrarySelection.Parse(null).Count == 0, "null");
Check("空白配置 = 全库", LibrarySelection.Parse("   ,  ;  ").Count == 0, " blanks");

var libA = Guid.Parse("11111111-1111-1111-1111-111111111111");
var libB = Guid.Parse("22222222-2222-2222-2222-222222222222");
var parsedScope = LibrarySelection.Parse($" {libA} ,\n{libB};{libA} ");
Check("解析并去重", parsedScope.Count == 2
    && parsedScope.Contains(libA.ToString())
    && parsedScope.Contains(libB.ToString()),
    string.Join(",", parsedScope));

// 数字型 ItemId / 内部 ID（神医助手那类改版）：必须原样保留，不能当非法项丢掉
var numericScope = LibrarySelection.Parse("233384, 364853,629069");
Check("数字型库 ID 保留", numericScope.Count == 3 && numericScope.Contains("233384"), string.Join(",", numericScope));

// 库名也是合法写法
var nameScope = LibrarySelection.Parse("电影, 欧美AV");
Check("库名保留", nameScope.Count == 2 && nameScope.Contains("欧美AV"), string.Join(",", nameScope));

Check("超长标识被识别为非法", !LibrarySelection.LooksLikeIdentifier(new string('x', 201)));

Console.WriteLine("== 库路径过滤 ==");
var locations = new[] { @"T:\115\影视\电影", "X:/OMAV" };
Check("Windows 路径命中", LibraryPathMatcher.IsUnderAny(@"T:\115\影视\电影\ABC-123\ABC-123.mp4", locations));
Check("正向斜杠等价", LibraryPathMatcher.IsUnderAny("T:/115/影视/电影/ABC-123.mp4", locations));
Check("Linux 路径命中", LibraryPathMatcher.IsUnderAny("/x/omav/abc-123.mp4", new[] { "/x/omav" }));
Check("目录边界：电影2 不算电影", !LibraryPathMatcher.IsUnderAny(@"T:\115\影视\电影2\ABC-123.mp4", locations));
Check("不相干盘符不命中", !LibraryPathMatcher.IsUnderAny(@"Z:\其他\ABC-123.mp4", locations));
Check("空路径不命中", !LibraryPathMatcher.IsUnderAny(null, locations));
Check("库路径带尾斜杠也命中", LibraryPathMatcher.IsUnderAny(@"X:\OMAV\movie.mkv", new[] { @"X:\OMAV\" }));

// 批量比较路径（索引扫描 27 万项时用）：先规范化库路径，再逐项比较，结果必须与逐次比较一致。
var normalizedLib = LibraryPathMatcher.NormalizeLocation(@"T:\115\影视\电影\");
Check("规范化库路径带尾斜杠", normalizedLib == "T:/115/影视/电影/", normalizedLib);
var normalizedItem = LibraryPathMatcher.NormalizeItemPath(@"T:\115\影视\电影\ABC-123\abc.mp4");
Check("规范化媒体路径", normalizedItem == "T:/115/影视/电影/ABC-123/abc.mp4/", normalizedItem);
Check("批量比较命中", LibraryPathMatcher.IsUnderNormalized(normalizedItem, normalizedLib));
Check("批量比较目录边界", !LibraryPathMatcher.IsUnderNormalized(
    LibraryPathMatcher.NormalizeItemPath(@"T:\115\影视\电影2\abc.mp4"), normalizedLib));
Check("空库路径不命中", !LibraryPathMatcher.IsUnderNormalized(normalizedItem, string.Empty));

var badScopeConfig = new PluginConfiguration
{
    JavdbUsername = "u",
    JavdbPassword = "p",
    SearchLibraryIds = string.Join(",", Enumerable.Range(0, 70).Select(i => i.ToString()))
};
Check("库过多才报错", badScopeConfig.Validate().Any(e => e.Contains("太多了")),
    string.Join("；", badScopeConfig.Validate()));

var goodScopeConfig = new PluginConfiguration
{
    JavdbUsername = "u",
    JavdbPassword = "p",
    SearchLibraryIds = libA.ToString() + ",233384,电影"
};
Check("三种写法都通过校验", goodScopeConfig.Validate().Count == 0,
    string.Join("；", goodScopeConfig.Validate()));

Console.WriteLine("== 配置校验 ==");
var validConfig = new PluginConfiguration
{
    JavdbUsername = "user@example.com",
    JavdbPassword = "secret",
    ListSource = JavdbListSource.Collected
};
Check("默认配置合法", validConfig.Validate().Count == 0, string.Join("；", validConfig.Validate()));

var missingUser = new PluginConfiguration { JavdbPassword = "x" };
Check("缺用户名报错", missingUser.Validate().Any(e => e.Contains("用户名")));

var inverted = new PluginConfiguration
{
    JavdbUsername = "u",
    JavdbPassword = "p",
    AuthRequestMinDelaySeconds = 30,
    AuthRequestMaxDelaySeconds = 10
};
Check("间隔倒置报错", inverted.Validate().Any(e => e.Contains("不能大于最大值")));

var manualWithoutIds = new PluginConfiguration { ListSource = JavdbListSource.Manual };
Check("手工模式缺 ID 报错", manualWithoutIds.Validate().Any(e => e.Contains("清单 ID")));

var badTemplate = new PluginConfiguration
{
    JavdbUsername = "u",
    JavdbPassword = "p",
    PlaylistNameTemplate = "固定名字"
};
Check("模板缺占位符报错", badTemplate.Validate().Any(e => e.Contains("{name}")));

var badUrl = new PluginConfiguration
{
    JavdbUsername = "u",
    JavdbPassword = "p",
    JavdbBaseUrl = "not-a-url"
};
Check("非法地址报错", badUrl.Validate().Any(e => e.Contains("API 地址")));

var pageOff = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", IndexPageSize = 0 };
Check("分页关闭（0）合法", pageOff.Validate().Count == 0, string.Join("；", pageOff.Validate()));

var pageTooSmall = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", IndexPageSize = 100 };
Check("分页过小报错", pageTooSmall.Validate().Any(e => e.Contains("分页大小")), string.Join("；", pageTooSmall.Validate()));

var pageBig = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", IndexPageSize = 200000 };
Check("分页上限合法", pageBig.Validate().Count == 0, string.Join("；", pageBig.Validate()));

var delayNegative = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", IndexPageDelayMs = -1 };
Check("负的页间停顿报错", delayNegative.Validate().Any(e => e.Contains("页间停顿")), string.Join("；", delayNegative.Validate()));

var delayTooBig = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", IndexPageDelayMs = 2001 };
Check("页间停顿上限报错", delayTooBig.Validate().Any(e => e.Contains("页间停顿")), string.Join("；", delayTooBig.Validate()));

var delayZero = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", IndexPageDelayMs = 0 };
Check("页间停顿 0 合法", delayZero.Validate().Count == 0, string.Join("；", delayZero.Validate()));

Console.WriteLine("== 指纹 ==");
var f1 = SyncStateStore.ComputeFingerprint(new[] { "ABC-123", "SSIS-001", "abc-123" });
var f2 = SyncStateStore.ComputeFingerprint(new[] { "SSIS-001", "ABC-123" });
CheckEqual("去重 + 顺序无关", f1, f2);
Check("不同集合不同指纹", SyncStateStore.ComputeFingerprint(new[] { "ABC-123" }) != f1);
Check("空集合稳定", SyncStateStore.ComputeFingerprint(Array.Empty<string>()) == SyncStateStore.ComputeFingerprint(new[] { "" }));

Console.WriteLine("== 更新：版本解析与比较 ==");
Check("v 前缀", UpdateVersion.ParseTag("v1.7.0") == new Version(1, 7, 0, 0), UpdateVersion.ParseTag("v1.7.0")?.ToString());
Check("无前缀", UpdateVersion.ParseTag("1.7.0") == new Version(1, 7, 0, 0));
Check("预发布后缀被丢弃", UpdateVersion.ParseTag("v1.8.0-beta.2") == new Version(1, 8, 0, 0), UpdateVersion.ParseTag("v1.8.0-beta.2")?.ToString());
Check("非版本标签返回 null", UpdateVersion.ParseTag("nightly") is null);

var current161 = new Version(1, 6, 1, 0);
Check("新版本可识别", UpdateVersion.IsNewer("v1.7.0", current161));
Check("同版本不算新（3 段 vs 4 段）", !UpdateVersion.IsNewer("v1.6.1", current161));
Check("同版本带 4 段", !UpdateVersion.IsNewer("v1.6.1.0", current161));
Check("旧版本不算新", !UpdateVersion.IsNewer("v1.5.9", current161));
Check("Revision 递增算新", UpdateVersion.IsNewer("v1.6.1.1", current161));

Check("资产优先精确名", UpdateVersion.PickAsset(new[] { "JavDBPlaylists.zip", "Emby.JavDBPlaylists.dll", "x.pdb" }) == "Emby.JavDBPlaylists.dll");
Check("候选大小写不敏感", UpdateVersion.PickAsset(new[] { "emby.javdbplaylists.DLL" }) == "emby.javdbplaylists.DLL");
Check("只有压缩包时返回 null", UpdateVersion.PickAsset(new[] { "a.zip", "b.pdb" }) is null);
Check("空资产列表", UpdateVersion.PickAsset(Array.Empty<string>()) is null);

Check("digest 解析", UpdateVersion.TryParseDigest("sha256:" + new string('a', 64), out var digestHex) && digestHex.Length == 64);
Check("digest 算法不支持", !UpdateVersion.TryParseDigest("md5:" + new string('a', 32), out _));
Check("digest 太长", !UpdateVersion.TryParseDigest("sha256:" + new string('a', 65), out _));

var mzHead = new byte[] { 0x4D, 0x5A };
var htmlHead = new byte[] { 0x3C, 0x21 };
Check("PE 头通过", UpdateVersion.LooksLikeAssembly(mzHead, 100_000));
Check("HTML 错误页被识别", !UpdateVersion.LooksLikeAssembly(htmlHead, 100_000));
Check("太小不算 dll", !UpdateVersion.LooksLikeAssembly(mzHead, 1_000));

CheckEqual("版本描述 3 段", "1.6.1", UpdateVersion.Describe(new Version(1, 6, 1, 0)));
CheckEqual("版本描述带修订", "1.6.1.2", UpdateVersion.Describe(new Version(1, 6, 1, 2)));

// 用真实 /releases/latest 响应的结构做解析测试：GitHub 字段全是下划线，
// 写错一个名字就会「永远查不到更新」且不报错，所以这一步必须用真实结构的样例。
const string releaseJson = """
{"url":"https://api.github.com/repos/x/y/releases/1","tag_name":"v1.6.1","published_at":"2026-12-07T11:58:41Z","prerelease":false,"draft":false,
 "assets":[{"name":"Emby.JavDBPlaylists.dll","size":183296,"digest":"sha256:2a9e697dc55c4a3b1373c27f3777525a7234e3c06c92220c2426969fd25eb573",
            "browser_download_url":"https://github.com/x/y/releases/download/v1.6.1/Emby.JavDBPlaylists.dll"},
           {"name":"JavDBPlaylists.zip","size":71788,"digest":"sha256:32aede55ba9f0ca78e73c1519adce062418aeaf401d5efe5087a264d1df32395",
            "browser_download_url":"https://github.com/x/y/releases/download/v1.6.1/JavDBPlaylists.zip"}]}
""";

var parsedRelease = GitHubRelease.Parse(releaseJson);
Check("Release 可解析", parsedRelease is not null);
Check("tag 解析", parsedRelease?.TagName == "v1.6.1", parsedRelease?.TagName);
Check("发布时间解析", parsedRelease?.PublishedAt is not null);
Check("资产数量", parsedRelease?.AssetNames().Count == 2, parsedRelease?.AssetNames().Count.ToString());

var pickedAssetName = UpdateVersion.PickAsset(parsedRelease?.AssetNames());
Check("挑出 dll 资产", pickedAssetName == "Emby.JavDBPlaylists.dll", pickedAssetName);
var pickedAsset = parsedRelease?.FindAsset(pickedAssetName);
Check("资产带下载地址", pickedAsset?.DownloadUrl?.EndsWith(".dll") == true, pickedAsset?.DownloadUrl);
Check("资产带 digest", UpdateVersion.TryParseDigest(pickedAsset?.Digest, out var assetDigest) && assetDigest.StartsWith("2a9e69", StringComparison.Ordinal));
Check("同版本判定为已最新", !UpdateVersion.IsNewer(parsedRelease?.TagName, new Version(1, 6, 1, 0)));
Check("解析空 JSON 安全", GitHubRelease.Parse("") is null && GitHubRelease.Parse(null) is null);

Console.WriteLine("== 状态读写 ==");
var tempDir = Path.Combine(Path.GetTempPath(), "javdb-playlists-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
try
{
    var store = new SyncStateStore(tempDir, SilentLogger.Instance);
    var state = new SyncState();
    state.Playlists["abc"] = new PlaylistState
    {
        ListId = "abc",
        ListName = "测试清单",
        Fingerprint = "f",
        CodeCount = 3,
        LastStatus = "success",
        LastSyncUtc = DateTimeOffset.UtcNow
    };
    state.CooldownUntilUtc = DateTimeOffset.UtcNow.AddMinutes(10);
    state.CooldownReason = "test";

    await store.SaveAsync(state, CancellationToken.None);
    Check("状态文件已写入", File.Exists(store.FilePath));

    var loaded = store.Load();
    Check("清单状态可读回", loaded.Playlists.TryGetValue("abc", out var entry) && entry.ListName == "测试清单" && entry.CodeCount == 3);
    Check("冷却可读回", loaded.CooldownUntilUtc.HasValue && loaded.CooldownReason == "test");
    Check("临时文件已清理", !File.Exists(store.FilePath + ".tmp"));

    File.WriteAllText(store.FilePath, "{ broken json");
    var recovered = store.Load();
    Check("损坏状态回退为空", recovered.Playlists.Count == 0);
}
finally
{
    try
    {
        Directory.Delete(tempDir, recursive: true);
    }
    catch
    {
        // ignore
    }
}

Console.WriteLine("== 状态文件多写入者 ==");
var conflictDir = Path.Combine(Path.GetTempPath(), "javdb-state-conflict-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(conflictDir);
try
{
    // 同步任务与「测试登录」各 new 一个 store（真实代码就是这样），
    // 锁与冷却合并必须在 store 之间生效，而不是只在单个实例内部生效。
    var syncStore = new SyncStateStore(conflictDir, SilentLogger.Instance);
    var uiStore = new SyncStateStore(conflictDir, SilentLogger.Instance);

    var longRun = new SyncState();
    longRun.Playlists["abc"] = new PlaylistState { ListId = "abc", ListName = "旧", LastStatus = "success" };
    await syncStore.SaveAsync(longRun, CancellationToken.None);

    // 同步任务跑到一半，管理员点了「测试登录」并撞上 429。
    await uiStore.UpdateCooldownAsync(DateTimeOffset.UtcNow.AddMinutes(30), "接口命中 HTTP 429", CancellationToken.None);

    // 同步任务几十秒后整份写回：冷却不能被它载入时的旧快照抹掉。
    longRun.Playlists["abc"].ListName = "新";
    longRun.Playlists["def"] = new PlaylistState { ListId = "def", ListName = "新清单" };
    await syncStore.SaveAsync(longRun, CancellationToken.None);

    var afterConflict = syncStore.Load();
    Check(
        "旁路写的冷却不被同步任务整份写回抹掉",
        afterConflict.CooldownUntilUtc is { } kept && kept > DateTimeOffset.UtcNow.AddMinutes(25),
        afterConflict.CooldownUntilUtc?.ToString("O"));
    Check(
        "同步任务的清单状态正常落盘",
        afterConflict.Playlists.Count == 2 && afterConflict.Playlists["abc"].ListName == "新",
        afterConflict.Playlists.Count.ToString());

    // 旁路只改冷却：不携带自己的状态快照（这正是「测试登录」回滚同步成果的根因）。
    await uiStore.UpdateCooldownAsync(DateTimeOffset.UtcNow.AddMinutes(60), "账号被源站封禁", CancellationToken.None);
    var afterUi = syncStore.Load();
    Check("旁路只改冷却、不动清单状态", afterUi.Playlists.Count == 2 && afterUi.Playlists["abc"].ListName == "新");
    Check("冷却只延长：60 分钟的更晚值胜出", afterUi.CooldownUntilUtc is { } longer && longer > DateTimeOffset.UtcNow.AddMinutes(55));

    // 更早的冷却不能把更晚的缩短。
    await uiStore.UpdateCooldownAsync(DateTimeOffset.UtcNow.AddMinutes(1), "短冷却", CancellationToken.None);
    var afterShort = syncStore.Load();
    Check(
        "更早的冷却不会覆盖更晚的",
        afterShort.CooldownUntilUtc is { } stillLong && stillLong > DateTimeOffset.UtcNow.AddMinutes(55),
        afterShort.CooldownUntilUtc?.ToString("O"));
    Check("冷却原因跟随更晚的一方", afterShort.CooldownReason == "账号被源站封禁", afterShort.CooldownReason);

    // 登录确认成功是唯一允许清除冷却的时机。
    await syncStore.ClearCooldownAsync(CancellationToken.None);
    var cleared = syncStore.Load();
    Check("ClearCooldownAsync 清空冷却", cleared.CooldownUntilUtc is null && cleared.CooldownReason.Length == 0);
    Check("清冷却不影响清单状态", cleared.Playlists.Count == 2);

    // 已过期的冷却在写入时被丢掉，否则状态页会一直显示「冷却中」。
    await uiStore.UpdateCooldownAsync(DateTimeOffset.UtcNow.AddMinutes(-5), "早已过期", CancellationToken.None);
    var expired = syncStore.Load();
    Check("过期冷却被清掉", expired.CooldownUntilUtc is null, expired.CooldownUntilUtc?.ToString("O") ?? "null");

    // 并发：20 个独立 store 实例同时写冷却，最终必须是最晚的（锁不共享时必丢更新）。
    var stamps = Enumerable.Range(0, 20).Select(i => DateTimeOffset.UtcNow.AddMinutes(2 + i)).ToList();
    await Task.WhenAll(stamps.Select((stamp, i) => Task.Run(() =>
        new SyncStateStore(conflictDir, SilentLogger.Instance)
            .UpdateCooldownAsync(stamp, $"并发{i}", CancellationToken.None))));

    var concurrent = syncStore.Load();
    Check(
        "并发写冷却最终取最晚值",
        concurrent.CooldownUntilUtc is { } latest && latest > DateTimeOffset.UtcNow.AddMinutes(19),
        concurrent.CooldownUntilUtc?.ToString("O"));
}
finally
{
    try
    {
        Directory.Delete(conflictDir, recursive: true);
    }
    catch
    {
        // ignore
    }
}

Console.WriteLine("== 限流器：登录确认时间 ==");
var limiterForTest = new JavdbRateLimiter(
    TimeSpan.FromSeconds(12),
    TimeSpan.FromSeconds(20),
    TimeSpan.FromMilliseconds(1500),
    TimeSpan.FromMilliseconds(3500));
var loginTimeBefore = limiterForTest.LastLoginSuccessUtc;
limiterForTest.EnterCooldown(TimeSpan.FromMinutes(10), "测试");
var wasCooling = limiterForTest.IsCoolingDown;
limiterForTest.ClearCooldown();
Check("EnterCooldown 生效", wasCooling);
Check("ClearCooldown 解除冷却", !limiterForTest.IsCoolingDown);
Check("ClearCooldown 记录登录成功时间", limiterForTest.LastLoginSuccessUtc > loginTimeBefore);

Console.WriteLine("== 索引构建：页查询失败不能静默降级 ==");
{
    // ① 全程失败：索引为空，且必须标记残缺；Provider 必须把它当成「不可用」回退逐条搜索。
    //    这正是「Emby 库忙一下 → 整轮零命中 → 全部清单跳过 → 报 success」那条路径。
    var (lmDead, proxyDead) = BuildFakeLibrary(300);
    proxyDead.FailCalls = Enumerable.Range(1, 200).ToHashSet();

    var indexDead = EmbyLibraryIndex.Build(lmDead, SilentLogger.Instance, null, 100, 0, CancellationToken.None);
    Check("全部页失败时索引为空", indexDead.ScannedCount == 0, indexDead.ScannedCount.ToString());
    Check("全部页失败标记为残缺", indexDead.Degraded, indexDead.QueryFailureCount.ToString());

    var providerDead = new LibraryIndexProvider(
        lmDead, SilentLogger.Instance, LibraryScope.All, true, 100, 0, () => false);
    var providedDead = providerDead.Get(CancellationToken.None);
    Check("空索引按不可用处理（调用方会回退逐条搜索）", providedDead is null);
    Check("扫过库的内存仍需收尾回收", providerDead.Scanned);
    providerDead.Release();

    // ② 首轮失败、第二轮成功：Build 内部要重扫一次，索引完整且不再标记残缺。
    var (lmRetry, proxyRetry) = BuildFakeLibrary(300);
    proxyRetry.FailCalls = new HashSet<int> { 1 }; // 第一轮第一页就挂，break

    var indexRetry = EmbyLibraryIndex.Build(lmRetry, SilentLogger.Instance, null, 100, 0, CancellationToken.None);
    Check("重扫后索引完整", indexRetry.ScannedCount == 300, indexRetry.ScannedCount.ToString());
    Check("重扫后不再标记残缺", !indexRetry.Degraded, indexRetry.QueryFailureCount.ToString());
    Check("重扫后能正常命中", indexRetry.Match("SSIS-0100", true).Count > 0);

    // ③ 中途失败、重扫与全量兜底都失败：必须保留第一次扫到的部分（残缺但非空），
    //    不能因为重扫更差就把已有成果丢掉，也不能因此改走逐条搜索。
    //    1000 项 / 500 每页 = 2 页；第 2 页挂 → 重扫第 1 页挂 → 全量兜底也挂。
    var (lmPartial, proxyPartial) = BuildFakeLibrary(1000);
    proxyPartial.FailCalls = new HashSet<int> { 2, 3, 4 };

    var indexPartial = EmbyLibraryIndex.Build(lmPartial, SilentLogger.Instance, null, 500, 0, CancellationToken.None);
    Check("中途失败仍保留已扫到的项", indexPartial.ScannedCount == 500, indexPartial.ScannedCount.ToString());
    Check("中途失败时标记残缺", indexPartial.Degraded, indexPartial.QueryFailureCount.ToString());

    var providerPartial = new LibraryIndexProvider(
        lmPartial, SilentLogger.Instance, LibraryScope.All, true, 500, 0, () => false);
    var providedPartial = providerPartial.Get(CancellationToken.None);
    Check("残缺但非空的索引仍然使用", providedPartial is not null);
    providerPartial.Release();
}

Console.WriteLine("== 账号级故障判定（按类型，不按文案）==");
{
    Check("封禁 → 终止整轮", JavdbExceptionPolicy.IsAccountLevel(new JavdbBannedException("x", TimeSpan.FromMinutes(60))));
    Check("429 → 终止整轮", JavdbExceptionPolicy.IsAccountLevel(new JavdbRateLimitException("x", TimeSpan.FromMinutes(10))));
    Check("本地冷却 → 终止整轮", JavdbExceptionPolicy.IsAccountLevel(new JavdbCooldownException("x", TimeSpan.FromMinutes(5))));
    Check("登录失败 → 终止整轮", JavdbExceptionPolicy.IsAccountLevel(new JavdbAuthenticationException("x")));
    Check("配置不全 → 终止整轮", JavdbExceptionPolicy.IsAccountLevel(new JavdbConfigurationException("x")));

    // 回归：旧实现用「登录/封禁/限流/冷却」四个中文子串判定，
    // 一个普通业务异常只要消息里带上这些词就会误终止整轮（清单名经常含这些词）。
    var misleading = new JavdbApiException(
        "清单「登录合集」处理失败：该清单已被作者设为私密",
        "ListNotFound",
        200);
    Check("普通业务异常里的「登录」字样不终止整轮", !JavdbExceptionPolicy.IsAccountLevel(misleading), misleading.Message);
    Check("普通异常不终止整轮", !JavdbExceptionPolicy.IsAccountLevel(new InvalidOperationException("封禁 冷却 限流 登录")));
    Check("空异常不终止整轮", !JavdbExceptionPolicy.IsAccountLevel(null));
}

Console.WriteLine("== 播放列表命名 ==");
CheckEqual(
    "模板含 {user}",
    "清单 [JavDB_abc] · Bob",
    PlaylistNaming.Build("{name} [JavDB:{id}] · {user}", "清单", "abc", 3, "Bob"));
CheckEqual(
    "模板缺 {user} 自动追加",
    "清单 [JavDB_abc] · Bob",
    PlaylistNaming.Build("{name} [JavDB:{id}]", "清单", "abc", 3, "Bob"));
CheckEqual(
    "单用户模式不加后缀",
    "清单 [JavDB_abc]",
    PlaylistNaming.Build("{name} [JavDB:{id}]", "清单", "abc", 3, null));
CheckEqual(
    "已有用户名不重复追加",
    "清单 · Bob",
    PlaylistNaming.AppendUserSuffix("清单 · Bob", "Bob"));
CheckEqual("非法字符替换", "a_b", PlaylistNaming.Sanitize("a/b", "x"));

Console.WriteLine("== 多用户配置 ==");
CheckEqual(
    "UID 规范化（带连字符）",
    "0123456789abcdef0123456789abcdef",
    UserPlaylistProfile.NormalizeUserId("01234567-89ab-cdef-0123-456789abcdef"));
CheckEqual(
    "UID 规范化（大写）",
    "0123456789abcdef0123456789abcdef",
    UserPlaylistProfile.NormalizeUserId("0123456789ABCDEF0123456789ABCDEF"));
CheckEqual("非法 UID 归零", "", UserPlaylistProfile.NormalizeUserId("abc"));

const string userA = "11111111111111111111111111111111";
const string userB = "22222222222222222222222222222222";

var sharedEmpty = new UserPlaylistProfile { UserId = userA, Visibility = PlaylistVisibility.Shared };
sharedEmpty.Normalize();
Check("共享为空自动降级为私有", sharedEmpty.Visibility == PlaylistVisibility.Private);

var sharedDup = new UserPlaylistProfile
{
    UserId = userA,
    Visibility = PlaylistVisibility.Shared,
    SharedUserIds = new List<string> { userB, userB.ToUpperInvariant(), userA }
};
sharedDup.Normalize();
Check("共享列表去重并剔除自己", sharedDup.SharedUserIds.Count == 1 && sharedDup.SharedUserIds[0] == userB);

var globalConfig = new PluginConfiguration
{
    JavdbBaseUrl = "https://example.com/api",
    JavdbUsername = "global-user",
    JavdbPassword = "global-pass"
};

var inherit = new UserPlaylistProfile { UserId = userA };
Check(
    "空账号继承全局",
    inherit.EffectiveUsername(globalConfig) == "global-user" &&
    inherit.EffectivePassword(globalConfig) == "global-pass");
Check("继承全局时校验通过", inherit.Validate(globalConfig).Count == 0, string.Join("；", inherit.Validate(globalConfig)));

var halfCredentials = new UserPlaylistProfile { UserId = userA, JavdbUsername = "only-user" };
Check("只填用户名报错", halfCredentials.Validate(globalConfig).Any(e => e.Contains("都填")));

var profileBadTemplate = new UserPlaylistProfile { UserId = userA, PlaylistNameTemplate = "{id}" };
Check("模板缺 {name} 报错", profileBadTemplate.Validate(globalConfig).Any(e => e.Contains("{name}")));

var overrides = globalConfig.ForUser(new UserPlaylistProfile
{
    UserId = userB,
    JavdbUsername = "own-user",
    JavdbPassword = "own-pass",
    PlaylistNameTemplate = "{name} · {user}",
    SearchLibraryIds = "1,2"
});
Check("用户覆盖账号", overrides.JavdbUsername == "own-user" && overrides.JavdbPassword == "own-pass");
Check("用户覆盖模板", overrides.PlaylistNameTemplate == "{name} · {user}");
Check("用户覆盖搜索范围", overrides.SearchLibraryIds == "1,2");
Check("归属用户指向本人", overrides.PlaylistOwnerUser == userB);
Check("全局配置未被修改", globalConfig.JavdbUsername == "global-user" && string.IsNullOrEmpty(globalConfig.PlaylistOwnerUser));

var incoming = new UserPlaylistProfile
{
    UserId = userA,
    UserName = "A",
    Enabled = false,
    JavdbUsername = "self-user",
    JavdbPassword = "self-pass",
    Visibility = PlaylistVisibility.Public,
    SharedUserIds = new List<string> { userB }
};

var selfMerge = ProfileAccess.Merge(null, incoming, globalConfig, userA, userA, actorIsAdmin: false, selfServiceAllowed: true);
Check("普通用户可改自己的开关", !selfMerge.Enabled);
Check("普通用户可改自己的账号", selfMerge.JavdbUsername == "self-user");
Check("普通用户不能改可见范围", selfMerge.Visibility == PlaylistVisibility.Private, selfMerge.Visibility.ToString());
Check("普通用户不能改共享名单", selfMerge.SharedUserIds.Count == 0);

var denied = false;
try
{
    ProfileAccess.Merge(null, incoming, globalConfig, userA, userB, actorIsAdmin: false, selfServiceAllowed: true);
}
catch (UnauthorizedAccessException)
{
    denied = true;
}
Check("普通用户不能改他人", denied);

denied = false;
try
{
    ProfileAccess.Merge(null, incoming, globalConfig, userA, userA, actorIsAdmin: false, selfServiceAllowed: false);
}
catch (UnauthorizedAccessException)
{
    denied = true;
}
Check("关闭自助后普通用户不能写", denied);

var adminMerge = ProfileAccess.Merge(null, incoming, globalConfig, userB, userA, actorIsAdmin: true, selfServiceAllowed: false);
Check("管理员可改他人可见范围", adminMerge.Visibility == PlaylistVisibility.Public);
Check("管理员可改共享名单", adminMerge.SharedUserIds.SequenceEqual(new[] { userB }));

Console.WriteLine("== 用户配置读写 ==");
var profileDir = Path.Combine(Path.GetTempPath(), "javdb-profiles-" + Guid.NewGuid().ToString("N"));
try
{
    var profileStore = new UserProfileStore(profileDir, SilentLogger.Instance);
    var saved = new UserPlaylistProfile
    {
        UserId = userA,
        UserName = "A",
        JavdbUsername = "u",
        JavdbPassword = "p",
        Visibility = PlaylistVisibility.Shared,
        SharedUserIds = new List<string> { userB }
    };

    await profileStore.SaveAsync(saved, CancellationToken.None);
    Check("配置文件已写入", File.Exists(profileStore.FilePath(userA)));

    var loadedProfile = profileStore.Load(userA);
    Check(
        "配置可读回",
        loadedProfile is not null &&
        loadedProfile.UserName == "A" &&
        loadedProfile.Visibility == PlaylistVisibility.Shared);
    Check(
        "创建/更新时间已补齐",
        loadedProfile!.CreatedUtc != default && loadedProfile.UpdatedUtc != default);
    Check("LoadAll 数量", profileStore.LoadAll().Count == 1);

    File.WriteAllText(profileStore.FilePath(userA), "{ broken");
    Check("损坏配置跳过", profileStore.LoadAll().Count == 0);
    Check("删除配置", profileStore.Delete(userA) && !File.Exists(profileStore.FilePath(userA)));
}
finally
{
    try
    {
        Directory.Delete(profileDir, recursive: true);
    }
    catch
    {
        // ignore
    }
}

Console.WriteLine("== 插件 dll 定位 ==");
var locatorRoot = Path.Combine(Path.GetTempPath(), "javdb-locator-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(locatorRoot);

    // 测试程序集自己的 dll，用它的程序集名当作「目标程序集」来验证布局探测。
    var selfAssembly = typeof(PluginDllLocator).Assembly;
    var selfName = selfAssembly.GetName().Name!;
    var selfVersion = selfAssembly.GetName().Version;
    var selfDll = selfAssembly.Location;

    // ① 标准布局：plugins/<程序集名>/<程序集名>.dll
    var standardPlugins = Path.Combine(locatorRoot, "standard");
    var standardDir = Path.Combine(standardPlugins, selfName);
    Directory.CreateDirectory(standardDir);
    var standardDll = Path.Combine(standardDir, selfName + ".dll");
    File.Copy(selfDll, standardDll, overwrite: true);

    var standard = PluginDllLocator.Resolve(standardPlugins, null, selfName, selfVersion);
    Check("标准目录命中", standard.Found && standard.Path == standardDll, standard.Diagnostics);
    Check("命中时诊断带路径", standard.Diagnostics.Contains(standardDll, StringComparison.Ordinal), standard.Diagnostics);

    // ② 目录名带空格 + 多套一层（压缩包结构不规范的真实情况）
    var deepPlugins = Path.Combine(locatorRoot, "deep");
    var deepDir = Path.Combine(deepPlugins, "JavDB Playlists", "bin");
    Directory.CreateDirectory(deepDir);
    var deepDll = Path.Combine(deepDir, selfName + ".dll");
    File.Copy(selfDll, deepDll, overwrite: true);

    var deep = PluginDllLocator.Resolve(deepPlugins, null, selfName, selfVersion);
    Check("带空格的两层目录命中", deep.Found && deep.Path == deepDll, deep.Diagnostics);

    // ③ 直接放在插件根目录
    var flatPlugins = Path.Combine(locatorRoot, "flat");
    Directory.CreateDirectory(flatPlugins);
    var flatDll = Path.Combine(flatPlugins, selfName + ".dll");
    File.Copy(selfDll, flatDll, overwrite: true);

    var flat = PluginDllLocator.Resolve(flatPlugins, null, selfName, selfVersion);
    Check("根目录直放命中", flat.Found && flat.Path == flatDll, flat.Diagnostics);

    // ④ 文件名相同但程序集名不同：必须跳过（否则会替换掉别人的 dll）
    var wrongPlugins = Path.Combine(locatorRoot, "wrong");
    var wrongDir = Path.Combine(wrongPlugins, "JavDBPlaylists");
    Directory.CreateDirectory(wrongDir);
    File.Copy(typeof(object).Assembly.Location, Path.Combine(wrongDir, selfName + ".dll"), overwrite: true);

    var wrong = PluginDllLocator.Resolve(wrongPlugins, null, selfName, selfVersion);
    Check("程序集名不符时跳过", !wrong.Found, wrong.Diagnostics);
    Check("诊断说明程序集名不符", wrong.Diagnostics.Contains("程序集名", StringComparison.Ordinal), wrong.Diagnostics);

    // ⑤ 空插件目录：定位失败，诊断里要有「没找到」+ 子目录清单
    var emptyPlugins = Path.Combine(locatorRoot, "empty");
    Directory.CreateDirectory(Path.Combine(emptyPlugins, "SomeOtherPlugin"));

    var empty = PluginDllLocator.Resolve(emptyPlugins, null, selfName, selfVersion);
    Check("空插件目录定位失败", !empty.Found, empty.Diagnostics);
    Check("诊断列出子目录", empty.Diagnostics.Contains("SomeOtherPlugin", StringComparison.Ordinal), empty.Diagnostics);
    Check("诊断说明 Location 为空的原因", empty.Diagnostics.Contains("byte[]", StringComparison.Ordinal), empty.Diagnostics);

    // ⑥ 拿不到 PluginsPath 时退回 Assembly.Location（开发机直接引用 dll 的场景）
    var viaLocation = PluginDllLocator.Resolve(null, selfDll, selfName, selfVersion);
    Check("退回 Assembly.Location", viaLocation.Found && viaLocation.Path == selfDll, viaLocation.Diagnostics);

    // ⑦ 多候选：目录名像本插件的优先，哪怕层级更深
    var multiPlugins = Path.Combine(locatorRoot, "multi");
    Directory.CreateDirectory(multiPlugins);
    File.Copy(selfDll, Path.Combine(multiPlugins, selfName + ".dll"), overwrite: true);
    var preferredDir = Path.Combine(multiPlugins, "JavDBPlaylists");
    Directory.CreateDirectory(preferredDir);
    var preferredDll = Path.Combine(preferredDir, selfName + ".dll");
    File.Copy(selfDll, preferredDll, overwrite: true);

    var multi = PluginDllLocator.Resolve(multiPlugins, null, selfName, selfVersion);
    Check("多候选优先目录名匹配", multi.Found && multi.Path == preferredDll, multi.Diagnostics);
    Check("多候选诊断列出数量", multi.Diagnostics.Contains("候选", StringComparison.Ordinal), multi.Diagnostics);

    // ⑧ 摘要压成一行，便于塞进接口 message
    var summary = PluginDllLocator.Summarize(empty);
    Check("诊断摘要单行", summary.Length > 0 && !summary.Contains('\n') && !summary.Contains('\r'), summary);
    Check("诊断摘要不超过 400 字", summary.Length <= 400, summary.Length.ToString());

    // ⑨ 显式路径
    Check("显式路径可用", DllLocation.FromPath(selfDll).Found);
    Check("空路径标记未找到", !DllLocation.FromPath("").Found);
    Check("空程序集名用默认值", !PluginDllLocator.Resolve(emptyPlugins, null, null, null).Found);

    // ⑩ PluginsPath 拿不到时，用 ProgramDataPath/plugins 再试一次
    var programData = Path.Combine(locatorRoot, "programdata");
    var derivedDir = Path.Combine(programData, "plugins", "JavDBPlaylists");
    Directory.CreateDirectory(derivedDir);
    var derivedDll = Path.Combine(derivedDir, selfName + ".dll");
    File.Copy(selfDll, derivedDll, overwrite: true);

    var derived = PluginDllLocator.Resolve(null, null, selfName, selfVersion, programData);
    Check("用 ProgramDataPath 推导插件目录", derived.Found && derived.Path == derivedDll, derived.Diagnostics);

    var both = PluginDllLocator.Resolve(standardPlugins, null, selfName, selfVersion, programData);
    Check("PluginsPath 优先于推导目录", both.Found && both.Path == standardDll, both.Diagnostics);
}
finally
{
    try
    {
        Directory.Delete(locatorRoot, recursive: true);
    }
    catch
    {
        // ignore
    }
}

Console.WriteLine("== Release 直链（绕开 API 配额）==");
CheckEqual("latest 资产地址",
    "https://github.com/a/b/releases/latest/download/Emby.JavDBPlaylists.dll",
    DirectReleaseProbe.BuildLatestAssetUrl("https://github.com", "a/b", "Emby.JavDBPlaylists.dll"));
CheckEqual("带 tag 的资产地址",
    "https://github.com/a/b/releases/download/v1.8.1/Emby.JavDBPlaylists.dll",
    DirectReleaseProbe.BuildAssetUrl("https://github.com", "a/b", "v1.8.1", "Emby.JavDBPlaylists.dll"));
CheckEqual("镜像基址保留前缀",
    "https://ghproxy.net/https://github.com/a/b/releases/latest/download/x.dll",
    DirectReleaseProbe.BuildLatestAssetUrl("https://ghproxy.net/https://github.com", "a/b", "x.dll"));
CheckEqual("基址去尾斜杠", "https://github.com", DirectReleaseProbe.WebBase("https://github.com/"));
CheckEqual("基址空值用默认", DirectReleaseProbe.DefaultWebBaseUrl, DirectReleaseProbe.WebBase("  "));

CheckEqual("从 Location 解析 tag",
    "v1.8.1",
    DirectReleaseProbe.ParseTagFromLocation("https://github.com/a/b/releases/download/v1.8.1/Emby.JavDBPlaylists.dll"));
CheckEqual("Location 带 query 也能解析",
    "v1.8.1",
    DirectReleaseProbe.ParseTagFromLocation("https://github.com/a/b/releases/download/v1.8.1/x.dll?token=abc"));
CheckEqual("Location 带 URL 编码",
    "v1.8.1+build",
    DirectReleaseProbe.ParseTagFromLocation("https://github.com/a/b/releases/download/v1.8.1%2Bbuild/x.dll"));
Check("release 页面不算资产地址", DirectReleaseProbe.ParseTagFromLocation("https://github.com/a/b/releases/tag/v1.8.1") is null);
Check("登录页不算资产地址", DirectReleaseProbe.ParseTagFromLocation("https://github.com/login?return_to=x") is null);
Check("空 Location 返回 null", DirectReleaseProbe.ParseTagFromLocation(null) is null);
Check("只有 marker 无 tag 返回 null", DirectReleaseProbe.ParseTagFromLocation("https://github.com/a/b/releases/download/") is null);

CheckEqual("仓库 slug 去斜杠", "a/b", DirectReleaseProbe.RepoSlug(" a/b "));
Check("仓库多级路径报错", Throws(() => DirectReleaseProbe.RepoSlug("a/b/c")));
Check("仓库缺斜杠报错", Throws(() => DirectReleaseProbe.RepoSlug("ab")));
Check("仓库空值报错", Throws(() => DirectReleaseProbe.RepoSlug("")));

static bool Throws(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (InvalidOperationException)
    {
        return true;
    }
}

/// <summary>
/// 造一个假的 Emby 库（只实现 GetItemsResult，其余成员不会被走到）。
/// 用 DispatchProxy 而不是手写空实现：ILibraryManager 成员太多，手写会随 SDK 升级而崩。
/// </summary>
static (ILibraryManager Manager, FakeLibraryManager Proxy) BuildFakeLibrary(int count)
{
    var items = new List<BaseItem>(count);
    for (var i = 0; i < count; i++)
    {
        items.Add(new FakeItem(i + 1, $"SSIS-{i:0000}", $"/media/lib1/SSIS-{i}/SSIS-{i:0000}.mp4"));
    }

    var manager = DispatchProxy.Create<ILibraryManager, FakeLibraryManager>();
    var proxy = (FakeLibraryManager)(object)manager;
    proxy.All = items;

    return (manager, proxy);
}

var directCfg = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", UpdateCheckMode = "direct" };
Check("direct 模式合法", directCfg.Validate().Count == 0, string.Join("；", directCfg.Validate()));

var apiCfg = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", UpdateCheckMode = "api" };
Check("api 模式合法", apiCfg.Validate().Count == 0, string.Join("；", apiCfg.Validate()));

var badModeCfg = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", UpdateCheckMode = "whatever" };
Check("非法模式报错", badModeCfg.Validate().Any(e => e.Contains("检查更新方式")), string.Join("；", badModeCfg.Validate()));

var badWebCfg = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", UpdateWebBaseUrl = "ftp://x" };
Check("直链基址协议报错", badWebCfg.Validate().Any(e => e.Contains("直链基址")), string.Join("；", badWebCfg.Validate()));

var badAssetCfg = new PluginConfiguration { JavdbUsername = "u", JavdbPassword = "p", UpdateAssetName = "a/b.dll" };
Check("资产名含斜杠报错", badAssetCfg.Validate().Any(e => e.Contains("资产名")), string.Join("；", badAssetCfg.Validate()));

Check("版本比较：直链版本 9.9.9 比 1.7.0 新",
    UpdateVersion.IsNewer(new Version(9, 9, 9), new Version(1, 7, 0, 0)));
Check("版本比较：同版本不算新",
    !UpdateVersion.IsNewer(new Version(1, 8, 1, 0), new Version(1, 8, 1)));

Console.WriteLine("== 签名 ==");
var signature = JavdbSignature.Create();
Check("签名格式", Regex.IsMatch(signature, @"^\d{10}\.lpw6vgqzsp\.[0-9a-f]{32}$"), signature);
var fixedSignature = JavdbSignature.Create(DateTimeOffset.FromUnixTimeSeconds(1700000000));
Check("签名时间戳可控", fixedSignature.StartsWith("1700000000.", StringComparison.Ordinal), fixedSignature);
Check("设备标识稳定", JavdbSignature.DeriveDeviceUuid("User") == JavdbSignature.DeriveDeviceUuid("user"));
Check("不同账号不同设备", JavdbSignature.DeriveDeviceUuid("a") != JavdbSignature.DeriveDeviceUuid("b"));
Check("设备标识是 UUID", Guid.TryParse(JavdbSignature.DeriveDeviceUuid("user"), out _));

// 登录态落盘：源站强制验证码之后，定时任务唯一的活路就是复用这份 token。
// 所以「跨实例读回」「按账号隔离」「坏文件不炸」这三条必须有测试兜住。
Console.WriteLine("== JavDB 登录态存储 ==");
var tokenDir = Path.Combine(Path.GetTempPath(), "jp-token-" + Guid.NewGuid().ToString("N"));
var tokenStore = new JavdbTokenStore(tokenDir, SilentLogger.Instance);

Check("初始没有登录态", tokenStore.LoadToken("a@b.c") is null);

tokenStore.Save("a@b.c", "tok-A", DateTimeOffset.FromUnixTimeSeconds(1700000000));
var reloaded = new JavdbTokenStore(tokenDir, SilentLogger.Instance).Load("A@B.C");
Check("跨实例可读回（账号大小写不敏感）", reloaded?.Token == "tok-A", reloaded?.Token);
Check("保留获取时间", reloaded?.ObtainedUtc.ToUnixTimeSeconds() == 1700000000);

tokenStore.Save("other@b.c", "tok-B");
Check("不同账号落到不同文件", tokenStore.FilePath("a@b.c") != tokenStore.FilePath("other@b.c"));
Check("不同账号互不影响",
    tokenStore.LoadToken("a@b.c") == "tok-A" && tokenStore.LoadToken("other@b.c") == "tok-B");

tokenStore.Save("a@b.c", string.Empty);
Check("空 token 不覆盖已有值", tokenStore.LoadToken("a@b.c") == "tok-A");

File.WriteAllText(tokenStore.FilePath("broken@b.c"), "{ this is not json");
Check("损坏文件按未登录处理", tokenStore.LoadToken("broken@b.c") is null);

tokenStore.Clear("a@b.c");
Check("Clear 删除登录态", tokenStore.LoadToken("a@b.c") is null);

Check("验证码错要被判成「换图重试」",
    new JavdbLoginResult { Action = "InvalidCaptcha" }.IsCaptchaFailure);
Check("密码错不算验证码错",
    !(new JavdbLoginResult { Action = "NonExistentUser" }).IsCaptchaFailure);

// 配置页的「填账号 → 过验证码 → 保存」顺序要求取码时能带上还没落盘的账号密码。
// 覆盖规则错一条就会出事：密码框留空被当成"清空密码"，定时任务就会拿空密码登录。
Console.WriteLine("== 页面账号密码覆盖 ==");
var globalCfg = new PluginConfiguration
{
    JavdbUsername = "global@b.c",
    JavdbPassword = "global-pass"
};

var unsavedProfile = new UserPlaylistProfile { UserId = "u1" };
var unsavedEffective = globalCfg.ForUser(unsavedProfile);
Check("未保存的 profile 回落到全局账号",
    unsavedEffective.JavdbUsername == "global@b.c" && unsavedEffective.JavdbPassword == "global-pass");

unsavedEffective.ApplyCredentialOverrides("typed@b.c", "typed-pass");
Check("页面输入可覆盖账号与密码",
    unsavedEffective.JavdbUsername == "typed@b.c" && unsavedEffective.JavdbPassword == "typed-pass");
Check("覆盖不污染全局配置",
    globalCfg.JavdbUsername == "global@b.c" && globalCfg.JavdbPassword == "global-pass");

var keepSaved = globalCfg.ForUser(unsavedProfile);
keepSaved.ApplyCredentialOverrides("  ", "");
Check("空输入保持已保存的账号密码",
    keepSaved.JavdbUsername == "global@b.c" && keepSaved.JavdbPassword == "global-pass");

var trimmed = globalCfg.ForUser(unsavedProfile);
trimmed.ApplyCredentialOverrides("  spaced@b.c  ", "  pass  ");
Check("输入两侧空白会被裁掉",
    trimmed.JavdbUsername == "spaced@b.c" && trimmed.JavdbPassword == "pass");

Console.WriteLine();
Console.WriteLine(failures == 0
    ? $"全部通过：{total} 项。"
    : $"失败 {failures} / {total} 项。");

return failures == 0 ? 0 : 1;

// ── 索引测试用的假 Emby 库 ────────────────────────────────────────────────

internal sealed class FakeItem : BaseItem
{
    public FakeItem(long id, string name, string path)
    {
        InternalId = id;
        Name = name;
        Path = path;
    }
}

/// <summary>
/// 只实现 <c>GetItemsResult</c> 的假 <see cref="ILibraryManager"/>。
/// <see cref="FailCalls"/> 里的调用序号会抛异常，用来模拟「库正忙 / 锁表」。
/// </summary>
internal class FakeLibraryManager : DispatchProxy
{
    public List<BaseItem> All = new();

    public HashSet<int> FailCalls = new();

    public int Calls;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "GetItemsResult" &&
            args is { Length: >= 1 } &&
            args[0] is InternalItemsQuery query)
        {
            Calls++;
            if (FailCalls.Contains(Calls))
            {
                throw new InvalidOperationException("database is locked");
            }

            var offset = query.StartIndex ?? 0;
            var limit = query.Limit ?? All.Count;
            var page = All.Skip(offset).Take(limit).ToArray();

            return new QueryResult<BaseItem> { Items = page, TotalRecordCount = All.Count };
        }

        return targetMethod?.ReturnType.IsValueType == true
            ? Activator.CreateInstance(targetMethod.ReturnType)
            : null;
    }
}
