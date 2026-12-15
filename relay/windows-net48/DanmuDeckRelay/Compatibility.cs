using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace System.Runtime.CompilerServices
{
    // C# 9 `init` accessors and `record` types need IsExternalInit, which the
    // .NET Framework 4.8 BCL does not ship. Defining it here is the standard
    // polyfill and has no runtime behaviour.
    internal static class IsExternalInit { }
}

namespace DanmuDeck.Relay
{
    // .NET Framework 4.8 compatibility helpers. The net9.0 build calls the BCL
    // versions of these directly; every shim here mirrors the exact semantics
    // the relay relies on so the shared source stays a pure copy apart from the
    // call sites in this directory.
    internal static class Compat
    {
        // Environment.TickCount64 (.NET 5+) — wraparound-safe 64-bit millisecond tick.
        // On net48 we combine Environment.TickCount (32-bit, wraps ~49 days) with a
        // high part advanced on each wrap; ordering comparisons stay correct.
        private static long _tickHigh;
        private static int _lastTick;
        internal static long TickCount64
        {
            get
            {
                int now = Environment.TickCount;
                if (now < _lastTick) System.Threading.Interlocked.Increment(ref _tickHigh);
                _lastTick = now;
                // TickCount starts negative after boot; uint cast yields 0-based ms.
                return (_tickHigh << 32) | (uint)now;
            }
        }

        // RandomNumberGenerator.GetString (.NET 6+): uniform pick from a charset.
        internal static string RandomString(string charset, int length)
        {
            if (string.IsNullOrEmpty(charset)) throw new ArgumentException("charset");
            var bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = charset[bytes[i] % charset.Length];
            return new string(chars);
        }

        // DateTimeOffset.ToUnixTimeMilliseconds exists on net45+, but keeping the
        // conversion here makes the call sites uniform across both builds.
        internal static long UnixMillisecondsNow()
        {
            return UnixMilliseconds(DateTimeOffset.UtcNow);
        }

        internal static long UnixMilliseconds(DateTimeOffset value)
        {
            return value.ToUnixTimeMilliseconds();
        }

        // Convert.FromHexString (.NET 5+).
        internal static byte[] FromHex(string text)
        {
            if (text == null || (text.Length & 1) != 0) throw new FormatException("hex");
            var result = new byte[text.Length / 2];
            for (int i = 0; i < result.Length; i++)
            {
                int hi = HexValue(text[i * 2]);
                int lo = HexValue(text[i * 2 + 1]);
                if (hi < 0 || lo < 0) throw new FormatException("hex");
                result[i] = (byte)((hi << 4) | lo);
            }
            return result;
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        // SymmetricAlgorithm.DecryptCbc (.NET Core 2.1+): CBC + explicit IV + PKCS7.
        internal static byte[] DecryptCbc(byte[] cipher, byte[] key, byte[] iv, PaddingMode padding)
        {
            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = padding;
                using (var transform = aes.CreateDecryptor())
                using (var input = new MemoryStream(cipher))
                using (var crypto = new CryptoStream(input, transform, CryptoStreamMode.Read))
                using (var output = new MemoryStream())
                {
                    crypto.CopyTo(output);
                    return output.ToArray();
                }
            }
        }

        // SHA1.HashData (.NET 5+).
        internal static byte[] Sha1(byte[] data)
        {
            using (var sha = SHA1.Create()) return sha.ComputeHash(data);
        }

        // File.Move(path, dest, overwrite) (.NET Core 3+).
        internal static void MoveOverwrite(string source, string destination)
        {
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(source, destination);
        }

        // Deep clone a JsonNode tree. JsonNode.DeepClone() arrived in System.Text.Json 6;
        // the 9.0.4 package used here has it, but parsing the serialised form is
        // bulletproof across every package version and keeps call sites identical.
        internal static JsonNode Clone(JsonNode node)
        {
            return node == null ? null : JsonNode.Parse(node.ToJsonString());
        }
    }
}
