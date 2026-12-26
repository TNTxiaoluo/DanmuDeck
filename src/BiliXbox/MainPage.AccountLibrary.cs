using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        private bool _libraryVisible, _videoReturnsToLibrary;
        private long _libraryAccountMid;
        private LibraryReturnState _libraryReturn;
        private AccountLibraryItem _playingEpisodeItem;

        private sealed class LibraryReturnState
        {
            public bool CreatorVisible, VideoReturnsToCreator;
            public CreatorPlaybackBookmark Playback;
        }

        private CreatorPlaybackBookmark CapturePlaybackBookmark() => !_watching ? null
            : new CreatorPlaybackBookmark
            {
                Bvid = _video?.Bvid ?? _requestedBvid, Title = _video?.Title ?? _requestedTitle, Cid = _currentCid,
                Quality = _playback?.QualityId ?? _preferredQuality,
                Position = _restorePosition ?? _media.PlaybackSession.Position, Playing = _wantsPlayback,
                Episode = _playingEpisodeItem, CollectionEpisodes = _video?.CollectionEpisodes
            };

        private void InitializeAccountLibrary()
        {
            AccountLibrary.Initialize(_api);
            AccountLibrary.CloseRequested += async (sender, args) => await CloseAccountLibraryAsync();
            AccountLibrary.SignOutRequested += async (sender, args) => await SignOutAccountAsync();
            AccountLibrary.SettingsRequested += async (sender, args) => await ShowNetworkSettingsAsync();
            AccountLibrary.OpenItemRequested += OpenLibraryItemAsync;
        }

        private async Task ShowAccountLibraryAsync(bool history = false, bool favorites = false, bool activity = false)
        {
            if (_disposed || _dialogOpen || !_api.IsLoggedIn) return;
            if (_libraryVisible)
            {
                if (activity) AccountLibrary.OpenActivity();
                else if (history) AccountLibrary.OpenHistory();
                else if (favorites) AccountLibrary.OpenFavorites();
                else AccountLibrary.RestoreFocus();
                return;
            }
            var historyFlush = FlushPlaybackHistoryAsync();
            bool returning = _videoReturnsToLibrary && _libraryReturn != null;
            if (returning) ReturnToAccountLibraryFromVideo(false);
            else
            {
                _libraryReturn = new LibraryReturnState
                {
                    CreatorVisible = _creatorVisible, VideoReturnsToCreator = _videoReturnsToCreator,
                    Playback = CapturePlaybackBookmark()
                };
                _libraryAccountMid = CurrentAccountMid;
                ShowAccountLibrarySurface(false);
            }
            var owner = _libraryReturn;
            long accountMid = _libraryAccountMid;
            AccountLibrary.IsEnabled = false;
            try
            {
                // Show the surface immediately, but do not read an empty cached
                // history before the last watched position has been submitted.
                await historyFlush;
                if (_disposed || !_libraryVisible || !ReferenceEquals(owner, _libraryReturn)
                    || accountMid != CurrentAccountMid) return;
                AccountLibrary.IsEnabled = true;
                if (returning) AccountLibrary.RestoreFocus();
                else await AccountLibrary.ShowAsync(_api.CurrentUser);
                if (!_disposed && _libraryVisible && ReferenceEquals(owner, _libraryReturn) && accountMid == CurrentAccountMid)
                { if (activity) AccountLibrary.OpenActivity(); else if (history) AccountLibrary.OpenHistory(); else if (favorites) AccountLibrary.OpenFavorites(); }
            }
            catch (Exception ex)
            {
                if (!_disposed && _libraryVisible && ReferenceEquals(owner, _libraryReturn)
                    && accountMid == CurrentAccountMid) SetStatus("个人中心未能打开：" + Friendly(ex));
            }
            finally
            {
                if (!_disposed && ReferenceEquals(owner, _libraryReturn)) AccountLibrary.IsEnabled = true;
            }
        }

        private async void HomeHistory_Click(object sender, RoutedEventArgs args)
        {
            if (IgnorePlayerClick() || _disposed || _dialogOpen) return;
            if (!_api.IsLoggedIn) await ShowLoginAsync();
            if (!_api.IsLoggedIn || _disposed || _dialogOpen) return;
            CaptureVisibleHomeFeedPosition();
            _homeFeedFocusAnchor = HomeHistoryButton;
            await ShowAccountLibraryAsync(true);
        }

        private async void HomeFavorites_Click(object sender, RoutedEventArgs args)
        {
            if (IgnorePlayerClick() || _disposed || _dialogOpen) return;
            if (!_api.IsLoggedIn) await ShowLoginAsync();
            if (!_api.IsLoggedIn || _disposed || _dialogOpen) return;
            CaptureVisibleHomeFeedPosition();
            _homeFeedFocusAnchor = HomeFavoritesButton;
            await ShowAccountLibraryAsync(favorites: true);
        }

        private async void HomeActivity_Click(object sender, RoutedEventArgs args)
        {
            if (IgnorePlayerClick() || _disposed || _dialogOpen) return;
            if (!_api.IsLoggedIn) await ShowLoginAsync();
            if (!_api.IsLoggedIn || _disposed || _dialogOpen) return;
            CaptureVisibleHomeFeedPosition();
            _homeFeedFocusAnchor = HomeActivityButton;
            await ShowAccountLibraryAsync(activity: true);
        }

        private void ShowAccountLibrarySurface(bool restoreFocus = true)
        {
            CancelManualGamepadScroll();
            StopSectionMotion();
            HideLiveSection();
            _libraryVisible = true;
            _creatorVisible = false;
            CreatorHub.StopRequests();
            _wantsPlayback = _resumeAfterOpen = false;
            _media.Pause();
            _ = ResetPlaybackDisplayAsync();
            UpdatePlaybackUi();
            Header.Visibility = Footer.Visibility = HomeView.Visibility = WatchView.Visibility = CreatorHub.Visibility = Visibility.Collapsed;
            Root.Padding = new Thickness(0);
            GamepadFocusOutline.Visibility = Visibility.Collapsed;
            AccountLibrary.Visibility = Visibility.Visible;
            DisablePointerCursor();
            if (restoreFocus) AccountLibrary.RestoreFocus();
        }

        private async Task OpenLibraryItemAsync(AccountLibraryItem item)
        {
            if (_disposed || !_libraryVisible || item == null || CurrentAccountMid != _libraryAccountMid) return;
            if (!item.IsPlayable)
            { SetStatus(string.IsNullOrWhiteSpace(item.UnavailableReason) ? "此条内容暂不可播放。" : item.UnavailableReason); return; }
            if (item.RoomId > 0) { await OpenLibraryLiveRoomAsync(item.RoomId); return; }
            AccountLibrary.StopRequests();
            _libraryVisible = false;
            AccountLibrary.Visibility = Visibility.Collapsed;
            _videoReturnsToCreator = false;
            _videoReturnsToLibrary = true;
            BeginLibraryPlaylist(item);
            var bookmark = new CreatorPlaybackBookmark
            {
                Bvid = item.Bvid, Title = item.Title, Cid = item.Cid,
                Quality = _preferredQuality, Position = TimeSpan.FromSeconds(Math.Min(604800, Math.Max(0, item.ProgressSeconds))),
                Playing = true, Episode = item.EpisodeId > 0 ? item : null
            };
            await OpenVideoAsync(item.Bvid, item.Title, bookmark);
        }

        private void ReturnToAccountLibraryFromVideo(bool restoreFocus = true)
        {
            _videoReturnsToLibrary = false;
            GoHome();
            if (!_api.IsLoggedIn || CurrentAccountMid != _libraryAccountMid)
            { ClearAccountLibraryNavigation(true); return; }
            ShowAccountLibrarySurface(restoreFocus);
        }

        private async Task CloseAccountLibraryAsync()
        {
            if (!_libraryVisible) return;
            var previous = _libraryReturn;
            ClearAccountLibraryNavigation();
            if (previous?.CreatorVisible == true)
            {
                GoHome();
                _videoReturnsToCreator = previous.VideoReturnsToCreator;
                ShowCreatorSurface();
                return;
            }
            var bookmark = previous?.Playback;
            if (bookmark == null) { GoHome(); return; }
            _videoReturnsToCreator = previous.VideoReturnsToCreator;
            if (_watching && _video?.Bvid == bookmark.Bvid && _currentCid == bookmark.Cid
                && (_playingEpisodeItem?.EpisodeId ?? 0) == (bookmark.Episode?.EpisodeId ?? 0) && _media.Source != null)
            {
                WatchView.Visibility = Visibility.Visible;
                Header.Visibility = Footer.Visibility = HomeView.Visibility = CreatorHub.Visibility = Visibility.Collapsed;
                Root.Padding = new Thickness(0);
                _wantsPlayback = _resumeAfterOpen = bookmark.Playing;
                var source = _media.Source;
                int generation = _partGeneration;
                if (bookmark.Playing) await PlayWithDisplayAsync(); else _media.Pause();
                if (_disposed || !_watching || _libraryVisible || _creatorVisible || source != _media.Source
                    || generation != _partGeneration) return;
                UpdatePlaybackUi(); ShowControls(); RestoreNavigationFocus();
            }
            else await OpenVideoAsync(bookmark.Bvid, bookmark.Title, bookmark);
        }

        private void ClearAccountLibraryNavigation(bool clearAccount = false)
        {
            AccountLibrary.IsEnabled = true;
            _libraryVisible = _videoReturnsToLibrary = false;
            _libraryReturn = null;
            _libraryPlaylist = null;
            AccountLibrary.StopRequests();
            AccountLibrary.Visibility = Visibility.Collapsed;
            if (clearAccount) { _libraryAccountMid = 0; AccountLibrary.ClearAccount(); }
        }

        private async Task SignOutAccountAsync()
        {
            if (_disposed || _dialogOpen || !_api.IsLoggedIn) return;
            _dialogOpen = true;
            var dialog = new ContentDialog
            {
                Title = "退出登录", Content = "退出此设备的 Bilibili 账号？",
                PrimaryButtonText = "退出登录", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, RequestedTheme = AppTheme.ElementTheme,
                RequiresPointer = RequiresPointer.Never,
                XYFocusKeyboardNavigation = Windows.UI.Xaml.Input.XYFocusKeyboardNavigationMode.Enabled
            };
            _activeGeneralDialog = dialog;
            dialog.Closed += (s, e) => _lastBack = DateTimeOffset.UtcNow;
            try
            {
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                await _api.LogoutAsync();
                ClearAccountLibraryNavigation(true);
                ClearCreatorNavigation();
                GoHome(); UpdateAccount();
                SetStatus("已退出登录并清除本地凭证");
                await RefreshHomeForAccountAsync();
            }
            catch (Exception ex) { if (!_disposed) SetStatus("退出登录失败：" + Friendly(ex)); }
            finally { _activeGeneralDialog = null; _dialogOpen = false; RestoreNavigationFocus(); }
        }

        private Task<PlaybackInfo> GetCurrentPlaybackAsync(VideoDetail video, int quality, CancellationToken token,
            PlaybackAudioMode? audioMode = null, PlaybackVideoCodecPreference? codecPreference = null)
            => _playingEpisodeItem?.EpisodeId > 0
                ? _api.GetEpisodePlaybackAsync(_playingEpisodeItem.EpisodeId, quality, token, audioMode ?? _preferredAudioMode,
                    codecPreference ?? EffectiveVideoCodecPreference)
                : _api.GetPlaybackAsync(video, quality, token, audioMode ?? _preferredAudioMode,
                    codecPreference ?? EffectiveVideoCodecPreference);

        private async Task<PlaybackInfo> GetPreferredPlaybackAsync(VideoDetail video, int preferred, CancellationToken token)
        {
            var playback = await GetCurrentPlaybackAsync(video, preferred, token);
            // The server may advertise a tier which it only returns when queried explicitly.
            var alternatives = playback.AvailableQualities
                .Where(item => item.Id < preferred && item.Id > playback.QualityId && item.IsProbe && item.IsAvailable
                    && PlaybackQualityEntitlement.Badge(item, _api.IsLoggedIn, _api.CurrentUser?.IsPremium == true).Length == 0)
                .OrderByDescending(item => item.Id).Take(3).ToArray();
            if (alternatives.Length == 0) return playback;
            using (var probe = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                probe.CancelAfter(TimeSpan.FromSeconds(4));
                foreach (var quality in alternatives)
                {
                    if (quality.Id <= playback.QualityId) break;
                    try
                    {
                        var candidate = await GetCurrentPlaybackAsync(video, quality.Id, probe.Token);
                        token.ThrowIfCancellationRequested();
                        if (candidate.QualityId <= quality.Id && candidate.QualityId > playback.QualityId)
                        {
                            // Keep menu entries from the original, wider catalogue.
                            var options = candidate.AvailableQualities.Concat(playback.AvailableQualities)
                                .GroupBy(item => item.Id).Select(group => group.First()).OrderByDescending(item => item.Id).ToArray();
                            candidate.AvailableQualities = options;
                            var label = options.FirstOrDefault(item => item.Id == preferred)?.Label;
                            candidate.QualityNotice = (label ?? "首选画质") + " 此次不可用，实际播放 " + candidate.Quality + "。";
                            playback = candidate;
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && probe.IsCancellationRequested) { break; }
                    catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is OutOfMemoryException))
                    { PlaybackDiagnosticsLog.Record("preferred-quality-probe-failed qn=" + quality.Id + " hresult=" + ex.HResult.ToString("X8")); }
                }
            }
            return playback;
        }

        private static VideoDetail EpisodeVideoDetail(AccountLibraryItem item)
        {
            if (item == null || item.EpisodeId <= 0 || item.Aid <= 0 || item.Cid <= 0)
                throw new InvalidOperationException("剧集未提供完整的播放信息，请返回个人中心刷新重试。");
            return new VideoDetail
            {
                Aid = item.Aid, Bvid = item.Bvid, Cid = item.Cid, Title = item.Title,
                CoverUrl = item.CoverUrl, Owner = item.Owner, OwnerMid = item.OwnerMid,
                OwnerAvatarUrl = item.OwnerAvatarUrl, PlayText = item.PlayText, DurationText = item.DurationText,
                Parts = new[] { new VideoPart { Cid = item.Cid, Title = item.Title, Page = 1 } }
            };
        }
    }
}
