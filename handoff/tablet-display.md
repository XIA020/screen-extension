# 屏幕扩展发布交接

- 分支为 `main`。最近验证环境为 Windows 11 x64、MatePad 和 GT6。根目录 README 提供安装、连接与构建步骤。
- 已验证两台设备在同一热点上分别使用独立副屏，单独断开 GT6 时 MatePad 串流继续。MatePad 已实测在活动串流中从复制切回扩展。GT6 使用 2200×1000 桌面、2780×1264 原生全屏串流，用户确认两侧黑边消失。
- 第二路启停保留已有屏幕位置。Windows 调整模式后先等待系统完成排列再校正。已用两台在线设备往返切换 1920×1080 和 2200×1000 验证位置。
- 后续重点是干净主机的双路安装、共用 MTT 适配器时的独立停用，以及两台设备同时在线时从复制恢复扩展。安卓直接点主机也需要单独验收。
- 两端运行配置和配对记录随设备本地保存。Android 正式签名密钥由发布者保管。调试、构建和安装包的生成规则见根目录 README。

## GitHub v0.1.0 测试版

- 已发布至私有仓库 XIA020/screen-extension，版本地址为 https://github.com/XIA020/screen-extension/releases/tag/v0.1.0 。发布提交为 `12a5a6b50ea9645f44fa46cfe4edb0952a3466a9`，分支为 `main`。
- Windows 和安卓 12.6（319）已从交付源码重新构建。三个发布附件均核对 GitHub 的大小和 SHA-256。Windows 安装包未签名，安卓继续使用原正式签名。
- Windows 快捷方式、托盘和安装程序统一使用相邻的蓝色主屏和青色副屏图标。旧原型已通过安装程序更新，控制台已重新启动并监听本地服务。
- 后续在干净的 Windows 11 x64 电脑验证两路安装和停用，以及两台设备在线时从复制恢复扩展。

## v0.2.0 候选版

- 2026 年 11 月 18 日，最近工作设备为当前 Windows 台式机。候选分支为 `next/wired-reconnect`，Windows 安装包、正式签名的安卓 12.7（320）和 SHA-256 位于 `D:/TabletDisplayTest/NextVersion-0.2.0`。候选版尚未发布，公开下载库不引用此构建。
- 正式配对后，安卓在首次手动确认新版邀请并成功走已配对 TLS 后记住电脑的邀请公钥。重连需验证签名和一次性挑战，并用已配对的 Sunshine 证书建立 TLS。已有配对升级后只需额外确认一次，现有旧协议仍弹确认框。安卓需停在应用首页。
- 控制台「扫描 USB 设备」会寻找支持 USB 共享网络的网卡，同一条网卡发送邀请并承载串流。Windows 没有可用热点时仍可打开控制台。目前 MatePad 连接数据线后只观察到 MTP、ADB 等功能和无线接口，未出现 USB 网络接口。需找支持 USB 共享网络的设备做真机验收，并测量延迟。
- 两端构建、安卓签名和控制台安装通过，已核对挑战值篡改时签名失败、同用户的签名密钥可复用、缺少 USB 网卡时能给出引导。MatePad 待解锁及确认覆盖安装，自动重连仍待真机验收。

- MatePad 12.7（320）已通过 ADB 非流式覆盖安装，沿用旧配对。已在 Windows 控制台邀请并在平板确认一次，进入独立副屏后从控制台断开。保留同一设备卡并再次从控制台点击「连接」，期间未触碰平板，Android 从 PcView 进入 Game，控制台确认同一设备以扩展模式在线。验收结束时保留该串流。USB 网络串流仍待支持 USB 共享网络的设备实测。

- GT6 已通过 USB 共享网络实测。控制台经 USB 扫描并邀请，手机确认出画面。Windows 识别 Remote NDIS，GT6 的控制连接和到设备的路由均走该接口，三秒内该接口发送约 1 MiB。第二路串流日志确认已连接并捕获 2200×1000。MatePad 第一块副屏同时沿用热点并继续在线，两路都为独立扩展。
- 新候选 Windows 安装包增加「USB 已连接」状态，依据实际控制通道所在网卡判定，构建和包内检查已完成。验收时保留两台串流，未重启本机控制台来应用状态文字。延迟尚无同设备、同配置的端到端对照数据。MatePad 本身仍未提供 USB 网卡，当前有线方案在 GT6 上验证。

### 发布前检查

- Windows 设备页增加首次连接指引，无连接时展开，有连接时可按需展开。浏览器检查了空闲与 USB 已连接两种页面状态。安卓 12.8（321）帮助入口改为离线指引，等待连接时也提供文字按钮。修复横屏布局遗漏后，已在 MatePad 的横、竖屏实际打开教程并核对热点、USB 与配对步骤。
- 正常管理安装新增保留配置的覆盖更新路径。已检查 Windows 安装包内容及替换逻辑，真实本机原型升级、安卓同签名覆盖安装通过。全新 Windows 安装仍有验证缺口，隔离 VirtualBox 测试机启动时报 0x80004005，备用 VMware 环境已装旧原型且 Windows 评估授权到期。
- 修复立即重连时旧串流端口未释放便分配其他副屏的问题，保留设备原配对通道，并在新版监听器刚恢复时再验证签名能力。已模拟迟启的新版与只支持旧协议的设备。MatePad 升级保留配对，连续三轮从电脑立即重连均无需确认，且保留第一副屏位置和通道。最终安装包与校验清单位于 `D:/TabletDisplayTest/Release-0.2.0/verified`。
- 视频由用户在另一个对话继续，使用 Remotion 动画和实机演示，计划在抖音发布。可复用已验证的热点、USB、免确认重连，以及 MatePad 与 GT6 独立副屏这四点；有线与无线延迟尚无实测对照。

### v0.2.0 发布完成

- 2026 年 11 月 19 日，Windows 台式机完成 GitHub 私有仓库预发布。发布页 https://github.com/XIA020/screen-extension/releases/tag/v0.2.0 ，标签指向 bc77c7cf3d9de0cfbfeb46ec1868d6229cf5ffde。发布附件包含 Windows 安装包、安卓 12.8 APK、项目源码与 SHA-256 清单，四项均与本地核对一致。
- 最新桌面安装包位于「屏幕扩展」文件夹。候选原件位于 D:/TabletDisplayTest/Release-0.2.0/verified。MatePad 已实际测试横竖屏教程及连续三轮免确认重连，GT6 有线串流和 MatePad 无线串流曾同时通过。全新 Windows 双路安装仍待实机验证。
- 视频工作由用户在另一个对话使用 Remotion 继续，可引用该预发布版本和上述真机测试结果。

## 阶段 2A 摄像头按需安装

- 2026-11-29，Windows 台式机，隔离分支 next/stage2a-optional-camera。默认安装包、独立摄像头包和离线回归已通过。工单 task_88281fe7c054，派发 ctx_0a2a3e6b5ffd。构建哈希、日志和续接步骤见根目录 stage2a-report.md。下一步是在授权后的干净 Windows 11 虚拟机完成 UAC、运行时、COM 及活动串流验收。

### 阶段 2B 正式版更新

- Windows 11 x64，本地隔离分支 `next/stage2b-release-updater`，阶段 2A 基线 `abbe03a`。Task `task_44d1b59282da`，Dispatch `ctx_42527b67cc9a`。
- Windows 0.3.0 安装包、校验清单及日志在 `stage2b/artifacts/verified/`。完整测试与实机后续范围见 [阶段 2B 验收报告](../stage2b-report.md)。
- 下一步在独立 Windows 11 x64 主机或虚拟机验收真实 UAC、双设备结束串流后覆盖安装及重新配对连接。发版前确认官方 GitHub 正式版对客户端可见。现场环境继续使用原运行版本。

## 2026-12-02 屏幕扩展 0.4 阶段 1（P0）

- 隔离分支 `XIA020/screen-ext-v04-opt`。本机 Windows 11 专业版 x64 Build 26100，系统区域 `zh-CN`。Orca `run_769cf5e00045`、`task_8ead3e4a0884`、`ctx_7a2e33198121`。
- Windows PowerShell 5.1 与 C# 统一 UTF-8 无 BOM 流编码，启动命令用 Unicode 编码参数，重定向信息流避免 CLIXML（命令行 XML）混入错误流。系统命令使用退出码与 MSI 本身日志。`sunshine.conf` 原子替换，严格 UTF-8 优先，兼容 BOM、可识别的无 BOM UTF-16 和本机 ANSI，迁移时保留原字节的时间戳备份。升级能重建指向旧启动器或当前控制台的异常快捷方式，并保留其他目标的链接。
- `installer/Install.ps1 -PreflightOnly` 输出结构化 JSON 和退出码。实际 Setup 在写入安装状态前展示判定。外壳改为 AnyCPU（任意 CPU）以便受支持的 Windows 运行时在 x86、ARM64 上呈现拒装原因，桌面程序与驱动载荷仍为 x64。兼容门槛及声音跟随分级见 `installer/Preflight.ps1`。本机干跑确认原生架构、版本、GPU、当前账号、正在运行的串流服务及占用端口，非提权会话返回 1。
- 控制台按钮「导出脱敏诊断」下载 UTF-8 JSON。GPU 只导出型号对应的 PCI 厂商与设备 ID。显示路径使用报告内序号，日志导出固定事件及编码结果，下载入口复用本机页面访问密钥与来源校验。
- 验证命令均从隔离工作树执行。新增 `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File stage1/Check-P0.ps1` 23 项，`stage1/SyntaxAndShortcut.ps1` 11 项，`stage1/Check.ps1` 46 项。既有并发时序用例在与构建并行的复跑中曾偶发失败，独立复跑通过。另用 `stage2b/Check.ps1 -Setup <安装包> -OldPanel <0.2.0替身>` 验证诊断 HTTP、AnyCPU 安装包校验、覆盖升级和更新保护。
- 完整构建命令 `installer/Build-Setup.ps1 -Destination stage1/artifacts/TabletDisplay-P0.exe -LiveHostRuntime stage1/artifacts/p0-reference/app/live-audio-host -Cache stage1/artifacts/p0-cache`。构建用从本机已有 0.3.0 安装包仅读取资源提取的定制宿主、MSI、VB-CABLE，VDD 压缩包经构建脚本校验后进入隔离缓存。安装包留在工作树忽略目录供阶段 2 使用。
- VMware Workstation 26.0.1 有已登记的 x64 Win11 客机 `D:/TabletDisplayTest/VMware-Windows11/Windows11.vmx`，配套磁盘和两个快照存在，需核对快照纯净程度及评估授权。VirtualBox 7.2.22 已安装，Win11 登记指向的 .vbox 已缺失。Hyper-V 仅管理工具启用，核心平台及 VMMS 未启用，Windows Sandbox 未启用。已查目录与登记中未找到 Win10 镜像，未启动或修改任何 VM。
- 阶段 2 先用获准的隔离 Win11 快照验证干净安装/卸载、现有 Sunshine 共存、混合 DPI、休眠唤醒，以及英文系统和实际 OneDrive 重定向/跨账户 UAC。无 BOM 的历史 ANSI 用当前系统代码页推断，跨区域迁移可能需要从原始备份按原代码页恢复。阶段 3 在准备独立 Win10 x64 镜像后再评估驱动与功能门槛。

## 2026-12-02 屏幕扩展 0.4 阶段 2（P1 与 Win10 代码准备）

- 分支 `XIA020/screen-ext-v04-opt`，基线 `62e3ad10e160`，工单 `run_769cf5e00045`、`task_586f26cd4ce3`、`ctx_dfc1a02b61a6`。本机 Windows 11 专业版 x64 Build 26100。
- 独立服务 `TabletDisplayHostService` 从 `%ProgramFiles%\TabletDisplay\live-audio-host` 启动自带便携 Sunshine。在活动控制台会话监督子进程，主路配置、证书、配对状态、日志位于宿主自己的 `config`。包内及安装流程均移除上游 MSI。上游包装器把原服务名和共享临时日志写死，产品服务仅复用其进程终止辅助参数。源码依据 https://github.com/SunshineStream/Sunshine/blob/cae70da9f71595aa07e7948b11175bb2f5134787/tools/sunshinesvc.cpp
- 主路端口基址依次为 `48989/50989/52989`，同组副路为基址加 100，伴随 TCP、摄像头回传本地端口及浏览器本地端口分别加 7、8、9。体检按 TCP 和 UDP 实际覆盖范围检测整组，既有产品升级优先保留可用组。其他 Sunshine 的 47989 不再阻断。移动端同步接受新组，历史安卓包的连接邀请和伴随通道需用新客户端复验。
- 旧受管安装以服务路径、配对标记与管理配置联合核验。先保留原配置、身份资产与服务记录，再启动新服务并核对本机监听归属，随后删除已停止的旧受管服务。失败恢复旧服务，可显式 `--rollback-managed-host`。卸载按专属服务、程序、计划任务与规则证据清理，保留可恢复的用户配对、配置及共享显示驱动。
- 控制台采用每显示器 DPI 感知 v2（PerMonitorV2），窗口归属以物理像素交叠计算。电源恢复与显示变化经防抖重枚举，按已知虚拟目标恢复并重新核验音频绑定。诊断增加显示适配器 LUID、脱敏 PCI 型号、编码器与回退、隔离和降级级别。
- Win11 24H2+ 完整，21H2–23H2 基础。Win10 1903+ x64 默认拦截，`--allow-experimental-win10` 对应安装脚本 `-AllowExperimentalWin10`，仅基础模式，关闭 VB-CABLE 自动部署和声音跟随，体检报告 IddCx 和热点限制。
- VMware Win11 客机未运行，`vmrun listSnapshots` 返回 `Before_StatusBarTimer_v1.1.1_2026-11-15` 与 `AudioFollow-BeforeLegacyValidation`。虚拟机为 EFI、硬件版本 21、4 vCPU、6144 MB、NAT。两个快照的纯净程度、客机授权、VMware Tools/自动化登录尚未确认。断网测试需后续在授权的隔离快照中断开网卡，宿主生产环境继续保持原状态。
- 完整 Windows 构建复用 `stage1/artifacts/p0-reference/app/live-audio-host` 与 `p0-cache`，目标 `stage1/artifacts/TabletDisplay-P1-final.exe`。阶段 2 验证入口 `stage1/Check-P1.ps1 -Setup <安装包>`，历史回归入口见 P0 小节。既有声音跟随时序用例使用独立模拟路由日志，消除复跑时旧状态干扰，连续三次完整通过。

## 2026-12-02 屏幕扩展 0.4 阶段 2C（实机缺陷闭环与 VMware Win11 断网全绿复验）

- 分支 `XIA020/screen-ext-v04-opt`，修复提交 `9c7edc5ec127`（未 push），工单 `task_4b585c34e0ab`、`ctx_25a131383b7a`。
- 闭环修复阶段 2B 实机定位的全部缺陷，并补充无声卡主机虚拟声卡检测容错：
  1. `TextFiles.ps1` 的 `Read-TabletText` 改用 `FileStream(..., FileMode.Open, FileAccess.Read, FileShare.ReadWrite -bor FileShare.Delete)` 复制至 `MemoryStream` 读取并释放句柄，彻底解决运行中 `sunshine.log` 文件共享锁冲突导致安装 100% 回滚的 P0 缺陷；`installer/ProductHost.ps1` 轮询 `Find-DisplayId` 增加瞬态 `IOException` 捕获重试。
  2. `installer/Install.ps1` 的 `Remove-CapturePayload` 按通配符彻底清理 `sunshine.log`、`sunshine.log.*` 及 `service.log*`，同时完整保留 `credentials/*`、`sunshine_state.json`、`apps.json`。
  3. `installer/Install.ps1` 增加首次安装（安装前无 `managed.json` 且无旧安装目录）在写入卸载注册表前失败回滚的孤儿目录安全清理。
  4. `installer/VBCableOneClick.ps1` 的 `Get-CableDevices` 对无声卡主机 `Get-PnpDevice -Class Media -PresentOnly` 抛出的 `ObjectNotFound` 容错返回空集合，使其按设计返回 `12`（核心就绪、跳过 VB-CABLE）而非误报 `21`（事务未完成）。
  5. `stage1/Check-P1.ps1` 新增 4 项回归测试覆盖写锁读日志、轮转日志清理及首次安装回滚清理孤儿目录。
- 重编整包 `stage1/artifacts/TabletDisplay-P1-final.exe`：`51,821,056` 字节，SHA-256 `795AB50EE195A8E9C161E9FA96D163D41B2FE78CD97E70BC916546930B599F4D`，全部 C# 目标 `/warnaserror` 0 错误 0 警告；全量 5 套自动化回归 200 / 200 PASS（`Check-P1` 30、`Check-P0` 23、`SyntaxAndShortcut` 11、`stage1/Check` 46、`stage2b/Check` 90）。
- VMware Win11 24H2（`en-US`，`ACP 1252`，无声卡，严格断网）基于快照 `Before_StatusBarTimer_v1.1.1_2026-11-15` 清零旧原型及 MttVDD 后完成用例 A / B / C 全绿复验：
  - 用例 A：核心安装无回滚（无声卡按设计返回 `12`），`TabletDisplayHostService` 保持 `Running`，`sunshine.exe` 运行于 `C:\Program Files\TabletDisplay\live-audio-host` 并监听隔离端口 `48984/48989/48990/49010`，`sunshine.conf` UTF-8 无 BOM 且写入真实 `output_name`，`managed.json`/5 条防火墙规则/2 条计划任务/卸载注册表/桌面中文快捷方式「屏幕扩展控制台.lnk」（Unicode `IShellLinkW` 核验目标/参数/图标完整）全部落盘；控制台隔离端口 `48998` 返回 HTTP 200 UTF-8 中文页及完整脱敏诊断 JSON。
  - 用例 B：外部 `SunshineService` + 外部 `sunshine.conf` + `TCP 47989` 并存下完整重装，产品服务以 `isolationMode=coexist` 持续运行于 `48989` 组，外部服务、配置（SHA-256 不变）与 `47989` 监听 100% 完好。
  - 用例 C：经卸载注册表 `QuietUninstallString` 完成暂存自复制卸载（退出码 `0`），服务、防火墙、计划任务、桌面快捷方式、卸载注册表及全部 `sunshine.log*` / `service.log*` 彻底清零，可恢复配对资产与外部 Sunshine 100% 保留。
- 复验完整报告与回收证据位于 `D:\Temp\vm-win11-p1-reverify\report.md`。测完已强制关机并字节级还原至原始快照 `Before_StatusBarTimer_v1.1.1_2026-11-15`（`vmrun list` 0 台运行，2 个原始快照完整无损，`Windows11.vmx` SHA-256 与测前完全一致）。

## 2026-12-03 屏幕扩展 v0.4.0 候选版

- 本机 Windows 台式机，隔离分支 XIA020/screen-ext-v04-opt，工单 task_24e35c55090d，派发 ctx_af28919edc39。用 git merge-tree --write-tree main HEAD 对本地 main（557752580daf）预检，代码提交可无冲突合入。
- 原生 x64 Windows 10 2004–22H2（Build 19041 起，IddCx 1.5）与 Windows 11 21H2–23H2 默认支持基础模式。关闭声音跟随和 VB-CABLE 自动安装，Windows 10 移动热点取决于网卡、驱动和策略。Windows 11 24H2 起提供完整模式，声音跟随需要可用的 VB-CABLE。
- Build 18362–19040 默认拦截，可用 --allow-experimental-win10 试用。更早的版本及原生 x86、ARM64 均拦截。虚拟摄像头继续要求 Windows 11 x64。
- 首次安装 MttVDD，若 Windows 安全中心显示发布者 SignPath Foundation，点击「安装」继续。安装器不会写入受信任发布者证书库。
- Windows 0.4.0 搭配安卓 12.11（324），主路端口组 48989/50989/52989。候选产物和离线验收日志位于 stage1/artifacts/release-v0.4.0/。正式发布前核查候选包与清单，安卓覆盖更新须与上一个正式包签名一致。


## 2026-12-04 屏幕扩展 v0.4.1-beta.1

- 本机 Windows 台式机，分支 `XIA020/tri-screen-clone-lag`，基线 `2edfb153fec8`。工单 `task_d9c304021497`，派发 `ctx_c9a7aff3d29d`，会话 `orca_session_id:364748f2-94ab-401a-b7dc-d89828343299`。
- CCD 目标以适配器 LUID 与目标 ID 对齐，历史设备路径作为兼容引用。共享桌面源和虚拟克隆组按目标保留。活动受管会话在休眠恢复或检测到驱动目标先不可用再恢复时尝试补挂。Windows 普通切屏及复制优先保留用户当前布局。
- 正式更新仍走 GitHub，内测需要主动打开个人项目站链接或在内测控制台手动检查。静态清单、对象路径和回退步骤见 README。旧版 Android 12.11 APK、虚拟摄像头 0.2.0 继续适用。
- 本工单只执行离线验证。安装包、SHA-256、版本信息与离线验证日志放在 `stage1/artifacts/release-v0.4.1-beta.1/`。下一步由主会话验收实机多屏、睡眠唤醒及两台设备并行串流后，再按授权上架内测。普通 v0.4.0 下载入口保留。
## 2026-12-04 独立诊断手动上传客户端

- 本机 Windows 台式机，分支 `XIA020/diag-upload-module`，基线 `2edfb15`。Orca `run_cafe7068d52f`、`task_a47babedad9d`、`ctx_04708db09f8c`，规则版本 `2026-12-01.1`。
- 根目录 `DiagnosticUploader.cs` 可独立复制，沿用 .NET Framework 4.8 的 C# 5 编译器、`System.Web.Extensions.dll` 与 `HttpWebRequest`。预览与实际上传共用 UTF-8 无 BOM 的生成路径。生产仅允许白名单 HTTPS 端点，关闭重定向，回环 HTTP 需显式使用测试工厂。
- `stage2b/Check-DiagnosticUpload.ps1` 共 74 项通过，`/codepage:65001 /warnaserror` 编译 0 警告 0 错误。下一版本按 `docs/diagnostic-upload-integration.md` 接入受保护的本地预览与显式确认路由，再与个人项目站 v1 服务端做联调。本工单仅在隔离分支交付模块、测试和文档。
- 既有离线回归 265 项通过。Check-P0 23、SyntaxAndShortcut 11、stage1/Check 46、Check-P1 35、stage2b/Check 91、既有 stage2a 0.4.0 兼容检查副本 59。原版 stage2a 脚本针对旧版安装器预期退出码 11，0.4.0 候选包返回 0。沿用已有兼容副本复验，正式脚本未改。

## 2026-12-05 屏幕扩展 v0.4.1 正式版构建

- Windows 台式机，隔离分支 `XIA020/release-v041`，工单 `task_074aea4f7d43`，派发 `ctx_b38b7fcc24f4`。合入克隆与捕获诊断修复和诊断上传模块。
- 控制台启动检查正式渠道，内测保留手动入口。相同拓扑下，驱动先掉线后重新可用仍可触发恢复。启用虚拟输出重新读取桌面布局，显示脚本成功后刷新缓存。
- 诊断上传使用 5 分钟有效的单次票据确认同一份脱敏快照。Windows 正式版为 0.4.1，兼容原 Android 12.11 与虚拟摄像头包。离线构建与回归证据位于 `stage1/artifacts/release-v0.4.1/release-verification.md`。
- 原摄像头 ZIP 的清单上限为 0.4.0，0.4.1 的控制台下载校验和安装脚本都使用 0.4.0 摄像头兼容版本。离线构建复用已验收内测包的显示驱动文件、音频驱动压缩包及宿主运行时。

## 2026-12-05 残留虚拟副屏

- Windows 台式机，隔离分支 `XIA020/fix-residual-virtual-display`，基线 `a81612c04038`。工单 `task_96c020b183ac`，派发 `ctx_fd0879d73c34`，规则版本 `2026-12-05.1`。
- 独立检查活动 CCD 目标，控制台显示残留状态并提供受鉴权的一键清理。自动与正常退出清理保护双路串流、刚启用的目标、保留态、物理主屏及克隆组。根因、代码位置和真机复验清单见 [残留虚拟副屏排查与验收](../docs/residual-virtual-display.md)。
- 离线编译四个正式目标，`/warnaserror /codepage:65001`，0 错误、0 警告。七套离线检查共 393 项通过，P0 23、脚本与快捷方式 11、阶段 1 46、P1 53、阶段 2A 59、阶段 2B 127、诊断上传 74。日志和待验收本地包位于 `stage1/artifacts/orphan-fix/`，包 SHA-256 为 `C8AD6FEAF196D0F690DCA0FC3E606830DF64CD3551F98CF695D2C0EFEF964F88`。
- 本工单未改动宿主拓扑、驱动配置或服务。下一步由主会话安排隔离真机验收，并在合入和验收后处理桌面便签待办。

## 2026-12-13 屏幕扩展反馈候选版

- Windows 台式机，独立树 `F:/orca/workspaces/TabletDisplayLauncher/feedback-v042`，分支 `XIA020/feedback-v042`，基线 `642e443`，实现提交 `b2c4d137d3fd8186634322354c552af9f539e327`。规则 2026-12-05.1，第 2 代，工单 `task_c920a2dade2b`，派发 `ctx_3c496a8d7e4b`，会话 `d7e319a5-dcc7-4f19-a6e3-d799affe2028`。断线后核对前代已停，最终回归于 14:38:40 结束。没有发布、推送、宿主安装或真机操作。
- 安装退出 12 来自账户身份或六个默认音频角色无法安全还原。已存在设备时提前返回，临时缺失时有限重采样，仍不满足时交互提示可用及重试方法，静默保留 12。MTT 管道每次 2.5 秒，最多三次，重新枚举并区分管道和目标错误。REDMI K Pad 扫描和邀请空响应沿用基线修复，增加异常、正常及脱敏复制回归。两端版本、错误码、预览和本地诊断已接线，无新增上传。
- 普通卸载保留，彻底卸载需二次确认或从新版包运行 `--purge` 后确认。管理员注册表记录新装设备身份和包散列。旧记录仅支持可核实资源，未确认的驱动、共用宿主和备份按保留项报告。13 表示保留，3010 重启后重跑，1223 取消。详细步骤和旧原型权限要求见 `installer/README.md`。
- 旧安装器构建参数显式指定 AnyCPU，0.4.1 的 PE 014C/010B 被 0.3.0 拒绝，负例退出 1 见 `out/old-rejected.log`。新外壳指定 x64 8664/020B，未放宽新校验。正式 `--release-update` 仅接纳固定旧原型路径、匹配的服务和迁移记录、可信管理员目录及宿主载荷，异常拒绝。隔离替身使用旧 0.3.0 面板和原宿主文件，不带 LegacyFixture，缺记录和目录链接退出 1，升级退出 11，配置逐字节不变。

### 构建与证据

以下路径相对独立树。下列命令均退出 0，PowerShell 脚本使用 Windows PowerShell 5.1 的 `powershell -NoProfile -ExecutionPolicy Bypass -File`。构建和日志仅保存在本地忽略目录。

- 设 `$a='../release-v041/stage1/artifacts'`。运行 `installer/Build-Setup.ps1 -Destination out/review/TabletDisplay-Setup.exe -LiveHostRuntime "$a/v041-local-inputs/formal/app/live-audio-host" -VerifiedSetup "$a/release-v0.4.1/TabletDisplay-Setup.exe" -VerifiedSetupSha256 1073335EAD9DCF17B435851619F9D055CBB2D767FE6775EC74C897ECC54E8E1F`。Windows 0.4.2，载荷 build-info 为 b2c4d137d3fd，SHA-256 为 `1790905C9D072E7C934932D0FE381090AA631CDB580A6375ABD8F44D1AD015D5`。
- 在 tablet-client 下运行 `gradlew.bat --offline --no-daemon :app:assembleNonRootRelease`，见 `out/android-final.log`。首次缺 Gradle 依赖及 enet 子模块，联网补缓存并从本机只读副本取锁定的 d3a323f 后通过。安卓 12.12（325），`out/review/TabletDisplay-Android-12.12-unsigned.apk`，SHA-256 为 `52F65866CEBFD04C944A10C9E0753AC0813967701B3B785A6806363A79E843D2`。aapt 版本见 `out/review/android-version.log`。
- 设 `$s='out/review/TabletDisplay-Setup.exe'`，运行 `stage2b/Check-OldUpdater.ps1 -Setup $s -Sha256 (Get-FileHash $s).Hash` 和 `stage2b/Check-Feedback.ps1 -Setup $s -OldPanel "$a/v041-local-inputs/previous/app/CameraPreview.exe"`。见 `out/review/results.log`、`old-updater.log`、`feedback03.log`。两版原校验器的散列、版本、程序头和签名策略通过，39 条针对性断言通过，含取消、重复、保留第三方、共享驱动、伪造散列、联接、占用、失败重试及模拟重启。
- 提交前同功能候选包 `out/TabletDisplay-Setup.exe` 使用 `-Setup` 传入 P1、阶段 2A 和 2B。阶段 2A 另传 `-Payload` 为 feedback.log 首行目录的 payload，`-Addon "$a/release-v0.4.1"`。阶段 2B 另传 `-OldPanel "$a/v041-local-inputs/formal/app/CameraPreview.exe"`。执行 `node stage2b/check-ui.js`、`stage2b/Check-PanelHttp.ps1`、`stage1/SyntaxAndShortcut.ps1`、`stage1/Check-P0.ps1`、`stage1/Check.ps1`、`stage1/Check-P1.ps1`、`stage2a/Check.ps1`、`stage2a/Check-MicAddon.ps1`、`stage2b/Check.ps1`、`stage2b/Check-DiagnosticUpload.ps1`。结果见 `out/final.log`、`out/extra.log` 及对应单项日志。早期试验失败日志不代表最终结果。工作区 `git diff --check` 及保留原始 CRLF 的 `git -c core.whitespace=cr-at-eol diff --check 642e443 HEAD` 均通过。

### 待验收

下一步由主会话独立复核后安排隔离真机。两端未签名，安卓不能直接覆盖正式包。没有验证实际 UAC、管理员 ACL、驱动安装与共用判定、重启、声音默认设备、摄像头 COM、REDMI K Pad 实机、真实旧原型权限及桌面布局。隔离模式跳过实际 ACL，真实旧原型若目录可写或日志不匹配会拒绝升级。其他账户数据、仍受服务引用的旧原型、归属不明项目及临时自复制卸载器可能保留，按安装说明核对。

## 2026-12-13 屏幕扩展复核整改（feedback-remediation 第 2 代）

- Windows 台式机，独立工作树 `F:/orca/workspaces/TabletDisplayLauncher/feedback-v042`，分支 `XIA020/feedback-v042`，基线提交 `7b1a038`，整改代码提交 `0f4e6bd30a8002f240830af180461a345a7755bc`。规则 `2026-12-05.1`，工单 `task_9d90c9db0b1c`，派发 `ctx_eddfdfa122cd`（跨服务续接第 1 代 `ctx_7f23fd95551c`）。主工作区 `F:/Workspace/Apps/TabletDisplayLauncher` 保持只读，原 `out/review` 证据完整保留；未改动宿主机真实安装、权限、服务、驱动或配对，未发布、未推送。
- 整改要点：
  1. **普通卸载、彻底卸载与插件独立卸载防误删**：新增 `installer/AddonOwnership.ps1` 将插件清单与逐文件 SHA-256 存入管理员 ACL 保护的 `HKLM:\Software\TabletDisplayAddonInventory`（隔离模式存替身状态），`CameraAddon.ps1`、`MicAddon.ps1` 与 `Purge.ps1` 删除前通过 `CleanupPath.cs` 在同一锁定句柄上核验字节散列并防硬链接/重解析点；`Install.ps1` 普通卸载改走逐文件散列校验的 `Remove-PurgeAppFiles` / `Remove-VerifiedFile`，拒绝同名目录、替换文件、伪造记录与旧注册表单独授权删除，保留项以 `TD_RETAINED:` 明确报告并返回 `13`。
  2. **驱动独占证据、迟枚举/重启恢复与 VB-CABLE 异常修复**：`Purge.ps1` 增加 `Test-ExclusiveInf`（枚举全类及离线 PnP 设备，枚举失败即中止）与 `new-exclusive-v2` 证据标记，INF 不匹配时不记录归属，删设备及删包前均二次复验；`Install.ps1` 与 `Resolve-DisplayInstall` 持久化 `pendingDisplay` 及 `restartBoot`，覆盖迟枚举轮询、重启前后（`3010`）及失败重试恢复；`VBCableOneClick.ps1` 增加 `Get-ExistingCableResult`，异常设备、多设备或孤立 `vb-cable-device.json` 收据均返回 `21` 而不误报成功；`Check-Feedback.ps1` 补齐从安装到卸载的完整隔离闭环测试。
  3. **现场旧原型非提权安全更新与目录区分**：核实宿主机现场 `C:\Program Files\TabletDisplay` 仅含 `VirtualAdapterTask.exe`（非完整受管安装），`D:\Projects` 及 `D:\Projects\TabletDisplayLauncher` 由 RID 500 拥有且 `Authenticated Users` 可修改，`SunshineService` 指向该旧原型。`ReleaseUpdateManager.cs`、`Install.ps1` 与 `Purge.ps1` 区分辅助目录、完整受管安装与旧原型，拒绝提权覆盖旧原型及放宽 ACL；新增非提权脚本 `installer/Update-Prototype.ps1`（随 `Build-Setup.ps1` 输出）校验包散列、服务、迁移日志、无链接、无双安装冲突后经确认原子替换 `ControlPanel.html` 与 `CameraPreview.exe`（失败回滚，取消返回 `1223`，保留配对、服务与辅助文件），操作说明已同步至 `installer/README.md`。
  4. **安卓端错误码与脱敏预览复制**：`PcView.java` 为配对、邀请、桌面缺失、401 鉴权与重连补齐 `TD_ANDROID_PAIR` / `TD_ANDROID_INVITE` / `TD_ANDROID_DESKTOP_MISSING` / `TD_ANDROID_AUTH` / `TD_ANDROID_RECONNECT` 与本地 `AlertDialog` 脱敏预览及复制按钮（仅复制白名单错误码与 `Android v12.12 (325)`，无新增遥测）；核对横竖屏布局（`layout/activity_pc_view.xml` 与 `layout-land/activity_pc_view.xml`）均含 `buildVersion` 并在 `onConfigurationChanged` 重建时刷新。

### 整改构建与回归证据（`out/remediation`）

- Windows 安装包：`out/remediation/TabletDisplay-Setup.exe`（`51,910,144` 字节，载荷 `build-info.txt` 为 `0f4e6bd30a80`，SHA-256 `74BDA18F7E1C35DBA877B52F0E01855DFE15304095CA80B87459CFC5B925A35B`）。
- 旧原型非提权更新脚本：`out/remediation/Update-Prototype.ps1`（`5,059` 字节，SHA-256 `B6476888453D5B2E1E72DDB59BBF5BD0FC673C55231079E4DFE427389E4F24DA`）。
- 安卓未签名 APK：`out/remediation/TabletDisplay-Android-12.12-unsigned.apk`（`6,784,886` 字节，12.12 / 325，SHA-256 `3756C992A711DB02A117A9B7867519076EDC7393B68B45F05F2EBFC274FE05A0`）。
- 校验清单：`out/remediation/SHA256SUMS.txt`；各回归日志均落盘于 `out/remediation/*.log`。
- 全量 12 项回归全部退出 `0`：`stage2b/Check-Feedback.ps1`、`stage2b/Check-OldUpdater.ps1`、`stage2b/Check-PanelHttp.ps1`、`node stage2b/check-ui.js`、`stage2a/Check-MicAddon.ps1`、`stage2a/Check.ps1`、`stage1/Check-P1.ps1`、`stage2b/Check.ps1`、`stage1/SyntaxAndShortcut.ps1`、`stage1/Check-P0.ps1`、`stage1/Check.ps1`、`stage2b/Check-DiagnosticUpload.ps1`。反例覆盖：替换二进制/同名目录/伪造插件记录/未知文件保留、硬链接与目录联接拒绝、INF 不匹配/跨类设备共享/伪造散列保留、迟枚举与重启前后恢复、孤立收据与异常声卡返回 `21`、真实继承 RID 500 + `Authenticated Users` 写 ACL 被 `Assert-CleanupWriterAcl` 拒绝、旧原型双安装冲突拒绝、取消（`1223`）与第二文件占用回滚。

### 残余风险与未验收项

- 以上均为离线隔离与受控夹具验证，**不得代替真实系统环境结论**。
- 未验收项：真实 UAC 提权流程、真实 `HKLM` 注册表与 `%ProgramFiles%` 管理员 ACL 写验、真实 MttVDD / VB-CABLE 驱动安装及 PnP 全类枚举与重启恢复、真实 6 角色音频默认设备恢复、虚拟摄像头 COM 注册、宿主机旧原型 `D:\Projects\TabletDisplayLauncher` 实操 `Update-Prototype.ps1` 升级、正式签名与安卓覆盖安装、以及 REDMI K Pad / MatePad / GT6 横竖屏与错误码对话框真机实测。
- 残余风险：隔离模式未执行真实 `pnputil` / `Get-PnpDevice` / 系统重启边界；安卓 APK 未签名不能直接覆盖正式签名包；旧原型升级后生成的 `.panel-backup-<id>` 备份目录需用户在确认正常后人工清理。

## 2026-12-13 屏幕扩展 0.4.2 复核缺陷收口（feedback-m1-l3-polish 第 1 代）

- Windows 台式机，独立工作树 `F:/orca/workspaces/TabletDisplayLauncher/feedback-v042`，分支 `XIA020/feedback-v042`，基线提交 `2f1aa80`，收口代码提交 `002b925478a6`。规则 `2026-12-05.1`，协调 `run_29651f7f4a8a`，工单 `task_94bf546d08ae`，派发 `ctx_d5cae5afd0cd`。主工作区 `F:/Workspace/Apps/TabletDisplayLauncher` 保持只读，`out/review/` 原证据完整未动；未触碰宿主机真实安装、ACL、服务、驱动、配对或注册表，未发布、未推送。
- 收口要点：
  1. **中危 M1（彻底卸载运行态白名单清理与文案对齐）**：
     - 普通卸载保持既有策略（仅删哈希核验的产品程序文件，保留配对、配置、日志及未知文件）。
     - 彻底卸载（`--purge`）在通过 `Assert-SafeAppDirectory`、`Assert-PurgeTree`、归属记录/受管服务核验（`$trustedRuntimePurge = $hadRecord -or $serviceOwned`，纯旧注册表 `legacy` 不授权删除）以及 `CleanupPath.cs` 锁定句柄/单硬链接/无重解析点检查的前提下，对受管目录、`live-audio-host\config\`、`ProgramData\TabletDisplay`、`%LOCALAPPDATA%\TabletDisplay` 与 `%TEMP%\TabletDisplay-(Update|Camera|MicAddon)-<32hex>` 下严格白名单运行态产品资产与下载缓存提供逐文件受控删除；覆盖升级同步刷新 `VirtualAdapterTask.exe` 并始终记录 `toolHash`，静态程序文件仍严格按 SHA-256 核验，任何未知文件、替换二进制均保留并输出 `TD_RETAINED:`（退出 `13`），硬链接/目录联接直接拦截（退出 `1`）。
     - 同步对齐 `installer/Setup.cs`（第 122 行）彻底卸载确认框与 `installer/README.md`（第 17 行）说明。
  2. **低危 L3（安装前 MttVDD 仅认在线设备）**：`installer/Purge.ps1` 的 `Get-MttDevices` 增加 `-PresentOnly` 开关，`installer/Install.ps1` 安装前入口改用 `Get-MttDevices -PresentOnly`（避免非在线残留 PnP 记录导致跳过安装）；卸载与 `Test-ExclusiveInf` 仍扫描全类含非在线设备。
  3. **低危 L6**：`tablet-client/app/src/main/java/com/limelight/PcView.java`（第 636–656 行）提取 `boolean authRejected` 消除重复 401 判断，在保持 `reuseOnly`/`newlyPaired`/`serverCert==null` 仍能正确回报 `TD_ANDROID_AUTH` 的前提下保持行为完全等价。
  4. **低危 L1 & L2**：统一生成 `out/remediation/results.log`，记录被验 `-Setup` 绝对路径、SHA-256 及全部 12 项回归脚本名称、退出码与对应日志路径。

### 收口构建与回归证据（`out/remediation`）

- Windows 安装包：`out/remediation/TabletDisplay-Setup.exe`（`51,911,168` 字节，载荷 `build-info.txt` 为 `002b925478a6`，SHA-256 `DEFF74EDF639DF3796EBAAAD2DAAE4A973050FE1A0E3F1E265F032ECA23B710F`）。
- 旧原型非提权更新脚本：`out/remediation/Update-Prototype.ps1`（`5,059` 字节，SHA-256 `B6476888453D5B2E1E72DDB59BBF5BD0FC673C55231079E4DFE427389E4F24DA`）。
- 安卓未签名 APK：`out/remediation/TabletDisplay-Android-12.12-unsigned.apk`（`6,784,894` 字节，12.12 / 325，SHA-256 `74E773AD24EA3E3DF60BAEACFE663065D63A82E648489552918CA7D337C9F018`）。
- 校验清单：`out/remediation/SHA256SUMS.txt`（三项逐条一致）；回归总表：`out/remediation/results.log`（12 / 12 全部退出 `0`）。
- 新增回归（`stage2b/Check-Feedback.ps1`）：`upgradePurge`（0.4.1 升级态 `$freshInstall=false` → 生成全套运行态日志/配对/私钥/用户设置/下载缓存 → 彻底卸载退出 `0` 全清）、`upgradePurgeRetain`（同场景混入未知文件与替换二进制 → 退出 `13` + `TD_RETAINED:` 且保留未知/替换文件、清理白名单运行态资产）、`upgradePurgeLink`（同场景在运行态日志放硬链接及在 `second-display` 放目录联接 → 退出 `1` 且外部目标完好）、`ghostDisplay`（存在非在线残留 MttVDD 时正常安装并写入独占归属，彻底卸载移除独占设备同时保留非在线残留并返回 `13`）。

### 仍须授权后隔离/真机验收项

- 以上结论均基于隔离夹具与离线回归，**不得替代真实系统环境结论**。
- 仍须真机/授权隔离机验证：真实 UAC 提权、`%ProgramFiles%` / `HKLM` 真实管理员 ACL（含 `Assert-CleanupWriterAcl` 在真机上的实测）、真实 MttVDD 非在线残留 PnP 实况与 `pnputil` 重启恢复、VB-CABLE 与 6 角色音频默认设备恢复、虚拟摄像头 COM 注册、宿主机旧原型 `D:\Projects\TabletDisplayLauncher` 实操 `Update-Prototype.ps1`、两端正式签名与安卓覆盖安装、以及 REDMI K Pad / MatePad / GT6 横竖屏与错误码对话框真机实测。

## 2026-12-14 屏幕扩展 v0.4.2 正式版发布

- 虚拟机五轮实测及宿主机 + MatePad / 真我 GT6 真机实测全部通过，详细修复与实测档案见 [v0.4.2-vm-remediation.md](v0.4.2-vm-remediation.md)。
- 代码已将 `XIA020/feedback-v042`（HEAD `d72adb8d1e61`）无冲突合入 `main`，并打正式标签 `v0.4.2` 发布至 `https://github.com/XIA020/screen-extension/releases/tag/v0.4.2`（正式版 Latest，供控制台内置「检查更新」与虚拟摄像头按需安装直接拉取）。
- 发布附件与 SHA-256（已逐项校验）：
  - `TabletDisplay-Setup.exe`（51,956,736 字节，载荷 `build-info.txt`=`d72adb8d1e61`）：`FA26665530C5AB4F40F28A635DBFC5927960922AA84FB1878AD3D0546F40E719`
  - `TabletDisplay-Android-12.12.apk`（6,799,189 字节，12.12 / 325 正式签名）：`6A3E3B392ACC022D6EBC066F2CB7040C3E4856F77E5450CB15D835AC97C7C3E4`
  - `TabletDisplay-VirtualCamera-win-x64.zip`（3,302,038 字节，沿用 0.4.0 兼容包）：`CA9E931DCF34DA297EA770224382D91173590717D330A87574A483D34EDC4AF0`
  - `Update-Prototype.ps1`（5,059 字节，旧原型非提权升级脚本）：`B6476888453D5B2E1E72DDB59BBF5BD0FC673C55231079E4DFE427389E4F24DA`
  - `SHA256SUMS.txt`（覆盖以上 4 项正式附件）。

## 2026-12-15 屏幕扩展 v0.4.3 双端自动更新合入候选版

- 本机 Windows 台式机，独立工作树 `F:/orca/workspaces/TabletDisplayLauncher/fix-v043-ccd87`，分支 `XIA020/fix-v043-ccd87`，协调 Run `run_e7ec6f14a828`（规则 `2026-12-05.1`）：
  - Windows 实现工单：`task_8d75f74f5e7a` / `ctx_e66693ad51e0`（`codex / gpt-6.2-sol`，提交 `f51d8e6`）
  - Android 实现工单：`task_3b0c815912c3` / `ctx_6bd4fb63184f`（`antigravity / gemini-4-neon-high`，提交 `07c80c9`）
  - 异构只读复核：`task_49bcf131da5b` / `ctx_63327f88e047`（`codex / gpt-6.2-sol`，无高危，检出 4 项中危边界并完成收口）
  - 复核整改与全量重编回归：`task_5a62d3986716` / `ctx_e9f0f527b8f6`（`codex / gpt-6.2-sol`，提交 `f194b63906be`）
  - CCD 唤醒后分辨率无法应用修复：`run_5ea6b442ec32` / `task_7d1b3148bfed` / `ctx_edcdc873d102`（`codex / gpt-6.2-sol`，提交 `47d0a3d8cdb2`，`gpt-6.2-sol` 派工前实测 5h 剩 75%、周窗剩 71%）
- 核心能力：
  1. **双端统一正式主备源**：优先读取 `https://dl.xcbkyd.top/files/screen-extension/latest.json`（`schemaVersion: 1`），主源不可达、超时或清单异常时自动静默回退 GitHub Releases；两端均强制 HTTPS 默认 443 端口、固定路径正则、禁自动重定向并校验重定向白名单。
  2. **Windows 端主流弹窗与托盘提醒**：新增 `<dialog id="release-dialog">` 居中更新弹窗（版本、发布日期、纯文本更新说明、实时下载进度条、立即更新/稍后提醒/忽略此版本）、`/update/ignore` 持久化忽略接口与托盘新版本气泡提醒（点击直接打开控制台）。
  3. **Android 端 v12.13（326）应用内自动更新**：零新增外部依赖，实现 `UpdateApkProvider` 私有只读安装代理、`AppUpdateManager` 低频首页静默检查（12h 节流、串流中绝不弹窗、前台门禁覆盖所有 UI/安装节点、操作代次绑定防并发串扰）、首页版本号点击与设置页手动检查入口、带进度条与取消能力的应用内下载、强制 `SHA-256` 校验后原子落盘，以及 Android 8.0+ `REQUEST_INSTALL_PACKAGES` 授权引导与返回自动续装。
  4. **虚拟副屏 CCD 唤醒后分辨率应用修复**：`ScreenArrangement.SetResolution` 补齐 `DM_POSITION` 与左侧/上方放大防重叠避让，增加「带位置写注册表 → 带位置二段提交 → 带位置动态应用 → 无位置动态回退」多级回退链与读回实效校验，失败时向 `reconnect.log` 写入脱敏诊断码；第一路虚拟副屏新唤醒处于 `800×600` 时自动尝试切换至 `1920×1080`。
- 候选构建与离线验收证据（`out/v043-updater/`，Windows 载荷构建提交 `47d0a3d8cdb2`）：
  - `TabletDisplay-Setup.exe`：`51,966,976` 字节，SHA-256 `5185BCA7CF2E5F26D2DC5CAA4715B5A6F9DF561FA9E7E5D119345904CF20B4EE`
  - `TabletDisplay-Android-12.13.apk`：`6,832,013` 字节（正式签名 v1/v2/v3 + `zipalign -c -p 4`），SHA-256 `E10E291F8E4A871DE1DE7E4848CAC2BD715F8195813A9283CD9CA84AFDF63B5C`
  - `Update-Prototype.ps1`：SHA-256 `9BD2FED96E7570B0C128ECD0107C8021CBB883F90B1FBF9E0EEE7AF1AA2A77E0`
  - 同步生成 `out/v043-updater/SHA256SUMS.txt` 与 `out/v043-updater/latest.json`（供发版后部署至 `dl.xcbkyd.top/files/screen-extension/`）。
  - 回归结果：Android 纯 JVM 单测 75/75 PASS；Windows 全量 11 套离线回归（含 7 项新增分辨率应用/回退/避让单测：`check-ui`、`SyntaxAndShortcut`、`Check-PanelHttp`、`Check-P0`、`stage1/Check`、`Check-P1`、`Check-DiagnosticUpload`、`Check-MicAddon`、`Check-OldUpdater`、`stage2b/Check`、`Check-Feedback`）11/11 EXIT=0（`DONE FAILED=0`）。
- 待实机验收项（发版前由用户确认）：
  - 真机验证 Android 12.12 → 12.13 首次覆盖安装保留配对，以及后续真实联调 `dl.xcbkyd.top/files/screen-extension/latest.json` 弹窗检测、下载进度、未知来源授权跳转返回续装与覆盖升级；
  - 真机验证 Windows 控制台居中更新弹窗、系统托盘气泡提醒、忽略版本/稍后提醒与覆盖升级流程；
  - 待全部实机验收通过并获明确授权后，再合入 `main`、发布 GitHub `v0.4.3` Release，并同步上传 `/files/screen-extension/v0.4.3/` 与 `latest.json` 至 `dl.xcbkyd.top`。

## 2026-12-15 屏幕扩展 v0.4.3 正式版发布

- 宿主机（Windows 11 + NVIDIA 物理显卡）实测覆盖升级 `0.4.3`（载荷 `47d0a3d8cdb2`）副屏唤醒改分辨率与新版精简控制台均正常；平板端实测覆盖安装 `v12.13 (326)` 保留配对连接正常且首页右下角显示版本号与「检查更新」。
- 获用户明确授权直接正式发布：`XIA020/fix-v043-ccd87` 已无冲突合入 `main`，打正式标签 `v0.4.3` 发布至 `https://github.com/XIA020/screen-extension/releases/tag/v0.4.3`，并同步上传至 Cloudflare R2 `xcbkyd-files`（`https://dl.xcbkyd.top/files/screen-extension/v0.4.3/` 与 `https://dl.xcbkyd.top/files/screen-extension/latest.json`）。
- 正式归档目录：`D:\TabletDisplayTest\Release-0.4.3-Final\`，全部发布附件与 SHA-256（逐项校验一致）：
  - `TabletDisplay-Setup.exe`（51,966,976 字节，载荷 `build-info.txt`=`47d0a3d8cdb2`）：`5185BCA7CF2E5F26D2DC5CAA4715B5A6F9DF561FA9E7E5D119345904CF20B4EE`
  - `TabletDisplay-Android-12.13.apk`（6,832,013 字节，12.13 / 326 正式签名）：`E10E291F8E4A871DE1DE7E4848CAC2BD715F8195813A9283CD9CA84AFDF63B5C`
  - `TabletDisplay-VirtualCamera-win-x64.zip`（3,302,038 字节，沿用 0.4.0 兼容包）：`CA9E931DCF34DA297EA770224382D91173590717D330A87574A483D34EDC4AF0`
  - `Update-Prototype.ps1`（5,145 字节，旧原型非提权升级脚本）：`9BD2FED96E7570B0C128ECD0107C8021CBB883F90B1FBF9E0EEE7AF1AA2A77E0`
  - `SHA256SUMS.txt`（覆盖以上 4 项正式附件）与 `latest.json`（`schemaVersion: 1`）。
