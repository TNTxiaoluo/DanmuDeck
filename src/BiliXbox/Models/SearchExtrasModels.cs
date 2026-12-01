using System;
using System.Collections.Generic;

namespace BiliXbox.Models
{
    // Video search sort and filters (search/type order, duration, pubtime_*).
    public sealed class VideoSearchFilter
    {
        public static readonly VideoSearchFilter Default = new VideoSearchFilter("totalrank", 0, 0);

        public VideoSearchFilter(string order, int duration, int publishedDays)
        {
            Order = string.IsNullOrEmpty(order) ? "totalrank" : order;
            Duration = Math.Max(0, Math.Min(4, duration));
            PublishedDays = Math.Max(0, publishedDays);
        }

        public string Order { get; }
        // 0 all, 1 under 10 min, 2 10–30 min, 3 30–60 min, 4 over 60 min.
        public int Duration { get; }
        // 0 any time, otherwise only videos published within this many days.
        public int PublishedDays { get; }
        public bool IsDefault => Order == "totalrank" && Duration == 0 && PublishedDays == 0;
        public string Key => Order + "|" + Duration + "|" + PublishedDays;

        public VideoSearchFilter With(string order = null, int? duration = null, int? publishedDays = null)
            => new VideoSearchFilter(order ?? Order, duration ?? Duration, publishedDays ?? PublishedDays);
    }

    // A 专栏 / 图文 search result shown on the ordinary result grid.
    public sealed class ArticleItem : VideoItem
    {
        public long ArticleId { get; set; }
    }

    public sealed class ArticleBlock
    {
        public string Text { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        public bool IsHeading { get; set; }
    }

    public sealed class ArticleDetail
    {
        public long Id { get; set; }
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Meta { get; set; } = "";
        public IReadOnlyList<ArticleBlock> Blocks { get; set; } = Array.Empty<ArticleBlock>();
    }
}
