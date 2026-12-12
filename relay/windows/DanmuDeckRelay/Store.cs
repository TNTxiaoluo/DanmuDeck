using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DanmuDeck.Relay
{
    internal sealed record Pairing(string DeviceId, string Name, string Platform, byte[] Key, long PairedAt);

    // %LOCALAPPDATA%\DanmuDeck Relay\settings.json. Pairing keys are protected
    // with DPAPI (current Windows user only).
    internal static class Store
    {
        // DANMUDECK_RELAY_HOME moves it elsewhere (tests).
        internal static readonly string Folder = Environment.GetEnvironmentVariable("DANMUDECK_RELAY_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DanmuDeck Relay");
        private static readonly string FilePath = Path.Combine(Folder, "settings.json");
        private static readonly object Sync = new object();
        private static JsonObject _data;

        private static JsonObject Data
        {
            get
            {
                if (_data != null) return _data;
                try { _data = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex)
                {
                    // Keep the unreadable file instead of overwriting it.
                    try { File.Copy(FilePath, FilePath + ".broken", true); } catch (Exception) { }
                    RelayHub.Record("设置文件读取失败：" + ex.Message);
                }
                return _data ??= new JsonObject();
            }
        }

        private static void Save()
        {
            Directory.CreateDirectory(Folder);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, Data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, FilePath, true);
        }

        private static string Get(string key) { lock (Sync) return (string)Data[key]; }
        private static void Set(string key, JsonNode value) { lock (Sync) { Data[key] = value; Save(); } }

        internal static string RelayId => Get("relayId") ?? Created("relayId", Guid.NewGuid().ToString("N"));

        // The phone 哔哩哔哩 app offers official cast only to a TV-style UDN ("XY" + 35 [0-9A-Z]).
        internal static string TvUuid => Get("tvUuid") ?? Created("tvUuid", "XY" + RandomNumberGenerator.GetString("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ", 35));

        private static string Created(string key, string value) { Set(key, value); return value; }

        internal static string ComputerName => Environment.MachineName;

        internal static bool Welcomed
        {
            get { lock (Sync) return (bool?)Data["welcomed"] ?? false; }
            set => Set("welcomed", value);
        }

        internal static bool StartMinimized
        {
            get { lock (Sync) return (bool?)Data["startMinimized"] ?? true; }
            set => Set("startMinimized", value);
        }

        internal static List<Pairing> Pairings()
        {
            lock (Sync)
            {
                var list = new List<Pairing>();
                if (Data["pairings"] is not JsonArray array) return list;
                foreach (var node in array.OfType<JsonObject>())
                {
                    try
                    {
                        var key = Unprotect(Convert.FromBase64String((string)node["key"]));
                        list.Add(new Pairing((string)node["deviceId"], (string)node["name"] ?? "", (string)node["platform"] ?? "", key, (long?)node["pairedAt"] ?? 0));
                    }
                    catch (Exception ex) { RelayHub.Record("配对记录无法读取：" + ex.Message); }
                }
                return list;
            }
        }

        internal static Pairing Pairing(string deviceId) => Pairings().FirstOrDefault(p => p.DeviceId == deviceId);

        internal static void SavePairing(Pairing pairing) => Write(Pairings().Where(p => p.DeviceId != pairing.DeviceId).Append(pairing));

        internal static void Rename(string deviceId, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            Write(Pairings().Select(p => p.DeviceId == deviceId ? p with { Name = name } : p));
        }

        internal static void RemovePairing(string deviceId) => Write(Pairings().Where(p => p.DeviceId != deviceId));

        private static void Write(IEnumerable<Pairing> pairings)
        {
            lock (Sync)
            {
                var array = new JsonArray();
                foreach (var p in pairings)
                    array.Add(new JsonObject
                    {
                        ["deviceId"] = p.DeviceId, ["name"] = p.Name, ["platform"] = p.Platform,
                        ["key"] = Convert.ToBase64String(Protect(p.Key)), ["pairedAt"] = p.PairedAt
                    });
                Data["pairings"] = array;
                Save();
            }
        }

        // ---- DPAPI ---------------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct Blob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        private const int UiForbidden = 1;

        private static byte[] Protect(byte[] data) => Crypt(data, true);
        private static byte[] Unprotect(byte[] data) => Crypt(data, false);

        private static byte[] Crypt(byte[] data, bool protect)
        {
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var input = new Blob { Size = data.Length, Data = handle.AddrOfPinnedObject() };
                Blob output;
                bool ok = protect ? CryptProtectData(ref input, "DanmuDeck Relay", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
                if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally { LocalFree(output.Data); }
            }
            finally { handle.Free(); }
        }
    }
}
