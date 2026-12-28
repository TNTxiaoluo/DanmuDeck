namespace BiliXbox.LiveFmp4Tests
{
    using System;
    using System.IO;
    using System.Text;
    using BiliXbox.Services;

    public static class PatcherTests
    {
        private static int checks;

        // The 65-byte HEVC Main10 SPS captured from the HDR10 live variant
        // (2580x1080, BT.2020 PQ, video_full_range_flag = 1).
        private static readonly byte[] Sps =
        {
            0x42, 0x01, 0x01, 0x02, 0x20, 0x00, 0x00, 0x03, 0x00, 0x90, 0x00, 0x00, 0x03, 0x00, 0x00, 0x03,
            0x00, 0x96, 0xA0, 0x01, 0x44, 0x20, 0x04, 0x41, 0xCF, 0x2B, 0x65, 0x95, 0x52, 0x90, 0x84, 0x64,
            0x5D, 0x50, 0xC0, 0x5B, 0x84, 0x88, 0x04, 0xDB, 0x08, 0x00, 0x00, 0x03, 0x00, 0x08, 0x00, 0x00,
            0x03, 0x01, 0xE3, 0x00, 0x2E, 0xF2, 0x88, 0x00, 0x01, 0x00, 0x59, 0x00, 0x00, 0x04, 0xC4, 0xB4,
            0x08
        };

        private static void Check(bool value, string reason)
        {
            ++checks;
            if (!value) throw new Exception(reason);
        }

        public static string Run()
        {
            byte[] init = BuildInit(true, false);
            Check(LiveFmp4InitPatcher.InspectFullRange(init) == 1, "full-range HEVC SPS is detected in the init segment");
            byte[] original = (byte[])init.Clone();
            string note;
            byte[] patched = LiveFmp4InitPatcher.Patch(init, out note);
            Check(!ReferenceEquals(patched, init) && patched.Length == init.Length + 19,
                "patch rewrites the SPS and appends a 19-byte colr box");
            Check(note.Contains("range=full->limited") && note.Contains("colr=added"),
                "patch report names the range fix and the added colr");
            Check(LiveFmp4InitPatcher.InspectFullRange(patched) == 0, "patched SPS is limited range");
            Check(Same(init, original), "patching leaves the downloaded init bytes untouched");
            Check(patched[patched.Length - 19] == 0 && patched[patched.Length - 18] == 0
                && patched[patched.Length - 17] == 0 && patched[patched.Length - 16] == 19,
                "colr box carries its own size");
            Check(Encoding.ASCII.GetString(patched, patched.Length - 15, 8) == "colrnclx",
                "colr uses nclx colour information");
            Check(patched[patched.Length - 6] == 9 && patched[patched.Length - 4] == 16
                && patched[patched.Length - 2] == 9 && patched[patched.Length - 1] == 0,
                "colr describes BT.2020 primaries, PQ transfer, BT.2020 matrix, limited range");

            string againNote;
            byte[] again = LiveFmp4InitPatcher.Patch(patched, out againNote);
            Check(ReferenceEquals(again, patched) && againNote == "range=limited",
                "already patched init is reported limited and left unchanged");

            byte[] withColr = BuildInit(true, true);
            string colrNote;
            byte[] kept = LiveFmp4InitPatcher.Patch(withColr, out colrNote);
            Check(!ReferenceEquals(kept, withColr) && kept.Length == withColr.Length,
                "an existing colr box is not duplicated");
            Check(!colrNote.Contains("colr=added") && LiveFmp4InitPatcher.InspectFullRange(kept) == 0,
                "an existing colr still gets the SPS range fix");

            string brokenNote;
            byte[] broken = new byte[init.Length - 5];
            Buffer.BlockCopy(init, 0, broken, 0, broken.Length);
            byte[] brokenOut = LiveFmp4InitPatcher.Patch(broken, out brokenNote);
            Check(ReferenceEquals(brokenOut, broken) && brokenNote == "init-patch-skipped",
                "truncated init segments are returned untouched");
            Check(LiveFmp4InitPatcher.InspectFullRange(broken) == -1
                && LiveFmp4InitPatcher.InspectFullRange(null) == -1
                && LiveFmp4InitPatcher.InspectFullRange(new byte[4]) == -1,
                "unreadable init segments inspect as unknown");

            string sdrNote;
            byte[] sdr = BuildInit(false, false);
            byte[] sdrOut = LiveFmp4InitPatcher.Patch(sdr, out sdrNote);
            Check(ReferenceEquals(sdrOut, sdr) && sdrNote == "range=unknown",
                "non-HEVC init segments are returned untouched");

            return "PASS: " + checks + " live fMP4 init-segment patch checks (SPS range flag and colr, offline).";
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }

        // Minimal init segment: ftyp + moov/trak/mdia/minf/stbl/stsd with one
        // sample entry. HEVC entries carry hvcC (and optionally colr); the
        // non-HEVC variant uses avc1 so the patcher must leave it alone.
        private static byte[] BuildInit(bool hevc, bool colr)
        {
            var entry = new MemoryStream();
            Write(entry, new byte[78]);
            if (hevc)
            {
                Write(entry, Box("hvcC", Hvcc()));
                if (colr) Write(entry, Box("colr", ColrPayload()));
            }
            else Write(entry, Box("avcC", new byte[] { 1, 2, 3 }));

            var stsd = new MemoryStream();
            Write(stsd, new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 });
            Write(stsd, Box(hevc ? "hvc1" : "avc1", entry.ToArray()));

            byte[] stbl = Box("stbl", Box("stsd", stsd.ToArray()));
            byte[] minf = Box("minf", stbl);
            byte[] mdia = Box("mdia", minf);
            byte[] trak = Box("trak", mdia);
            byte[] moov = Box("moov", trak);
            return Combine(Box("ftyp", Encoding.ASCII.GetBytes("isom")), moov);
        }

        private static byte[] Hvcc()
        {
            var payload = new MemoryStream();
            Write(payload, new byte[22]);
            payload.WriteByte(1); // numOfArrays
            payload.WriteByte(0x21); // array: nal_unit_type 33 (SPS)
            payload.WriteByte(0); payload.WriteByte(1); // numNalus
            payload.WriteByte((byte)(Sps.Length >> 8)); payload.WriteByte((byte)Sps.Length);
            Write(payload, Sps);
            return payload.ToArray();
        }

        private static byte[] ColrPayload()
        {
            return new byte[] { (byte)'n', (byte)'c', (byte)'l', (byte)'x', 0, 9, 0, 16, 0, 9, 0 };
        }

        private static void Write(MemoryStream stream, byte[] bytes)
        {
            stream.Write(bytes, 0, bytes.Length);
        }

        private static byte[] Combine(params byte[][] parts)
        {
            int length = 0;
            for (int i = 0; i < parts.Length; ++i) length += parts[i].Length;
            var result = new byte[length];
            int at = 0;
            for (int i = 0; i < parts.Length; ++i)
            {
                Buffer.BlockCopy(parts[i], 0, result, at, parts[i].Length);
                at += parts[i].Length;
            }
            return result;
        }

        private static byte[] Box(string type, byte[] payload)
        {
            var result = new byte[8 + payload.Length];
            result[0] = (byte)(result.Length >> 24); result[1] = (byte)(result.Length >> 16);
            result[2] = (byte)(result.Length >> 8); result[3] = (byte)result.Length;
            Encoding.ASCII.GetBytes(type, 0, 4, result, 4);
            Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
            return result;
        }
    }

    // Offline checks for LiveFmp4Timeline: each track's first tfdt becomes 0
    // and later fragments keep their relative decode time.
    public static class TimelineTests
    {
        private static int checks;

        private struct TrackTime
        {
            public int Track;
            public long Time;
        }

        private static void Check(bool value, string reason)
        {
            ++checks;
            if (!value) throw new Exception(reason);
        }

        public static string Run()
        {
            string note;

            // v1 tfdt: video (track 1) and audio (track 2) carry the stream
            // uptime as their first fragment's base decode time.
            var timeline = new LiveFmp4Timeline();
            byte[] first = Segment(true, new TrackTime { Track = 1, Time = 35520048L },
                new TrackTime { Track = 2, Time = 66599910L });
            var firstBefore = (byte[])first.Clone();
            byte[] firstOut = timeline.Rebase(first, out note);
            Check(ReferenceEquals(firstOut, first), "rebase rewrites the segment in place");
            Check(note == "base1=35520048 base2=66599910",
                "first fragment reports both track baselines");
            var times = ReadTimes(first);
            Check(times.Count == 2 && times[0].Track == 1 && times[0].Time == 0
                && times[1].Track == 2 && times[1].Time == 0,
                "first fragment of each track is rebased to zero");
            Check(OnlyTfdtChanged(firstBefore, first),
                "rebase leaves every byte outside the tfdt values untouched");

            // Next fragment: same tracks, uptime advanced by 1024 ticks each.
            byte[] second = Segment(true, new TrackTime { Track = 1, Time = 35520048L + 1024 },
                new TrackTime { Track = 2, Time = 66599910L + 1024 });
            var secondBefore = (byte[])second.Clone();
            timeline.Rebase(second, out note);
            Check(note == "", "later fragments need no new baseline");
            times = ReadTimes(second);
            Check(times[0].Time == 1024 && times[1].Time == 1024,
                "later fragments keep their relative decode time");
            Check(OnlyTfdtChanged(secondBefore, second),
                "later fragments are only changed in their tfdt values");

            // Tracks advance independently.
            byte[] third = Segment(true, new TrackTime { Track = 1, Time = 35520048L + 2048 },
                new TrackTime { Track = 2, Time = 66599910L + 900 });
            timeline.Rebase(third, out note);
            times = ReadTimes(third);
            Check(times[0].Time == 2048 && times[1].Time == 900,
                "each track is rebased against its own baseline");

            // A value below the baseline clamps at zero instead of wrapping.
            byte[] behind = Segment(true, new TrackTime { Track = 1, Time = 35520048L - 10 },
                new TrackTime { Track = 2, Time = 66599910L - 10 });
            timeline.Rebase(behind, out note);
            times = ReadTimes(behind);
            Check(times[0].Time == 0 && times[1].Time == 0,
                "decode times below the baseline clamp to zero");

            // v0 tfdt (32-bit base decode time).
            var v0 = new LiveFmp4Timeline();
            byte[] v0First = Segment(false, new TrackTime { Track = 1, Time = 90000L },
                new TrackTime { Track = 2, Time = 48000L });
            v0.Rebase(v0First, out note);
            Check(note == "base1=90000 base2=48000", "v0 tfdt baselines are reported");
            times = ReadTimes(v0First);
            Check(times[0].Time == 0 && times[1].Time == 0, "v0 first fragments are rebased to zero");
            byte[] v0Second = Segment(false, new TrackTime { Track = 1, Time = 90000L + 3000 },
                new TrackTime { Track = 2, Time = 48000L + 1600 });
            v0.Rebase(v0Second, out note);
            times = ReadTimes(v0Second);
            Check(times[0].Time == 3000 && times[1].Time == 1600, "v0 later fragments keep relative timing");

            // A track that first appears in a later fragment gets its own baseline.
            var late = new LiveFmp4Timeline();
            byte[] onlyVideo = Segment(true, new TrackTime { Track = 1, Time = 5000 });
            late.Rebase(onlyVideo, out note);
            Check(note == "base1=5000", "single-track fragment reports one baseline");
            byte[] addedAudio = Segment(true, new TrackTime { Track = 1, Time = 5000 + 1000 },
                new TrackTime { Track = 2, Time = 777 });
            late.Rebase(addedAudio, out note);
            times = ReadTimes(addedAudio);
            Check(note == "base2=777" && times[0].Time == 1000 && times[1].Time == 0,
                "a track first seen later is baselined at its first tfdt");

            // Truncated / malformed segments are returned untouched and do not
            // record baselines.
            var broken = new LiveFmp4Timeline();
            byte[] intact = Segment(true, new TrackTime { Track = 1, Time = 35520048L });
            var truncated = new byte[20];
            Buffer.BlockCopy(intact, 0, truncated, 0, truncated.Length);
            var truncatedBefore = (byte[])truncated.Clone();
            byte[] brokenOut = broken.Rebase(truncated, out note);
            Check(ReferenceEquals(brokenOut, truncated) && note == "timeline-skipped",
                "truncated fragments are reported as skipped");
            Check(Same(truncatedBefore, truncated), "truncated fragments are left untouched");
            byte[] afterBroken = Segment(true, new TrackTime { Track = 1, Time = 35520048L });
            broken.Rebase(afterBroken, out note);
            Check(note == "base1=35520048" && ReadTimes(afterBroken)[0].Time == 0,
                "a skipped fragment does not pollute later baselines");

            byte[] noMoof = Box("mdat", new byte[] { 1, 2, 3, 4 });
            var noMoofBefore = (byte[])noMoof.Clone();
            timeline.Rebase(noMoof, out note);
            Check(note == "" && Same(noMoofBefore, noMoof), "fragments without moof are left unchanged");

            // tfdt before tfhd: the track is unknown, so the tfdt is skipped.
            byte[] tfdtFirst = Box("moof", Box("traf",
                Combine(Box("tfdt", Tfdt(true, 90000)), Box("tfhd", Tfhd(1)))));
            var tfdtFirstBefore = (byte[])tfdtFirst.Clone();
            timeline.Rebase(tfdtFirst, out note);
            Check(note == "" && Same(tfdtFirstBefore, tfdtFirst),
                "a tfdt that precedes its tfhd is left unchanged");

            byte[] tiny = new byte[4];
            Check(ReferenceEquals(timeline.Rebase(null, out note), null) && note == "",
                "null fragments are ignored");
            Check(ReferenceEquals(timeline.Rebase(tiny, out note), tiny) && note == "",
                "very short fragments are ignored");

            return "PASS: " + checks + " live fMP4 timeline rebase checks (tfdt v0/v1, offline).";
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }

        // Copies the tfdt payloads of `after` over `before` and requires the
        // result to equal `after`: every other byte must be untouched.
        private static bool OnlyTfdtChanged(byte[] before, byte[] after)
        {
            if (before.Length != after.Length || Same(before, after)) return false;
            var copy = (byte[])before.Clone();
            int offset = 0;
            while (offset + 8 <= copy.Length)
            {
                int size = ReadSize(copy, offset);
                if (Encoding.ASCII.GetString(copy, offset + 4, 4) == "moof")
                    PatchTfdtBytes(copy, offset + 8, offset + size, after);
                offset += size;
            }
            return Same(copy, after);
        }

        private static void PatchTfdtBytes(byte[] target, int start, int end, byte[] source)
        {
            int offset = start;
            while (offset + 8 <= end)
            {
                int size = ReadSize(target, offset);
                if (Encoding.ASCII.GetString(target, offset + 4, 4) == "traf")
                    PatchTraf(target, offset + 8, offset + size, source);
                offset += size;
            }
        }

        private static void PatchTraf(byte[] target, int start, int end, byte[] source)
        {
            // The source and target share the layout; find the nth tfdt in
            // source order by walking both in parallel.
            int offset = start;
            while (offset + 8 <= end)
            {
                int size = ReadSize(target, offset);
                if (Encoding.ASCII.GetString(target, offset + 4, 4) == "tfdt")
                {
                    int body = offset + 8;
                    int width = target[body] == 1 ? 8 : 4;
                    Buffer.BlockCopy(source, body + 4, target, body + 4, width);
                }
                offset += size;
            }
        }

        private static int ReadSize(byte[] data, int offset)
            => data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3];

        private static System.Collections.Generic.List<TrackTime> ReadTimes(byte[] segment)
        {
            var result = new System.Collections.Generic.List<TrackTime>();
            int offset = 0;
            while (offset + 8 <= segment.Length)
            {
                int size = ReadSize(segment, offset);
                if (Encoding.ASCII.GetString(segment, offset + 4, 4) == "moof")
                    ReadMoof(segment, offset + 8, offset + size, result);
                offset += size;
            }
            return result;
        }

        private static void ReadMoof(byte[] data, int start, int end,
            System.Collections.Generic.List<TrackTime> result)
        {
            int offset = start;
            while (offset + 8 <= end)
            {
                int size = ReadSize(data, offset);
                if (Encoding.ASCII.GetString(data, offset + 4, 4) == "traf")
                    ReadTraf(data, offset + 8, offset + size, result);
                offset += size;
            }
        }

        private static void ReadTraf(byte[] data, int start, int end,
            System.Collections.Generic.List<TrackTime> result)
        {
            int track = -1, offset = start;
            while (offset + 8 <= end)
            {
                int size = ReadSize(data, offset), body = offset + 8;
                string type = Encoding.ASCII.GetString(data, offset + 4, 4);
                if (type == "tfhd")
                    track = data[body + 4] << 24 | data[body + 5] << 16 | data[body + 6] << 8 | data[body + 7];
                else if (type == "tfdt" && track >= 0)
                {
                    long value;
                    if (data[body] == 1)
                        value = ((long)(uint)(data[body + 4] << 24 | data[body + 5] << 16 | data[body + 6] << 8 | data[body + 7]) << 32)
                            | (uint)(data[body + 8] << 24 | data[body + 9] << 16 | data[body + 10] << 8 | data[body + 11]);
                    else
                        value = (uint)(data[body + 4] << 24 | data[body + 5] << 16 | data[body + 6] << 8 | data[body + 7]);
                    result.Add(new TrackTime { Track = track, Time = value });
                }
                offset += size;
            }
        }

        private static byte[] Segment(bool v1, params TrackTime[] tracks)
        {
            var trafs = new System.Collections.Generic.List<byte[]>();
            for (int i = 0; i < tracks.Length; ++i)
                trafs.Add(Box("traf", Combine(Box("tfhd", Tfhd(tracks[i].Track)),
                    Box("tfdt", Tfdt(v1, tracks[i].Time)))));
            var moofChildren = new byte[trafs.Count][];
            for (int i = 0; i < trafs.Count; ++i) moofChildren[i] = trafs[i];
            return Combine(Box("moof", Combine(moofChildren)), Box("mdat", new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 }));
        }

        private static byte[] Tfhd(int trackId)
        {
            return new byte[]
            {
                0, 0x02, 0x00, 0x00,
                (byte)(trackId >> 24), (byte)(trackId >> 16), (byte)(trackId >> 8), (byte)trackId,
                0, 0, 0, 1
            };
        }

        private static byte[] Tfdt(bool v1, long value)
        {
            if (v1)
                return new byte[]
                {
                    1, 0, 0, 0,
                    (byte)(value >> 56), (byte)(value >> 48), (byte)(value >> 40), (byte)(value >> 32),
                    (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value
                };
            return new byte[]
            {
                0, 0, 0, 0,
                (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value
            };
        }

        private static byte[] Combine(params byte[][] parts)
        {
            int length = 0;
            for (int i = 0; i < parts.Length; ++i) length += parts[i].Length;
            var result = new byte[length];
            int at = 0;
            for (int i = 0; i < parts.Length; ++i)
            {
                Buffer.BlockCopy(parts[i], 0, result, at, parts[i].Length);
                at += parts[i].Length;
            }
            return result;
        }

        private static byte[] Box(string type, byte[] payload)
        {
            var result = new byte[8 + payload.Length];
            result[0] = (byte)(result.Length >> 24); result[1] = (byte)(result.Length >> 16);
            result[2] = (byte)(result.Length >> 8); result[3] = (byte)result.Length;
            Encoding.ASCII.GetBytes(type, 0, 4, result, 4);
            Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
            return result;
        }
    }

    // Offline checks for LiveFmp4InbandPatcher: keyframe segments can repeat
    // the full-range SPS in-band, which overrides the patched hvcC entry.
    public static class InbandTests
    {
        private static int checks;

        // The 51-byte HEVC Main10 SPS from the 1920x1080 HDR10 live variant.
        private static readonly byte[] Sps =
        {
            0x42, 0x01, 0x01, 0x02, 0x20, 0x00, 0x00, 0x03, 0x00, 0xB0, 0x00, 0x00, 0x03, 0x00, 0x00, 0x03,
            0x00, 0x7B, 0xA0, 0x03, 0xC0, 0x80, 0x11, 0x07, 0xCA, 0xDC, 0xB9, 0x24, 0x29, 0x59, 0x2E, 0x3F,
            0xF0, 0x00, 0x10, 0x00, 0x16, 0xE1, 0x22, 0x01, 0x20, 0x80, 0x00, 0x00, 0x03, 0x00, 0x80, 0x00,
            0x01, 0xE6, 0x20
        };

        private static void Check(bool value, string reason)
        {
            ++checks;
            if (!value) throw new Exception(reason);
        }

        public static string Run()
        {
            string note;
            var patcher = new LiveFmp4InbandPatcher();

            // A video sample carrying AUD + full-range SPS + PPS in one
            // keyframe fragment.
            byte[] segment = Segment(true);
            byte[] before = (byte[])segment.Clone();
            int spsOffset = Find(segment, Sps);
            Check(spsOffset > 0, "test fragment carries the SPS in-band");
            byte[] result = patcher.Patch(segment, out note);
            Check(ReferenceEquals(result, segment), "in-band patch rewrites the segment in place");
            Check(note == "sps=1 patched=1", "one in-band SPS is reported as patched");
            Check(result.Length == before.Length, "in-band patch keeps the segment length");
            int diffs = 0;
            for (int i = 0; i < result.Length; ++i) if (result[i] != before[i]) ++diffs;
            Check(diffs == 1, "in-band patch changes only the range bit");
            bool limited;
            byte[] patchedNal = new byte[Sps.Length];
            Buffer.BlockCopy(result, spsOffset, patchedNal, 0, Sps.Length);
            Check(LiveFmp4InitPatcher.PatchSpsNal(patchedNal, out limited) == null && limited,
                "patched in-band SPS is limited range");

            byte[] afterFirst = (byte[])result.Clone();
            byte[] again = patcher.Patch(result, out note);
            Check(ReferenceEquals(again, result) && note == "sps=1 patched=0" && Same(afterFirst, result),
                "a second pass finds the SPS limited and leaves it unchanged");

            // Raw audio samples (no NAL length prefix) are left alone.
            byte[] audio = AudioOnlySegment();
            byte[] audioBefore = (byte[])audio.Clone();
            byte[] audioOut = patcher.Patch(audio, out note);
            Check(ReferenceEquals(audioOut, audio) && note == "" && Same(audioBefore, audio),
                "non-HEVC samples are ignored");

            // Segment without any in-band SPS.
            byte[] noSps = Segment(false);
            byte[] noSpsBefore = (byte[])noSps.Clone();
            byte[] noSpsOut = patcher.Patch(noSps, out note);
            Check(ReferenceEquals(noSpsOut, noSps) && note == "" && Same(noSpsBefore, noSps),
                "fragments without in-band parameter sets are untouched");

            // Truncated / malformed data is returned untouched.
            byte[] truncated = new byte[24];
            Buffer.BlockCopy(segment, 0, truncated, 0, truncated.Length);
            byte[] truncatedBefore = (byte[])truncated.Clone();
            byte[] truncatedOut = patcher.Patch(truncated, out note);
            Check(ReferenceEquals(truncatedOut, truncated) && note == "inband-skipped"
                && Same(truncatedBefore, truncated), "truncated fragments are reported as skipped");
            Check(ReferenceEquals(patcher.Patch(null, out note), null) && note == "",
                "null fragments are ignored");

            return "PASS: " + checks + " live fMP4 in-band SPS patch checks (offline).";
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }

        private static int Find(byte[] data, byte[] pattern)
        {
            for (int i = 0; i + pattern.Length <= data.Length; ++i)
            {
                bool match = true;
                for (int j = 0; j < pattern.Length; ++j) if (data[i + j] != pattern[j]) { match = false; break; }
                if (match) return i;
            }
            return -1;
        }

        // Builds a one-sample video fragment: moof/traf/tfhd/tfdt/trun + mdat
        // holding AUD + (SPS) + PPS as 4-byte length-prefixed NAL units.
        private static byte[] Segment(bool includeSps)
        {
            var sample = new MemoryStream();
            WriteNal(sample, new byte[] { 0x46, 0x01, 0x50 });
            if (includeSps) WriteNal(sample, Sps);
            WriteNal(sample, new byte[] { 0x44, 0x01, 0xC0 });
            byte[] sampleBytes = sample.ToArray();
            byte[] moof = Moof(2, sampleBytes.Length, 0);
            return Combine(moof, Box("mdat", sampleBytes));
        }

        // One audio-like sample whose bytes are not length-prefixed NALs.
        private static byte[] AudioOnlySegment()
        {
            byte[] sampleBytes = new byte[] { 0x21, 0x10, 0x05, 0x00, 0x42, 0x01, 0x01, 0x02, 0x99 };
            byte[] moof = Moof(1, sampleBytes.Length, 0);
            return Combine(moof, Box("mdat", sampleBytes));
        }

        private static byte[] Moof(int trackId, int sampleSize, int unused)
        {
            // mdat payload starts right after moof(8+16+16+32+16) + mdat header.
            // Compute moof size from a zero-offset placeholder first.
            byte[] tfhd = Box("tfhd", new byte[]
            {
                0, 0x02, 0x00, 0x00, // default-base-is-moof
                0, 0, 0, (byte)trackId
            });
            byte[] tfdt = Box("tfdt", new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });
            byte[] placeholder = Trun(0, sampleSize);
            int moofSize = 8 + 8 + tfhd.Length + tfdt.Length + placeholder.Length;
            int dataOffset = moofSize + 8;
            byte[] traf = Box("traf", Combine(tfhd, tfdt, Trun(dataOffset, sampleSize)));
            return Box("moof", traf);
        }

        private static byte[] Trun(int dataOffset, int sampleSize)
        {
            return Box("trun", new byte[]
            {
                0, 0x00, 0x02, 0x01, // data-offset + sample-size present
                0, 0, 0, 1,          // sample_count
                (byte)(dataOffset >> 24), (byte)(dataOffset >> 16), (byte)(dataOffset >> 8), (byte)dataOffset,
                (byte)(sampleSize >> 24), (byte)(sampleSize >> 16), (byte)(sampleSize >> 8), (byte)sampleSize
            });
        }

        private static void WriteNal(MemoryStream stream, byte[] nal)
        {
            stream.WriteByte((byte)(nal.Length >> 24)); stream.WriteByte((byte)(nal.Length >> 16));
            stream.WriteByte((byte)(nal.Length >> 8)); stream.WriteByte((byte)nal.Length);
            stream.Write(nal, 0, nal.Length);
        }

        private static void Write(MemoryStream stream, byte[] bytes)
        {
            stream.Write(bytes, 0, bytes.Length);
        }

        private static byte[] Combine(params byte[][] parts)
        {
            int length = 0;
            for (int i = 0; i < parts.Length; ++i) length += parts[i].Length;
            var result = new byte[length];
            int at = 0;
            for (int i = 0; i < parts.Length; ++i)
            {
                Buffer.BlockCopy(parts[i], 0, result, at, parts[i].Length);
                at += parts[i].Length;
            }
            return result;
        }

        private static byte[] Box(string type, byte[] payload)
        {
            var result = new byte[8 + payload.Length];
            result[0] = (byte)(result.Length >> 24); result[1] = (byte)(result.Length >> 16);
            result[2] = (byte)(result.Length >> 8); result[3] = (byte)result.Length;
            Encoding.ASCII.GetBytes(type, 0, 4, result, 4);
            Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
            return result;
        }
    }
}
