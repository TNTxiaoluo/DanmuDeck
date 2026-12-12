using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BiliXbox.Services
{
    // DanmuDeck Relay protocol v1, shared with relay/android (Protocol.kt).
    //   discovery  the relay multicasts "NOTIFY * HTTP/1.1" to 239.255.255.250:1900
    //              every 3 s with NT urn:danmudeck:relay:1 and X-DD-* headers
    //   transport  ws://<relay>:9959/dd, JSON text frames
    //   pairing    proof = HMAC(code, "proof" + nonceR + nonceD)
    //              K     = HMAC(code, "dd-pair" + nonceR + nonceD)
    //   reconnect  relay mac = HMAC(K, "r" + nonceD + nonceR), device mac = HMAC(K, "d" + nonceR + nonceD)
    internal static class RelayProtocol
    {
        internal const string NotifyType = "urn:danmudeck:relay:1";
        internal const int MaxPairAttempts = 5;
        internal const int RelayPort = 9959;

        // A manual connection accepts only canonical private IPv4 addresses.
        // Never allow URI components, hostnames or alternate numeric notations.
        internal static bool IsLanAddress(string address)
        {
            if (string.IsNullOrEmpty(address) || address.Length > 15) return false;
            string[] parts = address.Split('.');
            if (parts.Length != 4) return false;
            var octets = new byte[4];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part.Length > 3 || (part.Length > 1 && part[0] == '0')) return false;
                foreach (char c in part) if (c < '0' || c > '9') return false;
                if (!byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out octets[i])) return false;
            }
            return octets[0] == 10 || (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31)
                || (octets[0] == 192 && octets[1] == 168);
        }

        // A manually entered address has no SSDP identity. Both Relay 1.0.0
        // implementations supply it in pair_begin, before the PIN is shown.
        internal static bool IsPairingIdentity(string advertisedId, string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            foreach (char c in id)
                if (!(c >= '0' && c <= '9' || c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c == '-' || c == '_')) return false;
            return string.IsNullOrEmpty(advertisedId) || advertisedId == id;
        }

        internal static string Nonce()
        {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Hex(bytes);
        }

        // Six digits, uniformly distributed.
        internal static string PairingCode()
        {
            var bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                while (true)
                {
                    rng.GetBytes(bytes);
                    uint value = BitConverter.ToUInt32(bytes, 0);
                    if (value < 4294000000u) return (value % 1000000u).ToString("000000", CultureInfo.InvariantCulture);
                }
            }
        }

        internal static byte[] Hmac(byte[] key, string message)
        {
            using (var hmac = new HMACSHA256(key)) return hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
        }

        internal static string PairProof(string code, string nonceR, string nonceD)
            => Hex(Hmac(Encoding.UTF8.GetBytes(code), "proof" + nonceR + nonceD));

        internal static byte[] PairKey(string code, string nonceR, string nonceD)
            => Hmac(Encoding.UTF8.GetBytes(code), "dd-pair" + nonceR + nonceD);

        internal static string RelayMac(byte[] key, string nonceD, string nonceR) => Hex(Hmac(key, "r" + nonceD + nonceR));

        internal static string DeviceMac(byte[] key, string nonceR, string nonceD) => Hex(Hmac(key, "d" + nonceR + nonceD));

        internal static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }

        // Constant-time comparison of two hex strings.
        internal static bool Same(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; ++i) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        // A relay announcement, or null for any other SSDP datagram.
        internal static RelayAnnouncement ParseNotify(string text, string remoteAddress)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith("NOTIFY", StringComparison.OrdinalIgnoreCase)) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }
            string nt, nts, id, port;
            if (!headers.TryGetValue("NT", out nt) || nt != NotifyType) return null;
            if (headers.TryGetValue("NTS", out nts) && nts != "ssdp:alive") return null;
            if (!headers.TryGetValue("X-DD-ID", out id) || id.Length == 0 || id.Length > 64) return null;
            int portNumber;
            if (!headers.TryGetValue("X-DD-PORT", out port) || !int.TryParse(port, NumberStyles.Integer, CultureInfo.InvariantCulture, out portNumber)
                || portNumber <= 0 || portNumber > 65535) return null;
            string name, target, pairing;
            headers.TryGetValue("X-DD-NAME", out name);
            headers.TryGetValue("X-DD-TARGET", out target);
            headers.TryGetValue("X-DD-PAIRING", out pairing);
            return new RelayAnnouncement
            {
                Id = id, Name = string.IsNullOrWhiteSpace(name) ? "Android" : name, Address = remoteAddress ?? "", Port = portNumber,
                Target = (target ?? "").ToLowerInvariant(), Pairing = pairing == "1"
            };
        }

        // Whether a pairing announcement is meant for this kind of device.
        internal static bool WantsPairing(RelayAnnouncement announcement, string platform)
            => announcement != null && announcement.Pairing && announcement.Target == platform;
    }

    internal sealed class RelayAnnouncement
    {
        internal string Id { get; set; }
        internal string Name { get; set; }
        internal string Address { get; set; }
        internal int Port { get; set; }
        internal string Target { get; set; }
        internal bool Pairing { get; set; }
    }
}
