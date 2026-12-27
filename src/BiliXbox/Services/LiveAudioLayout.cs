namespace BiliXbox.Services
{
    using System;

    // Reads the AAC channel count from a live fMP4 initialization segment, so
    // only rooms the system AAC decoder cannot handle (more than 6 channels)
    // leave the native adaptive pipeline.
    internal static class LiveAudioLayout
    {
        internal const int SystemAacChannelLimit = 6;
        private const int AudioSampleEntryFixedBytes = 28;

        // 0 = unknown (no AAC track, or the segment does not parse).
        internal static int ReadAacChannels(byte[] init)
        {
            if (init == null || init.Length < 16) return 0;
            try { return Find(init, 0, init.Length, 0); }
            catch (Exception) { return 0; }
        }

        private static int Find(byte[] data, int start, int end, int depth)
        {
            if (depth > 8) return 0;
            int offset = start;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = LiveFmp4InitPatcher.ReadBoxHeader(data, offset, end, out size, out header);
                int body = offset + header, bodyEnd = offset + size, found = 0;
                if (type == "moov" || type == "trak" || type == "mdia" || type == "minf" || type == "stbl")
                    found = Find(data, body, bodyEnd, depth + 1);
                else if (type == "stsd" && body + 8 <= bodyEnd)
                    found = Find(data, body + 8, bodyEnd, depth + 1);
                else if (type == "mp4a" && body + AudioSampleEntryFixedBytes <= bodyEnd)
                {
                    // The entry's own channel count is often a fixed 2; the
                    // decoder configuration in esds is authoritative.
                    int declared = data[body + 16] << 8 | data[body + 17];
                    int configured = Find(data, body + AudioSampleEntryFixedBytes, bodyEnd, depth + 1);
                    found = configured > 0 ? configured : declared;
                }
                else if (type == "esds" && body + 4 <= bodyEnd)
                    found = ReadEsds(data, body + 4, bodyEnd);
                if (found > 0) return found;
                offset += size;
            }
            return 0;
        }

        private static int ReadEsds(byte[] data, int offset, int end)
        {
            int length;
            if (!Descriptor(data, ref offset, end, 3, out length) || offset + 3 > end) return 0;
            int flags = data[offset + 2];
            offset += 3;
            if ((flags & 0x80) != 0) offset += 2;
            if ((flags & 0x40) != 0) { if (offset >= end) return 0; offset += 1 + data[offset]; }
            if ((flags & 0x20) != 0) offset += 2;
            if (!Descriptor(data, ref offset, end, 4, out length)) return 0;
            offset += 13;
            if (!Descriptor(data, ref offset, end, 5, out length) || length < 2 || offset + length > end) return 0;
            return ConfiguredChannels(data, offset, length);
        }

        private static bool Descriptor(byte[] data, ref int offset, int end, int tag, out int length)
        {
            length = 0;
            if (offset >= end || data[offset] != tag) return false;
            ++offset;
            for (int index = 0; index < 4; ++index)
            {
                if (offset >= end) return false;
                int value = data[offset++];
                length = length << 7 | (value & 0x7F);
                if ((value & 0x80) == 0) return true;
            }
            return false;
        }

        private static int ConfiguredChannels(byte[] data, int offset, int length)
        {
            int bit = 0;
            int objectType = Bits(data, offset, length, ref bit, 5);
            if (objectType == 31) Bits(data, offset, length, ref bit, 6);
            if (Bits(data, offset, length, ref bit, 4) == 15) Bits(data, offset, length, ref bit, 24);
            switch (Bits(data, offset, length, ref bit, 4))
            {
                case 1: return 1;
                case 2: return 2;
                case 3: return 3;
                case 4: return 4;
                case 5: return 5;
                case 6: return 6;
                case 7: case 12: case 14: return 8;
                case 11: return 7;
                case 13: return 24;
                default: return 0; // 0 = layout described in the stream itself.
            }
        }

        private static int Bits(byte[] data, int offset, int length, ref int bit, int count)
        {
            int value = 0;
            for (int index = 0; index < count; ++index, ++bit)
            {
                if (bit >> 3 >= length) throw new FormatException("short audio configuration");
                value = value << 1 | (data[offset + (bit >> 3)] >> (7 - (bit & 7)) & 1);
            }
            return value;
        }
    }
}
