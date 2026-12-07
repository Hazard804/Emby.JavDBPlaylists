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
│JavdbApiClient│ │VideoCodeMatcher│ │EmbyMediaMatcher     │
│ + RateLimiter│ │              │ │EmbyPlaylistWriter    │
└──────────────┘ └──────────────┘ └──────────────────────┘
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

// 创建
IPlaylistManager.CreatePlaylist(new PlaylistCreationRequest {
    Name = name,
    ItemIdList = long[],      // BaseItem.InternalId
    User = owner,
    MediaType = "Video",
    IsPublic = false
});

// 追加（内部按 item id 去重）
IPlaylistManager.AddToPlaylist(long playlistId, long[] itemIds, User user);

// 删除（重建模式）
ILibraryManager.DeleteItems(new[] { playlistInternalId });
```

### 4.3 两种更新策略

| 策略 | 行为 | 优点 | 风险 |
| --- | --- | --- | --- |
| Incremental（默认） | 找到同名列表 → 追加，不删 | 不会误删、不会出现「删了没建成」窗口 | 新条目在末尾，顺序不是源顺序 |
| Rebuild | 删除同名列表 → 按源顺序重建 | 顺序准确、幂等 | 删除与创建之间有 ~0.8 秒空窗；创建失败会丢列表 |

选择建议：清单内容经常整批换（比如每周榜单）用 Rebuild；只增不减的收藏用 Incremental。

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
2. **登录本身也受限流**：被封时反复登录是加重风控最快的方式。
3. **冷却不是限流而是止损**：冷却期内 token 也拿不到，继续发只会续期封禁。
4. **只延长不缩短**：多次 429 取最晚的截止时间；只有登录成功才 `ClearCooldown`。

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
| `JavdbApiException` | 其它 `success=0` / 4xx / 5xx | 5xx 已在内层重试 | 跳过该清单 | `failed` |
| Emby 查询异常 | 库未加载 / 查询失败 | 否 | 该番号记为未命中 | 继续 |
| Emby 写入异常 | 创建/追加失败 | 否 | 该清单失败 | `failed` |

每个异常都会写日志，且**不包含密码**。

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

`{PluginConfigurationsPath}/JavdbPlaylists/state.json`：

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

### 7.3 为什么不用 Emby 的 XML 配置存状态

Emby 的插件配置是「整份覆盖」语义：配置页保存时会用 XML 反序列化的新对象替换旧对象。
把运行时状态混进去，会和用户的配置保存互相覆盖。所以状态独立成 JSON。

---

## 8. 番号匹配算法

### 8.1 归一化

```
全角 → 半角
小写 → 大写
去掉所有非字母数字
```

`abc-123` / `ＡＢＣ－１２３` / `[Group] ABC 123` 都归一到可比较形式。

### 8.2 解析

优先按分隔符解析（`T28-123` 不能被切成 `T + 28123`，`FC2-PPV-1234567` 不能切成 `PPV + 1234567`）：

```
prefix: 可选数字开头 + 字母 + 字母数字，允许 1-3 段用 - 连接
number: 2-7 位数字
suffix: 1-3 位字母 + 可选 0-2 位数字（C / UC / CD1）
```

得到：

- `PrimaryKey = prefix + number`（ABC123）
- `FullKey = prefix + number + suffix`（ABC123C）

### 8.3 打分

| 条件 | 分数 |
| --- | --- |
| 整体等于 FullKey | 100 |
| 整体包含 FullKey（边界合法） | 95 |
| 整体等于 PrimaryKey | 92 |
| 整体包含 PrimaryKey（边界合法） | 85 |
| 扫描候选等于 FullKey | 90 |
| 扫描候选等于 PrimaryKey | 84 |
| 其它 | 0 |

边界规则：

- 前面不能紧邻字母/数字 → `XABC-123` 不命中 `ABC-123`
- 后面不能紧邻数字 → `ABC-1234` 不命中 `ABC-123`
- 后面允许字母 → `ABC-123-C` 命中 `ABC-123`（分片）

### 8.4 搜索词回退

Emby 的 SearchTerm 对分隔符敏感，按以下顺序尝试，命中即停：

1. 原番号 `ABC-123`
2. 空格版 `ABC 123`
3. 无分隔 `ABC123`
4. 去分片 `ABC-123`（当目标是 `ABC-123-C` 时）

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
| 清单超过页数上限 | 标记 `Truncated`，不用于「移除缺失」 |
| 重复分页（源站忽略 page） | 按 ID 去重，整页重复即停止 |
| 番号缺失 | 跳过该项，计入未命中 |
| 域名变更 | 配置里改 `JavdbBaseUrl` |

### 9.2 Emby

| 场景 | 行为 |
| --- | --- |
| 库未加载 / 查询异常 | 该番号记为未命中，继续 |
| 同一番号多版本 | 全部加入（可配置为只取最佳） |
| 文件名带组名/画质标签 | 候选扫描兜底 |
| 播放列表不存在 | 创建 |
| 播放列表已存在（增量） | 追加，Emby 内部去重 |
| 播放列表已存在（重建） | 删除 → 0.8 秒 → 创建 |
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

## 11. 已知限制

1. **只支持视频类播放列表**（`MediaType = "Video"`），不做音乐/照片。
2. **不做增量移除**：增量模式只加不减；需要「源删了 Emby 也删」请用重建模式。
3. **不支持多账号**：一个插件实例只服务一个 JavDB 账号（换号会读到别人的收藏）。
4. **没有图片/缩略图**：插件不提供缩略图，Emby 显示默认图标。
5. **JavDB 域名/签名变更需要改代码**：签名密钥是编译期常量；域名可在配置里改。

---

## 12. 后续可做

- 片单内容缓存（按清单 ID + 指纹，减少重复抓取）
- 支持 Emby 的「合集（BoxSet）」而不只是播放列表
- 配置页展示「未命中番号」列表，支持一键导出
- 可选的 webhook 通知（同步完成/失败）
