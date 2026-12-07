using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MediaBrowser.Model.Logging;

namespace Emby.JavDBPlaylists.Updater;

/// <summary>
/// 插件 dll 的定位结果。<see cref="Path"/> 为空时 <see cref="Diagnostics"/> 会说明每一步试了什么，
/// 直接写进日志和配置页状态里，避免只给一句「拿不到路径」让人无从下手。
/// </summary>
public sealed class DllLocation
{
    /// <summary>定位到的 dll 绝对路径；定位失败为 <c>null</c>。</summary>
    public string? Path { get; init; }

    /// <summary>定位过程与失败原因（多行）。</summary>
    public string Diagnostics { get; init; } = string.Empty;

    public bool Found => !string.IsNullOrWhiteSpace(Path);

    /// <summary>给诊断脚本 / 单测用：直接指定路径，不做探测。</summary>
    public static DllLocation FromPath(string? path, string note = "由调用方显式指定") => new()
    {
        Path = string.IsNullOrWhiteSpace(path) ? null : System.IO.Path.GetFullPath(path),
        Diagnostics = string.IsNullOrWhiteSpace(path) ? $"路径为空（{note}）" : note
    };
}

/// <summary>
/// 定位「Emby 实际加载的那份插件 dll」。
///
/// 为什么不能直接用 <see cref="Assembly.Location"/>：Emby 的插件加载器读文件后用
/// <c>Assembly.Load(byte[])</c> 载入，位置信息为空字符串（这也是旧版报
/// 「拿不到当前插件 dll 的路径」的原因）。
///
/// 所以顺序是：
/// <list type="number">
/// <item><c>IApplicationPaths.PluginsPath</c> 下按文件名找（<c>plugins/JavDBPlaylists/xxx.dll</c>）；</item>
/// <item>找不到才退回 <c>Assembly.Location</c>（非 Emby 宿主、开发调试时仍能工作）。</item>
/// </list>
/// 候选文件必须能被 <see cref="AssemblyName.GetAssemblyName(string)"/> 读出**同名程序集**，
/// 避免误替换同目录下别的 dll。
/// </summary>
public static class PluginDllLocator
{
    /// <summary>往下找几层子目录（常规是 1 层，兼容压缩包多套一层的情况）。</summary>
    private const int MaxDepth = 3;

    /// <summary>目录遍历的硬上限，防止插件目录里有异常巨大的树时卡住。</summary>
    private const int MaxDirectories = 400;

    /// <summary>诊断信息里最多列出多少个候选 / 子目录名。</summary>
    private const int MaxListedItems = 12;

    /// <summary>
    /// 探测插件 dll 路径（不依赖 Emby 的 <c>Plugin</c> 类型，便于单测）。
    /// </summary>
    /// <param name="pluginsPath">Emby 的插件根目录（<c>IApplicationPaths.PluginsPath</c>）。</param>
    /// <param name="assemblyLocation"><c>Assembly.Location</c>，Emby 下通常为空。</param>
    /// <param name="assemblyName">程序集简单名（如 <c>Emby.JavDBPlaylists</c>）。</param>
    /// <param name="assemblyVersion">当前运行版本，仅用于诊断输出与候选排序参考。</param>
    /// <param name="programDataPath">
    /// 可选的 <c>IApplicationPaths.ProgramDataPath</c>：拿不到 <c>PluginsPath</c> 时
    /// 按 <c>{ProgramDataPath}/plugins</c> 再试一次（Emby 的固定布局）。
    /// </param>
    public static DllLocation Resolve(
        string? pluginsPath,
        string? assemblyLocation,
        string? assemblyName,
        Version? assemblyVersion,
        string? programDataPath = null)
    {
        var notes = new List<string>();
        var expectedName = string.IsNullOrWhiteSpace(assemblyName)
            ? "Emby.JavDBPlaylists"
            : assemblyName.Trim();

        notes.Add($"目标程序集：{expectedName} {assemblyVersion?.ToString() ?? "(版本未知)"}");
        notes.Add(
            string.IsNullOrWhiteSpace(assemblyLocation)
                ? "Assembly.Location：空（Emby 用 byte[] 加载插件，属正常现象，不能作为路径来源）"
                : $"Assembly.Location：{assemblyLocation}");

        notes.Add(
            string.IsNullOrWhiteSpace(pluginsPath)
                ? "PluginsPath：未知（没拿到 IApplicationPaths.PluginsPath）"
                : $"PluginsPath：{pluginsPath}");

        // ── ① 插件目录（最可信：Emby 启动时就是从这里加载的）──
        foreach (var (root, source) in CandidateRoots(pluginsPath, programDataPath, notes))
        {
            if (!Directory.Exists(root))
            {
                notes.Add($"  → {source} 目录不存在：{root}");
                continue;
            }

            var candidates = new List<Candidate>();
            var fileName = expectedName + ".dll";

            Collect(root, fileName, expectedName, 0, candidates, notes);

            foreach (var (directory, depth) in EnumerateDirectories(root, MaxDepth))
            {
                Collect(directory, fileName, expectedName, depth, candidates, notes);
            }

            if (candidates.Count == 0)
            {
                notes.Add($"  → 在 {source} 的 {MaxDepth} 层子目录内没有找到可用的 {fileName}");
                notes.Add($"  → {root} 下的子目录：" + ListDirectories(root));
                continue;
            }

            var picked = Pick(candidates);
            DescribeCandidates(candidates, picked, notes);
            return new DllLocation { Path = picked.Path, Diagnostics = string.Join(Environment.NewLine, notes) };
        }

        // ── ② 加载位置兜底（插件不在 plugins 目录时，例如开发机直接引用）──
        if (!string.IsNullOrWhiteSpace(assemblyLocation) && File.Exists(assemblyLocation))
        {
            if (MatchesAssembly(assemblyLocation, expectedName, notes))
            {
                notes.Add($"  → 退回使用 Assembly.Location：{assemblyLocation}");
                notes.Add("    注意：该文件不在 Emby 插件目录内，可能不是宿主加载的那份。");

                return new DllLocation { Path = assemblyLocation, Diagnostics = string.Join(Environment.NewLine, notes) };
            }
        }

        notes.Add("结论：定位失败。请确认插件目录下有 " + expectedName + ".dll，并在插件页核对安装路径。");

        return new DllLocation { Path = null, Diagnostics = string.Join(Environment.NewLine, notes) };
    }

    /// <summary>探测根目录：优先 PluginsPath，其次 ProgramDataPath/plugins（布局不同/属性为空时兜底）。</summary>
    private static IEnumerable<(string Root, string Source)> CandidateRoots(
        string? pluginsPath,
        string? programDataPath,
        List<string> notes)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(pluginsPath))
        {
            var root = pluginsPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (seen.Add(root))
            {
                yield return (root, "PluginsPath");
            }
        }

        if (!string.IsNullOrWhiteSpace(programDataPath))
        {
            var derived = Path.Combine(
                programDataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                "plugins");

            if (seen.Add(derived))
            {
                notes.Add($"ProgramDataPath 推导的插件目录：{derived}");
                yield return (derived, "ProgramDataPath 推导");
            }
        }
    }

    /// <summary>把「找不到路径」的诊断压成一行，用于塞进接口返回的 message（日志里仍是完整多行）。</summary>
    public static string Summarize(DllLocation location)
    {
        if (location.Found)
        {
            return location.Path!;
        }

        var lines = location.Diagnostics
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        var text = string.Join("；", lines);

        const int max = 400;
        const string suffix = "…（完整诊断见插件日志）";

        if (text.Length <= max)
        {
            return text;
        }

        return text.Substring(0, max - suffix.Length) + suffix;
    }

    // ── 内部 ──────────────────────────────────────────────────────────────

    private sealed class Candidate
    {
        public string Path { get; init; } = string.Empty;

        public string Directory { get; init; } = string.Empty;

        public int Depth { get; init; }

        public long Size { get; init; }

        public DateTime LastWriteUtc { get; init; }

        public Version? Version { get; init; }
    }

    private static void Collect(
        string directory,
        string fileName,
        string expectedName,
        int depth,
        List<Candidate> candidates,
        List<string> notes)
    {
        var path = Path.Combine(directory, fileName);

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            notes.Add($"  ! 无法检查 {path}：{ex.GetType().Name}");
            return;
        }

        // 同名但程序集名不同的 dll（几乎不可能，但宁可多查一次）直接排除。
        var assemblyName = TryReadAssemblyName(path, expectedName, out var metadataReadable, notes);
        if (assemblyName is null)
        {
            if (metadataReadable)
            {
                return;
            }

            // 元数据读不出来（文件被独占占用 / 权限受限）时不能直接放弃：
            // 否则插件目录整体不可读时永远定位不到自己。用文件名 + 内容特征兜底。
            if (!ContainsAssemblyNameHint(path, expectedName))
            {
                notes.Add($"  ! 跳过 {path}：读不出程序集元数据，且内容里没有 {expectedName} 字样");
                return;
            }

            notes.Add($"  ? {path}：读不出程序集元数据，但文件名与内容都指向 {expectedName}，仍作为候选");
        }

        candidates.Add(new Candidate
        {
            Path = path,
            Directory = directory,
            Depth = depth,
            Size = info.Length,
            LastWriteUtc = info.LastWriteTimeUtc,
            Version = assemblyName?.Version
        });
    }

    private static AssemblyName? TryReadAssemblyName(
        string path,
        string expectedName,
        out bool metadataReadable,
        List<string> notes)
    {
        try
        {
            var name = AssemblyName.GetAssemblyName(path);
            metadataReadable = true;

            if (!string.Equals(name.Name, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"  ! 跳过 {path}：程序集名是 {name.Name}，不是 {expectedName}");
                return null;
            }

            return name;
        }
        catch (Exception ex)
        {
            metadataReadable = false;
            notes.Add($"  ! {path}：程序集元数据读取失败（{ex.GetType().Name}）");
            return null;
        }
    }

    /// <summary>读文件头一段字节，确认里面有程序集名（只用于元数据读不出来时的兜底）。</summary>
    private static bool ContainsAssemblyNameHint(string path, string expectedName)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            var buffer = new byte[64 * 1024];
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read < 2 || buffer[0] != (byte)'M' || buffer[1] != (byte)'Z')
            {
                return false;
            }

            var text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
            return text.Contains(expectedName, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool MatchesAssembly(string path, string expectedName, List<string> notes) =>
        TryReadAssemblyName(path, expectedName, out _, notes) is not null;

    /// <summary>
    /// 选一个：目录名像本插件的最优先（<c>plugins/JavDBPlaylists/</c>），其次层级最浅，最后取最新写入的。
    /// </summary>
    private static Candidate Pick(List<Candidate> candidates)
    {
        return candidates
            .OrderByDescending(c => LooksLikeOwnFolder(c.Directory) ? 1 : 0)
            .ThenBy(c => c.Depth)
            .ThenByDescending(c => c.LastWriteUtc)
            .First();
    }

    private static bool LooksLikeOwnFolder(string directory)
    {
        var folder = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        var normalized = Normalize(folder);
        return normalized is "javdbplaylists" or "emby.javdbplaylists" or "javdbplaylistsplugin";
    }

    private static string Normalize(string text) =>
        new string(text.Where(ch => !char.IsWhiteSpace(ch) && ch != '-' && ch != '_').ToArray()).ToLowerInvariant();

    private static void DescribeCandidates(List<Candidate> candidates, Candidate picked, List<string> notes)
    {
        if (candidates.Count == 1)
        {
            notes.Add($"  → 命中：{picked.Path}（{picked.Size} 字节，{picked.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm} 写入）");
            return;
        }

        notes.Add($"  → 找到 {candidates.Count} 个候选，选用目录名最匹配、层级最浅、写入最新的那个：");
        foreach (var candidate in candidates.Take(MaxListedItems))
        {
            var mark = ReferenceEquals(candidate, picked) ? "  [选用] " : "         ";
            notes.Add(
                $"{mark}{candidate.Path}  v{candidate.Version?.ToString() ?? "?"}  {candidate.Size} 字节  " +
                $"{candidate.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        }

        if (candidates.Count > MaxListedItems)
        {
            notes.Add($"          …另有 {candidates.Count - MaxListedItems} 个未列出");
        }
    }

    private static string ListDirectories(string root)
    {
        try
        {
            var names = Directory.GetDirectories(root)
                .Select(d => Path.GetFileName(d))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Take(MaxListedItems)
                .ToList();

            return names.Count == 0 ? "（无子目录）" : string.Join("、", names);
        }
        catch (Exception ex)
        {
            return $"（枚举失败：{ex.GetType().Name}）";
        }
    }

    /// <summary>广度优先遍历子目录，限制总数量与深度（不跟符号链接造成的环）。</summary>
    private static IEnumerable<(string Path, int Depth)> EnumerateDirectories(string root, int maxDepth)
    {
        var queue = new Queue<(string Path, int Depth)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };

        queue.Enqueue((root, 0));

        while (queue.Count > 0 && seen.Count <= MaxDirectories)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            string[] children;
            try
            {
                children = Directory.GetDirectories(current);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (!seen.Add(child))
                {
                    continue;
                }

                yield return (child, depth + 1);
                queue.Enqueue((child, depth + 1));
            }
        }
    }
}
