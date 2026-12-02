using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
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
        private string? _sessionId;
        private List<CogRecordImage> _records = new List<CogRecordImage>();
        private RecordImageRenderer _renderer;

        private AppSettings _settings = AppSettings.Load();
        private KiroStreamReader _kiroStream = new KiroStreamReader();
        private Run? _streamingText;
        private volatile bool _stopRequested;
        private bool _closeAfterStop;

        public MainWindow()
        {
            InitializeComponent();

            AppPaths.EnsureDirectories();
            EnsureMcpConfig();

            BtnGenerateRun.Click += BtnGenerateRun_Click;
            BtnResetSession.Click += BtnResetSession_Click;
            BtnOpenVpp.Click += BtnOpenVpp_Click;
            BtnSettings.Click += BtnSettings_Click;

            // Record Browser
            // Refresh = re-scan; run only if nothing is found (running an acquisition-mode job with
            // no camera would wipe the image the .vpp shipped with — see RefreshSmart).
            BtnRefreshRecords.Click += (s, e) => RefreshSmart(allowRun: true);
            BtnPreview.Click += BtnPreview_Click;
            BtnSendImage.Click += BtnSendImage_Click;
            CmbRecords.SelectionChanged += (s, e) => { if (PopupPreview.IsOpen) RenderPreview(); };

            // Enter to send
            TxtAiRequirement.PreviewKeyDown += TxtAiRequirement_PreviewKeyDown;

            UpdateCurrentVppLabel();
            Preflight();

            // Let App's global exception handlers surface errors in this chat log.
            App.UiLog = msg => LogToUI(msg);

            // Heavy startup work (load the full Cognex assembly set, then deserialize the .vpp) is
            // deferred until after the window is shown, so it paints immediately instead of freezing
            // on a blank frame while ~dozens of assemblies load. See OnWindowLoaded.
            Loaded += OnWindowLoaded;
            Closing += (s, e) =>
            {
                if (!_isWaitingForResponse) return;
                e.Cancel = true; // Keep the dispatcher alive until output callbacks have drained.
                _closeAfterStop = true;
                StopAiProcess();
            };
        }

        private bool _startupInitDone;

        /// <summary>
        /// Runs the expensive startup sequence after the window is visible. The Cognex assembly
        /// preload (the slow part) runs on a background thread; the .vpp load + file watcher then
        /// run back on the UI thread. Ordering is mandatory: assemblies MUST be loaded before
        /// LoadVppFile, or CogSerializer silently drops tools whose assemblies aren't present yet.
        /// </summary>
        private async void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (_startupInitDone) return;   // Loaded can fire again (e.g. window re-shown); init once.
            _startupInitDone = true;

            BtnGenerateRun.IsEnabled = false;
            TxtRecordCount.Text = "loading VisionPro…";
            try
            {
                await Task.Run(() => EnsureCognexEditorsLoaded());
                // Back on the UI thread: warm the Cognex display COM subsystem before the first
                // editor is shown, so its grey-colormap init doesn't fail cold on first launch.
                CognexDisplayPrewarmer.Prewarm(LogToUI);
                LoadVppFile();
                SetupFileWatcher();
            }
            catch (Exception ex)
            {
                LogToUI($"[Error] Startup initialization failed: {ex.Message}");
            }
            finally
            {
                BtnGenerateRun.IsEnabled = true;
            }
        }

        // ---- Native title bar theming (the non-client area WPF doesn't style) ----
        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20; // 19 on Win10 1809–1909
        private const int DWMWA_BORDER_COLOR  = 34; // Win11 22000+
        private const int DWMWA_CAPTION_COLOR = 35; // Win11 22000+
        private const int DWMWA_TEXT_COLOR    = 36; // Win11 22000+

        // COLORREF is 0x00BBGGRR. Match the app's dark surface so the title bar blends in.
        private static int Rgb(byte r, byte g, byte b) => r | (g << 8) | (b << 16);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;

                int on = 1;
                if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int)); // older Win10 attribute index

                // Win11-only: tint the caption/border to the dark palette (ignored/handled on older OS).
                int caption = Rgb(0x16, 0x1A, 0x23); // Surface
                int border  = Rgb(0x2A, 0x31, 0x40); // BorderSubtle
                int text    = Rgb(0xE6, 0xE9, 0xEF); // TextPrimary
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR,  ref border,  sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR,    ref text,    sizeof(int));
            }
            catch { /* DWM unavailable (older OS) — keep default chrome */ }
        }

        /// <summary>
        /// (Re)generates the workspace Kiro agent with its embedded MCP driver. The absolute
        /// driver path is machine-specific, so this runs at startup and after any settings change.
        /// </summary>
        private bool EnsureMcpConfig()
        {
            string? driver = AppPaths.ResolveDriverExe(_settings.DriverPath);
            if (driver == null)
            {
                LogToUI("[System Error] VppDriver.exe not found. Set its path in ⚙ Model, " +
                        "or place it in the install 'driver' folder.");
                return false;
            }
            try { McpConfig.Write(AppPaths.McpConfigFile, driver); return true; }
            catch (Exception ex) { LogToUI($"[System Error] Failed to write MCP config: {ex.Message}"); return false; }
        }

        /// <summary>Surfaces missing prerequisites as friendly chat messages instead of cryptic failures.</summary>
        private void Preflight()
        {
            if (_settings.LoadWarning != null) LogToUI("[System] " + _settings.LoadWarning);
            if (KiroCli.ResolveExecutable(_settings.KiroPath) == null)
                LogToUI("[System] Kiro CLI not found. Open Model settings and select kiro-cli.exe.");
            if (AppPaths.SkillFile == null)
                LogToUI("[System] Expert skill file not bundled (assets\\skills\\...); the AI will run " +
                        "without the VisionPro system prompt.");
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_isWaitingForResponse) return;
            var dlg = new SettingsWindow(AppSettings.Load()) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                var previous = _settings;
                _settings = AppSettings.Load();
                if (previous.DriverPath != _settings.DriverPath || previous.KiroPath != _settings.KiroPath
                    || (!string.IsNullOrEmpty(previous.Model) && string.IsNullOrEmpty(_settings.Model)))
                {
                    _sessionId = null;
                    LogToUI("[System] Session reset for the new CLI, driver or default model.");
                }
                EnsureMcpConfig();
                LogToUI("[System] Kiro model: " + (string.IsNullOrEmpty(_settings.Model) ? "CLI default" : _settings.Model));
            }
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

        /// <param name="autoRun">
        /// When true, the freshly loaded pipeline is executed once so its run-record images exist.
        /// Image records come from <c>CreateLastRunRecord()</c> — live, in-memory run state, NOT data
        /// stored in the .vpp. A file loaded from disk has never been run in this process, so without
        /// this it would show "no records" (and switching back to a previously-viewed VPP would too,
        /// because the earlier run results belonged to a now-discarded object instance).
        /// The MCP-driven watcher reload passes false: it trusts the run state the AI just produced.
        /// </param>
        private void LoadVppFile(bool autoRun = true)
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
                _records = new List<CogRecordImage>();

                Application.Current.Dispatcher.Invoke(() =>
                {
                    // Collect images BEFORE attaching the editor: binding a CogJobManagerEdit to the
                    // manager re-initializes the job's acquisition and clears the image the .vpp
                    // shipped with (the driver, which has no editor, keeps it). We capture the
                    // ICogImage references while the freshly-deserialized graph is still pristine.
                    RefreshSmart(allowRun: autoRun);
                    UpdateDisplay();
                });
            }
            catch (Exception ex)
            {
                LogToUI($"[Error Loading VPP] {ex.Message}");
            }
        }

        /// <summary>
        /// Collect images first, and only run the pipeline if that found nothing. Order matters:
        /// for an acquisition-mode job (image-database/camera source) calling Run() begins a cycle
        /// that CLEARS the current input image before trying to acquire — and if acquisition fails
        /// (no camera/AcqFifo on this machine) it wipes the image the .vpp shipped with. So we never
        /// run when there's already an image to show; we only run as a fallback for pipelines that
        /// genuinely need a run to produce one.
        /// </summary>
        private void RefreshSmart(bool allowRun)
        {
            RefreshRecords();
            if (allowRun && _records.Count == 0)
            {
                TryRunRoot();
                RefreshRecords();
            }
        }

        /// <summary>Best-effort run of the root object, mirroring the driver's run semantics.</summary>
        private void TryRunRoot()
        {
            if (_vppRoot == null) return;
            try
            {
                switch (_vppRoot)
                {
                    case CogJobManager mgr: mgr.Run(); break;
                    case CogJob job: job.Run(); break;
                    case ICogTool tool: tool.Run(); break;
                }
            }
            catch (Exception ex)
            {
                LogToUI($"[System] Pipeline not auto-run ({ex.Message}). Configure an image source, then click 🔄 Refresh.");
            }
        }

        private void EnsureCognexEditorsLoaded()
        {
            string[] candidateDirs =
            {
                @"C:\Program Files\Cognex\VisionPro\ReferencedAssemblies",
                @"C:\Program Files\Cognex\VisionPro\bin",
            };

            // Preload EVERY Cognex.VisionPro.* assembly BEFORE any .vpp is deserialized. This is
            // critical, not cosmetic: CogSerializer silently DROPS any tool whose defining assembly
            // isn't loaded yet. With only a handful of assemblies referenced, a customer VPP that uses
            // e.g. CogImageConvertTool (Cognex.VisionPro.ImageProcessing) or CogBlobTool loses those
            // tools — and their images — on load (the tool, its InputImage, everything just vanishes,
            // and the editor can later crash trying to display the half-built graph). We can't predict
            // which tools a given VPP contains, so we load the whole canonical assembly set up front.
            var existingDirs = candidateDirs.Where(Directory.Exists).ToList();
            if (existingDirs.Count == 0)
            {
                LogToUI("[Warning] Cognex assembly folders not found — VPP tools may fail to load.");
                return;
            }

            var loaded = new HashSet<string>(
                AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name),
                StringComparer.OrdinalIgnoreCase);

            int count = 0;
            // Scan ALL candidate folders: ReferencedAssemblies holds the public API set, but some tool
            // implementation assemblies (e.g. the one defining CogImageConvertTool) live only under bin.
            foreach (string dir in existingDirs)
            {
                foreach (string full in Directory.GetFiles(dir, "Cognex.VisionPro*.dll"))
                {
                    string baseName = Path.GetFileNameWithoutExtension(full);
                    if (loaded.Contains(baseName)) continue;
                    try
                    {
                        Assembly.LoadFrom(full);
                        loaded.Add(baseName);
                        count++;
                    }
                    catch { /* some assemblies can't load standalone (native deps); skip — not all are needed */ }
                }
            }
            if (count > 0) LogToUI($"[System] Preloaded {count} Cognex assemblies for full VPP type resolution.");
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
                var subjectProp = editorType.GetProperty("Subject");

                // Reuse the existing editor when the root type is unchanged (e.g. the same .vpp was
                // rewritten on disk and reloaded). Tearing down and re-instantiating the editor each
                // reload rebuilds its hosted Cognex COM display surface from scratch; doing that
                // repeatedly — then immediately feeding it a freshly-run record tree — leaves the
                // ActiveX display half-initialized and makes its image-selection combo throw
                // CogDisplay.ClearImage8GreyColorMap → 0x80004005 on the next RecordChange. Just
                // re-assigning Subject on the already-realized editor avoids that COM churn.
                if (_vppEditor != null && _vppEditor.GetType() == editorType && subjectProp != null)
                {
                    subjectProp.SetValue(_vppEditor, _vppRoot);
                    LogToUI($"[System] Rebound {_vppRoot.GetType().Name} in existing {editorType.Name}.");
                    return;
                }

                var editor = (System.Windows.Forms.Control)Activator.CreateInstance(editorType);
                if (subjectProp != null) subjectProp.SetValue(editor, _vppRoot);

                // Dispose the previous editor before swapping; otherwise each VPP switch leaks a
                // WinForms control (and its bound, now-stale tool graph).
                var old = _vppEditor;
                _vppEditor = editor;
                HostDisplay.Child = editor;
                try { old?.Dispose(); } catch { }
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
                // autoRun: true — a from-disk reload is ALWAYS a fresh object instance whose run
                // state is empty (the AI's prior run belonged to a now-discarded instance), so we
                // must re-run to produce record images. RefreshSmart only runs when the static
                // image scan found nothing, so this won't clobber an image the .vpp shipped with.
                LoadVppFile(autoRun: true);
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

            if (KiroCli.ResolveExecutable(_settings.KiroPath) == null || AppPaths.ResolveDriverExe(_settings.DriverPath) == null)
            {
                LogToUI("[System Error] Configure Kiro CLI and VppDriver in Model settings first.");
                return;
            }
            if (!EnsureMcpConfig()) return;
            _stopRequested = false;
            _streamingText = null;
            BtnSettings.IsEnabled = false;
            BtnResetSession.IsEnabled = false;
            BtnOpenVpp.IsEnabled = false;
            _isWaitingForResponse = true;
            BtnGenerateRun.Content = "⏹ Stop";
            TxtStatus.Text = "Thinking…";
            TxtStatus.Foreground = ColorAccent;
            DotStatus.Fill = ColorAccent;

            LogToUI($"[User] {userText}");
            TxtAiRequirement.Clear();

            await Task.Run(() => RunKiroCommand(userText));
        }

        private void RunKiroCommand(string prompt)
        {
            System.Windows.Threading.DispatcherTimer? timer = null;
            Process? process = null;
            try
            {
                process = new Process
                {
                    StartInfo = KiroCli.StartInfo(_settings.KiroPath, KiroCli.ChatArguments(_settings.Model, _sessionId))
                };
                _kiroStream = new KiroStreamReader();
                _kiroStream.Log += LogToUI;
                _kiroStream.TextChanged += text => Application.Current.Dispatcher.Invoke(() =>
                {
                    if (_streamingText == null)
                    {
                        _streamingText = new Run();
                        var paragraph = new Paragraph { Margin = new Thickness(0, 5, 0, 5) };
                        paragraph.Inlines.Add(new Run("[AI] ") { Foreground = ColorAccent });
                        paragraph.Inlines.Add(_streamingText);
                        RtbAiLog.Document.Blocks.Add(paragraph);
                    }
                    _streamingText.Text = text;
                    RtbAiLog.ScrollToEnd();
                });
                process.OutputDataReceived += (s, ev) =>
                {
                    if (string.IsNullOrEmpty(ev.Data)) return;
                    _kiroStream.Accept(ev.Data);
                    if (_kiroStream.SessionId != null) _sessionId = _kiroStream.SessionId;
                };
                process.ErrorDataReceived += (s, ev) =>
                {
                    if (!string.IsNullOrWhiteSpace(ev.Data))
                        LogToUI($"[stderr] {ev.Data}");
                };

                if (_stopRequested) return;
                process.Start();
                _aiProcess = process;
                if (_stopRequested) StopAiProcess();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var stopwatch = Stopwatch.StartNew();
                Application.Current.Dispatcher.Invoke(() =>
                {
                    timer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromSeconds(1)
                    };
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
                if (_stopRequested) LogToUI("[System] Stopped.");
                else if (process.ExitCode != 0 || _kiroStream.Failed)
                    LogToUI($"[System Error] Kiro exited with code {process.ExitCode}. Check the error above; if not logged in, run kiro-cli login.");
                else if (!_kiroStream.Finished)
                    LogToUI("[System Error] Kiro ended without a completion event.");
                else LogToUI($"[System] Done in {stopwatch.Elapsed.TotalSeconds:F1}s");
            }
            catch (Exception ex)
            {
                LogToUI($"[System Error] {ex.Message}");
                // Disposing Process alone does not stop Kiro or its MCP child.
                if (_aiProcess != null)
                {
                    StopAiProcess();
                    if (process != null && process.WaitForExit(5000)) process.WaitForExit();
                }
            }
            finally
            {
                _aiProcess = null;
                process?.Dispose();
                Application.Current.Dispatcher.Invoke(() =>
                {
                    timer?.Stop();
                    BtnSettings.IsEnabled = true;
                    BtnResetSession.IsEnabled = true;
                    BtnOpenVpp.IsEnabled = true;
                });
                UnlockGenerateButton();
                Application.Current.Dispatcher.Invoke(() => { if (_closeAfterStop) Close(); });
            }
        }

        private void StopAiProcess()
        {
            _stopRequested = true;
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
                BtnGenerateRun.Content = "Send  🚀";
                TxtStatus.Text = "Ready";
                TxtStatus.Foreground = ColorOk;
                DotStatus.Fill = ColorOk;
            });
        }

        // Role accent colors (refreshed to match the modern dark palette).
        private static readonly Brush ColorUser    = Freeze(Color.FromRgb(45, 212, 191));   // teal
        private static readonly Brush ColorAi      = Freeze(Color.FromRgb(96, 165, 250));    // blue
        private static readonly Brush ColorTool    = Freeze(Color.FromRgb(192, 132, 252));   // violet
        private static readonly Brush ColorOk      = Freeze(Color.FromRgb(74, 222, 128));    // green
        private static readonly Brush ColorError   = Freeze(Color.FromRgb(248, 113, 113));   // red
        private static readonly Brush ColorSystem  = Freeze(Color.FromRgb(122, 132, 146));   // grey
        private static readonly Brush ColorFinal   = Freeze(Color.FromRgb(252, 211, 77));    // amber
        private static readonly Brush ColorBody    = Freeze(Color.FromRgb(214, 220, 230));
        private static readonly Brush ColorDim     = Freeze(Color.FromRgb(107, 116, 128));
        private static readonly Brush ColorAccent  = Freeze(Color.FromRgb(79, 140, 255));    // accent blue

        // Translucent fills for chat "bubble" backgrounds (sit on the #0F1117 chat surface).
        private static readonly Brush FillUser  = Freeze(Color.FromArgb(28, 45, 212, 191));
        private static readonly Brush FillAi    = Freeze(Color.FromArgb(26, 96, 165, 250));
        private static readonly Brush FillFinal = Freeze(Color.FromArgb(28, 252, 211, 77));

        private static readonly FontFamily MonoFont = new FontFamily("Consolas");

        private static Brush Freeze(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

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

        /// <summary>Turns a log paragraph into a chat "bubble": tinted background with a left accent stripe.</summary>
        private static void StyleBubble(Paragraph para, Brush fill, Brush stripe)
        {
            para.Background = fill;
            para.BorderBrush = stripe;
            para.BorderThickness = new Thickness(3, 0, 0, 0);
            para.Padding = new Thickness(10, 7, 10, 7);
            para.Margin = new Thickness(0, 5, 0, 5);
            para.LineHeight = 18;
        }

        private void ApplyTagStyle(Paragraph para, string tag, string body)
        {
            switch (tag)
            {
                case "User":
                    StyleBubble(para, FillUser, ColorUser);
                    para.Inlines.Add(new Run("YOU") { Foreground = ColorUser, FontWeight = FontWeights.Bold, FontSize = 10 });
                    para.Inlines.Add(new LineBreak());
                    para.Inlines.Add(new Run(body) { Foreground = Brushes.White });
                    break;
                case "AI":
                    StyleBubble(para, FillAi, ColorAi);
                    para.Inlines.Add(new Run("AI") { Foreground = ColorAi, FontWeight = FontWeights.Bold, FontSize = 10 });
                    para.Inlines.Add(new LineBreak());
                    MarkdownRenderer.Append(para, body, ColorBody, ColorFinal, MonoFont);
                    break;
                case "Tool":
                    para.Margin = new Thickness(6, 1, 0, 1);
                    para.Inlines.Add(new Run("→  ") { Foreground = ColorDim, FontFamily = MonoFont });
                    para.Inlines.Add(new Run(body) { Foreground = ColorTool, FontFamily = MonoFont, FontSize = 11 });
                    break;
                case "Final":
                    StyleBubble(para, FillFinal, ColorFinal);
                    para.Inlines.Add(new Run("✓  ") { Foreground = ColorFinal, FontWeight = FontWeights.Bold });
                    MarkdownRenderer.Append(para, body, ColorFinal, ColorAccent, MonoFont);
                    break;
                case "System":
                    para.Inlines.Add(new Run(body) { Foreground = ColorSystem, FontStyle = FontStyles.Italic, FontSize = 11 });
                    break;
                case "Kiro Error":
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
                TxtRecordCount.Text = "no image records";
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

            // Direct-property images have no ICogRecord — render them raw, skip the annotator.
            if (sel.Record != null)
            {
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
                // Export inside the workspace (Kiro's working directory) so the AI can Read it without a
                // permission prompt — files under %TEMP% are outside cwd and get blocked in
                // the non-interactive Kiro CLI session.
                string dir = AppPaths.Exports;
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
