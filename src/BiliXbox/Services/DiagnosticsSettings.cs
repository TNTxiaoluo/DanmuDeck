using Windows.Storage;

namespace BiliXbox.Services
{
    // Store builds write no diagnostics unless the user turns logging on in
    // 设置 > 诊断日志 (test builds always log). The log holds only playback
    // metadata (see PlaybackDiagnosticsLog), never URLs, cookies or account IDs.
    internal static class DiagnosticsSettings
    {
        private const string Key = "userDiagnosticsLog";

        public static bool UserLogging
        {
            get
            {
                object saved;
                return ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out saved) && saved is bool value && value;
            }
            set
            {
                ApplicationData.Current.LocalSettings.Values[Key] = value;
                PlaybackDiagnosticsLog.Enabled = AppVersionInfo.IsTestBuild || value;
            }
        }
    }
}
