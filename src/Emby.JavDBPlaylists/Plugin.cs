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

    /// <summary>配置页控制器资源名。页面 HTML 通过 <c>data-controller="__plugin/JavdbPlaylistsjs182"</c> 引用它。</summary>
    public const string ConfigScriptResource = "Emby.JavDBPlaylists.Configuration.config.js";

    /// <summary>
    /// 控制器页的「页名」。Emby 的加载逻辑是：
    /// <c>data-controller="__plugin/X"</c> → 去掉前缀得 <c>X</c>
    /// → <c>Dashboard.getPluginUrl(X)</c> → <c>/web/configurationpage?name=X</c>。
    ///
    /// 所以这里只能填纯页名，不能自己拼 <c>configurationpage?name=...</c>（会被二次编码成
    /// <c>name=configurationpage%3Fname%3D...</c>，服务端查不到页面，视图永远停在 page-hidden，
    /// 表现就是「插件显示在列表里但点开是空白」）。URL 固定为 <c>?name=页名</c>，
    /// 也就没法用 <c>?v=</c> 破缓存 —— 需要破缓存时改这个页名，并同步改 config.html 的 data-controller。
    /// </summary>
    public const string ConfigScriptPage = "JavdbPlaylistsjs182";

    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// 插件私有数据目录（状态文件、运行报告）。
    /// 不复用基类 DataFolderPath：它在构造期依赖 Name 的虚调用，取值时机不稳定。
    /// </summary>
    public string StateDirectory { get; }

    /// <summary>
    /// Emby 的插件根目录（<c>...\programdata\plugins</c>）。
    ///
    /// 自动更新必须靠它定位自己的 dll：Emby 用 <c>Assembly.Load(byte[])</c> 加载插件，
    /// <see cref="System.Reflection.Assembly.Location"/> 为空字符串，拿不到任何路径。
    /// </summary>
    public string PluginsPath { get; }

    /// <summary>
    /// Emby 的 programdata 目录。拿不到 <see cref="PluginsPath"/> 时，
    /// 自动更新会按 <c>{ProgramDataPath}/plugins</c> 再试一次（Emby 的固定布局）。
    /// </summary>
    public string ProgramDataPath { get; }

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        StateDirectory = Path.Combine(applicationPaths.PluginConfigurationsPath, "JavdbPlaylists");
        PluginsPath = applicationPaths.PluginsPath ?? string.Empty;
        ProgramDataPath = applicationPaths.ProgramDataPath ?? string.Empty;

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
        // 顺序很重要：Emby 的「插件」列表按 PluginId 取第一个配置页作为卡片入口，
        // 所以 HTML 页必须排在控制器 JS 页之前。
        //
        // EnableInMainMenu + MenuSection + MenuIcon + DisplayName 是左侧导航入口的标准写法
        // （JavScraper、Backup & Restore、CustomCssJS Provider 都是这样注册的）。
        // 它不会把页面从「插件」卡片列表里挤掉：那边的过滤条件是 EnableInUserMenu，
        // 和这个标记是两回事（已在真实服务器上核对过 /web/configurationpages 的返回）。
        return new[]
        {
            new PluginPageInfo
            {
                Name = "JavdbPlaylists",
                EmbeddedResourcePath = ConfigPageResource,
                // 明确标记「这是插件的设置页」：插件列表里的齿轮/设置按钮会打开它，
                // 而不是在多个页里随便挑一个（挑到控制器的 .js 页就会是一片空白）。
                IsMainConfigPage = true,
                EnableInMainMenu = true,
                // 同一个页面也挂到「用户设置」里：普通用户点进去只能看到自己的配置。
                EnableInUserMenu = true,
                MenuSection = "server",
                MenuIcon = "playlist_play",
                DisplayName = "JavDB 片单"
            },
            new PluginPageInfo
            {
                Name = ConfigScriptPage,
                EmbeddedResourcePath = ConfigScriptResource,
                IsMainConfigPage = false,
                EnableInMainMenu = false,
                EnableInUserMenu = false
            }
        };
    }

    /// <summary>取当前配置（永不返回 null）。</summary>
    public static PluginConfiguration CurrentConfiguration =>
        Instance?.Configuration ?? new PluginConfiguration();
}
