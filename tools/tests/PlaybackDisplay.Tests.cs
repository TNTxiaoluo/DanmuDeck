namespace BiliXbox.Services
{
    // Per-source HDMI rules are exercised by default; follow-system checks
    // switch this flag explicitly.
    internal static class HdmiOutputSettings { internal static bool FollowSystem = false; }
}
// Test-only platform doubles. These do not establish real HDMI/TV capabilities.
namespace Windows.System.Profile
{
    public static class AnalyticsInfo
    {
        public static readonly AnalyticsVersionInfo VersionInfo = new AnalyticsVersionInfo();
    }
    public sealed class AnalyticsVersionInfo { public string DeviceFamily { get; set; } = "Windows.Xbox"; }
}
namespace Windows.Foundation.Metadata
{
    public static class ApiInformation
    {
        public static bool Available = true;
        public static bool IsTypePresent(string name) => Available;
    }
}
namespace Windows.Graphics.Display.Core
{
    public enum HdmiDisplayColorSpace { RgbLimited = 0, RgbFull = 1, BT2020 = 2, BT709 = 3 }
    public enum HdmiDisplayHdrOption { None = 0, EotfSdr = 1, Eotf2084 = 2, DolbyVisionLowLatency = 3 }
    public sealed class HdmiDisplayMode
    {
        private uint _width;
        private bool _sdr = true, _pq, _dv;
        public Exception DescriptorReadError, SdrReadError, PqReadError, DvReadError;
        public uint ResolutionWidthInRawPixels { get { if (DescriptorReadError != null) throw DescriptorReadError; return _width; } set { _width = value; } }
        public uint ResolutionHeightInRawPixels { get; set; }
        public double RefreshRate { get; set; }
        public bool StereoEnabled { get; set; }
        public bool IsSmpte2084Supported { get { if (PqReadError != null) throw PqReadError; return _pq; } set { _pq = value; } }
        public bool IsSdrLuminanceSupported { get { if (SdrReadError != null) throw SdrReadError; return _sdr; } set { _sdr = value; } }
        public bool IsDolbyVisionLowLatencySupported { get { if (DvReadError != null) throw DvReadError; return _dv; } set { _dv = value; } }
        public HdmiDisplayColorSpace ColorSpace { get; set; }
        public uint BitsPerPixel { get; set; } = 24;
        public bool IsEqual(HdmiDisplayMode mode) => mode != null
            && ResolutionWidthInRawPixels == mode.ResolutionWidthInRawPixels
            && ResolutionHeightInRawPixels == mode.ResolutionHeightInRawPixels
            && RefreshRate == mode.RefreshRate && StereoEnabled == mode.StereoEnabled
            && IsSmpte2084Supported == mode.IsSmpte2084Supported && ColorSpace == mode.ColorSpace;
    }
    public sealed class HdmiDisplayInformation
    {
        public static HdmiDisplayInformation Current;
        public static int ViewCalls;
        public List<HdmiDisplayMode> Modes = new List<HdmiDisplayMode>();
        public int Queries, Requests, Resets, ModeOnlyRequests, HdrRequests, CurrentQueries;
        public Exception EnumerationError, CurrentModeError;
        public bool ApplyRequestedMode = true;
        public HdmiDisplayMode RequestedMode;
        public HdmiDisplayMode CurrentMode;
        public HdmiDisplayHdrOption RequestedOption;
        public Func<Task<bool>> Request = () => Task.FromResult(true);
        public Func<HdmiDisplayMode, HdmiDisplayHdrOption?, Task<bool>> RequestMode;
        public Func<Task> Reset = () => Task.CompletedTask;
        public static HdmiDisplayInformation GetForCurrentView() { ViewCalls++; return Current; }
        public IReadOnlyList<HdmiDisplayMode> GetSupportedDisplayModes()
        { Queries++; if (EnumerationError != null) throw EnumerationError; return Modes; }
        public HdmiDisplayMode GetCurrentDisplayMode()
        { CurrentQueries++; if (CurrentModeError != null) throw CurrentModeError; return CurrentMode; }
        public Task<bool> RequestSetCurrentDisplayModeAsync(HdmiDisplayMode mode)
        { ModeOnlyRequests++; return RequestCore(mode, null); }
        public Task<bool> RequestSetCurrentDisplayModeAsync(HdmiDisplayMode mode, HdmiDisplayHdrOption hdr)
        { HdrRequests++; return RequestCore(mode, hdr); }
        private async Task<bool> RequestCore(HdmiDisplayMode mode, HdmiDisplayHdrOption? hdr)
        {
            Requests++; RequestedMode = mode; RequestedOption = hdr ?? HdmiDisplayHdrOption.None;
            bool changed = await (RequestMode != null ? RequestMode(mode, hdr) : Request());
            if (changed && ApplyRequestedMode) CurrentMode = mode;
            return changed;
        }
        public Task SetDefaultDisplayModeAsync() { Resets++; return Reset(); }
    }
}
namespace BiliXbox.PlaybackDisplayTests
{
    public static class Tests
    {
        private static int _checks;
        private static void Check(bool value, string message)
        { _checks++; if (!value) throw new InvalidOperationException("FAIL: " + message); }
        private static HdmiDisplayMode Mode(uint width = 3840, uint height = 2160, double fps = 60, bool hdr = false)
            => new HdmiDisplayMode { ResolutionWidthInRawPixels = width, ResolutionHeightInRawPixels = height,
                RefreshRate = fps, IsSmpte2084Supported = hdr,
                ColorSpace = hdr ? HdmiDisplayColorSpace.BT2020 : HdmiDisplayColorSpace.RgbLimited };
        private static PlaybackInfo Stream(int width = 3840, int height = 2160, double fps = 30, bool hdr = false)
            => new PlaybackInfo { VideoWidth = width, VideoHeight = height, VideoFrameRate = fps,
                FourKDisplayVerified = Math.Max(width, height) >= 3000, IsHdr10 = hdr, Hdr10DisplayVerified = hdr };
        private static HdmiDisplayInformation Device(params HdmiDisplayMode[] modes)
        {
            AnalyticsInfo.VersionInfo.DeviceFamily = "Windows.Xbox";
            ApiInformation.Available = true;
            HdmiDisplayInformation.ViewCalls = 0;
            return HdmiDisplayInformation.Current = new HdmiDisplayInformation { Modes = modes.ToList() };
        }
        public static async Task<string> Run()
        {
            await OrdinaryDesktopAndUnavailable();
            await ModeSelection();
            await Dashboard1080ToSdr4K();
            await Sdr4KFollowsSystemSignal();
            await FourKAtDefaultResolution();
            await Dci4KOutput();
            await ToneMappedSdrOutput();
            await NearSixtyFrameRateValidation();
            await IndependentCapabilityAndLegacyDescriptors();
            await InvalidArgumentAndAlternateCandidates();
            await PostRequestModeVerification();
            await NativeReadFailures();
            await BaselineResetAndCancellation();
            await RepeatedPreparation();
            await FalseAndCleanup();
            await CancellationAndSerialization();
            await FollowSystemMode();
            return "PASS: " + _checks + " production HDMI selection, HDR/SDR, no120Hz, cancellation and reset ownership assertions (test platform, no device mode changes).";
        }
        private static async Task FollowSystemMode()
        {
            Services.HdmiOutputSettings.FollowSystem = true;
            var delay = Services.PlaybackDisplayController.FollowSystemRestoreDelay;
            Services.PlaybackDisplayController.FollowSystemRestoreDelay = TimeSpan.FromMilliseconds(300);
            try
            {
                var system = Mode(1920, 1080, 59.94);
                var hdr4K = Mode(hdr: true); var hdr1080 = Mode(1920, 1080, 59.94, true); var hdr1080at60 = Mode(1920, 1080, 60, true);
                var device = Device(Mode(), Mode(1920, 1080, 60), system, hdr4K, hdr1080at60, hdr1080);
                device.CurrentMode = system;
                device.Reset = () => { device.CurrentMode = system; return Task.CompletedTask; };
                var controller = new Services.PlaybackDisplayController();
                Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.Requests == 0 && device.Resets == 0
                    && !controller.FourKActive && controller.Diagnostic.StartsWith("action=follow-system-keep range=SDR"),
                    "a 4K SDR video keeps the 1080p 59.94Hz system mode and is scaled by the player");
                Check(await controller.PrepareAsync(Stream(1920, 1080, 60), CancellationToken.None) && device.Requests == 0,
                    "a 60fps SDR video does not change the system refresh rate");
                Check(await controller.PrepareAsync(Stream(hdr: true, fps: 60), CancellationToken.None)
                    && device.Requests == 1 && device.RequestedMode == hdr1080 && device.RequestedOption == HdmiDisplayHdrOption.Eotf2084
                    && controller.Hdr10Active && !controller.FourKActive,
                    "an HDR10 video requests HDR10 at the system resolution and refresh rate, not the video's 4K/60");
                Check(await controller.PrepareAsync(Stream(1920, 1080, 30, hdr: true), CancellationToken.None)
                    && device.Requests == 1 && controller.Hdr10Active && controller.Diagnostic.StartsWith("action=follow-system-keep range=HDR10"),
                    "a second HDR10 video at another resolution or frame rate skips the identical mode");
                var pending = controller.ResetAsync();
                Check(device.Resets == 0 && device.CurrentMode == hdr1080, "leaving an HDR video waits before restoring SDR");
                Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None) && device.Requests == 1, "HDR within the grace period keeps the mode");
                await pending;
                Check(device.Resets == 0 && device.CurrentMode == hdr1080, "a new preparation cancels the pending SDR restore");
                Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.Resets == 1 && device.CurrentMode == system
                    && device.Requests == 1 && !controller.Hdr10Active && controller.Diagnostic.StartsWith("action=follow-system-sdr-restore"),
                    "an SDR video after HDR returns to the system mode, the only SDR switch");
                await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None);
                await controller.ResetAsync();
                Check(device.Resets == 2 && device.CurrentMode == system, "after the grace period the UI returns to the system SDR mode");
                await controller.ResetAsync();
                Check(device.Resets == 2, "an SDR system mode needs no restore");

                var only4KHdr = Device(Mode(1920, 1080, 60), Mode(hdr: true));
                only4KHdr.CurrentMode = Mode(1920, 1080, 60);
                var closest = new Services.PlaybackDisplayController();
                Check(await closest.PrepareAsync(Stream(hdr: true), CancellationToken.None) && only4KHdr.RequestedOption == HdmiDisplayHdrOption.Eotf2084
                    && closest.Diagnostic.Contains("resolution=closest"),
                    "without HDR10 at the system resolution, the closest HDR10 mode at the system refresh rate is used");

                var sdrOnly = Device(Mode(), Mode(1920, 1080, 60));
                sdrOnly.CurrentMode = Mode(1920, 1080, 60);
                var plain = new Services.PlaybackDisplayController();
                Check(!await plain.PrepareAsync(Stream(hdr: true), CancellationToken.None) || sdrOnly.RequestedOption != HdmiDisplayHdrOption.Eotf2084,
                    "a TV without HDR10 never receives an HDR request");
            }
            finally
            {
                Services.HdmiOutputSettings.FollowSystem = false;
                Services.PlaybackDisplayController.FollowSystemRestoreDelay = delay;
            }
        }

        private static async Task NearSixtyFrameRateValidation()
        {
            var device = Device(Mode());
            var controller = new Services.PlaybackDisplayController();
            var reported = Stream(fps:62.5);
            Check(!await controller.PrepareAsync(reported,CancellationToken.None) && device.Requests == 0,
                "near60 metadata without explicit baseline/native-validation flags is not silently accepted");
            reported.VideoFrameRateProbe=60; reported.RequiresNativeFrameRateValidation=true;
            Check(await controller.PrepareAsync(reported,CancellationToken.None) && controller.FourKActive
                && reported.VideoFrameRate == 62.5 && reported.VideoFrameRateProbe == 60,
                "documented60Hz output is prepared independently while retaining the reported62.5fps");
            await controller.ResetAsync();
            var invalid = Stream(fps:120);
            Check(!await controller.PrepareAsync(invalid,CancellationToken.None), "unflagged120 metadata cannot silently authorize native compatibility trial");
            invalid.VideoFrameRateProbe=60; invalid.RequiresNativeFrameRateValidation=true;
            Check(await controller.PrepareAsync(invalid,CancellationToken.None) && invalid.VideoFrameRate==120
                && device.RequestedMode.RefreshRate==60 && !controller.Hdr10Active,
                "explicit120 metadata trial can use confirmed60Hz output without claiming120Hz output or changing raw rate");
            await controller.ResetAsync();
            invalid.VideoFrameRate=240;
            Check(!await controller.PrepareAsync(invalid,CancellationToken.None), "trial flags cannot exceed the bounded120fps compatibility path");
            var mismatched = Stream(fps:62.5); mismatched.VideoFrameRateProbe=62.5; mismatched.RequiresNativeFrameRateValidation=true;
            Check(!await controller.PrepareAsync(mismatched,CancellationToken.None), "unbounded raw value cannot masquerade as a documented baseline probe");
            var hdr = Stream(fps:62.5,hdr:true); hdr.VideoFrameRateProbe=60; hdr.RequiresNativeFrameRateValidation=true;
            device = Device(Mode()); controller = new Services.PlaybackDisplayController();
            Check(!await controller.PrepareAsync(hdr,CancellationToken.None), "near60 baseline does not turn an SDR display into HDR10 support");
            device = Device(Mode(hdr:true)); controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(hdr,CancellationToken.None) && controller.Hdr10Active,
                "confirmed HDR10 mode is independently selectable at the60Hz trial baseline");
            await controller.ResetAsync();
        }
        private static async Task Dci4KOutput()
        {
            var uhd = Mode();
            var device = Device(Mode(1920,1080),uhd);
            var controller = new Services.PlaybackDisplayController();
            foreach (int sourceWidth in new[] { 3996,4096 })
            {
                var source = Stream(sourceWidth,2160,25);
                Check(await controller.PrepareAsync(source,CancellationToken.None)
                    && device.RequestedMode==uhd && controller.FourKActive && !controller.Hdr10Active,
                    "DCI-width source prepares a real3840x2160 SDR HDMI mode: "+sourceWidth);
                Check(source.VideoWidth==sourceWidth && source.VideoHeight==2160,
                    "output fit never rewrites the actual encoded frame dimensions");
                await controller.ResetAsync();
            }
            Check(await controller.PrepareAsync(Stream(2160,3996,25),CancellationToken.None),
                "portrait DCI source uses bounded landscape output normalization");
            await controller.ResetAsync();
            int requests = device.Requests;
            Check(!await controller.PrepareAsync(Stream(7680,4320,25),CancellationToken.None)
                && device.Requests==requests, "8K source cannot silently use the DCI UHD exception");
            Check(!await controller.PrepareAsync(Stream(4097,2160,25),CancellationToken.None)
                && device.Requests==requests, "source wider than DCI4K cannot silently use UHD output proof");
            Check(!await controller.PrepareAsync(Stream(4096,2304,25),CancellationToken.None)
                && device.Requests==requests, "source taller than2160 cannot silently use UHD output proof");
            Check(!await controller.PrepareAsync(Stream(3996,2160,25,true),CancellationToken.None),
                "DCI size mapping keeps HDR10 separate from SDR-only HDMI support");
            device = Device(Mode(hdr:true)); controller = new Services.PlaybackDisplayController();
            var hdr = Stream(3996,2160,25,true);
            Check(await controller.PrepareAsync(hdr,CancellationToken.None) && controller.Hdr10Active
                && device.RequestedOption==HdmiDisplayHdrOption.Eotf2084 && hdr.VideoWidth==3996,
                "DCI HDR10 requests independently confirmed UHD PQ mode without changing source dimensions");
            await controller.ResetAsync();
            hdr.FourKDisplayVerified=false;
            Check(!await controller.PrepareAsync(hdr,CancellationToken.None),
                "DCI size mapping never bypasses missing decode and display verification");
        }
        private static PlaybackInfo ToneMappedSource(int sourceId=125, int width=3840, int height=2160)
        {
            var source=Stream(width,height,30,true);
            source.QualityId=120; source.SourceQualityId=sourceId; source.UsesSdrToneMapping=true;
            source.VideoBitsPerChannel=10; source.VideoCodec="hvc1.2.4.L153.B0";
            source.Hdr10DisplayVerified=false; source.DashManifest="original-PQ-BT2020-fixture";
            return source;
        }
        private static async Task ToneMappedSdrOutput()
        {
            var uhd=Mode(); var device=Device(Mode(1920,1080),uhd);
            var controller=new Services.PlaybackDisplayController();
            var source=ToneMappedSource();
            Check(await controller.PrepareAsync(source,CancellationToken.None) && controller.FourKActive
                && !controller.Hdr10Active && device.RequestedMode==uhd
                && device.RequestedOption==HdmiDisplayHdrOption.EotfSdr,
                "verified4K HDR10 source can request only SDR HDMI for native tone mapping");
            Check(source.IsHdr10 && source.SourceQualityId==125 && source.QualityId==120
                && source.VideoBitsPerChannel==10 && source.DashManifest=="original-PQ-BT2020-fixture"
                && !source.Hdr10DisplayVerified,
                "SDR output does not rewrite sourcePQ metadata or claimHDR10 display verification");
            await controller.ResetAsync();
            Check(!controller.FourKActive && !controller.Hdr10Active && device.Resets==1,
                "tone-mapped SDR output retains normal default-display cleanup ownership");
            Check(await controller.PrepareAsync(ToneMappedSource(120),CancellationToken.None),
                "actualHDR10 source advertised under120 retains its own raw tier when tone mapped");
            await controller.ResetAsync();
            Check(await controller.PrepareAsync(ToneMappedSource(width:3996),CancellationToken.None)
                && device.RequestedMode==uhd && !controller.Hdr10Active,
                "tone-mapped DCI source preserves actual decode size while usingUHD SDR output");
            await controller.ResetAsync();
            foreach(string invalid in new[]{"source-sdr","wrong-effective-tier","wrong-source-tier","eight-bit","no-sdr-proof","not-four-k","8k","outside-dci"})
            {
                device=Device(Mode()); controller=new Services.PlaybackDisplayController(); source=ToneMappedSource();
                if(invalid=="source-sdr") source.IsHdr10=false;
                if(invalid=="wrong-effective-tier") source.QualityId=125;
                if(invalid=="wrong-source-tier") source.SourceQualityId=127;
                if(invalid=="eight-bit") source.VideoBitsPerChannel=8;
                if(invalid=="no-sdr-proof") source.FourKDisplayVerified=false;
                if(invalid=="not-four-k") { source.VideoWidth=1920; source.VideoHeight=1080; }
                if(invalid=="8k") { source.VideoWidth=7680; source.VideoHeight=4320; }
                if(invalid=="outside-dci") source.VideoWidth=4097;
                Check(!await controller.PrepareAsync(source,CancellationToken.None) && device.Requests==0
                    && !controller.Hdr10Active && !controller.FourKActive && controller.FailureReason.Contains("HDR10→SDR"),
                    "inconsistent tone-mapped model cannot bypass actualsource/decode/display requirements: "+invalid);
            }
            var pq=Mode(hdr:true); pq.IsSdrLuminanceSupported=false;
            device=Device(pq); controller=new Services.PlaybackDisplayController();
            Check(!await controller.PrepareAsync(ToneMappedSource(),CancellationToken.None) && device.Requests==0,
                "PQ-only HDMI descriptor cannot masquerade as the requiredSDR output proof");
            device=Device(Mode()); controller=new Services.PlaybackDisplayController();
            var completion=new TaskCompletionSource<bool>(); device.Request=()=>completion.Task;
            var cancellation=new CancellationTokenSource();
            var pending=controller.PrepareAsync(ToneMappedSource(),cancellation.Token);
            cancellation.Cancel(); completion.SetResult(true);
            try { await pending; throw new Exception("FAIL: tone-mapped native cancellation ignored"); }
            catch(OperationCanceledException) { Check(device.Resets==1 && !controller.FourKActive && !controller.Hdr10Active,
                "late successful tone-mapped mode request is restored after cancellation"); }
            cancellation.Dispose();
        }
        private static async Task OrdinaryDesktopAndUnavailable()
        {
            var device = Device(Mode());
            var controller = new Services.PlaybackDisplayController();
            Check(HdmiDisplayInformation.ViewCalls == 0, "constructing the page does not activate Xbox HDMI APIs");
            Check(await controller.PrepareAsync(Stream(1920, 1080), CancellationToken.None), "ordinary SDR uses default display");
            await controller.ResetAsync();
            Check(device.Requests == 0 && device.Resets == 0, "ordinary playback never resets a mode it did not own");
            AnalyticsInfo.VersionInfo.DeviceFamily = "Windows.Desktop";
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "desktop media remains usable");
            Check(!controller.IsXbox && !controller.Hdr10Active && !controller.FourKActive && HdmiDisplayInformation.ViewCalls == 0,
                "desktop does not claim an Xbox HDMI mode or touch its APIs");
            AnalyticsInfo.VersionInfo.DeviceFamily = "Windows.Xbox";
            ApiInformation.Available = false;
            Check(!await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "unavailable HDMI API does not report HDR success");
            ApiInformation.Available = true;
            HdmiDisplayInformation.Current = null;
            Check(!await controller.PrepareAsync(Stream(), CancellationToken.None), "missing current-view HDMI info is unavailable");
        }
        private static async Task ModeSelection()
        {
            var m120 = Mode(fps: 120, hdr: true);
            var m60 = Mode(hdr: true); m60.BitsPerPixel = 20; // valid 10-bit YCbCr422 is not 30 bits/pixel.
            var m30 = Mode(fps: 30, hdr: true);
            var stereo = Mode(hdr: true); stereo.StereoEnabled = true;
            var wrongGamut = Mode(hdr: true); wrongGamut.ColorSpace = HdmiDisplayColorSpace.RgbLimited;
            var device = Device(m120, stereo, wrongGamut, m30, m60, Mode(1920, 1080, hdr: true));
            var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "confirmed HDR10 requests a real HDR mode");
            Check(device.RequestedMode == m60 && device.RequestedOption == HdmiDisplayHdrOption.Eotf2084,
                "HDR uses BT2020/PQ 60Hz, not 120Hz/stereo/wrong gamut, and accepts YCbCr422");
            Check(controller.Hdr10Active && controller.FourKActive, "active flags reflect successful mode request");
            Check(await controller.PrepareAsync(Stream(2160, 3840, hdr: true), CancellationToken.None), "portrait 4K selects a covering landscape output");
            Check(device.RequestedMode == m60, "portrait normalization does not require impossible tall HDMI mode");
            Check(await controller.PrepareAsync(Stream(1920, 1080, hdr: true), CancellationToken.None), "1080P HDR is independent of4K source");
            Check(device.RequestedMode.ResolutionWidthInRawPixels == 1920 && controller.Hdr10Active && !controller.FourKActive,
                "1080P HDR chooses adequate mode and does not claim4K output");
            Check(await controller.PrepareAsync(Stream(1920, 1080), CancellationToken.None), "SDR afterHDR restores default");
            Check(device.Resets == 1 && !controller.Hdr10Active && !controller.FourKActive, "HDR flags cleared afterSDR restore");
            device.Modes = new List<HdmiDisplayMode> { Mode(fps: 120, hdr: true), Mode(1920, 1080, hdr: true) };
            Check(!await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "120Hz-only4K output is rejected even though lower-resHDR exists");
            device.Modes = new List<HdmiDisplayMode> { Mode() };
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None), "freshlychanged display modes are re-enumerated");
            Check(device.RequestedOption == HdmiDisplayHdrOption.EotfSdr && !controller.Hdr10Active && controller.FourKActive,
                "4K SDR explicitly requestsSDR transfer");
            device.Modes = new List<HdmiDisplayMode> { Mode(2560, 1440, hdr: true) };
            Check(await controller.PrepareAsync(Stream(2560, 1440, hdr: true), CancellationToken.None), "1440P HDR does not need a4K source flag");
            await controller.ResetAsync();
            Check(device.Queries == 6, "each nondefault preparation reads current supported modes");
        }
        private static async Task FalseAndCleanup()
        {
            var device = Device(Mode(hdr: true));
            var controller = new Services.PlaybackDisplayController();
            device.Request = () => Task.FromResult(false);
            Check(!await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "OSdenial is not playback-output success");
            await controller.ResetAsync();
            Check(device.Resets == 0 && !controller.Hdr10Active && !controller.FourKActive, "denied request cannot claim ownership");
            device.Request = () => Task.FromResult(true);
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "later successful request can recover");
            int resets = 0;
            device.Reset = () => { resets++; if (resets == 1) throw new InvalidOperationException("simulatedOSfailure"); return Task.CompletedTask; };
            await controller.ResetAsync();
            Check(!controller.Hdr10Active && !controller.FourKActive && device.Resets == 1, "failed reset clears unconfirmed active indicators");
            await controller.ResetAsync();
            Check(device.Resets == 2, "failed reset retains ownership for explicit cleanup retry");
            await controller.ResetAsync();
            Check(device.Resets == 2, "successful cleanup releases ownership and avoids redundant resets");
            await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None);
            var unverified = Stream(hdr: true); unverified.Hdr10DisplayVerified = false;
            Check(!await controller.PrepareAsync(unverified, CancellationToken.None) && device.Resets == 3,
                "unverifiedHDR request restores priorownedmode before refusal");
            Check(!await controller.PrepareAsync(Stream(fps: 120), CancellationToken.None), "source above60fps not sent tomedia HDMI mode");
            device.Request = () => { throw new InvalidOperationException("simulatedHDMIunavailable"); };
            Check(!await controller.PrepareAsync(Stream(), CancellationToken.None), "APIexception degrades to unavailable without crash");
        }
        private static async Task FourKAtDefaultResolution()
        {
            var desktopMode = Mode(2560, 1440);
            var device = Device(desktopMode);
            device.CurrentMode = desktopMode;
            var stream = Stream();
            stream.QualityId = 120;
            stream.AllowsScaledSdrOutput = true;
            stream.FourKDisplayVerified = false;
            var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(stream, CancellationToken.None) && device.Requests == 0
                && !controller.FourKActive && stream.VideoWidth == 3840 && stream.VideoHeight == 2160,
                "4K track keeps its encoded dimensions on a 1440p display without requesting a 4K HDMI mode");

            device.Modes.Add(Mode());
            device.Request = () => Task.FromResult(false);
            stream.FourKDisplayVerified = true;
            Check(await controller.PrepareAsync(stream, CancellationToken.None) && device.Requests == 1
                && !controller.FourKActive && controller.Diagnostic == "action=default-sdr-downscale",
                "rejected HDMI switch keeps the same 4K source in the current SDR output mode");
        }

        private static async Task Sdr4KFollowsSystemSignal()
        {
            // A 12-bit full-range 4K60 descriptor listed first must not win
            // over the plain 8-bit descriptor matching the system signal.
            var deep = Mode(); deep.BitsPerPixel = 36; deep.ColorSpace = HdmiDisplayColorSpace.RgbFull;
            var plain = Mode();
            var dashboard = Mode(1920, 1080);
            var device = Device(dashboard, deep, plain);
            device.CurrentMode = dashboard;
            var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.RequestedMode == plain,
                "4K SDR prefers the 8-bit descriptor in the system color space over a 12-bit full-range one");
            var dashboard5994 = Mode(1920, 1080, 59.94);
            var uhd60 = Mode(); var uhd5994 = Mode(fps: 59.94);
            device = Device(dashboard5994, uhd60, uhd5994);
            device.CurrentMode = dashboard5994;
            controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.RequestedMode == uhd5994,
                "4K SDR keeps the system refresh rate when it carries the video");
        }

        private static async Task Dashboard1080ToSdr4K()
        {
            var fourK8bit = Mode(); fourK8bit.BitsPerPixel = 24;
            var dashboard = Mode(1920, 1080);
            var device = Device(dashboard, fourK8bit);
            device.CurrentMode = dashboard;
            var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None),
                "current1080 dashboard does not prevent a supported4K SDR media output");
            Check(device.Requests == 1 && device.RequestedMode == fourK8bit
                && device.RequestedOption == HdmiDisplayHdrOption.EotfSdr && controller.FourKActive && !controller.Hdr10Active,
                "actual playback requests the real3840x2160 eight-bit SDR mode instead of relabeling1080");
            Check(!await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None)
                && device.Resets == 1 && !controller.Hdr10Active && !controller.FourKActive,
                "fourK eight-bit support cannot be treated as HDR10 output");
        }
        private static async Task RepeatedPreparation()
        {
            var currentSdr = Mode(fps:59.94);
            var currentDevice = Device(Mode(), currentSdr); currentDevice.CurrentMode = currentSdr;
            var reuse = new Services.PlaybackDisplayController();
            Check(await reuse.PrepareAsync(Stream(), CancellationToken.None) && currentDevice.Requests == 0,
                "compatible current59.94 SDR is kept even when60Hz enumerates first");
            var currentHdr = Mode(fps:59.94,hdr:true);
            currentDevice = Device(currentHdr);
            reuse = new Services.PlaybackDisplayController();
            Check(await reuse.PrepareAsync(Stream(hdr:true),CancellationToken.None), "establish owned59.94 HDR");
            currentDevice.Modes.Insert(0,Mode(hdr:true));
            Check(await reuse.PrepareAsync(Stream(hdr:true),CancellationToken.None) && currentDevice.Requests == 1,
                "owned compatible HDR mode survives an enumeration order change without handshake");
            await reuse.ResetAsync();
            var hdr = Mode(hdr: true);
            var device = Device(hdr, Mode());
            // The OS mode can initially compare equal while its EOTF is unknown.
            device.CurrentMode = hdr;
            var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None) && device.Requests == 1,
                "equal initial OSmode still establishes its unknownEOTF once");
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None) && device.Requests == 1,
                "repeatedPlay/resume does not repeat an owned HDR handshake");
            Check(controller.Hdr10Active && controller.FourKActive && device.Queries == 2,
                "skipped nativehandshake still re-enumerates modes and preserves actualactiveflags");
            device.CurrentMode = Mode(1920, 1080);
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None) && device.Requests == 2,
                "externalmode change forces re-establishing HDR output");
            // Same mode descriptor can support SDR and HDR, so EOTF ownership
            // must be compared separately from the OS mode's equality.
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.Requests == 3
                && device.RequestedOption == HdmiDisplayHdrOption.EotfSdr,
                "changing ownedEOTF fromHDR toSDR requests the native output");
            await controller.ResetAsync();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.Requests == 4,
                "reset clears ownedEOTF even when OSmode remains equal");
            device.Reset = () => { throw new InvalidOperationException("simulatedresetfailure"); };
            await controller.ResetAsync();
            device.Reset = () => Task.CompletedTask;
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && device.Requests == 5,
                "failed reset also invalidates EOTF knowledge before reuse");
            await controller.ResetAsync();
        }
        private static async Task IndependentCapabilityAndLegacyDescriptors()
        {
            foreach (var space in new[] { HdmiDisplayColorSpace.RgbLimited, HdmiDisplayColorSpace.RgbFull, HdmiDisplayColorSpace.BT709 })
            {
                var legacy = Mode(); legacy.IsSdrLuminanceSupported = false; legacy.ColorSpace = space;
                var dashboard = Mode(1920, 1080);
                var device = Device(dashboard, legacy); device.CurrentMode = dashboard;
                var controller = new Services.PlaybackDisplayController();
                device.Request = () => Task.FromResult(false);
                Check(!await controller.PrepareAsync(Stream(), CancellationToken.None)
                    && device.RequestedMode == legacy && !controller.FourKActive
                    && controller.FailureReason.Contains("拒绝"),
                    "combined display proof may try a real baseline4K descriptor, but OS denial never claims4K: " + space);
                device.Request = () => Task.FromResult(true);
                Check(await controller.PrepareAsync(Stream(), CancellationToken.None) && controller.FourKActive
                    && !controller.Hdr10Active && controller.FailureReason.Length == 0
                    && device.ModeOnlyRequests == 2 && device.HdrRequests == 0,
                    "confirmed baselineSDR descriptor withoutSDR flag uses a successful real mode-only request: " + space);
                await controller.ResetAsync();
            }
            var only1080 = Device(Mode(1920, 1080));
            var missing = new Services.PlaybackDisplayController();
            Check(!await missing.PrepareAsync(Stream(), CancellationToken.None) && only1080.Requests == 0
                && !missing.FourKActive && missing.FailureReason.Contains("允许 4K"),
                "combinedProbably may expose a menu tier but cannot fabricate a4K output absent from OS modes");
            var hdrWithoutPq = Mode(); hdrWithoutPq.ColorSpace = HdmiDisplayColorSpace.BT2020;
            hdrWithoutPq.IsSdrLuminanceSupported = false;
            var deviceHdr = Device(hdrWithoutPq);
            var controllerHdr = new Services.PlaybackDisplayController();
            Check(!await controllerHdr.PrepareAsync(Stream(hdr: true), CancellationToken.None)
                && deviceHdr.Requests == 0 && !controllerHdr.Hdr10Active,
                "a BT2020 descriptor withoutPQ can never receive the SDR compatibility exception forHDR");
        }
        private static Exception InvalidArgument()
            => new System.Runtime.InteropServices.COMException("simulated native invalid argument", unchecked((int)0x80070057));
        private static async Task InvalidArgumentAndAlternateCandidates()
        {
            var baseline = Mode();
            var device = Device(baseline);
            device.RequestMode = (mode, option) =>
            {
                if (option.HasValue) throw InvalidArgument();
                return Task.FromResult(true);
            };
            var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None)
                && device.HdrRequests == 1 && device.ModeOnlyRequests == 1 && controller.FourKActive && !controller.Hdr10Active,
                "explicitSDR E_INVALIDARG retries the same proven nonHDR baseline descriptor using the mode-only overload");
            await controller.ResetAsync();

            foreach (bool dv in new[] { false, true })
            {
                var ambiguous = Mode(); ambiguous.IsSdrLuminanceSupported = false;
                ambiguous.IsSmpte2084Supported = !dv; ambiguous.IsDolbyVisionLowLatencySupported = dv;
                device = Device(ambiguous); controller = new Services.PlaybackDisplayController();
                Check(!await controller.PrepareAsync(Stream(), CancellationToken.None)
                    && device.Requests == 0 && !controller.FourKActive,
                    "missingSDR flag cannot imply baselineSDR for a descriptor advertising " + (dv ? "DolbyVision" : "PQ"));
            }

            var hdr = Mode(hdr: true);
            device = Device(hdr); device.Request = () => { throw InvalidArgument(); };
            controller = new Services.PlaybackDisplayController();
            Check(!await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None)
                && device.HdrRequests == 1 && device.ModeOnlyRequests == 0 && !controller.Hdr10Active,
                "HDR E_INVALIDARG never retries with an unqualified mode-only request");

            foreach (bool throws in new[] { false, true })
            {
                var rejected = Mode(); rejected.IsSmpte2084Supported = true;
                var accepted = Mode(fps: 59.94);
                device = Device(rejected, accepted);
                device.RequestMode = (mode, option) =>
                {
                    if (mode == rejected)
                    {
                        if (throws) throw InvalidArgument();
                        return Task.FromResult(false);
                    }
                    return Task.FromResult(true);
                };
                controller = new Services.PlaybackDisplayController();
                Check(await controller.PrepareAsync(Stream(), CancellationToken.None)
                    && device.RequestedMode == accepted && device.Requests == 2
                    && device.ModeOnlyRequests == 0 && controller.FourKActive,
                    "another real supported candidate is attempted after first candidate " + (throws ? "E_INVALIDARG" : "denial"));
                await controller.ResetAsync();
            }
        }
        private static async Task PostRequestModeVerification()
        {
            var already = Mode(); var matching = Device(already); matching.CurrentMode = already;
            var borrowed = new Services.PlaybackDisplayController();
            Check(await borrowed.PrepareAsync(Stream(), CancellationToken.None)
                && matching.Requests == 0 && matching.CurrentQueries > 0 && borrowed.FourKActive && !borrowed.Hdr10Active,
                "an exact alreadycurrent SDR-only4K mode is verified without an unnecessary nativeEOTF request");
            await borrowed.ResetAsync();
            Check(matching.Resets == 0, "an alreadycurrent borrowed SDR-onlymode does not acquire resetownership");
            foreach (bool absent in new[] { false, true })
            {
                var device = Device(Mode()); device.ApplyRequestedMode = false;
                device.CurrentMode = absent ? null : Mode(1920, 1080);
                var controller = new Services.PlaybackDisplayController();
                Check(!await controller.PrepareAsync(Stream(), CancellationToken.None)
                    && device.Requests > 0 && device.CurrentQueries > 0
                    && !controller.FourKActive && !controller.Hdr10Active && device.Resets == 1,
                    "a native true result with " + (absent ? "missing" : "still1080") + " currentmode does not claim4K and restores ownership");
            }
            var failing = Device(Mode()); failing.CurrentModeError = InvalidArgument();
            var failed = new Services.PlaybackDisplayController();
            Check(!await failed.PrepareAsync(Stream(), CancellationToken.None)
                && failing.Requests > 0 && failing.Resets == 1 && !failed.FourKActive
                && failed.FailureReason.Contains("80070057"),
                "post-request currentmode getter failure clears activeflags and cleans up an accepted nativechange");
        }
        private static async Task NativeReadFailures()
        {
            var device = Device(Mode()); device.EnumerationError = InvalidArgument();
            var controller = new Services.PlaybackDisplayController();
            Check(!await controller.PrepareAsync(Stream(), CancellationToken.None)
                && device.Requests == 0 && controller.FailureReason.Contains("80070057"),
                "enumeration E_INVALIDARG fails safely before attempting any displaychange");
            string enumerationReason = controller.FailureReason;

            var unreadable = Mode(); unreadable.DescriptorReadError = InvalidArgument();
            var valid = Mode(fps: 59.94);
            device = Device(unreadable, valid); controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None)
                && device.RequestedMode == valid && controller.FourKActive,
                "one unreadable native descriptor does not abort other readable supported4K modes");
            await controller.ResetAsync();

            var unreadableSdr = Mode(); unreadableSdr.SdrReadError = InvalidArgument();
            device = Device(unreadableSdr, valid); controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None)
                && device.RequestedMode == valid && controller.FourKActive,
                "one throwing SDR-luminance getter does not prevent using a separately readable validcandidate");
            await controller.ResetAsync();

            device = Device(Mode(hdr: true)); device.Request = () => { throw InvalidArgument(); };
            controller = new Services.PlaybackDisplayController();
            Check(!await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None)
                && controller.FailureReason.Contains("80070057")
                && controller.FailureReason != enumerationReason,
                "stage diagnostics distinguish native enumeration failure from native request failure with the sameHRESULT");

            foreach (bool pq in new[] { false, true })
            {
                var unknownHdr = Mode(); unknownHdr.IsSdrLuminanceSupported = false;
                if (pq) unknownHdr.PqReadError = InvalidArgument(); else unknownHdr.DvReadError = InvalidArgument();
                device = Device(unknownHdr); controller = new Services.PlaybackDisplayController();
                Check(!await controller.PrepareAsync(Stream(), CancellationToken.None)
                    && device.Requests == 0 && !controller.FourKActive,
                    "an unreadable " + (pq ? "PQ" : "DolbyVision") + " capability cannot qualify a descriptor as SDR-only");
            }
        }
        private static async Task BaselineResetAndCancellation()
        {
            var hdr = Mode(hdr: true); var baseline = Mode(); baseline.IsSdrLuminanceSupported = false;
            var device = Device(hdr); var controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "setup owns a confirmedHDR output");
            device.Modes = new List<HdmiDisplayMode> { baseline };
            device.Reset = () => { throw InvalidArgument(); };
            Check(!await controller.PrepareAsync(Stream(), CancellationToken.None)
                && device.ModeOnlyRequests == 0 && device.Resets >= 1 && !controller.FourKActive && !controller.Hdr10Active,
                "failed reset of an ownedHDR EOTF prohibits a baseline mode-only request");
            device.Reset = () => Task.CompletedTask;
            await controller.ResetAsync();

            device = Device(hdr); controller = new Services.PlaybackDisplayController();
            Check(await controller.PrepareAsync(Stream(hdr: true), CancellationToken.None), "setup ownsHDR before pendingreset cancellation");
            device.Modes = new List<HdmiDisplayMode> { baseline };
            var resetCompletion = new TaskCompletionSource<bool>();
            device.Reset = () => resetCompletion.Task;
            using (var canceled = new CancellationTokenSource())
            {
                var pending = controller.PrepareAsync(Stream(), canceled.Token);
                Check(device.Resets == 1 && device.ModeOnlyRequests == 0, "baselineSDR preparation awaits the ownedHDR reset first");
                canceled.Cancel(); resetCompletion.SetResult(true);
                try { await pending; throw new InvalidOperationException("acceptedcancel"); }
                catch (OperationCanceledException)
                {
                    Check(device.ModeOnlyRequests == 0 && !controller.FourKActive && !controller.Hdr10Active,
                        "cancellation during ownedHDR reset never starts the subsequent mode-only request");
                }
            }

            device = Device(baseline); controller = new Services.PlaybackDisplayController();
            var requestCompletion = new TaskCompletionSource<bool>();
            device.Request = () => requestCompletion.Task;
            using (var canceled = new CancellationTokenSource())
            {
                var pending = controller.PrepareAsync(Stream(), canceled.Token);
                Check(device.ModeOnlyRequests == 1 && !controller.FourKActive, "pending native mode-only response does not publish4K output");
                canceled.Cancel(); requestCompletion.SetResult(true);
                try { await pending; throw new InvalidOperationException("acceptedcancel"); }
                catch (OperationCanceledException)
                {
                    Check(device.Resets == 1 && !controller.FourKActive && !controller.Hdr10Active,
                        "late cancellation of an accepted mode-only request acquires cleanupownership and restores default");
                }
            }
        }
        private static async Task CancellationAndSerialization()
        {
            var device = Device(Mode(hdr: true));
            var controller = new Services.PlaybackDisplayController();
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                try { await controller.PrepareAsync(Stream(hdr: true), canceled.Token); throw new InvalidOperationException("acceptedcancel"); }
                catch (OperationCanceledException) { Check(device.Requests == 0, "pre-canceled preparation never touchesHDMI"); }
            }
            var completion = new TaskCompletionSource<bool>();
            device.Request = () => completion.Task;
            using (var cancel = new CancellationTokenSource())
            {
                var pending = controller.PrepareAsync(Stream(hdr: true), cancel.Token);
                Check(device.Requests == 1 && !controller.Hdr10Active, "awaitingOSresponse does not publish activeHDR");
                cancel.Cancel(); completion.SetResult(true);
                try { await pending; throw new InvalidOperationException("acceptedcancel"); }
                catch (OperationCanceledException) { Check(device.Resets == 1 && !controller.Hdr10Active, "late cancellation restores nativechange before completing"); }
            }
            completion = new TaskCompletionSource<bool>();
            device.Request = () => completion.Task;
            var stale = controller.PrepareAsync(Stream(hdr: true), CancellationToken.None);
            var cleanup = controller.ResetAsync();
            Check(device.Resets == 1, "reset waits for pendingnative modeoperation");
            completion.SetResult(true);
            Check(!await stale, "reset invalidates an olderawaited preparation even without tokencancellation");
            await cleanup;
            Check(device.Resets == 2 && !controller.Hdr10Active, "stale successfulnative request restored once before queuedcleanup");
            device.Request = () => Task.FromResult(true);
            Check(await controller.PrepareAsync(Stream(), CancellationToken.None), "gate released after cancellation andreset");
            await controller.ResetAsync();
            Check(device.Resets == 3, "final successfulmode released by cleanup");
        }
    }
}
