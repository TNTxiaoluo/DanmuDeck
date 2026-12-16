using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Models;
using Windows.Storage;

namespace BiliXbox.Services
{
    internal enum VideoDecoderChoice { System = 0, Ffmpeg = 1 }

    // 设置 > 解码与音频.
    internal static class PlaybackPreferences
    {
        private const string DecoderKey = "videoDecoder", AudioKey = "preferredAudioMode", CodecKey = "preferredVideoCodec";

        private static int Read(string key, int max)
        {
            object saved;
            return ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out saved) && saved is int value && value >= 0 && value <= max ? value : 0;
        }

        // System: the console's media pipeline (hardware decoder). Ffmpeg:
        // FFmpegInteropX with FFmpeg's D3D11 hardware decoding, a compatibility
        // path; it falls back to the system decoder when no GPU decoder opens.
        public static VideoDecoderChoice VideoDecoder
        {
            get => (VideoDecoderChoice)Read(DecoderKey, 1);
            set => ApplicationData.Current.LocalSettings.Values[DecoderKey] = (int)value;
        }

        // The audio track requested first for every video. Dolby tracks (E-AC-3)
        // reach the console's audio stack undecoded, so an AV receiver gets
        // them as bitstream when the console allows passthrough.
        public static PlaybackAudioMode DefaultAudio
        {
            get => (PlaybackAudioMode)Read(AudioKey, 2);
            set => ApplicationData.Current.LocalSettings.Values[AudioKey] = (int)value;
        }

        // The video codec tried first when a quality offers several DASH tracks.
        // Unset means the historical automatic ordering (hardware-verified HEVC
        // leads UHD/HDR10, otherwise AVC); once chosen, the saved codec wins.
        public static PlaybackVideoCodecPreference? PreferredVideoCodec
        {
            get
            {
                object saved;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(CodecKey, out saved) || !(saved is int value)) return null;
                return value >= 0 && value <= 2 ? (PlaybackVideoCodecPreference?)value : null;
            }
            set
            {
                if (value.HasValue) ApplicationData.Current.LocalSettings.Values[CodecKey] = (int)value.Value;
                else ApplicationData.Current.LocalSettings.Values.Remove(CodecKey);
            }
        }

        // Codecs the current device can actually play. The query blocks, so
        // the settings panel awaits it off the UI thread and caches the result
        // for this process. AVC is always listed as the compatibility fallback.
        private static Task<IReadOnlyList<PlaybackVideoCodecPreference>> _selectableCodecs;

        internal static Task<IReadOnlyList<PlaybackVideoCodecPreference>> SelectableVideoCodecsAsync()
            => _selectableCodecs ?? (_selectableCodecs = Task.Run(() => DetectSelectableVideoCodecs()));

        internal static bool SelectableVideoCodecsDetected
            => _selectableCodecs != null && _selectableCodecs.Status == TaskStatus.RanToCompletion;

        internal static IReadOnlyList<PlaybackVideoCodecPreference> SelectableVideoCodecs
            => SelectableVideoCodecsDetected ? _selectableCodecs.Result : FallbackVideoCodecs;

        private static readonly IReadOnlyList<PlaybackVideoCodecPreference> FallbackVideoCodecs =
            new[] { PlaybackVideoCodecPreference.Avc };

        private static IReadOnlyList<PlaybackVideoCodecPreference> DetectSelectableVideoCodecs()
        {
            var result = new List<PlaybackVideoCodecPreference>();
            foreach (var codec in PlaybackVideoCodecs.DeviceCodecOrder)
            {
                try
                {
                    if (PlaybackCodecSupport.CanPlayVideoCodec(PlaybackVideoCodecs.CodecToken(codec))) result.Add(codec);
                }
                catch (Exception) { /* An unavailable query must not remove AVC. */ }
            }
            if (result.Count == 0) result.Add(PlaybackVideoCodecPreference.Avc);
            return result;
        }

        // Settings row cycle: HEVC → AV1 → AVC → HEVC.
        public static PlaybackVideoCodecPreference NextVideoCodec(PlaybackVideoCodecPreference codec)
            => codec == PlaybackVideoCodecPreference.Hevc ? PlaybackVideoCodecPreference.Av1
                : codec == PlaybackVideoCodecPreference.Av1 ? PlaybackVideoCodecPreference.Avc
                : PlaybackVideoCodecPreference.Hevc;

        public static string DecoderLabel(VideoDecoderChoice choice)
            => choice == VideoDecoderChoice.Ffmpeg ? "FFmpeg 硬解（D3D11，兼容模式）" : "系统硬解（默认）";

        public static string AudioLabel(PlaybackAudioMode mode)
            => mode == PlaybackAudioMode.Dolby ? "杜比音轨（可直通功放）" : mode == PlaybackAudioMode.HiRes ? "Hi-Res 无损" : "标准音轨（默认）";
    }
}
