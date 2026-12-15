# 屏幕扩展

在 Windows 电脑上把安卓手机或平板用作独立副屏。电脑端通过局域网扫描设备，按需启用虚拟屏，并在断开后停用该路虚拟屏。

## 安装和连接

1. 在受支持的 x64 电脑上以管理员身份运行 `TabletDisplay-Setup.exe`。首次安装虚拟显示驱动（MttVDD）时，若 Windows 安全中心提示发布者为 SignPath Foundation，点击「安装」即可继续。
2. 在安卓设备安装 `TabletDisplay-Android-12.12.apk`。
3. 选择网络连接方式。无线连接时，在 Windows 开启移动热点，让手机或平板加入该热点，然后点「扫描网络上的设备」。有线连接时，用数据线连接电脑，在安卓系统开启「USB 共享网络」（无需开启 Windows 移动热点），稍候片刻待网络就绪，然后点「扫描 USB 设备」。若设备系统无此入口（如 MatePad），请改用无线热点。
4. 让安卓应用停在首页。在 Windows「屏幕扩展控制台」的「设备」页选择设备并点「连接」。首次请在安卓端确认，再把它显示的配对码输入电脑控制台。
5. 连接后可在设备卡调整桌面分辨率、桌面刷新率、串流帧率、声音和摄像头。摄像头组件默认未安装，可在设备卡点击「下载并安装摄像头组件」。安装完成后可直接开启摄像头。在「屏幕排列」页调整屏幕位置。

两端首页均提供「首次连接指引」。

两端都升级后，安卓首次接受控制台发起的连接时会保存该电脑的邀请凭据。已配对的设备升级后会确认一次，接下来的连接可直接在 Windows 点击「连接」。安卓应用需要停在首页。

有线连接可用支持「USB 共享网络」的安卓设备。用数据线连到电脑，在安卓系统打开「USB 共享网络」，让「屏幕扩展」停在首页，然后在 Windows 控制台点「扫描 USB 设备」。控制通道使用 USB 网卡时，设备卡显示「USB 已连接」。串流走 USB 网卡，无需 Windows 移动热点。真我 GT6 已完成有线独立副屏实测。若断开或重新插拔数据线，安卓系统通常会自动关闭「USB 共享网络」，重新插线后请再次确认开启该开关再扫描。只提供充电、文件传输或 USB 调试的设备暂不能走此方式（例如 MatePad BAH3-W59 无「USB 共享网络」入口，请使用无线连接）。

对于宽屏手机，安卓端可以选择「视频分辨率 → 原生全屏」，Windows 对应副屏可选「2200×1000 · 手机宽屏」。此组合在 GT6 上通过显示验证。


## 系统要求

| 系统 | 支持模式 |
| --- | --- |
| Windows 11 24H2 及更新版本，原生 x64 | 完整模式，声音跟随需要可用的 VB-CABLE |
| Windows 11 21H2–23H2，原生 x64 | 基础模式，关闭声音跟随和 VB-CABLE 自动安装 |
| Windows 10 2004–22H2（Build 19041 起，IddCx 1.5），原生 x64 | 基础模式，关闭声音跟随和 VB-CABLE 自动安装。移动热点可用性取决于网卡、驱动与系统策略 |
| Windows 10 1903/1909（Build 18362–19040），原生 x64 | 默认拦截，可用 `--allow-experimental-win10` 试用基础模式 |
| Build 低于 18362，或原生 x86、ARM64 | 不支持 |

虚拟摄像头仅支持 Windows 11 x64。Windows v0.4.3 对应安卓 12.13（326），支持隔离主路端口组 `48989/50989/52989`。

## 更新

Windows 控制台与 Android 扩展端（12.13 起）均支持应用内自动检查更新，默认优先读取个人项目站主源 `https://dl.xcbkyd.top/files/screen-extension/latest.json`，主源不可达时自动静默回退 GitHub Releases：

- **Windows 控制台**：启动后后台检查正式版，发现兼容新版时弹出托盘气泡与居中更新弹窗（显示版本、发布日期、更新说明，支持「立即更新 / 稍后提醒 / 忽略此版本」与实时下载进度条）；手动点击「检查正式版 / 手动检查内测版」可随时复查。下载并核验 `SHA-256` 与安装包签名后原地覆盖升级，串流期间自动延后至串流结束后点击「继续安装」，保留配对、配置和已安装的摄像头组件。
- **Android 扩展端（12.13+）**：在应用首页低频静默检查（每 12 小时一次，串流期间绝不弹窗），也支持点击首页右下角版本号或设置页「检查更新」手动触发。发现新版后弹出更新对话框（支持「立即更新 / 稍后再说 / 忽略此版本」），确认后应用内下载并强制核验 `SHA-256`，随后调起系统安装界面完成同签名覆盖升级（首次需按引导授权「允许来自此来源的应用」），保留配对记录与设置。12.12 及更早版本需先手动覆盖安装一次 12.13 后方可享受后续自动弹窗更新。

正式版清单与文件布局（先上传 `/files/screen-extension/<version>/` 目录内的 `TabletDisplay-Setup.exe`、`TabletDisplay-Android-<ver>.apk`、`SHA256SUMS.txt`，再更新 `latest.json`）：

```json
{
  "schemaVersion": 1,
  "version": "v0.4.3",
  "publishedAt": "2026-12-15T00:00:00Z",
  "notes": "更新说明",
  "windows": { "asset": "TabletDisplay-Setup.exe", "sha256": "<64位十六进制>" },
  "android": { "versionName": "12.13", "versionCode": 326, "asset": "TabletDisplay-Android-12.13.apk", "sha256": "<64位十六进制>" }
}
```

Windows 正式发行使用稳定的语义化版本标签，如 `v0.4.3`，附带 `TabletDisplay-Setup.exe` 或 `TabletDisplay-Setup-win-x64.exe`、`TabletDisplay-Android-12.13.apk` 以及同一发行的 `SHA256SUMS.txt`。发版前将 `AppVersion.cs` 与 `tablet-client/app/build.gradle` 调整为对应版本，再分别构建双端安装包。

## 卸载和反馈

在 Windows「已安装的应用」中选择「屏幕扩展」→「卸载」，或直接双击安装目录（默认为 `C:\Program Files\TabletDisplay\`）内的 `卸载屏幕扩展.exe`。确认后将执行彻底卸载，清理本产品程序、服务、配置、日志、缓存、配对及独占驱动，并自动保护既有第三方软件与未知文件。请提前备份需保留的配对或配置。详见[安装、卸载与旧原型升级说明](installer/README.md)。

在控制台点击「预览脱敏反馈」，检查系统版本、构建版本、最近一次请求的错误阶段及原因，再点「一键复制反馈」。复制和导出都只在本机完成。

## 构建

克隆仓库后运行 `git submodule update --init --recursive`，获取安卓串流组件的固定版本。

- Windows 安装包需要 Windows PowerShell 5.1和 .NET Framework 的 C# 编译器。运行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\installer\Build-Setup.ps1 -Destination .\TabletDisplay-Setup.exe -LiveHostRuntime <已验证的 Sunshine 运行时目录>`。脚本编译控制台，并下载及验证固定版本的主程序依赖。自定义 Sunshine 运行时的固定源码、补丁和构建参数见 [源码说明](installer/live-audio-host/source/SOURCE-NOTICE.md)。
- Android 需要 JDK 17、Android SDK 和 `tablet-client/app/build.gradle` 指定的 NDK。运行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build-AndroidRelease.ps1 -Destination .\TabletDisplay-Android-12.12.apk`。首次构建会为当前 Windows 用户生成本地签名密钥。覆盖更新需要沿用原有签名。

## 验证范围

- 已在 Windows 11 与 MatePad、GT6 上验证热点扫描、配对、双独立副屏、按设备断开、单路复制后切回扩展，以及手机宽屏。
- 双副屏的独立停用依赖主机提供两条可单独管理的虚拟显示路径。全新安装如果两块副屏共用一个 MTT 适配器，Windows 可能仍列出已停用的逻辑目标。完整双路冷安装、双设备同时从复制恢复扩展仍待验证。
- 桌面控制台是已验收的连接入口。直接从安卓端点主机的流程尚无独立副屏准备检查。
- 独立构建摄像头组件需要 .NET 8 SDK。运行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\installer\Build-VirtualCameraAddon.ps1 -Destination .\out\camera`，生成 `TabletDisplay-VirtualCamera-win-x64.zip` 和 `SHA256SUMS.txt`。控制台从项目的 GitHub 正式发行版读取这对附件，按包内清单选择兼容版本。若同一发行版同时提供其他安装包，将各附件的 SHA-256 条目合并到同一份校验清单。
- 虚拟摄像头第三方许可和依赖版本见 [第三方组件](installer/ThirdParty.md)。Android 源码基于 Moonlight Android，许可见 [GPL-3.0](tablet-client/LICENSE.txt)。


控制台可导出脱敏诊断，也可点击「上传诊断反馈」查看本次完整请求及大小。说明与联系方式可选，查看并确认上传后会显示有效期 30 天的反馈码。服务不可用时可在本机导出 JSON。

## 内测版获取与回退

已安装 v0.4.0 的用户若要参加内测，从个人项目站的内测链接主动下载安装。v0.4.0 的内置「检查更新」只查询 GitHub Release 渠道，只接受正式版本。内测包使用版本号 v0.4.1-beta.1，沿用原版 Android 12.11 APK 和虚拟摄像头组件。

内测控制台启动后仍检查正式版。展开更新状态，点击「手动检查内测版」可读取内测渠道。当前版本和发行渠道会显示在更新区。正式 v0.4.1 发布后可直接通过「检查正式版」覆盖升级。需要提前回退时，结束串流并手动运行原 v0.4.0 安装包覆盖安装。

个人项目站在 `/files/screen-extension/beta.json` 发布 UTF-8 JSON 清单。客户端从同一站点的 `/files/screen-extension/<version>/` 读取 `TabletDisplay-Setup.exe` 和 `SHA256SUMS.txt`。先上传版本目录，再更新清单。二进制使用固定版本路径，清单使用重新验证缓存。个人项目站的安全头规则可保持原样。

```json
{
  "schemaVersion": 1,
  "version": "v0.4.1-beta.1",
  "publishedAt": "2026-12-04T05:30:00Z",
  "notes": "修复共享显示源时的目标识别和恢复行为，增强捕获诊断。"
}
```

上架时将 `publishedAt` 替换为实际发布时间。若同步到 GitHub，发布标签保持 `v0.4.1-beta.1`，勾选 Pre-release，并保留已有正式版本和正式下载入口。站点只在主动访问的内测链接展示该安装包。
