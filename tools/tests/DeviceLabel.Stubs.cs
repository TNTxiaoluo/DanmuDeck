// Test-only stand-in for BiliXbox.Services.DeviceLabel.
// The production class reads Windows.System.Profile.AnalyticsInfo, which the
// Add-Type harnesses do not reference. These strings keep the historical Xbox
// wording so existing assertions stay deterministic; tests never verify UI copy.
// Never include this file in the UWP project.
namespace BiliXbox.Services
{
    internal static class DeviceLabel
    {
        internal static bool IsDesktop => false;

        internal static string AudioNotice => "输出格式由 Xbox 音频设置和连接设备决定。";
        internal static string RegionRestrictedMessage =>
            "该内容有地区限制，B站按 Xbox 当前网络所在地区判断为不可观看。手机开 VPN 不影响 Xbox，需要 Xbox 自己的网络位于可观看地区。";
        internal static string H264Limit =>
            "Xbox 的 H.264 播放上限为 1080P，需要可硬件解码的超高清播放源";
        internal static string DolbyNoOutput => "电视或 Xbox 当前未提供杜比视界输出模式";
        internal static string DolbyCannotDecode =>
            "此杜比视界视频的基础层为 HLG 或未确认，Xbox 无法解码";

        internal static string HdmiCapabilityFailure => "暂时无法读取 Xbox 当前视图的 HDMI 显示能力";
        internal static string HdmiModeFailure => "设备能力查询通过，但 Xbox 当前未提供匹配的 ";
        internal static string HdmiFourKHint => "；请检查电视和显示选项 → 视频模式中的「允许 4K」";
        internal static string HdmiRejectedFailure => "Xbox 拒绝启用 ";
        internal static string DolbyOutputFailure => "电视或 Xbox 当前未提供杜比视界输出模式";
        internal static string DolbyRejectedFailure => "Xbox 拒绝启用杜比视界输出 ";
    }

    internal static class ControlHints
    {
        internal static string TemporarySpeed => "RT 2.0×";
        internal static string VolumeAdjust => "左右调节视频音量 · A 或 B 返回底栏";
        internal static string LiveCategories => "上下选择 · A 查看分区 / 确认分类 · 左右切换 · B 返回";
    }
}
