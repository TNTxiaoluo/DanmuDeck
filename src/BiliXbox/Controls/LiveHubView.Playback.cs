using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using FFmpegInteropX;
using Windows.Foundation.Collections;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Input;
using Windows.Web.Http;

namespace BiliXbox.Controls
{
    public sealed partial class LiveHubView
    {
        private MediaPlayer _player;
        private MediaSource _liveMediaSource;
        // FFmpeg rejected the SDR live stream for this room; stay on the
        // native adaptive pipeline until the room is left.
        private bool _sdrFfmpegUnavailable;
        private AdaptiveMediaSource _adaptive;
        private HttpClient _playHttp;
        private CancellationTokenSource _playCts;
        private LiveDanmakuClient _socket;
        private CancellationTokenSource _chatCts;
        private int _chatGeneration;
        private readonly Stopwatch _liveClock = new Stopwatch();
        private DateTimeOffset _lastActivity = DateTimeOffset.UtcNow;
        private int _overlayAdmissions;
        private readonly LiveMessageQueue<QueuedLiveMessage> _queuedMessages = new LiveMessageQueue<QueuedLiveMessage>();
        private readonly LivePlaybackWatchdog _watchdog = new LivePlaybackWatchdog();
        private bool _liveReloadInFlight;
        // Rotating HDR decoder modes (and the SDR fallback after them) runs
        // without a player for a while. The watchdog must not read that gap
        // as a lost player: its reload would restart LoadPlaybackAsync and
        // reset the mode rotation back to the first HDR transport.
        private int _hdrSwitchDepth;
        private bool HdrSwitching => _hdrSwitchDepth > 0;
        private void BeginHdrSwitch() { ++_hdrSwitchDepth; }
        private void EndHdrSwitch() { if (_hdrSwitchDepth > 0) --_hdrSwitchDepth; }

        private async void ReloadLiveSource(string reason)
        {
            if (_liveReloadInFlight || HdrSwitching || !IsPlayingRoom || _room == null) return;
            int generation = _roomGeneration;
            int quality = _playback?.QualityId > 0 ? _playback.QualityId : 10000;
            bool hdr = _playback?.IsHdr == true;
            double position = 0; string state = "none";
            try { if (_player != null) { position = _player.PlaybackSession.Position.TotalSeconds; state = _player.PlaybackSession.PlaybackState.ToString(); } }
            catch (Exception) { }
            PlaybackDiagnosticsLog.Record("live-auto-reload reason=" + reason + " room=" + _room.Id + " generation=" + generation
                + " quality=" + quality + " attempts=" + _watchdog.Attempts + " state=" + state
                + " position=" + position.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " liveClockMin=" + (_liveClock.Elapsed.TotalMinutes).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
            MarkLiveHostFailed(reason);
            _liveReloadInFlight = true;
            try { await LoadPlaybackAsync(quality, generation, hdr); }
            catch (Exception ex) { RecordLive("auto-reload-failed", ex); }
            finally { _liveReloadInFlight = false; }
        }

        private bool RoomCurrent(int generation) => _room != null && generation == _roomGeneration &&
            _roomCts != null && !_roomCts.IsCancellationRequested;

        private async Task OpenRoomAsync(long roomId)
        {
            if (_browseBusy || roomId <= 0) return;
            if (IsPlayingRoom) LeaveRoom(false);
            var browseOwner = _browseCts;
            if (!BrowseCurrent(browseOwner)) return;
            _browseBusy = true; UpdateBrowseActions(); _notice.Text = "正在进入直播间…";
            try
            {
                var room = await _api.GetLiveRoomAsync(roomId, browseOwner.Token);
                if (!BrowseCurrent(browseOwner)) return;
                _room = room; ++_roomGeneration; int generation = _roomGeneration;
                _roomCts = CancellationTokenSource.CreateLinkedTokenSource(_external);
                _roomTitle.Text = room.Title; _roomMeta.Text = room.OwnerName + " · " + room.Area + " · " + room.OnlineText;
                _pane = Pane.None; _quote = null; _gifts = Array.Empty<LiveGift>(); _giftsMid = 0;
                _chatInput.Text = ""; _uncertainChat = ""; ResetChatScroll(); _messages.Items.Clear(); _watchNotice.Text = ControlHints.LivePanelNav;
                _browse.Visibility = Visibility.Collapsed; _watch.Visibility = Visibility.Visible;
                _drawer.Visibility = Visibility.Collapsed; _wantsPlay = true;
                _liveClock.Reset(); _watchdog.Reset(); ResetLiveRoute(); _overlay.Reset(); _overlay.Load(Array.Empty<DanmakuItem>()); _overlayAdmissions = 0;
                _overlay.Visibility = _danmaku ? Visibility.Visible : Visibility.Collapsed;
                WakeChrome(); _tick.Start(); PlaybackChanged?.Invoke(this, EventArgs.Empty); Focus(_play);
                // The room and its chat remain usable when the streamer is
                // offline or media fails; each path reports its own error.
                var chat = ConnectChatAsync(generation);
                if (room.IsLive) ReportWatchedRoom(room.Id, _roomCts.Token);
                if (room.IsLive) await LoadPlaybackAsync(10000, generation);
                else { SetBuffering(false); _watchNotice.Text = "主播暂未开播，可在直播聊天中查看消息。"; }
                await chat;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (BrowseCurrent(browseOwner))
                { if (IsPlayingRoom) { SetBuffering(false); _watchNotice.Text = "直播加载失败：" + Friendly(ex); } else _notice.Text = "无法进入直播间：" + Friendly(ex); }
            }
            finally { if (browseOwner == _browseCts) { _browseBusy = false; UpdateBrowseActions(); } }
        }

        private async Task LoadPlaybackAsync(int quality, int roomGeneration, bool hdr = false)
        {
            if (!RoomCurrent(roomGeneration)) return;
            int attempt = ++_playGeneration;
            Cancel(ref _playCts); var owner = CancellationTokenSource.CreateLinkedTokenSource(_roomCts.Token); _playCts = owner;
            long roomId = _room.Id;
            SetBuffering(true); _qualityButton.IsEnabled = false;
            _watchNotice.Text = "正在读取直播信息…";
            try
            {
                var playback = await _api.GetLivePlaybackAsync(roomId, quality, owner.Token, hdr);
                if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) return;
                string hdrNotice = "";
                if (playback.IsHdr)
                {
                    BeginHdrSwitch();
                    try
                    {
                        _watchNotice.Text = "正在连接 HDR 直播视频…";
                        _hdrMode = 0;
                        _hdrFailure = "";
                        _hdrFatal = false;
                        var hdrCandidates = new[] { playback.Url }.Concat(playback.BackupUrls ?? Array.Empty<string>())
                            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
                        bool attachedHdr = false;
                        while (!attachedHdr && _hdrMode < HdrModeCount)
                        {
                            attachedHdr = await AttachHdrAsync(playback, hdrCandidates, roomId, roomGeneration, attempt, owner.Token);
                            if (attachedHdr || !RoomCurrent(roomGeneration) || attempt != _playGeneration) break;
                            if (_hdrFatal || _hdrMode + 1 >= HdrModeCount) break;
                            ++_hdrMode;
                            _hdrFailure = "";
                            RecordLive("hdr-mode-retry mode=" + CurrentHdrModeName + " from=attach");
                        }
                        if (attachedHdr) return;
                        if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) return;
                        // HDR could not start: release the failed attempt, return
                        // the HDMI output to normal, then keep watching in SDR.
                        DisposeMedia();
                        hdrNotice = "HDR 播放失败" + (string.IsNullOrWhiteSpace(_hdrFailure) ? "" : "（" + _hdrFailure + "）") + "，已改用 SDR。";
                        _hdrFailure = "";
                        playback = await _api.GetLivePlaybackAsync(roomId, quality, owner.Token);
                        if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) return;
                    }
                    finally { EndHdrSwitch(); }
                }
                else if (!string.IsNullOrWhiteSpace(_hdrFailure))
                {
                    // An asynchronous HDR attempt exhausted its decoder modes;
                    // report why and continue with the SDR stream.
                    hdrNotice = "HDR 播放失败（" + _hdrFailure + "），已改用 SDR。";
                    _hdrFailure = "";
                }
                _watchNotice.Text = "正在连接直播视频…";
                var candidates = await RankLiveCandidatesAsync(new[] { playback.Url }.Concat(playback.BackupUrls ?? Array.Empty<string>())
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray(), roomId, owner.Token);
                if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) return;
                // AAC-LC 7.1 live audio exceeds the 6 channels the system AAC
                // decoder supports. Only those rooms use FFmpegInteropX; every
                // other room keeps the native adaptive path below, which also
                // remains the fallback.
                if (!_sdrFfmpegUnavailable && await NeedsFfmpegAudioAsync(candidates, roomId, owner.Token)
                    && RoomCurrent(roomGeneration) && attempt == _playGeneration
                    && await AttachFfmpegSdrAsync(playback, candidates, roomId, roomGeneration, attempt, hdrNotice, owner.Token)) return;
                if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) return;
                Exception failure = null; bool attached = false;
                foreach (string address in candidates)
                {
                    AdaptiveMediaSource adaptive = null; HttpClient http = null;
                    MediaPlayer pendingPlayer = null; MediaSource pendingMedia = null; bool adopted = false;
                    try
                    {
                        Uri uri;
                        if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")) continue;
                        http = new HttpClient();
                        http.DefaultRequestHeaders.Referer = new Uri("https://live.bilibili.com/" + roomId);
                        http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                        owner.Token.ThrowIfCancellationRequested();
                        var operation = AdaptiveMediaSource.CreateFromUriAsync(uri, http);
                        var result = await LiveSourceConnectionGate.ConnectAsync(operation.AsTask(), owner.Token,
                            TimeSpan.FromSeconds(12), () => operation.Cancel(), late => late.MediaSource?.Dispose());
                        if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) { result.MediaSource?.Dispose(); http.Dispose(); return; }
                        if (result.Status != AdaptiveMediaSourceCreationStatus.Success || result.MediaSource == null)
                            throw new InvalidOperationException("直播播放源未能打开（" + result.Status + "）。");
                        adaptive = result.MediaSource;
                        // Keep full, actual server quality. The adaptive HLS
                        // pipeline uses its segment buffer and native decoder.
                        var player = pendingPlayer = new MediaPlayer { AutoPlay = false };
                        player.MediaOpened += LiveMediaOpened;
                        player.MediaFailed += LiveMediaFailed;
                        player.PlaybackSession.PlaybackStateChanged += LivePlaybackStateChanged;
                        int downloadErrors = 0;
                        adaptive.DownloadFailed += (s, e) =>
                        {
                            if (Interlocked.Increment(ref downloadErrors) > 24) return;
                            try
                            {
                                PlaybackDiagnosticsLog.Record("live-download-failed room=" + roomId + " generation=" + roomGeneration
                                    + " quality=" + playback.QualityId + " type=" + (int)e.ResourceType
                                    + " http=" + (e.HttpResponseMessage == null ? 0 : (int)e.HttpResponseMessage.StatusCode)
                                    + " hresult=" + (e.ExtendedError?.HResult ?? 0).ToString("X8"));
                            }
                            catch (Exception) { /* Native telemetry must not interrupt the event thread. */ }
                        };
                        var media = pendingMedia = MediaSource.CreateFromAdaptiveMediaSource(adaptive);
                        DisposeMedia(); _adaptive = adaptive; adaptive = null; _playHttp = http; http = null; _player = player; _playback = playback; _liveMediaSource = media;
                        adopted = true;
                        var now = DateTimeOffset.UtcNow;
                        var expires = LivePlaybackWatchdog.ParseExpiry(address);
                        _watchdog.Attach(now, expires);
                        RecordLive("source-attached expiresInMin=" + (expires.HasValue
                            ? (expires.Value - now).TotalMinutes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "unknown")
                            + " refreshInMin=" + (_watchdog.RefreshAt - now).TotalMinutes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                            + " host=" + uri.Host);
                        _currentLiveHost = uri.Host; ApplyLiveVolume(player);
                        _surface.SetMediaPlayer(player); player.Source = media;
                        _qualityButton.Content = string.IsNullOrWhiteSpace(playback.QualityLabel) ? "画质" : playback.QualityLabel;
                        if (_wantsPlay) player.Play();
                        _watchNotice.Text = hdrNotice.Length > 0 ? hdrNotice : "正在缓冲直播视频…";
                        failure = null; attached = true; break;
                    }
                    catch (OperationCanceledException) { if (adopted) DisposeMedia(); throw; }
                    catch (Exception ex) { if (adopted) DisposeMedia(); failure = ex; }
                    finally
                    {
                        LiveResourceCleanup.Run(ex => RecordLive("candidate-cleanup-failed", ex),
                            () => { if (!adopted) pendingPlayer?.Dispose(); }, () => { if (!adopted) pendingMedia?.Dispose(); },
                            () => adaptive?.Dispose(), () => http?.Dispose());
                    }
                }
                if (!attached || failure != null) throw failure ?? new InvalidOperationException("平台没有返回可用的直播播放源。");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (RoomCurrent(roomGeneration) && attempt == _playGeneration) { SetBuffering(false); _watchNotice.Text = Friendly(ex); } }
            finally { if (RoomCurrent(roomGeneration) && attempt == _playGeneration) _qualityButton.IsEnabled = true; }
        }

        // Live rooms can broadcast AAC-LC 7.1 (8 channels). The Windows AAC
        // decoder decodes at most 6 channels, so the adaptive pipeline plays
        // such rooms as silent video. FFmpegInteropX decodes the stream with
        // FFmpeg (and downmixes to stereo); the adaptive source stays as the
        // fallback when FFmpeg cannot open the stream or the media pipeline
        // rejects it.
        private async Task<bool> AttachFfmpegSdrAsync(LivePlayback playback, System.Collections.Generic.IList<string> candidates, long roomId,
            int roomGeneration, int attempt, string notice, CancellationToken token)
        {
            foreach (string address in candidates)
            {
                token.ThrowIfCancellationRequested();
                Uri uri;
                if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")) continue;
                FFmpegMediaSource ffmpeg = null; MediaPlayer player = null; MediaPlaybackItem item = null; bool adopted = false;
                try
                {
                    ffmpeg = await OpenLiveFfmpegAsync(address, roomId, token);
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) return true;
                    var audio = ffmpeg.CurrentAudioStream;
                    item = ffmpeg.CreateMediaPlaybackItem();
                    player = new MediaPlayer { AutoPlay = false };
                    player.MediaOpened += LiveMediaOpened;
                    player.MediaFailed += LiveMediaFailed;
                    player.PlaybackSession.PlaybackStateChanged += LivePlaybackStateChanged;
                    DisposeMedia();
                    _liveFfmpeg = ffmpeg; _liveFfmpegItem = item; ffmpeg = null; item = null;
                    _player = player; player = null; _playback = playback; adopted = true;
                    var now = DateTimeOffset.UtcNow;
                    var expires = LivePlaybackWatchdog.ParseExpiry(address);
                    _watchdog.Attach(now, expires);
                    RecordLive("fmpeg-source-attached expiresInMin=" + (expires.HasValue
                        ? (expires.Value - now).TotalMinutes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "unknown")
                        + " refreshInMin=" + (_watchdog.RefreshAt - now).TotalMinutes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                        + " host=" + uri.Host);
                    RecordLive("fmpeg-audio codec=" + (audio != null ? audio.CodecName : "-")
                        + " channels=" + (audio != null ? audio.Channels : 0)
                        + " rate=" + (audio != null ? audio.SampleRate : 0));
                    _currentLiveHost = uri.Host; ApplyLiveVolume(_player);
                    _surface.SetMediaPlayer(_player); _player.Source = _liveFfmpegItem;
                    _qualityButton.Content = string.IsNullOrWhiteSpace(playback.QualityLabel) ? "画质" : playback.QualityLabel;
                    if (_wantsPlay) _player.Play();
                    _watchNotice.Text = notice.Length > 0 ? notice : "正在缓冲直播视频…";
                    return true;
                }
                catch (OperationCanceledException)
                {
                    if (adopted) DisposeMedia();
                    throw;
                }
                catch (Exception ex)
                {
                    if (adopted) DisposeMedia();
                    RecordLive("fmpeg-source-failed", ex);
                }
                finally
                {
                    if (!adopted)
                    {
                        if (player != null)
                        {
                            player.MediaOpened -= LiveMediaOpened;
                            player.MediaFailed -= LiveMediaFailed;
                            player.PlaybackSession.PlaybackStateChanged -= LivePlaybackStateChanged;
                            try { player.Source = null; } catch (Exception) { }
                            try { player.Dispose(); } catch (Exception) { }
                        }
                        try { ffmpeg?.Dispose(); } catch (Exception) { }
                    }
                }
            }
            return false;
        }

        private static async Task<FFmpegMediaSource> OpenLiveFfmpegAsync(string address, long roomId, CancellationToken token)
        {
            var operation = FFmpegMediaSource.CreateFromUriAsync(address, BuildLiveFfmpegConfig(roomId));
            return await LiveSourceConnectionGate.ConnectAsync(operation.AsTask(), token, TimeSpan.FromSeconds(12),
                () => operation.Cancel(), late => late?.Dispose());
        }

        private static MediaSourceConfig BuildLiveFfmpegConfig(long roomId)
        {
            var config = new MediaSourceConfig();
            // Decode AAC with FFmpeg instead of the system decoder (which
            // caps at 6 channels) and downmix multichannel audio to stereo.
            config.Audio.SystemDecoderAAC = false;
            config.Audio.DownmixAudioStreamsToStereo = true;
            var options = config.FFmpegOptions ?? (config.FFmpegOptions = new PropertySet());
            options["headers"] = "Referer: https://live.bilibili.com/" + roomId + "\r\n";
            options["user_agent"] = BilibiliClient.UserAgent;
            options["reconnect"] = "1";
            options["reconnect_streamed"] = "1";
            options["reconnect_on_network_error"] = "1";
            return config;
        }

        // Assigns a ready MediaPlaybackItem and waits for MediaOpened or
        // MediaFailed, so callers can tell a rejected pipeline from a good one
        // before taking ownership.
        private static async Task<bool> OpenFfmpegPlayerAsync(MediaPlayer player, MediaPlaybackItem item, CancellationToken token)
        {
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Windows.Foundation.TypedEventHandler<MediaPlayer, object> opened = (s, e) => finished.TrySetResult(true);
            Windows.Foundation.TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> failed = (s, e) => finished.TrySetResult(false);
            player.MediaOpened += opened;
            player.MediaFailed += failed;
            try
            {
                player.Source = item;
                using (token.Register(() => finished.TrySetResult(false)))
                {
                    var timeout = Task.Delay(TimeSpan.FromSeconds(12));
                    if (await Task.WhenAny(finished.Task, timeout).ConfigureAwait(false) != finished.Task)
                        return false;
                }
                token.ThrowIfCancellationRequested();
                return finished.Task.Result;
            }
            finally
            {
                player.MediaOpened -= opened;
                player.MediaFailed -= failed;
            }
        }

        private async Task ConnectChatAsync(int generation)
        {
            if (!RoomCurrent(generation)) return;
            // Re-authentication can start while the previous history/config
            // requests are still pending in this same room. The connection has
            // its own generation and cancellation scope, separate from video.
            StopChatConnection();
            int chatGeneration = _chatGeneration;
            var owner = CancellationTokenSource.CreateLinkedTokenSource(_roomCts.Token); _chatCts = owner;
            long room = _room.Id;
            try
            {
                var recent = await _api.GetRecentLiveDanmakuAsync(room, owner.Token);
                if (!ChatCurrent(generation, chatGeneration)) return;
                foreach (var message in recent) AddMessage(message, false);
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { return; }
            catch (Exception) { /* The socket can still provide current messages. */ }
            if (!ChatCurrent(generation, chatGeneration)) return;
            try
            {
                var connection = await _api.GetLiveDanmakuConnectionAsync(room, owner.Token);
                if (!ChatCurrent(generation, chatGeneration)) return;
                var socket = new LiveDanmakuClient(); _socket = socket;
                socket.MessageReceived += (s, message) =>
                {
                    // This event runs on the socket worker. Read only the
                    // atomic generation here; room/CTS/UI ownership is checked
                    // by FlushMessages on the UI thread after admission.
                    if (Volatile.Read(ref _chatGeneration) == chatGeneration)
                        EnqueueMessage(generation, chatGeneration, socket, message);
                };
                socket.StatusChanged += (s, status) => Queue(generation, () =>
                {
                    if (!ChatCurrent(generation, chatGeneration) || !ReferenceEquals(socket, _socket)) return;
                    AutomationProperties.SetHelpText(_chatButton, status.Message);
                    if (_pane == Pane.Chat)
                        _drawerNotice.Text = status.Message + (CurrentMid > 0 ? "" : " · 登录后可发送弹幕");
                });
                await socket.ConnectAsync(connection, room, owner.Token);
                if (!ChatCurrent(generation, chatGeneration) || !ReferenceEquals(socket, _socket)) socket.Dispose();
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (ChatCurrent(generation, chatGeneration))
                {
                    var failed = _socket; _socket = null;
                    LiveResourceCleanup.Run(ex2 => RecordLive("chat-cleanup-failed", ex2), () => failed?.Stop(), () => failed?.Dispose());
                    string message = "实时弹幕暂未连接：" + Friendly(ex) + "。可在聊天面板重新连接。";
                    _watchNotice.Text = message; if (_pane == Pane.Chat) _drawerNotice.Text = message;
                    AutomationProperties.SetHelpText(_chatButton, message);
                }
            }
        }
        private bool ChatCurrent(int roomGeneration, int chatGeneration) => RoomCurrent(roomGeneration) &&
            chatGeneration == _chatGeneration && _chatCts != null && !_chatCts.IsCancellationRequested;
        private void StopChatConnection()
        {
            Interlocked.Increment(ref _chatGeneration);
            var socket = _socket; _socket = null;
            LiveResourceCleanup.Run(ex => RecordLive("chat-cleanup-failed", ex), () => Cancel(ref _chatCts), () => socket?.Stop(), () => socket?.Dispose());
        }
        private Task ReconnectChatAsync() => IsPlayingRoom ? ConnectChatAsync(_roomGeneration) : Task.CompletedTask;
        private void Queue(int generation, Action action)
        {
            try { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                { if (!RoomCurrent(generation)) return; try { action(); } catch (Exception ex) { RecordLive("callback-failed", ex); } }); }
            catch (Exception) { }
        }
        private void EnqueueMessage(int generation, int chatGeneration, LiveDanmakuClient socket, LiveChatMessage message)
        {
            // Popular rooms can deliver thousands of frames per minute. Never
            // enqueue one dispatcher operation per message or grow without a
            // bound; the UI timer admits a fixed batch each frame interval.
            _queuedMessages.Enqueue(new QueuedLiveMessage { Generation = generation, ChatGeneration = chatGeneration, Socket = socket, Message = message });
        }
        private void FlushMessages()
        {
            QueuedLiveMessage item;
            var budget = Stopwatch.StartNew();
            for (int i = 0; i < 16 && budget.ElapsedMilliseconds < 6 && _queuedMessages.TryDequeue(out item); ++i)
            {
                if (ChatCurrent(item.Generation, item.ChatGeneration) && ReferenceEquals(item.Socket, _socket)) AddMessage(item.Message, true);
            }
        }
        private sealed class QueuedLiveMessage
        { internal int Generation, ChatGeneration; internal LiveDanmakuClient Socket; internal LiveChatMessage Message; }
        private void AddMessage(LiveChatMessage message, bool overlay)
        {
            if (message == null) return;
            if (message.Kind == LiveChatMessageKind.Popularity) { _roomMeta.Text = _room.OwnerName + " · " + _room.Area + " · " + message.Popularity + " 热度"; return; }
            if (message.Kind == LiveChatMessageKind.Preparing) { _watchNotice.Text = "主播已下播，等待重新开播。"; return; }
            if (message.Kind == LiveChatMessageKind.Live) { _watchNotice.Text = "主播已开播，可打开画质面板重新加载。"; return; }
            string text = message.Kind == LiveChatMessageKind.Gift ? message.UserName + " 赠送 " + message.GiftName + " × " + message.GiftCount
                : (string.IsNullOrWhiteSpace(message.UserName) ? "" : message.UserName + "：") + message.Text;
            if (string.IsNullOrWhiteSpace(text)) return;
            _messages.Items.Add(message); while (_messages.Items.Count > 250) _messages.Items.RemoveAt(0);
            if (_pane == Pane.Chat) FollowLatestMessage();
            if (overlay && message.Kind == LiveChatMessageKind.Danmaku && _danmaku)
            {
                // Live has no stable media Position. Use one monotonic room
                // clock for arrival and rendering, paused while video buffers.
                if (++_overlayAdmissions > 3000) { _overlay.Load(Array.Empty<DanmakuItem>()); _overlayAdmissions = 0; }
                _overlay.Add(new DanmakuItem { Time = _liveClock.Elapsed.TotalSeconds, Text = message.Text,
                    Color = (int)(message.Color & 0xFFFFFF), SenderHash = message.UserId.ToString(), Mode = message.Mode, FontSize = message.FontSize,
                    ContentParts = LiveEmoteContent.Split(message.Text, message.Emotes) });
            }
        }
        private void Tick(object sender, object args)
        {
            if (!IsPlayingRoom) return;
            bool playing = false;
            try { playing = _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing; }
            catch (Exception ex) { RecordLive("state-read-failed", ex); DisposeMedia(); SetBuffering(false); _watchNotice.Text = "直播播放器已停止，可在画质面板重新加载。"; }
            if (playing) _liveClock.Start(); else _liveClock.Stop();
            ObserveLiveWatchdog(playing);
            KeepNearLiveEdge(playing);
            _overlay.Update(_liveClock.Elapsed, playing && _danmaku);
            FlushMessages();
            if (_pane == Pane.None && !_editing && playing && DateTimeOffset.UtcNow - _lastActivity > TimeSpan.FromSeconds(5))
                _chrome.Visibility = Visibility.Collapsed;
        }
        private void ObserveLiveWatchdog(bool playing)
        {
            if (_room == null || !_room.IsLive) return;
            double position = 0; bool hasPlayer = _player != null;
            try { if (hasPlayer) position = _player.PlaybackSession.Position.TotalSeconds; } catch (Exception) { hasPlayer = false; }
            string reason = _watchdog.Sample(DateTimeOffset.UtcNow, _wantsPlay, _liveReloadInFlight || HdrSwitching, hasPlayer, playing, position);
            if (reason == null) return;
            if (reason != "expiry") _watchNotice.Text = "直播画面停住了，正在自动重新连接…";
            ReloadLiveSource(reason);
        }
        private void SetBuffering(bool value)
        { _loading.IsActive = value; ((FrameworkElement)_loading.Tag).Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
        private void WakeChrome() { if (!IsPlayingRoom) return; _lastActivity = DateTimeOffset.UtcNow; _chrome.Visibility = Visibility.Visible; }
        private void TogglePlayback()
        {
            if (_player == null) return;
            WakeChrome();
            try
            {
                _wantsPlay = _player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing;
                if (_wantsPlay) _player.Play(); else _player.Pause();
            }
            catch (Exception ex) { RecordLive("play-pause-failed", ex); DisposeMedia(); SetBuffering(false); _watchNotice.Text = "直播播放器已停止，可在画质面板重新加载。"; return; }
            // HDR 7.1 rooms play their sound through a second FFmpeg player;
            // keep it in step with the picture.
            var audio = _liveAudio;
            if (audio != null)
            {
                try { if (_wantsPlay) audio.Play(); else audio.Pause(); }
                catch (Exception ex) { RecordLive("audio-play-pause-failed", ex); }
            }
        }
        private void ToggleDanmaku()
        {
            _danmaku = !_danmaku;
            _overlay.Visibility = _danmaku ? Visibility.Visible : Visibility.Collapsed;
            if (!_danmaku) { _overlay.Reset(); _overlay.Load(Array.Empty<DanmakuItem>()); _overlayAdmissions = 0; }
            _danmakuButton.Content = _danmaku ? "弹幕 开" : "弹幕 关";
            try { _liveSettingsStore.SaveEnabled(_danmaku); } catch (Exception ex) { _watchNotice.Text = "弹幕开关已生效，但保存失败：" + Friendly(ex); }
            RefreshLiveDanmakuSettings();
        }
        private void DisposeMedia(bool keepHdrDisplay = false)
        {
            var player = _player; _player = null;
            var source = _liveMediaSource; _liveMediaSource = null;
            var adaptive = _adaptive; _adaptive = null;
            var http = _playHttp; _playHttp = null;
            LiveResourceCleanup.Run(ex => RecordLive("media-cleanup-failed", ex),
                () => _surface.SetMediaPlayer(null),
                () => { if (player != null) player.MediaOpened -= LiveMediaOpened; },
                () => { if (player != null) player.MediaFailed -= LiveMediaFailed; },
                () => { if (player != null) player.PlaybackSession.PlaybackStateChanged -= LivePlaybackStateChanged; },
                () => player?.Pause(), () => { if (player != null) player.Source = null; },
                () => player?.Dispose(), () => source?.Dispose(), () => adaptive?.Dispose(), () => http?.Dispose(),
                () => DisposeHdrMedia(keepHdrDisplay));
        }
        private void RecordLive(string phase, Exception error = null)
            => PlaybackDiagnosticsLog.Record("live-" + phase + " room=" + (_room?.Id ?? 0) + " generation=" + _roomGeneration
                + " quality=" + (_playback?.QualityId ?? 0) + (error == null ? "" : " error=" + error.GetType().Name + " hresult=" + error.HResult.ToString("X8")));

        private void LiveMediaOpened(MediaPlayer sender, object args)
        {
            int generation = Volatile.Read(ref _roomGeneration);
            Queue(generation, () =>
            {
                if (!ReferenceEquals(sender, _player)) return;
                RecordLive("media-opened"); SetBuffering(false); if (_wantsPlay) sender.Play();
            });
        }
        private void LiveMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            int generation = Volatile.Read(ref _roomGeneration);
            Queue(generation, () =>
            {
                if (!ReferenceEquals(sender, _player)) return;
                var error = args.ExtendedErrorCode;
                RecordLive("media-failed", error);
                string message = (args.ErrorMessage ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (message.Length > 160) message = message.Substring(0, 160);
                PlaybackDiagnosticsLog.Record("live-media-failed-detail room=" + (_room?.Id ?? 0) + " generation=" + generation
                    + " quality=" + (_playback?.QualityId ?? 0) + " error=" + args.Error
                    + " hresult=" + (error?.HResult ?? 0).ToString("X8") + " message=" + message);
                var failed = _playback;
                if (failed != null && failed.IsHdr)
                {
                    // A rejected HDR media type is not fatal: switch to the next
                    // decoder mode while keeping the HDMI HDR10 output, then fall
                    // back to SDR after all modes failed.
                    SetBuffering(true);
                    _watchNotice.Text = "正在切换 HDR 直播解码方式…";
                    var ignored = RetryHdrWithNextModeAsync(generation, failed, error);
                    return;
                }
                if (failed != null && _liveFfmpeg != null)
                {
                    // FFmpeg rejected the SDR stream. Retry natively for this
                    // room: the picture stays available even when the room's
                    // 7.1 audio cannot be decoded by the system path.
                    _sdrFfmpegUnavailable = true;
                    int quality = failed.QualityId;
                    RecordLive("fmpeg-source-fallback");
                    DisposeMedia();
                    var ignored = LoadPlaybackAsync(quality, generation, false);
                    return;
                }
                SetBuffering(false); DisposeMedia(); _play.Content = "播放";
                _watchNotice.Text = "直播播放失败，可打开画质面板重新加载。";
            });
        }
        private void LivePlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            int generation = Volatile.Read(ref _roomGeneration);
            Queue(generation, () =>
            {
                if (_player == null || !ReferenceEquals(sender, _player.PlaybackSession)) return;
                var state = sender.PlaybackState;
                RecordLive("state-" + state);
                AutomationProperties.SetHelpText(_surface, state.ToString()); AutomationProperties.SetHelpText(_play, state.ToString());
                SetBuffering(state == MediaPlaybackState.Opening || state == MediaPlaybackState.Buffering);
                _play.Content = state == MediaPlaybackState.Playing ? "暂停" : "播放";
                if (state == MediaPlaybackState.Playing)
                    _watchNotice.Text = "直播中 · " + _playback.QualityLabel + (_playback.IsHdr ? "（HDR 输出）" : "") + " · " + ControlHints.LivePanelNav;
                else if (state == MediaPlaybackState.Opening || state == MediaPlaybackState.Buffering) _watchNotice.Text = "正在缓冲直播视频…";
            });
        }
        private void LeaveRoom(bool focus = true)
        {
            if (IsPlayingRoom) RecordLive("leave-requested");
            bool wasPlaying = IsPlayingRoom; ++_roomGeneration; ++_playGeneration;
            ++_chatOperationGeneration; ++_giftOperationGeneration;
            _sending = false; _giftBusy = false; _send.IsEnabled = true;
            LiveResourceCleanup.Run(ex => RecordLive("cancel-failed", ex), () => Cancel(ref _roomCts), () => Cancel(ref _playCts), StopChatConnection);
            _queuedMessages.Clear();
            _sdrFfmpegUnavailable = false;
            _tick.Stop(); DisposeMedia(); _watchdog.Reset(); _liveClock.Reset(); _overlay.Reset(); _overlay.Load(Array.Empty<DanmakuItem>());
            _room = null; _playback = null; _quote = null; _selectedGift = null; _pane = Pane.None; _editing = false; ResetChatScroll();
            _drawer.Visibility = Visibility.Collapsed; _watch.Visibility = Visibility.Collapsed; _browse.Visibility = Visibility.Visible;
            SetBuffering(false); if (wasPlaying) PlaybackChanged?.Invoke(this, EventArgs.Empty);
            if (focus && Visibility == Visibility.Visible) RestoreFocus();
        }
    }

    // Some CDN/WinRT connection attempts do not complete promptly after Cancel.
    // Bound the caller's wait, then own and dispose any late result separately.
    // Only the result returned before this gate closes may reach a MediaPlayer.
    internal static class LiveSourceConnectionGate
    {
        internal static async Task<T> ConnectAsync<T>(Task<T> pending, CancellationToken token,
            TimeSpan timeout, Action cancel, Action<T> dispose)
        {
            if (pending == null) throw new ArgumentNullException(nameof(pending));
            if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var delay = Task.Delay(timeout, delayCts.Token);
                if (await Task.WhenAny(pending, delay).ConfigureAwait(false) == pending)
                {
                    delayCts.Cancel();
                    T result = await pending.ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                    { dispose?.Invoke(result); token.ThrowIfCancellationRequested(); }
                    return result;
                }
                try { cancel?.Invoke(); } catch (Exception) { }
                var observer = ObserveLateAsync(pending, dispose);
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("连接直播视频超时，请稍后重试。");
            }
        }
        private static async Task ObserveLateAsync<T>(Task<T> pending, Action<T> dispose)
        {
            try { T result = await pending.ConfigureAwait(false); dispose?.Invoke(result); }
            catch (Exception) { /* Cancelled/faulted attempts are observed, not replayed. */ }
        }
    }
}
