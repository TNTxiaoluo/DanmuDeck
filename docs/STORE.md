# 商店身份与上传包

开发测试签名和正式商店身份采用独立流程。开源代码不包含发布者的私钥、真实商店关联文件或既有商店上传包。

本次准备送审版本为 `1.0.12`，包版本为 `1.0.12.0`。配套测试版显示 `1.0.12b`。 [1.0.12 发布说明](RELEASE-NOTES-1.0.12.md)

## 配置自己的产品身份

在自己的 Partner Center 产品中取得以下公开字段：

- `Package/Identity/Name`
- `Package/Identity/Publisher`
- `Package/Properties/PublisherDisplayName`

复制示例文件：

```powershell
Copy-Item -LiteralPath tools/Package.StoreAssociation.example.xml -Destination tools/Package.StoreAssociation.xml
```

将复制文件中的三项空字段填为自己产品的实际值。`tools/Package.StoreAssociation.xml` 是本机发布配置，已由 `.gitignore` 排除；示例模板随源码分发。

## 生成 Store 上传包

按 [BUILDING.md](BUILDING.md) 安装工具后执行：

```powershell
pwsh -NoProfile -File tools/Build-StoreUpload.ps1 -StoreAssociationPath tools/Package.StoreAssociation.xml -Version 1.0.12.0 -Msix
```

工具使用微软 MSBuild 的 `StoreUpload` 模式，在隔离副本中覆盖商店身份、显示名称和版本，输出到 `artifacts/StoreUpload/`。指定 `-Msix` 时生成包含 `.msix` 和调试符号的 `.msixupload`。构建同时校验包身份、版本、品牌资源、符号及数据块。

可用 `-PrepareOnly` 只生成构建计划，或用 `-Version` 指定本次包版本。版本采用 `Major.Minor.Build.0`；正式上传包的界面版本不带测试 `b` 后缀，后续开发测试交付则保留该后缀。字母后缀不写入 APPX/MSIX 的数字包版本。`-MSBuildPath` 可指定自己的 MSBuild，`-OutputDirectory` 必须位于项目工作区内。

省略 `-Version` 时，脚本读取当前源码清单的正式版本基线。Store 上传构建不使用本机开发证书签名，签名由商店流程处理。脚本不执行上传或发布。开发者模式安装请使用 [BUILDING.md](BUILDING.md) 中的已签名测试包流程。

## 局域网入站能力

手机投屏（SSDP udp 1900、HTTP tcp 9958）需要接收局域网入站连接。清单同时声明 `privateNetworkClientServer` 和 `internetClientServer`：Xbox 零售模式下网络可能被归为公用网络，只有前者时手机无法发现设备（开发者模式下网络隔离较宽松，不会暴露此问题）。实测零售 Xbox 即使声明两者仍不接收入站连接，因此商店版在 Xbox 上隐藏本机投屏，改由弹幕舱主动连接 DanmuDeck Relay（`relay/`，安卓或 Windows）中转；Windows 上的商店版照常在本机接收投屏。

### Relay 首次配对与零售实机验证

商店版 `1.0.10` 首次配对依赖 Xbox 收到 Relay 发往 `239.255.255.250:1900` 的 UDP 组播，零售 Xbox 收不到，随后才由 Xbox 主动连接 `ws://<中转 IPv4>:9959/dd`。从 `1.0.12` 起，打开设置时 Xbox 用主动 TCP 连接扫描本网段 9959 端口（`RelayLink` 网段扫描，设置页打开期间每 3 秒一轮，离开设置页即停），找到等待配对的中转就直接弹出六位码；扫不到时可「手动连接中转」。两种方式仍需六位码认证，操作见[中转配对](../README.md#xbox-投屏与中转配对)。电脑上可用 `tools/Retail-Sandbox.ps1` 模拟零售环境（关闭组播、入站防火墙拦截、挂起/终止、断网）。

**手动连接已由用户在零售 Xbox 上验证可用；网段扫描已在电脑模拟零售环境中验证，仍待零售 Xbox 实机验证。** Xbox Edge 访问同一地址的 HTTP 服务返回 404 只能说明浏览器能到达该端口。Windows 本机回环测试也无法确认零售应用的局域网权限和 WebSocket 握手。送审前请在零售 Xbox 上分别搭配 Windows、安卓 Relay 核对以下项目。

- [ ] 首次配对时，保留自动发现路径，在能收到组播的环境中确认 Xbox 自动显示配对码。
- [ ] 无历史配对且收不到组播时，打开 Xbox 设置后在 Relay 点「添加设备」，确认 Xbox 不填 IP 也在几秒内显示六位码（网段扫描）。
- [x] 无历史配对且收不到组播时，在 Relay 点「添加设备」，从 Xbox 手动输入中转 IPv4，确认 Xbox 显示六位码。
- [ ] 配对后更换中转 IP（重连 Wi-Fi），重启弹幕舱，确认 Xbox 扫描后自动重连到新地址。
- [ ] 输错配对码或按 B 取消时，确认没有保存新配对。重试并输入正确配对码后，确认两端均显示在线。
- [ ] 验证手机能发现投屏目标、开始播放和暂停。重启弹幕舱并保持中转地址不变，确认没有组播时也能自动重连。

## Xbox HEVC / 4K / HDR10

当前清单声明 `hevcPlayback`，对应现有 Xbox HEVC、4K/HDR10 播放路径。此受限能力需要按微软流程申请审批，并说明实际使用场景；源码能够构建和开发者模式测试，不代表商店已批准该能力。

如果决定制作不申请该能力的版本，需要同时检查画质菜单、轨道筛选与兼容回退，保持界面与实际可用的播放能力一致。设备查询支持和商店能力批准是不同条件。

参考微软文档：

- [应用产品标识](https://learn.microsoft.com/en-us/windows/apps/publish/view-app-identity-details)
- [UWP 应用打包](https://learn.microsoft.com/en-us/windows/msix/package/packaging-uwp-apps)
- [受限能力审批流程](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/app-capability-declarations#restricted-capability-approval-process)
- [Xbox 4K 视频播放](https://learn.microsoft.com/en-us/windows/uwp/audio-video-camera/hevc-xbox)
