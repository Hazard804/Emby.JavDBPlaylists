# Emby.JavDBPlaylists

把 **JavDB 的清单（片单）** 同步成 **Emby 播放列表** 的插件。

登录你在 JavDB 的账号 → 读取「收藏的清单 / 我创建的清单」→ 取每个清单里的番号 → 在 Emby 媒体库里匹配 → 写入对应的 Emby 播放列表。

最大的约束来自源站风控：**所有登录态请求默认 12-20 秒随机间隔、全局串行**，宁可慢，不要被封。

---

## 1. 功能

| 能力 | 说明 |
| --- | --- |
| 清单来源 | 收藏的清单（`/v1/users/collected_lists`）、我创建的清单（`/v1/lists/simple`）、两者、或手工填 ID |
| 清单过滤 | 按 ID 白/黑名单、名称关键字白/黑名单、单次运行数量上限 |
| 番号匹配 | 归一化后缀/分隔符/全角/分片（`ABC-123`、`abc_123`、`ABC123`、`ABC-123-C`、`FC2-PPV-1234567`、`T28-123`、`259LUXU-1234`） |
| 库索引 | 一次拉全库、按标题/原名/文件名建番号键表，O(1) 查表；不受 Emby 分词影响 |
| 别名匹配 | `259LUXU-1234` 能命中文件名写成 `LUXU-1234` 的媒体（仅在全库唯一时启用） |
| 多版本 | 同一番号的 1080p / 4K / 分片可全部加入，或只取最佳匹配 |
| 播放列表 | 一清单对应一个列表（默认），或全部合并成一个列表 |
| 更新方式 | 增量追加（默认、安全）或删除重建（顺序最准） |
| 定时运行 | 注册为 Emby 计划任务，默认每 6 小时，可在控制台改周期 / 手动运行 |
| 状态持久化 | 每个清单的番号指纹、上次结果、Emby 列表 ID 写入 `state.json`，重启不丢 |
| 风控保护 | 429 冷却 10 分钟、封禁冷却 60 分钟，冷却跨重启保留，期间零请求 |
| 演练模式 | 只算不写，用于上线前确认匹配率 |

---

## 2. 安装

### 2.1 直接使用编译好的 DLL

1. 取 `dist/JavDBPlaylists/Emby.JavDBPlaylists.dll`。
2. 复制到 Emby 插件目录：
   - Windows：`%AppData%\Emby-Server\programdata\plugins\JavDBPlaylists\`
   - Linux：`/var/lib/emby/plugins/JavDBPlaylists/`
   - Docker：`/config/plugins/JavDBPlaylists/`
3. 重启 Emby。
4. 控制台 → 插件 → 找到 **JavDB Playlists** → 设置。

### 2.2 从源码构建

需要 .NET 8 SDK（`net8.0`，对应 Emby 4.9+）。

```bash
# Linux / macOS / Git Bash
./build.sh

# Windows PowerShell
./build.ps1
```

产物：

```
dist/JavDBPlaylists/Emby.JavDBPlaylists.dll
dist/JavDBPlaylists.zip
```

编译引用的 SDK 版本由 `src/Emby.JavDBPlaylists/Emby.JavDBPlaylists.csproj` 里的 `EmbySdkVersion` 控制，默认 `4.9.1.90`（最新稳定版）。

> **不要用 4.11 beta 编译后跑在 4.9 服务器上**：插件引用的 `MediaBrowser.Common` 版本高于服务器提供的版本会直接 `FileLoadException`。要跑 4.11 beta 就把这个属性改成 `4.11.0.18-beta` 重新编译。

### 2.3 兼容性

| Emby 版本 | 目标框架 | 状态 |
| --- | --- | --- |
| 4.9.x | net8.0 | 默认支持（SDK 4.9.1.90） |
| 4.10 / 4.11 beta | net8.0 | 改 `EmbySdkVersion` 重新编译 |
| 4.8.x | net6.0 | 未适配（需要改 TFM 并降级 SDK） |

---

## 3. 配置

控制台 → 插件 → JavDB Playlists → 设置。

### 3.1 JavDB 账号

| 项 | 默认 | 说明 |
| --- | --- | --- |
| API 地址 | `https://jdforrepam.com/api` | 源站换域名时只改这里，结尾不要带 `/` |
| 用户名 / 密码 | 空 | App API 登录用；只存在插件 XML 配置里，不会写日志 |
| 测试登录 | — | 会真实发 2 个登录态请求，最长约 40 秒（含随机间隔） |

### 3.2 清单来源

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 同步哪些清单 | 收藏的清单 | 收藏 / 自建 / 两者 / 仅手工 |
| 手工清单 ID | 空 | 逗号或换行分隔；非「仅手工」模式时作为补充 |
| 只同步这些 ID | 空 | 白名单 |
| 跳过这些 ID | 空 | 黑名单 |
| 名称包含 | 空 | 任一关键字命中才同步 |
| 名称排除 | 空 | 命中任一关键字就跳过 |
| 单次最多清单数 | 30 | 最久未同步的优先，保证轮转覆盖 |
| 每清单最多页数 | 50 | 24 部/页，50 页 = 1200 部 |

### 3.3 限流（不建议调低）

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 登录态最小/最大间隔 | 12 / 20 秒 | 登录、收藏清单、我的清单都走这个间隔，实际值在区间内随机 |
| 匿名最小/最大间隔 | 1500 / 3500 毫秒 | 清单内容（`/v1/movies/tags`）用这组 |
| 429 冷却 | 10 分钟 | 命中 HTTP 429 后暂停全部请求 |
| 封禁冷却 | 60 分钟 | 识别到 `BannedUser` / 「異常採集」文案后暂停 |

> 为什么登录态这么慢：源站判定「异常采集」看的是同一账号短时间内的登录态请求密度。12-20 秒随机 ≈ 3-5 次/分钟，已经远低于人工浏览。固定间隔反而更像脚本，所以必须带抖动。

### 3.4 Emby 播放列表

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 名称模板 | `{name} [JavDB:{id}]` | 支持 `{name}`（必填）、`{id}`、`{count}` |
| 更新策略 | 增量 | 增量只追加；重建 = 删除后按源顺序重建 |
| 合并到一个列表 | 关 | 开启后所有清单写入同一个列表 |
| 合并名称 | `JavDB 收藏清单` | 仅合并模式 |
| 归属用户 | 空 | 用户名或 ID，空 = 第一个管理员 |
| 全库索引匹配 | 开 | 关闭后回退为逐条 SearchTerm 搜索（受分词影响，不推荐） |
| Emby 搜索并发 | 4 | 仅索引构建失败、回退搜索时生效 |
| 多版本全部加入 | 开 | 关闭则同一番号只取最高分的一个 |
| 指纹未变跳过 | 开 | 省 JavDB 请求 |

### 3.5 运行

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 单次最长运行 | 240 分钟 | 超时优雅停止，剩余清单下次继续 |
| 连续失败终止 | 3 | 连续 N 个清单失败则终止本轮 |
| 演练模式 | 关 | 只算不写 |
| 详细匹配日志 | 关 | 每个番号打印命中字段与分数 |

### 3.6 定时

控制台 → **计划任务** → **JavDB 片单同步**：

- 默认触发：每 6 小时
- 可改周期、可手动「运行」
- 手动与定时同时触发时，第二次直接退出（不排队）

---

## 4. 数据流

```
JavDB App API                         Emby 进程内
┌──────────────────────┐        ┌───────────────────────────┐
│ POST /v1/sessions    │  token │ JavdbApiClient            │
│ GET  /v1/users/      │◀──────▶│  + JavdbRateLimiter       │
│      collected_lists │        │  (串行 + 随机间隔 + 冷却)  │
│ GET  /v1/lists/simple│        └────────────┬──────────────┘
│ GET  /v1/movies/tags │                     │ 番号
│      ?filter_by=0:l: │                     ▼
└──────────────────────┘        ┌───────────────────────────┐
                                │ VideoCodeMatcher          │
                                │  归一化 / 分片 / 边界判定  │
                                └────────────┬──────────────┘
                                             ▼
                                ┌───────────────────────────┐
                                │ EmbyMediaMatcher          │
                                │  ILibraryManager 本地查询  │
                                └────────────┬──────────────┘
                                             ▼
                                ┌───────────────────────────┐
                                │ EmbyPlaylistWriter        │
                                │  IPlaylistManager 创建/追加│
                                └───────────────────────────┘
```

详细设计、错误矩阵、边界条件见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

---

## 5. 关键的边界保护

这些不是「顺带处理」，而是设计时就定死的规则：

1. **空清单绝不覆盖 Emby**
   源清单 0 部时跳过，不删也不清空对应播放列表 —— 分不清「源清单被清空」和「源站这次返回异常」。

2. **抓取不完整不重建**
   分页达到 `MaxPagesPerList` 上限或中途失败时，结果标记为不完整；合并模式下只要有清单失败就降级为增量写入，避免把「没抓到的部分」删掉。

3. **封禁/限流立即终止本轮**
   识别到 `BannedUser`、429、本地冷却时直接 break，不再尝试下一个清单 —— 继续请求只会延长封禁。

4. **冷却跨重启保留**
   `state.json` 记录冷却截止时间，Emby 重启后仍然不请求。

5. **单清单失败隔离**
   单个清单的异常（源站 5xx、解析失败、Emby 写入失败）只影响自己；连续 3 个失败才终止整轮。

6. **番号边界判定**
   `ABC-123` 不会匹配 `ABC-1234`（尾部数字边界），也不会匹配 `XABC-123`（前缀扩展边界）；`ABC-123-C` 能与 `ABC-123` 的正片区分。

7. **别名只在唯一时启用**
   `259LUXU-1234` 能命中 `LUXU-1234`，但前提是全库只有一部素材的别名是 `LUXU1234`；同时存在 `300LUXU-1234` 时宁可判未命中，也不猜。

8. **播放列表名带 ID**
   默认 `{name} [JavDB:{id}]`，不同账号下的同名清单不会互相覆盖。

9. **状态原子写**
   `state.json` 先写 `.tmp` 再 `File.Move(overwrite)`，进程被杀不会留下半个 JSON；损坏时回退为空状态而不是崩溃。

---

## 6. 排错

日志位置：Emby 控制台 → 日志，搜索 `JavDB`。

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| `JavDB 账号被源站封禁` | 请求太快或历史行为被判定异常 | 等冷却结束（默认 60 分钟），确认间隔没被调小 |
| `JavDB 接口限流（HTTP 429）` | IP 或账号被限流 | 等 10 分钟；必要时把间隔调大 |
| `登录态无效` 反复出现 | 密码改了 / 账号在别处登录被顶 | 重新填密码，点「测试登录」 |
| 播放列表是空的 | 番号没匹配到 Emby 媒体 | 打开「详细匹配日志」，看是 Name/Path 哪个字段没命中；确认 Emby 里文件名含番号 |
| 清单一直「跳过」 | 指纹未变且列表存在 | 正常行为；想强制刷新就关掉「指纹未变跳过」或删掉对应播放列表 |
| 播放列表名重复 | 模板去掉了 `{id}`，且不同账号有同名清单 | 保留 `{id}` |
| 插件加载失败 | SDK 版本高于服务器 | 用与服务器匹配的 `EmbySdkVersion` 重新编译 |

卸载 / 重装：

- 配置：`programdata/config/plugins/Emby.JavDBPlaylists.xml`（Emby 按插件名生成）
- 状态：`programdata/config/JavdbPlaylists/state.json`

---

## 7. 项目结构

```
src/Emby.JavDBPlaylists/
├── Plugin.cs                     插件入口（固定两参数构造）
├── PluginConfiguration.cs        配置模型 + 校验
├── Configuration/config.html     配置页（内嵌资源）
├── Javdb/
│   ├── JavdbSignature.cs         jdSignature / 设备标识
│   ├── JavdbRateLimiter.cs       串行 + 随机间隔 + 冷却
│   ├── JavdbApiClient.cs         登录 / 清单 / 片单内容
│   ├── JavdbModels.cs            清单与影片模型
│   └── JavdbExceptions.cs        异常分类
├── Sync/
│   ├── VideoCodeMatcher.cs       番号归一化与匹配打分
│   ├── PlaylistSyncService.cs    编排：拉取 → 匹配 → 写入 → 记状态
│   └── SyncStateStore.cs         状态持久化（原子写）
├── EmbyIntegration/
│   ├── EmbyMediaMatcher.cs       ILibraryManager 搜索
│   └── EmbyPlaylistWriter.cs     IPlaylistManager 写入
├── Tasks/SyncJavdbPlaylistsTask.cs
├── Api/JavdbPlaylistsService.cs  状态 / 测试登录接口
└── Logging/                      PluginLog + SilentLogger
```

测试：

```bash
cd tests/Emby.JavDBPlaylists.Tests
dotnet run -c Release
```

当前 59 项断言覆盖：番号归一化、解析（含 `259LUXU` / `1PONDO` 数字前缀）、别名、边界匹配、库索引键提取、配置校验、指纹稳定性、状态读写、签名格式。

---

## 8. 与 avdl 实现的关系

本项目参考了 `D:\Code\avdl` 的 JavDB 接入方式（签名算法、登录参数、`filter_by=0:l:{id}:` 片单内容端点、Emby 播放列表 API 语义），但做了四处不同选择：

1. **不落数据库**：单机插件用 JSON 状态文件足够，不引入 MySQL / Alembic。
2. **不换账号池**：插件只服务一个配置账号，避免「换号读到别人收藏」这类语义错误。
3. **写入走 Emby 内部服务**：`IPlaylistManager` 直接在进程内调用，不需要 API Key，也不需要本地 HTTP 往返。
4. **匹配走全库索引而不是 SearchTerm**：avdl 在外部只能靠 REST 搜索，不得不加「结果 ≤5 全要、≥20 放弃」的启发式；插件能直接拿整个 ItemRepository 建键表，既绕开分词，也避免 N 次查询。

限流策略比 avdl 更保守：avdl 登录态默认 0.5 QPS（2 秒），本项目默认 12-20 秒。
