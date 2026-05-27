using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using Cognex.VisionPro;
using Cognex.VisionPro.ToolBlock;
using System.Drawing;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public partial class MainWindow : Window
    {
        private CogToolBlockEditV2 _toolBlockEdit;
        private CogToolBlock _mainToolBlock;
        private string _vppFilePath = "test.vpp";
        private FileSystemWatcher _vppWatcher;
        private bool _isWaitingForResponse;
        private string _sessionId;

        public MainWindow()
        {
            InitializeComponent();

            // 1. 初始化原生 VisionPro 控件
            _toolBlockEdit = new CogToolBlockEditV2();
            HostDisplay.Child = _toolBlockEdit;

            // 2. 加载或创建 VPP
            LoadVppFile();

            // 3. 监听 VPP 文件变化 (实现热重载)
            SetupFileWatcher();

            BtnGenerateRun.Click += BtnGenerateRun_Click;
            BtnResetSession.Click += BtnResetSession_Click;
            BtnOpenVpp.Click += BtnOpenVpp_Click;

            UpdateCurrentVppLabel();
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
                if (File.Exists(_vppFilePath))
                {
                    _mainToolBlock = CogSerializer.LoadObjectFromFile(_vppFilePath) as CogToolBlock;
                    if (_mainToolBlock == null) _mainToolBlock = new CogToolBlock();
                }
                else
                {
                    _mainToolBlock = new CogToolBlock();
                    CogSerializer.SaveObjectToFile(_mainToolBlock, _vppFilePath);
                }

                // 必须在 UI 线程更新
                Application.Current.Dispatcher.Invoke(() =>
                {
                    _toolBlockEdit.Subject = _mainToolBlock;
                });
            }
            catch (Exception ex)
            {
                LogToUI($"[Error Loading VPP] {ex.Message}");
            }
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

            _vppWatcher.Changed += (s, e) =>
            {
                // 等待文件释放锁
                System.Threading.Thread.Sleep(500);
                LogToUI($"[System] VPP file updated by MCP Server. Reloading UI...");
                Application.Current.Dispatcher.Invoke(() => LoadVppFile());
            };
            _vppWatcher.EnableRaisingEvents = true;
        }

        private async void BtnGenerateRun_Click(object sender, RoutedEventArgs e)
        {
            if (_isWaitingForResponse)
            {
                MessageBox.Show("Please wait for the current response to complete.", "Busy");
                return;
            }

            string userText = TxtAiRequirement.Text.Trim();
            if (string.IsNullOrEmpty(userText)) return;

            // 锁定 UI
            _isWaitingForResponse = true;
            BtnGenerateRun.IsEnabled = false;
            BtnGenerateRun.Content = "Processing...";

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
                process.StartInfo.Arguments = $"/c ccr code -p --output-format=stream-json --verbose --permission-mode=acceptEdits --allowedTools \"{allowedTools}\"{skillArg}{resumeArg}";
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
                        BtnGenerateRun.Content = $"Processing... {stopwatch.Elapsed.TotalSeconds:F0}s";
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
                // 无论成功失败，都解锁按钮
                UnlockGenerateButton();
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
                            LogToUI($"[Tool] Calling {toolName}...");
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
                            if (isError)
                            {
                                string err = item["content"]?.ToString();
                                LogToUI($"[Tool Error] {Truncate(err, 200)}");
                            }
                            else
                            {
                                LogToUI("[Tool] OK");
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

        private void LogToUI(string msg)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                TxtAiLog.AppendText($"\n{msg}");
                TxtAiLog.ScrollToEnd();
            });
        }

        private void BtnLoadImage_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog openFileDialog = new OpenFileDialog();
            openFileDialog.Filter = "Image Files (*.bmp;*.jpg;*.png;*.idb)|*.bmp;*.jpg;*.png;*.idb|All files (*.*)|*.*";

            if (openFileDialog.ShowDialog() == true)
            {
                try
                {
                    Bitmap bmp = new Bitmap(openFileDialog.FileName);
                    CogImage8Grey cogImage = new CogImage8Grey(bmp);

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        if (_mainToolBlock != null)
                        {
                            if (!_mainToolBlock.Inputs.Contains("OutputImage"))
                            {
                                // 如果没有这个输入终端，动态加上
                                CogToolBlockTerminal term = new CogToolBlockTerminal("OutputImage", typeof(CogImage8Grey));
                                _mainToolBlock.Inputs.Add(term);
                            }
                            _mainToolBlock.Inputs["OutputImage"].Value = cogImage;
                            LogToUI($"[System] Loaded image: {openFileDialog.FileName}. Assigned to ToolBlock terminal.");

                            // 顺便保存一下，触发热重载或给后端的 VppDriver 用
                            CogSerializer.SaveObjectToFile(_mainToolBlock, _vppFilePath);
                        }
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error loading image: {ex.Message}", "Error");
                }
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
        }
    }
}
