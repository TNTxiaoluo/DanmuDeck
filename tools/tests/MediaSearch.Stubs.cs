// TEST ONLY. Exercises PGC keyword search against deterministic public-API
// doubles. No real network, account, filesystem persistence or Xbox runtime.
namespace BiliXbox.MediaSearchTests
{
    using BiliXbox.Controls;
    using BiliXbox.Models;
    using BiliXbox.Services;
    using BiliXbox.VideoDetailTests;

    public static class Tests
    {
        private static int _passed;
        private static void Check(bool value, string name)
        {
            if (!value) throw new Exception("FAIL: " + name);
            _passed++;
        }

        private const string Nav = "{\"code\":-101,\"data\":{\"wbi_img\":{"
            + "\"img_url\":\"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png\","
            + "\"sub_url\":\"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png\"}}}";

        private static JObject Envelope(JObject data) => new JObject { ["code"] = 0, ["data"] = data };

        private static Dictionary<string, string> Query(HttpRequestMessage request)
            => request.RequestUri.Query.TrimStart('?').Split('&').Select(pair => pair.Split(new[] { '=' }, 2))
                .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]));

        private static JObject MediaData(string searchType, string keyword, int page, int size,
            int total, bool withScore = true)
        {
            int count = Math.Max(0, Math.Min(size, total - (page - 1) * size));
            var rows = new JArray();
            for (int i = 1; i <= count; ++i)
            {
                long seq = (page - 1) * size + i;
                var row = new JObject
                {
                    ["type"] = searchType,
                    ["media_id"] = 28224080L + seq,
                    ["season_id"] = 102261L + seq,
                    ["title"] = "<em class=\"keyword\">" + keyword + "</em> 剧集 " + i,
                    ["cover"] = "//i0.hdslb.com/bfs/bangumi/image/public" + i + ".png",
                    ["areas"] = "日本", ["styles"] = "原创/科幻", ["ep_size"] = 12,
                    ["season_type"] = searchType == "media_bangumi" ? 1 : 2,
                    ["season_type_name"] = searchType == "media_bangumi" ? "番剧" : "电影",
                    ["pubtime"] = 1578240000L
                };
                if (withScore)
                    row["media_score"] = new JObject { ["user_count"] = 275391, ["score"] = 9.8 };
                else
                    row["media_score"] = JValue.CreateNull();
                rows.Add(row);
            }
            return new JObject
            {
                ["page"] = page, ["pagesize"] = size, ["numResults"] = total,
                ["numPages"] = total == 0 ? 0 : (total + size - 1) / size,
                ["result"] = rows
            };
        }

        private static BilibiliClient Client() => new BilibiliClient();

        // Full pipeline: bootstrap cookie -> WBI keys -> signed typed search.
        private static void Stub(Func<Dictionary<string, string>, JObject> responder,
            int code = 0, int size = 20, int total = 40, Func<Dictionary<string, string>, int> codeFor = null)
        {
            Transport.Reset((request, token) =>
            {
                Check(request.Method.Method == "GET", "all media search requests are read-only");
                if (request.RequestUri.Host == "www.bilibili.com")
                {
                    var bootstrap = new HttpResponseMessage { Content = new HttpStringContent("discarded page") };
                    bootstrap.Headers["Set-Cookie"] = "buvid3=server-issued-fixture; Domain=.bilibili.com; Path=/; Secure";
                    return Task.FromResult(bootstrap);
                }
                if (request.RequestUri.AbsolutePath == "/x/web-interface/nav") return Transport.Json(Nav);
                Check(request.RequestUri.Host == "api.bilibili.com", "media search uses Bilibili's own public endpoint");
                Check(request.RequestUri.AbsolutePath == "/x/web-interface/wbi/search/type", "typed search endpoint");
                var query = Query(request);
                Check(query.ContainsKey("wts") && query.ContainsKey("w_rid"), "media search carries real WBI signatures");
                Check(query.ContainsKey("search_type") && (query["search_type"] == "media_bangumi" || query["search_type"] == "media_ft"),
                    "PGC search uses the documented media search type");
                Check(!query.ContainsKey("page_size") && !query.ContainsKey("order"),
                    "categorized PGC search sends only search_type, keyword and page");
                Check(query.ContainsKey("keyword") && query.ContainsKey("page"), "keyword and page are transmitted");
                if (codeFor != null) code = codeFor(query);
                return Transport.Json(new JObject { ["code"] = code,
                    ["data"] = code == 0 ? responder(query) : new JObject() }.ToString());
            });
        }

        public static async Task Run()
        {
            await BothModesAndMapping();
            await MissingFieldsAndNullScore();
            await PaginationAndSessionScope();
            await ErrorCodes();
            await FilteredPageKeepsPaging();
            await CancellationAndBounds();
        }

        private static async Task BothModesAndMapping()
        {
            foreach (var pair in new[]
            {
                new[] { "anime", FeedSearchMode.Anime.ToString(), "media_bangumi", "葬送的芙莉莲" },
                new[] { "film", FeedSearchMode.Film.ToString(), "media_ft", "流浪地球 & 火星" }
            })
            {
                string keyword = pair[3];
                Stub(query =>
                {
                    Check(query["search_type"] == pair[2], "selected mode maps to the documented search_type");
                    Check(query["keyword"] == keyword, "keyword is transmitted unchanged, including Chinese and ampersand");
                    return MediaData(pair[2], keyword, int.Parse(query["page"]), 20, 40);
                });
                using (var api = Client())
                {
                    var result = await api.SearchMediaAsync(
                        pair[1] == "Anime" ? FeedSearchMode.Anime : FeedSearchMode.Film, keyword, 1);
                    Check(result.Items.Count == 20, "first page returns the real server page size");
                    Check(result.Total == 40 && result.HasMore, "total and has-more come from the server response");
                    var first = result.Items[0] as AccountLibraryItem;
                    Check(first != null && first.IsSeason && first.SeasonId > 0, "PGC card enters the season flow");
                    Check(first.Description == "season:" + first.SeasonId.ToString(CultureInfo.InvariantCulture),
                        "card description carries the season id for click routing");
                    Check(first.Title.IndexOf("<em") < 0 && first.Title.Contains(keyword),
                        "keyword highlight markup is stripped from the title");
                    Check(first.Owner == "日本 / 原创/科幻", "areas and styles become the card subtitle");
                    Check(first.PlayText == "评分 9.8", "rating is read from media_score.score, not a top-level score");
                    Check(first.CoverUrl.StartsWith("https://", StringComparison.Ordinal),
                        "protocol-relative cover is upgraded to https");
                    Check(first.DurationText == (pair[2] == "media_bangumi" ? "番剧" : "电影") + " · 12集",
                        "type name and episode count fill the duration slot");
                }
            }
        }

        private static async Task MissingFieldsAndNullScore()
        {
            Stub(query =>
            {
                var data = MediaData("media_bangumi", "无评分", 1, 20, 5, false);
                foreach (var row in data["result"] as JArray)
                {
                    var obj = (JObject)row;
                    obj.Remove("areas"); obj.Remove("styles"); obj.Remove("ep_size"); obj.Remove("pubtime");
                }
                return data;
            });
            using (var api = Client())
            {
                var result = await api.SearchMediaAsync(FeedSearchMode.Anime, "无评分", 1);
                Check(result.Items.Count == 5, "SSR-style entries without optional fields are still mapped");
                var first = result.Items[0];
                Check(first.PlayText == "番剧", "missing rating and time degrade to the type name");
                Check(first.Owner.Length == 0, "missing areas and styles become an empty subtitle");
                Check(first.DurationText == "番剧", "missing ep_size leaves only the type name");
            }
            Stub(query =>
            {
                var data = MediaData("media_ft", "无ssid", 1, 20, 3);
                foreach (var row in data["result"] as JArray) row["season_id"] = 0;
                return data;
            });
            using (var api = Client())
            {
                var result = await api.SearchMediaAsync(FeedSearchMode.Film, "无ssid", 1);
                Check(result.Items.Count == 0, "entries without a usable season_id are dropped");
            }
        }

        private static async Task PaginationAndSessionScope()
        {
            Stub(query =>
            {
                int page = int.Parse(query["page"]);
                return MediaData(query["search_type"], "分页", page, 20, 27);
            });
            using (var api = Client())
            {
                var first = await api.SearchMediaAsync(FeedSearchMode.Anime, "分页", 1);
                Check(first.Items.Count == 20 && first.HasMore, "first page establishes the session");
                var second = await api.SearchMediaAsync(FeedSearchMode.Anime, "分页", 2);
                Check(second.Items.Count == 7 && !second.HasMore, "later page keeps the first page's size and stops at the end");
            }
            bool refused = false;
            try
            {
                using (var api = Client()) await api.SearchMediaAsync(FeedSearchMode.Anime, "无会话", 2);
            }
            catch (BilibiliApiException) { refused = true; }
            Check(refused, "page 2 without a first-page session is refused");

            Stub(query =>
            {
                int page = int.Parse(query["page"]);
                return MediaData(query["search_type"], "串味", page, page == 1 ? 20 : 12, 32);
            });
            using (var api = Client())
            {
                await api.SearchMediaAsync(FeedSearchMode.Anime, "串味", 1);
                bool sizeChanged = false;
                try { await api.SearchMediaAsync(FeedSearchMode.Anime, "串味", 2); }
                catch (BilibiliApiException) { sizeChanged = true; }
                Check(sizeChanged, "a mid-search page-size change is rejected instead of stitching pages");
            }
            Stub(query => MediaData(query["search_type"], "同词双模式", 1, 20, 40));
            using (var api = Client())
            {
                await api.SearchMediaAsync(FeedSearchMode.Anime, "同词双模式", 1);
                var film = await api.SearchMediaAsync(FeedSearchMode.Film, "同词双模式", 1);
                Check(film.Items.Count == 20, "anime and film sessions for the same keyword do not collide");
            }
        }

        private static async Task ErrorCodes()
        {
            Stub(query => new JObject(), -1200);
            using (var api = Client())
            {
                bool reported = false;
                try { await api.SearchMediaAsync(FeedSearchMode.Film, "降级", 1); }
                catch (BilibiliApiException ex)
                {
                    reported = ex.Code == -1200 && ex.Message.Contains("暂未提供");
                }
                Check(reported, "downgraded search type becomes an explicit notice");
            }
            Stub(query => MediaData(query["search_type"], "降级翻页", int.Parse(query["page"]), 20, 40),
                codeFor: query => query["page"] == "2" ? -1200 : 0);
            using (var api = Client())
            {
                await api.SearchMediaAsync(FeedSearchMode.Anime, "降级翻页", 1);
                bool reported = false;
                try { await api.SearchMediaAsync(FeedSearchMode.Anime, "降级翻页", 2); }
                catch (BilibiliApiException ex)
                {
                    reported = ex.Code == -1200 && ex.Message.Contains("暂未提供");
                }
                Check(reported, "a downgraded later page also becomes an explicit notice");
            }
            Stub(query => new JObject(), -412);
            using (var api = Client())
            {
                bool reported = false;
                try { await api.SearchMediaAsync(FeedSearchMode.Anime, "风控", 1); }
                catch (BilibiliApiException ex) { reported = ex.Code == -412; }
                Check(reported, "access restriction is passed through, never replaced with empty success");
            }
        }

        private static async Task FilteredPageKeepsPaging()
        {
            // Every row on page 1 lacks a season id; page 2 is still reachable.
            Stub(query =>
            {
                var data = MediaData(query["search_type"], "无季号", int.Parse(query["page"]), 20, 40);
                if (query["page"] == "1")
                    foreach (var row in (JArray)data["result"]) row["season_id"] = 0;
                return data;
            });
            using (var api = Client())
            {
                var first = await api.SearchMediaAsync(FeedSearchMode.Film, "无季号", 1);
                Check(first.Items.Count == 0 && first.HasMore,
                    "a page whose rows were all filtered still offers the next server page");
                var second = await api.SearchMediaAsync(FeedSearchMode.Film, "无季号", 2);
                Check(second.Items.Count == 20 && !second.HasMore, "the next page loads and ends at the last server page");
            }
        }

        private static async Task CancellationAndBounds()
        {
            Stub(query => new JObject());   // Reset the shared transport request log.
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                using (var api = Client())
                {
                    bool thrown = false;
                    try { await api.SearchMediaAsync(FeedSearchMode.Anime, "取消", 1, cancelled.Token); }
                    catch (OperationCanceledException) { thrown = true; }
                    Check(thrown && Transport.Requests.Count == 0,
                        "a pre-cancelled token sends no HTTP request");
                }
            }
            using (var api = Client())
            {
                bool emptyRejected = false;
                try { await api.SearchMediaAsync(FeedSearchMode.Anime, "   ", 1); }
                catch (ArgumentException) { emptyRejected = true; }
                Check(emptyRejected, "an empty keyword is rejected before transport");
            }
            using (var api = Client())
            {
                bool longRejected = false;
                try { await api.SearchMediaAsync(FeedSearchMode.Anime, new string('词', 101), 1); }
                catch (ArgumentException) { longRejected = true; }
                Check(longRejected, "a keyword over 100 characters is rejected before transport");
            }
        }
    }
}
