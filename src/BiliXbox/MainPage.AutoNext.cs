using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI.Xaml;

namespace BiliXbox
{
    // Continuous playback beyond 分 P / 合集: a favorites folder or 稍后再看
    // opened from 个人中心 becomes a play queue, the optional "播完自动播放推荐视频"
    // plays the first related video, and list playback can be shuffled.
    // Five seconds before an automatic switch a notice appears at the
    // bottom left; B cancels it for the current video.
    public sealed partial class MainPage
    {
        private const double AutoNextNoticeSeconds = 5;
        private bool _autoPlayRecommended;
        private readonly PlaylistOrder _listOrder = new PlaylistOrder();
        private LibraryPlaylist _libraryPlaylist;
        private Task _libraryPlaylistLoading;
        private object _autoNextCancelledSource;
        private string _recommendationFor;
        private Task<VideoItem> _recommendationTask;

        private void InitializeAutoNext()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            _autoPlayRecommended = values["autoPlayRecommended"] as bool? == true;
            _listOrder.Shuffle = values["listShuffle"] as bool? == true;
        }

        private bool LibraryPlaylistActive => _libraryPlaylist != null && _videoReturnsToLibrary && _playingEpisodeItem == null
            && _video != null && _libraryPlaylist.AccountMid == CurrentAccountMid && _libraryPlaylist.Contains(_video.Bvid);

        // Captured when a video is opened from a favorites folder or 稍后再看.
        private void BeginLibraryPlaylist(AccountLibraryItem item)
        {
            var list = AccountLibrary.CurrentPlaylist();
            _libraryPlaylist = list != null && item != null && item.EpisodeId <= 0 && list.Contains(item.Bvid) ? list : null;
            _libraryPlaylistLoading = null;
        }

        private async Task OpenLibraryPlaylistItemAsync(AccountLibraryItem item)
        {
            _videoReturnsToCreator = false;
            _videoReturnsToLibrary = true;
            bool resume = _libraryPlaylist?.Kind == LibraryPlaylistKind.WatchLater && item.ProgressSeconds > 0;
            await OpenVideoAsync(item.Bvid, item.Title, new CreatorPlaybackBookmark
            {
                Bvid = item.Bvid, Title = item.Title, Cid = item.Cid, Quality = _preferredQuality, Playing = true,
                Position = resume ? TimeSpan.FromSeconds(Math.Min(604800, item.ProgressSeconds)) : TimeSpan.Zero
            });
        }

        private Task LoadMoreLibraryPlaylistAsync(LibraryPlaylist list, CancellationToken token)
        {
            if (_libraryPlaylistLoading != null && !_libraryPlaylistLoading.IsCompleted) return _libraryPlaylistLoading;
            return _libraryPlaylistLoading = LoadNextLibraryPageAsync(list, token);
        }

        private async Task LoadNextLibraryPageAsync(LibraryPlaylist list, CancellationToken token)
        {
            if (!list.HasMore) return;
            if (!_api.IsLoggedIn || CurrentAccountMid != list.AccountMid) throw new InvalidOperationException("登录账号已变更");
            var page = list.Kind == LibraryPlaylistKind.WatchLater
                ? await _api.GetWatchLaterAsync(list.NextPage, token)
                : await _api.GetFavoriteItemsAsync(list.FolderId, list.NextPage, token);
            token.ThrowIfCancellationRequested();
            if (CurrentAccountMid == list.AccountMid) list.Append(page);
        }

        private const int ShufflePreloadPages = 50;
        private Task _shufflePreload;
        private LibraryPlaylist _shufflePreloadList;
        private object _shufflePreloadSource;

        private bool ShufflePreloading(LibraryPlaylist list)
            => _listOrder.Shuffle && ReferenceEquals(list, _shufflePreloadList) && _shufflePreload != null && !_shufflePreload.IsCompleted;

        // 列表随机播放 draws from the whole list, not only from the opened page:
        // the remaining pages load in the background while the video plays.
        // One attempt per opened video; the next video continues after a failure.
        private void PreloadShuffleList()
        {
            var list = _libraryPlaylist; var source = _media.Source;
            if (!_listOrder.Shuffle || !ContinuesList || source == null || !LibraryPlaylistActive || !list.HasMore || ShufflePreloading(list)) return;
            if (ReferenceEquals(list, _shufflePreloadList) && ReferenceEquals(source, _shufflePreloadSource)) return;
            _shufflePreloadList = list; _shufflePreloadSource = source;
            _shufflePreload = LoadShuffleListAsync(list, _watchCts.Token);
        }

        private async Task LoadShuffleListAsync(LibraryPlaylist list, CancellationToken token)
        {
            try
            {
                for (int pages = 0; pages < ShufflePreloadPages && list.HasMore && _listOrder.Shuffle && ReferenceEquals(list, _libraryPlaylist); ++pages)
                {
                    await LoadMoreLibraryPlaylistAsync(list, token);
                    await Task.Delay(150, token);
                }
                Services.PlaybackDiagnosticsLog.Record("shuffle-list loaded=" + list.Items.Count + " total=" + list.Total + " more=" + list.HasMore);
            }
            catch (OperationCanceledException) { }
            // The loaded part stays usable.
            catch (Exception ex) { Services.PlaybackDiagnosticsLog.Record("shuffle-list-failed loaded=" + list.Items.Count + " " + ex.GetType().Name + ": " + ex.Message); }
        }

        // True when the loaded part of the queue ends before the next entry can be chosen.
        private bool LibraryPlaylistNeedsMore(LibraryPlaylist list, string current)
        {
            if (!list.HasMore) return false;
            var order = list.Order(current);
            return _listOrder.Shuffle ? _listOrder.RoundExhausted(list.Key, order, current) : order.IndexOf(current) == order.Count - 1;
        }

        private async Task<bool> TryAdvanceLibraryPlaylistAsync(object source)
        {
            var list = _libraryPlaylist; string current = _video?.Bvid;
            if (list == null || current == null) return false;
            if (ShufflePreloading(list))
            {
                // A video skipped to its end can finish before the list is complete.
                await Task.WhenAny(_shufflePreload, Task.Delay(3000));
                if (_media.Source != source || !_watching || !ReferenceEquals(list, _libraryPlaylist)) return true;
            }
            for (int pages = 0; pages < 50 && LibraryPlaylistNeedsMore(list, current); ++pages)
            {
                try { await LoadMoreLibraryPlaylistAsync(list, _watchCts.Token); }
                catch (OperationCanceledException) { return true; }
                catch (Exception ex) { SetStatus(list.Label + "后续内容未能加载：" + Friendly(ex)); return false; }
                if (_media.Source != source || !_watching || !ReferenceEquals(list, _libraryPlaylist)) return true;
            }
            var next = list.Find(_listOrder.Next(list.Key, list.Order(current), current, _endMode == VideoEndMode.ListLoop));
            if (next == null) return false;
            await OpenLibraryPlaylistItemAsync(next);
            return true;
        }

        private AccountLibraryItem PeekLibraryPlaylistNext(out bool pending)
        {
            var list = _libraryPlaylist; string current = _video.Bvid;
            pending = ShufflePreloading(list) || LibraryPlaylistNeedsMore(list, current);
            return pending ? null : list.Find(_listOrder.Next(list.Key, list.Order(current), current, _endMode == VideoEndMode.ListLoop));
        }

        // 稍后再看: a video that played to its end (last 分 P) leaves the list.
        private void NoteVideoFinished()
        {
            // A looping video has not been watched through yet.
            if (_endMode == VideoEndMode.Loop || !LibraryPlaylistActive || _libraryPlaylist.Kind != LibraryPlaylistKind.WatchLater) return;
            int part = _video.Parts.ToList().FindIndex(entry => entry.Cid == _currentCid);
            if (part >= 0 && part + 1 < _video.Parts.Count) return;
            var list = _libraryPlaylist; var item = list.Find(_video.Bvid);
            if (item == null || list.IsFinished(item.Bvid)) return;
            list.MarkFinished(item.Bvid);
            AccountLibrary.InvalidateWatchLater();
            _ = RemoveFinishedWatchLaterAsync(item);
        }

        private async Task RemoveFinishedWatchLaterAsync(AccountLibraryItem item)
        {
            // Never interrupts playback; on failure the entry stays removed locally only.
            try { if (item.Aid > 0) await _api.DeleteWatchLaterAsync(item.Aid, CancellationToken.None); }
            catch (Exception ex) { Services.PlaybackDiagnosticsLog.Record("watchlater-remove-failed aid=" + item.Aid + " " + ex.GetType().Name + ": " + ex.Message); }
        }

        private bool RecommendationApplies => _autoPlayRecommended && _endMode != VideoEndMode.Loop && _endMode != VideoEndMode.ListLoop && _playingEpisodeItem == null
            && _video != null && !_playbackIsPreview && !_liveVisible;

        // First related video (the same list as the 相关推荐 page), fetched once per video.
        private Task<VideoItem> RecommendedNextAsync()
        {
            string bvid = _video?.Bvid;
            if (string.IsNullOrEmpty(bvid)) return Task.FromResult<VideoItem>(null);
            if (_recommendationFor == bvid && _recommendationTask != null) return _recommendationTask;
            _recommendationFor = bvid;
            return _recommendationTask = LoadRecommendationAsync(bvid, _watchCts.Token);
        }

        private async Task<VideoItem> LoadRecommendationAsync(string bvid, CancellationToken token)
        {
            try
            {
                IEnumerable<VideoItem> videos = _pausedRecommendationsBvid == bvid && PausedRecommendationGrid.Items.Count > 0
                    ? PausedRecommendationGrid.Items.OfType<VideoItem>().ToList()
                    : await _api.GetRelatedVideosAsync(bvid, token);
                return videos.FirstOrDefault(video => !(video is AccountLibraryItem season && season.IsSeason)
                    && !string.IsNullOrWhiteSpace(video.Bvid) && video.Bvid != bvid);
            }
            catch (Exception)
            {
                // Allow one more request at the end of the video.
                if (_recommendationFor == bvid) _recommendationTask = null;
                return null;
            }
        }

        private async Task<bool> TryAutoPlayRecommendationAsync(object source)
        {
            if (!RecommendationApplies) return false;
            var next = await RecommendedNextAsync();
            if (next == null && _recommendationTask == null) next = await RecommendedNextAsync();
            if (_media.Source != source || !_watching) return true;
            if (next == null) return false;
            // A related video leaves the uploader / account queue, like choosing it by hand.
            ClearCreatorNavigation(); ClearAccountLibraryNavigation();
            await OpenVideoAsync(next.Bvid, next.Title);
            return true;
        }

        // What AdvanceAfterEndAsync will do, without side effects; title is null when unknown.
        private bool PeekAutoNext(out string title)
        {
            title = null;
            if (_video == null || _endMode == VideoEndMode.Loop) return false;
            if (ContinuesList)
            {
                if (_playingEpisodeItem != null)
                {
                    int index = _episodeChoices.ToList().FindIndex(item => item.EpisodeId == _playingEpisodeItem.EpisodeId);
                    if (index >= 0 && index + 1 < _episodeChoices.Count) { title = _episodeChoices[index + 1].Title; return true; }
                    var first = _endMode == VideoEndMode.ListLoop ? _episodeChoices.FirstOrDefault(item => item.IsPlayable) : null;
                    if (first != null) { title = first.Title; return true; }
                    return false;
                }
                int part = _video.Parts.ToList().FindIndex(entry => entry.Cid == _currentCid);
                if (part >= 0 && part + 1 < _video.Parts.Count) { title = PartLabel(_video.Parts[part + 1]); return true; }
                if (LibraryPlaylistActive)
                {
                    bool pending;
                    var next = PeekLibraryPlaylistNext(out pending);
                    if (next != null) { title = next.Title; return true; }
                    if (pending) return true;
                }
                else
                {
                    var next = NextCollectionEpisode(_video.CollectionEpisodes);
                    if (next != null) { title = next.Title; return true; }
                }
            }
            if (_videoReturnsToCreator && CreatorHub.ContinuousPlayback) return true;
            if (!RecommendationApplies) return false;
            var task = RecommendedNextAsync();
            if (task.Status == TaskStatus.RanToCompletion) { if (task.Result == null) return false; title = task.Result.Title; }
            return true;
        }

        private void UpdateAutoNextNotice(MediaPlaybackSession session, double duration, bool playing)
        {
            var source = _media.Source;
            bool show = false; string title = null;
            PreloadShuffleList();
            if (source != null && playing && !_sourceLoading && !_playbackIsPreview && !_liveVisible && _video != null
                && !ReferenceEquals(_autoNextCancelledSource, source) && _endMode != VideoEndMode.Loop && duration > 1)
            {
                double remaining = duration - session.Position.TotalSeconds;
                // Fetch the recommendation early so the notice can name it.
                if (remaining <= 20 && RecommendationApplies) _ = RecommendedNextAsync();
                if (remaining > 0 && remaining <= AutoNextNoticeSeconds + 0.05) show = PeekAutoNext(out title);
            }
            if (!show) { HideAutoNextNotice(); return; }
            AutoNextTitle.Text = title ?? "";
            AutoNextTitle.Visibility = string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
            AutoNextNotice.Margin = new Thickness(40, 0, 0, _playerUi.ControlsVisible ? 200 : 40);
            AutoNextNotice.Visibility = Visibility.Visible;
        }

        private void HideAutoNextNotice() { if (AutoNextNotice != null) AutoNextNotice.Visibility = Visibility.Collapsed; }

        // B while the notice is up: stay on this video when it ends.
        private bool CancelAutoNextNotice()
        {
            if (AutoNextNotice.Visibility != Visibility.Visible || _media.Source == null) return false;
            _autoNextCancelledSource = _media.Source;
            HideAutoNextNotice();
            SetStatus("已取消自动播放下一条视频");
            return true;
        }

        // 列表随机播放 applies to 合集, 收藏夹 and 稍后再看 (播放设置).
        private void ToggleListShuffle()
        {
            _listOrder.Shuffle = !_listOrder.Shuffle;
            ApplicationData.Current.LocalSettings.Values["listShuffle"] = _listOrder.Shuffle;
            UpdateExperienceButtons();
        }

        // 连续播放 and 列表循环 both move on through 分 P, 合集, lists and episodes.
        private bool ContinuesList => _endMode == VideoEndMode.NextPart || _endMode == VideoEndMode.ListLoop;

        private string EndModeText => _endMode == VideoEndMode.Stop ? "关（播完停止）" : _endMode == VideoEndMode.NextPart ? "关（连续播放下一个）"
            : _endMode == VideoEndMode.ListLoop ? "列表循环" : "单个视频循环";

        private void SetEndMode(VideoEndMode mode)
        {
            _endMode = mode;
            ApplicationData.Current.LocalSettings.Values["videoEndMode"] = ((int)mode).ToString();
            UpdateExperienceButtons();
        }

        // The list page loads the next favorites / 稍后再看 page when focus nears its end.
        private async void ExtendPausedLibraryEntries(int focusedIndex)
        {
            var list = _libraryPlaylist; var video = _video;
            if (!LibraryPlaylistActive || focusedIndex < PausedCollectionGrid.Items.Count - 3) return;
            if (list.HasMore)
            {
                if (_libraryPlaylistLoading != null && !_libraryPlaylistLoading.IsCompleted) return;
                try { await LoadMoreLibraryPlaylistAsync(list, _watchCts.Token); }
                catch (Exception) { return; }
            }
            if (!_pausedRecommendationsVisible || !ReferenceEquals(list, _libraryPlaylist) || !ReferenceEquals(video, _video)) return;
            var entries = list.BuildEntries(video);
            for (int index = _pausedEpisodes.Count; index < entries.Count; ++index)
            { _pausedEpisodes.Add(entries[index]); PausedCollectionGrid.Items.Add(entries[index]); }
            int current = CurrentCollectionIndex();
            if (current >= 0) PausedCollectionTitle.Text = PausedCollectionHeading(current);
        }
    }
}
