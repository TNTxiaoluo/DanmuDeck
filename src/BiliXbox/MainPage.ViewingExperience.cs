using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.ApplicationModel;
using Windows.Media;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        private VideoEndMode _endMode;
        private bool _backgroundAudio, _inBackground, _splitComments;
        private bool _addingWatchLater;
        private CancellationTokenSource _subtitleCts;
        private IReadOnlyList<SubtitleCue> _subtitleCues = Array.Empty<SubtitleCue>();
        private IReadOnlyList<AccountLibraryItem> _episodeChoices = Array.Empty<AccountLibraryItem>();
        private readonly List<Control> _experienceOptions = new List<Control>();
        private Button _loopOption, _shuffleOption, _episodeOrderOption, _recommendOption, _backgroundOption, _commentLayoutOption, _partsOption;

        private void InitializeViewingExperience()
        {
            InitializeVolume();
            InitializePlaybackSpeed();
            AccountLibrary.ConfigureActivity((editor, title, maxLength) => ShowInlineTextInputAsync(editor, false), SubmitCommentVoteAsync);
            var values = ApplicationData.Current.LocalSettings.Values;
            // Continue through 分 P / 合集 unless the viewer chose otherwise.
            _endMode = VideoEndMode.NextPart;
            int mode; if (int.TryParse(values["videoEndMode"] as string, out mode) && mode >= 0 && mode <= 3) _endMode = (VideoEndMode)mode;
            _backgroundAudio = values["backgroundAudio"] as bool? == true;
            _splitComments = values["splitComments"] as bool? == true;
            InitializeVideoPicture();
            InitializeSleepTimer();
            _loopOption = AddExperienceButton("循环播放", () => {
                SetEndMode(_endMode == VideoEndMode.NextPart ? VideoEndMode.ListLoop : _endMode == VideoEndMode.ListLoop ? VideoEndMode.Loop
                    : _endMode == VideoEndMode.Loop ? VideoEndMode.Stop : VideoEndMode.NextPart);
            });
            InitializeAutoNext();
            InitializeSeasonProgress();
            _shuffleOption = AddExperienceButton("列表随机播放", ToggleListShuffle);
            _episodeOrderOption = AddExperienceButton("选集排序", () => { ToggleEpisodeOrder(); UpdateExperienceButtons(); });
            _recommendOption = AddExperienceButton("播完自动播放推荐", () => {
                _autoPlayRecommended = !_autoPlayRecommended; values["autoPlayRecommended"] = _autoPlayRecommended; UpdateExperienceButtons();
            });
            _backgroundOption = AddExperienceButton("后台音频", () => {
                _backgroundAudio = !_backgroundAudio; values["backgroundAudio"] = _backgroundAudio; UpdateExperienceButtons();
            });
            ExperienceOptions.Children.Add(new TextBlock { Text = DeviceLabel.BackgroundAudioNotice, TextWrapping = TextWrapping.Wrap, FontSize = 14 });
            _commentLayoutOption = AddExperienceButton("评论布局", () => { _splitComments = !_splitComments; values["splitComments"] = _splitComments; UpdateExperienceButtons(); ApplyCommentLayout(); });
            _partsOption = AddExperienceButton("选集", async () => await ShowEpisodeChoicesAsync());
            AddExperienceButton("加入稍后再看", async () => {
                if (_addingWatchLater || _video == null || _playingEpisodeItem != null) return;
                if (!_api.IsLoggedIn) { await ShowLoginAsync(); return; }
                _addingWatchLater = true;
                try { await _api.AddWatchLaterAsync(_video.Aid, _watchCts.Token); AccountLibrary.InvalidateWatchLater(); SetStatus("已加入稍后再看"); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { SetStatus("加入稍后再看未确认，请先查看列表再重试：" + Friendly(ex)); }
                finally { _addingWatchLater = false; }
            });
            UpdateExperienceButtons();
            Application.Current.EnteredBackground += Viewing_EnteredBackground;
            Application.Current.LeavingBackground += Viewing_LeavingBackground;
            InitializeBackgroundMemoryHandling();
            // Automatic SMTC integration is required for single-process UWP background audio.
            _media.CommandManager.IsEnabled = true;
            _media.CommandManager.PauseReceived += (s,e) => {
                e.Handled = true;
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (_disposed) return; _wantsPlayback = _resumeAfterOpen = false; _media.Pause(); ResetPlaybackBuffering(); });
            };
            _media.CommandManager.PlayReceived += (s,e) => {
                e.Handled = true;
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (_disposed || _media.Source == null || !_watching) return;
                    _wantsPlayback = _resumeAfterOpen = true; if (_inBackground) _media.Play(); else _ = PlayWithDisplayAsync(); });
            };
            _media.AudioCategory = Windows.Media.Playback.MediaPlayerAudioCategory.Media;
        }
        private Button AddExperienceButton(string label, Action action)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["TvRowButtonStyle"], Tag = action };
            button.Click += (s, e) => { if (!IgnorePlayerClick()) action(); }; _experienceOptions.Add(button); ExperienceOptions.Children.Add(button);
            return button;
        }
        private void UpdateExperienceButtons()
        {
            _loopOption.Content = "循环播放：" + EndModeText;
            _shuffleOption.Content = "列表随机播放：" + (_listOrder.Shuffle ? "开（本轮不重复）" : "关");
            _episodeOrderOption.Content = "选集" + EpisodeOrderLabel;
            _recommendOption.Content = "播完自动播放推荐视频：" + (_autoPlayRecommended ? "开" : "关");
            _backgroundOption.Content = "后台音频：" + (_backgroundAudio ? "开" : "关");
            _commentLayoutOption.Content = "评论布局：" + (_splitComments ? "视频与评论并排" : "默认悬浮");
            UpdateCurrentPartUi();
        }
        private void ApplyCommentLayout()
        {
            bool split = _splitComments && _playerUi.Drawer == Controls.PlayerDrawer.Comments;
            double width = split ? Math.Max(360, WatchView.ActualWidth / 3) : 440;
            CommentSide.Width = ReplySide.Width = width;
            DanmakuMaskHost.Margin = new Thickness(0, 0, split ? width : 0, 0);
            double subtitleEdge = SubtitleEdgeOffset(_playerUi.ControlsVisible), subtitleRight = split ? width + 32 : 32;
            SubtitleLayer.Margin = SubtitleStyle.Top ? new Thickness(32, subtitleEdge, subtitleRight, 0) : new Thickness(32, 0, subtitleRight, subtitleEdge);
            DrawerBackdrop.Visibility = split ? Visibility.Collapsed : _playerUi.Drawer == Controls.PlayerDrawer.None ? Visibility.Collapsed : Visibility.Visible;
            ApplyVideoAspect();
        }
        private void DisposeViewingExperience()
        {
            Cancel(ref _subtitleCts);
            Application.Current.EnteredBackground -= Viewing_EnteredBackground;
            Application.Current.LeavingBackground -= Viewing_LeavingBackground;
            DisposeBackgroundMemoryHandling();
        }
        private async Task<bool> AdvanceAfterEndAsync(object source)
        {
            if (_endMode == VideoEndMode.Loop) { await LoadPartAsync(_currentCid); return true; }
            if (ContinuesList)
            {
                if (_playingEpisodeItem != null && !_episodeChoices.Any(item => item.EpisodeId == _playingEpisodeItem.EpisodeId))
                {
                    var episode = _playingEpisodeItem;
                    var season = await _api.GetPublicSeasonDetailAsync(episode.SeasonId, episode.EpisodeId, _watchCts.Token);
                    if (_media.Source != source || episode != _playingEpisodeItem || !_watching) return true;
                    _episodeChoices = season.Episodes;
                }
                if (_playingEpisodeItem != null && _episodeChoices.Count > 0)
                {
                    int index = _episodeChoices.ToList().FindIndex(item => item.EpisodeId == _playingEpisodeItem.EpisodeId);
                    if (index >= 0 && index + 1 < _episodeChoices.Count) { await PlaySelectedEpisodeAsync(_episodeChoices[index + 1]); return true; }
                    // 列表循环: after the last episode, back to the first playable one.
                    var first = _endMode == VideoEndMode.ListLoop ? _episodeChoices.FirstOrDefault(item => item.IsPlayable) : null;
                    if (first != null) { await PlaySelectedEpisodeAsync(first); return true; }
                }
                else if (_video != null)
                {
                    int index = _video.Parts.ToList().FindIndex(item => item.Cid == _currentCid);
                    if (index >= 0 && index + 1 < _video.Parts.Count) { await LoadPartAsync(_video.Parts[index + 1].Cid); return true; }
                    // A favorites / 稍后再看 queue replaces the video's own 合集 once its 分 P are done.
                    if (LibraryPlaylistActive) { if (await TryAdvanceLibraryPlaylistAsync(source)) return true; }
                    else
                    {
                        var collection = _video.CollectionEpisodes;
                        var next = NextCollectionEpisode(collection);
                        if (next != null) { await PlayCollectionEpisodeAsync(next, collection); return true; }
                    }
                    if (_endMode == VideoEndMode.ListLoop)
                    {
                        // A 稍后再看 queue that has been watched through stops here;
                        // anything else (a single video, its 分 P) starts over.
                        if (LibraryPlaylistActive && _libraryPlaylist.Kind == Controls.LibraryPlaylistKind.WatchLater) return false;
                        if (_video.Parts.Count > 0) { await LoadPartAsync(_video.Parts[0].Cid); return true; }
                    }
                }
            }
            if (_videoReturnsToCreator && CreatorHub.ContinuousPlayback)
            {
                var video = await CreatorHub.NextPlaylistVideoAsync(_video?.Bvid, _watchCts.Token);
                if (_media.Source != source || !_watching || !_videoReturnsToCreator) return true;
                if (video != null) { await OpenVideoAsync(video.Bvid, video.Title); return true; }
            }
            return await TryAutoPlayRecommendationAsync(source);
        }

        // Next 合集 entry in the viewer's order (sequential, or shuffled without repeats).
        private CollectionEpisode NextCollectionEpisode(IReadOnlyList<CollectionEpisode> collection)
        {
            if (_video == null || collection == null || collection.Count == 0) return null;
            var order = collection.Where(episode => !string.IsNullOrEmpty(episode.Bvid)).Select(episode => episode.Bvid).Distinct().ToList();
            if (order.Count == 0) return null;
            string next = _listOrder.Next("collection:" + order[0] + ":" + order.Count, order, _video.Bvid, _endMode == VideoEndMode.ListLoop);
            return next == null ? null : collection.FirstOrDefault(episode => episode.Bvid == next);
        }

        private Task PlayCollectionEpisodeAsync(CollectionEpisode episode, IReadOnlyList<CollectionEpisode> collection)
        {
            return OpenVideoAsync(episode.Bvid, episode.Title, new CreatorPlaybackBookmark
            {
                Cid = episode.Cid, Quality = _preferredQuality, Playing = true, CollectionEpisodes = collection
            });
        }

        private void UpdateCurrentPartUi()
        {
            bool hasParts = _video?.Parts?.Count > 1;
            var part = hasParts ? _video.Parts.FirstOrDefault(item => item.Cid == _currentCid) : null;
            VideoPartTitle.Text = part == null ? "" : PartLabel(part);
            VideoPartTitle.Visibility = part == null ? Visibility.Collapsed : Visibility.Visible;
            _episodeOrderOption.Visibility = _playingEpisodeItem != null ? Visibility.Visible : Visibility.Collapsed;
            var button = _partsOption;
            button.Content = _playingEpisodeItem != null ? "选集" : "分 P";
            button.Visibility = hasParts || _playingEpisodeItem != null ? Visibility.Visible : Visibility.Collapsed;
        }

        private static string PartLabel(VideoPart part) => "P" + part.Page + " · " + part.Title;

        private async Task ShowEpisodeChoicesAsync(AccountLibraryItem season = null)
        {
            if (_disposed || _dialogOpen) return;
            var watch = _watchCts;
            var video = _video;
            var episode = season ?? _playingEpisodeItem;
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            if (episode == null)
            {
                if (video?.Parts?.Count <= 1 || video?.Parts == null) return;
                VideoPart selected = null;
                Button current = null;
                foreach (var part in video.Parts)
                {
                    bool playing = part.Cid == _currentCid;
                    var row = CreateTvPanelRow((playing ? "✓  " : "") + PartLabel(part), () =>
                    {
                        selected = part;
                        FinishTvPanel(true);
                    }, wrap: true);
                    panel.Children.Add(row);
                    rows.Add(row);
                    if (playing) current = row;
                }
                if (await ShowTvPanelAsync("分 P", panel, rows, current ?? rows[0]) && !_disposed
                    && watch == _watchCts && video == _video && selected != null && selected.Cid != _currentCid)
                {
                    CloseDrawer();
                    await LoadPartAsync(selected.Cid);
                }
                return;
            }

            var message = new TextBlock { Text = "正在加载分集…", TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(message);
            using (var loading = CancellationTokenSource.CreateLinkedTokenSource(watch?.Token ?? CancellationToken.None))
            {
                var closed = ShowTvPanelAsync("选集", panel, rows);
                AccountLibraryItem selected = null;
                TimeSpan selectedPosition = TimeSpan.Zero;
                try
                {
                    var request = season == null
                        ? _api.GetSeasonDetailAsync(episode.SeasonId, episode.EpisodeId, loading.Token)
                        : _api.GetPublicSeasonDetailAsync(episode.SeasonId, episode.EpisodeId, loading.Token);
                    if (await Task.WhenAny(request, closed) == closed) loading.Cancel();
                    var data = await request;
                    if (closed.IsCompleted) return;
                    _episodeChoices = data.Episodes;
                    message.Text = "此内容暂无可用分集";
                    // Opened from outside the player: offer the episode watched
                    // last, and focus it in the list whichever order is shown.
                    double resumeSeconds = 0;
                    var resume = season != null ? SeasonResume(data, out resumeSeconds) : null;
                    long focusEpisode = season == null ? episode.EpisodeId : resume?.EpisodeId ?? 0;
                    Button orderRow = null;
                    Button BuildEpisodeRows()
                    {
                        rows.Clear(); panel.Children.Clear(); panel.Children.Add(message);
                        Button initial = null;
                        if (resume != null)
                        {
                            var resumeRow = CreateTvPanelRow("▶  " + ResumeLabel(data, resume, resumeSeconds), () =>
                            {
                                selected = resume; selectedPosition = TimeSpan.FromSeconds(resumeSeconds);
                                FinishTvPanel(true);
                            }, wrap: true);
                            rows.Add(resumeRow); panel.Children.Add(resumeRow); initial = resumeRow;
                        }
                        if (data.Episodes.Count > 1)
                        {
                            orderRow = CreateTvPanelRow(EpisodeOrderLabel + ControlHints.EpisodeOrderToggle, () =>
                            {
                                ToggleEpisodeOrder();
                                BuildEpisodeRows();
                                FocusGamepadControl(orderRow);
                            });
                            rows.Add(orderRow); panel.Children.Add(orderRow);
                        }
                        Button focusRow = null;
                        foreach (var item in InEpisodeOrder(data.Episodes))
                        {
                            bool playing = item.EpisodeId == episode.EpisodeId && season == null;
                            bool watched = resume != null && item.EpisodeId == resume.EpisodeId;
                            string label = (playing ? "✓  " : watched ? "上次看到  " : "") + item.Title;
                            if (!item.IsPlayable) label += " · " + item.UnavailableReason;
                            var row = CreateTvPanelRow(label, () =>
                            {
                                selected = item; selectedPosition = TimeSpan.Zero;
                                FinishTvPanel(true);
                            }, wrap: true);
                            row.IsEnabled = item.IsPlayable;
                            rows.Add(row);
                            panel.Children.Add(row);
                            if (item.EpisodeId == focusEpisode && row.IsEnabled) focusRow = row;
                        }
                        if (rows.Count > 0) message.Visibility = Visibility.Collapsed;
                        return initial ?? focusRow;
                    }
                    var first = BuildEpisodeRows();
                    FocusGamepadControl(first ?? rows.FirstOrDefault(row => row.IsEnabled && row != orderRow) ?? TvPanelCloseButton);
                }
                catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
                catch (Exception ex) { message.Text = "选集失败：" + Friendly(ex); }
                if (!await closed || _disposed || watch != _watchCts || video != _video || selected == null) return;
                if (season != null) _videoReturnsToCreator = _videoReturnsToLibrary = false;
                await PlaySelectedEpisodeAsync(selected, selectedPosition);
            }
        }
        private async Task PlaySelectedEpisodeAsync(AccountLibraryItem item, TimeSpan position = default(TimeSpan))
        {
            if (item == null || !item.IsPlayable) { SetStatus(item?.UnavailableReason ?? "此分集不可播放"); return; }
            if (!_api.IsLoggedIn) { await ShowLoginAsync(); if (!_api.IsLoggedIn) return; }
            await OpenVideoAsync(item.Bvid, item.Title, new CreatorPlaybackBookmark { Bvid = item.Bvid, Title = item.Title, Episode = item,
                Cid = item.Cid, Quality = _preferredQuality, Playing = true, Position = position });
        }

        private async void Subtitle_Click(object sender, RoutedEventArgs args)
        {
            try { await ShowSubtitlePanelAsync(); }
            catch (Exception ex) { if (!_disposed) SetStatus("字幕菜单未能打开：" + Friendly(ex)); }
        }
        private void ResetSubtitles()
        {
            Cancel(ref _subtitleCts); _subtitleCues = Array.Empty<SubtitleCue>(); _activeSubtitle = null; SubtitleText.Text = ""; SubtitleLayer.Visibility = Visibility.Collapsed;
        }
        private void RenderSubtitle()
        {
            double seconds = _media.PlaybackSession.Position.TotalSeconds;
            // Binary search the most recent cue, then include overlapping cues in a bounded window.
            int lo = 0, hi = _subtitleCues.Count;
            while (lo < hi) { int mid = lo + (hi - lo) / 2; if (_subtitleCues[mid].Start <= seconds) lo = mid + 1; else hi = mid; }
            SubtitleText.Text = string.Join("\n", _subtitleCues.Skip(Math.Max(0, lo - 8)).Take(Math.Min(8, lo)).Where(cue => cue.Start <= seconds && cue.End > seconds).Select(cue => cue.Text));
            SubtitleLayer.Visibility = string.IsNullOrEmpty(SubtitleText.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
