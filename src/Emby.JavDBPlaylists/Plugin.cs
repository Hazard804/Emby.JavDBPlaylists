using System;
using System.Collections.Generic;
using System.IO;
using Emby.JavDBPlaylists.Logging;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.JavDBPlaylists;

/// <summary>
/// 插件入口。Emby 通过反射发现 <see cref="BasePlugin{TConfigurationType}"/> 的实现，
/// 并以固定的 <c>(IApplicationPaths, IXmlSerializer)</c> 构造函数创建 ——
/// 不要给构造函数加参数，Emby 的插件加载器会直接实例化失败。
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>稳定 GUID：一旦发布就不能改，否则 Emby 会把插件当成另一个插件。</summary>
    public static readonly Guid PluginGuid = new("6f1c8a52-9b3e-4d7a-9c21-3a5f8e2d4b70");

    public const string PluginName = "JavDB Playlists";

    /// <summary>配置页资源名（与 csproj 的 EmbeddedResource 逻辑名一致）。</summary>
    public const string ConfigPageResource = "Emby.JavDBPlaylists.Configuration.config.html";

    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// 插件私有数据目录（状态文件、运行报告）。
    /// 不复用基类 DataFolderPath：它在构造期依赖 Name 的虚调用，取值时机不稳定。
    /// </summary>
    public string StateDirectory { get; }

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        StateDirectory = Path.Combine(applicationPaths.PluginConfigurationsPath, "JavdbPlaylists");

        try
        {
            Directory.CreateDirectory(StateDirectory);
        }
        catch (Exception ex)
        {
            PluginLog.Logger.ErrorException("创建插件数据目录失败: {0}", ex, StateDirectory);
        }
    }

    public override string Name => PluginName;

    public override string Description =>
        "登录 JavDB，读取收藏/自建片单，把片单里的番号匹配成 Emby 媒体并写入播放列表。登录态请求强制低频（默认 12-20 秒随机间隔）。";

    public override Guid Id => PluginGuid;

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "JavdbPlaylists",
                EmbeddedResourcePath = ConfigPageResource,
                EnableInMainMenu = false
            }
        };
    }

    /// <summary>取当前配置（永不返回 null）。</summary>
    public static PluginConfiguration CurrentConfiguration =>
        Instance?.Configuration ?? new PluginConfiguration();
}
