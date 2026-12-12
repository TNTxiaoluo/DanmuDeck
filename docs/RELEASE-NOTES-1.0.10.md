# 1.0.10 更新说明

商店界面显示 `1.0.10`，包版本为 `1.0.10.0`，待提交。配套测试版显示 `1.0.10b`。本版本加入 DanmuDeck Relay 中转（安卓 / Windows），让商店版 Xbox 也能手机投屏和传截图。

## 商店更新日志

- 新增 DanmuDeck Relay 投屏，Xbox 正式版也能用手机投屏了：在安卓手机或 Windows 电脑上安装 DanmuDeck Relay（在弹幕舱的 GitHub 发布页下载），点“添加设备”并输入 Xbox 上弹出的 6 位配对码；之后在手机哔哩哔哩 App 播放页点“投屏”选择“我的小电视”，就会在 Xbox 上播放，手机可暂停、拖动进度、切换清晰度和开关弹幕。
- 个人中心新增“已保存的截图”：浏览截下的图片、全屏查看和删除；配对 DanmuDeck Relay 后，还能把截图传到手机或电脑上保存和分享。
- 截图后的弹窗改为直接选择“保存”或“删除”，不再显示下载二维码；看大图时左右键在下方按钮间移动。
- 弹幕改由系统合成器绘制，弹幕多的时候滚动更流畅。
- 在 Windows 电脑上，弹幕舱可以直接接收手机哔哩哔哩 App 的投屏，不需要安装 DanmuDeck Relay。

## GitHub Release 更新日志

本次加入 DanmuDeck Relay：Xbox 零售模式（商店版）下，UWP 应用无法接收局域网里手机发来的连接，所以 1.0.8/1.0.9 的手机投屏和截图扫码下载在商店版 Xbox 上用不了。现在改为在安卓手机或 Windows 电脑上运行一个小的中转程序 DanmuDeck Relay，由 Xbox 上的弹幕舱主动连过去，投屏和截图都经它中转。

### 新功能

- **DanmuDeck Relay 投屏（Xbox）**：在安卓手机或 Windows 电脑上安装 DanmuDeck Relay，点“添加设备”，Xbox 上的弹幕舱会自动弹出 6 位配对码，输入后即完成配对（只需一次，之后自动重连）。在手机哔哩哔哩 App 播放页点“投屏”选择“我的小电视”，视频、番剧和直播会在 Xbox 上带弹幕播放；手机可以暂停、拖动进度、切换清晰度、调音量和开关弹幕，播放进度会回传给手机。也可以在哔哩哔哩 App 里“分享”到 DanmuDeck Relay，或在 Windows 版 Relay 里粘贴 B 站链接直接投到 Xbox。Relay 需要和 Xbox 在同一局域网。
- **已保存的截图**：个人中心新增“已保存的截图”，可以浏览 View 键截下的图片、全屏查看和删除。配对 Relay 后，看大图时可以选“传到手机 / 传到电脑”，截图会出现在 Relay 的截图页，可保存到相册或“图片\DanmuDeck”、分享或复制。
- **截图弹窗简化**：截图后的弹窗改为“保存”或“删除”，去掉了下载二维码；看大图时左右键在下方按钮间移动，不再切换图片。
- **弹幕渲染**：弹幕改由系统合成器（Composition）绘制，弹幕密集时滚动更流畅，占用更少。
- **Windows 电脑直接投屏**：在 Windows 上运行的弹幕舱（商店版和自行编译版）可以直接接收手机哔哩哔哩 App 的投屏，不需要 Relay。Windows 电脑上按 F12 也可以截图。
- **电脑版操作提示**：在 Windows 上，界面里的操作提示、帮助和设置说明改为键盘 / 鼠标的说法（Enter、Esc、滚轮、单击等），不再显示手柄按键；提到设备的文字显示“电脑”而不是“Xbox”。面板里可以用 PageUp / PageDown 代替 LB / RB（导航栏排序、切换表情包）。感谢 @girl-dream 的贡献（#9）。

### 变化

- 商店版在 Xbox 上不再显示“手机投屏”开关，改用 DanmuDeck Relay；开发者模式测试版仍可直接投屏，也可以使用 Relay。

### DanmuDeck Relay

- **安卓版**（`DanmuDeck-Relay-1.0.0.apk`，Android 8.0 及以上）：Material You 界面，常驻通知栏运行；收到截图时通知提醒。首页会提示关闭电池优化，小米、OPPO、vivo、华为、荣耀等系统还会引导开启“自启动”，避免锁屏后被系统停掉。不需要 root。
- **Windows 版**（`DanmuDeck-Relay-Windows-1.0.0-x64.zip`，Windows 10/11 x64，需要 [.NET 9 桌面运行时](https://dotnet.microsoft.com/download/dotnet/9.0)）：解压后运行 `DanmuDeckRelay.exe`，关闭窗口后在任务栏通知区域继续运行，可设置开机在后台启动。第一次运行时 Windows 防火墙询问请选择允许。
- Relay 与弹幕舱之间使用配对密钥认证，只转发已配对设备的指令；使用的端口：TCP 9959、UDP 1900，安卓版 TCP 9958，Windows 版 TCP 9956。源码在仓库 `relay/` 目录。

### 下载与安装

- **Xbox / Windows 商店**：搜索“弹幕舱”，商店版本 `1.0.10`。
- **Xbox 开发者模式**：使用签名测试包 `DanmuCabin_<安装版本>_x64_Test.zip`，内含 APPX、依赖、证书和安装说明，界面显示 `1.0.10b`。
- **DanmuDeck Relay**：`DanmuDeck-Relay-1.0.0.apk`（安卓）、`DanmuDeck-Relay-Windows-1.0.0-x64.zip`（Windows）。
- **源码**：`DanmuCabin-1.0.10-source.zip`。
