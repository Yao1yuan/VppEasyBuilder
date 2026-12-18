using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.PMAlign;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Newtonsoft.Json.Linq;
using static VppEasyBuilder.UiText;

namespace VppEasyBuilder
{
    public partial class MainWindow
    {
        private string _proposalFile = "";
        private string _loadedRevision = "";
        private ReviewedProposal? _review;
        private UndoChange? _undo;
        private bool _preparing;
        private volatile bool _editorDirty;
        private int _nodeCount;
        private readonly HashSet<ICogChangedEvent> _observed = new();

        private void TrackEditor()
        {
            void Watch(object? item)
            {
                if (item is ICogChangedEvent source && _observed.Add(source))
                    source.Changed += EditorChanged;
            }
            void Visit(object? node)
            {
                if (node == null) return;
                _nodeCount++;
                Watch(node);
                if (node is CogJobManager manager)
                    for (int i = 0; i < manager.JobCount; i++) Visit(manager.Job(i));
                else if (node is CogJob job) Visit(job.VisionTool);
                else if (node is CogToolBlock block)
                {
                    Watch(block.Tools);
                    Watch(block.Inputs);
                    Watch(block.Outputs);
                    foreach (ICogTool child in block.Tools) Visit(child);
                }
                else if (node is CogToolGroup group)
                {
                    Watch(group.Tools);
                    foreach (ICogTool child in group.Tools) Visit(child);
                }
                else if (node is CogBlobTool blob)
                {
                    Watch(blob.RunParams);
                    Watch(blob.RunParams.RunTimeMeasures);
                    foreach (var measure in blob.RunParams.RunTimeMeasures) Watch(measure);
                    Watch(blob.RunParams.SegmentationParams);
                }
                // Settings that a reviewed proposal can change must mark the editor dirty.
                else if (node is CogPMAlignTool pm) Watch(pm.RunParams);
                else if (node is CogCaliperTool caliper) Watch(caliper.RunParams);
                if (node is ICogTool tool) Watch(tool.DataBindings);
            }
            _editorDirty = false;
            _nodeCount = 0;
            Visit(_vppRoot);
        }

        private void EditorChanged(object sender, CogChangedEventArgs e) => _editorDirty = true;

        private void UntrackEditor()
        {
            foreach (var source in _observed) source.Changed -= EditorChanged;
            _observed.Clear();
        }

        private void ReleaseProject(object? root)
        {
            try
            {
                if (root is CogJobManager manager) manager.Shutdown();
                else if (root is CogJob job) job.Shutdown();
                else if (root is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception ex) { LogToUI($"[Warning] VisionPro shutdown: {ex.Message}"); }
        }

        private void EnsureEditorClean()
        {
            if (_editorDirty)
                throw new InvalidOperationException(Pick(
                    "The editor has changed. Save your edits and reopen the project before continuing.",
                    "Der Editor wurde geändert. Speichern Sie Ihre Änderungen und öffnen Sie das Projekt erneut."));
        }

        private void ReceiveProposal(JObject proposal)
        {
            EnsureEditorClean();
            if ((int?)proposal["node_count"] != _nodeCount ||
                (string?)proposal["runtime_assembly"] != typeof(ICogTool).Assembly.GetName().Version.ToString())
                throw new InvalidDataException(Pick(
                    "The editor and driver loaded different project structures or VisionPro versions.",
                    "Editor und Treiber haben unterschiedliche Projektstrukturen oder VisionPro-Versionen geladen."));
            var next = new ReviewedProposal(_vppFilePath, _loadedRevision, proposal);
            string summary = next.Summary();
            DiscardReview();
            _review = next;
            TxtPlan.Text = summary + "\n" + next.TrialScope;
            BtnReview.Content = Pick("Run offline trial", "Offline prüfen");
            ReviewPanel.Visibility = Visibility.Visible;
            BtnUndo.IsEnabled = false;
        }

        private void DiscardReview(bool refresh = true)
        {
            var old = _review;
            _review = null;
            if (refresh && old?.Staged == true) RefreshRecords();
            try { old?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogToUI($"[Warning] {ex.Message}"); }
            ReviewPanel.Visibility = Visibility.Collapsed;
            BtnRefreshRecords.IsEnabled = true;
            BtnUndo.IsEnabled = _undo != null && !_isWaitingForResponse;
        }

        private async void Review_Click(object sender, RoutedEventArgs e)
        {
            var review = _review;
            if (review == null || _preparing || _isWaitingForResponse) return;
            bool saving = review.Staged;
            string question = saving
                ? Pick("Save the verified copy and keep a backup?", "Geprüfte Kopie speichern und Sicherung anlegen?")
                : Pick("Verify this change on a copy? The original will not change.", "Änderung an einer Kopie prüfen? Das Original bleibt unverändert.");
            if (MessageBox.Show(this, TxtPlan.Text + "\n\n" + _vppFilePath + "\n" + question,
                UiText.Review, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (_review != review) return;

            SetPreparing(true);
            try
            {
                EnsureEditorClean();
                if (!saving)
                {
                    string driver = AppPaths.ResolveDriverExe(_settings.DriverPath) ?? throw new FileNotFoundException("VppDriver.exe");
                    await review.StageAsync(driver);
                    EnsureEditorClean();
                    if (ReviewedProposal.Fingerprint(_vppFilePath) != _loadedRevision)
                        throw new IOException(Pick("Project changed during the trial.", "Projekt während des Probelaufs geändert."));
                    var evidence = CogSerializer.LoadObjectFromFile(review.EvidenceFile());
                    ShowRecords(RecordImageCollector.FromTrial(evidence, review.RunId));
                    TxtPlan.Text = review.Summary() + "\n" + review.Results();
                    BtnReview.Content = UiText.Save;
                    BtnRefreshRecords.IsEnabled = false;
                    LogToUI("[System] " + Pick("Offline trial only. Nothing saved.\n", "Nur Probelauf. Nichts gespeichert.\n") + review.Results());
                    return;
                }

                var trialRecords = _records;
                _undo = review.Commit();
                LogToUI("[System] " + Pick("Saved. Backup: ", "Gespeichert. Sicherung: ") + _undo.Backup);
                DiscardReview(refresh: false);
                ResetCopilot();
                if (LoadVppFile()) ShowRecords(trialRecords);
            }
            catch (Exception ex)
            {
                DiscardReview();
                LogToUI("[Error] " + Pick("Review failed: ", "Prüfung fehlgeschlagen: ") + ex.Message);
            }
            finally
            {
                SetPreparing(false);
                if (_closeAfterStop) Close();
            }
        }

        private void SetPreparing(bool busy)
        {
            _preparing = busy;
            HostDisplay.IsEnabled = ReviewPanel.IsEnabled = BtnGenerateRun.IsEnabled =
                BtnOpenVpp.IsEnabled = BtnSettings.IsEnabled = BtnResetSession.IsEnabled = !busy;
            BtnUndo.IsEnabled = !busy && _undo != null && _review == null;
            TxtStatus.Text = busy ? Pick("Checking…", "Prüfung…") : UiText.Ready;
        }

        private void Undo_Click(object sender, RoutedEventArgs e)
        {
            var undo = _undo;
            if (undo == null || _preparing || _isWaitingForResponse || _review != null) return;
            if (MessageBox.Show(this, Pick("Restore the previous version?", "Vorherige Version wiederherstellen?")
                + "\n" + _vppFilePath, UiText.Undo, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes || _undo != undo) return;
            try
            {
                EnsureEditorClean();
                undo.Restore(_vppFilePath);
                _undo = null;
                ResetCopilot();
                BtnUndo.IsEnabled = false;
                if (LoadVppFile()) LogToUI("[System] " + Pick("Previous version restored.", "Vorherige Version wiederhergestellt."));
            }
            catch (Exception ex) { LogToUI("[Error] " + UiText.Undo + ": " + ex.Message); }
        }
    }
}
