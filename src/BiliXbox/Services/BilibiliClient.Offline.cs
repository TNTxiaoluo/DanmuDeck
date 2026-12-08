using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using Newtonsoft.Json.Linq;

namespace BiliXbox.Services
{
    // One quality that can be stored for offline playback: the exact video
    // representation the player would use plus the best standard audio track.
    public sealed class OfflineQualityOption
    {
        public int QualityId { get; set; }
        public string Label { get; set; } = "";
        // sdr, hdr10, dv5 (Dolby Vision output), dv81 (HDR10 base layer),
        // dv84 (HLG base layer, FFmpeg decoding).
        public string Kind { get; set; } = "sdr";
        public string VideoCodec { get; set; } = "";
        // HEVC / AVC / AV1, and whether this console can decode it.
        public string CodecName => BilibiliClient.OfflineCodecName(VideoCodec);
        public bool Decodable { get; set; } = true;
        public int Width { get; set; }
        public int Height { get; set; }
        public double FrameRate { get; set; }
        public int BitsPerChannel { get; set; }
        public long VideoBandwidth { get; set; }
        public long AudioBandwidth { get; set; }
        public double DurationSeconds { get; set; }
        public IReadOnlyList<string> VideoUrls { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> AudioUrls { get; set; } = Array.Empty<string>();
        public long EstimatedBytes => (long)((VideoBandwidth + AudioBandwidth) / 8.0 * Math.Max(0, DurationSeconds));
    }

    public sealed partial class BilibiliClient
    {
        // The whole DASH catalogue of one part, highest tier requested, so
        // every quality this account may watch is listed with its own track.
        public async Task<IReadOnlyList<OfflineQualityOption>> GetOfflineOptionsAsync(VideoDetail video,
            CancellationToken ct = default(CancellationToken))
        {
            if (video == null || video.Cid <= 0) throw new ArgumentException("视频信息不完整。", nameof(video));
            var root = await GetPlaybackJsonAsync(new Dictionary<string, string>
            {
                ["bvid"] = video.Bvid, ["cid"] = Invariant(video.Cid),
                ["qn"] = "127", ["fnval"] = "4048", ["fnver"] = "0", ["fourk"] = "1"
            }, ct);
            var data = RequireData(root);
            var dash = data["dash"];
            var rawVideos = dash?["video"] as JArray ?? new JArray();
            if (!DashManifestBuilder.DolbyVisionOutputAvailable && rawVideos.Any(track => DashManifestBuilder.IsDolbyVision(track) || DashManifestBuilder.IsDolbyVisionProfile8(track))
                && PlaybackCodecSupport.CaptureDisplayModes().HasDolbyVisionMode)
                DashManifestBuilder.DolbyVisionOutputAvailable = true;
            await CheckDolbyVisionProfile8Async(rawVideos, ct);
            double duration = 0;
            double.TryParse(Str(dash, "duration"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out duration);
            if (duration <= 0) duration = Number(data, "timelength") / 1000.0;
            var audio = (dash?["audio"] as JArray ?? new JArray())
                .Where(track => DashManifestBuilder.Urls(track).Count > 0)
                .OrderByDescending(track => Number(track, "bandwidth")).FirstOrDefault();
            if (audio == null) return Array.Empty<OfflineQualityOption>();
            var labels = new Dictionary<int, string>();
            foreach (var format in data["support_formats"] as JArray ?? new JArray())
            {
                int id = (int)Number(format, "quality");
                if (id <= 0) continue;
                var label = Str(format, "new_description");
                if (string.IsNullOrWhiteSpace(label)) label = Str(format, "display_desc");
                if (!string.IsNullOrWhiteSpace(label)) labels[id] = label;
            }
            var options = new List<OfflineQualityOption>();
            foreach (var group in rawVideos.Where(track => Number(track, "id") > 0 && PlaybackVideoRejectionReason(track).Length == 0
                    && DashManifestBuilder.Urls(track).Count > 0)
                .GroupBy(track => new { Id = (int)Number(track, "id"), Codec = OfflineCodecName(Str(track, "codecs")) }))
            {
                // Every codec of every tier is offered (AV1 and HEVC save space).
                var track = group.OrderBy(item => Number(item, "bandwidth")).First();
                bool decodable = true;
                if (group.Key.Codec == "AV1")
                {
                    int w = (int)Number(track, "width"), h = (int)Number(track, "height"), bits = VideoBitsPerChannel(track);
                    double fps = DashFrameRate(track); long rate = Number(track, "bandwidth");
                    decodable = await Task.Run(() => PlaybackCodecSupport.CanDecodeHardware("av01", w, h, fps > 0 ? fps : 30, rate, bits), ct);
                }
                string kind = DashManifestBuilder.IsDolbyVision(track) ? "dv5"
                    : DashManifestBuilder.IsDolbyVisionBaseLayer(track) ? (DashManifestBuilder.IsDolbyVisionHlgBaseLayer(track) ? "dv84" : "dv81")
                    : DashManifestBuilder.IsHdr10(track) ? "hdr10" : "sdr";
                string label;
                labels.TryGetValue(group.Key.Id, out label);
                options.Add(new OfflineQualityOption
                {
                    QualityId = group.Key.Id, Label = string.IsNullOrWhiteSpace(label) ? "画质 " + group.Key.Id : label, Kind = kind, Decodable = decodable,
                    VideoCodec = Str(track, "codecs"), Width = (int)Number(track, "width"), Height = (int)Number(track, "height"),
                    FrameRate = DashFrameRate(track), BitsPerChannel = VideoBitsPerChannel(track),
                    VideoBandwidth = Number(track, "bandwidth"), AudioBandwidth = Number(audio, "bandwidth"),
                    DurationSeconds = duration, VideoUrls = DashManifestBuilder.Urls(track), AudioUrls = DashManifestBuilder.Urls(audio)
                });
            }
            return options.OrderByDescending(option => option.QualityId).ThenBy(option => option.VideoBandwidth).ToArray();
        }

        public static string OfflineCodecName(string codec)
        {
            codec = codec ?? "";
            if (codec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("dvh", StringComparison.OrdinalIgnoreCase)) return "HEVC";
            if (codec.StartsWith("avc", StringComparison.OrdinalIgnoreCase)) return "AVC";
            if (codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase)) return "AV1";
            int dot = codec.IndexOf('.');
            return (dot > 0 ? codec.Substring(0, dot) : codec).ToUpperInvariant();
        }
    }
}
