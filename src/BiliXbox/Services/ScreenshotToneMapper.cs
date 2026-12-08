using System;

namespace BiliXbox.Services
{
    internal enum ScreenshotTransfer { Sdr, Pq, Hlg }

    // The single-frame decoder returns 8-bit BGRA that still carries the HDR
    // signal (PQ or HLG code values, BT.2020 primaries). Shown as-is it looks
    // grey and flat, so it is converted to an SDR BT.709 picture: linear light,
    // BT.2020 -> BT.709, a luminance-preserving rolloff with 203-nit reference
    // white, then sRGB encoding.
    internal static class ScreenshotToneMapper
    {
        private const double ReferenceWhite = 203.0;
        private const double PeakNits = 1000.0;

        internal static void Apply(byte[] bgra, ScreenshotTransfer transfer)
        {
            if (transfer == ScreenshotTransfer.Sdr || bgra == null) return;
            var linear = new float[256];
            for (int code = 0; code < 256; ++code)
                linear[code] = (float)((transfer == ScreenshotTransfer.Pq ? PqToNits(code / 255.0) : HlgToNits(code / 255.0)) / ReferenceWhite);
            var encode = new byte[4096];
            for (int index = 0; index < encode.Length; ++index)
                encode[index] = (byte)Math.Round(255 * SrgbEncode(index / (double)(encode.Length - 1)));
            float peak = (float)(PeakNits / ReferenceWhite), peakSquared = peak * peak;

            for (int offset = 0; offset + 3 < bgra.Length; offset += 4)
            {
                float b = linear[bgra[offset]], g = linear[bgra[offset + 1]], r = linear[bgra[offset + 2]];
                // BT.2020 -> BT.709 (linear light).
                float r7 = 1.6605f * r - 0.5876f * g - 0.0728f * b;
                float g7 = -0.1246f * r + 1.1329f * g - 0.0083f * b;
                float b7 = -0.0182f * r - 0.1006f * g + 1.1187f * b;
                if (r7 < 0) r7 = 0; if (g7 < 0) g7 = 0; if (b7 < 0) b7 = 0;
                float luma = 0.2126f * r7 + 0.7152f * g7 + 0.0722f * b7;
                if (luma > 0)
                {
                    // Extended Reinhard on luminance: the peak maps to white.
                    float mapped = luma * (1 + luma / peakSquared) / (1 + luma);
                    float scale = mapped / luma;
                    r7 *= scale; g7 *= scale; b7 *= scale;
                }
                bgra[offset] = Encode(encode, b7);
                bgra[offset + 1] = Encode(encode, g7);
                bgra[offset + 2] = Encode(encode, r7);
            }
        }

        private static byte Encode(byte[] table, float value)
        {
            if (!(value > 0)) return table[0];
            if (value >= 1) return table[table.Length - 1];
            return table[(int)(value * (table.Length - 1) + 0.5f)];
        }

        private static double PqToNits(double value)
        {
            const double m1 = 2610.0 / 16384, m2 = 2523.0 / 4096 * 128, c1 = 3424.0 / 4096, c2 = 2413.0 / 4096 * 32, c3 = 2392.0 / 4096 * 32;
            double p = Math.Pow(Math.Max(value, 0), 1 / m2);
            return 10000 * Math.Pow(Math.Max(p - c1, 0) / (c2 - c3 * p), 1 / m1);
        }

        // HLG inverse OETF, then a simplified 1000-nit display OOTF (gamma 1.2).
        private static double HlgToNits(double value)
        {
            const double a = 0.17883277, b = 0.28466892, c = 0.55991073;
            double scene = value <= 0.5 ? value * value / 3 : (Math.Exp((value - c) / a) + b) / 12;
            return PeakNits * Math.Pow(scene, 1.2);
        }

        private static double SrgbEncode(double value)
            => value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
    }
}
