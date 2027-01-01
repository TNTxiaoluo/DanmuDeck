using System;
using System.Numerics;

namespace BiliXbox.Models
{
    // Geometry of a picture turned clockwise in quarter turns and fitted into
    // the player without cropping (letterbox bars stay).
    internal static class VideoRotation
    {
        internal const int Count = 4;
        internal static readonly string[] Labels = { "正常", "90°", "180°", "270°" };

        internal static int Normalize(int turns) => ((turns % Count) + Count) % Count;
        internal static bool SwapsSides(int turns) => (Normalize(turns) & 1) == 1;
        internal static double DisplayAspect(double aspect, int turns) => SwapsSides(turns) ? 1 / aspect : aspect;

        internal static void Fit(double width, double height, double aspect, int turns,
            out double left, out double top, out double pictureWidth, out double pictureHeight)
        {
            double shown = DisplayAspect(aspect, turns);
            pictureWidth = Math.Min(width, height * shown);
            pictureHeight = pictureWidth / shown;
            left = (width - pictureWidth) / 2;
            top = (height - pictureHeight) / 2;
        }

        // Maps the upright frame (0..1 on both axes) onto the rotated picture.
        internal static Matrix3x2 FrameToPicture(int turns, double left, double top, double width, double height)
        {
            float l = (float)left, t = (float)top, w = (float)width, h = (float)height;
            switch (Normalize(turns))
            {
                case 1: return new Matrix3x2(0, h, -w, 0, l + w, t);
                case 2: return new Matrix3x2(-w, 0, 0, -h, l + w, t + h);
                case 3: return new Matrix3x2(0, -h, w, 0, l, t + h);
                default: return new Matrix3x2(w, 0, 0, h, l, t);
            }
        }
    }
}