# VisionPro Copilot(VppEasyBuilder)

[Deutsch](OVERVIEW.de.md) · [English](README.md)

桌面端以德语和英语为主，保留中文对话。聊天助手读取已保存的 `.vpp`，可以为已有 Blob 工具提出面积筛选方案。试运行和保存须分别在桌面端确认；其他修改只提供建议。请只打开可信工程，因为反序列化时可能初始化嵌入脚本。

> 定位:不是给操作员用的"零代码向导",而是给懂 VisionPro 的工程师用的加速器,省掉在 QuickBuild 里反复点界面、找属性、手写脚本的时间。

本系统由两个并排放置的仓库组成:

| 仓库 | 作用 | 技术栈 |
|---|---|---|
| `VppEasyBuilder`(本仓库) | 桌面前端:嵌入 VisionPro 编辑器、聊天面板、结果图像浏览、调用 GitHub Copilot CLI | WPF + WinForms 互操作,.NET Framework 4.8,x64 |
| `Cognex-VisionPro-AGI` | MCP 驱动 `VppDriver.exe`:把 VisionPro 对象模型和知识库暴露成 MCP 工具;以及知识库构建脚本 | C# 控制台程序(.NET 4.8,x64)+ SQLite FTS5;Python 建库脚本 |

---

## 目录

1. [功能概览](#1-功能概览)
2. [系统架构](#2-系统架构)
3. [一次请求的完整流程](#3-一次请求的完整流程)
4. [技术实现](#4-技术实现)
5. [仓库结构](#5-仓库结构)
6. [构建与部署](#6-构建与部署)
7. [测试](#7-测试)
8. [已知限制](#8-已知限制)
9. [路线图](#9-路线图)

---

## 1. 功能概览

- **审批式修改**：区分“至少 50”（包含边界）和“大于 50”（不含边界）。以输入图实际选中的坐标空间为准。
- **零幻觉约束**:系统提示词强制要求,属性路径必须先用 `vpp_get_property` 查看真实结构,C# API 符号必须先在知识库里查到,否则不许使用。
- **脚本诊断**：桌面端可以读取脚本，但不允许聊天直接注入脚本。
- **结果图像回传**:遍历运行记录(run record)树,渲染带图形标注的结果图(Blob 轮廓、卡尺等),导出 PNG 交给多模态模型直接"看图"。
- **离线知识库**：SQLite FTS5 关键词检索和 API 符号精确查询。
- **热重载**：仅在编辑器没有未保存改动时自动重新加载，不自动运行 Job。
- **模型可切换**:可以选择 GitHub Copilot 账号下可用的模型,换模型时会话上下文保留。
- **VisionPro 版本自适应**:运行时把 `Cognex.*` 程序集绑定到目标机实际安装的版本,避免同一程序集加载两份。

---

## 2. 系统架构

```
┌────────────────────────── VppEasyBuilder.exe (WPF, .NET 4.8 x64) ──────────────────────────┐
│                                                                                            │
│  ┌───────────────────────┐   ┌──────────────────────────┐   ┌──────────────────────────┐   │
│  │ VisionPro 编辑器宿主    │   │ Copilot 聊天面板          │   │ Record Browser           │   │
│  │ CogJobManagerEdit /   │   │ Markdown 渲染、工具调用    │   │ 运行记录树 → 带标注 PNG     │   │
│  │ CogToolBlockEditV2    │   │ 状态、停止、重置会话        │   │ 导出到 workspace          │   │
│  └──────────▲────────────┘   └────────────┬─────────────┘   └────────────┬─────────────┘   │
│             │ FileSystemWatcher 热重载      │ stdio 上的 ACP                 │ PNG 路径        │
│             │                              ▼                               ▼                │
│  CognexAssemblyResolver      CopilotSession / CopilotTurn(ACP)                             │
└─────────────┼──────────────────────────────┬───────────────────────────────────────────────┘
              │                              │ 子进程(无 shell)
              │                              ▼
              │            ┌────────────────────────────────────┐
              │            │ copilot --acp(每个对话一个进程)     │  ← 大模型推理(云端)
              │            │ agent: vpp-copilot(自动生成)        │
              │            └─────────────────┬──────────────────┘
              │                              │ MCP over stdio(JSON-RPC 2.0 / JSONL)
              │                              ▼
              │            ┌────────────────────────────────────┐
              │            │ VppDriver.exe(MCP 服务器)          │
              │            │ ├ 工程检查和 Blob 变更提案          │
              │            │ └ kb_search / kb_members / kb_open │
              │            └───────┬─────────────────┬──────────┘
              │                    │                 │
              │   CogSerializer 读写 │                 │ 只读查询
              │                    ▼                 ▼
              └──────────────── test.vpp      visionpro_all.db
```

**设计要点**

- **前端和驱动是独立进程。** CLI 以 `--review` 启动只读驱动，工程师确认后另启 `--stage` 进程生成副本。
- **每个对话一个进程。** 程序保持一个 `copilot --acp` 进程和会话。Copilot 为每个会话只启动一次驱动，`.vpp` 在第一次工程操作时加载，后续消息直接复用。重置、打开其他 VPP、保存、撤销或文件被外部修改时，会结束会话和驱动。
- **工具权限。** 仅开放三个只读文件工具和 `review-tools.json` 的十一项操作。聊天不能批准写回。

---

## 3. 一次请求的完整流程

以"把 Blob 的最小面积改成 50"为例:

1. **发送**:用户在聊天框按 Enter,`BtnGenerateRun_Click` 检查 Copilot CLI 和驱动路径。如果还没有会话,`GetSessionAsync` 重新生成智能体配置(`EnsureMcpConfig`)并启动会话。
2. **拼接上下文**:`RunCopilotCommand` 在提示词前加上当前 VPP 的绝对路径:
   ```
   [Context] Current VPP file: C:\...\test.vpp

   [User request] 把 Blob 的最小面积改成 50
   ```
3. **启动会话(仅第一条消息)**:`CopilotSession.StartAsync` 用 `ProcessStartInfo` 直接启动 CLI(不经过 shell),然后发送 ACP `initialize` 和 `session/new`。会话报告的 `agent` 不是 `vpp-copilot` 时拒绝使用:
   ```
   copilot --acp --disable-builtin-mcps --no-ask-user --sync-session=off --agent vpp-copilot
        --additional-mcp-config "@<vpp-mcp.json 路径>"
        --allow-tool <逐项授权规则> --deny-tool shell write [--model <id>]
   ```
   之后每条消息都是这个会话上的 ACP `session/prompt`。切换模型用 `session/set_config_option`。
4. **MCP 握手**:Copilot 为会话启动 `VppDriver.exe`，完成 `initialize` 和 `tools/list`。驱动一直运行到会话结束。驱动启动失败时 CLI 不会报告，第一次工具调用会失败。
5. **智能体调用工具**(典型序列):
   - `vpp_load_file(file_path)` → 反序列化并建立工具索引
   - `vpp_snapshot()` → 获取版本、工具 ID、端子、连线和坐标空间
   - `vpp_inspect(tool_id)` → 一次拿到分割、测量项、连通性、输入图像和连线;对返回的 `help_id` 用 `kb_resolve` / `kb_open` → 核对含义
   - `vpp_plan_change` → 提交 `revision`、`tool_id`、`selected_space`、`comparison: "gte"` 和 `minimum_area: 50`。使用 `RunTimeMeasures`，不改变用于连通域清理的 `ConnectivityMinPixels`。
6. **流式显示**:`CopilotTurn` 解析 ACP `session/update`:`agent_message_chunk`(按 `messageId` 归组)、`tool_call` 和 `tool_call_update`。`session/prompt` 的返回值给出结束原因。权限请求一律拒绝，允许的操作不会请求权限。
7. **审阅**：离线试运行后对比数量、面积和同帧记录图。确认保存时才写回并保留备份，若文件未再次修改，可撤销上次保存。

---

## 4. 技术实现

### 4.1 前端(VppEasyBuilder)

#### 启动顺序

`OnWindowLoaded` 在窗口显示后才做重活,避免启动时界面卡在空白帧:

1. **后台线程预加载全部 Cognex 程序集**(`EnsureCognexEditorsLoaded`,本机约 85 个)。这一步必须在反序列化 VPP 之前完成:`CogSerializer` 遇到程序集还没加载的工具类型,会**静默丢弃**该工具,图像和参数一起消失。
2. **回到 UI 线程预热显示组件**(`CognexDisplayPrewarmer`)。Cognex 显示控件依赖 COM,第一次冷启动初始化灰度色表时可能失败,先预热一次。
3. **加载 VPP**(`LoadVppFile`),文件不存在时新建一个只含一个 Job 的 `CogJobManager` 并保存。
4. **启动文件监视**(`SetupFileWatcher`)。

#### VisionPro 程序集版本自适应(`Models/CognexAssemblyResolver.cs`)

在 `App.OnStartup` 的第一行注册 `AppDomain.AssemblyResolve`,早于任何 Cognex 类型被访问:

- **只在正常绑定失败时触发**。比如 exe 编译时引用的是 71.0.0.0,目标机装的是别的版本。
- **优先复用进程里已加载的同名程序集**,保证每个 Cognex 程序集只有一份,杜绝"`CogJobManager` 无法转换为 `CogJobManager`"这类类型冲突。
- **否则从本机安装目录加载**,不管版本号。安装目录按顺序查找:`VPRO_ROOT` 环境变量 → 注册表 `HKLM\SOFTWARE\Cognex\VisionPro\VPROINSTDIR` → `Program Files\Cognex\VisionPro`。
- 有防重入保护,避免加载失败时递归触发。
- 启动后在聊天框输出诊断:VisionPro 安装位置、版本替换情况、exe 目录下多余的 Cognex DLL、重复加载的程序集。

#### 编辑器宿主

`UpdateDisplay` 按根对象类型反射查找 `<类型名>EditV2` 或 `<类型名>Edit` 控件,通过 `WindowsFormsHost` 嵌进 WPF。找不到时退回到第一个 Job 的 `CogToolBlockEditV2`。根对象类型不变时只重新赋值 `Subject`,不重建控件,避免反复创建 COM 显示组件导致 `ClearImage8GreyColorMap → 0x80004005`。

#### 结果图像(Record Browser)

- **收集**(`Models/RecordImageCollector.cs`):对每个工具调用 `CreateLastRunRecord()`,递归遍历 `SubRecords`,收集 `Content is ICogImage` 的节点,路径由 `RecordKey` 拼接。保留整个 `ICogRecord`,不只是图像本身。
- **渲染**(`Models/RecordImageRenderer.cs`):原始图像和图形标注在记录树里是分开存的,`ICogImage.ToBitmap()` 只能拿到原图。所以用一个不显示的 `CogRecordDisplay` 加载记录,再调用 `CreateContentBitmap(CogDisplayContentBitmapConstants.Image, …)` 得到带标注的合成图。失败时退回原图。
- **发送给 AI**:PNG 导出到 Copilot 工作目录内的 `%LOCALAPPDATA%\VppCopilot\workspace\.vpp_exports`，供非交互会话查看。
- **运行策略**：加载和刷新只读现有图像。经批准的试运行只在保存的 Blob 输入图上执行，不启动 Job 或相机。

#### 其他

- `Models/MarkdownRenderer.cs`:把 AI 回复的 Markdown 渲染成 WPF `FlowDocument`。
- `App.xaml.cs`:全局捕获 WinForms、WPF 调度器和 AppDomain 的未处理异常,写入 `%LOCALAPPDATA%\VppCopilot\logs\error.log`,不让 Cognex 控件的 COM 错误把整个程序带崩。
- 原生标题栏通过 `DwmSetWindowAttribute` 设置为深色,和界面配色一致。

### 4.2 GitHub Copilot CLI 集成

| 组件 | 说明 |
|---|---|
| `Models/CopilotCli.cs` | 查找 `copilot.exe`（包括 npm 安装），转义 Windows 参数，通过 ACP `session/new` 获取可用模型 |
| `Models/McpConfig.cs` | 使用同一份操作清单生成 Copilot 智能体和 MCP 配置 |
| `Models/CopilotSession.cs` | 长驻 ACP 连接：启动、发送、取消、切换模型，拒绝权限请求 |
| `Models/CopilotTurn.cs` | 把一条消息的 ACP 更新转成聊天文本和工具日志，识别驱动超时 |
| `Models/AppSettings.cs` / `SettingsWindow` | 保存 CLI 路径、驱动路径和模型到 `%LOCALAPPDATA%\VppCopilot\config\settings.json`。迁移时保留驱动路径，清除旧模型和旧 CLI 路径 |

**会话管理**:每个对话一个 ACP 会话，只保存在内存里。重置会话、打开另一个 VPP、保存或撤销修改、文件被外部修改、修改 CLI 或驱动路径、把模型改回默认、驱动超时或重启程序后，会结束会话和驱动。如果发生在一轮进行中，等这一轮结束后生效。

**停止**:点"停止"发送 `session/cancel`,10 秒内没有结束就结束 CLI 和驱动进程树。请求进行中时,设置、重置和打开文件按钮都会禁用。

### 4.3 MCP 驱动(VppDriver)

#### 协议

- stdio 上的 JSON-RPC 2.0,一行一条消息(JSONL),UTF-8 编码。stdout 专门用于 MCP 消息,日志全部写 stderr(启动时把 `Console.Out` 重定向到 `Console.Error`)。
- 支持 `initialize`(协议版本 `2024-11-05`)、`tools/list`、`tools/call`、`ping`。
- 未知方法返回 `-32601 Method not found`，便于客户端在协议探测失败后回退。

#### 驱动工具

下表含独立客户端操作。桌面端只开放加载、列表、快照、属性读取、脚本读取、面积变更提案和三项知识库操作。

| 类别 | 工具 | 作用 |
|---|---|---|
| 加载与浏览 | `vpp_load_file` | 反序列化 `.vpp`,建立工具索引 |
| | `vpp_list_tools` | 列出所有工具 `{ key, type, is_root, original_name }` |
| 工具概览 | `vpp_inspect` | 一次返回一个工具的关键参数、路径、Help ID 和文档写明的模式依赖(`depends_on`/`active`),不运行 |
| 属性读写 | `vpp_get_property` | 读取值,或展开对象结构(`path="."` 表示对象本身) |
| | `vpp_set_property` | 写入值(自动处理枚举和类型转换) |
| | `vpp_invoke_method` | 调用工具或子对象上的方法 |
| 结构修改 | `vpp_add_tool` | 创建标准工具并加入容器 |
| | `vpp_add_terminal` | 给 ToolBlock 添加输入/输出端子 |
| | `vpp_add_binding` | 创建数据绑定 `[源对象, 源路径, 目标对象, 目标路径]` |
| | `vpp_add_item` | 向集合添加通用元素 |
| | `vpp_remove_tool` / `vpp_remove_binding` | 删除工具或绑定 |
| 脚本 | `vpp_create_script` | 生成官方 Advanced 脚本模板 |
| | `vpp_extract_script` | 读取脚本源码和编译状态 |
| | `vpp_inject_script` | 注入源码、编译、返回编译结果 |
| 运行 | `vpp_run_tool` | 运行指定工具 |
| 知识库 | `kb_search` | 全文检索,可按 `walkthrough` 或 `api` 过滤 |
| | `kb_open` | 按 id 打开完整文档块 |
| | `kb_resolve` | 精确查找 API 符号及重载 |
| | `vpp_snapshot` | 获取当前文件版本的工程图 |
| | `vpp_plan_change` | 申请审阅 Blob 面积下限、Blob `HardFixedThreshold`、PMAlign `AcceptThreshold` 或 Caliper `ContrastThreshold`;当前模式下不生效或被绑定时拒绝 |

#### 工具索引

`ProjectGraph` 按容器层级建立当前文件版本内唯一的节点 ID：

- 根对象额外注册别名 **`<ROOT>`**。很多 `.vpp` 的根 ToolBlock 名字是空的,AI 用这个别名引用它。
- 名称唯一时可用名称，重名或空名时使用快照返回的 ID。
- 找不到工具时,错误消息会附带前 12 个可用键名,AI 下一次就能选对,不用盲猜。

#### 属性路径

`TryResolveProperty` 支持点号分隔加集合下标,属性名不区分大小写:

```
RunParams.SegmentationParams.Mode
VisionTool.Tools[0].RunParams
Results.Blobs[2].Area
[0]                      ← 对象自身是集合时取第 0 个
```

`vpp_get_property` 遇到简单类型(基本类型、枚举、字符串、decimal)直接返回值;遇到复杂对象返回一张"属性名 | 类型 | 值"的结构表:

- 集合显示为 `[Count=n]`,其他复杂对象显示为 `<类型名>`。
- 跳过 `*Changed` 事件类属性以及 `Tag`、`Parent`。
- 只有 `RunParams`、`Operator`、`Operators` 会再往下展开一层,其他子对象需要 AI 用更长的路径再查一次。
- 每个类型的属性列表会缓存,重复查询不再反射。

#### 写入策略

独立客户端保留直接编辑能力。桌面端只在副本重载、工程结构检查和离线 Blob 对比通过后允许用户保存。

#### 脚本注入与编译

VisionPro 的 `CreateNewScript` 只放了一组基础引用,**不会**按工具补齐 `Cognex.VisionPro.Blob`、`Caliper`、`PMAlign` 等程序集,所以新脚本里一用 `CogBlobTool` 就报"缺少程序集引用"。驱动复刻了 GUI 脚本编辑器的做法:

1. 宿主没有脚本时,自动 `CreateNewScript(ScriptCSharp)`。
2. `EnsureFullReferences`:把 `%VPRO_ROOT%\ReferencedAssemblies` 下所有 `Cognex.VisionPro*.dll` 加进引用列表,写法和 GUI 生成的完全一致;另加 `System.Core` 以支持 LINQ。只增不删,可以重复执行。
3. 赋值 `Source`,回写 `Script` 属性触发 setter,再通过反射调用 `ScriptRefreshRequested`、`CompileScript` / `BuildScript` / `Compile` 等方法,兼容不同 VisionPro 版本的内部编译入口。
4. 检查编译结果,把 `error CS...` 原样返回给 AI。

#### 进程生命周期

驱动在加载新工程前和退出时释放旧对象。加载失败后不保留旧项目引用。`Shutdown()` 后不再保存。

### 4.4 离线知识库

#### 构建(`Cognex-VisionPro-AGI/vpro_doc/build_kb_all.py`)

1. 用 `hh.exe -decompile` 把 `VisionPro.Documentation.chm` 解压成 HTML。注意路径不能有空格,否则解压出 0 个文件。
2. 传入包含 `.hhc`、`.hhk` 和 HTML 的原始帮助目录，依照页面元数据自动分类。
3. 多进程解析(BeautifulSoup + lxml):
   - 教程页:去掉目录和噪声,按 `OH_regiontitle` 分节切块。
   - API 页:提取标题、摘要、所属程序集、语法(`#snippetGroup_Syntax`)、成员表、异常和"另请参阅"。
4. 写入 SQLite,建立 FTS5 外部内容索引,最后执行 `rebuild` 和 `optimize`。

```powershell
python build_kb_all.py --docs_dir "<VisionPro.Documentation 目录>" --db_path visionpro_all.db
```

> 默认输出 `visionpro_all.db`，仍支持旧的分目录输入。旧库需重建才支持 `kb_resolve`。建库失败不会替换原库。

#### 表结构

```sql
CREATE TABLE chunks (
    id INTEGER PRIMARY KEY,
    doc_type TEXT NOT NULL,        -- 'walkthrough' | 'api'
    doc_title TEXT NOT NULL,
    section_title TEXT,
    breadcrumbs TEXT,
    source_path TEXT NOT NULL,
    anchor TEXT,
    help_id TEXT,
    content TEXT NOT NULL
);
CREATE VIRTUAL TABLE chunks_fts USING fts5(
    doc_type, doc_title, section_title, content,
    content='chunks', content_rowid='id'
);
```

#### 查询策略(`KnowledgeBase`)

FTS5 默认把多个词当作 AND,一句长的自然语言查询几乎匹配不到任何结果。驱动的做法:

1. Unicode 分词，英文词直接查询；`search_terms.json` 只作德语和常用中文术语的兜底，模型被要求用英文查询。
2. 依次尝试 AND、OR，始终保留 `doc_type`，API 结果还可以用 `namespace` 限定范围。`kb_resolve` 只查 API，不回退到教程。
3. 按 `bm25` 排序,用 `snippet()` 在 `content` 列生成带 `[ ]` 高亮的摘要；每条结果带 `help_id`。

`kb_members(type)` 读取 `T:<类型>` 下的 Help ID，返回该类型声明的成员、C# 签名和简介，模型可以沿着类型逐层查找（`CogBlobTool` → `CogBlob` → `CogBlobMeasure`），不用猜关键词。`Cognex-VisionPro-AGI/vpro_doc/kb_eval.json` 加 `tests/KbEval` 用 36 道题衡量检索效果。

数据库路径:优先读取环境变量 `VPRO_KB_DB`,否则用驱动同目录下的 `visionpro_all.db`。

### 4.5 系统提示词(`assets/skills/visionpro-expert/skill.md`)

这个文件只保存 Copilot 智能体配置头（名称、工具列表占位符、`strict-tools-list`）。规则来自驱动目录的 `visionpro-expert.md`（源文件：`Cognex-VisionPro-AGI/.claude/skills/visionpro-expert/skill.md`），要改规则就改那份。每次请求前，程序生成 `vpp-copilot.agent.md` = 配置头 + 审阅模式说明 + 驱动规则。核心规则:

- **工具范围**:只有审批清单内的 `vpp_*`、`kb_*` 和三个只读文件工具，没有 shell，不直接改文件。
- **语言**:以德英为主，跟随工程师使用的语言；德语用小数逗号，英语用小数点；SDK 名称和路径保持原样。
- **按请求选流程**:只看图 → 调用一次 `view`，不加载工程；怎么做 → 查 walkthrough 知识库并注明 `source_path`/`anchor`；API → 从当前工具类型用 `kb_members` 逐层查找，或用限定命名空间的 `kb_search`，再 `kb_open` 核实；查询一律用英文；不能拿教程当 API 依据。
- **检查工程**:使用 `vpp_snapshot` 返回的 ID 和版本，根对象用 `<ROOT>`，不猜工具名和属性路径。
- **Blob 面积审阅**:区分 `gte`/`gt`，不取整；`ConnectivityMinPixels` 不是面积过滤；每轮只发一次 `vpp_plan_change`，提案不能说成已应用。
- **结果**:报告实测结果，不报推测；`Reject` 是完成的检测，不是执行错误。

---

## 5. 仓库结构

```
VppEasyBuilder/
├── App.xaml(.cs)                  全局异常处理;最先注册程序集解析器
├── MainWindow.xaml(.cs)           主界面:编辑器宿主、聊天、Record Browser、文件监视、CLI 调用
├── SettingsWindow.xaml(.cs)       Copilot 路径、驱动路径、模型选择
├── Models/
│   ├── AppPaths.cs                所有文件路径的唯一来源(安装目录、%LOCALAPPDATA% 下的运行数据)
│   ├── AppSettings.cs             设置读写与旧配置迁移
│   ├── CognexAssemblyResolver.cs  VisionPro 版本自适应、启动诊断
│   ├── CognexDisplayPrewarmer.cs  显示组件 COM 预热
│   ├── CopilotCli.cs              CLI 查找、参数转义、模型列表
│   ├── CopilotSession.cs          长驻 ACP 会话
│   ├── CopilotTurn.cs             单条消息的 ACP 更新解析
│   ├── McpConfig.cs               生成 vpp-copilot 智能体配置
│   ├── MarkdownRenderer.cs        聊天消息 Markdown 渲染
│   ├── RecordImageCollector.cs    运行记录树遍历
│   └── RecordImageRenderer.cs     带图形标注的离屏渲染
├── assets/skills/visionpro-expert/skill.md   Copilot 智能体配置头(规则来自驱动)
├── docs/copilot-integration.md    Copilot 接入说明
├── tests/CopilotIntegration/      集成回归测试
├── tests/LiveCases/               真实模型回归用例(消耗额度)
├── test.vpp                       示例工程
└── VppEasyBuilder.csproj          构建后自动复制驱动;检测输出目录里多余的 Cognex DLL

Cognex-VisionPro-AGI/
├── VppDriver/
│   ├── Program.cs                 入口、MCP 循环和工具分发
│   ├── McpTools.cs                tools/list 的工具定义
│   ├── PropertyAccess.cs          属性路径、取值、类型解析、读写
│   ├── ProjectEditing.cs          直接编辑(工具、端口、连线、方法)
│   ├── ScriptSupport.cs           脚本读取、注入、编译、模板
│   ├── ToolInspector.cs           vpp_inspect:关键参数和 Help ID
│   ├── ReviewedChange.cs、ReviewedSetting.cs   提案、隔离暂存和各类审阅修改
│   └── VppDriver.csproj           旧式 csproj + packages.config
├── vpro_doc/
│   ├── build_kb_all.py            知识库构建脚本
│   └── mcp_vpro_walkthrough.py    早期 Python 版知识库 MCP 服务器(驱动的查询逻辑由它移植而来)
└── VppProject/test.vpp            示例工程
```

---

## 6. 构建与部署

### 前置条件

| 组件 | 要求 |
|---|---|
| 操作系统 | Windows 10/11 x64 |
| VisionPro | 已安装并有授权;开发基于 9.6(程序集版本 71.0.0.0) |
| .NET | .NET Framework 4.8 运行时;构建需要 .NET SDK 8 和 .NET Framework 4.8 引用程序集 |
| GitHub Copilot CLI | 已安装并执行过 `copilot login`（集成测试使用 1.0.128）；npm 版可用 `copilot.cmd login` |
| Python(可选) | 只在重建知识库时需要:Python 3.12 + `beautifulsoup4` + `lxml` |

### 构建

两个仓库必须并排放置,前端通过相对路径 `..\Cognex-VisionPro-AGI` 找到驱动。**先构建驱动,再构建前端。**

```powershell
$dn   = "<dotnet.exe 路径>"
$refs = "<Microsoft.NETFramework.ReferenceAssemblies.net48 的 build\ 目录>"   # 本机没装 Developer Pack 时需要

# 1) 驱动(旧式 csproj,用 msbuild)
& $dn msbuild Cognex-VisionPro-AGI\VppDriver\VppDriver.csproj `
    -p:Configuration=Debug -p:Platform=x64 "-p:TargetFrameworkRootPath=$refs"

# 2) 前端(SDK 风格 csproj),构建后会把驱动复制到输出目录的 driver\ 子目录
& $dn build "<前端文件夹>\VppEasyBuilder.csproj" -c Debug -p:Platform=x64
```

其他目录布局可以用 `-p:VppDriverOutputDir=<目录>` 指定驱动输出位置。

### 打包

`build.ps1` 会编译驱动和前端(Release x64)、跑离线测试，复制时排除 `Cognex*.dll`、`license.key`、`.pdb`、`.bak`，
加入知识库和 `packaging/README-package.txt` 生成的说明(填入两边的提交号和联系人)，检查必需文件，
最后生成 `dist\VisionProCopilot-copilot-<日期>-<提交号>.zip`，zip 内路径用 `/`:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -DriverRepo <Cognex-VisionPro-AGI 路径> -Contact "姓名 <邮箱>"
```

有未提交的改动时会拒绝打包，除非加 `-AllowDirty`;`-SkipTests` 跳过测试;`-KnowledgeBase` 指定数据库
(默认先找驱动输出目录，再找 `%TEMP%\vprohelp\visionpro_all.db`)。

### 部署目录

```
<安装目录>\
├── VppEasyBuilder.exe(及依赖 DLL)
├── assets\skills\visionpro-expert\skill.md
└── driver\
    ├── VppDriver.exe(及依赖 DLL、e_sqlite3.dll)
    ├── review-tools.json
    ├── visionpro-expert.md
    └── visionpro_all.db      ← 知识库,需单独放置
```

**注意**

- **不要把任何 `Cognex*.dll` 放进安装目录或 `driver\`。** 程序使用目标机安装的 VisionPro;多余的副本会和安装版同时加载,导致类型转换错误。构建时如果发现输出目录有 Cognex DLL,会给出警告。
- `visionpro_all.db` 不会被构建生成或覆盖,也不应提交到仓库。

### 运行时数据(`%LOCALAPPDATA%\VppCopilot\`)

| 路径 | 内容 |
|---|---|
| `config\settings.json` | 用户设置 |
| `workspace\` | GitHub Copilot CLI 的工作目录 |
| `workspace\.github\agents\vpp-copilot.agent.md`、`workspace\vpp-mcp.json` | 每次请求前自动生成的智能体和驱动配置 |
| `workspace\.vpp_exports\` | 导出给 AI 的结果图像 |
| `logs\error.log` | 未处理异常日志 |

---

## 7. 测试

```powershell
# 前端集成回归测试:参数转义、设置迁移、模型选择、工具隔离、ACP 参数、ACP 更新解析
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj

# 加上已登录的 CLI:列出可用模型(不调用模型推理)
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --copilot

# 真实推理(消耗少量额度):同一会话里两次只读 MCP 调用,检查上下文、两次用同一个驱动进程、关闭会话后驱动退出
# --sample <vpp> 指定工程(默认是 QuickBuild 的"数孔"示例)
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --copilot --live

# 驱动测试：审阅修改类型、vpp_inspect、属性路径、知识库查询；不打开客户工程，不运行作业
dotnet run --project ../Cognex-VisionPro-AGI/tests/BlobArea/BlobArea.csproj

# 真实模型回归用例(消耗额度，见 tests/LiveCases/README.md)
tests\LiveCases\bin\Release\net48\LiveCases.exe --cli <copilot.exe>
```

知识库兼容性已用驱动自带的 SQLite(3.50.4)验证:按建库脚本的表结构建表,再用驱动的原始查询语句测试 AND、OR、`doc_type` 过滤、NULL 字段和 `kb_open`,全部通过。

---

## 8. 已知限制

| 限制 | 说明 |
|---|---|
| 只支持 Windows | VisionPro 本身只有 Windows 版 |
| 审批范围 | 每轮一份提案，共四类(`blob_area`、`blob_threshold`、`pmalign_accept`、`caliper_contrast`)，撤销仅限当前打开的工程上次保存 |
| 会话不持久 | 会话只在内存里,重启程序后是新会话，工程要重新加载 |
| 知识库按整词匹配 | 搜 `caliper` 匹配不到只写成 `CogCaliperTool` 的内容 |
| 知识库术语 | 模型用英文查询，中文和德文由模型自己翻译；`search_terms.json` 只作兜底 |
| 需要先运行才有结果图 | 运行记录是内存状态,不存储在 `.vpp` 里;刚加载的工程要先运行一次 |
| 仅限内部使用 | 驱动没有授权校验，只在团队内部分发 |
| 数据流向云端 | 提示词、VPP 结构和导出的图像可能经 GitHub Copilot 发送给云端模型，处理公司数据前需要获得信息安全部门批准 |

---

## 9. 路线图

| 阶段 | 状态 | 内容 |
|---|---|---|
| A 界面重构 | ✅ 完成 | 去掉 7 步向导,改为以聊天为中心的 Copilot 界面 |
| B Record Browser | ✅ 完成 | 运行记录图像浏览、带标注渲染、发送给 AI |
| C 快捷操作 | ⚠️ 部分 | Enter 发送、Shift+Enter 换行已实现;`STATUS.md` 记录的快捷按钮(Explain、Check Bindings)在当前界面中不存在 |
| D 热重载 | 🚧 部分 | 文件监视 + 300 ms 去抖自动重载已实现;`STATUS.md` 中"不阻塞界面"的目标尚未完成(重载目前在 UI 线程上执行) |
| — 版本自适应 | ✅ 完成 | Cognex 程序集运行时绑定到本机安装版本 |
| — 离线知识库 | ✅ 完成 | 36,506 条文档块,驱动实测可用 |

**后续可做**

- 会话按 VPP 持久化;每个 VPP 配一份笔记文件,作为长期记忆
- 记录 AI 每次修改的日志,支持撤销
- 改进检索:驼峰类名拆词、混合向量检索
- 实验日志与批量评测程序(为毕业论文实验做准备)
