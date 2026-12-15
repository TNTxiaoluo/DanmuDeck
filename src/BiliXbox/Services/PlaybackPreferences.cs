using BiliXbox.Models;
using Windows.Storage;

namespace BiliXbox.Services
{
    internal enum VideoDecoderChoice { System = 0, Ffmpeg = 1 }

    // 设置 > 解码与音频.
    internal static class PlaybackPreferences
    {
        private const string DecoderKey = "videoDecoder", AudioKey = "preferredAudioMode";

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

        public static string DecoderLabel(VideoDecoderChoice choice)
            => choice == VideoDecoderChoice.Ffmpeg ? "FFmpeg 硬解（D3D11，兼容模式）" : "系统硬解（默认）";

        public static string AudioLabel(PlaybackAudioMode mode)
            => mode == PlaybackAudioMode.Dolby ? "杜比音轨（可直通功放）" : mode == PlaybackAudioMode.HiRes ? "Hi-Res 无损" : "标准音轨（默认）";
    }
}
