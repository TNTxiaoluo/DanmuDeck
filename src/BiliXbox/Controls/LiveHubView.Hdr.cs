using System;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using FFmpegInteropX;
using Windows.Foundation.Collections;
using Windows.Media.Playback;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace BiliXbox.Controls
{
    // HDR live streams are 10-bit HEVC HLS. The console's adaptive streaming
    // source mis-describes Main10 to the decoder (see the VOD HDR10 path), so
    // HDR rooms are decoded by FFmpegInteropX (D3D11 hardware decoding), which
    // hands 10-bit frames to the system under HDR output. Any failure falls
    // back to the room's SDR stream.
    public sealed partial class LiveHubView
    {
        private FFmpegMediaSource _liveFfmpeg;
        private MediaPlaybackItem _liveFfmpegItem;
        private bool _liveHdrDisplay;
        private double _hdrPadScaleX = 1, _hdrPadScaleY = 1, _hdrPadAspect;
        private bool _hdrPadHooked;

        // Switches the HDMI output: true = HDR10 for the given frame size,
        // false = back to the normal output. Returns whether HDR is ready.
        public Func<bool, int, int, Task<bool>> HdrDisplayRequested { get; set; }

        private async Task<bool> AttachHdrAsync(LivePlayback playback, string[] candidates, long roomId, int roomGeneration, int attempt,
            CancellationToken token)
        {
            foreach (string address in candidates)
            {
                FFmpegMediaSource ffmpeg = null; MediaPlayer player = null; bool adopted = false;
                try
                {
                    Uri uri;
                    if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.Scheme != "https") continue;
                    var config = new MediaSourceConfig();
                    config.Video.VideoDecoderMode = VideoDecoderMode.Automatic;
                    config.Video.HdrSupport = HdrSupport.Enabled;
                    config.Video.VideoOutputAllow10bit = true;
                    config.General.ReadAheadBufferEnabled = true;
                    var options = config.FFmpegOptions ?? (config.FFmpegOptions = new PropertySet());
                    options["headers"] = "Referer: https://live.bilibili.com/" + roomId + "\r\n";
                    options["user_agent"] = BilibiliClient.UserAgent;
                    options["reconnect"] = "1";
                    var operation = FFmpegMediaSource.CreateFromUriAsync(address, config);
                    ffmpeg = await LiveSourceConnectionGate.ConnectAsync(operation.AsTask(), token, TimeSpan.FromSeconds(15),
                        () => operation.Cancel(), late => late?.Dispose());
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) { ffmpeg.Dispose(); ffmpeg = null; return true; }
                    var video = ffmpeg.CurrentVideoStream;
                    RecordLive("hdr-open codec=" + (video?.CodecName ?? "-") + " decoder=" + (video?.DecoderEngine.ToString() ?? "-")
                        + " hw=" + (video?.HardwareDecoderStatus.ToString() ?? "-") + " bits=" + (video?.BitsPerSample.ToString() ?? "-")
                        + " size=" + (video?.PixelWidth ?? 0) + "x" + (video?.PixelHeight ?? 0) + " hdrType=" + playback.HdrType + " host=" + uri.Host);
                    // 10-bit HEVC in software would not keep up with a live stream.
                    if (video == null || video.HardwareDecoderStatus != HardwareDecoderStatus.Available)
                        throw new HdrUnavailableException("本机没有可用的 HEVC 10bit 硬件解码。");
                    bool hdrReady = false;
                    var request = HdrDisplayRequested;
                    if (request != null) hdrReady = await request(true, video.PixelWidth, video.PixelHeight);
                    if (hdrReady) _liveHdrDisplay = true;
                    if (!RoomCurrent(roomGeneration) || attempt != _playGeneration) { ffmpeg.Dispose(); ffmpeg = null; return true; }
                    if (!hdrReady) throw new HdrUnavailableException("当前显示器无法切换到 HDR 输出。");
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
                    RecordLive("hdr-source-attached host=" + uri.Host);
                    _currentLiveHost = uri.Host; ApplyLiveVolume(player);
                    ApplyHdrSurfaceCrop(video);
                    _surface.SetMediaPlayer(player); player.Source = item;
                    _qualityButton.Content = playback.QualityLabel;
                    if (_wantsPlay) player.Play();
                    _watchNotice.Text = "正在缓冲 HDR 直播视频…";
                    return true;
                }
                catch (OperationCanceledException) { if (adopted) DisposeMedia(); throw; }
                catch (Exception ex)
                {
                    RecordLive("hdr-candidate-failed", ex);
                    if (adopted) DisposeMedia();
                    if (ex is HdrUnavailableException) { _hdrFailure = ex.Message; return false; }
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

        private sealed class HdrUnavailableException : Exception
        { internal HdrUnavailableException(string message) : base(message) { } }

        private void DisposeHdrMedia(bool keepDisplay)
        {
            _liveFfmpegItem = null;
            var ffmpeg = _liveFfmpeg; _liveFfmpeg = null;
            LiveResourceCleanup.Run(ex => RecordLive("hdr-cleanup-failed", ex), () => ffmpeg?.Dispose());
            ClearHdrSurfaceCrop();
            if (!keepDisplay && _liveHdrDisplay)
            {
                _liveHdrDisplay = false;
                var request = HdrDisplayRequested;
                if (request != null) { var ignored = request(false, 0, 0); }
            }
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
