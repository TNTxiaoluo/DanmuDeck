using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DanmuDeck.Relay
{
    // The phone's "_nva_ext_" payload (URI query or DIDL longDescription): AES-128-CBC
    // with a fixed key/IV over deflated JSON, base64url-encoded; older clients send hex
    // without deflate, or plain JSON. Same logic as NvaExt in CastReceiver.cs / NvaExt.kt.
    internal static class NvaExt
    {
        private static readonly byte[] Key = Encoding.UTF8.GetBytes("1pzhA828t4i.6Oq@");

        internal static JsonObject Decode(string value)
        {
            try
            {
                string text = (value ?? "").Trim();
                if (text.Length == 0) return null;
                if (text.Contains('%')) text = WebUtility.UrlDecode(text);
                if (text.StartsWith("{")) return JsonNode.Parse(text) as JsonObject;
                foreach (var cipher in new[] { Base64Url(text), Hex(text) })
                {
                    var plain = Decrypt(cipher);
                    if (plain == null) continue;
                    foreach (var candidate in new[] { Inflate(plain), plain })
                        if (candidate != null && candidate.Length > 0 && candidate[0] == (byte)'{')
                            return JsonNode.Parse(Encoding.UTF8.GetString(candidate)) as JsonObject;
                }
            }
            catch (Exception) { }
            return null;
        }

        // Bilibili cast URLs carry the video identity in nva_ext.content.
        internal static JsonObject ContentFromUrl(string url)
        {
            var match = Regex.Match(url ?? "", "[?&](?:_nva_ext_|nva_ext)=([^&#]+)");
            return match.Success ? Content(Decode(WebUtility.UrlDecode(match.Groups[1].Value))) : null;
        }

        // The identity sits in "content" (or at the top level of older payloads).
        internal static JsonObject Content(JsonObject ext)
        {
            if (ext == null) return null;
            var content = ext["content"] as JsonObject ?? ext;
            foreach (var key in new[] { "aid", "avid", "epid", "epId", "ep_id", "eid", "roomId", "room_id" })
                if (long.TryParse(content[key]?.ToString(), out long v) && v > 0) return content;
            return null;
        }

        private static byte[] Base64Url(string text)
        {
            try
            {
                var s = new StringBuilder();
                foreach (char c in text) if (!char.IsWhiteSpace(c)) s.Append(c == '-' ? '+' : c == '_' ? '/' : c);
                while (s.Length % 4 != 0) s.Append('=');
                return Convert.FromBase64String(s.ToString());
            }
            catch (Exception) { return null; }
        }

        private static byte[] Hex(string text)
        {
            try { return text.Length % 2 == 0 ? Compat.FromHex(text) : null; } catch (Exception) { return null; }
        }

        private static byte[] Decrypt(byte[] cipher)
        {
            if (cipher == null || cipher.Length == 0 || cipher.Length % 16 != 0) return null;
            try
            {
                using var aes = Aes.Create();
                aes.Key = Key;
                return Compat.DecryptCbc(cipher, Key, Key, PaddingMode.PKCS7);
            }
            catch (Exception) { return null; }
        }

        // Raw deflate, or zlib-wrapped (0x78 header).
        private static byte[] Inflate(byte[] data)
        {
            if (data.Length < 2) return null;
            bool zlib = data[0] == 0x78 && (data[0] * 256 + data[1]) % 31 == 0;
            try
            {
                // net48 has no ZLibStream. A zlib stream is a 2-byte header followed
                // by the same raw deflate payload DeflateStream already handles.
                using var input = new MemoryStream(data, zlib ? 2 : 0, data.Length - (zlib ? 2 : 0), false);
                using Stream inflater = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                inflater.CopyTo(output);
                return output.Length > 0 ? output.ToArray() : null;
            }
            catch (Exception) { return null; }
        }
    }
}
