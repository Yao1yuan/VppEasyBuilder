using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using static VppEasyBuilder.UiText;

namespace VppEasyBuilder
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _settings;

        public SettingsWindow(AppSettings settings)
        {
            InitializeComponent();
            _settings = settings;

            TxtCopilotPath.Text = settings.CopilotPath;
            CmbModel.Text = settings.Model;
            TxtDriverPath.Text = settings.DriverPath;

            BtnSave.Click += BtnSave_Click;
            BtnCancel.Click += (s, e) => { DialogResult = false; Close(); };
            BtnBrowseDriver.Click += BtnBrowseDriver_Click;
            BtnTest.Click += BtnTest_Click;
            BtnBrowseCopilot.Click += (s, e) =>
            {
                var dlg = new OpenFileDialog { Filter = "GitHub Copilot CLI (copilot.exe)|copilot.exe", Title = Pick("Locate GitHub Copilot CLI", "GitHub Copilot CLI auswählen") };
                if (dlg.ShowDialog() == true) TxtCopilotPath.Text = dlg.FileName;
            };
            Loaded += BtnTest_Click;
        }

        private async void BtnTest_Click(object sender, RoutedEventArgs e)
        {
            BtnTest.IsEnabled = false;
            SetStatus(Pick("Loading GitHub Copilot models…", "GitHub Copilot-Modelle werden geladen…"), "#CCCCCC");
            try
            {
                var models = await CopilotCli.ListModelsAsync(TxtCopilotPath.Text.Trim());
                string selected = CmbModel.Text;
                CmbModel.ItemsSource = models;
                CmbModel.Text = selected;
                SetStatus(Pick($"Loaded {models.Count} models. Select a model and save.", $"{models.Count} Modelle geladen. Modell auswählen und speichern."), "#4ADE80");
            }
            catch (System.Exception ex)
            {
                SetStatus("✗  " + ex.Message, "#F87171");
            }
            finally
            {
                BtnTest.IsEnabled = true;
            }
        }

        private void SetStatus(string text, string colorHex)
        {
            TxtTestStatus.Text = text;
            TxtTestStatus.Foreground = (Brush)new BrushConverter().ConvertFromString(colorHex);
        }

        private void BtnBrowseDriver_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "VppDriver (VppDriver.exe)|VppDriver.exe|Executables (*.exe)|*.exe",
                Title = Pick("Locate VppDriver.exe", "VppDriver.exe auswählen")
            };
            if (dlg.ShowDialog() == true) TxtDriverPath.Text = dlg.FileName;
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (CopilotCli.ResolveExecutable(TxtCopilotPath.Text.Trim()) == null)
            {
                SetStatus(Pick("GitHub Copilot CLI not found. Select copilot.exe or correct PATH.", "GitHub Copilot CLI nicht gefunden. Wählen Sie copilot.exe aus oder korrigieren Sie PATH."), "#F87171");
                return;
            }
            _settings.CopilotPath = TxtCopilotPath.Text.Trim();
            _settings.Model = CmbModel.Text.Trim();
            _settings.DriverPath = TxtDriverPath.Text.Trim();

            try
            {
                _settings.Save();
            }
            catch (System.Exception ex)
            {
                MessageBox.Show(this, Pick("Failed to save settings:\n", "Speichern fehlgeschlagen:\n") + ex.Message,
                    UiText.Settings, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            DialogResult = true;
            Close();
        }
    }
}
