using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace BiliXbox.Services
{
    // Screenshots are also kept in LocalState\Screenshots; only the newest
    // MaximumKept files stay.
    internal static class ScreenshotStore
    {
        internal const int MaximumKept = 20;

        internal static string NewFileName(DateTimeOffset now)
            => "DanmuDeck_" + now.ToLocalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".png";

        internal static async Task<StorageFile> SaveAsync(byte[] png, string fileName)
        {
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("Screenshots", CreationCollisionOption.OpenIfExists);
            var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.GenerateUniqueName);
            await FileIO.WriteBytesAsync(file, png);
            try
            {
                var files = await folder.GetFilesAsync();
                foreach (var old in files.Where(item => item.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(item => item.DateCreated).Skip(MaximumKept))
                    await old.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { PlaybackDiagnosticsLog.Record("screenshot-prune-failed hresult=" + ex.HResult.ToString("X8")); }
            return file;
        }
    }
}
