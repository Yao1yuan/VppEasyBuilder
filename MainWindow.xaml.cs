using System;
using System.Collections.Generic;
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
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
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
        private object _vppRoot;
        private System.Windows.Forms.Control _vppEditor;
        private string _vppFilePath = "test.vpp";
        private FileSystemWatcher _vppWatcher;
        private System.Windows.Threading.DispatcherTimer _watcherDebounce;
        private Process _aiProcess;
        private bool _isWaitingForResponse;
        private string _sessionId;
        private List<CogRecordImage> _records = new List<CogRecordImage>();
        private RecordImageRenderer _renderer;

        // claude -p runs with this as its working directory. Anything we want the AI to be
        // able to Read without an (impossible, non-interactive) permission prompt must live
        // underneath it. Exported record PNGs go to <WorkspaceDir>\.vpp_exports for that reason.
        private const string WorkspaceDir = @"C:\Users\yaoyxi\Desktop\Code\VisionPro_Automation_Suite";

        public MainWindow()
        {
            InitializeComponent();

            EnsureCognexEditorsLoaded();
            LoadVppFile();
            SetupFileWatcher();

            BtnGenerateRun.Click += BtnGenerateRun_Click;
            BtnResetSession.Click += BtnResetSession_Click;
            BtnOpenVpp.Click += BtnOpenVpp_Click;

            // Quick Actions
            BtnActionExplain.Click += (s, e) => SendQuickAction("Explain the purpose and current configuration of the active vision tools.");
            BtnActionBindings.Click += (s, e) => SendQuickAction("Check all terminal bindings and report any unlinked or broken connections.");
            BtnActionReload.Click += (s, e) => LoadVppFile();

            // Record Browser
            BtnRefreshRecords.Click += (s, e) => RefreshRecords();
            BtnPreview.Click += BtnPreview_Click;
            BtnSendImage.Click += BtnSendImage_Click;
            CmbRecords.SelectionChanged += (s, e) => { if (PopupPreview.IsOpen) RenderPreview(); };

            // Enter to send
            TxtAiRequirement.PreviewKeyDown += TxtAiRequirement_PreviewKeyDown;

            UpdateCurrentVppLabel();
        }

        private void TxtAiRequirement_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    // Allow new line on Shift+Enter
                    return;
                }
                else
                {
                    // Send on Enter
                    e.Handled = true;
                    if (BtnGenerateRun.IsEnabled)
                    {
                        BtnGenerateRun_Click(this, new RoutedEventArgs());
                    }
                }
            }
        }

        private void SendQuickAction(string prompt)
        {
            if (_isWaitingForResponse) return;
            TxtAiRequirement.Text = prompt;
            BtnGenerateRun_Click(this, new RoutedEventArgs());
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
                    var mgr = new CogJobManager();
                    var job = new CogJob();
                    mgr.JobAdd(job);
                    loaded = mgr;
                    CogSerializer.SaveObjectToFile(loaded, _vppFilePath);
                }

                _vppRoot = loaded;

                Application.Current.Dispatcher.Invoke(() =>
                {
                    UpdateDisplay();
                    RefreshRecords();
                });
            }
            catch (Exception ex)
            {
                LogToUI($"[Error Loading VPP] {ex.Message}");
            }
        }

        private void EnsureCognexEditorsLoaded()
        {
            string[] candidateDirs =
            {
                @"C:\Program Files\Cognex\VisionPro\ReferencedAssemblies",
                @"C:\Program Files\Cognex\VisionPro\bin",
            };

            string[] editorDlls =
            {
                "Cognex.VisionPro.QuickBuild.Controls.dll",
                "Cognex.VisionPro.QuickBuild.Core.dll",
                "Cognex.VisionPro.ToolGroup.Controls.dll",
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

        private void UpdateDisplay()
        {
            if (_vppRoot == null) return;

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
            if (_isWaitingForResponse)
            {
                StopAiProcess();
                return;
            }

            string userText = TxtAiRequirement.Text.Trim();
            if (string.IsNullOrEmpty(userText)) return;

            _isWaitingForResponse = true;
            BtnGenerateRun.Content = "⏹ Stop";
            TxtStatus.Text = "Thinking...";
            TxtStatus.Foreground = new SolidColorBrush(Colors.DarkOrange);

            LogToUI($"[User] {userText}");
            TxtAiRequirement.Clear();

            await Task.Run(() => RunCcrCommand(userText));
        }

        private void RunCcrCommand(string prompt)
        {
            try
            {
                string targetDirectory = WorkspaceDir;

                var process = new Process();
                process.StartInfo.FileName = "cmd.exe";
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
                    "mcp__visionpro__kb_search," +
                    // Built-in read-only tools, pre-approved so the non-interactive `claude -p`
                    // session never dead-ends on a permission prompt the WPF chat can't answer.
                    // A bare tool name whitelists ALL of its calls regardless of file path, so
                    // the AI can open exported record PNGs and navigate without asking.
                    "Read,Glob,Grep";
                string resumeArg = !string.IsNullOrEmpty(_sessionId) ? $" --resume {_sessionId}" : "";
                process.StartInfo.Arguments = $"/c claude -p --output-format=stream-json --verbose --permission-mode=acceptEdits --allowedTools \"{allowedTools}\"{skillArg}{resumeArg}";
                process.StartInfo.WorkingDirectory = targetDirectory;
                process.StartInfo.UseShellExecute = false;

                // Force claude to use the logged-in Pro/Max subscription, NOT API-key billing.
                // A console ANTHROPIC_API_KEY in the user environment would otherwise be picked
                // up by the child and bill against pay-as-you-go credits ("Credit balance is too
                // low"). Scrub it (and the token) for the child only; the rest of the system env
                // is untouched. Remove() is a no-op if the variable isn't present.
                process.StartInfo.EnvironmentVariables.Remove("ANTHROPIC_API_KEY");
                process.StartInfo.EnvironmentVariables.Remove("ANTHROPIC_AUTH_TOKEN");

                process.StartInfo.RedirectStandardInput = true;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.CreateNoWindow = true;
                process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                process.StartInfo.StandardErrorEncoding = Encoding.UTF8;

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
                _aiProcess = process;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var stopwatch = Stopwatch.StartNew();
                var timer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                Application.Current.Dispatcher.Invoke(() =>
                {
                    timer.Tick += (s, ev) =>
                    {
                        TxtTimeMetrics.Text = $"{stopwatch.Elapsed.TotalSeconds:F0}s";
                    };
                    timer.Start();
                });

                string fullPrompt = prompt;
                if (!string.IsNullOrEmpty(_vppFilePath) && File.Exists(_vppFilePath))
                {
                    string absVppPath = Path.GetFullPath(_vppFilePath);
                    fullPrompt = $"[Context] Current VPP file: {absVppPath}\n\n[User request] {prompt}";
                }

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
                UnlockGenerateButton();
            }
        }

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
            }
            catch (Exception ex)
            {
                LogToUI($"[Error] Stop failed: {ex.Message}");
            }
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

                            if (toolName == "AskUserQuestion")
                            {
                                HandleAiQuestion(item["input"] as JObject);
                                return;
                            }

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
                LogToUI($"[Raw] {Truncate(line, 300)}");
            }
        }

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
                BtnGenerateRun.Content = "Send 🚀";
                TxtStatus.Text = "Ready";
                TxtStatus.Foreground = new SolidColorBrush(Color.FromRgb(106, 153, 85)); // Green
            });
        }

        private static readonly Brush ColorUser    = new SolidColorBrush(Color.FromRgb(78, 201, 176));
        private static readonly Brush ColorAi      = new SolidColorBrush(Color.FromRgb(86, 156, 214));
        private static readonly Brush ColorTool    = new SolidColorBrush(Color.FromRgb(197, 134, 192));
        private static readonly Brush ColorOk      = new SolidColorBrush(Color.FromRgb(106, 153, 85));
        private static readonly Brush ColorError   = new SolidColorBrush(Color.FromRgb(244, 71, 71));
        private static readonly Brush ColorSystem  = new SolidColorBrush(Color.FromRgb(130, 130, 130));
        private static readonly Brush ColorFinal   = new SolidColorBrush(Color.FromRgb(220, 220, 170));
        private static readonly Brush ColorBody    = new SolidColorBrush(Color.FromRgb(220, 220, 220));
        private static readonly Brush ColorDim     = new SolidColorBrush(Color.FromRgb(110, 110, 110));
        private static readonly FontFamily MonoFont = new FontFamily("Consolas");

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

            int closeIdx = msg.StartsWith("[") ? msg.IndexOf(']') : -1;
            if (closeIdx > 0)
            {
                string tag = msg.Substring(1, closeIdx - 1);
                string body = closeIdx + 2 <= msg.Length ? msg.Substring(closeIdx + 2) : "";
                ApplyTagStyle(para, tag, body);
                return para;
            }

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
                block.Inlines.Add(new Run("\n\n→ Type your answer below and click Send to resume.")
                {
                    FontStyle = FontStyles.Italic,
                    Foreground = new SolidColorBrush(Color.FromRgb(140, 200, 110))
                });
                RtbAiLog.Document.Blocks.Add(block);
                RtbAiLog.ScrollToEnd();

                StopAiProcess();
                TxtAiRequirement.Focus();
                Keyboard.Focus(TxtAiRequirement);
            });
        }

        // ============= Record Browser =============

        /// <summary>
        /// Walks the run-record tree of the loaded VPP, collects every image node,
        /// and repopulates the dropdown. Must be called on the UI thread.
        /// </summary>
        private void RefreshRecords()
        {
            try
            {
                _records = RecordImageCollector.Collect(_vppRoot);
            }
            catch (Exception ex)
            {
                _records = new List<CogRecordImage>();
                LogToUI($"[Warning] Record scan failed: {ex.Message}");
            }

            CmbRecords.ItemsSource = null;
            CmbRecords.ItemsSource = _records;
            CmbRecords.DisplayMemberPath = nameof(CogRecordImage.Display);

            if (_records.Count > 0)
            {
                CmbRecords.SelectedIndex = 0;
                TxtRecordCount.Text = $"{_records.Count} image record(s)";
            }
            else
            {
                TxtRecordCount.Text = "no image records (run the tool first)";
                PopupPreview.IsOpen = false;
            }

            bool hasRecords = _records.Count > 0;
            BtnPreview.IsEnabled = hasRecords;
            BtnSendImage.IsEnabled = hasRecords;

            if (PopupPreview.IsOpen) RenderPreview();
        }

        private void BtnPreview_Click(object sender, RoutedEventArgs e)
        {
            PopupPreview.IsOpen = !PopupPreview.IsOpen;
            if (PopupPreview.IsOpen) RenderPreview();
        }

        private void RenderPreview()
        {
            var sel = CmbRecords.SelectedItem as CogRecordImage;
            if (sel?.Record == null)
            {
                ImgPreview.Source = null;
                TxtPreviewPath.Text = "(no selection)";
                return;
            }

            try
            {
                using (var bmp = GetDisplayBitmap(sel, out bool annotated))
                {
                    if (bmp == null)
                    {
                        ImgPreview.Source = null;
                        TxtPreviewPath.Text = $"{sel.Path}  (no image)";
                        return;
                    }
                    ImgPreview.Source = ToBitmapImage(bmp);
                    TxtPreviewPath.Text = annotated ? $"{sel.Path}  [with graphics]" : $"{sel.Path}  [raw image]";
                }
            }
            catch (Exception ex)
            {
                ImgPreview.Source = null;
                TxtPreviewPath.Text = $"Preview failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Returns the selected record rendered as a bitmap. Prefers the annotated composite
        /// (image + graphic subrecords) via CogRecordDisplay; falls back to the raw image
        /// pixels if the display render fails. Caller owns/disposes the returned bitmap.
        /// </summary>
        private System.Drawing.Bitmap GetDisplayBitmap(CogRecordImage sel, out bool annotated)
        {
            annotated = false;
            try
            {
                if (_renderer == null) _renderer = new RecordImageRenderer();
                var bmp = _renderer.RenderAnnotated(sel.Record);
                annotated = true;
                return bmp;
            }
            catch (Exception ex)
            {
                LogToUI($"[Warning] Annotated render failed, falling back to raw image: {ex.Message}");
            }

            return sel.Image?.ToBitmap();
        }

        private void BtnSendImage_Click(object sender, RoutedEventArgs e)
        {
            var sel = CmbRecords.SelectedItem as CogRecordImage;
            if (sel?.Record == null)
            {
                LogToUI("[System] No image record selected.");
                return;
            }

            try
            {
                // Export inside the workspace (claude's cwd) so the AI can Read it without a
                // permission prompt — files under %TEMP% are outside cwd and get blocked in
                // the non-interactive claude -p session.
                string dir = Path.Combine(WorkspaceDir, ".vpp_exports");
                Directory.CreateDirectory(dir);
                string safe = Regex.Replace(sel.Path, "[^A-Za-z0-9_.-]", "_");
                if (string.IsNullOrEmpty(safe)) safe = "record";
                string pngPath = Path.Combine(dir, safe + ".png");

                bool annotated;
                using (var bmp = GetDisplayBitmap(sel, out annotated))
                {
                    if (bmp == null)
                    {
                        LogToUI("[Error] Selected record has no renderable image.");
                        return;
                    }
                    bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                }

                string graphicsNote = annotated
                    ? "（含工具标注图形，如 blob 边界、卡尺等）"
                    : "（仅原始图像，无标注图形）";
                string prompt =
                    $"请分析这张 VisionPro 运行记录图像{graphicsNote}：\n" +
                    $"- 记录路径 (record path): {sel.Path}\n" +
                    $"- 已导出本地文件 (exported PNG): {pngPath}\n\n" +
                    $"我的要求：";

                TxtAiRequirement.Text = prompt;
                TxtAiRequirement.Focus();
                TxtAiRequirement.CaretIndex = TxtAiRequirement.Text.Length;

                LogToUI($"[System] Exported '{sel.Path}' -> {pngPath}");
            }
            catch (Exception ex)
            {
                LogToUI($"[Error] Failed to export image: {ex.Message}");
            }
        }

        private static BitmapImage ToBitmapImage(System.Drawing.Bitmap bmp)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            try
            {
                _vppWatcher?.Dispose();
            }
            catch { }
            try
            {
                _renderer?.Dispose();
            }
            catch { }
        }
    }
}