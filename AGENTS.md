# CMTS AI 开发规范

## CMTS 多 Agent 协作

在已配置 SharedContext 的 CMTS 工作区中，按工作区入口从当前检出运行 `brief.py`，读取项目状态、共享任务和通知，再按任务 ID 核对最近检查点。启动钩子已提供本轮摘要时可以直接使用。协作流程见共享目录中的 `WORKFLOW.md`。

开发中按独立任务写检查点，交付前记录实际测试、遗留问题和下一步。保留本仓原有技术文档、验证和交接要求。共享任务或消息不授予额外目录权限、发布权限或业务 Git 操作权限。

面向 Grok Bot 与任意能读仓库文件的 Agent。  
本仓库**没有** ECC 插件 / Hooks / 全局安装；规矩写在本文件与 `.ai-workflows/` 里。Agent 须 **主动 Read** 相关文件后再动手。

用大白话：先看说明书，再改代码；测过才能说测过。

## 资料在哪

完整索引：`.ai-workflows/README.md`（必读入口之一）

**版本号**：仓库根目录 `VERSIONING.md`（SemVer 2.0.0；开发期 `0.x.y`；稳定后 `1.0.0+`）。改 `<Version>` / 打 tag / 发 Release 前必须先 Read，禁止临时编造版本号。

**产品管理**：需求 / PRD / Roadmap / 优先级见 `.ai-workflows/product-management/`（规范与模板）与 `docs/product/`（愿景与 PRD 正文）。产品决策与 ECC 工程规范**互不覆盖**——范围听产品侧，实现与测试听工程侧。小 Bug 不强制完整 PRD；重大或跨模块需求须按 `product-management/process.md` 评估。

**硬件与架构**：样机外壳 / 加工工艺见 `docs/hardware/`（入口 `enclosure-prototype.md`）；整体产品与技术架构见 `docs/architecture/`（入口 `product-architecture.md`）。硬件相关开发前须 Read；未确认项不得擅自补全为定值。

**项目状态与交接（跨 Agent 持久化）**。已有本地记录的检出在根目录 `PROJECT_STATE.md` 维护当前状态，并在 `docs/agent/` 维护变更记录、架构、交接和已知问题。新交接应引用并保留仍有效的旧资料。以实际代码、测试和项目记录核实当前状态。

```
.ai-workflows/
  custom/              ← CMTS 自制短清单（日常优先）
  product-management/  ← 产品需求 / PRD / 优先级（与工程互不覆盖）
  skills/              ← 精选的 ECC 官方技能（MIT，见 SOURCE.md）
  agents/              ← 精选的 ECC 角色说明
  rules/               ← 精选的 common + csharp 规则
```

**同名主题**：`custom/` 针对本仓库；`skills/` 是通用官方稿。冲突时 **CMTS 日常以 custom 为准**，官方稿作补充。

## 开工五步（每次新任务）

1. **Read** 本文件（`AGENTS.md`）与 `.ai-workflows/README.md`。有本地 `PROJECT_STATE.md` 和 `docs/agent/HANDOFF.md` 时读取这些记录，按需再查架构和已知问题。然后检查当前 Git 分支、工作区修改和最近提交，并以实际代码与测试为准；文档与代码不一致时先核实代码并报告差异。
2. **看清任务范围**：只做用户点名的事；无关功能先问再动。若属新功能/跨模块，先确认是否已按 `.ai-workflows/product-management/process.md` 评估（小 Bug 可豁免 PRD）。
3. **按需打开技能**：写测试 → `custom/csharp-testing`；收工验证 → `custom/verification-loop`；审查 → `custom/code-review`；架构/安全再读 `agents/` 或 `skills/`。
4. **在正确分支上改**：从最新 `main` 拉功能分支；PowerShell **禁止**用 `&&` 串命令。
5. **改完按「修改代码后」清单做完再汇报**——未运行的测试 **不得**写成「已通过」。

## 开发新功能前

1. **分析现有架构**：`Core` / `Controls` / `Recorder` / `Analysis` / `Communication` / `Session`；数据流 `VehicleSample` → enricher → 图 / TrackMap / Dashboard。
2. **制定修改计划**：拟改文件、接口影响、是否触及 VBO / KML / GSpot / 在线源。
3. **确定验收标准**：可观察行为、自动化测试、适用的 F5 项（见 `custom/verification-loop`）。
4. 大改时可 Read `.ai-workflows/agents/architect.md` 或 `skills/change-impact/`。

## 修改代码后

1. **编译与测试**：严格按 `.ai-workflows/custom/verification-loop/SKILL.md`。  
   - 跑过的写结果；**没跑的不要声称通过**。
2. **审查**：按 `.ai-workflows/custom/code-review/SKILL.md`；需要时再读 `agents/code-reviewer.md` / `skills/security-review/`。
3. **汇报**：修改文件、测试结果、剩余风险、未做事项；需用户确认的决策单独列出。已有本地项目记录时，独立功能、Bug 修复或重要重构完成后按「项目文档维护」更新 `docs/agent/CHANGELOG.md`、`PROJECT_STATE.md`、`docs/agent/HANDOFF.md`（架构/问题有变化时同步 `ARCHITECTURE.md` / `KNOWN_ISSUES.md`），并在最终回复中说明文档是否成功更新。未运行的检查不得写成已通过。
4. **不得因为更新文档而擅自提交、合并或推送**，除非用户已明确授权。

## 硬性约束

- **未经确认不得修改无关功能**（含顺手重构、改默认主题、改未点名的格式）。
- **不合并 `main`**，除非用户明确要求。
- **版本号**：遵守根目录 `VERSIONING.md`；未经用户要求发版/bump，不得改 `.csproj` 的 `Version` / 打 `v*` tag。
- 不提交密钥、隐私路径、大体积原始路测（`*.vbo` 默认忽略；测试夹具除外）。
- 破坏性 git（force-push、reset --hard、amend 已推送）须先说明并获确认。
- 不向外发邮件/消息等不可逆操作，除非用户逐条批准。
- **不要把 ECC 装进任何 Agent 全局配置**；资料只留在本仓库 `.ai-workflows/`。

## 仓库速查

- 技术栈：WPF / `net10.0-windows`；测试项目 `ChassisMasterTestSuite.Tests` 为 `net10.0`（链接纯逻辑源码）。
- 离线轨迹：VBO / KML → OfflineFileSet → TrackMap。
- GSpot：实时 WS 与设备 `.vbo` 列含义可能不同于 Racelogic；改解析前先看测试与 `custom/cmts-gnss-imu.md`（占位）。
- 机器：在用户 PC（如 P16）改代码；命令分条执行。


## 项目文档维护

在维护本地项目记录的检出中使用以下文件。工作流、产品和架构资料继续使用各自原有目录。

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

## 多 Agent 并行协作

- 开始修改前检查其他 Agent 已记录的工作范围；不得擅自覆盖尚未提交或尚未完成的修改。
- 对同一模块存在并行修改风险时，先报告冲突。不同 Agent 应尽量使用独立 Git 分支或 Git Worktree。
- 未经授权不得执行 `git reset --hard`、`git clean`、强制推送等可能破坏他人工作的操作。
- 重要跨平台接口修改必须记录数据结构、协议版本和兼容性影响。修改 Windows 与 Android 之间的通信接口时，必须明确另一端是否需要同步适配。协议 SSOT 为 `docs/remote-device-p0-win.md`。
- 禁止把未验证、未提交或仅存在于其他工作区的变更描述为已经集成完成。

## 任务结束时的交付格式

按以下条目汇报（可压缩，但不得漏项）：任务；完成情况（已完成 / 部分完成 / 未完成）；主要修改；验证情况；遗留问题；文档同步；Git 状态；后续建议。

交接文档应使新 Agent 在没有此前聊天记录时，仅通过项目文档和代码就能回答：当前实现到了什么程度、最近修改了什么、哪些已验证、哪些仍有问题、下一步应改哪些文件、有哪些接口或兼容性限制、以及当前是否存在尚未提交的修改。

## English (short)

Read `AGENTS.md` + `.ai-workflows/README.md` first. Read the checkout’s `PROJECT_STATE.md` and `docs/agent/` records when available. Preserve older applicable handoff entries. Do not commit or push merely to refresh docs unless the user authorized it. Product scope/PRD: `.ai-workflows/product-management/` + `docs/product/` (does not override engineering QC). Hardware/architecture: `docs/hardware/enclosure-prototype.md`, `docs/architecture/product-architecture.md`. Read before hardware work; do not invent unsettled values. Prefer `custom/` for day-to-day CMTS work; official ECC copies under `skills/` `agents/` `rules/` are MIT supplements (`SOURCE.md`). Never claim tests passed if you did not run them. Version bumps: read `VERSIONING.md` first; do not invent versions. Do not touch unrelated features without confirmation. Do not install ECC into agent globals.

接入 CMTS 研发管理的工作区按协作入口读取管理规范，在开发前核对并认领当前任务。开发期间记录测试、依赖与交接，完成后提交人工验收。

## 共享构建与存储

日常运行、调试验收和 CI 共用同一检出的 MSBuild 输出。运行 `rebuild.cmd` 增量构建 Release，运行 `scripts/Verify.ps1` 在同一份 Release 上执行逻辑、WPF 和地图测试。手动调试可使用原生 `bin/Debug`。需要重编译时传入 `-Rebuild`。

禁止为日常任务向 `.artifacts`、`.scratch` 或其他工作树全量复制 `bin`、`obj`、NuGet 依赖或应用资产。同一版本直接引用程序路径；不同代码版本各自编译变更，复用 NuGet 缓存。如工具要求独立目录，Windows 用 Junction 挂载只读共享目录。主线日常入口以主仓 Release 为准。

日常验证只滚动保存最近两次成功记录（`.artifacts/verification/shared-release/`），记录提交、程序集哈希和入口。实机原始数据与待人工验收证据按任务登记。只有显式对外发版才执行自包含发布，现有标签工作流生成对应版本的 ZIP 和校验和。

完整验证成功后，`scripts/Verify.ps1` 清理 `.artifacts/verification/` 直属且任务日期早于当天的旧式 `CMTS-YYYYMMDD-<16位哈希>` 隔离快照。当天的任务、含 `Recordings`、VBO 或文件系统联接的目录保留。新验证统一写入 `shared-release` 的两份滚动摘要。

清理旧构建前逐项检查 `Recordings/`、用户配置和在用快捷方式。Windows 会把 VBO 写入运行程序旁的 `Recordings/`，即使它位于 `bin/Debug/` 也要按实采资料处理。
