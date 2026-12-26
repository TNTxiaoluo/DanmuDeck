using System;
using System.Collections.Generic;
using System.Linq;
using BiliXbox.Models;

namespace BiliXbox.Controls
{
    public enum LibraryPlaylistKind { Favorites, WatchLater }

    // A favorites folder or 稍后再看 opened from 个人中心 acts as a play queue:
    // the loaded pages in service order, extended page by page when needed.
    public sealed class LibraryPlaylist
    {
        private readonly List<AccountLibraryItem> _items = new List<AccountLibraryItem>();
        private readonly HashSet<string> _finished = new HashSet<string>(StringComparer.Ordinal);

        public LibraryPlaylist(LibraryPlaylistKind kind, long folderId, string title, long accountMid, IEnumerable<AccountLibraryPage> pages)
        {
            Kind = kind; FolderId = folderId; Title = title ?? ""; AccountMid = accountMid;
            foreach (var page in pages ?? Enumerable.Empty<AccountLibraryPage>()) Append(page);
        }

        public LibraryPlaylistKind Kind { get; }
        public long FolderId { get; }
        public string Title { get; }
        public long AccountMid { get; }
        public bool HasMore { get; private set; }
        public int NextPage { get; private set; }
        public long Total { get; private set; }
        public IReadOnlyList<AccountLibraryItem> Items => _items;
        public string Key => Kind == LibraryPlaylistKind.WatchLater ? "watchlater" : "fav:" + FolderId;
        public string Label => Kind == LibraryPlaylistKind.WatchLater ? "稍后再看" : "收藏夹";

        public void Append(AccountLibraryPage page)
        {
            if (page == null) return;
            foreach (var item in page.Items ?? Array.Empty<AccountLibraryItem>())
                if (item != null && !_items.Any(existing => existing.Key == item.Key && existing.Bvid == item.Bvid)) _items.Add(item);
            HasMore = page.HasMore && page.NextPage > 0;
            NextPage = page.NextPage;
            Total = Math.Max(page.Total, _items.Count);
        }

        public static bool Playable(AccountLibraryItem item)
            => item != null && item.IsPlayable && item.EpisodeId <= 0 && !string.IsNullOrWhiteSpace(item.Bvid);

        public int IndexOf(string bvid) => string.IsNullOrEmpty(bvid) ? -1 : _items.FindIndex(item => item.Bvid == bvid);
        public bool Contains(string bvid) => IndexOf(bvid) >= 0;
        public AccountLibraryItem Find(string bvid) { int index = IndexOf(bvid); return index < 0 ? null : _items[index]; }
        public bool IsFinished(string bvid) => bvid != null && _finished.Contains(bvid);
        public void MarkFinished(string bvid) { if (!string.IsNullOrEmpty(bvid)) _finished.Add(bvid); }

        // Queue order: playable entries that are not finished; the playing one always stays.
        public List<string> Order(string current)
            => _items.Where(item => Playable(item) && (item.Bvid == current || !_finished.Contains(item.Bvid)))
                .Select(item => item.Bvid).Distinct(StringComparer.Ordinal).ToList();

        // Rows of the player's list page; the playing video expands into its 分 P.
        public List<CollectionEpisode> BuildEntries(VideoDetail video)
        {
            var result = new List<CollectionEpisode>();
            string current = video?.Bvid;
            foreach (var bvid in Order(current))
            {
                var item = Find(bvid);
                if (bvid == current && PlaybackEpisodeList.HasParts(video)) { result.AddRange(PlaybackEpisodeList.Parts(video)); continue; }
                result.Add(new CollectionEpisode
                {
                    Bvid = item.Bvid, Aid = item.Aid, Cid = item.Cid, Title = item.Title, CoverUrl = item.CoverUrl,
                    Owner = item.Owner, OwnerMid = item.OwnerMid, OwnerAvatarUrl = item.OwnerAvatarUrl,
                    PlayText = item.PlayText, DurationText = item.DurationText
                });
            }
            return result;
        }
    }

    // Sequential or shuffled order for list playback (合集 / 收藏夹 / 稍后再看).
    // A shuffle round never repeats an entry; the playing entry never changes
    // when the mode switches; a new round starts when every entry was played.
    // Close neighbours wait until nothing further away is left, so a shuffled
    // list never looks like it simply plays the next entry.
    public sealed class PlaylistOrder
    {
        private const int NeighbourDistance = 3;
        private readonly Random _random;
        private readonly HashSet<string> _played = new HashSet<string>(StringComparer.Ordinal);
        private string _key, _pickFor, _pick;

        public PlaylistOrder(Random random = null) { _random = random ?? new Random(); }

        public bool Shuffle { get; set; }

        // wrap (列表循环): after the last entry comes the first again, and a
        // finished shuffle round is shuffled anew. Without it the list ends.
        public string Next(string key, IReadOnlyList<string> order, string current, bool wrap = false)
        {
            if (order == null || order.Count == 0 || string.IsNullOrEmpty(current)) return null;
            if (!Shuffle)
            {
                int index = IndexOf(order, current);
                if (index >= 0 && index + 1 < order.Count) return order[index + 1];
                return wrap && index >= 0 && order.Count > 1 ? order[0] : null;
            }
            if (IndexOf(order, current) < 0) return null;
            if (_key != key) { _key = key; _played.Clear(); _pickFor = _pick = null; }
            _played.Add(current);
            if (_pickFor == current && _pick != null && !_played.Contains(_pick) && IndexOf(order, _pick) >= 0) return _pick;
            var candidates = order.Where(bvid => bvid != current && !_played.Contains(bvid)).Distinct(StringComparer.Ordinal).ToList();
            if (candidates.Count == 0)
            {
                if (!wrap) { _pickFor = _pick = null; return null; }
                _played.Clear(); _played.Add(current);
                candidates = order.Where(bvid => bvid != current).Distinct(StringComparer.Ordinal).ToList();
            }
            if (candidates.Count == 0) { _pickFor = _pick = null; return null; }
            int position = IndexOf(order, current);
            var distant = candidates.Where(bvid => Math.Abs(IndexOf(order, bvid) - position) > NeighbourDistance).ToList();
            if (distant.Count > 0) candidates = distant;
            _pickFor = current; _pick = candidates[_random.Next(candidates.Count)];
            return _pick;
        }

        // Entries left in this shuffle round (excluding the playing one).
        public bool RoundExhausted(string key, IReadOnlyList<string> order, string current)
            => Shuffle && _key == key && order.All(bvid => bvid == current || _played.Contains(bvid));

        private static int IndexOf(IReadOnlyList<string> order, string bvid)
        {
            for (int index = 0; index < order.Count; ++index) if (order[index] == bvid) return index;
            return -1;
        }
    }
}
