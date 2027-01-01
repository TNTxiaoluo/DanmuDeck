using System;
using System.Numerics;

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

            // 16:9 and 9:16 pictures on a 16:9 player.
            CheckFit(16d / 9, 0, 0, 0, 1920, 1080);
            CheckFit(16d / 9, 2, 0, 0, 1920, 1080);
            CheckFit(16d / 9, 1, 656.25, 0, 607.5, 1080);
            CheckFit(16d / 9, 3, 656.25, 0, 607.5, 1080);
            CheckFit(9d / 16, 1, 0, 0, 1920, 1080);

            // Where the frame's own top-left and top-right corners end up.
            CheckCorners(0, 10, 20, 110, 20);
            CheckCorners(1, 110, 20, 110, 70);
            CheckCorners(2, 110, 70, 10, 70);
            CheckCorners(3, 10, 70, 10, 20);

            // A padded decoder surface, cropped and scaled as the player view
            // does, must fill exactly the picture rectangle in every direction.
            const double sx = 1, sy = 1792d / 1728;
            for (int turns = 0; turns < 4; ++turns)
            {
                double left, top, width, height;
                VideoRotation.Fit(1920, 1080, 3840d / 1728, turns, out left, out top, out width, out height);
                var picture = VideoRotation.FrameToPicture(turns, left, top, width, height);
                var origin = Vector2.Transform(Vector2.Zero, picture);
                var edge = Vector2.Transform(new Vector2((float)(1 / sx), (float)(1 / sy)), picture);
                bool swapped = VideoRotation.SwapsSides(turns);
                var scaled = new Vector2(origin.X + (edge.X - origin.X) * (float)(swapped ? sy : sx),
                    origin.Y + (edge.Y - origin.Y) * (float)(swapped ? sx : sy));
                Check(Near(Math.Min(origin.X, scaled.X), left) && Near(Math.Max(origin.X, scaled.X), left + width)
                    && Near(Math.Min(origin.Y, scaled.Y), top) && Near(Math.Max(origin.Y, scaled.Y), top + height),
                    "padding removed at " + 90 * turns + " degrees");
            }
            return "PASS: " + _checks + " video rotation geometry checks (offline).";
        }

        private static void CheckFit(double aspect, int turns, double left, double top, double width, double height)
        {
            double l, t, w, h;
            VideoRotation.Fit(1920, 1080, aspect, turns, out l, out t, out w, out h);
            Check(Near(l, left) && Near(t, top) && Near(w, width) && Near(h, height), "fit aspect=" + aspect + " turns=" + turns);
        }

        private static void CheckCorners(int turns, double x0, double y0, double x1, double y1)
        {
            var map = VideoRotation.FrameToPicture(turns, 10, 20, 100, 50);
            var first = Vector2.Transform(Vector2.Zero, map);
            var second = Vector2.Transform(Vector2.UnitX, map);
            Check(Near(first.X, x0) && Near(first.Y, y0) && Near(second.X, x1) && Near(second.Y, y1), "corners turns=" + turns);
        }

        private static bool Near(double a, double b) => Math.Abs(a - b) < 0.01;

        private static void Check(bool value, string message)
        {
            if (!value) throw new Exception(message);
            ++_checks;
        }
    }
}
