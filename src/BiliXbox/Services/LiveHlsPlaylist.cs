namespace BiliXbox.Services
{
    using System.Collections.Generic;
    using System.Globalization;
    using System;

    // A live room's HLS media playlist: the fMP4 initialization segment and the
    // ordered sliding window of media segments currently offered by the CDN.
    internal sealed class LiveHlsMediaPlaylist
    {
        internal long MediaSequence;
        internal double TargetDuration;
        internal Uri MapUri;
        internal readonly List<Uri> Segments = new List<Uri>();
        internal bool Ended;
    }

    internal static class LiveHlsPlaylistParser
    {
        // Bilibili live addresses return a single-variant master playlist that
        // points at the media playlist carrying #EXT-X-MAP and the segments.
        internal static Uri FindVariant(string text, Uri playlistUri)
        {
            if (string.IsNullOrEmpty(text) || playlistUri == null) return null;
            var lines = Lines(text);
            for (int i = 0; i < lines.Count; ++i)
            {
                if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) continue;
                for (int j = i + 1; j < lines.Count; ++j)
                {
                    if (lines[j].Length == 0) continue;
                    if (lines[j][0] == '#') continue;
                    Uri resolved;
                    return Uri.TryCreate(playlistUri, lines[j], out resolved) ? resolved : null;
                }
            }
            return null;
        }

        internal static LiveHlsMediaPlaylist ParseMedia(string text, Uri playlistUri)
        {
            if (string.IsNullOrEmpty(text) || playlistUri == null) return null;
            var playlist = new LiveHlsMediaPlaylist();
            string map = null;
            foreach (string line in Lines(text))
            {
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                    {
                        long sequence;
                        if (long.TryParse(ValueAfterPrefix(line, "#EXT-X-MEDIA-SEQUENCE:"), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out sequence) && sequence >= 0) playlist.MediaSequence = sequence;
                    }
                    else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
                        double.TryParse(ValueAfterPrefix(line, "#EXT-X-TARGETDURATION:"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out playlist.TargetDuration);
                    else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                        map = AttributeValue(line, "URI");
                    else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal)) playlist.Ended = true;
                    continue;
                }
                Uri segment;
                if (Uri.TryCreate(playlistUri, line, out segment)) playlist.Segments.Add(segment);
            }
            Uri mapUri;
            if (!string.IsNullOrEmpty(map) && Uri.TryCreate(playlistUri, map, out mapUri)) playlist.MapUri = mapUri;
            return playlist;
        }

        // Reads one attribute of a quoted-string tag line such as
        // #EXT-X-MAP:URI="h1798254456.m4s",BYTERANGE="100@0".
        internal static string AttributeValue(string line, string name)
        {
            if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(name)) return null;
            int colon = line.IndexOf(':');
            int position = colon < 0 ? 0 : colon + 1;
            while (position < line.Length)
            {
                int equals = line.IndexOf('=', position);
                if (equals < 0) return null;
                string key = line.Substring(position, equals - position).Trim();
                int valueStart = equals + 1;
                string value;
                int next;
                if (valueStart < line.Length && line[valueStart] == '"')
                {
                    int close = line.IndexOf('"', valueStart + 1);
                    if (close < 0) return null;
                    value = line.Substring(valueStart + 1, close - valueStart - 1);
                    next = line.IndexOf(',', close + 1);
                }
                else
                {
                    int comma = line.IndexOf(',', valueStart);
                    value = line.Substring(valueStart, (comma < 0 ? line.Length : comma) - valueStart).Trim();
                    next = comma;
                }
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
                if (next < 0) return null;
                position = next + 1;
            }
            return null;
        }

        private static string ValueAfterPrefix(string line, string prefix)
            => line.Substring(prefix.Length).Trim();

        private static List<string> Lines(string text)
        {
            var lines = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length > 0) lines.Add(line);
            }
            return lines;
        }
    }
}
