using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Services;
using Windows.Web.Http;

namespace BiliXbox.Controls
{
    public sealed partial class LiveHubView
    {
        private static readonly TimeSpan AudioLayoutTimeout = TimeSpan.FromSeconds(3);

        // True only when the room is known to send more channels than the system
        // AAC decoder supports. Unknown layouts stay on the native pipeline.
        private async Task<bool> NeedsFfmpegAudioAsync(IReadOnlyList<string> candidates, long roomId, CancellationToken token)
        {
            int channels = 0;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var http = new HttpClient())
            {
                limit.CancelAfter(AudioLayoutTimeout);
                http.DefaultRequestHeaders.Referer = new Uri("https://live.bilibili.com/" + roomId);
                http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                foreach (string address in candidates.Take(3))
                {
                    try { channels = await ReadLiveChannelsAsync(http, address, limit.Token); }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { channels = 0; }
                    if (channels > 0 || limit.IsCancellationRequested) break;
                }
            }
            token.ThrowIfCancellationRequested();
            bool needed = channels > LiveAudioLayout.SystemAacChannelLimit;
            RecordLive("audio-layout channels=" + channels + " route=" + (needed ? "ffmpeg" : "system"));
            return needed;
        }

        private static async Task<int> ReadLiveChannelsAsync(HttpClient http, string address, CancellationToken token)
        {
            Uri uri;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri)) return 0;
            string text = await http.GetStringAsync(uri).AsTask(token);
            var variant = LiveHlsPlaylistParser.FindVariant(text, uri);
            if (variant != null) { uri = variant; text = await http.GetStringAsync(uri).AsTask(token); }
            var map = LiveHlsPlaylistParser.ParseMedia(text, uri)?.MapUri;
            if (map == null) return 0; // MPEG-TS variant: try the next address.
            var init = await http.GetBufferAsync(map).AsTask(token);
            return LiveAudioLayout.ReadAacChannels(init.ToArray());
        }
    }
}
