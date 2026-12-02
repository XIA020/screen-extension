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
