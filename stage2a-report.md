# 屏幕扩展阶段 2A 验收报告

2026-11-29，Windows x64 本机隔离工作区 `D:/Temp/screen-extension-next-dev`。分支 `next/stage2a-optional-camera`，阶段 1 基线 `13f78cf`。工单 `task_88281fe7c054`，派发 `ctx_0a2a3e6b5ffd`，工单会话 `orca_session_id:b0a58c96-e72d-40b3-aa1b-aa835876013c`。正式发行版发布尚待授权。

## 实构产物

| 产物 | 字节数 | SHA-256 |
| --- | ---: | --- |
| 阶段 1 默认安装包 | 146,249,216 | 同机以 `13f78cf` 构建 |
| 阶段 2A 默认安装包 | 84,837,888 | `9EE6D4BB60AEDE91B45A39E870C5328958ACD2D8DD75866B85DD5FACB8C7CBFE` |
| `TabletDisplay-VirtualCamera-win-x64.zip` | 3,229,718 | `8570E314B770B91334798C50DF9806AD03714DFB787A51D6CE4E76265D3C6DA9` |

两版使用相同的已校验 Sunshine 运行时和依赖缓存。默认安装包少 61,411,328 字节，缩小 **41.99%**。从阶段 2A 安装包实解出 `app/CameraPreview.exe` 和按需安装脚本，确认 `app/virtual-camera/` 和 `windowsdesktop-runtime-win-x64.exe` 均未进入载荷。独立组件由 .NET 8 SDK 8.0.301 构建，随包生成 `SHA256SUMS.txt`，并用 `Get-FileHash` 复核。默认主安装包用 .NET Framework 的 `csc.exe` 构建。显式 `Stage-Dependencies.ps1 -IncludeCameraRuntime` 实测通过原 SHA-512 和 Microsoft `.NET` 的 Authenticode 签名检查。

构建产物与日志位于被忽略的 `stage2a/artifacts/`。主要产物是 `TabletDisplay-Stage2A-Verified-Setup.exe`、`verified-payload/`、`addon/TabletDisplay-VirtualCamera-win-x64.zip` 及 `addon/SHA256SUMS.txt`。

## 改动清单

- `installer/Build-Setup.ps1` 与 `Stage-Dependencies.ps1` 将虚拟摄像头和 .NET 桌面运行时移至按需流程。`Build-VirtualCameraAddon.ps1` 生成包含 Host、Source、许可证、组件版本、兼容版本范围、架构和逐文件 SHA-256 的独立压缩包。
- `installer/CameraAddon.ps1`、`CameraDesktopRuntime.ps1` 与 `Install-VirtualCameraAddon.ps1` 负责隔离暂存、路径与内外层 SHA-256 检查、按需获取并验签 Microsoft 运行时、部署、注册和安装凭证。失败后回滚摄像头组件和注册。已经成功安装的共享 Microsoft 运行时由 Windows 管理。
- `installer/Install.ps1` 的托管和本地原型升级按文件更新控制台，保留既有摄像头目录和 COM 注册。主程序卸载兼容旧组件与按需安装，处理 COM 与归属凭证并保留配对和用户文件。
- `CameraAddonManager.cs` 从官方 GitHub 正式发行版发现匹配附件，对草稿和预发行版跳过，检查 HTTPS 来源与重定向，验证压缩包 SHA-256 和兼容清单后请求提权。仅离线测试通过内部注入访问 IPv4 回环。`CameraPreview.cs` 在就绪且收到首帧时启动摄像头宿主与本地帧监听器。受权本地 API 及设备卡显示状态与进度，按需安装成功后当前连接可直接开启摄像头。
- `stage2a/` 提供离线发行服务、实际控制台路由测试和 PowerShell 安装替身。阶段 1 的既有本地 `Check.ps1`、`Measure.ps1` 增加编译输入与引用，继续支持从阶段 1 基线运行。声音、冷热启动与屏幕排列的业务逻辑保持基线行为。

## 隔离回归

`stage2a/Check.ps1` 退出码 0，共 **51 条通过记录**。完整日志位于 `stage2a/artifacts/verified-check-results.txt`。

| 验收项 | 证据 |
| --- | --- |
| 构建与语法 | `csc.exe /warnaserror` 编译真实 `CameraPreview.exe`，0 错误 0 警告。10 个相关 PowerShell 脚本抽象语法树（AST）0 错误，页面内联脚本与发行替身通过 `node --check`。 |
| 默认状态与安全边界 | 真实控制台路由返回 `not-installed`，无令牌 GET 与 POST 均为 403。读取状态不触发安装。隔离全新安装保留控制台，无摄像头文件、运行时安装或 COM 注册记录。摄像头宿主仅由组件就绪且收到首帧的路径启动，验收前后本机进程清单一致。 |
| 按需安装 | 回环稳定发行返回真实 ZIP 与校验清单，受控重定向下载、SHA-256 验证、隔离部署与模拟 COM 注册成功。重复 POST 只执行一次安装，原管理器立即返回 `installed` 与 `addon`。归属凭证含版本、来源、哈希、归属和时间。 |
| 发布渠道及网络异常 | 草稿和预发行版的下载、校验地址均未访问。无正式附件、离线和接口 503 返回清晰的 `unavailable`。模拟 Windows 提权取消返回可重试的 `error`。 |
| 严格拒绝与清理 | 篡改 ZIP、缺失校验行、缺失校验附件及越界地址均拒绝。重新计算外层哈希也无法绕过包内逐文件校验。重解析目录被拒绝。注入注册失败后回滚模拟 COM 与暂存文件，外层下载目录清理通过。 |
| 旧组件与卸载 | 托管和本地原型两条隔离升级均逐文件哈希验证旧摄像头完整，COM 注册保持。按需安装后走主程序隔离卸载，注销记录、目录及凭证清理通过，`pairing-secret` 与用户配置逐字节保留。 |

| 阶段 1 复测 | 结果 |
| --- | --- |
| `stage1/Check.ps1` | 32 条通过。冷启动浏览器派发 4.28 ms，热启动 SSE 导航 0.49 ms，慢音频请求期间 `/state` 0.61 ms，7 次 HTTPS 请求复用 1 条 TLS 连接。 |
| `stage1/StartupFixture.ps1` | 退出码 0，虚拟屏阶段 1 ms，进程墙钟约 455 ms。 |
| `stage1/SyntaxAndShortcut.ps1` | 8 条通过，涵盖 PowerShell 和内联 JavaScript、实际快捷方式属性及清理边界。 |

阶段 1 三份日志分别位于 `stage2a/artifacts/stage1-check.txt`、`stage1-startup.txt`、`stage1-syntax.txt`。`git diff --check` 和暂存区检查均退出 0。

## 现场与后续

- F 盘主仓前后 Git 状态相同，已跟踪改动的二进制差异指纹均为 `cd2f7613df90b53577c1ad67c22260b0c1a4745c`。本机 `CameraPreview.exe` PID 4912、`sunshine.exe` PID 26932 与 `SunshineService` 宿主 PID 29816 的启动时间均早于工单，MatePad 原控制通道持续在线。VMware 未参与此次验收。
- 待干净 Windows 11 x64 虚拟机确认真实 UAC 同意与取消、从零下载及安装 .NET 运行时、64 位 COM 注册和注销，以及真实系统中安装失败后的回滚。真实运行时检查使用了现有 Microsoft 安装文件，隔离回归的 COM 无系统注册操作。
- 待使用 MatePad 或其他已配对设备验证活动串流期间安装后直接开启摄像头、切换前后摄像头、实时预览，以及三个声音模式和屏幕排列的实机回归。
- 待正式发行资产可访问后验证 GitHub 公网下载及重定向。目前已验证完整回环流程，正式资产尚未发布。实构安装包用于本地验收。
