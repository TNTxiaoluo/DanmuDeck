using System;
using System.Globalization;

namespace BiliXbox.Models
{
    // 定时关闭: one countdown for the whole app, never saved between launches.
    internal sealed class SleepTimerState
    {
        internal const int MinimumMinutes = 1, MaximumMinutes = 23 * 60 + 59;
        internal static readonly int[] PresetMinutes = { 15, 30, 60 };

        private TimeSpan? _deadline;

        internal bool Active => _deadline.HasValue;
        // The chosen row entry: 0 off, 1..3 the presets, 4 custom.
        internal int Choice { get; private set; }

        internal static int ClampMinutes(int minutes) => Math.Max(MinimumMinutes, Math.Min(MaximumMinutes, minutes));

        internal void Start(TimeSpan now, int minutes, int choice)
        {
            _deadline = now + TimeSpan.FromMinutes(ClampMinutes(minutes));
            Choice = choice;
        }

        internal void Stop() { _deadline = null; Choice = 0; }

        internal TimeSpan Remaining(TimeSpan now) => _deadline.HasValue && _deadline.Value > now ? _deadline.Value - now : TimeSpan.Zero;

        // True exactly once, when the countdown has run out.
        internal bool TakeExpired(TimeSpan now)
        {
            if (!_deadline.HasValue || now < _deadline.Value) return false;
            Stop();
            return true;
        }

        internal static string Format(TimeSpan time)
        {
            long seconds = (long)Math.Ceiling(Math.Max(0, time.TotalSeconds));
            string tail = (seconds / 60 % 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
            return seconds >= 3600 ? (seconds / 3600).ToString(CultureInfo.InvariantCulture) + ":" + tail : tail;
        }
    }
}
