using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox.Controls
{
    // 动态 page as a video stream: video posts shown as the same cover cards
    // as the home feed, loaded continuously. 全部动态 keeps the text list.
    public sealed partial class CreatorHubView
    {
        private const string VideoFeedKey = "activityVideoFeed";
        private bool _activityMode;
        private string _videoFeedOffset = "";
        private bool _videoFeedHasMore;
        private readonly List<CreatorDynamicItem> _videoFeedSources = new List<CreatorDynamicItem>();

        // Default on: the 动态 page opens on the video stream.
        internal static bool VideoFeedPreferred
        {
            get
            {
                object saved;
                return !ApplicationData.Current.LocalSettings.Values.TryGetValue(VideoFeedKey, out saved) || !(saved is bool value) || value;
            }
            set { ApplicationData.Current.LocalSettings.Values[VideoFeedKey] = value; }
        }

        private bool IsVideoFeed => _activityMode && _pane == HubPane.Videos;

        private Task RefreshPaneAsync() => IsVideoFeed ? LoadActivityVideosAsync(true) : RefreshAsync();

        private Task LoadVideoPaneAsync(int page) => _activityMode ? LoadActivityVideosAsync(page <= 1) : LoadVideosAsync(page);

        private async Task LoadActivityVideosAsync(bool reset)
        {
            EnsureSession(); if (_videosBusy || _sessionCts == null || (!reset && !_videoFeedHasMore)) return;
            var owner = _sessionCts; string offset = reset ? "" : _videoFeedOffset;
            _videosBusy = true; UpdateActions(); SetBrowseNotice(HubPane.Videos, "正在读取视频动态…");
            int before = reset ? 0 : _videos.Count, added = 0;
            var loaded = new List<CreatorDynamicItem>();
            try
            {
                bool more = true;
                // A creator's own feed mixes text posts in: read a few pages so
                // one press adds a screenful of videos.
                for (int round = 0; round < 4 && more && added < 12; ++round)
                {
                    var result = _allFollowingActivity ? await _api.GetFollowingDynamicsAsync(offset, true, owner.Token)
                        : await _api.GetCreatorDynamicsAsync(_mid, offset, owner.Token);
                    if (!Current(owner)) return;
                    if (reset && round == 0)
                    {
                        if (_pane == HubPane.Videos) { ++_focusGeneration; _pendingList = null; _pendingIndex = -1; _lastFocus = _videosTab; }
                        _videos.Clear(); _videoFeedSources.Clear(); _videoList.Items.Clear();
                    }
                    loaded.AddRange(result.Items);
                    foreach (var item in result.Items)
                    {
                        var video = item.Video ?? item.Original?.Video;
                        if (video == null || string.IsNullOrWhiteSpace(video.Bvid) || _videos.Any(existing => existing.Bvid == video.Bvid)) continue;
                        if (string.IsNullOrWhiteSpace(video.Owner)) video.Owner = item.Author;
                        _videos.Add(video); _videoFeedSources.Add(item); _videoList.Items.Add(video); ++added;
                    }
                    string next = result.NextOffset ?? "";
                    more = result.HasMore && next.Length > 0 && next != offset;
                    offset = next;
                }
                _videoFeedOffset = offset; _videoFeedHasMore = more; _videosLoaded = true;
                if (loaded.Count > 0) DynamicsLoaded?.Invoke(loaded);
                SetBrowseNotice(HubPane.Videos, _videos.Count == 0 ? "暂未读取到视频动态，可切到「全部动态」查看图文。"
                    : "已加载 " + _videos.Count + " 个视频动态，" + (DeviceLabel.IsDesktop ? "按 Enter 播放。" : "按 A 播放。")
                        + (_videoFeedHasMore ? "" : " 已到底。"));
                if (_pane == HubPane.Videos && Visibility == Visibility.Visible)
                {
                    if (reset && _videos.Count > 0) FocusItem(_videoList, 0, true);
                    else if (!reset && added > 0) FocusItem(_videoList, before);
                }
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception ex) { if (Current(owner)) SetBrowseNotice(HubPane.Videos, "视频动态加载失败：" + Friendly(ex) + "。可选择刷新重试。"); }
            finally { if (Current(owner)) { _videosBusy = false; UpdateActions(); } }
        }

        private const double VideoCardSlot = 224;

        // The 动态 page sits beside the author list, so the grid is narrower
        // than the creator page: drop the side padding (the card margins
        // already leave room for the focus scale) and spread the columns so
        // the row reaches the right edge instead of leaving a gap.
        private void InitializeVideoFeedLayout()
        {
            _videoList.SizeChanged += (s, e) => ApplyVideoGridLayout();
            _videoList.Loaded += (s, e) => ApplyVideoGridLayout();
            _videoList.LayoutUpdated += (s, e) => ApplyVideoGridLayout();
        }

        private void ApplyVideoGridLayout()
        {
            var padding = _activityMode ? new Thickness(0, 12, 0, 16) : new Thickness(12, 12, 12, 16);
            if (_videoList.Padding != padding) _videoList.Padding = padding;
            var wrap = _videoList.ItemsPanelRoot as ItemsWrapGrid;
            double available = _videoList.ActualWidth - padding.Left - padding.Right;
            if (wrap == null || available < VideoCardSlot) return;
            int columns = Math.Max(1, (int)Math.Floor(available / VideoCardSlot));
            double width = Math.Floor(available / columns);
            if (Math.Abs(wrap.ItemWidth - width) > .5) wrap.ItemWidth = width;
        }

        private void RequestFeedVideo(int index)
        {
            if (index < 0 || index >= _videos.Count) return;
            if (_activityMode && index < _videoFeedSources.Count) DynamicViewed?.Invoke(_videoFeedSources[index]);
            RequestVideo(_videos[index]);
        }
    }
}
