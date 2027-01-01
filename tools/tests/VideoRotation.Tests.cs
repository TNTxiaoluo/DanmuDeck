using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.UI.Xaml.Controls;
using BiliXbox.Controls;

namespace Windows.UI.Xaml.Controls
{
    public class Control { }
    public sealed class Button : Control { }
    public sealed class TextBlock { }
}

namespace BiliXbox.Controls
{
    internal enum PlayerDirection { Left, Right, Up, Down }
}

namespace BiliXbox.VideoRotationTests
{
    using BiliXbox.Models;

    public static class Tests
    {
        private static int _checks;

        public static string Run()
        {
            _checks = 0;
            Check(VideoRotation.Count == 4 && VideoRotation.Labels.Length == 4 && VideoRotation.Labels[0] == "正常", "four choices, upright first");
            Check(VideoRotation.Normalize(5) == 1 && VideoRotation.Normalize(-1) == 3, "quarter turns wrap");
            Check(string.Join(" ", VideoRotation.AspectLabels) == "适应 拉伸 填充 16:9 4:3" && VideoAspectMode.Fit == 0
                && (int)VideoAspectMode.Classic == 4, "aspect choices match their labels, 适应 first");

            // 适应: 16:9 and 9:16 pictures on a 16:9 player.
            CheckLayout(16d / 9, 0, VideoAspectMode.Fit, 0, 0, 1920, 1080);
            CheckLayout(16d / 9, 2, VideoAspectMode.Fit, 0, 0, 1920, 1080);
            CheckLayout(16d / 9, 1, VideoAspectMode.Fit, 656.25, 0, 607.5, 1080);
            CheckLayout(16d / 9, 3, VideoAspectMode.Fit, 656.25, 0, 607.5, 1080);
            CheckLayout(9d / 16, 1, VideoAspectMode.Fit, 0, 0, 1920, 1080);
            // The other choices; a forced ratio is the shape seen on screen.
            for (int turns = 0; turns < 4; ++turns)
            {
                CheckLayout(2.4, turns, VideoAspectMode.Stretch, 0, 0, 1920, 1080);
                CheckLayout(2.4, turns, VideoAspectMode.Wide, 0, 0, 1920, 1080);
                CheckLayout(2.4, turns, VideoAspectMode.Classic, 240, 0, 1440, 1080);
            }
            CheckLayout(4d / 3, 0, VideoAspectMode.Fill, 0, -180, 1920, 1440);
            CheckLayout(8d / 3, 0, VideoAspectMode.Fill, -480, 0, 2880, 1080);
            CheckLayout(16d / 9, 1, VideoAspectMode.Fill, 0, -1166.667, 1920, 3413.333);

            // Where the frame's own top-left and top-right corners end up.
            CheckCorners(0, false, 10, 20, 110, 20);
            CheckCorners(1, false, 110, 20, 110, 70);
            CheckCorners(2, false, 110, 70, 10, 70);
            CheckCorners(3, false, 10, 70, 10, 20);
            CheckCorners(0, true, 110, 20, 10, 20);
            CheckCorners(1, true, 110, 70, 110, 20);
            CheckCorners(2, true, 10, 70, 110, 70);
            CheckCorners(3, true, 10, 20, 10, 70);

            // The turned view: an unturned layout in an area with swapped sides,
            // turned about its centre, lands where Layout puts the picture.
            foreach (VideoAspectMode mode in new[] { VideoAspectMode.Fit, VideoAspectMode.Stretch, VideoAspectMode.Fill })
                foreach (double aspect in new[] { 16d / 9, 9d / 16, 2.4, 1 })
                {
                    double l, t, w, h, left, top, width, height;
                    VideoRotation.Layout(1080, 1920, aspect, 0, mode, out l, out t, out w, out h);
                    VideoRotation.Layout(1920, 1080, aspect, 1, mode, out left, out top, out width, out height);
                    Check(Near(w, height) && Near(h, width) && Near(960 - h / 2, left) && Near(540 - w / 2, top), "turned view mode=" + mode + " aspect=" + aspect);
                }            CheckRow();
            CheckSleepTimer();
            return "PASS: " + _checks + " video picture, option row and sleep timer checks (offline).";
        }

        private static void CheckLayout(double aspect, int turns, VideoAspectMode mode, double left, double top, double width, double height)
        {
            double l, t, w, h;
            VideoRotation.Layout(1920, 1080, aspect, turns, mode, out l, out t, out w, out h);
            Check(Near(l, left) && Near(t, top) && Near(w, width) && Near(h, height), "layout aspect=" + aspect + " turns=" + turns + " mode=" + mode);
        }

        private static void CheckCorners(int turns, bool mirrored, double x0, double y0, double x1, double y1)
        {
            var map = VideoRotation.FrameToPicture(turns, mirrored, 10, 20, 100, 50);
            var first = Vector2.Transform(Vector2.Zero, map);
            var second = Vector2.Transform(Vector2.UnitX, map);
            Check(Near(first.X, x0) && Near(first.Y, y0) && Near(second.X, x1) && Near(second.Y, y1), "corners turns=" + turns + " mirrored=" + mirrored);
        }

        private static void CheckRow()
        {
            var row = new OptionRow { Title = new TextBlock() };
            for (int i = 0; i < 4; ++i) row.Buttons.Add(new Button());
            var all = row.Buttons;
            var other = new Button();
            Check(row.Move(all[0], PlayerDirection.Right) == all[1], "right moves one choice");
            Check(row.Move(all[3], PlayerDirection.Right) == all[3] && row.Move(all[0], PlayerDirection.Left) == all[0], "the row ends stop");
            Check(row.Move(all[1], PlayerDirection.Down) == null && row.Move(other, PlayerDirection.Right) == null && row.Move(null, PlayerDirection.Right) == null,
                "vertical moves and other options keep the list navigation");
            row.Selected = 2;
            Check(all.FindAll(item => row.IsStop(item, other)).Count == 1 && row.IsStop(all[2], other), "the list enters the row at the selected choice");
            Check(all.FindAll(item => row.IsStop(item, all[1])).Count == 1 && row.IsStop(all[1], all[1]), "leaving the row counts it as one stop");
        }

        private static void CheckSleepTimer()
        {
            var timer = new SleepTimerState();
            Check(!timer.Active && timer.Choice == 0 && !timer.TakeExpired(TimeSpan.FromDays(1)), "off by default");
            Check(string.Join(" ", SleepTimerState.PresetMinutes) == "15 30 60", "presets");
            timer.Start(TimeSpan.FromMinutes(5), 15, 1);
            Check(timer.Active && timer.Choice == 1 && timer.Remaining(TimeSpan.FromMinutes(6)) == TimeSpan.FromMinutes(14), "counts down from the start");
            Check(!timer.TakeExpired(TimeSpan.FromMinutes(20) - TimeSpan.FromMilliseconds(1)) && timer.Active, "not early");
            Check(timer.TakeExpired(TimeSpan.FromMinutes(20)) && !timer.Active && timer.Choice == 0, "expires and turns off");
            Check(!timer.TakeExpired(TimeSpan.FromMinutes(21)), "expires once");
            timer.Start(TimeSpan.Zero, 30, 2);
            timer.Start(TimeSpan.FromMinutes(10), 60, 3);
            Check(!timer.TakeExpired(TimeSpan.FromMinutes(30)) && timer.TakeExpired(TimeSpan.FromMinutes(70)), "a new choice restarts the countdown");
            timer.Start(TimeSpan.Zero, 15, 1);
            timer.Stop();
            Check(!timer.TakeExpired(TimeSpan.FromHours(1)) && timer.Remaining(TimeSpan.Zero) == TimeSpan.Zero, "cancelled");
            Check(SleepTimerState.ClampMinutes(-5) == 1 && SleepTimerState.ClampMinutes(5000) == 1439, "custom range");
            Check(SleepTimerState.Format(TimeSpan.FromMinutes(15)) == "15:00" && SleepTimerState.Format(TimeSpan.FromMinutes(90)) == "1:30:00"
                && SleepTimerState.Format(TimeSpan.FromSeconds(0.2)) == "00:01" && SleepTimerState.Format(TimeSpan.FromSeconds(-1)) == "00:00", "time text");
        }

        private static bool Near(double a, double b) => Math.Abs(a - b) < 0.01;

        private static void Check(bool value, string message)
        {
            if (!value) throw new Exception(message);
            ++_checks;
        }
    }
}
