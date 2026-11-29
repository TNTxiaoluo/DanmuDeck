# 搜索支持动漫与影视

> 状态：已实现（2026-11-29，开发测试 1.0.3.1b）。接口字段按 `bilibili-API-collect` 的分类搜索文档核实，官网页面做过只读 GET 抓包。

## 目标与范围

搜索结果页原有「相关视频」「用户」两个模式，关键词只能命中 UGC 视频和 UP 主，搜不到番剧、电影等正片条目本身。现在增加「动漫」「影视」两个模式，命中的 PGC 条目进入既有的选集面板，再选分集播放，不新建播放器。

- 只做关键词搜索，首页「动画」「影视」分区的索引浏览不变。
- 「影视」采用 B 站 `media_ft` 的分类口径，包含电影、电视剧、纪录片、国创、综艺。若只要电影，需要按 `media_type == 2` 过滤，这属于产品决定，代码里没有做。
- 结果复用 `VideoGrid` 和视频卡片；取不到结果时显式报错或提示，不用视频结果冒充。

## 接口

```
GET https://api.bilibili.com/x/web-interface/wbi/search/type
```

- 鉴权：WBI 签名，Cookie 含 `buvid3`。复用现有的 `PrepareSearchApiAsync` 引导。
- 参数只传 `search_type`（动漫 `media_bangumi`，影视 `media_ft`）、`keyword`、`page`。分类搜索不接受 `page_size`，`order` 对 PGC 无效。
- 响应 `data`：`page`、`pagesize`（服务端固定）、`numResults`（上限 1000）、`numPages`（上限 50）、`result`。
- 错误码：`-412` 请求被拦截，沿用客户端通用提示；`-1200` 搜索类型被降级过滤，任何一页都转成「B站暂未提供这类搜索结果」。

## 条目映射

PGC 条目映射为 `AccountLibraryItem { IsSeason = true, SeasonId }`。`Video_ItemClick` 与手柄 A 键已经按 `IsSeason` 分流到 `ShowEpisodeChoicesAsync`，因此点击和播放代码无需修改。

| 字段 | 用途 |
| --- | --- |
| `season_id`，缺失时用 `pgc_season_id` | 打开选集；两者都没有的条目丢弃 |
| `title`，空时用 `org_title` | 卡片标题，经 `PlainText()` 去掉 `<em>` 高亮 |
| `cover` | 经 `ImageUrl()` 补全 `https:` |
| `areas`、`styles` | 卡片副标题，可为空 |
| `media_score.score` | 评分；`media_score` 可为 `null`，此时退到 `fix_pubtime_str`、`pubtime` 或类型名 |
| `season_type_name`、`ep_size` | 「番剧 · 12集」这类时长位 |

官网 SSR 结果缺少 `areas`、`styles`、`media_score`、`pubtime`，所以每个展示字段都允许缺失。

## 分页与会话

- 会话键为 `search_type|keyword`，动漫和影视同一关键词互不影响；切换模式回到第 1 页，旧请求作废。
- 第 1 页锁定服务端返回的 `pagesize`，后续页大小或页码变化即报错，要求从第 1 页重搜；没有第 1 页会话时不能直接请求后续页。
- 「下一页」按服务端返回的行数判断，并受 `numPages ≤ 50`、`numResults ≤ 1000` 约束。某页条目即使全部因缺少季号被过滤，也不会挡住后面的页。

## 为什么一期只用 typed 接口

官网只有番剧有独立搜索页（`/bangumi`），影视条目只出现在综合页 `/all` 的结果里。若番剧走官网、影视走接口，两种模式的行为会不一致，所以一期统一用 typed 接口。番剧官网页可作为二期增强，届时沿用现有 `WebsiteSearchParser` 的校验规则。命中分集直达（`hit_epids`）也留到二期。

## 测试

`tools/Test-MediaSearch.ps1` 编译生产源码并用无网络替身（`tools/tests/MediaSearch.Stubs.cs`）验证：

1. 两种模式的 `search_type`、关键词原样传输（含中文和 `&`），只带三个业务参数且带 WBI 签名。
2. `media_score: null`、字段缺失、`<em>` 标题和 `//` 封面都能正确映射；无季号条目被丢弃。
3. 页大小突变报错；两种模式的会话互不覆盖；最后一页正确结束翻页。
4. `-1200`（第 1 页和后续页）转成明确提示，`-412` 原样上报。
5. 全部被过滤的一页仍可翻到下一页。
6. 已取消的请求和空词、超过 100 字符的关键词不发 HTTP。

`tools/Test-FeedNavigation.ps1` 另外验证新模式的切换、页码重置和旧响应作废。两个脚本都在 CI 中运行。
