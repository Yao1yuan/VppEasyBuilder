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
using static VppEasyBuilder.UiText;

namespace VppEasyBuilder
{
    public partial class MainWindow : Window
    {
        private object _vppRoot;
        private System.Windows.Forms.Control _vppEditor;
        private string _vppFilePath = Path.GetFullPath("test.vpp");
        private FileSystemWatcher _vppWatcher;
        private System.Windows.Threading.DispatcherTimer _watcherDebounce;
        private CopilotSession? _copilot;
        // Set when the project changed during a turn; the session is replaced once the turn ends.
        private bool _resetPending;
        private bool _isWaitingForResponse;
        private List<CogRecordImage> _records = new List<CogRecordImage>();
        private RecordImageRenderer _renderer;

        private AppSettings _settings = AppSettings.Load();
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
            BtnReview.Click += Review_Click;
            BtnUndo.Click += Undo_Click;
            BtnDiscard.Click += (s, e) => DiscardReview();

            BtnRefreshRecords.Click += (s, e) => RefreshRecords();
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
                if (_preparing) { e.Cancel = true; _closeAfterStop = true; return; }
                if (!_isWaitingForResponse) return;
                e.Cancel = true; // Keep the dispatcher alive until output callbacks have drained.
                _closeAfterStop = true;
                StopAiProcess();
            };
            // Ends the Copilot CLI and with it the VisionPro driver of the session.
            Closed += (s, e) => ResetCopilot(force: true, wait: true);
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
            TxtRecordCount.Text = Pick("Loading VisionPro…", "VisionPro wird geladen…");
            try
            {
                await Task.Run(() => EnsureCognexEditorsLoaded());
                foreach (string msg in CognexAssemblyResolver.Diagnose()) LogToUI(msg);
                // Back on the UI thread: warm the Cognex display COM subsystem before the first
                // editor is shown, so its grey-colormap init doesn't fail cold on first launch.
                CognexDisplayPrewarmer.Prewarm(LogToUI);
                LoadVppFile(allowCreate: true);
                SetupFileWatcher();
            }
            catch (Exception ex)
            {
                LogToUI("[Error] " + Pick("Startup failed: ", "Start fehlgeschlagen: ") + ex.Message);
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
        /// (Re)generates the workspace Copilot profile and MCP registration. The absolute
        /// driver path is machine-specific, so this runs at startup and after any settings change.
        /// </summary>
        private bool EnsureMcpConfig()
        {
            string? driver = AppPaths.ResolveDriverExe(_settings.DriverPath);
            if (driver == null)
            {
                LogToUI("[System Error] " + Pick("Select VppDriver.exe under Model.", "Wählen Sie VppDriver.exe unter Modell aus."));
                return false;
            }
            try
            {
                _proposalFile = Path.Combine(AppPaths.Workspace, $"proposal-{Guid.NewGuid():N}.json");
                McpConfig.Write(AppPaths.McpConfigFile, driver, _vppFilePath, _proposalFile);
                return true;
            }
            catch (Exception ex) { LogToUI($"[System Error] MCP: {ex.Message}"); return false; }
        }

        /// <summary>Surfaces missing prerequisites as friendly chat messages instead of cryptic failures.</summary>
        private void Preflight()
        {
            if (_settings.LoadWarning != null) LogToUI("[System] " + _settings.LoadWarning);
            if (CopilotCli.ResolveExecutable(_settings.CopilotPath) == null)
                LogToUI("[System] " + Pick("Select copilot.exe under Model.", "Wählen Sie copilot.exe unter Modell aus."));
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_isWaitingForResponse) return;
            var dlg = new SettingsWindow(AppSettings.Load()) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                var previous = _settings;
                _settings = AppSettings.Load();
                if (previous.DriverPath != _settings.DriverPath || previous.CopilotPath != _settings.CopilotPath
                    || (!string.IsNullOrEmpty(previous.Model) && string.IsNullOrEmpty(_settings.Model)))
                {
                    ResetCopilot();
                    DiscardReview();
                    LogToUI("[System] " + Pick("Session reset after settings change.", "Sitzung nach Änderung der Einstellungen zurückgesetzt."));
                }
                EnsureMcpConfig();
                LogToUI("[System] " + Pick("Model: ", "Modell: ") + (string.IsNullOrEmpty(_settings.Model) ? Pick("CLI default", "CLI-Standard") : _settings.Model));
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
            DiscardReview();
            ResetCopilot();
            LogToUI("[System] " + Pick("Session reset.", "Sitzung zurückgesetzt."));
        }

        private void BtnOpenVpp_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog
            {
                Filter = "VisionPro VPP (*.vpp)|*.vpp",
                Title = UiText.Open
            };
            if (dlg.ShowDialog() != true) return;
            if (_editorDirty && MessageBox.Show(this, Pick(
                "Discard unsaved editor changes and open the selected project?",
                "Ungespeicherte Änderungen verwerfen und das gewählte Projekt öffnen?"),
                UiText.Open, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

            string previous = _vppFilePath;
            _vppFilePath = dlg.FileName;
            if (!LoadVppFile()) { _vppFilePath = previous; return; }
            DiscardReview();
            _undo = null;
            BtnUndo.IsEnabled = false;
            _watcherDebounce?.Stop();
            try { _vppWatcher?.Dispose(); } catch { }
            SetupFileWatcher();
            UpdateCurrentVppLabel();

            ResetCopilot();
            LogToUI("[System] " + Pick("Opened: ", "Geöffnet: ") + _vppFilePath);
        }

        private void UpdateCurrentVppLabel()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                TxtCurrentVpp.Text = string.IsNullOrEmpty(_vppFilePath)
                    ? Pick("No VPP loaded", "Kein VPP geladen")
                    : _vppFilePath;
                TxtCurrentVpp.ToolTip = _vppFilePath;
            });
        }

        private bool LoadVppFile(bool allowCreate = false)
        {
            try
            {
                object loaded;
                string revision;
                if (allowCreate && !File.Exists(_vppFilePath))
                {
                    var mgr = new CogJobManager();
                    mgr.JobAdd(new CogJob());
                    using (var stream = new FileStream(_vppFilePath, FileMode.CreateNew, FileAccess.Write))
                        CogSerializer.SaveObjectToStream(mgr, stream);
                    loaded = mgr;
                    revision = ReviewedProposal.Fingerprint(_vppFilePath);
                }
                else
                {
                    using var stream = File.OpenRead(_vppFilePath);
                    revision = ReviewedProposal.Fingerprint(_vppFilePath);
                    loaded = CogSerializer.LoadObjectFromStream(stream) ?? throw new InvalidDataException("Empty VPP");
                }

                var previous = _vppRoot;
                UntrackEditor();
                _vppRoot = loaded;
                _loadedRevision = revision;
                // Capture stored images before attaching the acquisition editor.
                // Loading or refreshing a file must never start a new acquisition.
                RefreshRecords();
                UpdateDisplay();
                TrackEditor();
                ReleaseProject(previous);
                return true;
            }
            catch (Exception ex)
            {
                LogToUI("[Error] " + Pick("Cannot load VPP: ", "VPP konnte nicht geladen werden: ") + ex.Message);
                return false;
            }
        }

        private void EnsureCognexEditorsLoaded()
        {
            // Install location is detected (VPRO_ROOT / registry / Program Files), not hard-coded,
            // so other machines with a different install path work too.
            var candidateDirs = CognexAssemblyResolver.AssemblyDirs;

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
                LogToUI("[Warning] " + Pick("Cognex assemblies not found. Some tools may be missing.", "Cognex-Assemblys nicht gefunden. Möglicherweise fehlen Werkzeuge."));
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
                        // Load by identity first so the assembly binds in the default Load context
                        // (resolving to the copy-local file in the app dir when present). A bare
                        // LoadFrom of the Program Files copy puts a second instance of the same
                        // assembly in the LoadFrom context, giving two distinct CogJobManager types
                        // ("CogJobManager cannot be converted to CogJobManager") when the editor's
                        // Subject is assigned. Fall back to LoadFrom only if identity binding fails.
                        try { Assembly.Load(AssemblyName.GetAssemblyName(full)); }
                        catch (FileNotFoundException) { Assembly.LoadFrom(full); }
                        loaded.Add(baseName);
                        count++;
                    }
                    catch { /* some assemblies can't load standalone (native deps); skip — not all are needed */ }
                }
            }
            if (count > 0) LogToUI("[System] " + Pick($"Loaded {count} Cognex assemblies.", $"{count} Cognex-Assemblys geladen."));
        }

        private void UpdateDisplay()
        {
            if (_vppRoot == null) return;

            // A single CogJob has no standalone editor: CogJobEdit is hosted by CogJobManagerEdit and
            // hangs the UI thread on its own. Edit the job's vision tool (CogToolGroup/CogToolBlock).
            object subject = _vppRoot is CogJob rootJob && rootJob.VisionTool != null ? rootJob.VisionTool : _vppRoot;
            string baseName = subject.GetType().Name;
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
                    subjectProp.SetValue(_vppEditor, subject);
                    LogToUI($"[System] {Pick("Reloaded", "Neu geladen")}: {_vppRoot.GetType().Name} · {editorType.Name}");
                    return;
                }

                var editor = (System.Windows.Forms.Control)Activator.CreateInstance(editorType);
                if (subjectProp != null) subjectProp.SetValue(editor, subject);

                // Dispose the previous editor before swapping; otherwise each VPP switch leaks a
                // WinForms control (and its bound, now-stale tool graph).
                var old = _vppEditor;
                _vppEditor = editor;
                HostDisplay.Child = editor;
                try { old?.Dispose(); } catch { }
                LogToUI($"[System] {Pick("Loaded", "Geladen")}: {_vppRoot.GetType().Name} · {editorType.Name}");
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
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
            };

            _watcherDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _watcherDebounce.Tick += (s, e) =>
            {
                _watcherDebounce.Stop();
                if (_preparing) { _watcherDebounce.Start(); return; }
                try
                {
                    if (ReviewedProposal.Fingerprint(_vppFilePath) == _loadedRevision) return;
                    EnsureEditorClean();
                    if (!LoadVppFile()) return;
                    DiscardReview();
                    _undo = null;
                    BtnUndo.IsEnabled = false;
                    ResetCopilot();
                    LogToUI("[System] " + Pick("Reloaded an external change.", "Externe Änderung neu geladen."));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    LogToUI($"[Warning] {ex.Message}");
                }
            };

            void Changed(object sender, FileSystemEventArgs args)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (sender != _vppWatcher) return;
                    _watcherDebounce.Stop();
                    _watcherDebounce.Start();
                }));
            }
            _vppWatcher.Changed += Changed;
            _vppWatcher.Created += Changed;
            _vppWatcher.Renamed += Changed;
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

            if (CopilotCli.ResolveExecutable(_settings.CopilotPath) == null || AppPaths.ResolveDriverExe(_settings.DriverPath) == null)
            {
                LogToUI("[System Error] " + Pick("Configure Copilot CLI and VppDriver under Model.", "Konfigurieren Sie Copilot CLI und VppDriver unter Modell."));
                return;
            }
            _stopRequested = false;
            _streamingText = null;
            BtnSettings.IsEnabled = false;
            BtnResetSession.IsEnabled = false;
            BtnOpenVpp.IsEnabled = false;
            ReviewPanel.IsEnabled = false;
            BtnUndo.IsEnabled = false;
            _isWaitingForResponse = true;
            BtnGenerateRun.Content = Pick("Stop", "Stopp");
            TxtStatus.Text = Pick("Thinking…", "Bearbeitung…");
            TxtStatus.Foreground = ColorAccent;
            DotStatus.Fill = ColorAccent;

            LogToUI($"[User] {userText}");
            TxtAiRequirement.Clear();

            await Task.Run(() => RunCopilotCommand(userText));
        }

        /// <summary>
        /// Ends the Copilot session and its driver. The next message starts a new one that loads the
        /// project again. During a turn this waits until the turn ends unless forced.
        /// </summary>
        private void ResetCopilot(bool force = false, bool wait = false)
        {
            if (_isWaitingForResponse && !force) { _resetPending = true; return; }
            _resetPending = false;
            var old = _copilot;
            _copilot = null;
            if (old == null) return;
            var closing = Task.Run(old.Dispose);
            if (wait) closing.Wait(8000);
        }

        // Reuses the session while it is alive and pinned to the current project.
        private async Task<CopilotSession> GetSessionAsync()
        {
            string project = Path.GetFullPath(_vppFilePath);
            var session = _copilot;
            if (session != null && (session.HasExited || !string.Equals(session.Project, project, StringComparison.OrdinalIgnoreCase)))
            {
                ResetCopilot(force: true);
                session = null;
            }
            if (session != null)
            {
                if (!string.IsNullOrEmpty(_settings.Model) && session.Model != _settings.Model)
                    await session.SetModelAsync(_settings.Model).ConfigureAwait(false);
                return session;
            }
            if (!Dispatcher.Invoke(EnsureMcpConfig))
                throw new InvalidOperationException(Pick("VisionPro driver configuration failed.", "Konfiguration des VisionPro-Treibers fehlgeschlagen."));
            LogToUI("[System] " + Pick("Starting Copilot session…", "Copilot-Sitzung wird gestartet…"));
            session = await CopilotSession.StartAsync(_settings.CopilotPath, _settings.Model, project, _proposalFile, LogToUI).ConfigureAwait(false);
            _copilot = session;
            return session;
        }

        private async Task RunCopilotCommand(string prompt)
        {
            System.Windows.Threading.DispatcherTimer? timer = null;
            CopilotSession? session = null;
            CopilotTurn? turn = null;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    timer.Tick += (s, ev) => TxtTimeMetrics.Text = $"{stopwatch.Elapsed.TotalSeconds:F0}s";
                    timer.Start();
                });
                session = await GetSessionAsync();
                if (_stopRequested) { LogToUI("[System] " + Pick("Stopped.", "Gestoppt.")); return; }
                turn = new CopilotTurn();
                turn.Log += LogToUI;
                turn.TextChanged += text => Application.Current.Dispatcher.Invoke(() =>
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

                string fullPrompt = prompt;
                if (!string.IsNullOrEmpty(_vppFilePath) && File.Exists(_vppFilePath))
                {
                    string absVppPath = Path.GetFullPath(_vppFilePath);
                    string note = _editorDirty ? "\nEditor changes are unsaved. Inspect the saved file only; do not propose a change." : "";
                    fullPrompt = $"[Context] Current VPP file: {absVppPath}{note}\n\n[User request] {prompt}";
                }

                session.Update += turn.Accept;
                session.Event += turn.AcceptEvent;
                try { turn.Finish(await session.PromptAsync(fullPrompt)); }
                finally
                {
                    session.Update -= turn.Accept;
                    session.Event -= turn.AcceptEvent;
                }
                stopwatch.Stop();
                if (turn.Cancelled || _stopRequested) LogToUI("[System] " + Pick("Stopped.", "Gestoppt."));
                else if (turn.Failed)
                    LogToUI("[System Error] " + Pick("Copilot request failed.", "Copilot-Anfrage fehlgeschlagen."));
                else
                {
                    if (File.Exists(session.ProposalFile))
                    {
                        var proposal = JObject.Parse(File.ReadAllText(session.ProposalFile));
                        Dispatcher.Invoke(() => ReceiveProposal(proposal));
                    }
                    string models = turn.Models;
                    LogToUI("[System] " + Pick("Done in ", "Fertig nach ") + $"{stopwatch.Elapsed.TotalSeconds:F1} s"
                        + (models.Length > 0 ? " · " + Pick("Model: ", "Modell: ") + models : ""));
                }
            }
            catch (Exception ex)
            {
                // A forced stop ends the CLI, which fails the outstanding prompt.
                LogToUI(_stopRequested ? "[System] " + Pick("Stopped.", "Gestoppt.") : $"[System Error] {ex.Message}");
                _resetPending = true;
            }
            finally
            {
                if (session != null)
                {
                    // One proposal per turn: the driver refuses to overwrite an unread one.
                    try { File.Delete(session.ProposalFile); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogToUI($"[Warning] {ex.Message}"); }
                }
                // A timed-out driver may still be busy with the old request. Start fresh next time.
                bool replace = _resetPending || turn?.DriverTimedOut == true || session?.HasExited == true;
                Application.Current.Dispatcher.Invoke(() =>
                {
                    timer?.Stop();
                    if (replace) ResetCopilot(force: true);
                    BtnSettings.IsEnabled = true;
                    BtnResetSession.IsEnabled = true;
                    BtnOpenVpp.IsEnabled = true;
                    ReviewPanel.IsEnabled = true;
                    BtnUndo.IsEnabled = _undo != null && _review == null;
                });
                UnlockGenerateButton();
                Application.Current.Dispatcher.Invoke(() => { if (_closeAfterStop) Close(); });
            }
        }

        private void StopAiProcess()
        {
            _stopRequested = true;
            var session = _copilot;
            if (session == null) return; // Still starting: the turn stops once the session is open.
            LogToUI("[System] " + Pick("Stopping…", "Wird gestoppt…"));
            session.Cancel();
            // If the agent does not end the turn (e.g. the driver is blocked), end the CLI and driver.
            Task.Delay(10000).ContinueWith(_ =>
            {
                if (_isWaitingForResponse && _copilot == session) Dispatcher.Invoke(() => ResetCopilot(force: true));
            });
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
                BtnGenerateRun.Content = UiText.Send;
                TxtStatus.Text = UiText.Ready;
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
                case "Copilot Error":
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

            ShowRecords(_records);
        }

        private void ShowRecords(List<CogRecordImage> records)
        {
            _records = records;
            CmbRecords.ItemsSource = null;
            CmbRecords.ItemsSource = _records;
            CmbRecords.DisplayMemberPath = nameof(CogRecordImage.Display);

            if (_records.Count > 0)
            {
                CmbRecords.SelectedIndex = 0;
                TxtRecordCount.Text = $"{_records.Count} " + Pick("images", "Bilder");
            }
            else
            {
                TxtRecordCount.Text = Pick("No images", "Keine Bilder");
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
            if (sel?.Image == null)
            {
                ImgPreview.Source = null;
                TxtPreviewPath.Text = Pick("No selection", "Keine Auswahl");
                return;
            }

            try
            {
                using (var bmp = GetDisplayBitmap(sel, out bool annotated))
                {
                    if (bmp == null)
                    {
                        ImgPreview.Source = null;
                        TxtPreviewPath.Text = $"{sel.Path}  " + Pick("(no image)", "(kein Bild)");
                        return;
                    }
                    ImgPreview.Source = ToBitmapImage(bmp);
                    TxtPreviewPath.Text = sel.Path + "  " + (annotated ? Pick("[with graphics]", "[mit Grafik]") : Pick("[raw image]", "[Originalbild]"));
                }
            }
            catch (Exception ex)
            {
                ImgPreview.Source = null;
                TxtPreviewPath.Text = Pick("Preview failed: ", "Vorschau fehlgeschlagen: ") + ex.Message;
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
            if (sel?.Image == null)
            {
                LogToUI("[System] " + Pick("No image selected.", "Kein Bild ausgewählt."));
                return;
            }

            try
            {
                // Export inside the workspace (Copilot's working directory) so the AI can view it without a
                // permission prompt — files under %TEMP% are outside cwd and get blocked in
                // the non-interactive Copilot CLI session.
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
                        LogToUI("[Error] " + Pick("Cannot display this image.", "Das Bild kann nicht angezeigt werden."));
                        return;
                    }
                    bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                }

                string graphicsNote = annotated ? Pick("with graphics", "mit Grafik") : Pick("raw image", "Originalbild");
                string prompt = Pick("Analyze this VisionPro image", "Analysieren Sie dieses VisionPro-Bild")
                    + $" ({graphicsNote}):\n- {Pick("Record", "Datensatz")}: {sel.Path}\n- PNG: {pngPath}\n\n"
                    + Pick("My request: ", "Meine Frage: ");

                TxtAiRequirement.Text = prompt;
                TxtAiRequirement.Focus();
                TxtAiRequirement.CaretIndex = TxtAiRequirement.Text.Length;

                LogToUI($"[System] {Pick("Exported", "Exportiert")}: {sel.Path} → {pngPath}");
            }
            catch (Exception ex)
            {
                LogToUI("[Error] " + Pick("Image export failed: ", "Bildexport fehlgeschlagen: ") + ex.Message);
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
            _watcherDebounce?.Stop();
            UntrackEditor();
            DiscardReview(refresh: false);
            ReleaseProject(_vppRoot);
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
