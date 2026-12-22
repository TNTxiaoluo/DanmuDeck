using System;
using System.Collections.Generic;

namespace BiliXbox.Services
{
    // Dolby Vision Profile 8.x keeps a standard hvc1/hev1 sample entry and adds
    // a dvcC/dvvC/dvwC configuration box. Xbox's MP4 source fails such a track
    // (DecodingError 0xC00D36B4), but its base layer is ordinary HEVC Main10
    // (HDR10 for 8.1, HLG for 8.4) and the RPU NAL units are ignored by a
    // plain HEVC decoder. Renaming the configuration box to "free" (same size,
    // no offsets change) presents the base layer only.
    internal static class DolbyVisionBaseLayer
    {
        private static readonly string[] ConfigTypes = { "dvcC", "dvvC", "dvwC" };

        // Absolute offsets of the four type bytes of each Dolby Vision
        // configuration box inside the moov box of an initialization segment.
        internal static IReadOnlyList<long> FindConfigBoxTypes(byte[] data)
        {
            var result = new List<long>();
            if (data == null) return result;
            long moovStart = -1, moovEnd = -1;
            long at = 0;
            while (at + 8 <= data.Length)
            {
                long size = ReadUInt32(data, at);
                string type = FourCc(data, at + 4);
                if (size == 1 && at + 16 <= data.Length) size = (long)ReadUInt64(data, at + 8);
                if (size < 8) break;
                if (type == "moov") { moovStart = at + 8; moovEnd = Math.Min(data.Length, at + size); break; }
                at += size;
            }
            if (moovStart < 0) return result;
            for (long i = moovStart + 4; i + 4 <= moovEnd; ++i)
            {
                string type = FourCc(data, i);
                if (Array.IndexOf(ConfigTypes, type) < 0) continue;
                long size = ReadUInt32(data, i - 4);
                // A real configuration box is 24 bytes or slightly more and
                // must fit inside moov.
                if (size >= 24 && size <= 64 && i - 4 + size <= moovEnd) result.Add(i);
            }
            return result;
        }

        internal static readonly byte[] FreeType = { (byte)'f', (byte)'r', (byte)'e', (byte)'e' };
        internal static readonly byte[] Dvh1Type = { (byte)'d', (byte)'v', (byte)'h', (byte)'1' };
        internal static readonly byte[] DvheType = { (byte)'d', (byte)'v', (byte)'h', (byte)'e' };
        internal static readonly byte[] DvcCType = { (byte)'d', (byte)'v', (byte)'c', (byte)'C' };

        // Experimental Profile 8.1 Dolby Vision output: the absolute offset of
        // the type bytes of the HEVC sample entry (hvc1 / hev1) that carries an
        // hvcC box, inside moov; -1 when there is not exactly one.
        internal static long FindHevcSampleEntryType(byte[] data)
        {
            if (data == null) return -1;
            long moovStart = -1, moovEnd = -1, at = 0;
            while (at + 8 <= data.Length)
            {
                long size = ReadUInt32(data, at);
                string type = FourCc(data, at + 4);
                if (size == 1 && at + 16 <= data.Length) size = (long)ReadUInt64(data, at + 8);
                if (size < 8) break;
                if (type == "moov") { moovStart = at + 8; moovEnd = Math.Min(data.Length, at + size); break; }
                at += size;
            }
            if (moovStart < 0) return -1;
            long found = -1;
            for (long i = moovStart + 4; i + 4 <= moovEnd; ++i)
            {
                string type = FourCc(data, i);
                if (type != "hvc1" && type != "hev1") continue;
                long size = ReadUInt32(data, i - 4);
                // A visual sample entry is 86 bytes plus its child boxes.
                if (size < 86 || i - 4 + size > moovEnd) continue;
                bool hasHvcC = false;
                for (long j = i + 4; j + 4 <= i - 4 + size; ++j) if (FourCc(data, j) == "hvcC") { hasHvcC = true; break; }
                if (!hasHvcC) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        // Counts pictures and Dolby Vision RPUs (NAL type 62) in the leading
        // fragments of a single-track HEVC file with 4-byte NAL lengths.
        internal static void CountRpus(byte[] data, out int pictures, out int rpus)
        {
            pictures = rpus = 0;
            long at = 0;
            while (data != null && at + 8 <= data.Length)
            {
                long size = ReadUInt32(data, at), header = 8;
                string type = FourCc(data, at + 4);
                if (size == 1 && at + 16 <= data.Length) { size = (long)ReadUInt64(data, at + 8); header = 16; }
                if (size < header) return;
                if (type == "mdat")
                {
                    long nal = at + header, end = Math.Min(data.Length, at + size);
                    while (nal + 7 <= end)
                    {
                        long length = ReadUInt32(data, nal);
                        if (length < 3 || nal + 4 + length > at + size) return;
                        int nalType = data[nal + 4] >> 1 & 0x3F;
                        if (nalType == 62) ++rpus;
                        // First slice segment of a coded picture.
                        else if (nalType < 32 && (data[nal + 6] & 0x80) != 0) ++pictures;
                        nal += 4 + length;
                    }
                }
                at += size;
            }
        }

        private static uint ReadUInt32(byte[] data, long at)
            => (uint)(data[at] << 24 | data[at + 1] << 16 | data[at + 2] << 8 | data[at + 3]);
        private static ulong ReadUInt64(byte[] data, long at) => (ulong)ReadUInt32(data, at) << 32 | ReadUInt32(data, at + 4);
        private static string FourCc(byte[] data, long at)
            => new string(new[] { (char)data[at], (char)data[at + 1], (char)data[at + 2], (char)data[at + 3] });
    }
}
