using System;
using System.Collections.Generic;
using System.Linq;
using BiliXbox.Models;

namespace BiliXbox.Controls
{
    // Entries of the player's 合集 / 分 P page. A multi-part video lists its
    // parts; inside a collection those parts replace the current episode so
    // the viewer can reach both the other parts and the other episodes.
    public static class PlaybackEpisodeList
    {
        public static bool InCollection(VideoDetail video)
            => video?.CollectionEpisodes?.Any(episode => episode.Bvid == video.Bvid) == true;

        public static bool HasParts(VideoDetail video) => (video?.Parts?.Count ?? 0) > 1;

        public static List<CollectionEpisode> Build(VideoDetail video)
        {
            var result = new List<CollectionEpisode>();
            if (video == null) return result;
            bool parts = HasParts(video);
            if (InCollection(video))
            {
                foreach (var episode in video.CollectionEpisodes)
                {
                    if (episode.Bvid == video.Bvid && parts) result.AddRange(PartEntries(video));
                    else result.Add(episode);
                }
            }
            else if (parts) result.AddRange(PartEntries(video));
            return result;
        }

        public static int CurrentIndex(IReadOnlyList<CollectionEpisode> entries, string bvid, long cid)
        {
            if (entries == null) return -1;
            int fallback = -1;
            for (int index = 0; index < entries.Count; ++index)
            {
                var entry = entries[index];
                if (entry.Bvid != bvid) continue;
                if (entry.Page == 0 || entry.Cid == cid) return index;
                if (fallback < 0) fallback = index;
            }
            return fallback;
        }

        private static IEnumerable<CollectionEpisode> PartEntries(VideoDetail video)
        {
            foreach (var part in video.Parts)
            {
                string title = string.IsNullOrWhiteSpace(part.Title) ? video.Title : part.Title;
                yield return new CollectionEpisode
                {
                    Bvid = video.Bvid, Aid = video.Aid, Cid = part.Cid, Page = Math.Max(1, part.Page),
                    Title = "P" + Math.Max(1, part.Page) + " · " + title, CoverUrl = video.CoverUrl,
                    Owner = video.Owner, OwnerMid = video.OwnerMid,
                    DurationText = part.DurationSeconds > 0 ? MediaTimeFormatter.Format(part.DurationSeconds) : ""
                };
            }
        }
    }
}
