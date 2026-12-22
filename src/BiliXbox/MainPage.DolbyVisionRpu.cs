using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using FFmpegInteropX;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace BiliXbox
{
    // Test builds only ("dv84 rpu"): Dolby Vision Profile 8.4 with the HLG tag
    // untouched. FFmpegInteropX demuxes, the system HEVC decoder decodes, and the
    // media type asks for the RPU to reach the Dolby Vision renderer effect.
    // Every failure or stall returns to the display-only path.
    public sealed partial class MainPage
    {
        private const string DefaultDolbyVisionRendererProfile = "dvhe.05";
        private const int DolbyVisionRpuOpenSeconds = 15, DolbyVisionRpuStallSeconds = 10;

        private async Task<bool> TagDolbyVisionRpuAsync(FFmpegMediaSource ffmpeg, IRandomAccessStream stream, PlaybackInfo playback, CancellationToken token)
        {
            try
            {
                string profile = DefaultDolbyVisionRendererProfile;
                try
                {
                    var listed = DolbyVisionRendererTags.ListEffectProfiles(out int effects);
                    profile = listed.FirstOrDefault(value => value.StartsWith("dvhe.08", StringComparison.OrdinalIgnoreCase))
                        ?? listed.FirstOrDefault(value => value.StartsWith("dvh1.08", StringComparison.OrdinalIgnoreCase)) ?? profile;
                    RecordPlaybackTrack("dv84-rpu-effects", playback, " effects=" + effects + " profiles=" + (listed.Count == 0 ? "-" : string.Join(",", listed)) + " chosen=" + profile);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                { RecordPlaybackTrack("dv84-rpu-effects-failed", playback, " hresult=" + ex.HResult.ToString("X8") + " chosen=" + profile); }

                var head = new Windows.Storage.Streams.Buffer(2 * 1024 * 1024);
                byte[] prefix;
                using (var input = stream.GetInputStreamAt(0))
                    prefix = (await input.ReadAsync(head, head.Capacity, InputStreamOptions.None).AsTask(token)).ToArray();
                DolbyVisionBaseLayer.CountRpus(prefix, out int pictures, out int rpus);
                bool hlg = DashManifestBuilder.FindHlgTransferPatch(prefix).HasValue;

                var source = ffmpeg.GetMediaStreamSource();
                if (source == null) throw new InvalidOperationException("No media stream source.");
                string tags = DolbyVisionRendererTags.Apply(source, profile);
                DolbyVisionRendererTags.Describe(source, out bool complete);
                RecordPlaybackTrack(complete ? "dv84-rpu-tagged" : "dv84-rpu-tag-failed", playback, " " + tags
                    + " decoder=" + ffmpeg.CurrentVideoStream?.DecoderEngine + " spsTransfer=" + (hlg ? "18" : "not-hlg-or-unreadable")
                    + " headPictures=" + pictures + " headRpus=" + rpus + " dolbyVisionHdmi=" + (_playbackDisplay?.DolbyVisionActive == true));
                if (rpus == 0) { RecordPlaybackTrack("dv84-rpu-failed", playback, " reason=no-rpu-in-stream"); return false; }
                if (complete) playback.DolbyVisionRpuProfile = profile;
                return complete;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                RecordPlaybackTrack("dv84-rpu-failed", playback, " reason=tagging hresult=" + ex.HResult.ToString("X8") + " type=" + ex.GetType().Name);
                return false;
            }
        }

        private PlaybackInfo DolbyVisionRpuFallback(PlaybackInfo playback, string reason)
        {
            var fallback = playback.CodecFallback;
            if (fallback == null) throw new InvalidOperationException("RPU 转发试验没有可用的回退播放源。");
            playback.CodecFallback = null;
            fallback.QualityNotice = "8.4 RPU 转发试验未成功（" + reason + "），已改回默认播放方式。";
            RecordPlaybackTrack("dv84-rpu-fallback", playback, " reason=" + reason + " to=display-only");
            return fallback;
        }

        private static string DolbyVisionRpuNotice(PlaybackInfo playback)
            => "\n视频源：杜比视界 Profile 8.4（实验：HLG 基础层由系统解码，"
                + (playback.DolbyVisionRpuProfile.Length > 0 ? "已请求转发 RPU，渲染器标记 " + playback.DolbyVisionRpuProfile : "RPU 转发尚未设置")
                + "；动态元数据是否生效未证实）";

        private async void WatchDolbyVisionRpu(PlaybackInfo playback, int generation)
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                bool opened = false;
                int waiting = 0, stalled = 0, playing = 0;
                double last = -1, openedAt = 0;
                while (true)
                {
                    await Task.Delay(1000);
                    if (_disposed || generation != _partGeneration || !ReferenceEquals(_playback, playback) || _media.Source == null) return;
                    var session = _media.PlaybackSession;
                    // Waiting for the network says nothing about the decoder.
                    bool network = _stream != null && _stream.IsReadWaiting;
                    string failure = null;
                    if (!opened)
                    {
                        if (!_sourceLoading)
                        {
                            opened = true;
                            openedAt = clock.Elapsed.TotalSeconds;
                            RecordPlaybackTrack("dv84-rpu-opened", playback, " result=ok seconds=" + Seconds(openedAt) + DescribeDolbyVisionRpuTrack());
                        }
                        else if (!network && ++waiting >= DolbyVisionRpuOpenSeconds) failure = "open-timeout";
                    }
                    else if (session.PlaybackState == MediaPlaybackState.Playing && _wantsPlayback)
                    {
                        double position = session.Position.TotalSeconds;
                        if (position != last) stalled = 0;
                        else if (!network && ++stalled >= DolbyVisionRpuStallSeconds) failure = "position-stalled";
                        // MediaPlayer reports no dropped-frame count; position
                        // against wall time is the closest available signal.
                        if (++playing <= 60 && playing % 5 == 0)
                            RecordPlaybackTrack("dv84-rpu-clock", playback, " wallSeconds=" + Seconds(clock.Elapsed.TotalSeconds - openedAt)
                                + " position=" + Seconds(position) + " stalledSeconds=" + stalled + " rate=" + session.PlaybackRate.ToString(CultureInfo.InvariantCulture)
                                + " natural=" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + " droppedFrames=unavailable effectLoaded=unknown");
                        last = position;
                    }
                    if (failure == null) continue;
                    var fallback = DolbyVisionRpuFallback(playback, failure);
                    await LoadPartAsync(_currentCid, fallback.QualityId, true, fallback);
                    return;
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { RecordPlaybackTrack("dv84-rpu-watch-failed", playback, " hresult=" + ex.HResult.ToString("X8")); }
        }

        // What the opened track reports: whether the tags are still on the type
        // the player works with, and the transfer function it saw (16 = HLG,
        // 15 = PQ in MFVideoTransferFunction).
        private string DescribeDolbyVisionRpuTrack()
        {
            var text = "";
            try
            {
                var source = _ffmpegVideo?.GetMediaStreamSource();
                if (source != null) text += " source[" + DolbyVisionRendererTags.Describe(source, out _) + "]";
            }
            catch (Exception ex) { text += " source=" + ex.HResult.ToString("X8"); }
            try
            {
                var tracks = _ffmpegItem?.VideoTracks;
                if (tracks == null || tracks.Count == 0) return text + " track=none";
                var properties = tracks[0].GetEncodingProperties();
                text += " track[subtype=" + properties.Subtype + " " + DolbyVisionRendererTags.Describe(properties.Properties) + "]";
            }
            catch (Exception ex) { text += " track=" + ex.HResult.ToString("X8"); }
            return text;
        }

        private static string Seconds(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
