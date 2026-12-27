namespace BiliXbox.LiveFmp4Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using BiliXbox.Services;

    public static class AudioLayoutTests
    {
        private static int checks;

        private static void Check(bool value, string reason)
        {
            ++checks;
            if (!value) throw new Exception(reason);
        }

        public static string Run()
        {
            // AAC-LC 48 kHz: object type 2, frequency index 3, channel configuration.
            Check(LiveAudioLayout.ReadAacChannels(Init(2, 0x11, 0x90)) == 2, "stereo configuration");
            Check(LiveAudioLayout.ReadAacChannels(Init(2, 0x11, 0xB0)) == 6, "5.1 configuration stays within the system limit");
            Check(LiveAudioLayout.ReadAacChannels(Init(2, 0x11, 0xB8)) == 8, "7.1 configuration overrides a declared channel count of 2");
            Check(LiveAudioLayout.ReadAacChannels(Init(8, 0x11, 0x80)) == 8, "an in-stream layout falls back to the declared count");
            // Explicit 24-bit sampling frequency (index 15) before the channel bits.
            Check(LiveAudioLayout.ReadAacChannels(Init(2, 0x17, 0x80, 0x5D, 0xC0, 0x38)) == 8, "explicit sampling frequency is skipped");
            Check(LiveAudioLayout.ReadAacChannels(null) == 0 && LiveAudioLayout.ReadAacChannels(new byte[40]) == 0, "unreadable data is unknown");
            var cut = Init(2, 0x11, 0xB8);
            Check(LiveAudioLayout.ReadAacChannels(cut.Take(cut.Length - 6).ToArray()) == 0, "a truncated segment is unknown");
            Check(LiveAudioLayout.ReadAacChannels(Box("moov", Box("trak", new byte[0]))) == 0, "a segment without audio is unknown");
            return "PASS: " + checks + " live audio channel layout checks.";
        }

        private static byte[] Init(byte declared, params byte[] config)
        {
            var decoder = new List<byte> { 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
            decoder.AddRange(Tag(5, config));
            var es = new List<byte> { 0, 1, 0 };
            es.AddRange(Tag(4, decoder.ToArray()));
            var esds = Box("esds", new byte[4].Concat(Tag(3, es.ToArray())).ToArray());
            var entry = new byte[28];
            entry[7] = 1; entry[17] = declared; entry[19] = 16;
            var stsd = Box("stsd", new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }.Concat(Box("mp4a", entry.Concat(esds).ToArray())).ToArray());
            return Box("ftyp", new byte[8]).Concat(Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", stsd)))))).ToArray();
        }

        // Four-byte descriptor length, as FFmpeg writes it.
        private static byte[] Tag(byte tag, byte[] body)
            => new byte[] { tag, 0x80, 0x80, 0x80, (byte)body.Length }.Concat(body).ToArray();

        private static byte[] Box(string type, byte[] body)
        {
            int size = body.Length + 8;
            return new[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size }
                .Concat(Encoding.ASCII.GetBytes(type)).Concat(body).ToArray();
        }
    }
}
