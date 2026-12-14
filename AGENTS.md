# 项目协作

续接前读取 `handoff/tablet-display.md` 并核对实机状态。有重要进展、关键决定、阻塞或交接时更新文件。适用于 Codex、DeepSeek Harness 和参与本项目的其他代理。

- Orca 主会话按 `handoff/orca-coordinator.md` 设置验收标准、分派、交叉验收和续接。用户说「创建新主对话」或「创建新主会话」时执行其中的换班流程。

- 派工、续派和启动新主会话时，使用 handoff/orca-coordinator.md 中的新工作区选择器，并核对回执中的工作区。

## 文档约定

- 开工前先读 `docs/SPEC.md` 与 `docs/PROGRESS.md`。
- 实机验收严格遵循 `docs/ACCEPTANCE_SPEC.md`，以根目录 `verify_release.ps1` 为唯一增量验收脚本（只增不改）。
- 完成一个可验收的小块后更新 `docs/PROGRESS.md`，并 `git commit`。
- 对话尽量短，任务完成后可以关掉会话，靠这三份文档接续。
