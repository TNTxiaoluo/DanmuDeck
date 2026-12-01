using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Models;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media.Imaging;

namespace BiliXbox
{
    // Bangumi / film playback in the pull-down panel: the 选集 page (other
    // seasons first, then this season's episodes), the season introduction
    // with its cover, and series recommendations.
    public sealed partial class MainPage
    {
        private AccountSeasonDetail _playingSeason, _pausedSeason;
        private long _seasonLoadEpisode;

        private async Task EnsurePlayingSeasonAsync()
        {
            var episode = _playingEpisodeItem;
            if (episode == null || episode.EpisodeId <= 0) return;
            if (_playingSeason != null && _playingSeason.Episodes.Any(item => item.EpisodeId == episode.EpisodeId)) return;
            if (_seasonLoadEpisode == episode.EpisodeId) return;
            _seasonLoadEpisode = episode.EpisodeId;
            var watch = _watchCts;
            try
            {
                var season = await _api.GetPublicSeasonDetailAsync(episode.SeasonId, episode.EpisodeId, watch?.Token ?? default(System.Threading.CancellationToken));
                if (_disposed || episode != _playingEpisodeItem || watch != _watchCts) return;
                _playingSeason = _pausedSeason = season;
                _episodeChoices = season.Episodes;
                if (_pausedRecommendationsVisible) RefreshPausedSeasonPanel(false);
            }
            catch (Exception) { /* The panel keeps working without the season list. */ }
            finally { if (_seasonLoadEpisode == episode.EpisodeId) _seasonLoadEpisode = 0; }
        }

        private void ResetPlayingSeason()
        {
            if (_playingEpisodeItem != null && _playingSeason != null && _playingSeason.SeasonId == _playingEpisodeItem.SeasonId) { _pausedSeason = _playingSeason; return; }
            _playingSeason = _pausedSeason = null;
        }

        private void RefreshPausedSeasonPanel(bool focus)
        {
            int tab = _pausedTab;
            PreparePausedCollection();
            if (tab == PausedCollectionTab || (focus && _pausedHasCollection)) ShowPausedTab(PausedCollectionTab, focus);
            else StylePausedTabs();
        }

        private static List<CollectionEpisode> SeasonEntries(AccountSeasonDetail season)
        {
            var list = new List<CollectionEpisode>();
            if (season == null) return list;
            if (season.Seasons.Count > 1)
                foreach (var item in season.Seasons)
                    list.Add(new CollectionEpisode
                    {
                        SeasonCardId = item.SeasonId, Bvid = "", Title = item.Title, CoverUrl = item.CoverUrl,
                        Owner = item.SeasonId == season.SeasonId ? "正在查看此季" : "切换到此季",
                        DurationText = item.DurationText
                    });
            foreach (var episode in season.Episodes)
                list.Add(new CollectionEpisode
                {
                    Episode = episode, Bvid = episode.Bvid, Aid = episode.Aid, Cid = episode.Cid, Title = episode.Title,
                    CoverUrl = episode.CoverUrl, DurationText = episode.DurationText,
                    Owner = episode.IsPlayable ? episode.BadgeText : "暂不可播放"
                });
            return list;
        }

        private int CurrentSeasonEntryIndex()
        {
            var entries = _pausedEpisodes;
            if (entries == null || entries.Count == 0) return -1;
            long playing = _playingEpisodeItem?.EpisodeId ?? 0;
            int index = entries.FindIndex(item => item.Episode != null && item.Episode.EpisodeId == playing);
            if (index >= 0) return index;
            index = entries.FindIndex(item => item.Episode != null);
            return index >= 0 ? index : entries.FindIndex(item => item.SeasonCardId == _pausedSeason?.SeasonId);
        }

        private string SeasonHeading()
        {
            var season = _pausedSeason;
            if (season == null) return "选集";
            string name = season.SeasonTitle.Length > 0 ? season.SeasonTitle : season.Title;
            int position = season.Episodes.ToList().FindIndex(item => item.EpisodeId == _playingEpisodeItem?.EpisodeId);
            return name + (position >= 0 ? " · 正在看第 " + (position + 1) + " / " + season.Episodes.Count + " 集"
                : " · 共 " + season.Episodes.Count + " 集") + (season.Seasons.Count > 1 ? " · 前面的卡片可切换其他季" : "");
        }

        private async Task ShowPausedSeasonAsync(long seasonId)
        {
            if (_pausedSeason?.SeasonId == seasonId) return;
            var watch = _watchCts;
            PausedCollectionTitle.Text = "正在读取这一季的选集…";
            try
            {
                var season = await _api.GetPublicSeasonDetailAsync(seasonId, 0, watch?.Token ?? default(System.Threading.CancellationToken));
                if (_disposed || watch != _watchCts || !_pausedRecommendationsVisible || _playingEpisodeItem == null) return;
                _pausedSeason = season;
                RefreshPausedSeasonPanel(true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (_pausedRecommendationsVisible) PausedCollectionTitle.Text = "这一季读取失败：" + Friendly(ex); }
        }

        private async Task PlaySeasonFirstEpisodeAsync(AccountLibraryItem series)
        {
            try
            {
                var season = await _api.GetPublicSeasonDetailAsync(series.SeasonId, 0, _watchCts?.Token ?? default(System.Threading.CancellationToken));
                var first = season.Episodes.FirstOrDefault(item => item.IsPlayable);
                if (first == null) { SetStatus("这部作品暂时没有可播放的分集。"); return; }
                _episodeChoices = season.Episodes;
                _playingSeason = _pausedSeason = season;
                _videoReturnsToCreator = _videoReturnsToLibrary = false;
                await PlaySelectedEpisodeAsync(first);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!_disposed) SetStatus("打开推荐失败：" + Friendly(ex)); }
        }

        // Bangumi / film episodes carry no description of their own; show the
        // season's introduction, rating, styles and cover instead.
        private void ApplySeasonIntro()
        {
            var season = _playingSeason;
            bool show = _playingEpisodeItem != null && season != null;
            PausedSeasonCover.Visibility = show && season.CoverUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!show)
            {
                if (_playingEpisodeItem != null) _ = EnsurePlayingSeasonAsync();
                return;
            }
            if (PausedSeasonCover.Visibility == Visibility.Visible && (PausedSeasonCover.Tag as string) != season.CoverUrl)
            {
                PausedSeasonCover.Tag = season.CoverUrl;
                PausedSeasonCover.Source = new BitmapImage(new Uri(season.CoverUrl)) { DecodePixelHeight = 480 };
            }
            string name = season.SeasonTitle.Length > 0 && season.SeasonTitle != season.Title ? season.Title + " · " + season.SeasonTitle : season.Title;
            PausedIntroTitle.Text = name + " · " + (_playingEpisodeItem.Title ?? "");
            if (season.Views.HasValue) PausedViewCount.Text = IntroCount(season.Views.Value);
            if (season.Danmakus.HasValue) PausedDanmakuCount.Text = IntroCount(season.Danmakus.Value);
            PausedPublishTime.Text = string.Join("  ·  ", new[] { season.RatingText, season.PublishText }.Where(text => !string.IsNullOrWhiteSpace(text)));
            PausedBvid.Text = string.Join("  ·  ", new[] { season.AreaText, string.Join(" / ", season.Styles) }.Where(text => !string.IsNullOrWhiteSpace(text)));
            PausedDescription.Text = season.Evaluate.Length > 0 ? season.Evaluate : "（暂无简介）";
        }
    }
}
