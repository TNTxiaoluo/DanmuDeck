using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace BiliXbox
{
    // 视频编码: the settings preference decides which codec wins when one
    // quality offers several DASH tracks. The 画质 drawer also lists the codecs
    // this video returned for the played tier; choosing one re-requests the
    // same quality with that codec and applies to the current video only.
    public sealed partial class MainPage
    {
        private PlaybackVideoCodecPreference? _preferredVideoCodec;
        private PlaybackVideoCodecPreference? _videoCodecOverride;

        // Null until a preference is saved: the API keeps its historical
        // automatic ordering in that case.
        private PlaybackVideoCodecPreference? EffectiveVideoCodecPreference
        {
            get
            {
                var value = _videoCodecOverride ?? _preferredVideoCodec;
                if (!value.HasValue) return null;
                var selectable = PlaybackPreferences.SelectableVideoCodecs;
                bool detected = PlaybackPreferences.SelectableVideoCodecsDetected;
                return detected && !selectable.Contains(value.Value) ? null : value;
            }
        }

        private void UpdateVideoCodecOptions()
        {
            var previous = (FocusManager.GetFocusedElement() as Button)?.Tag as PlaybackVideoCodecPreference?;
            VideoCodecOptions.Children.Clear();
            if (_playback == null) return;
            var current = PlaybackVideoCodecs.FromCodecString(_playback.VideoCodec);
            VideoCodecHint.Text = "当前：" + (current.HasValue ? PlaybackVideoCodecs.Label(current.Value) : "未知编码")
                + (string.IsNullOrWhiteSpace(_playback.CodecNotice) ? "" : "\n" + _playback.CodecNotice);
            if (_playback.AvailableVideoCodecs.Count == 0)
                VideoCodecHint.Text += "\n此播放源未提供可切换的视频编码。";
            bool detected = PlaybackPreferences.SelectableVideoCodecsDetected;
            if (!detected) RefreshVideoCodecOptionsAfterDetection();
            foreach (var option in _playback.AvailableVideoCodecs)
            {
                bool isCurrent = current == option.Codec;
                // AV1 is offered only once the device is known to decode it.
                if (!isCurrent && (detected ? !PlaybackPreferences.SelectableVideoCodecs.Contains(option.Codec)
                    : option.Codec == PlaybackVideoCodecPreference.Av1)) continue;
                string suffix = option.Reason.Length > 0 ? " · " + option.Reason : "";
                var button = new Button
                {
                    Style = (Style)Application.Current.Resources["TvRowButtonStyle"],
                    Content = new TextBlock { Text = (isCurrent ? "✓  " : "") + option.Label + suffix, TextWrapping = TextWrapping.Wrap },
                    Tag = option.Codec, IsEnabled = option.IsAvailable || isCurrent,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    FontSize = 18, Padding = new Thickness(16, 12, 16, 12)
                };
                button.Click += VideoCodec_Click;
                VideoCodecOptions.Children.Add(button);
            }
            if (previous.HasValue && _playerUi.Drawer == PlayerDrawer.Settings && _playerInput.Mode == PlayerInputMode.Controls
                && !_inputPaneVisible && !IsNativeGamepadEditorActive)
            {
                var available = VideoCodecOptions.Children.OfType<Button>().Where(button => button.IsEnabled).ToList();
                var target = available.FirstOrDefault(button => (PlaybackVideoCodecPreference)button.Tag == previous.Value)
                    ?? available.FirstOrDefault(button => (PlaybackVideoCodecPreference)button.Tag == current)
                    ?? available.FirstOrDefault();
                if (target == null || !target.Focus(FocusState.Keyboard)) SettingsCloseButton.Focus(FocusState.Keyboard);
            }
        }

        private bool _videoCodecDetectionPending;

        // The device query blocks, so it runs off the UI thread and the list
        // is rebuilt when it ends. A failed query leaves the list as it is.
        private async void RefreshVideoCodecOptionsAfterDetection()
        {
            if (_videoCodecDetectionPending) return;
            _videoCodecDetectionPending = true;
            try { await PlaybackPreferences.SelectableVideoCodecsAsync(); }
            catch (Exception) { return; }
            finally { _videoCodecDetectionPending = false; }
            if (!_disposed && PlaybackPreferences.SelectableVideoCodecsDetected) UpdateVideoCodecOptions();
        }

        private async void VideoCodec_Click(object sender, RoutedEventArgs args)
        {
            if (IgnorePlayerClick() || _video == null || _watchCts == null || !(sender is Button button)
                || !(button.Tag is PlaybackVideoCodecPreference codec) || _playerUi.Drawer != PlayerDrawer.Settings
                || !_watching || _creatorVisible || _libraryVisible || _dialogOpen || _inputPaneVisible || IsNativeGamepadEditorActive) return;
            var current = _playback;
            if (current == null) return;
            var option = current.AvailableVideoCodecs.FirstOrDefault(item => item.Codec == codec);
            bool alreadyPlaying = PlaybackVideoCodecs.FromCodecString(current.VideoCodec) == codec;
            if (option == null || (!option.IsAvailable && !alreadyPlaying)) return;
            if (alreadyPlaying)
            {
                Cancel(ref _qualityCts);
                _videoCodecOverride = codec;
                CloseDrawer();
                return;
            }
            Cancel(ref _qualityCts);
            var watchOwner = _watchCts;
            var owner = _qualityCts = CancellationTokenSource.CreateLinkedTokenSource(watchOwner.Token);
            var token = owner.Token;
            var video = new VideoDetail { Bvid = _video.Bvid, Aid = _video.Aid, Cid = _currentCid };
            int generation = _partGeneration;
            string label = PlaybackVideoCodecs.Label(codec);
            VideoCodecHint.Text = "正在切换到 " + label + "，当前视频继续播放…";
            SetBusy(true);
            try
            {
                var received = await GetCurrentPlaybackAsync(video, current.QualityId, token, current.AudioMode, codec);
                token.ThrowIfCancellationRequested();
                if (_disposed || _qualityCts != owner || generation != _partGeneration || _playback != current
                    || _video?.Aid != video.Aid || _currentCid != video.Cid || _watchCts != watchOwner
                    || !_watching || _creatorVisible || _libraryVisible || _dialogOpen || _inputPaneVisible
                    || IsNativeGamepadEditorActive || _playerUi.Drawer != PlayerDrawer.Settings) return;
                var fallback = PlaybackVideoCodecs.FromCodecString(received.VideoCodec);
                bool h264Fallback = fallback == PlaybackVideoCodecPreference.Avc
                    && codec != PlaybackVideoCodecPreference.Avc;
                if (received.QualityId != current.QualityId || (fallback != codec && !h264Fallback))
                {
                    current.AvailableVideoCodecs = received.AvailableVideoCodecs;
                    current.CodecNotice = "视频编码未切换，继续播放当前编码。" + (received.QualityId != current.QualityId
                        ? "平台返回的画质与当前画质不同。"
                        : fallback.HasValue ? "平台未返回 " + label + " 播放源，实际为 " + PlaybackVideoCodecs.Label(fallback.Value) + "。"
                        : "平台未返回 " + label + " 播放源。");
                    UpdateVideoCodecOptions(); SetStatus(current.CodecNotice);
                    return;
                }
                _videoCodecOverride = fallback.Value;
                if (h264Fallback)
                {
                    received.CodecNotice = label + " 没有可用播放源，已优先使用 " + PlaybackVideoCodecs.Label(fallback.Value) + "。";
                    SetStatus(received.CodecNotice);
                }
                CloseDrawer();
                await LoadPartAsync(video.Cid, current.QualityId, true, received);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!_disposed && _qualityCts == owner && generation == _partGeneration && _playback == current
                    && _watchCts == watchOwner && _watching && !_creatorVisible && !_libraryVisible && !_dialogOpen
                    && !_inputPaneVisible && !IsNativeGamepadEditorActive && _playerUi.Drawer == PlayerDrawer.Settings)
                {
                    current.CodecNotice = "视频编码请求失败，当前播放保持不变：" + Friendly(error);
                    UpdateVideoCodecOptions(); SetStatus(current.CodecNotice);
                }
            }
            finally { if (_qualityCts == owner) Cancel(ref _qualityCts); SetBusy(false); }
        }
    }
}
