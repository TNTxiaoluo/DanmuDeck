using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.Web.Http;

namespace BiliXbox.Services
{
    public sealed partial class BilibiliClient
    {
        // Keyword completions shown under the search bar while typing.
        public async Task<IReadOnlyList<string>> GetSearchSuggestionsAsync(string term, CancellationToken ct = default(CancellationToken))
        {
            term = (term ?? "").Trim();
            if (term.Length == 0 || term.Length > 100) return Array.Empty<string>();
            // This host's charset header is not always honoured by WinRT text
            // decoding; read the bytes and decode the documented UTF-8 JSON.
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://s.search.bilibili.com/main/suggest?main_ver=v1&term=" + Uri.EscapeDataString(term)));
            var root = ParseJson(System.Text.Encoding.UTF8.GetString(await SendBytesAsync(request, ct)));
            if (ResponseCode(root) != 0) return Array.Empty<string>();
            var tags = root["result"]?["tag"] as JArray ?? new JArray();
            return tags.Select(tag => PlainText(Str(tag, "value")).Trim())
                .Where(value => value.Length > 0 && value.Length <= 100)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        }

        private static Dictionary<string, string> VideoFilterParameters(VideoSearchFilter filter)
        {
            var parameters = new Dictionary<string, string> { ["order"] = filter.Order };
            if (filter.Duration > 0) parameters["duration"] = Invariant(filter.Duration);
            if (filter.PublishedDays > 0)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                parameters["pubtime_begin_s"] = Invariant(now - filter.PublishedDays * 86400L);
                parameters["pubtime_end_s"] = Invariant(now);
            }
            return parameters;
        }

        // Sorted / filtered video search always uses the typed API, which is
        // the transport that documents these parameters.
        public async Task<SearchPage> SearchFilteredVideosAsync(string keyword, VideoSearchFilter filter, int page,
            CancellationToken ct = default(CancellationToken))
        {
            CheckPage(page);
            keyword = NormalizeSearchKeyword(keyword);
            await PrepareSearchApiAsync(ct);
            var parameters = VideoFilterParameters(filter ?? VideoSearchFilter.Default);
            parameters["search_type"] = "video"; parameters["keyword"] = keyword;
            parameters["page"] = Invariant(page); parameters["page_size"] = "42";
            var data = RequireData(await GetSignedJsonAsync("/x/web-interface/wbi/search/type", parameters, ct));
            return MapKeywordSearchPage(data, page, 0);
        }

        public async Task<SearchPage> SearchArticlesAsync(string keyword, int page, CancellationToken ct = default(CancellationToken))
        {
            CheckPage(page);
            keyword = NormalizeSearchKeyword(keyword);
            await PrepareSearchApiAsync(ct);
            JToken data;
            try
            {
                data = RequireData(await GetSignedJsonAsync("/x/web-interface/wbi/search/type", new Dictionary<string, string>
                    { ["search_type"] = "article", ["keyword"] = keyword, ["page"] = Invariant(page) }, ct));
            }
            catch (BilibiliApiException ex) when (ex.Code == -1200)
            { throw new BilibiliApiException(ex.Code, "B站暂未提供图文搜索结果，请稍后重试。"); }
            var rows = data["result"] as JArray ?? new JArray();
            var items = new List<VideoItem>();
            foreach (var row in rows)
            {
                long id = Number(row, "id");
                string title = PlainText(Str(row, "title")).Trim();
                if (id <= 0 || title.Length == 0) continue;
                var images = row["image_urls"] as JArray;
                string cover = images != null && images.Count > 0 ? ImageUrl(images[0]?.ToString() ?? "") : "";
                string author = PlainText(Str(row, "author"));
                string category = PlainText(Str(row, "category_name"));
                items.Add(new ArticleItem
                {
                    ArticleId = id, Bvid = "", Title = title, CoverUrl = cover, OwnerMid = Number(row, "mid"),
                    Owner = author.Length > 0 ? author : category,
                    PlayText = FormatCount(Number(row, "view")) + "阅读", DurationText = "图文",
                    Description = PlainText(Str(row, "desc"))
                });
            }
            long pages = Number(data, "numPages");
            return new SearchPage
            {
                Videos = items, Total = Number(data, "numResults"),
                HasMore = rows.Count > 0 && (pages > 0 ? page < Math.Min(pages, 50) : items.Count >= 20)
            };
        }

        // 专栏 reading. /read/cv<id> is now a script-only shell, so the article
        // API comes first: it carries the opus paragraphs and the dynamic id.
        // The server-rendered /opus/<dynamic id> page is the fallback.
        public async Task<ArticleDetail> GetArticleAsync(long articleId, CancellationToken ct = default(CancellationToken))
        {
            CheckId(articleId, nameof(articleId));
            string dynamicId = "";
            Exception failure = null;
            try
            {
                var data = RequireData(await GetJsonAsync("https://api.bilibili.com/x/article/view?id=" + Invariant(articleId), ct,
                    "https://www.bilibili.com/read/cv" + Invariant(articleId)));
                var fromApi = ParseArticleView(data, articleId);
                if (fromApi != null) return fromApi;
                dynamicId = Str(data, "dyn_id_str");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { failure = ex; }
            var pages = new List<string>();
            if (Regex.IsMatch(dynamicId, "^[0-9]{5,25}$")) pages.Add("https://www.bilibili.com/opus/" + dynamicId);
            pages.Add("https://www.bilibili.com/read/cv" + Invariant(articleId));
            foreach (var url in pages)
            {
                try { return ParseArticlePage(await GetArticleHtmlAsync(url, ct), articleId); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { if (failure == null || ex is BilibiliApiException) failure = ex; }
            }
            if (failure is BilibiliApiException api && api.Code != -509) throw api;
            throw new BilibiliApiException(-1, failure is BilibiliApiException limited && limited.Code == -509
                ? "B站暂时限制了图文读取，请稍后重试。" : "这篇图文暂时无法在客户端阅读。");
        }

        private async Task<string> GetArticleHtmlAsync(string url, CancellationToken ct)
        {
            using (var filter = new Windows.Web.Http.Filters.HttpBaseProtocolFilter { AllowAutoRedirect = true })
            using (var http = new HttpClient(filter))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", UserAgent);
                http.DefaultRequestHeaders.Referer = new Uri(Referer);
                try
                {
                    using (var response = await http.GetAsync(new Uri(url)).AsTask(timeout.Token))
                    {
                        if (!response.IsSuccessStatusCode) throw new BilibiliApiException((int)response.StatusCode, "图文读取失败（HTTP " + (int)response.StatusCode + "）。");
                        var buffer = await response.Content.ReadAsBufferAsync().AsTask(timeout.Token);
                        return System.Text.Encoding.UTF8.GetString(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(buffer));
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BilibiliApiException(-1, "读取图文超时，请稍后重试。"); }
                catch (Exception ex) when (!(ex is BilibiliApiException) && !(ex is OperationCanceledException) && !(ex is OutOfMemoryException))
                { throw new BilibiliApiException(-1, "无法读取图文，请检查网络后重试。"); }
            }
        }

        // /x/article/view: title, author, publish time and opus paragraphs.
        // null when the response has no paragraphs (older HTML-only articles).
        internal static ArticleDetail ParseArticleView(JToken data, long articleId)
        {
            var paragraphs = At(data, "opus", "content", "paragraphs") as JArray;
            if (paragraphs == null || paragraphs.Count == 0) return null;
            var blocks = new List<ArticleBlock>();
            foreach (var paragraph in paragraphs) AddParagraph(paragraph, blocks);
            long published = Number(data, "publish_time");
            var detail = new ArticleDetail
            {
                Id = articleId,
                Title = Str(data, "title").Trim(),
                Author = Str(At(data, "author"), "name"),
                Meta = published > 0 ? DateTimeOffset.FromUnixTimeSeconds(published).ToLocalTime().ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture) : "",
                Blocks = blocks.Where(block => block.ImageUrl.Length > 0 || block.Text.Trim().Length > 0).Take(600).ToList()
            };
            return detail.Blocks.Count == 0 ? null : detail;
        }

        // Property path that tolerates strings, numbers and nulls on the way.
        private static JToken At(JToken token, params string[] path)
        {
            foreach (var name in path)
            {
                if (!(token is JObject obj)) return null;
                token = obj[name];
            }
            return token;
        }

        internal static ArticleDetail ParseArticlePage(string html, long articleId)
        {
            var match = Regex.Match(html ?? "", @"window\.__INITIAL_STATE__\s*=\s*(\{.*?\})\s*;\s*\(function", RegexOptions.Singleline);
            if (!match.Success) throw new BilibiliApiException(-1, "这篇图文的页面格式已变化，暂时无法在客户端阅读。");
            JObject state;
            try { state = JObject.Parse(match.Groups[1].Value); }
            catch (JsonException) { throw new BilibiliApiException(-1, "这篇图文的页面格式已变化，暂时无法在客户端阅读。"); }
            var modules = At(state, "detail", "modules") as JArray ?? new JArray();
            var detail = new ArticleDetail { Id = articleId };
            var blocks = new List<ArticleBlock>();
            foreach (var module in modules)
            {
                string type = Str(module, "module_type");
                if (type == "MODULE_TYPE_TITLE") detail.Title = Str(At(module, "module_title"), "text").Trim();
                else if (type == "MODULE_TYPE_AUTHOR")
                {
                    detail.Author = Str(At(module, "module_author"), "name");
                    detail.Meta = Str(At(module, "module_author"), "pub_time");
                }
                else if (type == "MODULE_TYPE_TOP" && blocks.Count == 0)
                {
                    foreach (var pic in At(module, "module_top", "display", "album", "pics") as JArray ?? new JArray())
                    { string url = ImageUrl(Str(pic, "url")); if (url.Length > 0) { blocks.Add(new ArticleBlock { ImageUrl = url }); break; } }
                }
                else if (type == "MODULE_TYPE_CONTENT")
                {
                    foreach (var paragraph in At(module, "module_content", "paragraphs") as JArray ?? new JArray())
                        AddParagraph(paragraph, blocks);
                }
            }
            // An empty first line or repeated blank lines carry no content.
            detail.Blocks = blocks.Where(block => block.ImageUrl.Length > 0 || block.Text.Trim().Length > 0).Take(600).ToList();
            if (detail.Title.Length == 0 && detail.Blocks.Count == 0)
                throw new BilibiliApiException(-1, "这篇图文没有可显示的内容，可能已删除或仅限官方客户端查看。");
            return detail;
        }

        private static void AddParagraph(JToken paragraph, List<ArticleBlock> blocks)
        {
            if (paragraph == null || paragraph.Type != JTokenType.Object) return;
            bool heading = paragraph["heading"] != null && paragraph["heading"].Type == JTokenType.Object;
            foreach (var pic in At(paragraph, "pic", "pics") as JArray ?? new JArray())
            {
                string url = ImageUrl(Str(pic, "url"));
                if (url.Length > 0) blocks.Add(new ArticleBlock { ImageUrl = url });
            }
            var text = new System.Text.StringBuilder();
            CollectWords(paragraph, text, 0);
            string value = Regex.Replace(text.ToString(), @"\n{3,}", "\n\n").Trim('\n');
            if (value.Length > 0) blocks.Add(new ArticleBlock { Text = value, IsHeading = heading });
        }

        // Text lives under text.nodes[].word.words in plain, heading, list and
        // quote paragraphs alike; walk the paragraph and keep document order.
        private static void CollectWords(JToken token, System.Text.StringBuilder text, int depth)
        {
            if (token == null || depth > 12 || text.Length > 20000) return;
            if (token is JObject obj)
            {
                foreach (var property in obj.Properties())
                {
                    if (property.Name == "pic" || property.Name == "format") continue;
                    if ((property.Name == "words" || property.Name == "content") && property.Value.Type == JTokenType.String)
                        text.Append(property.Value.ToString());
                    else CollectWords(property.Value, text, depth + 1);
                }
            }
            else if (token is JArray array)
            {
                bool listItems = depth > 0 && array.Count > 0 && array[0] is JObject first && first["nodes"] != null && first["order"] != null;
                foreach (var item in array) { CollectWords(item, text, depth + 1); if (listItems) text.Append('\n'); }
            }
        }
    }
}
