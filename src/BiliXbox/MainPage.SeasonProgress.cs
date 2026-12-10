using System;
using System.Collections.Generic;
using System.Linq;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Media.Playback;

namespace BiliXbox
{
    // Bangumi / film: remember the episode watched last (account progress
    // first, this console's record otherwise) and list episodes in either
    // order. The order is one global choice, kept in LocalSettings.
    public sealed partial class MainPage
    {
        private DateTimeOffset _seasonProgressSavedAt;
        private bool _episodesDescending => SeasonEpisodes.Descending;

        private void InitializeSeasonProgress() { }

        private static IEnumerable<T> InEpisodeOrder<T>(IEnumerable<T> items) => SeasonEpisodes.InOrder(items);

        private void ToggleEpisodeOrder()
        {
            SeasonEpisodes.Descending = !SeasonEpisodes.Descending;
            SetStatus(SeasonEpisodes.Descending ? "选集倒序：最新的一集在前" : "选集正序：第一集在前");
        }

        private string EpisodeOrderLabel => SeasonEpisodes.Descending ? "排序：倒序" : "排序：正序";

        private static AccountLibraryItem SeasonResume(AccountSeasonDetail season, out double seconds) => SeasonEpisodes.Resume(season, out seconds);

        private static string ResumeLabel(AccountSeasonDetail season, AccountLibraryItem episode, double seconds)
            => SeasonEpisodes.ResumeLabel(season, episode, seconds) + (string.IsNullOrWhiteSpace(episode.Title) ? "" : " · " + episode.Title);

        // Called from the playback clock: records the playing episode every
        // few seconds. Close to the end, the next episode becomes the one to
        // continue from.
        private void RecordSeasonProgress(MediaPlaybackSession session, double duration, bool playing)
        {
            var episode = _playingEpisodeItem;
            if (episode == null || episode.SeasonId <= 0 || episode.EpisodeId <= 0 || !playing || _playbackIsPreview) return;
            var now = DateTimeOffset.UtcNow;
            if (now - _seasonProgressSavedAt < TimeSpan.FromSeconds(5)) return;
            _seasonProgressSavedAt = now;
            double position = session.Position.TotalSeconds;
            if (duration > 60 && position >= duration - 15)
            {
                var list = _playingSeason?.SeasonId == episode.SeasonId ? _playingSeason.Episodes : _episodeChoices;
                int index = list?.ToList().FindIndex(item => item.EpisodeId == episode.EpisodeId) ?? -1;
                var next = index >= 0 && index + 1 < list.Count ? list[index + 1] : null;
                if (next != null && next.IsPlayable) { SeasonProgressStore.Record(episode.SeasonId, next.EpisodeId, 0); return; }
            }
            SeasonProgressStore.Record(episode.SeasonId, episode.EpisodeId, position);
        }
    }
}
