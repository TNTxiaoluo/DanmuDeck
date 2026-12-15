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
            internal string TempPath, Name, Title, From, Dir;
            internal int Size, Received;
            internal bool Log;
        }

        internal sealed record Shot(string Path, string Title, string From, DateTime Time, bool IsLog = false);

        // Log bundles (弹幕舱 > 设置 > 导出诊断日志) go straight to Documents\DanmuDeck\Logs,
        // ready to attach to a report.
        internal static string LogFolder => Environment.GetEnvironmentVariable("DANMUDECK_RELAY_HOME") != null
            ? System.IO.Path.Combine(Store.Folder, "Logs")
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DanmuDeck", "Logs");

        internal static int LogCount()
        {
            try { return Directory.Exists(LogFolder) ? Directory.EnumerateFiles(LogFolder, "*.zip").Count() : 0; }
            catch (Exception) { return 0; }
        }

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

        private static string SafeName(string name, bool log)
        {
            string clean = Regex.Replace(name ?? "", "[^0-9A-Za-z._-]", "_").Trim('.');
            if (clean.Length > 80) clean = clean.Substring(0, 80);
            return clean.Length == 0 || !clean.Contains('.') ? "DanmuDeck_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + (log ? ".zip" : ".png") : clean;
        }

        private static string Key(Peer peer, JsonObject m) => peer.DeviceId + "/" + m["id"];

        internal static bool Begin(Peer peer, JsonObject m)
        {
            int size;
            try { size = m["size"]?.GetValue<int>() ?? -1; } catch (Exception) { return false; }
            if (size <= 0 || size > MaxBytes) return false;
            bool log = (string)m["kind"] == "log";
            string dir = log ? LogFolder : Folder;
            Directory.CreateDirectory(dir);
            string key = Key(peer, m);
            if (InFlight.TryRemove(key, out var old)) Discard(old);
            string temp = System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N") + ".part");
            InFlight[key] = new Incoming
            {
                Out = new FileStream(temp, FileMode.CreateNew), TempPath = temp, Name = SafeName((string)m["name"], log), Size = size,
                Title = (string)m["title"] ?? "", From = peer.Name, Dir = dir, Log = log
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
                string target = System.IO.Path.Combine(item.Dir, item.Name);
                if (File.Exists(target))
                    target = System.IO.Path.Combine(item.Dir, System.IO.Path.GetFileNameWithoutExtension(item.Name) + "_" + DateTime.Now.ToString("HHmmssfff") + System.IO.Path.GetExtension(item.Name));
                File.Move(item.TempPath, target);
                var now = DateTimeOffset.Now;
                if (item.Log) return new Shot(target, item.Title, item.From, now.LocalDateTime, true);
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
