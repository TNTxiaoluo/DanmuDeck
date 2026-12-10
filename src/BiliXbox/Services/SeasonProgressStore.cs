using System;
using System.Globalization;
using Windows.Storage;

namespace BiliXbox.Services
{
    // Last episode watched per bangumi / film season on this console, used
    // when the account's own progress is unavailable (signed out, or the
    // season reply has no user_status).
    internal static class SeasonProgressStore
    {
        private const string ContainerName = "seasonProgress";

        private static ApplicationDataContainer Container()
            => ApplicationData.Current.LocalSettings.CreateContainer(ContainerName, ApplicationDataCreateDisposition.Always);

        public static void Record(long seasonId, long episodeId, double seconds)
        {
            if (seasonId <= 0 || episodeId <= 0) return;
            try
            {
                Container().Values[seasonId.ToString(CultureInfo.InvariantCulture)] = episodeId.ToString(CultureInfo.InvariantCulture)
                    + "|" + Math.Max(0, Math.Floor(seconds)).ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception) { /* Settings storage is best effort. */ }
        }

        public static bool TryGet(long seasonId, out long episodeId, out double seconds)
        {
            episodeId = 0; seconds = 0;
            try
            {
                var text = Container().Values[seasonId.ToString(CultureInfo.InvariantCulture)] as string;
                var parts = text?.Split('|');
                if (parts == null || parts.Length != 2) return false;
                return long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out episodeId) && episodeId > 0
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
            }
            catch (Exception) { return false; }
        }
    }
}
