
// Dolby Vision Profile 8.4 plan order and RPU counting with fixed fixtures.
// No Xbox decoder, renderer effect, HDMI mode or network is exercised.
namespace BiliXbox.DolbyVisionRpuTests
{
    using System.Reflection;
    using BiliXbox.Services;
    public static class Tests
    {
        private static int _checks;
        private static void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); ++_checks; }

        private static JObject Track(int id, string codec) => new JObject
        {
            ["id"] = id, ["codecs"] = codec, ["base_url"] = "https://cdn.bilivideo.com/" + id + ".m4s", ["bandwidth"] = 12000000,
            ["width"] = 3840, ["height"] = 2160, ["frame_rate"] = "25",
            ["segment_base"] = new JObject { ["initialization"] = "0-1199", ["index_range"] = "1200-1499" }
        };

        private static List<PlaybackInfo> Plan(int compatibility)
        {
            const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
            var track = Track(126, "hvc1.2.4.L153.B0");
            var data = new JObject { ["quality"] = 126, ["accept_quality"] = new JArray(126), ["accept_description"] = new JArray("DV"),
                ["dash"] = new JObject { ["duration"] = 97, ["video"] = new JArray(track), ["audio"] = new JArray(Track(30280, "mp4a.40.2")) } };
            var videos = (JArray)data["dash"]["video"];
            videos[0].AddAnnotation(new DashManifestBuilder.DolbyVisionCompatibilityCheck { Compatibility = compatibility, HlgPatchable = compatibility == 4 });
            var client = typeof(BilibiliClient);
            var audio = Activator.CreateInstance(client.GetNestedType("PlaybackAudioSelection", BindingFlags.NonPublic), true);
            foreach (var name in new[] { "Standard", "Selected" }) audio.GetType().GetField(name, any).SetValue(audio, data["dash"]["audio"][0]);
            var capabilities = Activator.CreateInstance(client.GetNestedType("PlaybackTrackCapabilities", BindingFlags.NonPublic), true);
            ((List<JToken>)capabilities.GetType().GetField("Allowed", any).GetValue(capabilities)).Add(videos[0]);
            using (var api = new BilibiliClient())
            {
                var head = (PlaybackInfo)client.GetMethod("CreateDashPlaybackChain", any).Invoke(api,
                    new[] { data, videos.ToList(), audio, 97d, 126, videos, capabilities, null });
                var chain = new List<PlaybackInfo>();
                for (; head != null; head = head.CodecFallback) chain.Add(head);
                return chain;
            }
        }

        private static byte[] Box(string type, params byte[][] parts)
        {
            var body = parts.SelectMany(part => part).ToArray();
            int size = body.Length + 8;
            return new[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size }.Concat(type.Select(c => (byte)c)).Concat(body).ToArray();
        }

        // Header, then a byte whose top bit is first_slice_segment_in_pic_flag.
        private static byte[] Nal(int type, bool first = false) => new byte[] { 0, 0, 0, 6, (byte)(type << 1), 1, (byte)(first ? 0x80 : 0), 0, 0, 0 };

        public static string Run()
        {
            BilibiliClient.DolbyVisionProfile8OutputEnabled = DashManifestBuilder.DolbyVisionOutputAvailable = true;
            Check(!BilibiliClient.DolbyVisionRpuForwardEnabled, "RPU forwarding is off until the test command enables it");
            var normal = Plan(4);
            Check(normal[0].DolbyVisionDisplayOnly && normal.All(item => !item.DolbyVisionRpuForward), "the default 8.4 plan stays display-only");
            BilibiliClient.DolbyVisionRpuForwardEnabled = true;
            var forward = Plan(4);
            Check(forward[0].DolbyVisionRpuForward && forward[0].DolbyVisionDisplayOnly && forward[0].DolbyVisionHlgFfmpeg
                && !forward[0].DolbyVisionHlgTransferPatch && !forward[0].DolbyVisionHlgAsSdr, "the experiment is tried first with the HLG tag untouched");
            Check(forward.Count == normal.Count + 1 && !forward[1].DolbyVisionRpuForward && forward[1].DolbyVisionDisplayOnly
                && forward.Skip(1).Select(item => item.DolbyVisionHlgAsSdr).SequenceEqual(normal.Select(item => item.DolbyVisionHlgAsSdr)),
                "its fallback is the complete default plan, display-only first");
            Check(forward[0].DolbyVisionRpuProfile == "", "no renderer profile is claimed before it was read back");
            Check(Plan(1).All(item => !item.DolbyVisionRpuForward), "Profile 8.1 is unaffected");
            BilibiliClient.DolbyVisionRpuForwardEnabled = false;
            Check(!Plan(4)[0].DolbyVisionRpuForward, "dv84 off restores the default plan");

            var stream = Box("ftyp", new byte[8]).Concat(Box("mdat", Nal(35), Nal(19, true), Nal(19), Nal(62)))
                .Concat(Box("moof", new byte[8])).Concat(Box("mdat", Nal(1, true), Nal(62), Nal(1, true), Nal(62))).ToArray();
            DolbyVisionBaseLayer.CountRpus(stream, out int pictures, out int rpus);
            Check(pictures == 3 && rpus == 3, "pictures and RPUs are counted across fragments, extra slices ignored");
            DolbyVisionBaseLayer.CountRpus(stream.Take(stream.Length - 12).ToArray(), out pictures, out rpus);
            Check(pictures == 3 && rpus == 2, "a truncated head stops at the last complete NAL header");
            DolbyVisionBaseLayer.CountRpus(Box("mdat", Nal(1, true)), out pictures, out rpus);
            Check(pictures == 1 && rpus == 0, "a stream without RPUs reports none");
            DolbyVisionBaseLayer.CountRpus(null, out pictures, out rpus);
            Check(pictures == 0 && rpus == 0, "missing data is safe");
            return "PASS: " + _checks + " Dolby Vision 8.4 RPU-forwarding plan and RPU counting checks. Decoder and renderer behaviour is not established.";
        }
    }
}
