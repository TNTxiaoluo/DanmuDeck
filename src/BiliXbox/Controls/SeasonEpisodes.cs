using System;
using System.Collections.Generic;
using System.Linq;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Storage;

namespace BiliXbox.Controls
{
    // Bangumi / film episode lists: one global 正序 / 倒序 choice, and the
    // episode to continue (the account's progress first, this console's
    // record otherwise).
    internal static class SeasonEpisodes
    {
        private const string OrderKey = "episodesDescending";
        internal const string ResumeKeyPrefix = "resume:";

        public static bool Descending
        {
            get { try { return ApplicationData.Current.LocalSettings.Values[OrderKey] as bool? ?? false; } catch (Exception) { return false; } }
            set { try { ApplicationData.Current.LocalSettings.Values[OrderKey] = value; } catch (Exception) { } }
        }

        public static IEnumerable<T> InOrder<T>(IEnumerable<T> items) => Descending ? items.Reverse() : items;

        public static AccountLibraryItem Resume(AccountSeasonDetail season, out double seconds)
        {
            seconds = 0;
            if (season == null) return null;
            AccountLibraryItem episode = null;
            if (season.ResumeEpisodeId > 0)
            {
                episode = season.Episodes.FirstOrDefault(item => item.EpisodeId == season.ResumeEpisodeId);
                if (episode != null) seconds = season.ResumeSeconds;
            }
            long local; double localSeconds;
            if (episode == null && SeasonProgressStore.TryGet(season.SeasonId, out local, out localSeconds))
            {
                episode = season.Episodes.FirstOrDefault(item => item.EpisodeId == local);
                if (episode != null) seconds = localSeconds;
            }
            if (episode == null || !episode.IsPlayable) { seconds = 0; return null; }
            return episode;
        }

        public static string ResumeLabel(AccountSeasonDetail season, AccountLibraryItem episode, double seconds)
        {
            int index = season.Episodes.ToList().FindIndex(item => item.EpisodeId == episode.EpisodeId);
            string label = "继续观看 第 " + (index + 1) + " 集";
            if (seconds >= 5) label += " " + MediaTimeFormatter.Format(seconds);
            return label;
        }

        // The account library's episode page: a 继续观看 card first, then the
        // episodes in the chosen order. Returns the list to show.
        public static IReadOnlyList<AccountLibraryItem> LibraryList(AccountSeasonDetail season)
        {
            var list = new List<AccountLibraryItem>();
            double seconds;
            var resume = Resume(season, out seconds);
            if (resume != null)
            {
                resume.ProgressSeconds = (long)Math.Floor(seconds);
                list.Add(new AccountLibraryItem
                {
                    Key = ResumeKeyPrefix + resume.EpisodeId, Bvid = resume.Bvid, Aid = resume.Aid, Cid = resume.Cid, Page = resume.Page,
                    IsSeason = resume.IsSeason, SeasonId = resume.SeasonId, EpisodeId = resume.EpisodeId,
                    Title = "▶ " + ResumeLabel(season, resume, seconds), Owner = resume.Title, CoverUrl = resume.CoverUrl,
                    DurationText = resume.DurationText, BadgeText = resume.BadgeText, ProgressSeconds = resume.ProgressSeconds,
                    IsPlayable = true
                });
            }
            list.AddRange(InOrder(season.Episodes));
            return list;
        }
    }
}
