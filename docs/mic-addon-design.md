# 屏幕扩展麦克风插件设计

基线为 v0.4.1（`a81612c04038f8b08a30121002134c4276919694`），工作树 `addon-mic-micyou`，本机 Windows 11 专业版 x64 Build 26100。规则版本 `2026-12-05.1`，目标 `screen-ext:mic-addon-design`，工单 `task_f4d5de5f9c38`，派发 `ctx_cffb972d7a6c`。本阶段只做读取与设计。实机音频路径、时延及 Win10 尚待验收。

## 1. 结论与已拍板需求

采用路线 A。现有 Android 应用通过 `AudioRecord` 采集 48 kHz / 16-bit / 单声道 PCM，经独立 TLS 1.2+ 连接发送到控制台现有伴随 TCP 端口（`TDM1` 魔数分流），控制台按需加载小型 Windows 插件 `TabletDisplay.MicAddon.dll`，通过 WASAPI 写入与声音跟随严格隔离的独立虚拟麦克风设备。预计 Windows 插件 ZIP 约 20–100 KiB，Android APK 增量约 30–120 KiB，驱动不随插件违规打包。

1. **驱动与安装策略（已拍板：优先自动识别已有独立设备 → 缺失时合规引导/复用本机官方驱动）**：
   - 经复核本机 `MicYou 2.2.3` 安装目录 `resources/LICENSE-SteamAudio.txt` 与 `resources/steam-audio/README.md`，MicYou 开源仓库虽内置 Valve `SteamStreamingMicrophone.{inf,sys,cat}` 并通过 `pnputil /add-driver <inf> /install` 部署，但 `LICENSE-SteamAudio.txt` 明文注明 *"Valve has not granted MicYou a separate redistribution license for these binaries... This notice is not a grant of rights from Valve."*
   - 同步核查开源 Windows 虚拟音频驱动现状：`VirtualDrivers/Virtual-Audio-Driver`（MIT + MS-PL）依赖社区 SignPath 签名而非 Microsoft WHQL，且以扬声器+麦克风整套虚拟卡形式存在、再分发二进制不自动继承第三方签名信任；`Scream` 与 Microsoft WDK MSVAD 示例均需测试签名或自购 EV 证书签名；VB-Audio 标准 VB-CABLE 须保留给声音跟随防回声，而 VB-Audio Cable A+B / C+D 许可禁止随产品打包。因此目前**不存在可直接随本插件无条件合法打包且具备 Microsoft WHQL 签名的开源独立虚拟麦克风驱动**。
   - 本项目插件包（`TabletDisplay-VirtualMic-win-x64.zip`）严格不含未授权第三方驱动二进制，采用两级开箱策略：
     1. **自动识别已有独立虚拟麦克风**：优先探测本机已安装且通过隔离校验的独立虚拟麦克风端点对（如 `Steam Streaming Microphone`、独立 `VB-Audio Cable A/B/C/D` 等），绝不触碰标准 `VB-Audio Virtual Cable` 与 `Steam Streaming Speakers`；
     2. **缺失时合规安装与引导**：若本机尚无合格独立设备，安装脚本 `Install-VirtualMicAddon.ps1` / `MicAddon.ps1` 先检查用户本机是否已安装官方 Steam 客户端自带的 WHQL 签名驱动目录（`%CommonProgramFiles(x86)%\Steam\drivers\Windows10\x64\SteamStreamingMicrophone.inf`，严格校验 Valve Corporation 数字签名后经用户确认以 `pnputil` 安装，零再分发）；若未装 Steam，则在安装向导与控制台清晰展示官方可信获取入口（VB-Audio Cable A+B 官网 / Steam 官方客户端）与状态进度，并支持一键重新检测。
2. **极简交互与零手工配对码授权（已拍板）**：
   - **电脑控制台**：安装麦克风插件后展示独立的「麦克风」图标按钮及旁侧下拉箭头（支持切换已连接设备与独立虚拟麦克风端点，默认记住并使用常用/默认麦克风设备）。常规状态下麦克风关闭，必须由用户主动点击开启；开启或等待确认期间图标高亮提示，再次点击立即停止采集。
   - **手机/平板端零手输配对码**：复用现有伴随 TCP 端口（基址 + 7）的已连接控制通道（`TDC9` 新增命令 `9` 请求麦克风 / 命令 `10` 停止麦克风，旧 `TDC1–TDC8` 100% 兼容）。电脑点击开启后，控制台将 128 位 TLS 证书 SHA-256 指纹与单次 128 位随机令牌（90 秒有效）随请求下发到已连接设备，无需用户复制粘贴 52 位配对码；Android 端在前台弹出清晰确认框「是否允许电脑使用此设备的麦克风？」（首次无 `RECORD_AUDIO` 权限时联动系统权限弹窗），用户点「允许」后立即以 `TDM1` 魔数 + 证书指纹固定 TLS 1.2+ 回传 PCM 并显示采集中提示；点「拒绝」、退后台/锁屏、断连或电脑端再次点击关闭即立刻释放麦克风。

## 2. MicYou 2.2.3 实探

| 本机文件 | 字节 |
| --- | ---: |
| `D:/app/MicYou/micyou-cli.exe` | 24,584,192（23.45 MiB） |
| `micyou-tui.exe` | 24,151,552 |
| `micyou.exe` | 34,956,800 |
| `unins000.exe` / `unins000.dat` | 4,379,566 / 14,159 |
| 安装目录文件合计 | 88,220,180（84.13 MiB） |
| `D:/下载/MicYou-v2.2.3/MicYou-Android-2.2.3.apk` | 2,662,678（2.54 MiB） |
| `MicYou-Win-2.2.3-installer.exe` | 35,653,917（34.00 MiB） |

安装目录资源包含 AEC7、PureVox 和 SteamAudio 许可文件，ALSA 配置，Steam 音频驱动说明、配置脚本及 x64 Microphone/Speakers 各自的 INF、SYS、CAT。仅执行 `--version`、`--help` 和子命令帮助，未启动服务或执行安装。CLI 返回 2.2.3；`serve` 支持 `--port`、`--mode wifi|usb|web`、`--device`、`--bind`、`--quiet`；`mics --install` 明确是 Windows 驱动安装入口。CLI、GUI、TUI 共享服务器与 DSP 设置，`serve` 参数只能覆盖部分配置。现机只读设备枚举显示 Steam Streaming Microphone 播放/录音、Steam Streaming Speakers 播放、标准 VB-CABLE 的 Input、In 16ch、Output 均存在，设备存在性未证明格式与隔离状态。

- MicYou Windows 原配为 Valve **Steam Streaming Microphone**。应用写它的播放端，会议软件读其录音端。Steam Streaming Speakers 是另一组设备。上游 2.2.3 修复要求 Microphone 两端匹配双声道 48 kHz、32-bit PCM，配置脚本还设置单位增益并关闭独占；错误格式可能出现失真和超高电平。本机 README 记录安装器同时暂存两个驱动包。应先只读核验已经存在的设备，普通插件启用流程不运行上游配置脚本、不重启音频服务。 [MicYou 2.2.3 发布说明](https://github.com/MicYou-Dev/MicYou/releases/tag/v2.2.3)
- 非 Web 模式监听 TCP 基址与 UDP 基址加 1；上游 `service.rs` 建立两种监听，UDP 实现处理 Android PCM/FEC 数据，Android USB 模式用 `adb reverse` 把连接带入主机，Web 走单独分支。未发现可用的蓝牙服务模式。屏幕扩展的 USB 网络若可达伴随端口，可按普通 IP 路径复用，和 ADB 模式分开验收。 [版本说明](https://github.com/MicYou-Dev/MicYou/blob/v2.2.3/README.md) · [服务实现](https://github.com/MicYou-Dev/MicYou/blob/v2.2.3/tauri-app/crates/micyou-core/src/server/service.rs) · [UDP 实现](https://github.com/MicYou-Dev/MicYou/blob/v2.2.3/tauri-app/crates/micyou-core/src/transport/udp.rs) · [ADB 实现](https://github.com/MicYou-Dev/MicYou/blob/v2.2.3/tauri-app/crates/micyou-core/src/platform/adb.rs)
- GPLv3 与 MicYou Plugin Exception 1.0 适用于上游程序。例外覆盖限定的官方 C ABI、WASM 或 SDK 插件接口，并区分非商业插件与需书面授权的商业插件。若分发 CLI，发布包应在核定发行方式后附版权、许可和对应的完整源码交付方案，涵盖具体版本、改动、构建脚本及所需依赖许可；进程边界有助于隔离，组合方式仍须单独评估。嵌入上游内部源码应先解决许可证兼容与源码义务。独立实现网络协议也要单独评估兼容性、版本、隐私和安全，避免直接引入原代码。 [v2.2.3 LICENSE](https://raw.githubusercontent.com/MicYou-Dev/MicYou/v2.2.3/LICENSE)
- 本机 `resources/LICENSE-SteamAudio.txt` 明载 Valve 未给 MicYou 单独再分发授权；驱动签名只证明签名关系。Windows 附加包不得打包这些文件或以第三方镜像作为安装来源。VB-Audio 的标准 VB-CABLE 允许在满足条件时原样分发，须保留来源与捐赠说明并核对机构部署条件；A+B、C+D 禁止随产品打包。 [VB-Audio 分发条款](https://vb-audio.com/Services/licensing.htm) · [独立线缆说明](https://vb-audio.com/Cable/)

## 3. 路线量化

以下为工程预算或验收目标。体积扣除已有宿主和 Android 应用；开发按单人工作日估计，另列驱动验证，时延待实测。CLI 裸文件另做了内存压缩测量。

| 项目 | A · 自研轻量回传 | B · 可选 MicYou CLI 或兼容协议 |
| --- | --- | --- |
| Windows 附加包 | ZIP 0.1–0.5 MiB，解包 0.15–0.8 MiB，沿用 .NET Framework 4.8 | CLI 实测 23.45 MiB 裸文件；裸 CLI 按 DEFLATE 等级 6 内存压缩约 12.45 MiB（13,056,168 字节，含 zlib 包装），完整 ZIP 仍须按干净环境复核运行库、资源和许可文件，驱动另计 |
| Android 增量 | 30–120 KiB，沿用同一 APK | 独立 APK 实测 2.54 MiB，需再安装并配对；内嵌兼容协议暂估 0.1–0.6 MiB，另验依赖 |
| 带宽与音质 | 48 kHz 单声道 PCM16，净载荷 768 kbps；10 ms 帧，原始 PCM，数字增益限幅；后续 Opus 可设 24–48 kbps | 上游有 PCM/FEC 与可选 DSP；同等单声道 PCM 净载荷约 768 kbps，实际取决于配置和冗余比例 |
| 时延预算 | 稳定局域网采集到虚拟录音端 p50 ≤100 ms、p95 ≤160 ms；拥塞时丢旧帧或停会话 | 以 p50 ≤120 ms、p95 ≤200 ms 为预研目标；实测区分网络模式、DSP 与缓冲 |
| 工作量 | 8–13 日，包括 TLS 认证、生命周期、路由守卫、打包与单测；双系统实机另 2–4 日 | 独立 APK 4–7 日可做集成原型，补齐安全、配置隔离、合规和实机约再 4–8 日；嵌入协议约 10–17 日 |
| 后续维护估算 | 1–2 日/季度跟进系统和驱动 | 2–4 日/季度跟进 CLI、协议、APK、配置和许可证 |
| Windows | x64 Win10 19041+、Win11 基础/完整模式使用同一 WASAPI 路径，前提是端点与格式通过验收 | CLI 和驱动在两个系统分别验收；上游 README 及 INF 路径只作依据，兼容性、权限及设备配置仍待实测 |

路线 B 若进入预研，先测试由用户提供的 CLI 配合原 MicYou APK，指定输出设备和绑定地址，并验证实际对端认证、加密、按需启动/终止、专用配置目录和禁用自动重连的能力。无法隔离共享 `server.json`、插件/DSP 设置或无法满足认证与关闭语义时，维持独立参考流程。CLI 的 `--quiet` 只影响日志。若改做兼容协议，可复用 Android 产品 UI，但仍要实现并持续维护 MicYou 握手、分包和版本协调，而且双端依然需要独立的虚拟设备。路线 A 可以直接对照现有设备和控制台生命周期做验证。

## 4. VB-CABLE 路由与冲突

| 基线位置 | 实际行为 |
| --- | --- |
| `AudioFollowDisplay.cs:52–53,531–543` | Windows 支持后查可用端点，传统路径还验证捕获宿主；缓存所选播放端。 |
| `installer/AudioDefaultEndpoints.cs:144–164` | 根据适配器属性识别标准 VB-Audio Virtual Cable，只选 `Flow == 0`；依次偏好 CABLE Input、CABLE In 16 Ch、同适配器其他播放端、Steam Streaming Speakers。 |
| `AudioFollowDisplay.cs:272–296,549–569` | 按应用写播放路由，端点应活动且不能是系统默认播放角色；不向 CABLE Output 录音端写入。 |
| `ControlPanel.cs:2702–2730` / `AudioFollowDisplay.cs:495–505` | 实时模式把候选播放端作为宿主捕获源；传统路径核实日志捕获了指定 sink。 |
| `installer/Install.ps1:70,689,2002,2127,2172,2211` | 引入线缆模块，安装入口调用 `Invoke-CableInstall`，卸载按所有权处理。 |
| `installer/VBCableOneClick.ps1:190–197,214–220,255–344` | x64 Build 26100+ 才自动安装，核验签名、设备归属并保护默认音频角色，异常按事务回滚。 |
| `installer/Preflight.ps1:1–19` / `installer/ProductHost.ps1:238–242` | Win10 19041+、Win11 早期版本基础模式不启用声音跟随；Win11 26100+ 完整模式。产品宿主关闭 Steam 音频驱动自动安装。 |

标准 VB-CABLE 把播放端混音送到同一录音端。麦克风写 CABLE Input、会议软件录 CABLE Output 时，声音跟随路由进来的电脑应用音会一同进入会议软件，麦克风也可能被宿主回送到平板。CABLE In 16ch 的名字不能证明隔离，MVP 按同一驱动设备处理。

| 场景 | 设备策略 |
| --- | --- |
| 仅开扩展屏 | 优先使用已安装的独立端点对。正式 MVP 将标准 VB-CABLE 保留给可能随后开启的声音跟随。单线测通可在隔离验收中确认声音跟随关闭且排除其他播放来源后进行。 |
| 同时开声音跟随与麦克风 | 声音跟随继续用标准 VB-CABLE 或既有 Steam Streaming Speakers，麦克风只用状态合格的 Steam Streaming Microphone 或明确验证独立的 Cable A/B 等端点。缺少安全端点时拒绝启用麦克风。 |
| Win10 基础模式且未装 VB-CABLE | 使用系统中已有、验证通过的独立端点。无合格端点时显示「缺少虚拟麦克风设备」，主功能照常使用。首版 Win10 支持以实际 19041+ 驱动验收为门槛，实验准入版本先禁用插件。 |

用 Core Audio 端点 ID 加设备实例/驱动身份确认 render/capture 配对，每种支持设备建立已验证规则。端点名称仅用于显示。拒绝无法归属或映射不唯一的设备，拒绝标准 VB-CABLE、Speakers 及任一默认播放角色。启动与写入前核对声音跟随当前/预备目标（同一设备身份也算冲突），并在默认端点、音频路由或设备状态改变时串行停止、清空、要求重启。外部应用仍可向虚拟播放端写音，验证时用两种测试音区分来源；生产通过音频会话观察拒绝明显的其他活动写入，观察缺失不能证明任意第三方输入都已隔离。关闭「侦听此设备」、直播软件监听和系统录音回放；平板扬声器到物理麦克风的声学回声可用耳机隔离，AEC 留待实测后决定。产品不修改系统默认端点。 [WASAPI 文档](https://learn.microsoft.com/en-us/windows/win32/coreaudio/wasapi)

## 5. 插件与通信施工规格

### 5.1 职责与端口

- `MicAddonManager.cs` 编入控制台，复用摄像头管理器的可信发行源、版本检查、下载校验、并发防重入和状态描述方式。持有当前唯一会话及取消令牌，控制台按需从受保护的固定安装目录在校验清单与文件哈希后载入 `TabletDisplay.MicAddon.dll`；用独立可卸载 AppDomain 或停止控制台释放 Windows 文件锁，升级与卸载前须确认写入线程终止及 DLL 已释放。MVP 建议用明确停止并重启控制台的升级事务，避免为热替换增加跨域接口。插件实现 WASAPI 输出和能力探测，复用 `AudioDefaultEndpoints.cs` 的枚举；不启动系统服务。
- `CameraPreview.cs:258–263,453–498,619` 的现有伴随服务是 TCP；Android `CameraReturn.java:197–224` 用同一宿主、派生端口和 TDC 协议。相机槽、GUID、固定 ACK 可做功能识别，源码当前无 TLS 或身份验证。Sunshine 主串流已有配对证书固定（`NvHTTP.java:138–163`），与伴随通道分开；MVP 复用已选主机地址、串流生命周期、端口与防火墙规则，不把原 TDC 消息或来源 IP 当成录音授权。
- `HostPorts.ps1` 保持主组基址 48989/50989/52989、副组加 100。麦克风与伴随使用同一 TCP 基址加 7（48996/50996/52996）；基址加 8 的摄像头本地流、加 9 的控制台保持原用途。麦克风使用独立 TCP 连接，以 4 字节大端 `TDM1` 魔数进入新分支，旧 TDC 分支保持旧状态机；该魔数只作分流，接着强制 TLS 1.2+。无新入站规则，沿用产品伴随规则的适用范围；禁用时立即拒绝该魔数。历史摄像头伴随入口可继续工作，麦克风只向受管安装的伴随端口组开放。若以后开放路线 B，可提案以 TCP 基址加 15、UDP 加 16 为独立端口对，在 `HostPorts.ps1` 中只为启用 B 的计划增加监听冲突、归属和防火墙检查，禁止直接落在相机端口或无提示迁移现有端口组。
- Windows 点击「准备连接」后签发 90 秒内有效的单次 128 位随机令牌，Windows 控制台证书的 SHA-256 截断 128 位指纹与令牌拼为固定 52 位 Base32 配对串，本地界面可复制/分组展示，Android MVP 支持粘贴或手输，扫码随后加入。证书由插件管理并以前台账户权限保存私钥，禁止接受系统信任或任意证书作为固定校验的替代。Android 先核对证书指纹，再在 TLS 内提交令牌；Windows 原子验证和消费，客户端在 Windows 就绪应答后才请求采集。Windows 准备连接时选择目标槽位，将令牌绑定该次 UI 授权及当时的串流对象，录音授权仍以令牌为准。主机/串流变化、退出前台、过期或断线即失效。每个监听器限制握手并发及尝试频率，分别给前缀、握手、认证设短超时，达到上限仅拒绝该分支。Android 已运行版本与旧 Windows 访问流程保持兼容，旧宿主拒绝时呈现版本提示。
- TLS 内固定帧头为 type:u8、payloadLength:u16、sequence:u32（大端），PCM 负载为 s16le。接受 `Auth` 16 字节、`Ready` 3 字节（协议版本、格式编号、frameMs）、`Audio` 960 字节、`Stop` 0 字节、`Ping/Pong` 0 字节；认证前只接收 Auth，Ready 代表端点输出和认证均就绪。配对串不出现在 URL、命令行或日志。序列从 0 自增并按 32 位回绕检查，越界、重复和乱序直接关闭；不支持版本或媒体格式直接拒绝。读取要支持 TCP 拆包与合包，长度按类型白名单核对后才读取，固定缓冲，不依据对端长度分配。
- Android 6.0+ 特性门槛，前台 Game 显式点击启动，首次申请 `RECORD_AUDIO`。使用 `AudioRecord` 48 kHz/16-bit/mono，按完整 480 样本拼帧，缓冲与发送线程隔离并启用 TCP_NODELAY。采集设备不支持请求格式时给出明确错误。每端内存队列最多 6 帧，满则丢旧帧；发送若持续阻塞 200 ms 关闭 socket，避免 TCP 堆积造成长延迟。丢帧发生于赋序之前；接收队列溢出只更新诊断计数。接收 20–40 ms 预缓冲，欠载输出零、持续无帧 1 秒停止并重新授权，积压超过 60 ms 丢旧帧。WASAPI 共享事件模式查询混音格式；对 Steam 验证双端格式一致后再写，单声道扩为双声道。输出进行饱和限幅、0 dB 默认、可调 −12 到 +12 dB。压测长会话时记录采集/渲染时钟漂移和欠载；必要时做小幅自适应重采样。 [Android AudioRecord](https://developer.android.com/reference/android/media/AudioRecord)

### 5.2 包与生命周期

`installer/Build-MicAddon.ps1` 输出 `TabletDisplay-VirtualMic-win-x64.zip`，包含 `manifest.json`、`TabletDisplay.MicAddon.dll`、许可说明。清单采用 `id=tablet-display-virtual-mic`、`schemaVersion=1`、`arch=x64`、`version`、`minPanelVersion`、`maxPanelVersion`、`abiVersion=1`、`wireVersion=1` 与文件哈希。施工版本明确指定最低/最高面板版本，上线资产清单给 ZIP SHA-256，面板和脚本双校验。无 ZIP 驱动、ADB、额外运行时或设置写入。

`installer/Install-VirtualMicAddon.ps1` 调用 `installer/MicAddon.ps1`，支持指定本地 ZIP + 预期 SHA-256 的离线安装及 `-Uninstall`。遵循摄像头暂存、互斥、回滚框架；检查固定路径、压缩炸弹限额、重复条目、目录穿越、重解析点、哈希、清单与版本，拒绝 ZIP 内脚本和额外文件。当前安装目录受管理员 ACL 保护，安装/升级/卸载通过同一用户显式提权，释放旧模块后原子切换，失败恢复旧版并保持关闭；完整安装/面板热更新的清单维护与卸载对齐 `Install.ps1` 的相应路径。卸载仅删除自己的包、用户配置与密钥，驱动与声音跟随资产保留；安装、恢复、重新连接均不自动采集。

本机页面沿用控制台访问密钥、来源和 POST 检查。建议 `GET /mic-addon`、`POST /mic-addon/install`、`POST /mic-addon/uninstall`、`POST /mic/session`（prepare/stop/mute/gain/select），状态进入普通页面轮询，配对信息只在有权限的 prepare 响应短时显示。UI 最小项为插件安装/移除、准备连接/停止、设备对、静音、增益、状态指示。状态为未安装、缺设备、关闭、等待确认、接收中、已静音、失败。桌面和 Android 都显示采集中指示，Android 相应位置提供停止入口，系统权限指示独立生效。静音暂停并释放 Android 采集，Windows 清空队列并先停写，再发送静音控制。MVP 可直接使静音等同结束采集，需要双方显式重启，避免增加远端静音命令及自动恢复语义。用户关闭页面时 Android 仍可主动停止，控制台进程退出立即停止；失焦、退后台、锁屏、切换串流、授权变化、休眠或设备失效触发停止，重新打开必须主动操作。

诊断 JSON 增加 `micAddon`，字段 `schemaVersion`、`packageState`、`addonVersion`、`wireVersion`、`sessionState`、`activeSlot`、`endpointKind`、`formatVerified`、`defaultRenderConflict`、`followConflict`、`framesReceived`、`framesDropped`、`underruns`、`queueMs`、`lastErrorCode`。错误码至少有 `driver_missing`、`route_conflict`、`format_mismatch`、`permission_denied`、`auth_rejected`、`device_invalidated`、`protocol_unsupported`。无音频帧、文件、原始设备名、端点 ID、IP、证书、指纹、令牌或自由文本异常。仅保留有界内存缓冲，结束/静音清空并重置计数。稳定录音和导出授权限于用户自己的会议/录音软件操作。

## 6. 分期与验收

| 阶段 | 精确改动面 | 完成证据 |
| --- | --- | --- |
| 2A · Windows 与协议闭环 | 新增根目录 `MicAddonManager.cs`、`MicReturnSession.cs`，新增 `virtual-mic/TabletDisplay.MicAddon.csproj`、`virtual-mic/WasapiMicOutput.cs`；接入 `CameraPreview.cs`、`ControlPanel.cs`、`ControlPanel.html`、`DiagnosticReport.cs`；在 `installer/AudioDefaultEndpoints.cs` 补稳定配对身份，在 `AudioFollowDisplay.cs` 暴露候选/切换校验；`installer/Build-Setup.ps1` 接入编译。 | 合成客户端通过 TLS 写测试接收器，旧伴随协议行为一致。 |
| 2B · Android 把麦克风送入系统 | 新增 `tablet-client/app/src/main/java/com/limelight/MicReturn.java`；修改同目录 `Game.java`、`CameraReturn.java`（共享端口计算）、`tablet-client/app/src/main/AndroidManifest.xml`、`tablet-client/app/src/main/res/values/strings.xml` 及 `tablet-client/app/src/main/res/values-zh-rCN/strings.xml`；以 Game 中的原生控件提供启动/停止。 | 与真实虚拟端点连通，Windows 录音应用可选，权限拒绝、前后台切换和静音可复现。 |
| 2C · 插件交付 | 新增 `installer/MicAddon.ps1`、`installer/Install-VirtualMicAddon.ps1`、`installer/Build-MicAddon.ps1`；修改 `installer/Build-Setup.ps1`、`installer/Install.ps1`，`installer/HostPorts.ps1` 只补共享规则注释或对应测试，无新增 A 端口。 | 隔离目录安装、坏包、并发、升级故障回滚、卸载；Win10/11 测试签名与能力后出候选包。 |
| 后续按实测 | Opus、扫码、后台策略评估、额外合法驱动、隔离的 MicYou CLI 预研。 | 时延或体验数据支持升级选项。 |

离线单测新增 `stage2a/MicAddonChecks.cs` 与 `stage2a/Check-MicAddon.ps1`，Android 使用 `tablet-client/app/src/test/java/com/limelight/MicReturnTest.java`，按需在 `tablet-client/app/build.gradle` 添加工程已经缓存的测试依赖。先用内存输出驱动和合成 PCM，回环 TLS 使用测试证书，验证以下判据。

1. 正常 PCM、拆包、合包、非法类型/长度、序号回绕、重复认证、错误指纹、过期/复用令牌、关闭状态拒绝、握手后无帧退出。两客户端同时提交只有一个成功，旧 TDC1–TDC8 继续原交互，三组端口均无变化。
2. 用替身端点模拟标准 Cable、In 16ch、独立 Cable 和 Steam 两个适配器。测试同设备冲突、默认角色变化、端点消失、格式不匹配、无驱动、任一检测异常、不同设备并发。模拟播放器与麦克风两种频率，采集端仅检出麦克风频率；静音后无残留帧。
3. 三组长度/限幅样本、队列满丢旧、欠载归零、超时释放、断开重连重新授权、卸载与活跃会话互斥。检查诊断 JSON 白名单，串流帧和令牌搜索结果应为空。
4. 离线构建 ZIP 后在替身目录检验 SHA-256、固定清单、路径穿越、重复项、ZIP 超限、平台不支持与旧版/新版兼容、回滚旧版本、无非插件文件写入。沿用摄像头 `stage2a/Check.ps1` 和现有 `stage1/Check-P1.ps1` 做回归。

后续验收入口为 `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File stage2a/Check-MicAddon.ps1`、`stage2a/Check.ps1`，以及从 `tablet-client` 执行 `.\gradlew.bat --offline :app:testNonRootDebugUnitTest`（先以 Gradle 任务表确认 flavor 名）。Windows 10 22H2 与 Windows 11 24H2 x64 至少各测试无设备、有独立设备两种安装状态；Win11 再测试声音跟随与麦克风同时使用的双频隔离、两个不同硬件输入、休眠唤醒、蓝牙音频设备插拔及上游 GUI 共存；可达的 USB 网络与 Wi-Fi 分开测试。会议软件显式选 capture 端，数字串音以另一测试频率低于主频 −45 dBFS 且静音无可辨回流为门槛（同幅信号可另报告 dBc）。用同一时钟的双通道采集同步记录声源参考与虚拟录音端，对 100 次短脉冲做互相关，分别统计稳定 Wi-Fi 的 p50/p95 和受控丢包时的丢帧/恢复。记录连续 30 分钟时延与缓冲上限，验证断网 1 秒内停止、重启不恢复采集，以及所有失败后的屏幕和音频跟随功能。此阶段验收命令与阈值为后续施工规格。
