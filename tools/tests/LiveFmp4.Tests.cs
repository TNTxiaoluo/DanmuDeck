namespace BiliXbox.LiveFmp4Tests
{
    using System.IO;
    using System.Threading;
    using System;
    using BiliXbox.Services;

    public static class Tests
    {
        private static int checks;

        private static void Check(bool value, string reason)
        {
            ++checks;
            if (!value) throw new Exception(reason);
        }

        public static string Run()
        {
            Playlist();
            Buffer();
            return "PASS: " + checks + " live HLS fMP4 playlist/stream-buffer checks (offline, no device media).";
        }

        private static void Playlist()
        {
            var playlistUri = new Uri("https://d1--cn-gotcha204.bilivideo.com/live-bvc/270596/live_4oiba3_SfW3gZu_xma/index.m3u8?expires=1798300050&qn=10000");
            string master = "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=2560000\n"
                + "https://d1--cn-gotcha104.bilivideo.com/live-bvc/482080/live_4oiba3_SfW3gZu_xma/index.m3u8?expires=1798301306&qn=10000\n";
            var variant = LiveHlsPlaylistParser.FindVariant(master, playlistUri);
            Check(variant != null && variant.Host == "d1--cn-gotcha104.bilivideo.com"
                && variant.Query == "?expires=1798301306&qn=10000", "master playlist resolves its variant url");
            Check(LiveHlsPlaylistParser.FindVariant("", playlistUri) == null
                && LiveHlsPlaylistParser.FindVariant(master, null) == null, "missing master lists are rejected");

            string mediaText = string.Join("\n", new[]
            {
                "#EXTM3U", "#EXT-X-VERSION:7", "#EXT-X-START:TIME-OFFSET=0", "#EXT-X-MEDIA-SEQUENCE:631110580",
                "#EXT-X-TARGETDURATION:1", "#EXT-X-MAP:URI=\"h1798254456.m4s\"",
                "#EXT-BILI-AUX:2a0f9fb|K|c4095|1804ebef", "#EXTINF:1.00,c4095|1804ebef", "631110580.m4s",
                "#EXT-BILI-AUX:2a0fde3|N|cdc7b|a4cfb055", "#EXTINF:1.00,cdc7b|a4cfb055", "631110581.m4s",
                "#EXT-BILI-AUX:2a101cb|N|a8fff|8707acf2", "#EXTINF:0.17,a8fff|8707acf2", "631110582.m4s", ""
            });
            var media = LiveHlsPlaylistParser.ParseMedia(mediaText, playlistUri);
            Check(media != null, "media playlist parses");
            Check(media.MediaSequence == 631110580, "media sequence number is kept");
            Check(media.TargetDuration == 1, "target duration is parsed");
            Check(!media.Ended, "live playlist is not ended");
            Check(media.MapUri != null && media.MapUri.AbsoluteUri
                == "https://d1--cn-gotcha204.bilivideo.com/live-bvc/270596/live_4oiba3_SfW3gZu_xma/h1798254456.m4s",
                "init segment resolves against the media playlist directory");
            Check(media.Segments.Count == 3, "only media segments are collected");
            Check(media.Segments[0].AbsoluteUri.EndsWith("/631110580.m4s", StringComparison.Ordinal), "first segment uri resolves");
            Check(media.Segments[2].AbsoluteUri.EndsWith("/631110582.m4s", StringComparison.Ordinal), "segment order is preserved");
            Check(LiveHlsPlaylistParser.FindVariant(mediaText, playlistUri) == null, "a media playlist has no variant");

            Check(LiveHlsPlaylistParser.ParseMedia("", playlistUri) == null
                && LiveHlsPlaylistParser.ParseMedia(null, playlistUri) == null, "empty playlists are rejected");
            Check(LiveHlsPlaylistParser.ParseMedia(mediaText, null) == null, "a playlist needs its base address");
            Check(LiveHlsPlaylistParser.ParseMedia("#EXTM3U\n#EXT-X-FOO:bar\n\n", playlistUri).Segments.Count == 0,
                "tag lines are not taken as segments");

            var ended = LiveHlsPlaylistParser.ParseMedia("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:9\n#EXT-X-ENDLIST\n", playlistUri);
            Check(ended.Ended && ended.Segments.Count == 0 && ended.MapUri == null, "ended playlists are recognised");

            var absolute = LiveHlsPlaylistParser.ParseMedia(
                "#EXTM3U\n#EXT-X-MAP:URI=\"https://cdn.example/hdr/init.mp4\",BYTERANGE=\"100@0\"\nhttps://cdn.example/hdr/7.m4s?x=1\n",
                playlistUri);
            Check(absolute.MapUri.AbsoluteUri == "https://cdn.example/hdr/init.mp4", "quoted map uri before other attributes");
            Check(absolute.Segments.Count == 1 && absolute.Segments[0].AbsoluteUri == "https://cdn.example/hdr/7.m4s?x=1",
                "absolute segment urls keep their query");
            Check(LiveHlsPlaylistParser.AttributeValue("#EXT-X-MAP:URI=\"a.m4s\"", "uri") == "a.m4s", "attribute lookup ignores case");
            Check(LiveHlsPlaylistParser.AttributeValue("#EXT-X-MAP:URI=\"a.m4s\"", "missing") == null, "missing attribute is null");
        }

        private static void Buffer()
        {
            var buffer = new LiveFmp4Buffer(1024 * 1024);
            Check(buffer.Size == 0 && buffer.DroppedFrom == 0, "new live buffer is empty");
            buffer.Append(new byte[] { 1, 2, 3 });
            buffer.Append(null);
            buffer.Append(new byte[] { 4, 5 });
            Check(buffer.Size == 5, "appends extend the byte stream");

            var destination = new byte[16];
            Check(buffer.ReadAsync(0, destination, 0, 16, CancellationToken.None).GetAwaiter().GetResult() == 5,
                "read copies the bytes the producer appended");
            Check(destination[0] == 1 && destination[3] == 4 && destination[4] == 5, "read returns bytes in order");
            Check(buffer.ReadAsync(2, destination, 1, 2, CancellationToken.None).GetAwaiter().GetResult() == 2
                && destination[1] == 3 && destination[2] == 4, "read crosses a chunk boundary");
            Check(buffer.ReadAsync(2, destination, 0, 2, CancellationToken.None).GetAwaiter().GetResult() == 2
                && destination[0] == 3 && destination[1] == 4, "a full read stops at count even with more data buffered");

            var waiting = buffer.ReadAsync(5, destination, 0, 4, CancellationToken.None);
            Check(!waiting.IsCompleted, "reads at the live edge wait for new segments");
            buffer.Append(new byte[] { 6, 7 });
            Check(waiting.GetAwaiter().GetResult() == 2 && destination[0] == 6 && destination[1] == 7,
                "a waiting read resumes with the next appended segment");

            var cancelBuffer = new LiveFmp4Buffer(1024 * 1024);
            using (var cts = new CancellationTokenSource())
            {
                var blocked = cancelBuffer.ReadAsync(0, destination, 0, 4, cts.Token);
                cts.Cancel();
                bool cancelled = false;
                try { blocked.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "cancellation releases a waiting read");
            }

            buffer.Fault(new IOException("network lost"));
            bool faulted = false;
            try { buffer.ReadAsync(0, destination, 0, 2, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (IOException error) { faulted = error.Message.Contains("network lost"); }
            Check(faulted, "a faulted stream throws instead of returning buffered bytes");
            buffer.Append(new byte[] { 8 });
            Check(buffer.Size == 7, "faulted streams ignore further appends");

            var ending = new LiveFmp4Buffer(1024 * 1024);
            ending.Append(new byte[] { 9 });
            ending.End();
            Check(ending.ReadAsync(0, destination, 0, 8, CancellationToken.None).GetAwaiter().GetResult() == 1,
                "an ended stream drains buffered bytes");
            Check(ending.ReadAsync(1, destination, 0, 8, CancellationToken.None).GetAwaiter().GetResult() == 0,
                "an ended stream reports end of stream");
            ending.Append(new byte[] { 1, 2 });
            Check(ending.Size == 1, "ended streams ignore further appends");

            var retained = new LiveFmp4Buffer(1024 * 1024);
            const int chunkBytes = 400 * 1024;
            long total = 0;
            for (int chunk = 0; chunk < 6; ++chunk)
            {
                var bytes = new byte[chunkBytes];
                for (int i = 0; i < bytes.Length; ++i) bytes[i] = (byte)((total + i) % 251);
                retained.Append(bytes);
                total += bytes.Length;
            }
            Check(retained.Size == total, "pruning keeps the absolute stream size");
            Check(retained.DroppedFrom > 0 && retained.DroppedFrom < total, "old segments are dropped to bound memory");
            Check(retained.Size - retained.DroppedFrom <= 1024 * 1024, "the retained window stays bounded");
            var window = new byte[1000];
            Check(retained.ReadAsync(retained.DroppedFrom, window, 0, 1000, CancellationToken.None).GetAwaiter().GetResult() == 1000,
                "the retained window is readable from its start");
            bool matches = true;
            for (int i = 0; i < window.Length; ++i)
                if (window[i] != (byte)((retained.DroppedFrom + i) % 251)) matches = false;
            Check(matches, "retained bytes keep their stream offset");
            bool dropped = false;
            try { retained.ReadAsync(0, window, 0, 16, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (IOException) { dropped = true; }
            Check(dropped, "reads before the retained window are rejected");
        }
    }
}
