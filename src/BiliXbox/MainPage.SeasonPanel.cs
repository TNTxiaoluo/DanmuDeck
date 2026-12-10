using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Models;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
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
        // 选集 page rows: season order as the website lists it (第一季 on top).
        private readonly List<GridView> _seasonGrids = new List<GridView>();
        private readonly List<long> _seasonRowIds = new List<long>();
        private readonly Dictionary<long, AccountSeasonDetail> _seasonCache = new Dictionary<long, AccountSeasonDetail>();
        private int _seasonRow, _seasonCol, _seasonRowsVersion;

        private bool BuildSeasonRows()
        {
            int version = ++_seasonRowsVersion;
            foreach (var grid in _seasonGrids) grid.ItemClick -= SeasonRow_ItemClick;
            _seasonGrids.Clear(); _seasonRowIds.Clear(); PausedSeasonRows.Children.Clear();
            var playing = _playingSeason;
            if (playing == null) { _ = EnsurePlayingSeasonAsync(); return false; }
            _seasonCache[playing.SeasonId] = playing;
            var seasons = playing.Seasons.Count > 1 ? playing.Seasons.Select(item => item.SeasonId).ToList() : new List<long> { playing.SeasonId };
            if (!seasons.Contains(playing.SeasonId)) seasons.Insert(0, playing.SeasonId);
            _seasonRow = 0; _seasonCol = 0;
            foreach (long id in seasons)
            {
                var info = playing.Seasons.FirstOrDefault(item => item.SeasonId == id);
                string name = info?.Title ?? (playing.SeasonTitle.Length > 0 ? playing.SeasonTitle : playing.Title);
                bool current = id == playing.SeasonId;
                PausedSeasonRows.Children.Add(new TextBlock { Text = name + (current ? " · 正在看" : ""), FontSize = 18,
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = PausedCollectionTitle.Foreground, Margin = new Thickness(8, 6, 0, 0) });
                var grid = new GridView
                {
                    Height = 218, Padding = new Thickness(8, 0, 8, 0), SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
                    ItemsPanel = PausedCollectionGrid.ItemsPanel, ItemTemplate = PausedCollectionGrid.ItemTemplate,
                    ItemContainerStyle = PausedCollectionGrid.ItemContainerStyle
                };
                ScrollViewer.SetHorizontalScrollMode(grid, ScrollMode.Enabled); ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Hidden);
                ScrollViewer.SetVerticalScrollMode(grid, ScrollMode.Disabled); ScrollViewer.SetVerticalScrollBarVisibility(grid, ScrollBarVisibility.Disabled);
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(grid, name + " 选集");
                grid.ItemClick += SeasonRow_ItemClick;
                Controls.TvFocusEffects.AttachCardFocus(grid);
                PausedSeasonRows.Children.Add(grid);
                _seasonGrids.Add(grid); _seasonRowIds.Add(id);
                AccountSeasonDetail detail;
                if (_seasonCache.TryGetValue(id, out detail)) FillSeasonRow(grid, detail);
                if (current)
                {
                    _seasonRow = _seasonGrids.Count - 1;
                    _seasonCol = Math.Max(0, InEpisodeOrder(playing.Episodes).ToList().FindIndex(item => item.EpisodeId == _playingEpisodeItem?.EpisodeId));
                }
            }
            _ = LoadSeasonRowsAsync(version);
            return true;
        }

        // Keep the whole focused row, its season title included, inside the
        // scroller; the platform's bring-into-view left the last row cut off.
        private void ScrollSeasonRowIntoView(int row)
        {
            if (row < 0 || row >= _seasonGrids.Count) return;
            try
            {
                PausedSeasonScroll.UpdateLayout();
                var grid = _seasonGrids[row];
                int headerIndex = PausedSeasonRows.Children.IndexOf(grid) - 1;
                var top = headerIndex >= 0 ? (FrameworkElement)PausedSeasonRows.Children[headerIndex] : grid;
                double y = top.TransformToVisual(PausedSeasonRows).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double bottom = grid.TransformToVisual(PausedSeasonRows).TransformPoint(new Windows.Foundation.Point(0, grid.ActualHeight)).Y;
                double viewport = PausedSeasonScroll.ViewportHeight, offset = PausedSeasonScroll.VerticalOffset;
                double target = offset;
                if (y < offset) target = y;
                else if (bottom > offset + viewport) target = Math.Min(y, bottom - viewport);
                if (Math.Abs(target - offset) > 1) PausedSeasonScroll.ChangeView(null, Math.Max(0, target), null, false);
            }
            catch (Exception) { /* Layout may be changing while the panel closes. */ }
        }

        private void FillSeasonRow(GridView grid, AccountSeasonDetail season)
        {
            grid.Items.Clear();
            foreach (var entry in SeasonEntries(season)) grid.Items.Add(entry);
        }

        // Other seasons load one after another so the panel never bursts requests.
        private async Task LoadSeasonRowsAsync(int version)
        {
            var watch = _watchCts;
            for (int row = 0; row < _seasonRowIds.Count; ++row)
            {
                if (version != _seasonRowsVersion || watch != _watchCts || _disposed) return;
                long id = _seasonRowIds[row];
                if (_seasonCache.ContainsKey(id)) continue;
                try
                {
                    var season = await _api.GetPublicSeasonDetailAsync(id, 0, watch?.Token ?? default(System.Threading.CancellationToken));
                    _seasonCache[id] = season;
                    if (version == _seasonRowsVersion && row < _seasonGrids.Count) FillSeasonRow(_seasonGrids[row], season);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception) { /* That season's row stays empty; the others still load. */ }
            }
        }

        // Moves along a row, or to the nearest loaded row above/below
        // (step -1 / +1). Returns false when there is no such cell.
        private bool FocusSeasonCell(int row, int column, int step)
        {
            while (row >= 0 && row < _seasonGrids.Count && _seasonGrids[row].Items.Count == 0 && step != 0) row += step;
            if (row < 0 || row >= _seasonGrids.Count || _seasonGrids[row].Items.Count == 0) return false;
            var grid = _seasonGrids[row];
            FocusPausedGridItem(grid, Math.Max(0, Math.Min(grid.Items.Count - 1, column)));
            return true;
        }

        private async void SeasonRow_ItemClick(object sender, ItemClickEventArgs args)
        {
            if (IgnorePlayerClick() || !(sender is GridView grid)) return;
            int row = _seasonGrids.IndexOf(grid);
            if (row >= 0) await OpenSeasonCellAsync(row, grid.Items.IndexOf(args.ClickedItem));
        }

        private async Task OpenSeasonCellAsync(int row, int column)
        {
            if (!_pausedRecommendationsVisible || row < 0 || row >= _seasonGrids.Count) return;
            var grid = _seasonGrids[row];
            if (column < 0 || column >= grid.Items.Count) return;
            var episode = (grid.Items[column] as CollectionEpisode)?.Episode as AccountLibraryItem;
            if (episode == null) return;
            if (episode.EpisodeId == _playingEpisodeItem?.EpisodeId)
            {
                ClosePausedRecommendations();
                if (!_wantsPlayback) PlayPause_Click(PlayPauseButton, new RoutedEventArgs());
                return;
            }
            if (!episode.IsPlayable) { SetStatus(episode.UnavailableReason); return; }
            AccountSeasonDetail season;
            if (_seasonCache.TryGetValue(_seasonRowIds[row], out season)) _episodeChoices = season.Episodes;
            ClosePausedRecommendations(false, true);
            await PlaySelectedEpisodeAsync(episode);
        }

        private async Task EnsurePlayingSeasonAsync()
        {
            var episode = _playingEpisodeItem;
            if (episode == null || episode.EpisodeId <= 0) return;
            if (_playingSeason != null && _playingSeason.Episodes.Any(item => item.EpisodeId == episode.EpisodeId)) return;
            var cached = _seasonCache.Values.FirstOrDefault(item => item.Episodes.Any(entry => entry.EpisodeId == episode.EpisodeId));
            if (cached != null && cached.Seasons.Count > 0)
            {
                _playingSeason = _pausedSeason = cached; _episodeChoices = cached.Episodes;
                if (_pausedRecommendationsVisible) RefreshPausedSeasonPanel(false);
                return;
            }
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

        private List<CollectionEpisode> SeasonEntries(AccountSeasonDetail season)
        {
            var list = new List<CollectionEpisode>();
            if (season == null) return list;
            foreach (var episode in InEpisodeOrder(season.Episodes))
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
            int index = entries.FindIndex(item => (item.Episode as AccountLibraryItem)?.EpisodeId == playing);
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
                : " · 共 " + season.Episodes.Count + " 集") + (season.Seasons.Count > 1 ? " · 共 " + season.Seasons.Count + " 季，↑↓ 切换季，←→ 选集" : "");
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
                double seconds;
                var resume = SeasonResume(season, out seconds);
                var first = resume ?? season.Episodes.FirstOrDefault(item => item.IsPlayable);
                if (first == null) { SetStatus("这部作品暂时没有可播放的分集。"); return; }
                _episodeChoices = season.Episodes;
                _playingSeason = _pausedSeason = season;
                _videoReturnsToCreator = _videoReturnsToLibrary = false;
                if (resume != null) SetStatus(ResumeLabel(season, resume, seconds));
                await PlaySelectedEpisodeAsync(first, TimeSpan.FromSeconds(resume != null ? seconds : 0));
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
