# VisionPro Copilot（GitHub Copilot 版）交接说明

更新日期：2026-12-18，接续 2026-12-17 的交接。用户是 sg186247，平时用中文交流（文档有中、德、英三种语言）。回答尽量简洁，汇报用中文，说明哪些已验证、哪些还没验证。

## 1. 代码位置（只改这两个 worktree）

| 仓库 | 本地 worktree | 分支 | GitHub 上的最新提交 |
|---|---|---|---|
| 前端 VppEasyBuilder（WPF, net48, x64） | `C:\Users\sg186247\.copilot\copilot-worktrees\VppEasyBuilder\feat-github-copilot` | `feat/github-copilot` | 本文件所在的提交 |
| 驱动 Cognex-VisionPro-AGI（MCP 服务器 + 知识库） | `C:\Users\sg186247\.copilot\copilot-worktrees\Cognex-VisionPro-AGI\sg186247-sggit-fictional-spoon` | `feat/github-copilot` | `6b2543d` |

- 两个仓库都已推送，没有未提交的改动。远程地址是 `github.com/Yao1yuan/...`。
- 另外两个版本是 `master`（Claude 版）和 `feat/kiro-cli-model-selector`（Kiro 版），不要合并进来。
- 桌面上的 `Desktop\code\Cognex-VisionPro-AGI` 和 `Desktop\code\VppEasyBuilder-feat-kiro-cli-model-selector` 都是过时的副本。
- 用户明确同意过推送（“你自己推送”）。之后再推送前最好也说一声。

## 2. 环境与命令

- dotnet SDK 8.0.428 不在 PATH 里：`C:\Users\sg186247\AppData\Local\Kiro-Cli\tools\dotnet\dotnet.exe`。
- 驱动编译（在驱动 worktree 下运行）：
  ```powershell
  $dn='C:\Users\sg186247\AppData\Local\Kiro-Cli\tools\dotnet\dotnet.exe'
  $ra="$env:USERPROFILE\.nuget\packages\microsoft.netframework.referenceassemblies.net48\1.0.3\build"
  & $dn msbuild VppDriver\VppDriver.csproj /p:Configuration=Release /p:Platform=x64 "/p:TargetFrameworkRootPath=$ra\"
  ```
- 前端编译：`& $dn build VppEasyBuilder.csproj -c Release -p:Platform=x64 "-p:VppDriverOutputDir=<驱动worktree>\VppDriver\bin\x64\Release"`。Debug 也要编一次，因为 `CopilotIntegration` 和 `LiveCases` 用的是 `bin\x64\Debug\net48\driver` 里的驱动。
- 一键打包：`powershell -ExecutionPolicy Bypass -File .\build.ps1 -DriverRepo <驱动worktree> -Contact "姓名 <邮箱>"`。输出到 `dist\`（已加入 gitignore）。
- Python 用 conda 环境：`C:\Users\sg186247\miniforge3\envs\vpro_kb\python.exe`。
- Copilot CLI：`C:\Users\sg186247\AppData\Local\copilot-sdk\cli\1.0.126-4\copilot.exe`（版本 1.0.128）。
  - 账号只提供 `auto`，实际会选 `MAI Code 2 Flash` 或 `GPT-6 Luna`。
  - 跑真实对话会消耗用户额度，先告诉用户。
- VisionPro 9.6 已安装（程序集 71.0.0.0），示例在 `C:\Program Files\Cognex\VisionPro\Samples\QuickBuild`，图像库在 `...\VisionPro\Images`。
- 知识库：`%TEMP%\vprohelp\visionpro_all.db`（9.6，37,207 段）。临时目录里的文件可能被清掉，丢了就用 `vpro_doc/build_kb_all.py --docs_dir` 重建（先把 `VisionPro.Documentation.chm` 复制到不含空格的路径，再用 `hh.exe -decompile` 解包）。Release 驱动目录里没有数据库，手动启动程序时要设置 `VPRO_KB_DB`。
- 程序设置 `%LOCALAPPDATA%\VppCopilot\config\settings.json`：今天改成了 `Model=auto`，CLI 指向 1.0.128。原设置备份在同目录的 `settings.json.bak-20261218`。
- 测试工程副本：`C:\Users\sg186247\VppCopilotTest\test.vpp`（“数孔”示例）。从这个目录启动程序会自动打开它。
- PowerShell 注意事项：
  - 双引号字符串里不能写 `\"`。
  - `.ps1` 被执行策略禁止，用 `powershell -ExecutionPolicy Bypass -File` 运行，或者改用 Python。
  - 用户的终端是 cmd，cmd 里路径要用双引号，不能用单引号。
  - 写入文件后马上编译，偶尔会读到旧内容，先 `Start-Sleep 1`。
- VisionPro 注意事项：
  - `new CogImage8Grey(w, h)` 不会清零像素，合成测试图必须逐个像素赋值。
  - PowerShell 遍历 `CogToolCollection` 拿到的是键值对，要按序号 `Tools.Item(i)` 取。
  - “数孔”这类工程反序列化要 60 s 左右，加载期间 CPU 很低（在等授权服务），窗口会显示“无响应”，不是卡死。

## 3. 测试

| 测试 | 命令 | 当前结果 | 额度 |
|---|---|---|---|
| 驱动单元测试 | `dotnet run --project tests\BlobArea\BlobArea.csproj` | 180/180 | 不用 |
| 驱动编辑工具（MCP） | `python tests\McpEdit\check_edit_tools.py`（先编 Release） | 23/23 | 不用 |
| 检索基准 | `tests\KbEval <db>` | 未变（组合 81%） | 不用 |
| 前端离线 | `tests\CopilotIntegration` 编译后运行 exe | 40/40 | 不用 |
| 前端真实驱动 | 同上 `--load-sample <vpp>`：加载并暂存一个 PMAlign 提案 | 通过 | 不用 |
| 前端真实会话 | 同上 `--copilot <cli> --live` | 52/52 | 少量 |
| 单个问题 | 同上 `--copilot <cli> --ask "<问题>" [--sample vpp]` | — | 少量 |
| 真实案例回归 | `tests\LiveCases`，见其 README | 55/56（唯一失败已改用例）| 约 5 分钟 |
| 从零搭建 | `tests\BuildCases\build_case.py <case>`；`--evaluate <ws>` 只打分 | 见第 5 节 | 多 |

## 4. 今天完成并推送的内容

### 4.1 前端（按提交顺序）

- `e1aa8ee` **长驻 ACP 会话**：每个对话只启动一个 `copilot --acp` 进程，驱动和已加载的工程在消息之间一直保留。新增 `Models/CopilotSession.cs`（启动、发送、取消、切换模型，拒绝权限请求）和 `Models/CopilotTurn.cs`（解析 ACP 更新），删除了 JSONL 的 `CopilotStreamReader`。重置、打开其他 VPP、保存、撤销、外部修改、驱动超时都会重建会话。停止时先发 `session/cancel`，10 s 后结束进程树。实测第二条消息的工具调用从 29 s 降到 0.0 s。
- `37e31cb` 审阅模式开放 `vpp_inspect`，新增 `--ask` 测试入口。
- `b261d5c` **四种审阅提案**：`ReviewedBlob` 改名为 `ReviewedProposal`，摘要、试运行结果和校验都按 kind 区分。编辑器改动检测也覆盖 PMAlign/Caliper 参数。
- `8dddb5c` `tests/LiveCases`：6 个真实案例、7 轮对话，只检查确定性的事实（项目调用次数 `max_project_calls`、提案内容、工程文件不变等）。
- `cef172c` 文档里不存在的 `smoke_mcp.py` 换成了实际存在的测试。
- `24525e7` **显示实际模型**：订阅 `assistant.usage` 事件，完成那一行显示例如 `Model: MAI Code 2 Flash (auto)`。
- `9099ba5` **一键打包** `build.ps1` 和说明模板 `packaging/README-package.txt`。
- `a5a8e15` 修复：根对象是单个 `CogJob` 的工程（QuickBuild 示例）现在显示它的工具组。之前会报 `Failed to instantiate CogJobEdit`，左侧一片空白。
- `7cbd540` `tests/BuildCases`：从零搭建的实验（见第 5 节）。

### 4.2 驱动

- `e01d47d` **`vpp_inspect(tool_id)`**：一次返回一个工具的关键参数（Blob、PMAlign、Caliper、Fixture、ToolBlock/ToolGroup/Job），每项带 `path`、`value`、`help_id`。只有帮助文档写明了条件的参数才带 `depends_on`/`active`，条件都来自 9.6 知识库，没有凭记忆写。了解“数孔”工程的工具调用从 17 次降到 8 次。
- `d5ef2d3` **审阅流程通用化**（`ReviewedSetting.cs`）。`vpp_plan_change` 的 `kind` 有四种：
  - `blob_area`（默认）
  - `blob_threshold`：要求 `Mode = HardFixedThreshold`
  - `pmalign_accept`：0–1，要求模板已训练
  - `caliper_contrast`：0–255，试运行检查每条边缘对比度 > 新值

  所有类型共有的检查：参数被绑定时拒绝；暂存时除目标参数外，`vpp_inspect` 报告的参数都不能变。
- `d233766` 拆分 `Program.cs`，纯粹搬移、行为不变：新旧驱动对 33 个 MCP 调用的返回逐字节一致。删除 `Program.bak.cs`。
- `dabe62e` 删除旧的构建产物：`.claude/skills/visionpro-expert/scripts`（带旧授权检查的 exe/pdb、Cognex XML、旧 HTTP 客户端）和 `Program.cs.bak`。它们仍在 git 历史里。
- `6b2543d` **直接编辑模式的易用性**：
  - `vpp_add_terminal` 支持 `tool_type=Input/Output`。
  - `vpp_add_binding` 绑定存到目标对象上，支持 `Inputs.X`/`Outputs.X`；运行前就绑定结果（`… is Nothing`）时保留绑定。
  - 编辑失败后恢复到上次保存的状态（`ProjectSession.Reload`），不再清空工程。
  - 属性路径可以调用无参数的 `Get*()`，例如 `Results.GetBlobs().Item[0].Area`。
  - 新增 `vpp_run_series`，在整个图像库上逐张运行。
  - skill 新增“搭建应用”规则。

## 5. 从零搭建实验（2026-12-18，GPT-6 Luna）

三个 QuickBuild 示例都只描述目标，从只有一个 `InputImage` 输入的空 ToolBlock 开始，在原图像库的全部图像上评分。“对”指和图上实际看到的一致：

| 用例 | 模型做法 | 模型对 | 原示例对 | 用时/调用/失败 |
|---|---|---|---|---|
| `pads` 数化妆棉 | 用脚本统计灰度峰值，没用 Caliper | 2/5 | 5/5（作为参考） | 3 分钟/45/2 |
| `pmblob` PMAlign→Fixture→Blob | 和原示例结构相同 | 4/4 | 4/4 | 5 分钟/135/12 |
| `holes` 数孔 | PMAlign+Fixture+2 个 Blob | 3/6 | 2/6 | 9.5 分钟/229/20 |

主要问题：只在一张图上验证；搭建用的工具不好用（约 30 次失败调用）；逻辑都写进了脚本。驱动的改进（`6b2543d`）就是针对这些问题做的。**改进后还没有重跑**，用户说过不用再跑。下次可以用 `build_case.py` 重跑并自动对比。

## 6. 还没验证或没做的

- **WPF 界面没有完整手动测试**。用户打开过程序（发现了 CogJob 显示的问题，已修复），但没有反馈以下几项：
  - 第二条消息是否明显更快
  - 回答中途停止
  - PMAlign/Caliper 提案走一遍试运行、保存、撤销
  - 完成那一行是否显示模型
- 大工程在 UI 线程上反序列化，界面会冻结约一分钟。可以改成后台反序列化，再在 UI 线程上创建编辑器。还没和用户确认要不要改。
- 通用提案（`kind: "property"`，任何单个视觉工具的数值/布尔/枚举参数）已经讨论过方案，用户还没决定。另一个选项是先扩展 `vpp_inspect` 覆盖 FindLine/FindCircle 等工具。
- git 历史里还有旧 exe（带旧授权检查）。彻底清除需要改写历史并强制推送，要用户决定。
- 驱动 csproj 还是旧格式；前后端的版本对应关系没有固定；知识库还没有作为 GitHub Release 附件发布。
- `dist\VisionProCopilot-copilot-20261218-9099ba5.zip` 是今天用脚本打的包，联系方式还是占位符，而且不包含 `a5a8e15` 之后的提交。需要分发时用 `-Contact` 重新打包。桌面上的 `VisionProCopilot-copilot-20261217.zip` 是旧包，没有动过。
- 本次的实验数据（基准、截图、搭建工作区）在 `%TEMP%\acp-proto` 和 `%TEMP%\build-exp`，没有进仓库，可以删。

## 7. 工作方式

- 用户喜欢先确认范围再动手。破坏性操作或消耗额度的操作要先问。用户说“不知道，你看看”时，自己按风险小、价值高的顺序选，并说明选了什么。
- 每项改动的流程：查知识库确认 API → 用真实 VisionPro 对象写测试 → 必要时用真实模型验证 → 提交。提交信息写清楚原因和验证结果。
- 模型的表现每次不一样。单次失败要先读报告，确认问题出在哪里，不要直接当成回归。
- 汇报用中文、简洁，说明哪些已验证、哪些还没验证。
