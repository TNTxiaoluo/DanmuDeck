namespace BiliXbox.Services
{
    using System;
    using System.Collections.Generic;

    /*
    Bilibili's HDR10 live variant is HEVC Main10 BT.2020 PQ with
    video_full_range_flag = 1 in the SPS. Windows has no full-range PQ
    colour space for the HDR output path (the DXGI G2084 spaces are studio
    range only), so on Xbox the native pipeline rejects the media type with
    MF_E_INVALIDMEDIATYPE. This rewriter clears that flag in the hvcC SPS
    (re-escaping the NAL) and adds a matching limited-range colr nclx box;
    the sample data itself is left untouched. Only HEVC initialization
    segments are modified, and any structural surprise returns the
    original segment so a stream is never broken by the patch.
    */
    internal static class LiveFmp4InitPatcher
    {
        private const int VisualSampleEntryFixedBytes = 78;

        private sealed class PatchState
        {
            internal bool Patched, SpsSeen, LimitedSps, ColrPresent, ColrAdded;
            internal int SpsBefore, SpsAfter;
        }

        internal static byte[] Patch(byte[] init, out string note)
        {
            note = "";
            if (init == null || init.Length < 16) return init;
            try
            {
                var state = new PatchState();
                byte[] result = PatchCore(init, state);
                if (!state.Patched)
                {
                    note = state.SpsSeen ? (state.LimitedSps ? "range=limited" : "range=unparsed")
                        : (state.ColrPresent ? "range=container-only" : "range=unknown");
                    return init;
                }
                string detail = "range=full->limited sps=" + state.SpsBefore + "->" + state.SpsAfter
                    + (state.ColrAdded ? " colr=added" : "") + " bytes=" + init.Length + "->" + result.Length;
                note = detail;
                return result;
            }
            catch (Exception)
            {
                note = "init-patch-skipped";
                return init;
            }
        }

        // Reads the first HEVC SPS video_full_range_flag without modifying
        // the segment: 1 = full, 0 = limited (or no VUI), -1 = not found.
        internal static int InspectFullRange(byte[] init)
        {
            if (init == null || init.Length < 16) return -1;
            try { return InspectCore(init, 0, init.Length, 0); }
            catch (Exception) { return -1; }
        }

        private static int InspectCore(byte[] data, int start, int end, int depth)
        {
            if (depth > 8) return -1;
            int offset = start;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = ReadBoxHeader(data, offset, end, out size, out header);
                if (type == "hvcC") return InspectHvcc(data, offset + header, offset + size);
                int body = offset + header, bodyEnd = offset + size;
                int next = -1;
                if (type == "moov" || type == "trak" || type == "mdia" || type == "minf" || type == "stbl")
                    next = InspectCore(data, body, bodyEnd, depth + 1);
                else if (type == "hvc1" || type == "hev1")
                {
                    if (body + VisualSampleEntryFixedBytes <= bodyEnd)
                        next = InspectCore(data, body + VisualSampleEntryFixedBytes, bodyEnd, depth + 1);
                }
                else if (type == "stsd" && body + 8 <= bodyEnd)
                    next = InspectCore(data, body + 8, bodyEnd, depth + 1);
                else if (type == "mp4a" || type == "colr") next = -1;
                if (next >= 0) return next;
                offset += size;
            }
            return -1;
        }

        private static int InspectHvcc(byte[] data, int body, int end)
        {
            if (body + 23 > end) return -1;
            int arrays = data[body + 22], offset = body + 23;
            for (int i = 0; i < arrays && offset + 3 <= end; ++i)
            {
                int nalType = data[offset] & 0x3F, count = ReadUInt16(data, offset + 1);
                offset += 3;
                for (int j = 0; j < count && offset + 2 <= end; ++j)
                {
                    int length = ReadUInt16(data, offset);
                    offset += 2;
                    if (offset + length > end) return -1;
                    if (nalType == 33)
                    {
                        var nal = new byte[length];
                        Buffer.BlockCopy(data, offset, nal, 0, length);
                        return ReadSpsRangeFlag(nal);
                    }
                    offset += length;
                }
            }
            return -1;
        }

        private static byte[] PatchCore(byte[] init, PatchState state)
        {
            var output = new List<byte>(init.Length + 32);
            int offset = 0, end = init.Length;
            bool moovSeen = false;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = ReadBoxHeader(init, offset, end, out size, out header);
                if (type == "moov")
                {
                    if (moovSeen) throw new FormatException("multiple moov");
                    moovSeen = true;
                    output.AddRange(RebuildContainer(init, offset, size, header, state));
                }
                else
                {
                    var copy = new byte[size];
                    Buffer.BlockCopy(init, offset, copy, 0, size);
                    output.AddRange(copy);
                }
                offset += size;
            }
            if (offset != end || !moovSeen) throw new FormatException("incomplete init segment");
            return output.ToArray();
        }

        private static byte[] RebuildContainer(byte[] data, int start, int size, int header, PatchState state)
        {
            int body = start + header, end = start + size, offset = body;
            var children = new List<byte[]>();
            while (offset + 8 <= end)
            {
                int childSize, childHeader;
                string type = ReadBoxHeader(data, offset, end, out childSize, out childHeader);
                byte[] replacement = null;
                if (type == "trak" || type == "mdia" || type == "minf" || type == "stbl")
                    replacement = RebuildContainer(data, offset, childSize, childHeader, state);
                else if (type == "stsd")
                    replacement = RebuildStsd(data, offset, childSize, childHeader, state);
                if (replacement == null)
                {
                    replacement = new byte[childSize];
                    Buffer.BlockCopy(data, offset, replacement, 0, childSize);
                }
                children.Add(replacement);
                offset += childSize;
            }
            if (offset != end) throw new FormatException("container size mismatch");
            return BuildBox(data, start, header, 0, children);
        }

        private static byte[] RebuildStsd(byte[] data, int start, int size, int header, PatchState state)
        {
            int body = start + header, end = start + size;
            if (body + 8 > end) throw new FormatException("short stsd");
            int offset = body + 8, entries = ReadUInt32(data, body + 4);
            var children = new List<byte[]>();
            for (int index = 0; index < entries; ++index)
            {
                if (offset + 8 > end) throw new FormatException("stsd entry missing");
                int entrySize, entryHeader;
                string entryType = ReadBoxHeader(data, offset, end, out entrySize, out entryHeader);
                byte[] entry;
                if (entryType == "hvc1" || entryType == "hev1")
                    entry = RebuildSampleEntry(data, offset, entrySize, entryHeader, state);
                else
                {
                    entry = new byte[entrySize];
                    Buffer.BlockCopy(data, offset, entry, 0, entrySize);
                }
                children.Add(entry);
                offset += entrySize;
            }
            if (offset != end) throw new FormatException("stsd size mismatch");
            return BuildBox(data, start, header, 8, children);
        }

        private static byte[] RebuildSampleEntry(byte[] data, int start, int size, int header, PatchState state)
        {
            int body = start + header, end = start + size;
            if (body + VisualSampleEntryFixedBytes > end) throw new FormatException("short sample entry");
            int offset = body + VisualSampleEntryFixedBytes;
            bool colrPresent = false, hvccPatched = false;
            var children = new List<byte[]>();
            while (offset + 8 <= end)
            {
                int childSize, childHeader;
                string type = ReadBoxHeader(data, offset, end, out childSize, out childHeader);
                byte[] box;
                if (type == "hvcC")
                {
                    box = RebuildHvcc(data, offset, childSize, childHeader, state);
                    if (state.Patched) hvccPatched = true;
                }
                else
                {
                    box = new byte[childSize];
                    Buffer.BlockCopy(data, offset, box, 0, childSize);
                    if (type == "colr") colrPresent = true;
                }
                children.Add(box);
                offset += childSize;
            }
            if (offset != end) throw new FormatException("sample entry size mismatch");
            if (colrPresent) state.ColrPresent = true;
            if (state.Patched && !colrPresent && !state.ColrAdded && hvccPatched)
            {
                children.Add(BuildLimitedRangeColr());
                state.ColrAdded = true;
            }
            return BuildBox(data, start, header, VisualSampleEntryFixedBytes, children);
        }

        private static byte[] RebuildHvcc(byte[] data, int start, int size, int header, PatchState state)
        {
            int body = start + header, end = start + size;
            if (body + 23 > end) throw new FormatException("short hvcC");
            int arrays = data[body + 22];
            int offset = body + 23;
            var rebuilt = new List<byte>(size);
            for (int index = 0; index < 23; ++index) rebuilt.Add(data[body + index]);
            for (int index = 0; index < arrays; ++index)
            {
                if (offset + 3 > end) throw new FormatException("hvcC array missing");
                int nalType = data[offset] & 0x3F;
                int count = ReadUInt16(data, offset + 1);
                rebuilt.Add(data[offset]);
                rebuilt.Add(data[offset + 1]);
                rebuilt.Add(data[offset + 2]);
                offset += 3;
                for (int item = 0; item < count; ++item)
                {
                    if (offset + 2 > end) throw new FormatException("hvcC nal missing");
                    int length = ReadUInt16(data, offset);
                    offset += 2;
                    if (offset + length > end) throw new FormatException("hvcC nal overrun");
                    var nal = new byte[length];
                    Buffer.BlockCopy(data, offset, nal, 0, length);
                    offset += length;
                    byte[] patched = nal;
                    if (nalType == 33) patched = PatchSps(nal, state);
                    if (patched.Length > 0xFFFF) throw new FormatException("sps too long");
                    rebuilt.Add((byte)(patched.Length >> 8));
                    rebuilt.Add((byte)patched.Length);
                    rebuilt.AddRange(patched);
                }
            }
            if (offset != end) throw new FormatException("hvcC size mismatch");
            byte[] payload = rebuilt.ToArray();
            byte[] result = new byte[header + payload.Length];
            Array.Copy(data, start, result, 0, header);
            WriteSize(result, 0, header, result.Length);
            Buffer.BlockCopy(payload, 0, result, header, payload.Length);
            return result;
        }

        // Clears video_full_range_flag inside one SPS NAL. Returns null when
        // the NAL is not a parseable full-range SPS; alreadyLimited reports a
        // valid limited-range SPS that needed no change.
        internal static byte[] PatchSpsNal(byte[] nal, out bool alreadyLimited)
        {
            alreadyLimited = false;
            if (nal == null || nal.Length < 5) return null;
            byte[] rbsp = Unescape(nal, 2, nal.Length - 2);
            int bitPos, value;
            if (!TryParseVuiRange(rbsp, out bitPos, out value)) return null;
            if (value == 0) { alreadyLimited = true; return null; }
            int rbspByte = bitPos >> 3;
            if (rbspByte >= rbsp.Length) return null;
            rbsp[rbspByte] = (byte)(rbsp[rbspByte] & ~(1 << (7 - (bitPos & 7))));
            byte[] ebsp = Escape(rbsp);
            var result = new byte[2 + ebsp.Length];
            result[0] = nal[0];
            result[1] = nal[1];
            Buffer.BlockCopy(ebsp, 0, result, 2, ebsp.Length);
            return result;
        }

        private static byte[] PatchSps(byte[] nal, PatchState state)
        {
            if (nal.Length < 5) return nal;
            state.SpsSeen = true;
            bool limited;
            byte[] result = PatchSpsNal(nal, out limited);
            if (result == null)
            {
                if (limited) state.LimitedSps = true;
                return nal;
            }
            state.Patched = true;
            state.LimitedSps = true;
            state.SpsBefore += nal.Length;
            state.SpsAfter += result.Length;
            return result;
        }

        private static int ReadSpsRangeFlag(byte[] nal)
        {
            if (nal.Length < 5) return -1;
            byte[] rbsp = Unescape(nal, 2, nal.Length - 2);
            int bitPos, value;
            if (!TryParseVuiRange(rbsp, out bitPos, out value)) return -1;
            return value;
        }

        // Colr box with nclx: BT.2020 primaries (9), SMPTE ST 2084 (16),
        // BT.2020 non-constant luminance matrix (9), limited range (0).
        private static byte[] BuildLimitedRangeColr()
        {
            return new byte[]
            {
                0, 0, 0, 19, (byte)'c', (byte)'o', (byte)'l', (byte)'r',
                (byte)'n', (byte)'c', (byte)'l', (byte)'x',
                0, 9, 0, 16, 0, 9, 0
            };
        }

        private static byte[] Unescape(byte[] data, int start, int count)
        {
            var output = new List<byte>(count);
            int zeros = 0;
            for (int index = 0; index < count; ++index)
            {
                byte value = data[start + index];
                if (zeros >= 2 && value == 3)
                {
                    zeros = 0;
                    continue;
                }
                output.Add(value);
                zeros = value == 0 ? zeros + 1 : 0;
            }
            return output.ToArray();
        }

        private static byte[] Escape(byte[] rbsp)
        {
            var output = new List<byte>(rbsp.Length + 8);
            int zeros = 0;
            for (int index = 0; index < rbsp.Length; ++index)
            {
                byte value = rbsp[index];
                if (zeros == 2 && (value & 0xFC) == 0)
                {
                    output.Add(3);
                    zeros = 0;
                }
                output.Add(value);
                zeros = value == 0 ? zeros + 1 : 0;
            }
            return output.ToArray();
        }

        private sealed class BitReader
        {
            private readonly byte[] _data;
            private int _bit;

            internal BitReader(byte[] data) { _data = data; }
            internal int Position { get { return _bit; } }

            internal void Skip(int bits)
            {
                if (bits < 0 || _bit + bits > _data.Length * 8) throw new FormatException();
                _bit += bits;
            }

            internal uint U(int bits)
            {
                if (bits < 0 || bits > 32) throw new FormatException();
                Skip(bits);
                uint value = 0;
                for (int index = 0; index < bits; ++index)
                {
                    int at = _bit - bits + index;
                    value = (value << 1) | (uint)((_data[at >> 3] >> (7 - (at & 7))) & 1);
                }
                return value;
            }

            internal uint UE()
            {
                int zeros = 0;
                while (U(1) == 0)
                {
                    if (++zeros > 32) throw new FormatException();
                }
                if (zeros == 0) return 0;
                ulong value = ((1UL << zeros) - 1) + U(zeros);
                if (value > int.MaxValue) throw new FormatException();
                return (uint)value;
            }

            internal int SE()
            {
                uint code = UE();
                if ((code & 1) != 0) return (int)((code + 1) >> 1);
                return -(int)(code >> 1);
            }
        }

        private static bool TryParseVuiRange(byte[] rbsp, out int bitPos, out int value)
        {
            bitPos = -1;
            value = 0;
            try
            {
                var reader = new BitReader(rbsp);
                reader.Skip(4);
                int maxSubLayersMinus1 = (int)reader.U(3);
                reader.Skip(1);
                SkipProfileTierLevel(reader, maxSubLayersMinus1);
                reader.UE(); // sps_seq_parameter_set_id
                uint chromaFormat = reader.UE();
                if (chromaFormat == 3) reader.Skip(1);
                reader.UE(); // width
                reader.UE(); // height
                if (reader.U(1) != 0)
                {
                    reader.UE(); reader.UE(); reader.UE(); reader.UE();
                }
                reader.UE(); // bit_depth_luma_minus8
                reader.UE(); // bit_depth_chroma_minus8
                uint log2MaxPocLsbMinus4 = reader.UE();
                if (log2MaxPocLsbMinus4 > 12) return false;
                bool subLayerOrdering = reader.U(1) != 0;
                for (int i = subLayerOrdering ? 0 : maxSubLayersMinus1; i <= maxSubLayersMinus1; ++i)
                {
                    reader.UE(); reader.UE(); reader.UE();
                }
                reader.UE(); // log2_min_luma_coding_block_size_minus3
                reader.UE(); // log2_diff_max_min_luma_coding_block_size
                reader.UE(); // log2_min_luma_transform_block_size_minus2
                reader.UE(); // log2_diff_max_min_luma_transform_block_size
                reader.UE(); // max_transform_hierarchy_depth_inter
                reader.UE(); // max_transform_hierarchy_depth_intra
                if (reader.U(1) != 0)
                {
                    if (reader.U(1) != 0) SkipScalingListData(reader);
                }
                reader.Skip(1); // amp_enabled_flag
                reader.Skip(1); // sample_adaptive_offset_enabled_flag
                if (reader.U(1) != 0)
                {
                    reader.Skip(4); reader.Skip(4);
                    reader.UE(); reader.UE(); reader.Skip(1);
                }
                uint numShortTermSets = reader.UE();
                if (numShortTermSets > 64) return false;
                var deltaCounts = new List<int>((int)numShortTermSets);
                for (int i = 0; i < (int)numShortTermSets; ++i)
                    SkipShortTermRefPicSet(reader, i, deltaCounts);
                if (reader.U(1) != 0)
                {
                    uint longTermCount = reader.UE();
                    if (longTermCount > 64) return false;
                    for (int i = 0; i < (int)longTermCount; ++i)
                    {
                        reader.Skip((int)log2MaxPocLsbMinus4 + 4);
                        reader.Skip(1);
                    }
                }
                reader.Skip(1); // sps_temporal_mvp_enabled_flag
                reader.Skip(1); // strong_intra_smoothing_enabled_flag
                if (reader.U(1) == 0) return true; // no VUI: limited range
                if (reader.U(1) != 0) // aspect_ratio_info_present_flag
                {
                    uint aspect = reader.U(8);
                    if (aspect == 255) { reader.Skip(16); reader.Skip(16); }
                }
                if (reader.U(1) != 0) reader.Skip(1); // overscan_appropriate_flag
                if (reader.U(1) == 0) return true; // no video_signal_type: limited range
                reader.Skip(3); // video_format
                bitPos = reader.Position;
                value = (int)reader.U(1);
                return true;
            }
            catch (FormatException)
            {
                bitPos = -1;
                value = 0;
                return false;
            }
        }

        private static void SkipProfileTierLevel(BitReader reader, int maxSubLayersMinus1)
        {
            reader.Skip(2);
            reader.Skip(1);
            reader.Skip(5);
            reader.Skip(32);
            reader.Skip(48);
            reader.Skip(8);
            var profilePresent = new bool[Math.Max(0, maxSubLayersMinus1)];
            var levelPresent = new bool[Math.Max(0, maxSubLayersMinus1)];
            for (int i = 0; i < maxSubLayersMinus1; ++i)
            {
                profilePresent[i] = reader.U(1) != 0;
                levelPresent[i] = reader.U(1) != 0;
            }
            if (maxSubLayersMinus1 > 0)
                for (int i = maxSubLayersMinus1; i < 8; ++i) reader.Skip(2);
            for (int i = 0; i < maxSubLayersMinus1; ++i)
            {
                if (profilePresent[i])
                {
                    reader.Skip(2);
                    reader.Skip(1);
                    reader.Skip(5);
                    reader.Skip(32);
                    reader.Skip(48);
                }
                if (levelPresent[i]) reader.Skip(8);
            }
        }

        private static void SkipScalingListData(BitReader reader)
        {
            for (int sizeId = 0; sizeId <= 3; ++sizeId)
            {
                int step = sizeId == 3 ? 3 : 1;
                for (int matrixId = 0; matrixId < 6; matrixId += step)
                {
                    if (reader.U(1) == 0)
                    {
                        reader.UE();
                        continue;
                    }
                    int coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1) reader.SE();
                    for (int i = 0; i < coefNum; ++i) reader.SE();
                }
            }
        }

        private static void SkipShortTermRefPicSet(BitReader reader, int index, List<int> deltaCounts)
        {
            bool interPrediction = false;
            if (index != 0) interPrediction = reader.U(1) != 0;
            if (interPrediction)
            {
                int referenceCount = deltaCounts[index - 1];
                reader.Skip(1); // delta_rps_sign
                reader.UE(); // abs_delta_rps_minus1
                int count = 0;
                for (int j = 0; j <= referenceCount; ++j)
                {
                    bool used = reader.U(1) != 0;
                    bool useDelta = true;
                    if (!used) useDelta = reader.U(1) != 0;
                    if (used || useDelta) ++count;
                }
                deltaCounts.Add(count);
                return;
            }
            int negative = (int)reader.UE();
            int positive = (int)reader.UE();
            if (negative > 64 || positive > 64) throw new FormatException();
            for (int i = 0; i < negative; ++i) { reader.UE(); reader.Skip(1); }
            for (int i = 0; i < positive; ++i) { reader.UE(); reader.Skip(1); }
            deltaCounts.Add(negative + positive);
        }

        private static byte[] BuildBox(byte[] source, int start, int header, int fixedBytes, List<byte[]> children)
        {
            int total = header + fixedBytes;
            for (int i = 0; i < children.Count; ++i) total += children[i].Length;
            if (total < 0) throw new FormatException();
            var result = new byte[total];
            Array.Copy(source, start, result, 0, header);
            WriteSize(result, 0, header, total);
            if (fixedBytes > 0) Array.Copy(source, start + header, result, header, fixedBytes);
            int at = header + fixedBytes;
            for (int i = 0; i < children.Count; ++i)
            {
                Buffer.BlockCopy(children[i], 0, result, at, children[i].Length);
                at += children[i].Length;
            }
            return result;
        }

        private static void WriteSize(byte[] data, int offset, int header, int size)
        {
            if (header == 16)
            {
                data[offset] = 0; data[offset + 1] = 0; data[offset + 2] = 0; data[offset + 3] = 1;
                data[offset + 8] = (byte)(size >> 24); data[offset + 9] = (byte)(size >> 16);
                data[offset + 10] = (byte)(size >> 8); data[offset + 11] = (byte)size;
            }
            else
            {
                data[offset] = (byte)(size >> 24); data[offset + 1] = (byte)(size >> 16);
                data[offset + 2] = (byte)(size >> 8); data[offset + 3] = (byte)size;
            }
        }

        internal static string ReadBoxHeader(byte[] data, int offset, int end, out int size, out int header)
        {
            if (offset + 8 > end) throw new FormatException("box header missing");
            int small = ReadUInt32(data, offset);
            header = 8;
            if (small == 1)
            {
                if (offset + 16 > end) throw new FormatException("large size missing");
                ulong large = ((ulong)(uint)ReadUInt32(data, offset + 8) << 32) | (uint)ReadUInt32(data, offset + 12);
                if (large > int.MaxValue) throw new FormatException("box too large");
                size = (int)large;
                header = 16;
            }
            else if (small == 0)
            {
                size = end - offset;
            }
            else
            {
                if (small > int.MaxValue) throw new FormatException("box too large");
                size = (int)small;
            }
            if (size < header || offset + size > end) throw new FormatException("box size invalid");
            return FourCc(data, offset + 4);
        }

        private static int ReadUInt16(byte[] data, int offset)
            => data[offset] << 8 | data[offset + 1];

        internal static int ReadUInt32(byte[] data, int offset)
            => unchecked((int)(uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]));

        private static string FourCc(byte[] data, int offset)
        {
            var chars = new char[4];
            for (int i = 0; i < 4; ++i)
            {
                byte value = data[offset + i];
                chars[i] = value >= 0x20 && value < 0x7F ? (char)value : '?';
            }
            return new string(chars);
        }
    }

    /*
    Live HLS fMP4 fragments carry the encoder's running decode time in
    tfdt (stream uptime, e.g. 740 s). The native MP4 pipeline starts a live
    stream at position 0 and renders nothing while its position is before
    the first sample, so each track's first appended fragment is rebased
    to zero and later fragments keep their relative timing. Only tfdt is
    rewritten, in place, before the fragment reaches the byte buffer; a
    segment that does not parse cleanly is left untouched.
    */
    internal sealed class LiveFmp4Timeline
    {
        private sealed class PendingWrite
        {
            internal int Offset, Width;
            internal ulong Value;
        }

        private readonly Dictionary<int, long> _base = new Dictionary<int, long>();

        internal byte[] Rebase(byte[] segment, out string note)
        {
            note = "";
            if (segment == null || segment.Length < 16) return segment;
            try
            {
                var writes = new List<PendingWrite>();
                var bases = new Dictionary<int, long>();
                var report = new List<string>();
                int offset = 0, end = segment.Length;
                while (offset + 8 <= end)
                {
                    int size, header;
                    string type = LiveFmp4InitPatcher.ReadBoxHeader(segment, offset, end, out size, out header);
                    if (type == "moof")
                        RebaseMoof(segment, offset + header, offset + size, writes, bases, report);
                    offset += size;
                }
                if (offset != end) throw new FormatException("segment size mismatch");
                for (int i = 0; i < writes.Count; ++i)
                {
                    var write = writes[i];
                    if (write.Width == 8)
                        for (int b = 0; b < 8; ++b) segment[write.Offset + b] = (byte)(write.Value >> (56 - b * 8));
                    else
                        for (int b = 0; b < 4; ++b) segment[write.Offset + b] = (byte)(write.Value >> (24 - b * 8));
                }
                foreach (var pair in bases) _base[pair.Key] = pair.Value;
                if (report.Count > 0)
                {
                    report.Sort(StringComparer.Ordinal);
                    note = string.Join(" ", report.ToArray());
                }
                return segment;
            }
            catch (Exception)
            {
                note = "timeline-skipped";
                return segment;
            }
        }

        private void RebaseMoof(byte[] data, int start, int end, List<PendingWrite> writes,
            Dictionary<int, long> bases, List<string> report)
        {
            int offset = start;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = LiveFmp4InitPatcher.ReadBoxHeader(data, offset, end, out size, out header);
                if (type == "traf")
                    RebaseTraf(data, offset + header, offset + size, writes, bases, report);
                offset += size;
            }
            if (offset != end) throw new FormatException("moof size mismatch");
        }

        private void RebaseTraf(byte[] data, int start, int end, List<PendingWrite> writes,
            Dictionary<int, long> bases, List<string> report)
        {
            int trackId = -1, offset = start;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = LiveFmp4InitPatcher.ReadBoxHeader(data, offset, end, out size, out header);
                int body = offset + header, bodyEnd = offset + size;
                if (type == "tfhd")
                {
                    if (body + 8 > bodyEnd) throw new FormatException("short tfhd");
                    trackId = (int)(uint)LiveFmp4InitPatcher.ReadUInt32(data, body + 4);
                }
                else if (type == "tfdt" && trackId >= 0)
                {
                    if (body + 8 > bodyEnd) throw new FormatException("short tfdt");
                    int version = data[body], width;
                    long value;
                    if (version == 1)
                    {
                        if (body + 12 > bodyEnd) throw new FormatException("short tfdt");
                        value = ((long)(uint)LiveFmp4InitPatcher.ReadUInt32(data, body + 4) << 32)
                            | (uint)LiveFmp4InitPatcher.ReadUInt32(data, body + 8);
                        width = 8;
                    }
                    else
                    {
                        value = (uint)LiveFmp4InitPatcher.ReadUInt32(data, body + 4);
                        width = 4;
                    }
                    long origin;
                    if (!_base.TryGetValue(trackId, out origin) && !bases.TryGetValue(trackId, out origin))
                    {
                        origin = value;
                        bases[trackId] = origin;
                        report.Add("base" + trackId + "=" + value);
                    }
                    long rebased = value - origin;
                    if (rebased < 0) rebased = 0;
                    if (rebased != value)
                        writes.Add(new PendingWrite { Offset = body + 4, Width = width, Value = (ulong)rebased });
                }
                offset += size;
            }
            if (offset != end) throw new FormatException("traf size mismatch");
        }
    }

    /* 
    Some live HDR encoders repeat the HEVC SPS in-band at the start of
    keyframe samples. That SPS still carries video_full_range_flag = 1 and
    overrides the rewritten hvcC entry, so the native decoder rejects the
    stream again (0xC00D36B4). Fragments are scanned through their trun
    sample table and each in-band SPS is rewritten in place; a patched SPS
    whose length differs is skipped so moof sample sizes never go out of
    sync.
    */
    internal sealed class LiveFmp4InbandPatcher
    {
        private sealed class PendingWrite
        {
            internal int Offset;
            internal byte[] Bytes;
        }

        internal byte[] Patch(byte[] segment, out string note)
        {
            note = "";
            if (segment == null || segment.Length < 16) return segment;
            try
            {
                var writes = new List<PendingWrite>();
                int seen = 0, skipped = 0;
                int offset = 0, end = segment.Length;
                while (offset + 8 <= end)
                {
                    int size, header;
                    string type = LiveFmp4InitPatcher.ReadBoxHeader(segment, offset, end, out size, out header);
                    if (type == "moof")
                        WalkMoof(segment, offset, offset + header, offset + size, writes, ref seen, ref skipped);
                    offset += size;
                }
                if (offset != end) throw new FormatException("segment size mismatch");
                if (seen == 0) return segment;
                for (int i = 0; i < writes.Count; ++i)
                    Buffer.BlockCopy(writes[i].Bytes, 0, segment, writes[i].Offset, writes[i].Bytes.Length);
                note = "sps=" + seen + " patched=" + writes.Count + (skipped > 0 ? " skipped=" + skipped : "");
                return segment;
            }
            catch (Exception)
            {
                note = "inband-skipped";
                return segment;
            }
        }

        private static void WalkMoof(byte[] data, int moofStart, int start, int end,
            List<PendingWrite> writes, ref int seen, ref int skipped)
        {
            int offset = start;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = LiveFmp4InitPatcher.ReadBoxHeader(data, offset, end, out size, out header);
                if (type == "traf")
                    WalkTraf(data, moofStart, offset + header, offset + size, writes, ref seen, ref skipped);
                offset += size;
            }
            if (offset != end) throw new FormatException("moof size mismatch");
        }

        private static void WalkTraf(byte[] data, int moofStart, int start, int end,
            List<PendingWrite> writes, ref int seen, ref int skipped)
        {
            bool haveTfhd = false, baseIsMoof = true, haveDefaultSize = false;
            long baseOffset = 0;
            int defaultSize = 0;
            int offset = start;
            while (offset + 8 <= end)
            {
                int size, header;
                string type = LiveFmp4InitPatcher.ReadBoxHeader(data, offset, end, out size, out header);
                int body = offset + header, bodyEnd = offset + size;
                if (type == "tfhd")
                {
                    if (body + 8 > bodyEnd) throw new FormatException("short tfhd");
                    int flags = LiveFmp4InitPatcher.ReadUInt32(data, body) & 0xFFFFFF;
                    int p = body + 8;
                    haveTfhd = true; baseIsMoof = (flags & 0x20000) != 0; baseOffset = 0; haveDefaultSize = false;
                    if ((flags & 0x1) != 0)
                    {
                        if (p + 8 > bodyEnd) throw new FormatException("short tfhd base");
                        baseOffset = ((long)(uint)LiveFmp4InitPatcher.ReadUInt32(data, p) << 32)
                            | (uint)LiveFmp4InitPatcher.ReadUInt32(data, p + 4);
                        baseIsMoof = false; p += 8;
                    }
                    if ((flags & 0x2) != 0) p += 4;
                    if ((flags & 0x8) != 0) p += 4;
                    if ((flags & 0x10) != 0)
                    {
                        if (p + 4 > bodyEnd) throw new FormatException("short tfhd size");
                        defaultSize = LiveFmp4InitPatcher.ReadUInt32(data, p);
                        haveDefaultSize = true; p += 4;
                    }
                }
                else if (type == "trun" && haveTfhd)
                {
                    if (body + 8 > bodyEnd) throw new FormatException("short trun");
                    int flags = LiveFmp4InitPatcher.ReadUInt32(data, body) & 0xFFFFFF;
                    int count = LiveFmp4InitPatcher.ReadUInt32(data, body + 4);
                    if (count < 0 || count > 100000) throw new FormatException("trun count");
                    int p = body + 8;
                    if ((flags & 0x1) != 0)
                    {
                        if (p + 4 > bodyEnd) throw new FormatException("short trun offset");
                        int dataOffset = LiveFmp4InitPatcher.ReadUInt32(data, p); p += 4;
                        if ((flags & 0x4) != 0) p += 4;
                        long at = (baseIsMoof ? moofStart : baseOffset) + dataOffset;
                        for (int i = 0; i < count; ++i)
                        {
                            if ((flags & 0x100) != 0) p += 4;
                            int sampleSize;
                            if ((flags & 0x200) != 0)
                            {
                                if (p + 4 > bodyEnd) throw new FormatException("short trun size");
                                sampleSize = LiveFmp4InitPatcher.ReadUInt32(data, p); p += 4;
                            }
                            else
                            {
                                if (!haveDefaultSize) throw new FormatException("trun has no sample size");
                                sampleSize = defaultSize;
                            }
                            if ((flags & 0x400) != 0) p += 4;
                            if ((flags & 0x800) != 0) p += 4;
                            if (p > bodyEnd) throw new FormatException("trun overrun");
                            if (sampleSize > 0) PatchSample(data, at, sampleSize, writes, ref seen, ref skipped);
                            at += sampleSize;
                        }
                    }
                }
                offset += size;
            }
            if (offset != end) throw new FormatException("traf size mismatch");
        }

        private static void PatchSample(byte[] data, long sampleStart, int size,
            List<PendingWrite> writes, ref int seen, ref int skipped)
        {
            if (sampleStart < 0 || sampleStart + size > data.Length) throw new FormatException("sample out of range");
            int start = (int)sampleStart, end = start + size, q = start;
            var local = new List<PendingWrite>();
            while (q + 4 <= end)
            {
                int length = LiveFmp4InitPatcher.ReadUInt32(data, q);
                // Only clean 4-byte length-prefixed NAL samples qualify; raw
                // AAC samples fail this walk and stay untouched.
                if (length <= 0 || length > end - q - 4) return;
                int nalStart = q + 4;
                int nalType = (data[nalStart] >> 1) & 0x3F;
                if (nalType == 33)
                {
                    var nal = new byte[length];
                    Buffer.BlockCopy(data, nalStart, nal, 0, length);
                    bool alreadyLimited;
                    byte[] patched = LiveFmp4InitPatcher.PatchSpsNal(nal, out alreadyLimited);
                    if (patched != null || alreadyLimited) ++seen;
                    if (patched != null)
                    {
                        if (patched.Length == length)
                            local.Add(new PendingWrite { Offset = nalStart, Bytes = patched });
                        else
                            ++skipped;
                    }
                }
                q = nalStart + length;
            }
            if (q != end) return;
            writes.AddRange(local);
        }
    }
}
