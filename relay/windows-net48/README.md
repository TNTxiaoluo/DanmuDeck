# DanmuDeck Relay（Windows / .NET Framework 4.8 版）

这是 `relay/windows`（net9.0）的 .NET Framework 4.8 移植版，给不想装 .NET 9 桌面运行时的机器用。协议、端口、数据目录与 net9 版完全一致，两者不能同时运行。

和安卓版（`relay/android`）功能一致的 Windows 中转程序：

- 在局域网里扮演「我的小电视」，手机哔哩哔哩 App 投屏后，把指令转给已配对的 Xbox 上的弹幕舱，并把播放进度回传给手机。
- 与 Xbox 上的弹幕舱配对：输入弹幕舱弹出的 6 位配对码（Windows 上的弹幕舱自己就能接收投屏，不需要 Relay）。协议和安卓版相同（`src/BiliXbox/Services/RelayProtocol.cs` 直接编进来），配对密钥用 Windows DPAPI 加密保存。
- 接收弹幕舱「已保存的截图 > 传到电脑」（Xbox）发来的截图，可以查看、复制、保存到 `图片\DanmuDeck`。
- 粘贴 B 站视频、番剧单集或直播间链接（含 b23.tv 短链接），直接投到弹幕舱。
- 关闭窗口后在任务栏通知区域继续运行，可选开机时在后台启动。

端口：TCP 9959（弹幕舱连接）、TCP 9956（投屏描述和控制）、UDP 1900（SSDP 发现）。第一次运行时如果 Windows 防火墙询问，请允许访问。

数据：`%LOCALAPPDATA%\DanmuDeck Relay`（`settings.json`、`relay.log`、`Screenshots\`）。

## 构建

需要 Visual Studio 2022（含 .NET Framework 4.8 Developer Pack 与 WPF 组件）或 .NET SDK + net48 目标包。用 MSBuild 发布：

```
msbuild relay/windows-net48/DanmuDeckRelay/DanmuDeckRelay.csproj /p:Configuration=Release /p:Platform=x86 /p:PublishSingleFile=true /p:OutputPath=artifacts\DanmuDeckRelay-net48\
```

运行需要系统已装 .NET Framework 4.8（Windows 10 1809 及以上、Windows 11 已内置，无需额外安装）。

与 net9 版的源码差异都集中在 net48 缺少的 API，已用两个文件隔离：
- `Compatibility.cs`：`IsExternalInit` polyfill（C# 9 record/init）、`TickCount64`、hex 解码、CBC 解密、SHA1、时间戳、`File.Move` 覆盖、JSON 深拷贝的兼容实现。
- `RelayWebSocket.cs`：手写 RFC 6455 服务端帧层，替代 .NET Core 2.1+ 才有的 `WebSocket.CreateFromStream`。

`System.Text.Json` 通过 NuGet 引用 9.0.4（支持 net48），因此需要还原包。

## 测试

```
msbuild relay/windows-net48/DanmuDeckRelay.Tests/DanmuDeckRelay.Tests.csproj /p:Configuration=Release
relay\windows-net48\DanmuDeckRelay.Tests\bin\Release\DanmuDeckRelay.Tests.exe
```

无界面的端到端检查：一个模拟的弹幕舱完成配对、重连认证、接收投屏指令、发送截图；一个模拟的手机通过 DLNA/NVA 投屏。运行前先退出 DanmuDeck Relay，因为测试要用同样的端口。
