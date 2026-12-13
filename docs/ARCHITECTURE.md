# 屏幕扩展 · 架构说明（ARCHITECTURE）

> 最后更新：2026-12-13
> **先看这一点**：本工作区 `F:/Workspace/Apps/TabletDisplayLauncher` 的 `main` 停在 `5577525`（v0.2.0 线）并带有未提交的麦克风/有线引导改动；v0.3.0 起的声音跟随、独立宿主、在线更新等代码只在 `origin/main`（当前 v0.4.1，`a81612c`）。下文用「0.4 线」与「本地/0.2 线」区分，读代码前先 `git log --oneline -1` 确认自己在哪条线上。

## 技术栈

- **Windows 控制台**：C#（.NET Framework 4.x，`csc.exe` 直接编译，无 csproj/MsBuild 工程）+ WinForms 托盘 + `HttpListener` 本地 HTTP 服务；前端是单文件 `ControlPanel.html`（内嵌 JS/CSS，轮询/SSE 读 `/state`）。
- **自动化脚本**：Windows PowerShell 5.1（启动、虚拟屏启停、安装/卸载、依赖下载校验）。
- **串流宿主**：Sunshine（GPL-3.0）。0.2 线随安装包部署上游 MSI，主路 47989、第二路 49989；0.4 线改为专属 `TabletDisplayHostService` + 固定提交 `cae70da` 的定制 Sunshine，端口组 `48989/50989/52989`，可与电脑上已有 Sunshine 共存。
- **安卓客户端**：Moonlight Android 分支（`com.tabletdisplay.viewer`），Java/Gradle，`compileSdk 34`、NDK `23.2.8568313`、JDK 17；串流核心子模块 `moonlight-common-c`。
- **虚拟显示**：MTT Virtual Display Driver（`MttVDD.inf`，MIT，SignPath 签名），每路副屏对应一条可单独启停的虚拟显示路径。
- **虚拟摄像头**：基于 VCamNetSample 的 COM 组件（.NET 8，Host/Source 两个程序集），默认不随主包安装。
- **虚拟声卡**：VB-Audio VB-CABLE Driver Pack 45（WHQL 签名），仅 Win11 24H2+ 的声音跟随使用。
- **设备麦克风（未合入正式版）**：`device-microphone/` 下 .NET 8 传输/仲裁/WASAPI 播放器 + 定制 Sunshine 补丁，走配对 TLS 的独立上行。

## 目录结构

| 路径 | 说明 |
| --- | --- |
| `CameraPreview.cs` | 控制台宿主：WinForms 主程序、TCP 控制/摄像头回传、桌面启动状态、托盘与本地服务生命周期 |
| `ControlPanel.cs` / `ControlPanel.html` | 本地控制面板：HTTP 路由、设备/屏幕/音量/摄像头状态、前端页面 |
| `NearbyDevices.cs` | UDP 设备发现、USB/热点网卡判定、邀请与重连前置校验 |
| `DisplayPaths.cs` / `ScreenArrangement.cs` / `MonitorProbe.cs` | 显示拓扑、虚拟屏绑定、屏幕排列与位置保持 |
| `Start-SecondDisplay.ps1` | 第二路串流：独立配置、证书、端口 49989、虚拟屏启停与空闲回收 |
| `launch.ps1` / `launch.cmd` | 启动入口：网络/热点、宿主健康、虚拟屏准备，`--launch`/`-PanelReady` 等模式 |
| `installer/` | `Setup.cs`（自解压外壳）、`Install.ps1`（安装/升级/卸载）、`Build-Setup.ps1`、`Stage-Dependencies.ps1`、驱动/声卡/摄像头相关脚本 |
| `virtual-camera/` | 虚拟摄像头 COM 组件源码（Host/Source） |
| `tablet-client/` | 安卓客户端（Moonlight 分支、Gradle 工程、`moonlight-common-c` 子模块） |
| `device-microphone/` | 未合入的设备麦克风原型（传输、宿主、Sunshine 补丁、测试） |
| `handoff/` | 历次交接与验收记录，事实来源之一，不是用户文档 |
| `stage1/`、`stage2a/`、`stage2b/` | 0.3/0.4 线的隔离回归与检查脚本（只在 `origin/main`） |

## 核心数据流（0.4 线）

1. **启动**：桌面快捷方式 → `CameraPreview.exe --launch` → `launch.ps1` 做网络/宿主/显示预检 → 本地面板 `http://127.0.0.1:47998/?key=<token>`，托盘驻留。
2. **发现**：UDP 47995 广播/单播探测；USB 共享网络时按 USB/RNDIS/CDC NCM 网卡定向扫描；扫描结果只进控制台内存。
3. **配对/重连**：控制台向设备 TCP 47996 发邀请 → 安卓端确认并显示配对码 → 控制台输入完成配对（配对凭据保存在两端）；已配对设备走签名挑战 + 已配对 TLS 免确认重连。
4. **串流**：主路由宿主服务直接提供；第二路由 `Start-SecondDisplay.ps1` 启动独立实例（独立证书/状态/配置/日志）。每路串流在 `sunshine.conf` 写入 `output_name` 指向本次虚拟屏，退出时停用该路虚拟屏。
5. **显示**：`DisplayPaths`/`MonitorProbe` 枚举与绑定虚拟显示，`ScreenArrangement` 调整排列；虚拟屏启停通过安装时注册的计划任务/辅助程序完成。
6. **声音跟随**：`AudioFollowDisplay.cs` 监听窗口跨屏事件，按应用（EXE/PID 音频会话）调用 Windows `AudioPolicyConfig` 路由到 VB-CABLE；`LiveAudioHostClient.cs` 通过本机 TLS 通知宿主切换音源；切回/关闭/掉线时恢复原端点，不调用全局 `ClearAll`。
7. **摄像头**：安卓端回传画面 → 控制台侧虚拟摄像头 COM 组件；默认未安装时控制台显示「下载并安装摄像头组件」，装后按归属标记卸载。
8. **更新/诊断**：`ReleaseUpdateManager.cs` 查 GitHub Releases（正式）与个人站清单（内测），比对版本、下载 `SHA256SUMS.txt` 校验；`DiagnosticReport.cs`/`DiagnosticUploader.cs` 生成脱敏 JSON、预览后手动上传。
9. **安装**：`TabletDisplay-Setup.exe` 内嵌 `payload.zip`，解包到 `%TEMP%` 后调用 `Install.ps1`；`--extract` 只解包，`--uninstall` 走标准卸载，退出码 `0` 成功、`10` 需装第二路组件、`11` 覆盖升级完成。

## 关键端口（本地/0.2 线实测值，0.4 线主路换成 48989 组）

| 端口 | 用途 |
| --- | --- |
| UDP 47995 | 设备发现 |
| TCP 47996 | 控制台伴生通道（`CameraPreview.exe`） |
| TCP 47997 | 本机摄像头帧回环 |
| TCP 47998 | 控制面板 HTTP（仅 127.0.0.1） |
| 47984/47989 | Sunshine HTTPS/HTTP（0.4 线为 48989 组） |
| 47998–48000 UDP | 串流视频/音频 |
| 49989/49998/49990 | 第二路串流与面板 |
| TCP 48030 | 麦克风上行（仅麦克风分支） |

## 构建与打包

- **Windows 安装包**：`installer/Build-Setup.ps1 -Destination <exe>`。`Stage-Dependencies.ps1` 下载并校验固定版本依赖（Sunshine MSI、MttVDD zip、VB-CABLE、.NET 8 Desktop Runtime），`csc.exe` 编译控制台，`dotnet` 编译麦克风宿主与虚拟摄像头，打 `payload.zip` 后编译 `Setup.cs`。0.4 线用 `-LiveHostRuntime` 传入已验证的定制 Sunshine 运行时。
- **安卓正式包**：`Build-AndroidRelease.ps1 -Destination <apk>` → `gradlew :app:assembleNonRootRelease` → `apksigner` 签名 → `zipalign` 校验。首次构建在 `%LOCALAPPDATA%\TabletDisplaySigning` 生成密钥，口令用 DPAPI 保护；**覆盖升级必须同签名**，否则丢配对和数据。
- **发布**：改 `AppVersion.cs`（0.4 线）→ 出 Windows/安卓/摄像头组件/`SHA256SUMS.txt` → 用户人工实测确认后才建 tag、上传 Release。

## 已知的坑与限制

- **本地工作区与远端分叉**：`main` 落后 16 个提交，24 个文件已改、多个未跟踪文件；`git diff --check` 有约 310 行空白/换行告警。不要随手 `reset`/`checkout`，先核对 `handoff/` 与分支。
- **未签名安装包**：Windows Defender/SmartScreen 可能拦截；无 Authenticode。驱动签名是另一套（MttVDD 由 SignPath 签、VB-CABLE 为 WHQL）。
- **声音跟随平台锁**：必须 Win11 24H2（Build 26100）+ 可用 VB-CABLE；Windows 只对**新建**音频流生效，第三方应用不重建流时不迁移，需依赖其自身重开机制。
- **双路显示**：两条副屏要两条可独立管理的虚拟显示路径；共用同一 MTT 适配器时 Windows 可能残留已停用的逻辑目标；计划任务指向失效设备实例会报 `1167`，导致启停等待。
- **音频端点安全**：安装/卸载 VB-CABLE 前后必须保存并还原系统默认播放/录音设备；禁止 `ClearAll`；只移除归属凭证匹配的自己装的驱动。
- **覆盖升级兼容**：安装器会校验目标目录核心文件；旧原型缺文件会中止升级。卸载必须保留 `pairing-secret`、`sunshine.conf`、用户文件，只清本应用白名单。
- **中文路径/编码**：历史上 `WScript.Shell` 在非中文系统读回中文快捷方式为空，已改用 UTF-16 `IShellLinkW`；PowerShell 与 C# 需保持 UTF-8 读写。
- **构建依赖**：本地 `README.md` 仍写「只需 PS 5.1 + .NET Framework 编译器」，但当前 `Build-Setup.ps1` 还会调 `dotnet` 编译麦克风宿主/摄像头，需 .NET 8 SDK；README 尚未同步。
- **仓库内容**：`tablet-client` 含 Moonlight 上游代码与 GPL-3.0；Sunshine 定制部分需随包提供对应源码与补丁（`installer/live-audio-host/source/`），发版不能漏。
- **本机路径硬编码**：`launch.ps1`/`ControlPanel.cs`/`Start-SecondDisplay.ps1` 在非托管模式下仍引用 `D:\APP\chuanliu\...` 的旧开发路径，只对开发机有效。

## 待确认

- 0.4 线 `installer/live-audio-host/source/SOURCE-NOTICE.md` 中的构建参数是否与当前二进制完全一致（发版合规需要逐项复核）。
- v0.4.2 热修与 feedback-v042 整改的代码基线不同（前者在 `D:/Temp` 隔离目录，后者在 `XIA020/feedback-v042`），最终以哪条为准合并。
- 正式版是否补商业代码签名，以及签名后的 SmartScreen 体验是否重测。
