# 屏幕扩展 Windows 安装与卸载

## 安装和恢复

在原生 x64 Windows 的当前桌面账户下运行 `TabletDisplay-Setup.exe`，按系统提示提权。虚拟摄像头和麦克风是按需安装的插件。覆盖更新保留配对和配置。只需解包时用 `TabletDisplay-Setup.exe --extract <新目录>`。

- `TD_SETUP_12` 表示控制台可用。安装程序无法核实当前桌面账户，或 Windows 的播放、录音各三个默认角色中至少一个没有可恢复的设备，所以跳过声卡安装。依赖 VB-CABLE 的声音跟随可能不可用。可先连接副屏。若需要该功能，请在「设置 → 系统 → 声音 → 更多声音设置」检查播放和录制设备、默认设备及默认通信设备，接好所需设备后用原桌面账户重新安装。无需为了安装而更改不希望更改的默认设备。
- 交互安装将以上提示作为信息显示。静默安装仍返回 12。20 表示声卡失败且已回滚，21 表示事务未恢复，需用原账户重跑同一安装包。3010 表示按提示重启后重试。
- `TD_MTT_PIPE_UNAVAILABLE` 或 `TD_MTT_TARGETS_MISSING` 表示虚拟显示驱动未及时响应或第二个目标未出现。重启 Windows 后重新安装，仍失败请提供错误码、安装器版本和系统版本。
- 控制台支持本地预览、复制脱敏摘要和导出诊断文件。上传需另行预览和确认。请勿发送配对文件、证书或密钥。

## 卸载与彻底清理

1. 先结束两路串流并退出控制台。彻底卸载会清理本产品自有数据，请先单独备份需要保留的设置、配对及日志。
2. 在「设置 → 应用 → 已安装的应用」中选择「屏幕扩展 → 卸载」，或直接双击安装目录（默认为 `C:\Program Files\TabletDisplay\`）中的独立卸载程序 `卸载屏幕扩展.exe`。交互确认后统一执行彻底卸载并展示实时进度条。
3. 命令行兼容 `TabletDisplay-Setup.exe --uninstall` 与 `TabletDisplay-Setup.exe --purge`（均进入彻底卸载流程）；静默参数 `--uninstall --quiet` 可供自动化脚本调用。安装位置支持在安装前置向导中自定义（默认 `C:\Program Files\TabletDisplay`，已存在受管安装时锁定原目录执行原地覆盖升级）。
4. 彻底卸载清理可核实的产品服务、进程、插件、规则、任务、快捷方式、注册项、宿主文件，以及本产品固定白名单内的配对凭据、日志、当前用户设置与临时下载缓存；任何未知文件、被替换的程序文件、旧原型工作目录、其他 Windows 账户数据及归属不明的内容均会保留并以 `TD_RETAINED` 报告（退出码 13）。新装驱动按管理员记录、硬件标识、首次安装时间和驱动包散列核验，不强制卸载共用驱动。请另行核对其他 Windows 账户的本地数据和安卓端配对。
5. 取消返回 1223。提示占用时退出相关程序，重启后再次运行原包的 `--purge`。3010 须重启再运行，13 表示存在保留项。系统设置启动的自复制卸载器以最后一个窗口的结果为准。若存在未完成的音频恢复事务，先用原账户运行正常安装。
6. 未获可信记录的旧设备及驱动包、共用 Sunshine、Steam 音频设备、共享运行库、迁移备份及未知文件均需另行核对。请保留仍在使用的组件。确认独占后可通过原厂卸载器或设备管理器处理。检查 `%ProgramFiles%\TabletDisplay`、`%ProgramData%\TabletDisplay` 和原账户的 `%LOCALAPPDATA%\TabletDisplay`，只处理已确认归属的文件。遇到链接、目录权限异常或同名第三方服务应先核对实际路径，勿递归删除或放宽权限。临时自复制卸载器退出后可能留下 `%TEMP%\TabletDisplay-Uninstall-<随机标识>`，核对文件后可手工清理。

## 旧原型原地升级（非提权安全入口）

仅适用于 `D:\Projects\TabletDisplayLauncher` 的已迁移旧原型。该目录仍由 `SunshineService` 使用，且其目录及父目录 `D:\Projects` 通常由 RID 500 拥有并允许 `Authenticated Users` 修改，**严禁提权运行 `--release-update` 覆盖该目录，严禁放宽或修改目录 ACL**。彻底卸载不会自动删除这个工作目录。

1. 先结束所有串流并退出控制台，备份 `D:\Projects\TabletDisplayLauncher` 与原 Sunshine 配置。
2. 确认没有另一份完整的受管安装（无 `TabletDisplayHostService`、无卸载注册表项；若 `C:\Program Files\TabletDisplay` 仅包含单个辅助文件 `VirtualAdapterTask.exe`，系统会识别为辅助目录而非完整受管安装，升级过程保持该文件不动；若该目录还包含其他文件或受管安装，会以 `TD_UPDATE_CONFLICT` 拒绝）。
3. 核对下载的新版 `TabletDisplay-Setup.exe` 与官方 `SHA256SUMS.txt` 中的 64 位 SHA-256 散列。
4. 在**未提权的普通用户 64 位 Windows PowerShell** 中运行新版随附脚本（不要使用管理员权限）：
   `powershell.exe -NoProfile -ExecutionPolicy Bypass -File Update-Prototype.ps1 -Setup .\TabletDisplay-Setup.exe -Sha256 <64位SHA-256>`
5. 按提示核对后输入 `YES` 继续（输入其他内容则取消并返回 `1223`，不改动任何文件）。脚本仅从已校验的安装包载荷中提取并原子替换 `ControlPanel.html` 与 `CameraPreview.exe`，若第二个文件因占用替换失败会自动回滚第一个文件；原文件备份保留在目录内的 `.panel-backup-<随机标识>` 中。
6. 成功后返回 `11`，服务 `SunshineService`、配对文件、`existing-sunshine.json`、`sunshine.conf` 及 `C:\Program Files\TabletDisplay\VirtualAdapterTask.exe` 均保持原样，不会创建另一份卸载入口。重新从原目录打开控制台并核对版本、配对、摄像头及串流。

若在旧原型内点击控制台更新或对旧原型运行 `--release-update`，程序会直接拒绝并提示 `TD_UPDATE_PROTOTYPE`（或双安装冲突 `TD_UPDATE_CONFLICT`），引导改用上述非提权 `Update-Prototype.ps1`。若出现 `TD_UPDATE_LINK`、`TD_UPDATE_PROFILE`、`TD_UPDATE_HASH`、`TD_UPDATE_USER`、`TD_UPDATE_BUSY` 或 `TD_CLEANUP_ACL`，请先核对路径无目录联接/符号链接、迁移日志与配置完整、安装包散列一致、未提权且控制台已退出，切勿修改日志或放宽权限绕过校验。
