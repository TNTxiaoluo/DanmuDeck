using System;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Services;
using Newtonsoft.Json.Linq;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    // 投屏: the phone 哔哩哔哩 app casts to this console (Services/CastReceiver).
    // Bilibili videos, episodes and live rooms open in this app's own player
    // with danmaku; any other media URL plays in a simple full-screen panel.
    public sealed partial class MainPage
    {
        private CastReceiver _cast;
        private MediaPlayer _directCastPlayer;
        private bool _castResumeHooked;

        private async void StartCastReceiver()
        {
            if (!_castResumeHooked)
            {
                _castResumeHooked = true;
                // Suspension closes the console's sockets; listen again on resume.
                Application.Current.Resuming += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { StopCastReceiver(); StartCastReceiver(); }); };
            }
            if (_disposed || _cast != null || !CastReceiver.Enabled) return;
            var receiver = new CastReceiver(HandleCastCommandAsync, ReadCastStatus);
            _cast = receiver;
            try { await receiver.StartAsync(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("cast-start-failed hresult=" + ex.HResult.ToString("X8"));
                if (_cast == receiver) _cast = null;
                receiver.Dispose();
            }
        }

        private void StopCastReceiver()
        {
            var receiver = _cast; _cast = null;
            try { receiver?.Dispose(); } catch (Exception) { }
        }

        private string CastReceiverStateText()
        {
            if (!CastReceiver.Enabled) return "已关闭";
            var receiver = _cast;
            if (receiver == null || !receiver.Running) return "未能启动" + (receiver != null && receiver.Failure.Length > 0 ? "：" + receiver.Failure : "");
            return "「" + CastReceiver.DeviceName + "」" + (receiver.Address.Length > 0 ? " · " + receiver.Address : "")
                + (receiver.Failure.Length > 0 ? " · " + receiver.Failure : "");
        }

        // Runs on the receiver's timer thread: MediaPlayer is agile, XAML is not touched.
        private CastStatus ReadCastStatus()
        {
            try
            {
                var direct = _directCastPlayer;
                var session = direct?.PlaybackSession ?? (_watching && _media.Source != null ? _media.PlaybackSession : null);
                if (session != null)
                {
                    var state = session.PlaybackState;
                    return new CastStatus
                    {
                        State = state == MediaPlaybackState.Playing ? 4 : state == MediaPlaybackState.Opening || state == MediaPlaybackState.Buffering ? 3 : 5,
                        Position = session.Position.TotalSeconds, Duration = session.NaturalDuration.TotalSeconds,
                        Volume = (int)Math.Round((direct ?? _media).Volume * 100)
                    };
                }
                int live = LiveHub.CastPlayState();
                if (live > 0) return new CastStatus { State = live };
            }
            catch (Exception) { }
            return new CastStatus { State = 7 };
        }

        private async Task<JObject> HandleCastCommandAsync(CastCommand command)
        {
            var completion = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try { completion.TrySetResult(_disposed ? null : await ExecuteCastAsync(command)); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            return await completion.Task;
        }

        private static long CastNumber(JObject parameters, params string[] names)
        {
            foreach (var name in names)
            {
                var token = parameters?[name];
                if (token == null || token.Type == JTokenType.Null) continue;
                long value;
                if (long.TryParse(token.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value) && value > 0)
                    return value;
            }
            return 0;
        }

        private async Task<JObject> ExecuteCastAsync(CastCommand command)
        {
            var p = command.Parameters;
            bool live = LiveHub.IsPlayingRoom && _liveVisible;
            switch (command.Action)
            {
                case "Play": await CastPlayAsync(p); return null;
                case "PlayDirectUrl": await CastDirectUrlAsync(p.Value<string>("url"), p.Value<string>("title")); return null;
                case "Pause":
                    if (_directCastPlayer != null) _directCastPlayer.Pause();
                    else if (RemoteMediaSurface) PauseFromRemote();
                    else if (live) LiveHub.SetPlayingFromCast(false);
                    break;
                case "Resume":
                    if (_directCastPlayer != null) _directCastPlayer.Play();
                    else if (RemoteMediaSurface) await PlayFromRemoteAsync();
                    else if (live) LiveHub.SetPlayingFromCast(true);
                    break;
                case "Stop":
                    if (_directCastPlayer != null) FinishTvPanel(false);
                    else if (_watching) { PauseFromRemote(); GoHome(); }
                    else if (live) LiveHub.LeaveRoomFromCast();
                    break;
                case "Seek":
                    double seconds = p.Value<double?>("seekTs") ?? p.Value<double?>("position") ?? 0;
                    var target = TimeSpan.FromSeconds(Math.Max(0, seconds));
                    if (_directCastPlayer != null) _directCastPlayer.PlaybackSession.Position = target;
                    else if (RemoteMediaSurface) { _media.PlaybackSession.Position = target; ShowControls(); }
                    break;
                case "SwitchDanmaku":
                    bool open = p.Value<bool?>("open") ?? true;
                    if (live) LiveHub.SetDanmakuFromCast(open);
                    else
                    {
                        ApplyDanmakuEnabled(open);
                        try { _danmakuSettingsStore.SaveEnabled(open); } catch (Exception) { }
                    }
                    break;
                case "SetVolume":
                    int volume = (int)Math.Max(0, Math.Min(100, p.Value<double?>("volume") ?? 50));
                    if (_directCastPlayer != null) _directCastPlayer.Volume = volume / 100.0;
                    else if (_watching) { _media.IsMuted = false; VolumeSlider.Value = volume; UpdateVolumeLabel(); }
                    break;
                case "SwitchSpeed":
                    double speed = p.Value<double?>("speed") ?? p.Value<double?>("userDesireSpeed") ?? 1;
                    try { _playbackSpeed.Select(speed); ApplyPlaybackSpeed(); }
                    catch (ArgumentOutOfRangeException) { }
                    return new JObject { ["currSpeed"] = _playbackSpeed.Selected, ["supportSpeedList"] = new JArray(0.5, 0.75, 1, 1.25, 1.5, 2) };
            }
            return null;
        }

        private async Task CloseCastBlockingPanelAsync()
        {
            if (IsTvPanelOpen) { FinishTvPanel(false); await Task.Delay(80); }
        }

        private async Task CastPlayAsync(JObject p)
        {
            await CloseCastBlockingPanelAsync();
            if (_dialogOpen) { SetStatus("收到投屏，请先关闭当前对话框。"); return; }
            string title = p.Value<string>("title") ?? "";
            long room = CastNumber(p, "roomId", "room_id");
            long epid = CastNumber(p, "epId", "epid", "ep_id");
            long aid = CastNumber(p, "aid", "avid");
            long cid = CastNumber(p, "cid");
            double seek = Math.Max(0, Math.Min(604800, p.Value<double?>("seekTs") ?? 0));
            PlaybackDiagnosticsLog.Record("cast-play room=" + room + " ep=" + epid + " aid=" + aid + " cid=" + cid + " seek=" + seek.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
            if (room > 0)
            {
                SetStatus("手机投屏：正在进入直播间 " + room);
                await SelectSectionAsync(HomeSection.Live);
                for (int i = 0; i < 80 && LiveHub.IsBrowseBusy; ++i) await Task.Delay(100);
                if (_disposed || !_liveVisible) return;
                await LiveHub.OpenRoomFromCastAsync(room);
                return;
            }
            PrepareCastVideoSurface();
            if (epid > 0)
            {
                try
                {
                    var season = await _api.GetPublicSeasonDetailAsync(0, epid);
                    var item = season.Episodes.FirstOrDefault(episode => episode.EpisodeId == epid);
                    if (item == null || !item.IsPlayable) { SetStatus(item?.UnavailableReason ?? "手机投屏的剧集暂不可播放。"); return; }
                    await OpenVideoAsync(item.Bvid, item.Title, new CreatorPlaybackBookmark
                    {
                        Bvid = item.Bvid, Title = item.Title, Episode = item, Cid = item.Cid, Quality = _preferredQuality,
                        Playing = true, Position = TimeSpan.FromSeconds(seek)
                    });
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { SetStatus("手机投屏的剧集未能打开：" + Friendly(ex)); }
                return;
            }
            string bvid = p.Value<string>("bvid");
            if (string.IsNullOrWhiteSpace(bvid) || !System.Text.RegularExpressions.Regex.IsMatch(bvid, "^BV[0-9A-Za-z]{10}$"))
                bvid = aid > 0 ? BvidConverter.FromAid(aid) : null;
            if (bvid == null) { SetStatus("暂不支持这种投屏内容。"); return; }
            await OpenVideoAsync(bvid, title, new CreatorPlaybackBookmark
            {
                Bvid = bvid, Title = title, Cid = cid, Quality = _preferredQuality, Playing = true, Position = TimeSpan.FromSeconds(seek)
            });
        }

        // A cast replaces whatever is on screen; Back then returns home.
        private void PrepareCastVideoSurface()
        {
            if (_libraryVisible)
            {
                AccountLibrary.StopRequests();
                _libraryVisible = false;
                AccountLibrary.Visibility = Visibility.Collapsed;
            }
            if (_creatorVisible)
            {
                CreatorHub.StopRequests();
                _creatorVisible = false;
                CreatorHub.Visibility = Visibility.Collapsed;
            }
            _videoReturnsToCreator = _videoReturnsToLibrary = false;
        }

        private async Task CastDirectUrlAsync(string url, string title)
        {
            Uri uri;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            { SetStatus("手机投屏的地址无法播放。"); return; }
            await CloseCastBlockingPanelAsync();
            if (_dialogOpen) { SetStatus("收到投屏，请先关闭当前对话框。"); return; }
            if (_watching) { PauseFromRemote(); GoHome(); }
            else if (_liveVisible && LiveHub.IsPlayingRoom) LiveHub.LeaveRoomFromCast();
            var element = new MediaPlayerElement { AreTransportControlsEnabled = false, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform, Height = 560 };
            var player = new MediaPlayer { AutoPlay = true };
            var toggle = CreateTvPanelRow("暂停 / 继续", () =>
            {
                try { if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause(); else player.Play(); } catch (Exception) { }
            });
            var status = new TextBlock { Text = "正在打开…", Foreground = (Windows.UI.Xaml.Media.Brush)AppTheme.Resource("ThBFFB7BECE"), FontSize = 16 };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(element); content.Children.Add(status); content.Children.Add(toggle);
            player.MediaFailed += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => status.Text = "播放失败（" + e.Error + "）。这类投屏地址可能需要来源 App 的权限。"); };
            player.PlaybackSession.PlaybackStateChanged += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            { try { status.Text = s.PlaybackState == MediaPlaybackState.Playing ? "播放中" : s.PlaybackState == MediaPlaybackState.Paused ? "已暂停" : "正在缓冲…"; } catch (Exception) { } }); };
            element.SetMediaPlayer(player);
            player.Source = MediaSource.CreateFromUri(uri);
            _directCastPlayer = player;
            PlaybackDiagnosticsLog.Record("cast-direct-url host=" + uri.Host);
            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN;
            TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            try { await ShowTvPanelAsync("手机投屏" + (string.IsNullOrWhiteSpace(title) ? "" : " · " + title) + " · B 结束", content, new[] { toggle }, toggle); }
            finally
            {
                if (_directCastPlayer == player) _directCastPlayer = null;
                try { element.SetMediaPlayer(null); player.Pause(); player.Source = null; player.Dispose(); } catch (Exception) { }
                TvPanelBox.Width = width;
                TvPanelBox.HorizontalAlignment = alignment;
            }
        }
    }

    internal static class BvidConverter
    {
        private const string Alphabet = "FcwAPNKTMug3GV5Lj7EJnHpWsx4tb8haYeviqBz6rkCy12mUSDQX9RdoZf";

        // The website's av→BV mapping (2024 form, 51-bit ids).
        internal static string FromAid(long aid)
        {
            if (aid <= 0) return null;
            var chars = "BV1000000000".ToCharArray();
            long value = ((1L << 51) | aid) ^ 23442827791579L;
            for (int index = 11; value > 0 && index >= 3; --index) { chars[index] = Alphabet[(int)(value % 58)]; value /= 58; }
            char swap = chars[3]; chars[3] = chars[9]; chars[9] = swap;
            swap = chars[4]; chars[4] = chars[7]; chars[7] = swap;
            return new string(chars);
        }
    }
}
