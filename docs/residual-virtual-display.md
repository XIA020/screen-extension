# 残留虚拟副屏排查与验收

## v0.4.1 残留链路

- 串流结束后，控制台在空闲计时器中按槽位回收。旧主路读取既有目标记录，或由当前可移动显示器推断。保存的主路目标无法解析、实际启用的是另一个目标，或者候选被第二路占用时，主路查询可能返回空。旧副路在受管安装中依赖 `runtime.json`，脚本也要从记录识别副路的精确目标。进程在写入记录前中断、记录丢失，或借用目标流程按设计删除记录并保留显示路径时，活动目标可能留在桌面。断网后若查看器或 UDP 串流监听还存在，回收会继续延期。基线 `ControlPanel.cs:954`、`ControlPanel.cs:1097`、`ControlPanel.cs:1852`、`ControlPanel.cs:1928`、`Start-SecondDisplay.ps1:968`、`Start-SecondDisplay.ps1:1004`、`Start-SecondDisplay.ps1:1160`。
- 旧退出钩子处理专用音频捕获及身份，普通第二路和未绑定目标没有对应退出回收。控制台崩溃会跳过正常退出。旧休眠恢复按已占用槽位和休眠前独立目标尝试补挂，范围是已有串流。基线 `ControlPanel.cs:1650`、`ControlPanel.cs:1713`、`ControlPanel.cs:3497`、`Start-SecondDisplay.ps1:858`。
- CCD 启用路径为临时应用，布局移动可带 `SDC_SAVE_TO_DATABASE` 写入拓扑，分辨率修改也可更新注册表。Windows 可能在重启、唤醒或重新枚举时使用既有已保存布局。安装器写入驱动配置，驱动提供可用目标与桌面是否启用目标是两个状态。产品服务设为自动启动，并在桌面会话中监督重启 Sunshine。服务重启与虚拟目标可用性可同时变化，服务代码本身没有 CCD 应用调用。基线 `DisplayPaths.cs:334`、`DisplayPaths.cs:460`、`ScreenArrangement.cs:105`、`installer/Install.ps1:1910`、`installer/ProductHost.ps1:29`、`installer/TabletDisplayHostService.cs:42`。[微软 CCD API 说明](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setdisplayconfig)
- 控制台通过 CCD 获得活动路径，但主、副槽位的标记依赖 `ReadPrimaryDisplay`、`ReadSecondaryDisplay` 和可移动显示器推断。浏览器的布局图只渲染主屏和有查看器的副槽位。没有查看器时，活动的独立 MttVDD 目标可能仍出现在 Windows 显示设置，却没有控制台条目。基线 `DisplayPaths.cs:251`、`ControlPanel.cs:927`、`ControlPanel.cs:954`、`ControlPanel.cs:3167`、`ControlPanel.html:1285`。

以上机制来自源码核对。现有历史记录只提供了 `DISPLAY31` 的表现，无法确定该次具体由哪次布局保存、掉线、进程退出或驱动重枚举触发。

## 修复与保护范围

- `DisplayPaths.cs:566` 从活动 CCD 路径识别 MttVDD 和 Parsec，脱离槽位缓存。独立状态进入 `/state`，浏览器显示目标名称、保护状态和清理结果。清理仅接受回环控制台的同源 POST，同时校验会话 `key` 和 `Origin`。脱敏诊断增加计数、可清理数和状态。见 `ControlPanel.cs:633`、`ControlPanel.cs:670`、`ControlPanel.html:1224`、`DiagnosticReport.cs:134`。
- `ControlPanel.cs:1873` 使用启动、启用和唤醒保护期，自动清理还要求同一布局连续空闲至少 8 秒。任意槽位查看器、待连接预留、任意串流 UDP 端口、网络状态不可查询或音频切换均延期。显式启动第二路可把保留状态写入现有运行记录。正常退出沿用同一安全检查。见 `ControlPanel.cs:1920`、`ControlPanel.cs:3609`、`Start-SecondDisplay.ps1:1070`、`Start-SecondDisplay.ps1:1168`。
- `DisplayPaths.cs:574` 只移除独立且精确键唯一的虚拟目标，保护 `(0,0)` 主源、物理屏和克隆组。必须能确认保留一路具有可识别设备路径的有效非受管主显示。应用前验证 CCD 配置，重新查询布局与串流，将保留路径的当前模式原样保存。空闲第二路脚本仅回收捕获进程和运行记录，拓扑由精确目标清理负责。见 `DisplayPaths.cs:465`、`DisplayPaths.cs:588`、`ControlPanel.cs:2075`。
- `ScreenArrangement.cs:61` 在移除前记录当时位于待清理屏幕的可见顶层窗口，先由 Windows 重排。仍完全离开所有活动显示区域的普通窗口会尝试无焦点移动到主屏工作区。最小化、隐藏、其他虚拟桌面和最大化窗口沿用系统行为。

## 后续实机复验

1. 在隔离测试机保留一个独立活动 MttVDD 目标并清除槽位记录，冷启动控制台。分别验证手动清理、自动清理、正常退出及重启后 CCD 保存效果。
2. 将 Clash Verge 或青云梯的普通窗口留在目标区域，分别验证 Windows 重排和补救移动。补测最大化窗口、混合 DPI、负坐标显示器和跨屏窗口。
3. 保留物理主屏与外接屏，分别覆盖主屏同源克隆、非主屏克隆、单路串流、双路串流、突然断网、睡眠恢复及 Sunshine 自启重启。确认无活跃查看器时才回收合格的独立目标。
4. 在旧版 Parsec 路径验证清理后再次连接，核对驱动重新枚举。人工显式启动第二路后重开控制台，确认保留标记生效，显式停止后可重新清理。
5. 导出诊断，核对 `display.orphaned` 的聚合值。通过诊断上传离线夹具核对预览内容和提交正文。

工单仅执行离线验证。未调用真实拓扑修改、未修改宿主驱动配置、未重启宿主服务。
