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
| 搜索范围 | 可只在一个/几个媒体库里建索引与搜索，不用每轮扫全库 |
| 去前缀匹配 | `259LUXU-1234` 能命中文件名写成 `LUXU-1234` 的媒体；只剥源站一侧，`300LUXU-1234` 不会被误认 |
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

1. 从 [Releases](https://github.com/Hazard804/Emby.JavDBPlaylists/releases/latest) 下载
   `JavDBPlaylists.zip`（或单个 `Emby.JavDBPlaylists.dll`）并解压。
2. 复制到 Emby 插件目录，**文件夹名保持 `JavDBPlaylists`**：
   - Windows：`%AppData%\Emby-Server\programdata\plugins\JavDBPlaylists\`
   - Linux：`/var/lib/emby/plugins/JavDBPlaylists/`
   - Docker：`/config/plugins/JavDBPlaylists/`
3. 重启 Emby。
4. 两个入口：
   - 控制台 → 插件 → **JavDB Playlists**（插件卡片）
   - 控制台 → 左侧「Emby Server」区域 → **JavDB 片单**（`EnableInMainMenu` + `MenuSection=server`）

### 2.2 一条命令更新（Windows / PowerShell 7）

已经装过旧版，想直接拉最新 Release 覆盖当前目录里的 DLL：

```powershell
$p = Join-Path $PWD.Path 'Emby.JavDBPlaylists.dll'; Invoke-WebRequest 'https://github.com/Hazard804/Emby.JavDBPlaylists/releases/latest/download/Emby.JavDBPlaylists.dll' -OutFile $p; Get-Item $p | Select-Object Length, LastWriteTime, @{n='Version';e={$_.VersionInfo.FileVersion}}
```

也可以指定目录（默认就是当前目录）：

```powershell
$d = "$env:APPDATA\Emby-Server\programdata\plugins\JavDBPlaylists"
$p = Join-Path $d 'Emby.JavDBPlaylists.dll'
New-Item -ItemType Directory -Force -Path $d | Out-Null
Invoke-WebRequest 'https://github.com/Hazard804/Emby.JavDBPlaylists/releases/latest/download/Emby.JavDBPlaylists.dll' -OutFile $p
```

写完必须重启 Emby：运行中的进程会占用 DLL，覆盖前请先停服务，否则会报「文件正被另一进程使用」。

**缓存**：v1.5.0 起控制器地址带版本号（`configurationpage?name=JavdbPlaylistsjs&v=x.y.z`），
后续升级普通刷新即可生效；从 1.4.0 及更早版本升上来，需要一次 `Ctrl+Shift+R`——
旧页面里存的还是不带版本号的地址。**已经打开着的 Emby 标签页一定要刷新或关掉重开**：
Emby 的 AMD 加载器会在标签页存活期间缓存已加载的模块，不刷新就等于还在跑旧代码。

### 2.3 从源码构建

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

### 2.4 自动更新（v1.7.0 起）

插件会自己查 GitHub Release，有新版本就下载并替换 dll，不用再手动跑 curl。

流程：

```
每 6 小时（计划任务「JavDB 片单插件更新」）
      │
      ├─ GET api.github.com/repos/Hazard804/Emby.JavDBPlaylists/releases/latest
      ├─ tag 比当前版本新？
      │    否 → 记一条「已是最新」就结束
      │    是 → 下载资产里的 Emby.JavDBPlaylists.dll
      │         （有 digest 就校验 SHA256，再看 PE 头和大小）
      ├─ 换文件：新文件先落 .new → 原名改 .old → .new 换正位
      └─ 空闲（没人播放、同步任务没在跑）且允许 → IApplicationHost.Restart()
            否则只留下「需重启」标记，等你自己重启
```

几个必须知道的事实：

| 问题 | 事实 |
| --- | --- |
| 换完立刻生效吗 | **不会**。运行中的进程用的是已加载的旧映像，必须重启 Emby 才加载新 dll |
| 为什么能换正在用的 dll | Windows 上**已加载的 dll 不能删，但可以改名**（实测）。所以是「改名 + 换位」，`.old` 要等重启后才能删 |
| 会打断播放吗 | 自动重启只在「没有未暂停的播放会话」且「同步任务没在跑」时执行；否则只换文件，不重启 |
| 换文件失败怎么办 | 顺序是「先复制成 .new 并核对大小 → 再改名 → 再换位」，任何一步失败都会把原文件放回原位，插件目录始终有一个可加载的 dll |
| 网络不通怎么办 | 记一条失败日志（不刷屏，因为默认 6 小时才检查一次），插件功能完全不受影响。GitHub 访问不了时可以把「GitHub API 地址」改成镜像 |
| 会不会被投毒 | 只认配置里的 `owner/repo` 的 Release；资产优先精确名 `Emby.JavDBPlaylists.dll`；有 `digest` 时强制校验 SHA256，没有时校验 PE 头 `MZ` 与文件大小 |

不想让它动文件，就在插件设置里取消「启用自动更新」——「计划任务」里那个任务仍会跑，但什么都不做。
想手动触发一次：插件设置 → 自动更新 → **立即检查**（只下载 + 换文件，**不会**重启，避免把你的浏览器会话踢掉）。

### 2.5 兼容性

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
| 搜索范围 | 全库 | 勾选参与搜索的媒体库；勾得越少，索引越快、内存越省 |
| 索引分页大小 | 20000 | 每页从 Emby 拉多少项建索引；`0` = 不分页（峰值内存最高） |
| 页间停顿 | 150ms | 每页扫完停一下，把 CPU/数据库让给播放与转码；0 = 不停顿 |
| Emby 搜索并发 | 4 | 仅索引构建失败、回退搜索时生效 |
| 多版本全部加入 | 开 | 关闭则同一番号只取最高分的一个 |
| 指纹未变跳过 | 开 | 省 JavDB 请求 |

> **搜索范围怎么选**：只勾放番号片的库（通常就是一个「电影」库）。索引构建只扫这些库，
> 番号匹配也不会命中别的库里的同名文件。全部不勾 = 全库。
> 如果勾选的库后来被删掉，任务会直接报错提示重选，不会静默退回全库 —— 否则「省成本」就失效了。
> 改动在下次运行生效（计划任务不需要重启 Emby）。
>
> 配置里存的是媒体库标识，**三种写法都认**（逗号/分号/空格分隔，混写也行）：
> ① `ItemId`（标准 Emby 是 GUID，带「神医助手」等改版是 `87998` 这样的数字串）；
> ② Emby 内部 ID（数字）；③ 库名（如 `电影`）。
> 拿不到库的内部 ID 时会自动降级为「全库查询 + 路径前缀过滤」，结果一样准，只是索引阶段省不掉遍历。
> 想手工改 `state.json` 里的 `SearchLibraryIds`，填库名最省事。

> **v1.6.0 起索引的扫描方式变了**：不管勾几个库，都是**一轮分页扫描**
> （库 ID 并集一次传给 `TopParentIds`），而不是「每个库查一次」。
> 旧版本 7 个库会扫 7 遍全库（真实日志：274552 项 × 7 ≈ 95 秒），
> 而且部分改版 Emby 不认 `TopParentIds`，7 次查询每次返回的都是整个库。
> 现在首屏回填后会自检「范围是否真的收紧了」：没收紧就按库路径过滤，收紧了就不再比较路径。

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

另有 **JavDB 片单插件更新**（v1.7.0 起，同样默认每 6 小时）：
检查 GitHub Release 并更新插件本身，详见 [2.4](#24-自动更新v170-起)。
两个任务互不阻塞，但自动重启会避开「同步任务正在跑」的时刻。

### 3.7 内存与耗时

索引只存 **`番号键 → InternalId`**，不持有 `BaseItem` 引用：

| 项目 | 27 万项的库 |
| --- | --- |
| 常驻索引 | 约 60-80MB（键表；10 万项约 25-30MB） |
| 扫描峰值 | 一页的量级（默认 2 万项/页），不再一次性实例化整库媒体对象 |
| 扫描耗时 | 约 15-25 秒（旧版 7 库重复扫描是 95 秒） |

日志里能看到这几条，用来判断是否正常：

```
开始构建 Emby 库索引（范围：AV.PART1，分页 20000 项/页，页间停 150ms，托管堆 210 MB）。
索引扫描进度：120000 项 / 6 页，托管堆 260 MB。
搜索范围命中：AV.PART1 274552 项（共 274552 项）。
Emby 库索引完成：扫描 274552 项（14 页），识别出番号 241871 项，键 258954 个，耗时 21500 ms。
内存回收（库索引构建完成）：托管堆 268 MB → 96 MB，进程占用 1180 MB → 640 MB。
```

- 「内存涨上去不降」是 .NET Server GC 的正常表现（空闲时不把页还给系统），
  但会在**索引建完**和**整轮结束**各回收一次，日志里直接给出回收前后数值。
- 索引是**懒构建**：本轮所有清单都被「指纹未变」跳过时，一次库扫描都不会发生。
- 若某版本 Emby 的分页顺序不稳定（去重后数量明显少于总数），会自动退回一次性全量扫描并告警 ——
  宁可多占内存也不漏番号。

#### 对服务器的影响（会卡顿吗）

索引阶段是**只读查询**（`ILibraryManager` 内部走 SQLite 读），不写数据库、不改条目、不触发刮削。
播放列表写入是既有行为（Emby 自己写 M3U），只在清单真的有变化时发生。

| 资源 | 实际占用 | 说明 |
| --- | --- | --- |
| CPU | 单核 60-100%，约 20-30 秒 | 扫描线程被降到 `BelowNormal`，播放/转码线程优先 |
| 数据库 | 14 次分页读（每次约 1 秒） | 页间默认停 150ms，给其他查询让路 |
| 内存 | 峰值 +100-150MB，索引常驻 60-80MB | 一页一页读，不再一次性实例化整库 |
| 停顿 | **有人播放时不产生停顿** | 阻塞式 GC（LOH 压缩）只在没人播放时做 |

三条避让机制：

1. **线程优先级**：扫描期间当前线程降到 `BelowNormal`，退出即恢复 —— Windows 调度会先照顾播放/转码。
2. **页间停顿**（`IndexPageDelayMs`，默认 150ms）：27 万项 14 页，只多花约 2 秒，换来播放不被打断。
3. **GC 看人下菜**：检测到有会话正在播放且未暂停时，只做后台（非阻塞）GC，不做 LOH 压缩 ——
   内存照样回收死对象，只是碎片整理推迟到下一次空闲。日志会写「非阻塞：有会话正在播放」。

唯一无法完全消除的是**磁盘/数据库的瞬时压力**：扫描要读 27 万行元数据。
如果服务器同时在跑「扫描媒体库」或大量刮削，两者叠加会让那几分钟变慢 ——
建议把本任务的定时避开媒体库扫描时段（默认每 6 小时一次，通常错开即可）。

### 3.8 自动更新设置

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 启用自动更新 | 开 | 关掉后计划任务不再查 GitHub（「立即检查」仍可用） |
| 空闲时自动重启 | 开 | 换好文件后，在没人播放、同步任务不在跑时重启 Emby 生效 |
| 检查间隔 | 6 小时 | 1-168。注意这是「最短间隔」，任务本身的触发周期在「计划任务」里改 |
| 更新仓库 | `Hazard804/Emby.JavDBPlaylists` | 分叉自己维护时改成自己的 `owner/repo` |
| GitHub API 地址 | `https://api.github.com` | 网络受限时换成可用镜像 |

> 未登录的 GitHub API 限流是 60 次/小时/IP。默认 6 小时一次，正常使用碰不到；
> 如果服务器出口 IP 是共享 NAT，可能偶尔收到 403，日志会写「GitHub API 限流」，等一会儿就好。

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
   分页达到 `MaxPagesPerList` 上限时，本轮降级为增量写入**且不更新指纹**：
   否则会把没抓到的后半段从播放列表里删掉，或者下次误判「未变化」而跳过。
   合并模式下只要有清单失败或没抓全，同样降级为增量。

3. **封禁/限流立即终止本轮**
   识别到 `BannedUser`、429、本地冷却时直接 break，不再尝试下一个清单 —— 继续请求只会延长封禁。

4. **冷却跨重启保留**
   `state.json` 记录冷却截止时间，Emby 重启后仍然不请求。

5. **单清单失败隔离**
   单个清单的异常（源站 5xx、解析失败、Emby 写入失败）只影响自己；连续 3 个失败才终止整轮。

6. **番号边界判定**
   `ABC-123` 不会匹配 `ABC-1234`（尾部数字边界），也不会匹配 `XABC-123`（前缀扩展边界）；`ABC-123-C` 能与 `ABC-123` 的正片区分。

7. **去前缀只剥一侧**
   `259LUXU-1234` 能命中 `LUXU-1234`；但不会把库里的 `300LUXU-1234` 折算成 `LUXU-1234` 去比 ——
   两个数字前缀是两部不同作品，两侧都剥才会互相错配。

8. **播放列表名带 ID**
   默认 `{name} [JavDB:{id}]`，不同账号下的同名清单不会互相覆盖。

9. **状态原子写**
   `state.json` 先写 `.tmp` 再 `File.Move(overwrite)`，进程被杀不会留下半个 JSON；损坏时回退为空状态而不是崩溃。

---

## 6. 排错

日志位置：Emby 控制台 → 日志，搜索 `JavDB`。

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| 点开插件没有任何反应，控制台报 `viewController.onBeginResume is not a function` | ① 跑的是 1.3.0 及更早的控制器（自己实现了 `onResume`/`onPause`，Emby 因此不再用 BaseView 包装，而 `onBeginResume` 只有 BaseView 才有）；② 标签页没刷新，Emby 的 AMD 加载器仍在用已缓存的旧模块 | 升到 v1.5.0+，**关掉所有 Emby 标签页重开**（或 `Ctrl+Shift+R`）。判断依据：DevTools → Network → 打开 `configurationpage?name=JavdbPlaylistsjs`，响应里应出现 `return function init(view)` |
| 页面能打开但控件不显示 | 浏览器缓存了旧的 `configurationpage` 响应 | `Ctrl+Shift+R`；页面 URL 带的是 Emby 版本号，换插件版本不会自动失效 |
| 左侧（控制台侧栏）没有入口 | 页面没声明 `EnableInMainMenu` / `MenuSection` | v1.4.0+ 已声明：控制台 → 左侧「Emby Server」区域 → **JavDB 片单** |
| `JavDB 账号被源站封禁` | 请求太快或历史行为被判定异常 | 等冷却结束（默认 60 分钟），确认间隔没被调小 |
| `JavDB 接口限流（HTTP 429）` | IP 或账号被限流 | 等 10 分钟；必要时把间隔调大 |
| `登录态无效` 反复出现 | 密码改了 / 账号在别处登录被顶 | 重新填密码，点「测试登录」 |
| 播放列表是空的 | 番号没匹配到 Emby 媒体 | 打开「详细匹配日志」，看是 Name/Path 哪个字段没命中；确认 Emby 里文件名含番号 |
| 清单一直「跳过」 | 指纹未变且列表存在 | 正常行为；想强制刷新就关掉「指纹未变跳过」或删掉对应播放列表 |
| 播放列表名重复 | 模板去掉了 `{id}`，且不同账号有同名清单 | 保留 `{id}` |
| 插件加载失败 | SDK 版本高于服务器 | 用与服务器匹配的 `EmbySdkVersion` 重新编译 |
| 同步时内存涨到 1-2GB，任务结束后也不回落 | ① v1.5.1 及更早：索引持有 27 万个 `BaseItem` 引用、7 个库各扫一遍全库；② .NET Server GC 空闲时不把页还给系统 | 升到 v1.6.0+。日志里会出现「内存回收（库索引构建完成）：托管堆 x MB → y MB」。仍然偏高就把「索引分页大小」调小（如 5000） |
| 日志出现「TopParentIds 未收紧范围，改为按库路径过滤」 | 该 Emby 改版不认 `TopParentIds`，一次查询返回整个库 | 正常降级：只扫一遍全库 + 路径过滤，结果仍限定在你勾的库里，只是省不掉遍历 |
| 日志出现「扫描结果与所选库的路径完全对不上」 | 库的 `Locations` 与实际文件路径不同（UNC `\\nas\share` vs 映射盘 `Z:\`） | 无需处理：本轮按 `TopParentIds` 结果建索引，不会漏番号；想严格限定就把库路径改成真实路径 |
| 日志出现「疑似该 Emby 版本分页顺序不稳定」 | 该版本分页查询的结果顺序不可靠 | 自动退回一次性全量扫描（正确但峰值内存高）；可在设置里把「索引分页大小」设为 0 免得每轮都试一次 |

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
├── Updater/
│   ├── UpdateVersion.cs          版本解析 / 资产挑选 / 摘要校验（纯函数）
│   ├── GitHubRelease.cs          Release JSON 模型与解析
│   ├── UpdateState.cs            update.json 读写
│   └── PluginUpdateService.cs    检查 → 下载 → 换文件 → 空闲重启
├── Tasks/SyncJavdbPlaylistsTask.cs
├── Api/JavdbPlaylistsService.cs  状态 / 测试登录接口
└── Logging/                      PluginLog + SilentLogger
```

测试：

```bash
cd tests/Emby.JavDBPlaylists.Tests
dotnet run -c Release
```

当前 76 项断言覆盖：番号归一化、解析（含 `259LUXU` / `1PONDO` 数字前缀）、去前缀匹配与反向保护（`300LUXU` 不误认）、索引查表顺序、边界匹配、库索引键提取、配置校验、指纹稳定性、状态读写、签名格式。

---

## 8. 设计取舍

几个刻意的选择，以及不这么做的理由：

1. **状态用 JSON 而不是数据库**
   单机插件没有并发写入场景，一个原子写的 `state.json` 足够；引入数据库会让部署多一个依赖。

2. **只服务一个 JavDB 账号**
   不做账号池。换号会读到另一个账号的收藏，这在语义上是错的，而不是「负载均衡」。

3. **写入走 Emby 内部服务而不是 REST**
   `IPlaylistManager` / `ILibraryManager` 在进程内直接调用，不需要 API Key、不需要用户 ID、没有本地 HTTP 往返。
   代价是插件必须按 Emby 的 SDK 版本编译。

4. **匹配走全库索引而不是 SearchTerm**
   `SearchTerm` 依赖 Emby 的分词，完整番号可能 0 结果，短词又会带出无关项。
   改为一次拉全库、建番号键表，之后每个番号 O(1) 查找：既绕开分词，也避免 N 个番号发 N 次查询。

5. **登录态限流 12-20 秒**
   源站对登录态接口的风控严格，1 QPS 级别持续请求足以触发封禁。
   宁可一轮同步慢几分钟，也不要账号被标记——账号废了整个插件就没意义了。

6. **默认增量而不是重建**
   重建的「删除 → 创建」之间有窗口期，创建失败会丢列表。
   增量安全，代价是新条目排在末尾；需要严格顺序时再切重建模式。
