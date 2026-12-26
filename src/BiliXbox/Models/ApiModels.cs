using System;
using System.Collections.Generic;

namespace BiliXbox.Models
{
    public class VideoItem
    {
        public string Bvid { get; set; } = "";
        public long Aid { get; set; }
        public string Title { get; set; } = "";
        public string CoverUrl { get; set; } = "";
        public string Owner { get; set; } = "";
        public long OwnerMid { get; set; }
        public string OwnerAvatarUrl { get; set; } = "";
        public string PlayText { get; set; } = "";
        public string DurationText { get; set; } = "";
        public string Description { get; set; } = "";
    }

    public sealed class SearchPage
    {
        public IReadOnlyList<VideoItem> Videos { get; set; } = Array.Empty<VideoItem>();
        public string MatchedCreatorName { get; set; } = "";
        public bool HasMore { get; set; }
        public long Total { get; set; }
        // A partial uploader preview must not look like their complete archive.
        public string Notice { get; set; } = "";
    }

    public sealed class MediaSearchPage
    {
        public IReadOnlyList<VideoItem> Items { get; set; } = Array.Empty<VideoItem>();
        public bool HasMore { get; set; }
        public long Total { get; set; }
        public string Notice { get; set; } = "";
    }

    public sealed class VideoDetail : VideoItem
    {
        public long Cid { get; set; }
        public long? ReplyCount { get; set; }
        public long? ViewCount { get; set; }
        public long? DanmakuCount { get; set; }
        public long? LikeCount { get; set; }
        public long? CoinCount { get; set; }
        public long? FavoriteCount { get; set; }
        public DateTimeOffset? PublishTime { get; set; }
        // Uploader/platform statement shown under the stats (argue_info).
        public string Statement { get; set; } = "";
        public bool NoReprint { get; set; }
        public IReadOnlyList<VideoPart> Parts { get; set; } = Array.Empty<VideoPart>();
        public IReadOnlyList<CollectionEpisode> CollectionEpisodes { get; set; } = Array.Empty<CollectionEpisode>();
    }

    public sealed class CollectionEpisode : VideoItem
    {
        public long Cid { get; set; }
        // 0 for a collection episode; the 1-based 分 P number when the entry is a part of the current video.
        public int Page { get; set; }
        // Bangumi / film entries: an episode to play, or another season to show.
        public VideoItem Episode { get; set; }
        public long SeasonCardId { get; set; }
    }

    // Where the signed-in account last stopped in a video (player/wbi/v2).
    public sealed class PlaybackResumePoint
    {
        public long Cid { get; set; }
        public TimeSpan Position { get; set; }
    }

    public sealed class VideoPart
    {
        public long Cid { get; set; }
        public string Title { get; set; } = "";
        public int Page { get; set; }
        public long DurationSeconds { get; set; }
    }

    public enum PlaybackQualityFailure { None, ServerNotReturned, SourceUnsupported, DeviceUnsupported, CapabilityUnconfirmed, PlaybackFailed, DisplayFailed }
    public enum PlaybackAudioMode { Standard, Dolby, HiRes }
    // Which video codec wins when one quality offers several DASH tracks.
    // No preference keeps the historical ordering (AVC for SDR, hardware-verified
    // HEVC for UHD/HDR10); a saved codec is placed first.
    public enum PlaybackVideoCodecPreference { Avc = 0, Hevc = 1, Av1 = 2 }

    public static class PlaybackVideoCodecs
    {
        public static PlaybackVideoCodecPreference? FromCodecString(string codecs)
        {
            codecs = codecs ?? "";
            if (codecs.StartsWith("avc1", StringComparison.OrdinalIgnoreCase)) return PlaybackVideoCodecPreference.Avc;
            if (codecs.StartsWith("av01", StringComparison.OrdinalIgnoreCase)) return PlaybackVideoCodecPreference.Av1;
            // Dolby Vision tracks (dvh1 / dvhe) carry an HEVC base layer too.
            if (codecs.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase)
                || codecs.StartsWith("hev1", StringComparison.OrdinalIgnoreCase)
                || codecs.StartsWith("dvh1", StringComparison.OrdinalIgnoreCase)
                || codecs.StartsWith("dvhe", StringComparison.OrdinalIgnoreCase)) return PlaybackVideoCodecPreference.Hevc;
            return null;
        }

        public static string Label(PlaybackVideoCodecPreference codec)
            => codec == PlaybackVideoCodecPreference.Hevc ? "HEVC"
                : codec == PlaybackVideoCodecPreference.Av1 ? "AV1" : "AVC (H.264)";

        public static string CodecToken(PlaybackVideoCodecPreference codec)
            => codec == PlaybackVideoCodecPreference.Hevc ? "hvc1"
                : codec == PlaybackVideoCodecPreference.Av1 ? "av01" : "avc1";

        // The order presented in playback settings. Only device-playable
        // codecs are turned into buttons; AVC stays available as the fallback.
        public static readonly PlaybackVideoCodecPreference[] DeviceCodecOrder =
        {
            PlaybackVideoCodecPreference.Hevc, PlaybackVideoCodecPreference.Av1, PlaybackVideoCodecPreference.Avc
        };
    }

    public sealed class PlaybackVideoCodecOption
    {
        public PlaybackVideoCodecPreference Codec { get; set; }
        public string Label { get; set; } = "";
        public bool IsAvailable { get; set; }
        public string Reason { get; set; } = "";
    }

    public sealed class PlaybackAudioOption
    {
        public PlaybackAudioMode Mode { get; set; }
        public string Label { get; set; } = "";
        public bool IsAvailable { get; set; }
        public bool RequiresLogin { get; set; }
        public bool RequiresPremium { get; set; }
        public string Reason { get; set; } = "";
    }

    public sealed class PlaybackInfo
    {
        public string Url { get; set; } = "";
        // DASH contains synchronized, separately downloaded video and audio.
        // Url alone is the video track and must never be played as a muxed MP4.
        public string DashManifest { get; set; } = "";
        // Each list belongs to exactly one representation, with identical bytes
        // and byte ranges on all URLs. Never substitute an audio URL for video.
        public IReadOnlyList<string> DashVideoUrls { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> DashAudioUrls { get; set; } = Array.Empty<string>();
        public string ContentType { get; set; } = "video/mp4";
        public IReadOnlyList<string> BackupUrls { get; set; } = Array.Empty<string>();
        public string Quality { get; set; } = "";
        public int QualityId { get; set; }
        // The effective output tier may be 4K SDR while the source remains a
        // genuine HDR10 track. Never overwrite its server identity or metadata.
        public int SourceQualityId { get; set; }
        public int RequestedQualityId { get; set; }
        // Response-level quality is advisory; QualityId comes from the chosen track.
        public int ServerQualityId { get; set; }
        public string VideoCodec { get; set; } = "";
        public int VideoTrackIndex { get; set; } = -1;
        public int VideoWidth { get; set; }
        public int VideoHeight { get; set; }
        public long VideoBitrate { get; set; }
        public long AudioBitrate { get; set; }
        public PlaybackAudioMode AudioMode { get; set; }
        public PlaybackAudioMode RequestedAudioMode { get; set; }
        public string AudioCodec { get; set; } = "";
        public int AudioChannels { get; set; }
        public int AudioSampleRate { get; set; }
        public int AudioBitsPerSample { get; set; }
        public string AudioNotice { get; set; } = "";
        public string AudioCapabilityDiagnostic { get; set; } = "";
        public IReadOnlyList<PlaybackAudioOption> AvailableAudioModes { get; set; } = Array.Empty<PlaybackAudioOption>();
        // Video codecs this response offers for the played quality tier.
        public IReadOnlyList<PlaybackVideoCodecOption> AvailableVideoCodecs { get; set; } = Array.Empty<PlaybackVideoCodecOption>();
        public string CodecNotice { get; set; } = "";
        // Same real video representation, standard AAC audio. Used once before
        // lowering video quality when a Dolby/FLAC decode/playback attempt fails.
        public PlaybackInfo AudioFallback { get; set; }
        public double VideoFrameRate { get; set; }
        // Preserve the API declaration. Rates above the documented query range
        // receive only a 60fps baseline proof plus an explicit native trial.
        public double VideoFrameRateProbe { get; set; }
        public bool RequiresNativeFrameRateValidation { get; set; }
        public double VideoFrameRateNative { get; set; }
        public bool NativeFrameRateVerified { get; set; }
        public string FrameRateNotice { get; set; } = "";
        public bool HardwareHevcVerified { get; set; }
        public bool FourKDisplayVerified { get; set; }
        public bool AllowsScaledSdrOutput { get; set; }
        public string CapabilityDiagnostic { get; set; } = "";
        public string PlaybackDiagnostic { get; set; } = "";
        // PGC is_preview: the stream is only the free preview of a paid episode.
        public bool IsPreview { get; set; }
        public PlaybackQualityFailure QualityFailure { get; set; }
        public bool Hdr10DisplayVerified { get; set; }
        public bool IsHdr10 { get; set; }
        // Experimental: Bilibili qn 126 Dolby Vision (Profile 5, no HDR10 base
        // layer), played as fragmented MP4 under an HDMI Dolby Vision mode.
        public bool IsDolbyVision { get; set; }
        // Dolby Vision Profile 8.x (qn 126 as plain hvc1/hev1): played as its
        // HEVC Main10 base layer (HDR10 or HLG) under HDR output; IsHdr10 is set.
        public bool DolbyVisionBaseLayer { get; set; }
        // Profile 8.4: the HLG base layer is relabelled BT.2020 SDR in memory
        // and shown in SDR (Xbox cannot decode HLG-signalled HEVC).
        public bool DolbyVisionHlgAsSdr { get; set; }
        // Profile 8.4: decoded by FFmpegInteropX (FFmpeg D3D11 hardware decoding)
        // keeping HLG under HDR output; CodecFallback is the SDR variant.
        public bool DolbyVisionHlgFfmpeg { get; set; }
        // Experimental (test builds): Profile 8.1 sent as Dolby Vision under
        // HDMI Dolby Vision output instead of its HDR10 base layer.
        // 1 = sample entry renamed to dvh1/dvhe, dvvC kept; 2 = also dvvC→dvcC.
        // CodecFallback leads back to the HDR10 base layer.
        public int DolbyVisionProfile8Output { get; set; }
        // Profile 8.4 under Dolby Vision output: the HLG transfer tag is also
        // rewritten (as for the SDR path) so the decoder accepts the base
        // layer; the RPU still reaches the Dolby Vision renderer.
        public bool DolbyVisionHlgTransferPatch { get; set; }
        // Profile 8.4: the HLG base layer plays as ordinary HDR video while HDMI
        // runs in low-latency Dolby Vision; the console maps it, so the TV shows
        // Dolby Vision without reading HLG as PQ.
        public bool DolbyVisionDisplayOnly { get; set; }
        // Test builds ("dv84 rpu"), together with DolbyVisionDisplayOnly: the
        // system decoder is asked to forward the RPU to the Dolby Vision
        // renderer, HLG tag untouched. CodecFallback is the display-only path.
        public bool DolbyVisionRpuForward { get; set; }
        // Renderer profile set on the media type; empty until it was read back.
        public string DolbyVisionRpuProfile { get; set; } = "";
        // Played from the offline cache (OfflineCache entry id); no network source.
        public string OfflineEntryId { get; set; } = "";
        public bool UsesSdrToneMapping { get; set; }
        public int VideoBitsPerChannel { get; set; }
        // One compatible source from this same authorized response. Never points
        // back to the primary source, so playback failure cannot retry forever.
        public PlaybackInfo CodecFallback { get; set; }
        public string QualityNotice { get; set; } = "";
        public IReadOnlyList<PlaybackQuality> AvailableQualities { get; set; } = Array.Empty<PlaybackQuality>();
        public bool RequiresHttpHeaders { get; set; } = true;
    }

    public sealed class PlaybackQuality
    {
        public int Id { get; set; }
        public string Label { get; set; } = "";
        public bool RequiresLogin { get; set; }
        public bool RequiresPremium { get; set; }
        public bool IsAvailable { get; set; } = true;
        // Explicit 4K and HDR tiers can stay visible when disabled by capabilities.
        public bool IsVisible { get; set; } = true;
        public bool IsCapabilityPending { get; set; }
        public bool RequiresCompatibilityTrial { get; set; }
        // Whether this response actually returned a track for the tier.
        public bool HasPlaybackSource { get; set; }
        public bool IsProbe { get; set; }
        public string Reason { get; set; } = "";
    }

    public sealed class CommentPage
    {
        public IReadOnlyList<CommentItem> Items { get; set; } = Array.Empty<CommentItem>();
        public bool HasMore { get; set; }
        public long Total { get; set; }
        // Opaque application state retaining the server's offset or explicitly
        // returned numeric next cursor; never incremented from a local page count.
        public string NextCursor { get; set; } = "";
        public bool TotalKnown { get; set; }
        public bool IsClosed { get; set; }
        public bool IsPartial { get; set; }
        public string Notice { get; set; } = "";
    }

    public sealed class CommentItem
    {
        public long Id { get; set; }
        // A reaction belongs to the exact comment subject, including dynamics.
        public long Oid { get; set; }
        public int Type { get; set; }
        public long RootId { get; set; }
        public long AuthorMid { get; set; }
        public string Author { get; set; } = "";
        public string AvatarUrl { get; set; } = "";
        public int? Level { get; set; }
        public bool IsUploader { get; set; }
        public bool IsPinned { get; set; }
        public string IpLocation { get; set; } = "";
        public string FanNumber { get; set; } = "";
        public string FanBadgeImageUrl { get; set; } = "";
        public string Content { get; set; } = "";
        public string TimeText { get; set; } = "";
        public long Likes { get; set; }
        public CommentVote Vote { get; set; }
        public bool VoteKnown { get; set; }
        public long VoteAccountMid { get; set; }
        public long ReplyCount { get; set; }
        public IReadOnlyList<CommentItem> Replies { get; set; } = Array.Empty<CommentItem>();
        public IReadOnlyList<CommentContentPart> ContentParts { get; set; } = Array.Empty<CommentContentPart>();
        public IReadOnlyList<CommentPicture> Pictures { get; set; } = Array.Empty<CommentPicture>();
    }

    public sealed class CommentContentPart
    {
        public string Text { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        // Keep the original token so a missing emoji image never erases content.
        public string AltText { get; set; } = "";
        // Paid/collection emotes can be larger than an ordinary inline face.
        // Preserve source dimensions for aspect ratio; zero means unspecified.
        public double Width { get; set; }
        public double Height { get; set; }
        public double Scale { get; set; } = 1;
        public bool IsImage => !string.IsNullOrEmpty(ImageUrl);
    }

    public sealed class CommentPicture
    {
        // Full original image, never a thumbnail rewrite or a guessed CDN URL.
        public string ImageUrl { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
    }

    public enum CommentVote { None = 0, Like = 1, Hate = 2 }

    public sealed class CommentVoteResult
    {
        public long Oid { get; set; }
        public int Type { get; set; }
        public long CommentId { get; set; }
        public long AccountMid { get; set; }
        public CommentVote Vote { get; set; }
        // Bilibili publishes a like count, but not a public dislike count.
        public long Likes { get; set; }
    }

    public sealed class CommentReplyPage
    {
        public IReadOnlyList<CommentItem> Items { get; set; } = Array.Empty<CommentItem>();
        public int Page { get; set; }
        public long Total { get; set; }
        public bool TotalKnown { get; set; }
        public bool HasMore { get; set; }
        public bool IsPartial { get; set; }
        public string Notice { get; set; } = "";
    }

    public sealed class DanmakuItem
    {
        public IReadOnlyList<CommentContentPart> ContentParts { get; set; } = Array.Empty<CommentContentPart>();
        public double Time { get; set; }
        public string SenderHash { get; set; } = "";
        public string Text { get; set; } = "";
        public int Color { get; set; } = 16777215;
        public int Mode { get; set; } = 1;
        public int FontSize { get; set; } = 25;
    }

    public sealed class QrLoginInfo
    {
        public string Url { get; set; } = "";
        public string Key { get; set; } = "";
    }

    public enum QrLoginStatus
    {
        WaitingForScan,
        WaitingForConfirmation,
        Expired,
        Success
    }

    public sealed class UserProfile
    {
        public long Mid { get; set; }
        public string Name { get; set; } = "";
        public string AvatarUrl { get; set; } = "";
        public bool IsPremium { get; set; }
    }
}
