using System;
using System.Collections.Generic;

namespace BiliXbox.Models
{
    public sealed class AccountLibraryItem : VideoItem
    {
        public string Key { get; set; } = "";
        public bool IsSeason { get; set; }
        public long SeasonId { get; set; }
        public long EpisodeId { get; set; }
        public long Cid { get; set; }
        // > 0: a watched live room (播放历史), opened in the live player.
        public long RoomId { get; set; }
        public int Page { get; set; } = 1;
        // -1 is the service's completed marker; it must not become a seek time.
        public long ProgressSeconds { get; set; }
        public string BadgeText { get; set; } = "";
        public bool IsPlayable { get; set; } = true;
        public string UnavailableReason { get; set; } = "";
    }

    public sealed class AccountLibraryPage
    {
        public IReadOnlyList<AccountLibraryItem> Items { get; set; } = Array.Empty<AccountLibraryItem>();
        public bool HasMore { get; set; }
        public string NextCursor { get; set; } = "";
        public int NextPage { get; set; }
        public long Total { get; set; }
        public string Notice { get; set; } = "";
    }

    public sealed class FavoriteFolder
    {
        public long Id { get; set; }
        public string Title { get; set; } = "";
        public long Count { get; set; }
    }

    public sealed class AccountSeasonDetail
    {
        public long SeasonId { get; set; }
        public string Title { get; set; } = "";
        public string CoverUrl { get; set; } = "";
        public IReadOnlyList<AccountLibraryItem> Episodes { get; set; } = Array.Empty<AccountLibraryItem>();
        public string Notice { get; set; } = "";
        // Paid films/seasons: price in yuan from payment.price ("" when free or unknown).
        public string PaymentPrice { get; set; } = "";
        public string PaymentVipPrice { get; set; } = "";
        public bool PaymentAllowsBCoins { get; set; } = true;
        // Introduction shown in the player's 简介 page.
        public string SeasonTitle { get; set; } = "";
        public string Evaluate { get; set; } = "";
        public string RatingText { get; set; } = "";
        public string PublishText { get; set; } = "";
        public string AreaText { get; set; } = "";
        public IReadOnlyList<string> Styles { get; set; } = Array.Empty<string>();
        public long? Views { get; set; }
        public long? Danmakus { get; set; }
        // Other seasons of the same series (第一季 / 第二季 / 剧场版…), this one included.
        public IReadOnlyList<AccountLibraryItem> Seasons { get; set; } = Array.Empty<AccountLibraryItem>();
        // The signed-in account's last episode in this season (user_status.progress).
        public long ResumeEpisodeId { get; set; }
        public double ResumeSeconds { get; set; }
    }
}
