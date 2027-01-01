using System;
using System.Numerics;

namespace BiliXbox.Models
{
    // 适应 letterboxes, 拉伸 ignores the aspect ratio, 填充 crops; 16:9 and 4:3
    // force the shape of the picture as it is seen on screen.
    internal enum VideoAspectMode { Fit, Stretch, Fill, Wide, Classic }

    // Geometry of a picture mirrored left to right, then turned clockwise in
    // quarter turns and laid out in the player area.
    internal static class VideoRotation
    {
        internal const int Count = 4;
        internal static readonly string[] Labels = { "正常", "90°", "180°", "270°" };
        internal static readonly string[] AspectLabels = { "适应", "拉伸", "填充", "16:9", "4:3" };

        internal static int Normalize(int turns) => ((turns % Count) + Count) % Count;
        internal static bool SwapsSides(int turns) => (Normalize(turns) & 1) == 1;
        internal static double DisplayAspect(double aspect, int turns) => SwapsSides(turns) ? 1 / aspect : aspect;
        internal static bool ForcesRatio(VideoAspectMode mode) => mode == VideoAspectMode.Wide || mode == VideoAspectMode.Classic;

        internal static void Layout(double width, double height, double aspect, int turns, VideoAspectMode mode,
            out double left, out double top, out double pictureWidth, out double pictureHeight)
        {
            if (mode == VideoAspectMode.Stretch) { pictureWidth = width; pictureHeight = height; }
            else
            {
                double shown = mode == VideoAspectMode.Wide ? 16d / 9 : mode == VideoAspectMode.Classic ? 4d / 3 : DisplayAspect(aspect, turns);
                pictureWidth = mode == VideoAspectMode.Fill ? Math.Max(width, height * shown) : Math.Min(width, height * shown);
                pictureHeight = pictureWidth / shown;
            }
            left = (width - pictureWidth) / 2;
            top = (height - pictureHeight) / 2;
        }

        // Maps the upright frame (0..1 on both axes) onto the picture.
        internal static Matrix3x2 FrameToPicture(int turns, bool mirrored, double left, double top, double width, double height)
        {
            float l = (float)left, t = (float)top, w = (float)width, h = (float)height;
            Matrix3x2 map;
            switch (Normalize(turns))
            {
                case 1: map = new Matrix3x2(0, h, -w, 0, l + w, t); break;
                case 2: map = new Matrix3x2(-w, 0, 0, -h, l + w, t + h); break;
                case 3: map = new Matrix3x2(0, -h, w, 0, l, t + h); break;
                default: map = new Matrix3x2(w, 0, 0, h, l, t); break;
            }
            return mirrored ? new Matrix3x2(-1, 0, 0, 1, 1, 0) * map : map;
        }
    }
}
