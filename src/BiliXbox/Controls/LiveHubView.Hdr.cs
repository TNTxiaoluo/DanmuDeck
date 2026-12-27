using System;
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
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;
using Windows.Web.Http;

namespace BiliXbox.Controls
{
    // HDR live rooms are 10-bit HEVC HLS. On Xbox neither AdaptiveMediaSource
    // nor FFmpegInteropX's MediaStreamSource delivers HEVC Main10 to the
    // player: the adaptive source rejects it like every DASH Main10 video, and
    // FFmpegInteropX's stream descriptors are rejected with
    // MF_E_INVALIDMEDIATYPE (0xC00D36B4) in both decoder modes. HDR10 does play
    // when the stream is an ordinary fragmented MP4 on the native MP4 pipeline
    // (see the VOD split transport), so HDR rooms are opened in this order:
    //   0. hls   - AdaptiveMediaSource on the room's HDR fMP4 HLS variant
    //   1. fmp4  - LiveFmp4Stream (growing fMP4) via MediaSource.CreateFromStream
    //   2. system - FFmpeg demux, compressed HEVC passed to the system decoder
    //   3. d3d11  - FFmpeg's D3D11 decoder (P010 surfaces)
    // Each mode keeps the HDMI HDR10 output while the next one is tried; only
    // when every mode failed does playback fall back to the room's SDR stream.
    public sealed partial class LiveHubView
    {
        private FFmpegInteropX.FFmpegMediaSource _liveFfmpeg;
        private MediaPlaybackItem _liveFfmpegItem;
        private LiveFmp4Stream _liveFmp4;
        // 7.1 AAC sidecar (FFmpeg-decoded) that plays the room audio while the
        // native HDR picture player stays muted.
        private MediaPlayer _liveAudio;
        private FFmpegInteropX.FFmpegMediaSource _liveAudioFfmpeg;
        private MediaPlaybackItem _liveAudioItem;
        private bool _liveHdrDisplay;
        private double _hdrPadScaleX = 1, _hdrPadScaleY = 1, _hdrPadAspect;
        private bool _hdrPadHooked;
        private const int HdrModeHls = 0, HdrModeFmp4 = 1, HdrModeSystem = 2, HdrModeD3d11 = 3;
        private const int HdrModeCount = 4;
        private int _hdrMode;
        private static readonly string[] HdrModeNames = { "hls", "fmp4", "system", "d3d11" };
        private string CurrentHdrModeName => HdrModeNames[Math.Min(_hdrMode, HdrModeNames.Length - 1)];
        // Set when HDR failed for a reason no decoder mode can fix (the HDMI
        // output cannot switch to HDR at all), so attach-mode rotation stops.
        private bool _hdrFatal;

        // Switches the HDMI output: true = HDR10 for the given frame size,
        // false = back to the normal output. Returns whether HDR is ready.
        public Func<bool, int, int, Task<bool>> HdrDisplayRequested { get; set; }

        private void ApplyHdrConfig(MediaSourceConfig config)
        {
#pragma warning disable CS0618 // Only the system HEVC decoder can decode the compressed samples with HDR10 output.
            config.Video.VideoDecoderMode = _hdrMode == HdrModeSystem ? VideoDecoderMode.ForceSystemDecoder : VideoDecoderMode.Automatic;
#pragma warning restore CS0618
            config.Video.HdrSupport = HdrSupport.Enabled;
            config.Video.VideoOutputAllow10bit = true;
            config.General.ReadAheadBufferEnabled = true;
            // FFmpeg decodes the room's 7.1 AAC itself and downmixes it to
            // stereo; the system AAC decoder stops at 6 channels.
            config.Audio.SystemDecoderAAC = false;
            config.Audio.DownmixAudioStreamsToStereo = true;
        }

        private async Task<bool> AttachHdrAsync(LivePlayback playback, string[] candidates, long roomId, int roomGeneration, int attempt,
            CancellationToken token)
        {
            if (_hdrMode == HdrModeHls)
                return await AttachHlsHdrAsync(playback, candidates, roomId, roomGeneration, attempt, token);
            if (_hdrMode == HdrModeFmp4)
                return await AttachFmp4HdrAsync(playback, candidates, roomId, roomGeneration, attempt, token);
            return await AttachFfmpegHdrAsync(playback, candidates, roomId, roomGeneration, attempt, token);
        }

        // Adapts the SDR live transport for HDR: the room's HDR variant is the
        // same HLS fMP4 playlist kind SDR rooms already play through the native
        // adaptive source; only the HDMI output is switched to HDR10 first.
        private async Task<bool> AttachHlsHdrAsync(LivePlayback playback, string[] candidates, long roomId, int roomGeneration, int attempt,
            CancellationToken token)
        {
            foreach (string address in candidates)
            {
                AdaptiveMediaSource adaptive = null; HttpClient http = null; MediaPlayer player = null; MediaSource media = null;
                bool adopted = false; string host = "";
                try
                {
                    Uri uri;
                    if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.Scheme != "https") continue;
                    host = uri.Host;
                    http = new HttpClient();
                    http.DefaultRequestHeaders.Referer = new Uri("https://live.bilibili.com/" + roomId);
                    http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                    token.ThrowIfCancellationRequested();
                    var operation = AdaptiveMediaSource.CreateFromUriAsync(uri, http);
                    var result = await LiveSourceConnectionGate.ConnectAsync(operation.AsTask(), token,
                        TimeSpan.FromSeconds(12), () => operation.Cancel(), late => late.MediaSource?.Dispose());
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration)
                    { result.MediaSource?.Dispose(); http.Dispose(); return true; }
                    if (result.Status != AdaptiveMediaSourceCreationStatus.Success || result.MediaSource == null)
                        throw new InvalidOperationException("直播播放源未能打开（" + result.Status + "）。");
                    adaptive = result.MediaSource;
                    RecordLive("hdr-open mode=hls host=" + host);
                    int downloadErrors = 0;
                    adaptive.DownloadFailed += (s, e) =>
                    {
                        if (Interlocked.Increment(ref downloadErrors) > 12) return;
                        try
                        {
                            PlaybackDiagnosticsLog.Record("live-hdr-download-failed host=" + host
                                + " http=" + (e.HttpResponseMessage == null ? 0 : (int)e.HttpResponseMessage.StatusCode)
                                + " hresult=" + (e.ExtendedError?.HResult ?? 0).ToString("X8"));
                        }
                        catch (Exception) { /* Native telemetry must not interrupt the event thread. */ }
                    };
                    bool hdrReady = false;
                    var request = HdrDisplayRequested;
                    if (request != null) hdrReady = await request(true, 0, 0);
                    if (hdrReady) _liveHdrDisplay = true;
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration)
                    { adaptive.Dispose(); http.Dispose(); return true; }
                    if (!hdrReady) throw new HdrUnavailableException("当前显示器无法切换到 HDR 输出。", false);
                    player = new MediaPlayer { AutoPlay = false };
                    player.MediaOpened += LiveMediaOpened;
                    player.MediaFailed += LiveMediaFailed;
                    player.PlaybackSession.PlaybackStateChanged += LivePlaybackStateChanged;
                    media = MediaSource.CreateFromAdaptiveMediaSource(adaptive);
                    DisposeMedia(true);
                    _adaptive = adaptive; adaptive = null; _playHttp = http; http = null;
                    _player = player; _playback = playback; _liveMediaSource = media; media = null; adopted = true;
                    var now = DateTimeOffset.UtcNow;
                    var expires = LivePlaybackWatchdog.ParseExpiry(address);
                    _watchdog.Attach(now, expires);
                    RecordLive("hdr-source-attached mode=hls host=" + host);
                    _currentLiveHost = host; ApplyLiveVolume(player);
                    _surface.SetMediaPlayer(player); player.Source = _liveMediaSource;
                    _qualityButton.Content = playback.QualityLabel;
                    if (_wantsPlay) player.Play();
                    _watchNotice.Text = "正在缓冲 HDR 直播视频…";
                    _ = AttachHdrAudioAsync(playback, roomId, roomGeneration, attempt, player, token);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    if (adopted) DisposeMedia(true);
                    throw;
                }
                catch (Exception ex)
                {
                    RecordLive("hdr-candidate-failed mode=hls host=" + host, ex);
                    if (adopted) DisposeMedia(true); else DisposeHdrMedia(true);
                    if (ex is HdrUnavailableException)
                    {
                        _hdrFailure = ex.Message;
                        // A decoder missing in this mode may exist in the next;
                        // an HDMI output that cannot do HDR cannot be fixed by
                        // switching modes.
                        if (!((HdrUnavailableException)ex).RetryOtherModes) _hdrFatal = true;
                        return false;
                    }
                    RememberHdrFailure(host, ex);
                }
                finally
                {
                    LiveResourceCleanup.Run(ex => RecordLive("hdr-cleanup-failed", ex),
                        () => { if (!adopted) player?.Dispose(); }, () => { if (!adopted) media?.Dispose(); },
                        () => adaptive?.Dispose(), () => http?.Dispose());
                }
            }
            return false;
        }

        // Opens the HDR variant as one growing fragmented MP4 byte stream on the
        // native MP4 pipeline, the transport that already plays HDR10 VOD.
        private async Task<bool> AttachFmp4HdrAsync(LivePlayback playback, string[] candidates, long roomId, int roomGeneration, int attempt,
            CancellationToken token)
        {
            foreach (string address in candidates)
            {
                LiveFmp4Stream stream = null; MediaPlayer player = null; MediaSource media = null;
                bool adopted = false; string host = "";
                try
                {
                    Uri uri;
                    if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.Scheme != "https") continue;
                    host = uri.Host;
                    stream = await LiveFmp4Stream.OpenAsync(uri, roomId, token);
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) { stream.Dispose(); return true; }
                    RecordLive("hdr-open mode=fmp4 host=" + host + " bytes=" + stream.BufferedBytes);
                    bool hdrReady = false;
                    var request = HdrDisplayRequested;
                    if (request != null) hdrReady = await request(true, 0, 0);
                    if (hdrReady) _liveHdrDisplay = true;
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) { stream.Dispose(); return true; }
                    if (!hdrReady) throw new HdrUnavailableException("当前显示器无法切换到 HDR 输出。", false);
                    player = new MediaPlayer { AutoPlay = false };
                    player.MediaOpened += LiveMediaOpened;
                    player.MediaFailed += LiveMediaFailed;
                    player.PlaybackSession.PlaybackStateChanged += LivePlaybackStateChanged;
                    media = MediaSource.CreateFromStream(stream, "video/mp4");
                    DisposeMedia(true);
                    _liveFmp4 = stream; stream = null;
                    _player = player; _playback = playback; _liveMediaSource = media; media = null; adopted = true;
                    var now = DateTimeOffset.UtcNow;
                    var expires = LivePlaybackWatchdog.ParseExpiry(address);
                    _watchdog.Attach(now, expires);
                    RecordLive("hdr-source-attached mode=fmp4 host=" + host);
                    _currentLiveHost = host; ApplyLiveVolume(player);
                    _surface.SetMediaPlayer(player); player.Source = _liveMediaSource;
                    _qualityButton.Content = playback.QualityLabel;
                    if (_wantsPlay) player.Play();
                    _watchNotice.Text = "正在缓冲 HDR 直播视频…";
                    _ = AttachHdrAudioAsync(playback, roomId, roomGeneration, attempt, player, token);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    if (adopted) DisposeMedia(true);
                    throw;
                }
                catch (Exception ex)
                {
                    RecordLive("hdr-candidate-failed mode=fmp4 host=" + host, ex);
                    if (adopted) DisposeMedia(true); else DisposeHdrMedia(true);
                    if (ex is HdrUnavailableException)
                    {
                        _hdrFailure = ex.Message;
                        if (!((HdrUnavailableException)ex).RetryOtherModes) _hdrFatal = true;
                        return false;
                    }
                    RememberHdrFailure(host, ex);
                }
                finally
                {
                    LiveResourceCleanup.Run(ex => RecordLive("hdr-cleanup-failed", ex),
                        () => { if (!adopted) player?.Dispose(); }, () => { if (!adopted) media?.Dispose(); },
                        () => { if (!adopted) stream?.Dispose(); });
                }
            }
            return false;
        }

        private async Task<bool> AttachFfmpegHdrAsync(LivePlayback playback, string[] candidates, long roomId, int roomGeneration, int attempt,
            CancellationToken token)
        {
            foreach (string address in candidates)
            {
                FFmpegMediaSource ffmpeg = null; MediaPlayer player = null; bool adopted = false;
                string host = "";
                try
                {
                    Uri uri;
                    if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.Scheme != "https") continue;
                    host = uri.Host;
                    var config = new MediaSourceConfig();
                    ApplyHdrConfig(config);
                    var options = config.FFmpegOptions ?? (config.FFmpegOptions = new PropertySet());
                    options["headers"] = "Referer: https://live.bilibili.com/" + roomId + "\r\n";
                    options["user_agent"] = BilibiliClient.UserAgent;
                    options["reconnect"] = "1";
                    var operation = FFmpegMediaSource.CreateFromUriAsync(address, config);
                    ffmpeg = await LiveSourceConnectionGate.ConnectAsync(operation.AsTask(), token, TimeSpan.FromSeconds(15),
                        () => operation.Cancel(), late => late?.Dispose());
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration)
                    { ffmpeg.Dispose(); ffmpeg = null; return true; }
                    var video = ffmpeg.CurrentVideoStream;
                    RecordLive("hdr-open mode=" + CurrentHdrModeName + " codec=" + (video?.CodecName ?? "-") + " decoder=" + (video?.DecoderEngine.ToString() ?? "-")
                        + " hw=" + (video?.HardwareDecoderStatus.ToString() ?? "-") + " bits=" + (video?.BitsPerSample.ToString() ?? "-")
                        + " size=" + (video?.PixelWidth ?? 0) + "x" + (video?.PixelHeight ?? 0)
                        + " hdrMeta=" + (video?.HasHdrMetadata.ToString() ?? "-") + " hdrActive=" + (video?.IsHdrActive.ToString() ?? "-")
                        + " hdrType=" + playback.HdrType + " host=" + uri.Host);
                    // The system decoder path demuxes with FFmpeg and passes
                    // compressed HEVC to the console's own decoder, so its
                    // HardwareDecoderStatus is Unknown while DecoderEngine is
                    // SystemDecoder; only the D3D11 path reports Available.
                    bool hardwareDecode = video != null
                        && (video.DecoderEngine == DecoderEngine.SystemDecoder || video.HardwareDecoderStatus == HardwareDecoderStatus.Available);
                    // 10-bit HEVC in software would not keep up with a live stream.
                    if (!hardwareDecode)
                        throw new HdrUnavailableException("本机没有可用的 HEVC 10bit 硬件解码。", true);
                    bool hdrReady = false;
                    var request = HdrDisplayRequested;
                    if (request != null) hdrReady = await request(true, video.PixelWidth, video.PixelHeight);
                    if (hdrReady) _liveHdrDisplay = true;
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration)
                    { ffmpeg.Dispose(); ffmpeg = null; return true; }
                    if (!hdrReady) throw new HdrUnavailableException("当前显示器无法切换到 HDR 输出。", false);
                    var item = ffmpeg.CreateMediaPlaybackItem();
                    player = new MediaPlayer { AutoPlay = false };
                    player.MediaOpened += LiveMediaOpened;
                    player.MediaFailed += LiveMediaFailed;
                    player.PlaybackSession.PlaybackStateChanged += LivePlaybackStateChanged;
                    DisposeMedia(true);
                    _liveFfmpeg = ffmpeg; _liveFfmpegItem = item; ffmpeg = null;
                    _player = player; _playback = playback; adopted = true;
                    var now = DateTimeOffset.UtcNow;
                    var expires = LivePlaybackWatchdog.ParseExpiry(address);
                    _watchdog.Attach(now, expires);
                    RecordLive("hdr-source-attached mode=" + CurrentHdrModeName + " host=" + uri.Host);
                    _currentLiveHost = uri.Host; ApplyLiveVolume(player);
                    ApplyHdrSurfaceCrop(video);
                    _surface.SetMediaPlayer(player); player.Source = item;
                    _qualityButton.Content = playback.QualityLabel;
                    if (_wantsPlay) player.Play();
                    _watchNotice.Text = "正在缓冲 HDR 直播视频…";
                    return true;
                }
                catch (OperationCanceledException)
                {
                    if (adopted) DisposeMedia(true); else DisposeHdrMedia(true);
                    throw;
                }
                catch (Exception ex)
                {
                    RecordLive("hdr-candidate-failed mode=" + CurrentHdrModeName + " host=" + host, ex);
                    if (adopted) DisposeMedia(true); else DisposeHdrMedia(true);
                    if (ex is HdrUnavailableException)
                    {
                        _hdrFailure = ex.Message;
                        // A decoder that is missing in this mode may exist in
                        // the other; an HDMI output that cannot do HDR cannot
                        // be fixed by switching modes.
                        if (!((HdrUnavailableException)ex).RetryOtherModes) _hdrFatal = true;
                        return false;
                    }
                    RememberHdrFailure(host, ex);
                }
                finally
                {
                    LiveResourceCleanup.Run(ex => RecordLive("hdr-cleanup-failed", ex),
                        () => { if (!adopted) player?.Dispose(); }, () => ffmpeg?.Dispose());
                }
            }
            return false;
        }

        private string _hdrFailure = "";

        // Keep the first concrete HDR error so the UI can say why HDR failed
        // instead of a generic notice.
        private void RememberHdrFailure(string host, Exception ex)
        {
            if (!string.IsNullOrEmpty(_hdrFailure)) return;
            string message = Friendly(ex);
            int newline = message.IndexOf('\n');
            if (newline >= 0) message = message.Substring(0, newline).TrimEnd('\r');
            if (message.Length > 120) message = message.Substring(0, 120) + "…";
            _hdrFailure = (host.Length > 0 ? "[" + host + "] " : "") + message;
        }

        // Called when MediaPlayer cannot open the HDR source (for example
        // MF_E_INVALIDMEDIATYPE 0xC00D36B4). Advance to the next transport or
        // decoder mode while keeping the HDMI HDR10 output; fall back to SDR
        // only after every HDR mode failed.
        private async Task RetryHdrWithNextModeAsync(int generation, LivePlayback playback, Exception error)
        {
            if (playback == null || !RoomCurrent(generation) || _playCts == null) return;
            // The player is gone until a later mode (or the SDR fallback)
            // attaches; keep the watchdog from reloading the room in between.
            BeginHdrSwitch();
            try
            {
                long roomId = _room != null ? _room.Id : playback.RoomId;
                var candidates = new[] { playback.Url }.Concat(playback.BackupUrls ?? Array.Empty<string>())
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
                DisposeMedia(true);
                while (++_hdrMode < HdrModeCount)
                {
                    _hdrFailure = "";
                    _hdrFatal = false;
                    RecordLive("hdr-mode-retry mode=" + CurrentHdrModeName
                        + " hresult=" + (error == null ? "00000000" : error.HResult.ToString("X8")));
                    if (await AttachHdrAsync(playback, candidates, roomId, generation, _playGeneration, _playCts.Token)) return;
                    if (!RoomCurrent(generation) || _hdrFatal) break;
                    error = null;
                }
                if (!RoomCurrent(generation)) return;
                if (string.IsNullOrWhiteSpace(_hdrFailure))
                    _hdrFailure = "解码失败" + (error == null ? "" : " 0x" + error.HResult.ToString("X8"));
                DisposeMedia();
                await LoadPlaybackAsync(playback.QualityId, generation, false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { RecordLive("hdr-mode-retry-failed", ex); }
            finally { EndHdrSwitch(); }
        }

        private sealed class HdrUnavailableException : Exception
        {
            internal bool RetryOtherModes { get; }
            internal HdrUnavailableException(string message, bool retryOtherModes) : base(message) { RetryOtherModes = retryOtherModes; }
        }

        private void DisposeHdrMedia(bool keepDisplay)
        {
            DisposeLiveAudio();
            _liveFfmpegItem = null;
            var ffmpeg = _liveFfmpeg; _liveFfmpeg = null;
            var fmp4 = _liveFmp4; _liveFmp4 = null;
            LiveResourceCleanup.Run(ex => RecordLive("hdr-cleanup-failed", ex), () => ffmpeg?.Dispose(), () => fmp4?.Dispose());
            ClearHdrSurfaceCrop();
            if (!keepDisplay && _liveHdrDisplay)
            {
                _liveHdrDisplay = false;
                var request = HdrDisplayRequested;
                if (request != null) { var ignored = request(false, 0, 0); }
            }
        }

        // Windows' AAC decoder stops at 6 channels, so a 7.1 (8 channel) room
        // plays silent on every native path. The SDR blue-ray variant carries
        // the same 7.1 audio as H.264; FFmpegInteropX decodes it (downmixed to
        // stereo) in this second, UI-less MediaPlayer while the native HDR
        // picture player runs muted. A room without multichannel audio keeps
        // its own native sound and no sidecar is kept.
        private async Task AttachHdrAudioAsync(LivePlayback video, long roomId, int roomGeneration, int attempt,
            MediaPlayer videoPlayer, CancellationToken token)
        {
            FFmpegMediaSource ffmpeg = null; MediaPlayer audio = null; MediaPlaybackItem item = null; bool adopted = false;
            try
            {
                LivePlayback source = null;
                try { source = await _api.GetLivePlaybackAsync(roomId, 400, token, false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { RecordLive("hdr-audio-playback-failed", ex); }
                if (source == null || string.IsNullOrWhiteSpace(source.Url))
                {
                    RecordLive("hdr-audio-unavailable");
                    return;
                }
                var candidates = new[] { source.Url }.Concat(source.BackupUrls ?? Array.Empty<string>())
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
                foreach (string address in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    Uri uri;
                    if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")) continue;
                    try
                    {
                        ffmpeg = await OpenLiveFfmpegAsync(address, roomId, token);
                        if (!RoomCurrent(roomGeneration) || attempt != _playGeneration || !ReferenceEquals(_player, videoPlayer)) return;
                        var info = ffmpeg.CurrentAudioStream;
                        if (info == null || info.Channels <= 6)
                        {
                            RecordLive("hdr-audio-native codec=" + (info != null ? info.CodecName : "-")
                                + " channels=" + (info != null ? info.Channels : 0));
                            return;
                        }
                        item = ffmpeg.CreateMediaPlaybackItem();
                        audio = new MediaPlayer { AutoPlay = false };
                        audio.MediaFailed += (s, e) =>
                        {
                            var error = e.ExtendedErrorCode;
                            Queue(roomGeneration, () =>
                            {
                                if (!ReferenceEquals(s, _liveAudio)) return;
                                RecordLive("hdr-audio-failed", error);
                                DisposeLiveAudio();
                            });
                        };
                        if (!await OpenFfmpegPlayerAsync(audio, item, token))
                            throw new InvalidOperationException("直播音频源未能打开。");
                        if (!RoomCurrent(roomGeneration) || attempt != _playGeneration || !ReferenceEquals(_player, videoPlayer)) return;
                        DisposeLiveAudio();
                        _liveAudio = audio; _liveAudioFfmpeg = ffmpeg; _liveAudioItem = item; adopted = true;
                        audio = null; ffmpeg = null; item = null;
                        ApplyLiveVolume(videoPlayer);
                        if (_wantsPlay) _liveAudio.Play();
                        RecordLive("hdr-audio-attached codec=" + info.CodecName + " channels=" + info.Channels
                            + " rate=" + info.SampleRate + " sourceQuality=" + source.QualityId + " host=" + uri.Host);
                        return;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { RecordLive("hdr-audio-candidate-failed", ex); }
                    finally
                    {
                        if (!adopted)
                        {
                            if (audio != null)
                            {
                                try { audio.Source = null; } catch (Exception) { }
                                try { audio.Dispose(); } catch (Exception) { }
                            }
                            try { ffmpeg?.Dispose(); } catch (Exception) { }
                            audio = null; ffmpeg = null; item = null;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { RecordLive("hdr-audio-failed", ex); }
        }

        private void DisposeLiveAudio()
        {
            var audio = _liveAudio; _liveAudio = null;
            var ffmpeg = _liveAudioFfmpeg; _liveAudioFfmpeg = null;
            _liveAudioItem = null;
            if (audio == null && ffmpeg == null) return;
            LiveResourceCleanup.Run(ex => RecordLive("audio-cleanup-failed", ex),
                () => audio?.Pause(), () => { if (audio != null) audio.Source = null; }, () => audio?.Dispose(),
                () => ffmpeg?.Dispose());
            ApplyLiveVolume(null);
        }

        // FFmpeg's D3D11 decoder pads HEVC surfaces to 128 pixels and the
        // whole padded texture reaches the renderer (2160 rows arrive as
        // 2176). Scale about the letterboxed picture's top-left and clip.
        private void ApplyHdrSurfaceCrop(FFmpegInteropX.VideoStreamInfo video)
        {
            _hdrPadScaleX = _hdrPadScaleY = 1; _hdrPadAspect = 0;
            if (video != null && video.DecoderEngine == DecoderEngine.FFmpegD3D11HardwareDecoder && video.PixelWidth > 0 && video.PixelHeight > 0)
            {
                _hdrPadScaleX = (double)((video.PixelWidth + 127) / 128 * 128) / video.PixelWidth;
                _hdrPadScaleY = (double)((video.PixelHeight + 127) / 128 * 128) / video.PixelHeight;
                _hdrPadAspect = (double)video.PixelWidth / video.PixelHeight;
            }
            if (!_hdrPadHooked) { _surface.SizeChanged += (s, e) => UpdateHdrSurfaceCrop(); _hdrPadHooked = true; }
            UpdateHdrSurfaceCrop();
        }

        private void ClearHdrSurfaceCrop()
        {
            _hdrPadScaleX = _hdrPadScaleY = 1; _hdrPadAspect = 0;
            UpdateHdrSurfaceCrop();
        }

        private void UpdateHdrSurfaceCrop()
        {
            double width = _surface.ActualWidth, height = _surface.ActualHeight;
            if (_hdrPadAspect <= 0 || (_hdrPadScaleX == 1 && _hdrPadScaleY == 1) || width <= 0 || height <= 0)
            { _surface.RenderTransform = null; _surface.Clip = null; return; }
            double pictureWidth = width, pictureHeight = width / _hdrPadAspect;
            if (pictureHeight > height) { pictureHeight = height; pictureWidth = height * _hdrPadAspect; }
            double left = (width - pictureWidth) / 2, top = (height - pictureHeight) / 2;
            _surface.RenderTransform = new ScaleTransform { CenterX = left, CenterY = top, ScaleX = _hdrPadScaleX, ScaleY = _hdrPadScaleY };
            _surface.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(left, top, pictureWidth / _hdrPadScaleX, pictureHeight / _hdrPadScaleY) };
        }
    }
}
