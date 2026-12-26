using System;
using Windows.Storage;

namespace BiliXbox.Services
{
    internal enum ScreenSaverStyle { Covers = 0, Clock = 1 }

    // 设置 > 屏保.
    internal static class ScreenSaverSettings
    {
        private const string DelayKey = "screenSaverMinutes", StyleKey = "screenSaverStyle";
        // 0 = off.
        public static readonly int[] Delays = { 0, 2, 5, 10, 15 };
        private const int DefaultDelay = 5;

        public static int DelayMinutes
        {
            get
            {
                object saved;
                return ApplicationData.Current.LocalSettings.Values.TryGetValue(DelayKey, out saved) && saved is int value
                    && Array.IndexOf(Delays, value) >= 0 ? value : DefaultDelay;
            }
            set => ApplicationData.Current.LocalSettings.Values[DelayKey] = value;
        }

        public static ScreenSaverStyle Style
        {
            get
            {
                object saved;
                return ApplicationData.Current.LocalSettings.Values.TryGetValue(StyleKey, out saved) && saved is int value
                    && value == (int)ScreenSaverStyle.Clock ? ScreenSaverStyle.Clock : ScreenSaverStyle.Covers;
            }
            set => ApplicationData.Current.LocalSettings.Values[StyleKey] = (int)value;
        }

        public static int NextDelay(int current) => Delays[(Array.IndexOf(Delays, current) + 1) % Delays.Length];
        public static string DelayLabel(int minutes) => minutes <= 0 ? "已关闭" : "闲置 " + minutes + " 分钟后启动";
        public static string StyleLabel(ScreenSaverStyle style) => style == ScreenSaverStyle.Clock ? "仅时钟" : "时钟与视频封面";
    }
}
