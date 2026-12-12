# DanmuDeck Relay（安卓中转）

零售 Xbox 上的 UWP 应用不能接受局域网入站连接，所以手机哔哩哔哩 App 无法直接投屏到弹幕舱。DanmuDeck Relay 在安卓手机上扮演「我的小电视」：接收哔哩哔哩 App 的 NVA / DLNA 投屏指令，再通过弹幕舱主动连上来的 WebSocket 转发给 Xbox 上的弹幕舱（Windows 上的弹幕舱自己就能接收投屏，不需要中转），并把播放状态回报给手机。

- 包名 `com.danmudeck.relay`，Kotlin，minSdk 26，targetSdk 36（Android 16），Material 3 动态取色。
- 协议说明见 `app/src/main/java/com/danmudeck/relay/Protocol.kt` 和 `src/BiliXbox/Services/RelayProtocol.cs`，两端用相同的 HMAC 测试向量（`ProtocolTest.kt`、`tools/Test-RelayProtocol.ps1`）。
- NVA / DLNA 行为移植自 `src/BiliXbox/Services/CastReceiver.cs`。
- WebSocket 服务端使用 [Java-WebSocket](https://github.com/TooTallNate/Java-WebSocket)（MIT）。

## 构建

需要 Android SDK（platforms;android-36、build-tools;36.0.0）和 JDK 17+。

```powershell
pwsh relay/android/build.ps1 assembleDebug testDebugUnitTest
```

APK 在 `relay/android/app/build/outputs/apk/`，Google Play 用的 AAB（`bundleRelease`）在 `relay/android/app/build/outputs/bundle/release/`。`build.ps1` 默认使用 `D:\Android\Sdk`（`local.properties`）和 Android Studio 自带的 JDK，可用 `JAVA_HOME`、`GRADLE_USER_HOME` 覆盖。
