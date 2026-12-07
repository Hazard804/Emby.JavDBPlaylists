# 架构与设计说明

## 1. 目标与约束

### 目标

把 JavDB 账号下的清单（片单）同步为 Emby 播放列表，交给 Emby 的计划任务定时执行，长期稳定运行。

### 硬约束

| 约束 | 来源 | 设计后果 |
| --- | --- | --- |
| 登录态请求必须极慢 | 源站按账号+设备判「异常采集」 | 全局串行、12-20 秒随机间隔、冷却期零请求 |
| 插件跑在 Emby 进程内 | Emby 插件模型 | 用 `ILibraryManager` / `IPlaylistManager`，不走 HTTP、不需要 API Key |
| 插件只能有 `(IApplicationPaths, IXmlSerializer)` 构造函数 | Emby 插件加载器 | 日志通过计划任务的 DI 构造注入后挂到 `PluginLog` |
| 一次运行可能几十分钟 | 12-20 秒/请求 | 可取消、可超时、单清单失败隔离、状态可恢复 |
| 番号写法不统一 | JavDB vs 文件名 | 归一化 + 边界判定 + 候选扫描 |

---

## 2. 组件

```
┌──────────────────────────────────────────────────────────────────┐
│ Plugin (BasePlugin<PluginConfiguration>, IHasWebPages)           │
│  · 固定两参数构造，暴露 Instance / StateDirectory                  │
└───────────────┬──────────────────────────────────────────────────┘
                │
    ┌───────────┴────────────┐
    │                        │
┌───▼─────────────────┐  ┌───▼──────────────────────────┐
│ SyncJavdbPlaylists  │  │ JavdbPlaylistsService        │
│ Task (IScheduledTask)│  │ (IService: Status/Test)      │
│  · DI 构造           │  │  · 只读状态、测试登录         │
│  · 全局互斥锁        │  └──────────────────────────────┘
└───┬─────────────────┘
    │
┌───▼──────────────────────────────────────────────────────────────┐
│ PlaylistSyncService                                              │
│  1. 校验配置 → 恢复冷却                                          │
│  2. LoadLists（collected / mine / manual）                       │
│  3. FilterAndOrder（ID/关键字/数量，最久未同步优先）               │
│  4. 逐清单：抓番号 → 指纹 → 匹配 → 写入 → 记状态                  │
│     （或合并模式：全部抓完 → 去重 → 一次写入）                     │
└───┬───────────────┬────────────────┬───────────────────────────┘
    │               │                │
┌───▼─────────┐ ┌───▼──────────┐ ┌───▼──────────────────┐
│JavdbApiClient│ │VideoCodeMatcher│ │EmbyLibraryIndex     │
│ + RateLimiter│ │LibraryCodeKeys │ │EmbyMediaMatcher     │
└──────────────┘ └──────────────┘ │EmbyPlaylistWriter    │
                                  └──────────────────────┘
```

### 职责边界

| 组件 | 只做 | 不做 |
| --- | --- | --- |
| `JavdbRateLimiter` | 串行调度、随机间隔、冷却 | 不懂业务、不重试 |
| `JavdbApiClient` | 签名、发请求、错误分类 | 不决定跳过/重试策略的上层语义 |
| `VideoCodeMatcher` | 归一化、解析、打分 | 不访问 Emby / 网络 |
| `EmbyMediaMatcher` | 本地库搜索与打分 | 不写库 |
| `EmbyPlaylistWriter` | 创建/追加播放列表 | 不决定内容 |
| `PlaylistSyncService` | 编排与状态 | 不拼 HTTP、不解析 JSON |

---

## 3. JavDB API 契约

### 3.1 通用

- Base：`https://jdforrepam.com/api`（可配置）
- 头：`jdSignature: {unix}.lpw6vgqzsp.{md5(unix + secret)}`
- 登录态：`Authorization: Bearer {token}`
- 成功：`{"success": 1, "data": {...}}`
- 失败：`{"success": 0, "action": "...", "message": "..."}`

关键 `action`：

| action / 文案 | 含义 | 处理 |
| --- | --- | --- |
| `JWTVerificationError` / 「請登錄帳號」 | 登录态缺失/失效 | 重登一次；匿名端点则升级为带 token |
| `BannedUser` / 「帳號已被禁用」「異常採集」 | 账号封禁 | 长冷却 60 分钟，终止本轮 |
| 其它 | 业务失败 | 记录并跳过该清单 |

### 3.2 端点

| 用途 | 方法 | 路径 | 鉴权 | 限流档 |
| --- | --- | --- | --- | --- |
| 登录 | POST | `/v1/sessions` | 无 | 登录态 |
| 账号资料 | GET | `/v1/users?page=1` | 是 | 登录态 |
| 收藏的清单 | GET | `/v1/users/collected_lists?sort_by=create&page=N&limit=24` | 是 | 登录态 |
| 我的清单 | GET | `/v1/lists/simple` | 是 | 登录态 |
| 清单内容 | GET | `/v1/movies/tags?type=0&filter_by=0:l:{id}:&sort_by=release&order_by=desc&page=N&limit=24` | 否 | 匿名 |

登录参数（query）：`username, password, device_uuid, device_name=iPhone, device_model=iPhone, platform=ios, system_version=17.4, app_version=official, app_version_number=1.9.29, app_channel=official`。

`device_uuid` 按用户名派生（MD5 → UUID 格式），保证：
- 同账号重复登录仍是同一设备；
- 不同账号不共享设备指纹。

### 3.3 响应字段

清单：

```json
{"id": "newb8X", "name": "2024 最佳", "movies_count": 42,
 "username": "owner", "is_private": false}
```

影片：

```json
{"id": "2wB2y", "number": "ABC-123", "origin_title": "...",
 "title": "...", "release_date": "2024-01-01"}
```

`number` 缺失时回退 `code`，再回退作品 ID（此时无法匹配 Emby，会被计为未命中）。

---

## 4. Emby 集成

### 4.1 为什么用内部服务

| 方案 | 需要 API Key | 需要用户 ID | 版本风险 | 性能 |
| --- | --- | --- | --- | --- |
| REST `/emby/Playlists` | 是 | 是 | 低 | 多一次 HTTP |
| `IPlaylistManager` | 否 | 只需 owner | 中（签名跨版本稳定） | 进程内直调 |

选内部服务，代价是必须用**不高于服务器版本**的 SDK 编译。

### 4.2 用到的接口

```csharp
// 查询媒体
ILibraryManager.GetItemList(new InternalItemsQuery {
    SearchTerm = code,
    IncludeItemTypes = new[] { "Movie", "Video" },
    Recursive = true,
    Limit = 60
});

// 查询播放列表
ILibraryManager.GetItemList(new InternalItemsQuery {
    IncludeItemTypes = new[] { "Playlist" },
    Recursive = true
});

// 创建：返回 PlaylistCreationResult（不是 Playlist）
var result = await IPlaylistManager.CreatePlaylist(new PlaylistCreationRequest {
    Name = name,
    ItemIdList = long[],      // BaseItem.InternalId
    User = owner,
    MediaType = "Video",
    IsPublic = false
});
result.Id              // 新播放列表的 ID（字符串）
result.ItemAddedCount  // 实际加入数（Emby 侧去重后的真实值）

// 追加（内部按 item id 去重）
IPlaylistManager.AddToPlaylist(long playlistId, long[] itemIds, User user);

// 删除（重建模式）
ILibraryManager.DeleteItems(new[] { playlistInternalId });
```

### 4.3 全库索引 vs 逐条搜索

| | 全库索引（默认） | 逐条 SearchTerm |
| --- | --- | --- |
| 查询次数 | 1 轮分页扫描（不论勾几个库） | 每个番号 1-4 次 |
| 受分词影响 | 否 | 是（259LUXU-1234 容易被拆散） |
| 常驻内存 | 约 25-30MB / 10 万项（只存番号键 → InternalId） | 无 |
| 扫描峰值 | 一页的量级（默认 2 万项/页） | 无 |
| 构建时间 | 3-6 秒 / 10 万项 | 无 |
| 失败降级 | 自动回退到搜索 | — |

索引不可用时（例如库查询抛异常）自动回退，不会中断同步。

### 4.4 两种更新策略

| 策略 | 行为 | 优点 | 风险 |
| --- | --- | --- | --- |
| Incremental（默认） | 找到同名列表 → 追加，不删 | 不会误删、不会出现「删了没建成」窗口 | 新条目在末尾，顺序不是源顺序 |
| Rebuild | 删除同名列表 → 按源顺序重建 | 顺序准确、幂等 | 删除与创建之间有 ~0.8 秒空窗；创建失败会丢列表 |

选择建议：清单内容经常整批换（比如每周榜单）用 Rebuild；只增不减的收藏用 Incremental。

### 4.5 Web 配置页的加载契约（踩过的坑）

Emby 4.10 的 `viewmanager` 有这么一段（压缩后）：

```js
var prototype = options.controllerFactory.prototype;
return prototype.onResume && prototype.onPause
    ? Promise.resolve()                                  // 认为是完整视图控制器，不包装
    : 用 BaseView 包一层（onBeginResume / onResume / onPause 由 BaseView 提供）
```

页面显示链路是：

```js
(viewController.onBeginResume(viewManagerInstance) || Promise.resolve())
    .then(() => newViewInfo.view.classList.remove('page-hidden'))
```

`onBeginResume` **只存在于 BaseView**。所以控制器原型上一旦同时出现 `onResume` 和 `onPause`，
Emby 就判定「这是完整控制器」，不再包 BaseView —— 结果是 `onBeginResume is not a function`，
`page-hidden` 永远摘不掉，页面 0×0。

因此控制器的正确形态是：

```js
define([], function () {
    return function init(view) {      // ← 普通函数，不带 onResume / onPause
        var ctl = new Controller(view);
        view.addEventListener('viewshow', function () { ctl.loadConfig(); });
    };
});
```

Emby 会把这个函数包成 BaseView 子类，生命周期由 BaseView 提供；数据加载挂 `viewshow`，
和 CustomCssJS、JavScraper 等插件的写法一致。

另外两个必须满足的点：

| 要求 | 原因 |
| --- | --- |
| 根节点声明 `data-controller="__plugin/<页面名>js"` | 没有它视图管理器根本不会构造控制器 |
| HTML 页在前、控制器 JS 页在后，且两者都注册进 `GetPages()` | 「插件」卡片按 PluginId 取第一个配置页；控制器 JS 必须能被 `configurationpage?name=...js` 取到 |
| 不能把逻辑写在 HTML 的内联 `<script>` 里 | 页面是 `innerHTML` 插入的，内联脚本不会执行 |

左侧导航入口（控制台侧栏）由这三个字段决定：

```csharp
EnableInMainMenu = true,
MenuSection = "server",      // 控制台左栏的「Emby Server」分组
MenuIcon = "playlist_play",
DisplayName = "JavDB 片单"
```

`MenuSection` 决定落在哪个分组（`server` / `devices` / `transcoding`）；
`ConfigurationPages?EnableInMainMenu=true` 是侧栏的数据源，
`?EnableInUserMenu=false` 是插件卡片的数据源 —— 两个过滤条件互不影响，
所以 `EnableInMainMenu = true` 不会把页面从插件列表里挤掉。

#### `data-controller` 只能写页名（v1.8.3 修）

web 客户端的解析链（`viewContainer.js`，Jellyfin 同源实现，Emby 一致）：

```js
controllerUrl = view.getAttribute('data-controller')   // "__plugin/JavdbPlaylistsjs182"
controllerUrl = controllerUrl.substring('__plugin/'.length)   // "JavdbPlaylistsjs182"
controllerUrl = Dashboard.getPluginUrl(controllerUrl)         // "configurationpage?name=JavdbPlaylistsjs182"
apiUrl = api.getUri(`/web/${controllerUrl}`)                  // "/web/configurationpage?name=JavdbPlaylistsjs182"
importModule(apiUrl)
```

`getPluginUrl` 本身就是 `configurationpage?name=${encodeURIComponent(name)}`，**不需要也不能自己拼**。
写成 `data-controller="__plugin/configurationpage?name=X&v=1"` 会被二次编码成
`name=configurationpage%3Fname%3DX%26v%3D1`，服务端没有这个页名 → `importModule` 失败 →
`controllerFactory` 抛错 → `viewbeforeshow` 不被派发 → 视图永远带 `page-hidden`。
用户看到的现象就是：**插件出现在插件列表里，点设置一片空白**。

```html
<!-- 对：只写页名 -->
data-controller="__plugin/JavdbPlaylistsjs182"
```

因为 URL 固定成 `?name=页名`，**没法用 `?v=` 破缓存**。需要让浏览器丢掉旧模块时，
改页名本身（`JavdbPlaylistsjs182` → `...183`），并同步改两处：
`Plugin.ConfigScriptPage` 与 `config.html` 的 `data-controller`。

另外，HTML 页要显式标 `IsMainConfigPage = true`：插件卡片的「设置」按钮在多个页里挑入口时，
挑到控制器的 `.js` 页同样是一片空白。

最后，控制器工厂里的异常必须自己兜住（`try/catch`），否则异常从 `viewbeforeshow`
之前逃出去，页面同样打不开，而且没有任何提示。`init()` 里已按这个原则处理：失败时
在页面顶部插入错误横幅并写 `console.error`。

---

## 5. 限流状态机

```
                 ┌──────────────┐
   请求 ────────▶│ 串行队列      │
                 │ (Semaphore=1)│
                 └──────┬───────┘
                        │ 取到名额
                        ▼
              ┌─────────────────────┐
              │ 距上次请求 >= 随机间隔? │
              │  auth: 12-20s        │
              │  anon: 1.5-3.5s      │
              └──────┬──────────────┘
                     │ 是
                     ▼
                 发送请求
                     │
        ┌────────────┼────────────────┐
        │            │                │
     200/success   429           BannedUser
        │            │                │
        ▼            ▼                ▼
     正常返回   冷却 10min        冷却 60min
                     │                │
                     └───────┬────────┘
                             ▼
                  所有后续请求直接抛
                  JavdbCooldownException
                  （不发包、不重试登录）
                             │
                             ▼
                  冷却截止时间写入 state.json
                  重启后 RestoreCooldown 继续生效
```

设计要点：

1. **匿名请求也排同一条队列**：分开两条通道会让登录态请求被匿名请求包夹，源站看到的是同一条时间线。
2. **登录态之后一律按登录态间隔**：刚登录完 2 秒就发匿名包，在源站看来仍是同一时间线上的突增，
   所以「上一个请求是登录态」时，下一个请求无论类别都等 12-20 秒。
3. **登录本身也受限流**：被封时反复登录是加重风控最快的方式。
4. **冷却不是限流而是止损**：冷却期内 token 也拿不到，继续发只会续期封禁。
5. **只延长不缩短**：多次 429 取最晚的截止时间；只有登录成功才 `ClearCooldown`。
6. **配置页的「测试登录」也守冷却**：冷却期直接拒发并提示恢复时间，
   测试撞了 429/封禁同样把冷却落盘 —— 否则连点两次测试就等于连发两轮登录。
   多用户模式下必须**同时写全局 `state.json`**：profile 模式的同步任务读的是全局那份，
   只写 `users/state-<uid>.json` 等于没写。凭证错误另落一个 60 秒短冷却
   （`_loginBlockedUntil` 只在客户端实例里，每次点测试都是新实例）。

---

## 6. 错误分类与处理矩阵

| 异常 | 触发 | 重试 | 上层动作 | 状态 |
| --- | --- | --- | --- | --- |
| `JavdbConfigurationException` | 配置缺失/非法 | 否 | 终止整轮 | `failed` |
| `JavdbCooldownException` | 本地冷却中 | 否 | 立即终止整轮 | `aborted` |
| `JavdbBannedException` | `BannedUser` / 风控文案 | 否 | 长冷却 + 终止整轮 | `failed` |
| `JavdbRateLimitException` | HTTP 429 | 否 | 冷却 + 终止整轮 | `failed` |
| `JavdbAuthenticationException` | 登录失败 / JWT 失效且重登无效 | 重登 1 次 | 登录失败 60 秒内不重试；本轮终止 | `failed` |
| `JavdbNetworkException` | 超时 / DNS / 连接重置 | 最多 3 次，退避 5s/10s | 仍失败则跳过该清单 | `failed` |
| `JavdbApiException` | 其它 `success=0` / 4xx / 5xx | 否 | 跳过该清单 | `failed` |
| Emby 查询异常 | 库未加载 / 查询失败 | 见 8.2（索引重扫一次） | 该番号记为未命中 / 回退逐条搜索 | 继续 |
| Emby 写入异常 | 创建/追加失败 | 否 | 该清单失败 | `failed` |

每个异常都会写日志，且**不包含密码**。

「是否终止整轮」由 `Javdb/JavdbExceptionPolicy.IsAccountLevel` 单点判定：上表前五行
（配置 / 冷却 / 封禁 / 429 / 登录失效）为账号级，其余只跳过当前清单。

> 5xx **不在内层重试**：每次重试都要重新排一个 12-20 秒的登录态名额，等于对被风控的账号
> 再多发几次请求，而源站 5xx 通常不是瞬时的。跳过该清单、下一轮再试更划算。

---

## 7. 幂等、指纹与状态

### 7.1 指纹

对一个清单的全部番号：

```
normalize → 去重 → 排序 → join("|") → SHA256
```

顺序无关、大小写无关。用途：

- 未变化 + Emby 列表存在 → 跳过整个清单（省 JavDB 请求）；
- 只有完整抓取（未截断、未失败）的清单才更新指纹。

### 7.2 状态文件

`{PluginConfigurationsPath}/JavdbPlaylists/state.json`（多用户模式下另有
`users/state-<uid>.json`，字段相同）：

```json
{
  "version": 1,
  "cooldownUntilUtc": "2026-12-07T04:00:00+00:00",
  "cooldownReason": "账号被源站封禁",
  "playlists": {
    "newb8X": {
      "listId": "newb8X",
      "listName": "2024 最佳",
      "embyPlaylistId": "a1b2c3",
      "fingerprint": "9f2c...",
      "codeCount": 42,
      "lastSyncUtc": "2026-12-07T03:00:00+00:00",
      "lastStatus": "success",
      "lastError": "",
      "consecutiveFailures": 0
    }
  },
  "lastRun": {
    "startedUtc": "...", "finishedUtc": "...", "status": "success",
    "listsTotal": 5, "listsSucceeded": 4, "listsFailed": 0, "listsSkipped": 1,
    "codesTotal": 180, "codesMatched": 172, "itemsAdded": 172
  }
}
```

写入：`state.json.tmp` → `File.Move(overwrite: true)`。
读取：损坏 / 空文件 → 空状态 + warning，不崩溃。

#### 两个写入者与「冷却只延长」（v1.8.5 修）

| 写入者 | 写什么 | 入口 |
| --- | --- | --- |
| 计划任务 | `Playlists` / `LastRun` / 冷却 | `SaveAsync`（整份，唯一所有者） |
| 配置页「测试登录」 | 只写冷却 | `UpdateCooldownAsync` / `ClearCooldownAsync` |

两条约束缺一不可：

1. **互斥必须跨实例**：同一个 `state.json` 会被计划任务和配置页 API 各 `new` 一个
   store 出来，锁放在实例字段上等于没有锁。实现在 `SyncStateStore` 里用
   `ConcurrentDictionary<string, SemaphoreSlim>` 按文件绝对路径共享。
2. **冷却只延长不缩短**：整份写回时先与磁盘合并，取更晚的那个截止时间。
   否则「同步任务载入 → 跑了 30 分钟 → 整份写回」会把这段时间里「测试登录」
   写进去的冷却抹掉（实测症状：测完显示已冷却，下一轮定时任务照发包）。

唯一允许缩短的路径是 `ClearCooldownAsync`，且只在本轮**真的登录成功**后调用
（`JavdbRateLimiter.LastLoginSuccessUtc`）—— 源站确认账号可用是唯一可靠的解除信号。
写入时还会顺手清掉已过期的冷却，避免状态页长期显示「预计 昨天 21:00 恢复」。

### 7.3 为什么不用 Emby 的 XML 配置存状态

Emby 的插件配置是「整份覆盖」语义：配置页保存时会用 XML 反序列化的新对象替换旧对象。
把运行时状态混进去，会和用户的配置保存互相覆盖。所以状态独立成 JSON。

---

## 8. 番号识别与匹配

### 8.1 为什么不再依赖 SearchTerm

Emby 的 `SearchTerm` 走全文检索分词：`259LUXU-1234` 会被拆成多段，搜完整番号可能 0 结果；
搜 `luxu` 又会带出 `300LUXU`、`LUXU` 等无关项。外部调用方只能这样搜，于是不得不加
「结果 ≤5 全要、≥20 放弃、中间按标题包含」的启发式 —— 本质是用结果条数猜准确性。

插件跑在服务器进程里，直接换了一条路：把整个视频库拉出来建键表。

### 8.2 全库索引

```
分页：ILibraryManager.GetItemsResult({ IncludeItemTypes: ["Movie","Video"], Recursive: true,
                                        TopParentIds: [选中的库的并集],   ← 未限定范围时不带
                                        Limit: 20000, StartIndex: n })
        │  第一页顺带取 TotalRecordCount（只取一次，避免每页 COUNT 拖慢）
        ├─ 每项取 Name / OriginalTitle / Path 文件名
        ├─ 正则扫描出所有番号片段（一个标题可含多个，如合集）
        ├─ 解析成 PrimaryKey / FullKey
        └─ exact[key] → InternalId（单值走 Dictionary<string,long>，多版本走 Dictionary<string,long[]>）
```

搜索范围（可选）：配置里勾选的媒体库 → `LibraryScope.Resolve` 用
`GetVirtualFolders()` + `GetItemById(Guid)` 解析成库文件夹的 InternalId。

关键：**把所有库 ID 的并集一次性传给 `TopParentIds`，只查一遍**。
v1.5.1 及更早是「每个库查一次」，7 个库就是 7 次全库扫描（真实日志：274552 项 × 7 = 95 秒）；
而且某些改版 Emby 根本不认 `TopParentIds`，7 次查询每次都返回整个库，等于白扫 6 遍。

首屏回填后会判断 `TopParentIds` 是否真的收紧了范围：

- 整屏都在所选库路径下 → 已收紧，不再做路径比较（省 27 万次比较）；
- 部分在路径下 → 没收紧，改成按库路径过滤（`LibraryScope.IndexOfFolder`，库路径预规范化）；
- 整屏都不在路径下 → 库的 `Locations` 与实际文件路径对不上（UNC / 换盘符），
  宁可不过滤（结果是超集，不会漏番号）并告警。

限定范围却一项都没扫到（库 ID 解析错）会退回「全库扫描 + 路径过滤」并告警，
绝不静默返回空索引 —— 那会让所有番号都匹配不到。

**页查询失败**（库忙 / 锁表 / 超时）不会让整轮静默失效（v1.8.5 修）：

```
第 N 页抛异常 → 计数 + break
   → Build 立刻按同样参数重扫一次（库忙是瞬时的）
   → 两次结果按「谁扫到的项多」采用；重扫更差时保留第一次的部分结果，不丢已有成果
   → 全量兜底扫描同样只在新结果更完整时采用
   → 最终仍有失败页：索引标记 Degraded，日志明确写「未扫到的番号会被判为 Emby 里没有」
   → 最终扫到 0 项：LibraryIndexProvider 视为「索引不可用」→ 回退逐条搜索
```

以前的实现是「Warn 一句、给出空索引、不报错」：一次库忙就会让所有番号 0 命中、
每个清单走 `skipped`、任务状态还是 `success`，日志末尾反而提示「可能是番号写法不对」。

配置了库但一个都解析不出来时**直接抛异常**，不静默退回全库 ——
否则用户以为在省成本，实际每轮都在扫全库。

收益：

- 每个目标番号 O(1) 查表，不受分词影响；
- 不产生 N 次库查询（10 万个番号也不会打爆 Emby）；
- 索引构建失败自动回退到 SearchTerm 搜索（可配置关闭索引）。

代价（v1.6.0 起）：

- **时间**：一次分页扫描，10 万项约 3-6 秒；只在「本轮真有清单要匹配」时才建（懒构建），
  所有清单都被指纹跳过时一次扫库都不做。
- **常驻内存**：约 25-30MB / 10 万项。索引只存 `番号键 → InternalId`，
  **不再持有 `BaseItem` 引用** —— 旧实现把 27 万个媒体对象挂在索引里，GC 一个都回收不掉，
  这就是「内存涨上去不自动释放」的根因。
- **扫描峰值**：一页的量级（`IndexPageSize`，默认 2 万项）。旧实现一次 `GetItemList`
  会把整库媒体对象全部实例化，27 万项峰值数百 MB。
- **收尾**：索引建完、整轮结束后各做一次「压缩 LOH」的 GC（`MemoryTrim.Collect`），
  把大对象页还给系统，日志里能看到「托管堆 x MB → y MB」。

限定搜索范围后时间与常驻内存都按库的实际规模下降。
分页依赖「同一查询多次执行结果稳定」；若某版本做不到（去重后数量明显少于总数），
自动退回一次性全量扫描并告警 —— 宁可多占内存也不能漏番号。

**对宿主的影响控制**（v1.6.1）：

- 扫描线程在 `Build` 期间降到 `ThreadPriority.BelowNormal`，`finally` 中恢复 ——
  Windows 调度优先播放/转码线程；这是线程池线程，必须恢复，否则会污染后续任务。
- 页间停顿 `IndexPageDelayMs`（默认 150ms）：14 页只多约 2 秒，换 Emby 其他查询的插空机会。
- 收尾 GC 分两档：`MemoryTrim.Collect(logger, reason, canPause)`。
  `canPause=false`（`ISessionManager.Sessions` 里有未暂停的 `NowPlayingItem`）= 只用
  `GC.Collect(2, Optimized, blocking:false)` 回收死对象，不做 LOH 压缩；
  `canPause=true`（没人播放）才用 `Forced + blocking + compacting` 把大对象页真正还给系统。
  这样「内存不释放」的修复不会以播放卡顿为代价。

注：`ISessionManager` 在 4.9 SDK 里只有 `Sessions` 属性，没有 `GetSessions()`；
`SessionInfo.NowPlayingItem` 是 `BaseItemDto`，`PlayState.IsPaused` 为 `bool`。

### 8.3 归一化

```
全角 → 半角
小写 → 大写
去掉所有非字母数字
```

`abc-123` / `ＡＢＣ－１２３` / `[Group] ABC 123` 都归一到可比较形式。

### 8.4 解析

优先按分隔符解析。这一步不能省：直接归一化再切会把 `T28-123` 切成 `T + 28123`、
`FC2-PPV-1234567` 切成 `PPV + 1234567`、`259LUXU-1234` 直接切不出前缀。

```
prefix: 最多 4 位前导数字 + 字母 + 字母数字，允许 1-3 段用 - 连接
number: 2-7 位数字
suffix: 1-3 位字母 + 可选 0-2 位数字（C / UC / CD1）
```

得到四个键：

| 键 | 例（259LUXU-1234C） | 用途 |
| --- | --- | --- |
| `FullKey` | `259LUXU1234C` | 分片精确匹配（首选） |
| `PrimaryKey` | `259LUXU1234` | 主匹配 |
| `AliasKey` | `LUXU1234C` | 去数字前缀 + 带分片 |
| `AliasPrimaryKey` | `LUXU1234` | 去数字前缀 |

### 8.5 去前缀的规则（关键）

`259LUXU-1234` 的素材在 Emby 里常被命名成 `LUXU-1234.mp4`（省略片商数字前缀）。
这条兜底**只做一侧剥离，不做两侧互相折算**：

```
源站 259LUXU-1234
   ├─ 查 259LUXU1234   ← 命中最准
   ├─ 查 LUXU1234      ← 库里写成短形式时命中
   └─ 不再把库里的 300LUXU1234 折算成 LUXU1234 去比
```

**为什么不两侧都剥**：`259LUXU-1234` 和 `300LUXU-1234` 是两部不同的作品，
两侧都剥会把它们折成同一个键 `LUXU1234`，一旦库里只有其中一部，
就会把另一部错配进来。索引里 `300LUXU1234` 和 `LUXU1234` 是两个不同的键，
天然不会混淆。

回退搜索模式（索引不可用）用的也是同一套规则：`Score()` 在精确比较失败后，
再用边界判断检查去前缀形式 ——
`300LUXU-1234` 里 `LUXU1234` 的前一位是数字 `0`，边界不成立，判不匹配。

**已知取舍**：库里写成 `LUXU-1234`、源站是 `259LUXU-1234`，但库里这部其实是
`300LUXU-1234` 的短写 —— 这种情况无法从文件名区分，会命中。这是「文件名本身缺信息」
导致的，不是匹配逻辑能解决的；如果在意，把文件名补全即可。

### 8.6 打分

索引模式（按顺序查，命中即停）：

| 条件 | 分数 |
| --- | --- |
| FullKey 命中 | 100 |
| PrimaryKey 命中 | 92 |
| AliasKey 命中（去前缀 + 分片） | 86 |
| AliasPrimaryKey 命中（去前缀） | 82 |

回退搜索模式（索引不可用）：

| 条件 | 分数 |
| --- | --- |
| 整体等于 FullKey | 100 |
| 整体包含 FullKey（边界合法） | 95 |
| 整体等于 PrimaryKey | 92 |
| 扫描候选等于 FullKey | 90 |
| 整体包含 PrimaryKey（边界合法） | 85 |
| 扫描候选等于 PrimaryKey | 84 |
| 包含去前缀完整番号（边界合法） | 78 |
| 包含去前缀主番号（边界合法） | 74 |
| 其它 | 0 |

边界规则：

- 前面不能紧邻字母/数字 → `XABC-123` 不命中 `ABC-123`
- 后面不能紧邻数字 → `ABC-1234` 不命中 `ABC-123`
- 后面允许字母 → `ABC-123-C` 命中 `ABC-123`（分片）

### 8.7 多版本选择

- `MatchMultipleVersions = true`：同一番号的所有命中项都加入（1080p / 4K / 分片）；
- `false`：只取分数最高的一项（同分按 SortName）。

### 8.8 回退搜索的搜索词顺序

索引不可用时才走这里，按以下顺序尝试，命中即停：

1. 原番号 `259LUXU-1234`
2. 空格版 `259LUXU 1234`
3. 无分隔 `259LUXU1234`
4. 去分片主番号

---

## 9. 边界条件清单

### 9.1 源站

| 场景 | 行为 |
| --- | --- |
| 账号密码错 | 登录失败，60 秒内不重试，本轮终止 |
| 账号被封 | 60 分钟冷却，跨重启保留 |
| 429 | 10 分钟冷却 |
| 登录态被顶掉 | 重登 1 次；再失败则终止 |
| 匿名端点被改为需登录 | 自动升级为带 token 重试一次 |
| 清单被删除 / 私有 | 抓取返回空 → 跳过，不清空 Emby |
| 清单翻页失败 | 本轮不更新指纹；合并模式下不重建 |
| 清单超过页数上限 | 标记不完整：不重建、不更新指纹 |
| 重复分页（源站忽略 page） | 按 ID 去重，整页重复即停止 |
| 番号缺失 | 跳过该项，计入未命中 |
| 域名变更 | 配置里改 `JavdbBaseUrl` |

### 9.2 Emby

| 场景 | 行为 |
| --- | --- |
| 库未加载 / 查询异常 | 该番号记为未命中，继续 |
| 全库索引构建失败 | 回退逐条搜索，不中断 |
| 去前缀后与其它数字前缀撞号（259LUXU / 300LUXU） | 只剥源站一侧，两侧不折算，不会互相错配 |
| 同一番号多版本 | 全部加入（可配置为只取最佳） |
| 文件名带组名/画质标签 | 候选扫描兜底 |
| 播放列表不存在 | 创建（失败重试 1 次） |
| 播放列表已存在（增量） | 追加，Emby 内部去重 |
| 播放列表已存在（重建） | 删除 → 0.8 秒 → 创建 |
| 源清单超过页数上限 | 不重建、不写指纹，只增量补写并告警 |
| 没有管理员用户 | 取第一个用户 |
| 播放列表名超长/非法字符 | 截断 180 字符 + 替换非法字符 |
| 同名列表来自不同账号 | 模板里的 `{id}` 保证唯一 |
| Emby 重启导致任务中断 | 状态已按清单落盘，下次继续 |

### 9.3 运行控制

| 场景 | 行为 |
| --- | --- |
| 定时与手动同时触发 | 第二次直接退出 |
| 取消（Emby 停止任务） | `OperationCanceledException` 向上抛，状态写 `cancelled` |
| 超过 `MaxRunMinutes` | 停止取新清单，已处理的保留 |
| 连续 N 个清单失败 | 终止本轮 |
| 状态文件损坏 | 空状态 + warning |
| 进程被杀（写状态中） | 只留 `.tmp`，原文件完好 |

---

## 10. 安全与隐私

- 密码只存在 Emby 的插件 XML 配置里，不写日志、不进 `state.json`。
- 日志里的账号做脱敏（只保留首尾字符）。
- 不实现「赞/收藏/关注」等写操作，只读清单。
- 不加载外部 JS/CSS，配置页全部内联。

---

## 11. 自动更新

### 11.1 为什么不用 Emby 官方插件商店

`IInstallationManager.GetLatestCompatibleVersion(name, guid, …)` 查的是官方 catalog，
本插件没有发布到那里，拿不到我们。所以走自己发 GitHub Release 的路子，
用 `api.github.com/repos/{owner}/{repo}/releases/latest` 做版本源。

### 11.2 「换文件」的可行边界（实测）

在 Windows + .NET 8 上验证过（`.tools/diag/swap`）：

| 操作 | 结果 |
| --- | --- |
| `File.Delete` 已加载的 dll | ❌ `UnauthorizedAccessException` |
| `File.Move`（改名）已加载的 dll | ✅ 成功 |
| 改名后在同一路径放新文件 | ✅ 成功 |
| 重启后删除 `.old` | ✅ 成功 |

结论：**只能改名，不能删**。于是流程是

```
下载 → updates/{ver}/Emby.JavDBPlaylists.dll（先 .part，校验后改名）
     → 复制成 插件目录/xxx.dll.new，核对大小
     → 原 xxx.dll 改名为 xxx.dll.old
     → xxx.dll.new 改名为 xxx.dll
     → NotifyPendingRestart()；空闲时 IApplicationHost.Restart()
```

任一步失败都能把 `.old` 改回原名，插件目录始终有一个可加载的 dll。
`.old` 在原进程退出前一直占用，所以清理放在下次任务开始时（`CleanupSiblings`）。

### 11.3 校验与信任边界

- 只信任配置里的 `owner/repo` 的 **latest 正式 Release**（`/latest` 天然排除 draft / prerelease）。
- 资产优先精确名 `Emby.JavDBPlaylists.dll`；名字对不上时退而求其次找 `.dll`（排除 `.pdb`/symbols）。
- `digest`（`sha256:…`）存在时强制校验 SHA256；不存在时校验 PE 头 `MZ` + 大小 > 20KB，
  防止「代理返回了一个 HTML 错误页却被当成 dll 换上去」。
- 不执行任何下载内容，只把它当文件替换。

### 11.4 插件 dll 定位（v1.8.1 修）

**坑**：Emby 的插件加载器把 dll 读成 `byte[]` 再 `Assembly.Load`，
所以 `Assembly.Location` 是**空字符串**。v1.7.0~v1.8.0 直接用了它，
结果换文件阶段永远报「拿不到当前插件 dll 的路径」（`status=downloaded`）。

**现在的定位顺序**（`Updater/PluginDllLocator.cs`，纯文件系统、可单测）：

```
① IApplicationPaths.PluginsPath              ← 主路径
② IApplicationPaths.ProgramDataPath + "/plugins"   ← 主路径为空时的兜底
③ Assembly.Location                          ← 仅当上面都找不到（开发机直接引用 dll）
```

每一层都是「在根目录 + 最多 3 层子目录里找 `<程序集名>.dll`」，并对每个候选：

1. `AssemblyName.GetAssemblyName` 读出程序集名，必须等于自身（`Emby.JavDBPlaylists`），否则跳过；
2. 元数据读不出来（文件被占用 / 权限）时，退化为「文件名 + 文件头 64KB 内出现程序集名」判断，
   避免因为读不了元数据就永远定位不到自己；
3. 多个候选按「目录名像本插件 → 层级最浅 → 写入时间最新」排序，选中一个。

选完的路径缓存在进程内（只缓存成功结果），状态接口反复调用不会反复扫目录。

失败时 `DllLocation.Diagnostics` 会逐行记录：`Assembly.Location` 的实际值、`PluginsPath`、
每个候选的版本/大小/写入时间、每个被跳过的文件及原因、根目录下的子目录清单。
日志打完整多行，配置页显示 400 字摘要（`PluginDllLocator.Summarize`）。

### 11.5 重启策略（为什么不是「下完就重启」）

`IApplicationHost.Restart()` 会杀掉所有会话。所以只在三个条件同时满足时才调用：

1. 配置 `AutoUpdateRestart = true`；
2. `IApplicationHost.CanSelfRestart`（服务方式/宿主支持）；
3. 当前没有任何「有 NowPlayingItem 且未暂停」的会话，且同步任务没在跑。

否则只换文件 + `NotifyPendingRestart()`（Emby UI 会出现「需要重启」提示），
等用户自己重启时生效。配置页的「立即检查」永远不重启（用户正在页面上）。

### 11.6 DI 注意

`AutoUpdateTask` 注入 `IServerApplicationHost` 再 `as IApplicationHost` 取重启能力 ——
直接注入 `IApplicationHost` 一旦解析失败，任务会从「计划任务」里消失，代价太大。
配置页的 HTTP 接口由 Emby 无参构造，拿不到 DI 实例，所以任务构造时把宿主转存到
`PluginUpdateService.Register(...)`，供「立即检查」使用。

---

## 12. 已知限制

1. **只支持视频类播放列表**（`MediaType = "Video"`），不做音乐/照片。
2. **不做增量移除**：增量模式只加不减；需要「源删了 Emby 也删」请用重建模式。
   Emby 的播放列表子项是 `LinkedChild` 抽象，公开 API 没有稳定的「媒体项 ID 列表」读法
   （`GetPlaylistItems` 需要传入全量 items 集合），所以不做精确差集。
3. **一个 JavDB 账号一次只跑一轮**：多用户模式下若多个用户共用同一账号，
   任务会串行跑完一个用户再跑下一个（中间还有 12-20 秒间隔），不会并发。
   每个用户也可以配自己的账号（v1.8.0 起）。
4. **索引每轮重建**（懒构建：清单全被指纹跳过时不建）：没有订阅 `ItemAdded` 做增量维护；
   27 万项一次分页扫描约 20 秒，对 6 小时一次的任务可接受。
5. **没有图片/缩略图**：插件不提供缩略图，Emby 显示默认图标。
6. **JavDB 域名/签名变更需要改代码**：签名密钥是编译期常量；域名可在配置里改。

---

## 13. 后续可做

- 索引增量维护（订阅 `ILibraryManager` 的 ItemAdded / ItemRemoved）
- 片单内容缓存（按清单 ID + 指纹，减少重复抓取）
- 支持 Emby 的「合集（BoxSet）」而不只是播放列表
- 配置页展示「未命中番号」列表，支持一键导出
- 可选的 webhook 通知（同步完成/失败）
- 自动更新走 Emby 官方 catalog（需要发布到官方仓库）

---

## 14. 多用户与可见范围（v1.8.0）

### 14.1 数据模型

```
<插件数据>/users/
├── profile-<userId>.json      UserPlaylistProfile
└── state-<userId>.json        该用户的 SyncState（Playlists / LastRun）
<插件数据>/state.json          全局冷却 + 单用户模式的 SyncState
```

`UserPlaylistProfile` 只放「每个用户可能不同」的字段：

| 字段 | 是否可由普通用户改 | 说明 |
| --- | --- | --- |
| `Enabled` | 是 | 是否参与定时同步 |
| `JavdbUsername` / `JavdbPassword` | 是 | 留空 = 继承全局账号 |
| `PlaylistNameTemplate` | 是 | 留空 = 继承全局模板 |
| `Visibility` | 否（仅管理员） | Private / Shared / Public |
| `SharedUserIds` | 否（仅管理员） | Shared 模式下的只读用户集合 |
| `SearchLibraryIds` | 否（仅管理员） | 留空 = 继承全局搜索范围 |

其余参数（限流、索引分页、更新策略、单次运行上限……）沿用全局配置，
`PluginConfiguration.ForUser(profile)` 用 `MemberwiseClone` 生成「有效配置」，不改全局对象。

### 14.2 权限判定

`ProfileAccess` 是纯函数，API 层只调它，不自己写 if：

```
CanWrite(actorIsAdmin, actorIsSelf, selfServiceAllowed)
    = actorIsAdmin || (actorIsSelf && selfServiceAllowed)

CanChangeVisibility(actorIsAdmin) = actorIsAdmin
```

`Merge(existing, incoming, ...)` 按权限丢弃越权字段：
普通用户提交的 `Visibility` / `SharedUserIds` / `SearchLibraryIds` 一律不生效，
即使伪造 `UserId` 也会被 `actorIsSelf` 拦住。

### 14.3 计划任务的两种模式

```
config.EnableMultiUserPlaylists && 存在启用中的 profile
    → RunAllAsync: for each profile → RunAsync(effectiveConfig, profile)
否则
    → RunAsync(config)                     // 旧行为，完全不变
```

`RunAllAsync` 的约束：

1. **串行 + 用户间隔**：共用 JavDB 账号时，连续登录是最明显的机器特征。
   间隔取 `Random(AuthMin, AuthMax+1)` 秒，与单轮限流同一套参数。
2. **账号级冷却**：每个用户的 `RunAsync` 读写同一份全局 `state.json` 冷却字段；
   任一用户撞 429 / 封禁 → 该用户 report.Aborted → 循环 break，后续用户不再发请求。
3. **配置隔离**：一个用户配置不完整（例如只填了用户名）只跳过该用户，不影响其他用户；
   失败信息写进 `UserSyncOutcome.Error`，任务日志逐个列出。
4. **进度切段**：`[i/n, (i+1)/n]` 映射到每个用户内部 0-100 的进度。

### 14.4 播放列表归属与命名

- 创建时 `PlaylistCreationRequest.User = profile 对应的 Emby User`，归属正确。
- 名称由 `PlaylistNaming.Build` 生成：
  - 支持 `{name}` / `{id}` / `{count}` / `{user}`；
  - profile 模式下，模板没有 `{user}` 时自动追加 ` · 用户名`；
  - 仍走 `Sanitize`（非法文件名替换、180 字符截断）。
- 查找顺序：`state.EmbyPlaylistId` → 同名列表；找到后 `EnsureName` 负责改名。
  这样 Emby 用户名改了、或模板改了，也不会留下孤儿列表。

### 14.5 可见范围如何落地

`PlaylistVisibilityService.Apply(internalId, owner, visibility, sharedUserIds)`：

```
desired = { owner: ManageDelete }
        + Public  : 所有启用用户 Read
        + Shared  : 指定用户 Read
        + Private: 无

1. ILibraryManager.MakePublic / MakePrivate(item, owner)     // Emby 自己的切换
2. IItemRepository.DeleteUserItemShares(itemId, Write)       // 清掉旧的 Read/Write
3. ILibraryManager.SaveUserItemShares(desired)               // 重写
4. item.IsPublic = (visibility == Public); UpdateToRepository(MetadataEdit)
5. 读回 share 行，若还有未预期用户 → 告警
```

- `ManageDelete` 保证归属用户永远能删除自己的列表（重建模式依赖这一点）。
- `DeleteUserItemShares` 只在能解析到 `IItemRepository` 时可用；
  解析不到时退化为写 `ShareLevel.None`（Emby 读到 None 视为无权限）。
- 整个 Apply 是幂等的：每轮同步结束都会重写一遍，手工改成「公开」会在下一轮被纠正。

### 14.6 API 与身份

| 路由 | 方法 | 权限 |
| --- | --- | --- |
| `/JavdbPlaylists/Me` | GET | 任何登录用户；只返回自己的配置（管理员额外返回用户列表） |
| `/JavdbPlaylists/Profiles` | GET | 管理员 |
| `/JavdbPlaylists/Users` | GET | 管理员 |
| `/JavdbPlaylists/Profile` | POST | 自己（受自助开关限制）/ 管理员 |
| `/JavdbPlaylists/Profile` | DELETE | 管理员 |
| `/JavdbPlaylists/Status` | GET | 自己；管理员可带 `?UserId=`，不带则聚合所有用户（v1.8.5） |
| `/JavdbPlaylists/TestConnection` | POST | 自己；管理员可带 `UserId` |
| `/JavdbPlaylists/UpdateStatus` / `CheckUpdate` | GET/POST | 管理员 |

身份解析顺序：

1. `[AutoInjectProperty] IAuthorizationContext.GetAuthorizationInfo(Request).User`
2. `[AutoInjectProperty] ISessionContext.GetUser(Request)`
3. `PluginServiceLocator.Resolve<T>()`（任务启动时把 `IApplicationHost` 挂进来）
4. 都拿不到 → 返回错误，不做任何读写

刻意不使用「客户端传 UserId 就信」的模型：`UserId` 只作为「目标」，权限永远由服务端根据当前登录用户判定。

### 14.7 失败模式

| 场景 | 行为 |
| --- | --- |
| 目标用户不是 Emby 用户 / 已被删除 | POST 拒绝；孤儿配置仍列出，可 DELETE 清理 |
| 普通用户伪造 `UserId` 改别人 | `ProfileAccess.Merge` 抛 `UnauthorizedAccessException` → 返回错误 |
| 归属用户未开「允许共享个人内容」 | MakePublic/MakePrivate 失败只告警；仍写 share 行，日志可见 |
| 共享关系删不干净 | 读回检测，日志列出未预期用户 ID |
| 一个用户配置错误 | 只跳过该用户，其他用户继续 |
| JavDB 账号被封 | 全局冷却，本轮剩余用户全部跳过 |
| 管理员关闭多用户但还留着 profile 文件 | 回退单用户模式，profile 文件保留不删（下次打开可继续用） |
