# 搜索支持动漫与影视 · 技术方案

> 状态：已实现（2026-11-29）。本文既是设计说明，也是实现对照。
> 适用版本：1.0.6 源码（C# 7.3 / UWP）。接口取值已按 `bilibili-API-collect`（`E:\360Downloads\bilibili-API-collect\docs\search\`）核实，官网页面已真网 GET 抓包。验证状态见第 8 节。
> 实现与设计的差异：PGC 结果直接映射为 `AccountLibraryItem`（`IsSeason`/`SeasonId`），复用 `Video_ItemClick` 与手柄的既有选集分流，因此**未改** `Video_ItemClick`、`OpenGamepadHomeVideo`，也不再需要 `Description` 前缀分流。

## 1. 目标与范围

搜索页目前只提供「相关视频」和「用户」两个模式，关键词只能命中 UGC 视频（`search_type=video`）和 UP 主（`search_type=bili_user`）。首页虽然有「番剧」和「影视」分区，但那是 `GetSeasonCatalogAsync` 按 `season_type` 拉取的**索引浏览**，不接受关键词。结果是用户输入「葬送的芙莉莲」能搜到大量二创视频，却搜不到正片条目本身。

目标：在搜索结果页增加「动漫」「影视」两个模式，让关键词直接命中 B 站 PGC 条目，点击后进入既有的 PGC 详情与选集播放流程，而不是新建一套播放器。

**关于「电影」的口径**：B 站的 `media_ft` 官方名称是「影视」，覆盖电影（`media_type=2`）、电视剧（5）、纪录片（3）、国创（4）、综艺（7），并非只有电影。本方案按 B 站口径叫「影视」，与首页分区按钮一致。若确实只要电影，可在映射前按 `media_type==2` 过滤，但会丢掉电视剧等条目——这点需产品决定，不要在代码里悄悄做。

范围边界：

- 只做**关键词搜索**，不改变首页分区的索引浏览逻辑。
- 复用现有 `VideoItem` 卡片与 `VideoGrid`，不新增列表控件；PGC 条目的字段映射成视频卡片模型。
- 播放继续走 `season_id → /pgc/view/web/season → /pgc/player/web/playurl`，与 `AccountLibraryView` 的追番选集一致。
- 不引入任何 mock 数据；取不到就显式报错或给出 Notice。

## 2. 现状：搜索系统如何工作

### 2.1 分层

```
UI 入口                 MainPage.xaml / MainPage.SearchPage.cs / MainPage.InlineInput.cs
  → 导航状态            Controls/FeedNavigationState.cs   (FeedSearchMode / FeedRequest)
    → 页面编排          MainPage.xaml.cs                  (SearchAsync / LoadFeedAsync / UpdateSearchModeUi)
      → 服务层          Services/BilibiliClient.cs, BilibiliClient.UserSearch.cs, WebsiteSearchParser.cs
        → 数据模型      Models/ApiModels.cs, Models/UserSearchModels.cs
```

### 2.2 模式只有两个

`Controls/FeedNavigationState.cs:6`：

```csharp
internal enum FeedSearchMode { Videos, Users }
```

`ValidateMode` 只接受这两个值（67-68 行），越界直接抛 `ArgumentOutOfRangeException`。`Search()` 会把模式重置为传入值（默认 `Videos`），`SelectSearchMode()` 在非搜索态或已是该模式时返回 `false`，调用方据此不触发加载。

### 2.3 一次搜索的完整链路

1. `MainPage.SearchPage.cs:187-193` 收口：写入 `SearchInput.Text`，`SelectSearchMode(FeedSearchMode.Videos)`，调 `SearchAsync()`。
2. `MainPage.xaml.cs:282-299` `SearchAsync()`：保留当前模式（286 行），`BV` 号在视频模式下直接开播（292 行），写搜索历史，`_feedNavigation.Search(query, mode)`，然后 `LoadFeedAsync()`。
3. `MainPage.xaml.cs:161-258` `LoadFeedAsync()` 是关键分发器：按 `request.Mode` 选 `SearchUsersAsync` / `SearchPageAsync` / 分区 / 推荐，用 `UserGrid.Visibility` 与 `VideoGrid.Visibility` 切换两张列表，最后绑定 `Videos` 或 `Users`。
4. `BilibiliClient.cs:131-165` `SearchPageAsync()` 执行**双源策略**：先试官网 SSR，失败才回退 typed API，且把第 1 页选中的传输方式记进 `_videoSearchSessions[keyword]`，后续页严格沿用。

### 2.4 不可违背的既有约束

| 约束 | 代码依据 |
| --- | --- |
| 官网 SSR 优先，typed API 兜底；**同一次搜索不混用两种传输** | `BilibiliClient.cs:149-164`；`SearchKeyword.Stubs.cs:94-106` |
| 翻页必须先有第 1 页建立的会话，禁止跨源拼接 | `BilibiliClient.cs:147-148, 271-275` |
| 页大小突变即报错，不静默接受 | `BilibiliClient.cs:250` |
| 所有 `/x/...wbi...` 必须走 WBI 签名（`wts` / `w_rid`） | `BilibiliClient.cs:2154-2159`；`Search.Stubs.cs:73` |
| HTML 只做静态解析，**零 JS 执行** | `WebsiteSearchParser.cs:12` + 手写 `DataReader` |
| 输入有界：关键词 ≤100 字符，历史 ≤200 字符 12 条 | `BilibiliClient.cs:190-192`；`SearchHistoryStore.cs:13, 31` |
| 失败显式异常 / Notice，绝不返回 mock 成功 | `BilibiliClient.cs:21-24` |
| 搜索结果不进首页缓存 | `MainPage.Sections.cs:114, 142` |

## 3. API 依据（已按 bilibili-API-collect 核实）

来源：`docs\search\search_request.md`（分类搜索 web 端）、`docs\search\search_response.md`（对象类型 2：番剧 & 影视）。

### 3.1 接口

```
GET https://api.bilibili.com/x/web-interface/wbi/search/type
```

鉴权：Wbi 签名 + Cookie 含 `buvid3` + Referer 在 `.bilibili.com` 下 + User-Agent 不含敏感子串。文档明确：Cookie 不足会返回 `-412`，无 Cookie 时需先 GET 一次 `https://www.bilibili.com` —— 项目现有 `PrepareSearchApiAsync` / `BootstrapWebsiteAsync`（`BilibiliClient.cs:195-220`）正是做这件事，直接复用。

### 3.2 请求参数

| 参数 | 内容 | 本方案 |
| --- | --- | --- |
| `search_type` | `video` / `media_bangumi` / `media_ft` / `bili_user` / … | 动漫填 `media_bangumi`，影视填 `media_ft` |
| `keyword` | 关键词 | 原样传输，不预先转义 |
| `page` | 页码，默认 1 | 传 `Invariant(page)` |

**关键修正**：分类搜索文档的参数表里**没有 `page_size`，也没有对 PGC 有效的 `order`**（`order` 只对视频/专栏/相簿、直播间、用户有效）。原稿照搬视频搜索传 `page_size=20&order=totalrank` 是不对的。PGC 搜索只传 `search_type` / `keyword` / `page` 三个参数，`pagesize` 由服务端固定为 20。

### 3.3 响应 `data`

| 字段 | 说明 |
| --- | --- |
| `page` / `pagesize` | 当前页 / 每页条数，**pagesize 固定 20** |
| `numResults` / `numPages` | 总条数（上限 1000）/ 总页数（上限 50） |
| `result` | `array`，每项即一个 PGC 条目 |

错误码：`0` 成功；`-400` 请求错误；`-412` 请求被拦截；`-1200` 被降级过滤（搜索目标类型不存在）。`-1200` 要单独转成用户可理解的 Notice，不能当成网络错误。

### 3.4 PGC 条目字段（决定映射方案）

| 字段 | 说明 | 用途 |
| --- | --- | --- |
| `type` | `media_bangumi` / `media_ft` | 校验响应类型，对应 `ParseTyped` 的 `resultType` |
| `media_id` / `season_id` / `pgc_season_id` | mdid / ssid | `season_id` 用于打开选集 |
| `title` / `org_title` | 标题 / 原名，**带 `<em class="keyword">` 标签** | 必须过 `PlainText()` 清理 |
| `cover` | 封面 URL，`//` 开头 | 过 `ImageUrl()` |
| `media_type` / `season_type` | 1 番剧 2 电影 3 纪录片 4 国创 5 电视剧 7 综艺 | 类型过滤、角标 |
| `areas` / `styles` | 地区 / 风格（斜杠分隔） | 卡片副标题 |
| `media_score` | `{user_count, score}`，**可为 `null`** | 评分，不是顶层 `score` |
| `pubtime` / `fix_pubtime_str` | 开播时间戳 / 开播时间重写信息（**优先**） | 时间展示 |
| `season_type_name` | 类型文字，如「番剧」 | 卡片角标 |
| `ep_size` | 集数 | 卡片时长位 |
| `eps` | 分集数组，含 `id`（epid）、`title`、`index_title`、`long_title`、`url` | 命中分集直达播放 |
| `hit_epids` | 关键字命中分集的 epid，多个用 `,` 分隔 | 可选增强 |
| `url` / `goto_url` | `/bangumi/play/ss{id}` | 备用跳转 |

**原稿字段修正清单**：

| 原稿写的 | 实际字段 | 说明 |
| --- | --- | --- |
| `score` | `media_score.score` | 顶层没有 `score`，且 `media_score` 可为 `null` |
| `pubdate` | `pubtime` / `fix_pubtime_str` | PGC 没有 `pubdate` |
| `index_show` / `season_title` | 搜索结果里**不存在** | 那是 `/pgc/season/index/result` 索引接口的字段，不要混用 |
| `season_title` | `title` / `org_title` | 搜索结果只有这两个标题字段 |

## 4. 根因：为什么现在搜不到动漫和电影

不是接口不支持，而是四条链路都只认 UGC 视频：

1. **枚举层**：`FeedSearchMode` 没有 PGC 模式，UI 没有入口按钮。
2. **接口层**：`search_type` 只用了 `video`（`BilibiliClient.cs:241`）和 `bili_user`（`BilibiliClient.UserSearch.cs:69`）。B 站对 PGC 用独立类型 `media_bangumi` / `media_ft`（第 3 节已核实）。
3. **解析层**：`WebsiteSearchParser.ParseTyped` 虽然把 `path` 和 `resultType` 参数化了（23-100 行），但 `Parse()` 写死 `"/video"` / `"video"`，没有 PGC 变体。
4. **映射层**：`MapSearchVideo`（`BilibiliClient.cs:434-446`）只认 `bvid / aid / author / pic / play / duration`，PGC 条目的 `type` 不是 `video`、`bvid` 为空，会被 `BilibiliClient.cs:253` 的 BV 正则直接丢弃。

此外 PGC 的**点击行为**与视频不同：视频靠 `BV` 打开 `OpenVideoAsync`，PGC 要先拿 `season_id` 再进选集。这是唯一需要新增交互分支的地方。

## 5. 方案

### 5.1 数据模型

复用 `VideoItem` 做卡片展示，另加一个 PGC 专用页面模型（已实现）。在 `Models/ApiModels.cs` 追加：

```csharp
public sealed class MediaSearchPage
{
    public IReadOnlyList<VideoItem> Items { get; set; } = Array.Empty<VideoItem>();
    public bool HasMore { get; set; }
    public long Total { get; set; }
    public string Notice { get; set; } = "";
}
```

映射目标是 `AccountLibraryItem`（继承 `VideoItem`），这样卡片模板零改动，且自动进入既有的选集分流。把第 3.4 节的真实字段塞进现有槽位：

| `VideoItem` 字段 | PGC 来源（均已核实） |
| --- | --- |
| `Bvid` | 留空（PGC 没有 BV） |
| `Title` | `PlainText(Str(item, "title"))` |
| `CoverUrl` | `ImageUrl(Str(item, "cover"))` |
| `Owner` | `areas` + " / " + `styles` |
| `PlayText` | `media_score.score > 0` →「评分 9.8」；否则取 `fix_pubtime_str`，为空再取 `pubtime` 年份 |
| `DurationText` | `season_type_name` + " · " + `ep_size` + "集" |
| `Description` | `"season:" + Invariant(season_id)`，辅助标识，不参与分流 |
| `Key` / `IsSeason` / `SeasonId` | `season:<id>` / `true` / `season_id`（`AccountLibraryItem` 专用，触发选集分流） |

映射函数要求：`season_id` 必须 > 0，否则丢弃该条（没有 ssid 就进不了选集）；`media_score` 为 `null` 时不得抛异常。取 `score` 要先判空：

```csharp
var score = item["media_score"];
double rating = score != null && score.Type != JTokenType.Null ? Number(score, "score") : 0;
```

> 为什么用 `AccountLibraryItem` 而不是自定义模型：它继承 `VideoItem`，卡片可直接复用；它的 `IsSeason` 已被 `Video_ItemClick` 与手柄处理器识别并转进 `ShowEpisodeChoicesAsync`。用 `Description` 另写一套前缀分流属于重复实现，已放弃。

### 5.2 搜索模式扩展

`Controls/FeedNavigationState.cs`：

```csharp
internal enum FeedSearchMode { Videos, Users, Anime, Film }
```

`ValidateMode` 改为 `Enum.IsDefined(typeof(FeedSearchMode), mode)`。注意 `UpdateSearchModeUi` 里所有 `mode == FeedSearchMode.Users` 的布尔判断要改成显式分类，否则新增两个模式会被误当成「视频模式」（详见 5.5）。

### 5.3 服务层：typed API 主路径

在 `BilibiliClient` 新增（单独放 `BilibiliClient.MediaSearch.cs`，沿用 `UserSearch.cs` 的分文件习惯）。

**与视频搜索的差异**：视频搜索走「官网 SSR 优先」，是因为其 typed API 历史上容易被 `-412` 拦截；而 PGC 的 typed API 字段完整、文档明确、签名通道现成，官网 PGC 搜索页的 `window.__pinia` 结构本次无资料可证实。因此 **PGC 以 typed API 为主路径**，官网 SSR 作为可选项（第 8 节），不在一期硬编码。

```csharp
public async Task<MediaSearchPage> SearchMediaAsync(
    FeedSearchMode mode, string keyword, int page = 1, CancellationToken ct = default)
{
    CheckPage(page);
    keyword = NormalizeSearchKeyword(keyword);          // 复用 ≤100 字符校验
    ct.ThrowIfCancellationRequested();
    string searchType = mode == FeedSearchMode.Anime ? "media_bangumi" : "media_ft";
    MediaSearchSession session;
    if (page > 1 && _mediaSearchSessions.TryGetValue(searchType + "|" + keyword, out session))
    {
        var later = await GetTypedMediaDataAsync(searchType, keyword, page, session.PageSize, ct);
        return MapMediaPage(later, page, session.PageSize);
    }
    if (page != 1) throw new BilibiliApiException(-1, "请先从第1页重新搜索，再继续翻页。");
    var data = await GetTypedMediaDataAsync(searchType, keyword, page, 20, ct);
    var result = MapMediaPage(data, page, 0);
    ct.ThrowIfCancellationRequested();
    _mediaSearchSessions[searchType + "|" + keyword] = new MediaSearchSession
    { PageSize = (int)Number(data, "pagesize") };
    return result;
}

private async Task<JToken> GetTypedMediaDataAsync(
    string searchType, string keyword, int page, int expectedSize, CancellationToken ct)
{
    await PrepareSearchApiAsync(ct);   // 复用 buvid3 引导，缺 Cookie 时返回 -412 前有兜底
    var parameters = new Dictionary<string, string>
    {
        ["search_type"] = searchType, ["keyword"] = keyword,
        ["page"] = Invariant(page)
    };
    var data = RequireData(await GetSignedJsonAsync("/x/web-interface/wbi/search/type", parameters, ct));
    // pagesize 服务端固定 20；本次搜索必须锁定同一个值，后续页突变即报错
    if (expectedSize > 0 && Number(data, "pagesize") != expectedSize)
        throw new BilibiliApiException(-1, "搜索每页数量已变化，请从第1页重新搜索。");
    return data;
}
```

会话键用 `searchType|keyword` 而不是 `keyword`，这样同一关键词在「动漫」和「影视」两个模式下的会话互不污染——这是从现有 `VideoSearchSession` 只按 keyword 索引（`BilibiliClient.cs:45`）得到的教训。

错误码处理：`-412` 沿用现有友好提示；`-1200`（搜索目标类型不存在）单独提示「B站暂未提供这类搜索结果」，不写成网络错误。

### 5.4 官网 SSR：抓包结论与取舍

2026-11-29 真网 GET 抓包（带 `buvid3`、桌面 UA、`Accept: text/html`），结果如下：

| 路径 | HTTP | `window.__pinia` | title / canonical | 结论 |
| --- | --- | --- | --- | --- |
| `/bangumi?keyword=葬送的芙莉莲` | 200 | 有 | 均符合 `ParseTyped` 校验 | **可用** |
| `/ft?keyword=流浪地球` | **404** | 无 | 出错页 | 不可用 |
| `/media`、`/movie`、`/teleplay`、`/documentary`、`/variety` | **404** | 无 | 出错页 | 不可用 |
| `/all?keyword=流浪地球`（综合页） | 200 | 有 | 含 `media_ft` 结果 | 仅综合页有影视 |

**结论一：官网没有独立的影视搜索页。** 影视条目只出现在综合搜索页 `/all` 的 `result` 里（`type:"media_ft"`），不像番剧有 `/bangumi` 专用页。所以原稿的 `ParseFilm(..., "/ft", "media_ft")` 不成立，不能接。

**结论二：番剧页可接，但字段与 typed API 不同。** 抓包展开 `/bangumi` 的 pinia 后实测：

```
searchTypeResponse: page=1, pagesize=12, numResults=2, numPages=1
result[0].type = "media_bangumi"
result[0] 字段 = type, media_id, title, org_title, media_type, staff, season_id,
  is_avid, hit_columns, hit_epids, season_type, season_type_name, selection_style,
  ep_size, url, https, button_text, is_follow, is_selection, eps, badges, ...
```

与 typed API 文档字段（第 3.4 节）对比，**官网 SSR 缺 `areas` / `styles` / `media_score` / `pubtime` / `fix_pubtime_str` / `goto_url`**，但 `season_id`、`type`、`title`（带 `<em>`）、`eps` 都在。且 `pagesize` 是 **12**，不是 typed API 的 20。

**结论三：映射层必须按"缺字段"设计。** `MapMediaPage` 读 `media_score` 判空、读 `areas`/`styles` 允许空串、评分缺失时降级到类型文字，正好兼容两种来源。不能假设 SSR 有全部字段。

**方案取舍**：一期仍以 typed API 为主路径（影视无独立官网页，番剧走两源会让四种模式里三种半的实现变复杂）。番剧官网 SSR 作为二期可选增强，届时可加：

```csharp
internal static JToken ParseBangumi(string html, string keyword, int page)
    => ParseTyped(html, keyword, page, "/bangumi", "media_bangumi");
```

`ParseTyped` 的 `pagesize` 校验上限是 100（`WebsiteSearchParser.cs:85-93`），12 合法；会话按第 1 页实际值锁定，翻页沿用即可。影视要补双源只能走 `/all` 综合页并在 `result` 里筛 `type=="media_ft"`，属于另一套解析，不建议为它单独改造。现有 `ParseTyped` 五道校验不放宽。

### 5.5 页面编排与 UI

`MainPage.xaml.cs`：

- `LoadFeedAsync` 的分支从布尔 `userMode` 改成显式模式判断：

```csharp
bool userMode  = request.IsSearch && request.Mode == FeedSearchMode.Users;
bool mediaMode = request.IsSearch &&
    (request.Mode == FeedSearchMode.Anime || request.Mode == FeedSearchMode.Film);
UserGrid.Visibility = userMode ? Visibility.Visible : Visibility.Collapsed;
VideoGrid.Visibility = userMode ? Visibility.Collapsed : Visibility.Visible;
FeedTitle.Text = request.IsSearch
    ? (userMode ? "用户" : mediaMode ? ModeTitle(request.Mode) : "相关视频")
    : SectionTitle(request.Section);
UpdateSearchModeUi(request);
```

- 在 `if (userMode)` 之后、`else if (request.IsSearch)` 之前插入 `else if (mediaMode)`，调 `SearchMediaAsync(request.Mode, ...)`，把结果写进 `Videos`，复用 `VideoGrid` 绑定与翻页逻辑。
- `UpdateSearchModeUi`（260-275 行）把二选一加亮改成四选一，`SearchVideosButton` 的 selected 条件从 `!creator` 改为 `mode == Videos`。
- 空态文案：mediaMode 用「没有找到相关动漫/影视，试试其他关键词」。

`MainPage.xaml:46-48` 的 `SearchModes` 增加两个按钮：

```xml
<Button x:Name="SearchAnimeButton" Content="动漫" Click="SearchAnime_Click" Padding="16,8" MinHeight="40" FontSize="16" />
<Button x:Name="SearchFilmButton"  Content="影视" Click="SearchFilm_Click"  Padding="16,8" MinHeight="40" FontSize="16" />
```

`MainPage.Gamepad.cs:701-702` 的手柄 A 路由与 `MainPage.Gamepad.cs:386` 的 `HomeModeControls` 同步追加，否则遥控器无法用 A 键选中新按钮。

### 5.6 结果点击：走 PGC 选集

**实现采用的方式**：PGC 结果映射为 `AccountLibraryItem { IsSeason = true, SeasonId = ... }`。项目现有的 `Video_ItemClick`（`MainPage.xaml.cs:1955`）与手柄 `OpenGamepadHomeVideo`（`MainPage.Gamepad.cs:711`）已经用 `item is AccountLibraryItem season && season.IsSeason` 分流到 `ShowEpisodeChoicesAsync(season)`，后者用 `SeasonId` 调 `GetPublicSeasonDetailAsync` 拉取真实分集。因此**点击与手柄代码零改动**，也不新建播放器。

`Description` 仍写 `season:<id>` 作为可访问的辅助标识，但不参与分流判断——不要按前缀改 `Video_ItemClick`，那会重复引入已有的类型分流。

可选增强（二期）：若 `hit_epids` 非空，可直接打开命中的分集（`eps[].url` 是 `/bangumi/play/ep{epid}`，`BilibiliClient.cs:1988-1990` 已有 ep 链接跳转的参照），省去手动选集。先把主流程跑通再加。

### 5.7 分页与会话

- `_mediaSearchSessions` 的键含 `searchType`，切换「动漫」/「影视」即视为不同会话，页码从 1 重来。
- `SelectSearchMode` 已实现「切换模式重置页码 + `_revision++`」，新增两个枚举值自动继承，无需改状态机。
- `FeedRequest.IsCurrent(request)` 的过期检查沿用，切模式后延迟到达的旧响应会被丢弃。
- PGC 的 `numPages` 上限 50，`numResults` 上限 1000，`HasMore` 要同时受这两个上限约束，不要用 `(long)page * size < numResults` 单条件推断出超过 50 页。

## 6. 测试计划

沿用项目「替身 + 显式真网探针」的模式：

| 文件 | 用途 |
| --- | --- |
| `tools/Test-MediaSearch.ps1` | 参照 `Test-Search.ps1`，编译文件清单加入 `BilibiliClient.MediaSearch.cs` |
| `tools/tests/MediaSearch.Stubs.cs` | PGC 搜索替身 |

替身必须断言的行为（对标 `SearchKeyword.Stubs.cs`）：

1. `search_type` 精确为 `media_bangumi` / `media_ft`，关键词原样传输（含中文、空格、`&`）。
2. 请求**只含** `search_type` / `keyword` / `page` 三个业务参数（不含 `page_size`、`order`），且带 `wts` / `w_rid`。
3. `media_score: null` 的条目能正常映射，不抛异常；`score` 取 `media_score.score` 而非顶层。
4. `title` 含 `<em class="keyword">` 时被 `PlainText()` 清理；`cover` 的 `//` 被 `ImageUrl()` 补协议。
5. `season_id <= 0` 的条目被丢弃；`Description` 为 `season:<id>` 且点击分支可解析。
6. `pagesize` 从 20 突变即报错；第 2 页失败不与别处拼接；未搜过不能从第 2 页开始。
7. `media_bangumi` 与 `media_ft` 同关键词会话互不覆盖；切换模式后页码重置。
8. `-412` 与 `-1200` 都转成可理解提示，不当成默认网络错误。
9. `numResults>1000` / `numPages>50` 时 `HasMore` 不越界。
10. 预取消令牌不发 HTTP；空词与 >100 字符输入不发 HTTP。
11. 真网探针 `RunLivePublicSearch` 仅在显式 `-Live` 时执行，只发 B 站 GET，不打印 cookie 或签名 URL。

## 7. 改动文件清单

| 文件 | 改动 |
| --- | --- |
| `src/BiliXbox/Controls/FeedNavigationState.cs` | 扩展 `FeedSearchMode`，放宽 `ValidateMode` |
| `src/BiliXbox/Models/ApiModels.cs` | 新增 `MediaSearchPage` |
| `src/BiliXbox/Services/BilibiliClient.MediaSearch.cs` | 新建：typed PGC 搜索、会话、映射 |
| `src/BiliXbox/MainPage.xaml` | `SearchModes` 增加两个按钮 |
| `src/BiliXbox/MainPage.xaml.cs` | `LoadFeedAsync` 增分支、`UpdateSearchModeUi` 四选一、模式按钮事件、占位文案；**未改** `Video_ItemClick` |
| `src/BiliXbox/MainPage.Gamepad.cs` | 手柄焦点与 A 键路由；**未改** `OpenGamepadHomeVideo` |
| `src/BiliXbox/MainPage.SearchPage.cs` | 搜索页占位文案 |
| `tools/Test-MediaSearch.ps1`、`tools/tests/MediaSearch.Stubs.cs` | 新建测试 |
| `tools/tests/FeedNavigation.Tests.cs` | 更新无效模式取值、新增媒体模式切换断言 |
| `README.md`、`docs/CONTROLS.md`、`CHANGELOG.md` | 功能说明与手柄操作 |

一期**不改** `WebsiteSearchParser.cs`（抓包确认影视无独立官网页，番剧页留作二期，见 5.4 节）。
