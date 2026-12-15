using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BiliXbox.Services;
using Windows.Storage;
using Windows.System.Profile;

namespace BiliXbox
{
    // 导出诊断日志: the log files in LocalState plus a short device summary,
    // zipped and sent to the paired DanmuDeck Relay (Xbox), or saved to the
    // Downloads folder (Windows). Retail consoles accept no inbound
    // connections, so the console always sends outward to the relay.
    public sealed partial class MainPage
    {
        private bool _logExportBusy;

        private async Task<string> ExportDiagnosticsLogAsync()
        {
            if (_logExportBusy) return "正在导出，请稍候。";
            _logExportBusy = true;
            try
            {
                var link = _relay;
                if (RelayLink.Supported)
                {
                    if (link == null || !link.Online) return RelayLink.IsPaired ? RelayLink.OfflineMessage : RelayLink.NotPairedMessage;
                    if (!link.RelayHas("logs")) return RelayLink.RelayDeviceWord + "上的 DanmuDeck Relay 版本较旧，请更新到 1.0.2 或更高版本后再导出日志。";
                }
                PlaybackDiagnosticsLog.Record("log-export-start");
                await PlaybackDiagnosticsLog.DrainAsync();
                string name = "DanmuDeck_Log_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".zip";
                var bytes = await Task.Run(() => BuildLogBundle());
                StorageFile file;
                if (!RelayLink.Supported)
                {
                    file = await Windows.Storage.DownloadsFolder.CreateFileAsync(name, CreationCollisionOption.GenerateUniqueName);
                    await FileIO.WriteBytesAsync(file, bytes);
                    return "已保存到「下载」文件夹：" + file.Name;
                }
                file = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(file, bytes);
                try
                {
                    string failure = await link.SendFileAsync(file, "弹幕舱日志 " + AppVersionInfo.DisplayVersion, "log");
                    return failure ?? "日志已发送到" + RelayLink.RelayDeviceWord + "「" + RelayLink.PairedRelayName + "」，在 DanmuDeck Relay 的「日志」里查看和分享。";
                }
                finally { try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch (Exception) { } }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return "日志导出失败（" + ex.HResult.ToString("X8") + "），请重试。";
            }
            finally { _logExportBusy = false; }
        }

        private byte[] BuildLogBundle()
        {
            string folder = ApplicationData.Current.LocalFolder.Path;
            using (var memory = new MemoryStream())
            {
                using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
                {
                    var info = zip.CreateEntry("device-info.txt");
                    using (var writer = new StreamWriter(info.Open(), new UTF8Encoding(false))) writer.Write(DeviceSummary());
                    foreach (var path in Directory.EnumerateFiles(folder, "*.log")
                        .Concat(new[] { "startup-status.txt", "startup-error.txt" }.Select(file => Path.Combine(folder, file)).Where(File.Exists)).OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
                    {
                        try
                        {
                            // The writer may append meanwhile: copy what is there now.
                            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var target = zip.CreateEntry(Path.GetFileName(path), CompressionLevel.Optimal).Open())
                                source.CopyTo(target);
                        }
                        catch (Exception) { }
                    }
                }
                return memory.ToArray();
            }
        }

        private string DeviceSummary()
        {
            var text = new StringBuilder();
            text.AppendLine("app=" + AppVersionInfo.ApplicationLabel);
            text.AppendLine("package=" + AppVersionInfo.PackageVersion + " test=" + AppVersionInfo.IsTestBuild);
            try
            {
                var version = AnalyticsInfo.VersionInfo;
                ulong v = ulong.Parse(version.DeviceFamilyVersion, CultureInfo.InvariantCulture);
                text.AppendLine("device=" + version.DeviceFamily + " os=" + (v >> 48) + "." + ((v >> 32) & 0xFFFF) + "." + ((v >> 16) & 0xFFFF) + "." + (v & 0xFFFF));
            }
            catch (Exception) { }
            text.AppendLine("exported=" + DateTimeOffset.Now.ToString("u", CultureInfo.InvariantCulture));
            text.AppendLine("userLogging=" + DiagnosticsSettings.UserLogging + " theme=" + AppTheme.Choice + " dim=" + AppTheme.DimLevel + " accent=" + AppTheme.Accent);
            text.AppendLine("decoder=" + PlaybackPreferences.VideoDecoder + " defaultAudio=" + PlaybackPreferences.DefaultAudio
                + " networkAcceleration=" + NetworkAccelerationSettings.Enabled + " hdmiFollowSystem=" + HdmiOutputSettings.FollowSystem);
            return text.ToString();
        }
    }
}
