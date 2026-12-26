# CMTS Windows

## CMTS 多 Agent 协作

在已配置 SharedContext 的工作区，从当前检出运行 `python -X utf8 -B D:/CMTS/SharedContext/brief.py`，也可沿用当轮启动摘要。按 `D:/CMTS/SharedContext/WORKFLOW.md` 核对任务、工作树、依赖和授权。交付时记录实际通过的检查和待验收项，保留他人的未提交改动和有效的历史证据。

## 开发验证与交付

日常运行、调试验收和 CI 共用同一检出的 MSBuild 输出。运行 `rebuild.cmd` 增量构建 Release，运行 `scripts/Verify.ps1` 在同一份 Release 上执行逻辑、WPF 和地图测试。手动调试可使用原生 `bin/Debug`。需要重编译时传入 `-Rebuild`。

禁止为日常任务向 `.artifacts`、`.scratch` 或其他工作树全量复制 `bin`、`obj`、NuGet 依赖或应用资产。同一版本直接引用程序路径；不同代码版本各自编译变更，复用 NuGet 缓存。如工具要求独立目录，Windows 用 Junction 挂载只读共享目录。主线日常入口以主仓 Release 为准。

日常验证只滚动保存最近两次成功记录（`.artifacts/verification/shared-release/`），记录提交、程序集哈希和入口。实机原始数据与待人工验收证据按任务登记。只有显式对外发版才执行自包含发布，现有标签工作流生成对应版本的 ZIP 和校验和。

完整验证成功后，`scripts/Verify.ps1` 清理 `.artifacts/verification/` 直属且任务日期早于当天的旧式 `CMTS-YYYYMMDD-<16位哈希>` 隔离快照。当天的任务、含 `Recordings`、VBO 或文件系统联接的目录保留。新验证统一写入 `shared-release` 的两份滚动摘要。

清理旧构建前逐项检查 `Recordings/`、用户配置和在用快捷方式。Windows 会把 VBO 写入运行程序旁的 `Recordings/`，即使它位于 `bin/Debug/` 也要按实采资料处理。

小改做受影响的最小验证。解析或数据改动跑样例和相关单测，界面从实际入口走一遍，协议或跨模块改动扩大到受影响链路。实窗试用时固定候选，用独立入口或 PR 交付，记录版本、操作、检查结果及待验收项。

人工验收绑定候选提交。主线更新后，该候选已完成的人工验收仍有效。合入前在最终集成版本做完整构建、整仓回归和必要的实窗或设备验收。已验收的部分仅对受集成影响的项目发起人工复测。未运行、缺环境或尚待用户确认的检查记为待验收。提交、合入、推送、安装和发布按当次授权办理，完成验收后再标记 Done。

## 业务判断

跨端协议在 [Windows 协议约定](docs/remote-device-p0-win.md) 维护，记录对端影响和版本兼容性。GNSS 缺测、水平方向或时间域发生变化时用实际数据来源核对，明确数据来自仿真、回放还是实测。凭据、隐私和原始路测留在受控目录。

版本与发布决策按 [版本策略](VERSIONING.md)，重大或跨模块需求按 [产品流程](.ai-workflows/product-management/process.md) 评估。实物变更先核对 [样机资料](docs/hardware/enclosure-prototype.md) 和已确认的数据。按改动使用 [验证入口](.ai-workflows/README.md)，本机状态和交接按共享简报定位。

## Win 主检出的本机记录

在已有本机状态与验收资料的 Win 主检出，按以下条款和「项目文档维护」读取和交接。

**项目状态与交接（跨 Agent 持久化）**：根目录 `PROJECT_STATE.md` 只记当前有效状态；`docs/agent/` 下维护 `CHANGELOG.md`、`ARCHITECTURE.md`、`HANDOFF.md`、`KNOWN_ISSUES.md`。已有交接稿（如 `docs/GROKBOT_HANDOFF_*.md`）继续保留，新交接写入 `docs/agent/HANDOFF.md` 并引用旧稿，不得覆盖抹去有效内容。本地文件是项目进度的主要事实来源，不得只靠聊天记忆。

### 开工读取

1. **Read** 本文件（`AGENTS.md`）、`.ai-workflows/README.md`、`PROJECT_STATE.md` 与 `docs/agent/HANDOFF.md`；按需再读 `docs/agent/ARCHITECTURE.md` 与 `docs/agent/KNOWN_ISSUES.md`。然后检查当前 Git 分支、工作区修改和最近提交，并以实际代码与测试为准；文档与代码不一致时先核实代码并报告差异。

### 交付维护

3. **汇报**：修改文件、测试结果、剩余风险、未做事项；需用户确认的决策单独列出。独立功能、Bug 修复或重要重构完成后，还须按「项目文档维护」更新 `docs/agent/CHANGELOG.md`、`PROJECT_STATE.md`、`docs/agent/HANDOFF.md`（架构/问题有变化时同步 `ARCHITECTURE.md` / `KNOWN_ISSUES.md`），并在最终回复中说明文档是否成功更新。未运行的检查不得写成已通过。

交接文档应使新 Agent 在没有此前聊天记录时，仅通过项目文档和代码就能回答：当前实现到了什么程度、最近修改了什么、哪些已验证、哪些仍有问题、下一步应改哪些文件、有哪些接口或兼容性限制、以及当前是否存在尚未提交的修改。

Read `AGENTS.md` + `.ai-workflows/README.md` first. Project state lives in `PROJECT_STATE.md` and `docs/agent/` (CHANGELOG, ARCHITECTURE, HANDOFF, KNOWN_ISSUES); do not overwrite older valid handoff files.

## 项目文档维护

在本仓库维护以下状态文件（与 `.ai-workflows/`、`docs/product/`、`docs/architecture/` 并存，不互相覆盖）：

| 文件 | 作用 |
|------|------|
| `AGENTS.md` | Agent 工作制度（本文件） |
| `PROJECT_STATE.md` | 当前有效状态，不累积流水账 |
| `docs/agent/CHANGELOG.md` | 功能与重要修改，时间倒序，不得删除已有有效记录 |
| `docs/agent/ARCHITECTURE.md` | 已核实的系统架构与技术决策；仅在实际架构变化时更新 |
| `docs/agent/HANDOFF.md` | 跨 Agent 交接；须区分「已完成 / 部分完成 / 未完成 / 未经验证」 |
| `docs/agent/KNOWN_ISSUES.md` | 已知问题与技术债；解决后更新状态，不直接抹除重要历史 |

规则：

- 文档用 Markdown、中文撰写，技术标识符保留原文；简洁、可检索，避免无意义长文。
- 所有记录必须基于真实代码和实际验证结果，禁止虚构完成情况。
- 共享文档发生冲突时，保留双方有效记录并合并，不得简单覆盖其他 Agent 的有效内容。
- 无法写入文件、存在 Git 冲突、权限不足或工作区不可访问时，必须明确报告，不得假装已经同步成功。

<!-- adf:start -->
## ADF 自动路由与经验反馈

- 遵循本项目现有流程。非简单的规划、开发、排障与验收任务，无需用户点名，先从可信的 ADF_ROOT 或已授权的全局 ADF 配置读取 `skills/adf-router/SKILL.md` 和同版 `skills/adf-router/references/registry.json`。项目指定版本优先。全局与项目入口合并执行一次。
- 按当前交付物自动选择并读取 `skills/<id>/SKILL.md`，在任务授权内应用。每阶段零或一个主项，必要时最多两个辅助项。进入验收或出现新证据缺口时重选，已读内容复用。简单任务可跳过，无匹配时按需查 ADF 首页或沿用项目方法。缺失、不可访问或未授权时继续项目流程，不虚报使用。
- 只问选型则只给建议，预研、只读和禁止操作等限制持续有效。路由不扩大权限，不据此安装、付费、传输数据、改配置、派工或发布。交付前由主交付者一次性评估可复用的证据、反例与限制。命中时读 ADF 的 AGENTS.md 和 docs/feedback.md，先查重、脱敏，仅在已有授权时向私有 ADF 提交候选 Issue 或增量评论，不直接改主线。无法反馈时只在允许的私有位置留待同步摘要。公开材料不得披露私有来源、地址与回执。
<!-- adf:end -->
