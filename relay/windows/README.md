# DanmuDeck Relay（Windows 版）

和安卓版（`relay/android`）功能一致的 Windows 中转程序：

- 在局域网里扮演「我的小电视」（`云视听小电视-Xbox-…`），手机哔哩哔哩 App 投屏后，把指令转给已配对的 Xbox 上的弹幕舱，并把播放进度回传给手机。
- 与 Xbox 上的弹幕舱配对：输入弹幕舱弹出的 6 位配对码（Windows 上的弹幕舱自己就能接收投屏，不需要 Relay）。协议和安卓版相同（`src/BiliXbox/Services/RelayProtocol.cs` 直接编进来），配对密钥用 Windows DPAPI 加密保存。
- 接收弹幕舱「已保存的截图 > 传到电脑」（Xbox）发来的截图，可以查看、复制、保存到 `图片\DanmuDeck`。
- 粘贴 B 站视频、番剧单集或直播间链接（含 b23.tv 短链接），直接投到弹幕舱。
- 关闭窗口后在任务栏通知区域继续运行，可选开机时在后台启动。

端口：TCP 9959（弹幕舱连接）、TCP 9956（投屏描述和控制）、UDP 1900（SSDP 发现）。第一次运行时如果 Windows 防火墙询问，请允许访问。

数据：`%LOCALAPPDATA%\DanmuDeck Relay`（`settings.json`、`relay.log`、`Screenshots\`）。

## 构建

需要 .NET 9 SDK：

```
dotnet publish relay/windows/DanmuDeckRelay -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o artifacts/DanmuDeckRelay-Windows
```

运行这样发布出来的 exe 需要先安装 .NET 9 桌面运行时；如果要不装运行时也能直接运行，把命令里的 `--self-contained false` 改成 `--self-contained true`。

## 测试

```
dotnet run -c Release --project relay/windows/DanmuDeckRelay.Tests
```

无界面的端到端检查：一个模拟的弹幕舱完成配对、重连认证、接收投屏指令、发送截图；一个模拟的手机通过 DLNA/NVA 投屏。运行前先退出 DanmuDeck Relay，因为测试要用同样的端口。
