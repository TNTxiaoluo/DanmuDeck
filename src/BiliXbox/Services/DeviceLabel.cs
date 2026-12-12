using System;
using Windows.System.Profile;

namespace BiliXbox.Services
{
    // The same package runs on Xbox and on Windows PC. User-facing text that
    // names the device follows the actual device family here. Protocol strings
    // (SSDP/DLNA model name, API device_name cookie) are intentionally not part
    // of this class: changing those breaks discovery and signed requests.
    internal static class DeviceLabel
    {
        // Lazy device probe: AnalyticsInfo is not touched at type load; the
        // first label access runs DetectDesktop once and caches the result.
        private static readonly Lazy<bool> DesktopState = new Lazy<bool>(DetectDesktop);
        internal static bool IsDesktop => DesktopState.Value;

        private static bool DetectDesktop()
        {
            try { return AnalyticsInfo.VersionInfo.DeviceFamily != "Windows.Xbox"; }
            catch (Exception) { return false; }
        }

        // Device words interpolated into the notices below. The Xbox variants
        // carry their surrounding spaces so a mid-sentence interpolation keeps
        // the exact original spacing; sentence-initial uses call TrimStart().
        private static string Name => IsDesktop ? "电脑" : " Xbox ";
        private static string System => IsDesktop ? "系统" : " Xbox ";
        private static string Machine => IsDesktop ? "电脑" : "主机";
        private static string Home => IsDesktop ? "桌面" : " Xbox 首页";
        private static string Device => IsDesktop ? "当前设备" : " Xbox ";
        private static string Source => IsDesktop ? "当前设备" : "电视或 Xbox 当前";
        private static string DisplayMode => IsDesktop ? "显示模式" : " HDMI 模式";
        private static string Screen => IsDesktop ? "显示器" : "电视";
        private static string Pointer => IsDesktop ? "" : "Xbox ";
        private static string HdmiView => IsDesktop ? "当前显示器的显示" : " Xbox 当前视图的 HDMI 显示";
        private static string HdmiQuery => IsDesktop ? "当前显示器" : " Xbox 当前";
        private static string Hint4K => IsDesktop ? "显示设置中的分辨率选项" : "电视和显示选项 → 视频模式中的「允许 4K」";

        internal static string AudioNotice => $"输出格式由{System}音频设置和连接设备决定。";

        internal static string HdmiFollowNotice => $"跟随系统设置：界面和所有视频都使用{System}设置里的分辨率和刷新率，不同清晰度、帧率的视频由播放器缩放，不再切换{DisplayMode}；只有播放 HDR 视频时切到同分辨率的 HDR10，离开 HDR 视频约 8 秒后回到 SDR。按片源切换：每个视频切到最匹配的分辨率和帧率，每次切换{Screen}会短暂黑屏。下一个视频起生效。";

        // The caller appends CastReceiverStateText() to this prefix.
        internal static string CastNotice => $"在手机哔哩哔哩 App 播放页点「投屏」，选择本机即可在{Name}上播放（视频、番剧和直播，带弹幕），手机可暂停、拖动进度和开关弹幕。手机和{Name}需在同一局域网。当前：";

        // DanmuDeck Relay pairing (shown on Xbox only); the caller appends RelayStateText().
        internal static string RelayNotice => $"在安卓手机或 Windows 电脑上安装 DanmuDeck Relay，点「添加设备」后，这里会自动弹出 6 位配对码。配对后在哔哩哔哩 App 里投屏到「我的小电视」，就会在{Name}上播放，手机可暂停、拖动和开关弹幕。Relay 需与{Name}在同一局域网，正式版 Xbox 也能用；截图也能经它传过去。当前：";

        internal static string CastPhoneAccountNotice => $"开启后，官方投屏时使用手机账号的画质和会员权限，由{Name}直接从 B站 CDN 取流，{Name.TrimStart()}无需登录；手机切换的清晰度也按手机账号取流。手机的授权只在本次投屏中保存在内存里，不写入存储和日志；取流失败或投屏结束后改用{Name}账号。此功能使用 B站官方电视端的接口身份，属于非官方用法。";

        internal static string StoragePrefix => $"{Name.TrimStart()}剩余存储空间：";

        internal static string UndecodableHint => $"\n这台{Machine}无法解码此编码，请选择其他编码。";

        internal static string UndecodableTag => $"  ·  这台{Machine}无法解码";

        internal static string LanHint => $"请将手机与{Name}连接至同一局域网";

        internal static string LanFailureHint => $"未能开启局域网下载，请确认{Name}已连接到局域网。";

        internal static string BackgroundAudioNotice => $"后台音频开启后，回到{Home}或切换应用继续收听。系统退出或终止应用后停止。";

        internal static string ScaledSdrNotice => $"\n正在使用 4K 视频源 · 按{System}当前分辨率输出";

        internal static string RegionRestrictedMessage => $"该内容有地区限制，B站按{Name}当前网络所在地区判断为不可观看。手机开 VPN 不影响{Name}，需要{Name}自己的网络位于可观看地区。";

        internal static string DolbyNoOutput => $"{Source}未提供杜比视界输出模式";

        internal static string DolbyCannotDecode => $"此杜比视界视频的基础层为 HLG 或未确认，{Device}无法解码";

        internal static string PointerModeLabel => $"\n{Pointer}指针模式：";

        internal static string HdmiCapabilityFailure => $"暂时无法读取{HdmiView}能力";

        internal static string HdmiModeFailure => $"设备能力查询通过，但{HdmiQuery}未提供匹配的 ";

        internal static string HdmiFourKHint => $"；请检查{Hint4K}";

        internal static string HdmiRejectedFailure => $"{System.TrimStart()}拒绝启用 ";

        internal static string DolbyOutputFailure => $"{Source}未提供杜比视界输出模式";

        internal static string DolbyRejectedFailure => $"{System.TrimStart()}拒绝启用杜比视界输出 ";

        internal static string H264Limit => $"{Device.TrimStart()}的 H.264 播放上限为 1080P，需要可硬件解码的超高清播放源";
    }

    // Button / keyboard-mouse prompt text. Each property already
    // resolves to the wording for the current device, so callers do not
    // carry the two variants around. Device probing stays lazy in DeviceLabel.
    internal static class ControlHints
    {
        private static bool IsDesktop => DeviceLabel.IsDesktop;

        internal static string SelectConfirmBack => IsDesktop ? "方向键 / 鼠标选择 · Enter 确认 · Esc 返回" : "左摇杆 / 方向键选择 · A 确认 · B 返回";

        internal static string LoginVerificationBack => IsDesktop ? "" : "按 B 或";

        internal static string ImageViewer => IsDesktop ? "双击放大 / 还原 · ← / → 换图 · 拖动移动 · Esc 返回评论" : "A 放大 / 还原 · LB / RB 换图 · 右摇杆移动 · B 返回评论";

        internal static string CommentReader => IsDesktop ? "↑ / ↓ / 滚轮 阅读全文 · Enter 查看图片 / 选择操作 · Esc 返回" : "↑ / ↓ 阅读全文 · A 查看图片 / 选择操作 · B 返回";

        internal static string FullTextToggle => IsDesktop ? "Enter 查看全文" : "A 查看全文";

        internal static string CreatorHubCompose => IsDesktop ? "方向键 / 鼠标选择 · Enter 确认 · Esc 返回 · 点「写评论」发动态评论" : "左摇杆 / 方向键选择 · A 确认 · B 返回 · X 写动态评论";

        internal static string CreatorHubReplyTarget => IsDesktop ? "Enter 选择图片或赞踩 · 点「回复」回复选中的用户 · Esc 返回" : "A 选择图片或赞踩 · X 回复选中的用户 · B 返回";

        internal static string CreatorHubReplyCurrent => IsDesktop ? "Enter 选择操作 · 点「回复」回复当前用户。" : "A 选择操作 · X 回复当前用户。";

        internal static string CreatorHubRepliesNav => IsDesktop
            ? "方向键 / 鼠标选择 · Enter 选择图片 / 赞踩 · 点「回复」回复当前用户 · Esc 返回评论"
            : "方向键选择 · A 选择图片 / 赞踩 · X 回复当前用户 · B 返回评论";

        internal static string CreatorHubDetailNav => IsDesktop
            ? "方向键 / 鼠标选择 · Enter 查看评论和回复 · 点「写评论」评论动态 · 点「回复」回复用户 · Esc 返回动态"
            : "方向键选择 · A 查看评论和回复 · X 评论动态 · LB+X 回复用户 · B 返回动态";

        internal static string LiveCategories => IsDesktop ? "上下选择 · Enter 查看分区 / 确认分类 · 左右切换 · Esc 返回" : "上下选择 · A 查看分区 / 确认分类 · 左右切换 · B 返回";

        internal static string LivePanelNav => IsDesktop
            ? "方向键 / 鼠标选择 · Enter 确认 · ↑↓滚动面板 · Esc 隐藏控件 / 返回"
            : "左摇杆 / 方向键选择 · A 确认 · R 滚动面板 · B 隐藏控件 / 返回";

        internal static string LiveChatScroll => IsDesktop ? "↑↓滚动消息，方向键上下阅读，点击输入框编写弹幕。" : "右摇杆滚动消息，方向键上下阅读，向左编写弹幕。";

        internal static string DanmakuSettingsToggle => IsDesktop ? "Enter 切换选项，即时生效并自动保存 · Esc 返回。" : "A 切换选项，即时生效并自动保存 · B 返回。";

        internal static string StartupRetry => IsDesktop ? "可以点「重试」按钮。" : "可以按 A 重试。";

        internal static string FavoriteSelection => IsDesktop ? "Enter 勾选收藏夹，选择「保存收藏」后才会提交。Esc 返回会放弃未保存的选择。" : "A 勾选收藏夹，选择「保存收藏」后才会提交。B 返回会放弃未保存的选择。";

        internal static string ThemePreviewSelect => IsDesktop ? " · 单击选用" : " · 按 A 选用";

        internal static string AppearanceNavBar => IsDesktop ? "导航栏 · Enter 显示/隐藏 · 点击箭头调整顺序" : "导航栏 · A 显示/隐藏 · LB 上移 · RB 下移";

        internal static string Confirm => IsDesktop ? "Enter 确认" : "A 确认";

        internal static string Back => IsDesktop ? "Esc 返回" : "B 返回";

        internal static string AppearanceSections => IsDesktop ? "点击切换分区" : "LB / RB 分区";

        internal static string CastPlayback => IsDesktop
            ? "空格 暂停/继续    ← 后退    → 快进（按住连续）    点击 弹幕    Esc 退出"
            : "A 暂停/继续    LB / ← 后退    RB / → 快进（按住连续）    X 弹幕    B 退出";

        internal static string MessageOpenBack => IsDesktop ? " · Enter 打开 · Esc 返回" : " · A 打开 · B 返回";

        internal static string MessageInput => IsDesktop ? "点击输入框输入消息…" : "按 A 输入消息…";

        internal static string StickerSwitch => IsDesktop ? "  ·  点击切换表情包" : "  ·  LB / RB 切换表情包";

        internal static string MessageRecall => IsDesktop ? "↑↓ 选择消息 · 右键撤回自己 2 分钟内的消息" : "↑↓ 选择消息 · A / X 撤回自己 2 分钟内的消息";

        internal static string PausedPagination => IsDesktop
            ? "点击切换分页 · 左右选择 · Enter 确认（标签上按 Enter 搜索）· ↑ 回到分页标签 · Esc 返回"
            : "LB / RB 切换分页 · 左右选择 · A 确认（标签上按 A 搜索）· ↑ 回到分页标签 · B 返回";

        internal static string TemporarySpeed => IsDesktop ? "按住 → 2.0×" : "RT 2.0×";

        internal static string ImageTextScroll => IsDesktop ? "图文 · ↑↓ / 滚轮滚动 · Esc 返回" : "图文 · ↑↓ / 右摇杆滚动 · B 返回";

        internal static string OpenUserProfile => IsDesktop ? "单击打开用户主页" : "按 A 打开用户主页";

        internal static string EpisodeOrderToggle => IsDesktop ? "（单击切换）" : "（按 A 切换）";

        internal static string VolumeAdjust => IsDesktop ? "↑↓调节视频音量 · Enter 或 Esc 返回底栏" : "左右调节视频音量 · A 或 B 返回底栏";

        internal static string BackKey => IsDesktop ? "Esc" : "B";

        internal static string HelpHeading => IsDesktop ? "键盘 / 鼠标操作" : "手柄操作";

        internal static string HelpBody => IsDesktop
            ? "方向键 / 鼠标：移动焦点\nEnter / 单击：确认；播放控件隐藏时播放 / 暂停\n首页：左右选视频，上下换行；边缘可到搜索、顶栏、翻页\n播放器：左右选按钮；上进进度条，再上到顶栏；下返回\n进度条：左右快退 / 快进 10 秒\nEsc：回复回主评论，再关闭面板 / 隐藏控件 / 返回列表\n点击弹幕入口：发弹幕　Ctrl+F：搜索\nF11 / 双击：全屏；截图请用系统截图工具\n首页点击分区标签：切换分区；播放器 ← / →：前后 5 秒\nAlt+Enter / F11：全屏；Shift：简介 / 选集\n↑↓：滚动列表 / 聊天\n\n"
            : "左摇杆 / 方向键：移动焦点\nA：确认；播放控件隐藏时播放 / 暂停\n首页：左右选视频，上下换行；边缘可到搜索、顶栏、翻页\n播放器：左右选按钮；上进进度条，再上到顶栏；下返回\n进度条：左右快退 / 快进 10 秒\nB：回复回主评论，再关闭面板 / 隐藏控件 / 返回列表\nX：发弹幕　Y：原生搜索键盘\nView（视图键）：截图，用手机扫码保存\n首页 LB / RB：切换分区；播放器 LB / RB：前后 5 秒\n首页按住 LB 再按上：打开播放历史\n右摇杆：滚动列表 / 聊天，焦点随画面移动\n\n";

        internal static string ReleaseNotesScroll => IsDesktop ? "更新日志 · ↑↓ / 滚轮滚动 · Esc 关闭" : "更新日志 · ↑↓ / 右摇杆滚动 · B 关闭";

        internal static string PlayerHintDesktop => "空格 播放 / 暂停    ← / → 快退快进（按住 → 2 倍速）    Shift 简介 / 选集    ↑↓ 音量    Enter 控制栏    Esc 返回    双击 / F11 全屏";

        internal static string PlayerHintGamepadPlayback => "A 播放 / 暂停    左摇杆 / 方向键选择    B 返回    X 发弹幕    Y 搜索    View 截图";

        internal static string PlayerHintGamepadNavigate => "左摇杆 / 方向键选择 · A 确认    ↑ 进度条 / 顶栏    ↓ 返回    B 隐藏 / 返回    View 截图";

        internal static string CommentShortcutHint => IsDesktop ? "" : "X 评论视频 · LB+X 回复选中的人 · A 互动";

        internal static string ProfileHint => IsDesktop ? "点击查看主页" : "A 查看主页";

        internal static string VolumeEditHint => IsDesktop ? "↑↓调节音量 · Esc 返回" : "左右调节音量 · B 返回";

        internal static string AutoNextCancelHint => IsDesktop ? "按 Esc 取消" : "按 B 取消";

        internal static string DanmakuSettingsHint => IsDesktop
            ? "点击切换设置；设置自动保存在本机。云同步读取当前账户规则，不会覆盖 B 站云端列表。"
            : "A 切换设置；设置自动保存在本机。云同步读取当前账户规则，不会覆盖 B 站云端列表。";

        internal static string WriteReplyContent => IsDesktop ? "回复" : "回复 · X";

        internal static string ReplyPlaceholder => IsDesktop ? "选中评论后点击输入框回复" : "选中评论后按 X 回复";

        internal static string ReplyTargetInputSuffix => IsDesktop ? "点击输入" : "X 输入";

        internal static string ReplyShortcutHint => IsDesktop
            ? "Enter 图片 / 互动 · ← / → 选择 · Esc 返回楼层 · 点「回复」回复"
            : "A 图片 / 互动 · ← / → 选择 · B 返回楼层 · X 回复";

        internal static string VolumeAutomationName => IsDesktop ? "视频音量，↑↓调节" : "视频音量，按 A 后左右调节，B 退出";

        internal static string SpeedAutomationName => IsDesktop ? "播放倍速，按住 → 临时 2 倍速" : "播放倍速，按住 RT 临时 2 倍速";

        internal static string LikeAutomationName => IsDesktop ? "点赞" : "点赞（长按 A 一键三连）";

        internal static string PausedTabPrevKey => IsDesktop ? "" : "LB";

        internal static string PausedTabNextKey => IsDesktop ? "" : "RB";
    }
}
