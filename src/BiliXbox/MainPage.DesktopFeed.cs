using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;

namespace BiliXbox
{
    // Windows PC: a feed page always ends on a full row. When the service
    // returns a page that leaves the last row short, the first items of the
    // next page complete it, and that next page later starts after them.
    // Xbox pages are unchanged.
    public sealed partial class MainPage
    {
        private readonly Dictionary<string, int> _desktopFeedSkip = new Dictionary<string, int>();

        private static string DesktopFeedKey(FeedRequest request, int page)
            => request.Section + "|" + request.Mode + "|" + request.Keyword + "|" + page;

        private int DesktopFeedColumns()
        {
            double available = VideoGrid.ActualWidth - VideoGrid.Padding.Left - VideoGrid.Padding.Right;
            if (double.IsNaN(available) || available < 224) return 0;
            return Math.Max(1, (int)Math.Floor(available / 224));
        }

        private async Task<IReadOnlyList<VideoItem>> FillDesktopFeedRowsAsync(FeedRequest request, IReadOnlyList<VideoItem> items,
            bool hasMore, VideoSearchFilter filter, CancellationToken token)
        {
            if (!IsDesktop || items == null) return items;
            int skip;
            if (_desktopFeedSkip.TryGetValue(DesktopFeedKey(request, request.Page), out skip) && skip > 0)
                items = items.Skip(Math.Min(skip, items.Count)).ToList();
            int columns = DesktopFeedColumns();
            int missing = columns <= 1 ? 0 : (columns - items.Count % columns) % columns;
            if (missing == 0 || !hasMore || items.Count == 0) return items;
            IReadOnlyList<VideoItem> next;
            try { next = await FetchDesktopFeedPageAsync(request, request.Page + 1, filter, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return items; /* The short row stays; the page itself is fine. */ }
            var seen = new HashSet<string>(items.Select(item => item.Bvid + "|" + item.Title));
            var filled = items.ToList();
            int consumed = 0;
            foreach (var item in next)
            {
                if (filled.Count - items.Count >= missing) break;
                ++consumed;
                if (seen.Add(item.Bvid + "|" + item.Title)) filled.Add(item);
            }
            if (filled.Count - items.Count < missing) return items;
            _desktopFeedSkip[DesktopFeedKey(request, request.Page + 1)] = consumed;
            return filled;
        }

        private async Task<IReadOnlyList<VideoItem>> FetchDesktopFeedPageAsync(FeedRequest request, int page, VideoSearchFilter filter, CancellationToken token)
        {
            if (request.IsSearch)
            {
                if (request.Mode == FeedSearchMode.Anime || request.Mode == FeedSearchMode.Film)
                    return (await _api.SearchMediaAsync(request.Mode, request.Keyword, page, token)).Items;
                if (request.Mode == FeedSearchMode.Articles)
                    return (await _api.SearchArticlesAsync(request.Keyword, page, token)).Videos;
                return filter.IsDefault ? (await _api.SearchPageAsync(request.Keyword, page, token)).Videos
                    : (await _api.SearchFilteredVideosAsync(request.Keyword, filter, page, token)).Videos;
            }
            if (request.Section != HomeSection.Recommendations)
            {
                int region = request.Section == HomeSection.Animation ? 1 : request.Section == HomeSection.Film ? 181 : 0;
                return (region == 0 ? await _api.GetSectionVideosAsync(0, page, token)
                    : await _api.GetSeasonCatalogAsync(region == 181, page, token, region == 181 ? _filmCatalogType : 1)).Videos;
            }
            return (await _api.GetRecommendationsAsync(page, false, token)).Videos;
        }
    }
}
