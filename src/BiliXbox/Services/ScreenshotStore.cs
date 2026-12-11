using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace BiliXbox.Services
{
    // Screenshots are kept in LocalState\Screenshots and listed in 个人中心 >
    // 已保存的截图; only the newest MaximumKept files stay. The video title of
    // each picture (when it was taken in the player) is kept in LocalSettings.
    internal static class ScreenshotStore
    {
        internal const int MaximumKept = 100;
        private const string FolderName = "Screenshots", TitleContainer = "screenshotTitles";

        internal sealed class Entry
        {
            public StorageFile File;
            public DateTimeOffset Taken;
            public string Title = "";
        }

        internal static string NewFileName(DateTimeOffset now)
            => "DanmuDeck_" + now.ToLocalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".png";

        private static Task<StorageFolder> FolderAsync()
            => ApplicationData.Current.LocalFolder.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists).AsTask();

        private static ApplicationDataContainer Titles()
            => ApplicationData.Current.LocalSettings.CreateContainer(TitleContainer, ApplicationDataCreateDisposition.Always);

        internal static async Task<StorageFile> SaveAsync(byte[] png, string fileName, string title = null)
        {
            var folder = await FolderAsync();
            var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.GenerateUniqueName);
            await FileIO.WriteBytesAsync(file, png);
            try { if (!string.IsNullOrWhiteSpace(title)) Titles().Values[file.Name] = title.Length > 200 ? title.Substring(0, 200) : title; }
            catch (Exception) { /* The title is optional. */ }
            try
            {
                var files = await folder.GetFilesAsync();
                foreach (var old in files.Where(item => item.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(item => item.DateCreated).Skip(MaximumKept))
                    await DeleteAsync(old);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { PlaybackDiagnosticsLog.Record("screenshot-prune-failed hresult=" + ex.HResult.ToString("X8")); }
            return file;
        }

        // Newest first.
        internal static async Task<IReadOnlyList<Entry>> ListAsync()
        {
            var folder = await FolderAsync();
            var files = await folder.GetFilesAsync();
            var titles = Titles();
            return files.Where(item => item.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.DateCreated)
                .Select(item => new Entry { File = item, Taken = item.DateCreated, Title = titles.Values[item.Name] as string ?? "" })
                .ToList();
        }

        internal static async Task DeleteAsync(StorageFile file)
        {
            string name = file.Name;
            await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
            try { Titles().Values.Remove(name); } catch (Exception) { }
        }

        internal static async Task DeleteAllAsync()
        {
            foreach (var entry in await ListAsync()) await DeleteAsync(entry.File);
        }
    }
}
