# 屏幕扩展 Windows 安装与卸载说明

本项目 Windows 安装包支持全新部署、覆盖更新与标准卸载。

## 1. 运行与安装方式

- **首次安装**：双击运行 `TabletDisplay-Setup.exe`，按 UAC 提示授权即可自动部署虚拟显示驱动、Sunshine 服务、控制面板及虚拟摄像头组件，并于系统注册表注册卸载入口。
- **覆盖升级**：直接运行新版 `TabletDisplay-Setup.exe`，自动更新控制台核心文件并刷新持久化卸载入口，保留既有配对密钥（`pairing-secret`）及 Sunshine 运行配置。
- **命令行解包**：`TabletDisplay-Setup.exe --extract <输出目录>`。

## 2. Windows 设置标准卸载

- 在 Windows 11「设置」→「已安装的应用」（或控制面板「程序和功能」）中找到「屏幕扩展」，点击「卸载」。
- 卸载程序自动清理：
  - 应用注册表卸载入口（`HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay`）
  - 虚拟摄像头 COM 注册
  - 桌面快捷方式（严格核验归属）
  - 本项目配置的防火墙入站规则及计划任务
  - 本项目专有文件与运行进程（`CameraPreview.exe` 等）
- **安全保留原则**：
  - 严格保留配对凭据（`pairing-secret`、`credentials/cacert.pem`）
  - 严格保留第三方共用组件（Sunshine 服务配置与系统显示驱动）
  - 拒绝误删任何不明归属或外部路径
  - 支持重复执行与幂等重试
