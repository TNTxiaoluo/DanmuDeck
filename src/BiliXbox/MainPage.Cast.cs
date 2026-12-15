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

        // Retail Xbox does not let UWP apps accept inbound LAN connections, so on
        // Xbox the local phone-cast receiver only runs in developer-mode test builds
        // (Store builds cast through DanmuDeck Relay). Windows has no such limit:
        // the receiver runs there in every build.
        private static bool LanFeaturesAvailable => !RetailSimulation.BlockListeners && (AppVersionInfo.IsTestBuild || DeviceLabel.IsDesktop);

        private async void StartCastReceiver()
        {
            if (!LanFeaturesAvailable) return;
            if (!_castResumeHooked)
            {
                _castResumeHooked = true;
                // Suspension closes the console's sockets; listen again on resume.
                Application.Current.Resuming += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { StopCastReceiver(); StartCastReceiver(); }); };
            }
            if (_disposed || _cast != null || !CastReceiver.Enabled || RelayOnline) return;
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
            _api.CastGrant = null;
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
                        Volume = (int)Math.Round((direct ?? _media).Volume * 100),
                        Speed = direct == null ? _playbackSpeed.Selected : (double?)null,
                        Danmaku = direct == null ? _danmakuShownForCast : (bool?)null,
                        Quality = direct == null ? CastQualityInfo() : null,
                        Episode = direct == null ? CastEpisodeInfo() : null
                    };
                }
                int live = LiveHub.CastPlayState();
                if (live > 0) return new CastStatus { State = live };
            }
            catch (Exception) { }
            return new CastStatus { State = 7 };
        }

        private volatile bool _danmakuShownForCast = true;
        private long _castContentType = 1, _castSeasonId;

        // OnQnSwitch payload: the qualities the real player can switch to now.
        // Read on the cast timer thread: plain fields only, no UI elements.
        private JObject CastQualityInfo()
        {
            var playback = _playback;
            if (playback == null || playback.QualityId <= 0) return null;
            bool loggedIn = _api.IsLoggedIn, premium = _api.CurrentUser?.IsPremium == true;
            // With a phone grant the server already filtered tiers by the phone account.
            bool granted = _api.HasCastGrantFor(_currentCid, _playingEpisodeItem?.EpisodeId ?? 0);
            var list = new JArray();
            foreach (var option in playback.AvailableQualities)
            {
                if (option == null || !option.IsVisible || !option.IsAvailable) continue;
                if (!granted && PlaybackQualityEntitlement.Badge(option, loggedIn, premium).Length > 0) continue;
                list.Add(new JObject
                {
                    ["description"] = option.Label, ["displayDesc"] = option.Label, ["needLogin"] = option.RequiresLogin,
                    ["needVip"] = option.RequiresPremium, ["quality"] = option.Id, ["superscript"] = ""
                });
            }
            if (list.Count == 0) return null;
            return new JObject { ["curQn"] = playback.QualityId, ["supportQnList"] = list, ["userDesireQn"] = playback.QualityId };
        }

        private JObject CastEpisodeInfo()
        {
            var video = _video;
            if (video == null || _currentCid <= 0) return null;
            var episode = _playingEpisodeItem;
            return new JObject
            {
                ["playItem"] = new JObject
                {
                    ["aid"] = video.Aid, ["cid"] = _currentCid, ["contentType"] = _castContentType,
                    ["epId"] = episode?.EpisodeId ?? 0, ["seasonId"] = episode?.SeasonId ?? _castSeasonId
                },
                ["qnDesc"] = CastQualityInfo(),
                ["title"] = video.Title ?? ""
            };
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
                    _api.CastGrant = null;
                    if (_directCastPlayer != null) FinishTvPanel(false);
                    else if (_watching) { PauseFromRemote(); GoHome(); }
                    else if (live) LiveHub.LeaveRoomFromCast();
                    break;
                case "Seek":
                    double seconds = p.Value<double?>("seekTs") ?? p.Value<double?>("position") ?? 0;
                    var target = TimeSpan.FromSeconds(Math.Max(0, seconds));
                    if (_directCastPlayer != null) { _directCastPlayer.PlaybackSession.Position = target; _castDanmaku?.Reset(); }
                    else if (RemoteMediaSurface) { _media.PlaybackSession.Position = target; ShowControls(); }
                    break;
                case "SwitchDanmaku":
                    bool open = p.Value<bool?>("open") ?? true;
                    if (_castDirectToggleDanmaku != null) _castDirectToggleDanmaku(open);
                    else if (live) LiveHub.SetDanmakuFromCast(open);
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
                case "SwitchQn":
                    int qn = (int)CastNumber(p, "qn", "quality");
                    if (qn > 0 && RemoteMediaSurface) await SelectQualityAsync(qn);
                    return null;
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
            long epid = CastNumber(p, "epId", "epid", "ep_id", "eid");
            long aid = CastNumber(p, "aid", "avid");
            long cid = CastNumber(p, "cid");
            double seek = Math.Max(0, Math.Min(604800, p.Value<double?>("seekTs") ?? p.Value<double?>("sk") ?? 0));
            _castContentType = Math.Max(1, CastNumber(p, "contentType"));
            // Phone-account playback: the access key stays in memory for this cast only.
            string accessKey = CastReceiver.PhoneAccountPlayback ? (p.Value<string>("accessKey") ?? p.Value<string>("access_key") ?? "") : "";
            long desireQn = CastNumber(p, "userDesireQn", "qn");
            _api.CastGrant = null;
            _castSeasonId = CastNumber(p, "seasonId", "season_id");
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
                    bool episodeGrant = accessKey.Length > 0;
                    if (episodeGrant) _api.CastGrant = new CastPlaybackGrant(accessKey, aid, cid > 0 ? cid : item.Cid, epid, _castSeasonId);
                    PlaybackDiagnosticsLog.Record("cast-grant mode=" + (episodeGrant ? "phone-account" : "console-account") + " ep=" + epid);
                    await OpenVideoAsync(item.Bvid, item.Title, new CreatorPlaybackBookmark
                    {
                        Bvid = item.Bvid, Title = item.Title, Episode = item, Cid = item.Cid, Quality = episodeGrant && desireQn > 0 ? (int)desireQn : _preferredQuality,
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
            bool videoGrant = accessKey.Length > 0 && aid > 0 && cid > 0;
            if (videoGrant) _api.CastGrant = new CastPlaybackGrant(accessKey, aid, cid, 0, _castSeasonId);
            PlaybackDiagnosticsLog.Record("cast-grant mode=" + (videoGrant ? "phone-account" : "console-account") + " aid=" + aid + " desireQn=" + desireQn);
            await OpenVideoAsync(bvid, title, new CreatorPlaybackBookmark
            {
                Bvid = bvid, Title = title, Cid = cid, Quality = videoGrant && desireQn > 0 ? (int)desireQn : _preferredQuality, Playing = true, Position = TimeSpan.FromSeconds(seek)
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

        // Plain DLNA (the phone app sometimes casts a CDN link instead of
        // NVA). A Bilibili CDN path carries the cid; with the title the video
        // is looked up and opened in the normal player. Otherwise the link
        // plays full screen with the player's look, danmaku from the cid,
        // LB/RB (hold for continuous) and ←/→ seeking.
        private async Task CastDirectUrlAsync(string url, string title)
        {
            Uri uri;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            { SetStatus("手机投屏的地址无法播放。"); return; }
            long cid = CastUrlCid(uri);
            PlaybackDiagnosticsLog.Record("cast-direct-url host=" + uri.Host + " path=" + uri.AbsolutePath + " cid=" + cid);
            await CloseCastBlockingPanelAsync();
            if (_dialogOpen) { SetStatus("收到投屏，请先关闭当前对话框。"); return; }
            if (cid > 0 && !string.IsNullOrWhiteSpace(title))
            {
                SetStatus("手机投屏：正在查找「" + title + "」…");
                var found = await FindCastVideoAsync(title, cid);
                if (found != null)
                {
                    PlaybackDiagnosticsLog.Record("cast-direct-resolved bvid=" + found + " cid=" + cid);
                    PrepareCastVideoSurface();
                    await OpenVideoAsync(found, title, new CreatorPlaybackBookmark { Bvid = found, Title = title, Cid = cid, Quality = _preferredQuality, Playing = true });
                    return;
                }
                SetStatus("");
            }
            if (_watching) { PauseFromRemote(); GoHome(); }
            else if (_liveVisible && LiveHub.IsPlayingRoom) LiveHub.LeaveRoomFromCast();
            await ShowCastDirectPlayerAsync(uri, title, cid);
        }

        private static long CastUrlCid(Uri uri)
        {
            var match = System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath, @"/upgcxcode/\d+/\d+/(\d+)/");
            long cid;
            return match.Success && long.TryParse(match.Groups[1].Value, out cid) ? cid : 0;
        }

        // Search the title and keep the result whose part has this cid.
        private async Task<string> FindCastVideoAsync(string title, long cid)
        {
            try
            {
                using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8)))
                {
                    var results = await _api.SearchAsync(title, 1, cts.Token);
                    foreach (var item in results.Where(item => !string.IsNullOrWhiteSpace(item.Bvid)).Take(6))
                    {
                        var video = await _api.GetVideoAsync(item.Bvid, cts.Token);
                        if (video.Cid == cid || video.Parts.Any(part => part.Cid == cid)) return video.Bvid;
                    }
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("cast-direct-resolve-failed error=" + ex.GetType().Name); }
            return null;
        }

        private DanmakuOverlay _castDanmaku;

        private async Task ShowCastDirectPlayerAsync(Uri uri, string title, long cid)
        {
            var white = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.White);
            var dim = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xB7, 0xBE, 0xCE));
            var pink = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFB, 0x72, 0x99));
            double screenWidth = TvPanelLayer.ActualWidth > 0 ? TvPanelLayer.ActualWidth : 1920;
            double screenHeight = TvPanelLayer.ActualHeight > 0 ? TvPanelLayer.ActualHeight : 1080;
            var surface = new Grid { Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Black), Width = screenWidth, Height = screenHeight };
            var element = new MediaPlayerElement { AreTransportControlsEnabled = false, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform, IsTabStop = false };
            surface.Children.Add(element);
            var overlay = new DanmakuOverlay { IsHitTestVisible = false };
            try { overlay.ApplySettings(_danmakuSettings, _danmakuCloudRules); } catch (Exception) { }
            bool danmakuOn = _danmakuSettingsStore.LoadEnabled();
            overlay.Visibility = danmakuOn ? Visibility.Visible : Visibility.Collapsed;
            surface.Children.Add(overlay);
            _castDanmaku = overlay;
            // Bottom chrome like the player: gradient, title, progress, time, keys.
            var chrome = new Grid { VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(72, 80, 72, 44) };
            chrome.Background = new Windows.UI.Xaml.Media.LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1),
                GradientStops =
                {
                    new Windows.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 0 },
                    new Windows.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(220, 0, 0, 0), Offset = 1 }
                }
            };
            var chromeStack = new StackPanel { Spacing = 14 };
            chrome.Children.Add(chromeStack);
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            heading.Children.Add(new Border
            {
                Background = pink, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 4), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "手机投屏", FontSize = 16, Foreground = white, FontWeight = Windows.UI.Text.FontWeights.SemiBold }
            });
            heading.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(title) ? "正在播放" : title, FontSize = 30, FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = white, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, MaxWidth = Math.Max(400, screenWidth - 400)
            });
            chromeStack.Children.Add(heading);
            var progress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, Foreground = pink, Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(80, 255, 255, 255)) };
            chromeStack.Children.Add(progress);
            var infoRow = new Grid();
            infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var time = new TextBlock { FontSize = 20, Foreground = white, Text = "正在打开…" };
            var keys = new TextBlock
            {
                FontSize = 18, Foreground = dim, HorizontalAlignment = HorizontalAlignment.Right,
                Text = ControlHints.CastPlayback
            };
            Grid.SetColumn(keys, 1);
            infoRow.Children.Add(time); infoRow.Children.Add(keys);
            chromeStack.Children.Add(infoRow);
            surface.Children.Add(chrome);
            var toast = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(14),
                Padding = new Thickness(28, 14, 28, 16), Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(190, 0, 0, 0)),
                Visibility = Visibility.Collapsed, Child = new TextBlock { FontSize = 28, Foreground = white }
            };
            surface.Children.Add(toast);
            // The panel needs one focusable row; it covers the whole picture so
            // A anywhere toggles playback.
            var player = new MediaPlayer { AutoPlay = true };
            Button surfaceButton = null;
            surfaceButton = CreateTvPanelRow("", () => TogglePlay());
            surfaceButton.Opacity = 0; surfaceButton.Width = screenWidth; surfaceButton.Height = screenHeight; surfaceButton.Margin = new Thickness(0);
            surface.Children.Insert(0, surfaceButton);

            var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            DateTimeOffset lastActivity = DateTimeOffset.UtcNow, toastUntil = DateTimeOffset.MinValue;
            void Wake() { lastActivity = DateTimeOffset.UtcNow; chrome.Opacity = 1; }
            void Toast(string text) { ((TextBlock)toast.Child).Text = text; toast.Visibility = Visibility.Visible; toastUntil = DateTimeOffset.UtcNow.AddSeconds(1.2); }
            void TogglePlay()
            {
                Wake();
                try
                {
                    if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) { player.Pause(); Toast("已暂停"); }
                    else { player.Play(); Toast("继续播放"); }
                }
                catch (Exception) { }
            }
            void Seek(double seconds)
            {
                Wake();
                try
                {
                    var session = player.PlaybackSession;
                    double duration = session.NaturalDuration.TotalSeconds;
                    double target = Math.Max(0, session.Position.TotalSeconds + seconds);
                    if (duration > 0) target = Math.Min(duration - 1, target);
                    session.Position = TimeSpan.FromSeconds(target);
                    overlay.Reset();
                    Toast((seconds < 0 ? "⏪ " : "⏩ ") + MediaTimeFormatter.Format(TimeSpan.FromSeconds(target)));
                }
                catch (Exception) { }
            }
            void ToggleDanmaku()
            {
                danmakuOn = !danmakuOn;
                overlay.Visibility = danmakuOn ? Visibility.Visible : Visibility.Collapsed;
                Toast(danmakuOn ? "弹幕 开" : "弹幕 关");
            }
            _castDirectToggleDanmaku = open => { if (open != danmakuOn) ToggleDanmaku(); };
            _castDirectSeek = Seek;

            // Hold LB/RB: seek every 200 ms, faster the longer it is held.
            var hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            int holdDirection = 0; DateTimeOffset holdStart = DateTimeOffset.MinValue;
            hold.Tick += (s, e) =>
            {
                bool held = false;
                try
                {
                    var buttons = _activeGamepad?.GetCurrentReading().Buttons ?? Windows.Gaming.Input.GamepadButtons.None;
                    held = (buttons & (holdDirection < 0 ? Windows.Gaming.Input.GamepadButtons.LeftShoulder : Windows.Gaming.Input.GamepadButtons.RightShoulder)) != 0;
                }
                catch (Exception) { }
                if (!held) { hold.Stop(); holdDirection = 0; return; }
                double elapsed = (DateTimeOffset.UtcNow - holdStart).TotalSeconds;
                if (elapsed < 0.45) return;
                Seek(holdDirection * (elapsed < 2 ? 5 : elapsed < 5 ? 15 : 30));
            };
            _tvPanelKeyHandler = (key, repeat) =>
            {
                if (key == Windows.System.VirtualKey.GamepadX) { if (!repeat) ToggleDanmaku(); return true; }
                int direction = key == Windows.System.VirtualKey.GamepadLeftShoulder ? -1 : key == Windows.System.VirtualKey.GamepadRightShoulder ? 1 : 0;
                if (direction == 0) return false;
                if (repeat) return true;
                Seek(direction * 10);
                holdDirection = direction; holdStart = DateTimeOffset.UtcNow; hold.Start();
                return true;
            };
            _tvPanelGridNavigation = (direction, focused) =>
            {
                if (direction == PlayerDirection.Left) Seek(-10);
                else if (direction == PlayerDirection.Right) Seek(10);
                else Wake();
                return true;
            };

            player.MediaFailed += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => time.Text = "播放失败（" + e.Error + "）。这类投屏地址可能需要来源 App 的权限。"); };
            clock.Tick += (s, e) =>
            {
                try
                {
                    var session = player.PlaybackSession;
                    bool playing = session.PlaybackState == MediaPlaybackState.Playing;
                    double duration = session.NaturalDuration.TotalSeconds, position = session.Position.TotalSeconds;
                    overlay.Update(session.Position, playing && danmakuOn, session.PlaybackRate);
                    if (duration > 0)
                    {
                        progress.Value = Math.Max(0, Math.Min(1, position / duration));
                        time.Text = MediaTimeFormatter.Format(session.Position) + " / " + MediaTimeFormatter.Format(session.NaturalDuration)
                            + (playing ? "" : session.PlaybackState == MediaPlaybackState.Paused ? "    已暂停" : "    正在缓冲…");
                    }
                    if (!playing) lastActivity = DateTimeOffset.UtcNow;
                    chrome.Opacity = DateTimeOffset.UtcNow - lastActivity > TimeSpan.FromSeconds(4) ? 0 : 1;
                    if (toast.Visibility == Visibility.Visible && DateTimeOffset.UtcNow > toastUntil) toast.Visibility = Visibility.Collapsed;
                }
                catch (Exception) { }
            };
            element.SetMediaPlayer(player);
            player.Source = MediaSource.CreateFromUri(uri);
            _directCastPlayer = player;
            if (cid > 0)
            {
                var ignored = LoadCastDanmakuAsync(overlay, cid);
            }

            // Full-screen: hide the panel's title row and padding meanwhile.
            var titleRow = TvPanelTitle.Parent as FrameworkElement;
            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            var padding = TvPanelBox.Padding;
            var background = TvPanelBox.Background;
            TvPanelBox.Width = double.NaN;
            TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            TvPanelBox.Padding = new Thickness(0);
            TvPanelBox.Background = surface.Background;
            if (titleRow != null) titleRow.Visibility = Visibility.Collapsed;
            TvPanelScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            TvPanelScroll.VerticalScrollMode = ScrollMode.Disabled;
            clock.Start();
            SuppressInterfaceDim(true);
            try { await ShowTvPanelAsync("手机投屏", surface, new[] { surfaceButton }, surfaceButton); }
            finally
            {
                SuppressInterfaceDim(false);
                clock.Stop(); hold.Stop();
                _tvPanelKeyHandler = null; _tvPanelGridNavigation = null;
                _castDirectToggleDanmaku = null; _castDirectSeek = null;
                if (_castDanmaku == overlay) _castDanmaku = null;
                if (_directCastPlayer == player) _directCastPlayer = null;
                try { element.SetMediaPlayer(null); player.Pause(); player.Source = null; player.Dispose(); } catch (Exception) { }
                try { overlay.Dispose(); } catch (Exception) { }
                TvPanelBox.Width = width;
                TvPanelBox.HorizontalAlignment = alignment;
                TvPanelBox.Padding = padding;
                TvPanelBox.Background = background;
                if (titleRow != null) titleRow.Visibility = Visibility.Visible;
                TvPanelScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                TvPanelScroll.VerticalScrollMode = ScrollMode.Enabled;
            }
        }

        private Action<bool> _castDirectToggleDanmaku;
        private Action<double> _castDirectSeek;

        private async Task LoadCastDanmakuAsync(DanmakuOverlay overlay, long cid)
        {
            try
            {
                var items = await _api.GetDanmakuAsync(cid);
                if (_castDanmaku == overlay) overlay.Load(items);
                PlaybackDiagnosticsLog.Record("cast-direct-danmaku cid=" + cid + " count=" + items.Count);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("cast-direct-danmaku-failed cid=" + cid + " error=" + ex.GetType().Name); }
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
