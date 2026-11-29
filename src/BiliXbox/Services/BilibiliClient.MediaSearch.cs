using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using Newtonsoft.Json.Linq;

namespace BiliXbox.Services
{
    public sealed partial class BilibiliClient
    {
        private readonly Dictionary<string, MediaSearchSession> _mediaSearchSessions
            = new Dictionary<string, MediaSearchSession>(StringComparer.Ordinal);

        private sealed class MediaSearchSession
        {
            public int PageSize { get; set; }
        }

        // Keyword search over Bilibili's PGC catalogue. The typed search API is
        // the only transport here: bangumi has a website page but film does not,
        // so a two-source design would leave the two modes inconsistent.
        // A search keeps the first page's pageSize; pages must not be stitched
        // from different responses. No result is ever fabricated on failure.
        internal async Task<MediaSearchPage> SearchMediaAsync(
            FeedSearchMode mode, string keyword, int page = 1, CancellationToken ct = default(CancellationToken))
        {
            CheckPage(page);
            keyword = NormalizeSearchKeyword(keyword);
            ct.ThrowIfCancellationRequested();
            string searchType = MediaSearchType(mode);
            string key = searchType + "|" + keyword;
            MediaSearchSession session;
            if (page > 1 && _mediaSearchSessions.TryGetValue(key, out session))
            {
                var later = await GetTypedMediaDataAsync(searchType, keyword, page, session.PageSize, ct);
                return MapMediaPage(later, page, session.PageSize);
            }
            if (page != 1)
                throw new BilibiliApiException(-1, "请先从第1页重新搜索，再继续翻页。");
            var data = await GetTypedMediaDataAsync(searchType, keyword, page, 0, ct);
            var result = MapMediaPage(data, page, 0);
            ct.ThrowIfCancellationRequested();
            _mediaSearchSessions[key] = new MediaSearchSession { PageSize = (int)Number(data, "pagesize") };
            return result;
        }

        private static string MediaSearchType(FeedSearchMode mode)
        {
            if (mode == FeedSearchMode.Anime) return "media_bangumi";
            if (mode == FeedSearchMode.Film) return "media_ft";
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        private async Task<JToken> GetTypedMediaDataAsync(
            string searchType, string keyword, int page, int expectedSize, CancellationToken ct)
        {
            await PrepareSearchApiAsync(ct);
            // Category search documents only search_type/keyword/page. page_size
            // and order are not valid for PGC results; the server fixes pagesize.
            var parameters = new Dictionary<string, string>
            {
                ["search_type"] = searchType, ["keyword"] = keyword,
                ["page"] = Invariant(page)
            };
            JToken data;
            try
            {
                data = RequireData(await GetSignedJsonAsync("/x/web-interface/wbi/search/type", parameters, ct));
            }
            catch (BilibiliApiException ex) when (ex.Code == -1200)
            {
                // -1200 means the requested search type was downgraded/filtered,
                // on any page. Keep it explicit instead of an empty success.
                throw new BilibiliApiException(ex.Code, "B站暂未提供这类搜索结果，请稍后重试。");
            }
            int size = (int)Number(data, "pagesize");
            // A single search must keep one real page size. A mid-search change
            // would skip or duplicate ranks, even when both pages carry data.
            if (size <= 0 || size > 100 || expectedSize > 0 && size != expectedSize)
                throw new BilibiliApiException(-1, "搜索每页数量已变化，请从第1页重新搜索。");
            if (Number(data, "page") != page)
                throw new BilibiliApiException(-1, "搜索页码已变化，请从第1页重新搜索。");
            return data;
        }

        private static MediaSearchPage MapMediaPage(JToken data, int page, int expectedSize)
        {
            int size = (int)Number(data, "pagesize");
            long total = Number(data, "numResults");
            long pages = Number(data, "numPages");
            var rows = data["result"] as JArray;
            if (rows == null)
            {
                if (total > 0 && page <= pages)
                    throw new BilibiliApiException(-1, "B站未返回本页的搜索结果，请重试搜索。");
                rows = new JArray();
            }
            var items = new List<VideoItem>();
            foreach (var row in rows)
            {
                var item = MapMediaItem(row);
                if (item != null) items.Add(item);
            }
            // PGC entries carry season_id, not a BV. Anything without a usable
            // season_id cannot reach the existing episode-selection flow.
            var seasons = items.OfType<AccountLibraryItem>()
                .Where(item => item.SeasonId > 0)
                .GroupBy(item => item.SeasonId).Select(group => group.First()).Cast<VideoItem>().ToList();
            // Paging follows the server's rows, not the filtered list: a page whose
            // entries all lack season_id must not hide the pages after it.
            bool hasMore = rows.Count > 0 && (pages > 0
                ? page < Math.Min(pages, 50)
                : total > 0 && (long)page * size < Math.Min(total, 1000));
            return new MediaSearchPage { Items = seasons, HasMore = hasMore, Total = total };
        }

        private static VideoItem MapMediaItem(JToken item)
        {
            if (item == null || item.Type == JTokenType.Null) return null;
            string type = Str(item, "type");
            if (type != "media_bangumi" && type != "media_ft") return null;
            long seasonId = Number(item, "season_id");
            if (seasonId <= 0) seasonId = Number(item, "pgc_season_id");
            if (seasonId <= 0) return null;
            string title = PlainText(Str(item, "title"));
            if (title.Length == 0) title = PlainText(Str(item, "org_title"));
            if (title.Length == 0) return null;

            // The website SSR variant omits areas/styles/media_score/pubtime.
            // Every display field must degrade without assuming them.
            string areas = PlainText(Str(item, "areas"));
            string styles = PlainText(Str(item, "styles"));
            string owner = string.Join(" / ", new[] { areas, styles }.Where(s => s.Length > 0));
            string typeName = PlainText(Str(item, "season_type_name"));
            long episodes = Number(item, "ep_size");

            double rating = 0;
            var score = item["media_score"];
            if (score != null && score.Type == JTokenType.Object)
            {
                double parsed;
                if (double.TryParse(Str(score, "score"), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                    rating = parsed;
            }
            string play = rating > 0
                ? "评分 " + rating.ToString("0.#", CultureInfo.InvariantCulture)
                : PlainText(Str(item, "fix_pubtime_str"));
            if (play.Length == 0)
            {
                long published = Number(item, "pubtime");
                play = published > 0 ? FormatDate(published) : typeName;
            }
            string duration = episodes > 0 ? typeName + " · " + Invariant(episodes) + "集" : typeName;

            // AccountLibraryItem is already routed by Video_ItemClick and the
            // gamepad handler into ShowEpisodeChoicesAsync via IsSeason.
            return new AccountLibraryItem
            {
                Key = "season:" + Invariant(seasonId),
                IsSeason = true,
                SeasonId = seasonId,
                Title = title,
                CoverUrl = ImageUrl(Str(item, "cover")),
                Owner = owner,
                PlayText = play,
                DurationText = duration,
                Description = "season:" + Invariant(seasonId)
            };
        }
    }
}
