using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DanmuDeck.Relay
{
    // Screenshots sent from the console (弹幕舱 > 已保存的截图 > 传到手机). They are kept in
    // %LOCALAPPDATA%\DanmuDeck Relay\Screenshots until saved to Pictures\DanmuDeck.
    internal static class Screenshots
    {
        internal const int MaxBytes = 64 * 1024 * 1024;
        internal static readonly string Folder = System.IO.Path.Combine(Store.Folder, "Screenshots");
        private static readonly ConcurrentDictionary<string, Incoming> InFlight = new ConcurrentDictionary<string, Incoming>();

        private sealed class Incoming
        {
            internal FileStream Out;
            internal string TempPath, Name, Title, From;
            internal int Size, Received;
        }

        internal sealed record Shot(string Path, string Title, string From, DateTime Time);

        internal static string SavedFolder => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "DanmuDeck");

        internal static List<Shot> List()
        {
            Directory.CreateDirectory(Folder);
            return Directory.EnumerateFiles(Folder)
                .Where(f => !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .Select(f =>
                {
                    JsonObject meta = null;
                    try { meta = JsonNode.Parse(File.ReadAllText(f + ".json")) as JsonObject; } catch (Exception) { }
                    long received = (long?)meta?["received"] ?? 0;
                    var time = received > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(received).LocalDateTime : File.GetLastWriteTime(f);
                    return new Shot(f, (string)meta?["title"] ?? "", (string)meta?["from"] ?? "", time);
                })
                .OrderByDescending(s => s.Time).ToList();
        }

        internal static void Delete(Shot shot)
        {
            try { File.Delete(shot.Path); File.Delete(shot.Path + ".json"); } catch (Exception) { }
        }

        // Returns the copy in Pictures\DanmuDeck.
        internal static string SaveToPictures(Shot shot)
        {
            Directory.CreateDirectory(SavedFolder);
            string name = System.IO.Path.GetFileName(shot.Path), target = System.IO.Path.Combine(SavedFolder, name);
            for (int n = 2; File.Exists(target); ++n)
                target = System.IO.Path.Combine(SavedFolder, System.IO.Path.GetFileNameWithoutExtension(name) + " (" + n + ")" + System.IO.Path.GetExtension(name));
            File.Copy(shot.Path, target);
            return target;
        }

        private static string SafeName(string name)
        {
            string clean = Regex.Replace(name ?? "", "[^0-9A-Za-z._-]", "_").Trim('.');
            if (clean.Length > 80) clean = clean.Substring(0, 80);
            return clean.Length == 0 || !clean.Contains('.') ? "DanmuDeck_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png" : clean;
        }

        private static string Key(Peer peer, JsonObject m) => peer.DeviceId + "/" + m["id"];

        internal static bool Begin(Peer peer, JsonObject m)
        {
            int size;
            try { size = m["size"]?.GetValue<int>() ?? -1; } catch (Exception) { return false; }
            if (size <= 0 || size > MaxBytes) return false;
            Directory.CreateDirectory(Folder);
            string key = Key(peer, m);
            if (InFlight.TryRemove(key, out var old)) Discard(old);
            string temp = System.IO.Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".part");
            InFlight[key] = new Incoming
            {
                Out = new FileStream(temp, FileMode.CreateNew), TempPath = temp, Name = SafeName((string)m["name"]), Size = size,
                Title = (string)m["title"] ?? "", From = peer.Name
            };
            return true;
        }

        internal static bool Chunk(Peer peer, JsonObject m)
        {
            if (!InFlight.TryGetValue(Key(peer, m), out var item)) return false;
            try
            {
                var bytes = Convert.FromBase64String((string)m["data"] ?? "");
                item.Received += bytes.Length;
                if (item.Received > item.Size) throw new InvalidDataException("too large");
                item.Out.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception)
            {
                if (InFlight.TryRemove(Key(peer, m), out var gone)) Discard(gone);
                return false;
            }
        }

        // The saved shot, or null when the transfer was incomplete.
        internal static Shot End(Peer peer, JsonObject m)
        {
            if (!InFlight.TryRemove(Key(peer, m), out var item)) return null;
            try
            {
                item.Out.Dispose();
                if (item.Received != item.Size) { File.Delete(item.TempPath); return null; }
                string target = System.IO.Path.Combine(Folder, item.Name);
                if (File.Exists(target))
                    target = System.IO.Path.Combine(Folder, System.IO.Path.GetFileNameWithoutExtension(item.Name) + "_" + DateTime.Now.ToString("HHmmssfff") + System.IO.Path.GetExtension(item.Name));
                File.Move(item.TempPath, target);
                var now = DateTimeOffset.Now;
                File.WriteAllText(target + ".json", new JsonObject { ["title"] = item.Title, ["from"] = item.From, ["received"] = Compat.UnixMilliseconds(now) }.ToJsonString());
                return new Shot(target, item.Title, item.From, now.LocalDateTime);
            }
            catch (Exception ex)
            {
                RelayHub.Record("截图保存失败：" + ex.Message);
                try { File.Delete(item.TempPath); } catch (Exception) { }
                return null;
            }
        }

        internal static void AbortAll(Peer peer)
        {
            foreach (var key in InFlight.Keys.Where(k => k.StartsWith(peer.DeviceId + "/", StringComparison.Ordinal)).ToList())
                if (InFlight.TryRemove(key, out var item)) Discard(item);
        }

        private static void Discard(Incoming item)
        {
            try { item.Out.Dispose(); File.Delete(item.TempPath); } catch (Exception) { }
        }
    }
}
