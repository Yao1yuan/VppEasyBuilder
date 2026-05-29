using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Cognex.VisionPro;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Cognex.VisionPro.QuickBuild;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public partial class MainWindow : Window
    {
        private object _vppRoot;                                  // 当前根对象：CogJobManager / CogJob / CogToolBlock
        private System.Windows.Forms.Control _vppEditor;          // 当前 VPP 编辑器控件（动态选择）
        private string _vppFilePath = "test.vpp";
        private FileSystemWatcher _vppWatcher;
        private System.Windows.Threading.DispatcherTimer _watcherDebounce;
        private Process _aiProcess;                                // 当前正在跑的 cmd.exe (含整个 ccr/claude/MCP 子树)
        private bool _isWaitingForResponse;
        private string _sessionId;
        private ObservableCollection<WizardStep> _steps;

        public MainWindow()
        {
            InitializeComponent();

            // 0. 预加载 Cognex 编辑器 DLL，否则反射在 AppDomain 里找不到 *EditV2 类型
            EnsureCognexEditorsLoaded();

            // 1. 加载或创建 VPP（默认建 QuickBuild Project = CogJobManager + 1 个空 CogJob）
            LoadVppFile();

            // 3. 监听 VPP 文件变化 (实现热重载)
            SetupFileWatcher();

            // 4. 初始化向导步骤
            InitWizardSteps();

            BtnGenerateRun.Click += BtnGenerateRun_Click;
            BtnResetSession.Click += BtnResetSession_Click;
            BtnOpenVpp.Click += BtnOpenVpp_Click;
            BtnPrevStep.Click += (s, e) => MoveStep(-1);
            BtnNextStep.Click += (s, e) => MoveStep(+1);
            LstSteps.SelectionChanged += LstSteps_SelectionChanged;

            UpdateCurrentVppLabel();
        }

        private void InitWizardSteps()
        {
            _steps = new ObservableCollection<WizardStep>
            {
                new WizardStep { Number = 1, Title = "New Project",       Hint = "Project / product / station" },
                new WizardStep { Number = 2, Title = "Image Library",     Hint = "Upload OK / NG samples" },
                new WizardStep { Number = 3, Title = "Define Inspection", Hint = "Describe requirement + draw ROI" },
                new WizardStep { Number = 4, Title = "AI Generate",       Hint = "Let AI build the VPP" },
                new WizardStep { Number = 5, Title = "Auto-Validate",     Hint = "Batch-run, confusion matrix" },
                new WizardStep { Number = 6, Title = "Tune",              Hint = "Tune thresholds on misjudgments" },
                new WizardStep { Number = 7, Title = "Deploy",            Hint = "Export deployable VPP" },
            };
            LstSteps.ItemsSource = _steps;
            LstSteps.SelectedIndex = 3; // 默认 AI Generate (现阶段唯一已通)
        }

        private void LstSteps_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var step = LstSteps.SelectedItem as WizardStep;
            if (step == null) return;
            TxtCurrentStepTitle.Text = $"Step {step.Number}: {step.Title}";
            TxtCurrentStepHint.Text = step.Hint;
            TxtStepProgress.Text = $"Step {step.Number} / {_steps.Count}";
            BtnPrevStep.IsEnabled = LstSteps.SelectedIndex > 0;
            BtnNextStep.IsEnabled = LstSteps.SelectedIndex < _steps.Count - 1;
        }

        private void MoveStep(int delta)
        {
            int next = LstSteps.SelectedIndex + delta;
            if (next < 0 || next >= _steps.Count) return;
            LstSteps.SelectedIndex = next;
        }

        private void BtnResetSession_Click(object sender, RoutedEventArgs e)
        {
            _sessionId = null;
            LogToUI("[System] Session reset. Next request starts a new conversation.");
        }

        private void BtnOpenVpp_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog
            {
                Filter = "VisionPro VPP (*.vpp)|*.vpp|All files (*.*)|*.*",
                Title = "Open VPP File"
            };
            if (dlg.ShowDialog() != true) return;

            _vppFilePath = dlg.FileName;
            LogToUI($"[System] Selected VPP: {_vppFilePath}");

            try { _vppWatcher?.Dispose(); } catch { }
            LoadVppFile();
            SetupFileWatcher();
            UpdateCurrentVppLabel();

            _sessionId = null;
            LogToUI("[System] Session reset for new VPP context.");
        }

        private void UpdateCurrentVppLabel()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                TxtCurrentVpp.Text = string.IsNullOrEmpty(_vppFilePath)
                    ? "No VPP loaded"
                    : $"Current: {_vppFilePath}";
                TxtCurrentVpp.ToolTip = _vppFilePath;
            });
        }

        private void LoadVppFile()
        {
            try
            {
                object loaded = null;
                if (File.Exists(_vppFilePath))
                {
                    loaded = CogSerializer.LoadObjectFromFile(_vppFilePath);
                }

                if (loaded == null)
                {
                    // 默认创建一个完整 QuickBuild 项目：CogJobManager + 1 个空 CogJob
                    var mgr = new CogJobManager();
                    var job = new CogJob();
                    mgr.JobAdd(job);
                    loaded = mgr;
                    CogSerializer.SaveObjectToFile(loaded, _vppFilePath);
                }

                _vppRoot = loaded;

                Application.Current.Dispatcher.Invoke(() => UpdateDisplay());
            }
            catch (Exception ex)
            {
                LogToUI($"[Error Loading VPP] {ex.Message}");
            }
        }

        // Cognex 的 *EditV2 控件分布在 Controls / QuickBuild.Controls 等 DLL 里，是按需加载的。
        // 启动时主动从安装目录加载这些 DLL，否则反射查不到。
        private void EnsureCognexEditorsLoaded()
        {
            string[] candidateDirs =
            {
                @"C:\Program Files\Cognex\VisionPro\ReferencedAssemblies",
                @"C:\Program Files\Cognex\VisionPro\bin",
            };
            // 这些 DLL 含根容器对应的 *EditV2 控件
            // CogToolBlockEditV2 由代码里 `new` 直接触发加载，不需在此列出
            string[] editorDlls =
            {
                "Cognex.VisionPro.QuickBuild.Controls.dll",   // CogJobManagerEditV2 / CogJobEditV2
                "Cognex.VisionPro.QuickBuild.Core.dll",
                "Cognex.VisionPro.ToolGroup.Controls.dll",    // CogToolGroupEditV2
                "Cognex.VisionPro.Controls.dll",
            };

            var loaded = new HashSet<string>(
                AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (string dll in editorDlls)
            {
                string baseName = Path.GetFileNameWithoutExtension(dll);
                if (loaded.Contains(baseName)) continue;

                foreach (string dir in candidateDirs)
                {
                    string full = Path.Combine(dir, dll);
                    if (!File.Exists(full)) continue;
                    try
                    {
                        Assembly.LoadFrom(full);
                        loaded.Add(baseName);
                        break;
                    }
                    catch (Exception ex)
                    {
                        LogToUI($"[Warning] Failed to load {dll}: {ex.Message}");
                    }
                }
            }
        }

        // 根据当前 VPP 根对象类型，动态切换 VisionPro 编辑器控件
        private void UpdateDisplay()
        {
            if (_vppRoot == null) return;

            // 反射查编辑器控件类:
            //   ToolBlock / Caliper / PMAlign 等用 "{TypeName}EditV2"
            //   QuickBuild 系列 (CogJobManager, CogJob) 用旧命名 "{TypeName}Edit"
            string baseName = _vppRoot.GetType().Name;
            string[] candidates = { baseName + "EditV2", baseName + "Edit" };
            Type editorType = null;
            string editorTypeName = candidates[0];

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                if (!asm.FullName.StartsWith("Cognex", StringComparison.OrdinalIgnoreCase)) continue;
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                catch { continue; }

                foreach (var cand in candidates)
                {
                    editorType = types.FirstOrDefault(t => t != null && t.Name == cand);
                    if (editorType != null) { editorTypeName = cand; break; }
                }
                if (editorType != null) break;
            }

            if (editorType == null)
            {
                LogToUI($"[Warning] No editor control found for type '{_vppRoot.GetType().Name}'. Falling back to ToolBlock view.");
                if (_vppRoot is CogJobManager mgr && mgr.JobCount > 0)
                {
                    // 退而求其次：显示第一个 Job 的 VisionTool
                    var first = mgr.Job(0);
                    if (first.VisionTool is CogToolBlock tb) { ShowToolBlock(tb); return; }
                }
                else if (_vppRoot is CogJob j && j.VisionTool is CogToolBlock tbj) { ShowToolBlock(tbj); return; }
                else if (_vppRoot is CogToolBlock tbr) { ShowToolBlock(tbr); return; }
                return;
            }

            try
            {
                var editor = (System.Windows.Forms.Control)Activator.CreateInstance(editorType);
                var subjectProp = editorType.GetProperty("Subject");
                if (subjectProp != null) subjectProp.SetValue(editor, _vppRoot);

                _vppEditor = editor;
                HostDisplay.Child = editor;
                LogToUI($"[System] Loaded {_vppRoot.GetType().Name} into {editorType.Name}.");
            }
            catch (Exception ex)
            {
                LogToUI($"[Error] Failed to instantiate {editorTypeName}: {ex.Message}");
            }
        }

        private void ShowToolBlock(CogToolBlock tb)
        {
            var tbEdit = new CogToolBlockEditV2 { Subject = tb };
            _vppEditor = tbEdit;
            HostDisplay.Child = tbEdit;
        }

        private void SetupFileWatcher()
        {
            string watchDir = Path.GetDirectoryName(Path.GetFullPath(_vppFilePath));
            if (string.IsNullOrEmpty(watchDir) || !Directory.Exists(watchDir))
                watchDir = AppDomain.CurrentDomain.BaseDirectory;

            _vppWatcher = new FileSystemWatcher
            {
                Path = watchDir,
                Filter = Path.GetFileName(_vppFilePath),
                NotifyFilter = NotifyFilters.LastWrite
            };

            // Windows 文件保存通常触发 2 个 Changed 事件 (write + close), 防抖 300ms 合并成一次 reload
            _watcherDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _watcherDebounce.Tick += (s, e) =>
            {
                _watcherDebounce.Stop();
                LogToUI($"[System] VPP file updated by MCP Server. Reloading UI...");
                LoadVppFile();
            };

            _vppWatcher.Changed += (s, e) =>
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    _watcherDebounce.Stop();
                    _watcherDebounce.Start();
                });
            };
            _vppWatcher.EnableRaisingEvents = true;
        }

        private async void BtnGenerateRun_Click(object sender, RoutedEventArgs e)
        {
            // 处理中点击 = 停止当前进程
            if (_isWaitingForResponse)
            {
                StopAiProcess();
                return;
            }

            string userText = TxtAiRequirement.Text.Trim();
            if (string.IsNullOrEmpty(userText)) return;

            // 锁定 UI (但保持按钮可点 -> 当 Stop 用)
            _isWaitingForResponse = true;
            BtnGenerateRun.Content = "⏹ Stop";

            LogToUI($"[User] {userText}");
            TxtAiRequirement.Clear();

            // 在后台线程执行 ccr 命令
            await Task.Run(() => RunCcrCommand(userText));
        }

        private void RunCcrCommand(string prompt)
        {
            try
            {
                string targetDirectory = @"C:\Users\yaoyxi\Desktop\Code\VisionPro_Automation_Suite";

                var process = new Process();
                process.StartInfo.FileName = "cmd.exe";
                // 使用 -p --output-format=json 获取结构化输出
                // prompt 通过 stdin 传入，避免 cmd 引号转义问题
                // 自动加载 visionpro-expert skill
                string skillPath = Path.Combine(targetDirectory, ".claude", "skills", "visionpro-expert", "skill.md");
                string skillArg = File.Exists(skillPath) ? $" --system-prompt-file \"{skillPath}\"" : "";
                string allowedTools =
                    "mcp__visionpro__vpp_load_file," +
                    "mcp__visionpro__vpp_add_tool," +
                    "mcp__visionpro__vpp_remove_tool," +
                    "mcp__visionpro__vpp_run_tool," +
                    "mcp__visionpro__vpp_list_tools," +
                    "mcp__visionpro__vpp_set_property," +
                    "mcp__visionpro__vpp_get_property," +
                    "mcp__visionpro__vpp_add_terminal," +
                    "mcp__visionpro__vpp_add_binding," +
                    "mcp__visionpro__vpp_remove_binding," +
                    "mcp__visionpro__vpp_add_item," +
                    "mcp__visionpro__vpp_inject_script," +
                    "mcp__visionpro__vpp_extract_script," +
                    "mcp__visionpro__vpp_invoke_method," +
                    "mcp__visionpro__kb_open," +
                    "mcp__visionpro__kb_search";
                string resumeArg = !string.IsNullOrEmpty(_sessionId) ? $" --resume {_sessionId}" : "";
                process.StartInfo.Arguments = $"/c claude -p --output-format=stream-json --verbose --permission-mode=acceptEdits --allowedTools \"{allowedTools}\"{skillArg}{resumeArg}";
                process.StartInfo.WorkingDirectory = targetDirectory;
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.RedirectStandardInput = true;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.CreateNoWindow = true;
                process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                process.StartInfo.StandardErrorEncoding = Encoding.UTF8;

                // 异步逐行处理 stdout，实时显示进度
                process.OutputDataReceived += (s, ev) =>
                {
                    if (string.IsNullOrEmpty(ev.Data)) return;
                    HandleStreamEvent(ev.Data);
                };
                process.ErrorDataReceived += (s, ev) =>
                {
                    if (!string.IsNullOrWhiteSpace(ev.Data))
                        LogToUI($"[stderr] {ev.Data}");
                };

                process.Start();
                _aiProcess = process;   // 暴露给 Stop 按钮
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // 启动计时器，让用户看到 AI 在工作
                var stopwatch = Stopwatch.StartNew();
                var timer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                Application.Current.Dispatcher.Invoke(() =>
                {
                    timer.Tick += (s, ev) =>
                    {
                        BtnGenerateRun.Content = $"⏹ Stop ({stopwatch.Elapsed.TotalSeconds:F0}s)";
                    };
                    timer.Start();
                });

                // 自动注入当前 VPP 文件路径作为上下文
                string fullPrompt = prompt;
                if (!string.IsNullOrEmpty(_vppFilePath) && File.Exists(_vppFilePath))
                {
                    string absVppPath = Path.GetFullPath(_vppFilePath);
                    fullPrompt = $"[Context] Current VPP file: {absVppPath}\n\n[User request] {prompt}";
                }

                // 通过 stdin 用 UTF-8 发送 prompt，避免中文乱码
                using (var sw = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
                {
                    sw.WriteLine(fullPrompt);
                }

                process.WaitForExit();
                stopwatch.Stop();
                Application.Current.Dispatcher.Invoke(() => timer.Stop());
                LogToUI($"[System] Done in {stopwatch.Elapsed.TotalSeconds:F1}s");
            }
            catch (Exception ex)
            {
                LogToUI($"[System Error] {ex.Message}");
            }
            finally
            {
                _aiProcess = null;
                // 无论成功失败，都解锁按钮
                UnlockGenerateButton();
            }
        }

        // 杀整个进程树: cmd.exe -> ccr -> claude (node) -> VppDriver.exe
        // .NET 4.8 没有 Process.Kill(true), 用 taskkill /F /T 走系统调用
        private void StopAiProcess()
        {
            try
            {
                var p = _aiProcess;
                if (p == null || p.HasExited)
                {
                    LogToUI("[System] No active AI process to stop.");
                    return;
                }
                int pid = p.Id;
                LogToUI($"[System] Stopping AI process tree (PID {pid})...");

                using (var killer = new Process())
                {
                    killer.StartInfo.FileName = "taskkill";
                    killer.StartInfo.Arguments = $"/F /T /PID {pid}";
                    killer.StartInfo.UseShellExecute = false;
                    killer.StartInfo.CreateNoWindow = true;
                    killer.StartInfo.RedirectStandardOutput = true;
                    killer.StartInfo.RedirectStandardError = true;
                    killer.Start();
                    killer.WaitForExit(3000);
                }
                // process.WaitForExit() 在 RunCcrCommand 里会立即返回, finally 块会重置 UI
            }
            catch (Exception ex)
            {
                LogToUI($"[Error] Stop failed: {ex.Message}");
            }
        }

        private string EscapeForCmd(string input)
        {
            // 转义双引号，防止 cmd 解析错误
            return input.Replace("\"", "\\\"");
        }

        private void HandleStreamEvent(string line)
        {
            try
            {
                JObject evt = JObject.Parse(line);
                string type = evt["type"]?.ToString();

                if (type == "system")
                {
                    string subtype = evt["subtype"]?.ToString();
                    if (subtype == "init") LogToUI("[System] AI initialized, thinking...");
                }
                else if (type == "assistant")
                {
                    var content = evt["message"]?["content"] as JArray;
                    if (content == null) return;
                    foreach (var item in content)
                    {
                        string itemType = item["type"]?.ToString();
                        if (itemType == "text")
                        {
                            string text = item["text"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(text)) LogToUI($"[AI] {text}");
                        }
                        else if (itemType == "tool_use")
                        {
                            string toolName = item["name"]?.ToString();

                            // AI 想问用户问题 -> 弹醒目块, 自动 stop, 聚焦输入框
                            if (toolName == "AskUserQuestion")
                            {
                                HandleAiQuestion(item["input"] as JObject);
                                return;
                            }

                            // 去掉 mcp__visionpro__ 前缀让 log 短一点
                            string shortName = toolName?.StartsWith("mcp__visionpro__") == true
                                ? toolName.Substring("mcp__visionpro__".Length)
                                : toolName;
                            string argsPreview = FormatToolArgs(item["input"] as JObject);
                            LogToUI($"[Tool] {shortName}({argsPreview})");
                        }
                    }
                }
                else if (type == "user")
                {
                    var content = evt["message"]?["content"] as JArray;
                    if (content == null) return;
                    foreach (var item in content)
                    {
                        if (item["type"]?.ToString() == "tool_result")
                        {
                            bool isError = item["is_error"]?.Value<bool>() ?? false;
                            string resultText = item["content"]?.ToString();
                            if (isError)
                            {
                                LogToUI($"   ↳ [Error] {Truncate(resultText, 200)}");
                            }
                            else
                            {
                                LogToUI($"   ↳ [OK] {Truncate(resultText, 120)}");
                            }
                        }
                    }
                }
                else if (type == "result")
                {
                    string sid = evt["session_id"]?.ToString();
                    if (!string.IsNullOrEmpty(sid)) _sessionId = sid;

                    bool isError = evt["is_error"]?.Value<bool>() ?? false;
                    string result = evt["result"]?.ToString();
                    if (isError) LogToUI($"[Claude Error] {result}");
                    else if (!string.IsNullOrWhiteSpace(result)) LogToUI($"[Final] {result}");
                }
            }
            catch
            {
                // 非 JSON 行（路由日志、警告等），原样显示
                LogToUI($"[Raw] {Truncate(line, 300)}");
            }
        }

        // 把 tool_use 的 input JSON 拍成单行可读字串
        private static string FormatToolArgs(JObject input)
        {
            if (input == null) return "";
            var parts = new System.Collections.Generic.List<string>();
            foreach (var prop in input.Properties())
            {
                string v;
                var token = prop.Value;
                if (token.Type == JTokenType.String) v = $"\"{Truncate(token.ToString(), 60)}\"";
                else if (token.Type == JTokenType.Array || token.Type == JTokenType.Object) v = Truncate(token.ToString(Newtonsoft.Json.Formatting.None), 60);
                else v = token.ToString();
                parts.Add($"{prop.Name}={v}");
            }
            return string.Join(", ", parts);
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        private void UnlockGenerateButton()
        {
            _isWaitingForResponse = false;
            Application.Current.Dispatcher.Invoke(() =>
            {
                BtnGenerateRun.IsEnabled = true;
                BtnGenerateRun.Content = "Generate & Run";
            });
        }

        // ===== 富文本 log 配色 (一处定义,全文复用) =====
        private static readonly Brush ColorUser    = new SolidColorBrush(Color.FromRgb(78, 201, 176));   // teal
        private static readonly Brush ColorAi      = new SolidColorBrush(Color.FromRgb(86, 156, 214));   // blue
        private static readonly Brush ColorTool    = new SolidColorBrush(Color.FromRgb(197, 134, 192));  // mauve
        private static readonly Brush ColorOk      = new SolidColorBrush(Color.FromRgb(106, 153, 85));   // green
        private static readonly Brush ColorError   = new SolidColorBrush(Color.FromRgb(244, 71, 71));    // red
        private static readonly Brush ColorSystem  = new SolidColorBrush(Color.FromRgb(130, 130, 130));  // gray
        private static readonly Brush ColorFinal   = new SolidColorBrush(Color.FromRgb(220, 220, 170));  // soft yellow
        private static readonly Brush ColorBody    = new SolidColorBrush(Color.FromRgb(220, 220, 220));  // light
        private static readonly Brush ColorDim     = new SolidColorBrush(Color.FromRgb(110, 110, 110));  // dim gray
        private static readonly FontFamily MonoFont = new FontFamily("Consolas");

        // 把 "[Tag] body" 拆成 (tag, body) 两段并按 tag 着色
        private void LogToUI(string msg)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                var para = BuildLogParagraph(msg);
                RtbAiLog.Document.Blocks.Add(para);
                RtbAiLog.ScrollToEnd();
            });
        }

        private Paragraph BuildLogParagraph(string msg)
        {
            var para = new Paragraph { Margin = new Thickness(0, 1, 0, 1) };

            // 缩进的 tool 结果行: "   ↳ [OK] ..." / "   ↳ [Error] ..."
            if (msg.StartsWith("   ↳ [OK]"))
            {
                para.Margin = new Thickness(20, 0, 0, 0);
                para.Inlines.Add(new Run("↳ ") { Foreground = ColorDim });
                para.Inlines.Add(new Run(Truncate(msg.Substring("   ↳ [OK] ".Length), 200))
                {
                    Foreground = ColorOk, FontFamily = MonoFont, FontSize = 11
                });
                return para;
            }
            if (msg.StartsWith("   ↳ [Error]"))
            {
                para.Margin = new Thickness(20, 0, 0, 0);
                para.Inlines.Add(new Run("↳ ") { Foreground = ColorDim });
                para.Inlines.Add(new Run(Truncate(msg.Substring("   ↳ [Error] ".Length), 220))
                {
                    Foreground = ColorError, FontFamily = MonoFont, FontSize = 11
                });
                return para;
            }

            // 标准 "[Tag] body" 行
            int closeIdx = msg.StartsWith("[") ? msg.IndexOf(']') : -1;
            if (closeIdx > 0)
            {
                string tag = msg.Substring(1, closeIdx - 1);
                string body = closeIdx + 2 <= msg.Length ? msg.Substring(closeIdx + 2) : "";
                ApplyTagStyle(para, tag, body);
                return para;
            }

            // 兜底
            para.Inlines.Add(new Run(msg) { Foreground = ColorBody });
            return para;
        }

        private void ApplyTagStyle(Paragraph para, string tag, string body)
        {
            switch (tag)
            {
                case "User":
                    para.Inlines.Add(new Run("YOU  ") { Foreground = ColorUser, FontWeight = FontWeights.Bold });
                    para.Inlines.Add(new Run(body) { Foreground = Brushes.White });
                    break;
                case "AI":
                    para.Inlines.Add(new Run("AI   ") { Foreground = ColorAi, FontWeight = FontWeights.Bold });
                    para.Inlines.Add(new Run(body) { Foreground = ColorBody });
                    break;
                case "Tool":
                    para.Inlines.Add(new Run("→ ") { Foreground = ColorDim, FontFamily = MonoFont });
                    para.Inlines.Add(new Run(body) { Foreground = ColorTool, FontFamily = MonoFont, FontSize = 11 });
                    break;
                case "Final":
                    para.Inlines.Add(new Run("✓ ") { Foreground = ColorFinal, FontWeight = FontWeights.Bold });
                    para.Inlines.Add(new Run(body) { Foreground = ColorFinal });
                    break;
                case "System":
                    para.Inlines.Add(new Run(body) { Foreground = ColorSystem, FontStyle = FontStyles.Italic, FontSize = 11 });
                    break;
                case "Claude Error":
                case "System Error":
                case "Error":
                    para.Inlines.Add(new Run("✗ " + tag + ": ") { Foreground = ColorError, FontWeight = FontWeights.Bold });
                    para.Inlines.Add(new Run(body) { Foreground = ColorError });
                    break;
                case "Raw":
                case "stderr":
                    para.Inlines.Add(new Run($"[{tag}] ") { Foreground = ColorDim, FontSize = 10 });
                    para.Inlines.Add(new Run(body) { Foreground = ColorDim, FontSize = 10, FontStyle = FontStyles.Italic });
                    break;
                default:
                    para.Inlines.Add(new Run($"[{tag}] ") { Foreground = ColorDim });
                    para.Inlines.Add(new Run(body) { Foreground = ColorBody });
                    break;
            }
        }

        // AI 调 AskUserQuestion 时弹出醒目提示, 自动 stop, 聚焦输入框
        private void HandleAiQuestion(JObject input)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                var questions = input?["questions"] as JArray;
                string question = "AI is asking a question.";
                JArray options = null;
                if (questions != null && questions.Count > 0)
                {
                    question = questions[0]["question"]?.ToString() ?? question;
                    options = questions[0]["options"] as JArray;
                }

                var block = new Paragraph
                {
                    Background = new SolidColorBrush(Color.FromRgb(60, 45, 20)),
                    Padding = new Thickness(12, 8, 12, 10),
                    Margin = new Thickness(0, 8, 0, 8)
                };
                block.Inlines.Add(new Run("🤔  AI needs your input\n")
                {
                    FontWeight = FontWeights.Bold, FontSize = 13,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 180, 80))
                });
                block.Inlines.Add(new Run(question)
                {
                    Foreground = Brushes.White, FontSize = 12
                });
                if (options != null)
                {
                    foreach (var opt in options)
                    {
                        string label = opt["label"]?.ToString() ?? "";
                        string desc = opt["description"]?.ToString() ?? "";
                        block.Inlines.Add(new Run($"\n  • {label}")
                        {
                            FontWeight = FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Color.FromRgb(210, 210, 210))
                        });
                        if (!string.IsNullOrEmpty(desc))
                            block.Inlines.Add(new Run($" — {desc}")
                            {
                                Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 160))
                            });
                    }
                }
                block.Inlines.Add(new Run("\n\n→ Type your answer below and click Generate to resume.")
                {
                    FontStyle = FontStyles.Italic,
                    Foreground = new SolidColorBrush(Color.FromRgb(140, 200, 110))
                });
                RtbAiLog.Document.Blocks.Add(block);
                RtbAiLog.ScrollToEnd();

                // 杀掉当前 AI 进程, 等用户输入答案
                StopAiProcess();
                TxtAiRequirement.Focus();
                Keyboard.Focus(TxtAiRequirement);
            });
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            try
            {
                _vppWatcher?.Dispose();
            }
            catch { }
        }
    }

    public class WizardStep
    {
        public int Number { get; set; }
        public string Title { get; set; }
        public string Hint { get; set; }
    }
}
